using System.Text;
using DiscCheck.Core.Burning;
using FluentAssertions;

namespace DiscCheck.Core.Tests.Burning;

public class DiscCodesTests
{
    [Theory]
    [InlineData("US-RC1-76-07839", "USRC17607839")]
    [InlineData("gb aaa 00 00001", "GBAAA0000001")]
    public void Isrc_IsNormalized(string input, string expected)
    {
        IsrcCode.TryNormalize(input, out var n).Should().BeTrue();
        n.Should().Be(expected);
    }

    [Theory]
    [InlineData("1SRC17607839")]   // country must be letters
    [InlineData("USRC1760783")]    // 11 characters
    [InlineData("USRC17607A39")]   // designation must be digits
    [InlineData("")]
    public void Isrc_InvalidIsRejected(string input) => IsrcCode.IsValid(input).Should().BeFalse();

    [Fact]
    public void Mcn_AcceptsEan13AndUpcA()
    {
        MediaCatalogNumber.IsValid("4006381333931").Should().BeTrue();
        MediaCatalogNumber.TryNormalize("036000291452", out var upc).Should().BeTrue();
        upc.Should().Be("0036000291452");
        MediaCatalogNumber.IsValid("4006381333932").Should().BeFalse();
    }
}

public class TrackLayoutPlannerTests
{
    private static readonly PcmFormat Cd = PcmFormat.CdAudio;

    private static (BurnProject, Dictionary<string, SourceInfo>) TwoTracks(long len1, long len2, int pregap2 = 0, long index1Offset1 = 0)
    {
        var sources = new Dictionary<string, SourceInfo>
        {
            ["a.wav"] = new("a.wav", len1, Cd),
            ["b.wav"] = new("b.wav", len2, Cd),
        };
        var project = new BurnProject
        {
            Tracks =
            [
                new TrackSpec { Segments = [new SourceSegment(new SourceRef("a.wav", null))], SilencePregapFrames = 150, Index1OffsetSamples = index1Offset1 },
                new TrackSpec { Segments = [new SourceSegment(new SourceRef("b.wav", null))], SilencePregapFrames = pregap2 },
            ],
        };
        return (project, sources);
    }

    [Fact]
    public void GaplessTracks_StartInTheFrameOfTheirFirstSample()
    {
        var (project, sources) = TwoTracks(588 * 400 + 100, 588 * 400);
        var layout = TrackLayoutPlanner.Plan(project, p => sources[p].Samples);

        layout.Tracks[0].StartLba.Should().Be(0);
        layout.Tracks[1].StartLba.Should().Be(400);
        layout.Tracks[1].AlignmentShiftSamples.Should().Be(100);
        layout.Tracks[1].Index0Lba.Should().BeNull();
        layout.TailPaddingSamples.Should().Be(588 - 100);
        layout.LeadOutLba.Should().Be(801);
        layout.Tracks[0].LengthFrames.Should().Be(400);
        layout.Tracks[1].LengthFrames.Should().Be(401);
    }

    [Fact]
    public void SilencePregap_GivesIndex0()
    {
        var (project, sources) = TwoTracks(588 * 400, 588 * 400, pregap2: 75);
        var layout = TrackLayoutPlanner.Plan(project, p => sources[p].Samples);

        layout.Tracks[1].Index0Lba.Should().Be(400);
        layout.Tracks[1].StartLba.Should().Be(475);
        layout.Tracks[0].LengthFrames.Should().Be(400);
    }

    [Fact]
    public void HiddenTrackOneAudio_MovesIndex1AndIsReported()
    {
        var (project, sources) = TwoTracks(588 * 1000, 588 * 400, index1Offset1: 588 * 300);
        var result = RedBookValidator.Validate(project, sources, null);

        result.Layout!.Tracks[0].Index0Lba.Should().Be(-150);
        result.Layout.Tracks[0].StartLba.Should().Be(300);
        result.HasErrors.Should().BeFalse();
        result.Warnings.Select(w => w.RuleId).Should().Contain(RedBookValidator.RuleHtoa);
    }
}

public class RedBookValidatorTests
{
    private static (BurnProject Project, Dictionary<string, SourceInfo> Sources) Valid() => BurnTestData.ValidProject(42, allowExtras: false);

    private static IEnumerable<string> Errors(BurnProject p, IReadOnlyDictionary<string, SourceInfo> s, int? max = null) =>
        RedBookValidator.Validate(p, s, max).Errors.Select(e => e.RuleId);

