#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using AnimatedWin2dControls.Background;

namespace WinUIMusicPlayer.Services.Shaders;

public sealed class ShaderPluginManifest
{
    [JsonPropertyName("schemaVersion")]
    public int SchemaVersion { get; set; }

    [JsonPropertyName("id")]
    public string? Id { get; set; }

    [JsonPropertyName("version")]
    public string? Version { get; set; }

    [JsonPropertyName("minHostVersion")]
    public string? MinHostVersion { get; set; }

    [JsonPropertyName("name")]
    public Dictionary<string, string>? Name { get; set; }

    [JsonPropertyName("description")]
    public Dictionary<string, string>? Description { get; set; }

    [JsonPropertyName("author")]
    public string? Author { get; set; }

    [JsonPropertyName("license")]
    public string? License { get; set; }

    [JsonPropertyName("homepage")]
    public string? Homepage { get; set; }

    [JsonPropertyName("entry")]
    public string? Entry { get; set; }

    [JsonPropertyName("precompiled")]
    public string? Precompiled { get; set; }

    [JsonPropertyName("precompiledHash")]
    public string? PrecompiledHash { get; set; }

    [JsonPropertyName("render")]
    public ShaderPluginRenderManifest? Render { get; set; }

    [JsonPropertyName("capabilities")]
    public ShaderPluginCapabilitiesManifest? Capabilities { get; set; }

    [JsonPropertyName("textures")]
    public List<ShaderPluginTextureManifest>? Textures { get; set; }

    [JsonPropertyName("parameters")]
    public List<ShaderPluginParameterManifest>? Parameters { get; set; }
}

public sealed class ShaderPluginRenderManifest
{
    [JsonPropertyName("hdrMode")]
    public string? HdrMode { get; set; }

    [JsonPropertyName("renderScale")]
    public float? RenderScale { get; set; }

    [JsonPropertyName("postBlurRatio")]
    public float? PostBlurRatio { get; set; }

    [JsonPropertyName("previewTime")]
    public float? PreviewTime { get; set; }
}

public sealed class ShaderPluginCapabilitiesManifest
{
    [JsonPropertyName("needsArtwork")]
    public bool NeedsArtwork { get; set; }

    [JsonPropertyName("needsAudio")]
    public bool NeedsAudio { get; set; }
}

public sealed class ShaderPluginTextureManifest
{
    [JsonPropertyName("slot")]
    public int Slot { get; set; }

    [JsonPropertyName("file")]
    public string? File { get; set; }

    [JsonPropertyName("filter")]
    public string? Filter { get; set; }

    [JsonPropertyName("address")]
    public string? Address { get; set; }
}

public sealed class ShaderPluginParameterManifest
{
    [JsonPropertyName("key")]
    public string? Key { get; set; }

    [JsonPropertyName("type")]
    public string? Type { get; set; }

    [JsonPropertyName("label")]
    public Dictionary<string, string>? Label { get; set; }

    [JsonPropertyName("default")]
    public double Default { get; set; }

    [JsonPropertyName("min")]
    public double? Min { get; set; }

    [JsonPropertyName("max")]
    public double? Max { get; set; }

    [JsonPropertyName("step")]
    public double? Step { get; set; }

    [JsonPropertyName("options")]
    public List<Dictionary<string, string>>? Options { get; set; }
}

public sealed class ShaderActiveProbeRecord
{
    [JsonPropertyName("pluginId")]
    public string PluginId { get; set; } = string.Empty;

    [JsonPropertyName("contentHash")]
    public string ContentHash { get; set; } = string.Empty;

    [JsonPropertyName("startedAtUtc")]
    public DateTimeOffset StartedAtUtc { get; set; }
}

public sealed class ShaderQuarantineEntry
{
    [JsonPropertyName("pluginId")]
    public string PluginId { get; set; } = string.Empty;

    [JsonPropertyName("contentHash")]
    public string ContentHash { get; set; } = string.Empty;

    [JsonPropertyName("reason")]
    public string Reason { get; set; } = string.Empty;

    [JsonPropertyName("quarantinedAtUtc")]
    public DateTimeOffset QuarantinedAtUtc { get; set; }
}

