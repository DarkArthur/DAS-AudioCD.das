namespace DiscCheck.Core.Burning;

/// <summary>An index ≥ 2 of a track, at the frame that contains its first sample.</summary>
public sealed record LayoutIndex(int Number, int Lba, int ShiftSamples);

/// <summary>
/// A track placed on the disc. Positions are in stereo samples from the start of the disc image (position 0 = LBA -150);
/// LBAs are those of the frames that contain the corresponding sample (v2 Requirement 4.5).
/// </summary>
public sealed record LayoutTrack(
    int Number,
    int? Index0Lba,
    int StartLba,
    int AlignmentShiftSamples,
    IReadOnlyList<LayoutIndex> ExtraIndexes,
    int LengthFrames,
    string? Isrc,
    TrackFlags Flags,
    long PregapStartPosition,
    long AudioStartPosition,
    long Index1Position,
    long AudioEndPosition,
    long EndPosition);

/// <summary>The planned disc (v2 Requirement 7): tracks, lead-out and the silence added to complete the last frame.</summary>
public sealed record TrackLayout(
    IReadOnlyList<LayoutTrack> Tracks,
    int LeadOutLba,
    int TailPaddingSamples,
    long TotalSamples,
    string? Mcn)
{
    /// <summary>Frames from LBA -150 to the lead-out.</summary>
    public int TotalFrames => LeadOutLba + RedBook.Track1PregapFrames;

    public TimeSpan Duration => TimeSpan.FromSeconds(Math.Max(0, LeadOutLba) / (double)RedBook.FramesPerSecond);
}

/// <summary>
/// Places the tracks of a <see cref="BurnProject"/> on the disc as one continuous stream (v2 Requirements 4.4-4.6):
/// no sample is inserted between tracks except the generated silences of the project; each index lies on the frame that
/// contains its first sample; the last frame is completed with silence. The project must be structurally valid
/// (see <see cref="RedBookValidator"/>).
/// </summary>
public static class TrackLayoutPlanner
{
    /// <param name="samplesOf">Total stereo samples of a Sorgente file, by path.</param>
    /// <exception cref="ArgumentException">A segment or an index lies outside its audio.</exception>
    public static TrackLayout Plan(BurnProject project, Func<string, long> samplesOf)
    {
        ArgumentNullException.ThrowIfNull(project);
        ArgumentNullException.ThrowIfNull(samplesOf);

        var placed = new List<(TrackSpec Spec, long PregapStart, long AudioStart, long Index1, long AudioEnd, long End)>();
        long pos = 0;
        foreach (var track in project.Tracks)
        {
            long audio = AudioSamples(track, samplesOf);
            if (track.SilencePregapFrames < 0 || track.SilencePostgapFrames < 0)
                throw new ArgumentException("Generated silences cannot be negative.", nameof(project));
            if (track.Index1OffsetSamples < 0 || track.Index1OffsetSamples >= audio)
                throw new ArgumentException("INDEX 01 must lie inside the track audio.", nameof(project));

            long pregapStart = pos;
            long audioStart = pregapStart + (long)track.SilencePregapFrames * RedBook.SamplesPerFrame;
            long index1 = audioStart + track.Index1OffsetSamples;
            long audioEnd = audioStart + audio;
            long end = audioEnd + (long)track.SilencePostgapFrames * RedBook.SamplesPerFrame;
            placed.Add((track, pregapStart, audioStart, index1, audioEnd, end));
            pos = end;
        }

        long total = pos;
        long frames = (total + RedBook.SamplesPerFrame - 1) / RedBook.SamplesPerFrame;
        int leadOut = (int)frames - RedBook.Track1PregapFrames;
        int tail = (int)(frames * RedBook.SamplesPerFrame - total);

        var tracks = new List<LayoutTrack>(placed.Count);
        for (int i = 0; i < placed.Count; i++)
        {
            var (spec, pregapStart, audioStart, index1, audioEnd, end) = placed[i];
            int startLba = RedBook.Lba(index1);
            int? index0 = pregapStart < index1 && RedBook.Lba(pregapStart) < startLba ? RedBook.Lba(pregapStart) : null;
            var extras = spec.ExtraIndexSamples
                .Select((offset, k) => new LayoutIndex(k + 2, RedBook.Lba(index1 + offset), (int)((index1 + offset) % RedBook.SamplesPerFrame)))
                .ToList();
            tracks.Add(new LayoutTrack(i + 1, index0, startLba, (int)(index1 % RedBook.SamplesPerFrame), extras,
                LengthFrames: 0, spec.Isrc, spec.Flags, pregapStart, audioStart, index1, audioEnd, end));
        }

        for (int i = 0; i < tracks.Count; i++)
        {
            int next = i + 1 < tracks.Count ? tracks[i + 1].Index0Lba ?? tracks[i + 1].StartLba : leadOut;
            tracks[i] = tracks[i] with { LengthFrames = next - tracks[i].StartLba };
        }

        return new TrackLayout(tracks, leadOut, tail, total, project.Mcn);
    }

    /// <summary>Stereo samples of the audio of <paramref name="track"/> (its segments, without generated silence).</summary>
    public static long AudioSamples(TrackSpec track, Func<string, long> samplesOf)
    {
        long sum = 0;
        foreach (var s in track.Segments)
        {
            long fileSamples = samplesOf(s.Source.Path);
            long end = s.EndSample ?? fileSamples;
            if (s.StartSample < 0 || end > fileSamples || end <= s.StartSample)
                throw new ArgumentException($"Segment {s.StartSample}-{end} is outside {s.Source.Path} ({fileSamples} samples).");
            sum += end - s.StartSample;
        }
        return sum;
    }
}
