using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Threading.Channels;
using DiscCheck.Core;
using DiscCheck.Core.Burning;

namespace DiscCheck.Burn;

/// <summary>Raised when the Disc_Image cannot be prepared (space, Sorgente, mismatch): nothing has been written to the disc.</summary>
public sealed class DiscImageException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>
/// PCM of the whole disc from LBA -150 to the lead-out, 2.352 bytes per sector, little-endian 16-bit L/R as CD-DA
/// (v2 design decision 4). <see cref="TrackAudioSha256"/> is the SHA-256 of the audio of each track as decoded from the
/// Sorgente. Disposing deletes the file unless <see cref="Keep"/> is set.
/// </summary>
public sealed class DiscImage(string path, int firstLba, int sectors, IReadOnlyList<string> trackAudioSha256) : IDisposable
{
    public string Path { get; } = path;
    public int FirstLba { get; } = firstLba;
    public int Sectors { get; } = sectors;
    public IReadOnlyList<string> TrackAudioSha256 { get; } = trackAudioSha256;
    public long Bytes => (long)Sectors * WriteBlockPlanner.SectorSize;

    /// <summary>Keep the file after the Burn_Job (Modalità_Debug).</summary>
    public bool Keep { get; set; }

    public void Dispose()
    {
        if (Keep) return;
        try { File.Delete(Path); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }
}

/// <summary>
/// Builds and checks the <see cref="DiscImage"/> of a project (v2 Requirements 9.3, 9.10): free space first, then the
/// decoded Sorgente is written in layout order with generated silences, then the file is read back and the audio of
/// every track must have the SHA-256 computed while decoding. Write_Offset (B4) is 0 for now.
/// </summary>
public sealed class DiscImageBuilder(SourceProbe probe)
{
    /// <summary>Free space kept on the target volume beyond the image.</summary>
    public const long SpareBytes = 64L * 1024 * 1024;

    private const int ChunkFrames = 588 * 75; // one second

    public static string DefaultFolder() => System.IO.Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DiscCheck", "burn");

    /// <param name="progress">Fraction 0-1 of the image written, then of the check.</param>
    /// <exception cref="DiscImageException">Not enough space, Sorgente unusable or image different from the Sorgente.</exception>
    /// <exception cref="OperationCanceledException">Cancelled; the partial file is deleted.</exception>
    public DiscImage Build(BurnProject project, TrackLayout layout, string folder, IProgress<double>? progress = null,
                           CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(project);
        ArgumentNullException.ThrowIfNull(layout);
        int sectors = layout.TotalFrames;
        long bytes = (long)sectors * WriteBlockPlanner.SectorSize;

        Directory.CreateDirectory(folder);
        var root = System.IO.Path.GetPathRoot(System.IO.Path.GetFullPath(folder));
        if (root is not null)
        {
            long free = new DriveInfo(root).AvailableFreeSpace;
            if (free < bytes + SpareBytes)
                throw new DiscImageException(
                    $"Spazio insufficiente in {folder}: servono {(bytes + SpareBytes) / 1048576} MB, liberi {free / 1048576} MB.");
        }

        var path = System.IO.Path.Combine(folder, $"disc-{DateTime.Now:yyyyMMdd-HHmmss}-{Guid.NewGuid():N}.pcm");
        try
        {
            var hashes = Write(project, layout, path, bytes, progress, ct);
            Check(layout, path, bytes, hashes, progress, ct);
            return new DiscImage(path, -RedBook.Track1PregapFrames, sectors, hashes);
        }
        catch
        {
            try { File.Delete(path); } catch (IOException) { }
            throw;
        }
    }

    private List<string> Write(BurnProject project, TrackLayout layout, string path, long bytes, IProgress<double>? progress, CancellationToken ct)
    {
        var hashes = new List<string>();
        using var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1 << 20, FileOptions.SequentialScan);
        var samples = new short[ChunkFrames * 2];
        long written = 0;

        for (int i = 0; i < layout.Tracks.Count; i++)
        {
            var t = layout.Tracks[i];
            var spec = project.Tracks[i];
            if (file.Position != t.PregapStartPosition * 4)
                throw new DiscImageException($"Traccia {t.Number}: posizione dell'immagine non coerente con il layout.");

            WriteSilence(file, t.AudioStartPosition - t.PregapStartPosition);
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            foreach (var segment in spec.Segments)
            {
                PcmStream stream;
                try
                {
                    stream = probe.Open(segment.Source.Path);
                }
                catch (SourceFileException e)
                {
                    throw new DiscImageException(e.Message, e);
                }
                using (stream)
                {
                    if (!stream.Format.IsCdAudio)
                        throw new DiscImageException($"{segment.Source.Path}: formato non supportato.");
                    long end = segment.EndSample ?? stream.TotalFrames;
                    long position = 0;
                    while (position < end)
                    {
                        ct.ThrowIfCancellationRequested();
                        int want = (int)Math.Min(ChunkFrames, end - position);
                        int got = stream.Read(samples.AsSpan(0, want * 2));
                        if (got <= 0)
                            throw new DiscImageException($"{segment.Source.Path}: file più corto del previsto ({position} campioni su {end}).");
                        long skip = Math.Clamp(segment.StartSample - position, 0, got);
                        var data = MemoryMarshal.AsBytes(samples.AsSpan((int)skip * 2, (got - (int)skip) * 2));
                        file.Write(data);
                        hash.AppendData(data);
                        written += data.Length;
                        position += got;
                        progress?.Report(Math.Min(1, (double)file.Position / bytes) * 0.5);
                    }
                }
            }
            hashes.Add(Convert.ToHexStringLower(hash.GetHashAndReset()));

            if (file.Position != t.AudioEndPosition * 4)
                throw new DiscImageException($"Traccia {t.Number}: l'audio decodificato non ha la lunghezza prevista.");
            WriteSilence(file, t.EndPosition - t.AudioEndPosition);
        }

