using System.Buffers.Binary;
using DiscCheck.Core;
using DiscCheck.Core.Burning;
using Serilog;

namespace DiscCheck.Burn;

/// <summary>A conversion that cannot be done (space, destination); the message is for the user. The source is untouched.</summary>
public sealed class SourceConversionException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>The converted file and its provenance, to be recorded in the Burn_Project (v2 Requirement 21.3).</summary>
public sealed record ConvertedSource(string OutputPath, string OutputSha256, SourceConversion Provenance)
{
    /// <summary>The project reference of the converted file.</summary>
    public SourceRef Reference => new(OutputPath, OutputSha256, Provenance);
}

/// <summary>Result of <see cref="SourceConverter.Check"/>.</summary>
/// <param name="Changed">Files missing or changed that cannot be produced again: the project cannot be used as it is.</param>
/// <param name="Reconvertible">Converted files missing or changed whose original is unchanged: the conversion can be repeated.</param>
/// <param name="OriginalChanged">Converted files whose original is missing or changed: the conversion can no longer be repeated.</param>
public sealed record ProjectFileCheck(IReadOnlyList<string> Changed, IReadOnlyList<SourceRef> Reconvertible,
                                      IReadOnlyList<SourceRef> OriginalChanged);

/// <summary>
/// Explicit conversion of a Sorgente file to WAV PCM 16 bit / 44.100 Hz / stereo (v2 Requirement 21.2-21.3, 21.7-21.8):
/// the file is decoded with <see cref="SourceProbe.OpenSource"/>, converted block by block by the pure
/// <see cref="PcmConverter"/>, written to a temporary file and renamed only when complete. The source file is never
/// modified. Free space is checked first; cancelling removes the partial file.
/// </summary>
public sealed class SourceConverter(SourceProbe probe)
{
    /// <summary>Default destination folder, next to the source files (Req. 21.3).</summary>
    public const string DefaultFolderName = "DiscCheck 16-44.1";

    /// <summary>Margin kept free on the destination volume beyond the converted file.</summary>
    public const long SpareBytes = 16L * 1024 * 1024;

    private const int BlockFrames = 16384;
    private const int WavHeaderBytes = 44;

    public static string DefaultFolder(string sourcePath) =>
        Path.Combine(Path.GetDirectoryName(Path.GetFullPath(sourcePath)) ?? string.Empty, DefaultFolderName);

    public static string OutputPathFor(string sourcePath, string folder) =>
        Path.Combine(Path.GetFullPath(folder), Path.GetFileNameWithoutExtension(sourcePath) + ".wav");

    /// <summary>Seed of the dither derived from the source file: the same file always gives the same conversion.</summary>
    public static ulong SeedFor(string sourceSha256) =>
        BinaryPrimitives.ReadUInt64BigEndian(System.Convert.FromHexString(sourceSha256.AsSpan(0, 16)));

    /// <summary>Bytes of the converted WAV for a source of <paramref name="frames"/> frames at <paramref name="sampleRate"/>.</summary>
    public static long OutputBytes(long frames, int sampleRate) => WavHeaderBytes + PcmConverter.OutputFrames(frames, sampleRate) * 4;

