namespace DiscCheck.Scsi;

/// <summary>
/// READ CD of CD-DA sectors with C2 pointers for one operation (a scan, a track extraction), starting with
/// <see cref="FlagsC2Only"/> (0x12, 294 C2 bytes per sector) and falling back to <see cref="FlagsC2WithBlockError"/>
/// (0x14, block error byte + pad + 294 C2 bytes) when the drive refuses a 0x12 read with a sense error and accepts the
/// same read with 0x14. After a successful fallback every later read of the operation uses 0x14.
/// <para>
/// Why: some firmware refuses specific 0x12 reads that it serves with 0x14. Seen on an OEM Lite-On DH16AFSH (fw DS2M):
/// a multi-sector 0x12 read starting at LBA 0 fails with MEDIUM ERROR 11/05, while the same read with 0x14, a single
/// sector, or any other start LBA succeeds. The C2 bits are the same in both layouts, so counts are comparable.
/// </para>
/// A read that also fails with 0x14 returns the original 0x12 error and the flags stay 0x12.
/// </summary>
public sealed class C2ReadCd(Action<uint, MmcError>? onFallback = null)
{
    public const byte FlagsC2Only = MmcCommands.ReadCdUserData | MmcCommands.ReadCdC2Pointers;
    public const byte FlagsC2WithBlockError = MmcCommands.ReadCdUserData | MmcCommands.ReadCdC2AndBlockError;

    /// <summary>Flags used by the next read: 0x12 until a fallback succeeds, then 0x14.</summary>
    public byte Flags { get; private set; } = FlagsC2Only;

    /// <summary>Bytes per sector of the current <see cref="Flags"/> (2646 or 2648).</summary>
    public int SectorSize => MmcCommands.ReadCdSectorSize(Flags, 0);

    /// <summary>True once the operation switched to <see cref="FlagsC2WithBlockError"/>.</summary>
    public bool FellBack => Flags == FlagsC2WithBlockError;

    /// <summary>
    /// Reads <paramref name="count"/> sectors. On success the data has <paramref name="count"/> x <see cref="SectorSize"/>
    /// bytes, with <see cref="SectorSize"/> read after the call (it changes when this call fell back).
    /// </summary>
    public MmcResult<byte[]> Read(IScsiTransport transport, uint lba, int count)
    {
        var first = MmcCommands.ReadCd(transport, lba, count, Flags);
        if (first.IsSuccess || FellBack || !IsSenseError(first.Error!))
            return first;

        var retry = MmcCommands.ReadCd(transport, lba, count, FlagsC2WithBlockError);
        if (!retry.IsSuccess)
            return first;

        Flags = FlagsC2WithBlockError;
        onFallback?.Invoke(lba, first.Error!);
        return retry;
    }

    /// <summary>The drive answered with CHECK CONDITION and sense data: not a transport failure, not a parse error.</summary>
    private static bool IsSenseError(MmcError error) =>
        error is MmcError.CommandError { Transport: null, Sense: not null };
}
