using Microsoft.UI.Composition;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Automation.Provider;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using System;
using System.Numerics;
using Windows.Foundation;
using Windows.UI.ViewManagement;
using WinUIMusicPlayer.ViewModel;

namespace WinUIMusicPlayer.View.Controls;

/// <summary>复用首页曲目和命令，以独立覆盖层从原封面展开详情。</summary>
public sealed partial class HomeSongPreview : UserControl
{
    /// <summary>标识当前详情曲目；关闭时清空以释放封面消费者。</summary>
    public static readonly DependencyProperty SongProperty = DependencyProperty.Register(
        nameof(Song), typeof(HomeSong), typeof(HomeSongPreview), new PropertyMetadata(null, SongChanged));
    /// <summary>标识歌单菜单复用的首页 ViewModel。</summary>
    public static readonly DependencyProperty ViewModelProperty = DependencyProperty.Register(
        nameof(ViewModel), typeof(HomeViewModel), typeof(HomeSongPreview), new PropertyMetadata(null));
    private readonly UISettings _settings = new();
    private readonly Thickness _detailsPadding;
    private Vector3KeyFrameAnimation? _scale;
    private Vector3KeyFrameAnimation? _translation;
    private ScalarKeyFrameAnimation? _reveal;
    private InsetClip? _clip;
    private Visual? _visual;
    private Visual? _surfaceVisual;
    private Visual? _contentVisual;
    private Visual? _titleVisual;
    private Visual? _detailsVisual;
    private Vector3 _detailsTranslation;
    private CompositionScopedBatch? _closingBatch;
    private Vector3 _originTranslation;
    private float _originScale = 1;
    private Point _sourceTitleOffset;
    private double _sourceTitleSize;
    private Vector3 _titleTranslation;
    private Vector3 _titleScale;
    private float _collapsedInset;
    /// <summary>获取或设置当前详情曲目。</summary>
    public HomeSong? Song { get => (HomeSong?)GetValue(SongProperty); set => SetValue(SongProperty, value); }
    /// <summary>获取或设置歌单菜单的状态与命令来源。</summary>
    public HomeViewModel? ViewModel { get => (HomeViewModel?)GetValue(ViewModelProperty); set => SetValue(ViewModelProperty, value); }
    /// <summary>获取歌单菜单是否打开，菜单打开期间宿主保留详情。</summary>
    public bool IsPlaylistMenuOpen { get; private set; }
    /// <summary>在菜单进入或离开独立弹层时通知宿主更新悬停保留状态。</summary>
    public event EventHandler? MenuStateChanged;
    /// <summary>在退出动画实际完成后通知宿主释放曲目，取消退出时不发送。</summary>
    public event EventHandler? CloseAnimationCompleted;

    /// <summary>请求进入属性面板，供触摸和辅助技术复用同一交互入口。</summary>
    public event EventHandler? Invoked;

    internal void Invoke()
    {
        if (IsLoaded && IsEnabled && Visibility == Visibility.Visible) Invoked?.Invoke(this, EventArgs.Empty);
    }

    protected override AutomationPeer OnCreateAutomationPeer() => new PreviewAutomationPeer(this);

    private sealed partial class PreviewAutomationPeer(HomeSongPreview owner) : FrameworkElementAutomationPeer(owner), IInvokeProvider
    {
        protected override string GetClassNameCore() => nameof(HomeSongPreview);
        protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.Group;
        protected override string GetNameCore() => owner.Song?.Music.Title ?? base.GetNameCore();
        protected override object GetPatternCore(PatternInterface patternInterface)
            => patternInterface == PatternInterface.Invoke ? this : base.GetPatternCore(patternInterface);
        public void Invoke() => owner.DispatcherQueue.TryEnqueue(owner.Invoke);
    }

    /// <summary>初始化详情模板，合成对象只在面板第一次显示后创建。</summary>
    public HomeSongPreview()
    {
        InitializeComponent();
        _detailsPadding = Details.Padding;
        Loaded += (_, _) =>
        {
            if (ViewModel is not null) ViewModel.AddToPlaylistCommand.PropertyChanged += PlaylistCommandChanged;
        };
        Unloaded += OnUnloaded;
    }
    private static void SongChanged(DependencyObject sender, DependencyPropertyChangedEventArgs args)
    {
        var preview = (HomeSongPreview)sender;
        preview.Artwork.Music = preview.Song?.Music;
    }

