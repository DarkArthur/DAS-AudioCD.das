namespace DiscCheck.Core;

/// <summary>PCM format of a Sorgente file. <see cref="IsFloat"/>: IEEE float samples (32-bit WAV only, v2 Requirement 21.1).</summary>
public readonly record struct PcmFormat(int SampleRate, int Channels, int BitsPerSample, bool IsFloat = false)
{
    /// <summary>Red Book format required by Requirements 14.1 and 14.16: 16 bit, 44.1 kHz, stereo.</summary>
    public static readonly PcmFormat CdAudio = new(44100, 2, 16);

    public bool IsCdAudio => this == CdAudio;

    /// <summary>"96.000 Hz, 24 bit, 2 canali" (Italian, for messages and the project file).</summary>
    public string Describe() =>
        $"{SampleRate.ToString("N0", System.Globalization.CultureInfo.GetCultureInfo("it-IT"))} Hz, {BitsPerSample} bit{(IsFloat ? " in virgola mobile" : "")}, {Channels} {(Channels == 1 ? "canale" : "canali")}";
}

/// <summary>Why a Sorgente file was rejected (Requirement 14.16).</summary>
public enum SourceFileFailure { Unreadable, NotDecodable, UnsupportedFormat }

/// <summary>Raised when a Sorgente file cannot be used. Carries the file and the reason (Requirement 14.16).</summary>
public sealed class SourceFileException : Exception
{
    public SourceFileException(string path, SourceFileFailure reason, string? detail = null, Exception? inner = null)
        : base($"{path}: {Describe(reason)}{(string.IsNullOrEmpty(detail) ? "" : $" ({detail})")}", inner)
    {
        Path = path;
        Reason = reason;
    }

    public string Path { get; }
    public SourceFileFailure Reason { get; }

    public static string Describe(SourceFileFailure reason) => reason switch
    {
        SourceFileFailure.Unreadable => "non leggibile",
        SourceFileFailure.NotDecodable => "non decodificabile",
        _ => "formato non supportato",
    };

    /// <summary>Throws <see cref="SourceFileFailure.UnsupportedFormat"/> unless <paramref name="format"/> is 16 bit / 44.1 kHz stereo.</summary>
    public static void RequireCdAudio(string path, PcmFormat format)
    {
        if (!format.IsCdAudio)
        {
            throw new SourceFileException(path, SourceFileFailure.UnsupportedFormat,
                $"{format.BitsPerSample} bit, {format.SampleRate} Hz, {format.Channels} canali");
        }
    }
}

/// <summary>Sequential decoded PCM of one Sorgente file. Always 16 bit / 44.1 kHz stereo once opened by a reader.</summary>
public abstract class PcmStream : IDisposable
{
    public abstract PcmFormat Format { get; }

    /// <summary>Total stereo sample frames (588 per sector, Requirement 14.3).</summary>
    public abstract long TotalFrames { get; }

    /// <summary>Reads up to <c>destination.Length / 2</c> frames as interleaved L,R 16-bit samples. Returns the frames read, 0 at the end.</summary>
    public abstract int Read(Span<short> destination);

    public virtual void Dispose() { }
}

/// <summary>
/// Decoded PCM of a Sorgente file in any supported format (v2 Requirement 21.1), as interleaved doubles normalized to
/// full scale: integer v / 2^(bits-1) (8-bit WAV, unsigned, (u - 128) / 128), float as stored. Used by the conversion and
/// to read the format of files that are not 16 bit / 44.1 kHz stereo; the v1 verification keeps <see cref="PcmStream"/>.
/// </summary>
public abstract class SourcePcmStream : IDisposable
{
    public abstract PcmFormat Format { get; }

    /// <summary>Total sample frames at <see cref="PcmFormat.SampleRate"/>.</summary>
    public abstract long TotalFrames { get; }

    /// <summary>Reads up to <c>destination.Length / Channels</c> frames. Returns the frames read, 0 at the end.</summary>
    public abstract int Read(Span<double> destination);

    public virtual void Dispose() { }
}

/// <summary>Decodes FLAC files into PCM. The only entry point to the D1 decoder (Requirement 25.9).</summary>
public interface IFlacDecoder
{
    /// <exception cref="SourceFileException">File unreadable, not decodable or not 16 bit / 44.1 kHz stereo.</exception>
    PcmStream Decode(string path);

    /// <summary>Decodes a FLAC file of any bit depth, rate and channel count (v2 Requirement 21.1).</summary>
    /// <exception cref="SourceFileException">File unreadable or not decodable.</exception>
    SourcePcmStream DecodeSource(string path) =>
        throw new SourceFileException(path, SourceFileFailure.UnsupportedFormat, "decodifica ad alta risoluzione non disponibile");
}
