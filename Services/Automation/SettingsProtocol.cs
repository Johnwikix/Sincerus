using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace WinUIMusicPlayer.Services.Automation;

internal static class SettingsCategories
{
    internal static readonly string[] All = ["general", "appearance", "lyrics", "desktopLyrics", "audio", "dsp"];

    internal static bool IsValid(string? value) =>
        value is not null && Array.IndexOf(All, value) >= 0;
}

internal sealed record SettingsCommand(
    string Action,
    string? Category = null,
    string[]? Keys = null,
    Dictionary<string, JsonElement>? Values = null,
    bool? DryRun = null,
    string? View = null,
    bool? Details = null)
{
    [JsonIgnore] internal bool Writes => Action is "set" or "reset";
    [JsonIgnore] internal bool Mutates => Writes && DryRun != true;

    internal static bool IsValidKey(string? key)
    {
        if (string.IsNullOrEmpty(key) || key.Length > 64) return false;
        if (key[0] == '.' || key[^1] == '.') return false;
        bool prevDot = false;
        foreach (char c in key)
        {
            if (c == '.')
            {
                if (prevDot) return false;
                prevDot = true;
            }
            else if (char.IsAsciiLetterOrDigit(c))
            {
                prevDot = false;
            }
            else
            {
                return false;
            }
        }
        return true;
    }

    internal void Validate()
    {
        static InvalidDataException Invalid() => new("invalid_arguments");
        if (View != null && (Action != "get" || View is not ("saved" or "live"))) throw Invalid();
        switch (Action)
        {
            case "list":
                if (Keys != null || Values != null || DryRun != null) throw Invalid();
                if (Category != null && !SettingsCategories.IsValid(Category)) throw Invalid();
                break;

            case "get":
                if (Category != null || Values != null || DryRun != null) throw Invalid();
                if (Keys is not { Length: >= 1 and <= 64 }) throw Invalid();
                ValidateKeys(Keys);
                break;

            case "set":
                if (Category != null || Keys != null) throw Invalid();
                if (Values is not { Count: >= 1 and <= 32 }) throw Invalid();
                foreach (var (key, value) in Values)
                {
                    if (!IsValidKey(key)) throw Invalid();
                    switch (value.ValueKind)
                    {
                        case JsonValueKind.True:
                        case JsonValueKind.False:
                            break;
                        case JsonValueKind.Number:
                            if (!value.TryGetDouble(out double d) || !double.IsFinite(d)) throw Invalid();
                            break;
                        case JsonValueKind.String:
                            string? s = value.GetString();
                            if (s == null || s.Length > 256 || s.Any(char.IsControl)) throw Invalid();
                            break;
                        default:
                            throw Invalid();
                    }
                }
                break;

            case "reset":
                if (Values != null) throw Invalid();
                if ((Keys != null) == (Category != null)) throw Invalid();
                if (Category != null && !SettingsCategories.IsValid(Category)) throw Invalid();
                if (Keys != null)
                {
                    if (Keys.Length is < 1 or > 64) throw Invalid();
                    ValidateKeys(Keys);
                }
                break;

            default:
                throw Invalid();
        }
    }

    private static void ValidateKeys(string[] keys)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (string key in keys)
            if (!IsValidKey(key) || !seen.Add(key))
                throw new InvalidDataException("invalid_arguments");
    }
}

internal sealed record SettingItem(
    string Key,
    string Category,
    string Type,
    JsonElement Value,
    JsonElement DefaultValue,
    double? Min = null,
    double? Max = null,
    string[]? AllowedValues = null,
    int[]? AllowedInts = null,
    double[]? AllowedNumbers = null,
    bool? RestartRequired = null,
    bool? LicenseRestricted = null,
    bool? OfflineRead = null,
    bool? OfflineWrite = null,
    string? LicenseStatus = null,
    string? UnavailableReason = null);

internal sealed record SettingChange(
    string Key,
    JsonElement Before,
    JsonElement After,
    bool Changed,
    bool? RestartRequired = null);

internal sealed record SettingsResult(
    string Action,
    bool? DryRun = null,
    List<SettingItem>? Items = null,
    List<SettingChange>? Changes = null,
    bool? Persisted = null,
    string? View = null,
    string? EffectiveAt = null,
    string[]? BlockingKeys = null);

internal static class SettingsJson
{
    internal static JsonElement ToElement(bool value) =>
        JsonSerializer.SerializeToElement(value, AutomationJson.Default.Boolean);

    internal static JsonElement ToElement(int value) =>
        JsonSerializer.SerializeToElement(value, AutomationJson.Default.Int32);

    internal static JsonElement ToElement(double value) =>
        JsonSerializer.SerializeToElement(value, AutomationJson.Default.Double);

    internal static JsonElement ToElement(string value) =>
        JsonSerializer.SerializeToElement(value, AutomationJson.Default.String);

    internal static bool ElementsEqual(JsonElement a, JsonElement b) => (a.ValueKind, b.ValueKind) switch
    {
        (JsonValueKind.True, JsonValueKind.True) => true,
        (JsonValueKind.False, JsonValueKind.False) => true,
        (JsonValueKind.Number, JsonValueKind.Number) =>
            a.TryGetDouble(out double da) && b.TryGetDouble(out double db) && da.Equals(db),
        (JsonValueKind.String, JsonValueKind.String) =>
            string.Equals(a.GetString(), b.GetString(), StringComparison.Ordinal),
        _ => false
    };
}
