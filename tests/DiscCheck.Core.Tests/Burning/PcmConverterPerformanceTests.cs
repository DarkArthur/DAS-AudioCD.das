using System.Diagnostics;
using System.Globalization;
using DiscCheck.Core.Burning;
using FluentAssertions;
using Xunit.Abstractions;

namespace DiscCheck.Core.Tests.Burning;

/// <summary>Conversion speed on one core (timing-sensitive, excluded from the standard filter). DAS_PERF_TOLERANCE multiplies the thresholds.</summary>
[Trait("Category", "Performance")]
public class PcmConverterPerformanceTests(ITestOutputHelper output)
{
    [Theory]
    [InlineData(96000, 24, 20.0)]
    [InlineData(48000, 24, 20.0)]
    [InlineData(192000, 24, 10.0)]
    [InlineData(96001, 24, 10.0)]
    public void Conversion_IsFasterThanRealTime(int rate, int bits, double minimumSpeed)
    {
        double tolerance = double.TryParse(Environment.GetEnvironmentVariable("DAS_PERF_TOLERANCE"), NumberStyles.Float,
            CultureInfo.InvariantCulture, out var t) && t > 0 ? t : 1.0;
        const int seconds = 60;
        const int block = 65536;
        var plan = ConversionPlan.For(new SourceFormat(rate, 2, bits, false), out _)!;
        var rnd = new Random(1);
        var input = new double[2 * block];
        for (int i = 0; i < input.Length; i++) input[i] = rnd.Next(-8388608, 8388608) / 8388608.0;

        var converter = new PcmConverter(plan, 1);
        var buffer = new short[2 * converter.MaxOutputFrames(block)];
        long total = (long)rate * seconds;
        var watch = Stopwatch.StartNew();
        for (long done = 0; done < total; done += block)
        {
            int n = (int)Math.Min(block, total - done);
            converter.Process(input.AsSpan(0, 2 * n), buffer);
        }
        converter.Flush(new short[2 * converter.FlushOutputFrames]);
        watch.Stop();

        double speed = seconds / watch.Elapsed.TotalSeconds;
        output.WriteLine($"{rate} Hz / {bits} bit stereo: {seconds} s of audio in {watch.Elapsed.TotalMilliseconds:F0} ms = {speed:F1}x real time; 80 minutes ≈ {80 * 60 / speed:F0} s");
        speed.Should().BeGreaterThan(minimumSpeed / tolerance);
    }
}
