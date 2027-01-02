using WinUIMusicPlayer.Controls;
using System;
using System.Windows.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;
using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.Services;

namespace WinUIMusicPlayer.View.Controls;

/// <summary>歌曲列表行的视觉内容；容器选择、菜单和导航由宿主页负责。</summary>
public sealed partial class MusicListRowControl : UserControl, IAdaptiveTrackRow, IListTextLayoutOwner
{
    [ThreadStatic]
    private static (FontFamily Font, double FontSize, bool ScaleEnabled, double Scale, double MinWidth)? _durationMinWidth;
    [ThreadStatic]
    private static (FontFamily Font, double FontSize, bool ScaleEnabled, double Scale, double MinWidth)? _badgeMinWidth;
    [ThreadStatic]
    private static (FontFamily Font, double FontSize, bool ScaleEnabled, double Scale, double MinWidth)? _trackNumberMinWidth;

    public static readonly DependencyProperty MusicProperty = DependencyProperty.Register(
        nameof(Music), typeof(Music), typeof(MusicListRowControl), new PropertyMetadata(null, OnMusicChanged));

    public static readonly DependencyProperty ShowTrackNumbersProperty = DependencyProperty.Register(
        nameof(ShowTrackNumbers), typeof(bool), typeof(MusicListRowControl), new PropertyMetadata(false));

    public static readonly DependencyProperty ColumnTierProperty = DependencyProperty.Register(
        nameof(ColumnTier), typeof(TrackListColumnTier), typeof(MusicListRowControl), new PropertyMetadata(TrackListColumnTier.Full));
    /// <summary>提供歌单出现项命令，普通行沿用 Music 命令。</summary>
    public static readonly DependencyProperty RowPlayCommandProperty = DependencyProperty.Register(
        nameof(RowPlayCommand), typeof(ICommand), typeof(MusicListRowControl), new PropertyMetadata(null, OnPlayInputChanged));
    /// <summary>提供歌单出现项参数。</summary>
    public static readonly DependencyProperty RowPlayParameterProperty = DependencyProperty.Register(
        nameof(RowPlayParameter), typeof(object), typeof(MusicListRowControl), new PropertyMetadata(null, OnPlayInputChanged));
    /// <summary>获取或设置出现项命令。</summary>
    public ICommand? RowPlayCommand { get => (ICommand?)GetValue(RowPlayCommandProperty); set => SetValue(RowPlayCommandProperty, value); }
    /// <summary>获取或设置出现项参数。</summary>
    public object? RowPlayParameter { get => GetValue(RowPlayParameterProperty); set => SetValue(RowPlayParameterProperty, value); }

    public Music? Music
    {
        get => (Music?)GetValue(MusicProperty);
        set => SetValue(MusicProperty, value);
    }

    public bool ShowTrackNumbers
    {
        get => (bool)GetValue(ShowTrackNumbersProperty);
        set => SetValue(ShowTrackNumbersProperty, value);
    }

    public TrackListColumnTier ColumnTier
    {
        get => (TrackListColumnTier)GetValue(ColumnTierProperty);
        set => SetValue(ColumnTierProperty, value);
    }

    public TextScaleService TextScale => TextScaleService.Instance;
    public FrameworkElement CoverElement => CoverArtwork;
    public FrameworkElement TitleElement => MusicTitleText;

    public event EventHandler<Music>? SongInvoked;
    public event EventHandler<Music>? ArtistInvoked;
    public event EventHandler<Music>? AlbumInvoked;

    public MusicListRowControl()
    {
        InitializeComponent();
        Loaded += Row_Loaded;
        UpdatePlayAction();
    }

    private const double SingleLineTitleButtonMinHeight = 33.3d;

    private bool IsFullTier(TrackListColumnTier tier) => tier == TrackListColumnTier.Full;
    private bool IsAtLeastMediumTier(TrackListColumnTier tier) => tier is TrackListColumnTier.Full or TrackListColumnTier.Medium;
    private bool IsAtLeastCompactTier(TrackListColumnTier tier) => tier != TrackListColumnTier.Narrow;
    private bool IsNarrowTier(TrackListColumnTier tier) => tier == TrackListColumnTier.Narrow;
    private double TitleButtonMinHeight(TrackListColumnTier tier) => tier == TrackListColumnTier.Narrow ? 0d : SingleLineTitleButtonMinHeight;
    private Thickness TitleButtonMargin(TrackListColumnTier tier) => tier == TrackListColumnTier.Narrow ? new Thickness(6, 0, 6, 0) : new Thickness(6, 4, 6, 4);
    private Thickness TitleButtonPadding(TrackListColumnTier tier) => tier == TrackListColumnTier.Narrow ? new Thickness(6, 2, 6, 2) : new Thickness(6);
    private bool ShowTrackNumberSlot(bool showTrackNumbers, TrackListColumnTier tier) =>
        showTrackNumbers && tier is TrackListColumnTier.Full or TrackListColumnTier.Medium;
    private string FormatTrackNumber(int diskNumber, int trackNumber) =>
        diskNumber > 0 ? $"{diskNumber}-{trackNumber}" : trackNumber.ToString();

