using System.Buffers.Binary;

namespace DiscCheck.Core;

/// <summary>Reads PCM WAV files (RIFF, PCM or WAVE_FORMAT_EXTENSIBLE with PCM subformat).</summary>
public static class WavReader
{
    /// <summary>Opens <paramref name="path"/> and validates the 16 bit / 44.1 kHz stereo format.</summary>
    /// <exception cref="SourceFileException">See Requirement 14.16.</exception>
    public static PcmStream Open(string path)
    {
        var file = OpenFile(path);
        try
        {
            var (format, length) = Parse(path, file, cdOnly: true);
            return new WavPcmStream(file, format, length / 4);
        }
        catch
        {
            file.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Opens a WAV of any format of v2 Requirement 21.1: PCM 8/16/24/32-bit integer or 32-bit IEEE float, any rate and
    /// channel count (the conversion checks those), decoded to normalized doubles.
    /// </summary>
    /// <exception cref="SourceFileException">Unreadable, not a WAV, or another encoding or bit depth.</exception>
    public static SourcePcmStream OpenSource(string path)
    {
        var file = OpenFile(path);
        try
        {
            var (format, length) = Parse(path, file, cdOnly: false);
            return new WavSourceStream(file, format, length / (format.Channels * (format.BitsPerSample / 8)));
        }
        catch
        {
            file.Dispose();
            throw;
        }
    }

    private static FileStream OpenFile(string path)
    {
        try
        {
            return new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16, FileOptions.SequentialScan);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            throw new SourceFileException(path, SourceFileFailure.Unreadable, inner: e);
        }
    }

    /// <summary>Reads the header up to the data chunk; returns the format and the bytes of audio available.</summary>
    private static (PcmFormat Format, long Length) Parse(string path, FileStream file, bool cdOnly)
    {
        try
        {
            Span<byte> head = stackalloc byte[12];
            if (file.Read(head) < 12 || !head[..4].SequenceEqual("RIFF"u8) || !head[8..12].SequenceEqual("WAVE"u8))
            {
                throw new SourceFileException(path, SourceFileFailure.NotDecodable, "intestazione RIFF/WAVE assente");
            }

            PcmFormat? format = null;
            Span<byte> chunk = stackalloc byte[8];
            while (file.Read(chunk) == 8)
            {
                long size = BinaryPrimitives.ReadUInt32LittleEndian(chunk[4..]);
                if (chunk[..4].SequenceEqual("fmt "u8))
                {
                    format = ReadFormat(path, file, size, cdOnly);
                    if (cdOnly) SourceFileException.RequireCdAudio(path, format.Value);
                    SkipPad(file, size);
                }
                else if (chunk[..4].SequenceEqual("data"u8))
                {
                    if (format is null)
                    {
                        throw new SourceFileException(path, SourceFileFailure.NotDecodable, "chunk fmt assente prima di data");
                    }

                    long available = file.Length - file.Position;
                    long length = Math.Min(size, available); // tolerate truncated or streamed (size 0xFFFFFFFF) files
                    return (format.Value, length);
                }
                else
                {
                    file.Seek(size + (size & 1), SeekOrigin.Current);
                }
            }

            throw new SourceFileException(path, SourceFileFailure.NotDecodable, "chunk data assente");
        }
        catch (IOException e)
        {
            throw new SourceFileException(path, SourceFileFailure.Unreadable, inner: e);
        }
    }

    private static PcmFormat ReadFormat(string path, Stream s, long size, bool cdOnly)
    {
        if (size < 16)
        {
            throw new SourceFileException(path, SourceFileFailure.NotDecodable, "chunk fmt troncato");
        }

        Span<byte> f = stackalloc byte[16];
        s.ReadExactly(f);
        int tag = BinaryPrimitives.ReadUInt16LittleEndian(f);
        int channels = BinaryPrimitives.ReadUInt16LittleEndian(f[2..]);
        int rate = (int)BinaryPrimitives.ReadUInt32LittleEndian(f[4..]);
        int bits = BinaryPrimitives.ReadUInt16LittleEndian(f[14..]);

        long consumed = 16;
        if (tag == 0xFFFE && size >= 40)
        {
            Span<byte> ext = stackalloc byte[24];
            s.ReadExactly(ext);
            consumed += 24;
            tag = BinaryPrimitives.ReadUInt16LittleEndian(ext[8..]); // first 2 bytes of the SubFormat GUID
        }

        s.Seek(size - consumed, SeekOrigin.Current);
        if (cdOnly)
        {
            if (tag != 1)
            {
                throw new SourceFileException(path, SourceFileFailure.UnsupportedFormat, $"codifica WAV {tag} non PCM");
            }

            return new PcmFormat(rate, channels, bits);
        }

        // v2 Requirement 21.1: integer PCM of 8, 16, 24 or 32 bit, or 32-bit IEEE float.
        bool supported = tag switch
        {
            1 => bits is 8 or 16 or 24 or 32,
            3 => bits == 32,
            _ => false,
        };
        if (!supported || channels < 1)
        {
            throw new SourceFileException(path, SourceFileFailure.UnsupportedFormat,
                tag is 1 or 3 ? $"{bits} bit {(tag == 3 ? "in virgola mobile " : "")}non supportati" : $"codifica WAV {tag} non PCM");
        }

        return new PcmFormat(rate, channels, bits, IsFloat: tag == 3);
    }

    private static void SkipPad(Stream s, long size)
    {
        if ((size & 1) != 0)
        {
            s.Seek(1, SeekOrigin.Current);
        }
    }

    /// <summary>Little-endian samples of any supported depth to normalized doubles (see <see cref="SourcePcmStream"/>).</summary>
    private sealed class WavSourceStream(FileStream file, PcmFormat format, long totalFrames) : SourcePcmStream
    {
        private readonly int _bytesPerSample = format.BitsPerSample / 8;
        private readonly long _total = totalFrames;
        private long _remaining = totalFrames;
        private byte[] _buffer = [];

        public override PcmFormat Format => format;
        public override long TotalFrames => _total;

        public override int Read(Span<double> destination)
        {
            int frames = (int)Math.Min(destination.Length / format.Channels, _remaining);
            if (frames == 0) return 0;

            int samples = frames * format.Channels;
            int bytes = samples * _bytesPerSample;
            if (_buffer.Length < bytes) _buffer = new byte[bytes];
            int got = file.ReadAtLeast(_buffer.AsSpan(0, bytes), bytes, throwOnEndOfStream: false);
            int gotFrames = got / (_bytesPerSample * format.Channels);
            int n = gotFrames * format.Channels;
            var src = _buffer.AsSpan(0, n * _bytesPerSample);
            switch (format.BitsPerSample, format.IsFloat)
            {
                case (8, false):
                    for (int i = 0; i < n; i++) destination[i] = (src[i] - 128) / 128.0;
                    break;
                case (16, false):
                    for (int i = 0; i < n; i++) destination[i] = BinaryPrimitives.ReadInt16LittleEndian(src[(2 * i)..]) / 32768.0;
                    break;
                case (24, false):
                    for (int i = 0; i < n; i++)
                    {
                        int v = src[3 * i] | (src[3 * i + 1] << 8) | ((sbyte)src[3 * i + 2] << 16);
                        destination[i] = v / 8388608.0;
                    }
                    break;
                case (32, false):
                    for (int i = 0; i < n; i++) destination[i] = BinaryPrimitives.ReadInt32LittleEndian(src[(4 * i)..]) / 2147483648.0;
                    break;
                default:
                    for (int i = 0; i < n; i++)
                    {
                        float v = BinaryPrimitives.ReadSingleLittleEndian(src[(4 * i)..]);
                        // A non-finite value has no PCM meaning: NaN is silence, an infinity is full scale (and counted as limited).
                        destination[i] = float.IsNaN(v) ? 0 : float.IsInfinity(v) ? Math.Sign(v) * 2.0 : v;
                    }
                    break;
            }

            _remaining = gotFrames < frames ? 0 : _remaining - gotFrames;
            return gotFrames;
        }

        public override void Dispose() => file.Dispose();
    }

    private sealed class WavPcmStream(FileStream file, PcmFormat format, long totalFrames) : PcmStream
    {
        private long _remaining = totalFrames;
        private readonly long _total = totalFrames;

        public override PcmFormat Format => format;
        public override long TotalFrames => _total;

        public override int Read(Span<short> destination)
        {
            int frames = (int)Math.Min(destination.Length / 2, _remaining);
            if (frames == 0)
            {
                return 0;
            }

            var bytes = System.Runtime.InteropServices.MemoryMarshal.AsBytes(destination[..(frames * 2)]);
            int got = file.ReadAtLeast(bytes, bytes.Length, throwOnEndOfStream: false);
            int gotFrames = got / 4;
            if (!BitConverter.IsLittleEndian)
            {
                foreach (ref short v in destination[..(gotFrames * 2)])
                {
                    v = BinaryPrimitives.ReverseEndianness(v);
                }
            }

            _remaining = gotFrames < frames ? 0 : _remaining - gotFrames;
            return gotFrames;
        }

        public override void Dispose() => file.Dispose();
    }
}
