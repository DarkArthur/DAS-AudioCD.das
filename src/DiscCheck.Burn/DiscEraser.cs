using System.Diagnostics;
using DiscCheck.Scsi;
using DiscCheck.Scsi.Drives;
using Serilog;

namespace DiscCheck.Burn;

/// <summary>Outcome of <see cref="DiscEraser.Erase"/>; the message is for the user.</summary>
public sealed record EraseResult(bool Succeeded, string Message, TimeSpan Elapsed);

/// <summary>
/// Erasing a CD-RW before a Burn_Job (v2 Requirement 9.8), standard MMC only: exclusive access as for the write, BLANK
/// with the immediate bit, then TEST UNIT READY until the drive is ready again, and a check that the medium is blank.
/// BLANK cannot be stopped once sent, so cancellation is honoured only before it. Errors are values; the tray and the
/// volume are always released.
/// </summary>
public sealed class DiscEraser
{
    /// <summary>Waiting limit after BLANK: a minimal erase takes about a minute, a full one up to the disc length at 1x.</summary>
    public static TimeSpan TimeoutFor(BlankType type) =>
        type == BlankType.Minimal ? TimeSpan.FromMinutes(10) : TimeSpan.FromMinutes(120);

    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(1);

    private readonly IScsiTransport _transport;
    private readonly Action<TimeSpan> _delay;
    private readonly Func<TimeSpan> _clock;

    public DiscEraser(IScsiTransport transport, Action<TimeSpan>? delay = null, Func<TimeSpan>? clock = null)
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

    public EraseResult Erase(BlankType type, CancellationToken ct = default)
    {
        var start = _clock();
        var exclusive = _transport as IExclusiveAccess;
        bool locked = false, prevented = false;
        EraseResult Result(bool ok, string message) => new(ok, message, _clock() - start);
        EraseResult Fail(string what, MmcError? error)
        {
            Log.Error("Erase ({Type}): {What}: {Error}", type, what, error);
            return Result(false, $"{what}: {(error is null ? "errore" : ScsiErrorMessages.Describe(error))}");
        }

        try
        {
            if (exclusive is not null)
            {
                if (!exclusive.TryLockVolume(out int win32))
                    return Result(false, $"Il drive è in uso da un altro programma (blocco del volume non riuscito, errore Win32 {win32}).");
                locked = true;
            }
            var prevent = MmcCommands.PreventAllowMediumRemoval(_transport, prevent: true);
            if (!prevent.IsSuccess) return Fail("Blocco del cassetto non riuscito", prevent.Error);
            prevented = true;

            var info = MmcCommands.ReadDiscInformation(_transport);
            if (!info.TryGetValue(out var disc)) return Fail("Lettura dello stato del supporto non riuscita", info.Error);
            if (!disc.Erasable) return Result(false, "Il supporto non è riscrivibile: solo un CD-RW può essere cancellato.");
            if (ct.IsCancellationRequested) return Result(false, "Cancellazione annullata: il disco non è stato toccato.");

            var blank = MmcCommands.Blank(_transport, type, immediate: true);
            if (!blank.IsSuccess) return Fail("Comando di cancellazione (BLANK) non riuscito", blank.Error);
            Log.Information("Erase ({Type}) started", type);

            var until = _clock() + TimeoutFor(type);
            while (true)
            {
                var ready = MmcCommands.TestUnitReady(_transport);
                if (ready.IsSuccess) break;
                if (!IsBusy(ready.Error)) return Fail("Cancellazione non riuscita", ready.Error);
                if (_clock() >= until) return Result(false, "Cancellazione non completata entro il tempo massimo: il disco va cancellato di nuovo.");
                _delay(PollInterval);
            }

            var after = MmcCommands.ReadDiscInformation(_transport);
            if (!after.TryGetValue(out var erased)) return Fail("Controllo del supporto dopo la cancellazione non riuscito", after.Error);
            if (erased.Status != RecordingStatus.Blank)
                return Result(false, "Dopo la cancellazione il disco non risulta vuoto: ripetere con la cancellazione completa.");

            var elapsed = _clock() - start;
            Log.Information("Erase ({Type}) completed in {Elapsed}", type, elapsed);
            return Result(true, string.Create(System.Globalization.CultureInfo.InvariantCulture,
                $"CD-RW cancellato ({(type == BlankType.Minimal ? "rapida" : "completa")}, {elapsed:mm\\:ss}): il disco è vuoto."));
        }
        finally
        {
            if (prevented) MmcCommands.PreventAllowMediumRemoval(_transport, prevent: false);
            if (locked) exclusive!.UnlockVolume();
        }
    }

    /// <summary>NOT READY with "becoming ready", "operation in progress" or "long write in progress" (02/04/01, 07, 08).</summary>
    private static bool IsBusy(MmcError? e) =>
        e is MmcError.CommandError { Sense: { Key: 0x02, Asc: 0x04, Ascq: 0x01 or 0x07 or 0x08 } };
}
