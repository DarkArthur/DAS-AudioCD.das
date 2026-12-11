using DiscCheck.Core;
using DiscCheck.Scsi;
using DiscCheck.Scsi.Drives;
using Xunit.Abstractions;

namespace DiscCheck.Hardware.Tests;

/// <summary>
/// <c>[Fact]</c> for diagnostics that run on any drive: the letter comes from <c>DISCCHECK_HW_DRIVE</c> (e.g. <c>K</c>),
/// so drives that are not an iHAS124 (e.g. OEM Lite-On reporting vendor "ATAPI") can be probed. Needs a disc.
/// </summary>
[AttributeUsage(AttributeTargets.Method)]
public sealed class AnyDriveHardwareFactAttribute : FactAttribute
{
    public const string DriveVariable = "DISCCHECK_HW_DRIVE";

    public AnyDriveHardwareFactAttribute()
    {
        Skip = SkipReason();
    }

    public static char? Letter =>
        Environment.GetEnvironmentVariable(DriveVariable)?.Trim() is [var c, ..] && char.IsAsciiLetter(c)
            ? char.ToUpperInvariant(c) : null;

    private static string? SkipReason()
    {
        if (!OperatingSystem.IsWindows()) return "Hardware test: richiede Windows.";
        if (!LiteOnDrive.IsAdministrator()) return "Hardware test: richiede privilegi di amministratore.";
        if (Letter is not { } letter) return $"Hardware test: variabile d'ambiente {DriveVariable} non impostata (lettera del drive, es. K).";
        using var transport = new WinScsiPassThrough(letter);
        if (transport.OpenError is not null) return $"Hardware test: impossibile aprire {letter}: ({transport.OpenError}).";
        return MmcCommands.TestUnitReady(transport).IsSuccess ? null : $"Hardware test: nessun disco pronto in {letter}:.";
    }
}

/// <summary>
/// Diagnostic, never fails: tries READ CD with and without C2 pointers, at the start and in the middle of the disc, and
/// prints a table of outcomes. Tells a damaged disc (only some LBAs fail) from a drive that refuses C2 reads (every C2
/// read fails, plain reads work). Run with:
/// <c>$env:DISCCHECK_HW_DRIVE="K"; dotnet test tests/DiscCheck.Hardware.Tests --filter "FullyQualifiedName~ReadCdProbe" --logger "console;verbosity=detailed"</c>
/// </summary>
[Trait("Category", "Hardware")]
[System.Runtime.Versioning.SupportedOSPlatform("windows")]
public class ReadCdProbeHardwareTests(ITestOutputHelper output)
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);

    [AnyDriveHardwareFact]
    public void ReadCd_matrix_reports_which_reads_the_drive_accepts()
    {
        char letter = AnyDriveHardwareFactAttribute.Letter!.Value;
        using var transport = new WinScsiPassThrough(letter);

        var inq = MmcCommands.Inquiry(transport);
        output.WriteLine(inq.IsSuccess
            ? $"Drive {letter}: '{inq.Value.Vendor.Trim()}' '{inq.Value.Product.Trim()}' fw '{inq.Value.Revision.Trim()}'"
            : $"Drive {letter}: INQUIRY fallito");
        output.WriteLine($"Max transfer adattatore: {transport.MaxTransferBytes} B");

        var tocBytes = MmcCommands.ReadToc(transport, format: 0);
        uint leadOut = tocBytes.IsSuccess && TocParser.TryParse(tocBytes.Value, out var toc, out _) ? (uint)toc!.LeadOutLba : 0;
        uint middle = leadOut > 0 ? leadOut / 2 : 100_000;
        output.WriteLine($"Lead-out: {(leadOut > 0 ? leadOut.ToString() : "TOC non letta")}, LBA centrale: {middle}");
        output.WriteLine("");
        output.WriteLine($"{"LBA",-8} {"tipo",-6} {"contenuto",-18} {"sett.",5}  esito");

        (string Name, byte Flags)[] contents =
        [
            ("solo dati", MmcCommands.ReadCdUserData),
            ("dati + C2", (byte)(MmcCommands.ReadCdUserData | MmcCommands.ReadCdC2Pointers)),
            ("dati + C2 + BE", (byte)(MmcCommands.ReadCdUserData | MmcCommands.ReadCdC2AndBlockError)),
        ];
        (string Name, byte Type)[] sectorTypes = [("CD-DA", 0x04), ("any", 0x00)];

        foreach (uint lba in new[] { 0u, 1u, 150u, middle })
        foreach (var (typeName, type) in sectorTypes)
        foreach (var (contentName, flags) in contents)
        foreach (int count in new[] { 1, 24 })
        {
            int perSector = MmcCommands.ReadCdSectorSize(flags, 0);
            var data = new byte[perSector * count];
            var r = transport.Execute(Cdb(lba, count, type, flags), data, DataDirection.In, Timeout);
            string outcome = r.Error is not null ? $"trasporto: {ScsiErrorMessages.Describe(r.Error)}"
                : r.IsGood ? $"OK ({r.BytesTransferred} B)"
                : $"status 0x{r.ScsiStatus:X2}" + (r.Sense is { } s ? $", {ScsiErrorMessages.DescribeSense(s)}" : "");
            output.WriteLine($"{lba,-8} {typeName,-6} {contentName,-18} {count,5}  {outcome}");
        }

        // Same call the StandardC2 scanner makes: 26 sectors with C2, split by MmcCommands.ReadCd if over the limit.
        var scanLike = MmcCommands.ReadCd(transport, 0, 26, (byte)(MmcCommands.ReadCdUserData | MmcCommands.ReadCdC2Pointers));
        output.WriteLine("");
        output.WriteLine($"Solo 0x12 (LBA 0, 26 sett., dati + C2): {(scanLike.IsSuccess ? "OK" : ScsiErrorMessages.Describe(scanLike.Error!))}");

        // What the scanner and the verifier do now: 0x12 with fallback to 0x14.
        var c2Read = new C2ReadCd();
        var withFallback = c2Read.Read(transport, 0, 26);
        output.WriteLine($"Con fallback (LBA 0, 26 sett.): {(withFallback.IsSuccess ? "OK" : ScsiErrorMessages.Describe(withFallback.Error!))}, flag usati 0x{c2Read.Flags:X2}");
    }

    private static byte[] Cdb(uint lba, int count, byte sectorType, byte flags) =>
    [
        0xBE, sectorType,
        (byte)(lba >> 24), (byte)(lba >> 16), (byte)(lba >> 8), (byte)lba,
        (byte)(count >> 16), (byte)(count >> 8), (byte)count,
        flags, 0, 0,
    ];
}
