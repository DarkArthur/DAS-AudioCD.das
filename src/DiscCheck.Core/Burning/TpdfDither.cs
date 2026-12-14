namespace DiscCheck.Core.Burning;

/// <summary>
/// Reduction to 16 bit with TPDF dither of ±1 LSB (v2 Req. 21.5, 21.7): d = u₁ + u₂ with u₁, u₂ independent and uniform in
/// [−½, ½) LSB, added before rounding; no noise shaping. The generator is xoshiro256** seeded through SplitMix64 (both fully
/// specified integer algorithms, so the sequence for a seed never changes; System.Random is not used because its algorithm is
/// not guaranteed across .NET versions).
/// </summary>
public sealed class TpdfDither
{
    private readonly Xoshiro256StarStar _random;
    private long _clipped;

    public TpdfDither(ulong seed) => _random = new Xoshiro256StarStar(seed);

    /// <summary>Samples limited to the 16-bit range so far (Req. 21.7).</summary>
    public long ClippedSamples => _clipped;

    /// <summary>The next dither value, in LSB: triangular on (−1, 1), mean 0, variance 1/6.</summary>
    public double Next() => _random.NextUniform() + _random.NextUniform();

    /// <summary>Adds the dither to <paramref name="value"/> (in LSB, i.e. normalized × 32768), rounds and limits it.</summary>
    public short Quantize(double value) => Pcm16.RoundAndClip(value + Next(), ref _clipped);
}

/// <summary>Rounding of a value in 16-bit LSB to a sample.</summary>
public static class Pcm16
{
    /// <summary>Full scale: a normalized sample v in [−1, 1) is v × 32768 LSB.</summary>
    public const double Scale = 32768.0;

    /// <summary>
    /// Rounds to the nearest integer (ties to even, IEEE roundToIntegralTiesToEven) and limits to [−32768, 32767], counting
    /// the limited samples in <paramref name="clipped"/>. No gain change.
    /// </summary>
    public static short RoundAndClip(double value, ref long clipped)
    {
        double r = Math.Round(value, MidpointRounding.ToEven);
        if (r > short.MaxValue) { clipped++; return short.MaxValue; }
        if (r < short.MinValue) { clipped++; return short.MinValue; }
        if (double.IsNaN(r)) { clipped++; return 0; }
        return (short)r;
    }
}

/// <summary>Channel handling (v2 Req. 21.6): a mono source is copied unchanged on left and right.</summary>
public static class ChannelMapper
{
    /// <summary>
    /// Expands in place the first <c>buffer.Length / 2</c> mono samples of <paramref name="buffer"/> into interleaved stereo
    /// pairs (L = R = mono), bit-exact.
    /// </summary>
    public static void MonoToStereoInPlace(Span<short> buffer)
    {
        if (buffer.Length % 2 != 0) throw new ArgumentException("The buffer must hold whole stereo frames.", nameof(buffer));
        for (int i = buffer.Length / 2 - 1; i >= 0; i--)
        {
            short v = buffer[i];
            buffer[2 * i] = v;
            buffer[2 * i + 1] = v;
        }
    }
}

/// <summary>xoshiro256** 1.0 (Blackman, Vigna), state initialized from the seed with SplitMix64.</summary>
internal sealed class Xoshiro256StarStar
{
    private ulong _s0, _s1, _s2, _s3;

    public Xoshiro256StarStar(ulong seed)
    {
        _s0 = SplitMix64(ref seed);
        _s1 = SplitMix64(ref seed);
        _s2 = SplitMix64(ref seed);
        _s3 = SplitMix64(ref seed);
    }

    private static ulong SplitMix64(ref ulong x)
    {
        ulong z = x += 0x9E3779B97F4A7C15UL;
        z = (z ^ (z >> 30)) * 0xBF58476D1CE4E5B9UL;
        z = (z ^ (z >> 27)) * 0x94D049BB133111EBUL;
        return z ^ (z >> 31);
    }

    public ulong NextUInt64()
    {
        ulong result = ulong.RotateLeft(_s1 * 5, 7) * 9;
        ulong t = _s1 << 17;
        _s2 ^= _s0;
        _s3 ^= _s1;
        _s1 ^= _s2;
        _s0 ^= _s3;
        _s2 ^= t;
        _s3 = ulong.RotateLeft(_s3, 45);
        return result;
    }

    /// <summary>Uniform on [−½, ½): the top 53 bits as a multiple of 2⁻⁵³, minus ½ (all exact).</summary>
    public double NextUniform() => (NextUInt64() >> 11) * (1.0 / (1UL << 53)) - 0.5;
}