    /// <summary>
    /// Converts <paramref name="sourcePath"/> into <paramref name="targetFolder"/>. <paramref name="seed"/> repeats a recorded
    /// conversion (Req. 21.9); by default it is derived from the source SHA-256.
    /// </summary>
    /// <exception cref="SourceFileException">The source cannot be read or its format cannot be converted.</exception>
    /// <exception cref="SourceConversionException">Destination not usable or not enough free space.</exception>
    /// <exception cref="OperationCanceledException">Cancelled; no file is left behind.</exception>
    public ConvertedSource Convert(string sourcePath, string targetFolder, IProgress<double>? progress = null,
                                   CancellationToken ct = default, ulong? seed = null)
    {
        sourcePath = Path.GetFullPath(sourcePath);
        string output = OutputPathFor(sourcePath, targetFolder);
        if (string.Equals(output, sourcePath, StringComparison.OrdinalIgnoreCase))
            throw new SourceConversionException($"{sourcePath}: la cartella di destinazione è quella del file di origine, che non va sovrascritto. Scegli un'altra cartella.");

        string sourceSha;
        try { sourceSha = SourceProbe.Sha256(sourcePath); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            throw new SourceFileException(sourcePath, SourceFileFailure.Unreadable, inner: e);
        }

        using var input = probe.OpenSource(sourcePath);
        var format = input.Format;
        var plan = ConversionPlan.For(RedBookValidator.ToSourceFormat(format), out string? reason)
                   ?? throw new SourceFileException(sourcePath, SourceFileFailure.UnsupportedFormat, reason);
        ulong usedSeed = seed ?? SeedFor(sourceSha);

        try { Directory.CreateDirectory(Path.GetDirectoryName(output)!); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            throw new SourceConversionException($"Impossibile creare la cartella di destinazione {Path.GetDirectoryName(output)}: {e.Message}", e);
        }
        CheckFreeSpace(output, OutputBytes(input.TotalFrames, format.SampleRate));

        string temp = output + ".part";
        var converter = new PcmConverter(plan, usedSeed);
        try
        {
            long frames = WriteWav(temp, input, converter, progress, ct);
            File.Move(temp, output, overwrite: true);
            Log.Information("Converted {Source} ({Format}) to {Output}: {Frames} frames, {Clipped} samples limited, seed {Seed}",
                sourcePath, format.Describe(), output, frames, converter.ClippedSamples, usedSeed);
        }
        catch
        {
            TryDelete(temp);
            throw;
        }

        var provenance = new SourceConversion(sourcePath, sourceSha, format.Describe(), PcmConverter.AlgorithmVersion,
            plan.Dither ? "tpdf" : "none", usedSeed, converter.ClippedSamples);
        return new ConvertedSource(output, SourceProbe.Sha256(output), provenance);
    }

    /// <summary>
    /// Repeats the recorded conversion of <paramref name="converted"/> (v2 Requirement 21.9): same original file, same seed,
    /// into the folder of the converted file.
    /// </summary>
    public ConvertedSource Reconvert(SourceRef converted, IProgress<double>? progress = null, CancellationToken ct = default)
    {
        var from = converted.ConvertedFrom ?? throw new ArgumentException("Il file non deriva da una conversione.", nameof(converted));
        return Convert(from.Path, Path.GetDirectoryName(Path.GetFullPath(converted.Path))!, progress, ct, from.Seed);
    }

    /// <summary>
    /// Checks the SHA-256 of the Sorgente files of a project and of the originals of the converted ones (v2 Requirements 4.7,
    /// 21.9).
    /// </summary>
    public static ProjectFileCheck Check(BurnProject project)
    {
        List<string> changed = [];
        List<SourceRef> reconvertible = [];
        List<SourceRef> originalChanged = [];
        foreach (var s in project.SourceFiles())
        {
            bool ok = Matches(s.Path, s.Sha256);
            bool originalOk = s.ConvertedFrom is { } c && Matches(c.Path, c.Sha256);
            if (s.ConvertedFrom is not null && !originalOk) originalChanged.Add(s);
            if (ok) continue;
            if (originalOk) reconvertible.Add(s);
            else changed.Add(s.Path);
        }
        return new ProjectFileCheck(changed, reconvertible, originalChanged);
    }

