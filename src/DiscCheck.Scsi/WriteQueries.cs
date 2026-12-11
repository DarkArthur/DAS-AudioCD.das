namespace DiscCheck.Scsi;

/// <summary>CD Mastering feature 0x002E of GET CONFIGURATION (MMC-6 5.3.18): what the drive can write in SAO/raw.</summary>
public sealed record CdMasteringCapabilities(
    bool Current,
    bool BufferUnderrunFree,
    bool Sao,
    bool RawMultiSession,
    bool Raw,
    bool TestWrite,
    bool CdRw,
    bool RwSubcode,
    int MaxCueSheetLength);

/// <summary>Disc status field of READ DISC INFORMATION (byte 2, bits 1-0).</summary>
public enum RecordingStatus { Blank = 0, Appendable = 1, Complete = 2, Other = 3 }

/// <summary>Standard disc information of READ DISC INFORMATION (0x51), MMC-6 6.22.</summary>
/// <param name="LastPossibleLeadOutLba">Start of the last possible lead-out (CD-R/RW capacity), or null when the drive reports FF:FF:FF.</param>
public sealed record DiscInformation(
    RecordingStatus Status,
    bool Erasable,
    int LastSessionState,
    int FirstTrack,
    int Sessions,
    int FirstTrackInLastSession,
    int LastTrackInLastSession,
    byte DiscType,
    int? LastSessionLeadInLba,
    int? LastPossibleLeadOutLba);

/// <summary>Track information of READ TRACK INFORMATION (0x52), MMC-6 6.27.</summary>
public sealed record TrackInformation(
    int TrackNumber,
    int SessionNumber,
    int TrackMode,
    bool Blank,
    int TrackStartLba,
    int? NextWritableAddress,
    int FreeBlocks,
    int TrackSize);

/// <summary>READ BUFFER CAPACITY (0x5C) in bytes.</summary>
public sealed record BufferCapacity(long TotalBytes, long FreeBytes);

/// <summary>Write type of the Write Parameters mode page.</summary>
public enum WriteType { Packet = 0, TrackAtOnce = 1, SessionAtOnce = 2, Raw = 3, Other = -1 }

/// <summary>Write Parameters mode page 0x05 (MMC-6 7.5.4). <see cref="Page"/> keeps the page bytes for MODE SELECT in B2.</summary>
public sealed partial record WriteParametersPage(
    bool BufferUnderrunFree,
    bool TestWrite,
    WriteType WriteType,
    int MultiSession,
    bool Copy,
    int TrackMode,
    int DataBlockType,
    int SessionFormat,
    byte[] Page);

/// <summary>Write part of MODE SENSE page 0x2A (MMC-3 and later).</summary>
public sealed record ModePage2AWriteData(
    bool CdRWrite,
    bool CdRwWrite,
    bool TestWrite,
    int MaxWriteSpeedKBps,
    int CurrentWriteSpeedKBps,
    IReadOnlyList<int> WriteSpeedsKBps);

public static partial class MmcParsers
{
    public const ushort CdMasteringFeature = 0x002E;
    public const int DiscInformationMinLength = 24;
    public const int TrackInformationMinLength = 28;
    public const int BufferCapacityMinLength = 12;

    /// <summary>
    /// Finds feature 0x002E in a GET CONFIGURATION response. Success with null means the drive does not report the
    /// feature (no SAO writing); a descriptor shorter than 8 bytes is a parse error.
    /// </summary>
    public static MmcResult<CdMasteringCapabilities?> ParseCdMasteringFeature(ReadOnlySpan<byte> data)
    {
        const string name = "GET CONFIGURATION 0x002E";
        var payload = ParseConfigurationPayload(data);
        if (!payload.TryGetValue(out var bytes))
            return MmcResult<CdMasteringCapabilities?>.Fail(payload.Error!);

        int p = 8;
        while (p + 4 <= bytes.Length)
        {
            int code = (bytes[p] << 8) | bytes[p + 1];
            int length = bytes[p + 3];
            if (code == CdMasteringFeature)
            {
                if (length < 4 || p + 8 > bytes.Length)
                    return MmcResult<CdMasteringCapabilities?>.Fail(new MmcError.ParseError(name, p + 8, bytes.Length));

                byte b = bytes[p + 4];
                return MmcResult<CdMasteringCapabilities?>.Ok(new CdMasteringCapabilities(
                    Current: (bytes[p + 2] & 0x01) != 0,
                    BufferUnderrunFree: (b & 0x40) != 0,
                    Sao: (b & 0x20) != 0,
                    RawMultiSession: (b & 0x10) != 0,
                    Raw: (b & 0x08) != 0,
                    TestWrite: (b & 0x04) != 0,
                    CdRw: (b & 0x02) != 0,
                    RwSubcode: (b & 0x01) != 0,
                    MaxCueSheetLength: (bytes[p + 5] << 16) | (bytes[p + 6] << 8) | bytes[p + 7]));
            }
            p += 4 + length;
        }
        return MmcResult<CdMasteringCapabilities?>.Ok(null);
    }

