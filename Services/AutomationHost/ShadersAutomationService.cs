using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AnimatedWin2dControls.Background;
using CommunityToolkit.WinUI;
using WinUIMusicPlayer.Services.Shaders;
using WinUIMusicPlayer.State;

namespace WinUIMusicPlayer.Services.Automation;

public sealed class ShadersAutomationService(
    BackgroundShaderRegistry registry,
    BackgroundShaderPluginService pluginService,
    AppState appState,
    MusicDatabaseService database)
{
    internal async Task<Reply> ExecuteAsync(ShadersCommand command, Registration grant, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        bool canExposePaths = grant.Access == 2 && grant.Policy.WriteUntil > DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        return command.Action switch
        {
            "list" => await ListAsync(canExposePaths, token).ConfigureAwait(false),
            "get" => await GetAsync(command, token).ConfigureAwait(false),
            "diagnostics" => await DiagnosticsAsync(canExposePaths, token).ConfigureAwait(false),
            "reload" => await ReloadAsync(canExposePaths, token).ConfigureAwait(false),
            "select" => await SelectAsync(command, token).ConfigureAwait(false),
            "set-params" => await SetParamsAsync(command, token).ConfigureAwait(false),
            "reset-params" => await ResetParamsAsync(command, token).ConfigureAwait(false),
            _ => throw new InvalidDataException("invalid_arguments")
        };
    }

    private async Task<Reply> ListAsync(bool canExposePaths, CancellationToken token)
    {
        string activeId = await RunOnUiAsync(() => appState.Preferences.BackgroundShaderId, token).ConfigureAwait(false);
        string culture = CultureInfo.CurrentUICulture.Name;
        var items = registry.GetDescriptors()
            .Select(d => ToSummary(d, activeId, culture))
            .ToList();

        return new("ok", Shaders: new(
            "list",
            ActiveShaderId: activeId,
            InitialScanCompleted: pluginService.InitialScanCompleted,
            RootDirectory: canExposePaths ? pluginService.RootDirectory : null,
            Shaders: items));
    }

    private async Task<Reply> GetAsync(ShadersCommand command, CancellationToken token)
    {
        var desc = FindDescriptor(command.ShaderId!) ?? throw new InvalidDataException("not_found");
        var (activeId, paramSnapshot) = await RunOnUiAsync(() =>
            (appState.Preferences.BackgroundShaderId, appState.Preferences.Appearance.GetShaderParamsSnapshot(desc.Id)),
            token).ConfigureAwait(false);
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
            Status: desc.Status.ToString(),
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
            ErrorMessage: desc.ErrorMessage);

        return new("ok", Shaders: new(
            "get",
            ActiveShaderId: activeId,
            Shader: detail));
    }

    private async Task<Reply> DiagnosticsAsync(bool canExposePaths, CancellationToken token)
    {
        string activeId = await RunOnUiAsync(() => appState.Preferences.BackgroundShaderId, token).ConfigureAwait(false);
        var diagnostics = CollectDiagnostics();
        return new("ok", Shaders: new(
            "diagnostics",
            ActiveShaderId: activeId,
            InitialScanCompleted: pluginService.InitialScanCompleted,
            RootDirectory: canExposePaths ? pluginService.RootDirectory : null,
            Diagnostics: diagnostics));
    }

    private async Task<Reply> ReloadAsync(bool canExposePaths, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        await pluginService.RefreshAsync().ConfigureAwait(false);
        token.ThrowIfCancellationRequested();

        string activeId = await RunOnUiAsync(() => appState.Preferences.BackgroundShaderId, token).ConfigureAwait(false);
        string culture = CultureInfo.CurrentUICulture.Name;
        var items = registry.GetDescriptors()
            .Select(d => ToSummary(d, activeId, culture))
            .ToList();

        return new("ok", Shaders: new(
            "reload",
            ActiveShaderId: activeId,
            InitialScanCompleted: pluginService.InitialScanCompleted,
            RootDirectory: canExposePaths ? pluginService.RootDirectory : null,
            Shaders: items,
            Diagnostics: CollectDiagnostics()));
    }

    private async Task<Reply> SelectAsync(ShadersCommand command, CancellationToken token)
    {
        var desc = FindDescriptor(command.ShaderId!) ?? throw new InvalidDataException("not_found");
        if (desc.Status != BackgroundShaderStatus.Ready || pluginService.IsQuarantined(desc.Id, desc.ContentHash))
            throw new InvalidDataException("state_conflict");

        await RunOnUiAsync(() =>
        {
            var latest = FindDescriptor(desc.Id) ?? throw new InvalidDataException("not_found");
            if (latest.Status != BackgroundShaderStatus.Ready || pluginService.IsQuarantined(latest.Id, latest.ContentHash))
                throw new InvalidDataException("state_conflict");
            appState.Preferences.BackgroundShaderId = latest.Id;
        }, token).ConfigureAwait(false);
        await database.SaveSettingAsync(throwOnError: true).ConfigureAwait(false);

        return new("ok", Shaders: new(
            "select",
            ActiveShaderId: desc.Id));
    }

    private async Task<Reply> SetParamsAsync(ShadersCommand command, CancellationToken token)
    {
        var desc = FindDescriptor(command.ShaderId!) ?? throw new InvalidDataException("not_found");
        if (desc.Parameters.Count == 0)
            throw new InvalidDataException("invalid_arguments");

        var byKey = desc.Parameters.ToDictionary(p => p.Key, StringComparer.OrdinalIgnoreCase);
        var validated = new Dictionary<string, double>(command.Params!.Count, StringComparer.Ordinal);
        foreach (var (rawKey, value) in command.Params)
        {
            if (!byKey.TryGetValue(rawKey, out var def) || !double.IsFinite(value))
                throw new InvalidDataException("invalid_arguments");

            double accepted = def.Type switch
            {
                ShaderParameterType.Slider when value >= def.Min && value <= def.Max => value,
                ShaderParameterType.Toggle when value is 0 or 1 => value,
                ShaderParameterType.Choice when value == Math.Truncate(value) && value >= 0 && value < (def.Choices?.Count ?? 0) => value,
                _ => throw new InvalidDataException("invalid_arguments")
            };
            validated[def.Key] = accepted;
        }

        string activeId = await RunOnUiAsync(() =>
        {
            var appearance = appState.Preferences.Appearance;
            foreach (var (key, value) in validated)
                appearance.SetShaderParam(desc.Id, key, value);
            return appState.Preferences.BackgroundShaderId;
        }, token).ConfigureAwait(false);
        await database.SaveSettingAsync(throwOnError: true).ConfigureAwait(false);

        return new("ok", Shaders: new(
            "set-params",
            ActiveShaderId: activeId,
            UpdatedParams: validated));
    }

    private async Task<Reply> ResetParamsAsync(ShadersCommand command, CancellationToken token)
    {
        string targetId = command.ShaderId ?? await RunOnUiAsync(() => appState.Preferences.BackgroundShaderId, token).ConfigureAwait(false);
        var desc = FindDescriptor(targetId) ?? throw new InvalidDataException("not_found");

        string[]? canonicalKeys = null;
        if (command.Keys is { Length: > 0 })
        {
            var byKey = desc.Parameters.ToDictionary(p => p.Key, StringComparer.OrdinalIgnoreCase);
            canonicalKeys = new string[command.Keys.Length];
            for (int i = 0; i < command.Keys.Length; i++)
            {
                if (!byKey.TryGetValue(command.Keys[i], out var def))
                    throw new InvalidDataException("invalid_arguments");
                canonicalKeys[i] = def.Key;
            }
        }

        var (removed, activeId) = await RunOnUiAsync(() =>
        {
            int count = appState.Preferences.Appearance.ResetShaderParams(desc.Id, canonicalKeys);
            return (count, appState.Preferences.BackgroundShaderId);
        }, token).ConfigureAwait(false);
        if (removed > 0)
            await database.SaveSettingAsync(throwOnError: true).ConfigureAwait(false);

        return new("ok", Shaders: new(
            "reset-params",
            ActiveShaderId: activeId,
            ResetCount: removed));
    }

    private BackgroundShaderDescriptor? FindDescriptor(string id)
        => registry.TryGetDescriptor(id);

    private List<ShaderDiagnosticInfo> CollectDiagnostics()
    {
        var list = new List<ShaderDiagnosticInfo>();
        foreach (var d in registry.GetDescriptors())
        {
            if (d.Status == BackgroundShaderStatus.Ready) continue;
            list.Add(new(
                Id: d.Id,
                Status: d.Status.ToString(),
                ErrorMessage: d.ErrorMessage ?? d.Status.ToString(),
                FolderName: ExtractFolderName(d.PluginDirectory),
                ContentHash: d.ContentHash));
        }

        if (pluginService.StartupQuarantinedEntry is { } crashed)
        {
            bool alreadyListed = list.Any(e =>
                string.Equals(e.Id, crashed.PluginId, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(e.ContentHash ?? "", crashed.ContentHash ?? "", StringComparison.OrdinalIgnoreCase));
            if (!alreadyListed)
            {
                list.Add(new(
                    Id: crashed.PluginId,
                    Status: "StartupQuarantined",
                    ErrorMessage: crashed.Reason,
                    ContentHash: crashed.ContentHash,
                    QuarantinedAtUtc: crashed.QuarantinedAtUtc.ToString("O", CultureInfo.InvariantCulture)));
            }
        }
        return list;
    }

    private static ShaderSummaryInfo ToSummary(BackgroundShaderDescriptor d, string activeId, string culture) => new(
        Id: d.Id,
        Name: d.ResolveLocalizedName(culture),
        IsBuiltIn: d.IsBuiltIn,
        Status: d.Status.ToString(),
        Version: d.Version,
        Author: d.Author,
        NeedsArtwork: d.Capabilities.NeedsArtwork,
        NeedsAudio: d.Capabilities.NeedsAudio,
        ParameterCount: d.Parameters.Count,
        IsActive: string.Equals(d.Id, activeId, StringComparison.OrdinalIgnoreCase),
        FolderName: ExtractFolderName(d.PluginDirectory),
        ErrorMessage: d.Status == BackgroundShaderStatus.Ready ? null : d.ErrorMessage);

    private static string? ExtractFolderName(string? directory)
    {
        if (string.IsNullOrWhiteSpace(directory)) return null;
        string trimmed = Path.TrimEndingDirectorySeparator(directory);
        string name = Path.GetFileName(trimmed);
        return string.IsNullOrWhiteSpace(name) ? null : name;
    }

    private static async Task RunOnUiAsync(Action action, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var window = App.MainWindow ?? throw new InvalidDataException("not_ready");
        await window.DispatcherQueue.EnqueueAsync(action).ConfigureAwait(false);
    }

    private static async Task<T> RunOnUiAsync<T>(Func<T> func, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var window = App.MainWindow ?? throw new InvalidDataException("not_ready");
        return await window.DispatcherQueue.EnqueueAsync(func).ConfigureAwait(false);
    }
}
