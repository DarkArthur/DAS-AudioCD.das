using System.Buffers.Binary;
using FluentAssertions;

namespace DiscCheck.Core.Tests;

/// <summary>
/// <see cref="WavReader.OpenSource"/> (v2 Requirement 21.1): every supported depth decoded to normalized doubles, and
/// <see cref="WavReader.Open"/> unchanged for the v1 verification.
/// </summary>
public sealed class WavSourceReaderTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("disccheck-wavsrc-").FullName;

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch (IOException) { }
    }

    /// <summary>A WAV with the given format tag (1 PCM, 3 float, 0xFFFE extensible with <paramref name="subFormat"/>).</summary>
    private string Wav(string name, int tag, int channels, int rate, int bits, byte[] data, int subFormat = 1)
    {
        string path = Path.Combine(_dir, name);
        int blockAlign = channels * bits / 8;
        int fmtSize = tag == 0xFFFE ? 40 : 16;
        using var w = new BinaryWriter(File.Create(path));
        w.Write("RIFF"u8);
        w.Write(4 + 8 + fmtSize + 8 + data.Length);
        w.Write("WAVEfmt "u8);
        w.Write(fmtSize);
        w.Write((short)tag);
        w.Write((short)channels);
        w.Write(rate);
        w.Write(rate * blockAlign);
        w.Write((short)blockAlign);
        w.Write((short)bits);
        if (tag == 0xFFFE)
        {
            w.Write((short)22);
            w.Write((short)bits);
            w.Write(channels == 1 ? 4 : 3);
            w.Write((short)subFormat);
            w.Write(new byte[] { 0x00, 0x00, 0x00, 0x00, 0x10, 0x00, 0x80, 0x00, 0x00, 0xAA, 0x00, 0x38, 0x9B, 0x71 });
        }
        w.Write("data"u8);
        w.Write(data.Length);
        w.Write(data);
        return path;
    }

    private static double[] ReadAll(SourcePcmStream s)
    {
        var all = new List<double>();
        var buffer = new double[7 * s.Format.Channels]; // odd block size on purpose
        int n;
        while ((n = s.Read(buffer)) > 0) all.AddRange(buffer.AsSpan(0, n * s.Format.Channels).ToArray());
        return all.ToArray();
    }

    [Fact]
    public void Int24Stereo_IsNormalizedBy2Pow23()
    {
        int[] values = [0, 1, -1, 8388607, -8388608, 4194304, -4194304, 123456, -654321, 7, 0, 0];
        var data = new byte[values.Length * 3];
        for (int i = 0; i < values.Length; i++)
        {
            data[3 * i] = (byte)values[i];
            data[3 * i + 1] = (byte)(values[i] >> 8);
            data[3 * i + 2] = (byte)(values[i] >> 16);
        }

        using var s = WavReader.OpenSource(Wav("a.wav", 1, 2, 96000, 24, data));

        s.Format.Should().Be(new PcmFormat(96000, 2, 24));
        s.TotalFrames.Should().Be(6);
        ReadAll(s).Should().Equal(values.Select(v => v / 8388608.0));
    }

    [Fact]
    public void Float32Mono_IsReadAsStored_AndNonFiniteValuesAreSanitized()
    {
        float[] values = [0f, 0.5f, -1f, 1.25f, float.NaN, float.NegativeInfinity];
        var data = new byte[values.Length * 4];
        for (int i = 0; i < values.Length; i++) BinaryPrimitives.WriteSingleLittleEndian(data.AsSpan(4 * i), values[i]);

        using var s = WavReader.OpenSource(Wav("f.wav", 3, 1, 48000, 32, data));

        s.Format.Should().Be(new PcmFormat(48000, 1, 32, IsFloat: true));
        ReadAll(s).Should().Equal(0, 0.5, -1, 1.25, 0, -2);
    }

    [Fact]
    public void Extensible_FloatSubFormat_IsFloat()
    {
        var data = new byte[8];
        BinaryPrimitives.WriteSingleLittleEndian(data, 0.25f);
        BinaryPrimitives.WriteSingleLittleEndian(data.AsSpan(4), -0.25f);

        using var s = WavReader.OpenSource(Wav("x.wav", 0xFFFE, 2, 192000, 32, data, subFormat: 3));

        s.Format.IsFloat.Should().BeTrue();
        ReadAll(s).Should().Equal(0.25, -0.25);
    }

    [Fact]
    public void Int8_IsUnsignedAroundMidScale_AndInt32_IsNormalizedBy2Pow31()
    {
        using (var s8 = WavReader.OpenSource(Wav("8.wav", 1, 1, 44100, 8, [128, 255, 0])))
            ReadAll(s8).Should().Equal(0, 127 / 128.0, -1);

        var data = new byte[8];
        BinaryPrimitives.WriteInt32LittleEndian(data, int.MinValue);
        BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(4), 1 << 30);
        using var s32 = WavReader.OpenSource(Wav("32.wav", 1, 2, 88200, 32, data));
        ReadAll(s32).Should().Equal(-1, 0.5);
    }

    [Theory]
    [InlineData(1, 12)]
    [InlineData(3, 64)]
    [InlineData(2, 16)]
    public void OtherEncodingsOrDepths_AreUnsupported(int tag, int bits)
    {
        var act = () => WavReader.OpenSource(Wav("u.wav", tag, 2, 48000, bits, new byte[64]));

        act.Should().Throw<SourceFileException>().Where(e => e.Reason == SourceFileFailure.UnsupportedFormat);
    }

    [Fact]
    public void Open_ForTheV1Verification_StillRefusesHiRes()
    {
        var path = Wav("hi.wav", 1, 2, 96000, 24, new byte[12]);

        var act = () => WavReader.Open(path);

        act.Should().Throw<SourceFileException>().Where(e => e.Reason == SourceFileFailure.UnsupportedFormat);
    }
}
