using System.Collections.ObjectModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DAS.Design.Controls;
using DiscCheck.App.Burning;
using DiscCheck.Core;
using DiscCheck.Core.Burning;
using DiscCheck.Verify;
using Serilog;

namespace DiscCheck.App.ViewModels;

/// <summary>A drive offered for a check after the Burn_Job.</summary>
public sealed record CheckDriveOption(DriveInfoEx Info, bool IsBurner)
{
    public char Letter => Info.Letter;

    public override string ToString() =>
        $"{Info.Letter}: {Info.Vendor} {Info.Model}".TrimEnd() + (IsBurner ? " (masterizzatore)" : string.Empty);
}

/// <summary>
/// Checks after a real Burn_Job (v2 Requirement 12): bit-perfect verification against the Disc_Image and quality scan,
/// both on by default and run in sequence, then the overall outcome Pronto / Da controllare / Scartare saved with the
/// Burn_Job. The verification drive is by default another drive than the burner (D9), the scan drive one that looks like a
/// Lite-On; when the two checks use different drives the user moves the disc in between. Orchestration only: the
/// checks are <see cref="PostBurnChecks"/>, the outcome is <see cref="BurnOutcomeEvaluator"/>.
/// </summary>
public sealed partial class PostBurnViewModel : ObservableObject
{
    private readonly PostBurnChecks? _checks;
    private BurnedDisc? _disc;
    private IDisposable? _image;
    private long? _jobId;
    private CancellationTokenSource? _cts;

    private PostBurnVerification? _verification;
    private PostBurnScan? _scan;
    private bool _verifyDone, _scanDone;
    private char? _discIn;

    public PostBurnViewModel(PostBurnChecks? checks) => _checks = checks;

    public ObservableCollection<CheckDriveOption> Drives { get; } = [];

    /// <summary>The panel is shown: a real Burn_Job just ended without errors and its checks are pending or done.</summary>
    [ObservableProperty] private bool _isOffered;
    [ObservableProperty] [NotifyCanExecuteChangedFor(nameof(StartCommand), nameof(SkipCommand), nameof(CancelCommand), nameof(ContinueCommand))]
    private bool _isRunning;
    [ObservableProperty] [NotifyCanExecuteChangedFor(nameof(StartCommand))] private bool _verifyEnabled = true;
    [ObservableProperty] [NotifyCanExecuteChangedFor(nameof(StartCommand))] private bool _scanEnabled = true;
    [ObservableProperty] private CheckDriveOption? _verifyDrive;
    [ObservableProperty] private CheckDriveOption? _scanDrive;
    [ObservableProperty] [NotifyCanExecuteChangedFor(nameof(StartCommand), nameof(ContinueCommand))] private string? _moveDiscText;
    [ObservableProperty] private string? _stepText;
    [ObservableProperty] private double _percent;
    [ObservableProperty] private string? _verifyMessage;
    [ObservableProperty] private string? _scanMessage;
    [ObservableProperty] [NotifyCanExecuteChangedFor(nameof(StartCommand), nameof(SkipCommand))] private string? _outcomeLabel;
    [ObservableProperty] private string? _outcomeReasons;
    [ObservableProperty] private DasStatus _outcomeStatus;

    public bool HasOutcome => OutcomeLabel is not null;
    public bool IsPending => IsOffered && !HasOutcome;
    public bool HasMoveDisc => MoveDiscText is not null;

    partial void OnOutcomeLabelChanged(string? value)
    {
        OnPropertyChanged(nameof(HasOutcome));
        OnPropertyChanged(nameof(IsPending));
    }

    partial void OnIsOfferedChanged(bool value) => OnPropertyChanged(nameof(IsPending));
    partial void OnMoveDiscTextChanged(string? value) => OnPropertyChanged(nameof(HasMoveDisc));

    /// <summary>Invoked when the checks end (or are skipped) with the outcome; the Disc_Image has been released.</summary>
    public event Action<BurnOutcomeAssessment>? Finished;

    /// <summary>
    /// Offers the checks for the disc just written. <paramref name="image"/> is disposed when they end, so the Disc_Image
    /// stays on disk only while it is needed.
    /// </summary>
    public void Offer(BurnedDisc disc, IDisposable image, long? jobId, char burner, IEnumerable<DriveInfoEx> drives)
    {
        Release();
        _disc = disc;
        _image = image;
        _jobId = jobId;
        _discIn = burner;
        _verification = null;
        _scan = null;
        _verifyDone = _scanDone = false;
        VerifyMessage = ScanMessage = StepText = MoveDiscText = OutcomeLabel = OutcomeReasons = null;
        Percent = 0;

        Drives.Clear();
        foreach (var d in drives) Drives.Add(new CheckDriveOption(d, d.Letter == burner));
        // D9: a drive other than the burner reads the disc as any player would; the burner when it is the only one.
        VerifyDrive = Drives.FirstOrDefault(d => !d.IsBurner) ?? Drives.FirstOrDefault();
        ScanDrive = Drives.FirstOrDefault(d => LooksLikeLiteOn(d.Info)) ?? VerifyDrive;
        VerifyEnabled = ScanEnabled = _checks is not null && Drives.Count > 0;
        IsOffered = true;
        StartCommand.NotifyCanExecuteChanged();
        SkipCommand.NotifyCanExecuteChanged();
        if (VerifyDrive is { } v && v.Letter != burner)
            StepText = $"Sposta il disco nel drive {v.Letter}: prima di avviare i controlli.";
    }

