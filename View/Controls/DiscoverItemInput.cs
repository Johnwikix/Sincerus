#nullable enable
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using WinUIMusicPlayer.ViewModel.Pages;

namespace WinUIMusicPlayer.View.Controls;

/// <summary>封面按钮保留键盘和自动化入口，行内文字与空白区按条目类型转发手势。</summary>
public static class DiscoverItemInput
{
    public static readonly DependencyProperty IsSurfaceProperty = DependencyProperty.RegisterAttached(
        "IsSurface", typeof(bool), typeof(DiscoverItemInput), new PropertyMetadata(false, SurfaceChanged));

    public static bool GetIsSurface(DependencyObject target) => (bool)target.GetValue(IsSurfaceProperty);
    public static void SetIsSurface(DependencyObject target, bool value) => target.SetValue(IsSurfaceProperty, value);

    public static Style CoverStyle(bool playable) =>
        (Style)Application.Current.Resources[playable ? "PlayHoverButtonStyle" : "SubtleButtonStyle"];

    private static void SurfaceChanged(DependencyObject target, DependencyPropertyChangedEventArgs args)
    {
        if (target is not Panel panel) return;
        if ((bool)args.NewValue)
        {
            panel.Tapped += OnTapped;
            panel.DoubleTapped += OnDoubleTapped;
        }
        else
        {
            panel.Tapped -= OnTapped;
            panel.DoubleTapped -= OnDoubleTapped;
        }
    }

    private static void OnTapped(object sender, TappedRoutedEventArgs args) =>
        args.Handled = Invoke((Panel)sender, args.OriginalSource, false);

    private static void OnDoubleTapped(object sender, DoubleTappedRoutedEventArgs args) =>
        args.Handled = Invoke((Panel)sender, args.OriginalSource, true);

    private static bool Invoke(Panel surface, object source, bool doubleTap)
    {
        // The cover is the first child. Ignore events from it or any secondary button.
        if (surface.Children.Count == 0 || surface.Children[0] is not Button
            { IsEnabled: true, Command: { } command, CommandParameter: { } item } cover) return false;
        bool playable = item is DiscoverItemViewModel row ? row.IsPlayable : item is DiscoverPinnedRadioViewModel;
        if (playable != doubleTap) return false;
        for (var node = source as DependencyObject; node != surface; node = VisualTreeHelper.GetParent(node))
            if (node is null or Button) return false;
        if (!command.CanExecute(item)) return false;
        cover.Focus(FocusState.Pointer);
        command.Execute(item);
        return true;
    }
}
