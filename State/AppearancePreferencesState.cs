using CommunityToolkit.Mvvm.ComponentModel;
using System;
using System.Collections.Generic;
using Windows.UI;
using AnimatedWin2dControls.Background;
using AnimatedWin2dControls.Controls.AnimatedLyricsLineControl.Advance;
using Microsoft.UI.Xaml;
using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.Utils;
using AnimatedWin2dControls.Controls.AnimatedTextBlock.Enums;

namespace WinUIMusicPlayer.State;

/// <summary>Appearance 领域偏好的可观察状态；不执行 I/O 或启动后台任务。</summary>
public sealed class AppearancePreferencesState : ObservableObject
{
    public string ThemeType { get; set => SetProperty(ref field, value); } = "Default";
    public bool UseImageDominantTheme { get; set => SetProperty(ref field, value); } = false;
    public bool IsFluidBackgroundEnabled { get; set => SetProperty(ref field, value); }
    public PlaybackSpectrumPreferencesState PlaybackSpectrum { get; } = new();
    public bool PlaybackHdrEnabled { get; set => SetProperty(ref field, value); }
    private double _hdrReferenceWhite = 300;
    private double _hdrPeak = 600;
    public double PlaybackHdrReferenceWhiteNits
    {
        get => _hdrReferenceWhite;
        set
        {
            double white = double.IsFinite(value) ? Math.Clamp(value, 80, 1000) : 300;
            SetHdrLuminance(white, Math.Max(white, _hdrPeak));
        }
    }
    public double PlaybackHdrPeakNits
    {
        get => _hdrPeak;
        set
        {
            double peak = double.IsFinite(value) ? Math.Clamp(value, 80, 4000) : 600;
            SetHdrLuminance(Math.Min(_hdrReferenceWhite, peak), peak);
        }
    }

    private void SetHdrLuminance(double white, double peak)
    {
        bool whiteChanged = white != _hdrReferenceWhite;
        bool peakChanged = peak != _hdrPeak;
        _hdrReferenceWhite = white;
        _hdrPeak = peak;
        if (whiteChanged) OnPropertyChanged(nameof(PlaybackHdrReferenceWhiteNits));
        if (peakChanged) OnPropertyChanged(nameof(PlaybackHdrPeakNits));
    }
    public bool IsFogEffectEnabled { get; set => SetProperty(ref field, value); }
    public bool IsSnowEffectEnabled { get; set => SetProperty(ref field, value); }
    public bool IsRaindropEffectEnabled { get; set => SetProperty(ref field, value); }
    public bool EnableLightWave { get; set => SetProperty(ref field, value); } = true;
    public EffectComboBoxItem Win2dTextEffectType { get; set => SetProperty(ref field, value); } = new EffectComboBoxItem { DisplayName = ToolUtils.GetString("TextDefaultEffect"), Value = AnimatedTextEffect.TextDefaultEffect };
    public bool IsMusicInfoVisible { get; set => SetProperty(ref field, value); } = true;
    public AnimatedWin2dControls.Impressionist.PaletteAlgorithm PaletteAlgorithm { get; set => SetProperty(ref field, value); } = AnimatedWin2dControls.Impressionist.PaletteAlgorithm.KMeansPP;
    private AnimatedWin2dControls.BackgroundShaderMode _backgroundShader = AnimatedWin2dControls.BackgroundShaderMode.FluidBackground;
    private string _backgroundShaderId = AnimatedWin2dControls.Background.BackgroundShaderId.Fluid;

    public AnimatedWin2dControls.BackgroundShaderMode BackgroundShader
    {
        get => _backgroundShader;
        set
        {
            var normalizedMode = Enum.IsDefined(value)
                ? value
                : AnimatedWin2dControls.BackgroundShaderMode.FluidBackground;
            SetProperty(ref _backgroundShader, normalizedMode);
            string mapped = AnimatedWin2dControls.Background.BackgroundShaderId.FromLegacyMode(normalizedMode);
            if (!string.Equals(_backgroundShaderId, mapped, StringComparison.OrdinalIgnoreCase))
            {
                _backgroundShaderId = mapped;
                OnPropertyChanged(nameof(BackgroundShaderId));
            }
        }
    }

    public string BackgroundShaderId
    {
        get => _backgroundShaderId;
        set
        {
            string normalized = AnimatedWin2dControls.Background.BackgroundShaderId.Normalize(value);
            if (!SetProperty(ref _backgroundShaderId, normalized))
                return;
            if (AnimatedWin2dControls.Background.BackgroundShaderId.TryToLegacyMode(normalized, out var legacy) &&
                _backgroundShader != legacy)
            {
                _backgroundShader = legacy;
                OnPropertyChanged(nameof(BackgroundShader));
            }
        }
    }

    public Dictionary<string, Dictionary<string, double>> BackgroundShaderParams { get; } = new(StringComparer.OrdinalIgnoreCase);

    public int BackgroundShaderParamsVersion { get; private set; }

