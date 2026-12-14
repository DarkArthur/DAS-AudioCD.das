using System.Text;
using DiscCheck.Burn;
using DiscCheck.Core;
using DiscCheck.Core.Burning;
using FluentAssertions;
using NSubstitute;

namespace DiscCheck.Scsi.Tests;

/// <summary>Project creation from a folder or a CUE sheet and Sorgente checks (v2 B1, task 1.7).</summary>
public sealed class ProjectImporterTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "disccheck-burn-" + Guid.NewGuid().ToString("N"));
    private readonly SourceProbe _probe = new(Substitute.For<IFlacDecoder>());

    public ProjectImporterTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        if (Directory.Exists(_dir)) Directory.Delete(_dir, true);
    }

    private string Wav(string name, int frames, int sampleRate = 44100, short bits = 16)
    {
        var path = Path.Combine(_dir, name);
        int blockAlign = 2 * bits / 8;
        int dataBytes = frames * blockAlign;
        using var w = new BinaryWriter(File.Create(path));
        w.Write(Encoding.ASCII.GetBytes("RIFF"));
        w.Write(36 + dataBytes);
        w.Write(Encoding.ASCII.GetBytes("WAVEfmt "));
        w.Write(16);
        w.Write((short)1);
        w.Write((short)2);
        w.Write(sampleRate);
        w.Write(sampleRate * blockAlign);
        w.Write((short)blockAlign);
        w.Write(bits);
        w.Write(Encoding.ASCII.GetBytes("data"));
        w.Write(dataBytes);
        var rnd = new Random(name.GetHashCode());
        var bytes = new byte[dataBytes];
        rnd.NextBytes(bytes);
        w.Write(bytes);
        return path;
    }

    [Fact]
    public void FromFolder_OrdersFilesAlphabetically_AndAddsTrackOnePregap()
    {
        Wav("02 b.wav", 588 * 310);
        Wav("01 a.wav", 588 * 320);
        File.WriteAllText(Path.Combine(_dir, "note.txt"), "x");

        var project = new ProjectImporter(_probe).FromFolder(_dir);

        project.Tracks.Select(t => Path.GetFileName(t.Segments[0].Source.Path)).Should().Equal("01 a.wav", "02 b.wav");
        project.Tracks.Select(t => t.SilencePregapFrames).Should().Equal(150, 0);
        project.Tracks[0].Text!.Title.Should().Be("01 a");
        project.Tracks.Should().OnlyContain(t => t.Segments[0].Source.Sha256!.Length == 64);

        var sources = _probe.InspectAll(project);
        sources.Values.Should().OnlyContain(s => s.IsCdAudio);
        RedBookValidator.Validate(project, sources, null).HasErrors.Should().BeFalse();
    }

    [Fact]
    public void FromCue_UsesFileLengths()
    {
        Wav("album.wav", 588 * 1000);
        File.WriteAllText(Path.Combine(_dir, "album.cue"), """
            TITLE "Disco"
            FILE "album.wav" WAVE
              TRACK 01 AUDIO
                INDEX 01 00:00:00
              TRACK 02 AUDIO
                INDEX 01 00:06:00
            """, Encoding.Latin1);

        var project = new ProjectImporter(_probe).FromCue(Path.Combine(_dir, "album.cue"));

        project.Name.Should().Be("Disco");
        project.Tracks[1].Segments[0].StartSample.Should().Be(6 * 75 * 588);
        project.Tracks[1].Segments[0].EndSample.Should().BeNull();
        var layout = RedBookValidator.Validate(project, _probe.InspectAll(project), null).Layout!;
        layout.LeadOutLba.Should().Be(1000);
    }

    [Fact]
    public void FromCue_MissingFile_IsACueSheetError()
    {
        File.WriteAllText(Path.Combine(_dir, "x.cue"), "FILE \"none.wav\" WAVE\n TRACK 01 AUDIO\n INDEX 01 00:00:00");
        var act = () => new ProjectImporter(_probe).FromCue(Path.Combine(_dir, "x.cue"));
        act.Should().Throw<CueSheetException>().WithMessage("*none.wav*");
    }

    [Fact]
    public void Inspect_ConvertibleFormat_KeepsTheRealFormatAndTheLengthAfterConversion()
    {
        var info = _probe.Inspect(Wav("hi.wav", 48000, sampleRate: 48000, bits: 24));

        info.Error.Should().BeNull("a convertible file is reported by RB-FMT, not as unreadable (v2 Req. 21.1)");
        info.Format.Should().Be(new PcmFormat(48000, 2, 24));
        info.Samples.Should().Be(44100);
        info.IsCdAudio.Should().BeFalse();
        RedBookValidator.CanConvert(info).Should().BeTrue();
    }

    [Fact]
    public void Inspect_UnsupportedFormat_IsAnError()
    {
        var info = _probe.Inspect(Wav("odd.wav", 1000, sampleRate: 48000, bits: 12));

        info.Error.Should().Contain("formato non supportato");
        info.IsCdAudio.Should().BeFalse();
        RedBookValidator.CanConvert(info).Should().BeFalse();
    }

    [Fact]
    public void ChangedFiles_DetectsModifiedAndMissingSources()
    {
        var a = Wav("a.wav", 588 * 310);
        var b = Wav("b.wav", 588 * 310);
        var project = new ProjectImporter(_probe).FromFolder(_dir);
        SourceProbe.ChangedFiles(project).Should().BeEmpty();

        File.AppendAllText(a, "x");
        File.Delete(b);
        SourceProbe.ChangedFiles(project).Should().BeEquivalentTo([a, b]);
    }

    [Fact]
    public void DiscImage_HasTheLayoutAndTheSourceAudio_PipelineFeedsItInOrder()
    {
        var a = Wav("01.wav", 588 * 310 + 100);
        var b = Wav("02.wav", 588 * 305);
        var project = new ProjectImporter(_probe).FromFolder(_dir);
        project = project with { Tracks = [project.Tracks[0], project.Tracks[1] with { SilencePregapFrames = 75 }] };
        var layout = RedBookValidator.Validate(project, _probe.InspectAll(project), null).Layout!;

        using var image = new DiscImageBuilder(_probe).Build(project, layout, Path.Combine(_dir, "img"));

        image.FirstLba.Should().Be(-150);
        image.Sectors.Should().Be(layout.TotalFrames);
        var bytes = File.ReadAllBytes(image.Path);
        bytes.Should().HaveCount(layout.TotalFrames * 2352);
        bytes.AsSpan(0, 150 * 2352).ContainsAnyExcept((byte)0).Should().BeFalse("pregap of track 1 is silence");
        var audioA = File.ReadAllBytes(a)[44..];
        var audioB = File.ReadAllBytes(b)[44..];
        bytes.AsSpan((int)layout.Tracks[0].AudioStartPosition * 4, audioA.Length).ToArray().Should().Equal(audioA);
        bytes.AsSpan((int)layout.Tracks[1].AudioStartPosition * 4, audioB.Length).ToArray().Should().Equal(audioB);
        bytes.AsSpan((int)layout.Tracks[1].PregapStartPosition * 4, 75 * 2352).ContainsAnyExcept((byte)0).Should().BeFalse();
        image.TrackAudioSha256[0].Should().Be(Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(audioA)));

        using var pipeline = new BurnPipeline(image, 65536, capacity: 8);
        var fed = new List<byte>();
        int lba = -150;
        while (pipeline.Next(CancellationToken.None) is { } block)
        {
            block.Lba.Should().Be(lba);
            block.Sectors.Should().BeLessThanOrEqualTo(27);
            lba += block.Sectors;
            fed.AddRange(block.Data);
        }
        lba.Should().Be(layout.LeadOutLba);
        fed.Should().Equal(bytes);

        var path = image.Path;
        image.Dispose();
        File.Exists(path).Should().BeFalse("the image is deleted after the job");
    }

    [Fact]
    public void DiscImage_CancelledBuild_LeavesNoFile()
    {
        Wav("01.wav", 588 * 400);
        var project = new ProjectImporter(_probe).FromFolder(_dir);
        var layout = RedBookValidator.Validate(project, _probe.InspectAll(project), null).Layout!;
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var folder = Path.Combine(_dir, "img");

        var act = () => new DiscImageBuilder(_probe).Build(project, layout, folder, ct: cts.Token);

        act.Should().Throw<OperationCanceledException>();
        Directory.EnumerateFiles(folder).Should().BeEmpty();
    }

    [Fact]
    public void DiscImage_ChangedSourceLength_IsRefused()
    {
        var a = Wav("01.wav", 588 * 400);
        var project = new ProjectImporter(_probe).FromFolder(_dir);
        var layout = RedBookValidator.Validate(project, _probe.InspectAll(project), null).Layout!;
        File.Delete(a);
        Wav("01.wav", 588 * 300);

        var act = () => new DiscImageBuilder(_probe).Build(project, layout, Path.Combine(_dir, "img"));

        act.Should().Throw<DiscImageException>().WithMessage("*lunghezza prevista*");
    }
}
