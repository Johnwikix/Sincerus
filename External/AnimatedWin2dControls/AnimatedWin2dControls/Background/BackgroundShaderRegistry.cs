#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using AnimatedWin2dControls.Background.Hlsl;
using AnimatedWin2dControls.Renderer;
using AnimatedWin2dControls.Renderer.Background;

namespace AnimatedWin2dControls.Background;

/// <summary>内置与社区 HLSL 背景着色器的统一线程安全注册表。</summary>
public sealed class BackgroundShaderRegistry
{
    public static BackgroundShaderRegistry Default { get; } = new();

    private readonly object _gate = new();
    private readonly IReadOnlyList<BackgroundShaderDescriptor> _builtInDescriptors;
    private readonly Dictionary<string, BackgroundShaderDescriptor> _builtInMap;

    private IReadOnlyList<BackgroundShaderDescriptor> _allDescriptors;
    private Dictionary<string, BackgroundShaderDescriptor> _descriptorMap;
    private Dictionary<string, CompiledShaderPluginPayload> _pluginPayloads = new(StringComparer.OrdinalIgnoreCase);

    public event Action? CatalogChanged;
    public event Action<IReadOnlySet<string>>? PluginsReloaded;

    public BackgroundShaderRegistry()
    {
        _builtInDescriptors = BackgroundShaderCatalog.BuiltIns();

        _builtInMap = _builtInDescriptors.ToDictionary(d => d.Id, StringComparer.OrdinalIgnoreCase);
        _allDescriptors = _builtInDescriptors;
        _descriptorMap = new Dictionary<string, BackgroundShaderDescriptor>(_builtInMap, StringComparer.OrdinalIgnoreCase);
    }

    public IReadOnlyList<BackgroundShaderDescriptor> GetDescriptors()
    {
        lock (_gate)
            return _allDescriptors;
    }

    public BackgroundShaderDescriptor? TryGetDescriptor(string? id)
    {
        if (string.IsNullOrWhiteSpace(id))
            return null;

        lock (_gate)
            return _descriptorMap.TryGetValue(id.Trim(), out var descriptor) ? descriptor : null;
    }

    public CompiledShaderPluginPayload? TryGetPluginPayload(string? id)
    {
        if (string.IsNullOrWhiteSpace(id))
            return null;

        lock (_gate)
            return _pluginPayloads.TryGetValue(id.Trim(), out var payload) ? payload : null;
    }

    public bool NeedsArtwork(string? id)
        => TryGetDescriptor(id)?.Capabilities.NeedsArtwork == true;

    public bool NeedsAudio(string? id)
        => TryGetDescriptor(id)?.Capabilities.NeedsAudio == true;

    public bool IsReady(string? id)
    {
        var normalized = BackgroundShaderId.Normalize(id);
        return TryGetDescriptor(normalized)?.Status == BackgroundShaderStatus.Ready;
    }

    public BaseBackgroundRenderer CreateRenderer(
        string? id,
        IReadOnlyDictionary<string, double>? parameters = null,
        Action<string, string, Exception>? onPluginRenderFailure = null)
    {
        string normalized = BackgroundShaderId.Normalize(id);
        if (BackgroundShaderId.TryToLegacyMode(normalized, out var legacyMode))
        {
            var builtIn = BackgroundShaderRenderer.Create(legacyMode);
            builtIn.ApplyParameters(parameters);
            return builtIn;
        }

        CompiledShaderPluginPayload? payload = TryGetPluginPayload(normalized);
        if (payload is { Descriptor.Status: BackgroundShaderStatus.Ready })
        {
            var renderer = new HlslPluginBackgroundRenderer(payload, onPluginRenderFailure);
            renderer.ApplyParameters(parameters);
            return renderer;
        }

        return new FluidBackgroundRenderer();
    }

    public void ReplacePlugins(
        IReadOnlyList<BackgroundShaderDescriptor> pluginDescriptors,
        IReadOnlyDictionary<string, CompiledShaderPluginPayload> compiledPayloads,
        IReadOnlySet<string> updatedOrReloadedIds)
    {
        ArgumentNullException.ThrowIfNull(pluginDescriptors);
        ArgumentNullException.ThrowIfNull(compiledPayloads);
        ArgumentNullException.ThrowIfNull(updatedOrReloadedIds);

        var combined = new List<BackgroundShaderDescriptor>(_builtInDescriptors.Count + pluginDescriptors.Count);
        combined.AddRange(_builtInDescriptors);

        var map = new Dictionary<string, BackgroundShaderDescriptor>(_builtInMap, StringComparer.OrdinalIgnoreCase);
        var nextPayloads = new Dictionary<string, CompiledShaderPluginPayload>(StringComparer.OrdinalIgnoreCase);

        foreach (var descriptor in pluginDescriptors)
        {
            if (descriptor.IsBuiltIn || BackgroundShaderId.IsBuiltIn(descriptor.Id))
                continue;

            combined.Add(descriptor);
            // A duplicate may sort before the selected plugin, even when the selected copy is quarantined.
            if (descriptor.Status != BackgroundShaderStatus.DuplicateId)
                map[descriptor.Id] = descriptor;
        }

        foreach (var pair in compiledPayloads)
        {
            if (!BackgroundShaderId.IsBuiltIn(pair.Key))
                nextPayloads[pair.Key] = pair.Value;
        }

        lock (_gate)
        {
            _allDescriptors = combined;
            _descriptorMap = map;
            _pluginPayloads = nextPayloads;
        }

        CatalogChanged?.Invoke();
        if (updatedOrReloadedIds.Count > 0)
            PluginsReloaded?.Invoke(updatedOrReloadedIds);
    }
}
