using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using AnimatedWin2dControls.Controls;
using BassPlayerIpc.Shared;
using static WinUIMusicPlayer.Services.Automation.SettingsJson;

namespace WinUIMusicPlayer.Services.Automation;

internal sealed record SettingDefinition(string Key, string Property, string Type, JsonElement DefaultValue,
    double? Min = null, double? Max = null, string[]? AllowedValues = null, int[]? AllowedInts = null,
    double[]? AllowedNumbers = null, bool RestartRequired = false, bool Licensed = false)
{
    internal string Category { get; } = Key[..Key.IndexOf('.')];
    internal bool Writable => Key is "general.defaultEntry" or "general.defaultPlayList";

    internal SettingItem Describe(JsonElement value, bool? restricted, bool details, string? unavailable = null) =>
        new(Key, Category, Type, value, DefaultValue, Min, Max, AllowedValues, AllowedInts, AllowedNumbers,
            RestartRequired ? true : details ? false : null, restricted == true ? true : details ? restricted : null,
            details ? Property.Length > 0 : null, details ? Writable : null, details ?
                !Licensed ? "not_required" : restricted switch { true => "restricted", false => "available", _ => "unknown" } : null,
            unavailable);
}

// 同一白名单用于 UI 实时设置、静态约束和保存值投影。Property 仅由程序决定，不接受用户提供路径。
internal static class SettingsSchema
{
    internal static readonly string[] DefaultEntries = ["Home", "AddFolder", "MusicBrowse", "Folders", "PlayLists", "Stats"];
    internal static readonly string[] DefaultPlayLists = ["song", "album", "artist", "favourite"];
    internal static readonly string[] Languages = ["system", "zh-CN", "en", "de", "es", "ja", "ru", "tr"];
    internal static readonly string[] Themes = ["Default", "Dark", "Light"];
    internal static readonly string[] Backdrops = ["TransparentTint", "Mica", "Acrylic", "TransparentAcrylic", "CustomAcrylicStyle"];
    internal static readonly string[] BackgroundShaders = ["FluidBackground", "PS3XMB", "RotatingMesh", "LiquidFlow", "WavyBackground"];
    internal static readonly string[] PaletteAlgorithms = ["KMeansPP", "OctTree"];
    internal static readonly string[] Alignments = ["Left", "Center", "Right"];
    internal static readonly string[] TextEffects =
    [
        "TextDefaultEffect", "TextFadeEffect", "TextWipeEffect", "TextBlurEffect",
        "TextElasticEffect", "TextMotionBlurEffect", "TextPivotEffect", "TextZoomEffect"
    ];
    internal static readonly string[] SpectrumPlacements = ["Top", "Bottom", "AroundArtwork"];
    internal static readonly string[] SpectrumStyles = ["Curve", "Bars"];
    internal static readonly string[] SpectrumColorModes = ["AdaptiveColor", "AdaptiveGray", "Custom"];
    internal static readonly string[] WordByWordModes = ["Auto", "Never", "Always"];
    internal static readonly string[] EasingTypes =
    [
        "Linear", "SmoothStep", "Sine", "Quad", "Cubic", "Quart", "Quint",
        "Expo", "Circle", "Back", "Elastic", "Bounce", "FlowWave"
    ];
    internal static readonly string[] EaseModes = ["In", "Out", "InOut", "Continuous", "FlowWave"];
    internal static readonly string[] DesktopModes = ["Floating", "Taskbar"];
    internal static readonly string[] SpectralModes = ["Off", "LossyOnly", "LossyAndLowRateLossless"];
    internal static readonly string[] TransitionStyles = ["Gapless", "Crossfade", "Smart"];
    internal static readonly string[] ResampleModes = ["Source", "Fixed", "IntegerMultiple", "DownsampleAboveLimit"];
    internal static readonly string[] SceneEqualizers = ["Personal", "ConcertHall", "ClearVocals", "WarmBass", "Radio", "Club", "Bright"];
    internal static readonly int[] FontWeights = [400, 500, 600, 700];
    internal static readonly int[] DsdPcmRates = [44100, 88200, 176400, 352800];
    internal static readonly int[] ResampleTargetRates = [44100, 48000, 88200, 96000, 176400, 192000, 352800, 384000, 705600, 768000];
    internal static readonly double[] FrameRateOptions = [60, 72, 80, 90, 120, 144, 160, 165, 180, 240, 280, 320, 360, 480];

