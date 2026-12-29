#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.Services.Recommendations;
using WinUIMusicPlayer.Services.RemoteSources;
using WinUIMusicPlayer.Services.WebDav;

namespace WinUIMusicPlayer.Services.Online;

public sealed record OnlineSourceEntry(
    WebDavSource Source,
    MusicSourceProviderDescriptor Descriptor);

public sealed record OnlineSearchGroupResult(
    WebDavSource Source,
    MusicSourceProviderDescriptor Descriptor,
    IReadOnlyList<OnDemandItem> Items,
    string? NextCursor,
    string? ErrorMessage);

/// <summary>
/// 在线浏览、联邦搜索、集合下钻、收藏电台与库外延伸发现的应用级协调服务。
/// 所有网络调用均带明确超时与取消透传，单源失败隔离；未启用在线源时零后台开销。
/// </summary>
public sealed partial class OnlineDiscoveryService : IDisposable
{
    private readonly CancellationTokenSource _shutdown = new();
    private readonly CancellationToken _stopping;
    private readonly DiscoveryPageCache _browseCache = new(maxRoutes: 64, maxResponses: 64);
    private const int SuggestionLimit = 8;

    private readonly MusicDatabaseService _database;
    private readonly WebDavLibraryService _library;
    private readonly ICommunityRecommendationSource _community;
    private readonly ILogger<OnlineDiscoveryService> _logger;
    private readonly object _availabilityGate = new();
    private long _availabilityGeneration;
    private long _catalogRevision;

    private volatile bool _hasEnabledOnDemandSources;
    private volatile bool _hasAnyOnlinePlaybackCapability;
    private volatile bool _disposed;

    internal long CatalogRevision => Volatile.Read(ref _catalogRevision);
    public bool HasEnabledOnDemandSources => _hasEnabledOnDemandSources;
    public bool HasAnyOnlinePlaybackCapability => _hasAnyOnlinePlaybackCapability;

    /// <summary>启用态从 0 变为 >=1 或反之时触发（用于主导航“发现”入口显隐）。</summary>
    public event Action? SourcesAvailabilityChanged;
    /// <summary>任意远程来源或来源插件配置/增删/启用变化时触发（用于发现页与首页货架刷新）。</summary>
    public event Action? SourcesChanged;
    public event Action? PinnedRadioStationsChanged;

    public OnlineDiscoveryService(
        MusicDatabaseService database,
        WebDavLibraryService library,
        ICommunityRecommendationSource community,
        ILogger<OnlineDiscoveryService> logger)
    {
        _stopping = _shutdown.Token;
        _database = database;
        _library = library;
        _community = community;
        _logger = logger;

        _library.SourcesChanged += OnSourcesOrPluginsChanged;
        _database.PinnedRadioStationsChanged += OnPinnedStationsChanged;
    }

    public Task RefreshSourceAvailabilityAsync(CancellationToken token = default) =>
        RefreshSourceAvailabilityCoreAsync(notifyCatalogChanged: false, token);

    private async Task RefreshSourceAvailabilityCoreAsync(bool notifyCatalogChanged, CancellationToken token)
    {
        if (_disposed) return;
        long generation = Interlocked.Increment(ref _availabilityGeneration);
        try
        {
            var onDemand = await _library.GetEnabledSourcesByModeAsync(SourceCatalogMode.OnDemand, token).ConfigureAwait(false);
            var resolvers = await _library.GetEnabledSourcesByModeAsync(SourceCatalogMode.Resolver, token).ConfigureAwait(false);

            bool hasOnDemand = onDemand.Count > 0;
            bool hasPlaybackCap = hasOnDemand || resolvers.Count > 0;
            bool availabilityChanged;
            lock (_availabilityGate)
            {
                if (_disposed || generation != Volatile.Read(ref _availabilityGeneration)) return;
                availabilityChanged = _hasEnabledOnDemandSources != hasOnDemand || _hasAnyOnlinePlaybackCapability != hasPlaybackCap;
                _hasEnabledOnDemandSources = hasOnDemand;
                _hasAnyOnlinePlaybackCapability = hasPlaybackCap;
            }

            if (notifyCatalogChanged)
            {
                var enabled = new Dictionary<int, DiscoverySourceKey>(onDemand.Count);
                foreach (var source in onDemand)
                    if (_library.TryGetOnDemandProvider(source) is { } provider)
                        enabled[source.Id] = KeyFor(source, provider);
                _browseCache.Reconcile(enabled);
            }
            if (availabilityChanged) SourcesAvailabilityChanged?.Invoke();
            if (notifyCatalogChanged || availabilityChanged) SourcesChanged?.Invoke();
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex)
        {
            _logger.LogDebug("刷新在线来源可用状态失败: {Type}", ex.GetType().Name);
        }
    }

