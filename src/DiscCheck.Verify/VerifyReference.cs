using System.Runtime.InteropServices;
using DiscCheck.Core;

namespace DiscCheck.Verify;

/// <summary>
/// The reference a disc is compared with: one PCM block per audio track of the disc, in TOC order. The v1 verification
/// uses the Sorgente files (<see cref="SourceFilesReference"/>); the verification after a Burn_Job uses the Disc_Image that
/// was written (<see cref="DiscImageReference"/>, v2 design decision 4).
/// </summary>
public interface IVerifyReference
{
    /// <summary>Number of reference tracks; checked before any file is opened (Requirement 14.4 order of the pre-checks).</summary>
    /// <exception cref="SourceFileException">The reference cannot be read.</exception>
    int TrackCount();

    /// <summary>Stereo frames of each reference track, in order.</summary>
    /// <exception cref="SourceFileException">The reference cannot be read.</exception>
    IReadOnlyList<long> TrackFrames();

    /// <summary>Interleaved L,R 16-bit samples of track <paramref name="index"/> (0-based).</summary>
    /// <exception cref="SourceFileException">The reference cannot be read.</exception>
    short[] ReadTrack(int index);

    /// <summary>Message for a disc whose number of audio tracks differs from the reference.</summary>
    string TrackCountMismatch(int discTracks, int referenceTracks);
}

/// <summary>The Sorgente of the v1 verification: a folder of FLAC/WAV files or a CUE sheet (Requirement 14.2).</summary>
public sealed class SourceFilesReference(SourceReader reader, string sourcePath) : IVerifyReference
{
    private IReadOnlyList<string>? _files;

    private IReadOnlyList<string> Files => _files ??= reader.ResolveFiles(sourcePath);

    public int TrackCount() => Files.Count;

    public IReadOnlyList<long> TrackFrames()
    {
        var frames = new List<long>(Files.Count);
        foreach (var file in Files)
        {
            using var stream = reader.Open(file);
            frames.Add(stream.TotalFrames);
        }
        return frames;
    }

    public short[] ReadTrack(int index) => reader.ReadAll(Files[index]);

    public string TrackCountMismatch(int discTracks, int referenceTracks) =>
        $"Il numero di tracce del Disco ({discTracks}) è diverso dal numero di file della Sorgente ({referenceTracks}).";
}

/// <summary>
/// The Disc_Image of a Burn_Job (raw CD-DA from <paramref name="firstLba"/>, 2.352 bytes per sector): the reference of
/// track n is the image from its INDEX 01 to the INDEX 01 of the next track, or to the lead-out, exactly what READ CD
/// returns for that TOC entry. <paramref name="trackStartLbas"/> and <paramref name="leadOutLba"/> are the TOC expected
/// from the layout; <see cref="TocDifference"/> compares them with the TOC read from the disc.
/// </summary>
public sealed class DiscImageReference(string path, int firstLba, IReadOnlyList<int> trackStartLbas, int leadOutLba) : IVerifyReference
{
    private const int SectorBytes = AudioExtractor.FramesPerSector * 4;

    public IReadOnlyList<int> TrackStartLbas { get; } = trackStartLbas;
    public int LeadOutLba { get; } = leadOutLba;

    /// <summary>Why the TOC read from the disc is not the TOC of the layout (v2 Requirement 7.5), or null when equal.</summary>
    public string? TocDifference(Toc toc)
    {
        var audio = toc.Tracks.Where(t => t.IsAudio).ToList();
        if (audio.Count != TrackStartLbas.Count || audio.Count != toc.Tracks.Count)
            return $"La TOC del disco ha {toc.Tracks.Count} tracce ({audio.Count} audio), il progetto ne prevede {TrackStartLbas.Count}.";
        for (int i = 0; i < audio.Count; i++)
        {
            if (audio[i].StartLba != TrackStartLbas[i])
                return $"Traccia {i + 1}: inizio sul disco all'LBA {audio[i].StartLba}, previsto all'LBA {TrackStartLbas[i]}.";
        }
        return toc.LeadOutLba == LeadOutLba
            ? null
            : $"Lead-out sul disco all'LBA {toc.LeadOutLba}, previsto all'LBA {LeadOutLba}.";
    }

    public int TrackCount() => TrackStartLbas.Count;

    private int EndLba(int index) => index + 1 < TrackStartLbas.Count ? TrackStartLbas[index + 1] : LeadOutLba;

    public IReadOnlyList<long> TrackFrames() =>
        TrackStartLbas.Select((start, i) => (long)(EndLba(i) - start) * AudioExtractor.FramesPerSector).ToList();

    public short[] ReadTrack(int index)
    {
        int sectors = EndLba(index) - TrackStartLbas[index];
        var pcm = new short[(long)sectors * AudioExtractor.FramesPerSector * 2];
        try
        {
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20, FileOptions.SequentialScan);
            file.Position = (long)(TrackStartLbas[index] - firstLba) * SectorBytes;
            file.ReadExactly(MemoryMarshal.AsBytes(pcm.AsSpan()));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            throw new SourceFileException(path, SourceFileFailure.Unreadable, "immagine del disco", e);
        }
        if (!BitConverter.IsLittleEndian)
        {
            for (int i = 0; i < pcm.Length; i++) pcm[i] = System.Buffers.Binary.BinaryPrimitives.ReverseEndianness(pcm[i]);
        }
        return pcm;
    }

    public string TrackCountMismatch(int discTracks, int referenceTracks) =>
        $"Il numero di tracce del Disco ({discTracks}) è diverso da quello del progetto masterizzato ({referenceTracks}).";
}
