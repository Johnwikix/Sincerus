using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json.Serialization;

namespace WinUIMusicPlayer.Services.Automation;

internal sealed record ShadersCommand(
    string Action,
    string? ShaderId = null,
    Dictionary<string, double>? Params = null,
    string[]? Keys = null,
    bool? Static = null)
{
    internal const int MaxShaderIdLength = 128;
    internal const int MaxParamKeyLength = 64;
    internal const int MaxParamsCount = 32;

    [JsonIgnore]
    internal bool Writes => Action is "reload" or "select" or "set-params" or "reset-params";

    [JsonIgnore]
    internal bool Mutates => Writes;

    [JsonIgnore]
    internal bool UsesExtendedTimeout => Action == "reload";

    internal void Validate()
    {
        static InvalidDataException Invalid() => new("invalid_arguments");
        void RequireOnly(bool valid) { if (!valid) throw Invalid(); }

        if (Static != null && Action != "diagnostics") throw Invalid();
        switch (Action)
        {
            case "list":
            case "diagnostics":
            case "reload":
                RequireOnly(ShaderId == null && Params == null && Keys == null);
                break;

            case "get":
            case "select":
                RequireOnly(ShaderId != null && Params == null && Keys == null);
                ValidateShaderId(ShaderId!);
                break;

            case "set-params":
                RequireOnly(ShaderId != null && Params != null && Keys == null);
                ValidateShaderId(ShaderId!);
                if (Params!.Count is < 1 or > MaxParamsCount) throw Invalid();
                var seenParams = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var (key, value) in Params)
                {
                    ValidateKey(key);
                    if (!seenParams.Add(key) || !double.IsFinite(value)) throw Invalid();
                }
                break;

            case "reset-params":
                RequireOnly(Params == null);
                if (ShaderId != null) ValidateShaderId(ShaderId);
                if (Keys != null)
                {
                    if (Keys.Length is < 1 or > MaxParamsCount) throw Invalid();
                    var seenKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    foreach (string key in Keys)
                    {
                        ValidateKey(key);
                        if (!seenKeys.Add(key)) throw Invalid();
                    }
                }
                break;

            default:
                throw Invalid();
        }
    }

    private static void ValidateShaderId(string value)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > MaxShaderIdLength ||
            value.Trim() != value || value.Any(char.IsControl))
            throw new InvalidDataException("invalid_arguments");
    }

    private static void ValidateKey(string value)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > MaxParamKeyLength ||
            value.Trim() != value || value.Any(char.IsControl))
            throw new InvalidDataException("invalid_arguments");
    }
}

internal sealed record ShaderParameterOptionInfo(
    int Index,
    string Label);

internal sealed record ShaderParameterInfo(
    string Key,
    string Type,
    string Label,
    double DefaultValue,
    double CurrentValue,
    double Min,
    double Max,
    double Step,
    List<ShaderParameterOptionInfo>? Choices = null);

internal sealed record ShaderSummaryInfo(
    string Id,
    string Name,
    bool IsBuiltIn,
    string Status,
    string Version,
    string Author,
    bool NeedsArtwork,
    bool NeedsAudio,
    int ParameterCount,
    bool IsActive,
    string? FolderName = null,
    string? ErrorMessage = null);

internal sealed record ShaderDetailInfo(
    string Id,
    string Name,
    string Description,
    bool IsBuiltIn,
    string Status,
    string Version,
    string Author,
    bool NeedsArtwork,
    bool NeedsAudio,
    string HdrMode,
    double RenderScale,
    double PostBlurRatio,
    double PreviewTime,
    bool IsActive,
    List<ShaderParameterInfo> Parameters,
    string? FolderName = null,
    string? ContentHash = null,
    string? ErrorMessage = null);

internal sealed record ShaderDiagnosticInfo(
    string Id,
    string Status,
    string ErrorMessage,
    string? FolderName = null,
    string? ContentHash = null,
    string? QuarantinedAtUtc = null);

internal sealed record ShadersResult(
    string Action,
    string? ActiveShaderId = null,
    bool? InitialScanCompleted = null,
    string? RootDirectory = null,
    List<ShaderSummaryInfo>? Shaders = null,
    ShaderDetailInfo? Shader = null,
    List<ShaderDiagnosticInfo>? Diagnostics = null,
    Dictionary<string, double>? UpdatedParams = null,
    int? ResetCount = null,
    string? RuntimeStatus = null);
