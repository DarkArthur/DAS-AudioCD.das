using System.Collections.ObjectModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DAS.Design.Charts;
using DiscCheck.App.Startup;
using DiscCheck.Burn;
using DiscCheck.Core;
using DiscCheck.Core.Burning;
using DiscCheck.Scsi.Drives;
using Serilog;

namespace DiscCheck.App.ViewModels;

/// <summary>One track of the project in the Masterizza view; editable fields write back into the project.</summary>
public sealed partial class BurnTrackViewModel(BurnViewModel owner, int index, TrackSpec track, string length, string files)
    : ObservableObject
{
    public int Number => index + 1;
    public int Index => index;
    public string Length { get; } = length;
    public string Files { get; } = files;

    /// <summary>Selection in the track list, used by remove, move and insertion (v2 Requirement 20).</summary>
    [ObservableProperty] private bool _isSelected;

    partial void OnIsSelectedChanged(bool value) => owner.OnSelectionChanged();

    [ObservableProperty] private string _title = track.Text?.Title ?? string.Empty;
    [ObservableProperty] private string _isrc = track.Isrc ?? string.Empty;
    [ObservableProperty] private decimal _pauseSeconds = track.SilencePregapFrames / (decimal)RedBook.FramesPerSecond;

    partial void OnTitleChanged(string value) => owner.UpdateTrack(index, t => t with
    {
        Text = (t.Text ?? new CdTextFields()) with { Title = string.IsNullOrWhiteSpace(value) ? null : value },
    });

    partial void OnIsrcChanged(string value) => owner.UpdateTrack(index, t => t with
    {
        Isrc = string.IsNullOrWhiteSpace(value) ? null : IsrcCode.TryNormalize(value, out var n) ? n : value.Trim(),
    });

    partial void OnPauseSecondsChanged(decimal value) => owner.UpdateTrack(index, t => t with
    {
        SilencePregapFrames = (int)Math.Round(Math.Max(0, value) * RedBook.FramesPerSecond),
    });
}

/// <summary>A write speed offered by the drive (page 0x2A).</summary>
public sealed record WriteSpeedOption(int X, int KBps)
{
    public override string ToString() => $"{X}x ({KBps} kB/s)";
}

/// <summary>A validation outcome shown in the view.</summary>
public sealed record BurnIssueRow(string Severity, string Where, string Rule, string Message, bool IsError);

/// <summary>
/// Masterizza view (v2 B1-B2): drive write capabilities, project creation from a folder or CUE sheet, editing, saving,
/// Red Book validation and the Burn_Job. In B2 only Test_Write is allowed (the laser does not burn). Orchestration only:
/// the logic is in Core and Burn.
/// </summary>
public sealed partial class BurnViewModel : ObservableObject
{
    public const string BurnUnavailableText =
        "In questa versione è disponibile solo la prova di scrittura (Test_Write): il laser non scrive e il disco resta vuoto. La scrittura reale arriverà con la milestone B3.";

    private readonly DriveViewModel _drives;
    private readonly IScsiTransportFactory _transports;
    private readonly ProjectImporter _importer;
    private readonly SourceProbe _probe;
    private readonly AtipTable? _atip;
    private readonly DriveOperationGate? _gate;
    private readonly IPowerRequest? _power;
    private readonly bool _enabled;

    private DriveWriteReport? _report;
    private char? _reportDrive;
    private TrackLayout? _layout;
    private bool _hasErrors;
    private CancellationTokenSource? _burnCts;
    private readonly List<ChartSample> _bufferSamples = [];
    private readonly List<ChartSample> _speedSamples = [];

    private BurnProject? _project;
    private IReadOnlyDictionary<string, SourceInfo> _sources = new Dictionary<string, SourceInfo>();
    private int? _maxLeadOutLba;
    private bool _loading;
    private bool _hasUnsavedChanges;

