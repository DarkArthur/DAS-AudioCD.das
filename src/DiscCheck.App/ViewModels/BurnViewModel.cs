using System.Collections.ObjectModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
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
    public string Length { get; } = length;
    public string Files { get; } = files;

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

/// <summary>A validation outcome shown in the view.</summary>
public sealed record BurnIssueRow(string Severity, string Where, string Rule, string Message, bool IsError);

/// <summary>
/// Masterizza view (v2 B1): drive write capabilities, project creation from a folder or CUE sheet, editing, saving and
/// Red Book validation. Burning itself is not available yet. Orchestration only: the logic is in Core and Burn.
/// </summary>
public sealed partial class BurnViewModel : ObservableObject
{
    public const string BurnUnavailableText = "La masterizzazione sarà disponibile in una prossima versione (milestone B2-B3).";

    private readonly DriveViewModel _drives;
    private readonly IScsiTransportFactory _transports;
    private readonly ProjectImporter _importer;
    private readonly SourceProbe _probe;
    private readonly AtipTable? _atip;
    private readonly DriveOperationGate? _gate;
    private readonly bool _enabled;

    private BurnProject? _project;
    private IReadOnlyDictionary<string, SourceInfo> _sources = new Dictionary<string, SourceInfo>();
    private int? _maxLeadOutLba;
    private bool _loading;

    public BurnViewModel(DriveViewModel drives, IScsiTransportFactory transports, SourceProbe probe, StartupInfo startup,
                         AtipTable? atip = null, DriveOperationGate? gate = null)
    {
        _drives = drives;
        _transports = transports;
        _probe = probe;
        _importer = new ProjectImporter(probe);
        _atip = atip;
        _gate = gate;
        _enabled = startup.ScansEnabled;
        drives.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(DriveViewModel.SelectedDrive))
            {
                CapabilityLines.Clear();
                _maxLeadOutLba = null;
                ReadCapabilitiesCommand.NotifyCanExecuteChanged();
                Revalidate();
            }
        };
    }

    public ObservableCollection<string> CapabilityLines { get; } = [];
    public ObservableCollection<BurnTrackViewModel> Tracks { get; } = [];
    public ObservableCollection<BurnIssueRow> Issues { get; } = [];

    [ObservableProperty] [NotifyCanExecuteChangedFor(nameof(ReadCapabilitiesCommand))] private bool _isBusy;
    [ObservableProperty] private string? _projectPath;
    [ObservableProperty] private string _projectName = string.Empty;
    [ObservableProperty] private string _mcn = string.Empty;
    [ObservableProperty] private string? _summary;
    [ObservableProperty] private string? _validationSummary;
    [ObservableProperty] private string? _errorMessage;
    [ObservableProperty] private string? _statusText;

    public bool HasProject => _project is not null;
    public bool HasErrorMessage => !string.IsNullOrEmpty(ErrorMessage);
    public bool HasCapabilities => CapabilityLines.Count > 0;
    public bool HasIssues => Issues.Count > 0;
    public bool IsIdle => !IsBusy;
    public string BurnUnavailable => BurnUnavailableText;

    /// <summary>The project as edited in the view.</summary>
    public BurnProject? Project => _project;

    partial void OnErrorMessageChanged(string? value) => OnPropertyChanged(nameof(HasErrorMessage));
    partial void OnIsBusyChanged(bool value) => OnPropertyChanged(nameof(IsIdle));

    partial void OnProjectNameChanged(string value)
    {
        if (_loading || _project is null) return;
        _project = _project with { Name = string.IsNullOrWhiteSpace(value) ? null : value.Trim() };
    }

    partial void OnMcnChanged(string value)
    {
        if (_loading || _project is null) return;
        _project = _project with
        {
            Mcn = string.IsNullOrWhiteSpace(value) ? null : MediaCatalogNumber.TryNormalize(value, out var n) ? n : value.Trim(),
        };
        Revalidate();
    }

    // ---- drive capabilities (v2 Requirement 3) -------------------------------------------------------------

    private bool CanReadCapabilities() => _enabled && !IsBusy && _drives.SelectedDrive is { IsIdentified: true };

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
        Revalidate();
    }

    private void ShowProject()
    {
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
                        string.Join(" + ", t.Segments.Select(s => Path.GetFileName(s.Source.Path)).Distinct())));
                }
            }
        }
        finally
        {
            _loading = false;
        }
        OnPropertyChanged(nameof(HasProject));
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
            Summary = ValidationSummary = null;
            OnPropertyChanged(nameof(HasIssues));
            return;
        }

        var result = RedBookValidator.Validate(project, _sources, _maxLeadOutLba);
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
}