    private Visibility DevicePresenceVisibility(int presence)
        => presence is 1 or 2 ? Visibility.Visible : Visibility.Collapsed;

    private double DurationMinWidth(FontFamily font, double fontSize, bool scaleEnabled, double scale)
    {
        if (TryGetCachedWidth(_durationMinWidth, font, fontSize, scaleEnabled, scale, out double cachedWidth))
            return cachedWidth;

        // 非等宽字体也按最宽数字留宽；测量结果缓存后直接赋给 MinWidth，避免每行额外占位控件。
        double minWidth = Math.Ceiling(MeasureMaxRepeatedDigitWidth(
            font, fontSize, Microsoft.UI.Text.FontWeights.Normal, scaleEnabled, DurationText?.Style, "::", 2, 5));
        _durationMinWidth = (font, fontSize, scaleEnabled, scale, minWidth);
        return minWidth;
    }

    private double BadgeSlotWidth(FontFamily font, double fontSize, bool scaleEnabled, double scale)
    {
        if (TryGetCachedWidth(_badgeMinWidth, font, fontSize, scaleEnabled, scale, out double cachedWidth))
            return cachedWidth;

        double mqaWidth = MeasureTextWidth(font, fontSize, Microsoft.UI.Text.FontWeights.Bold, scaleEnabled, null, "MQA");
        double dsdWidth = MeasureTextWidth(font, fontSize, Microsoft.UI.Text.FontWeights.Bold, scaleEnabled, null, "DSD");
        double minWidth = Math.Max(42d, Math.Ceiling(Math.Max(mqaWidth, dsdWidth) + 10d));
        _badgeMinWidth = (font, fontSize, scaleEnabled, scale, minWidth);
        return minWidth;
    }

    private double TrackNumberSlotWidth(FontFamily font, double fontSize, bool scaleEnabled, double scale)
    {
        if (TryGetCachedWidth(_trackNumberMinWidth, font, fontSize, scaleEnabled, scale, out double cachedWidth))
            return cachedWidth;

        double minWidth = Math.Max(44d, Math.Ceiling(MeasureMaxRepeatedDigitWidth(
            font, fontSize, Microsoft.UI.Text.FontWeights.Normal, scaleEnabled, null, "-", 2, -1)));
        _trackNumberMinWidth = (font, fontSize, scaleEnabled, scale, minWidth);
        return minWidth;
    }

    private static bool TryGetCachedWidth(
        (FontFamily Font, double FontSize, bool ScaleEnabled, double Scale, double MinWidth)? cache,
        FontFamily font,
        double fontSize,
        bool scaleEnabled,
        double scale,
        out double minWidth)
    {
        if (cache is { } entry && ReferenceEquals(entry.Font, font)
            && entry.FontSize == fontSize && entry.ScaleEnabled == scaleEnabled && entry.Scale == scale)
        {
            minWidth = entry.MinWidth;
            return true;
        }
        minWidth = 0;
        return false;
    }

    private static TextBlock CreateMeasureProbe(
        FontFamily font,
        double fontSize,
        Windows.UI.Text.FontWeight fontWeight,
        bool scaleEnabled,
        Style? style) => new()
        {
            Style = style,
            FontFamily = font,
            FontSize = fontSize,
            FontWeight = fontWeight,
            Margin = new Thickness(0),
            IsTextScaleFactorEnabled = scaleEnabled,
            UseLayoutRounding = false
        };

    private static double MeasureTextWidth(
        FontFamily font,
        double fontSize,
        Windows.UI.Text.FontWeight fontWeight,
        bool scaleEnabled,
        Style? style,
        string text)
    {
        var probe = CreateMeasureProbe(font, fontSize, fontWeight, scaleEnabled, style);
        probe.Text = text;
        probe.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        return probe.DesiredSize.Width;
    }