    public BurnViewModel(DriveViewModel drives, IScsiTransportFactory transports, SourceProbe probe, StartupInfo startup,
                         AtipTable? atip = null, DriveOperationGate? gate = null, IPowerRequest? power = null)
    {
        _drives = drives;
        _transports = transports;
        _probe = probe;
        _importer = new ProjectImporter(probe);
        _atip = atip;
        _gate = gate;
        _power = power;
        _enabled = startup.ScansEnabled;
        drives.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(DriveViewModel.SelectedDrive))
            {
                CapabilityLines.Clear();
                _maxLeadOutLba = null;
                SetReport(null, null);
                ReadCapabilitiesCommand.NotifyCanExecuteChanged();
                Revalidate();
            }
        };
    }

    public ObservableCollection<string> CapabilityLines { get; } = [];
    public ObservableCollection<BurnTrackViewModel> Tracks { get; } = [];
    public ObservableCollection<BurnIssueRow> Issues { get; } = [];
    public ObservableCollection<WriteSpeedOption> WriteSpeeds { get; } = [];
    public ObservableCollection<string> ConfirmationLines { get; } = [];

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ReadCapabilitiesCommand), nameof(RemoveSelectedTracksCommand), nameof(MoveSelectedTrackUpCommand), nameof(MoveSelectedTrackDownCommand))]
    private bool _isBusy;
    [ObservableProperty] private string? _projectPath;
    [ObservableProperty] private string _projectName = string.Empty;
    [ObservableProperty] private string _mcn = string.Empty;
    [ObservableProperty] private string? _summary;
    [ObservableProperty] private string? _validationSummary;
    [ObservableProperty] private string? _errorMessage;
    [ObservableProperty] private string? _statusText;
    [ObservableProperty] [NotifyCanExecuteChangedFor(nameof(PrepareBurnCommand))] private WriteSpeedOption? _selectedWriteSpeed;
    [ObservableProperty] [NotifyCanExecuteChangedFor(nameof(PrepareBurnCommand))] private bool _isConfirming;
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(PrepareBurnCommand), nameof(CancelBurnCommand), nameof(ReadCapabilitiesCommand),
                                nameof(RemoveSelectedTracksCommand), nameof(MoveSelectedTrackUpCommand), nameof(MoveSelectedTrackDownCommand))]
    private bool _isBurning;
    [ObservableProperty] private string? _burnStepText;
    [ObservableProperty] private double _burnPercent;
    [ObservableProperty] private string? _burnDetails;
    [ObservableProperty] private string? _burnResult;
    [ObservableProperty] private bool _burnSucceeded;
    [ObservableProperty] private IReadOnlyList<ChartSeries>? _burnChartSeries;

    public bool HasProject => _project is not null;
    public bool HasErrorMessage => !string.IsNullOrEmpty(ErrorMessage);
    public bool HasCapabilities => CapabilityLines.Count > 0;
    public bool HasIssues => Issues.Count > 0;
    public bool IsIdle => !IsBusy && !IsBurning;

    /// <summary>The project can be changed: not while files are read nor during a Burn_Job (v2 Requirement 20.8).</summary>
    public bool CanEdit => IsIdle && HasProject;

    /// <summary>The project has changes not yet saved to a file (v2 Requirement 20.7).</summary>
    public bool HasUnsavedChanges
    {
        get => _hasUnsavedChanges;
        private set => SetProperty(ref _hasUnsavedChanges, value);
    }
    public string BurnUnavailable => BurnUnavailableText;
    public bool HasBurnResult => !string.IsNullOrEmpty(BurnResult);

    /// <summary>Test_Write is forced on until milestone B3 (<see cref="BurnOptions.AllowRealWrite"/>).</summary>
    public bool TestWrite => true;

    public bool TestWriteEditable => false;

    /// <summary>Folder of the temporary disc image (tests use their own folder).</summary>
    public string ImageFolder { get; set; } = DiscImageBuilder.DefaultFolder();

    public ChartAxisSpec BurnAxisSpec { get; } = new("Tempo (mm:ss)", "Buffer (%) / Velocità (x)");

    /// <summary>The project as edited in the view.</summary>
    public BurnProject? Project => _project;

    partial void OnErrorMessageChanged(string? value) => OnPropertyChanged(nameof(HasErrorMessage));
    partial void OnIsBusyChanged(bool value)
    {
        OnPropertyChanged(nameof(IsIdle));
        OnPropertyChanged(nameof(CanEdit));
        PrepareBurnCommand.NotifyCanExecuteChanged();
    }

    partial void OnIsBurningChanged(bool value)
    {
        OnPropertyChanged(nameof(IsIdle));
        OnPropertyChanged(nameof(CanEdit));
    }

    partial void OnBurnResultChanged(string? value) => OnPropertyChanged(nameof(HasBurnResult));

    partial void OnProjectNameChanged(string value)
    {
        if (_loading || _project is null) return;
        _project = _project with { Name = string.IsNullOrWhiteSpace(value) ? null : value.Trim() };
        HasUnsavedChanges = true;
    }

    partial void OnMcnChanged(string value)
    {
        if (_loading || _project is null) return;
        _project = _project with
        {
            Mcn = string.IsNullOrWhiteSpace(value) ? null : MediaCatalogNumber.TryNormalize(value, out var n) ? n : value.Trim(),
        };
        HasUnsavedChanges = true;
        Revalidate();
    }

    // ---- drive capabilities (v2 Requirement 3) -------------------------------------------------------------

    private bool CanReadCapabilities() => _enabled && !IsBusy && !IsBurning && _drives.SelectedDrive is { IsIdentified: true };

    [RelayCommand(CanExecute = nameof(CanReadCapabilities))]
    public async Task ReadCapabilitiesAsync()
    {
        if (_drives.SelectedDrive?.Item.Info is not { } info) return;
        using var lease = _gate?.TryAcquire(info.Letter, "Masterizza");
        if (_gate is not null && lease is null)
        {
            ErrorMessage = _gate.BusyMessage(info.Letter);
            return;
        }

        IsBusy = true;
        ErrorMessage = null;
        try
        {
            var report = await Task.Run(() =>
            {
                using var transport = _transports.Open(info.Letter);
                return WriteCapabilitiesProbe.Probe(transport, _atip);
            });
            CapabilityLines.Clear();
            foreach (var line in WriteCapabilitiesProbe.Describe(report)) CapabilityLines.Add(line);
            _maxLeadOutLba = report.MaxLeadOutLba;
            SetReport(report, info.Letter);
            Revalidate();
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Write capabilities probe failed");
            ErrorMessage = $"Lettura delle capacità non riuscita: {ex.Message}";
        }
        finally
        {
            IsBusy = false;
            OnPropertyChanged(nameof(HasCapabilities));
        }
    }

    // ---- project (v2 Requirements 2 and 4) ---------------------------------------------------------------

    public Task ImportFolderAsync(string folder) => LoadAsync(() => _importer.FromFolder(folder), null);

    public Task ImportCueAsync(string cuePath) => LoadAsync(() => _importer.FromCue(cuePath), null);

    public Task OpenProjectAsync(string path) => LoadAsync(() =>
    {
        var project = BurnProjectSerializer.Deserialize(File.ReadAllText(path), Path.GetDirectoryName(Path.GetFullPath(path)));
        var changed = SourceProbe.ChangedFiles(project);
        if (changed.Count > 0)
            throw new InvalidDataException("File della Sorgente modificati o mancanti dopo il salvataggio del progetto: " +
                                           string.Join(", ", changed.Select(Path.GetFileName)));
        return project;
    }, path);

    public async Task SaveProjectAsync(string path)
    {
        if (_project is not { } project) return;
        try
        {
            var json = BurnProjectSerializer.Serialize(project, Path.GetDirectoryName(Path.GetFullPath(path)));
            await File.WriteAllTextAsync(path, json);
            ProjectPath = path;
            HasUnsavedChanges = false;
            StatusText = $"Progetto salvato in {path}.";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            ErrorMessage = $"Salvataggio del progetto non riuscito: {ex.Message}";
        }
    }

    private async Task LoadAsync(Func<BurnProject> load, string? path)
    {
        IsBusy = true;
        ErrorMessage = null;
        StatusText = "Lettura dei file della Sorgente…";
        try
        {
            var (project, sources) = await Task.Run(() =>
            {
                var p = load();
                return (p, _probe.InspectAll(p));
            });
            _project = project;
            _sources = sources;
            ProjectPath = path;
            HasUnsavedChanges = path is null;
            ShowProject();
            StatusText = null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or CueSheetException
                                       or BurnProjectFormatException or InvalidDataException or SourceFileException)
        {
            ErrorMessage = ex.Message;
            StatusText = null;
        }
        finally
        {
            IsBusy = false;
        }
    }

    internal void UpdateTrack(int index, Func<TrackSpec, TrackSpec> change)
    {
        if (_loading || _project is null || index >= _project.Tracks.Count) return;
        var tracks = _project.Tracks.ToList();
        tracks[index] = change(tracks[index]);
        _project = _project with { Tracks = tracks };
        HasUnsavedChanges = true;
        Revalidate();
    }

    // ---- track list (v2 Requirement 20) ---------------------------------------------------------------------

    /// <summary>Replaces the current project with an empty one, to be filled with <see cref="AddFilesAsync"/>.</summary>
    public void NewEmptyProject()
    {
        if (!IsIdle) return;
        ErrorMessage = null;
        StatusText = "Progetto vuoto: aggiungi i file FLAC/WAV.";
        _project = new BurnProject();
        _sources = new Dictionary<string, SourceInfo>(StringComparer.OrdinalIgnoreCase);
        ProjectPath = null;
        HasUnsavedChanges = false;
        ShowProject();
    }

    /// <summary>
    /// Adds files after the last selected track, or at the end (v2 Requirement 20.1-20.2); creates an empty project when
    /// there is none. Files that cannot be used are reported and not added.
    /// </summary>
    public async Task AddFilesAsync(IReadOnlyList<string> paths)
    {
        if (!IsIdle || paths.Count == 0) return;
        IsBusy = true;
        ErrorMessage = null;
        StatusText = "Lettura dei file…";
        try
        {
            var (tracks, sources, rejected) = await Task.Run(() => _importer.TracksFor(paths));
            var project = _project ?? new BurnProject();
            int position = SelectedIndexes().DefaultIfEmpty(project.Tracks.Count - 1).Max() + 1;
            string? note = null;
            if (tracks.Count > 0)
            {
                var all = new Dictionary<string, SourceInfo>(_sources, StringComparer.OrdinalIgnoreCase);
                foreach (var s in sources) all[s.Path] = s;
                _sources = all;
                var edit = BurnProjectEditing.Insert(project, position, tracks);
                _project = edit.Project;
                HasUnsavedChanges = true;
                ShowProject(Enumerable.Range(position, tracks.Count));
                note = Track1Note(edit);
            }
            StatusText = $"{TrackCount(tracks.Count, "aggiunt")}.{note}";
            if (rejected.Count > 0)
                ErrorMessage = "File non aggiunti: " + string.Join("; ", rejected.Select(r => $"{Path.GetFileName(r.Path)} ({r.Reason})"));
        }
        finally
        {
            IsBusy = false;
        }
    }

    private bool HasSelection() => CanEdit && Tracks.Any(t => t.IsSelected);
    private bool HasSingleSelectionAbove() => CanEdit && SelectedIndexes() is [> 0];
    private bool HasSingleSelectionBelow() => CanEdit && SelectedIndexes() is [var i] && i < Tracks.Count - 1;

    [RelayCommand(CanExecute = nameof(HasSelection))]
    public void RemoveSelectedTracks()
    {
        if (_project is null) return;
        var selected = SelectedIndexes();
        var edit = BurnProjectEditing.Remove(_project, selected);
        _project = edit.Project;
        HasUnsavedChanges = true;
        ShowProject();
        StatusText = $"{TrackCount(selected.Count, "rimoss")}.{Track1Note(edit)}";
    }

    [RelayCommand(CanExecute = nameof(HasSingleSelectionAbove))]
    public void MoveSelectedTrackUp()
    {
        if (SelectedIndexes() is [var i]) MoveTrack(i, i - 1);
    }

    [RelayCommand(CanExecute = nameof(HasSingleSelectionBelow))]
    public void MoveSelectedTrackDown()
    {
        if (SelectedIndexes() is [var i]) MoveTrack(i, i + 1);
    }

    /// <summary>Moves a track (buttons or drag in the list); the moved track stays selected.</summary>
    public void MoveTrack(int from, int to)
    {
        if (!CanEdit || _project is null || from == to
            || from < 0 || from >= _project.Tracks.Count || to < 0 || to >= _project.Tracks.Count)
            return;
        var edit = BurnProjectEditing.Move(_project, from, to);
        _project = edit.Project;
        HasUnsavedChanges = true;
        ShowProject([to]);
        StatusText = edit.Track1PauseRaised ? Track1Note(edit).TrimStart() : null;
    }

    internal void OnSelectionChanged()
    {
        RemoveSelectedTracksCommand.NotifyCanExecuteChanged();
        MoveSelectedTrackUpCommand.NotifyCanExecuteChanged();
        MoveSelectedTrackDownCommand.NotifyCanExecuteChanged();
    }

    private List<int> SelectedIndexes() => Tracks.Where(t => t.IsSelected).Select(t => t.Index).ToList();

    private static string TrackCount(int n, string participle) => n == 1 ? $"1 traccia {participle}a" : $"{n} tracce {participle}e";

    private static string Track1Note(TrackListEdit edit) => edit.Track1PauseRaised
        ? " La pausa prima della traccia 1 è stata portata a 2 secondi, il minimo del Red Book."
        : string.Empty;

    private void ShowProject(IEnumerable<int>? select = null)
    {
        var selected = select?.ToHashSet() ?? [];
        _loading = true;
        try
        {
            ProjectName = _project?.Name ?? string.Empty;
            Mcn = _project?.Mcn ?? string.Empty;
            Tracks.Clear();
            if (_project is { } project)
            {
                for (int i = 0; i < project.Tracks.Count; i++)
                {
                    var t = project.Tracks[i];
                    Tracks.Add(new BurnTrackViewModel(this, i, t, TrackLength(t),
                        string.Join(" + ", t.Segments.Select(s => Path.GetFileName(s.Source.Path)).Distinct()))
                    {
                        IsSelected = selected.Contains(i),
                    });
                }
            }
        }
        finally
        {
            _loading = false;
        }
        OnPropertyChanged(nameof(HasProject));
        OnPropertyChanged(nameof(CanEdit));
        OnSelectionChanged();
        Revalidate();
    }

    private string TrackLength(TrackSpec t)
    {
        try
        {
            long samples = TrackLayoutPlanner.AudioSamples(t, p => _sources.TryGetValue(p, out var s) ? s.Samples : 0);
            return Duration(samples);
        }
        catch (ArgumentException)
        {
            return "—";
        }
    }

    private static string Duration(long samples)
    {
        long seconds = samples / (RedBook.SamplesPerFrame * RedBook.FramesPerSecond);
        return string.Create(CultureInfo.InvariantCulture, $"{seconds / 60}:{seconds % 60:00}");
    }

    // ---- validation (v2 Requirement 5) ---------------------------------------------------------------------

    private void Revalidate()
    {
        Issues.Clear();
        if (_project is not { } project)
        {
            _layout = null;
            PrepareBurnCommand.NotifyCanExecuteChanged();
            Summary = ValidationSummary = null;
            OnPropertyChanged(nameof(HasIssues));
            return;
        }

        var result = RedBookValidator.Validate(project, _sources, _maxLeadOutLba);
        _layout = result.Layout;
        _hasErrors = result.Errors.Any();
        CancelPrepare();
        PrepareBurnCommand.NotifyCanExecuteChanged();
        foreach (var issue in result.Issues)
        {
            Issues.Add(new BurnIssueRow(
                issue.Severity == IssueSeverity.Error ? "Errore" : "Avviso",
                issue.Track is { } n ? $"Traccia {n}" : "Disco",
                issue.RuleId, issue.Message, issue.Severity == IssueSeverity.Error));
        }

        Summary = result.Layout is { } layout
            ? $"{layout.Tracks.Count} tracce, durata {Duration(layout.TotalSamples)}, lead-out a LBA {layout.LeadOutLba} ({RedBookValidator.Msf(layout.LeadOutLba)})"
            : $"{project.Tracks.Count} tracce";
        int errors = result.Errors.Count(), warnings = result.Warnings.Count();
        ValidationSummary = errors == 0 && warnings == 0
            ? "Il progetto rispetta il Red Book."
            : $"{errors} errori, {warnings} avvisi.";
        OnPropertyChanged(nameof(HasIssues));
    }

    // ---- Burn_Job (v2 Requirements 6, 7, 9, 10, 13) ------------------------------------------------------------

    private void SetReport(DriveWriteReport? report, char? letter)
    {
        _report = report;
        _reportDrive = letter;
        WriteSpeeds.Clear();
        if (report?.Page2A is { } page)
        {
            foreach (int kbps in page.WriteSpeedsKBps.Where(k => k > 0).Distinct().OrderBy(k => k))
                WriteSpeeds.Add(new WriteSpeedOption((int)Math.Round(kbps / 176.4), kbps));
        }
        // The slowest speed by default: the safest for audio (v2 Requirement 9.1).
        SelectedWriteSpeed = WriteSpeeds.FirstOrDefault();
        CancelPrepare();
        PrepareBurnCommand.NotifyCanExecuteChanged();
    }

    /// <summary>Why the Burn_Job cannot start, or null when it can.</summary>
    public string? BurnBlockedReason()
    {
        if (!_enabled) return "Le operazioni sul drive non sono disponibili (privilegi insufficienti).";
        if (_project is null) return "Nessun progetto.";
        if (_layout is null || _hasErrors) return "Il progetto ha errori Red Book da correggere.";
        if (_report is null || _reportDrive != _drives.SelectedDrive?.Item.Info?.Letter)
            return "Leggi prima le capacità di scrittura del drive con il disco inserito.";
        if (!_report.CanWriteSao) return "Il drive non dichiara la scrittura SAO di CD-R.";
        if (!_report.CanTestWrite) return "Il drive non dichiara la prova di scrittura (Test_Write).";
        if (_report.Media != MediaState.Blank) return "Il disco nel drive non è un CD-R vuoto.";
        if (SelectedWriteSpeed is null) return "Scegli la velocità di scrittura.";
        return null;
    }

    private bool CanPrepareBurn() => !IsBusy && !IsBurning && !IsConfirming && BurnBlockedReason() is null;

    /// <summary>Shows the summary the user must confirm before any write command (v2 Requirement 9.1).</summary>
    [RelayCommand(CanExecute = nameof(CanPrepareBurn))]
    public void PrepareBurn()
    {
        if (_report is not { } report || _layout is not { } layout || SelectedWriteSpeed is not { } speed) return;
        var info = _drives.SelectedDrive?.Item.Info;
        ConfirmationLines.Clear();
        ConfirmationLines.Add($"Drive: {info?.Letter}: {info?.Vendor} {info?.Model}".TrimEnd());
        ConfirmationLines.Add(report.MediaId is { } id
            ? $"Supporto: CD-R vuoto, ATIP {id} ({(_atip ?? AtipTable.Empty).Lookup(id)})"
            : "Supporto: CD-R vuoto");
        ConfirmationLines.Add($"Velocità: {speed}");
        ConfirmationLines.Add($"Tracce: {layout.Tracks.Count}, durata {Duration(layout.TotalSamples)}, lead-out {RedBookValidator.Msf(layout.LeadOutLba)}");
        ConfirmationLines.Add("Modalità: SAO (Disc-At-Once), prova di scrittura (Test_Write): il laser non scrive, il disco resta vuoto.");
        ConfirmationLines.Add($"Immagine temporanea: {ImageFolder}");
        BurnResult = null;
        IsConfirming = true;
    }

    [RelayCommand]
    public void CancelPrepare()
    {
        if (!IsConfirming) return;
        IsConfirming = false;
        ConfirmationLines.Clear();
    }

    /// <summary>Runs the confirmed Burn_Job: disc image, then the SCSI sequence on a dedicated thread.</summary>
    [RelayCommand]
    public async Task ConfirmBurnAsync()
    {
        if (!IsConfirming || _project is not { } project || _layout is not { } layout || SelectedWriteSpeed is not { } speed
            || _drives.SelectedDrive?.Item.Info is not { } info)
            return;
        IsConfirming = false;
        ConfirmationLines.Clear();

        using var lease = _gate?.TryAcquire(info.Letter, "Masterizza");
        if (_gate is not null && lease is null)
        {
            ErrorMessage = _gate.BusyMessage(info.Letter);
            return;
        }

        using var power = _power?.Acquire();
        using var cts = new CancellationTokenSource();
        _burnCts = cts;
        IsBurning = true;
        ErrorMessage = null;
        BurnResult = null;
        BurnPercent = 0;
        BurnDetails = null;
        _bufferSamples.Clear();
        _speedSamples.Clear();
        BurnChartSeries = null;
        var options = new BurnOptions(speed.KBps, TestWrite: true);
        try
        {
            BurnStepText = "Preparazione dell'immagine del disco…";
            var imageProgress = new Progress<double>(p => BurnPercent = p * 100);
            using var image = await Task.Run(() => new DiscImageBuilder(_probe)
                .Build(project, layout, ImageFolder, imageProgress, cts.Token));

            byte[] cue = CueSheetBuilder.Build(layout);
            var progress = new Progress<BurnProgress>(OnBurnProgress);
            BurnPercent = 0;
            BurnStepText = StepText(BurnStep.Start);
            var result = await Task.Factory.StartNew(() =>
            {
                using var transport = _transports.Open(info.Letter);
                using var pipeline = new BurnPipeline(image, transport.MaxTransferBytes);
                return new BurnSession(transport).Run(cue, layout, pipeline, options, progress, cts.Token);
            }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);

            Log.Information("Burn_Job on {Drive}: {Status} at {Step}, {Message}", info.Letter, result.Status, result.Step, result.Message);
            BurnSucceeded = result.Status == BurnStatus.Completed;
            BurnStepText = result.Status switch
            {
                BurnStatus.Completed => "Completata",
                BurnStatus.Cancelled => "Annullata",
                _ => "Non riuscita",
            };
            if (BurnSucceeded) BurnPercent = 100;
            BurnResult = result.Status == BurnStatus.Completed
                ? string.Create(CultureInfo.InvariantCulture,
                    $"{result.Message} Velocità media {result.AverageSpeedX:0.0}x, durata {result.Elapsed:mm\\:ss}.")
                : result.Message;
        }
        catch (OperationCanceledException)
        {
            BurnSucceeded = false;
            BurnStepText = "Annullata";
            BurnResult = "Masterizzazione annullata prima dell'invio di comandi di scrittura: il disco non è stato toccato.";
        }
        catch (Exception ex) when (ex is DiscImageException or SourceFileException or IOException or UnauthorizedAccessException)
        {
            Log.Error(ex, "Disc image preparation failed");
            BurnSucceeded = false;
            BurnStepText = "Non riuscita";
            BurnResult = $"Preparazione dell'immagine non riuscita: {ex.Message} Il disco non è stato toccato.";
        }
        finally
        {
            _burnCts = null;
            IsBurning = false;
        }
    }

    private bool CanCancelBurn() => IsBurning;

    [RelayCommand(CanExecute = nameof(CanCancelBurn))]
    public void CancelBurn() => _burnCts?.Cancel();

    private void OnBurnProgress(BurnProgress p)
    {
        BurnStepText = StepText(p.Step);
        BurnPercent = p.Percent;
        double seconds = p.Elapsed.TotalSeconds;
        BurnDetails = string.Create(CultureInfo.InvariantCulture,
            $"Traccia {p.CurrentTrack}, {p.SectorsWritten}/{p.TotalSectors} settori, {p.SpeedX:0.0}x, buffer {(p.BufferFillPercent is { } b ? $"{b:0}%" : "n/d")}, {p.Elapsed:mm\\:ss}");
        if (p.Step != BurnStep.Writing) return;
        _bufferSamples.Add(new ChartSample(seconds, p.BufferFillPercent, null, null, null));
        _speedSamples.Add(new ChartSample(seconds, p.SpeedX, null, null, null));
        BurnChartSeries =
        [
            new ChartSeries("Buffer (%)", _bufferSamples.ToArray(), ChartSeriesKind.CompareCurve, 0),
            new ChartSeries("Velocità (x)", _speedSamples.ToArray(), ChartSeriesKind.CompareCurve, 1),
        ];
    }

    public static string StepText(BurnStep step) => step switch
    {
        BurnStep.Start or BurnStep.ExclusiveAccess => "Accesso esclusivo al drive…",
        BurnStep.Medium => "Controllo del supporto…",
        BurnStep.Capabilities => "Controllo delle capacità del drive…",
        BurnStep.Speed => "Impostazione della velocità…",
        BurnStep.WriteParameters => "Parametri di scrittura (SAO, Test_Write)…",
        BurnStep.CueSheet => "Invio del cue sheet…",
        BurnStep.Writing => "Scrittura di prova in corso…",
        BurnStep.Closing => "Chiusura della sessione…",
        BurnStep.CheckAfterTest => "Controllo del disco dopo la prova…",
        _ => "Completata",
    };
}