    public static MmcResult<DiscInformation> ParseDiscInformation(ReadOnlySpan<byte> data)
    {
        if (data.Length < DiscInformationMinLength)
            return MmcResult<DiscInformation>.Fail(new MmcError.ParseError("READ DISC INFORMATION", DiscInformationMinLength, data.Length));

        return MmcResult<DiscInformation>.Ok(new DiscInformation(
            Status: (RecordingStatus)(data[2] & 0x03),
            Erasable: (data[2] & 0x10) != 0,
            LastSessionState: (data[2] >> 2) & 0x03,
            FirstTrack: data[3],
            Sessions: data[4],
            FirstTrackInLastSession: data[5],
            LastTrackInLastSession: data[6],
            DiscType: data[8],
            LastSessionLeadInLba: MsfToLba(data[17], data[18], data[19]),
            LastPossibleLeadOutLba: MsfToLba(data[21], data[22], data[23])));
    }

    public static MmcResult<TrackInformation> ParseTrackInformation(ReadOnlySpan<byte> data)
    {
        if (data.Length < TrackInformationMinLength)
            return MmcResult<TrackInformation>.Fail(new MmcError.ParseError("READ TRACK INFORMATION", TrackInformationMinLength, data.Length));

        bool nwaValid = (data[7] & 0x01) != 0;
        return MmcResult<TrackInformation>.Ok(new TrackInformation(
            TrackNumber: data[2],
            SessionNumber: data[3],
            TrackMode: data[5] & 0x0F,
            Blank: (data[6] & 0x40) != 0,
            TrackStartLba: BigEndian32(data[8..]),
            NextWritableAddress: nwaValid ? BigEndian32(data[12..]) : null,
            FreeBlocks: BigEndian32(data[16..]),
            TrackSize: BigEndian32(data[24..])));
    }

    public static MmcResult<BufferCapacity> ParseBufferCapacity(ReadOnlySpan<byte> data)
    {
        if (data.Length < BufferCapacityMinLength)
            return MmcResult<BufferCapacity>.Fail(new MmcError.ParseError("READ BUFFER CAPACITY", BufferCapacityMinLength, data.Length));

        return MmcResult<BufferCapacity>.Ok(new BufferCapacity((uint)BigEndian32(data[4..]), (uint)BigEndian32(data[8..])));
    }

    /// <summary>Parses page 0x05 from a MODE SENSE(10) response (mode parameter header + block descriptors + page).</summary>
    public static MmcResult<WriteParametersPage> ParseWriteParametersPage(ReadOnlySpan<byte> data)
    {
        const string name = "MODE SENSE(10) 0x05";
        if (!TryLocatePage(data, 0x05, 16, name, out int p, out var error))
            return MmcResult<WriteParametersPage>.Fail(error!);

        int pageLength = Math.Min(data[p + 1] + 2, data.Length - p);
        int wt = data[p + 2] & 0x0F;
        return MmcResult<WriteParametersPage>.Ok(new WriteParametersPage(
            BufferUnderrunFree: (data[p + 2] & 0x40) != 0,
            TestWrite: (data[p + 2] & 0x10) != 0,
            WriteType: wt <= 3 ? (WriteType)wt : WriteType.Other,
            MultiSession: data[p + 3] >> 6,
            Copy: (data[p + 3] & 0x10) != 0,
            TrackMode: data[p + 3] & 0x0F,
            DataBlockType: data[p + 4] & 0x0F,
            SessionFormat: data[p + 8],
            Page: data.Slice(p, pageLength).ToArray()));
    }

    /// <summary>
    /// Parses the write capabilities of page 0x2A: byte 3 (CD-R/CD-RW/test write), bytes 18-19 and 28-29 (max and
    /// current write speed) and the write speed descriptors (count at bytes 30-31, 4 bytes each from byte 32).
    /// Descriptors beyond the received data are ignored.
    /// </summary>
    public static MmcResult<ModePage2AWriteData> ParseModePage2AWrite(ReadOnlySpan<byte> data)
    {
        const string name = "MODE SENSE(10) 0x2A";
        if (!TryLocatePage(data, 0x2A, 4, name, out int p, out var error))
            return MmcResult<ModePage2AWriteData>.Fail(error!);

        var page = data[p..Math.Min(data.Length, p + data[p + 1] + 2)];

        var speeds = new List<int>();
        int count = U16(page, 30);
        for (int i = 0; i < count && 32 + i * 4 + 3 < page.Length; i++)
        {
            int kbps = U16(page, 32 + i * 4 + 2);
            if (kbps > 0 && !speeds.Contains(kbps)) speeds.Add(kbps);
        }
        speeds.Sort((a, b) => b.CompareTo(a));

        int current = U16(page, 28);
        return MmcResult<ModePage2AWriteData>.Ok(new ModePage2AWriteData(
            CdRWrite: (page[3] & 0x01) != 0,
            CdRwWrite: (page[3] & 0x02) != 0,
            TestWrite: (page[3] & 0x04) != 0,
            MaxWriteSpeedKBps: speeds.Count > 0 ? speeds[0] : U16(page, 18),
            CurrentWriteSpeedKBps: current > 0 ? current : U16(page, 20),
            WriteSpeedsKBps: speeds));
    }