    [Fact]
    public void ShortTrack_IsAnError()
    {
        var sources = new Dictionary<string, SourceInfo> { ["a.wav"] = new("a.wav", 588 * 299, PcmFormat.CdAudio) };
        var project = new BurnProject { Tracks = [new TrackSpec { Segments = [new(new SourceRef("a.wav", null))], SilencePregapFrames = 150 }] };
        Errors(project, sources).Should().Contain(RedBookValidator.RuleMinTrack);
    }

    [Fact]
    public void MissingTrackOnePregap_IsAnError()
    {
        var (p, s) = Valid();
        var tracks = p.Tracks.ToList();
        tracks[0] = tracks[0] with { SilencePregapFrames = 100, Index1OffsetSamples = 0 };
        Errors(p with { Tracks = tracks }, s).Should().Contain(RedBookValidator.RulePregap1);
    }

    [Fact]
    public void WrongFormat_MissingFile_AndBadCodes_AreErrors()
    {
        var (p, s) = Valid();
        var path = p.Tracks[0].Segments[0].Source.Path;
        var badFormat = new Dictionary<string, SourceInfo>(s) { [path] = s[path] with { Format = new PcmFormat(48000, 2, 24) } };
        Errors(p, badFormat).Should().Contain(RedBookValidator.RuleFormat);

        var missing = new Dictionary<string, SourceInfo>(s);
        missing.Remove(path);
        Errors(p, missing).Should().Contain(RedBookValidator.RuleSource);

        var tracks = p.Tracks.ToList();
        tracks[0] = tracks[0] with { Isrc = "XX", Text = new CdTextFields(Title: "東京") };
        Errors(p with { Mcn = "1234567890123", Tracks = tracks }, s).Should()
            .Contain([RedBookValidator.RuleMcn, RedBookValidator.RuleIsrc, RedBookValidator.RuleCdText]);
    }

    [Fact]
    public void OverCapacity_IsAnError()
    {
        var (p, s) = Valid();
        var layout = RedBookValidator.Validate(p, s, null).Layout!;
        Errors(p, s, layout.LeadOutLba - 1).Should().Contain(RedBookValidator.RuleCapacity);
        Errors(p, s, layout.LeadOutLba).Should().NotContain(RedBookValidator.RuleCapacity);
    }

    [Fact]
    public void TooManyTracks_IsAnError()
    {
        var (p, s) = Valid();
        var many = Enumerable.Repeat(p.Tracks[^1], 100).ToList();
        many[0] = p.Tracks[0];
        Errors(p with { Tracks = many }, s).Should().Contain(RedBookValidator.RuleMaxTracks);
    }
}

public class BurnProjectSerializerTests
{
    [Fact]
    public void PathsUnderTheProjectFolder_AreStoredRelative()
    {
        var project = new BurnProject
        {
            Tracks = [new TrackSpec { Segments = [new(new SourceRef(@"C:\album\audio\01.flac", "ab"))] }],
        };
        var json = BurnProjectSerializer.Serialize(project, @"C:\album");
        json.Should().Contain(@"audio\\01.flac").And.NotContain(@"C:\\album");
        json.Should().Contain("\"schemaVersion\": 1");

        BurnProjectSerializer.Deserialize(json, @"D:\moved").Tracks[0].Segments[0].Source.Path.Should().Be(@"D:\moved\audio\01.flac");
    }

    [Fact]
    public void NewerSchemaOrMalformed_IsRejected()
    {
        var act1 = () => BurnProjectSerializer.Deserialize("""{"schemaVersion": 99, "tracks": []}""");
        act1.Should().Throw<BurnProjectFormatException>().WithMessage("*99*");
        var act2 = () => BurnProjectSerializer.Deserialize("{");
        act2.Should().Throw<BurnProjectFormatException>();
    }
}

public class CueSheetTests
{
    private const string Album = """
        REM GENRE Jazz
        CATALOG 4006381333931
        PERFORMER "Quartetto"
        TITLE "Album di prova"
        FILE "disc.wav" WAVE
          TRACK 01 AUDIO
            TITLE "Uno"
            ISRC USRC17607839
            FLAGS DCP
            INDEX 00 00:00:00
            INDEX 01 00:10:00
          TRACK 02 AUDIO
            TITLE "Due"
            INDEX 00 05:00:00
            INDEX 01 05:02:00
            INDEX 02 06:00:00
          TRACK 03 AUDIO
            PREGAP 00:01:00
            INDEX 01 08:00:00
            POSTGAP 00:02:00
        """;

    private const long Second = 75 * 588;

