using System;
using AnimatedWin2dControls.Messages;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using WinUIMusicPlayer.ViewModel;

namespace WinUIMusicPlayer.View;

public sealed partial class PlayingDetailControl
{
    private Windows.Foundation.Size _playbackViewport;
    private bool _isPortraitLayout;
    private bool? _lastPublishedLyricsOverhang;
    private const double PortraitEnterRatio = 1.15;
    private const double PortraitExitRatio = 1.10;
    private const double PortraitBottomSafeHeight = 100;
    private const double PortraitTextScale = 1.6;

    protected override Windows.Foundation.Size MeasureOverride(Windows.Foundation.Size availableSize)
    {
        // Choose the cover's slot and the text metrics before measuring either renderer.
        if (PlayingDetail is not null && availableSize != _playbackViewport
            && double.IsFinite(availableSize.Width) && double.IsFinite(availableSize.Height)
            && availableSize.Width > 0 && availableSize.Height > 0)
        {
            _playbackViewport = availableSize;
            ApplyPlaybackLayout(availableSize);
        }
        return base.MeasureOverride(availableSize);
    }

    private void ApplyPlaybackLayout(Windows.Foundation.Size viewport)
    {
        bool portrait = (viewport.Width < (_isPortraitLayout ? 700 : 680)
                && viewport.Height / viewport.Width >= (_isPortraitLayout ? 0.78 : 0.85))
            || viewport.Height / viewport.Width > (_isPortraitLayout ? PortraitExitRatio : PortraitEnterRatio);
        var (lyrics, title, artist, info) = viewport.Width switch
        {
            <= 640 => (22, 18, 14, 10),
            < 760 => (26, 20, 16, 10),
            < 900 => (28, 22, 18, 10),
            <= 1024 => (32, 24, 20, 10),
            < 1280 => (36, 26, 22, 11),
            < 1600 => (42, 32, 24, 13),
            < 1920 => (48, 36, 30, 14),
            < 2560 => (56, 42, 34, 15),
            < 2880 => (64, 48, 38, 16),
            _ => (76, 56, 44, 18)
        };

        double topHeight = portrait
            ? Math.Clamp(Math.Min(viewport.Height * 0.24, viewport.Width * 0.28), 96, 280)
            : 0;

        if (portrait && viewport.Width >= 700)
        {
            lyrics = (int)(lyrics * AppViewModel.PortraitLyricsScale);
            title = (int)(title * PortraitTextScale);
            artist = (int)(artist * PortraitTextScale);
            info = (int)(info * PortraitTextScale);
        }

        ViewModel.TitleFontSize = title;
        ViewModel.ArtistAlbumFontSize = artist;
        ViewModel.InfoFontSize = info;
        ViewModel.AppViewModel.LyricsFontSize = lyrics;
        ApplyAspectRatioLayout(portrait, topHeight, viewport);
    }

    private void UpdateHdrTitleRegion()
    {
        if (_sceneCoverCanvas is not { IsLoaded: true } canvas
            || _spatialTitleAnchor is not { IsLoaded: true } anchor
            || _spatialTitleContent is not { IsLoaded: true } title)
            return;

        var bounds = title.ActualWidth > 0 && title.ActualHeight > 0
            ? anchor.TransformToVisual(canvas).TransformBounds(
                new Windows.Foundation.Rect(0, 0, title.ActualWidth, title.ActualHeight))
            : default;
        canvas.SetHdrTitle(title, bounds);
    }

    private void UpdateStandaloneLyricsRegion()
    {
        if (LyricsView is not { } lyrics || LyricsRegionHost.ActualWidth <= 0 || LyricsRegionHost.ActualHeight <= 0)
            return;

        int row = Grid.GetRow(LyricsRegionHost);
        if (Grid.GetRow(lyrics) != row) Grid.SetRow(lyrics, row);
        int span = _isPortraitLayout ? 1 : 2;
        if (Grid.GetColumnSpan(lyrics) != span) Grid.SetColumnSpan(lyrics, span);
        var origin = LyricsRegionHost.TransformToVisual(PlayingDetail).TransformPoint(default);
        var bounds = new Windows.Foundation.Rect(origin.X, origin.Y,
            LyricsRegionHost.ActualWidth, LyricsRegionHost.ActualHeight);
        _lastPublishedLyricsOverhang = LyricsSettingsBus.PublishedHorizontalOverhang;
        // The page's spatial projection can start before the lyric settings are broadcast.
        bool expandSurface = ViewModel.HasTransformedLyrics
            || (_lastPublishedLyricsOverhang ?? ViewModel.NeedsExpandedLyricsSurface);
        var (surfaceMargin, layoutRegion) = PlaybackLyricsLayout.Calculate(
            bounds, ViewModel.AppViewModel.LyricsMargin, _isPortraitLayout, expandSurface);
        if (lyrics.Margin != surfaceMargin) lyrics.Margin = surfaceMargin;
        lyrics.SetLyricsLayoutRegion(layoutRegion);
        if (lyrics.Visibility != Visibility.Visible) lyrics.Visibility = Visibility.Visible;
    }

    private void OnPlaybackLyricsSettingsChanged(LyricsSettingsBus.Settings _)
    {
        if (DispatcherQueue.HasThreadAccess)
            ScheduleLyricsSurfaceUpdate();
        else
            DispatcherQueue.TryEnqueue(ScheduleLyricsSurfaceUpdate);
    }

    private void ScheduleLyricsSurfaceUpdate()
    {
        if (_isLoaded && !_disposed && LyricsView is not null
            && _lastPublishedLyricsOverhang != LyricsSettingsBus.PublishedHorizontalOverhang)
            ScheduleLyricsRegionUpdate();
    }

