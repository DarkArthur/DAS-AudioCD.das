using DiscCheck.Core.Burning;
using FluentAssertions;
using FsCheck.Xunit;

namespace DiscCheck.Core.Tests.Burning;

public class CueSheetBuilderTests
{
    private static TrackLayout Layout(int seed)
    {
        var (project, sources) = BurnTestData.ValidProject(seed);
        return TrackLayoutPlanner.Plan(project, p => sources[p].Samples);
    }

    private static IEnumerable<byte[]> Entries(byte[] cue) => cue.Chunk(CueSheetBuilder.EntrySize);

    // Feature: disccheck-burn, Property 4: Round-trip Cue_Sheet → TOC
    // **Validates: Requirements 7.1, 7.5**
    [Property(MaxTest = 100)]
    public bool CueSheet_GivesTheTocOfTheLayout(int seed)
    {
        var layout = Layout(seed);
        var cue = CueSheetBuilder.Build(layout);
        var toc = CueSheetBuilder.ExpectedToc(cue);

        bool positions = Entries(cue).Where(e => (e[0] & 0x0F) == 0x01 && e[1] != 0).All(e =>
        {
            int lba = (e[5] * 60 + e[6]) * 75 + e[7] - 150; // absolute time in binary
            int track = e[1] == CueSheetBuilder.LeadOutTrack ? -1 : CueSheetBuilder.FromBcd(e[1]);
            int index = CueSheetBuilder.FromBcd(e[2]);
            if (track == -1) return lba == layout.LeadOutLba;
            var t = layout.Tracks[track - 1];
            return index switch
            {
                0 => t.Index0Lba == lba,
                1 => t.StartLba == lba,
                _ => t.ExtraIndexes.Any(x => x.Number == index && x.Lba == lba),
            };
        });

        return toc.LeadOutLba == layout.LeadOutLba
            && toc.Tracks.Select(t => (t.Number, t.StartLba)).SequenceEqual(layout.Tracks.Select(t => (t.Number, t.StartLba)))
            && positions;
    }

    // Feature: disccheck-burn, Property 5: Flag CTL coerenti
    // **Validates: Requirements 7.2**
    [Property(MaxTest = 100)]
    public bool CtlBits_EncodeTheTrackFlags(int seed)
    {
        var rnd = new Random(seed);
        var layout = Layout(seed);
        layout = layout with { Tracks = layout.Tracks.Select(t => t with { Flags = (TrackFlags)rnd.Next(4) }).ToList() };
        var cue = CueSheetBuilder.Build(layout);

        return layout.Tracks.All(t =>
        {
            var mine = Entries(cue).Where(e => e[1] == CueSheetBuilder.ToBcd(t.Number) && (e[0] & 0x0F) is 0x01 or 0x03).ToList();
            return mine.Count > 0 && mine.All(e => CueSheetBuilder.FlagsOf(e[0]) == t.Flags);
        });
    }

    // Feature: disccheck-burn, Property 10: Piano dei WRITE
    // **Validates: Requirements 6.2, 7.4**
    [Property(MaxTest = 100)]
    public bool WritePlan_IsContiguous_AndWithinTheTransferLimit(int firstRaw, ushort sectorsRaw, int maxRaw)
    {
        int first = firstRaw % 400_000 - 150;
        int sectors = sectorsRaw;
        int max = 2352 + Math.Abs(maxRaw % 200_000);
        var plan = WriteBlockPlanner.Plan(first, sectors, max).ToList();

        int expected = first;
        foreach (var c in plan)
        {
            if (c.Lba != expected || c.Sectors <= 0 || c.Sectors * 2352 > max || c.Sectors > 27) return false;
            expected += c.Sectors;
        }
        return expected == first + sectors;
    }

