using DiscCheck.Burn;
using DiscCheck.Core;
using DiscCheck.Scsi;
using DiscCheck.Scsi.Drives;
using Xunit.Abstractions;

namespace DiscCheck.Hardware.Tests;

/// <summary>Like <see cref="AnyDriveHardwareFactAttribute"/> but runs without a disc: the medium state is part of the report.</summary>
[AttributeUsage(AttributeTargets.Method)]
public sealed class AnyDriveNoDiscHardwareFactAttribute : FactAttribute
{
    public AnyDriveNoDiscHardwareFactAttribute()
    {
        if (!OperatingSystem.IsWindows()) Skip = "Hardware test: richiede Windows.";
        else if (!LiteOnDrive.IsAdministrator()) Skip = "Hardware test: richiede privilegi di amministratore.";
        else if (AnyDriveHardwareFactAttribute.Letter is null)
            Skip = $"Hardware test: variabile d'ambiente {AnyDriveHardwareFactAttribute.DriveVariable} non impostata (lettera del drive, es. K).";
    }
}

/// <summary>
/// Diagnostic for v2 B1 task 1.3 (read-only, never writes): prints the write capabilities of a drive (feature 0x002E,
/// pages 0x2A and 0x05, disc information, ATIP) and, with <c>DISCCHECK_HW_CAPTURE_DIR</c>, saves the raw responses as
/// fixtures. Never fails on a missing capability: it reports. Run as administrator with:
/// <c>$env:DISCCHECK_HW_DRIVE="K"; $env:DISCCHECK_HW_CAPTURE_DIR="$HOME\Documents\disccheck-capture"; dotnet test tests/DiscCheck.Hardware.Tests --filter "FullyQualifiedName~WriteCapabilities" --logger "console;verbosity=detailed"</c>
/// </summary>
[Trait("Category", "Hardware")]
[System.Runtime.Versioning.SupportedOSPlatform("windows")]
public class WriteCapabilitiesHardwareTests(ITestOutputHelper output)
{
    public const string CaptureVariable = "DISCCHECK_HW_CAPTURE_DIR";

    [AnyDriveNoDiscHardwareFact]
    public void Write_capabilities_are_reported_and_captured()
    {
        char letter = AnyDriveHardwareFactAttribute.Letter!.Value;
        using var transport = new WinScsiPassThrough(letter);
        Assert.Null(transport.OpenError);

        var inq = MmcCommands.Inquiry(transport);
        string model = inq.IsSuccess ? $"{inq.Value.Vendor.Trim()} {inq.Value.Product.Trim()} fw {inq.Value.Revision.Trim()}" : "INQUIRY fallito";
        output.WriteLine($"Drive {letter}: {model}");

        var report = WriteCapabilitiesProbe.Probe(transport, AtipTable.LoadEmbedded());
        foreach (var line in WriteCapabilitiesProbe.Describe(report)) output.WriteLine("  " + line);
        output.WriteLine($"  Feature 0x002E: {report.Mastering?.ToString() ?? "assente"}");
        output.WriteLine($"  Pagina 0x05: {(report.WriteParameters is { } wp ? $"tipo {wp.WriteType}, test {wp.TestWrite}, BUFE {wp.BufferUnderrunFree}" : "non letta")}");
        output.WriteLine(report.CanWriteSao && !report.CanWriteCdText
            ? "  ATTENZIONE: SAO senza sottocanale R-W: il CD-Text nel lead-in (D8) non è disponibile su questo drive."
            : "");

        if (Environment.GetEnvironmentVariable(CaptureVariable) is { Length: > 0 } dir)
        {
            Directory.CreateDirectory(dir);
            string prefix = new string(model.Where(c => char.IsAsciiLetterOrDigit(c) || c == ' ').ToArray()).Trim().Replace(' ', '-');
            Save(dir, prefix, "get-configuration-002e", MmcCommands.GetConfiguration(transport, 0x002E, 2, 64));
            Save(dir, prefix, "get-configuration-all", MmcCommands.GetConfiguration(transport, 0, 0, 4096));
            Save(dir, prefix, "mode-sense-2a", MmcCommands.ModeSense10Raw(transport, 0x2A, 512));
            Save(dir, prefix, "mode-sense-05", MmcCommands.ModeSense10Raw(transport, 0x05, 128));
            Save(dir, prefix, "read-atip", MmcCommands.ReadToc(transport, 4));
            SaveRaw(dir, prefix, "read-disc-information", transport, [0x51, 0, 0, 0, 0, 0, 0, 0, 34, 0], 34);
            SaveRaw(dir, prefix, "read-track-information-ff", transport, [0x52, 0x01, 0, 0, 0, 0xFF, 0, 0, 36, 0], 36);
            SaveRaw(dir, prefix, "read-buffer-capacity", transport, [0x5C, 0, 0, 0, 0, 0, 0, 0, 12, 0], 12);
            output.WriteLine($"Risposte salvate in {dir}");
        }
    }

    private void Save(string dir, string prefix, string name, MmcResult<byte[]> result)
    {
        if (result.TryGetValue(out var data)) File.WriteAllBytes(Path.Combine(dir, $"{prefix}-{name}.bin"), data);
        else output.WriteLine($"  {name}: {ScsiErrorMessages.Describe(result.Error!)}");
    }

    private void SaveRaw(string dir, string prefix, string name, IScsiTransport transport, byte[] cdb, int length)
    {
        var buffer = new byte[length];
        var r = transport.Execute(cdb, buffer, DataDirection.In, MmcCommands.DefaultTimeout);
        if (r.IsGood) File.WriteAllBytes(Path.Combine(dir, $"{prefix}-{name}.bin"), buffer[..Math.Clamp(r.BytesTransferred, 0, length)]);
        else output.WriteLine($"  {name}: {(r.Sense is { } s ? ScsiErrorMessages.DescribeSense(s) : r.Error?.ToString() ?? "errore")}");
    }
}