    internal static readonly SettingDefinition[] All =
    [
        new("general.defaultEntry", "DefualtEntry", "enum", ToElement("Home"), AllowedValues: DefaultEntries),
        new("general.defaultPlayList", "DefualtPlayList", "enum", ToElement("song"), AllowedValues: DefaultPlayLists),
        new("general.isFolderWatchEnabled", "IsFolderWatchEnabled", "bool", ToElement(true)),
        new("general.artistSplitSymbols", "ArtistSplitSymbols", "string", ToElement(", ; / 、 & feat. :")),
        new("general.isAutoCoverEnabled", "IsAutoCoverEnabled", "bool", ToElement(true)),
        new("general.isAutoArtistImageEnabled", "IsAutoArtistImageEnabled", "bool", ToElement(true)),
        new("general.isRunningBackend", "IsRunningBackend", "bool", ToElement(true)),
        new("general.enableGlobalHotKey", "EnableGlobalHotKey", "bool", ToElement(false)),
        new("general.language", "", "enum", ToElement("system"), AllowedValues: Languages, RestartRequired: true),
        new("appearance.theme", "AppTheme", "enum", ToElement("Default"), AllowedValues: Themes),
        new("appearance.backdrop", "AppStyle", "enum", ToElement("TransparentAcrylic"), AllowedValues: Backdrops),
        new("appearance.isUpdateBackdrop", "IsUpdateBackDrop", "bool", ToElement(false)),
        new("appearance.customOpacity", "CustomAcrylicOpacity", "number", ToElement(50), 0, 100),
        new("appearance.customColor", "CustomColorArgb", "color", ToElement("#FF808080")),
        new("appearance.windowBackgroundBlur", "WindowBackgroundBlurAmount", "number", ToElement(20), 0, 100),
        new("appearance.applicationFont", "ApplicationFont", "font", ToElement("Segoe UI")),
        new("appearance.useImageDominantTheme", "UseImageDominantTheme", "bool", ToElement(false)),
        new("appearance.isFluidBackgroundEnabled", "IsFluidBackgroundEnabled", "bool", ToElement(true)),
        new("appearance.backgroundShader", "BackgroundShader", "enum", ToElement("FluidBackground"), AllowedValues: BackgroundShaders),
        new("appearance.paletteAlgorithm", "PaletteAlgorithm", "enum", ToElement("KMeansPP"), AllowedValues: PaletteAlgorithms),
        new("appearance.enableLightWave", "EnableLightWave", "bool", ToElement(true)),
        new("appearance.isFogEffectEnabled", "IsFogEffectEnabled", "bool", ToElement(false)),
        new("appearance.isSnowEffectEnabled", "IsSnowEffectEnabled", "bool", ToElement(false)),
        new("appearance.isRaindropEffectEnabled", "IsRaindropEffectEnabled", "bool", ToElement(false)),
        new("appearance.playbackHdrEnabled", "PlaybackHdrEnabled", "bool", ToElement(false)),
        new("appearance.playbackHdrReferenceWhiteNits", "PlaybackHdrReferenceWhiteNits", "number", ToElement(300), 80, 1000),
        new("appearance.playbackHdrPeakNits", "PlaybackHdrPeakNits", "number", ToElement(600), 80, 4000),
        new("appearance.coverSize", "CoverSize", "int", ToElement(150), 0, 2048),
        new("appearance.isMusicInfoVisible", "IsMusicInfoVisible", "bool", ToElement(true)),
        new("appearance.playingDetailAlignment", "PlayingDetailAlignment", "enum", ToElement("Left"), AllowedValues: Alignments),
        new("appearance.usePlayingDetailAlignmentInPortrait", "UsePlayingDetailAlignmentInPortrait", "bool", ToElement(false)),
        new("appearance.textEffect", "Win2dTextEffectType", "enum", ToElement("TextDefaultEffect"), AllowedValues: TextEffects),
        new("appearance.isCustomAppSize", "IsCustomAppSize", "bool", ToElement(false)),
        new("appearance.appWidth", "AppWidth", "int", ToElement(1280), 640, 7680),
        new("appearance.appHeight", "AppHeight", "int", ToElement(810), 480, 4320),
        new("appearance.spectrum.enabled", "PlaybackSpectrum.Enabled", "bool", ToElement(false)),
        new("appearance.spectrum.placement", "PlaybackSpectrum.Placement", "enum", ToElement("Bottom"), AllowedValues: SpectrumPlacements),
        new("appearance.spectrum.style", "PlaybackSpectrum.Style", "enum", ToElement("Curve"), AllowedValues: SpectrumStyles),
        new("appearance.spectrum.colorMode", "PlaybackSpectrum.ColorMode", "enum", ToElement("AdaptiveGray"), AllowedValues: SpectrumColorModes),
        new("appearance.spectrum.customColor", "PlaybackSpectrum.CustomArgb", "color", ToElement("#FFFFFFFF")),
        new("appearance.spectrum.opacity", "PlaybackSpectrum.Opacity", "int", ToElement(50), 0, 100),
        new("appearance.spectrum.count", "PlaybackSpectrum.Count", "int", ToElement(32), 1, PlaybackSpectrumOptions.MaximumCount),
        new("appearance.spectrum.sensitivity", "PlaybackSpectrum.Sensitivity", "int", ToElement(100), 50, 500),
        new("appearance.spectrum.delayMs", "PlaybackSpectrum.DelayMs", "int", ToElement(0), 0, PlaybackSpectrumOptions.MaximumDelayMs),
        new("appearance.spectrum.breathing", "PlaybackSpectrum.Breathing", "bool", ToElement(false)),
        new("appearance.spectrum.breathingIntensity", "PlaybackSpectrum.BreathingIntensity", "int", ToElement(80), 0, 200),
        new("appearance.spectrum.glow", "PlaybackSpectrum.Glow", "bool", ToElement(true)),
        new("lyrics.isAutoEnabled", "IsAutoLyricsEnabled", "bool", ToElement(true)),
        new("lyrics.autoSeparateTranslation", "AutoSeparateLyricTranslation", "bool", ToElement(true)),
        new("lyrics.showTranslation", "IsLyricsTranslationEnabled", "bool", ToElement(true)),
        new("lyrics.showPronunciation", "IsLyricsPronunciationEnabled", "bool", ToElement(true)),
        new("lyrics.pronunciationMandarin", "IsMandarinPronunciationEnabled", "bool", ToElement(true)),
        new("lyrics.pronunciationCantonese", "IsCantonesePronunciationEnabled", "bool", ToElement(true)),
        new("lyrics.pronunciationJapanese", "IsJapanesePronunciationEnabled", "bool", ToElement(true)),
        new("lyrics.pronunciationKorean", "IsKoreanPronunciationEnabled", "bool", ToElement(true)),
        new("lyrics.localFormatOrder", "LocalLyricsFormatOrder", "string", ToElement("krc,qrc,lrc,ttml")),
        new("lyrics.sourceOrder", "LyricsSourceOrder", "string", ToElement("file,database,online,feiniu")),
        new("lyrics.useIndependentFont", "UseIndependentLyricsFont", "bool", ToElement(false)),
        new("lyrics.fontFamily", "GlobalFont", "font", ToElement("Segoe UI")),
        new("lyrics.isGlobalFontSizeEnabled", "IsGlobalFontSizeEnabled", "bool", ToElement(false)),
        new("lyrics.globalFontSize", "GlobalFontSize", "number", ToElement(32), 8, 200),
        new("lyrics.fontWeight", "LyricsFontWeight", "int", ToElement(700), AllowedInts: FontWeights),
        new("lyrics.alignment", "LyricsAlignment", "enum", ToElement("Left"), AllowedValues: Alignments),
        new("lyrics.margin", "LyricsMargin", "int", ToElement(20), 0, 400),
        new("lyrics.isCustomColorEnabled", "IsCustomLyricsColorEnabled", "bool", ToElement(false)),
        new("lyrics.customColor", "LyricsCustomColorRgb", "color", ToElement("#FFFFFF")),
        new("lyrics.wordByWordEffectMode", "WordByWordEffectMode", "enum", ToElement("Auto"), AllowedValues: WordByWordModes),
        new("lyrics.edgeFeatheringEnabled", "IsLyricsEdgeFeatheringEffectEnabled", "bool", ToElement(true)),
        new("lyrics.fanEnabled", "IsFanLyricsEnabled", "bool", ToElement(false)),
        new("lyrics.fanAngle", "FanLyricsAngle", "int", ToElement(30), -90, 90),
        new("lyrics.is3dEnabled", "Is3DLyricsEnabled", "bool", ToElement(false)),
        new("lyrics.isAuto3dEnabled", "IsAuto3DLyricsEnabled", "bool", ToElement(false)),
        new("lyrics.angle3dX", "Lyrics3DXAngle", "int", ToElement(0), -90, 90),
        new("lyrics.angle3dY", "Lyrics3DYAngle", "int", ToElement(0), -90, 90),
        new("lyrics.angle3dZ", "Lyrics3DZAngle", "int", ToElement(0), -90, 90),
        new("lyrics.depth3d", "Lyrics3DDepth", "int", ToElement(800), 100, 1000),
        new("lyrics.blurAmount", "LyricsBlurAmount", "number", ToElement(5), 0, 10),
        new("lyrics.charFloatAmount", "CharFloatAmount", "number", ToElement(5), 0, 10),
        new("lyrics.charScaleAmount", "CharScaleAmount", "number", ToElement(110), 50, 150),
        new("lyrics.glowAmount", "GlowAmount", "number", ToElement(5), 0, 10),
        new("lyrics.longSyllableThreshold", "LongSyllableThreshold", "number", ToElement(700), 400, 1000),
        new("lyrics.playingLineTopOffsetPercent", "PlayingLineTopOffsetPercent", "number", ToElement(40), 30, 70),
        new("lyrics.translatedOpacityPercent", "TranslatedOpacityPercent", "number", ToElement(60), 0, 100),
        new("lyrics.unplayedOpacityPercent", "UnplayedOpacityPercent", "number", ToElement(50), 0, 100),
        new("lyrics.targetFrameRate", "TargetFrameRate", "number", ToElement(120), AllowedNumbers: FrameRateOptions),
        new("lyrics.scrollEasingType", "ScrollEasingType", "enum", ToElement("FlowWave"), AllowedValues: EasingTypes),
        new("lyrics.scrollEasingMode", "ScrollEasingMode", "enum", ToElement("FlowWave"), AllowedValues: EaseModes),
        new("desktopLyrics.enabled", "IsDesktopLyricsEnabled", "bool", ToElement(false)),
        new("desktopLyrics.locked", "IsDesktopLyricsLocked", "bool", ToElement(false)),
        new("desktopLyrics.karaokeEnabled", "IsDesktopLyricsKaraokeEnabled", "bool", ToElement(true)),
        new("desktopLyrics.mode", "DesktopLyricsMode", "enum", ToElement("Floating"), AllowedValues: DesktopModes),
        new("desktopLyrics.autoHideFloatingOnPlayingDetail", "AutoHideDesktopLyricsFloatingOnPlayingDetail", "bool", ToElement(false)),
        new("desktopLyrics.autoHideTaskbarOnPlayingDetail", "AutoHideDesktopLyricsTaskbarOnPlayingDetail", "bool", ToElement(false)),
        new("desktopLyrics.fontSize", "DesktopLyricsFontSize", "number", ToElement(36), 10, 200),
        new("desktopLyrics.taskbarWidth", "DesktopLyricsTaskbarLyricsWidth", "int", ToElement(640), 240, 2400),
        new("desktopLyrics.useIndependentFont", "UseIndependentDesktopLyricsFont", "bool", ToElement(false)),
        new("desktopLyrics.fontFamily", "DesktopLyricsFontFamily", "font", ToElement("Segoe UI")),
        new("desktopLyrics.fontWeight", "DesktopLyricsFontWeight", "int", ToElement(400), AllowedInts: FontWeights),
        new("desktopLyrics.isCustomColorEnabled", "IsDesktopLyricsCustomColorEnabled", "bool", ToElement(false)),
        new("desktopLyrics.color", "DesktopLyricsColorRgb", "color", ToElement("#FFFFFF")),
        new("desktopLyrics.showTranslation", "IsDesktopLyricsTranslationEnabled", "bool", ToElement(true)),
        new("desktopLyrics.showPronunciation", "IsDesktopLyricsPronunciationEnabled", "bool", ToElement(true)),
        new("desktopLyrics.glowEnabled", "IsDesktopLyricsGlowEnabled", "bool", ToElement(true)),
        new("desktopLyrics.charFloatEnabled", "IsDesktopLyricsCharFloatEnabled", "bool", ToElement(true)),
        new("desktopLyrics.charScaleEnabled", "IsDesktopLyricsCharScaleEnabled", "bool", ToElement(true)),
        new("desktopLyrics.longSyllableThreshold", "DesktopLyricsLongSyllableThreshold", "number", ToElement(700), 400, 1000),
        new("desktopLyrics.glowAmount", "DesktopLyricsGlowAmount", "number", ToElement(5), 0, 10),
        new("desktopLyrics.charFloatAmount", "DesktopLyricsCharFloatAmount", "number", ToElement(5), 0, 10),
        new("desktopLyrics.charScaleAmount", "DesktopLyricsCharScaleAmount", "number", ToElement(110), 50, 150),
        new("desktopLyrics.shadowAmount", "DesktopLyricsShadowAmount", "number", ToElement(50), 0, 100),
        new("audio.latency", "Latency", "int", ToElement(300), 100, 900),
        new("audio.isFadeEnabled", "IsFadeEnabled", "bool", ToElement(false)),
        new("audio.spectralEnhancement", "SpectralEnhancement", "enum", ToElement("Off"), AllowedValues: SpectralModes),
        new("audio.mqaCoreEnabled", "MqaCoreEnabled", "bool", ToElement(false), Licensed: true),
        new("audio.dsdGain", "DsdGain", "int", ToElement(6), 0, 24),
        new("audio.dsdPcmFreq", "DsdPcmFreq", "int", ToElement(88200), AllowedInts: DsdPcmRates),
        new("audio.transitionEnabled", "Dsp.GaplessPlayback", "bool", ToElement(true)),
        new("audio.transitionStyle", "Dsp.TransitionStyle", "enum", ToElement("Gapless"), AllowedValues: TransitionStyles),
        new("audio.crossfadeMs", "Dsp.CrossfadeMilliseconds", "int", ToElement(DspSettings.DefaultCrossfadeMilliseconds), DspSettings.MinCrossfadeMilliseconds, DspSettings.MaxCrossfadeMilliseconds),
        new("dsp.enabled", "Dsp.IsEnabled", "bool", ToElement(true)),
        new("dsp.resampleMode", "Dsp.ResampleMode", "enum", ToElement("Source"), AllowedValues: ResampleModes),
        new("dsp.resampleTargetRate", "Dsp.ResampleTargetRate", "int", ToElement(192000), AllowedInts: ResampleTargetRates),
        new("dsp.truePeakLimiterEnabled", "Dsp.TruePeakLimiterEnabled", "bool", ToElement(false)),
        new("dsp.truePeakCeilingDb", "Dsp.TruePeakCeilingDb", "number", ToElement(-1), -12, 0),
        new("dsp.ditherEnabled", "Dsp.DitherEnabled", "bool", ToElement(false)),
        new("dsp.playbackRate", "Dsp.PlaybackRate", "number", ToElement(1), 0.25, 5),
        new("dsp.compressorEnabled", "Dsp.CompressorEnabled", "bool", ToElement(false)),
        new("dsp.compressorThresholdDb", "Dsp.CompressorThresholdDb", "number", ToElement(-18), -40, -3),
        new("dsp.compressorRatio", "Dsp.CompressorRatio", "number", ToElement(4), 1, 20),
        new("dsp.compressorMakeupDb", "Dsp.CompressorMakeupDb", "number", ToElement(6), 0, 18),
        new("dsp.normalizeLoudness", "Dsp.NormalizeLoudness", "bool", ToElement(false), Licensed: true),
        new("dsp.targetLufs", "Dsp.TargetLufs", "number", ToElement(-12), -24, -8, Licensed: true),
        new("dsp.autoPreamp", "Dsp.AutoPreamp", "bool", ToElement(false), Licensed: true),
        new("dsp.headroomDb", "Dsp.HeadroomDb", "number", ToElement(0), -48, 24, Licensed: true),
        new("dsp.balance", "Dsp.Balance", "number", ToElement(0), -1, 1, Licensed: true),
        new("dsp.swapChannels", "Dsp.SwapChannels", "bool", ToElement(false), Licensed: true),
        new("dsp.mono", "Dsp.Mono", "bool", ToElement(false), Licensed: true),
        new("dsp.crossfeed", "Dsp.Crossfeed", "number", ToElement(0), 0, 0.5, Licensed: true),
        new("dsp.crossfeedCutoffHz", "Dsp.CrossfeedCutoffHz", "number", ToElement(700), 200, 2000, Licensed: true),
        new("dsp.stereoWidth", "Dsp.StereoWidth", "number", ToElement(1), 0, 1.5, Licensed: true),
        new("dsp.concertHallEnabled", "Dsp.ConcertHallEnabled", "bool", ToElement(false)),
        new("dsp.sceneEqualizer", "SceneEqualizer", "enum", ToElement("Personal"), AllowedValues: SceneEqualizers),
    ];

    private static readonly Dictionary<string, SettingDefinition> Entries = All.ToDictionary(d => d.Key, StringComparer.Ordinal);

    internal static SettingDefinition Lookup(string key) =>
        Entries.TryGetValue(key, out var setting) ? setting : throw new InvalidDataException("unknown_setting");
}
