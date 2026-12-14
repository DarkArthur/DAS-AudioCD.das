using DiscCheck.Core.Burning;
using FluentAssertions;
using FsCheck.Xunit;

namespace DiscCheck.Core.Tests.Burning;

public class BurnPropertyTests
{
    // Feature: disccheck-burn, Property 1: Il Track_Layout di un progetto valido rispetta il Red Book
    // **Validates: Requirements 5.2, 5.6**
    [Property(MaxTest = 100)]
    public bool ValidProject_HasNoErrors_AndRespectsRedBook(int seed)
    {
        var (project, sources) = BurnTestData.ValidProject(seed);
        var result = RedBookValidator.Validate(project, sources, maxLeadOutLba: null);
        if (result.HasErrors || result.Layout is not { } layout) return false;

        return layout.Tracks.Count <= RedBook.MaxTracks
            && layout.Tracks.All(t => t.LengthFrames >= RedBook.MinTrackFrames)
            && layout.Tracks[0].StartLba >= 0
            && layout.Tracks.All(t => t.ExtraIndexes.Select(x => x.Lba).Prepend(t.StartLba)
                                       .Zip(t.ExtraIndexes.Select(x => x.Lba)).All(p => p.First <= p.Second))
            && layout.Tracks.Zip(layout.Tracks.Skip(1)).All(p => p.First.StartLba < (p.Second.Index0Lba ?? p.Second.StartLba));
    }

    // Feature: disccheck-burn, Property 2: Il layout conserva l'audio
    // **Validates: Requirements 4.4, 4.6**
    [Property(MaxTest = 100)]
    public bool Layout_KeepsEveryAudioSample_InOrder(int seed)
    {
        var (project, sources) = BurnTestData.ValidProject(seed);
        var layout = TrackLayoutPlanner.Plan(project, p => sources[p].Samples);

        long expectedPosition = 0, audioInImage = 0, sourceAudio = 0;
        for (int i = 0; i < layout.Tracks.Count; i++)
        {
            var t = layout.Tracks[i];
            var spec = project.Tracks[i];
            long audio = TrackLayoutPlanner.AudioSamples(spec, p => sources[p].Samples);
            sourceAudio += audio;

            // Only the declared silences separate the audio of consecutive tracks (HTOA audio included in the audio).
            if (t.PregapStartPosition != expectedPosition) return false;
            if (t.AudioStartPosition - t.PregapStartPosition != (long)spec.SilencePregapFrames * RedBook.SamplesPerFrame) return false;
            if (t.AudioEndPosition - t.AudioStartPosition != audio) return false;
            if (t.EndPosition - t.AudioEndPosition != (long)spec.SilencePostgapFrames * RedBook.SamplesPerFrame) return false;
            audioInImage += t.AudioEndPosition - t.AudioStartPosition;
            expectedPosition = t.EndPosition;
        }

        return audioInImage == sourceAudio
            && layout.TotalSamples == expectedPosition
            && layout.TailPaddingSamples is >= 0 and < RedBook.SamplesPerFrame
            && (layout.TotalSamples + layout.TailPaddingSamples) % RedBook.SamplesPerFrame == 0
            && layout.TotalFrames == (layout.TotalSamples + layout.TailPaddingSamples) / RedBook.SamplesPerFrame;
    }

    // Feature: disccheck-burn, Property 3: Allineamento al frame
    // **Validates: Requirements 4.5**
    [Property(MaxTest = 100)]
    public bool TrackStart_IsFrameContainingIndex1(int seed)
    {
        var (project, sources) = BurnTestData.ValidProject(seed);
        var layout = TrackLayoutPlanner.Plan(project, p => sources[p].Samples);
        return layout.Tracks.All(t =>
            t.StartLba == t.Index1Position / RedBook.SamplesPerFrame - RedBook.Track1PregapFrames
            && t.AlignmentShiftSamples == t.Index1Position % RedBook.SamplesPerFrame
            && t.ExtraIndexes.All(x => x.ShiftSamples is >= 0 and < RedBook.SamplesPerFrame));
    }

    // Feature: disccheck-burn, Property 8: Validazione di ISRC e MCN
    // **Validates: Requirements 5.2**
    [Property(MaxTest = 100)]
    public bool ValidCodes_AreAccepted_AndOneDigitChange_BreaksMcn(int seed)
    {
        var rnd = new Random(seed);
        var isrc = BurnTestData.RandomIsrc(rnd);
        var mcn = BurnTestData.RandomMcn(rnd);
        int position = rnd.Next(13);
        var changed = mcn.ToCharArray();
        changed[position] = (char)('0' + (changed[position] - '0' + rnd.Next(1, 10)) % 10);

        var dashed = $"{isrc[..2]}-{isrc[2..5]}-{isrc[5..7]}-{isrc[7..]}".ToLowerInvariant();
        return IsrcCode.IsValid(isrc)
            && IsrcCode.TryNormalize(dashed, out var normalized) && normalized == isrc
            && MediaCatalogNumber.IsValid(mcn)
            && !MediaCatalogNumber.IsValid(new string(changed));
    }

    // Feature: disccheck-burn, Property 13: Round-trip del file di progetto
    // **Validates: Requirements 4.7**
    [Property(MaxTest = 100)]
    public void ProjectFile_RoundTrips(int seed)
    {
        var (project, _) = BurnTestData.ValidProject(seed);
        var rnd = new Random(seed);
        project = project with
        {
            Tracks = project.Tracks.Select(t => t with
            {
                Segments = t.Segments.Select(s => s with
                {
                    Source = s.Source with
                    {
                        Sha256 = rnd.Next(2) == 0 ? null : new string('a', 64),
                        // Req. 21.3: a converted Sorgente keeps the original file and the conversion parameters.
                        ConvertedFrom = rnd.Next(3) == 0 ? null : new SourceConversion(
                            $@"C:\src\{seed}\orig\{rnd.Next(1000)}.flac", new string('b', 64), "96.000 Hz, 24 bit, 2 canali",
                            PcmConverter.AlgorithmVersion, rnd.Next(2) == 0 ? "tpdf" : "none", (ulong)rnd.NextInt64(), rnd.Next(100)),
                    },
                }).ToList(),
                Flags = (TrackFlags)rnd.Next(4),
            }).ToList(),
        };

        string json = BurnProjectSerializer.Serialize(project, $@"C:\src\{seed}");
        var withBase = BurnProjectSerializer.Deserialize(json, $@"C:\src\{seed}");
        var withoutBase = BurnProjectSerializer.Deserialize(BurnProjectSerializer.Serialize(project));

        withBase.Should().BeEquivalentTo(project, o => o.WithStrictOrdering());
        withoutBase.Should().BeEquivalentTo(project, o => o.WithStrictOrdering());
        bool converted = project.SourceFiles().Any(s => s.ConvertedFrom is not null);
        json.Should().Contain($"\"schemaVersion\": {(converted ? 2 : 1)}", "a converted Sorgente needs a build that knows the provenance");
    }
}
