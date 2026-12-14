using System.Collections.ObjectModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DAS.Design.Charts;
using DiscCheck.App.Burning;
using DiscCheck.App.Startup;
using DiscCheck.Burn;
using DiscCheck.Core;
using DiscCheck.Core.Burning;
using DiscCheck.Scsi;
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
/// Masterizza view (v2 B1-B3): drive write capabilities, project creation from a folder, a CUE sheet or single files,
/// editing, saving, Red Book validation, the Burn_Job (Test_Write or real), its archive and the checks after a real
/// write (<see cref="PostBurnViewModel"/>). Orchestration only: the logic is in Core and Burn.
/// </summary>
public sealed partial class BurnViewModel : ObservableObject
{
    public const string TestWriteNoteText =
        "Prova di scrittura (Test_Write): il drive esegue tutta la masterizzazione con il laser spento, il disco resta vuoto.";

    public const string RealWriteNoteText =
        "Scrittura reale: un CD-R scritto non può essere riscritto. Al termine DiscCheck propone la verifica bit-perfect e la scansione di qualità.";

    private readonly DriveViewModel _drives;
    private readonly PostBurnChecks? _checks;
    private readonly IScsiTransportFactory _transports;
    private readonly ProjectImporter _importer;
    private readonly SourceConverter _converter;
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
                         AtipTable? atip = null, DriveOperationGate? gate = null, IPowerRequest? power = null,
                         PostBurnChecks? checks = null)
    {
        _drives = drives;
        _checks = checks;
        Checks = new PostBurnViewModel(checks);
        Checks.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(PostBurnViewModel.IsRunning)) OnPropertyChanged(nameof(IsChecking));
            if (e.PropertyName is nameof(PostBurnViewModel.IsRunning) or nameof(PostBurnViewModel.IsOffered)
                or nameof(PostBurnViewModel.OutcomeLabel))
                PrepareBurnCommand.NotifyCanExecuteChanged();
        };
        _transports = transports;
        _probe = probe;
        _importer = new ProjectImporter(probe);
        _converter = new SourceConverter(probe);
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
    public bool HasBurnResult => !string.IsNullOrEmpty(BurnResult);

    /// <summary>Verification, scan and outcome after a real Burn_Job (v2 Requirement 12).</summary>
    public PostBurnViewModel Checks { get; }

    /// <summary>The checks after a Burn_Job are running: the window must not close (they hold a drive).</summary>
    public bool IsChecking => Checks.IsRunning;

    /// <summary>
    /// Test_Write: proposed by default for the first Burn_Job of each drive and medium manufacturer (v2 Requirement 10.1);
    /// off and not editable when the drive does not declare it.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(BurnModeNote))]
    [NotifyCanExecuteChangedFor(nameof(PrepareBurnCommand))]
    private bool _testWrite = true;

    public bool TestWriteEditable => _report?.CanTestWrite == true && IsIdle;

    public string BurnModeNote => TestWrite ? TestWriteNoteText : RealWriteNoteText;

    /// <summary>The laser is burning for real: cancelling now leaves the medium unusable (v2 Requirement 9.7).</summary>
    public bool CancelSpoilsMedium => IsBurning && _realWriteStarted;

    private bool _realWriteStarted;

    partial void OnTestWriteChanged(bool value) => CancelPrepare();

    // ---- CD-RW erase (v2 Requirement 9.8) ------------------------------------------------------------------

    /// <summary>The disc in the drive is a CD-RW that is not blank: it can be erased before the Burn_Job.</summary>
    public bool CanEraseDisc => IsIdle && _report is { Erasable: true, Media: MediaState.Appendable or MediaState.Complete }
                                && _reportDrive == _drives.SelectedDrive?.Item.Info?.Letter;

    /// <summary>Erases the CD-RW (the view asks for confirmation first), then reads the drive again.</summary>
    public async Task EraseDiscAsync(BlankType type)
    {
        if (!CanEraseDisc || _drives.SelectedDrive?.Item.Info is not { } info) return;
        using var lease = _gate?.TryAcquire(info.Letter, "Masterizza");
        if (_gate is not null && lease is null)
        {
            ErrorMessage = _gate.BusyMessage(info.Letter);
            return;
        }

        IsBusy = true;
        ErrorMessage = null;
        StatusText = type == BlankType.Minimal
            ? "Cancellazione rapida del CD-RW in corso (circa un minuto)…"
            : "Cancellazione completa del CD-RW in corso (può richiedere decine di minuti)…";
        EraseResult result;
        try
        {
            using var power = _power?.Acquire();
            result = await Task.Factory.StartNew(() =>
            {
                using var transport = _transports.Open(info.Letter);
                return new DiscEraser(transport).Erase(type);
            }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Erase failed");
            result = new EraseResult(false, $"Cancellazione non riuscita: {ex.Message}", TimeSpan.Zero);
        }
        finally
        {
            IsBusy = false;
        }

        StatusText = result.Succeeded ? result.Message : null;
        lease?.Dispose(); // the capabilities are read again under their own lease
        await ReadCapabilitiesAsync();
        if (!result.Succeeded) ErrorMessage ??= result.Message;
    }

    /// <summary>Folder of the temporary disc image (tests use their own folder).</summary>
    public string ImageFolder { get; set; } = DiscImageBuilder.DefaultFolder();

    public ChartAxisSpec BurnAxisSpec { get; } = new("Tempo (mm:ss)", "Buffer (%) / Velocità (x)");

    /// <summary>The project as edited in the view.</summary>
    public BurnProject? Project => _project;

    partial void OnErrorMessageChanged(string? value) => OnPropertyChanged(nameof(HasErrorMessage));
    partial void OnIsBusyChanged(bool value)
    {
        NotifyIdle();
        PrepareBurnCommand.NotifyCanExecuteChanged();
    }

    partial void OnIsBurningChanged(bool value)
    {
        NotifyIdle();
        OnPropertyChanged(nameof(CancelSpoilsMedium));
    }

    private void NotifyIdle()
    {
        OnPropertyChanged(nameof(IsIdle));
        OnPropertyChanged(nameof(CanEdit));
        OnPropertyChanged(nameof(TestWriteEditable));
        OnPropertyChanged(nameof(CanEraseDisc));
        OnPropertyChanged(nameof(CanConvert));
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
            TestWrite = report.CanTestWrite && !await HasCompletedJobAsync(info, Manufacturer(report));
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

    private string? Manufacturer(DriveWriteReport report) =>
        report.MediaId is { } id ? (_atip ?? AtipTable.Empty).Lookup(id) : null;

    /// <summary>Whether this drive already completed a Burn_Job on this manufacturer's media; false when unknown.</summary>
    private async Task<bool> HasCompletedJobAsync(DriveInfoEx drive, string? manufacturer)
    {
        if (_checks is null) return false;
        try { return await Task.Run(() => _checks.HasCompletedJob(drive, manufacturer)); }
        catch (Exception ex)
        {
            Log.Warning(ex, "Reading the Burn_Jobs of the drive failed; Test_Write stays on");
            return false;
        }
    }

    // ---- project (v2 Requirements 2 and 4) ---------------------------------------------------------------

    public Task ImportFolderAsync(string folder) => LoadAsync(() => _importer.FromFolder(folder), null);

    public Task ImportCueAsync(string cuePath) => LoadAsync(() => _importer.FromCue(cuePath), null);

    /// <summary>
    /// Opens a saved project after checking the SHA-256 of its files and of the originals of the converted ones (v2
    /// Requirements 4.7, 21.9). A converted file that is missing or changed, with its original unchanged, is offered for a
    /// new conversion with the recorded parameters; the project opens once the user confirms and the conversion is done.
    /// </summary>
    public async Task OpenProjectAsync(string path)
    {
        if (!IsIdle) return;
        IsBusy = true;
        ErrorMessage = null;
        StatusText = "Controllo dei file della Sorgente…";
        BurnProject project;
        ProjectFileCheck check;
        try
        {
            (project, check) = await Task.Run(() =>
            {
                var p = BurnProjectSerializer.Deserialize(File.ReadAllText(path), Path.GetDirectoryName(Path.GetFullPath(path)));
                return (p, SourceConverter.Check(p));
            });
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or BurnProjectFormatException or InvalidDataException)
        {
            ErrorMessage = ex.Message;
            StatusText = null;
            return;
        }
        finally
        {
            IsBusy = false;
        }

        if (check.Changed.Count > 0)
        {
            ErrorMessage = "File della Sorgente modificati o mancanti dopo il salvataggio del progetto: " +
                           string.Join(", ", check.Changed.Select(Path.GetFileName));
            StatusText = null;
            return;
        }
        string originalNote = check.OriginalChanged.Count == 0
            ? string.Empty
            : $" I file di origine di {string.Join(", ", check.OriginalChanged.Select(s => Path.GetFileName(s.Path)))} sono cambiati o non sono più disponibili: la loro conversione non potrà essere ripetuta.";
        if (check.Reconvertible.Count > 0)
        {
            OfferReconversion(project, path, check.Reconvertible, originalNote);
            return;
        }
        await LoadAsync(() => project, path);
        if (originalNote.Length > 0 && ErrorMessage is null) StatusText = originalNote.TrimStart();
    }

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
        ClearConversionOffer();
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
        ClearConversionOffer();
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

    // ---- conversion of the Sorgente (v2 Requirement 21) -------------------------------------------------------

    public ObservableCollection<string> ConversionLines { get; } = [];

    [ObservableProperty] private bool _isConfirmingConversion;
    [ObservableProperty] private bool _isConverting;
    [ObservableProperty] private double _conversionPercent;
    [ObservableProperty] private string? _conversionText;

    /// <summary>Folder chosen by the user for the converted files; null means <c>DiscCheck 16-44.1</c> beside each source.</summary>
    [ObservableProperty] private string? _conversionFolder;

    private IReadOnlyList<SourceRef> _toConvert = [];
    private PendingOpen? _pendingOpen;
    private CancellationTokenSource? _convertCts;

    /// <summary>A saved project that opens once its converted files are produced again (v2 Requirement 21.9).</summary>
    private sealed record PendingOpen(BurnProject Project, string Path, string Note);

    /// <summary>The project has files that the user can convert to 16 bit / 44.100 Hz stereo (v2 Requirement 21.1).</summary>
    public bool CanConvert => CanEdit && !IsConfirmingConversion && ConvertibleSources().Count > 0;

    /// <summary>The confirmation shown is for repeating the conversions of a saved project, not for new ones.</summary>
    public bool IsReconversion => _pendingOpen is not null;

    private List<SourceRef> ConvertibleSources() =>
        _project?.SourceFiles()
            .Where(s => _sources.TryGetValue(s.Path, out var info) && RedBookValidator.CanConvert(info))
            .ToList() ?? [];

    partial void OnIsConfirmingConversionChanged(bool value) => OnPropertyChanged(nameof(CanConvert));

    partial void OnConversionFolderChanged(string? value)
    {
        if (IsConfirmingConversion && _pendingOpen is null) PrepareConversion();
    }

    /// <summary>
    /// Shows, for every convertible file, the original format, the operations and the destination (v2 Requirement 21.2);
    /// nothing is converted until <see cref="ConfirmConversionAsync"/>.
    /// </summary>
    [RelayCommand]
    public void PrepareConversion()
    {
        var files = ConvertibleSources();
        if (!CanEdit || files.Count == 0) return;
        CancelPrepare();
        _pendingOpen = null;
        _toConvert = files;
        ConversionLines.Clear();
        long bytes = 0;
        foreach (var f in files)
        {
            var info = _sources[f.Path];
            var format = info.Format!.Value; // CanConvert: the format is known
            var plan = ConversionPlan.For(RedBookValidator.ToSourceFormat(format), out _)!;
            ConversionLines.Add($"{Path.GetFileName(f.Path)}: {format.Describe()} → {string.Join("; ", plan.Describe())}.");
            bytes += 44 + info.Samples * 4;
        }
        ConversionLines.Add(ConversionFolder is { } folder
            ? $"Destinazione: {folder}"
            : $"Destinazione: sottocartella «{SourceConverter.DefaultFolderName}» accanto ai file di origine ({string.Join(", ", files.Select(f => Path.GetDirectoryName(f.Path)).Distinct(StringComparer.OrdinalIgnoreCase))})");
        ConversionLines.Add(string.Create(CultureInfo.GetCultureInfo("it-IT"), $"Spazio richiesto: circa {bytes / (1024.0 * 1024):N0} MB."));
        ConversionLines.Add("I file di origine non vengono modificati: il progetto userà i file convertiti, e registra da quale file e con quali parametri sono stati prodotti.");
        IsConfirmingConversion = true;
        OnPropertyChanged(nameof(IsReconversion));
    }

    private void OfferReconversion(BurnProject project, string path, IReadOnlyList<SourceRef> files, string note)
    {
        CancelPrepare();
        // The current project was already given up when the user chose to open another one.
        _project = null;
        _sources = new Dictionary<string, SourceInfo>(StringComparer.OrdinalIgnoreCase);
        ProjectPath = null;
        HasUnsavedChanges = false;
        ShowProject();
        _pendingOpen = new PendingOpen(project, path, note);
        _toConvert = files;
        ConversionLines.Clear();
        ConversionLines.Add($"Il progetto {Path.GetFileName(path)} usa file convertiti che mancano o sono cambiati; i file di origine sono invariati. DiscCheck può ripetere la conversione con gli stessi parametri:");
        foreach (var f in files)
        {
            var c = f.ConvertedFrom!;
            string version = c.Algorithm == PcmConverter.AlgorithmVersion
                ? string.Empty
                : $" Questa versione di DiscCheck usa {PcmConverter.AlgorithmVersion}: il file potrebbe non essere identico a quello registrato.";
            ConversionLines.Add($"{Path.GetFileName(f.Path)}: da {c.Path} ({c.Format}), algoritmo {c.Algorithm}, dither {c.Dither}, seme {c.Seed}.{version}");
        }
        ConversionLines.Add("Se rinunci, il progetto non viene aperto.");
        StatusText = null;
        IsConfirmingConversion = true;
        OnPropertyChanged(nameof(IsReconversion));
    }

    /// <summary>Converts the files shown in the summary, with progress and cancel (v2 Requirement 21.3, 21.7, 21.8).</summary>
    [RelayCommand]
    public async Task ConfirmConversionAsync()
    {
        if (!IsConfirmingConversion) return;
        IsConfirmingConversion = false;
        var pending = _pendingOpen;
        _pendingOpen = null;
        OnPropertyChanged(nameof(IsReconversion));
        var items = _toConvert;
        string? folder = ConversionFolder;

        using var cts = _convertCts = new CancellationTokenSource();
        var done = new List<(SourceRef Old, ConvertedSource New, SourceInfo Info)>();
        string? failure = null;
        bool cancelled = false;
        IsBusy = true;
        IsConverting = true;
        ErrorMessage = null;
        ConversionPercent = 0;
        try
        {
            using var power = _power?.Acquire();
            for (int i = 0; i < items.Count; i++)
            {
                var s = items[i];
                int index = i;
                ConversionText = $"Conversione {i + 1} di {items.Count}: {Path.GetFileName(pending is null ? s.Path : s.ConvertedFrom!.Path)}";
                var progress = new Progress<double>(p => ConversionPercent = 100.0 * (index + p) / items.Count);
                var result = await Task.Run(() =>
                {
                    var converted = pending is null
                        ? _converter.Convert(s.Path, folder ?? SourceConverter.DefaultFolder(s.Path), progress, cts.Token)
                        : _converter.Reconvert(s, progress, cts.Token);
                    return (converted, _probe.Inspect(converted.OutputPath));
                }, CancellationToken.None);
                done.Add((s, result.converted, result.Item2));
            }
        }
        catch (OperationCanceledException)
        {
            cancelled = true;
        }
        catch (Exception ex) when (ex is SourceConversionException or SourceFileException or IOException or UnauthorizedAccessException)
        {
            Log.Error(ex, "Conversion failed");
            failure = ex.Message;
        }
        finally
        {
            _convertCts = null;
            IsConverting = false;
            IsBusy = false;
            ConversionText = null;
        }

        if (pending is not null)
        {
            if (cancelled || failure is not null)
            {
                ErrorMessage = $"{failure ?? "Conversione annullata."} Il progetto {Path.GetFileName(pending.Path)} non è stato aperto.";
                return;
            }
            var project = done.Aggregate(pending.Project, (p, d) => BurnProjectEditing.ReplaceSource(p, d.Old.Path, d.New.Reference));
            await LoadAsync(() => project, pending.Path);
            if (ErrorMessage is not null) return;
            bool identical = done.All(d => string.Equals(d.New.OutputSha256, d.Old.Sha256, StringComparison.OrdinalIgnoreCase));
            if (!identical) HasUnsavedChanges = true;
            StatusText = (identical
                ? "Conversione ripetuta: i file sono identici a quelli registrati nel progetto."
                : "Conversione ripetuta, ma alcuni file non sono identici a quelli registrati (versione diversa dell'algoritmo): salva il progetto per registrare i nuovi.")
                + pending.Note;
            return;
        }

        if (done.Count > 0 && _project is { } current)
        {
            var sources = new Dictionary<string, SourceInfo>(_sources, StringComparer.OrdinalIgnoreCase);
            foreach (var d in done)
            {
                current = BurnProjectEditing.ReplaceSource(current, d.Old.Path, d.New.Reference);
                sources[d.New.OutputPath] = d.Info;
            }
            _project = current;
            _sources = sources;
            HasUnsavedChanges = true;
            ShowProject(SelectedIndexes());
        }
        long clipped = done.Sum(d => d.New.Provenance.ClippedSamples);
        StatusText = done.Count == 0 ? null
            : $"{(done.Count == 1 ? "1 file convertito" : $"{done.Count} file convertiti")} in 16 bit / 44.100 Hz stereo."
              + (clipped > 0 ? " Alcuni campioni sono stati limitati al fondo scala: vedi gli avvisi." : string.Empty);
        if (cancelled)
            ErrorMessage = $"Conversione annullata: {items.Count - done.Count} file non convertiti, nessun file parziale è rimasto.";
        else if (failure is not null)
            ErrorMessage = $"{failure} {items.Count - done.Count} file non convertiti.";
    }

    private void ClearConversionOffer()
    {
        IsConfirmingConversion = false;
        ConversionLines.Clear();
        _pendingOpen = null;
        OnPropertyChanged(nameof(IsReconversion));
    }

    /// <summary>Closes the conversion summary, or stops the running conversion (the partial file is removed).</summary>
    [RelayCommand]
    public void CancelConversion()
    {
        if (IsConverting)
        {
            _convertCts?.Cancel();
            return;
        }
        if (!IsConfirmingConversion) return;
        IsConfirmingConversion = false;
        ConversionLines.Clear();
        if (_pendingOpen is { } pending)
        {
            ErrorMessage = $"Il progetto {Path.GetFileName(pending.Path)} non è stato aperto: i file convertiti mancano o sono cambiati.";
            _pendingOpen = null;
            OnPropertyChanged(nameof(IsReconversion));
        }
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

        if (_pendingOpen is null && IsConfirmingConversion) CancelConversion(); // the summary no longer describes the project
        OnPropertyChanged(nameof(CanConvert));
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
        TestWrite = report?.CanTestWrite ?? true;
        OnPropertyChanged(nameof(TestWriteEditable));
        OnPropertyChanged(nameof(CanEraseDisc));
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
        if (TestWrite && !_report.CanTestWrite) return "Il drive non dichiara la prova di scrittura (Test_Write).";
        if (_report.Media != MediaState.Blank)
            return _report.Erasable == true && _report.Media is MediaState.Appendable or MediaState.Complete
                ? "Il CD-RW nel drive non è vuoto: cancellalo prima di masterizzare."
                : "Il disco nel drive non è un CD-R vuoto.";
        if (SelectedWriteSpeed is null) return "Scegli la velocità di scrittura.";
        if (Checks.IsPending) return "Completa o salta prima i controlli della masterizzazione precedente.";
        return null;
    }

    private bool CanPrepareBurn() => !IsBusy && !IsBurning && !IsConfirming && !Checks.IsRunning && BurnBlockedReason() is null;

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
        if (_project is { } project && BurnJobFormat.ConvertedTracks(project) is { Count: > 0 } converted)
            ConfirmationLines.Add($"Tracce convertite in 16 bit / 44.100 Hz: {string.Join(", ", converted)}");
        ConfirmationLines.Add(TestWrite
            ? "Modalità: SAO (Disc-At-Once), prova di scrittura (Test_Write): il laser non scrive, il disco resta vuoto."
            : "Modalità: SAO (Disc-At-Once), SCRITTURA REALE: il CD-R non potrà essere riscritto e, se la scrittura si interrompe, diventa inutilizzabile.");
        ConfirmationLines.Add($"Immagine temporanea: {ImageFolder}");
        if (!TestWrite)
            ConfirmationLines.Add("Dopo la scrittura: verifica bit-perfect e scansione di qualità proposte (attive per impostazione predefinita).");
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
        Checks.Reset();
        _realWriteStarted = false;
        IsBurning = true;
        ErrorMessage = null;
        BurnResult = null;
        BurnPercent = 0;
        BurnDetails = null;
        _bufferSamples.Clear();
        _speedSamples.Clear();
        BurnChartSeries = null;
        bool testWrite = TestWrite;
        var options = new BurnOptions(speed.KBps, testWrite, AllowRealWrite: true);
        var report = _report;
        DiscImage? image = null;
        try
        {
            BurnStepText = "Preparazione dell'immagine del disco…";
            var imageProgress = new Progress<double>(p => BurnPercent = p * 100);
            image = await Task.Run(() => new DiscImageBuilder(_probe)
                .Build(project, layout, ImageFolder, imageProgress, cts.Token));

            byte[] cue = CueSheetBuilder.Build(layout);
            var progress = new Progress<BurnProgress>(OnBurnProgress);
            BurnPercent = 0;
            BurnStepText = StepText(BurnStep.Start);
            var startedAt = DateTimeOffset.Now;
            var burnImage = image;
            var result = await Task.Factory.StartNew(() =>
            {
                using var transport = _transports.Open(info.Letter);
                using var pipeline = new BurnPipeline(burnImage, transport.MaxTransferBytes);
                return new BurnSession(transport).Run(cue, layout, pipeline, options, progress, cts.Token);
            }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);

            Log.Information("Burn_Job on {Drive} (Test_Write {TestWrite}): {Status} at {Step}, {Message}",
                info.Letter, testWrite, result.Status, result.Step, result.Message);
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

            long? jobId = await SaveJobAsync(info, project, layout, report, speed, testWrite, startedAt, result);
            if (!testWrite && result.WriteStarted)
            {
                // The medium is no longer blank: its capabilities must be read again before another Burn_Job.
                CapabilityLines.Clear();
                OnPropertyChanged(nameof(HasCapabilities));
                SetReport(null, null);
            }
            if (!testWrite && BurnSucceeded)
            {
                // The image stays until the verification against it has ended (v2 Requirement 12.1).
                var disc = new BurnedDisc(layout, image.Path, image.FirstLba,
                    $"Masterizzazione: {project.Name ?? ProjectPath ?? "progetto senza nome"}",
                    $"{info.Vendor} {info.Model}".Trim(), BurnJobFormat.SpeedX(speed.KBps), startedAt);
                Checks.Offer(disc, image, jobId, info.Letter,
                    _drives.Drives.Select(d => d.Item.Info).OfType<DriveInfoEx>());
                image = null;
            }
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
            image?.Dispose();
            _burnCts = null;
            _realWriteStarted = false;
            IsBurning = false;
            PrepareBurnCommand.NotifyCanExecuteChanged();
        }
    }

    /// <summary>
    /// Archives the Burn_Job (v2 Requirement 12.2). A real write that failed after the first WRITE is saved with outcome
    /// Scartare; a test or a write that never started has no outcome. A failure to save is reported, never fatal.
    /// </summary>
    private async Task<long?> SaveJobAsync(DriveInfoEx info, BurnProject project, TrackLayout layout, DriveWriteReport? report,
                                           WriteSpeedOption speed, bool testWrite, DateTimeOffset startedAt, BurnSessionResult result)
    {
        if (_checks is null) return null;
        var status = result.Status switch
        {
            BurnStatus.Completed => BurnJobStatus.Completed,
            BurnStatus.Cancelled => BurnJobStatus.Cancelled,
            _ => BurnJobStatus.Failed,
        };
        BurnOutcome? outcome = !testWrite && result.Status != BurnStatus.Completed && result.WriteStarted ? BurnOutcome.Discard : null;
        var job = new BurnJobRecord(0, BurnProjectSerializer.Hash(project), project.Name, 0,
            report?.MediaId?.ToString(), report is null ? null : Manufacturer(report), speed.KBps, testWrite,
            startedAt, DateTimeOffset.Now, status, status == BurnJobStatus.Completed ? null : result.Message, null, null, outcome);
        try
        {
            return await Task.Run(() => _checks.SaveJob(info, job, layout));
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Saving the Burn_Job failed");
            BurnResult += $" Salvataggio nello storico non riuscito: {ex.Message}";
            return null;
        }
    }

    private bool CanCancelBurn() => IsBurning;

    /// <summary>Stops the Burn_Job; after the first real WRITE the view asks for confirmation first (v2 Requirement 9.7).</summary>
    [RelayCommand(CanExecute = nameof(CanCancelBurn))]
    public void CancelBurn() => _burnCts?.Cancel();

    private void OnBurnProgress(BurnProgress p)
    {
        if (!TestWrite && p.Step == BurnStep.Writing && p.SectorsWritten > 0 && !_realWriteStarted)
        {
            _realWriteStarted = true;
            OnPropertyChanged(nameof(CancelSpoilsMedium));
        }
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

    private string StepText(BurnStep step) => StepText(step, TestWrite);

    public static string StepText(BurnStep step, bool testWrite) => step switch
    {
        BurnStep.Start or BurnStep.ExclusiveAccess => "Accesso esclusivo al drive…",
        BurnStep.Medium => "Controllo del supporto…",
        BurnStep.Capabilities => "Controllo delle capacità del drive…",
        BurnStep.Speed => "Impostazione della velocità…",
        BurnStep.WriteParameters => testWrite ? "Parametri di scrittura (SAO, Test_Write)…" : "Parametri di scrittura (SAO)…",
        BurnStep.CueSheet => "Invio del cue sheet…",
        BurnStep.Writing => testWrite ? "Scrittura di prova in corso…" : "Scrittura in corso: non spegnere il computer e non aprire il cassetto…",
        BurnStep.Closing => "Chiusura della sessione…",
        BurnStep.CheckAfterTest => "Controllo del disco dopo la prova…",
        _ => "Completata",
    };
}
