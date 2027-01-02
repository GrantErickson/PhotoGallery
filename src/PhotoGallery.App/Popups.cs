using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.System;

namespace PhotoGallery.App;

/// <summary>
/// Esc closes a popup, wherever the keyboard is in it. Left to themselves a dialog or flyout closes on Esc only when
/// what has the keyboard lets the key through, and a box that offers suggestions doesn't.
/// </summary>
public static class Popups
{
    /// <summary>Esc closes the dialog as Cancel does (first only the list of suggestions, if one is open).</summary>
    public static void CloseOnEscape(this ContentDialog dialog) =>
        dialog.PreviewKeyDown += (_, e) =>
        {
            if (e.Key != VirtualKey.Escape || SuggestionsOpen(dialog.XamlRoot)) return;
            e.Handled = true;
            dialog.Hide();
        };

    /// <summary>Esc closes the flyout (first only the list of suggestions, if one is open).</summary>
    public static void CloseOnEscape(this Flyout flyout)
    {
        if (flyout.Content is not { } content) return;
        content.PreviewKeyDown += (_, e) =>
        {
            if (e.Key != VirtualKey.Escape || SuggestionsOpen(content.XamlRoot)) return;
            e.Handled = true;
            flyout.Hide();
        };
    }

    /// <summary>The keyboard is in a box whose suggestions are showing: Esc is for those.</summary>
    private static bool SuggestionsOpen(XamlRoot? root)
    {
        if (root is null) return false;
        for (var at = FocusManager.GetFocusedElement(root) as DependencyObject; at is not null; at = VisualTreeHelper.GetParent(at))
            if (at is AutoSuggestBox { IsSuggestionListOpen: true }) return true;
        return false;
    }
}
