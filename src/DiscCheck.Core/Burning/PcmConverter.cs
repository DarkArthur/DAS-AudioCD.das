namespace DiscCheck.Core.Burning;

/// <summary>
/// Streaming conversion of a Source to 16 bit / 44.100 Hz / stereo according to a <see cref="ConversionPlan"/> (v2 Req. 21.4-21.7,
/// 21.10, 21.11): resampling (<see cref="SampleRateConverter"/>), TPDF dither (<see cref="TpdfDither"/>), mono duplication
/// (<see cref="ChannelMapper"/>). Pure: no file access; the caller feeds blocks and writes the result.
/// </summary>
/// <remarks>
/// <para><b>Input</b>: interleaved normalized doubles with <c>Plan.Source.Channels</c> channels, in blocks of any size. Integer
/// samples are v / 2^(bits−1) (int16 v / 32768, int24 v / 8388608, int32 v / 2147483648; 8-bit WAV, which is unsigned,
/// (u − 128) / 128); float samples are used as they are. Values ≥ 1 are allowed and are limited at the output.</para>
/// <para><b>Output</b>: interleaved stereo <see cref="short"/> (L, R). Each value is round(v × 32768 [+ dither]) limited to
/// [−32768, 32767]; rounding is to the nearest integer, ties to even. Without dither (identity, 16-bit mono, 8-bit at
/// 44.100 Hz) the output is the exact 16-bit value of the input. A mono source is dithered once and then duplicated, so
/// left and right stay identical.</para>
/// <para><b>Determinism</b>: the same plan, seed and input give the same output bit for bit, whatever the block split; the
/// dither draws two uniforms per sample, frame by frame, left before right. Changing anything that alters the output
/// requires a new <see cref="AlgorithmVersion"/>.</para>
/// </remarks>
public sealed class PcmConverter
{
    /// <summary>Identifier of this algorithm, recorded in the Burn_Project with the seed (Req. 21.3).</summary>
    public const string AlgorithmVersion = "disccheck-src/1";

    private readonly SampleRateConverter? _resampler;
    private readonly TpdfDither? _dither;
    private readonly int _channels;
    private double[] _scratch = [];
    private long _clipped;
    private long _inputFrames, _outputFrames;
    private bool _flushed;

    public PcmConverter(ConversionPlan plan, ulong seed)
    {
        ArgumentNullException.ThrowIfNull(plan);
        Plan = plan;
        Seed = seed;
        _channels = plan.Source.Channels;
        if (plan.Resample) _resampler = new SampleRateConverter(plan.Source.SampleRate, _channels);
        if (plan.Dither) _dither = new TpdfDither(seed);
    }

    public ConversionPlan Plan { get; }
    public ulong Seed { get; }

    /// <summary>Samples (not frames; a duplicated mono sample counts once) limited to full scale so far (Req. 21.7).</summary>
    public long ClippedSamples => _clipped + (_dither?.ClippedSamples ?? 0);

    public long InputFrames => _inputFrames;
    public long OutputFramesWritten => _outputFrames;

    /// <summary>Output frames for <paramref name="inputFrames"/> input frames at <paramref name="sampleRate"/>: round(n × 44.100 / f), half away from zero.</summary>
    public static long OutputFrames(long inputFrames, int sampleRate) => SampleRateConverter.OutputFrames(inputFrames, sampleRate);

    /// <summary>Upper bound of the frames one <see cref="Process"/> call with <paramref name="inputFrames"/> frames writes (the output needs twice as many shorts).</summary>
    public int MaxOutputFrames(int inputFrames)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(inputFrames);
        return _resampler?.MaxOutputFrames(inputFrames) ?? inputFrames;
    }

    /// <summary>Exact number of frames the next <see cref="Flush"/> writes.</summary>
    public int FlushOutputFrames => _flushed ? 0 : _resampler?.FlushOutputFrames ?? 0;

    /// <summary>
    /// Converts one block; returns the stereo frames written to <paramref name="output"/>, which must hold
    /// 2 × <see cref="MaxOutputFrames"/> shorts. Without resampling every input frame gives one output frame at once.
    /// </summary>
    public int Process(ReadOnlySpan<double> input, Span<short> output)
    {
        if (_flushed) throw new InvalidOperationException("The converter has already been flushed.");
        if (input.Length % _channels != 0) throw new ArgumentException("The input must contain whole frames.", nameof(input));
        int frames = input.Length / _channels;
        int max = MaxOutputFrames(frames);
        if (output.Length < 2 * max)
            throw new ArgumentException($"The output must hold {max} stereo frames.", nameof(output));

        _inputFrames += frames;
        if (_resampler is null) return Emit(input, output);

        EnsureScratch(max);
        int produced = _resampler.Process(input, _scratch);
        return Emit(_scratch.AsSpan(0, produced * _channels), output);
    }

    /// <summary>Ends the stream and writes the last <see cref="FlushOutputFrames"/> frames; afterwards the total output is exactly <see cref="OutputFrames"/>.</summary>
    public int Flush(Span<short> output)
    {
        if (_flushed) throw new InvalidOperationException("The converter has already been flushed.");
        int count = FlushOutputFrames;
        if (output.Length < 2 * count)
            throw new ArgumentException($"The output must hold {count} stereo frames.", nameof(output));
        _flushed = true;
        if (_resampler is null) return 0;

        EnsureScratch(count);
        int produced = _resampler.Flush(_scratch);
        return Emit(_scratch.AsSpan(0, produced * _channels), output);
    }

    private void EnsureScratch(int frames)
    {
        if (_scratch.Length < frames * _channels) _scratch = new double[Math.Max(frames * _channels, 2 * _scratch.Length)];
    }

    private int Emit(ReadOnlySpan<double> samples, Span<short> output)
    {
        int frames = samples.Length / _channels;
        var target = output[..(_channels == 2 ? 2 * frames : frames)];
        if (_dither is { } dither)
        {
            for (int i = 0; i < target.Length; i++) target[i] = dither.Quantize(samples[i] * Pcm16.Scale);
        }
        else
        {
            for (int i = 0; i < target.Length; i++) target[i] = Pcm16.RoundAndClip(samples[i] * Pcm16.Scale, ref _clipped);
        }
        if (_channels == 1) ChannelMapper.MonoToStereoInPlace(output[..(2 * frames)]);
        _outputFrames += frames;
        return frames;
    }
}
