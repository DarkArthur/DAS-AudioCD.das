using System.Diagnostics;
using DiscCheck.Core.Burning;
using DiscCheck.Scsi;
using DiscCheck.Scsi.Drives;
using Serilog;

namespace DiscCheck.Burn;

/// <summary>Options of a Burn_Job (v2 Requirements 9, 10).</summary>
/// <param name="WriteSpeedKBps">Write speed for SET CD SPEED (176 kB/s = 1x); <see cref="MmcCommands.MaxSpeed"/> = maximum.</param>
/// <param name="TestWrite">Test_Write: the laser does not burn, the medium stays blank.</param>
/// <param name="AllowRealWrite">Real writing is enabled only from milestone B3; until then a job without Test_Write is refused.</param>
public sealed record BurnOptions(
    int WriteSpeedKBps,
    bool TestWrite,
    bool AllowRealWrite = false,
    TimeSpan? CloseTimeout = null,
    TimeSpan? LongWriteRetryLimit = null)
{
    public static readonly TimeSpan DefaultCloseTimeout = TimeSpan.FromSeconds(300);
    public static readonly TimeSpan DefaultLongWriteRetryLimit = TimeSpan.FromSeconds(30);

    public TimeSpan EffectiveCloseTimeout => CloseTimeout ?? DefaultCloseTimeout;
    public TimeSpan EffectiveLongWriteRetryLimit => LongWriteRetryLimit ?? DefaultLongWriteRetryLimit;
}

public enum BurnStep { Start, ExclusiveAccess, Medium, Capabilities, Speed, WriteParameters, CueSheet, Writing, Closing, CheckAfterTest, Done }

public enum BurnStatus { Completed, Failed, Cancelled }

/// <summary>Progress of the Burn_Job, published at most about once a second while writing (v2 Requirement 9.4).</summary>
public sealed record BurnProgress(
    BurnStep Step,
    int SectorsWritten,
    int TotalSectors,
    int CurrentTrack,
    double SpeedX,
    double? BufferFillPercent,
    TimeSpan Elapsed)
{
    public double Percent => TotalSectors == 0 ? 0 : 100.0 * SectorsWritten / TotalSectors;
}

/// <summary>Outcome of <see cref="BurnSession.Run"/>. <see cref="WriteStarted"/> tells whether the medium may have been changed.</summary>
public sealed record BurnSessionResult(
    BurnStatus Status,
    BurnStep Step,
    bool WriteStarted,
    int? Lba,
    MmcError? Error,
    string Message,
    double AverageSpeedX,
    TimeSpan Elapsed);

/// <summary>
/// The SCSI sequence of a SAO Burn_Job (v2 Requirements 6.4, 7.3-7.4, 9.2, 9.5-9.9, 10, 13), standard MMC only. Runs on the
/// calling thread (start it on a dedicated thread). Errors are values; nothing is thrown for device errors. The tray and the
/// volume are always released in <c>finally</c>.
/// </summary>
public sealed class BurnSession
{
    private static readonly TimeSpan ProgressInterval = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan MinRetryDelay = TimeSpan.FromMilliseconds(10);
    private static readonly TimeSpan MaxRetryDelay = TimeSpan.FromMilliseconds(200);

    private readonly IScsiTransport _transport;
    private readonly Action<TimeSpan> _delay;
    private readonly Func<TimeSpan> _clock;

    /// <param name="delay">Waits (tests pass a fake that advances <paramref name="clock"/>).</param>
    /// <param name="clock">Elapsed time since an arbitrary origin.</param>
    public BurnSession(IScsiTransport transport, Action<TimeSpan>? delay = null, Func<TimeSpan>? clock = null)
    {
        _transport = transport;
        _delay = delay ?? Thread.Sleep;
        if (clock is null)
        {
            var sw = Stopwatch.StartNew();
            _clock = () => sw.Elapsed;
        }
        else _clock = clock;
    }

