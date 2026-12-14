using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;

namespace DiscCheck.Core.Burning;

/// <summary>
/// Streaming polyphase resampler from an integer rate f (32.000-192.000 Hz, ≠ 44.100) to 44.100 Hz (v2 Req. 21.4, 21.11).
/// Input and output are interleaved doubles; state is kept between blocks, so any split of the input gives the same output.
/// </summary>
/// <remarks>
/// <para><b>Model.</b> Output sample k is the value at time k / 44.100 s of the band-limited signal through the input samples,
/// input sample 0 being at time 0: <c>y[k] = Σₙ x[n]·h(k·f/44.100 − n)</c>, with x[n] = 0 outside the input. The kernel h is
/// a Kaiser-windowed sinc, symmetric (linear phase) and centred on the output instant, so there is no net delay. The ratio
/// 44.100/f is reduced to L/M by the gcd (48.000 → 147/160, 96.000 → 147/320, 88.200 → 1/2, 32.000 → 441/320); the
/// fractional position of output k is the phase p = k·M mod L, computed with integers (no drift).</para>
/// <para><b>Filter.</b> Passband edge fp = min(20.000, 0,45·f), stopband edge fs = min(22.050, f/2), cutoff (fp+fs)/2, Kaiser
/// design for 112 dB (β = 0,1102·(A − 8,7), length from Kaiser's formula): ripple ≈ 10^(−112/20) ≈ ±2·10⁻⁵ dB in the passband
/// and 100 dB required above fs, with a 12 dB margin for the formula's approximation. The response is verified by tests.</para>
/// <para><b>Phases.</b> When L ≤ 2048 every phase has its own exact row of coefficients. For unusual rates (e.g. 44.101 Hz,
/// L = 44.100) the bank holds 2048 + 1 rows on a regular grid and the output is interpolated linearly between the two
/// adjacent rows; the interpolation error is below −140 dB for this kernel (second derivative bound · Δ²/8 with Δ = 1/2048).</para>
/// <para><b>Length.</b> After <see cref="Flush"/> the total output is exactly <see cref="OutputFrames"/>(n, f) =
/// round(n·44.100/f) frames, rounding half away from zero (n ≥ 0: half up). The tail is computed with zeros after the input.</para>
/// <para><b>Determinism</b> (Req. 21.10). The coefficients are computed only with IEEE-754 +, −, ×, ÷ and √ (all correctly
/// rounded, so identical on every machine and runtime): sin(πx) by exact range reduction and a Taylor polynomial, the Bessel
/// function I0 of the Kaiser window by its power series. Math.Sin/Math.Exp are not used because their last-ulp results depend
/// on the C runtime. The dot products use fixed-width <see cref="Vector256{T}"/> lanes (identical per-lane IEEE arithmetic
/// whether or not the CPU accelerates them) with a fixed reduction order; no Vector&lt;T&gt; (variable width) and no fused
/// multiply-add (the JIT never contracts a separate multiply and add).</para>
/// </remarks>
public sealed class SampleRateConverter
{
    public const int TargetRate = 44100;

    private readonly FirBank _bank;
    private readonly double[][] _history;
    private long _historyStart;     // absolute input index of _history[c][0]; negative indices are the zeros before the input
    private int _historyLength;
    private long _inputFrames;
    private long _produced;
    private bool _flushed;

    public SampleRateConverter(int sourceRate, int channels)
    {
        if (sourceRate is < ConversionPlan.MinSampleRate or > ConversionPlan.MaxSampleRate || sourceRate == TargetRate)
            throw new ArgumentOutOfRangeException(nameof(sourceRate), sourceRate, "Expected 32000-192000 Hz, not 44100.");
        if (channels is not (1 or 2))
            throw new ArgumentOutOfRangeException(nameof(channels), channels, "Expected 1 or 2 channels.");

        SourceRate = sourceRate;
        Channels = channels;
        _bank = FirBank.For(sourceRate);
        _history = new double[channels][];
        for (int c = 0; c < channels; c++) _history[c] = new double[_bank.Taps + 4096];
        _historyStart = -(_bank.HalfLength - 1);
        _historyLength = _bank.HalfLength - 1;
    }

    public int SourceRate { get; }
    public int Channels { get; }

