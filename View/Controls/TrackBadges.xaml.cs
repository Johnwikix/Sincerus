using System;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using WinUIMusicPlayer.Services;
using Microsoft.UI.Xaml.Controls;
using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.Utils;

namespace WinUIMusicPlayer.View.Controls;

public sealed partial class TrackBadges : UserControl
{
    public static readonly DependencyProperty MusicProperty = DependencyProperty.Register(
        nameof(Music), typeof(Music), typeof(TrackBadges), new PropertyMetadata(null,
            static (sender, _) => ((TrackBadges)sender).TrackMusic()));

    public static readonly DependencyProperty BadgePaddingProperty = DependencyProperty.Register(
        nameof(BadgePadding), typeof(Thickness), typeof(TrackBadges), new PropertyMetadata(new Thickness(4, 0, 4, 1)));

    public Thickness BadgePadding
    {
        get => (Thickness)GetValue(BadgePaddingProperty);
        set => SetValue(BadgePaddingProperty, value);
    }

    public Music? Music { get => (Music?)GetValue(MusicProperty); set => SetValue(MusicProperty, value); }

    private IDisposable? _subscription;

    public TrackBadges()
    {
        InitializeComponent();
        Loaded += (_, _) => TrackMusic();
        Unloaded += OnUnloaded;
    }

    private void OnUnloaded(object sender, RoutedEventArgs args)
    {
        // 快速重挂时旧 Unloaded 可能晚于新 Loaded 到达。
        if (IsLoaded && DispatcherQueue.TryEnqueue(CheckUnloaded)) return;
        StopTracking();
    }

    private void CheckUnloaded()
    {
        if (!IsLoaded) StopTracking();
    }

    private void TrackMusic()
    {
        StopTracking();
        if (IsLoaded && Music is { } music)
            _subscription = App.Services?.GetService<MqaBadgeService>()?.Track(music);
    }

    private void StopTracking()
    {
        _subscription?.Dispose();
        _subscription = null;
    }

    private string QualityBadge(string? extension, string? codec, int encoding, int sampleRate, int bitDepth, int channels, bool isMqa)
        => isMqa ? "MQA"
            : SourceAudioFormat.QualityBadge(extension, codec, encoding, sampleRate, bitDepth, channels);

    private string? QualityToolTip(string quality) => quality == "MQA" ? null : QualityLabel(quality);

    private string QualityLabel(string quality) => quality switch
    {
        "MQA" => "MQA",
        "CD" => ToolUtils.GetString("AudioQualityBadgeCd"),
        "HR" => ToolUtils.GetString("AudioQualityBadgeHr"),
        "SQ" => ToolUtils.GetString("AudioQualityBadgeSq"),
        "DSD" => ToolUtils.GetString("AudioQualityBadgeDsd"),
        _ => ""
    };

    private Visibility QualityVisibility(string quality)
        => !string.IsNullOrEmpty(quality) ? Visibility.Visible : Visibility.Collapsed;
}