    [Fact]
    public void TwoTrackDisc_HasTheExpectedEntries()
    {
        var sources = new Dictionary<string, SourceInfo>
        {
            ["a.wav"] = new("a.wav", 588 * 400, PcmFormat.CdAudio),
            ["b.wav"] = new("b.wav", 588 * 400 + 10, PcmFormat.CdAudio),
        };
        var project = new BurnProject
        {
            Mcn = "4006381333931",
            Tracks =
            [
                new TrackSpec { Segments = [new(new SourceRef("a.wav", null))], SilencePregapFrames = 150, Isrc = "USRC17607839" },
                new TrackSpec { Segments = [new(new SourceRef("b.wav", null))], SilencePregapFrames = 75, Flags = TrackFlags.CopyPermitted },
            ],
        };
        var layout = TrackLayoutPlanner.Plan(project, p => sources[p].Samples);
        var e = Entries(CueSheetBuilder.Build(layout)).ToList();

        e.Should().HaveCount(10);
        e[0].Should().Equal(0x02, (byte)'4', (byte)'0', (byte)'0', (byte)'6', (byte)'3', (byte)'8', (byte)'1');
        e[1].Should().Equal(0x02, (byte)'3', (byte)'3', (byte)'3', (byte)'9', (byte)'3', (byte)'1', 0);
        e[2].Should().Equal(0x01, 0x00, 0x00, 0x01, 0x00, 0x00, 0x00, 0x00);             // lead-in
        e[3].Should().Equal(0x03, 0x01, (byte)'U', (byte)'S', (byte)'R', (byte)'C', (byte)'1', (byte)'7'); // ISRC
        e[4].Should().Equal(0x03, 0x01, (byte)'6', (byte)'0', (byte)'7', (byte)'8', (byte)'3', (byte)'9');
        e[5].Should().Equal(0x01, 0x01, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00);             // track 1 index 0, 00:00:00
        e[6].Should().Equal(0x01, 0x01, 0x01, 0x00, 0x00, 0x00, 0x02, 0x00);             // track 1 index 1, 00:02:00
        e[7].Should().Equal(0x21, 0x02, 0x00, 0x00, 0x00, 0x00, 0x07, 25);               // track 2 index 0, LBA 400 = 00:07:25
        e[8].Should().Equal(0x21, 0x02, 0x01, 0x00, 0x00, 0x00, 0x08, 25);               // track 2 index 1, LBA 475 = 00:08:25
        e[9].Should().Equal(0x21, 0xAA, 0x01, 0x01, 0x00, 0x00, 13, 51);                 // lead-out, LBA 876 = 00:13:51
    }

    [Fact]
    public void LeadOutMsf_IsBinary()
    {
        // LBA 876 + 150 = 1026 frames = 00:13:51.
        var sources = new Dictionary<string, SourceInfo> { ["a.wav"] = new("a.wav", 588 * 876, PcmFormat.CdAudio) };
        var project = new BurnProject { Tracks = [new TrackSpec { Segments = [new(new SourceRef("a.wav", null))], SilencePregapFrames = 150 }] };
        var cue = CueSheetBuilder.Build(TrackLayoutPlanner.Plan(project, p => sources[p].Samples));
        Entries(cue).Last().Should().Equal(0x01, 0xAA, 0x01, 0x01, 0x00, 0x00, 13, 51);
    }

    [Fact]
    public void AbsoluteTime_IsBinary_AsTheDriveReadsIt()
    {
        // Burn_Job of 2026-12-14 on the DH16AFSH: track 2 at LBA 32404 must be sent as 07:14:04 (binary 7, 14, 4).
        // Sent in BCD (0x07, 0x14, 0x04) the drive put it at 07:20:04 = LBA 32854, and the lead-out 34:05:70 at 52:05:112.
        var sources = new Dictionary<string, SourceInfo>
        {
            ["a.wav"] = new("a.wav", 588L * 32404, PcmFormat.CdAudio),
            ["b.wav"] = new("b.wav", 588L * (153295 - 32404), PcmFormat.CdAudio),
        };
        var project = new BurnProject
        {
            Tracks =
            [
                new TrackSpec { Segments = [new(new SourceRef("a.wav", null))], SilencePregapFrames = 150 },
                new TrackSpec { Segments = [new(new SourceRef("b.wav", null))] },
            ],
        };
        var cue = CueSheetBuilder.Build(TrackLayoutPlanner.Plan(project, p => sources[p].Samples));

        Entries(cue).Should().ContainEquivalentOf(new byte[] { 0x01, 0x02, 0x01, 0x00, 0x00, 7, 14, 4 });
        Entries(cue).Last().Should().Equal(0x01, 0xAA, 0x01, 0x01, 0x00, 34, 5, 70);
        CueSheetBuilder.ExpectedToc(cue).Tracks[1].StartLba.Should().Be(32404);
    }

    [Fact]
    public void WithCdText_LeadInAnnouncesIt() =>
        Entries(CueSheetBuilder.Build(Layout(1), withCdText: true)).First(e => e[1] == 0 && (e[0] & 0x0F) == 1)[3].Should().Be(0x41);
}