        WriteSilence(file, layout.TailPaddingSamples);
        if (file.Length != bytes)
            throw new DiscImageException($"Dimensione dell'immagine {file.Length} byte, attesi {bytes}.");
        file.Flush(flushToDisk: true);
        return hashes;
    }

    private static void Check(TrackLayout layout, string path, long bytes, List<string> hashes, IProgress<double>? progress, CancellationToken ct)
    {
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20, FileOptions.SequentialScan);
        if (file.Length != bytes) throw new DiscImageException("L'immagine del disco ha una dimensione inattesa.");
        var buffer = new byte[1 << 20];
        for (int i = 0; i < layout.Tracks.Count; i++)
        {
            var t = layout.Tracks[i];
            file.Position = t.AudioStartPosition * 4;
            long remaining = (t.AudioEndPosition - t.AudioStartPosition) * 4;
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            while (remaining > 0)
            {
                ct.ThrowIfCancellationRequested();
                int n = file.Read(buffer, 0, (int)Math.Min(buffer.Length, remaining));
                if (n <= 0) throw new DiscImageException("Lettura dell'immagine del disco interrotta.");
                hash.AppendData(buffer, 0, n);
                remaining -= n;
                progress?.Report(0.5 + 0.5 * file.Position / bytes);
            }
            if (Convert.ToHexStringLower(hash.GetHashAndReset()) != hashes[i])
                throw new DiscImageException($"Traccia {t.Number}: l'immagine del disco non coincide con la Sorgente decodificata (SHA-256 diverso).");
        }
        progress?.Report(1);
    }

    private static void WriteSilence(FileStream file, long samples)
    {
        if (samples <= 0) return;
        Span<byte> zeros = stackalloc byte[4096];
        zeros.Clear();
        long remaining = samples * 4;
        while (remaining > 0)
        {
            int n = (int)Math.Min(zeros.Length, remaining);
            file.Write(zeros[..n]);
            remaining -= n;
        }
    }
}

/// <summary>Sectors for one WRITE(10).</summary>
public sealed record WriteBlock(int Lba, int Sectors, byte[] Data);

/// <summary>Source of the blocks to write, in LBA order; null at the end.</summary>
public interface IWriteBlockSource
{
    WriteBlock? Next(CancellationToken ct);
}

/// <summary>
/// Reads the <see cref="DiscImage"/> on its own thread into a bounded channel (v2 Requirement 9.3): the writer never
/// waits for the disk except when the channel is empty. The first <see cref="Next"/> waits until half of the channel
/// (or the whole image) is ready.
/// </summary>
public sealed class BurnPipeline : IWriteBlockSource, IDisposable
{
    public const int DefaultCapacity = 1024;

    private readonly Channel<WriteBlock> _channel;
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _reader;
    private readonly int _prefill;
    private bool _started;

    public BurnPipeline(DiscImage image, int maxTransferBytes, int capacity = DefaultCapacity)
    {
        var plan = WriteBlockPlanner.Plan(image.FirstLba, image.Sectors, maxTransferBytes).ToList();
        _prefill = Math.Min(capacity / 2, plan.Count);
        _channel = Channel.CreateBounded<WriteBlock>(new BoundedChannelOptions(capacity) { SingleReader = true, SingleWriter = true });
        _reader = Task.Factory.StartNew(() => Produce(image.Path, image.FirstLba, plan), _cts.Token,
                                        TaskCreationOptions.LongRunning, TaskScheduler.Default);
    }

    private void Produce(string path, int firstLba, List<WriteCommand> plan)
    {
        try
        {
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20, FileOptions.SequentialScan);
            foreach (var cmd in plan)
            {
                var data = new byte[cmd.Sectors * WriteBlockPlanner.SectorSize];
                file.Position = (long)(cmd.Lba - firstLba) * WriteBlockPlanner.SectorSize;
                file.ReadExactly(data);
                if (!_channel.Writer.WaitToWriteAsync(_cts.Token).AsTask().GetAwaiter().GetResult()) return;
                _channel.Writer.TryWrite(new WriteBlock(cmd.Lba, cmd.Sectors, data));
            }
            _channel.Writer.TryComplete();
        }
        catch (Exception e)
        {
            _channel.Writer.TryComplete(e);
        }
    }

    /// <exception cref="IOException">The image could not be read.</exception>
    public WriteBlock? Next(CancellationToken ct)
    {
        if (!_started)
        {
            _started = true;
            while (_channel.Reader.Count < _prefill && !_reader.IsCompleted)
            {
                ct.ThrowIfCancellationRequested();
                Thread.Sleep(10);
            }
        }
        try
        {
            if (!_channel.Reader.WaitToReadAsync(ct).AsTask().GetAwaiter().GetResult()) return null;
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            var cause = e is ChannelClosedException { InnerException: { } inner } ? inner : e;
            throw new IOException($"Lettura dell'immagine del disco non riuscita: {cause.Message}", cause);
        }
        return _channel.Reader.TryRead(out var block) ? block : null;
    }

    public void Dispose()
    {
        _cts.Cancel();
        _channel.Writer.TryComplete();
        try { _reader.Wait(TimeSpan.FromSeconds(5)); } catch (AggregateException) { }
        _cts.Dispose();
    }
}