    private static bool LooksLikeLiteOn(DriveInfoEx d) =>
        d.Vendor.Contains("LITE", StringComparison.OrdinalIgnoreCase) || d.Vendor.Contains("PLDS", StringComparison.OrdinalIgnoreCase);

    private bool CanStart() => IsOffered && !IsRunning && !HasOutcome && MoveDiscText is null && _checks is not null
                              && ((VerifyEnabled && VerifyDrive is not null) || (ScanEnabled && ScanDrive is not null));

    /// <summary>Runs the enabled checks in sequence; stops to ask for the disc when the next check uses another drive.</summary>
    [RelayCommand(CanExecute = nameof(CanStart))]
    public async Task StartAsync()
    {
        _discIn = (VerifyEnabled ? VerifyDrive : ScanDrive)?.Letter ?? _discIn;
        await RunAsync();
    }

    private bool CanContinue() => MoveDiscText is not null && !IsRunning;

    /// <summary>The user moved the disc to the drive of the next check.</summary>
    [RelayCommand(CanExecute = nameof(CanContinue))]
    public async Task ContinueAsync()
    {
        MoveDiscText = null;
        _discIn = ScanDrive?.Letter;
        await RunAsync();
    }

    private bool CanSkip() => IsOffered && !IsRunning && !HasOutcome;

    /// <summary>Ends without (further) checks: the outcome is at best "Da controllare".</summary>
    [RelayCommand(CanExecute = nameof(CanSkip))]
    public void Skip()
    {
        MoveDiscText = null;
        Finish();
    }

    private bool CanCancel() => IsRunning;

    [RelayCommand(CanExecute = nameof(CanCancel))]
    public void Cancel() => _cts?.Cancel();

    private async Task RunAsync()
    {
        if (_checks is null || _disc is not { } disc) return;
        IsRunning = true;
        using var cts = new CancellationTokenSource();
        _cts = cts;
        try
        {
            if (VerifyEnabled && !_verifyDone && VerifyDrive is { } v)
            {
                Percent = 0;
                var progress = new Progress<VerifyProgress>(p =>
                {
                    Percent = p.Percent;
                    StepText = $"Verifica bit-perfect: traccia {p.TrackNo} ({p.TrackIndex + 1}/{p.TrackCount}), {p.Percent.ToString("0", CultureInfo.CurrentCulture)}%";
                });
                _verification = await _checks.VerifyAsync(v.Info, disc, progress, s => StepText = s, cts.Token);
                _verifyDone = true;
                VerifyMessage = _verification.Message;
                if (cts.IsCancellationRequested) { Finish(); return; }
            }

            if (ScanEnabled && !_scanDone && ScanDrive is { } s)
            {
                if (_discIn != s.Letter)
                {
                    MoveDiscText = $"Sposta il disco nel drive {s} e premi «Continua» per la scansione di qualità.";
                    return;
                }
                Percent = 0;
                var progress = new Progress<ScanProgress>(p => Percent = p.Percent);
                _scan = await _checks.ScanAsync(s.Info, disc, progress, t => StepText = t, cts.Token);
                _scanDone = true;
                ScanMessage = _scan.Message;
            }
            Finish();
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Checks after the burn failed unexpectedly");
            StepText = $"Controlli non riusciti: {ex.Message}";
            Finish();
        }
        finally
        {
            _cts = null;
            IsRunning = false;
        }
    }

    /// <summary>Outcome of the Burn_Job (Property 11), saved with it; the Disc_Image is deleted.</summary>
    private void Finish()
    {
        var assessment = BurnOutcomeEvaluator.Evaluate(true, _verification?.Result, _scan?.Verdict);
        OutcomeStatus = assessment.Outcome switch
        {
            BurnOutcome.Ready => DasStatus.Ok,
            BurnOutcome.Review => DasStatus.Warn,
            _ => DasStatus.Ko,
        };
        OutcomeReasons = string.Join(" ", assessment.Reasons);
        OutcomeLabel = BurnOutcomeEvaluator.Label(assessment.Outcome);
        StepText = null;
        if (_jobId is long id && _checks is not null)
        {
            try { _checks.UpdateJob(id, _verification?.VerificationId, _scan?.ScanId, assessment.Outcome); }
            catch (Exception ex)
            {
                Log.Error(ex, "Saving the outcome of the Burn_Job failed");
                OutcomeReasons += $" Salvataggio dell'esito non riuscito: {ex.Message}";
            }
        }
        Release();
        Finished?.Invoke(assessment);
    }

    /// <summary>Hides the panel (a new project or Burn_Job); pending checks are dropped and the image released.</summary>
    public void Reset()
    {
        if (IsRunning) return;
        Release();
        IsOffered = false;
        OutcomeLabel = null;
        MoveDiscText = null;
    }

    private void Release()
    {
        _image?.Dispose();
        _image = null;
    }
}
