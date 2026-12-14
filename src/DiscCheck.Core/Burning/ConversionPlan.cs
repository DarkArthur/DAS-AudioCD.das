using System.Globalization;

namespace DiscCheck.Core.Burning;

/// <summary>
/// PCM format of a Source as read from its file (v2 Req. 21.1). <see cref="IsFloat"/> is true only for 32-bit IEEE float
/// WAV data; the Core does not know the container, so restricting float to WAV is the reader's job.
/// </summary>
public sealed record SourceFormat(int SampleRate, int Channels, int BitsPerSample, bool IsFloat)
{
    /// <summary>16 bit, 44.100 Hz, stereo, integer: the only format the Red Book accepts.</summary>
    public static SourceFormat CdAudio { get; } = new(SampleRateConverter.TargetRate, 2, 16, false);
}

/// <summary>
/// Operations needed to turn a Source of format <see cref="Source"/> into 16 bit / 44.100 Hz / stereo (v2 Req. 21.1, 21.2,
/// 21.5, 21.6). Pure: built only by <see cref="For"/>.
/// </summary>
/// <remarks>
/// Dither rule: the result is dithered to 16 bit iff it carries more than 16 bits of precision, i.e. iff it is resampled
/// (the filter output is a real number), or the source has more than 16 integer bits, or it is floating point. An 8-bit
/// integer source at 44.100 Hz is therefore <b>not</b> dithered: every 8-bit value maps exactly onto a 16-bit value
/// (v × 256), so the extension is lossless and adding noise would only degrade it. A 16-bit mono source at 44.100 Hz is only
/// duplicated on both channels, bit-exact (Req. 21.6).
/// </remarks>
public sealed record ConversionPlan
{
    public const int MinSampleRate = 32000;
    public const int MaxSampleRate = 192000;

    private static readonly CultureInfo It = CultureInfo.GetCultureInfo("it-IT");

    private ConversionPlan(SourceFormat source)
    {
        Source = source;
        Resample = source.SampleRate != SampleRateConverter.TargetRate;
        Dither = Resample || source.BitsPerSample > 16 || source.IsFloat;
        DuplicateMono = source.Channels == 1;
    }

    public SourceFormat Source { get; }

    /// <summary>The sample rate differs from 44.100 Hz: polyphase resampling (<see cref="SampleRateConverter"/>).</summary>
    public bool Resample { get; }

    /// <summary>The result has more than 16 bits of precision: TPDF dither before rounding (<see cref="TpdfDither"/>).</summary>
    public bool Dither { get; }

    /// <summary>The source is mono: the channel is copied to left and right (<see cref="ChannelMapper"/>).</summary>
    public bool DuplicateMono { get; }

    /// <summary>The source is already 16 bit / 44.100 Hz / stereo integer: the output equals the input.</summary>
    public bool IsIdentity => !Resample && !Dither && !DuplicateMono && Source.BitsPerSample == 16 && !Source.IsFloat;

    /// <summary>
    /// The plan for <paramref name="format"/>, or null with an Italian <paramref name="reason"/> when the format is outside
    /// Req. 21.1 (rate 32.000-192.000 Hz, 8/16/24/32-bit integer or 32-bit float, 1 or 2 channels).
    /// </summary>
    public static ConversionPlan? For(SourceFormat format, out string? reason)
    {
        ArgumentNullException.ThrowIfNull(format);
        reason = Reject(format);
        return reason is null ? new ConversionPlan(format) : null;
    }

    private static string? Reject(SourceFormat f)
    {
        if (f.Channels is not (1 or 2))
            return $"Numero di canali non supportato: {f.Channels} (ammessi 1 o 2).";
        if (f.SampleRate is < MinSampleRate or > MaxSampleRate)
            return $"Frequenza di campionamento non supportata: {N(f.SampleRate)} Hz (ammessa tra {N(MinSampleRate)} e {N(MaxSampleRate)} Hz).";
        if (f.IsFloat && f.BitsPerSample != 32)
            return $"Campioni in virgola mobile a {f.BitsPerSample} bit non supportati (ammessi solo a 32 bit).";
        if (!f.IsFloat && f.BitsPerSample is not (8 or 16 or 24 or 32))
            return $"Profondità non supportata: {f.BitsPerSample} bit (ammesse 8, 16, 24 o 32 bit interi, o 32 bit in virgola mobile).";
        return null;
    }

    /// <summary>The planned operations as Italian lines for the conversion summary (Req. 21.2).</summary>
    public IReadOnlyList<string> Describe()
    {
        if (IsIdentity) return ["Nessuna conversione: il formato è già 16 bit / 44.100 Hz stereo"];

        var lines = new List<string>();
        if (Resample)
            lines.Add($"Ricampionamento da {N(Source.SampleRate)} Hz a {N(SampleRateConverter.TargetRate)} Hz");
        if (Dither)
            lines.Add(Source.IsFloat ? "Riduzione da 32 bit in virgola mobile a 16 bit con dither TPDF"
                : Source.BitsPerSample > 16 ? $"Riduzione da {Source.BitsPerSample} a 16 bit con dither TPDF"
                : "Riduzione a 16 bit con dither TPDF dopo il ricampionamento");
        else if (Source.BitsPerSample == 8)
            lines.Add("Estensione da 8 a 16 bit senza dither (conversione esatta)");
        if (DuplicateMono)
            lines.Add("Canale mono duplicato su entrambi i canali");
        return lines;
    }

    private static string N(int value) => value.ToString("N0", It);
}
