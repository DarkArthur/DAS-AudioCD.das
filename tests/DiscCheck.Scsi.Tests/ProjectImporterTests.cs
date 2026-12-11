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
    public void Inspect_ReportsUnsupportedFormat()
    {
        var info = _probe.Inspect(Wav("hi.wav", 1000, sampleRate: 48000));
        info.Error.Should().Contain("formato non supportato");
        info.IsCdAudio.Should().BeFalse();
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
}