    public async Task<List<OnlineSourceEntry>> GetEnabledOnDemandSourcesAsync(CancellationToken token = default)
    {
        var sources = await _library.GetEnabledSourcesByModeAsync(SourceCatalogMode.OnDemand, token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        _stopping.ThrowIfCancellationRequested();
        var result = new List<OnlineSourceEntry>(sources.Count);
        foreach (var source in sources)
        {
            var descriptor = _library.GetProviderDescriptor(source);
            if (descriptor is not null) result.Add(new OnlineSourceEntry(source, descriptor));
        }
        return result;
    }

    public async Task<OnDemandPage> BrowseAsync(int sourceId, string? nodeId = null,
        string? cursor = null, int pageSize = 24, bool bypassCache = false, CancellationToken token = default) =>
        (await ReadAsync(new(sourceId, DiscoveryOperation.Browse, nodeId, "", cursor, pageSize),
            _browseCache, sourceId, bypassCache, token).ConfigureAwait(false)).Data;

    // 单源遵循用户的明确选择；“全部来源”只向允许全局搜索且支持当前类别的插件发送输入。
    public async Task<IReadOnlyList<string>> SuggestAsync(
        int? sourceId, string query, string kind, CancellationToken token)
    {
        query = query.Trim();
        if (_disposed || query.Length is 0 or > 256) return [];

        long revision = Volatile.Read(ref _catalogRevision);
        var sources = await GetEnabledOnDemandSourcesAsync(token).ConfigureAwait(false);
        var requests = new List<Task<IReadOnlyList<string>>>();
        foreach (var entry in sources)
        {
            var caps = entry.Descriptor.Capabilities.EffectiveOnDemand;
            if (!caps.Suggest || !SupportsSearchKind(caps, kind)) continue;
            if (sourceId.HasValue ? entry.Source.Id != sourceId.Value : !entry.Source.IncludeInGlobalSearch) continue;

            requests.Add(SuggestOneAsync(entry.Source, query, kind, !sourceId.HasValue, token));
        }
        if (requests.Count == 0) return [];

        var groups = await Task.WhenAll(requests).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        if (revision != Volatile.Read(ref _catalogRevision) || _disposed) return [];
        var result = new List<string>(SuggestionLimit);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { query };
        // 按各源返回的排名轮流取词，避免一个来源占满整个列表。
        for (int rank = 0; rank < SuggestionLimit; rank++)
        {
            foreach (var group in groups)
            {
                if (rank >= group.Count || !seen.Add(group[rank])) continue;
                result.Add(group[rank]);
                if (result.Count == SuggestionLimit) return result;
            }
        }
        return result;
    }

    private async Task<IReadOnlyList<string>> SuggestOneAsync(
        WebDavSource source, string query, string kind, bool global, CancellationToken token)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token, _stopping);
        timeout.CancelAfter(TimeSpan.FromSeconds(4));
        try
        {
            var current = await CurrentAsync(source.Id, timeout.Token).ConfigureAwait(false);
            var caps = current.Provider.Descriptor.Capabilities.EffectiveOnDemand;
            if (!caps.Suggest || !SupportsSearchKind(caps, kind) || global && !current.Key.Global) return [];
            var session = await _library.ConnectPluginSessionAsync(current.Source, current.Provider, timeout.Token).ConfigureAwait(false);
            await VerifyCurrentAsync(current, timeout.Token).ConfigureAwait(false);
            var work = current.Provider.SuggestAsync(session, query, kind, SuggestionLimit, timeout.Token);
            IReadOnlyList<string> result;
            try { result = await work.WaitAsync(timeout.Token).ConfigureAwait(false); }
            catch (OperationCanceledException)
            {
                _ = ObserveCompletionAsync(work);
                throw;
            }
            await VerifyCurrentAsync(current, timeout.Token).ConfigureAwait(false);
            return result;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (OperationCanceledException) { return []; }
        catch (Exception ex)
        {
            // 联想失败不能影响手动提交，也不要在日志中记录用户的输入或请求地址。
            _logger.LogDebug("在线联想失败: {SourceId} {Type}", source.Id, ex.GetType().Name);
            return [];
        }
    }

