using AnimatedWin2dControls;
using AnimatedWin2dControls.Background;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using WinUIMusicPlayer.Services.Shaders;

namespace WinUIMusicPlayer.Services.Automation;

internal static class SavedShaders
{
    // 文件系统异常、编译器诊断和隔离原因均可能带有绝对路径。只读端仅返回状态类别。
    internal static Reply RedactPaths(Reply reply)
    {
        if (reply.Shaders is not { } shaders) return reply;
        return reply with
        {
            Shaders = shaders with
            {
                RootDirectory = null,
                Shaders = shaders.Shaders?.ConvertAll(item =>
                    item.ErrorMessage == null ? item : item with { ErrorMessage = item.Status }),
                Shader = shaders.Shader is { ErrorMessage: not null } detail
                    ? detail with { ErrorMessage = detail.Status } : shaders.Shader,
                Diagnostics = shaders.Diagnostics?.ConvertAll(item => item with { ErrorMessage = item.Status })
            }
        };
    }

    internal static Reply Execute(ShadersCommand command, string local, CancellationToken token)
    {
        using var file = SavedSettings.Read(local, "Settings.json");
        var settings = file?.RootElement ?? default;
        string? activeId = null;
        if (settings.ValueKind == JsonValueKind.Object)
        {
            if (settings.TryGetProperty("BackgroundShaderId", out var saved) && saved.ValueKind == JsonValueKind.String &&
                !string.IsNullOrWhiteSpace(saved.GetString())) activeId = BackgroundShaderId.Normalize(saved.GetString());
            else if (settings.TryGetProperty("BackgroundShader", out var legacy) && legacy.ValueKind == JsonValueKind.Number &&
                legacy.TryGetInt32(out int index)) activeId = BackgroundShaderId.FromLegacyMode((BackgroundShaderMode)index);
        }

        var descriptors = new List<BackgroundShaderDescriptor>(BackgroundShaderCatalog.BuiltIns());
        if (LibraryLocation.ForUser(local).Documents is { } library)
        {
            string playerDirectory = Path.GetDirectoryName(library)!;
            var roots = new PluginSearchRoots(PluginDirectories.ShadersAt(playerDirectory),
                PluginDirectories.LegacyShadersAt(playerDirectory));
            void ValidateState(string directory)
            {
                string quarantine = Path.Combine(directory, "quarantine.json");
                if (LibraryLocation.IsLocalFile(quarantine, local) && new FileInfo(quarantine).Length > 2 * 1024 * 1024)
                    throw new InvalidDataException("payload_too_large");
            }
            ValidateState(roots.StateDirectory);
            if (roots.LegacyStateDirectory is { } legacyState) ValidateState(legacyState);
            var scanner = new ShaderDirectoryScanner(HostVersion(), quarantineStore: new ShaderQuarantineStore(roots), staticOnly: true)
            {
                LegacyRootDirectory = roots.Legacy
            };
            var result = scanner.Scan(roots.Primary, token: token);
            if (result.HasRetryableIoErrors) throw new IOException("shader_directory_busy");
            descriptors.AddRange(result.Descriptors);
        }
        token.ThrowIfCancellationRequested();
        if (command.Action == "diagnostics" && command.Static == true)
        {
            var diagnostics = descriptors.Where(d => d.Status != BackgroundShaderStatus.Ready)
                .Select(d => new ShaderDiagnosticInfo(d.Id, Status(d, true), Status(d, true),
                    ExtractFolderName(d.PluginDirectory), d.ContentHash)).ToList();
            return new("ok", Shaders: new("diagnostics", activeId, Diagnostics: diagnostics, RuntimeStatus: "unknown"));
        }
        if (command.Action == "list")
        {
            string culture = CultureInfo.CurrentUICulture.Name;
            var summaries = descriptors.Select(d => ToSummary(d, activeId, culture, inspect: true)).ToList();
            return new("ok", Shaders: new("list", activeId, Shaders: summaries, RuntimeStatus: "unknown"));
        }
        if (command.Action != "get") throw new InvalidDataException("online_required");
        var shader = descriptors.FirstOrDefault(d => d.Status != BackgroundShaderStatus.DuplicateId &&
            d.Id.Equals(command.ShaderId, StringComparison.OrdinalIgnoreCase))
            ?? throw new InvalidDataException("not_found");
        var values = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        if (settings.ValueKind == JsonValueKind.Object && settings.TryGetProperty("BackgroundShaderParams", out var all)
            && all.ValueKind == JsonValueKind.Object && all.TryGetProperty(shader.Id, out var map) && map.ValueKind == JsonValueKind.Object)
            foreach (var item in map.EnumerateObject())
                if (item.Value.ValueKind == JsonValueKind.Number && item.Value.TryGetDouble(out double number))
                    values[item.Name] = number;
        return ToDetail(shader, activeId, values, inspect: true);
    }

