using Microsoft.Extensions.Logging;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using System;
using Windows.Graphics;
using WinUIMusicPlayer.Model;

namespace WinUIMusicPlayer.View;

public sealed partial class MainPage
{
    private readonly RectInt32[] _dragRectangle = new RectInt32[1];
    private AppWindow? _titleBarWindow;
    private XamlRoot? _titleBarRoot;
    private long _backVisibilityToken;
    private long _navVisibilityToken;
    private bool _initialNavigationAttempted;

    private void MainPage_Loaded(object sender, RoutedEventArgs e)
    {
        // 窗口交互先于任何页面构造；单个步骤失败时保留其余入口。
        TryInitialize("标题栏拖动区域", AttachTitleBar);
        TryInitialize("窗口最大化状态", ViewModel.AppViewModel.UpdateMaximizeState);
        if (_initialNavigationAttempted) return;
        _initialNavigationAttempted = true;
        TryInitialize("导航菜单", ShowNavigationMenu);
        string entry = StartupEntry.Normalize(ViewModel.AppViewModel.DefaultEntryComboBoxTag);
        if (!TryInitialize(entry, () => NavigateToStartupEntry(entry)) && entry != "Home")
            TryInitialize("Home", () => NavigateToStartupEntry("Home"));
    }

    private static bool TryInitialize(string step, Action initialize)
    {
        try
        {
            initialize();
            return true;
        }
        catch (Exception ex)
        {
            App.GetLogger<MainPage>().LogError(ex, "主窗口初始化步骤失败：{Step}", step);
            return false;
        }
    }

    private void ShowNavigationMenu()
    {
        NavigationViewControl.Visibility = Visibility.Visible;
        NavigationViewControl.IsPaneOpen = false;
    }

    private void AttachTitleBar()
    {
        if (_titleBarWindow is null && App.MainWindow is { } window)
        {
            _titleBarWindow = window.AppWindow;
            _titleBarWindow.Changed += MainPage_AppWindow_Changed;
            AppTitleBar.SizeChanged += AppTitleBar_SizeChanged;
            TopRightButtons.SizeChanged += AppTitleBar_SizeChanged;
            TitleBarNavButtons.SizeChanged += AppTitleBar_SizeChanged;
            CancelPlayingDetailButton.SizeChanged += AppTitleBar_SizeChanged;
            _navVisibilityToken = TitleBarNavButtons.RegisterPropertyChangedCallback(
                UIElement.VisibilityProperty, BackButtonVisibilityChanged);
            _backVisibilityToken = CancelPlayingDetailButton.RegisterPropertyChangedCallback(
                UIElement.VisibilityProperty, BackButtonVisibilityChanged);
            _titleBarRoot = AppTitleBar.XamlRoot;
            if (_titleBarRoot is not null) _titleBarRoot.Changed += TitleBarRootChanged;
        }
        UpdateTitleBarDragRectangle();
    }

    private void MainPage_Unloaded(object sender, RoutedEventArgs e)
    {
        if (_titleBarWindow is { } window)
        {
            window.Changed -= MainPage_AppWindow_Changed;
            AppTitleBar.SizeChanged -= AppTitleBar_SizeChanged;
            TopRightButtons.SizeChanged -= AppTitleBar_SizeChanged;
            TitleBarNavButtons.SizeChanged -= AppTitleBar_SizeChanged;
            CancelPlayingDetailButton.SizeChanged -= AppTitleBar_SizeChanged;
            TitleBarNavButtons.UnregisterPropertyChangedCallback(UIElement.VisibilityProperty, _navVisibilityToken);
            CancelPlayingDetailButton.UnregisterPropertyChangedCallback(UIElement.VisibilityProperty, _backVisibilityToken);
            if (_titleBarRoot is not null) _titleBarRoot.Changed -= TitleBarRootChanged;
            _titleBarRoot = null;
            _dragRectangle[0] = default;
            _titleBarWindow = null;
        }
        _queueCentering.Cancel();
    }

    private void MainPage_AppWindow_Changed(AppWindow sender, AppWindowChangedEventArgs args)
    {
        if (args.DidPresenterChange)
        {
            ViewModel.AppViewModel.SyncFullScreenStateFromWindow();
            _dragRectangle[0] = default;
        }
        if (args.DidSizeChange || args.DidPresenterChange)
        {
            UpdateTitleBarDragRectangle();
            ViewModel.AppViewModel.UpdateMaximizeState();
        }
    }

    private void AppTitleBar_SizeChanged(object sender, SizeChangedEventArgs e) => UpdateTitleBarDragRectangle();

    private void BackButtonVisibilityChanged(DependencyObject sender, DependencyProperty property) => UpdateTitleBarDragRectangle();

    private void TitleBarRootChanged(XamlRoot sender, XamlRootChangedEventArgs args) => UpdateTitleBarDragRectangle();

    private void UpdateTitleBarDragRectangle()
    {
        if (_titleBarWindow is null || AppTitleBar.XamlRoot is not { } root) return;
        // Only the gap between the two button groups belongs to the non-client caption.
        // Hover fades change opacity, so keep the buttons clickable even when transparent.
        double scale = root.RasterizationScale;
        double leftInteractive = 0;
        if (CancelPlayingDetailButton.Visibility == Visibility.Visible)
            leftInteractive = Math.Max(CancelPlayingDetailButton.MinWidth, CancelPlayingDetailButton.ActualWidth);
        else if (TitleBarNavButtons.Visibility == Visibility.Visible)
            leftInteractive = Math.Max(TitleBarNavButtons.MinWidth, TitleBarNavButtons.ActualWidth);
        int left = (int)Math.Ceiling(leftInteractive * scale);
        int right = (int)Math.Floor((AppTitleBar.ActualWidth - TopRightButtons.ActualWidth) * scale);
        int height = (int)(AppTitleBar.ActualHeight * scale);
        if (AppTitleBar.ActualWidth <= 0 || height <= 0) return;
        int width = Math.Max(0, right - left);
        var last = _dragRectangle[0];
        if (last.X == left && last.Width == width && last.Height == height) return;
        _dragRectangle[0] = new RectInt32(left, 0, width, height);
        try
        {
            _titleBarWindow.TitleBar.SetDragRectangles(width > 0 ? _dragRectangle : []);
        }
        catch
        {
            _dragRectangle[0] = default;
            throw;
        }
    }
}