    [Fact]
    public void Parse_ReadsDiscAndTrackFields()
    {
        var cue = CueSheet.Parse(Album);
        cue.Catalog.Should().Be("4006381333931");
        cue.DiscText!.Title.Should().Be("Album di prova");
        cue.DiscText.Performer.Should().Be("Quartetto");
        cue.Tracks.Should().HaveCount(3);
        cue.Tracks[0].Isrc.Should().Be("USRC17607839");
        cue.Tracks[0].Flags.Should().Be(TrackFlags.CopyPermitted);
        cue.Tracks[2].PregapFrames.Should().Be(75);
        cue.Tracks[2].PostgapFrames.Should().Be(150);
    }

    [Fact]
    public void ToProject_SplitsTheFileAtTheFirstIndexOfEachTrack()
    {
        var project = CueSheet.ToProject(CueSheet.Parse(Album), n => @"C:\cd\" + n, _ => 600 * Second);

        project.Mcn.Should().Be("4006381333931");
        project.Name.Should().Be("Album di prova");
        var t = project.Tracks;
        t[0].SilencePregapFrames.Should().Be(150);
        t[0].Index1OffsetSamples.Should().Be(10 * Second); // HTOA
        t[0].Segments.Single().Should().Be(new SourceSegment(new SourceRef(@"C:\cd\disc.wav", null), 0, 300 * Second));
        t[1].Index1OffsetSamples.Should().Be(2 * Second);
        t[1].ExtraIndexSamples.Should().Equal(58 * Second);
        t[1].Segments.Single().EndSample.Should().Be(480 * Second);
        t[2].SilencePregapFrames.Should().Be(75);
        t[2].SilencePostgapFrames.Should().Be(150);
        t[2].Segments.Single().Should().Be(new SourceSegment(new SourceRef(@"C:\cd\disc.wav", null), 480 * Second, null));
        t[1].Text!.Title.Should().Be("Due");
    }

    [Fact]
    public void ToProject_TracksSpanFiles()
    {
        const string cue = """
            FILE "a.wav" WAVE
              TRACK 01 AUDIO
                INDEX 01 00:00:00
              TRACK 02 AUDIO
                INDEX 00 01:00:00
            FILE "b.wav" WAVE
                INDEX 01 00:00:00
            """;
        var project = CueSheet.ToProject(CueSheet.Parse(cue), n => n, n => n == "a.wav" ? 62 * Second : 100 * Second);

        project.Tracks[0].Segments.Single().EndSample.Should().Be(60 * Second);
        project.Tracks[1].Segments.Should().HaveCount(2);
        project.Tracks[1].Segments[0].Should().Be(new SourceSegment(new SourceRef("a.wav", null), 60 * Second, null));
        project.Tracks[1].Index1OffsetSamples.Should().Be(2 * Second);
    }

    [Theory]
    [InlineData("FILE \"a.bin\" BINARY\n TRACK 01 MODE1/2352\n INDEX 01 00:00:00", "MODE1/2352")]
    [InlineData("TRACK 01 AUDIO", "TRACK prima di FILE")]
    [InlineData("FILE \"a.wav\" WAVE\n TRACK 01 AUDIO\n INDEX 01 00:61:00", "00:61:00")]
    [InlineData("REM solo commenti", "non contiene tracce")]
    public void Parse_RejectsUnsupportedSheets(string text, string message)
    {
        var act = () => CueSheet.Parse(text);
        act.Should().Throw<CueSheetException>().WithMessage($"*{message}*");
    }

    [Fact]
    public void Decode_FallsBackToLatin1()
    {
        CueSheet.Decode(Encoding.UTF8.GetBytes("TITLE \"Caffè\"")).Should().Be("TITLE \"Caffè\"");
        CueSheet.Decode(Encoding.Latin1.GetBytes("TITLE \"Caffè\"")).Should().Be("TITLE \"Caffè\"");
        CueSheet.Decode([0xEF, 0xBB, 0xBF, (byte)'A']).Should().Be("A");
    }
}

public class DriveOperationGateTests
{
    [Fact]
    public void SecondOperationOnTheSameDrive_IsRefusedUntilRelease()
    {
        var gate = new DriveOperationGate();
        var lease = gate.TryAcquire('k', "Scansione");
        lease.Should().NotBeNull();
        gate.TryAcquire('K', "Verifica").Should().BeNull();
        gate.BusyMessage('K').Should().Contain("Scansione");
        gate.TryAcquire('E', "Verifica").Should().NotBeNull();

        lease!.Dispose();
        lease.Dispose();
        gate.BusyWith('K').Should().BeNull();
        gate.TryAcquire('K', "Verifica").Should().NotBeNull();
    }
}