    private static double MeasureMaxRepeatedDigitWidth(
        FontFamily font,
        double fontSize,
        Windows.UI.Text.FontWeight fontWeight,
        bool scaleEnabled,
        Style? style,
        string separator,
        int sepPos1,
        int sepPos2)
    {
        var probe = CreateMeasureProbe(font, fontSize, fontWeight, scaleEnabled, style);
        var available = new Size(double.PositiveInfinity, double.PositiveInfinity);
        int length = sepPos2 >= 0 ? 8 : 5;
        Span<char> buffer = stackalloc char[length];
        double widestWidth = 0;
        for (char digit = '0'; digit <= '9'; digit++)
        {
            buffer.Fill(digit);
            buffer[sepPos1] = separator[0];
            if (sepPos2 >= 0) buffer[sepPos2] = separator[1];
            probe.Text = new string(buffer);
            probe.Measure(available);
            if (probe.DesiredSize.Width > widestWidth)
                widestWidth = probe.DesiredSize.Width;
        }
        return widestWidth;
    }

    private static void OnMusicChanged(DependencyObject sender, DependencyPropertyChangedEventArgs args)
    {
        var row = (MusicListRowControl)sender;
        row.StopAutoScroll();
        row.UpdatePlayAction();
    }

    private static void OnPlayInputChanged(DependencyObject sender, DependencyPropertyChangedEventArgs args)
        => ((MusicListRowControl)sender).UpdatePlayAction();

    private void UpdatePlayAction()
    {
        if (CoverThumbnail is null) return;
        var customCommand = RowPlayCommand;
        var parameter = customCommand is null ? Music : RowPlayParameter;
        var command = customCommand is null ? Music?.PlayCommand : parameter is null ? null : customCommand;
        if (ReferenceEquals(CoverThumbnail.Command, command)
            && ReferenceEquals(CoverThumbnail.CommandParameter, parameter)) return;

        // WinUI queries CanExecute during either setter. Independent x:Bind updates can
        // pair a playlist command with the previous Music parameter during template setup.
        // Forward the existing view-model inputs only after detaching the previous command.
        CoverThumbnail.Command = null;
        CoverThumbnail.CommandParameter = parameter;
        CoverThumbnail.Command = command;
    }

    void IListTextLayoutOwner.ReleaseTextLayout()
    {
        ListTextLayout.Clear(MusicTitleText);
        ListTextLayout.Clear(NarrowAuthorText);
        ListTextLayout.Clear(AuthorScroll?.Child as TextBlock);
        ListTextLayout.Clear(AlbumScroll?.Child as TextBlock);
        ListTextLayout.Clear(TrackNumberText);
        ListTextLayout.Clear(DurationText);
        RowTrackBadges?.ReleaseTextLayout();
    }

    public void StopAutoScroll()
    {
        if (TitleScroll is not null) TitleScroll.IsPlaying = false;
        if (AuthorScroll is not null) AuthorScroll.IsPlaying = false;
        if (AlbumScroll is not null) AlbumScroll.IsPlaying = false;
    }

    // 快速重挂时旧 Unloaded 可能介于新 Loading 和 Loaded 之间。Initialize 对已启动的绑定无操作。
    private void Row_Loaded(object sender, RoutedEventArgs e) => Bindings.Initialize();

    private void Row_Unloaded(object sender, RoutedEventArgs e)
    {
        // 旧 Unloaded 可能在快速重入的新 Loaded 后发出。
        if (IsLoaded) DispatcherQueue.TryEnqueue(DetachIfUnloaded);
        else DetachIfUnloaded();
    }

    private void DetachIfUnloaded()
    {
        if (IsLoaded) return;
        StopAutoScroll();
        // 文字缩放单例和曲目会通过生成的绑定跟踪器保留文本控件。
        Bindings.StopTracking();
    }

    private void TitleButton_Click(object sender, RoutedEventArgs e)
    {
        if (Music is { } music) SongInvoked?.Invoke(this, music);
    }

    private void AuthorButton_Click(object sender, RoutedEventArgs e)
    {
        if (Music is { } music) ArtistInvoked?.Invoke(this, music);
    }

    private void AlbumButton_Click(object sender, RoutedEventArgs e)
    {
        if (Music is { } music) AlbumInvoked?.Invoke(this, music);
    }

    private void AutoScrollHover_PointerEntered(object sender, PointerRoutedEventArgs e)
    {
        if (sender is AutoScrollView scroll) scroll.IsPlaying = true;
    }

    private void AutoScrollHover_PointerCanceled(object sender, PointerRoutedEventArgs e)
    {
        if (sender is AutoScrollView scroll) scroll.IsPlaying = false;
    }

    private void AutoScrollHover_PointerExited(object sender, PointerRoutedEventArgs e)
    {
        if (sender is AutoScrollView scroll) scroll.IsPlaying = false;
    }
}
