#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using WinUIMusicPlayer.Model;

namespace WinUIMusicPlayer.Services.RemoteSources;

/// <summary>内置网络来源与社区 JS 音乐来源插件的统一线程安全注册表（对齐 BackgroundShaderRegistry）。</summary>
public sealed class MusicSourceProviderRegistry
{
    public static MusicSourceProviderRegistry Default { get; } = new();

    private readonly object _gate = new();
    private long _generation;

    internal long Generation { get { lock (_gate) return _generation; } }
    private readonly IReadOnlyList<MusicSourceProviderDescriptor> _builtInDescriptors;
    private readonly Dictionary<string, MusicSourceProviderDescriptor> _builtInMap;

    private IReadOnlyList<MusicSourceProviderDescriptor> _allDescriptors;
    private Dictionary<string, MusicSourceProviderDescriptor> _descriptorMap;
    private Dictionary<string, IMusicSourceProvider> _pluginProviders = new(StringComparer.OrdinalIgnoreCase);

    public event Action? CatalogChanged;
    public event Action<IReadOnlySet<string>>? PluginsReloaded;

    public MusicSourceProviderRegistry()
    {
        _builtInDescriptors = CreateBuiltInDescriptors();
        _builtInMap = _builtInDescriptors.ToDictionary(static d => d.Id, StringComparer.OrdinalIgnoreCase);
        _allDescriptors = _builtInDescriptors;
        _descriptorMap = new Dictionary<string, MusicSourceProviderDescriptor>(_builtInMap, StringComparer.OrdinalIgnoreCase);
    }

    public IReadOnlyList<MusicSourceProviderDescriptor> GetDescriptors()
    {
        lock (_gate) return _allDescriptors;
    }

    public IReadOnlyList<MusicSourceProviderDescriptor> GetPluginDescriptors()
    {
        lock (_gate) return _allDescriptors.Where(static d => !d.IsBuiltIn).ToList();
    }

    public IReadOnlyList<MusicSourceProviderDescriptor> GetReadyPluginDescriptors()
    {
        lock (_gate)
            return _allDescriptors.Where(static d => !d.IsBuiltIn && d.Status == MusicSourceProviderStatus.Ready).ToList();
    }

    public MusicSourceProviderDescriptor? TryGetDescriptor(string? providerId)
    {
        if (string.IsNullOrWhiteSpace(providerId)) return null;
        lock (_gate) return _descriptorMap.TryGetValue(providerId.Trim(), out var descriptor) ? descriptor : null;
    }

    internal IMusicSourceProvider? TryGetPluginProvider(string? providerId)
    {
        if (string.IsNullOrWhiteSpace(providerId)) return null;
        lock (_gate) return _pluginProviders.TryGetValue(providerId.Trim(), out var provider) ? provider : null;
    }

    internal SourcePluginHealthState GetSourceHealth(WebDavSource source)
    {
        if (!source.IsPlugin) return SourcePluginHealthState.Ready;
        string providerId = source.EffectiveProviderId;
        var descriptor = TryGetDescriptor(providerId);
        if (descriptor is null) return SourcePluginHealthState.PluginMissing;
        return descriptor.Status switch
        {
            MusicSourceProviderStatus.Quarantined => SourcePluginHealthState.PluginQuarantined,
            MusicSourceProviderStatus.DeferredFeature => SourcePluginHealthState.DeferredFeature,
            MusicSourceProviderStatus.Ready =>
                !descriptor.AcceptsApproval(source.ApprovedPermissionsHash)
                    ? SourcePluginHealthState.PendingPermissionReview
                    : SourcePluginHealthState.Ready,
            _ => SourcePluginHealthState.PluginInvalid
        };
    }