    private static bool Matches(string path, string? sha)
    {
        if (sha is null) return true;
        try { return File.Exists(path) && string.Equals(SourceProbe.Sha256(path), sha, StringComparison.OrdinalIgnoreCase); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
    }

    private static long WriteWav(string path, SourcePcmStream input, PcmConverter converter, IProgress<double>? progress, CancellationToken ct)
    {
        int channels = input.Format.Channels;
        var block = new double[BlockFrames * channels];
        var pcm = new short[2 * Math.Max(converter.MaxOutputFrames(BlockFrames), converter.FlushOutputFrames + BlockFrames)];
        var bytes = new byte[pcm.Length * 2];
        long written = 0, read = 0;
        double total = Math.Max(1, input.TotalFrames);

        try
        {
            using var file = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 20);
            file.Write(new byte[WavHeaderBytes]); // patched with the real sizes at the end

            int n;
            while ((n = input.Read(block)) > 0)
            {
                ct.ThrowIfCancellationRequested();
                int frames = converter.Process(block.AsSpan(0, n * channels), pcm);
                written += Write(file, pcm, bytes, frames);
                read += n;
                progress?.Report(Math.Min(1, read / total));
            }
            ct.ThrowIfCancellationRequested();
            var tail = new short[2 * converter.FlushOutputFrames];
            written += Write(file, tail, new byte[tail.Length * 2], converter.Flush(tail));

            file.Position = 0;
            file.Write(Header(written));
            file.Flush(flushToDisk: true);
        }
        catch (IOException e)
        {
            throw new SourceConversionException($"Scrittura del file convertito non riuscita: {e.Message}", e);
        }
        progress?.Report(1);
        return written;
    }

    private static int Write(FileStream file, short[] pcm, byte[] bytes, int frames)
    {
        int samples = frames * 2;
        for (int i = 0; i < samples; i++) BinaryPrimitives.WriteInt16LittleEndian(bytes.AsSpan(2 * i), pcm[i]);
        file.Write(bytes, 0, samples * 2);
        return frames;
    }

    /// <summary>RIFF/WAVE header of a 16 bit / 44.100 Hz / stereo PCM file with <paramref name="frames"/> frames.</summary>
    private static byte[] Header(long frames)
    {
        long data = frames * 4;
        if (data > uint.MaxValue - WavHeaderBytes)
            throw new SourceConversionException("Il file convertito supera la dimensione massima di un WAV (4 GB).");
        var h = new byte[WavHeaderBytes];
        "RIFF"u8.CopyTo(h);
        BinaryPrimitives.WriteUInt32LittleEndian(h.AsSpan(4), (uint)(36 + data));
        "WAVEfmt "u8.CopyTo(h.AsSpan(8));
        BinaryPrimitives.WriteUInt32LittleEndian(h.AsSpan(16), 16);
        BinaryPrimitives.WriteUInt16LittleEndian(h.AsSpan(20), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(h.AsSpan(22), 2);
        BinaryPrimitives.WriteUInt32LittleEndian(h.AsSpan(24), 44100);
        BinaryPrimitives.WriteUInt32LittleEndian(h.AsSpan(28), 44100 * 4);
        BinaryPrimitives.WriteUInt16LittleEndian(h.AsSpan(32), 4);
        BinaryPrimitives.WriteUInt16LittleEndian(h.AsSpan(34), 16);
        "data"u8.CopyTo(h.AsSpan(36));
        BinaryPrimitives.WriteUInt32LittleEndian(h.AsSpan(40), (uint)data);
        return h;
    }

    private static void CheckFreeSpace(string output, long bytes)
    {
        long? free;
        try { free = new DriveInfo(Path.GetPathRoot(output)!).AvailableFreeSpace; }
        catch (Exception e) when (e is ArgumentException or IOException or UnauthorizedAccessException)
        {
            free = null; // network paths: the write itself reports a full disk
        }
        if (free is long f && f < bytes + SpareBytes)
            throw new SourceConversionException(
                $"Spazio insufficiente in {Path.GetDirectoryName(output)}: servono {(bytes + SpareBytes) / (1024 * 1024)} MB, liberi {f / (1024 * 1024)} MB.");
    }

    private static void TryDelete(string path)
    {
        try { File.Delete(path); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }
}
