using System.Security.Cryptography;
using DiscCheck.Core.Burning;
using FluentAssertions;
using static DiscCheck.Core.Tests.Burning.ConversionTestData;

namespace DiscCheck.Core.Tests.Burning;

public class PcmConverterTests
{
    private static ConversionPlan Plan(int rate, int channels, int bits, bool isFloat = false) =>
        ConversionPlan.For(new SourceFormat(rate, channels, bits, isFloat), out _)!;

    [Theory]
    [InlineData(44100, 2, 16, false, false, false, false, true)]
    [InlineData(44100, 1, 16, false, false, false, true, false)]
    [InlineData(44100, 2, 8, false, false, false, false, false)]
    [InlineData(44100, 1, 8, false, false, false, true, false)]
    [InlineData(44100, 2, 24, false, false, true, false, false)]
    [InlineData(44100, 2, 32, false, false, true, false, false)]
    [InlineData(44100, 2, 32, true, false, true, false, false)]
    [InlineData(48000, 2, 16, false, true, true, false, false)]
    [InlineData(96000, 2, 24, false, true, true, false, false)]
    [InlineData(32000, 1, 8, false, true, true, true, false)]
    [InlineData(192000, 1, 32, true, true, true, true, false)]
    public void Plan_HasTheExpectedOperations(int rate, int channels, int bits, bool isFloat,
        bool resample, bool dither, bool duplicate, bool identity)
    {
        var plan = ConversionPlan.For(new SourceFormat(rate, channels, bits, isFloat), out var reason);
        reason.Should().BeNull();
        plan.Should().NotBeNull();
        plan!.Resample.Should().Be(resample);
        plan.Dither.Should().Be(dither);
        plan.DuplicateMono.Should().Be(duplicate);
        plan.IsIdentity.Should().Be(identity);
        plan.Describe().Should().NotBeEmpty();
    }

    [Theory]
    [InlineData(22050, 2, 16, false, "Frequenza di campionamento non supportata: 22.050 Hz (ammessa tra 32.000 e 192.000 Hz).")]
    [InlineData(31999, 2, 16, false, "Frequenza di campionamento non supportata: 31.999 Hz (ammessa tra 32.000 e 192.000 Hz).")]
    [InlineData(352800, 2, 24, false, "Frequenza di campionamento non supportata: 352.800 Hz (ammessa tra 32.000 e 192.000 Hz).")]
    [InlineData(48000, 6, 24, false, "Numero di canali non supportato: 6 (ammessi 1 o 2).")]
    [InlineData(48000, 0, 24, false, "Numero di canali non supportato: 0 (ammessi 1 o 2).")]
    [InlineData(48000, 2, 64, true, "Campioni in virgola mobile a 64 bit non supportati (ammessi solo a 32 bit).")]
    [InlineData(48000, 2, 20, false, "Profondità non supportata: 20 bit (ammesse 8, 16, 24 o 32 bit interi, o 32 bit in virgola mobile).")]
    [InlineData(48000, 2, 12, false, "Profondità non supportata: 12 bit (ammesse 8, 16, 24 o 32 bit interi, o 32 bit in virgola mobile).")]
    public void Plan_RejectsUnsupportedFormats_WithAnItalianReason(int rate, int channels, int bits, bool isFloat, string expected)
    {
        ConversionPlan.For(new SourceFormat(rate, channels, bits, isFloat), out var reason).Should().BeNull();
        reason.Should().Be(expected);
    }

    [Fact]
    public void Plan_Describe_ListsTheOperationsInItalian()
    {
        Plan(96000, 2, 24).Describe().Should().Equal(
            "Ricampionamento da 96.000 Hz a 44.100 Hz",
            "Riduzione da 24 a 16 bit con dither TPDF");
        Plan(48000, 1, 16).Describe().Should().Equal(
            "Ricampionamento da 48.000 Hz a 44.100 Hz",
            "Riduzione a 16 bit con dither TPDF dopo il ricampionamento",
            "Canale mono duplicato su entrambi i canali");
        Plan(44100, 2, 32, isFloat: true).Describe().Should().Equal("Riduzione da 32 bit in virgola mobile a 16 bit con dither TPDF");
        Plan(44100, 1, 16).Describe().Should().Equal("Canale mono duplicato su entrambi i canali");
        Plan(44100, 2, 8).Describe().Should().Equal("Estensione da 8 a 16 bit senza dither (conversione esatta)");
        Plan(44100, 2, 16).Describe().Should().Equal("Nessuna conversione: il formato è già 16 bit / 44.100 Hz stereo");
    }