    internal void ReplacePlugins(
        IReadOnlyList<MusicSourceProviderDescriptor> pluginDescriptors,
        IReadOnlyDictionary<string, IMusicSourceProvider> providers,
        IReadOnlySet<string> updatedOrReloadedIds)
    {
        ArgumentNullException.ThrowIfNull(pluginDescriptors);
        ArgumentNullException.ThrowIfNull(providers);
        ArgumentNullException.ThrowIfNull(updatedOrReloadedIds);

        var combined = new List<MusicSourceProviderDescriptor>(_builtInDescriptors.Count + pluginDescriptors.Count);
        combined.AddRange(_builtInDescriptors);

        var map = new Dictionary<string, MusicSourceProviderDescriptor>(_builtInMap, StringComparer.OrdinalIgnoreCase);
        var nextProviders = new Dictionary<string, IMusicSourceProvider>(StringComparer.OrdinalIgnoreCase);

        foreach (var descriptor in pluginDescriptors)
        {
            if (descriptor.IsBuiltIn || BuiltInSourceProviderIds.IsBuiltIn(descriptor.Id))
                continue;
            combined.Add(descriptor);
            // A duplicate may sort before the selected plugin, even when the selected copy is quarantined.
            if (descriptor.Status != MusicSourceProviderStatus.DuplicateId)
                map[descriptor.Id] = descriptor;
        }

        foreach (var pair in providers)
        {
            if (!BuiltInSourceProviderIds.IsBuiltIn(pair.Key))
                nextProviders[pair.Key] = pair.Value;
        }

        lock (_gate)
        {
            _generation++;
            _allDescriptors = combined.AsReadOnly();
            _descriptorMap = map;
            _pluginProviders = nextProviders;
        }

        CatalogChanged?.Invoke();
        if (updatedOrReloadedIds.Count > 0)
            PluginsReloaded?.Invoke(updatedOrReloadedIds);
    }

    private static IReadOnlyList<MusicSourceProviderDescriptor> CreateBuiltInDescriptors() =>
    [
        new MusicSourceProviderDescriptor(
            Id: BuiltInSourceProviderIds.WebDav,
            IsBuiltIn: true,
            Status: MusicSourceProviderStatus.Ready,
            Version: "1.0.0",
            Author: "Sincerus",
            IconGlyph: "\uE753",
            CatalogMode: SourceCatalogMode.Tree,
            LocalizedNames: new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["default"] = "WebDAV" },
            LocalizedDescriptions: new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase),
            Permissions: new MusicSourcePermissions(true, true, [], true, []),
            Capabilities: new MusicSourceProviderCapabilities(
                CertificatePinning: true,
                Covers: true,
                SidecarLyrics: true,
                RangeMetadataProbe: true),
            ConfigFields: []),

        new MusicSourceProviderDescriptor(
            Id: BuiltInSourceProviderIds.Jellyfin,
            IsBuiltIn: true,
            Status: MusicSourceProviderStatus.Ready,
            Version: "1.0.0",
            Author: "Sincerus",
            IconGlyph: "\uE753",
            CatalogMode: SourceCatalogMode.Catalog,
            LocalizedNames: new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["default"] = "Jellyfin" },
            LocalizedDescriptions: new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase),
            Permissions: MusicSourcePermissions.UserServerDefault,
            Capabilities: new MusicSourceProviderCapabilities(
                Covers: true,
                CoverFallbackToOnlineMatch: true,
                PerTrackCoverKey: true,
                SupportsSyncFavorites: true,
                SupportsSyncPlaylists: true,
                SupportsSyncPlayback: true,
                SupportsSyncPlayHistory: true),
            ConfigFields: []),

        new MusicSourceProviderDescriptor(
            Id: BuiltInSourceProviderIds.Navidrome,
            IsBuiltIn: true,
            Status: MusicSourceProviderStatus.Ready,
            Version: "1.0.0",
            Author: "Sincerus",
            IconGlyph: "\uE753",
            CatalogMode: SourceCatalogMode.Catalog,
            LocalizedNames: new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["default"] = "Navidrome" },
            LocalizedDescriptions: new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase),
            Permissions: MusicSourcePermissions.UserServerDefault,
            Capabilities: new MusicSourceProviderCapabilities(
                Covers: true,
                SupportsSyncFavorites: true,
                SupportsSyncPlaylists: true,
                SupportsSyncPlayback: true),
            ConfigFields: []),

        new MusicSourceProviderDescriptor(
            Id: BuiltInSourceProviderIds.FeiNiu,
            IsBuiltIn: true,
            Status: MusicSourceProviderStatus.Ready,
            Version: "1.0.0",
            Author: "Sincerus",
            IconGlyph: "\uE753",
            CatalogMode: SourceCatalogMode.Catalog,
            LocalizedNames: new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["default"] = "fnOS Music",
                ["zh-CN"] = "飞牛音乐"
            },
            LocalizedDescriptions: new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase),
            Permissions: new MusicSourcePermissions(true, true, [], true, []),
            Capabilities: new MusicSourceProviderCapabilities(
                Covers: true,
                Lyrics: true,
                SupportsSyncFavorites: true,
                SupportsSyncPlaylists: true,
                SupportsSyncPlayback: true,
                SupportsSyncPlayHistory: true),
            ConfigFields: [])
    ];
}
