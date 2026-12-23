using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using WinUIMusicPlayer.Converters;
using WinUIMusicPlayer.Helper;
using WinUIMusicPlayer.View.SubView;
using WinUIMusicPlayer.ViewModel;

internal sealed partial class RegressionApp
{
    private async Task VerifyDialogsAsync(Window window, FrameworkElement host)
    {
        Resources["EnumToStringConverter"] = new EnumToStringConverter();
        Resources["ThicknessToDoubleConverter"] = new ThicknessToDoubleConverter();
        Resources["ContentDialogMaxWidth"] = 1200d;
        Resources["ContentDialogMaxHeight"] = 900d;
        await Settle(host);
        var root = host.XamlRoot;
        var settings = new SettingsDialog(new AppViewModel()) { XamlRoot = root, RequestedTheme = ElementTheme.Dark };
        var header = (Button)settings.FindName("CloseButton");
        header.CornerRadius = new CornerRadius(7);

        foreach (int width in new[] { 960, 500 })
        {
            SelectorStress.Resize(window, host, width, width == 500 ? 540 : 830);
            await Settle(host);
            await WithDialogAsync(settings, async (template, surface) =>
            {
                var tabs = (SelectorBar)settings.FindName("SectionSelector");
                var presenter = (CommunityToolkit.WinUI.Controls.SwitchPresenter)settings.FindName("SettingsPresenter");
                foreach (var tab in tabs.Items)
                {
                    tabs.SelectedItem = tab;
                    await Settle(settings);
                    var scroll = (ScrollViewer)presenter.Content;
                    var panel = (Panel)scroll.Content;
                    var first = (FrameworkElement)panel.Children[0];
                    var last = (FrameworkElement)panel.Children[^1];
                    double left = surface.TransformToVisual(host).TransformPoint(default).X;
                    double right = root.Size.Width - left - surface.ActualWidth;
                    Check(left >= 11 && Math.Abs(left - right) <= 1 && scroll.ScrollableWidth == 0 &&
                        (width == 500 ? Math.Abs(left - 12) <= 1 && scroll.ScrollableHeight > 0 : Math.Abs(first.ActualWidth - 250) <= 1),
                        $"{tab.Tag} at {root.Size.Width:F1} DIP, edges {left:F1}/{right:F1}, first card {first.ActualWidth:F1}");
                    if (scroll.ScrollableHeight > 0)
                    {
                        scroll.ChangeView(null, scroll.ScrollableHeight, null, true);
                        await Settle(scroll);
                        double bottom = last.TransformToVisual(scroll).TransformPoint(default).Y + last.ActualHeight;
                        Check(bottom > 0 && bottom <= scroll.ActualHeight + 1, $"{tab.Tag} scrolls to the final row");
                    }
                }
                Check(header.CornerRadius.TopLeft == 7 && ((Grid)template.FindName("CommandSpace")).Visibility == Visibility.Collapsed,
                    "Settings retains the header CloseButton without a footer");
            });
            settings.RequestedTheme = ElementTheme.Light;
        }

        // Names in content must not shadow the template parts, including on reuse.
        var inner = new Button { Name = "CloseButton", CornerRadius = new CornerRadius(9) };
        var dialog = new ContentDialog
        {
            XamlRoot = root,
            Content = new Grid { Name = "CommandSpace", Children = { inner } },
            PrimaryButtonText = "Yes", SecondaryButtonText = "No", CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary
        };
        var opening = dialog.ShowWithLayoutAsync();
        dialog.Hide();
        await opening.AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        await WithDialogAsync(dialog, async (template, surface) =>
        {
            void CancelClose(ContentDialog sender, ContentDialogClosingEventArgs args) => args.Cancel = true;
            dialog.Closing += CancelClose;
            dialog.Hide();
            await Settle(dialog);
            dialog.Closing -= CancelClose;
            Check(dialog.IsLoaded && surface.ActualWidth > 0, "Canceled close keeps the current dialog open");
            Check(surface.Margin.Left == 0 && surface.Margin.Right == 0 && inner.CornerRadius.TopLeft == 9,
                "Early dismissal and re-open preserve regular dialog insets and content button radius");
            foreach (string name in new[] { "PrimaryButton", "SecondaryButton", "CloseButton" })
            {
                var button = (Button)template.FindName(name);
                Check(button.ActualHeight > 0 && button.ReadLocalValue(Control.CornerRadiusProperty) is CornerRadius { TopLeft: 4 }, $"{name} has 4 DIP corners");
            }
        });
    }

    private async Task WithDialogAsync(ContentDialog dialog, Func<FrameworkElement, Border, Task> verify)
    {
        var opened = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnOpened(ContentDialog sender, ContentDialogOpenedEventArgs args) => opened.TrySetResult();
        dialog.Opened += OnOpened;
        var showing = dialog.ShowWithLayoutAsync();
        try
        {
            await opened.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await Settle(dialog);
            var template = (FrameworkElement)VisualTreeHelper.GetChild(dialog, 0);
            var surface = (Border)template.FindName("BackgroundElement");
            Check(surface.Margin.Top == 12 && surface.Margin.Bottom == 12 &&
                surface.CornerRadius.TopLeft == 10 && ((Grid)surface.Child).CornerRadius.TopLeft == 10,
                $"{dialog.GetType().Name} retains vertical margins and both corner radii");
            await verify(template, surface);
        }
        finally
        {
            dialog.Opened -= OnOpened;
            dialog.Hide();
            await showing.AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        }
    }
}
