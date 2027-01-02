using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.UI.Xaml.Controls.Primitives;
using System.Runtime.InteropServices;
using Windows.UI.ViewManagement;
using Microsoft.UI.Dispatching;
using System;
using System.Collections.Generic;
using System.ComponentModel;
using Windows.Foundation;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage;
using WinUIMusicPlayer.ViewModel;
using WinUIMusicPlayer.View.Controls;

namespace WinUIMusicPlayer.View;

/// <summary>显示首页并转发拖放交互，状态和播放均由 ViewModel 管理。</summary>
public sealed partial class HomePage : Page, IBrowsePage
{
    private bool _isCurrent = true;
    private bool _active;
    private readonly DispatcherQueueTimer _openPreviewTimer;
    private readonly DispatcherQueueTimer _closePreviewTimer;
    private FrameworkElement? _previewSource;
    private FrameworkElement? _hoverTarget;
    private HomeSong? _hoverSong;
    private DependencyObject? _lastPointerHit;
    private bool _collapsingPreview;
    private bool _previewHandoff;
    private readonly UISettings _settings = new();
    private ConnectedAnimation? _detailAnimation;
    private bool _detailTransitionPending;
    private bool _detailTransitioning;
    private WeakReference<FrameworkElement>? _detailSource;
    private int _detailMusicId;
    private bool _detailKeyboardEntry;
    private bool _resumeShuffle;
    private bool _shuffleSuspended;
    private MusicDetailsViewModel? _observedDetails;
    /// <summary>获取稳定的首页 ViewModel。</summary>
    public HomeViewModel ViewModel { get; }
    /// <summary>初始化页面，不阻塞主窗口启动。</summary>
    public HomePage()
    {
        ViewModel = App.Services.GetRequiredService<HomeViewModel>();
        InitializeComponent();
        WinUIMusicPlayer.Services.UiLayoutDiagnostics.Track(this);
        _openPreviewTimer = DispatcherQueue.CreateTimer();
        _openPreviewTimer.IsRepeating = false;
        _closePreviewTimer = DispatcherQueue.CreateTimer();
        _closePreviewTimer.IsRepeating = false;
        // 按页面接收真实移动，按钮处理过的事件和卡片间的空白也能结束上一次悬停。
        AddHandler(PointerMovedEvent, new PointerEventHandler(Page_PointerMoved), handledEventsToo: true);
        AddHandler(PointerCanceledEvent, new PointerEventHandler(Page_PointerLeft), handledEventsToo: true);
        PointerExited += Page_PointerLeft;
        Loaded += Page_Loaded;
        Unloaded += Page_Unloaded;
    }
    /// <summary>转换非空集合的可见性。</summary>
    public Visibility ShowCount(int count) => count > 0 ? Visibility.Visible : Visibility.Collapsed;
    /// <summary>转换非空消息状态。</summary>
    public bool HasText(string text) => !string.IsNullOrWhiteSpace(text);
    /// <summary>将通用轮播选项适配为首页主题，主视图保持同一个实例。</summary>
    public HomeTheme? SelectedTheme(int index, int count) => index >= 0 && index < count ? Featured.SelectedItem as HomeTheme : null;
    private bool? _externalDetailsShuffle;
    public void SetExternalDetailsVisible(bool visible)
    {
        if (visible && _externalDetailsShuffle is null)
        {
            _externalDetailsShuffle = Featured.AutoShuffle;
            Featured.AutoShuffle = false;
            DismissPreview();
        }
        else if (!visible && _externalDetailsShuffle is { } shuffle)
        {
            _externalDetailsShuffle = null;
            Featured.AutoShuffle = shuffle;
        }
    }
    void IBrowsePage.Enter(BrowseHost host, bool returning)
    {
        _isCurrent = true;
        if (IsLoaded) ActivateView();
    }
    void IBrowsePage.Leave()
    {
        // 新旧首页共用一个 ViewModel。在下一页激活前结束本次访问，旧 Unloaded 不能停掉新首页。
        _isCurrent = false;
        DeactivateView();
    }
    void IBrowsePage.Release()
    {
        Bindings.StopTracking();
        Featured.ReleaseSongTemplates();
        SongsShelf.ReleaseSongTemplates();
        FamiliarShelf.ReleaseSongTemplates();
        DiscoveryShelf.ReleaseSongTemplates();
        SoundalikesShelf.ReleaseSongTemplates();
        RediscoverShelf.ReleaseSongTemplates();
        OnlineRadioShelf.ReleaseSongTemplates();
        OnlineDiscoveryShelf.ReleaseSongTemplates();
        OnlineFeaturedShelf.ReleaseSongTemplates();
    }

