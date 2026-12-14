using DiscCheck.Core.Burning;
using FluentAssertions;
using Xunit.Abstractions;
using static DiscCheck.Core.Tests.Burning.ConversionTestData;

namespace DiscCheck.Core.Tests.Burning;

/// <summary>Response of the actual resampling filter (v2 Req. 21.4), measured with sines on the double output (no dither).</summary>
public class SampleRateConverterTests(ITestOutputHelper output)
{
    private const double Amplitude = 0.5;
    private const double Phase = 0.7;

    // 96001 Hz has L = 44100 > 2048: it exercises the interpolated phases.
    [Theory]
    [InlineData(32000, 441, 441, 320)]
    [InlineData(48000, 147, 147, 160)]
    [InlineData(88200, 1, 1, 2)]
    [InlineData(96000, 147, 147, 320)]
    [InlineData(176400, 1, 1, 4)]
    [InlineData(192000, 147, 147, 640)]
    [InlineData(96001, 2049, 44100, 96001)]
    public void RatioIsReducedByTheGcd(int rate, int rows, int up, int down)
    {
        var src = new SampleRateConverter(rate, 2);
        src.UpFactor.Should().Be(up);
        src.DownFactor.Should().Be(down);
        src.CoefficientRows.Should().Be(rows);
        src.InterpolatedPhases.Should().Be(up > 2048);
        output.WriteLine($"{rate} Hz: L/M = {up}/{down}, {src.TapsPerPhase} taps per phase, {src.CoefficientRows} rows");
    }

    /// <summary>Passband: amplitude within ±0.01 dB up to min(20000, 0.45 f), phase aligned with the input (no delay), residual below −100 dB.</summary>
    [Theory]
    [InlineData(32000, new[] { 100.0, 1000, 5000, 10000, 13000, 14400 })]
    [InlineData(48000, new[] { 100.0, 1000, 5000, 10000, 15000, 19000, 20000 })]
    [InlineData(88200, new[] { 1000.0, 10000, 19000, 20000 })]
    [InlineData(96000, new[] { 20.0, 100, 1000, 3000, 7000, 11000, 15000, 17500, 19000, 19500, 20000 })]
    [InlineData(176400, new[] { 1000.0, 19000, 20000 })]
    [InlineData(192000, new[] { 1000.0, 10000, 19000, 20000 })]
    [InlineData(96001, new[] { 1000.0, 10000, 19000, 20000 })]
    [InlineData(44101, new[] { 1000.0, 19000, 19845 })]
    public void Passband_IsFlat_InPhase_AndClean(int rate, double[] frequencies)
    {
        int frames = rate / 2;
        var (start, count) = SteadyRegion(rate, frames);
        double worstDb = 0, worstPhase = 0, worstResidual = double.NegativeInfinity;
        foreach (double hz in frequencies)
        {
            var y = Resample(rate, 1, Sine(rate, hz, Amplitude, Phase, frames));
            y.Length.Should().Be((int)SampleRateConverter.OutputFrames(frames, rate));
            var (amp, phase, residual) = Fit(y, hz, start, count);

            double gainDb = Db(amp / Amplitude);
            double residualDb = Db(residual / Amplitude);
            worstDb = Math.Max(worstDb, Math.Abs(gainDb));
            worstPhase = Math.Max(worstPhase, Math.Abs(phase - Phase));
            worstResidual = Math.Max(worstResidual, residualDb);

            gainDb.Should().BeInRange(-0.01, 0.01, $"{hz} Hz at {rate} Hz");
            (phase - Phase).Should().BeApproximately(0, 1e-5, $"{hz} Hz at {rate} Hz must not be delayed");
            residualDb.Should().BeLessThan(-100, $"aliases and images of {hz} Hz at {rate} Hz");
        }
        output.WriteLine($"{rate} Hz: max |gain| {worstDb:E2} dB, max phase error {worstPhase:E2} rad, worst residual {worstResidual:F1} dB");
    }