    [Fact]
    public void MonoAt16Bit44k_IsDuplicatedBitExact()
    {
        var rnd = new Random(7);
        var mono = Enumerable.Range(0, 5000).Select(_ => (short)rnd.Next(short.MinValue, short.MaxValue + 1)).ToArray();
        mono[0] = short.MinValue; mono[1] = short.MaxValue; mono[2] = 0;
        var (output, clipped) = Convert(Plan(44100, 1, 16), 99, mono.Select(v => v / 32768.0).ToArray(), [1, 1000, 0, 3999]);
        clipped.Should().Be(0);
        output.Length.Should().Be(2 * mono.Length);
        for (int i = 0; i < mono.Length; i++)
        {
            output[2 * i].Should().Be(mono[i]);
            output[2 * i + 1].Should().Be(mono[i]);
        }
    }

    [Fact]
    public void EightBit_IsExtendedExactly_WithoutDither()
    {
        var bytes = Enumerable.Range(0, 256).ToArray();
        var input = bytes.SelectMany(u => new[] { (u - 128) / 128.0, (127 - u) / 128.0 }).ToArray();
        var (output, _) = Convert(Plan(44100, 2, 8), 1, input);
        output.Should().Equal(input.Select(v => (short)(v * 32768)));
    }

    [Fact]
    public void TpdfDither_HasZeroMean_AndVarianceOneSixthLsb()
    {
        var dither = new TpdfDither(12345);
        const int n = 400_000;
        double sum = 0, sumSq = 0, min = double.MaxValue, max = double.MinValue;
        for (int i = 0; i < n; i++)
        {
            double d = dither.Next();
            sum += d; sumSq += d * d;
            min = Math.Min(min, d); max = Math.Max(max, d);
        }
        double mean = sum / n, variance = sumSq / n - mean * mean;
        mean.Should().BeApproximately(0, 0.005);
        variance.Should().BeApproximately(1.0 / 6, 0.003);
        min.Should().BeGreaterThanOrEqualTo(-1);
        max.Should().BeLessThan(1);
    }

    [Fact]
    public void DitheredSilence_HasZeroMean_ExpectedVariance_AndIndependentChannels()
    {
        // 24-bit digital silence: each output is round(d), d TPDF on (−1, 1): P(±1) = 1/8 each, so the variance is 1/4 LSB².
        const int frames = 200_000;
        var (output, clipped) = Convert(Plan(44100, 2, 24), 2024, new double[2 * frames]);
        clipped.Should().Be(0);
        foreach (int channel in new[] { 0, 1 })
        {
            var x = Enumerable.Range(0, frames).Select(i => (double)output[2 * i + channel]).ToArray();
            double mean = x.Average();
            double variance = x.Select(v => (v - mean) * (v - mean)).Average();
            mean.Should().BeApproximately(0, 0.01, $"channel {channel}");
            variance.Should().BeApproximately(0.25, 0.01, $"channel {channel}");
            x.Should().OnlyContain(v => v >= -1 && v <= 1);
        }
        double correlation = Enumerable.Range(0, frames).Average(i => (double)output[2 * i] * output[2 * i + 1]) / 0.25;
        correlation.Should().BeApproximately(0, 0.02);
    }

    [Fact]
    public void Dither_KeepsTheSignalLevel_WithoutGainChange()
    {
        // A 24-bit value 0.3 LSB above an integer: the dithered mean is the exact value (TPDF makes the error signal-independent).
        const int frames = 200_000;
        double value = (1000.3) / 32768.0;
        var (output, _) = Convert(Plan(44100, 1, 24), 5, Enumerable.Repeat(value, frames).ToArray());
        double mean = Enumerable.Range(0, frames).Average(i => (double)output[2 * i]);
        mean.Should().BeApproximately(1000.3, 0.01);
    }

