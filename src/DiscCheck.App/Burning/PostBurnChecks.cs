using System.Globalization;
using DiscCheck.App.ViewModels;
using DiscCheck.Core;
using DiscCheck.Core.Burning;
using DiscCheck.Scsi.Drives;
using DiscCheck.Verify;
using Serilog;

namespace DiscCheck.App.Burning;

/// <summary>The disc just written, as the checks after the Burn_Job need it.</summary>
/// <param name="ImagePath">The Disc_Image that was written (kept until the checks end).</param>
/// <param name="Description">Shown as Sorgente of the verification in the Storico (project name and file).</param>
public sealed record BurnedDisc(TrackLayout Layout, string ImagePath, int ImageFirstLba, string Description,
                                string BurnDrive, double BurnSpeedX, DateTimeOffset BurnedAt);

/// <summary>Verification after the Burn_Job: <see cref="Result"/> is null when it did not run to an outcome.</summary>
public sealed record PostBurnVerification(VerificationResult? Result, long? VerificationId, string Message, BurnVerifyResult? Detail);

/// <summary>Scan after the Burn_Job: <see cref="Verdict"/> is null when it did not complete.</summary>
public sealed record PostBurnScan(Verdict? Verdict, long? ScanId, string Message);

/// <summary>
/// Verification, scan and archive after a real Burn_Job (v2 Requirement 12), outside the view: each check takes its drive
/// from <see cref="DriveOperationGate"/>, reads the disc again, runs, and saves its row in the Storico like the Verifica
/// and Scansione views do. Device errors and archive failures come back as messages; nothing is thrown for them.
/// </summary>
public sealed class PostBurnChecks(
    IScsiTransportFactory transports,
    IDiscReader discs,
    Verifier verifier,
    ScannerSelector selector,
    IScanSpeedService speeds,
    ScanPipeline pipeline,
    IArchive archive,
    ILiteOnMethodSetting? liteOn = null,
    SettingsStore? settings = null,
    DriveOperationGate? gate = null)
{
    private readonly ILiteOnMethodSetting _liteOn = liteOn ?? new LiteOnMethodSetting();

    private int Rereads => settings?.Current.RereadAttempts ?? VerifyViewModel.DefaultRereads;
    private Thresholds CurrentThresholds => settings?.Current.Thresholds ?? new Thresholds();
    private int DefaultScanSpeedX => settings?.Current.DefaultSpeedX ?? 8;

    // ---- Burn_Job archive (v2 Requirement 12.2) ----------------------------------------------------------------

    /// <summary>
    /// Whether a Burn_Job already ended without errors for this drive and medium manufacturer: when not, Test_Write is
    /// proposed by default (v2 Requirement 10.1).
    /// </summary>
    public bool HasCompletedJob(DriveInfoEx drive, string? manufacturer) => archive.Execute(r =>
    {
        var stored = r.Drives.List().FirstOrDefault(d => SameDrive(d, drive));
        return stored is not null && r.Burns.List().Any(j =>
            j.DriveId == stored.Id && j.Status == BurnJobStatus.Completed
            && string.Equals(j.Manufacturer, manufacturer, StringComparison.OrdinalIgnoreCase));
    });

    /// <summary>Saves the Burn_Job with the layout written; the drive row is created when missing.</summary>
    public long SaveJob(DriveInfoEx drive, BurnJobRecord job, TrackLayout layout) => archive.Execute(r =>
    {
        long driveId = r.Drives.AddIfMissing(ToRecord(drive));
        var tracks = layout.Tracks.Select(t => new BurnTrackRecord(t.Number, t.StartLba, t.LengthFrames,
            t.ExtraIndexes.Select(i => i.Lba).ToList(), t.Isrc, t.Flags)).ToList();
        return r.Burns.Save(job with { DriveId = driveId }, tracks);
    });

    public void UpdateJob(long id, long? verificationId, long? scanId, BurnOutcome? outcome) =>
        archive.Execute(r => r.Burns.UpdateResult(id, verificationId, scanId, outcome));

    // ---- verification (v2 Requirements 7.5, 12.1) ----------------------------------------------------------------

    public async Task<PostBurnVerification> VerifyAsync(DriveInfoEx drive, BurnedDisc disc, IProgress<VerifyProgress>? progress,
                                                        Action<string>? step, CancellationToken ct)
    {
        using var lease = gate?.TryAcquire(drive.Letter, "Verifica");
        if (gate is not null && lease is null) return new(null, null, gate.BusyMessage(drive.Letter), null);

        step?.Invoke("Lettura della TOC del disco masterizzato…");
        var read = await Task.Run(() => discs.Read(drive.Letter), CancellationToken.None);
        if (read is not { HasDisc: true, Toc: { } toc })
            return new(null, null, $"Disco non leggibile nel drive {drive.Letter}: {read.Message}", null);

        DriveRecord record;
        try { record = await Task.Run(() => StoredRecord(drive), CancellationToken.None); }
        catch (Exception ex)
        {
            Log.Warning(ex, "Reading the drive row failed; the verification uses the enumerated values");
            record = ToRecord(drive);
        }

        var reference = new DiscImageReference(disc.ImagePath, disc.ImageFirstLba,
            disc.Layout.Tracks.Select(t => t.StartLba).ToList(), disc.Layout.LeadOutLba);
        var result = await Task.Run(() => new BurnVerifier(transports, verifier)
            .Run(drive.Letter, record, toc, reference, disc.Description, Rereads, progress, step, ct), CancellationToken.None);
        var report = result.Report;
        if (report.Result is not { } outcome)
            return new(null, null, report.Message ?? "Verifica annullata.", result);

        string message = outcome switch
        {
            VerificationResult.Identical => "Disco identico all'immagine scritta (verifica bit-perfect).",
            VerificationResult.Different => report.Message ?? "Il disco non è identico all'immagine scritta.",
            _ => report.Message ?? "Verifica non riuscita.",
        };
        if (result.WriteOffset is int write)
            message += string.Create(CultureInfo.CurrentCulture, $" Offset combinato {result.CombinedOffset} campioni, di scrittura {write}.");

        try
        {
            var verification = new VerificationRecord(0, 0, 0, DateTimeOffset.Now, disc.Description, result.CombinedOffset ?? 0, outcome);
            long id = await Task.Run(() => archive.SaveVerification(record, DiscRecordFor(read, toc, disc), verification, report.ToTrackRecords()));
            return new(outcome, id, message, result);
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Saving the verification after the burn failed");
            return new(outcome, null, $"{message} Salvataggio della verifica non riuscito: {ex.Message}", result);
        }
    }

    // ---- scan (v2 Requirement 12.1, v1 Requirements 7-9) ------------------------------------------------------------

    public async Task<PostBurnScan> ScanAsync(DriveInfoEx drive, BurnedDisc disc, IProgress<ScanProgress>? progress,
                                              Action<string>? step, CancellationToken ct)
    {
        using var lease = gate?.TryAcquire(drive.Letter, "Scansione");
        if (gate is not null && lease is null) return new(null, null, gate.BusyMessage(drive.Letter));

        step?.Invoke("Lettura della TOC del disco masterizzato…");
        var read = await Task.Run(() => discs.Read(drive.Letter), CancellationToken.None);
        if (read is not { HasDisc: true, Toc: { } toc })
            return new(null, null, $"Disco non leggibile nel drive {drive.Letter}: {read.Message}");

        step?.Invoke("Scelta dello scanner…");
        var selection = await Task.Run(() => selector.Select(drive), CancellationToken.None);
        if (selection.Scanner is not { } scanner)
            return new(null, null, selection.Message ?? "Nessuno scanner disponibile per questo drive.");
        var kind = scanner.Name == ScannerSelector.LiteOnName ? ScannerKind.LiteOn : ScannerKind.StandardC2;

        int kBps = ScanSpeeds.ToKBps(DefaultScanSpeedX);
        if (drive.SupportedSpeedsKBps.Count > 0 && !ScanSpeeds.IsSupported(drive.SupportedSpeedsKBps, kBps))
            kBps = ScanSpeeds.Nearest(drive.SupportedSpeedsKBps, kBps) ?? kBps;
        if (await Task.Run(() => speeds.SetSpeed(drive.Letter, kBps), CancellationToken.None) is { } speedError)
            return new(null, null, speedError);

        step?.Invoke($"Scansione di qualità in corso ({scanner.Name}, {ScanSpeeds.ToX(kBps).ToString("0.#", CultureInfo.CurrentCulture)}x)…");
        var run = await pipeline.RunAsync(scanner, new ScanOptions(drive.Letter, kBps, _liteOn.Method, toc), progress, null, ct);
        if (run.Status == ScanRunStatus.Cancelled) return new(null, null, "Scansione annullata.");
        if (run.Status == ScanRunStatus.Failed)
        {
            Log.Error(run.Error, "Scan after the burn failed");
            return new(null, null, $"Scansione non riuscita: {run.Error?.Message ?? "errore"}");
        }
        if (Evaluator.Evaluate(run.Samples, kind, CurrentThresholds) is not Verdict verdict)
            return new(null, null, "Nessun campione: la scansione non ha un Verdetto.");

        var s = ScanSummary.Compute(run.Samples);
        var scan = new ScanRecord(0, 0, 0, DateTimeOffset.Now, ScanSpeeds.ToX(kBps), kind, verdict, s.C1Total, s.C1Mean, s.C1Max,
                                  s.C2Total, s.C2Max, kind == ScannerKind.LiteOn ? s.CuTotal : null);
        string message = string.Create(CultureInfo.CurrentCulture,
            $"Scansione {scanner.Name}: Verdetto {verdict}, C2 totali {s.C2Total}{(s.C1Total is { } c1 ? $", C1 totali {c1}" : "")}.");
        try
        {
            int years = settings?.Current.RecheckYears ?? DegradationMonitor.DefaultRecheckYears;
            long id = await Task.Run(() => archive.SaveScan(ToRecord(drive), DiscRecordFor(read, toc, disc), scan, run.Samples, years));
            return new(verdict, id, message);
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Saving the scan after the burn failed");
            return new(verdict, null, $"{message} Salvataggio della scansione non riuscito: {ex.Message}");
        }
    }

    // ---- helpers ----------------------------------------------------------------------------------------------------

    private static bool SameDrive(DriveRecord d, DriveInfoEx i) => d.Vendor == i.Vendor && d.Model == i.Model && d.Firmware == i.Firmware;

    private static DriveRecord ToRecord(DriveInfoEx i) =>
        new(0, i.Vendor, i.Model, i.Firmware, i.C2Supported, i.ReadOffset, i.CachesAudio, i.CacheKb, i.C2Reliable);

    /// <summary>The drive as stored (read offset, cache and C2 found in the Verifica view), else as enumerated.</summary>
    private DriveRecord StoredRecord(DriveInfoEx drive)
    {
        var mine = ToRecord(drive);
        var stored = archive.Execute(r => r.Drives.List().FirstOrDefault(d => SameDrive(d, drive)));
        return stored is null ? mine : mine with
        {
            Id = stored.Id,
            ReadOffset = stored.ReadOffset ?? mine.ReadOffset,
            CachesAudio = stored.CachesAudio ?? mine.CachesAudio,
            CacheKb = stored.CacheKb ?? mine.CacheKb,
            C2Reliable = stored.C2Reliable ?? mine.C2Reliable,
        };
    }

    /// <summary>The disc row, with the burn data of the job (used only when the disc is new in the archive).</summary>
    private static DiscRecord DiscRecordFor(DiscReadResult read, Toc toc, BurnedDisc disc) =>
        new(0, null, null, disc.BurnDrive, disc.BurnSpeedX, disc.BurnedAt.ToLocalTime().ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            $"DiscCheck {AboutViewModel.CurrentAppVersion()}", read.TocHash ?? TocHasher.Hash(toc), toc.Tracks.Count, toc.TotalSectors, null, null);
}
