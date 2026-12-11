using DiscCheck.Burn;
using DiscCheck.Codecs.Flake;
using DiscCheck.Core;
using DiscCheck.Core.Burning;
using DiscCheck.Scsi;
using DiscCheck.Scsi.Drives;
using Xunit.Abstractions;

namespace DiscCheck.Hardware.Tests;

/// <summary>Needs a drive letter, administrator rights and a source folder of audio files.</summary>
[AttributeUsage(AttributeTargets.Method)]
public sealed class TestWriteHardwareFactAttribute : FactAttribute
{
    public const string SourceVariable = "DISCCHECK_HW_BURN_SOURCE";

    public static string? Source => Environment.GetEnvironmentVariable(SourceVariable) is { Length: > 0 } s ? s : null;

    public TestWriteHardwareFactAttribute()
    {
        if (!OperatingSystem.IsWindows()) Skip = "Hardware test: richiede Windows.";
        else if (!LiteOnDrive.IsAdministrator()) Skip = "Hardware test: richiede privilegi di amministratore.";
        else if (AnyDriveHardwareFactAttribute.Letter is null)
            Skip = $"Hardware test: variabile d'ambiente {AnyDriveHardwareFactAttribute.DriveVariable} non impostata (lettera del drive, es. K).";
        else if (Source is null)
            Skip = $"Hardware test: variabile d'ambiente {SourceVariable} non impostata (cartella con i file audio).";
    }
}

/// <summary>
/// v2 B2 task 2.8: a complete SAO Burn_Job with Test_Write (the laser does not burn) on a blank CD-R. Imports the source
/// folder, validates it against the Red Book, builds the disc image, runs the session at the slowest declared speed and
/// checks that the disc is still blank. Run as administrator with a blank CD-R in the drive:
/// <c>$env:DISCCHECK_HW_DRIVE="K"; $env:DISCCHECK_HW_BURN_SOURCE="C:\path\to\album"; dotnet test tests/DiscCheck.Hardware.Tests --filter "FullyQualifiedName~TestWriteHardware" --logger "console;verbosity=detailed"</c>
/// </summary>
[Trait("Category", "Hardware")]
[System.Runtime.Versioning.SupportedOSPlatform("windows")]
public class TestWriteHardwareTests(ITestOutputHelper output)
{
    [TestWriteHardwareFact]
    public void Test_write_of_the_source_leaves_the_disc_blank()
    {
        char letter = AnyDriveHardwareFactAttribute.Letter!.Value;
        var probe = new SourceProbe(new FlakeDecoder());
        var project = new ProjectImporter(probe).FromFolder(TestWriteHardwareFactAttribute.Source!);
        var sources = probe.InspectAll(project);

        using var transport = new WinScsiPassThrough(letter);
        Assert.Null(transport.OpenError);
        var report = WriteCapabilitiesProbe.Probe(transport, AtipTable.LoadEmbedded());
        foreach (var line in WriteCapabilitiesProbe.Describe(report)) output.WriteLine("  " + line);
        Assert.True(report.ReadyForBurn, "Serve un CD-R vuoto in un drive che scrive in SAO.");
        Assert.True(report.CanTestWrite, "Il drive non dichiara Test_Write.");

        var validation = RedBookValidator.Validate(project, sources, report.MaxLeadOutLba);
        foreach (var issue in validation.Issues) output.WriteLine($"  {issue.Severity} {issue.RuleId}: {issue.Message}");
        Assert.False(validation.HasErrors, "Il progetto ha errori Red Book.");
        var layout = validation.Layout!;
        output.WriteLine($"{layout.Tracks.Count} tracce, lead-out LBA {layout.LeadOutLba} ({RedBookValidator.Msf(layout.LeadOutLba)})");

        int speed = report.Page2A!.WriteSpeedsKBps.Where(k => k > 0).Min();
        string folder = Path.Combine(Path.GetTempPath(), "disccheck-testwrite-" + Guid.NewGuid().ToString("N"));
        try
        {
            using var image = new DiscImageBuilder(probe).Build(project, layout, folder);
            output.WriteLine($"Immagine: {image.Sectors} settori da LBA {image.FirstLba}, {image.Bytes} byte");

            byte[] cue = CueSheetBuilder.Build(layout);
            output.WriteLine($"Cue sheet ({cue.Length} byte): {Convert.ToHexString(cue)}");
            var progress = new SyncProgress(p => output.WriteLine(
                $"  {p.Step} {p.Percent:0.0}% traccia {p.CurrentTrack} {p.SpeedX:0.0}x buffer {p.BufferFillPercent?.ToString("0") ?? "n/d"}%"));

            using var pipeline = new BurnPipeline(image, transport.MaxTransferBytes);
            var result = new BurnSession(transport).Run(cue, layout, pipeline, new BurnOptions(speed, TestWrite: true), progress);

            output.WriteLine($"Esito: {result.Status} a {result.Step}: {result.Message} (media {result.AverageSpeedX:0.0}x, {result.Elapsed})");
            Assert.Equal(BurnStatus.Completed, result.Status);
        }
        finally
        {
            if (Directory.Exists(folder)) Directory.Delete(folder, true);
        }

        var after = WriteCapabilitiesProbe.Probe(transport);
        Assert.Equal(MediaState.Blank, after.Media);
    }

    private sealed class SyncProgress(Action<BurnProgress> report) : IProgress<BurnProgress>
    {
        public void Report(BurnProgress value) => report(value);
    }
}