    public BurnSessionResult Run(byte[] cueSheet, TrackLayout layout, IWriteBlockSource blocks, BurnOptions options,
                                 IProgress<BurnProgress>? progress = null, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(cueSheet);
        ArgumentNullException.ThrowIfNull(layout);
        ArgumentNullException.ThrowIfNull(blocks);
        ArgumentNullException.ThrowIfNull(options);

        var start = _clock();
        int written = 0;
        bool writeStarted = false, locked = false, prevented = false;
        var exclusive = _transport as IExclusiveAccess;

        BurnSessionResult Result(BurnStatus status, BurnStep step, string message, int? lba = null, MmcError? error = null)
        {
            var elapsed = _clock() - start;
            double speed = elapsed.TotalSeconds > 0 ? written / elapsed.TotalSeconds / 75.0 : 0;
            if (status == BurnStatus.Failed)
                Log.Error("Burn: {Step} failed{Lba}: {Message} {Error}", step, lba is { } l ? $" at LBA {l}" : "", message, error);
            return new BurnSessionResult(status, step, writeStarted, lba, error, message, speed, elapsed);
        }

        BurnSessionResult Fail(BurnStep step, string what, MmcError? error, int? lba = null) =>
            Result(BurnStatus.Failed, step, $"{what}: {(error is null ? "errore" : ScsiErrorMessages.Describe(error))}{MediumNote()}", lba, error);

        string MediumNote() => writeStarted && !options.TestWrite
            ? " Il supporto è da considerare inutilizzabile se è un CD-R, da cancellare se è un CD-RW."
            : "";

        void Report(BurnStep step, int track = 0, double? buffer = null)
        {
            var elapsed = _clock() - start;
            double speed = elapsed.TotalSeconds > 0 ? written / elapsed.TotalSeconds / 75.0 : 0;
            progress?.Report(new BurnProgress(step, written, layout.TotalFrames, track, speed, buffer, elapsed));
        }

        try
        {
            if (!options.TestWrite && !options.AllowRealWrite)
                return Result(BurnStatus.Failed, BurnStep.Start, "La scrittura reale non è ancora disponibile: usare la scrittura di prova (Test_Write).");
            if (ct.IsCancellationRequested) return Result(BurnStatus.Cancelled, BurnStep.Start, "Masterizzazione annullata prima dell'inizio.");

            // Exclusive access (Requirement 9.2).
            Report(BurnStep.ExclusiveAccess);
            if (exclusive is not null)
            {
                if (!exclusive.TryLockVolume(out int win32))
                    return Result(BurnStatus.Failed, BurnStep.ExclusiveAccess,
                        $"Il drive è in uso da un altro programma (blocco del volume non riuscito, errore Win32 {win32}). Chiudere Esplora file e altri programmi di masterizzazione e riprovare.");
                locked = true;
            }
            var prevent = MmcCommands.PreventAllowMediumRemoval(_transport, prevent: true);
            if (!prevent.IsSuccess) return Fail(BurnStep.ExclusiveAccess, "Blocco del cassetto non riuscito", prevent.Error);
            prevented = true;

            // Medium (Requirement 3): blank CD-R/RW only.
            Report(BurnStep.Medium);
            var ready = WaitReady(TimeSpan.FromSeconds(30), ct);
            if (ready is not null)
                return ScsiErrorMessages.IsNoDisc((ready as MmcError.CommandError)?.Sense)
                    ? Result(BurnStatus.Failed, BurnStep.Medium, "Nessun disco nel drive.", error: ready)
                    : Fail(BurnStep.Medium, "Il drive non è pronto", ready);
            var info = MmcCommands.ReadDiscInformation(_transport);
            if (!info.TryGetValue(out var disc)) return Fail(BurnStep.Medium, "Lettura dello stato del supporto non riuscita", info.Error);
            if (disc.Status != RecordingStatus.Blank)
                return Result(BurnStatus.Failed, BurnStep.Medium, disc.Erasable
                    ? "Il CD-RW non è vuoto: va cancellato prima della masterizzazione."
                    : "Il supporto non è vuoto: inserire un CD-R vuoto.");
            if (disc.LastPossibleLeadOutLba is { } capacity && layout.LeadOutLba > capacity)
                return Result(BurnStatus.Failed, BurnStep.Medium,
                    $"Il progetto ({RedBookValidator.Msf(layout.LeadOutLba)}) supera la capacità del supporto ({RedBookValidator.Msf(capacity)}).");

            // Capabilities (Requirement 3, decision D8).
            Report(BurnStep.Capabilities);
            var feature = MmcCommands.GetCdMasteringFeature(_transport);
            if (!feature.TryGetValue(out var caps)) return Fail(BurnStep.Capabilities, "Lettura delle capacità di scrittura non riuscita", feature.Error);
            if (caps is not { Sao: true })
                return Result(BurnStatus.Failed, BurnStep.Capabilities, "Il drive non supporta la scrittura SAO (Disc-At-Once) con questo supporto.");
            if (options.TestWrite && !caps.TestWrite)
                return Result(BurnStatus.Failed, BurnStep.Capabilities, "Il drive non supporta la scrittura di prova (Test_Write).");
            if (caps.MaxCueSheetLength > 0 && cueSheet.Length > caps.MaxCueSheetLength)
                return Result(BurnStatus.Failed, BurnStep.Capabilities,
                    $"Il Cue_Sheet ({cueSheet.Length} byte) supera la lunghezza massima del drive ({caps.MaxCueSheetLength} byte).");

            // Speed: not fatal, the drive keeps its own choice.
            Report(BurnStep.Speed);
            var speed = MmcCommands.SetCdSpeed(_transport, MmcCommands.MaxSpeed, options.WriteSpeedKBps);
            if (!speed.IsSuccess) Log.Warning("Burn: SET CD SPEED {KBps} kB/s refused: {Error}", options.WriteSpeedKBps, speed.Error);

            // Write parameters (Requirement 7.3), read back: a Test_Write the drive did not accept would burn for real.
            Report(BurnStep.WriteParameters);
            var page = MmcCommands.ModeSense10WriteParameters(_transport);
            if (!page.TryGetValue(out var current)) return Fail(BurnStep.WriteParameters, "Lettura della pagina 0x05 non riuscita", page.Error);
            var select = MmcCommands.ModeSelect10(_transport, current.ForSao(options.TestWrite, caps.BufferUnderrunFree));
            if (!select.IsSuccess) return Fail(BurnStep.WriteParameters, "Impostazione dei parametri di scrittura non riuscita", select.Error);
            var check = MmcCommands.ModeSense10WriteParameters(_transport);
            if (!check.TryGetValue(out var applied)) return Fail(BurnStep.WriteParameters, "Rilettura della pagina 0x05 non riuscita", check.Error);
            if (applied.WriteType != WriteType.SessionAtOnce || applied.TestWrite != options.TestWrite)
                return Result(BurnStatus.Failed, BurnStep.WriteParameters,
                    $"Il drive non ha accettato i parametri di scrittura (tipo {applied.WriteType}, prova {(applied.TestWrite ? "sì" : "no")}). Nessun dato è stato scritto.");

            if (ct.IsCancellationRequested) return Result(BurnStatus.Cancelled, BurnStep.WriteParameters, "Masterizzazione annullata: il supporto non è stato modificato.");

            // Cue sheet (Requirement 7.1).
            Report(BurnStep.CueSheet);
            var cue = MmcCommands.SendCueSheet(_transport, cueSheet);
            if (!cue.IsSuccess) return Fail(BurnStep.CueSheet, "Invio del Cue_Sheet non riuscito", cue.Error);

            // Data (Requirements 7.4, 9.3, 9.4, 9.9).
            int expectedLba = -RedBook.Track1PregapFrames;
            TimeSpan? lastReport = null;
            double? buffer = null;
            while (true)
            {
                if (ct.IsCancellationRequested)
                    return Result(BurnStatus.Cancelled, BurnStep.Writing, "Masterizzazione interrotta dall'utente." + MediumNote(), expectedLba);

                WriteBlock? block;
                try
                {
                    block = blocks.Next(ct);
                }
                catch (OperationCanceledException)
                {
                    return Result(BurnStatus.Cancelled, BurnStep.Writing, "Masterizzazione interrotta dall'utente." + MediumNote(), expectedLba);
                }
                catch (IOException e)
                {
                    return Result(BurnStatus.Failed, BurnStep.Writing, e.Message + MediumNote(), expectedLba);
                }
                if (block is null) break;
                if (block.Lba != expectedLba)
                    return Result(BurnStatus.Failed, BurnStep.Writing, $"Blocco fuori sequenza: LBA {block.Lba}, atteso {expectedLba}." + MediumNote(), expectedLba);

                var error = WriteWithRetry(block, options.EffectiveLongWriteRetryLimit);
                writeStarted = true;
                if (error is not null) return Fail(BurnStep.Writing, $"WRITE(10) non riuscito all'LBA {block.Lba}", error, block.Lba);
                written += block.Sectors;
                expectedLba += block.Sectors;

                var now = _clock();
                if (lastReport is not { } last || now - last >= ProgressInterval)
                {
                    lastReport = now;
                    var cap = MmcCommands.ReadBufferCapacity(_transport);
                    buffer = cap.TryGetValue(out var c) && c.TotalBytes > 0 ? 100.0 * (c.TotalBytes - c.FreeBytes) / c.TotalBytes : null;
                    Report(BurnStep.Writing, TrackAt(layout, expectedLba - 1), buffer);
                }
            }
            if (written != layout.TotalFrames)
                return Result(BurnStatus.Failed, BurnStep.Writing, $"Scritti {written} settori su {layout.TotalFrames}." + MediumNote(), expectedLba);
            Report(BurnStep.Writing, layout.Tracks.Count, buffer);

            // Close (Requirement 9.5): lead-out and session.
            Report(BurnStep.Closing, layout.Tracks.Count);
            var sync = MmcCommands.SynchronizeCache(_transport, immediate: true);
            if (!sync.IsSuccess && !IsBusy(sync.Error))
                return Fail(BurnStep.Closing, "Chiusura della sessione non riuscita", sync.Error);
            var closed = WaitReady(options.EffectiveCloseTimeout, CancellationToken.None);
            if (closed is not null) return Fail(BurnStep.Closing, "Chiusura della sessione non completata", closed);

            // After a Test_Write the medium must still be blank (Requirement 10.2-10.3).
            if (options.TestWrite)
            {
                Report(BurnStep.CheckAfterTest, layout.Tracks.Count);
                var after = MmcCommands.ReadDiscInformation(_transport);
                if (!after.TryGetValue(out var afterDisc))
                    return Fail(BurnStep.CheckAfterTest, "Controllo del supporto dopo la prova non riuscito", after.Error);
                if (afterDisc.Status != RecordingStatus.Blank)
                    return Result(BurnStatus.Failed, BurnStep.CheckAfterTest,
                        "Errore del drive: dopo la scrittura di prova il supporto risulta scritto.");
            }

            Report(BurnStep.Done, layout.Tracks.Count);
            return Result(BurnStatus.Completed, BurnStep.Done, options.TestWrite
                ? "Scrittura di prova completata senza errori: il supporto è ancora vuoto."
                : "Masterizzazione completata.");
        }
        finally
        {
            if (prevented) MmcCommands.PreventAllowMediumRemoval(_transport, prevent: false);
            if (locked) exclusive!.UnlockVolume();
        }
    }

