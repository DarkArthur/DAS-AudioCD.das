using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Avalonia.VisualTree;
using DiscCheck.App.ViewModels;
using DiscCheck.Burn;
using DiscCheck.Core.Burning;
using DiscCheck.Scsi;

namespace DiscCheck.App.Views;

public partial class BurnView : UserControl
{
    /// <summary>Index of a dragged track, as text; private to DiscCheck.</summary>
    private static readonly DataFormat<string> TrackFormat = DataFormat.CreateStringApplicationFormat("disccheck.track-index");

    private static readonly FilePickerFileType ProjectFileType =
        new("Progetto DiscCheck") { Patterns = [$"*{BurnProjectSerializer.FileExtension}"] };

    private static readonly FilePickerFileType AudioFileType =
        new("File audio FLAC/WAV") { Patterns = ["*.flac", "*.wav"] };

    public BurnView()
    {
        InitializeComponent();
        NewEmpty.Click += async (_, _) =>
        {
            if (DataContext is BurnViewModel vm && await CanReplaceAsync(vm)) vm.NewEmptyProject();
        };
        NewFromFolder.Click += async (_, _) => await PickFolderAsync();
        NewFromCue.Click += async (_, _) => await PickCueAsync();
        OpenProject.Click += async (_, _) => await OpenAsync();
        SaveProject.Click += async (_, _) => await SaveAsync();
        AddFiles.Click += async (_, _) => await PickFilesAsync();
        EraseQuick.Click += async (_, _) => await EraseAsync(BlankType.Minimal);
        EraseFull.Click += async (_, _) => await EraseAsync(BlankType.Full);
        CancelBurn.Click += async (_, _) => await CancelBurnAsync();
        ChooseConversionFolder.Click += async (_, _) => await PickConversionFolderAsync();
        DefaultConversionFolder.Click += (_, _) =>
        {
            if (DataContext is BurnViewModel vm) vm.ConversionFolder = null;
        };

        // Files dropped anywhere on the view; tracks dragged by their number inside the list (v2 Requirement 20.1, 20.3).
        DragDrop.SetAllowDrop(this, true);
        AddHandler(DragDrop.DragOverEvent, OnDragOver);
        AddHandler(DragDrop.DropEvent, OnDrop);
        TrackList.AddHandler(PointerPressedEvent, OnTrackPointerPressed, RoutingStrategies.Tunnel);
    }

    /// <summary>Erases the CD-RW after a confirmation (v2 Requirement 9.8).</summary>
    private async Task EraseAsync(BlankType type)
    {
        if (DataContext is not BurnViewModel vm || TopLevel.GetTopLevel(this) is not Window owner) return;
        string how = type == BlankType.Minimal
            ? "La cancellazione rapida richiede circa un minuto"
            : "La cancellazione completa riscrive tutto il disco e può richiedere decine di minuti";
        if (!await ConfirmDialog.ShowAsync(owner, "Cancellare il CD-RW",
                $"Tutto il contenuto del CD-RW nel drive andrà perso. {how} e non può essere interrotta.", "Cancella il disco"))
            return;
        await vm.EraseDiscAsync(type);
    }

    /// <summary>Cancels the Burn_Job; once the laser writes for real the user confirms first (v2 Requirement 9.7).</summary>
    private async Task CancelBurnAsync()
    {
        if (DataContext is not BurnViewModel vm) return;
        if (vm.CancelSpoilsMedium && TopLevel.GetTopLevel(this) is Window owner
            && !await ConfirmDialog.ShowAsync(owner, "Interrompere la masterizzazione",
                   "La scrittura è già iniziata: se la interrompi, il CD-R diventa inutilizzabile (un CD-RW andrà cancellato). Interrompere comunque?",
                   "Interrompi", "Continua la scrittura"))
            return;
        if (vm.CancelBurnCommand.CanExecute(null)) vm.CancelBurnCommand.Execute(null);
    }

    /// <summary>Asks before an unsaved project is replaced (v2 Requirement 20.7).</summary>
    private async Task<bool> CanReplaceAsync(BurnViewModel vm) =>
        !vm.HasUnsavedChanges
        || TopLevel.GetTopLevel(this) is not Window owner
        || await ConfirmDialog.DiscardUnsavedProjectAsync(owner, "Sostituirlo");

    private async Task PickFolderAsync()
    {
        if (TopLevel.GetTopLevel(this) is not { } top || DataContext is not BurnViewModel vm || !await CanReplaceAsync(vm)) return;
        var folders = await top.StorageProvider.OpenFolderPickerAsync(
            new FolderPickerOpenOptions { Title = "Cartella con i file FLAC/WAV", AllowMultiple = false });
        if (folders.Count > 0 && folders[0].TryGetLocalPath() is { } path)
            await vm.ImportFolderAsync(path);
    }

