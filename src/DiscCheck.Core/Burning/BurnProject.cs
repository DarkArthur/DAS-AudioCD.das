namespace DiscCheck.Core.Burning;

/// <summary>Red Book constants and disc position helpers (v2 Requirement 5).</summary>
public static class RedBook
{
    /// <summary>Stereo samples per CD frame (sector): 2.352 bytes / 4.</summary>
    public const int SamplesPerFrame = 588;
    public const int FramesPerSecond = 75;

    /// <summary>Mandatory pregap of track 1: LBA -150 to -1 (2 seconds).</summary>
    public const int Track1PregapFrames = 150;

    public const int MinTrackFrames = 4 * FramesPerSecond;
    public const int MaxTracks = 99;
    public const int MaxIndex = 99;
    public const int Frames74Minutes = 74 * 60 * FramesPerSecond;

    /// <summary>LBA of the frame that contains disc position <paramref name="samplePosition"/> (position 0 = LBA -150).</summary>
    public static int Lba(long samplePosition) => (int)(samplePosition / SamplesPerFrame) - Track1PregapFrames;
}

/// <summary>Track control flags written in the CTL field (v2 Requirement 4.2, 7.2).</summary>
[Flags]
public enum TrackFlags
{
    None = 0,
    PreEmphasis = 1,
    CopyPermitted = 2,
}

/// <summary>
/// A Sorgente file and the SHA-256 recorded when it was added to the project (v2 Requirement 4.7). A file produced by the
/// conversion of v2 Requirement 21 carries where it comes from in <see cref="ConvertedFrom"/>.
/// </summary>
public sealed record SourceRef(string Path, string? Sha256, SourceConversion? ConvertedFrom = null);

/// <summary>
/// Provenance of a converted Sorgente file (v2 Requirement 21.3): the original file with its SHA-256 and format, and the
/// parameters that make the conversion repeatable bit for bit (algorithm version, dither and seed).
/// </summary>
/// <param name="Dither">"tpdf" or "none".</param>
/// <param name="ClippedSamples">Samples limited to full scale by the conversion (Req. 21.7).</param>
public sealed record SourceConversion(string Path, string Sha256, string Format, string Algorithm, string Dither, ulong Seed,
                                      long ClippedSamples);

/// <summary>
/// A range of stereo samples of one Sorgente file. <see cref="EndSample"/> is exclusive; null means "to the end of the file".
/// </summary>
public sealed record SourceSegment(SourceRef Source, long StartSample = 0, long? EndSample = null);

/// <summary>CD-Text fields of the disc or of a track (v2 Requirement 8.1). Encoded in B5.</summary>
public sealed record CdTextFields(
    string? Title = null,
    string? Performer = null,
    string? Songwriter = null,
    string? Composer = null,
    string? Arranger = null,
    string? Message = null)
{
    public IEnumerable<(string Field, string Value)> NonEmpty()
    {
        if (!string.IsNullOrEmpty(Title)) yield return ("titolo", Title);
        if (!string.IsNullOrEmpty(Performer)) yield return ("interprete", Performer);
        if (!string.IsNullOrEmpty(Songwriter)) yield return ("autore", Songwriter);
        if (!string.IsNullOrEmpty(Composer)) yield return ("compositore", Composer);
        if (!string.IsNullOrEmpty(Arranger)) yield return ("arrangiatore", Arranger);
        if (!string.IsNullOrEmpty(Message)) yield return ("messaggio", Message);
    }
}

/// <summary>
/// One track of a <see cref="BurnProject"/> (v2 Requirement 4.2). The audio of the track is the concatenation of
/// <see cref="Segments"/>; generated silence can be added before it (<see cref="SilencePregapFrames"/>, index 0) and after it
/// (<see cref="SilencePostgapFrames"/>). Audio before INDEX 01 inside the segments (<see cref="Index1OffsetSamples"/>) is an
/// audio pregap: on track 1 it is HTOA.
/// </summary>
public sealed record TrackSpec
{
    public IReadOnlyList<SourceSegment> Segments { get; init; } = [];

    /// <summary>Generated silence before the track audio, in CD frames (CUE PREGAP or user pause).</summary>
    public int SilencePregapFrames { get; init; }

    /// <summary>Samples of the track audio that come before INDEX 01 (CUE INDEX 00 inside the file).</summary>
    public long Index1OffsetSamples { get; init; }

    /// <summary>Indices 2, 3, … as sample offsets from INDEX 01, strictly increasing.</summary>
    public IReadOnlyList<long> ExtraIndexSamples { get; init; } = [];

    /// <summary>Generated silence after the track audio, in CD frames (CUE POSTGAP).</summary>
    public int SilencePostgapFrames { get; init; }

    public string? Isrc { get; init; }
    public TrackFlags Flags { get; init; }
    public CdTextFields? Text { get; init; }
}

/// <summary>A burning project (v2 Requirement 4). Immutable; edited by creating modified copies.</summary>
public sealed record BurnProject
{
    /// <summary>Highest file version this build reads: 2 adds <see cref="SourceRef.ConvertedFrom"/>.</summary>
    public const int CurrentSchemaVersion = 2;

    /// <summary>
    /// Version the project is written with: 2 when a Sorgente file was converted, so that a build that does not know the
    /// provenance refuses the file instead of dropping it on save; 1 otherwise, readable by every v2 build.
    /// </summary>
    public int SchemaVersion => Tracks.Any(t => t.Segments.Any(s => s.Source.ConvertedFrom is not null)) ? 2 : 1;
    public string? Name { get; init; }

    /// <summary>Media Catalog Number (UPC/EAN-13), normalized to 13 digits, or null.</summary>
    public string? Mcn { get; init; }

    public CdTextFields? DiscText { get; init; }
    public IReadOnlyList<TrackSpec> Tracks { get; init; } = [];

    /// <summary>Distinct Sorgente files in order of first use.</summary>
    public IReadOnlyList<SourceRef> SourceFiles() =>
        Tracks.SelectMany(t => t.Segments).Select(s => s.Source)
              .DistinctBy(s => s.Path, StringComparer.OrdinalIgnoreCase).ToList();
}
