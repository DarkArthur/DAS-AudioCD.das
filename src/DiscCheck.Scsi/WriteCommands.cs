namespace DiscCheck.Scsi;

/// <summary>Blanking type of BLANK (0xA1) for CD-RW.</summary>
public enum BlankType : byte { Full = 0, Minimal = 1 }

/// <summary>
/// Exclusive use of the drive by the burner (v2 Requirement 9.2): the volume is locked and dismounted on the handle of
/// the transport, so Windows (Explorer, AutoPlay, IMAPI) does not send commands while a disc is written.
/// </summary>
public interface IExclusiveAccess
{
    /// <summary>Locks and dismounts the volume; false (with the Win32 error) if another program holds it.</summary>
    bool TryLockVolume(out int win32Error);

    void UnlockVolume();
}

public sealed partial record WriteParametersPage
{
    /// <summary>
    /// The page bytes for MODE SELECT with SAO writing of CD-DA (v2 Requirement 7.3): write type 2, Test_Write as asked,
    /// BUFE when supported, track mode 0 (audio, the cue sheet carries the CTL bits), data block type 0 (2.352 raw bytes),
    /// session format 0x00, no multi-session. Every other field keeps the value the drive reported; the PS bit is cleared.
    /// </summary>
    public byte[] ForSao(bool testWrite, bool bufferUnderrunFree)
    {
        var p = (byte[])Page.Clone();
        p[0] &= 0x3F;
        p[2] = (byte)((p[2] & 0xA0) | (bufferUnderrunFree ? 0x40 : 0) | (testWrite ? 0x10 : 0) | (byte)WriteType.SessionAtOnce);
        p[3] = 0x00;
        p[4] = (byte)(p[4] & 0xF0);
        if (p.Length > 8) p[8] = 0x00;
        return p;
    }
}

public static partial class MmcCommands
{
    /// <summary>Largest number of CD-DA sectors in one WRITE(10) when the adapter has no limit.</summary>
    public const int MaxWriteSectors = 27;

    /// <summary>
    /// MODE SELECT(10) (0x55) with PF = 1 of one mode page, preceded by an 8-byte mode parameter header without block
    /// descriptors. <paramref name="page"/> starts with the page code byte.
    /// </summary>
    public static MmcResult<bool> ModeSelect10(IScsiTransport transport, ReadOnlySpan<byte> page, TimeSpan? timeout = null)
    {
        if (page.Length < 2) throw new ArgumentException("A mode page has at least 2 bytes.", nameof(page));
        var data = new byte[8 + page.Length];
        page.CopyTo(data.AsSpan(8));
        data[8] &= 0x3F;
        var cdb = new byte[10];
        cdb[0] = 0x55;
        cdb[1] = 0x10; // PF
        cdb[7] = (byte)(data.Length >> 8);
        cdb[8] = (byte)data.Length;
        return RunOut("MODE SELECT(10)", transport, cdb, data, timeout);
    }

    /// <summary>SEND CUE SHEET (0x5D): the SAO cue sheet, entries of 8 bytes.</summary>
    public static MmcResult<bool> SendCueSheet(IScsiTransport transport, ReadOnlySpan<byte> cueSheet, TimeSpan? timeout = null)
    {
        if (cueSheet.Length == 0 || cueSheet.Length % 8 != 0 || cueSheet.Length > 0xFFFFFF)
            throw new ArgumentException("The cue sheet is made of 8-byte entries.", nameof(cueSheet));
        var cdb = new byte[10];
        cdb[0] = 0x5D;
        cdb[6] = (byte)(cueSheet.Length >> 16);
        cdb[7] = (byte)(cueSheet.Length >> 8);
        cdb[8] = (byte)cueSheet.Length;
        return RunOut("SEND CUE SHEET", transport, cdb, cueSheet.ToArray(), timeout);
    }