    /// <summary>L in 44.100/f = L/M.</summary>
    public int UpFactor => _bank.L;

    /// <summary>M in 44.100/f = L/M.</summary>
    public int DownFactor => _bank.M;

    /// <summary>Non-zero taps per output sample (2 × half length, in input samples).</summary>
    public int TapsPerPhase => 2 * _bank.HalfLength;

    /// <summary>Rows of coefficients: L exact phases, or 2049 interpolated rows when L &gt; 2048.</summary>
    public int CoefficientRows => _bank.Rows;

    /// <summary>True when the output is interpolated between two rows (L &gt; 2048).</summary>
    public bool InterpolatedPhases => _bank.Interpolated;

    public long InputFrames => _inputFrames;
    public long OutputFramesWritten => _produced;

    /// <summary>round(<paramref name="inputFrames"/> × 44.100 / <paramref name="sampleRate"/>), half away from zero (Req. 21.11).</summary>
    public static long OutputFrames(long inputFrames, int sampleRate)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(inputFrames);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(sampleRate);
        if (sampleRate == TargetRate) return inputFrames;
        return (long)(((Int128)inputFrames * (2 * TargetRate) + sampleRate) / (2 * (Int128)sampleRate));
    }

    /// <summary>Upper bound of the frames one <see cref="Process"/> call with <paramref name="inputFrames"/> frames writes.</summary>
    public int MaxOutputFrames(int inputFrames)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(inputFrames);
        return (int)Math.Min(int.MaxValue, (long)inputFrames * _bank.L / _bank.M + 1);
    }

    /// <summary>Exact number of frames the next <see cref="Flush"/> writes.</summary>
    public int FlushOutputFrames => _flushed ? 0 : (int)(OutputFrames(_inputFrames, SourceRate) - _produced);

    /// <summary>
    /// Consumes <paramref name="input"/> (interleaved, a whole number of frames) and writes every output frame that no longer
    /// depends on future input. Returns the frames written. <paramref name="output"/> must hold the frames this call writes;
    /// <see cref="MaxOutputFrames"/> × <see cref="Channels"/> is always enough.
    /// </summary>
    public int Process(ReadOnlySpan<double> input, Span<double> output)
    {
        if (_flushed) throw new InvalidOperationException("The converter has already been flushed.");
        if (input.Length % Channels != 0) throw new ArgumentException("The input must contain whole frames.", nameof(input));
        int frames = input.Length / Channels;
        int count = Available(_historyStart + _historyLength + frames);
        if (output.Length < count * Channels)
            throw new ArgumentException($"The output must hold {count} frames.", nameof(output));

        Append(input, frames);
        _inputFrames += frames;
        return Produce(count, output);
    }

    /// <summary>Ends the stream: writes the last <see cref="FlushOutputFrames"/> frames (zeros after the input).</summary>
    public int Flush(Span<double> output)
    {
        if (_flushed) throw new InvalidOperationException("The converter has already been flushed.");
        long total = OutputFrames(_inputFrames, SourceRate);
        int count = (int)(total - _produced);
        if (output.Length < count * Channels)
            throw new ArgumentException($"The output must hold {count} frames.", nameof(output));

        if (count > 0)
        {
            long lastIndex = (total - 1) * _bank.M / _bank.L;
            long end = lastIndex + (_bank.Taps - _bank.HalfLength) + 1;
            int zeros = (int)Math.Max(0, end - (_historyStart + _historyLength));
            Compact();
            EnsureCapacity(_historyLength + zeros);
            for (int c = 0; c < Channels; c++) _history[c].AsSpan(_historyLength, zeros).Clear();
            _historyLength += zeros;
        }
        int written = Produce(count, output);
        _flushed = true;
        return written;
    }

    /// <summary>Frames computable from the input up to absolute index <paramref name="end"/> (exclusive).</summary>
    private int Available(long end)
    {
        long last = end - 1 - (_bank.Taps - _bank.HalfLength);   // largest usable floor(k·M/L)
        if (last < 0) return 0;
        long available = ((last + 1) * _bank.L - 1) / _bank.M + 1;
        return (int)Math.Max(0, available - _produced);
    }

    private void Append(ReadOnlySpan<double> input, int frames)
    {
        Compact();
        EnsureCapacity(_historyLength + frames);
        if (Channels == 1)
        {
            input.CopyTo(_history[0].AsSpan(_historyLength));
        }
        else
        {
            var left = _history[0].AsSpan(_historyLength, frames);
            var right = _history[1].AsSpan(_historyLength, frames);
            for (int i = 0; i < frames; i++)
            {
                left[i] = input[2 * i];
                right[i] = input[2 * i + 1];
            }
        }
        _historyLength += frames;
    }

    /// <summary>Drops the samples no future output needs.</summary>
    private void Compact()
    {
        long firstNeeded = _produced * _bank.M / _bank.L - _bank.HalfLength + 1;
        int drop = (int)Math.Clamp(firstNeeded - _historyStart, 0, _historyLength);
        if (drop == 0) return;
        for (int c = 0; c < Channels; c++)
            Array.Copy(_history[c], drop, _history[c], 0, _historyLength - drop);
        _historyStart += drop;
        _historyLength -= drop;
    }

    private void EnsureCapacity(int length)
    {
        if (length <= _history[0].Length) return;
        int size = Math.Max(length, _history[0].Length * 2);
        for (int c = 0; c < Channels; c++) Array.Resize(ref _history[c], size);
    }

    private int Produce(int count, Span<double> output)
    {
        var bank = _bank;
        int taps = bank.Taps;
        var coefficients = bank.Coefficients;
        for (int j = 0; j < count; j++)
        {
            long k = _produced + j;
            long position = k * bank.M;
            long index = position / bank.L;
            int phase = (int)(position - index * bank.L);
            int offset = (int)(index - bank.HalfLength + 1 - _historyStart);

            for (int c = 0; c < Channels; c++)
            {
                var x = new ReadOnlySpan<double>(_history[c], offset, taps);
                double y;
                if (!bank.Interpolated)
                {
                    y = Dot(x, new ReadOnlySpan<double>(coefficients, phase * taps, taps));
                }
                else
                {
                    long grid = (long)phase * FirBank.GridRows;
                    int row = (int)(grid / bank.L);
                    long remainder = grid - (long)row * bank.L;
                    y = Dot(x, new ReadOnlySpan<double>(coefficients, row * taps, taps));
                    if (remainder != 0)
                    {
                        double next = Dot(x, new ReadOnlySpan<double>(coefficients, (row + 1) * taps, taps));
                        y += (double)remainder / bank.L * (next - y);
                    }
                }
                output[j * Channels + c] = y;
            }
        }
        _produced += count;
        return count;
    }

    /// <summary>Dot product with a fixed summation order: lane j of two 4-wide accumulators sums the terms i ≡ j (mod 8).</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static double Dot(ReadOnlySpan<double> x, ReadOnlySpan<double> h)
    {
        ref double xr = ref MemoryMarshal.GetReference(x);
        ref double hr = ref MemoryMarshal.GetReference(h);
        var a = Vector256<double>.Zero;
        var b = Vector256<double>.Zero;
        for (nuint i = 0; i < (nuint)h.Length; i += 8)
        {
            a += Vector256.LoadUnsafe(ref xr, i) * Vector256.LoadUnsafe(ref hr, i);
            b += Vector256.LoadUnsafe(ref xr, i + 4) * Vector256.LoadUnsafe(ref hr, i + 4);
        }
        var s = a + b;
        return (s.GetElement(0) + s.GetElement(1)) + (s.GetElement(2) + s.GetElement(3));
    }

    /// <summary>Coefficients of the polyphase filter for one source rate, computed once and shared (immutable).</summary>
    private sealed class FirBank
    {
        public const int GridRows = 2048;
        private const double DesignAttenuationDb = 112.0;
        private static readonly ConcurrentDictionary<int, Lazy<FirBank>> Cache = new();

        public int L { get; private init; }
        public int M { get; private init; }
        public int HalfLength { get; private init; }
        public int Taps { get; private init; }           // 2 × HalfLength rounded up to a multiple of 8 (zeros at the end)
        public int Rows { get; private init; }
        public bool Interpolated { get; private init; }
        public double[] Coefficients { get; private init; } = [];

        public static FirBank For(int rate) => Cache.GetOrAdd(rate, r => new Lazy<FirBank>(() => Build(r))).Value;

        private static FirBank Build(int f)
        {
            int g = Gcd(TargetRate, f);
            int l = TargetRate / g, m = f / g;

            double passEdge = Math.Min(20000.0, 0.45 * f);
            double stopEdge = Math.Min(22050.0, f / 2.0);
            double a = (passEdge + stopEdge) / f;                      // 2 × cutoff, in cycles per input sample
            double transition = (stopEdge - passEdge) / f;             // cycles per input sample
            double order = (DesignAttenuationDb - 7.95) / (2.285 * 2.0 * Math.PI * transition);
            int half = (int)Math.Ceiling(order / 2.0) + 1;
            int taps = (2 * half + 7) / 8 * 8;
            double beta = 0.1102 * (DesignAttenuationDb - 8.7);
            double i0Beta = DeterministicMath.BesselI0(beta);

            bool interpolated = l > GridRows;
            int rows = interpolated ? GridRows + 1 : l;
            int denominator = interpolated ? GridRows : l;
            var c = new double[rows * taps];
            for (int r = 0; r < rows; r++)
            {
                double fraction = (double)r / denominator;
                for (int i = 0; i < taps; i++)
                    c[r * taps + i] = Kernel(fraction + (half - 1 - i), a, half, beta, i0Beta);
            }
            return new FirBank { L = l, M = m, HalfLength = half, Taps = taps, Rows = rows, Interpolated = interpolated, Coefficients = c };
        }

        /// <summary>h(t) = sin(π·a·t)/(π·t) × Kaiser(t/H): unit DC gain, cutoff a/2 cycles per input sample.</summary>
        private static double Kernel(double t, double a, int half, double beta, double i0Beta)
        {
            if (t >= half || t <= -half) return 0.0;
            double x = t / half;
            double window = DeterministicMath.BesselI0(beta * Math.Sqrt(1.0 - x * x)) / i0Beta;
            double sinc = t == 0.0 ? a : DeterministicMath.SinPi(a * t) / (Math.PI * t);
            return sinc * window;
        }

        private static int Gcd(int x, int y)
        {
            while (y != 0) (x, y) = (y, x % y);
            return x;
        }
    }
}