    private static Version HostVersion()
    {
        var version = Windows.ApplicationModel.Package.Current.Id.Version;
        return new Version(version.Major, version.Minor, version.Build, version.Revision);
    }

    private static string Status(BackgroundShaderDescriptor d, bool inspect) =>
        inspect && d.Status == BackgroundShaderStatus.Ready ? (d.IsBuiltIn ? "BuiltIn" : "ManifestValid") : d.Status.ToString();

    internal static ShaderSummaryInfo ToSummary(BackgroundShaderDescriptor d, string? activeId, string culture, bool inspect = false) => new(
        Id: d.Id,
        Name: d.ResolveLocalizedName(culture),
        IsBuiltIn: d.IsBuiltIn,
        Status: Status(d, inspect),
        Version: d.Version,
        Author: d.Author,
        NeedsArtwork: d.Capabilities.NeedsArtwork,
        NeedsAudio: d.Capabilities.NeedsAudio,
        ParameterCount: d.Parameters.Count,
        IsActive: d.Status != BackgroundShaderStatus.DuplicateId && string.Equals(d.Id, activeId, StringComparison.OrdinalIgnoreCase),
        FolderName: ExtractFolderName(d.PluginDirectory),
        ErrorMessage: d.Status == BackgroundShaderStatus.Ready ? null : inspect ? Status(d, true) : d.ErrorMessage);

    internal static string? ExtractFolderName(string? directory)
    {
        if (string.IsNullOrWhiteSpace(directory)) return null;
        string trimmed = Path.TrimEndingDirectorySeparator(directory);
        string name = Path.GetFileName(trimmed);
        return string.IsNullOrWhiteSpace(name) ? null : name;
    }

    internal static Reply ToDetail(BackgroundShaderDescriptor desc, string? activeId,
        IReadOnlyDictionary<string, double>? paramSnapshot, bool inspect = false)
    {
        string culture = CultureInfo.CurrentUICulture.Name;

        var parameters = new List<ShaderParameterInfo>(desc.Parameters.Count);
        foreach (var p in desc.Parameters)
        {
            List<ShaderParameterOptionInfo>? choices = null;
            if (p.Type == ShaderParameterType.Choice && p.Choices is { Count: > 0 })
            {
                choices = new List<ShaderParameterOptionInfo>(p.Choices.Count);
                for (int i = 0; i < p.Choices.Count; i++)
                    choices.Add(new(i, p.ResolveChoiceLabel(i, culture)));
            }
            double current = paramSnapshot != null && paramSnapshot.TryGetValue(p.Key, out double val) && double.IsFinite(val)
                ? val
                : p.DefaultValue;
            parameters.Add(new(
                Key: p.Key,
                Type: p.Type.ToString().ToLowerInvariant(),
                Label: p.ResolveLabel(culture),
                DefaultValue: p.DefaultValue,
                CurrentValue: current,
                Min: p.Min,
                Max: p.Max,
                Step: p.Step,
                Choices: choices));
        }

        var detail = new ShaderDetailInfo(
            Id: desc.Id,
            Name: desc.ResolveLocalizedName(culture),
            Description: desc.ResolveLocalizedDescription(culture),
            IsBuiltIn: desc.IsBuiltIn,
            Status: Status(desc, inspect),
            Version: desc.Version,
            Author: desc.Author,
            NeedsArtwork: desc.Capabilities.NeedsArtwork,
            NeedsAudio: desc.Capabilities.NeedsAudio,
            HdrMode: desc.Render.HdrMode.ToString(),
            RenderScale: desc.Render.RenderScale,
            PostBlurRatio: desc.Render.PostBlurRatio,
            PreviewTime: desc.Render.PreviewTime,
            IsActive: string.Equals(desc.Id, activeId, StringComparison.OrdinalIgnoreCase),
            Parameters: parameters,
            FolderName: ExtractFolderName(desc.PluginDirectory),
            ContentHash: desc.ContentHash,
            ErrorMessage: inspect && desc.ErrorMessage != null ? Status(desc, true) : desc.ErrorMessage);

        return new("ok", Shaders: new(
            "get",
            ActiveShaderId: activeId,
            Shader: detail,
            RuntimeStatus: inspect ? "unknown" : null));
    }
}
