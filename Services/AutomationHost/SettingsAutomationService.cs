using System;
using static WinUIMusicPlayer.Services.Automation.SettingsSchema;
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

    private static readonly BackgroundShaderMode[] BackgroundShaderModes =
    [
        BackgroundShaderMode.FluidBackground,
        BackgroundShaderMode.PS3XMB,
        BackgroundShaderMode.RotatingMesh,
        BackgroundShaderMode.LiquidFlow,
        BackgroundShaderMode.WavyBackground
    ];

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
        internal required SettingDefinition Schema { get; init; }
        internal string Key => Schema.Key;
        internal string Category => Schema.Category;
        internal JsonElement DefaultValue => Schema.DefaultValue;
        internal bool RestartRequired => Schema.RestartRequired;
        internal required Func<JsonElement> Read { get; init; }
        internal required Func<JsonElement, object> Parse { get; init; }
        internal required Func<object, JsonElement> Format { get; init; }
        internal required Action<ApplyBatch, object> Apply { get; init; }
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
                return ListItems(command.Category, command.Details == true);
            }).ConfigureAwait(false);
            return new("ok", Settings: new("list", Items: items, View: command.Details == true ? "live" : null));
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
                    list.Add(CreateItem(spec, command.Details == true));
                }
                return list;
            }).ConfigureAwait(false);
            return new("ok", Settings: new("get", Items: items, View: command.Details == true ? "live" : null));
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

    private List<SettingItem> ListItems(string? category, bool details)
    {
        var items = new List<SettingItem>();
        foreach (var spec in Specs)
        {
            if (category != null && !string.Equals(spec.Category, category, StringComparison.Ordinal))
                continue;
            items.Add(CreateItem(spec, details));
        }
        return items;
    }

    private SettingItem CreateItem(SettingSpec spec, bool details)
    {
        bool restricted = spec.License != LicenseFeature.None && _license.IsFeatureRestricted(spec.License);
        return spec.Schema.Describe(spec.Read(), restricted, details);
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

    private static SettingSpec Bool(SettingDefinition spec,
        Func<bool> read, Action<ApplyBatch, bool> apply, LicenseFeature license = LicenseFeature.None) => new()
    {
        Schema = spec,
        Read = () => SettingsJson.ToElement(read()),
        Parse = raw => SettingsValueCodec.TryReadBool(raw, out bool value) ? value : throw Invalid(),
        Format = obj => SettingsJson.ToElement((bool)obj),
        Apply = (batch, obj) => apply(batch, (bool)obj),
        License = license
    };

    private static SettingSpec Int(SettingDefinition spec,
        Func<int> read, Action<ApplyBatch, int> apply, LicenseFeature license = LicenseFeature.None) => new()
    {
        Schema = spec,
        Read = () => SettingsJson.ToElement(read()),
        Parse = raw => SettingsValueCodec.TryReadInt(raw, spec.Min, spec.Max, spec.AllowedInts, out int value) ? value : throw Invalid(),
        Format = obj => SettingsJson.ToElement((int)obj),
        Apply = (batch, obj) => apply(batch, (int)obj),
        License = license
    };

    private static SettingSpec Number(SettingDefinition spec,
        Func<double> read, Action<ApplyBatch, double> apply,
        LicenseFeature license = LicenseFeature.None, bool isHdrWhite = false, bool isHdrPeak = false) => new()
    {
        Schema = spec,
        Read = () => SettingsJson.ToElement(read()),
        Parse = raw => SettingsValueCodec.TryReadNumber(raw, spec.Min, spec.Max, spec.AllowedNumbers, out double value) ? value : throw Invalid(),
        Format = obj => SettingsJson.ToElement((double)obj),
        Apply = (batch, obj) => apply(batch, (double)obj),
        License = license,
        IsHdrWhite = isHdrWhite,
        IsHdrPeak = isHdrPeak
    };

    private static SettingSpec EnumSpec(SettingDefinition spec,
        Func<string> read, Action<ApplyBatch, int, string> apply,
        bool skipFlush = false, LicenseFeature license = LicenseFeature.None) => new()
    {
        Schema = spec,
        Read = () => SettingsJson.ToElement(read()),
        Parse = raw => SettingsValueCodec.TryReadEnum(raw, spec.AllowedValues!, out int index, out string canonical)
            ? (index, canonical)
            : throw Invalid(),
        Format = obj => SettingsJson.ToElement(((ValueTuple<int, string>)obj).Item2),
        Apply = (batch, obj) =>
        {
            var (index, canonical) = (ValueTuple<int, string>)obj;
            apply(batch, index, canonical);
        },
        SkipFlush = skipFlush,
        License = license
    };

    private static SettingSpec ArgbColor(SettingDefinition spec,
        Func<string> read, Action<ApplyBatch, Color> apply) => new()
    {
        Schema = spec,
        Read = () => SettingsJson.ToElement(read()),
        Parse = raw => SettingsValueCodec.TryReadString(raw, 16, out string s) && SettingsValueCodec.TryParseArgbHex(s, out Color c)
            ? c
            : throw Invalid(),
        Format = obj => SettingsJson.ToElement(SettingsValueCodec.FormatArgb((Color)obj)),
        Apply = (batch, obj) => apply(batch, (Color)obj)
    };

    private static SettingSpec RgbColor(SettingDefinition spec,
        Func<string> read, Action<ApplyBatch, Color> apply) => new()
    {
        Schema = spec,
        Read = () => SettingsJson.ToElement(read()),
        Parse = raw => SettingsValueCodec.TryReadString(raw, 16, out string s) && SettingsValueCodec.TryParseRgbHex(s, out Color c)
            ? c
            : throw Invalid(),
        Format = obj => SettingsJson.ToElement(SettingsValueCodec.FormatRgb((Color)obj)),
        Apply = (batch, obj) => apply(batch, (Color)obj)
    };

    private static SettingSpec StringSpec(SettingDefinition spec, int maxLength,
        Func<string> read, Func<string, string> normalize, Action<ApplyBatch, string> apply) => new()
    {
        Schema = spec,
        Read = () => SettingsJson.ToElement(read()),
        Parse = raw => SettingsValueCodec.TryReadString(raw, maxLength, out string s) ? normalize(s) : throw Invalid(),
        Format = obj => SettingsJson.ToElement((string)obj),
        Apply = (batch, obj) => apply(batch, (string)obj)
    };

    private SettingSpec FontSpec(SettingDefinition spec,
        Func<FontInfo> read, Action<ApplyBatch, FontInfo> apply) => new()
    {
        Schema = spec,
        Read = () => SettingsJson.ToElement(read()?.Name ?? "Segoe UI"),
        Parse = raw => SettingsValueCodec.TryReadString(raw, 128, out string s) && !string.IsNullOrWhiteSpace(s)
            ? ResolveFontOrThrow(s.Trim())
            : throw Invalid(),
        Format = obj => SettingsJson.ToElement(((FontInfo)obj).Name),
        Apply = (batch, obj) => apply(batch, (FontInfo)obj)
    };

    private static SettingSpec DspBool(SettingDefinition spec,
        Func<DspSettings, bool> read, Func<DspSettings, bool, DspSettings> update,
        LicenseFeature license = LicenseFeature.None) =>
        Bool(spec,
            () => read(AppSettings.Dsp),
            (batch, v) =>
            {
                batch.Dsp = update(batch.Dsp, v);
                batch.Flags |= ApplyFlags.DspSettingsChanged;
            },
            license);

    private static SettingSpec DspInt(SettingDefinition spec,
        Func<DspSettings, int> read, Func<DspSettings, int, DspSettings> update,
        LicenseFeature license = LicenseFeature.None) =>
        Int(spec,
            () => read(AppSettings.Dsp),
            (batch, v) =>
            {
                batch.Dsp = update(batch.Dsp, v);
                batch.Flags |= ApplyFlags.DspSettingsChanged;
            },
            license);

    private static SettingSpec DspNumber(SettingDefinition spec,
        Func<DspSettings, double> read, Func<DspSettings, double, DspSettings> update,
        LicenseFeature license = LicenseFeature.None) =>
        Number(spec,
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
            EnumSpec(Lookup("general.defaultEntry"),
                () => DefaultEntries.Contains(prefs.DefaultEntryComboBoxTag) ? prefs.DefaultEntryComboBoxTag : "Home",
                (_, _, v) => prefs.DefaultEntryComboBoxTag = v),
            EnumSpec(Lookup("general.defaultPlayList"),
                () => DefaultPlayLists.Contains(prefs.DefaultPlayListComboBoxTag) ? prefs.DefaultPlayListComboBoxTag : "song",
                (_, _, v) => prefs.DefaultPlayListComboBoxTag = v),
            Bool(Lookup("general.isFolderWatchEnabled"),
                () => prefs.IsFolderWatchEnabled,
                (_, v) => prefs.IsFolderWatchEnabled = v),
            StringSpec(Lookup("general.artistSplitSymbols"), 128,
                () => prefs.ArtistSplitSymbols ?? "",
                s => s,
                (_, v) => prefs.ArtistSplitSymbols = v),
            Bool(Lookup("general.isAutoCoverEnabled"),
                () => prefs.IsAutoCoverEnabled,
                (_, v) => prefs.IsAutoCoverEnabled = v),
            Bool(Lookup("general.isAutoArtistImageEnabled"),
                () => prefs.IsAutoArtistImageEnabled,
                (_, v) => prefs.IsAutoArtistImageEnabled = v),
            Bool(Lookup("general.isRunningBackend"),
                () => prefs.IsRunningBackend,
                (_, v) => prefs.IsRunningBackend = v),
            Bool(Lookup("general.enableGlobalHotKey"),
                () => prefs.EnableGlobalHotKey,
                (_, v) => prefs.EnableGlobalHotKey = v),
            EnumSpec(Lookup("general.language"),
                () => Languages[Math.Clamp(_settingsViewModel.ApplicationLanguageIndex, 0, Languages.Length - 1)],
                (_, idx, _) => _settingsViewModel.ApplicationLanguageIndex = idx,
                skipFlush: true),

            // appearance (26)
            EnumSpec(Lookup("appearance.theme"),
                () => Themes.Contains(prefs.ThemeType) ? prefs.ThemeType : "Default",
                (_, _, v) => prefs.ThemeType = v),
            new SettingSpec
            {
                Schema = Lookup("appearance.backdrop"),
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
            Bool(Lookup("appearance.isUpdateBackdrop"),
                () => prefs.IsUpdateBackDrop,
                (_, v) => prefs.IsUpdateBackDrop = v),
            Number(Lookup("appearance.customOpacity"),
                () => prefs.CustomOpacity,
                (_, v) => prefs.CustomOpacity = (float)v),
            ArgbColor(Lookup("appearance.customColor"),
                () => SettingsValueCodec.FormatArgb(prefs.CustomColor),
                (_, c) => prefs.CustomColor = c),
            Number(Lookup("appearance.windowBackgroundBlur"),
                () => prefs.WindowBackgroundBlurAmount,
                (_, v) => prefs.WindowBackgroundBlurAmount = v),
            FontSpec(Lookup("appearance.applicationFont"),
                () => prefs.ApplicationFontFamily,
                (_, f) => prefs.ApplicationFontFamily = f),
            Bool(Lookup("appearance.useImageDominantTheme"),
                () => prefs.UseImageDominantTheme,
                (_, v) => prefs.UseImageDominantTheme = v),
            Bool(Lookup("appearance.isFluidBackgroundEnabled"),
                () => prefs.IsFluidBackgroundEnabled,
                (_, v) => prefs.IsFluidBackgroundEnabled = v),
            EnumSpec(Lookup("appearance.backgroundShader"),
                () => Enum.IsDefined(prefs.BackgroundShader) ? prefs.BackgroundShader.ToString() : "FluidBackground",
                (_, idx, _) => prefs.BackgroundShader = (uint)idx < (uint)BackgroundShaderModes.Length ? BackgroundShaderModes[idx] : BackgroundShaderMode.FluidBackground),
            EnumSpec(Lookup("appearance.paletteAlgorithm"),
                () => Enum.IsDefined(prefs.PaletteAlgorithm) ? prefs.PaletteAlgorithm.ToString() : "KMeansPP",
                (_, idx, _) => prefs.PaletteAlgorithm = (PaletteAlgorithm)idx),
            Bool(Lookup("appearance.enableLightWave"),
                () => prefs.EnableLightWave,
                (_, v) => prefs.EnableLightWave = v),
            Bool(Lookup("appearance.isFogEffectEnabled"),
                () => prefs.IsFogEffectEnabled,
                (_, v) => prefs.IsFogEffectEnabled = v),
            Bool(Lookup("appearance.isSnowEffectEnabled"),
                () => prefs.IsSnowEffectEnabled,
                (_, v) => prefs.IsSnowEffectEnabled = v),
            Bool(Lookup("appearance.isRaindropEffectEnabled"),
                () => prefs.IsRaindropEffectEnabled,
                (_, v) => prefs.IsRaindropEffectEnabled = v),
            Bool(Lookup("appearance.playbackHdrEnabled"),
                () => prefs.PlaybackHdrEnabled,
                (_, v) => prefs.PlaybackHdrEnabled = v),
            Number(Lookup("appearance.playbackHdrReferenceWhiteNits"),
                () => prefs.PlaybackHdrReferenceWhiteNits,
                (_, v) => prefs.PlaybackHdrReferenceWhiteNits = v,
                isHdrWhite: true),
            Number(Lookup("appearance.playbackHdrPeakNits"),
                () => prefs.PlaybackHdrPeakNits,
                (_, v) => prefs.PlaybackHdrPeakNits = v,
                isHdrPeak: true),
            Int(Lookup("appearance.coverSize"),
                () => prefs.CoverSize,
                (_, v) => prefs.CoverSize = v),
            Bool(Lookup("appearance.isMusicInfoVisible"),
                () => prefs.IsMusicInfoVisible,
                (_, v) => prefs.IsMusicInfoVisible = v),
            EnumSpec(Lookup("appearance.playingDetailAlignment"),
                () => prefs.PlayingDetailAlignment.ToString(),
                (_, idx, _) => prefs.PlayingDetailAlignment = (TextAlignment)idx),
            Bool(Lookup("appearance.usePlayingDetailAlignmentInPortrait"),
                () => prefs.UsePlayingDetailAlignmentInPortrait,
                (_, v) => prefs.UsePlayingDetailAlignmentInPortrait = v),
            EnumSpec(Lookup("appearance.textEffect"),
                () => prefs.Win2dTextEffectType?.Value.ToString() ?? "TextDefaultEffect",
                (_, _, canonical) =>
                {
                    if (Enum.TryParse(canonical, out AnimatedTextEffect effect))
                        prefs.Win2dTextEffectType = ResolveTextEffectOrThrow(effect);
                }),
            Bool(Lookup("appearance.isCustomAppSize"),
                () => prefs.IsCustomAppSize,
                (_, v) => prefs.IsCustomAppSize = v),
            Int(Lookup("appearance.appWidth"),
                () => prefs.AppWidth,
                (_, v) => prefs.AppWidth = v),
            Int(Lookup("appearance.appHeight"),
                () => prefs.AppHeight,
                (_, v) => prefs.AppHeight = v),

            // appearance.spectrum (12)
            Bool(Lookup("appearance.spectrum.enabled"),
                () => prefs.Appearance.PlaybackSpectrum.Options.Enabled,
                (batch, v) => { batch.Spectrum = batch.Spectrum with { Enabled = v }; batch.Flags |= ApplyFlags.SpectrumChanged; }),
            EnumSpec(Lookup("appearance.spectrum.placement"),
                () => prefs.Appearance.PlaybackSpectrum.Options.Placement.ToString(),
                (batch, idx, _) => { batch.Spectrum = batch.Spectrum with { Placement = (SpectrumPlacement)idx }; batch.Flags |= ApplyFlags.SpectrumChanged; }),
            EnumSpec(Lookup("appearance.spectrum.style"),
                () => prefs.Appearance.PlaybackSpectrum.Options.Style.ToString(),
                (batch, idx, _) => { batch.Spectrum = batch.Spectrum with { Style = (SpectrumStyle)idx }; batch.Flags |= ApplyFlags.SpectrumChanged; }),
            EnumSpec(Lookup("appearance.spectrum.colorMode"),
                () => prefs.Appearance.PlaybackSpectrum.Options.ColorMode.ToString(),
                (batch, idx, _) => { batch.Spectrum = batch.Spectrum with { ColorMode = (SpectrumColorMode)idx }; batch.Flags |= ApplyFlags.SpectrumChanged; }),
            ArgbColor(Lookup("appearance.spectrum.customColor"),
                () => SettingsValueCodec.FormatArgb(prefs.Appearance.PlaybackSpectrum.Options.CustomArgb),
                (batch, c) => { batch.Spectrum = batch.Spectrum with { CustomArgb = SettingsValueCodec.ToArgb(c) }; batch.Flags |= ApplyFlags.SpectrumChanged; }),
            Int(Lookup("appearance.spectrum.opacity"),
                () => prefs.Appearance.PlaybackSpectrum.Options.Opacity,
                (batch, v) => { batch.Spectrum = batch.Spectrum with { Opacity = v }; batch.Flags |= ApplyFlags.SpectrumChanged; }),
            Int(Lookup("appearance.spectrum.count"),
                () => prefs.Appearance.PlaybackSpectrum.Options.Count,
                (batch, v) => { batch.Spectrum = batch.Spectrum with { Count = v }; batch.Flags |= ApplyFlags.SpectrumChanged; }),
            Int(Lookup("appearance.spectrum.sensitivity"),
                () => prefs.Appearance.PlaybackSpectrum.Options.Sensitivity,
                (batch, v) => { batch.Spectrum = batch.Spectrum with { Sensitivity = v }; batch.Flags |= ApplyFlags.SpectrumChanged; }),
            Int(Lookup("appearance.spectrum.delayMs"),
                () => prefs.Appearance.PlaybackSpectrum.Options.DelayMs,
                (batch, v) => { batch.Spectrum = batch.Spectrum with { DelayMs = v }; batch.Flags |= ApplyFlags.SpectrumChanged; }),
            Bool(Lookup("appearance.spectrum.breathing"),
                () => prefs.Appearance.PlaybackSpectrum.Options.Breathing,
                (batch, v) => { batch.Spectrum = batch.Spectrum with { Breathing = v }; batch.Flags |= ApplyFlags.SpectrumChanged; }),
            Int(Lookup("appearance.spectrum.breathingIntensity"),
                () => prefs.Appearance.PlaybackSpectrum.Options.BreathingIntensity,
                (batch, v) => { batch.Spectrum = batch.Spectrum with { BreathingIntensity = v }; batch.Flags |= ApplyFlags.SpectrumChanged; }),
            Bool(Lookup("appearance.spectrum.glow"),
                () => prefs.Appearance.PlaybackSpectrum.Options.Glow,
                (batch, v) => { batch.Spectrum = batch.Spectrum with { Glow = v }; batch.Flags |= ApplyFlags.SpectrumChanged; }),

            // lyrics (40)
            Bool(Lookup("lyrics.isAutoEnabled"),
                () => prefs.IsAutoLyricsEnabled,
                (_, v) => prefs.IsAutoLyricsEnabled = v),
            Bool(Lookup("lyrics.autoSeparateTranslation"),
                () => prefs.AutoSeparateLyricTranslation,
                (_, v) => prefs.AutoSeparateLyricTranslation = v),
            Bool(Lookup("lyrics.showTranslation"),
                () => prefs.IsLyricsTranslationEnabled,
                (_, v) => prefs.IsLyricsTranslationEnabled = v),
            Bool(Lookup("lyrics.showPronunciation"),
                () => prefs.IsLyricsPronunciationEnabled,
                (_, v) => prefs.IsLyricsPronunciationEnabled = v),
            Bool(Lookup("lyrics.pronunciationMandarin"),
                () => prefs.IsMandarinPronunciationEnabled,
                (_, v) => prefs.IsMandarinPronunciationEnabled = v),
            Bool(Lookup("lyrics.pronunciationCantonese"),
                () => prefs.IsCantonesePronunciationEnabled,
                (_, v) => prefs.IsCantonesePronunciationEnabled = v),
            Bool(Lookup("lyrics.pronunciationJapanese"),
                () => prefs.IsJapanesePronunciationEnabled,
                (_, v) => prefs.IsJapanesePronunciationEnabled = v),
            Bool(Lookup("lyrics.pronunciationKorean"),
                () => prefs.IsKoreanPronunciationEnabled,
                (_, v) => prefs.IsKoreanPronunciationEnabled = v),
            StringSpec(Lookup("lyrics.localFormatOrder"), 64,
                () => prefs.LocalLyricsFormatOrder,
                s => SettingsValueCodec.TryNormalizeLocalLyricsFormatOrder(s, out string normalized) ? normalized : throw Invalid(),
                (_, v) => prefs.LocalLyricsFormatOrder = v),
            StringSpec(Lookup("lyrics.sourceOrder"), 64,
                () => prefs.LyricsSourceOrder,
                s => SettingsValueCodec.TryNormalizeLyricsSourceOrder(s, out string normalized) ? normalized : throw Invalid(),
                (_, v) => prefs.LyricsSourceOrder = v),
            Bool(Lookup("lyrics.useIndependentFont"),
                () => prefs.UseIndependentLyricsFont,
                (_, v) => prefs.UseIndependentLyricsFont = v),
            FontSpec(Lookup("lyrics.fontFamily"),
                () => prefs.FontFamily,
                (_, f) => prefs.FontFamily = f),
            Bool(Lookup("lyrics.isGlobalFontSizeEnabled"),
                () => prefs.IsGlobalFontSizeEnabled,
                (_, v) => prefs.IsGlobalFontSizeEnabled = v),
            Number(Lookup("lyrics.globalFontSize"),
                () => prefs.GlobalFontSize,
                (_, v) => prefs.GlobalFontSize = v),
            Int(Lookup("lyrics.fontWeight"),
                () => prefs.LyricsFontWeight,
                (_, v) => prefs.LyricsFontWeight = v),
            EnumSpec(Lookup("lyrics.alignment"),
                () => prefs.LyricsAlignment.ToString(),
                (_, idx, _) => prefs.LyricsAlignment = (CanvasHorizontalAlignment)idx),
            Int(Lookup("lyrics.margin"),
                () => (int)prefs.LyricsMargin.Left,
                (_, v) => prefs.LyricsMargin = new Thickness(v, 0, v, 0)),
            Bool(Lookup("lyrics.isCustomColorEnabled"),
                () => prefs.IsCustomLyricsColorEnabled,
                (_, v) => prefs.IsCustomLyricsColorEnabled = v),
            RgbColor(Lookup("lyrics.customColor"),
                () => SettingsValueCodec.FormatRgb(prefs.LyricsCustomColor),
                (_, c) => prefs.LyricsCustomColor = c),
            EnumSpec(Lookup("lyrics.wordByWordEffectMode"),
                () => prefs.WordByWordEffectMode.ToString(),
                (_, idx, _) => prefs.WordByWordEffectMode = (WordByWordEffectMode)idx),
            Bool(Lookup("lyrics.edgeFeatheringEnabled"),
                () => prefs.IsLyricsEdgeFeatheringEffectEnabled,
                (_, v) => prefs.IsLyricsEdgeFeatheringEffectEnabled = v),
            Bool(Lookup("lyrics.fanEnabled"),
                () => prefs.IsFanLyricsEnabled,
                (_, v) => prefs.IsFanLyricsEnabled = v),
            Int(Lookup("lyrics.fanAngle"),
                () => prefs.FanLyricsAngle,
                (_, v) => prefs.FanLyricsAngle = v),
            Bool(Lookup("lyrics.is3dEnabled"),
                () => prefs.Is3DLyricsEnabled,
                (_, v) => prefs.Is3DLyricsEnabled = v),
            Bool(Lookup("lyrics.isAuto3dEnabled"),
                () => prefs.IsAuto3DLyricsEnabled,
                (_, v) => prefs.IsAuto3DLyricsEnabled = v),
            Int(Lookup("lyrics.angle3dX"),
                () => prefs.Lyrics3DXAngle,
                (_, v) => prefs.Lyrics3DXAngle = v),
            Int(Lookup("lyrics.angle3dY"),
                () => prefs.Lyrics3DYAngle,
                (_, v) => prefs.Lyrics3DYAngle = v),
            Int(Lookup("lyrics.angle3dZ"),
                () => prefs.Lyrics3DZAngle,
                (_, v) => prefs.Lyrics3DZAngle = v),
            Int(Lookup("lyrics.depth3d"),
                () => prefs.Lyrics3DDepth,
                (_, v) => prefs.Lyrics3DDepth = v),
            Number(Lookup("lyrics.blurAmount"),
                () => prefs.LyricsBlurAmount,
                (_, v) => prefs.LyricsBlurAmount = (float)v),
            Number(Lookup("lyrics.charFloatAmount"),
                () => prefs.CharFloatAmount,
                (_, v) => prefs.CharFloatAmount = v),
            Number(Lookup("lyrics.charScaleAmount"),
                () => prefs.CharScaleAmount,
                (_, v) => prefs.CharScaleAmount = v),
            Number(Lookup("lyrics.glowAmount"),
                () => prefs.GlowAmount,
                (_, v) => prefs.GlowAmount = v),
            Number(Lookup("lyrics.longSyllableThreshold"),
                () => prefs.LongSyllableThreshold,
                (_, v) => prefs.LongSyllableThreshold = v),
            Number(Lookup("lyrics.playingLineTopOffsetPercent"),
                () => prefs.PlayingLineTopOffsetPercent,
                (_, v) => prefs.PlayingLineTopOffsetPercent = v),
            Number(Lookup("lyrics.translatedOpacityPercent"),
                () => prefs.TranslatedOpacityPercent,
                (_, v) => prefs.TranslatedOpacityPercent = v),
            Number(Lookup("lyrics.unplayedOpacityPercent"),
                () => prefs.UnplayedOpacityPercent,
                (_, v) => prefs.UnplayedOpacityPercent = v),
            Number(Lookup("lyrics.targetFrameRate"),
                () => prefs.TargetFrameRate,
                (_, v) => prefs.TargetFrameRate = v),
            EnumSpec(Lookup("lyrics.scrollEasingType"),
                () => prefs.ScrollEasingType.ToString(),
                (_, idx, _) => prefs.ScrollEasingType = (EasingType)idx),
            EnumSpec(Lookup("lyrics.scrollEasingMode"),
                () => prefs.ScrollEasingMode.ToString(),
                (_, idx, _) => prefs.ScrollEasingMode = (EaseMode)idx),

            // desktopLyrics (23)
            Bool(Lookup("desktopLyrics.enabled"),
                () => desktop.IsEnabled,
                (_, v) => desktop.IsEnabled = v),
            Bool(Lookup("desktopLyrics.locked"),
                () => desktop.IsLocked,
                (_, v) => desktop.IsLocked = v),
            Bool(Lookup("desktopLyrics.karaokeEnabled"),
                () => desktop.IsKaraokeEnabled,
                (_, v) => desktop.IsKaraokeEnabled = v),
            EnumSpec(Lookup("desktopLyrics.mode"),
                () => desktop.Mode == DesktopLyricsMode.Taskbar ? "Taskbar" : "Floating",
                (_, _, canonical) => desktop.Mode = canonical == "Taskbar" ? DesktopLyricsMode.Taskbar : DesktopLyricsMode.Floating),
            Bool(Lookup("desktopLyrics.autoHideFloatingOnPlayingDetail"),
                () => desktop.AutoHideFloatingOnPlayingDetail,
                (_, v) => desktop.AutoHideFloatingOnPlayingDetail = v),
            Bool(Lookup("desktopLyrics.autoHideTaskbarOnPlayingDetail"),
                () => desktop.AutoHideTaskbarOnPlayingDetail,
                (_, v) => desktop.AutoHideTaskbarOnPlayingDetail = v),
            Number(Lookup("desktopLyrics.fontSize"),
                () => prefs.DesktopLyricsFontSize,
                (batch, v) => { prefs.DesktopLyricsFontSize = v; batch.Flags |= ApplyFlags.DesktopLyricsStyleChanged; }),
            Int(Lookup("desktopLyrics.taskbarWidth"),
                () => prefs.DesktopLyricsTaskbarLyricsWidth,
                (_, v) => prefs.DesktopLyricsTaskbarLyricsWidth = v),
            Bool(Lookup("desktopLyrics.useIndependentFont"),
                () => prefs.UseIndependentDesktopLyricsFont,
                (batch, v) => { prefs.UseIndependentDesktopLyricsFont = v; batch.Flags |= ApplyFlags.DesktopLyricsStyleChanged; }),
            FontSpec(Lookup("desktopLyrics.fontFamily"),
                () => prefs.DesktopLyricsFontFamily,
                (batch, f) => { prefs.DesktopLyricsFontFamily = f; batch.Flags |= ApplyFlags.DesktopLyricsStyleChanged; }),
            Int(Lookup("desktopLyrics.fontWeight"),
                () => prefs.DesktopLyricsFontWeight,
                (batch, v) => { prefs.DesktopLyricsFontWeight = v; batch.Flags |= ApplyFlags.DesktopLyricsStyleChanged; }),
            Bool(Lookup("desktopLyrics.isCustomColorEnabled"),
                () => prefs.IsDesktopLyricsCustomColorEnabled,
                (batch, v) => { prefs.IsDesktopLyricsCustomColorEnabled = v; batch.Flags |= ApplyFlags.DesktopLyricsStyleChanged; }),
            RgbColor(Lookup("desktopLyrics.color"),
                () => SettingsValueCodec.FormatRgb(prefs.DesktopLyricsColor),
                (batch, c) => { prefs.DesktopLyricsColor = c; batch.Flags |= ApplyFlags.DesktopLyricsStyleChanged; }),
            Bool(Lookup("desktopLyrics.showTranslation"),
                () => prefs.IsDesktopLyricsTranslationEnabled,
                (batch, v) => { prefs.IsDesktopLyricsTranslationEnabled = v; batch.Flags |= ApplyFlags.DesktopLyricsStyleChanged; }),
            Bool(Lookup("desktopLyrics.showPronunciation"),
                () => prefs.IsDesktopLyricsPronunciationEnabled,
                (batch, v) => { prefs.IsDesktopLyricsPronunciationEnabled = v; batch.Flags |= ApplyFlags.DesktopLyricsStyleChanged; }),
            Bool(Lookup("desktopLyrics.glowEnabled"),
                () => prefs.IsDesktopLyricsGlowEnabled,
                (batch, v) => { prefs.IsDesktopLyricsGlowEnabled = v; batch.Flags |= ApplyFlags.DesktopLyricsStyleChanged; }),
            Bool(Lookup("desktopLyrics.charFloatEnabled"),
                () => prefs.IsDesktopLyricsCharFloatEnabled,
                (batch, v) => { prefs.IsDesktopLyricsCharFloatEnabled = v; batch.Flags |= ApplyFlags.DesktopLyricsStyleChanged; }),
            Bool(Lookup("desktopLyrics.charScaleEnabled"),
                () => prefs.IsDesktopLyricsCharScaleEnabled,
                (batch, v) => { prefs.IsDesktopLyricsCharScaleEnabled = v; batch.Flags |= ApplyFlags.DesktopLyricsStyleChanged; }),
            Number(Lookup("desktopLyrics.longSyllableThreshold"),
                () => prefs.DesktopLyricsLongSyllableThreshold,
                (batch, v) => { prefs.DesktopLyricsLongSyllableThreshold = v; batch.Flags |= ApplyFlags.DesktopLyricsStyleChanged; }),
            Number(Lookup("desktopLyrics.glowAmount"),
                () => prefs.DesktopLyricsGlowAmount,
                (batch, v) => { prefs.DesktopLyricsGlowAmount = v; batch.Flags |= ApplyFlags.DesktopLyricsStyleChanged; }),
            Number(Lookup("desktopLyrics.charFloatAmount"),
                () => prefs.DesktopLyricsCharFloatAmount,
                (batch, v) => { prefs.DesktopLyricsCharFloatAmount = v; batch.Flags |= ApplyFlags.DesktopLyricsStyleChanged; }),
            Number(Lookup("desktopLyrics.charScaleAmount"),
                () => prefs.DesktopLyricsCharScaleAmount,
                (batch, v) => { prefs.DesktopLyricsCharScaleAmount = v; batch.Flags |= ApplyFlags.DesktopLyricsStyleChanged; }),
            Number(Lookup("desktopLyrics.shadowAmount"),
                () => prefs.DesktopLyricsShadowAmount,
                (batch, v) => { prefs.DesktopLyricsShadowAmount = v; batch.Flags |= ApplyFlags.DesktopLyricsStyleChanged; }),

            // audio (9)
            Int(Lookup("audio.latency"),
                () => prefs.Latency,
                (batch, v) => { prefs.Latency = v; batch.Flags |= ApplyFlags.OutputSettingsChanged; }),
            Bool(Lookup("audio.isFadeEnabled"),
                () => prefs.IsFadeEnabled,
                (_, v) => prefs.IsFadeEnabled = v),
            EnumSpec(Lookup("audio.spectralEnhancement"),
                () => SpectralModes[Math.Clamp(audio.SpectralEnhancement, 0, SpectralModes.Length - 1)],
                (_, idx, _) => audio.SpectralEnhancement = idx),
            Bool(Lookup("audio.mqaCoreEnabled"),
                () => audio.MqaCoreEnabled,
                (_, v) => audio.MqaCoreEnabled = v,
                LicenseFeature.MqaCore),
            Int(Lookup("audio.dsdGain"),
                () => prefs.DsdGain,
                (_, v) => prefs.DsdGain = v),
            Int(Lookup("audio.dsdPcmFreq"),
                () => prefs.DsdPcmFreq,
                (_, v) => prefs.DsdPcmFreq = v),
            DspBool(Lookup("audio.transitionEnabled"),
                d => d.GaplessPlayback,
                (d, v) => d with { GaplessPlayback = v }),
            EnumSpec(Lookup("audio.transitionStyle"),
                () => Enum.IsDefined(AppSettings.Dsp.TransitionStyle) ? AppSettings.Dsp.TransitionStyle.ToString() : "Gapless",
                (batch, idx, _) =>
                {
                    batch.Dsp = batch.Dsp with { TransitionStyle = (TrackTransitionStyle)idx };
                    batch.Flags |= ApplyFlags.DspSettingsChanged;
                }),
            DspInt(Lookup("audio.crossfadeMs"),
                d => d.CrossfadeMilliseconds,
                (d, v) => d with { CrossfadeMilliseconds = v }),

            // dsp (23)
            DspBool(Lookup("dsp.enabled"),
                d => d.IsEnabled,
                (d, v) => d with { IsEnabled = v }),
            EnumSpec(Lookup("dsp.resampleMode"),
                () => Enum.IsDefined(AppSettings.Dsp.ResampleMode) ? AppSettings.Dsp.ResampleMode.ToString() : "Source",
                (batch, idx, _) =>
                {
                    batch.Dsp = batch.Dsp with { ResampleMode = (PcmResampleMode)idx };
                    batch.Flags |= ApplyFlags.DspSettingsChanged;
                }),
            DspInt(Lookup("dsp.resampleTargetRate"),
                d => d.ResampleTargetRate,
                (d, v) => d with { ResampleTargetRate = v }),
            DspBool(Lookup("dsp.truePeakLimiterEnabled"),
                d => d.TruePeakLimiterEnabled,
                (d, v) => d with { TruePeakLimiterEnabled = v }),
            DspNumber(Lookup("dsp.truePeakCeilingDb"),
                d => d.TruePeakCeilingDb,
                (d, v) => d with { TruePeakCeilingDb = v }),
            DspBool(Lookup("dsp.ditherEnabled"),
                d => d.DitherEnabled,
                (d, v) => d with { DitherEnabled = v }),
            DspNumber(Lookup("dsp.playbackRate"),
                d => d.PlaybackRate,
                (d, v) => d with { PlaybackRate = v }),
            DspBool(Lookup("dsp.compressorEnabled"),
                d => d.CompressorEnabled,
                (d, v) => d with { CompressorEnabled = v }),
            DspNumber(Lookup("dsp.compressorThresholdDb"),
                d => d.CompressorThresholdDb,
                (d, v) => d with { CompressorThresholdDb = v }),
            DspNumber(Lookup("dsp.compressorRatio"),
                d => d.CompressorRatio,
                (d, v) => d with { CompressorRatio = v }),
            DspNumber(Lookup("dsp.compressorMakeupDb"),
                d => d.CompressorMakeupDb,
                (d, v) => d with { CompressorMakeupDb = v }),
            DspBool(Lookup("dsp.normalizeLoudness"),
                d => d.NormalizeLoudness,
                (d, v) => d with { NormalizeLoudness = v },
                LicenseFeature.LoudnessNormalization),
            DspNumber(Lookup("dsp.targetLufs"),
                d => d.TargetLufs,
                (d, v) => d with { TargetLufs = v },
                LicenseFeature.LoudnessNormalization),
            DspBool(Lookup("dsp.autoPreamp"),
                d => d.ToUnifiedGain().AutoPreamp == true,
                (d, v) => d.ToUnifiedGain() with { AutoPreamp = v, ConvolutionTrimDb = 0, AutoConvolutionHeadroom = false },
                LicenseFeature.Preamp),
            DspNumber(Lookup("dsp.headroomDb"),
                d => d.ToUnifiedGain().HeadroomDb,
                (d, v) => d.ToUnifiedGain() with { HeadroomDb = v, ConvolutionTrimDb = 0, AutoConvolutionHeadroom = false },
                LicenseFeature.Preamp),
            DspNumber(Lookup("dsp.balance"),
                d => d.Balance,
                (d, v) => d with { Balance = v },
                LicenseFeature.Balance),
            DspBool(Lookup("dsp.swapChannels"),
                d => d.SwapChannels,
                (d, v) => d with { SwapChannels = v },
                LicenseFeature.ChannelSwap),
            DspBool(Lookup("dsp.mono"),
                d => d.Mono,
                (d, v) => d with { Mono = v },
                LicenseFeature.Mono),
            DspNumber(Lookup("dsp.crossfeed"),
                d => d.Crossfeed,
                (d, v) => d with { Crossfeed = v },
                LicenseFeature.Crossfeed),
            DspNumber(Lookup("dsp.crossfeedCutoffHz"),
                d => d.CrossfeedCutoffHz,
                (d, v) => d with { CrossfeedCutoffHz = v },
                LicenseFeature.Crossfeed),
            DspNumber(Lookup("dsp.stereoWidth"),
                d => d.StereoWidth,
                (d, v) => d with { StereoWidth = v },
                LicenseFeature.StereoWidth),
            DspBool(Lookup("dsp.concertHallEnabled"),
                d => d.ConcertHallEnabled,
                (d, v) => d with { ConcertHallEnabled = v }),
            EnumSpec(Lookup("dsp.sceneEqualizer"),
                () => Enum.IsDefined(AppSettings.SceneEqualizer) ? AppSettings.SceneEqualizer.ToString() : "Personal",
                (batch, idx, _) =>
                {
                    AppSettings.SceneEqualizer = (SceneEqualizer)idx;
                    batch.Flags |= ApplyFlags.SceneEqualizerChanged;
                })
        ];
    }
}
