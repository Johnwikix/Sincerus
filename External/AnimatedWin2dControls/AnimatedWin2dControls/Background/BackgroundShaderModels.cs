#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;

namespace AnimatedWin2dControls.Background;

public enum BackgroundShaderStatus
{
    Ready,
    ManifestInvalid,
    UnsupportedHostVersion,
    CompileFailed,
    DuplicateId,
    Quarantined
}

public enum BackgroundShaderHdrMode
{
    AutoSdr,
    Native
}

public enum ShaderParameterType
{
    Slider,
    Toggle,
    Choice
}

public sealed record ShaderParameterDefinition(
    string Key,
    ShaderParameterType Type,
    IReadOnlyDictionary<string, string> Labels,
    double DefaultValue,
    double Min,
    double Max,
    double Step,
    IReadOnlyList<IReadOnlyDictionary<string, string>>? Choices)
{
    public string ResolveLabel(string? cultureName)
        => BackgroundShaderLocalization.Resolve(Labels, cultureName, Key);

    public string ResolveChoiceLabel(int index, string? cultureName)
    {
        if (Choices is null || (uint)index >= Choices.Count)
            return index.ToString(CultureInfo.InvariantCulture);
        return BackgroundShaderLocalization.Resolve(Choices[index], cultureName, index.ToString(CultureInfo.InvariantCulture));
    }
}

public sealed record ShaderTextureBinding(
    int Slot,
    string RelativePath,
    bool LinearFilter,
    bool WrapAddress,
    byte[]? ImageBytes,
    int DecodedWidth = 0,
    int DecodedHeight = 0,
    byte[]? Rgba8Pixels = null);

public sealed record BackgroundShaderCapabilities(bool NeedsArtwork, bool NeedsAudio)
{
    public static readonly BackgroundShaderCapabilities None = new(false, false);
}

public sealed record BackgroundShaderRenderConfig(
    BackgroundShaderHdrMode HdrMode,
    float RenderScale,
    float PostBlurRatio,
    float PreviewTime)
{
    public static readonly BackgroundShaderRenderConfig Default = new(BackgroundShaderHdrMode.AutoSdr, 1f, 0f, 1f);
}

public sealed record BackgroundShaderDescriptor(
    string Id,
    bool IsBuiltIn,
    BackgroundShaderStatus Status,
    string Version,
    string Author,
    IReadOnlyDictionary<string, string> LocalizedNames,
    IReadOnlyDictionary<string, string> LocalizedDescriptions,
    BackgroundShaderCapabilities Capabilities,
    BackgroundShaderRenderConfig Render,
    IReadOnlyList<ShaderParameterDefinition> Parameters,
    string? PluginDirectory = null,
    string? ContentHash = null,
    string? ErrorMessage = null)
{
    public string ResolveLocalizedName(string? cultureName)
        => BackgroundShaderLocalization.Resolve(LocalizedNames, cultureName, Id);

    public string ResolveLocalizedDescription(string? cultureName)
        => BackgroundShaderLocalization.Resolve(LocalizedDescriptions, cultureName, string.Empty);
}

public sealed class CompiledShaderPluginPayload
{
    public CompiledShaderPluginPayload(
        byte[] bytecode,
        IReadOnlyList<ShaderTextureBinding> textures,
        BackgroundShaderDescriptor descriptor)
    {
        Bytecode = bytecode;
        Textures = textures;
        Descriptor = descriptor;
    }

    public byte[] Bytecode { get; }
    public IReadOnlyList<ShaderTextureBinding> Textures { get; }
    public BackgroundShaderDescriptor Descriptor { get; }
}

internal static class BackgroundShaderLocalization
{
    public static string Resolve(IReadOnlyDictionary<string, string>? map, string? cultureName, string fallback)
    {
        if (map is null || map.Count == 0)
            return fallback;

        if (!string.IsNullOrWhiteSpace(cultureName))
        {
            if (TryGetIgnoreCase(map, cultureName, out string? exact) && !string.IsNullOrWhiteSpace(exact))
                return exact;

            int dash = cultureName.IndexOf('-');
            if (dash > 0)
            {
                string prefix = cultureName[..dash];
                if (TryGetIgnoreCase(map, prefix, out string? neutral) && !string.IsNullOrWhiteSpace(neutral))
                    return neutral;
            }
        }

        if (TryGetIgnoreCase(map, "default", out string? def) && !string.IsNullOrWhiteSpace(def))
            return def;
        if (TryGetIgnoreCase(map, "en", out string? en) && !string.IsNullOrWhiteSpace(en))
            return en;

        foreach (var value in map.Values)
        {
            if (!string.IsNullOrWhiteSpace(value))
                return value;
        }

        return fallback;
    }

    private static bool TryGetIgnoreCase(IReadOnlyDictionary<string, string> map, string key, out string? value)
    {
        if (map.TryGetValue(key, out value))
            return true;

        foreach (var pair in map)
        {
            if (string.Equals(pair.Key, key, StringComparison.OrdinalIgnoreCase))
            {
                value = pair.Value;
                return true;
            }
        }

        value = null;
        return false;
    }
}

public static class BackgroundShaderCatalog
{
    public static BackgroundShaderDescriptor[] BuiltIns() =>
        [
            CreateBuiltIn(BackgroundShaderId.Fluid, "Fluid", "流体", BackgroundShaderCapabilities.None),
            CreateBuiltIn(BackgroundShaderId.PS3XMB, "PS3 XMB", "PS3 XMB", BackgroundShaderCapabilities.None),
            CreateBuiltIn(BackgroundShaderId.RotatingMesh, "Rotating Mesh", "旋转网格", new BackgroundShaderCapabilities(NeedsArtwork: true, NeedsAudio: false)),
            CreateBuiltIn(BackgroundShaderId.LiquidFlow, "Liquid Flow", "液体流动", BackgroundShaderCapabilities.None),
            CreateBuiltIn(BackgroundShaderId.WavyBackground, "Wavy Background", "波浪背景", BackgroundShaderCapabilities.None),
        ];

    private static BackgroundShaderDescriptor CreateBuiltIn(
        string id,
        string defaultName,
        string zhName,
        BackgroundShaderCapabilities capabilities)
    {
        return new BackgroundShaderDescriptor(
            Id: id,
            IsBuiltIn: true,
            Status: BackgroundShaderStatus.Ready,
            Version: "1.0.0",
            Author: "Sincerus",
            LocalizedNames: new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["default"] = defaultName,
                ["en"] = defaultName,
                ["zh-CN"] = zhName,
            },
            LocalizedDescriptions: new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase),
            Capabilities: capabilities,
            Render: BackgroundShaderRenderConfig.Default,
            Parameters: []);
    }
}
