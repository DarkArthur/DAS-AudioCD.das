using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using DiscCheck.App.ViewModels;

namespace DiscCheck.App.Views;

public partial class MainWindow : Window
{
    /// <summary>Parameterless constructor for the XAML loader and previewer.</summary>
    public MainWindow()
    {
        InitializeComponent();
    }

    public MainWindow(MainWindowViewModel viewModel) : this()
    {
        DataContext = viewModel;
        Opened += async (_, _) =>
        {
            _ = viewModel.CheckUpdatesAsync();
            await viewModel.CheckReminderAsync();
        };
        Closing += (_, e) =>
        {
            // A Burn_Job must not be interrupted by closing the window (v2 Requirement 9.2): the user cancels it first.
            if (viewModel.Burn is { IsBurning: true } or { IsChecking: true } or { IsConverting: true })
            {
                e.Cancel = true;
                _ = ShowBurnInProgressAsync();
                return;
            }

            // An unsaved Burn_Project is not lost without a confirmation (v2 Requirement 20.7).
            if (viewModel.Burn is { HasUnsavedChanges: true } && !_discardConfirmed)
            {
                e.Cancel = true;
                _ = ConfirmCloseAsync();
                return;
            }

            // Checks offered and not run: the Disc_Image kept for them is deleted.
            viewModel.Burn?.Checks.Reset();
        };
    }

    private bool _discardConfirmed;

    private async Task ConfirmCloseAsync()
    {
        if (!await ConfirmDialog.DiscardUnsavedProjectAsync(this, "Chiudere DiscCheck")) return;
        _discardConfirmed = true;
        Close();
    }

    private async Task ShowBurnInProgressAsync()
    {
        var ok = new Button { Content = "OK", IsDefault = true, IsCancel = true, HorizontalAlignment = HorizontalAlignment.Right };
        var dialog = new Window
        {
            Title = "Masterizzazione in corso",
            Width = 460,
            SizeToContent = SizeToContent.Height,
            CanResize = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Content = new StackPanel
            {
                Margin = new Thickness(16),
                Spacing = 12,
                Children =
                {
                    new TextBlock
                    {
                        Text = "Una masterizzazione, un controllo del disco appena masterizzato o una conversione di file è in corso. Annullalo dalla vista Masterizza e attendi la fine prima di chiudere DiscCheck.",
                        TextWrapping = Avalonia.Media.TextWrapping.Wrap,
                    },
                    ok,
                },
            },
        };
        ok.Click += (_, _) => dialog.Close();
        await dialog.ShowDialog(this);
    }

    private async void OnAboutClick(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        await new AboutWindow().ShowDialog(this);
    }
}
