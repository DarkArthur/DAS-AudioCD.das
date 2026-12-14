using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;

namespace DiscCheck.App.Views;

/// <summary>A modal question with a confirm and a cancel button; cancel is the default answer.</summary>
public static class ConfirmDialog
{
    public static async Task<bool> ShowAsync(Window owner, string title, string message, string confirm, string cancel = "Annulla")
    {
        bool confirmed = false;
        var yes = new Button { Content = confirm, Classes = { "secondary" } };
        var no = new Button { Content = cancel, IsDefault = true, IsCancel = true, Classes = { "primary" } };
        var dialog = new Window
        {
            Title = title,
            Width = 480,
            SizeToContent = SizeToContent.Height,
            CanResize = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Content = new StackPanel
            {
                Margin = new Thickness(16),
                Spacing = 12,
                Children =
                {
                    new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap },
                    new StackPanel
                    {
                        Orientation = Orientation.Horizontal,
                        HorizontalAlignment = HorizontalAlignment.Right,
                        Spacing = 8,
                        Children = { yes, no },
                    },
                },
            },
        };
        yes.Click += (_, _) =>
        {
            confirmed = true;
            dialog.Close();
        };
        no.Click += (_, _) => dialog.Close();
        await dialog.ShowDialog(owner);
        return confirmed;
    }

    /// <summary>The question of v2 Requirement 20.7 before an unsaved Burn_Project is replaced or the window closed.</summary>
    public static Task<bool> DiscardUnsavedProjectAsync(Window owner, string action) =>
        ShowAsync(owner, "Progetto non salvato",
            $"Il progetto di masterizzazione ha modifiche non salvate. {action} senza salvarle?",
            "Prosegui senza salvare");
}