    public async Task<OnDemandPage> SearchSingleSourceAsync(int sourceId, string query, string kind = "track",
        string? cursor = null, int pageSize = 30, CancellationToken token = default)
    {
        if (string.IsNullOrWhiteSpace(query)) return new OnDemandPage([]);
        return (await ReadAsync(new(sourceId, DiscoveryOperation.Search, query.Trim(), kind, cursor, pageSize),
            null, 0, false, token).ConfigureAwait(false)).Data;
    }

    public async Task<OnDemandCollectionResult> GetCollectionAsync(int sourceId, string kind, string collectionId,
        string? cursor = null, int pageSize = 50, CancellationToken token = default) =>
        (await ReadAsync(new(sourceId, DiscoveryOperation.Collection, collectionId, kind, cursor, pageSize),
            null, 0, false, token).ConfigureAwait(false)).Collection;

    public Task<List<OnlineSearchGroupResult>> SearchFederatedAsync(
        string query, string kind = "track", int perSourceLimit = 8, CancellationToken token = default) =>
        SearchFederatedCoreAsync(query, kind, perSourceLimit, token, null);

    internal async Task<List<OnlineSearchGroupResult>> SearchFederatedCoreAsync(
        string query, string kind, int perSourceLimit, CancellationToken token, DiscoverDataSession? visit)
    {
        if (string.IsNullOrWhiteSpace(query)) return [];
        long revision = Volatile.Read(ref _catalogRevision);
        var sources = await GetEnabledOnDemandSourcesAsync(token).ConfigureAwait(false);
        var tasks = new List<Task<OnlineSearchGroupResult>>(sources.Count);
        foreach (var entry in sources)
            if (entry.Source.IncludeInGlobalSearch && SupportsSearchKind(entry.Descriptor.Capabilities.EffectiveOnDemand, kind))
                tasks.Add(SearchOneIsolatedAsync(entry, query.Trim(), kind, perSourceLimit, token, visit));
        if (tasks.Count == 0) return [];
        var groups = await Task.WhenAll(tasks).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        // A previously successful group may have been revoked while another source was pending.
        _stopping.ThrowIfCancellationRequested();
        if (revision != Volatile.Read(ref _catalogRevision)) throw new WebDavException("ResourceChanged");
        return [.. groups];
    }

    private async Task<OnlineSearchGroupResult> SearchOneIsolatedAsync(OnlineSourceEntry entry, string query,
        string kind, int pageSize, CancellationToken token, DiscoverDataSession? visit)
    {
        using var perSource = CancellationTokenSource.CreateLinkedTokenSource(token);
        perSource.CancelAfter(TimeSpan.FromSeconds(8));
        try
        {
            var request = new DiscoveryRequest(entry.Source.Id, DiscoveryOperation.Search, query, kind, null, pageSize, true);
            var result = await (visit is null
                ? ReadAsync(request, null, 0, false, perSource.Token)
                : visit.ReadAsync(request, false, perSource.Token)).ConfigureAwait(false);
            return new(entry.Source, entry.Descriptor, result.Data.Items, result.Data.NextCursor, null);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (OperationCanceledException) { return Error("PluginTimeout"); }
        catch (WebDavException ex) { return Error(ex.Code); }
        catch (Exception) { return Error("ConnectionFailed"); }

        OnlineSearchGroupResult Error(string code) => new(entry.Source, entry.Descriptor, [], null, Utils.WebDavText.Error(code));
    }

    public static bool SupportsSearchKind(OnDemandCapabilities caps, string kind) =>
        (kind ?? "track").Trim().ToLowerInvariant() switch
        {
            "track" => caps.SearchTracks,
            "album" => caps.SearchAlbums,
            "artist" => caps.SearchArtists,
            "playlist" => caps.SearchPlaylists,
            "radio" => caps.LiveStreams && caps.SearchRadio,
            _ => caps.HasSearch
        };

    private void OnSourcesOrPluginsChanged()
    {
        Interlocked.Increment(ref _catalogRevision);
        _ = RefreshSourceAvailabilityCoreAsync(notifyCatalogChanged: true, CancellationToken.None);
    }

    private void OnPinnedStationsChanged() => PinnedRadioStationsChanged?.Invoke();

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try { _shutdown.Cancel(); }
        catch (AggregateException ex) { _logger.LogDebug("Discovery shutdown callbacks failed ({Count}).", ex.InnerExceptions.Count); }
        finally { _shutdown.Dispose(); }
        _library.SourcesChanged -= OnSourcesOrPluginsChanged;
        _database.PinnedRadioStationsChanged -= OnPinnedStationsChanged;
        _browseCache.Clear();
    }
}
