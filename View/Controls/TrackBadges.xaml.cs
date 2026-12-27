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
    private long _visibilityToken;
    private bool _visibilityRegistered;

    public TrackBadges()
    {
        InitializeComponent();
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
    }

    internal void ReleaseTextLayout() => ListTextLayout.Clear(QualityText);

    private void OnLoaded(object sender, RoutedEventArgs args)
    {
        // 快速重挂时旧 Unloaded 可能在新 Loading 初始化绑定之后才到达。
        Bindings.Initialize();
        if (!_visibilityRegistered)
        {
            _visibilityToken = RegisterPropertyChangedCallback(VisibilityProperty, OnVisibilityChanged);
            _visibilityRegistered = true;
        }
        TrackMusic();
    }

    private void OnVisibilityChanged(DependencyObject sender, DependencyProperty dp) => TrackMusic();

    private void OnUnloaded(object sender, RoutedEventArgs args)
    {
        // 快速重挂时旧 Unloaded 可能晚于新 Loaded 到达。
        if (IsLoaded && DispatcherQueue.TryEnqueue(CheckUnloaded)) return;
        DetachTracking();
    }

    private void CheckUnloaded()
    {
        if (!IsLoaded) DetachTracking();
    }

    private void DetachTracking()
    {
        if (_visibilityRegistered)
        {
            UnregisterPropertyChangedCallback(VisibilityProperty, _visibilityToken);
            _visibilityRegistered = false;
        }
        StopTracking();
        // 曲目的 PropertyChanged 会通过生成的绑定跟踪器保留 QualityText。
        Bindings.StopTracking();
    }

    private void TrackMusic()
    {
        StopTracking();
        if (IsLoaded && Visibility == Visibility.Visible && Music is { } music)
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