    private static bool TryLocatePage(ReadOnlySpan<byte> data, byte pageCode, int minPageBytes, string name, out int page, out MmcError? error)
    {
        page = 0;
        error = null;
        if (data.Length < 8 + minPageBytes)
        {
            error = new MmcError.ParseError(name, 8 + minPageBytes, data.Length);
            return false;
        }
        page = 8 + ((data[6] << 8) | data[7]);
        if (data.Length < page + minPageBytes)
        {
            error = new MmcError.ParseError(name, page + minPageBytes, data.Length);
            return false;
        }
        if ((data[page] & 0x3F) != pageCode)
        {
            error = new MmcError.ParseError(name, page + minPageBytes, 0);
            return false;
        }
        return true;
    }

    /// <summary>
    /// MSF (CD absolute time) to LBA; FF:FF:FF or out-of-range fields give null. Minutes 90-99 are the lead-in area,
    /// before LBA -150 (MMC: LBA = frames - 450.150).
    /// </summary>
    public static int? MsfToLba(byte m, byte s, byte f)
    {
        if (m > 99 || s >= 60 || f >= 75) return null;
        int frames = (m * 60 + s) * 75 + f;
        return m >= 90 ? frames - 450_150 : frames - 150;
    }

    private static int U16(ReadOnlySpan<byte> d, int i) => i + 1 < d.Length ? (d[i] << 8) | d[i + 1] : 0;

    private static int BigEndian32(ReadOnlySpan<byte> d) => (d[0] << 24) | (d[1] << 16) | (d[2] << 8) | d[3];
}

public static partial class MmcCommands
{
    /// <summary>GET CONFIGURATION from feature 0x002E, request type 2 (that feature only). Null value: feature not reported.</summary>
    public static MmcResult<CdMasteringCapabilities?> GetCdMasteringFeature(IScsiTransport transport, TimeSpan? timeout = null)
    {
        var cdb = new byte[10];
        cdb[0] = 0x46;
        cdb[1] = 0x02;
        cdb[2] = 0x00;
        cdb[3] = 0x2E;
        cdb[8] = 64;
        return Run("GET CONFIGURATION", transport, cdb, new byte[64], DataDirection.In, timeout, MmcParsers.ParseCdMasteringFeature);
    }

    /// <summary>READ DISC INFORMATION (0x51), data type 0 (standard). Minimum response: 24 bytes.</summary>
    public static MmcResult<DiscInformation> ReadDiscInformation(IScsiTransport transport, TimeSpan? timeout = null)
    {
        var cdb = new byte[10];
        cdb[0] = 0x51;
        cdb[8] = 34;
        return Run("READ DISC INFORMATION", transport, cdb, new byte[34], DataDirection.In, timeout, MmcParsers.ParseDiscInformation);
    }

    /// <summary>READ TRACK INFORMATION (0x52) by track number (address type 1; 0xFF = invisible/incomplete track). Minimum: 28 bytes.</summary>
    public static MmcResult<TrackInformation> ReadTrackInformation(IScsiTransport transport, byte trackNumber, TimeSpan? timeout = null)
    {
        var cdb = new byte[10];
        cdb[0] = 0x52;
        cdb[1] = 0x01;
        cdb[5] = trackNumber;
        cdb[8] = 36;
        return Run("READ TRACK INFORMATION", transport, cdb, new byte[36], DataDirection.In, timeout, MmcParsers.ParseTrackInformation);
    }

    /// <summary>READ BUFFER CAPACITY (0x5C) in bytes (Block = 0). Minimum response: 12 bytes.</summary>
    public static MmcResult<BufferCapacity> ReadBufferCapacity(IScsiTransport transport, TimeSpan? timeout = null)
    {
        var cdb = new byte[10];
        cdb[0] = 0x5C;
        cdb[8] = 12;
        return Run("READ BUFFER CAPACITY", transport, cdb, new byte[12], DataDirection.In, timeout, MmcParsers.ParseBufferCapacity);
    }

    /// <summary>MODE SENSE(10) page 0x05 (Write Parameters), current values.</summary>
    public static MmcResult<WriteParametersPage> ModeSense10WriteParameters(IScsiTransport transport, TimeSpan? timeout = null)
    {
        var raw = ModeSense10Raw(transport, 0x05, 128, timeout);
        return raw.TryGetValue(out var data)
            ? MmcParsers.ParseWriteParametersPage(data)
            : MmcResult<WriteParametersPage>.Fail(raw.Error!);
    }

    /// <summary>MODE SENSE(10) page 0x2A with room for the write speed descriptors.</summary>
    public static MmcResult<ModePage2AWriteData> ModeSense10Page2AWrite(IScsiTransport transport, TimeSpan? timeout = null)
    {
        var raw = ModeSense10Raw(transport, 0x2A, 512, timeout);
        return raw.TryGetValue(out var data)
            ? MmcParsers.ParseModePage2AWrite(data)
            : MmcResult<ModePage2AWriteData>.Fail(raw.Error!);
    }
}