public sealed class ShaderQuarantineState
{
    [JsonPropertyName("entries")]
    public List<ShaderQuarantineEntry> Entries { get; set; } = [];
}

[JsonSourceGenerationOptions(WriteIndented = true, PropertyNameCaseInsensitive = true)]
[JsonSerializable(typeof(ShaderPluginManifest))]
[JsonSerializable(typeof(ShaderActiveProbeRecord))]
[JsonSerializable(typeof(ShaderQuarantineState))]
public partial class ShaderPluginManifestJsonContext : JsonSerializerContext
{
}

public static partial class ShaderPluginManifestValidator
{
    public const int SupportedSchemaVersion = 1;
    public const int MaxParameters = 16;
    public const int MaxTextures = 4;

    private static readonly HashSet<string> AllowedTextureExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".png", ".jpg", ".jpeg", ".webp"
    };

    private static readonly HashSet<string> ReservedWindowsNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9"
    };

    [GeneratedRegex("^[a-z0-9][a-z0-9._-]{2,63}$", RegexOptions.CultureInvariant)]
    private static partial Regex ValidIdRegex();

    [GeneratedRegex("^[A-Za-z_][A-Za-z0-9_]{0,39}$", RegexOptions.CultureInvariant)]
    private static partial Regex ValidParamKeyRegex();

    public static bool TryValidate(
        ShaderPluginManifest manifest,
        Version hostVersion,
        out BackgroundShaderStatus failureStatus,
        out string? errorMessage,
        out BackgroundShaderCapabilities capabilities,
        out BackgroundShaderRenderConfig renderConfig,
        out List<ShaderParameterDefinition> parameters)
    {
        capabilities = BackgroundShaderCapabilities.None;
        renderConfig = BackgroundShaderRenderConfig.Default;
        parameters = [];

        if (manifest.SchemaVersion != SupportedSchemaVersion)
        {
            failureStatus = BackgroundShaderStatus.ManifestInvalid;
            errorMessage = $"Unsupported schemaVersion '{manifest.SchemaVersion}'. Expected {SupportedSchemaVersion}.";
            return false;
        }

        string id = (manifest.Id ?? string.Empty).Trim();
        if (!ValidIdRegex().IsMatch(id) ||
            id.StartsWith(BackgroundShaderId.BuiltInPrefix, StringComparison.OrdinalIgnoreCase) ||
            ReservedWindowsNames.Contains(id) ||
            id.Contains("..", StringComparison.Ordinal))
        {
            failureStatus = BackgroundShaderStatus.ManifestInvalid;
            errorMessage = $"Invalid plugin id '{manifest.Id}'. Must match ^[a-z0-9][a-z0-9._-]{{2,63}}$.";
            return false;
        }

        if (!string.IsNullOrWhiteSpace(manifest.MinHostVersion))
        {
            if (!TryParseVersion(manifest.MinHostVersion, out var minVersion))
            {
                failureStatus = BackgroundShaderStatus.ManifestInvalid;
                errorMessage = $"Invalid minHostVersion '{manifest.MinHostVersion}'.";
                return false;
            }
            if (NormalizeVersion(hostVersion) < minVersion)
            {
                failureStatus = BackgroundShaderStatus.UnsupportedHostVersion;
                errorMessage = $"Requires host version >= {minVersion} (current: {NormalizeVersion(hostVersion)}).";
                return false;
            }
        }

        string entryExt = Path.GetExtension((manifest.Entry ?? string.Empty).Trim());
        if (string.IsNullOrWhiteSpace(manifest.Entry) ||
            (!string.Equals(entryExt, ".hlsl", StringComparison.OrdinalIgnoreCase) &&
             !string.Equals(entryExt, ".cso", StringComparison.OrdinalIgnoreCase)))
        {
            failureStatus = BackgroundShaderStatus.ManifestInvalid;
            errorMessage = "manifest.entry must specify a relative .hlsl or .cso file.";
            return false;
        }

        if (!string.IsNullOrWhiteSpace(manifest.Precompiled) &&
            !string.Equals(Path.GetExtension(manifest.Precompiled.Trim()), ".cso", StringComparison.OrdinalIgnoreCase))
        {
            failureStatus = BackgroundShaderStatus.ManifestInvalid;
            errorMessage = "manifest.precompiled must specify a relative .cso file.";
            return false;
        }

        if (manifest.Name is null || manifest.Name.Count == 0)
        {
            failureStatus = BackgroundShaderStatus.ManifestInvalid;
            errorMessage = "manifest.name must contain at least a 'default' entry.";
            return false;
        }

        var hdrMode = BackgroundShaderHdrMode.AutoSdr;
        float renderScale = 1f;
        float postBlurRatio = 0f;
        float previewTime = 1f;
        if (manifest.Render is { } r)
        {
            if (!string.IsNullOrWhiteSpace(r.HdrMode))
            {
                if (string.Equals(r.HdrMode.Trim(), "native", StringComparison.OrdinalIgnoreCase))
                    hdrMode = BackgroundShaderHdrMode.Native;
                else if (string.Equals(r.HdrMode.Trim(), "auto-sdr", StringComparison.OrdinalIgnoreCase))
                    hdrMode = BackgroundShaderHdrMode.AutoSdr;
                else
                {
                    failureStatus = BackgroundShaderStatus.ManifestInvalid;
                    errorMessage = $"Invalid render.hdrMode '{r.HdrMode}'. Expected 'auto-sdr' or 'native'.";
                    return false;
                }
            }

            if (r.RenderScale.HasValue)
            {
                if (!float.IsFinite(r.RenderScale.Value) || r.RenderScale.Value is < 0.25f or > 1f)
                {
                    failureStatus = BackgroundShaderStatus.ManifestInvalid;
                    errorMessage = "render.renderScale must be between 0.25 and 1.0.";
                    return false;
                }
                renderScale = r.RenderScale.Value;
            }

            if (r.PostBlurRatio.HasValue)
            {
                if (!float.IsFinite(r.PostBlurRatio.Value) || r.PostBlurRatio.Value is < 0f or > 0.15f)
                {
                    failureStatus = BackgroundShaderStatus.ManifestInvalid;
                    errorMessage = "render.postBlurRatio must be between 0.0 and 0.15.";
                    return false;
                }
                postBlurRatio = r.PostBlurRatio.Value;
            }

            if (r.PreviewTime.HasValue)
            {
                if (!float.IsFinite(r.PreviewTime.Value) || r.PreviewTime.Value is < 0f or > 3600f)
                {
                    failureStatus = BackgroundShaderStatus.ManifestInvalid;
                    errorMessage = "render.previewTime must be between 0 and 3600 seconds.";
                    return false;
                }
                previewTime = r.PreviewTime.Value;
            }
        }
        renderConfig = new BackgroundShaderRenderConfig(hdrMode, renderScale, postBlurRatio, previewTime);

        if (manifest.Capabilities is { } c)
            capabilities = new BackgroundShaderCapabilities(c.NeedsArtwork, c.NeedsAudio);

        if (manifest.Textures is { Count: > 0 } textures)
        {
            if (textures.Count > MaxTextures)
            {
                failureStatus = BackgroundShaderStatus.ManifestInvalid;
                errorMessage = $"Too many textures ({textures.Count}). Maximum allowed is {MaxTextures}.";
                return false;
            }

            var usedSlots = new HashSet<int>();
            foreach (var tex in textures)
            {
                if (tex is null)
                {
                    failureStatus = BackgroundShaderStatus.ManifestInvalid;
                    errorMessage = "manifest.textures must not contain null entries.";
                    return false;
                }
                if (tex.Slot is < 0 or >= MaxTextures || !usedSlots.Add(tex.Slot))
                {
                    failureStatus = BackgroundShaderStatus.ManifestInvalid;
                    errorMessage = $"Invalid or duplicate texture slot '{tex.Slot}'.";
                    return false;
                }
                string ext = Path.GetExtension(tex.File ?? string.Empty);
                if (string.IsNullOrWhiteSpace(tex.File) || !AllowedTextureExtensions.Contains(ext))
                {
                    failureStatus = BackgroundShaderStatus.ManifestInvalid;
                    errorMessage = $"Unsupported texture file '{tex.File}'. Allowed: .png, .jpg, .jpeg, .webp.";
                    return false;
                }
            }
        }

        if (manifest.Parameters is { Count: > 0 } paramList)
        {
            if (paramList.Count > MaxParameters)
            {
                failureStatus = BackgroundShaderStatus.ManifestInvalid;
                errorMessage = $"Too many parameters ({paramList.Count}). Maximum allowed is {MaxParameters}.";
                return false;
            }

            var seenKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var p in paramList)
            {
                if (p is null)
                {
                    failureStatus = BackgroundShaderStatus.ManifestInvalid;
                    errorMessage = "manifest.parameters must not contain null entries.";
                    return false;
                }
                string key = (p.Key ?? string.Empty).Trim();
                if (!ValidParamKeyRegex().IsMatch(key) || !seenKeys.Add(key))
                {
                    failureStatus = BackgroundShaderStatus.ManifestInvalid;
                    errorMessage = $"Invalid or duplicate parameter key '{p.Key}'.";
                    return false;
                }

                var labels = p.Label is { Count: > 0 }
                    ? new Dictionary<string, string>(p.Label, StringComparer.OrdinalIgnoreCase)
                    : new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["default"] = key };

                string typeText = (p.Type ?? string.Empty).Trim().ToLowerInvariant();
                switch (typeText)
                {
                    case "slider":
                        double min = p.Min ?? 0.0;
                        double max = p.Max ?? 1.0;
                        double step = p.Step ?? 0.01;
                        if (!double.IsFinite(min) || !double.IsFinite(max) || !double.IsFinite(step) ||
                            max <= min || step <= 0)
                        {
                            failureStatus = BackgroundShaderStatus.ManifestInvalid;
                            errorMessage = $"Invalid slider bounds for parameter '{key}'.";
                            return false;
                        }
                        double defSlider = double.IsFinite(p.Default) ? Math.Clamp(p.Default, min, max) : min;
                        parameters.Add(new ShaderParameterDefinition(key, ShaderParameterType.Slider, labels, defSlider, min, max, step, null));
                        break;

                    case "toggle":
                        double defToggle = p.Default >= 0.5 ? 1.0 : 0.0;
                        parameters.Add(new ShaderParameterDefinition(key, ShaderParameterType.Toggle, labels, defToggle, 0.0, 1.0, 1.0, null));
                        break;

                    case "choice":
                        if (p.Options is not { Count: > 0 } opts)
                        {
                            failureStatus = BackgroundShaderStatus.ManifestInvalid;
                            errorMessage = $"Choice parameter '{key}' must specify at least one option.";
                            return false;
                        }
                        var choiceMaps = new List<IReadOnlyDictionary<string, string>>(opts.Count);
                        foreach (var opt in opts)
                        {
                            if (opt is null)
                            {
                                failureStatus = BackgroundShaderStatus.ManifestInvalid;
                                errorMessage = $"Choice parameter '{key}' must not contain null options.";
                                return false;
                            }
                            choiceMaps.Add(new Dictionary<string, string>(opt, StringComparer.OrdinalIgnoreCase));
                        }
                        double defChoice = double.IsFinite(p.Default) ? Math.Clamp(Math.Round(p.Default), 0, opts.Count - 1) : 0.0;
                        parameters.Add(new ShaderParameterDefinition(key, ShaderParameterType.Choice, labels, defChoice, 0.0, opts.Count - 1, 1.0, choiceMaps));
                        break;

                    default:
                        failureStatus = BackgroundShaderStatus.ManifestInvalid;
                        errorMessage = $"Unsupported parameter type '{p.Type}' for '{key}'.";
                        return false;
                }
            }
        }

        failureStatus = BackgroundShaderStatus.Ready;
        errorMessage = null;
        return true;
    }

    public static Version NormalizeVersion(Version version)
        => new(
            Math.Max(0, version.Major),
            Math.Max(0, version.Minor),
            Math.Max(0, version.Build),
            Math.Max(0, version.Revision));

    public static bool TryParseVersion(string text, out Version version)
    {
        string cleaned = text.Trim();
        int suffix = cleaned.IndexOfAny(['-', '+']);
        if (suffix > 0)
            cleaned = cleaned[..suffix];
        if (Version.TryParse(cleaned, out var parsed))
        {
            version = NormalizeVersion(parsed);
            return true;
        }
        version = new Version(0, 0, 0, 0);
        return false;
    }
}
