using Avalonia.Controls;
using Avalonia.Platform.Storage;
using DiscCheck.App.ViewModels;
using DiscCheck.Core.Burning;

namespace DiscCheck.App.Views;

public partial class BurnView : UserControl
{
    private static readonly FilePickerFileType ProjectFileType =
        new("Progetto DiscCheck") { Patterns = [$"*{BurnProjectSerializer.FileExtension}"] };

    public BurnView()
    {
        InitializeComponent();
        NewFromFolder.Click += async (_, _) => await PickFolderAsync();
        NewFromCue.Click += async (_, _) => await PickCueAsync();
        OpenProject.Click += async (_, _) => await OpenAsync();
        SaveProject.Click += async (_, _) => await SaveAsync();
    }

    private async Task PickFolderAsync()
    {
        if (TopLevel.GetTopLevel(this) is not { } top || DataContext is not BurnViewModel vm) return;
        var folders = await top.StorageProvider.OpenFolderPickerAsync(
            new FolderPickerOpenOptions { Title = "Cartella con i file FLAC/WAV", AllowMultiple = false });
        if (folders.Count > 0 && folders[0].TryGetLocalPath() is { } path)
            await vm.ImportFolderAsync(path);
    }

    private async Task PickCueAsync()
    {
        if (TopLevel.GetTopLevel(this) is not { } top || DataContext is not BurnViewModel vm) return;
        var files = await top.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "File CUE",
            AllowMultiple = false,
            FileTypeFilter = [new FilePickerFileType("CUE sheet") { Patterns = ["*.cue"] }],
        });
        if (files.Count > 0 && files[0].TryGetLocalPath() is { } path)
            await vm.ImportCueAsync(path);
    }

    private async Task OpenAsync()
    {
        if (TopLevel.GetTopLevel(this) is not { } top || DataContext is not BurnViewModel vm) return;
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
}