    /// <summary>
    /// WRITE(10) (0x2A) of <paramref name="sectors"/> CD-DA sectors of 2.352 bytes from <paramref name="lba"/>, which can be
    /// negative (the pregap of track 1 starts at -150; the LBA field is two's complement). The caller keeps each command
    /// within <see cref="IScsiTransport.MaxTransferBytes"/> (see <c>WriteBlockPlanner</c>).
    /// </summary>
    public static MmcResult<bool> Write10(IScsiTransport transport, int lba, int sectors, ReadOnlySpan<byte> data, TimeSpan? timeout = null)
    {
        if (sectors is <= 0 or > 0xFFFF || data.Length != sectors * CdDaSectorSize)
            throw new ArgumentException($"WRITE(10) of {sectors} sectors needs {sectors * CdDaSectorSize} bytes, got {data.Length}.");
        if (data.Length > transport.MaxTransferBytes)
            throw new ArgumentException($"WRITE(10) of {data.Length} bytes exceeds the adapter limit of {transport.MaxTransferBytes} bytes.");
        var cdb = new byte[10];
        cdb[0] = 0x2A;
        cdb[2] = (byte)(lba >> 24);
        cdb[3] = (byte)(lba >> 16);
        cdb[4] = (byte)(lba >> 8);
        cdb[5] = (byte)lba;
        cdb[7] = (byte)(sectors >> 8);
        cdb[8] = (byte)sectors;
        return RunOut("WRITE(10)", transport, cdb, data.ToArray(), timeout);
    }

    /// <summary>SYNCHRONIZE CACHE (0x35): in SAO it writes the lead-out and closes the session. With IMMED the drive answers at once.</summary>
    public static MmcResult<bool> SynchronizeCache(IScsiTransport transport, bool immediate, TimeSpan? timeout = null)
    {
        var cdb = new byte[10];
        cdb[0] = 0x35;
        cdb[1] = (byte)(immediate ? 0x02 : 0x00);
        return RunNoData("SYNCHRONIZE CACHE", transport, cdb, timeout);
    }

    /// <summary>BLANK (0xA1) of a CD-RW. With IMMED the drive answers at once and TEST UNIT READY reports 02/04/07 until done.</summary>
    public static MmcResult<bool> Blank(IScsiTransport transport, BlankType type, bool immediate, TimeSpan? timeout = null)
    {
        var cdb = new byte[12];
        cdb[0] = 0xA1;
        cdb[1] = (byte)((immediate ? 0x10 : 0x00) | (byte)type);
        return RunNoData("BLANK", transport, cdb, timeout);
    }

    /// <summary>PREVENT ALLOW MEDIUM REMOVAL (0x1E): locks or unlocks the tray.</summary>
    public static MmcResult<bool> PreventAllowMediumRemoval(IScsiTransport transport, bool prevent, TimeSpan? timeout = null)
    {
        var cdb = new byte[6];
        cdb[0] = 0x1E;
        cdb[4] = (byte)(prevent ? 0x01 : 0x00);
        return RunNoData("PREVENT ALLOW MEDIUM REMOVAL", transport, cdb, timeout);
    }

    /// <summary>
    /// SET CD SPEED (0xBB) with read and write speed in kB/s (<see cref="MaxSpeed"/> = maximum). The drive rounds to the
    /// nearest speed it supports.
    /// </summary>
    public static MmcResult<bool> SetCdSpeed(IScsiTransport transport, int readKBps, int writeKBps, TimeSpan? timeout = null)
    {
        foreach (var v in new[] { readKBps, writeKBps })
            if (v != MaxSpeed && (v <= 0 || v > 0xFFFE))
                throw new ArgumentException($"Invalid CD speed: {v} kB/s (valid: 1-65534 or 65535 for maximum).");
        var cdb = new byte[12];
        cdb[0] = 0xBB;
        cdb[2] = (byte)(readKBps >> 8);
        cdb[3] = (byte)readKBps;
        cdb[4] = (byte)(writeKBps >> 8);
        cdb[5] = (byte)writeKBps;
        return RunNoData("SET CD SPEED", transport, cdb, timeout);
    }

    private static MmcResult<bool> RunOut(string name, IScsiTransport transport, byte[] cdb, byte[] data, TimeSpan? timeout)
    {
        var r = transport.Execute(cdb, data, DataDirection.Out, timeout ?? DefaultTimeout);
        return r.IsGood ? MmcResult<bool>.Ok(true) : MmcResult<bool>.Fail(ToError(name, r));
    }
}
