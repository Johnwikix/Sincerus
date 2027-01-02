using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace WinUIMusicPlayer.View.Controls
{
    public sealed partial class OutputDeviceControl : UserControl
    {
        public Visibility ActualOutputVisibility { get; set; }
        public OutputDeviceControl() => Content = new ComboBox { Header = "Device", HorizontalAlignment = HorizontalAlignment.Stretch };
        public Task RefreshDevicesAsync() => Task.CompletedTask;
    }
}

namespace WinUIMusicPlayer.Utils
{
    public static class ToolUtils
    {
        private static readonly Microsoft.Windows.ApplicationModel.Resources.ResourceLoader Loader = new();
        public static string GetString(string key) => Loader.GetString(key);
    }
    public static class BindUtils
    {
        public static string FormatF0(double x) => "0";
        public static string FormatF1(double x) => "0";
        public static string FormatMs(double x) => "0";
        public static string FormatPercent(double x) => "0";
        public static Visibility BoolToVisibilityConverter(bool x) => Visibility.Collapsed;
        public static bool BoolAndConverter(bool x, bool y) => x && y;
        public static bool BoolAndConverter(bool x, bool y, bool z) => x && y && z;
    }
}

namespace WinUIMusicPlayer.ViewModel.Controls
{
    public sealed class PlaybackTransitionsViewModel : System.ComponentModel.INotifyPropertyChanged
    {
        public event System.ComponentModel.PropertyChangedEventHandler? PropertyChanged;
        public int ModeIndex
        {
            get;
            set
            {
                if (field == value) return;
                field = value;
                PropertyChanged?.Invoke(this, new(nameof(ModeIndex)));
            }
        }
        public bool CrossfadeVisible => true;
        public double MinimumDuration => 0;
        public double MaximumDuration => 5000;
        public double DurationMilliseconds { get; set; }
        public string DurationText => "700";
    }
}

namespace WinUIMusicPlayer.ViewModel
{
    // Static values for layout only. No player, device enumeration or settings storage.
    public sealed partial class AppViewModel : System.ComponentModel.INotifyPropertyChanged
    {
        public AppViewModel ActualOutput => this;
        public AppViewModel PlaybackSpectrum => this;
        public bool IsCustomColor => false;
        public bool HasMqa => false;
        public string? AtmosCardDescription { get; set; }
        public object[]? AtmosDevices { get; set; }
        public bool AtmosPassthroughAllowed { get; set; }
        public int BackgroundShaderIndex { get; set; }
        public bool Breathing { get; set; }
        public double BreathingIntensity { get; set; }
        public bool CanEditDsdPcmSettings { get; set; }
        public double CharFloatAmount { get; set; }
        public double CharScaleAmount { get; set; }
        public int ColorMode { get; set; }
        public double Count { get; set; }
        public Windows.UI.Color CustomColor { get; set; }
        public double DelayMs { get; set; }
        public bool DsdBitstreamAllowed { get; set; }
        public string? DsdCardDescription { get; set; }
        public double DsdGain { get; set; }
        public int DsdPcmFreqIndex { get; set; }
        public object[]? DsdPcmFreqs { get; set; }
        public bool Enabled { get; set; }
        public bool ExperimentalAtmosPassthrough { get; set; }
        public bool ExperimentalSurround51 { get; set; }
        public double FanLyricsAngle { get; set; }
        public object? FontFamily { get; set; }
        public object[]? FontFamilyList { get; set; }
        public double GlobalFontSize { get; set; }
        public bool Glow { get; set; }
        public double GlowAmount { get; set; }
        public bool Is3DLyricsAdjustable { get; set; }
        public bool Is3DLyricsEnabled { get; set; }
        public bool IsAuto3DLyricsEnabled { get; set; }
        public bool IsCustomLyricsColorEnabled { get; set; }
        public bool IsDopEnabled { get; set; }
        public bool IsFadeEnabled { get; set; }
        public bool IsFanLyricsEnabled { get; set; }
        public bool IsFluidBackgroundEnabled { get; set; }
        public bool IsFogEffectEnabled { get; set; }
        public bool IsGlobalFontSizeEnabled { get; set; }
        public bool IsLyricsEdgeFeatheringEffectEnabled { get; set; }
        public bool IsMusicInfoVisible { get; set; }
        public bool IsRaindropEffectEnabled { get; set; }
        public bool IsSnowEffectEnabled { get; set; }
        public event System.ComponentModel.PropertyChangedEventHandler? PropertyChanged;
        public double Latency
        {
            get;
            set
            {
                if (field == value) return;
                field = value;
                PropertyChanged?.Invoke(this, new(nameof(Latency)));
            }
        } = 300;
        public double LongSyllableThreshold { get; set; }
        public double Lyrics3DDepth { get; set; }
        public double Lyrics3DXAngle { get; set; }
        public double Lyrics3DYAngle { get; set; }
        public double Lyrics3DZAngle { get; set; }
        public HorizontalAlignment LyricsAlignment { get; set; }
        public double LyricsBlurAmount { get; set; }
        public Windows.UI.Color LyricsCustomColor { get; set; }
        public Thickness LyricsMargin { get; set; }
        public bool MqaCoreAllowed { get; set; }
        public string? MqaCoreDescription { get; set; }
        public bool MqaCoreEnabled { get; set; }
        public double Opacity { get; set; }
        public int Placement { get; set; }
        public HorizontalAlignment PlayingDetailAlignment { get; set; }
        public double PlayingLineTopOffsetPercent { get; set; }
        public int ScrollEasingModeIndex { get; set; }
        public int ScrollEasingTypeIndex { get; set; }
        public object? SelectedAtmosDevice { get; set; }
        public double Sensitivity { get; set; }
        public int Style { get; set; }
        public bool Surround51Allowed { get; set; }
        public string? Surround51CardDescription { get; set; }
        public object? TargetFrameRate { get; set; }
        public object[]? TargetFrameRateOptions { get; set; }
        public double TranslatedOpacityPercent { get; set; }
        public double UnplayedOpacityPercent { get; set; }
        public bool UseIndependentLyricsFont { get; set; }
        public bool UsePlayingDetailAlignmentInPortrait { get; set; }
        public int WordByWordEffectModeIndex { get; set; }
    }
}
