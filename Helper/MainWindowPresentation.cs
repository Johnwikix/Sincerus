using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using WinUIMusicPlayer.State;
using WinUIMusicPlayer.View.Controls;

namespace WinUIMusicPlayer.Helper;

internal static class MainWindowPresentation
{
    internal static OverlappedPresenterState? Update(
        AppWindow window, AppWindowChangedEventArgs args, UIElement? content, DesktopLyricsState lyrics)
    {
        bool presentationChanged = args.DidVisibilityChange || args.DidPresenterChange;
        if (!presentationChanged && !args.DidPositionChange && !args.DidSizeChange) return null;

        // 快速 Restore(false) 有时只报告尺寸变化。借用同一份最小化状态，避免普通拖动触发列表刷新。
        var state = (window.Presenter as OverlappedPresenter)?.State;
        bool minimized = state == OverlappedPresenterState.Minimized;
        bool changed = lyrics.IsMainWindowMinimized != minimized;
        if (changed)
            lyrics.IsMainWindowMinimized = minimized;
        if (changed || presentationChanged)
            TrackListAdaptiveColumns.OnWindowPresentationChanged(content?.XamlRoot, window.IsVisible && !minimized);
        return state;
    }
}