    /// <summary>Destination of the converted files (v2 Requirement 21.3).</summary>
    private async Task PickConversionFolderAsync()
    {
        if (TopLevel.GetTopLevel(this) is not { } top || DataContext is not BurnViewModel vm) return;
        var folders = await top.StorageProvider.OpenFolderPickerAsync(
            new FolderPickerOpenOptions { Title = "Cartella per i file convertiti", AllowMultiple = false });
        if (folders.Count > 0 && folders[0].TryGetLocalPath() is { } path)
            vm.ConversionFolder = path;
    }

    private async Task PickCueAsync()
    {
        if (TopLevel.GetTopLevel(this) is not { } top || DataContext is not BurnViewModel vm || !await CanReplaceAsync(vm)) return;
        var files = await top.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "File CUE",
            AllowMultiple = false,
            FileTypeFilter = [new FilePickerFileType("CUE sheet") { Patterns = ["*.cue"] }],
        });
        if (files.Count > 0 && files[0].TryGetLocalPath() is { } path)
            await vm.ImportCueAsync(path);
    }

    private async Task PickFilesAsync()
    {
        if (TopLevel.GetTopLevel(this) is not { } top || DataContext is not BurnViewModel vm) return;
        var files = await top.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Aggiungi file FLAC/WAV",
            AllowMultiple = true,
            FileTypeFilter = [AudioFileType],
        });
        var paths = files.Select(f => f.TryGetLocalPath()).OfType<string>().ToList();
        await vm.AddFilesAsync(paths);
    }

    private async Task OpenAsync()
    {
        if (TopLevel.GetTopLevel(this) is not { } top || DataContext is not BurnViewModel vm || !await CanReplaceAsync(vm)) return;
        var files = await top.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Apri progetto",
            AllowMultiple = false,
            FileTypeFilter = [ProjectFileType],
        });
        if (files.Count > 0 && files[0].TryGetLocalPath() is { } path)
            await vm.OpenProjectAsync(path);
    }

    private async Task SaveAsync()
    {
        if (TopLevel.GetTopLevel(this) is not { } top || DataContext is not BurnViewModel vm) return;
        var file = await top.StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = "Salva progetto",
            SuggestedFileName = (string.IsNullOrWhiteSpace(vm.ProjectName) ? "progetto" : vm.ProjectName) + BurnProjectSerializer.FileExtension,
            FileTypeChoices = [ProjectFileType],
        });
        if (file?.TryGetLocalPath() is { } path)
            await vm.SaveProjectAsync(path);
    }

    // ---- drag and drop ---------------------------------------------------------------------------------------

    private async void OnTrackPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (DataContext is not BurnViewModel { CanEdit: true }
            || e.Source is not StyledElement { DataContext: BurnTrackViewModel track } handle
            || !handle.Classes.Contains("TrackHandle")
            || !e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
            return;

        var data = new DataTransfer();
        data.Add(DataTransferItem.Create(TrackFormat, track.Index.ToString(System.Globalization.CultureInfo.InvariantCulture)));
        await DragDrop.DoDragDropAsync(e, data, DragDropEffects.Move);
    }

    private void OnDragOver(object? sender, DragEventArgs e)
    {
        bool canEdit = DataContext is BurnViewModel { IsIdle: true };
        e.DragEffects = !canEdit ? DragDropEffects.None
            : e.DataTransfer.Contains(TrackFormat) ? (TargetTrack(e) is not null ? DragDropEffects.Move : DragDropEffects.None)
            : e.DataTransfer.Contains(DataFormat.File) ? DragDropEffects.Copy
            : DragDropEffects.None;
        e.Handled = true;
    }

    private async void OnDrop(object? sender, DragEventArgs e)
    {
        if (DataContext is not BurnViewModel vm) return;
        e.Handled = true;
        if (e.DataTransfer.TryGetValue(TrackFormat) is { } dragged)
        {
            if (int.TryParse(dragged, System.Globalization.CultureInfo.InvariantCulture, out int from) && TargetTrack(e) is { } target)
                vm.MoveTrack(from, target.Index);
            return;
        }

        var paths = e.DataTransfer.TryGetFiles()?.Select(f => f.TryGetLocalPath()).OfType<string>().ToList() ?? [];
        var files = paths.Where(File.Exists).ToList();
        // From a dropped folder only the audio files are taken (covers, logs and CUE files are not tracks).
        foreach (var folder in paths.Where(Directory.Exists))
        {
            files.AddRange(Directory.EnumerateFiles(folder).Where(f =>
                SourceProbe.AudioExtensions.Contains(Path.GetExtension(f), StringComparer.OrdinalIgnoreCase)));
        }
        await vm.AddFilesAsync(files);
    }

    private static BurnTrackViewModel? TargetTrack(DragEventArgs e) =>
        (e.Source as Visual)?.FindAncestorOfType<ListBoxItem>(includeSelf: true)?.DataContext as BurnTrackViewModel;
}