/// <summary>
/// Elementary functions built only from correctly rounded IEEE-754 operations (+, −, ×, ÷, √, round-to-integer), so their
/// results are identical bit for bit on every platform and runtime (unlike Math.Sin, Math.Exp, which call the C runtime).
/// </summary>
internal static class DeterministicMath
{
    // (−1)^k π^(2k+1) / (2k+1)!, k = 0..12, computed with the same IEEE operations everywhere.
    private static readonly double[] SinPiSeries = BuildSinPiSeries();

    private static double[] BuildSinPiSeries()
    {
        var c = new double[13];
        c[0] = Math.PI;
        for (int k = 1; k < c.Length; k++)
            c[k] = -c[k - 1] * (Math.PI * Math.PI) / ((2.0 * k) * (2.0 * k + 1.0));
        return c;
    }

    /// <summary>sin(π·x): exact reduction to [−½, ½] by symmetry, then a Taylor polynomial in Horner form (error ≈ 10⁻¹⁶).</summary>
    public static double SinPi(double x)
    {
        double r = x - 2.0 * Math.Round(x * 0.5, MidpointRounding.ToEven);   // [−1, 1], sin(π·r) = sin(π·x)
        if (r > 0.5) r = 1.0 - r;                                              // sin(π(1 − r)) = sin(π·r)
        else if (r < -0.5) r = -1.0 - r;
        double r2 = r * r;
        double sum = SinPiSeries[^1];
        for (int k = SinPiSeries.Length - 2; k >= 0; k--) sum = sum * r2 + SinPiSeries[k];
        return sum * r;
    }

    /// <summary>Modified Bessel function I0(x) = Σ ((x/2)^k / k!)², summed until the terms no longer change the result.</summary>
    public static double BesselI0(double x)
    {
        double y = x * 0.5, term = 1.0, sum = 1.0;
        for (int k = 1; k < 500; k++)
        {
            double t = y / k;
            term *= t * t;
            double next = sum + term;
            if (next == sum) break;
            sum = next;
        }
        return sum;
    }
}