    private void Page_Loaded(object sender, RoutedEventArgs args) => ActivateView();

    private void ActivateView()
    {
        if (!_isCurrent || _active) return;
        _active = true;
        _openPreviewTimer.Tick += OpenPreview_Tick;
        _closePreviewTimer.Tick += ClosePreview_Tick;
        Bindings.Initialize();
        Bindings.Update();
        ViewModel.Activate(DispatcherQueue);
        ViewModel.PropertyChanged += ViewModel_PropertyChanged;
        ObserveDetails();
    }
    private void Page_Unloaded(object sender, RoutedEventArgs args)
    {
        if (!IsLoaded) DeactivateView();
    }
    private void DeactivateView()
    {
        if (!_active) return;
        _active = false;
        // Stop 只停止调度；解绑 WinRT 定时器回调，避免队列通过委托继续保留页面。
        _openPreviewTimer.Tick -= OpenPreview_Tick;
        _closePreviewTimer.Tick -= ClosePreview_Tick;
        ViewModel.PropertyChanged -= ViewModel_PropertyChanged;
        if (_observedDetails is not null) _observedDetails.CloseRequested -= DetailsCloseRequested;
        _observedDetails = null;
        CancelDetailTransition();
        DetailView.DismissMenus();
        _detailSource = null;
        RestoreShuffle();
        DismissPreview();
        ViewModel.Deactivate();
        DropOverlay.Visibility = Visibility.Collapsed;
        Bindings.StopTracking();
    }
    private void ViewModel_PropertyChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName == nameof(HomeViewModel.DetailPresentation)) ObserveDetails();
        if (args.PropertyName == nameof(HomeViewModel.PreviewSong) && ViewModel.PreviewSong is null) ResetPreview();
        if (args.PropertyName == nameof(HomeViewModel.DetailSong) && ViewModel.DetailSong is null)
        {
            CancelDetailTransition();
            DetailView.DismissMenus();
            _detailSource = null;
            RestoreShuffle();
        }
    }
    private void ObserveDetails()
    {
        if (_observedDetails is not null) _observedDetails.CloseRequested -= DetailsCloseRequested;
        _observedDetails = ViewModel.DetailPresentation;
        if (_observedDetails is not null) _observedDetails.CloseRequested += DetailsCloseRequested;
    }
    private void DetailsCloseRequested(object? sender, EventArgs args)
    {
        if (IsLoaded && ReferenceEquals(sender, ViewModel.DetailPresentation)) CollapseDetail();
    }
    private void Song_Invoked(object? sender, EventArgs args)
    {
        if (sender is not FrameworkElement { Tag: HomeSong song } source) return;
        if (song.Music.IsEphemeralOnline)
        {
            if (song.PlayCommand.CanExecute(song)) _ = song.PlayCommand.ExecuteAsync(song);
            return;
        }
        OpenSongDetails(source, song, FindArtwork(source), source is Control { FocusState: FocusState.Keyboard });
    }
    private void Preview_Tapped(object sender, TappedRoutedEventArgs args)
    {
        for (var element = args.OriginalSource as DependencyObject; element is not null && !ReferenceEquals(element, SongPreview); element = VisualTreeHelper.GetParent(element))
            if (element is ButtonBase) return;
        SongPreview.Invoke();
        args.Handled = true;
    }
    private void Preview_Invoked(object? sender, EventArgs args)
    {
        if (SongPreview.Song is not { } song) return;
        if (song.Music.IsEphemeralOnline)
        {
            if (song.PlayCommand.CanExecute(song)) _ = song.PlayCommand.ExecuteAsync(song);
            return;
        }
        if (_previewSource is { } source)
            OpenSongDetails(source, song, FindArtwork(SongPreview), false);
    }
    private void OpenSongDetails(FrameworkElement source, HomeSong song, FrameworkElement? artwork, bool keyboard)
    {
        if (!IsLoaded || _detailTransitioning || ViewModel.HasDetails) return;
        var animation = PrepareDetailAnimation(artwork, false);
        _previewHandoff = animation is not null && IsWithin(artwork, SongPreview) && ViewModel.PreviewSong is not null;
        if (_previewHandoff)
        {
            _openPreviewTimer.Stop();
            _closePreviewTimer.Stop();
            ClearHoverTarget();
        }
        if (!ViewModel.OpenDetails(song, preservePreview: _previewHandoff))
        {
            _previewHandoff = false;
            animation?.Cancel();
            return;
        }
        _detailSource = new WeakReference<FrameworkElement>(source);
        _detailMusicId = song.Music.Id;
        _detailKeyboardEntry = keyboard;
        _resumeShuffle = Featured.AutoShuffle;
        _shuffleSuspended = true;
        Featured.AutoShuffle = false;
        _detailAnimation = animation;
        QueueDetailTransition();
        DetailView.FocusHeader();
    }
    private ConnectedAnimation? PrepareDetailAnimation(FrameworkElement? source, bool returning)
    {
        if (!_settings.AnimationsEnabled || source is not { IsLoaded: true, ActualWidth: > 0, ActualHeight: > 0 }
            || source.XamlRoot != XamlRoot || XamlRoot is null) return null;
        try
        {
            var animation = ConnectedAnimationService.GetForCurrentView().PrepareToAnimate("HomeSongCover", source);
            if (returning) animation.Configuration = new DirectConnectedAnimationConfiguration();
            return animation;
        }
        catch (COMException ex)
        {
            App.GetLogger<HomePage>().LogDebug(ex, "首页封面已失效，跳过共享动画");
            return null;
        }
    }
    private void QueueDetailTransition()
    {
        _detailTransitioning = true;
        _detailTransitionPending = true;
        if (!DispatcherQueue.TryEnqueue(StartDetailTransition)) FinishDetailTransition();
    }
    private void StartDetailTransition()
    {
        if (!_detailTransitionPending) return;
        _detailTransitionPending = false;
        if (!IsLoaded || !ViewModel.HasDetails) { CancelDetailTransition(); return; }
        UpdateLayout();
        if (ViewModel.IsInDetailMode) DetailView.FocusHeader();
        var target = ViewModel.IsInDetailMode ? DetailView.CoverElement : ReturnArtwork();
        if (_detailAnimation is not { } animation || target is null)
        {
            FinishDetailTransition();
            return;
        }
        animation.Completed += DetailAnimation_Completed;
        try
        {
            bool started = ViewModel.IsInDetailMode ? animation.TryStart(target, DetailView.CoordinatedElements) : animation.TryStart(target);
            if (!started) FinishDetailTransition();
        }
        catch (COMException ex)
        {
            App.GetLogger<HomePage>().LogDebug(ex, "首页动画目的元素已失效，完成无动画切换");
            FinishDetailTransition();
        }
    }
    private void DetailAnimation_Completed(ConnectedAnimation sender, object args)
    {
        if (ReferenceEquals(sender, _detailAnimation)) FinishDetailTransition();
    }
    private FrameworkElement? ReturnSource()
    {
        if (_detailSource is null || !_detailSource.TryGetTarget(out var source) || !source.IsLoaded
            || source.Tag is not HomeSong song || song.Music.Id != _detailMusicId || source.XamlRoot != XamlRoot) return null;
        return source;
    }
    private FrameworkElement? ReturnArtwork()
    {
        if (ReturnSource() is not { } source || FindArtwork(source) is not { } artwork) return null;
        var point = artwork.TransformToVisual(ContentScroll).TransformPoint(new Point());
        return point.X + artwork.ActualWidth > 0 && point.X < ContentScroll.ViewportWidth
            && point.Y + artwork.ActualHeight > 0 && point.Y < ContentScroll.ViewportHeight ? artwork : null;
    }
    private void FinishDetailTransition()
    {
        var source = IsLoaded && ReturnArtwork() is not null ? ReturnSource() : null;
        CancelDetailTransition();
        if (ViewModel.IsInDetailMode) return;
        ViewModel.CompleteCloseDetails();
        if (IsLoaded)
        {
            if (_detailKeyboardEntry && source is Control control) control.Focus(FocusState.Keyboard);
            else RefreshButton.Focus(FocusState.Programmatic);
        }
    }
    private void RestoreShuffle()
    {
        if (!_shuffleSuspended) return;
        _shuffleSuspended = false;
        Featured.AutoShuffle = _resumeShuffle;
    }
    private void CancelDetailTransition()
    {
        _detailTransitionPending = false;
        _detailTransitioning = false;
        if (_previewHandoff)
        {
            _previewHandoff = false;
            DismissPreview();
        }
        if (_detailAnimation is not { } animation) return;
        _detailAnimation = null;
        animation.Completed -= DetailAnimation_Completed;
        animation.Cancel();
    }
    /// <summary>返回首页，并在原卡片仍有效时执行反向封面动画。</summary>
    public void CollapseDetail()
    {
        if (!ViewModel.IsInDetailMode) return;
        CancelDetailTransition();
        DetailView.DismissMenus();
        _detailAnimation = IsLoaded && ReturnArtwork() is not null ? PrepareDetailAnimation(DetailView.CoverElement, true) : null;
        ViewModel.BeginCloseDetails();
        if (IsLoaded) QueueDetailTransition();
        else FinishDetailTransition();
    }
    private void Home_KeyDown(object sender, KeyRoutedEventArgs args)
    {
        if (args.Key != Windows.System.VirtualKey.Escape || !ViewModel.IsInDetailMode) return;
        CollapseDetail();
        args.Handled = true;
    }
    private void Page_PointerMoved(object sender, PointerRoutedEventArgs args)
    {
        if (args.Pointer.PointerDeviceType != Microsoft.UI.Input.PointerDeviceType.Touch)
            UpdatePreviewPointer(args.OriginalSource as DependencyObject, args.IsGenerated);
    }

    private void Page_PointerLeft(object sender, PointerRoutedEventArgs args)
    {
        if (args.Pointer.PointerDeviceType != Microsoft.UI.Input.PointerDeviceType.Touch) LeavePreview();
    }

    private void UpdatePreviewPointer(DependencyObject? hit, bool generated)
    {
        // 滚动、模板复用和收起动画会让元素移到静止的鼠标下，不代表用户要展开它。
        if (generated || _previewHandoff || _detailTransitioning || ViewModel.HasDetails ||
            SongPreview.IsPlaylistMenuOpen || (hit is not null && ReferenceEquals(hit, _lastPointerHit))) return;
        for (var node = hit; node is not null && !ReferenceEquals(node, this); node = VisualTreeHelper.GetParent(node))
        {
            if (ReferenceEquals(node, SongPreview) && SongPreview.IsHitTestVisible && ViewModel.PreviewSong is not null)
            {
                RetainPreview();
                _lastPointerHit = hit;
                return;
            }
            if (node is HomeSongItem { IsHitTestVisible: true, Tag: HomeSong } card)
            {
                SchedulePreview(card);
                _lastPointerHit = hit;
                return;
            }
        }
        LeavePreview();
        _lastPointerHit = hit;
    }

    private void ClearHoverTarget()
    {
        _lastPointerHit = null;
        _hoverTarget = null;
        _hoverSong = null;
    }

    private void LeavePreview()
    {
        ClearHoverTarget();
        _openPreviewTimer.Stop();
        if (ViewModel.PreviewSong is not null) ScheduleClose();
    }

    private void Song_LostFocus(object sender, RoutedEventArgs args) => DispatcherQueue.TryEnqueue(ScheduleClose);
    private static bool IsWithin(DependencyObject? child, DependencyObject? parent)
    {
        if (parent is null) return false;
        while (child is not null)
        {
            if (ReferenceEquals(child, parent)) return true;
            child = VisualTreeHelper.GetParent(child);
        }
        return false;
    }
    private bool HasKeyboardFocus() => XamlRoot is not null &&
        FocusManager.GetFocusedElement(XamlRoot) is Control { FocusState: FocusState.Keyboard } focused &&
        IsWithin(focused, SongPreview);

    private void RetainPreview()
    {
        _hoverTarget = SongPreview;
        _hoverSong = null;
        _closePreviewTimer.Stop();
        if (_collapsingPreview)
        {
            if (_previewSource is { } source) source.IsHitTestVisible = false;
            SongPreview.Restore();
        }
        _collapsingPreview = false;
    }

    private void SchedulePreview(FrameworkElement source)
    {
        if (ViewModel.HasDetails || _detailTransitioning || _previewHandoff || SongPreview.IsPlaylistMenuOpen ||
            source.Tag is not HomeSong song) return;
        if (ReferenceEquals(source, _previewSource) && ReferenceEquals(song, ViewModel.PreviewSong))
        {
            RetainPreview();
            return;
        }
        if (ReferenceEquals(source, _hoverTarget) && ReferenceEquals(song, _hoverSong)) return;
        _closePreviewTimer.Stop();
        _hoverTarget = source;
        _hoverSong = song;
        if (ViewModel.PreviewSong is not null)
        {
            // 旧面板退出期间，后续的真实移动仍可替换或撤销目标。
            SongPreview.IsHitTestVisible = false;
            _previewSource?.ClearValue(IsHitTestVisibleProperty);
            BeginPreviewClose();
            return;
        }
        _openPreviewTimer.Stop();
        _openPreviewTimer.Interval = TimeSpan.FromMilliseconds(400);
        _openPreviewTimer.Start();
    }
    private void OpenPreview_Tick(DispatcherQueueTimer sender, object args)
    {
        OpenPreview();
        if (ViewModel.PreviewSong is null) ClearHoverTarget();
    }
    private void OpenPreview()
    {
        if (!IsLoaded || ViewModel.HasDetails || ViewModel.PreviewSong is not null ||
            _hoverTarget is not { IsLoaded: true, IsHitTestVisible: true, Tag: HomeSong song } source ||
            !ReferenceEquals(song, _hoverSong) || source.XamlRoot != XamlRoot
            || ContentScroll.ViewportWidth < 220 || ContentScroll.ViewportHeight < 420) return;
        var artwork = FindArtwork(source);
        if (artwork is null || artwork.ActualWidth <= 0 || artwork.ActualHeight <= 0) return;
        var origin = artwork.TransformToVisual(PreviewLayer).TransformPoint(new Point());
        var sourceSize = new Size(artwork.ActualWidth, artwork.ActualHeight);
        var viewport = new Rect(0, ContentScroll.VerticalOffset, ContentScroll.ViewportWidth, ContentScroll.ViewportHeight);
        if (origin.Y + sourceSize.Height < viewport.Top || origin.Y > viewport.Bottom) return;
        ViewModel.ShowPreview(song);
        if (!ReferenceEquals(ViewModel.PreviewSong, song)) return;
        _previewSource = source;
        // 预览浮层在轮播外，接管命中后仍需保持拼贴的暂停状态，直到原卡片恢复。
        if (IsWithin(source, Featured)) Featured.SetThumbnailPreviewOpen(true);
        RetainPreview();
        var bounds = SongPreview.Prepare(viewport, artwork, source);
        // 复用的 Canvas 坐标可能停在滚动前的屏外位置。首次布局就在视口内测量，
        // 避免封面加载器判为不可见后，仅移动 Canvas 时收不到新的视口通知。
        Canvas.SetLeft(SongPreview, bounds.Left);
        Canvas.SetTop(SongPreview, bounds.Top);
        SongPreview.Visibility = Visibility.Visible;
        SongPreview.UpdateLayout();
        // UpdateLayout 可同步触发视口尺寸变化并收起预览。此时原卡片已经恢复，不能再次隐藏它。
        if (!ReferenceEquals(_previewSource, source) || !ReferenceEquals(ViewModel.PreviewSong, song)) return;
        if (_collapsingPreview || !source.IsLoaded || !ReferenceEquals(source.Tag, song) || SongPreview.ActualWidth <= 0)
        {
            DismissPreview();
            return;
        }
        // 居中后可能落在半个物理像素上。Canvas 和合成动画共用同一个像素对齐的终点。
        double scale = XamlRoot.RasterizationScale;
        double Position(double value, double min, double max) =>
            Math.Round(Math.Clamp(value, min, Math.Max(min, max)) * scale) / scale;
        var destination = new Point(
            Position(origin.X + (sourceSize.Width - SongPreview.ActualWidth) / 2, bounds.Left, bounds.Right - SongPreview.ActualWidth),
            Position(origin.Y - 20, bounds.Top, bounds.Bottom - SongPreview.ActualHeight));
        Canvas.SetLeft(SongPreview, destination.X);
        Canvas.SetTop(SongPreview, destination.Y);
        // 靠近视口边缘时原卡片会露在面板外，保留布局与封面，避免透明区域继续命中。
        source.Opacity = 0;
        source.IsHitTestVisible = false;
        SongPreview.Reveal(new Rect(origin, sourceSize), destination);
    }
    private static MusicCoverControl? FindArtwork(DependencyObject parent)
    {
        if (parent is MusicCoverControl artwork) return artwork;
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
            if (FindArtwork(VisualTreeHelper.GetChild(parent, i)) is { } found) return found;
        return null;
    }
    private void Preview_BringIntoViewRequested(UIElement sender, BringIntoViewRequestedEventArgs args)
    {
        // 浮层已经限制在可见视口内，按钮聚焦不应再按展开动画中的几何位置滚动页面。
        args.Handled = true;
    }
    private void Preview_MenuStateChanged(object? sender, EventArgs args)
    {
        if (!IsLoaded || ViewModel.PreviewSong is null) return;
        if (SongPreview.IsPlaylistMenuOpen)
        {
            RetainPreview();
            // 弹出层在页面的事件路由之外，关闭后需要新的指针命中或键盘焦点才能继续保留。
            ClearHoverTarget();
        }
        else ScheduleClose();
    }

    private void ScheduleClose()
    {
        if (_previewHandoff || _collapsingPreview || !IsLoaded || ViewModel.PreviewSong is null ||
            _hoverTarget is not null || SongPreview.IsPlaylistMenuOpen || HasKeyboardFocus() || _closePreviewTimer.IsRunning) return;
        _closePreviewTimer.Interval = TimeSpan.FromMilliseconds(160);
        _closePreviewTimer.Start();
    }
    private void ClosePreview_Tick(DispatcherQueueTimer sender, object args)
    {
        if (_hoverTarget is null && ViewModel.PreviewSong is not null && !SongPreview.IsPlaylistMenuOpen && !HasKeyboardFocus())
            BeginPreviewClose();
    }
    private void BeginPreviewClose()
    {
        if (_previewHandoff) return;
        _closePreviewTimer.Stop();
        _openPreviewTimer.Stop();
        if (_collapsingPreview) return;
        _lastPointerHit = null;
        _collapsingPreview = true;
        SongPreview.CollapseToCover();
    }
    private void Preview_CloseAnimationCompleted(object? sender, EventArgs args)
    {
        if (!_collapsingPreview) return;
        var pending = _hoverTarget;
        var song = _hoverSong;
        DismissPreview();
        if (song is not null && pending is { IsLoaded: true } && ReferenceEquals(pending.Tag, song))
            SchedulePreview(pending);
    }
    private void Preview_KeyDown(object sender, KeyRoutedEventArgs args)
    {
        if (args.Key != Windows.System.VirtualKey.Escape) return;
        ClosePreviewFromKeyboard();
        args.Handled = true;
    }
    private void ClosePreviewFromKeyboard()
    {
        var source = _previewSource;
        if (source is Control control) control.Focus(FocusState.Keyboard);
        ClearHoverTarget();
        SongPreview.IsHitTestVisible = false;
        BeginPreviewClose();
    }
    private void ResetPreview()
    {
        _openPreviewTimer.Stop();
        _closePreviewTimer.Stop();
        if (_previewSource is { } source)
        {
            source.ClearValue(OpacityProperty);
            source.ClearValue(IsHitTestVisibleProperty);
        }
        _previewSource = null;
        Featured.SetThumbnailPreviewOpen(false);
        ClearHoverTarget();
        _collapsingPreview = false;
        // 滚动收起时把焦点交给视口，避免原卡片的 BringIntoView 把页面拉回旧位置。
        if (XamlRoot is not null && IsWithin(FocusManager.GetFocusedElement(XamlRoot) as DependencyObject, SongPreview))
            ContentScroll.Focus(FocusState.Programmatic);
        SongPreview.DismissMenus();
        SongPreview.Hide();
    }
    private bool HasPreviewVisual => _previewSource is not null || _collapsingPreview ||
        SongPreview.Visibility == Visibility.Visible;

    private void DismissPreview()
    {
        ViewModel.DismissPreview();
        // 通常 PropertyChanged 已同步清理。未打开的悬停计时器和已解绑的离页路径仍需收尾。
        if (_hoverTarget is not null || HasPreviewVisual) ResetPreview();
        else _lastPointerHit = null;
    }
    private void Content_ViewChanging(object sender, ScrollViewerViewChangingEventArgs args) => HandleScroll();
    private void Shelf_Paging(object? sender, EventArgs args) => HandleScroll();
    private void HandleScroll()
    {
        if (_previewHandoff) return;
        if (_hoverTarget is not null) _openPreviewTimer.Stop();
        ClearHoverTarget();
        if (ViewModel.PreviewSong is null)
        {
            if (HasPreviewVisual) ResetPreview();
            return;
        }
        if (IsLoaded && SongPreview.Visibility == Visibility.Visible)
        {
            SongPreview.IsHitTestVisible = false;
            BeginPreviewClose();
        }
        else DismissPreview();
    }
    private void PreviewBounds_SizeChanged(object sender, SizeChangedEventArgs args)
    {
        if (_active && (_hoverTarget is not null || ViewModel.PreviewSong is not null)) DismissPreview();
    }
    private void Empty_DragOver(object sender, DragEventArgs args)
    {
        bool accept = !ViewModel.IsScanning && args.DataView.Contains(StandardDataFormats.StorageItems);
        args.AcceptedOperation = accept ? DataPackageOperation.Link : DataPackageOperation.None;
        DropOverlay.Visibility = accept ? Visibility.Visible : Visibility.Collapsed;
    }
    private void Empty_DragLeave(object sender, DragEventArgs args) => DropOverlay.Visibility = Visibility.Collapsed;
    private async void Empty_Drop(object sender, DragEventArgs args)
    {
        DropOverlay.Visibility = Visibility.Collapsed;
        if (ViewModel.IsScanning || !args.DataView.Contains(StandardDataFormats.StorageItems)) return;
        var deferral = args.GetDeferral();
        try
        {
            var folders = new List<IStorageItem>();
            foreach (var item in await args.DataView.GetStorageItemsAsync())
                if (item.IsOfType(StorageItemTypes.Folder)) folders.Add(item);
            if (IsLoaded && folders.Count > 0) await ViewModel.DropFoldersAsync(folders);
        }
        catch (Exception ex) { App.GetLogger<HomePage>().LogError(ex, "首页拖入文件夹失败"); }
        finally { deferral.Complete(); }
    }
}
