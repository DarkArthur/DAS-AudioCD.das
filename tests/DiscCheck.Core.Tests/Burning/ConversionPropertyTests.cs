using DiscCheck.Core.Burning;
using FsCheck.Xunit;
using static DiscCheck.Core.Tests.Burning.ConversionTestData;

namespace DiscCheck.Core.Tests.Burning;

public class ConversionPropertyTests
{
    // Standard rates plus integer rates with large L (interpolated phases) and small ones (37800 → 7/6, 64000 → 441/640).
    private static readonly int[] Rates = [.. StandardRates, 37800, 64000, 44101, 191999];

    // Feature: disccheck-burn, Property 17: Conversione deterministica e identità
    // **Validates: Requirements 21.6, 21.10**
    [Property(MaxTest = 100)]
    public bool Conversion_IsDeterministic_AndKeepsCdAudioUnchanged(int seed)
    {
        var rnd = new Random(seed);
        ulong ditherSeed = (ulong)rnd.NextInt64() ^ ((ulong)rnd.Next() << 40);

        // Same parameters and seed: identical output, whatever the block split.
        var (bits, isFloat) = Depths[rnd.Next(Depths.Length)];
        var format = new SourceFormat(StandardRates[rnd.Next(StandardRates.Length)], rnd.Next(1, 3), bits, isFloat);
        var plan = ConversionPlan.For(format, out _)!;
        var input = RandomPcm(rnd, format, rnd.Next(0, 3000));
        int frames = input.Length / format.Channels;
        var first = Convert(plan, ditherSeed, input, RandomBlocks(rnd, frames));
        var second = Convert(plan, ditherSeed, input, RandomBlocks(rnd, frames));
        if (!first.Output.AsSpan().SequenceEqual(second.Output) || first.Clipped != second.Clipped) return false;

        // 16 bit / 44.100 Hz stereo: the output is the input.
        var stereo = RandomPcm(rnd, SourceFormat.CdAudio, rnd.Next(0, 3000));
        var identity = Convert(ConversionPlan.For(SourceFormat.CdAudio, out _)!, ditherSeed, stereo, RandomBlocks(rnd, stereo.Length / 2));
        if (identity.Output.Length != stereo.Length) return false;
        for (int i = 0; i < stereo.Length; i++)
            if (identity.Output[i] != (short)(stereo[i] * 32768)) return false;

        // 16 bit / 44.100 Hz mono: each output channel is the input.
        var monoFormat = new SourceFormat(44100, 1, 16, false);
        var mono = RandomPcm(rnd, monoFormat, rnd.Next(0, 3000));
        var duplicated = Convert(ConversionPlan.For(monoFormat, out _)!, ditherSeed, mono, RandomBlocks(rnd, mono.Length));
        if (duplicated.Output.Length != 2 * mono.Length) return false;
        for (int i = 0; i < mono.Length; i++)
        {
            short expected = (short)(mono[i] * 32768);
            if (duplicated.Output[2 * i] != expected || duplicated.Output[2 * i + 1] != expected) return false;
        }
        return identity.Clipped == 0 && duplicated.Clipped == 0;
    }

    // Feature: disccheck-burn, Property 18: Lunghezza dell'uscita del ricampionamento
    // **Validates: Requirements 21.4, 21.11**
    [Property(MaxTest = 100)]
    public bool ResampledLength_IsRounded_AndIndependentOfTheBlocks(int seed)
    {
        var rnd = new Random(seed);
        int rate = Rates[rnd.Next(Rates.Length)];
        int channels = rnd.Next(1, 3);
        int frames = rnd.Next(4) == 0 ? rnd.Next(0, 20) : rnd.Next(0, 4000);
        var format = new SourceFormat(rate, channels, 24, false);
        var input = RandomPcm(rnd, format, frames);
        long expected = (long)Math.Round((decimal)frames * 44100 / rate, MidpointRounding.AwayFromZero);
        if (PcmConverter.OutputFrames(frames, rate) != expected) return false;

        var plan = ConversionPlan.For(format, out _)!;
        var single = Convert(plan, 11, input);
        var split = Convert(plan, 11, input, RandomBlocks(rnd, frames));
        if (single.Output.Length != 2 * expected || !split.Output.AsSpan().SequenceEqual(single.Output)) return false;

        if (rate == 44100) return true;
        var resampledSingle = Resample(rate, channels, input);
        var resampledSplit = Resample(rate, channels, input, RandomBlocks(rnd, frames));
        return resampledSingle.Length == expected * channels && resampledSplit.AsSpan().SequenceEqual(resampledSingle);
    }
}
