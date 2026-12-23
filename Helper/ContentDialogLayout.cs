using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;

namespace WinUIMusicPlayer.Helper;

internal static class ContentDialogLayout
{
    private static readonly Thickness VerticalMargin = new(0, 12, 0, 12);
    private static readonly CornerRadius DialogCornerRadius = new(10);
    private static readonly CornerRadius ButtonCornerRadius = new(4);

    internal static IAsyncOperation<ContentDialogResult> ShowWithLayoutAsync(this ContentDialog dialog)
    {
        // Opened may fire before the first Loaded, or alone for an in-tree dialog.
        // Keep both hooks until the template is available, then apply once per show.
        Detach(dialog);
        dialog.Loaded += OnLoaded;
        dialog.Opened += OnOpened;
        dialog.Closed += OnClosed;
        try
        {
            return dialog.ShowAsync();
        }
        catch
        {
            Detach(dialog);
            throw;
        }
    }

    private static void OnLoaded(object sender, RoutedEventArgs args) => ApplyLayout((ContentDialog)sender);

    private static void OnOpened(ContentDialog sender, ContentDialogOpenedEventArgs args) => ApplyLayout(sender);

    private static void OnClosed(ContentDialog sender, ContentDialogClosedEventArgs args) => Detach(sender);

    private static void Detach(ContentDialog dialog)
    {
        dialog.Loaded -= OnLoaded;
        dialog.Opened -= OnOpened;
        dialog.Closed -= OnClosed;
    }

    private static void ApplyLayout(ContentDialog dialog)
    {
        // Resolve only the template namescope, even when LayoutRoot moves to a popup.
        // Content can have a large visual tree and its own CloseButton or CommandSpace.
        if (VisualTreeHelper.GetChildrenCount(dialog) == 0 ||
            VisualTreeHelper.GetChild(dialog, 0) is not FrameworkElement template ||
            template.FindName("BackgroundElement") is not Border surface) return;

        Detach(dialog);
        surface.Margin = dialog.Resources.TryGetValue("ContentDialogSurfaceMargin", out var value)
            && value is Thickness margin ? margin : VerticalMargin;
        surface.CornerRadius = DialogCornerRadius;
        if (template.FindName("DialogSpace") is Grid dialogSpace)
            dialogSpace.CornerRadius = DialogCornerRadius;

        if (string.IsNullOrEmpty(dialog.PrimaryButtonText) &&
            string.IsNullOrEmpty(dialog.SecondaryButtonText) &&
            string.IsNullOrEmpty(dialog.CloseButtonText)) return;

        ApplyButtonRadius(template, "PrimaryButton");
        ApplyButtonRadius(template, "SecondaryButton");
        ApplyButtonRadius(template, "CloseButton");
    }

    private static void ApplyButtonRadius(FrameworkElement template, string name)
    {
        if (template.FindName(name) is Button button)
            button.CornerRadius = ButtonCornerRadius;
    }
}
