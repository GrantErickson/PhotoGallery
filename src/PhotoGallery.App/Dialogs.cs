using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace PhotoGallery.App;

public static class Dialogs
{
    /// <summary>Asks for a line of text; returns null if cancelled.</summary>
    public static async Task<string?> PromptAsync(XamlRoot root, string title, string placeholder, string initial, string primary = "OK")
    {
        var box = new TextBox { PlaceholderText = placeholder, Text = initial, MinWidth = 300 };
        var dialog = new ContentDialog
        {
            XamlRoot = root,
            Title = title,
            Content = box,
            PrimaryButtonText = primary,
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary,
        };
        dialog.CloseOnEscape();
        box.Loaded += (_, _) => box.SelectAll();
        return await dialog.ShowAsync() == ContentDialogResult.Primary ? box.Text.Trim() : null;
    }

    public static async Task<bool> ConfirmAsync(XamlRoot root, string title, string message, string primary)
    {
        var dialog = new ContentDialog
        {
            XamlRoot = root,
            Title = title,
            Content = message,
            PrimaryButtonText = primary,
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Close,
        };
        dialog.CloseOnEscape();
        return await dialog.ShowAsync() == ContentDialogResult.Primary;
    }

    /// <summary>Says something that needs no answer.</summary>
    public static async Task InfoAsync(XamlRoot root, string title, string message)
    {
        var dialog = new ContentDialog
        {
            XamlRoot = root,
            Title = title,
            Content = new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap },
            CloseButtonText = "OK",
            DefaultButton = ContentDialogButton.Close,
        };
        dialog.CloseOnEscape();
        await dialog.ShowAsync();
    }
}