    /// <summary>WRITE(10) repeated on NOT READY / LONG WRITE IN PROGRESS (02/04/08) with a growing wait (Requirement 9.9).</summary>
    private MmcError? WriteWithRetry(WriteBlock block, TimeSpan limit)
    {
        var delay = MinRetryDelay;
        var waited = TimeSpan.Zero;
        while (true)
        {
            var r = MmcCommands.Write10(_transport, block.Lba, block.Sectors, block.Data);
            if (r.IsSuccess) return null;
            if (!IsLongWrite(r.Error) || waited >= limit) return r.Error;
            _delay(delay);
            waited += delay;
            delay = TimeSpan.FromTicks(Math.Min(MaxRetryDelay.Ticks, delay.Ticks * 2));
        }
    }

    /// <summary>TEST UNIT READY until GOOD; 02/04/xx (becoming ready, operation or long write in progress) waits. Null when ready.</summary>
    private MmcError? WaitReady(TimeSpan timeout, CancellationToken ct)
    {
        var until = _clock() + timeout;
        while (true)
        {
            var r = MmcCommands.TestUnitReady(_transport);
            if (r.IsSuccess) return null;
            if (!IsBusy(r.Error) || _clock() >= until || ct.IsCancellationRequested) return r.Error;
            _delay(TimeSpan.FromMilliseconds(500));
        }
    }

    private static bool IsLongWrite(MmcError? e) => e is MmcError.CommandError { Sense: { Key: 0x02, Asc: 0x04, Ascq: 0x08 } };

    private static bool IsBusy(MmcError? e) =>
        e is MmcError.CommandError { Sense: { Key: 0x02, Asc: 0x04, Ascq: 0x01 or 0x07 or 0x08 } };

    private static int TrackAt(TrackLayout layout, int lba)
    {
        int track = 1;
        foreach (var t in layout.Tracks)
            if ((t.Index0Lba ?? t.StartLba) <= lba) track = t.Number;
        return track;
    }
}
