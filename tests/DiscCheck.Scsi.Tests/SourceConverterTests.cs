using System.Buffers.Binary;
using DiscCheck.Burn;
using DiscCheck.Core;
using DiscCheck.Core.Burning;
using FluentAssertions;
using NSubstitute;

namespace DiscCheck.Scsi.Tests;

/// <summary>Conversion of a Sorgente file to WAV 16/44.1 (v2 Requirements 21.3, 21.7, 21.8) with real files.</summary>
public sealed class SourceConverterTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("disccheck-convert-").FullName;
    private readonly SourceProbe _probe = new(Substitute.For<IFlacDecoder>());

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch (IOException) { }
    }

    /// <summary>A 24-bit WAV with a 1 kHz tone at -6 dBFS on both channels.</summary>
    private string Wav24(string name, int rate, int frames, int channels = 2)
    {
        string path = Path.Combine(_dir, name);
        int blockAlign = channels * 3;
        using var w = new BinaryWriter(File.Create(path));
        w.Write("RIFF"u8);
        w.Write(36 + frames * blockAlign);
        w.Write("WAVEfmt "u8);
        w.Write(16);
        w.Write((short)1);
        w.Write((short)channels);
        w.Write(rate);
        w.Write(rate * blockAlign);
        w.Write((short)blockAlign);
        w.Write((short)24);
        w.Write("data"u8);
        w.Write(frames * blockAlign);
        var sample = new byte[3];
        for (int i = 0; i < frames; i++)
        {
            int v = (int)Math.Round(0.5 * 8388607 * Math.Sin(2 * Math.PI * 1000 * i / rate));
            sample[0] = (byte)v; sample[1] = (byte)(v >> 8); sample[2] = (byte)(v >> 16);
            for (int c = 0; c < channels; c++) w.Write(sample);
        }
        return path;
    }

    private string Wav16Mono(string name, short[] samples)
    {
        string path = Path.Combine(_dir, name);
        using var w = new BinaryWriter(File.Create(path));
        w.Write("RIFF"u8);
        w.Write(36 + samples.Length * 2);
        w.Write("WAVEfmt "u8);
        w.Write(16);
        w.Write((short)1);
        w.Write((short)1);
        w.Write(44100);
        w.Write(44100 * 2);
        w.Write((short)2);
        w.Write((short)16);
        w.Write("data"u8);
        w.Write(samples.Length * 2);
        foreach (var s in samples) w.Write(s);
        return path;
    }

    private static short[] ReadCdWav(string path)
    {
        using var s = WavReader.Open(path); // the v1 reader: the result must be plain 16/44.1 stereo
        var pcm = new short[s.TotalFrames * 2];
        s.Read(pcm).Should().Be((int)s.TotalFrames);
        return pcm;
    }

    [Fact]
    public void HiRes_IsConvertedToCdAudio_WithTheExpectedLengthAndProvenance()
    {
        string source = Wav24("01.wav", 96000, 96000);
        var converter = new SourceConverter(_probe);
        var progress = new List<double>();

        var result = converter.Convert(source, SourceConverter.DefaultFolder(source), new SyncProgress<double>(progress.Add));

        result.OutputPath.Should().Be(Path.Combine(_dir, SourceConverter.DefaultFolderName, "01.wav"));
        ReadCdWav(result.OutputPath).Should().HaveCount(44100 * 2);
        _probe.Inspect(result.OutputPath).IsCdAudio.Should().BeTrue();
        result.OutputSha256.Should().Be(SourceProbe.Sha256(result.OutputPath));
        var p = result.Provenance;
        p.Path.Should().Be(source);
        p.Sha256.Should().Be(SourceProbe.Sha256(source));
        p.Format.Should().Be("96.000 Hz, 24 bit, 2 canali");
        p.Algorithm.Should().Be(PcmConverter.AlgorithmVersion);
        p.Dither.Should().Be("tpdf");
        p.Seed.Should().Be(SourceConverter.SeedFor(p.Sha256));
        p.ClippedSamples.Should().Be(0);
        progress.Should().BeInAscendingOrder().And.EndWith(1.0);
        Directory.EnumerateFiles(Path.GetDirectoryName(result.OutputPath)!, "*.part").Should().BeEmpty();
    }

    [Fact]
    public void SameSourceAndSeed_GiveTheSameFile_AnotherSeedDoesNot()
    {
        string source = Wav24("a.wav", 48000, 20000);
        var converter = new SourceConverter(_probe);

        var first = converter.Convert(source, Path.Combine(_dir, "one"));
        var second = converter.Convert(source, Path.Combine(_dir, "two"));
        var other = converter.Convert(source, Path.Combine(_dir, "three"), seed: first.Provenance.Seed + 1);

        second.OutputSha256.Should().Be(first.OutputSha256, "Req. 21.10: repeatable bit for bit");
        other.OutputSha256.Should().NotBe(first.OutputSha256);
    }

    [Fact]
    public void Mono16At44100_IsDuplicatedBitExact_WithoutDither()
    {
        short[] samples = [0, 1, -1, short.MaxValue, short.MinValue, 1234];
        string source = Wav16Mono("m.wav", samples);

        var result = new SourceConverter(_probe).Convert(source, Path.Combine(_dir, "out"));

        ReadCdWav(result.OutputPath).Should().Equal(samples.SelectMany(s => new[] { s, s }));
        result.Provenance.Dither.Should().Be("none");
    }

    [Fact]
    public void Cancelled_LeavesNoFile_AndTheSourceUntouched()
    {
        string source = Wav24("c.wav", 96000, 200000);
        string before = SourceProbe.Sha256(source);
        string folder = Path.Combine(_dir, "out");
        using var cts = new CancellationTokenSource();

        var act = () => new SourceConverter(_probe).Convert(source, folder, new SyncProgress<double>(_ => cts.Cancel()), cts.Token);

        act.Should().Throw<OperationCanceledException>();
        Directory.EnumerateFiles(folder).Should().BeEmpty();
        SourceProbe.Sha256(source).Should().Be(before);
    }

    [Fact]
    public void DestinationEqualToTheSource_IsRefused()
    {
        string source = Wav24("s.wav", 48000, 1000);

        var act = () => new SourceConverter(_probe).Convert(source, _dir);

        act.Should().Throw<SourceConversionException>().WithMessage("*non va sovrascritto*");
    }

    [Fact]
    public void FullScaleSquareResampled_ReportsLimitedSamples()
    {
        string path = Path.Combine(_dir, "sq.wav");
        using (var w = new BinaryWriter(File.Create(path)))
        {
            int frames = 4800;
            w.Write("RIFF"u8); w.Write(36 + frames * 4); w.Write("WAVEfmt "u8); w.Write(16);
            w.Write((short)1); w.Write((short)2); w.Write(48000); w.Write(48000 * 4); w.Write((short)4); w.Write((short)16);
            w.Write("data"u8); w.Write(frames * 4);
            for (int i = 0; i < frames; i++)
            {
                short v = (i / 24) % 2 == 0 ? short.MaxValue : short.MinValue; // 1 kHz square at 0 dBFS
                w.Write(v); w.Write(v);
            }
        }

        var result = new SourceConverter(_probe).Convert(path, Path.Combine(_dir, "out"));

        result.Provenance.ClippedSamples.Should().BeGreaterThan(0, "Req. 21.7: the overshoot of the filter is limited and counted");
    }

    private sealed class SyncProgress<T>(Action<T> report) : IProgress<T>
    {
        public void Report(T value) => report(value);
    }
}