    /// <summary>Stopband: tones above min(22050, f/2) leave less than −100 dB relative to the input.</summary>
    [Theory]
    [InlineData(48000, new[] { 22050.0, 22500, 23000, 23999 })]
    [InlineData(88200, new[] { 22050.0, 25000, 35000, 44000 })]
    [InlineData(96000, new[] { 22050.0, 22100, 25000, 30000, 40000, 47900 })]
    [InlineData(176400, new[] { 22050.0, 30000, 60000, 88000 })]
    [InlineData(192000, new[] { 22050.0, 30000, 50000, 90000, 95000 })]
    [InlineData(96001, new[] { 22050.0, 25000, 30000, 40000 })]
    [InlineData(44101, new[] { 22050.0, 22050.4 })]
    public void Stopband_IsAttenuatedBy100Db(int rate, double[] frequencies)
    {
        int frames = rate / 2;
        var (start, count) = SteadyRegion(rate, frames);
        double worst = double.NegativeInfinity;
        foreach (double hz in frequencies)
        {
            var y = Resample(rate, 1, Sine(rate, hz, Amplitude, Phase, frames));
            double db = Db(Rms(y, start, count) / (Amplitude / Math.Sqrt(2)));
            worst = Math.Max(worst, db);
            db.Should().BeLessThan(-100, $"{hz} Hz at {rate} Hz");
        }
        output.WriteLine($"{rate} Hz: worst stopband residual {worst:F1} dB");
    }

    /// <summary>Upsampling from 32 kHz: the images of the input spectrum (above 16 kHz) are removed.</summary>
    [Theory]
    [InlineData(32000, 10000)]
    [InlineData(32000, 14400)]
    [InlineData(40000, 17999)]
    public void Upsampling_RemovesImages(int rate, double hz)
    {
        int frames = rate / 2;
        var (start, count) = SteadyRegion(rate, frames);
        var y = Resample(rate, 1, Sine(rate, hz, Amplitude, Phase, frames));
        var (amp, _, residual) = Fit(y, hz, start, count);
        Db(amp / Amplitude).Should().BeInRange(-0.01, 0.01);
        double imageDb = Db(residual / Amplitude);
        output.WriteLine($"{rate} Hz, {hz} Hz: image residual {imageDb:F1} dB");
        imageDb.Should().BeLessThan(-100, $"the image at {rate - hz} Hz");
    }

    [Fact]
    public void Impulse_IsCentredOnTheOutputInstant()
    {
        // 88200 → 44100: input sample 2j is output sample j. A symmetric response centred there means no delay.
        var x = new double[2001];
        x[1000] = 1.0;
        var y = Resample(88200, 1, x);
        y.Length.Should().Be(1001);
        int peak = Array.IndexOf(y, y.Max());
        peak.Should().Be(500);
        for (int d = 1; d < 200; d++) y[500 - d].Should().Be(y[500 + d]);
    }

    [Fact]
    public void FirstAndLastSamples_AreNotLost()
    {
        // An impulse on the last input sample (index 2000, even) peaks on the last output sample (index 1000).
        var x = new double[2001];
        x[2000] = 1.0;
        var y = Resample(88200, 1, x);
        Array.IndexOf(y, y.Max()).Should().Be(y.Length - 1);

        // An impulse on the first input sample peaks on the first output sample.
        x = new double[2001];
        x[0] = 1.0;
        y = Resample(96000, 2, x.SelectMany(v => new[] { v, -v }).ToArray());
        y[0].Should().Be(y.Max());
        y[1].Should().Be(-y[0]);
    }

    [Fact]
    public void Dc_HasUnitGain()
    {
        int frames = 48000;
        var x = Enumerable.Repeat(0.25, frames).ToArray();
        var y = Resample(48000, 1, x);
        var (start, count) = SteadyRegion(48000, frames);
        for (int k = start; k < start + count; k++) y[k].Should().BeApproximately(0.25, 0.25 * 1e-5);
    }

    [Theory]
    [InlineData(1, 88200, 1)]          // 0.5 rounds away from zero
    [InlineData(3, 88200, 2)]          // 1.5 → 2
    [InlineData(5, 88200, 3)]          // 2.5 → 3 (not to even)
    [InlineData(1, 192000, 0)]
    [InlineData(48000, 48000, 44100)]
    [InlineData(96000, 96000, 44100)]
    [InlineData(1000, 44100, 1000)]
    [InlineData(0, 32000, 0)]
    [InlineData(211_680_000L, 96000, 97_240_500L)]   // 36.75 minutes
    public void OutputFrames_RoundsHalfAwayFromZero(long n, int rate, long expected) =>
        SampleRateConverter.OutputFrames(n, rate).Should().Be(expected);

    [Fact]
    public void Process_RejectsATooSmallOutput()
    {
        var src = new SampleRateConverter(48000, 2);
        var act = () => src.Process(new double[2 * 4800], new double[2]);
        act.Should().Throw<ArgumentException>();
        // Nothing was consumed: the same block with a large enough buffer still works.
        src.Process(new double[2 * 4800], new double[2 * src.MaxOutputFrames(4800)]).Should().BeGreaterThan(0);
    }
}