    private void ApplyAspectRatioLayout(bool portrait, double topHeight, Windows.Foundation.Size viewport)
    {
        CoverFramePadding.Padding = portrait && viewport.Width < 700 ? new Thickness(8) : new Thickness(20);
        if (portrait)
        {
            double topMargin = viewport.Height < 620 ? 36 : 44;
            LeftControlPanel.Height = topHeight;
            LeftControlPanel.Margin = new Thickness(12, topMargin, 12, 8);
            if (_isPortraitLayout)
            {
                LeftControlPanel.ColumnDefinitions[0].Width = new GridLength(topHeight, GridUnitType.Pixel);
                ScheduleLyricsRegionUpdate();
                ViewModel.AppViewModel.IsPortraitLayout = portrait;
                return;
            }
        }
        ViewModel.AppViewModel.IsPortraitLayout = portrait;
        if (_isPortraitLayout == portrait) return;
        _isPortraitLayout = portrait;

        if (portrait)
        {
            PlayingDetail.RowDefinitions.Clear();
            PlayingDetail.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            PlayingDetail.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
            PlayingDetail.RowDefinitions.Add(new RowDefinition { Height = new GridLength(PortraitBottomSafeHeight, GridUnitType.Pixel) });
            PlayingDetail.ColumnDefinitions.Clear();
            PlayingDetail.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            // 竖屏分三段：顶部封面标题区、中间独立歌词区、底部播放栏安全区
            Grid.SetRow(LyricsRegionHost, 1);
            Grid.SetColumn(LyricsRegionHost, 0);
            Grid.SetRowSpan(LyricsRegionHost, 1);
            Grid.SetColumnSpan(LyricsRegionHost, 1);

            LeftControlPanel.VerticalAlignment = VerticalAlignment.Top;
            Grid.SetRow(LeftControlPanel, 0);
            Grid.SetColumn(LeftControlPanel, 0);
            Grid.SetRowSpan(LeftControlPanel, 1);
            Grid.SetColumnSpan(LeftControlPanel, 1);

            LeftControlPanel.ColumnDefinitions.Clear();
            LeftControlPanel.Background = new Microsoft.UI.Xaml.Media.SolidColorBrush(Microsoft.UI.Colors.Transparent);
            LeftControlPanel.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(topHeight, GridUnitType.Pixel) });
            LeftControlPanel.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            LeftControlPanel.RowDefinitions.Clear();
            LeftControlPanel.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
            LeftControlPanel.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            LeftControlPanel.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

            Grid.SetRow(CoverContainer, 0);
            Grid.SetRowSpan(CoverContainer, 3);
            Grid.SetColumn(CoverContainer, 0);
            Grid.SetColumnSpan(CoverContainer, 1);

            AnimatedTextBlock.Margin = new Thickness(16, 0, 16, 0);
            Grid.SetRow(AnimatedTextBlock, 1);
            Grid.SetColumn(AnimatedTextBlock, 1);
            Grid.SetRowSpan(AnimatedTextBlock, 1);
            Grid.SetColumnSpan(AnimatedTextBlock, 1);
        }
        else
        {
            PlayingDetail.RowDefinitions.Clear();
            PlayingDetail.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
            PlayingDetail.ColumnDefinitions.Clear();
            PlayingDetail.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            PlayingDetail.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            LeftControlPanel.ClearValue(FrameworkElement.HeightProperty);
            LeftControlPanel.ClearValue(FrameworkElement.VerticalAlignmentProperty);
            LeftControlPanel.ClearValue(FrameworkElement.MarginProperty);
            LeftControlPanel.Background = null;

            Grid.SetRow(LeftControlPanel, 0);
            Grid.SetColumn(LeftControlPanel, 0);
            Grid.SetRowSpan(LeftControlPanel, 1);
            Grid.SetColumnSpan(LeftControlPanel, 1);

            LeftControlPanel.ColumnDefinitions.Clear();
            LeftControlPanel.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            LeftControlPanel.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(4, GridUnitType.Star) });
            LeftControlPanel.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            LeftControlPanel.RowDefinitions.Clear();
            LeftControlPanel.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
            LeftControlPanel.RowDefinitions.Add(new RowDefinition { Height = new GridLength(6, GridUnitType.Star) });
            LeftControlPanel.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            LeftControlPanel.RowDefinitions.Add(new RowDefinition { Height = new GridLength(50, GridUnitType.Pixel) });
            LeftControlPanel.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

            CoverContainer.ClearValue(FrameworkElement.MarginProperty);
            Grid.SetRow(CoverContainer, 1);
            Grid.SetRowSpan(CoverContainer, 1);
            Grid.SetColumn(CoverContainer, 1);
            Grid.SetColumnSpan(CoverContainer, 1);
            AnimatedTextBlock.ClearValue(FrameworkElement.VerticalAlignmentProperty);
            AnimatedTextBlock.ClearValue(FrameworkElement.MarginProperty);
            AnimatedTextBlock.Margin = new Thickness(20, 0, 20, 0);
            Grid.SetRow(AnimatedTextBlock, 2);
            Grid.SetColumn(AnimatedTextBlock, 1);
            Grid.SetRowSpan(AnimatedTextBlock, 1);
            Grid.SetColumnSpan(AnimatedTextBlock, 1);

            Grid.SetRow(LyricsRegionHost, 0);
            Grid.SetColumn(LyricsRegionHost, 1);
            Grid.SetRowSpan(LyricsRegionHost, 1);
            Grid.SetColumnSpan(LyricsRegionHost, 1);
        }

        ScheduleLyricsRegionUpdate();
    }
}