    public double GetShaderParam(string shaderId, string key, double fallback)
    {
        if (BackgroundShaderParams.TryGetValue(shaderId, out var map) &&
            map.TryGetValue(key, out double val) &&
            double.IsFinite(val))
            return val;
        return fallback;
    }

    public void SetShaderParam(string shaderId, string key, double value)
    {
        if (string.IsNullOrWhiteSpace(shaderId) || string.IsNullOrWhiteSpace(key) || !double.IsFinite(value))
            return;
        if (!BackgroundShaderParams.TryGetValue(shaderId, out var map))
        {
            map = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
            BackgroundShaderParams[shaderId] = map;
        }
        if (map.TryGetValue(key, out double existing) && Math.Abs(existing - value) < 1e-9)
            return;
        map[key] = value;
        BackgroundShaderParamsVersion++;
        OnPropertyChanged(nameof(BackgroundShaderParamsVersion));
    }

    public int ResetShaderParams(string shaderId, IReadOnlyCollection<string>? keys = null)
    {
        if (string.IsNullOrWhiteSpace(shaderId) || !BackgroundShaderParams.TryGetValue(shaderId, out var map) || map.Count == 0)
            return 0;

        int removed = 0;
        if (keys is null || keys.Count == 0)
        {
            removed = map.Count;
            BackgroundShaderParams.Remove(shaderId);
        }
        else
        {
            foreach (string key in keys)
            {
                if (!string.IsNullOrWhiteSpace(key) && map.Remove(key))
                    removed++;
            }
            if (map.Count == 0)
                BackgroundShaderParams.Remove(shaderId);
        }

        if (removed > 0)
        {
            BackgroundShaderParamsVersion++;
            OnPropertyChanged(nameof(BackgroundShaderParamsVersion));
        }
        return removed;
    }

    public IReadOnlyDictionary<string, double>? GetShaderParamsSnapshot(string shaderId)
    {
        if (string.IsNullOrWhiteSpace(shaderId) || !BackgroundShaderParams.TryGetValue(shaderId, out var map) || map.Count == 0)
            return null;
        return new Dictionary<string, double>(map, StringComparer.OrdinalIgnoreCase);
    }

    public void LoadShaderParams(Dictionary<string, Dictionary<string, double>>? source)
    {
        BackgroundShaderParams.Clear();
        if (source is not null)
        {
            foreach (var (shaderId, map) in source)
            {
                if (string.IsNullOrWhiteSpace(shaderId) || map is null || map.Count == 0)
                    continue;
                BackgroundShaderParams[shaderId] = new Dictionary<string, double>(map, StringComparer.OrdinalIgnoreCase);
            }
        }
        BackgroundShaderParamsVersion++;
        OnPropertyChanged(nameof(BackgroundShaderParamsVersion));
    }

    public Dictionary<string, Dictionary<string, double>>? CloneShaderParams()
    {
        if (BackgroundShaderParams.Count == 0)
            return null;
        var clone = new Dictionary<string, Dictionary<string, double>>(BackgroundShaderParams.Count, StringComparer.OrdinalIgnoreCase);
        foreach (var (shaderId, map) in BackgroundShaderParams)
        {
            if (map.Count > 0)
                clone[shaderId] = new Dictionary<string, double>(map, StringComparer.OrdinalIgnoreCase);
        }
        return clone.Count == 0 ? null : clone;
    }
    public int CoverSize { get; set => SetProperty(ref field, value); } = 0;
    public bool IsCustomAppSize { get; set => SetProperty(ref field, value); } = false;
    public int AppWidth { get; set => SetProperty(ref field, value); } = 1440;
    public int AppHeight { get; set => SetProperty(ref field, value); } = 810;
    public string BackdropType { get; set => SetProperty(ref field, value); } = "TransparentAcrylic";
    public string WindowBackgroundImagePath { get; set => SetProperty(ref field, value ?? string.Empty); } = string.Empty;
    public double WindowBackgroundBlurAmount
    {
        get => field;
        set
        {
            if (double.IsFinite(value)) SetProperty(ref field, Math.Clamp(value, 0, 100));
        }
    } = 20;
    public bool IsDarkMode { get; set => SetProperty(ref field, value); } = false;
    public FontInfo ApplicationFontFamily
    {
        get => field;
        set
        {
            // ComboBox 更换 ItemsSource 时的临时空选择不能清除有效偏好。
            if (value is not null) SetProperty(ref field, value);
        }
    } = FontInfo.CreateDefault();
    public Color CustomColor { get; set => SetProperty(ref field, value); } = Color.FromArgb(0xFF, 0x80, 0x80, 0x80);
    public float CustomOpacity { get; set => SetProperty(ref field, value); } = 50f;
    public bool IsUpdateBackDrop { get; set => SetProperty(ref field, value); } = false;
    public TextAlignment PlayingDetailAlignment { get; set => SetProperty(ref field, value); } = TextAlignment.Left;
    public bool UsePlayingDetailAlignmentInPortrait { get; set => SetProperty(ref field, value); } = false;
    public bool IsPortraitLayout { get; set => SetProperty(ref field, value); }
}