    [Fact]
    public void FullScaleSquare_ClipsAfterResampling_AndCountsTheClippedSamples()
    {
        // A 0 dBFS square at 1 kHz from 48 kHz overshoots (Gibbs) after band limiting.
        const int frames = 24000;
        var input = new double[2 * frames];
        for (int n = 0; n < frames; n++)
        {
            double v = (n / 24 % 2 == 0) ? 1.0 - 1.0 / 8388608 : -1.0;
            input[2 * n] = v;
            input[2 * n + 1] = -v;
        }
        var reference = Resample(48000, 2, input);
        int surelyClipped = reference.Count(v => v * 32768 > 32768.5 || v * 32768 < -32769.5);
        int maybeClipped = reference.Count(v => v * 32768 > 32766.5 || v * 32768 < -32767.5);

        var (output, clipped) = Convert(Plan(48000, 2, 24), 3, input);

        surelyClipped.Should().BeGreaterThan(100);
        clipped.Should().BeInRange(surelyClipped, maybeClipped);
        output.Count(v => v is short.MaxValue or short.MinValue).Should().BeGreaterThanOrEqualTo((int)clipped);
    }

    [Fact]
    public void OverFullScaleFloat_IsLimited_AndEverySampleCounted()
    {
        var input = Enumerable.Repeat(1.5, 2000).Concat(Enumerable.Repeat(-1.5, 2000)).ToArray();
        var (output, clipped) = Convert(Plan(44100, 2, 32, isFloat: true), 1, input);
        clipped.Should().Be(4000);
        output.Take(2000).Should().OnlyContain(v => v == short.MaxValue);
        output.Skip(2000).Should().OnlyContain(v => v == short.MinValue);
    }

    [Fact]
    public void SameSeed_SameOutput_DifferentSeed_DifferentDither()
    {
        var input = Sine(96000, 997, 0.5, 0, 9600, 2);
        var a = Convert(Plan(96000, 2, 24), 42, input).Output;
        var b = Convert(Plan(96000, 2, 24), 42, input, [1, 4000, 5599]).Output;
        var c = Convert(Plan(96000, 2, 24), 43, input).Output;
        b.Should().Equal(a);
        c.Should().NotEqual(a);
    }

    /// <summary>
    /// Golden output: the conversion of a fixed signal must never change across machines, runtimes or refactorings (Req. 21.10).
    /// If this fails, the algorithm changed: that needs a new <see cref="PcmConverter.AlgorithmVersion"/>, not a new hash.
    /// </summary>
    [Theory]
    [InlineData(96000, 2, 24, false, "84AF4FB54E32C8BC4AE5C25EB48847A497052D56E36CBAFBA65A06B7E4E0873E")]
    [InlineData(48000, 1, 16, false, "F99DBF1299CDF5FFC616E653BD59AA3268F7EAC341725B3C2DA76AC9460DF46C")]
    [InlineData(44100, 2, 32, true, "E00E43750BF7B023F6CAC4BFE5D12FA31705229290B15A2D6EA2B095028C071A")]
    [InlineData(96001, 2, 24, false, "EA00421FEAF10906B04F1B23038940E84AC4745556CE78A220502DA938F9C7F4")]
    public void Output_MatchesTheGoldenHash(int rate, int channels, int bits, bool isFloat, string expected)
    {
        PcmConverter.AlgorithmVersion.Should().Be("disccheck-src/1");
        int frames = rate / 10;
        var input = new double[frames * channels];
        for (int n = 0; n < frames; n++)
            for (int c = 0; c < channels; c++)
                // Integer-derived values only (a sawtooth plus a pseudo-random term), so the input itself is exact everywhere.
                input[n * channels + c] = ((n + 37 * c) % 300 - 150) / 400.0 + ((n * 7919L + c * 104729L) % 16384 - 8192) / 32768.0;

        var (output, _) = Convert(Plan(rate, channels, bits, isFloat), 0x5EED_D15C_C4EC_0001, input);
        var bytes = new byte[output.Length * 2];
        Buffer.BlockCopy(output, 0, bytes, 0, bytes.Length);
        string hash = System.Convert.ToHexString(SHA256.HashData(bytes));
        hash.Should().Be(expected, $"the output hash is {hash}");
    }
}
