using DiscCheck.Core.Burning;

namespace DiscCheck.Core.Tests.Burning;

/// <summary>Signals, runners and measurements for the conversion tests (Req. 21).</summary>
internal static class ConversionTestData
{
    public static readonly int[] StandardRates = [32000, 44100, 48000, 88200, 96000, 176400, 192000];

    public static readonly (int Bits, bool Float)[] Depths = [(8, false), (16, false), (24, false), (32, false), (32, true)];

    /// <summary>A sine of <paramref name="hz"/> at <paramref name="rate"/>, sample n at time n / rate, on every channel.</summary>
    public static double[] Sine(int rate, double hz, double amplitude, double phase, int frames, int channels = 1)
    {
        var x = new double[frames * channels];
        for (int n = 0; n < frames; n++)
        {
            double v = amplitude * Math.Sin(2 * Math.PI * hz * n / rate + phase);
            for (int c = 0; c < channels; c++) x[n * channels + c] = v;
        }
        return x;
    }

    /// <summary>Random normalized samples quantized to the source depth, as a reader would produce them.</summary>
    public static double[] RandomPcm(Random rnd, SourceFormat f, int frames)
    {
        var x = new double[frames * f.Channels];
        for (int i = 0; i < x.Length; i++)
        {
            x[i] = f.IsFloat
                ? (float)(rnd.NextDouble() * 2.2 - 1.1)
                : f.BitsPerSample == 32
                    ? (rnd.NextInt64(int.MinValue, (long)int.MaxValue + 1)) / 2147483648.0
                    : rnd.Next(-(1 << (f.BitsPerSample - 1)), 1 << (f.BitsPerSample - 1)) / (double)(1 << (f.BitsPerSample - 1));
        }
        return x;
    }

    /// <summary>Random block sizes summing to <paramref name="frames"/> (zero-length blocks included).</summary>
    public static List<int> RandomBlocks(Random rnd, int frames)
    {
        var blocks = new List<int>();
        int left = frames;
        while (left > 0)
        {
            int b = rnd.Next(4) == 0 ? 0 : Math.Min(left, rnd.Next(1, Math.Max(2, frames / 3 + 2)));
            blocks.Add(b);
            left -= b;
        }
        return blocks;
    }

    /// <summary>The whole resampled stream, fed in <paramref name="blocks"/> (one block when null).</summary>
    public static double[] Resample(int rate, int channels, double[] input, IReadOnlyList<int>? blocks = null)
    {
        var src = new SampleRateConverter(rate, channels);
        var result = new List<double>();
        int frames = input.Length / channels, pos = 0;
        foreach (int b in blocks ?? [frames])
        {
            var buffer = new double[src.MaxOutputFrames(b) * channels];
            int n = src.Process(input.AsSpan(pos * channels, b * channels), buffer);
            result.AddRange(buffer.AsSpan(0, n * channels).ToArray());
            pos += b;
        }
        var tail = new double[src.FlushOutputFrames * channels];
        int t = src.Flush(tail);
        result.AddRange(tail.AsSpan(0, t * channels).ToArray());
        return [.. result];
    }

    /// <summary>The whole converted stream (stereo shorts) and the clipped-sample count.</summary>
    public static (short[] Output, long Clipped) Convert(ConversionPlan plan, ulong seed, double[] input, IReadOnlyList<int>? blocks = null)
    {
        var conv = new PcmConverter(plan, seed);
        int ch = plan.Source.Channels;
        var result = new List<short>();
        int frames = input.Length / ch, pos = 0;
        foreach (int b in blocks ?? [frames])
        {
            var buffer = new short[2 * conv.MaxOutputFrames(b)];
            int n = conv.Process(input.AsSpan(pos * ch, b * ch), buffer);
            result.AddRange(buffer.AsSpan(0, 2 * n).ToArray());
            pos += b;
        }
        var tail = new short[2 * conv.FlushOutputFrames];
        int t = conv.Flush(tail);
        result.AddRange(tail.AsSpan(0, 2 * t).ToArray());
        return ([.. result], conv.ClippedSamples);
    }

    /// <summary>Output frames whose filter window lies entirely inside an input of <paramref name="inputFrames"/> frames.</summary>
    public static (int Start, int Count) SteadyRegion(int rate, int inputFrames)
    {
        var src = new SampleRateConverter(rate, 1);
        double half = src.TapsPerPhase / 2.0 + 1;
        int start = (int)Math.Ceiling(half * 44100.0 / rate);
        int end = (int)Math.Floor((inputFrames - 1 - half) * 44100.0 / rate);
        return (start, end - start);
    }

    /// <summary>Least-squares fit of y[k] ≈ R·sin(2π·hz·k/44100 + φ) on a mono region; returns R, φ and the residual RMS.</summary>
    public static (double Amplitude, double Phase, double ResidualRms) Fit(double[] y, double hz, int start, int count)
    {
        double w = 2 * Math.PI * hz / 44100.0;
        double ss = 0, sc = 0, cc = 0, ys = 0, yc = 0;
        for (int k = start; k < start + count; k++)
        {
            double s = Math.Sin(w * k), c = Math.Cos(w * k);
            ss += s * s; sc += s * c; cc += c * c; ys += y[k] * s; yc += y[k] * c;
        }
        double det = ss * cc - sc * sc;
        double a = (ys * cc - yc * sc) / det, b = (yc * ss - ys * sc) / det;
        double residual = 0;
        for (int k = start; k < start + count; k++)
        {
            double e = y[k] - (a * Math.Sin(w * k) + b * Math.Cos(w * k));
            residual += e * e;
        }
        return (Math.Sqrt(a * a + b * b), Math.Atan2(b, a), Math.Sqrt(residual / count));
    }

    public static double Rms(double[] y, int start, int count)
    {
        double s = 0;
        for (int k = start; k < start + count; k++) s += y[k] * y[k];
        return Math.Sqrt(s / count);
    }

    public static double Db(double ratio) => 20 * Math.Log10(ratio);
}