    /// <summary>按滚动视口内的可用区域测量面板，返回预留阴影后的定位边界。</summary>
    internal Rect Prepare(Rect viewport, MusicCoverControl sourceArtwork, FrameworkElement source)
    {
        // 48 DIP 高度的主题阴影实测向两侧延伸约 17 DIP、向下约 29 DIP。
        // 窄视口下减小投影，保留四个操作按钮的宽度和间距。
        const double normalSide = 20;
        const double top = 12;
        const double bottom = 32;
        var frame = PanelContent.Padding;
        Actions.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        double actionWidth = Actions.DesiredSize.Width;
        double minimumWidth = frame.Left + _detailsPadding.Left + actionWidth + _detailsPadding.Right + frame.Right;
        bool narrow = viewport.Width < minimumWidth + 2 * normalSide;
        double side = narrow ? 12 : normalSide;
        PanelRoot.Translation = new Vector3(0, 0, narrow ? 24 : 48);
        var available = new Rect(viewport.X + side, viewport.Y + top,
            viewport.Width - 2 * side, viewport.Height - top - bottom);

        Artwork.ShowPreviewThumbnail(sourceArtwork);
        bool compact = source is HomeSongItem { Content: StackPanel };
        var tile = source as HomeCarouselTile ?? (source as HomeSongItem)?.Content as HomeCarouselTile;
        var title = (compact ? source.FindName("ShelfTitle") : tile?.FindName("TitleText")) as TextBlock;
        _sourceTitleSize = 0;
        if (title is { IsLoaded: true, Visibility: Visibility.Visible, ActualHeight: > 0 })
        {
            _sourceTitleOffset = title.TransformToVisual(sourceArtwork).TransformPoint(default);
            _sourceTitleSize = title.FontSize;
        }
        double aspectRatio = Math.Clamp(sourceArtwork.ActualWidth / sourceArtwork.ActualHeight, .25, 4);
        Width = Math.Min(Math.Max(compact ? 280 : 360, sourceArtwork.ActualWidth + 48), available.Width);
        double contentWidth = Width - frame.Left - frame.Right;
        double inset = Math.Max(0, (contentWidth - actionWidth) / 2);
        Details.Padding = new Thickness(Math.Min(inset, _detailsPadding.Left), _detailsPadding.Top,
            Math.Min(inset, _detailsPadding.Right), _detailsPadding.Bottom);
        Details.Measure(new Size(contentWidth, double.PositiveInfinity));
        double coverBudget = Math.Max(0, available.Height - frame.Top - frame.Bottom - Details.DesiredSize.Height);
        CoverHost.Height = Math.Min(contentWidth / aspectRatio, coverBudget);
        return available;
    }
    private void PlaylistCommandChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs args)
    {
        if (args.PropertyName != nameof(ViewModel.AddToPlaylistCommand.IsRunning)) return;
        IsPlaylistMenuOpen = ViewModel?.AddToPlaylistCommand.IsRunning == true;
        MenuStateChanged?.Invoke(this, EventArgs.Empty);
    }

    public void DismissMenus()
    {
        if (IsPlaylistMenuOpen) ViewModel?.CancelPlaylistSelection();
        IsPlaylistMenuOpen = false;
    }

    /// <summary>从原卡片的封面位置展开；平移、缩放和裁切均由合成线程执行。</summary>
    public void Reveal(Rect source, Point destination)
    {
        EnsureAnimation();
        Restore();
        if (_visual is null || _clip is null) return;
        _originScale = (float)(source.Width / ActualWidth);
        _originTranslation = new Vector3((float)(source.X - destination.X), (float)(source.Y - destination.Y), 0);
        _collapsedInset = (float)Math.Max(0, ActualHeight - CoverHost.ActualHeight);
        if (!_settings.AnimationsEnabled) return;
        if (_sourceTitleSize > 0)
        {
            // 标题随面板一起缩放。抵消父级首帧的缩放，使字号和位置与原卡片对齐。
            var offset = PreviewTitle.TransformToVisual(this).TransformPoint(default);
            float scale = (float)(_sourceTitleSize / PreviewTitle.FontSize) / _originScale;
            _titleScale = new Vector3(scale, scale, 1);
            // 矮视口会压缩封面，把标题的起点推到正文内。让整组详情跟随标题下缘下移，
            // 再从标题自身的位移中扣除这段距离，保留原运动路径和正文间距。
            double titleBottom = _sourceTitleOffset.Y / _originScale + PreviewTitle.ActualHeight * scale;
            float shift = (float)Math.Max(0, titleBottom - offset.Y - PreviewTitle.ActualHeight);
            _detailsTranslation = new Vector3(0, shift, 0);
            _titleTranslation = new Vector3((float)(_sourceTitleOffset.X / _originScale - offset.X),
                (float)(_sourceTitleOffset.Y / _originScale - offset.Y) - shift, 0);
            _collapsedInset = Math.Min(_collapsedInset, (float)Math.Max(0, ActualHeight - titleBottom));
        }
        Animate(closing: false, fromSource: true);
    }

    /// <summary>缩回原封面；调用方在动画结束后清除曲目和覆盖层。</summary>
    public void CollapseToCover()
    {
        CancelClosing();
        if (_visual is null || _clip is null || !_settings.AnimationsEnabled)
        {
            CloseAnimationCompleted?.Invoke(this, EventArgs.Empty);
            return;
        }
        _closingBatch = _visual.Compositor.CreateScopedBatch(CompositionBatchTypes.Animation);
        _closingBatch.Completed += ClosingCompleted;
        Animate(closing: true);
        _closingBatch.End();
    }

    private void Animate(bool closing, bool fromSource = false)
    {
        var origin = new Vector3(_originScale, _originScale, 1);
        _scale!.Duration = TimeSpan.FromMilliseconds(closing ? 200 : 240);
        _translation!.Duration = _scale.Duration;
        _reveal!.Duration = _scale.Duration;
        if (fromSource)
        {
            _scale.InsertKeyFrame(0, origin);
            _translation.InsertKeyFrame(0, _originTranslation);
            _reveal.InsertKeyFrame(0, _collapsedInset);
        }
        else
        {
            // 中途反向时接续当前帧，避免歌名与封面跳到已展开或已收起的位置。
            _scale.InsertExpressionKeyFrame(0, "this.StartingValue");
            _translation.InsertExpressionKeyFrame(0, "this.StartingValue");
            _reveal.InsertExpressionKeyFrame(0, "this.StartingValue");
        }
        _scale.InsertKeyFrame(1, closing ? origin : Vector3.One);
        _translation.InsertKeyFrame(1, closing ? _originTranslation : Vector3.Zero);
        _reveal.InsertKeyFrame(1, closing ? _collapsedInset : 0);
        // 只裁切正文，封面始终不透明，避免与下方缩略图重复混合。
        _visual!.StartAnimation("Scale", _scale);
        _visual.StartAnimation("Translation", _translation);
        _clip!.StartAnimation("BottomInset", _reveal);

        // 仅裁切内容。带阴影的圆角底板从顶边同步缩放，避免切掉阴影或在收起时留下空框。
        float height = (float)ActualHeight;
        var surfaceScale = new Vector3(1, height > 0 ? 1 - _collapsedInset / height : 1, 1);
        if (fromSource) _scale.InsertKeyFrame(0, surfaceScale);
        if (closing) _scale.InsertKeyFrame(1, surfaceScale);
        _surfaceVisual!.StartAnimation("Scale", _scale);

        if (_sourceTitleSize <= 0 || _titleVisual is null) return;
        // StartAnimation 复制关键帧，标题复用面板的时长、曲线以及展开终点。
        if (fromSource)
        {
            _scale.InsertKeyFrame(0, _titleScale);
            _translation.InsertKeyFrame(0, _titleTranslation);
        }
        if (closing)
        {
            _scale.InsertKeyFrame(1, _titleScale);
            _translation.InsertKeyFrame(1, _titleTranslation);
        }
        _titleVisual.StartAnimation("Scale", _scale);
        _titleVisual.StartAnimation("Translation", _translation);
        if (_detailsTranslation.Y > 0)
        {
            if (fromSource) _translation.InsertKeyFrame(0, _detailsTranslation);
            if (closing) _translation.InsertKeyFrame(1, _detailsTranslation);
            _detailsVisual!.StartAnimation("Translation", _translation);
        }
    }
    private void ClosingCompleted(object sender, CompositionBatchCompletedEventArgs args)
    {
        if (!ReferenceEquals(sender, _closingBatch)) return;
        CancelClosing();
        CloseAnimationCompleted?.Invoke(this, EventArgs.Empty);
    }
    private void CancelClosing()
    {
        if (_closingBatch is null) return;
        _closingBatch.Completed -= ClosingCompleted;
        _closingBatch.Dispose();
        _closingBatch = null;
    }

    /// <summary>把键盘操作入口移入详情卡。</summary>
    public void FocusActions() => PlayButton.Focus(FocusState.Keyboard);

    /// <summary>重新进入正在收起的面板时，从当前位置展开。</summary>
    public void Restore()
    {
        bool reversing = _closingBatch is not null;
        CancelClosing();
        IsHitTestVisible = true;
        if (_visual is null || _clip is null) return;
        if (reversing && _settings.AnimationsEnabled)
        {
            Animate(closing: false);
            return;
        }
        _visual.StopAnimation("Scale");
        _visual.StopAnimation("Translation");
        _visual.StopAnimation("Opacity");
        _clip.StopAnimation("BottomInset");
        _surfaceVisual!.StopAnimation("Scale");
        _surfaceVisual.Scale = Vector3.One;
        _visual.Scale = Vector3.One;
        _visual.Properties.InsertVector3("Translation", Vector3.Zero);
        _visual.Opacity = 1;
        _clip.BottomInset = 0;
        ResetDetails();
    }

    private void ResetDetails()
    {
        if (_titleVisual is null) return;
        _detailsVisual!.StopAnimation("Translation");
        _detailsVisual.Properties.InsertVector3("Translation", Vector3.Zero);
        _titleVisual.StopAnimation("Scale");
        _titleVisual.StopAnimation("Translation");
        _titleVisual.Scale = Vector3.One;
        _titleVisual.Properties.InsertVector3("Translation", Vector3.Zero);
    }

    /// <summary>隐藏后保持透明，不把退出终态复位成全尺寸可见的一帧；下次 Reveal 再初始化。</summary>
    public void Hide()
    {
        Visibility = Visibility.Collapsed;
        CancelClosing();
        if (_visual is null) return;
        _visual.StopAnimation("Scale");
        _visual.StopAnimation("Translation");
        _visual.StopAnimation("Opacity");
        _clip?.StopAnimation("BottomInset");
        _surfaceVisual?.StopAnimation("Scale");
        _visual.Opacity = 0;
        ResetDetails();
    }

    private void EnsureAnimation()
    {
        if (_visual is not null) return;
        _visual = ElementCompositionPreview.GetElementVisual(this);
        ElementCompositionPreview.SetIsTranslationEnabled(this, true);
        ElementCompositionPreview.SetIsTranslationEnabled(PreviewTitle, true);
        _titleVisual = ElementCompositionPreview.GetElementVisual(PreviewTitle);
        ElementCompositionPreview.SetIsTranslationEnabled(Details, true);
        _detailsVisual = ElementCompositionPreview.GetElementVisual(Details);
        var compositor = _visual.Compositor;
        _scale = compositor.CreateVector3KeyFrameAnimation();
        _translation = compositor.CreateVector3KeyFrameAnimation();
        _reveal = compositor.CreateScalarKeyFrameAnimation();
        _clip = compositor.CreateInsetClip();
        _surfaceVisual = ElementCompositionPreview.GetElementVisual(PanelRoot);
        _contentVisual = ElementCompositionPreview.GetElementVisual(PanelContent);
        _contentVisual.Clip = _clip;
        // .NET 10+：复用动画对象，悬停移动不创建逐帧任务或闭包。
    }
    private void OnUnloaded(object sender, RoutedEventArgs args)
    {
        if (ViewModel is not null) ViewModel.AddToPlaylistCommand.PropertyChanged -= PlaylistCommandChanged;
        DismissMenus();
        CancelClosing();
        ResetDetails();
        _titleVisual = null;
        _detailsVisual = null;
        if (_visual is not null)
        {
            _visual.StopAnimation("Scale");
            _visual.StopAnimation("Translation");
            _visual.StopAnimation("Opacity");
        }
        _surfaceVisual?.StopAnimation("Scale");
        _surfaceVisual = null;
        if (_contentVisual is not null) _contentVisual.Clip = null;
        _contentVisual = null;
        _scale?.Dispose();
        _translation?.Dispose();
        _reveal?.Dispose();
        _clip?.Dispose();
        _scale = null;
        _translation = null;
        _reveal = null;
        _clip = null;
        _visual = null;
    }
}
