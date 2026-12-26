using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using AnimatedWin2dControls;
using AnimatedWin2dControls.Controls;
using AnimatedWin2dControls.Controls.AnimatedLyricsLineControl.Advance;
using AnimatedWin2dControls.Controls.AnimatedTextBlock.Enums;
using AnimatedWin2dControls.Enums;
using AnimatedWin2dControls.Impressionist;
using BassPlayerIpc.Shared;
using CommunityToolkit.WinUI;
using Microsoft.Graphics.Canvas.Text;
using Microsoft.UI.Xaml;
using Windows.UI;
using WinUIMusicPlayer.DesktopLyrics;
using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.State;
using WinUIMusicPlayer.ViewModel;

namespace WinUIMusicPlayer.Services.Automation;

internal static class SettingsValueCodec
{
    private static readonly string[] LocalLyricsFormats = ["krc", "qrc", "lrc", "ttml"];
    private static readonly string[] LyricsSources = ["file", "database", "online", "feiniu"];

    internal static bool TryParseArgbHex(string? raw, out Color color)
    {
        color = default;
        if (string.IsNullOrEmpty(raw) || raw[0] != '#') return false;
        ReadOnlySpan<char> hex = raw.AsSpan(1);
        if (hex.Length == 6)
        {
            if (!uint.TryParse(hex, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out uint rgb))
                return false;
            color = Color.FromArgb(0xFF, (byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb);
            return true;
        }
        if (hex.Length == 8)
        {
            if (!uint.TryParse(hex, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out uint argb))
                return false;
            color = Color.FromArgb((byte)(argb >> 24), (byte)(argb >> 16), (byte)(argb >> 8), (byte)argb);
            return true;
        }
        return false;
    }

    internal static bool TryParseRgbHex(string? raw, out Color color)
    {
        color = default;
        if (string.IsNullOrEmpty(raw) || raw[0] != '#') return false;
        ReadOnlySpan<char> hex = raw.AsSpan(1);
        if (hex.Length == 6)
        {
            if (!uint.TryParse(hex, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out uint rgb))
                return false;
            color = Color.FromArgb(0xFF, (byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb);
            return true;
        }
        if (hex.Length == 8 && (hex[..2].Equals("FF", StringComparison.OrdinalIgnoreCase)))
        {
            if (!uint.TryParse(hex[2..], NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out uint rgb))
                return false;
            color = Color.FromArgb(0xFF, (byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb);
            return true;
        }
        return false;
    }

    internal static string FormatArgb(Color color) =>
        $"#{color.A:X2}{color.R:X2}{color.G:X2}{color.B:X2}";

    internal static string FormatArgb(uint argb) =>
        $"#{argb:X8}";

    internal static string FormatRgb(Color color) =>
        $"#{color.R:X2}{color.G:X2}{color.B:X2}";

    internal static uint ToArgb(Color color) =>
        ((uint)color.A << 24) | ((uint)color.R << 16) | ((uint)color.G << 8) | color.B;

    internal static Color FromArgb(uint argb) =>
        Color.FromArgb((byte)(argb >> 24), (byte)(argb >> 16), (byte)(argb >> 8), (byte)argb);

    internal static bool TryNormalizeLocalLyricsFormatOrder(string? raw, out string normalized) =>
        TryNormalizePermutation(raw, LocalLyricsFormats, out normalized);

    internal static bool TryNormalizeLyricsSourceOrder(string? raw, out string normalized) =>
        TryNormalizePermutation(raw, LyricsSources, out normalized);

    private static bool TryNormalizePermutation(string? raw, string[] required, out string normalized)
    {
        normalized = "";
        if (string.IsNullOrWhiteSpace(raw)) return false;
        string[] parts = raw.Split(',');
        if (parts.Length != required.Length) return false;
        var seen = new bool[required.Length];
        var result = new string[required.Length];
        for (int i = 0; i < parts.Length; i++)
        {
            string token = parts[i].Trim().TrimStart('.').ToLowerInvariant();
            int idx = Array.IndexOf(required, token);
            if (idx < 0 || seen[idx]) return false;
            seen[idx] = true;
            result[i] = required[idx];
        }
        normalized = string.Join(',', result);
        return true;
    }

    internal static bool TryReadBool(JsonElement value, out bool result)
    {
        if (value.ValueKind == JsonValueKind.True) { result = true; return true; }
        if (value.ValueKind == JsonValueKind.False) { result = false; return true; }
        result = false;
        return false;
    }

    internal static bool TryReadInt(JsonElement value, double? min, double? max, int[]? allowed, out int result)
    {
        result = 0;
        if (value.ValueKind != JsonValueKind.Number) return false;
        if (value.TryGetInt32(out int intValue))
        {
            result = intValue;
        }
        else if (value.TryGetDouble(out double d) && double.IsFinite(d) && Math.Truncate(d) == d
            && d >= int.MinValue && d <= int.MaxValue)
        {
            result = (int)d;
        }
        else
        {
            return false;
        }

        if (allowed != null) return Array.IndexOf(allowed, result) >= 0;
        if (min.HasValue && result < min.Value) return false;
        if (max.HasValue && result > max.Value) return false;
        return true;
    }

    internal static bool TryReadNumber(JsonElement value, double? min, double? max, double[]? allowed, out double result)
    {
        result = 0;
        if (value.ValueKind != JsonValueKind.Number || !value.TryGetDouble(out double d) || !double.IsFinite(d))
            return false;
        if (allowed != null)
        {
            foreach (double candidate in allowed)
            {
                if (candidate.Equals(d)) { result = candidate; return true; }
            }
            return false;
        }
        if (min.HasValue && d < min.Value) return false;
        if (max.HasValue && d > max.Value) return false;
        result = d;
        return true;
    }

    internal static bool TryReadEnum(JsonElement value, string[] allowed, out int index, out string canonical)
    {
        index = -1;
        canonical = "";
        if (value.ValueKind != JsonValueKind.String) return false;
        string? raw = value.GetString();
        if (string.IsNullOrEmpty(raw)) return false;
        for (int i = 0; i < allowed.Length; i++)
        {
            if (string.Equals(allowed[i], raw, StringComparison.OrdinalIgnoreCase))
            {
                index = i;
                canonical = allowed[i];
                return true;
            }
        }
        return false;
    }

    internal static bool TryReadString(JsonElement value, int maxLength, out string result)
    {
        result = "";
        if (value.ValueKind != JsonValueKind.String) return false;
        string? raw = value.GetString();
        if (raw == null || raw.Length > maxLength || raw.Any(char.IsControl)) return false;
        result = raw;
        return true;
    }
}

/// <summary>在线设置白名单读写服务；仅在 UI 线程读取/应用偏好并在返回前刷盘。</summary>
public sealed class SettingsAutomationService
{
    private readonly AppState _state;
    private readonly AppViewModel _appViewModel;
    private readonly SettingsViewModel _settingsViewModel;
    private readonly SettingsActions _settingsActions;
    private readonly DesktopLyricsViewModel _desktopLyrics;
    private readonly MusicDatabaseService _database;
    private readonly IpcService _ipc;
    private readonly LicenseService _license;
    // 白名单包含全部取值委托和 JSON 默认值，仅在首个设置请求进入 UI 线程后构造。
    private SettingSpec[] Specs => field ??= BuildRegistry();
    private Dictionary<string, SettingSpec> ByKey => field ??= Specs.ToDictionary(spec => spec.Key, StringComparer.Ordinal);

    private static readonly string[] DefaultEntries = ["Home", "AddFolder", "MusicBrowse", "Folders", "PlayLists", "Stats"];
    private static readonly string[] DefaultPlayLists = ["song", "album", "artist", "favourite"];
    private static readonly string[] Languages = ["system", "zh-CN", "en", "de", "es", "ja", "ru", "tr"];
    private static readonly string[] Themes = ["Default", "Dark", "Light"];
    private static readonly string[] Backdrops = ["TransparentTint", "Mica", "Acrylic", "TransparentAcrylic", "CustomAcrylicStyle"];
    private static readonly string[] BackgroundShaders = ["FluidBackground", "PS3XMB", "RotatingMesh", "LiquidFlow", "WavyBackground"];
    private static readonly BackgroundShaderMode[] BackgroundShaderModes =
    [
        BackgroundShaderMode.FluidBackground,
        BackgroundShaderMode.PS3XMB,
        BackgroundShaderMode.RotatingMesh,
        BackgroundShaderMode.LiquidFlow,
        BackgroundShaderMode.WavyBackground
    ];
    private static readonly string[] PaletteAlgorithms = ["KMeansPP", "OctTree"];
    private static readonly string[] Alignments = ["Left", "Center", "Right"];
    private static readonly string[] TextEffects =
    [
        "TextDefaultEffect", "TextFadeEffect", "TextWipeEffect", "TextBlurEffect",
        "TextElasticEffect", "TextMotionBlurEffect", "TextPivotEffect", "TextZoomEffect"
    ];
    private static readonly string[] SpectrumPlacements = ["Top", "Bottom", "AroundArtwork"];
    private static readonly string[] SpectrumStyles = ["Curve", "Bars"];
    private static readonly string[] SpectrumColorModes = ["AdaptiveColor", "AdaptiveGray", "Custom"];
    private static readonly string[] WordByWordModes = ["Auto", "Never", "Always"];
    private static readonly string[] EasingTypes =
    [
        "Linear", "SmoothStep", "Sine", "Quad", "Cubic", "Quart", "Quint",
        "Expo", "Circle", "Back", "Elastic", "Bounce", "FlowWave"
    ];
    private static readonly string[] EaseModes = ["In", "Out", "InOut", "Continuous", "FlowWave"];
    private static readonly string[] DesktopModes = ["Floating", "Taskbar"];
    private static readonly string[] SpectralModes = ["Off", "LossyOnly", "LossyAndLowRateLossless"];
    private static readonly string[] TransitionStyles = ["Gapless", "Crossfade", "Smart"];
    private static readonly string[] ResampleModes = ["Source", "Fixed", "IntegerMultiple", "DownsampleAboveLimit"];
    private static readonly string[] SceneEqualizers = ["Personal", "ConcertHall", "ClearVocals", "WarmBass", "Radio", "Club", "Bright"];
    private static readonly int[] FontWeights = [400, 500, 600, 700];
    private static readonly int[] DsdPcmRates = [44100, 88200, 176400, 352800];
    private static readonly int[] ResampleTargetRates = [44100, 48000, 88200, 96000, 176400, 192000, 352800, 384000, 705600, 768000];
    private static readonly double[] FrameRateOptions = [60, 72, 80, 90, 120, 144, 160, 165, 180, 240, 280, 320, 360, 480];

    [Flags]
    private enum ApplyFlags
    {
        None = 0,
        DspSettingsChanged = 1 << 0,
        SceneEqualizerChanged = 1 << 1,
        SpectrumChanged = 1 << 2,
        OutputSettingsChanged = 1 << 3,
        DesktopLyricsStyleChanged = 1 << 4
    }

    private sealed class ApplyBatch
    {
        internal DspSettings Dsp;
        internal DspSettings OriginalDsp;
        internal PlaybackSpectrumOptions Spectrum;
        internal ApplyFlags Flags;
    }

    private sealed class SettingSpec
    {
        internal required string Key { get; init; }
        internal required string Category { get; init; }
        internal required string Type { get; init; }
        internal required Func<JsonElement> Read { get; init; }
        internal required JsonElement DefaultValue { get; init; }
        internal required Func<JsonElement, object> Parse { get; init; }
        internal required Func<object, JsonElement> Format { get; init; }
        internal required Action<ApplyBatch, object> Apply { get; init; }
        internal double? Min { get; init; }
        internal double? Max { get; init; }
        internal string[]? AllowedValues { get; init; }
        internal int[]? AllowedInts { get; init; }
        internal double[]? AllowedNumbers { get; init; }
        internal bool RestartRequired { get; init; }
        internal LicenseFeature License { get; init; }
        internal bool SkipFlush { get; init; }
        internal bool IsHdrWhite { get; init; }
        internal bool IsHdrPeak { get; init; }
    }

    public SettingsAutomationService(
        AppState state,
        AppViewModel appViewModel,
        SettingsViewModel settingsViewModel,
        SettingsActions settingsActions,
        DesktopLyricsViewModel desktopLyrics,
        MusicDatabaseService database,
        IpcService ipc,
        LicenseService license)
    {
        _state = state;
        _appViewModel = appViewModel;
        _settingsViewModel = settingsViewModel;
        _settingsActions = settingsActions;
        _desktopLyrics = desktopLyrics;
        _database = database;
        _ipc = ipc;
        _license = license;
    }

    internal async Task<Reply> ExecuteAsync(SettingsCommand command, CancellationToken token)
    {
        var dispatcher = App.MainWindow?.DispatcherQueue;
        if (dispatcher is null || !_state.Lifecycle.IsReady || _state.Lifecycle.Phase == AppPhase.Stopping)
            throw new InvalidDataException("not_ready");

        if (command.Action == "list")
        {
            var items = await dispatcher.EnqueueAsync(() =>
            {
                token.ThrowIfCancellationRequested();
                EnsureReady();
                return ListItems(command.Category);
            }).ConfigureAwait(false);
            return new("ok", Settings: new("list", Items: items));
        }

        if (command.Action == "get")
        {
            var items = await dispatcher.EnqueueAsync(() =>
            {
                token.ThrowIfCancellationRequested();
                EnsureReady();
                var list = new List<SettingItem>(command.Keys!.Length);
                foreach (string key in command.Keys)
                {
                    if (!ByKey.TryGetValue(key, out var spec))
                        throw new InvalidDataException("unknown_setting");
                    list.Add(CreateItem(spec));
                }
                return list;
            }).ConfigureAwait(false);
            return new("ok", Settings: new("get", Items: items));
        }

        bool dryRun = command.DryRun == true;
        var (changes, needsFlush, languageChanged) = await dispatcher.EnqueueAsync(() =>
        {
            token.ThrowIfCancellationRequested();
            EnsureReady();
            return ApplyMutations(command, dryRun);
        }).ConfigureAwait(false);

        // UI 状态已修改后不能取消刷盘，确保内存与磁盘保持一致。
        if (!dryRun && needsFlush)
            await _database.FlushSettingsAsync().ConfigureAwait(false);

        return new("ok", Settings: new(
            command.Action,
            DryRun: dryRun,
            Changes: changes,
            Persisted: !dryRun && (needsFlush || languageChanged)));
    }

    private void EnsureReady()
    {
        if (!_state.Lifecycle.IsReady || _state.Lifecycle.Phase == AppPhase.Stopping)
            throw new InvalidDataException("not_ready");
    }

    private List<SettingItem> ListItems(string? category)
    {
        var items = new List<SettingItem>();
        foreach (var spec in Specs)
        {
            if (category != null && !string.Equals(spec.Category, category, StringComparison.Ordinal))
                continue;
            items.Add(CreateItem(spec));
        }
        return items;
    }

    private SettingItem CreateItem(SettingSpec spec)
    {
        bool restricted = spec.License != LicenseFeature.None && _license.IsFeatureRestricted(spec.License);
        return new(
            spec.Key,
            spec.Category,
            spec.Type,
            spec.Read(),
            spec.DefaultValue,
            spec.Min,
            spec.Max,
            spec.AllowedValues,
            spec.AllowedInts,
            spec.AllowedNumbers,
            spec.RestartRequired ? true : null,
            restricted ? true : null);
    }

    private (List<SettingChange> Changes, bool NeedsFlush, bool LanguageChanged) ApplyMutations(SettingsCommand command, bool dryRun)
    {
        var plan = new List<(SettingSpec Spec, object Parsed, JsonElement Before, JsonElement PlannedAfter)>();
        if (command.Action == "set")
        {
            foreach (var (key, rawValue) in command.Values!)
            {
                if (!ByKey.TryGetValue(key, out var spec))
                    throw new InvalidDataException("unknown_setting");
                if (spec.License != LicenseFeature.None && _license.IsFeatureRestricted(spec.License))
                    throw new InvalidDataException("license_required");
                object parsed = spec.Parse(rawValue);
                plan.Add((spec, parsed, spec.Read(), spec.Format(parsed)));
            }
        }
        else if (command.Keys != null)
        {
            foreach (string key in command.Keys)
            {
                if (!ByKey.TryGetValue(key, out var spec))
                    throw new InvalidDataException("unknown_setting");
                if (spec.License != LicenseFeature.None && _license.IsFeatureRestricted(spec.License))
                    throw new InvalidDataException("license_required");
                object parsed = spec.Parse(spec.DefaultValue);
                plan.Add((spec, parsed, spec.Read(), spec.Format(parsed)));
            }
        }
        else
        {
            foreach (var spec in Specs)
            {
                if (!string.Equals(spec.Category, command.Category, StringComparison.Ordinal))
                    continue;
                if (spec.License != LicenseFeature.None && _license.IsFeatureRestricted(spec.License))
                    continue;
                object parsed = spec.Parse(spec.DefaultValue);
                plan.Add((spec, parsed, spec.Read(), spec.Format(parsed)));
            }
        }

        if (dryRun)
        {
            double simWhite = _state.Preferences.PlaybackHdrReferenceWhiteNits;
            double simPeak = _state.Preferences.PlaybackHdrPeakNits;
            var preview = new List<SettingChange>(plan.Count);
            for (int i = 0; i < plan.Count; i++)
            {
                var (spec, parsed, before, plannedAfter) = plan[i];
                if (spec.IsHdrWhite)
                {
                    simWhite = Math.Clamp((double)parsed, 80, 1000);
                    simPeak = Math.Max(simWhite, simPeak);
                }
                else if (spec.IsHdrPeak)
                {
                    simPeak = Math.Clamp((double)parsed, 80, 4000);
                    simWhite = Math.Min(simWhite, simPeak);
                }
                preview.Add(new(
                    spec.Key,
                    before,
                    plannedAfter,
                    !SettingsJson.ElementsEqual(before, plannedAfter),
                    spec.RestartRequired ? true : null));
            }
            for (int idx = 0; idx < plan.Count; idx++)
            {
                var (spec, _, before, _) = plan[idx];
                if (!spec.IsHdrWhite && !spec.IsHdrPeak) continue;
                JsonElement effective = SettingsJson.ToElement(spec.IsHdrWhite ? simWhite : simPeak);
                preview[idx] = new(
                    spec.Key,
                    before,
                    effective,
                    !SettingsJson.ElementsEqual(before, effective),
                    spec.RestartRequired ? true : null);
            }
            return (preview, false, false);
        }

        var originalDsp = AppSettings.Dsp;
        var batch = new ApplyBatch
        {
            OriginalDsp = originalDsp,
            Dsp = originalDsp,
            Spectrum = _state.Preferences.Appearance.PlaybackSpectrum.Options
        };

        foreach (var (spec, parsed, before, plannedAfter) in plan)
        {
            // 相同的输出设置不应重启设备。HDR 两个值互相约束，按请求顺序应用。
            if (spec.IsHdrWhite || spec.IsHdrPeak || !SettingsJson.ElementsEqual(before, plannedAfter))
                spec.Apply(batch, parsed);
        }

        if ((batch.Flags & ApplyFlags.SpectrumChanged) != 0)
            _state.Preferences.Appearance.PlaybackSpectrum.Options = batch.Spectrum.Normalize();

        if ((batch.Flags & ApplyFlags.DspSettingsChanged) != 0)
        {
            var sanitized = batch.Dsp.Sanitize();
            var finalDsp = LicensePolicy.PreserveRestrictedPreferences(sanitized, batch.OriginalDsp, _license.RestrictedFeatures);
            AppSettings.Dsp = finalDsp;
        }

        if ((batch.Flags & (ApplyFlags.DspSettingsChanged | ApplyFlags.SceneEqualizerChanged)) != 0)
        {
            _ipc.UpdateDsp();
            AppSettings.NotifyExternalDspSettingsChanged();
        }

        if ((batch.Flags & ApplyFlags.OutputSettingsChanged) != 0)
            AppSettings.OnOutputSettingsUpdated();

        if ((batch.Flags & ApplyFlags.DesktopLyricsStyleChanged) != 0)
            _desktopLyrics.RefreshStyleFromSettings();

        var changes = new List<SettingChange>(plan.Count);
        bool anyNonLanguageChanged = false;
        bool languageChanged = false;
        foreach (var (spec, _, before, _) in plan)
        {
            JsonElement after = spec.Read();
            bool changed = !SettingsJson.ElementsEqual(before, after);
            if (changed)
            {
                if (spec.SkipFlush) languageChanged = true;
                else anyNonLanguageChanged = true;
            }
            changes.Add(new(spec.Key, before, after, changed, spec.RestartRequired ? true : null));
        }

        return (changes, anyNonLanguageChanged, languageChanged);
    }

    private static InvalidDataException Invalid() => new("invalid_arguments");

    private FontInfo ResolveFontOrThrow(string name)
    {
        var list = _appViewModel.FontFamilyList;
        if (list is { Count: > 0 })
        {
            foreach (var font in list)
            {
                if (string.Equals(font.Name, name, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(font.DisplayName, name, StringComparison.OrdinalIgnoreCase))
                    return font;
            }
            throw Invalid();
        }
        if (string.Equals(name, "Segoe UI", StringComparison.OrdinalIgnoreCase))
            return FontInfo.CreateDefault();
        throw Invalid();
    }

    private EffectComboBoxItem ResolveTextEffectOrThrow(AnimatedTextEffect effect)
    {
        foreach (var item in _appViewModel.TextEffectItems)
            if (item.Value == effect) return item;
        throw Invalid();
    }

    private static SettingSpec Bool(string key, string category, bool defaultValue,
        Func<bool> read, Action<ApplyBatch, bool> apply, LicenseFeature license = LicenseFeature.None) => new()
    {
        Key = key,
        Category = category,
        Type = "bool",
        DefaultValue = SettingsJson.ToElement(defaultValue),
        Read = () => SettingsJson.ToElement(read()),
        Parse = raw => SettingsValueCodec.TryReadBool(raw, out bool value) ? value : throw Invalid(),
        Format = obj => SettingsJson.ToElement((bool)obj),
        Apply = (batch, obj) => apply(batch, (bool)obj),
        License = license
    };

    private static SettingSpec Int(string key, string category, int defaultValue,
        double? min, double? max, int[]? allowed,
        Func<int> read, Action<ApplyBatch, int> apply, LicenseFeature license = LicenseFeature.None) => new()
    {
        Key = key,
        Category = category,
        Type = "int",
        Min = min,
        Max = max,
        AllowedInts = allowed,
        DefaultValue = SettingsJson.ToElement(defaultValue),
        Read = () => SettingsJson.ToElement(read()),
        Parse = raw => SettingsValueCodec.TryReadInt(raw, min, max, allowed, out int value) ? value : throw Invalid(),
        Format = obj => SettingsJson.ToElement((int)obj),
        Apply = (batch, obj) => apply(batch, (int)obj),
        License = license
    };

    private static SettingSpec Number(string key, string category, double defaultValue,
        double? min, double? max, double[]? allowed,
        Func<double> read, Action<ApplyBatch, double> apply,
        LicenseFeature license = LicenseFeature.None, bool isHdrWhite = false, bool isHdrPeak = false) => new()
    {
        Key = key,
        Category = category,
        Type = "number",
        Min = min,
        Max = max,
        AllowedNumbers = allowed,
        DefaultValue = SettingsJson.ToElement(defaultValue),
        Read = () => SettingsJson.ToElement(read()),
        Parse = raw => SettingsValueCodec.TryReadNumber(raw, min, max, allowed, out double value) ? value : throw Invalid(),
        Format = obj => SettingsJson.ToElement((double)obj),
        Apply = (batch, obj) => apply(batch, (double)obj),
        License = license,
        IsHdrWhite = isHdrWhite,
        IsHdrPeak = isHdrPeak
    };

    private static SettingSpec EnumSpec(string key, string category, string[] allowed, string defaultValue,
        Func<string> read, Action<ApplyBatch, int, string> apply,
        bool restartRequired = false, bool skipFlush = false, LicenseFeature license = LicenseFeature.None) => new()
    {
        Key = key,
        Category = category,
        Type = "enum",
        AllowedValues = allowed,
        DefaultValue = SettingsJson.ToElement(defaultValue),
        Read = () => SettingsJson.ToElement(read()),
        Parse = raw => SettingsValueCodec.TryReadEnum(raw, allowed, out int index, out string canonical)
            ? (index, canonical)
            : throw Invalid(),
        Format = obj => SettingsJson.ToElement(((ValueTuple<int, string>)obj).Item2),
        Apply = (batch, obj) =>
        {
            var (index, canonical) = (ValueTuple<int, string>)obj;
            apply(batch, index, canonical);
        },
        RestartRequired = restartRequired,
        SkipFlush = skipFlush,
        License = license
    };

    private static SettingSpec ArgbColor(string key, string category, string defaultValue,
        Func<string> read, Action<ApplyBatch, Color> apply) => new()
    {
        Key = key,
        Category = category,
        Type = "color",
        DefaultValue = SettingsJson.ToElement(defaultValue),
        Read = () => SettingsJson.ToElement(read()),
        Parse = raw => SettingsValueCodec.TryReadString(raw, 16, out string s) && SettingsValueCodec.TryParseArgbHex(s, out Color c)
            ? c
            : throw Invalid(),
        Format = obj => SettingsJson.ToElement(SettingsValueCodec.FormatArgb((Color)obj)),
        Apply = (batch, obj) => apply(batch, (Color)obj)
    };

    private static SettingSpec RgbColor(string key, string category, string defaultValue,
        Func<string> read, Action<ApplyBatch, Color> apply) => new()
    {
        Key = key,
        Category = category,
        Type = "color",
        DefaultValue = SettingsJson.ToElement(defaultValue),
        Read = () => SettingsJson.ToElement(read()),
        Parse = raw => SettingsValueCodec.TryReadString(raw, 16, out string s) && SettingsValueCodec.TryParseRgbHex(s, out Color c)
            ? c
            : throw Invalid(),
        Format = obj => SettingsJson.ToElement(SettingsValueCodec.FormatRgb((Color)obj)),
        Apply = (batch, obj) => apply(batch, (Color)obj)
    };

    private static SettingSpec StringSpec(string key, string category, string defaultValue, int maxLength,
        Func<string> read, Func<string, string> normalize, Action<ApplyBatch, string> apply) => new()
    {
        Key = key,
        Category = category,
        Type = "string",
        DefaultValue = SettingsJson.ToElement(defaultValue),
        Read = () => SettingsJson.ToElement(read()),
        Parse = raw => SettingsValueCodec.TryReadString(raw, maxLength, out string s) ? normalize(s) : throw Invalid(),
        Format = obj => SettingsJson.ToElement((string)obj),
        Apply = (batch, obj) => apply(batch, (string)obj)
    };

    private SettingSpec FontSpec(string key, string category, Func<FontInfo> read, Action<ApplyBatch, FontInfo> apply) => new()
    {
        Key = key,
        Category = category,
        Type = "font",
        DefaultValue = SettingsJson.ToElement("Segoe UI"),
        Read = () => SettingsJson.ToElement(read()?.Name ?? "Segoe UI"),
        Parse = raw => SettingsValueCodec.TryReadString(raw, 128, out string s) && !string.IsNullOrWhiteSpace(s)
            ? ResolveFontOrThrow(s.Trim())
            : throw Invalid(),
        Format = obj => SettingsJson.ToElement(((FontInfo)obj).Name),
        Apply = (batch, obj) => apply(batch, (FontInfo)obj)
    };

    private static SettingSpec DspBool(string key, string category, bool defaultValue,
        Func<DspSettings, bool> read, Func<DspSettings, bool, DspSettings> update,
        LicenseFeature license = LicenseFeature.None) =>
        Bool(key, category, defaultValue,
            () => read(AppSettings.Dsp),
            (batch, v) =>
            {
                batch.Dsp = update(batch.Dsp, v);
                batch.Flags |= ApplyFlags.DspSettingsChanged;
            },
            license);

    private static SettingSpec DspInt(string key, string category, int defaultValue,
        double? min, double? max, int[]? allowed,
        Func<DspSettings, int> read, Func<DspSettings, int, DspSettings> update,
        LicenseFeature license = LicenseFeature.None) =>
        Int(key, category, defaultValue, min, max, allowed,
            () => read(AppSettings.Dsp),
            (batch, v) =>
            {
                batch.Dsp = update(batch.Dsp, v);
                batch.Flags |= ApplyFlags.DspSettingsChanged;
            },
            license);

    private static SettingSpec DspNumber(string key, string category, double defaultValue,
        double? min, double? max,
        Func<DspSettings, double> read, Func<DspSettings, double, DspSettings> update,
        LicenseFeature license = LicenseFeature.None) =>
        Number(key, category, defaultValue, min, max, null,
            () => read(AppSettings.Dsp),
            (batch, v) =>
            {
                batch.Dsp = update(batch.Dsp, v);
                batch.Flags |= ApplyFlags.DspSettingsChanged;
            },
            license);

    private SettingSpec[] BuildRegistry()
    {
        var prefs = _state.Preferences;
        var desktop = _state.DesktopLyrics;
        var audio = prefs.Audio;
        return
        [
            // general (8)
            EnumSpec("general.defaultEntry", "general", DefaultEntries, "Home",
                () => DefaultEntries.Contains(prefs.DefaultEntryComboBoxTag) ? prefs.DefaultEntryComboBoxTag : "Home",
                (_, _, v) => prefs.DefaultEntryComboBoxTag = v),
            EnumSpec("general.defaultPlayList", "general", DefaultPlayLists, "song",
                () => DefaultPlayLists.Contains(prefs.DefaultPlayListComboBoxTag) ? prefs.DefaultPlayListComboBoxTag : "song",
                (_, _, v) => prefs.DefaultPlayListComboBoxTag = v),
            Bool("general.isFolderWatchEnabled", "general", true,
                () => prefs.IsFolderWatchEnabled,
                (_, v) => prefs.IsFolderWatchEnabled = v),
            StringSpec("general.artistSplitSymbols", "general", ", ; / 、 & feat. :", 128,
                () => prefs.ArtistSplitSymbols ?? "",
                s => s,
                (_, v) => prefs.ArtistSplitSymbols = v),
            Bool("general.isAutoCoverEnabled", "general", true,
                () => prefs.IsAutoCoverEnabled,
                (_, v) => prefs.IsAutoCoverEnabled = v),
            Bool("general.isAutoArtistImageEnabled", "general", true,
                () => prefs.IsAutoArtistImageEnabled,
                (_, v) => prefs.IsAutoArtistImageEnabled = v),
            Bool("general.isRunningBackend", "general", true,
                () => prefs.IsRunningBackend,
                (_, v) => prefs.IsRunningBackend = v),
            Bool("general.enableGlobalHotKey", "general", false,
                () => prefs.EnableGlobalHotKey,
                (_, v) => prefs.EnableGlobalHotKey = v),
            EnumSpec("general.language", "general", Languages, "system",
                () => Languages[Math.Clamp(_settingsViewModel.ApplicationLanguageIndex, 0, Languages.Length - 1)],
                (_, idx, _) => _settingsViewModel.ApplicationLanguageIndex = idx,
                restartRequired: true,
                skipFlush: true),

            // appearance (26)
            EnumSpec("appearance.theme", "appearance", Themes, "Default",
                () => Themes.Contains(prefs.ThemeType) ? prefs.ThemeType : "Default",
                (_, _, v) => prefs.ThemeType = v),
            new SettingSpec
            {
                Key = "appearance.backdrop",
                Category = "appearance",
                Type = "enum",
                AllowedValues = Backdrops,
                DefaultValue = SettingsJson.ToElement("TransparentAcrylic"),
                Read = () => SettingsJson.ToElement(Backdrops.Contains(prefs.BackdropType) ? prefs.BackdropType : "TransparentAcrylic"),
                Parse = raw =>
                {
                    if (!SettingsValueCodec.TryReadEnum(raw, Backdrops, out _, out string canonical))
                        throw Invalid();
                    if (canonical == "CustomAcrylicStyle" && Environment.OSVersion.Version.Build < 22000)
                        throw Invalid();
                    return canonical;
                },
                Format = obj => SettingsJson.ToElement((string)obj),
                Apply = (_, obj) => _settingsActions.BackdropTypeChangedCommand.Execute((string)obj)
            },
            Bool("appearance.isUpdateBackdrop", "appearance", false,
                () => prefs.IsUpdateBackDrop,
                (_, v) => prefs.IsUpdateBackDrop = v),
            Number("appearance.customOpacity", "appearance", 50, 0, 100, null,
                () => prefs.CustomOpacity,
                (_, v) => prefs.CustomOpacity = (float)v),
            ArgbColor("appearance.customColor", "appearance", "#FF808080",
                () => SettingsValueCodec.FormatArgb(prefs.CustomColor),
                (_, c) => prefs.CustomColor = c),
            Number("appearance.windowBackgroundBlur", "appearance", 20, 0, 100, null,
                () => prefs.WindowBackgroundBlurAmount,
                (_, v) => prefs.WindowBackgroundBlurAmount = v),
            FontSpec("appearance.applicationFont", "appearance",
                () => prefs.ApplicationFontFamily,
                (_, f) => prefs.ApplicationFontFamily = f),
            Bool("appearance.useImageDominantTheme", "appearance", false,
                () => prefs.UseImageDominantTheme,
                (_, v) => prefs.UseImageDominantTheme = v),
            Bool("appearance.isFluidBackgroundEnabled", "appearance", true,
                () => prefs.IsFluidBackgroundEnabled,
                (_, v) => prefs.IsFluidBackgroundEnabled = v),
            EnumSpec("appearance.backgroundShader", "appearance", BackgroundShaders, "FluidBackground",
                () => Enum.IsDefined(prefs.BackgroundShader) ? prefs.BackgroundShader.ToString() : "FluidBackground",
                (_, idx, _) => prefs.BackgroundShader = (uint)idx < (uint)BackgroundShaderModes.Length ? BackgroundShaderModes[idx] : BackgroundShaderMode.FluidBackground),
            EnumSpec("appearance.paletteAlgorithm", "appearance", PaletteAlgorithms, "KMeansPP",
                () => Enum.IsDefined(prefs.PaletteAlgorithm) ? prefs.PaletteAlgorithm.ToString() : "KMeansPP",
                (_, idx, _) => prefs.PaletteAlgorithm = (PaletteAlgorithm)idx),
            Bool("appearance.enableLightWave", "appearance", true,
                () => prefs.EnableLightWave,
                (_, v) => prefs.EnableLightWave = v),
            Bool("appearance.isFogEffectEnabled", "appearance", false,
                () => prefs.IsFogEffectEnabled,
                (_, v) => prefs.IsFogEffectEnabled = v),
            Bool("appearance.isSnowEffectEnabled", "appearance", false,
                () => prefs.IsSnowEffectEnabled,
                (_, v) => prefs.IsSnowEffectEnabled = v),
            Bool("appearance.isRaindropEffectEnabled", "appearance", false,
                () => prefs.IsRaindropEffectEnabled,
                (_, v) => prefs.IsRaindropEffectEnabled = v),
            Bool("appearance.playbackHdrEnabled", "appearance", false,
                () => prefs.PlaybackHdrEnabled,
                (_, v) => prefs.PlaybackHdrEnabled = v),
            Number("appearance.playbackHdrReferenceWhiteNits", "appearance", 300, 80, 1000, null,
                () => prefs.PlaybackHdrReferenceWhiteNits,
                (_, v) => prefs.PlaybackHdrReferenceWhiteNits = v,
                isHdrWhite: true),
            Number("appearance.playbackHdrPeakNits", "appearance", 600, 80, 4000, null,
                () => prefs.PlaybackHdrPeakNits,
                (_, v) => prefs.PlaybackHdrPeakNits = v,
                isHdrPeak: true),
            Int("appearance.coverSize", "appearance", 150, 0, 2048, null,
                () => prefs.CoverSize,
                (_, v) => prefs.CoverSize = v),
            Bool("appearance.isMusicInfoVisible", "appearance", true,
                () => prefs.IsMusicInfoVisible,
                (_, v) => prefs.IsMusicInfoVisible = v),
            EnumSpec("appearance.playingDetailAlignment", "appearance", Alignments, "Left",
                () => prefs.PlayingDetailAlignment.ToString(),
                (_, idx, _) => prefs.PlayingDetailAlignment = (TextAlignment)idx),
            Bool("appearance.usePlayingDetailAlignmentInPortrait", "appearance", false,
                () => prefs.UsePlayingDetailAlignmentInPortrait,
                (_, v) => prefs.UsePlayingDetailAlignmentInPortrait = v),
            EnumSpec("appearance.textEffect", "appearance", TextEffects, "TextDefaultEffect",
                () => prefs.Win2dTextEffectType?.Value.ToString() ?? "TextDefaultEffect",
                (_, _, canonical) =>
                {
                    if (Enum.TryParse(canonical, out AnimatedTextEffect effect))
                        prefs.Win2dTextEffectType = ResolveTextEffectOrThrow(effect);
                }),
            Bool("appearance.isCustomAppSize", "appearance", false,
                () => prefs.IsCustomAppSize,
                (_, v) => prefs.IsCustomAppSize = v),
            Int("appearance.appWidth", "appearance", 1280, 640, 7680, null,
                () => prefs.AppWidth,
                (_, v) => prefs.AppWidth = v),
            Int("appearance.appHeight", "appearance", 810, 480, 4320, null,
                () => prefs.AppHeight,
                (_, v) => prefs.AppHeight = v),

            // appearance.spectrum (12)
            Bool("appearance.spectrum.enabled", "appearance", false,
                () => prefs.Appearance.PlaybackSpectrum.Options.Enabled,
                (batch, v) => { batch.Spectrum = batch.Spectrum with { Enabled = v }; batch.Flags |= ApplyFlags.SpectrumChanged; }),
            EnumSpec("appearance.spectrum.placement", "appearance", SpectrumPlacements, "Bottom",
                () => prefs.Appearance.PlaybackSpectrum.Options.Placement.ToString(),
                (batch, idx, _) => { batch.Spectrum = batch.Spectrum with { Placement = (SpectrumPlacement)idx }; batch.Flags |= ApplyFlags.SpectrumChanged; }),
            EnumSpec("appearance.spectrum.style", "appearance", SpectrumStyles, "Curve",
                () => prefs.Appearance.PlaybackSpectrum.Options.Style.ToString(),
                (batch, idx, _) => { batch.Spectrum = batch.Spectrum with { Style = (SpectrumStyle)idx }; batch.Flags |= ApplyFlags.SpectrumChanged; }),
            EnumSpec("appearance.spectrum.colorMode", "appearance", SpectrumColorModes, "AdaptiveGray",
                () => prefs.Appearance.PlaybackSpectrum.Options.ColorMode.ToString(),
                (batch, idx, _) => { batch.Spectrum = batch.Spectrum with { ColorMode = (SpectrumColorMode)idx }; batch.Flags |= ApplyFlags.SpectrumChanged; }),
            ArgbColor("appearance.spectrum.customColor", "appearance", "#FFFFFFFF",
                () => SettingsValueCodec.FormatArgb(prefs.Appearance.PlaybackSpectrum.Options.CustomArgb),
                (batch, c) => { batch.Spectrum = batch.Spectrum with { CustomArgb = SettingsValueCodec.ToArgb(c) }; batch.Flags |= ApplyFlags.SpectrumChanged; }),
            Int("appearance.spectrum.opacity", "appearance", 50, 0, 100, null,
                () => prefs.Appearance.PlaybackSpectrum.Options.Opacity,
                (batch, v) => { batch.Spectrum = batch.Spectrum with { Opacity = v }; batch.Flags |= ApplyFlags.SpectrumChanged; }),
            Int("appearance.spectrum.count", "appearance", 32, 1, PlaybackSpectrumOptions.MaximumCount, null,
                () => prefs.Appearance.PlaybackSpectrum.Options.Count,
                (batch, v) => { batch.Spectrum = batch.Spectrum with { Count = v }; batch.Flags |= ApplyFlags.SpectrumChanged; }),
            Int("appearance.spectrum.sensitivity", "appearance", 100, 50, 500, null,
                () => prefs.Appearance.PlaybackSpectrum.Options.Sensitivity,
                (batch, v) => { batch.Spectrum = batch.Spectrum with { Sensitivity = v }; batch.Flags |= ApplyFlags.SpectrumChanged; }),
            Int("appearance.spectrum.delayMs", "appearance", 0, 0, PlaybackSpectrumOptions.MaximumDelayMs, null,
                () => prefs.Appearance.PlaybackSpectrum.Options.DelayMs,
                (batch, v) => { batch.Spectrum = batch.Spectrum with { DelayMs = v }; batch.Flags |= ApplyFlags.SpectrumChanged; }),
            Bool("appearance.spectrum.breathing", "appearance", false,
                () => prefs.Appearance.PlaybackSpectrum.Options.Breathing,
                (batch, v) => { batch.Spectrum = batch.Spectrum with { Breathing = v }; batch.Flags |= ApplyFlags.SpectrumChanged; }),
            Int("appearance.spectrum.breathingIntensity", "appearance", 80, 0, 200, null,
                () => prefs.Appearance.PlaybackSpectrum.Options.BreathingIntensity,
                (batch, v) => { batch.Spectrum = batch.Spectrum with { BreathingIntensity = v }; batch.Flags |= ApplyFlags.SpectrumChanged; }),
            Bool("appearance.spectrum.glow", "appearance", true,
                () => prefs.Appearance.PlaybackSpectrum.Options.Glow,
                (batch, v) => { batch.Spectrum = batch.Spectrum with { Glow = v }; batch.Flags |= ApplyFlags.SpectrumChanged; }),

            // lyrics (40)
            Bool("lyrics.isAutoEnabled", "lyrics", true,
                () => prefs.IsAutoLyricsEnabled,
                (_, v) => prefs.IsAutoLyricsEnabled = v),
            Bool("lyrics.autoSeparateTranslation", "lyrics", true,
                () => prefs.AutoSeparateLyricTranslation,
                (_, v) => prefs.AutoSeparateLyricTranslation = v),
            Bool("lyrics.showTranslation", "lyrics", true,
                () => prefs.IsLyricsTranslationEnabled,
                (_, v) => prefs.IsLyricsTranslationEnabled = v),
            Bool("lyrics.showPronunciation", "lyrics", true,
                () => prefs.IsLyricsPronunciationEnabled,
                (_, v) => prefs.IsLyricsPronunciationEnabled = v),
            Bool("lyrics.pronunciationMandarin", "lyrics", true,
                () => prefs.IsMandarinPronunciationEnabled,
                (_, v) => prefs.IsMandarinPronunciationEnabled = v),
            Bool("lyrics.pronunciationCantonese", "lyrics", true,
                () => prefs.IsCantonesePronunciationEnabled,
                (_, v) => prefs.IsCantonesePronunciationEnabled = v),
            Bool("lyrics.pronunciationJapanese", "lyrics", true,
                () => prefs.IsJapanesePronunciationEnabled,
                (_, v) => prefs.IsJapanesePronunciationEnabled = v),
            Bool("lyrics.pronunciationKorean", "lyrics", true,
                () => prefs.IsKoreanPronunciationEnabled,
                (_, v) => prefs.IsKoreanPronunciationEnabled = v),
            StringSpec("lyrics.localFormatOrder", "lyrics", "krc,qrc,lrc,ttml", 64,
                () => prefs.LocalLyricsFormatOrder,
                s => SettingsValueCodec.TryNormalizeLocalLyricsFormatOrder(s, out string normalized) ? normalized : throw Invalid(),
                (_, v) => prefs.LocalLyricsFormatOrder = v),
            StringSpec("lyrics.sourceOrder", "lyrics", "file,database,online,feiniu", 64,
                () => prefs.LyricsSourceOrder,
                s => SettingsValueCodec.TryNormalizeLyricsSourceOrder(s, out string normalized) ? normalized : throw Invalid(),
                (_, v) => prefs.LyricsSourceOrder = v),
            Bool("lyrics.useIndependentFont", "lyrics", false,
                () => prefs.UseIndependentLyricsFont,
                (_, v) => prefs.UseIndependentLyricsFont = v),
            FontSpec("lyrics.fontFamily", "lyrics",
                () => prefs.FontFamily,
                (_, f) => prefs.FontFamily = f),
            Bool("lyrics.isGlobalFontSizeEnabled", "lyrics", false,
                () => prefs.IsGlobalFontSizeEnabled,
                (_, v) => prefs.IsGlobalFontSizeEnabled = v),
            Number("lyrics.globalFontSize", "lyrics", 32, 8, 200, null,
                () => prefs.GlobalFontSize,
                (_, v) => prefs.GlobalFontSize = v),
            Int("lyrics.fontWeight", "lyrics", 700, null, null, FontWeights,
                () => prefs.LyricsFontWeight,
                (_, v) => prefs.LyricsFontWeight = v),
            EnumSpec("lyrics.alignment", "lyrics", Alignments, "Left",
                () => prefs.LyricsAlignment.ToString(),
                (_, idx, _) => prefs.LyricsAlignment = (CanvasHorizontalAlignment)idx),
            Int("lyrics.margin", "lyrics", 20, 0, 400, null,
                () => (int)prefs.LyricsMargin.Left,
                (_, v) => prefs.LyricsMargin = new Thickness(v, 0, v, 0)),
            Bool("lyrics.isCustomColorEnabled", "lyrics", false,
                () => prefs.IsCustomLyricsColorEnabled,
                (_, v) => prefs.IsCustomLyricsColorEnabled = v),
            RgbColor("lyrics.customColor", "lyrics", "#FFFFFF",
                () => SettingsValueCodec.FormatRgb(prefs.LyricsCustomColor),
                (_, c) => prefs.LyricsCustomColor = c),
            EnumSpec("lyrics.wordByWordEffectMode", "lyrics", WordByWordModes, "Auto",
                () => prefs.WordByWordEffectMode.ToString(),
                (_, idx, _) => prefs.WordByWordEffectMode = (WordByWordEffectMode)idx),
            Bool("lyrics.edgeFeatheringEnabled", "lyrics", true,
                () => prefs.IsLyricsEdgeFeatheringEffectEnabled,
                (_, v) => prefs.IsLyricsEdgeFeatheringEffectEnabled = v),
            Bool("lyrics.fanEnabled", "lyrics", false,
                () => prefs.IsFanLyricsEnabled,
                (_, v) => prefs.IsFanLyricsEnabled = v),
            Int("lyrics.fanAngle", "lyrics", 30, -90, 90, null,
                () => prefs.FanLyricsAngle,
                (_, v) => prefs.FanLyricsAngle = v),
            Bool("lyrics.is3dEnabled", "lyrics", false,
                () => prefs.Is3DLyricsEnabled,
                (_, v) => prefs.Is3DLyricsEnabled = v),
            Bool("lyrics.isAuto3dEnabled", "lyrics", false,
                () => prefs.IsAuto3DLyricsEnabled,
                (_, v) => prefs.IsAuto3DLyricsEnabled = v),
            Int("lyrics.angle3dX", "lyrics", 0, -90, 90, null,
                () => prefs.Lyrics3DXAngle,
                (_, v) => prefs.Lyrics3DXAngle = v),
            Int("lyrics.angle3dY", "lyrics", 0, -90, 90, null,
                () => prefs.Lyrics3DYAngle,
                (_, v) => prefs.Lyrics3DYAngle = v),
            Int("lyrics.angle3dZ", "lyrics", 0, -90, 90, null,
                () => prefs.Lyrics3DZAngle,
                (_, v) => prefs.Lyrics3DZAngle = v),
            Int("lyrics.depth3d", "lyrics", 800, 100, 1000, null,
                () => prefs.Lyrics3DDepth,
                (_, v) => prefs.Lyrics3DDepth = v),
            Number("lyrics.blurAmount", "lyrics", 5, 0, 10, null,
                () => prefs.LyricsBlurAmount,
                (_, v) => prefs.LyricsBlurAmount = (float)v),
            Number("lyrics.charFloatAmount", "lyrics", 5, 0, 10, null,
                () => prefs.CharFloatAmount,
                (_, v) => prefs.CharFloatAmount = v),
            Number("lyrics.charScaleAmount", "lyrics", 110, 50, 150, null,
                () => prefs.CharScaleAmount,
                (_, v) => prefs.CharScaleAmount = v),
            Number("lyrics.glowAmount", "lyrics", 5, 0, 10, null,
                () => prefs.GlowAmount,
                (_, v) => prefs.GlowAmount = v),
            Number("lyrics.longSyllableThreshold", "lyrics", 700, 400, 1000, null,
                () => prefs.LongSyllableThreshold,
                (_, v) => prefs.LongSyllableThreshold = v),
            Number("lyrics.playingLineTopOffsetPercent", "lyrics", 40, 30, 70, null,
                () => prefs.PlayingLineTopOffsetPercent,
                (_, v) => prefs.PlayingLineTopOffsetPercent = v),
            Number("lyrics.translatedOpacityPercent", "lyrics", 60, 0, 100, null,
                () => prefs.TranslatedOpacityPercent,
                (_, v) => prefs.TranslatedOpacityPercent = v),
            Number("lyrics.unplayedOpacityPercent", "lyrics", 50, 0, 100, null,
                () => prefs.UnplayedOpacityPercent,
                (_, v) => prefs.UnplayedOpacityPercent = v),
            Number("lyrics.targetFrameRate", "lyrics", 120, null, null, FrameRateOptions,
                () => prefs.TargetFrameRate,
                (_, v) => prefs.TargetFrameRate = v),
            EnumSpec("lyrics.scrollEasingType", "lyrics", EasingTypes, "FlowWave",
                () => prefs.ScrollEasingType.ToString(),
                (_, idx, _) => prefs.ScrollEasingType = (EasingType)idx),
            EnumSpec("lyrics.scrollEasingMode", "lyrics", EaseModes, "FlowWave",
                () => prefs.ScrollEasingMode.ToString(),
                (_, idx, _) => prefs.ScrollEasingMode = (EaseMode)idx),

            // desktopLyrics (23)
            Bool("desktopLyrics.enabled", "desktopLyrics", false,
                () => desktop.IsEnabled,
                (_, v) => desktop.IsEnabled = v),
            Bool("desktopLyrics.locked", "desktopLyrics", false,
                () => desktop.IsLocked,
                (_, v) => desktop.IsLocked = v),
            Bool("desktopLyrics.karaokeEnabled", "desktopLyrics", true,
                () => desktop.IsKaraokeEnabled,
                (_, v) => desktop.IsKaraokeEnabled = v),
            EnumSpec("desktopLyrics.mode", "desktopLyrics", DesktopModes, "Floating",
                () => desktop.Mode == DesktopLyricsMode.Taskbar ? "Taskbar" : "Floating",
                (_, _, canonical) => desktop.Mode = canonical == "Taskbar" ? DesktopLyricsMode.Taskbar : DesktopLyricsMode.Floating),
            Bool("desktopLyrics.autoHideFloatingOnPlayingDetail", "desktopLyrics", false,
                () => desktop.AutoHideFloatingOnPlayingDetail,
                (_, v) => desktop.AutoHideFloatingOnPlayingDetail = v),
            Bool("desktopLyrics.autoHideTaskbarOnPlayingDetail", "desktopLyrics", false,
                () => desktop.AutoHideTaskbarOnPlayingDetail,
                (_, v) => desktop.AutoHideTaskbarOnPlayingDetail = v),
            Number("desktopLyrics.fontSize", "desktopLyrics", 36, 10, 200, null,
                () => prefs.DesktopLyricsFontSize,
                (batch, v) => { prefs.DesktopLyricsFontSize = v; batch.Flags |= ApplyFlags.DesktopLyricsStyleChanged; }),
            Int("desktopLyrics.taskbarWidth", "desktopLyrics", 640, 240, 2400, null,
                () => prefs.DesktopLyricsTaskbarLyricsWidth,
                (_, v) => prefs.DesktopLyricsTaskbarLyricsWidth = v),
            Bool("desktopLyrics.useIndependentFont", "desktopLyrics", false,
                () => prefs.UseIndependentDesktopLyricsFont,
                (batch, v) => { prefs.UseIndependentDesktopLyricsFont = v; batch.Flags |= ApplyFlags.DesktopLyricsStyleChanged; }),
            FontSpec("desktopLyrics.fontFamily", "desktopLyrics",
                () => prefs.DesktopLyricsFontFamily,
                (batch, f) => { prefs.DesktopLyricsFontFamily = f; batch.Flags |= ApplyFlags.DesktopLyricsStyleChanged; }),
            Int("desktopLyrics.fontWeight", "desktopLyrics", 400, null, null, FontWeights,
                () => prefs.DesktopLyricsFontWeight,
                (batch, v) => { prefs.DesktopLyricsFontWeight = v; batch.Flags |= ApplyFlags.DesktopLyricsStyleChanged; }),
            Bool("desktopLyrics.isCustomColorEnabled", "desktopLyrics", false,
                () => prefs.IsDesktopLyricsCustomColorEnabled,
                (batch, v) => { prefs.IsDesktopLyricsCustomColorEnabled = v; batch.Flags |= ApplyFlags.DesktopLyricsStyleChanged; }),
            RgbColor("desktopLyrics.color", "desktopLyrics", "#FFFFFF",
                () => SettingsValueCodec.FormatRgb(prefs.DesktopLyricsColor),
                (batch, c) => { prefs.DesktopLyricsColor = c; batch.Flags |= ApplyFlags.DesktopLyricsStyleChanged; }),
            Bool("desktopLyrics.showTranslation", "desktopLyrics", true,
                () => prefs.IsDesktopLyricsTranslationEnabled,
                (batch, v) => { prefs.IsDesktopLyricsTranslationEnabled = v; batch.Flags |= ApplyFlags.DesktopLyricsStyleChanged; }),
            Bool("desktopLyrics.showPronunciation", "desktopLyrics", true,
                () => prefs.IsDesktopLyricsPronunciationEnabled,
                (batch, v) => { prefs.IsDesktopLyricsPronunciationEnabled = v; batch.Flags |= ApplyFlags.DesktopLyricsStyleChanged; }),
            Bool("desktopLyrics.glowEnabled", "desktopLyrics", true,
                () => prefs.IsDesktopLyricsGlowEnabled,
                (batch, v) => { prefs.IsDesktopLyricsGlowEnabled = v; batch.Flags |= ApplyFlags.DesktopLyricsStyleChanged; }),
            Bool("desktopLyrics.charFloatEnabled", "desktopLyrics", true,
                () => prefs.IsDesktopLyricsCharFloatEnabled,
                (batch, v) => { prefs.IsDesktopLyricsCharFloatEnabled = v; batch.Flags |= ApplyFlags.DesktopLyricsStyleChanged; }),
            Bool("desktopLyrics.charScaleEnabled", "desktopLyrics", true,
                () => prefs.IsDesktopLyricsCharScaleEnabled,
                (batch, v) => { prefs.IsDesktopLyricsCharScaleEnabled = v; batch.Flags |= ApplyFlags.DesktopLyricsStyleChanged; }),
            Number("desktopLyrics.longSyllableThreshold", "desktopLyrics", 700, 400, 1000, null,
                () => prefs.DesktopLyricsLongSyllableThreshold,
                (batch, v) => { prefs.DesktopLyricsLongSyllableThreshold = v; batch.Flags |= ApplyFlags.DesktopLyricsStyleChanged; }),
            Number("desktopLyrics.glowAmount", "desktopLyrics", 5, 0, 10, null,
                () => prefs.DesktopLyricsGlowAmount,
                (batch, v) => { prefs.DesktopLyricsGlowAmount = v; batch.Flags |= ApplyFlags.DesktopLyricsStyleChanged; }),
            Number("desktopLyrics.charFloatAmount", "desktopLyrics", 5, 0, 10, null,
                () => prefs.DesktopLyricsCharFloatAmount,
                (batch, v) => { prefs.DesktopLyricsCharFloatAmount = v; batch.Flags |= ApplyFlags.DesktopLyricsStyleChanged; }),
            Number("desktopLyrics.charScaleAmount", "desktopLyrics", 110, 50, 150, null,
                () => prefs.DesktopLyricsCharScaleAmount,
                (batch, v) => { prefs.DesktopLyricsCharScaleAmount = v; batch.Flags |= ApplyFlags.DesktopLyricsStyleChanged; }),
            Number("desktopLyrics.shadowAmount", "desktopLyrics", 50, 0, 100, null,
                () => prefs.DesktopLyricsShadowAmount,
                (batch, v) => { prefs.DesktopLyricsShadowAmount = v; batch.Flags |= ApplyFlags.DesktopLyricsStyleChanged; }),

            // audio (9)
            Int("audio.latency", "audio", 300, 100, 900, null,
                () => prefs.Latency,
                (batch, v) => { prefs.Latency = v; batch.Flags |= ApplyFlags.OutputSettingsChanged; }),
            Bool("audio.isFadeEnabled", "audio", false,
                () => prefs.IsFadeEnabled,
                (_, v) => prefs.IsFadeEnabled = v),
            EnumSpec("audio.spectralEnhancement", "audio", SpectralModes, "Off",
                () => SpectralModes[Math.Clamp(audio.SpectralEnhancement, 0, SpectralModes.Length - 1)],
                (_, idx, _) => audio.SpectralEnhancement = idx),
            Bool("audio.mqaCoreEnabled", "audio", false,
                () => audio.MqaCoreEnabled,
                (_, v) => audio.MqaCoreEnabled = v,
                LicenseFeature.MqaCore),
            Int("audio.dsdGain", "audio", 6, 0, 24, null,
                () => prefs.DsdGain,
                (_, v) => prefs.DsdGain = v),
            Int("audio.dsdPcmFreq", "audio", 88200, null, null, DsdPcmRates,
                () => prefs.DsdPcmFreq,
                (_, v) => prefs.DsdPcmFreq = v),
            DspBool("audio.transitionEnabled", "audio", true,
                d => d.GaplessPlayback,
                (d, v) => d with { GaplessPlayback = v }),
            EnumSpec("audio.transitionStyle", "audio", TransitionStyles, "Gapless",
                () => Enum.IsDefined(AppSettings.Dsp.TransitionStyle) ? AppSettings.Dsp.TransitionStyle.ToString() : "Gapless",
                (batch, idx, _) =>
                {
                    batch.Dsp = batch.Dsp with { TransitionStyle = (TrackTransitionStyle)idx };
                    batch.Flags |= ApplyFlags.DspSettingsChanged;
                }),
            DspInt("audio.crossfadeMs", "audio", DspSettings.DefaultCrossfadeMilliseconds,
                DspSettings.MinCrossfadeMilliseconds, DspSettings.MaxCrossfadeMilliseconds, null,
                d => d.CrossfadeMilliseconds,
                (d, v) => d with { CrossfadeMilliseconds = v }),

            // dsp (23)
            DspBool("dsp.enabled", "dsp", true,
                d => d.IsEnabled,
                (d, v) => d with { IsEnabled = v }),
            EnumSpec("dsp.resampleMode", "dsp", ResampleModes, "Source",
                () => Enum.IsDefined(AppSettings.Dsp.ResampleMode) ? AppSettings.Dsp.ResampleMode.ToString() : "Source",
                (batch, idx, _) =>
                {
                    batch.Dsp = batch.Dsp with { ResampleMode = (PcmResampleMode)idx };
                    batch.Flags |= ApplyFlags.DspSettingsChanged;
                }),
            DspInt("dsp.resampleTargetRate", "dsp", 192000, null, null, ResampleTargetRates,
                d => d.ResampleTargetRate,
                (d, v) => d with { ResampleTargetRate = v }),
            DspBool("dsp.truePeakLimiterEnabled", "dsp", false,
                d => d.TruePeakLimiterEnabled,
                (d, v) => d with { TruePeakLimiterEnabled = v }),
            DspNumber("dsp.truePeakCeilingDb", "dsp", -1, -12, 0,
                d => d.TruePeakCeilingDb,
                (d, v) => d with { TruePeakCeilingDb = v }),
            DspBool("dsp.ditherEnabled", "dsp", false,
                d => d.DitherEnabled,
                (d, v) => d with { DitherEnabled = v }),
            DspNumber("dsp.playbackRate", "dsp", 1, 0.25, 5,
                d => d.PlaybackRate,
                (d, v) => d with { PlaybackRate = v }),
            DspBool("dsp.compressorEnabled", "dsp", false,
                d => d.CompressorEnabled,
                (d, v) => d with { CompressorEnabled = v }),
            DspNumber("dsp.compressorThresholdDb", "dsp", -18, -40, -3,
                d => d.CompressorThresholdDb,
                (d, v) => d with { CompressorThresholdDb = v }),
            DspNumber("dsp.compressorRatio", "dsp", 4, 1, 20,
                d => d.CompressorRatio,
                (d, v) => d with { CompressorRatio = v }),
            DspNumber("dsp.compressorMakeupDb", "dsp", 6, 0, 18,
                d => d.CompressorMakeupDb,
                (d, v) => d with { CompressorMakeupDb = v }),
            DspBool("dsp.normalizeLoudness", "dsp", false,
                d => d.NormalizeLoudness,
                (d, v) => d with { NormalizeLoudness = v },
                LicenseFeature.LoudnessNormalization),
            DspNumber("dsp.targetLufs", "dsp", -12, -24, -8,
                d => d.TargetLufs,
                (d, v) => d with { TargetLufs = v },
                LicenseFeature.LoudnessNormalization),
            DspBool("dsp.autoPreamp", "dsp", false,
                d => d.ToUnifiedGain().AutoPreamp == true,
                (d, v) => d.ToUnifiedGain() with { AutoPreamp = v, ConvolutionTrimDb = 0, AutoConvolutionHeadroom = false },
                LicenseFeature.Preamp),
            DspNumber("dsp.headroomDb", "dsp", 0, -48, 24,
                d => d.ToUnifiedGain().HeadroomDb,
                (d, v) => d.ToUnifiedGain() with { HeadroomDb = v, ConvolutionTrimDb = 0, AutoConvolutionHeadroom = false },
                LicenseFeature.Preamp),
            DspNumber("dsp.balance", "dsp", 0, -1, 1,
                d => d.Balance,
                (d, v) => d with { Balance = v },
                LicenseFeature.Balance),
            DspBool("dsp.swapChannels", "dsp", false,
                d => d.SwapChannels,
                (d, v) => d with { SwapChannels = v },
                LicenseFeature.ChannelSwap),
            DspBool("dsp.mono", "dsp", false,
                d => d.Mono,
                (d, v) => d with { Mono = v },
                LicenseFeature.Mono),
            DspNumber("dsp.crossfeed", "dsp", 0, 0, 0.5,
                d => d.Crossfeed,
                (d, v) => d with { Crossfeed = v },
                LicenseFeature.Crossfeed),
            DspNumber("dsp.crossfeedCutoffHz", "dsp", 700, 200, 2000,
                d => d.CrossfeedCutoffHz,
                (d, v) => d with { CrossfeedCutoffHz = v },
                LicenseFeature.Crossfeed),
            DspNumber("dsp.stereoWidth", "dsp", 1, 0, 1.5,
                d => d.StereoWidth,
                (d, v) => d with { StereoWidth = v },
                LicenseFeature.StereoWidth),
            DspBool("dsp.concertHallEnabled", "dsp", false,
                d => d.ConcertHallEnabled,
                (d, v) => d with { ConcertHallEnabled = v }),
            EnumSpec("dsp.sceneEqualizer", "dsp", SceneEqualizers, "Personal",
                () => Enum.IsDefined(AppSettings.SceneEqualizer) ? AppSettings.SceneEqualizer.ToString() : "Personal",
                (batch, idx, _) =>
                {
                    AppSettings.SceneEqualizer = (SceneEqualizer)idx;
                    batch.Flags |= ApplyFlags.SceneEqualizerChanged;
                })
        ];
    }
}
