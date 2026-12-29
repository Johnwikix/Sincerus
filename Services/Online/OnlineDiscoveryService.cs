#nullable enable
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.Services.Recommendations;
using WinUIMusicPlayer.Services.RemoteSources;
using WinUIMusicPlayer.Services.WebDav;
using WinUIMusicPlayer.ViewModel;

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

public sealed record OnlineOutOfLibraryDiscoveryItem(
    Music Music,
    string Reason,
    float Score);

/// <summary>
/// 在线浏览、联邦搜索、集合下钻、收藏电台与库外延伸发现的应用级协调服务。
/// 所有网络调用均带明确超时与取消透传，单源失败隔离；未启用在线源时零后台开销。
/// </summary>
public sealed class OnlineDiscoveryService : IDisposable
{
    private static readonly TimeSpan BrowseCacheTtl = TimeSpan.FromMinutes(15);
    private const int MaxBrowseCacheEntries = 64;
    private const int SuggestionLimit = 8;

    private readonly MusicDatabaseService _database;
    private readonly WebDavLibraryService _library;
    private readonly ICommunityRecommendationSource _community;
    private readonly ILogger<OnlineDiscoveryService> _logger;
    private readonly ConcurrentDictionary<string, (DateTimeOffset ExpiresAtUtc, OnDemandPage Page)> _browseCache = new(StringComparer.Ordinal);
    private readonly object _availabilityGate = new();
    private long _availabilityGeneration;

    private volatile bool _hasEnabledOnDemandSources;
    private volatile bool _hasAnyOnlinePlaybackCapability;
    private bool _disposed;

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
        var result = new List<OnlineSourceEntry>(sources.Count);
        foreach (var source in sources)
        {
            var descriptor = _library.GetProviderDescriptor(source);
            if (descriptor is not null) result.Add(new OnlineSourceEntry(source, descriptor));
        }
        return result;
    }

    public async Task<OnDemandPage> BrowseAsync(
        int sourceId,
        string? nodeId = null,
        string? cursor = null,
        int pageSize = 24,
        bool bypassCache = false,
        CancellationToken token = default)
    {
        string cacheKey = $"{sourceId}|{nodeId ?? ""}|{cursor ?? ""}|{pageSize}";
        if (!bypassCache && _browseCache.TryGetValue(cacheKey, out var cached) && cached.ExpiresAtUtc > DateTimeOffset.UtcNow)
            return cached.Page;

        var source = await _database.GetRemoteSourceAsync(sourceId).ConfigureAwait(false)
            ?? throw new WebDavException("SourceUnavailable");
        var provider = _library.TryGetOnDemandProvider(source)
            ?? throw new WebDavException("SourceUnavailable");

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));

        var session = await _library.ConnectPluginSessionAsync(source, provider, timeout.Token).ConfigureAwait(false);
        OnDemandPage page;
        try
        {
            page = await provider.BrowseAsync(session, nodeId, cursor, pageSize, timeout.Token).ConfigureAwait(false);
        }
        catch (WebDavException ex) when (ex.Code == "AuthenticationFailed")
        {
            _library.ForgetPluginSession(source);
            session = await _library.ConnectPluginSessionAsync(source, provider, timeout.Token).ConfigureAwait(false);
            page = await provider.BrowseAsync(session, nodeId, cursor, pageSize, timeout.Token).ConfigureAwait(false);
        }

        if (_browseCache.Count >= MaxBrowseCacheEntries) _browseCache.Clear();
        _browseCache[cacheKey] = (DateTimeOffset.UtcNow + BrowseCacheTtl, page);
        return page;
    }

    // 单源遵循用户的明确选择；“全部来源”只向允许全局搜索且支持当前类别的插件发送输入。
    public async Task<IReadOnlyList<string>> SuggestAsync(
        int? sourceId, string query, string kind, CancellationToken token)
    {
        query = query.Trim();
        if (_disposed || query.Length is 0 or > 256) return [];

        var sources = await GetEnabledOnDemandSourcesAsync(token).ConfigureAwait(false);
        var requests = new List<Task<IReadOnlyList<string>>>();
        foreach (var entry in sources)
        {
            var caps = entry.Descriptor.Capabilities.EffectiveOnDemand;
            if (!caps.Suggest || !SupportsSearchKind(caps, kind)) continue;
            if (sourceId.HasValue ? entry.Source.Id != sourceId.Value : !entry.Source.IncludeInGlobalSearch) continue;

            requests.Add(SuggestOneAsync(entry.Source, query, kind, token));
        }
        if (requests.Count == 0) return [];

        var groups = await Task.WhenAll(requests).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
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
        WebDavSource source, string query, string kind, CancellationToken token)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(4));
        try
        {
            var provider = _library.TryGetOnDemandProvider(source);
            if (provider is null || !provider.Descriptor.Capabilities.EffectiveOnDemand.Suggest) return [];
            var session = await _library.ConnectPluginSessionAsync(source, provider, timeout.Token).ConfigureAwait(false);
            return await provider.SuggestAsync(session, query, kind, SuggestionLimit, timeout.Token).ConfigureAwait(false);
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

    public async Task<OnDemandPage> SearchSingleSourceAsync(
        int sourceId,
        string query,
        string kind = "track",
        string? cursor = null,
        int pageSize = 30,
        CancellationToken token = default)
    {
        if (string.IsNullOrWhiteSpace(query))
            return new OnDemandPage([]);

        var source = await _database.GetRemoteSourceAsync(sourceId).ConfigureAwait(false)
            ?? throw new WebDavException("SourceUnavailable");
        var provider = _library.TryGetOnDemandProvider(source)
            ?? throw new WebDavException("SourceUnavailable");

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));

        var session = await _library.ConnectPluginSessionAsync(source, provider, timeout.Token).ConfigureAwait(false);
        try
        {
            return await provider.SearchAsync(session, query.Trim(), kind, cursor, pageSize, timeout.Token).ConfigureAwait(false);
        }
        catch (WebDavException ex) when (ex.Code == "AuthenticationFailed")
        {
            _library.ForgetPluginSession(source);
            session = await _library.ConnectPluginSessionAsync(source, provider, timeout.Token).ConfigureAwait(false);
            return await provider.SearchAsync(session, query.Trim(), kind, cursor, pageSize, timeout.Token).ConfigureAwait(false);
        }
    }

    public async Task<List<OnlineSearchGroupResult>> SearchFederatedAsync(
        string query,
        string kind = "track",
        int perSourceLimit = 8,
        CancellationToken token = default)
    {
        if (string.IsNullOrWhiteSpace(query)) return [];

        var sources = await GetEnabledOnDemandSourcesAsync(token).ConfigureAwait(false);
        var eligible = sources.Where(entry => entry.Source.IncludeInGlobalSearch && SupportsSearchKind(entry.Descriptor.Capabilities.EffectiveOnDemand, kind)).ToList();
        if (eligible.Count == 0) return [];

        var tasks = eligible.Select(entry => SearchOneIsolatedAsync(entry, query.Trim(), kind, perSourceLimit, token)).ToArray();
        var groups = await Task.WhenAll(tasks).ConfigureAwait(false);
        return [.. groups];
    }

    private async Task<OnlineSearchGroupResult> SearchOneIsolatedAsync(
        OnlineSourceEntry entry,
        string query,
        string kind,
        int pageSize,
        CancellationToken token)
    {
        using var perSource = CancellationTokenSource.CreateLinkedTokenSource(token);
        perSource.CancelAfter(TimeSpan.FromSeconds(8));
        try
        {
            var page = await SearchSingleSourceAsync(entry.Source.Id, query, kind, cursor: null, pageSize: pageSize, perSource.Token).ConfigureAwait(false);
            return new OnlineSearchGroupResult(entry.Source, entry.Descriptor, page.Items, page.NextCursor, ErrorMessage: null);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            return new OnlineSearchGroupResult(entry.Source, entry.Descriptor, [], null, Utils.WebDavText.Error("PluginTimeout"));
        }
        catch (WebDavException ex)
        {
            return new OnlineSearchGroupResult(entry.Source, entry.Descriptor, [], null, Utils.WebDavText.Error(ex.Code));
        }
        catch (Exception)
        {
            return new OnlineSearchGroupResult(entry.Source, entry.Descriptor, [], null, Utils.WebDavText.Error("ConnectionFailed"));
        }
    }

    public async Task<OnDemandCollectionResult> GetCollectionAsync(
        int sourceId,
        string kind,
        string collectionId,
        string? cursor = null,
        int pageSize = 50,
        CancellationToken token = default)
    {
        var source = await _database.GetRemoteSourceAsync(sourceId).ConfigureAwait(false)
            ?? throw new WebDavException("SourceUnavailable");
        var provider = _library.TryGetOnDemandProvider(source)
            ?? throw new WebDavException("SourceUnavailable");

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));

        var session = await _library.ConnectPluginSessionAsync(source, provider, timeout.Token).ConfigureAwait(false);
        try
        {
            return await provider.GetCollectionAsync(session, kind, collectionId, cursor, pageSize, timeout.Token).ConfigureAwait(false);
        }
        catch (WebDavException ex) when (ex.Code == "AuthenticationFailed")
        {
            _library.ForgetPluginSession(source);
            session = await _library.ConnectPluginSessionAsync(source, provider, timeout.Token).ConfigureAwait(false);
            return await provider.GetCollectionAsync(session, kind, collectionId, cursor, pageSize, timeout.Token).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// 双轨推荐（Lane B）：消费 Last.fm 已缓存的相似曲目信号，筛出本地曲库未收录的候选，
    /// 构造成零额外网络请求的延迟解析发现卡片（仅点击播放时实时解析直链）。
    /// </summary>
    public async Task<List<OnlineOutOfLibraryDiscoveryItem>> BuildOutOfLibraryDiscoveryAsync(
        IReadOnlySet<string> inLibraryRecordingKeys,
        int limit = 12,
        CancellationToken token = default)
    {
        var onDemand = await GetEnabledOnDemandSourcesAsync(token).ConfigureAwait(false);
        var resolvers = await _library.GetEnabledSourcesByModeAsync(SourceCatalogMode.Resolver, token).ConfigureAwait(false);
        bool canResolveTracks = resolvers.Count > 0 ||
            onDemand.Any(static s => s.Source.IncludeInGlobalSearch && s.Descriptor.Capabilities.EffectiveOnDemand.SearchTracks);
        if (!canResolveTracks) return [];

        var snapshot = _community.Snapshot;
        if (snapshot.Tracks.Count == 0) return [];

        var ranked = snapshot.Tracks
            .OrderByDescending(static pair => pair.Value)
            .ThenBy(static pair => pair.Key, StringComparer.OrdinalIgnoreCase);

        var artistCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var results = new List<OnlineOutOfLibraryDiscoveryItem>(limit);
        string reasonTemplate = Utils.ToolUtils.GetString("HomeOnlineDiscoveryReason");

        foreach (var pair in ranked)
        {
            token.ThrowIfCancellationRequested();
            if (results.Count >= limit) break;
            if (inLibraryRecordingKeys.Contains(pair.Key)) continue;

            int sep = pair.Key.IndexOf('\u001f');
            if (sep <= 0 || sep >= pair.Key.Length - 1) continue;
            string artist = pair.Key[..sep].Trim();
            string title = pair.Key[(sep + 1)..].Trim();
            if (artist.Length == 0 || title.Length == 0) continue;

            int artistCount = artistCounts.GetValueOrDefault(artist);
            if (artistCount >= 2) continue;
            artistCounts[artist] = artistCount + 1;

            var lazyMusic = OnlineTrackProjection.ToLazyDiscoveryMusic(title, artist);
            results.Add(new OnlineOutOfLibraryDiscoveryItem(
                Music: lazyMusic,
                Reason: reasonTemplate,
                Score: pair.Value));
        }

        return results;
    }

    public Task<List<PinnedRadioStation>> GetPinnedRadioStationsAsync(CancellationToken token = default) =>
        _database.GetPinnedRadioStationsAsync(token);

    public Task<bool> IsRadioStationPinnedAsync(int sourceId, string stationId, CancellationToken token = default) =>
        _database.IsRadioStationPinnedAsync(sourceId, stationId, token);

    public Task PinRadioStationAsync(WebDavSource source, OnDemandItem station, CancellationToken token = default) =>
        _database.PinRadioStationAsync(new PinnedRadioStation
        {
            SourceId = source.Id,
            ProviderId = source.EffectiveProviderId,
            StationId = station.Id,
            Name = station.Title,
            Subtitle = string.IsNullOrWhiteSpace(station.Subtitle) ? source.Name : station.Subtitle,
            Tags = station.Tags is { Count: > 0 } ? string.Join(", ", station.Tags) : "",
            CoverId = station.CoverId,
            Codec = station.Codec,
            BitRate = station.BitRate,
            HomepageUrl = station.HomepageUrl,
            ExtraMetaJson = station.ExtraMetaJson
        }, token);

    public Task UnpinRadioStationAsync(int sourceId, string stationId, CancellationToken token = default) =>
        _database.UnpinRadioStationAsync(sourceId, stationId, token);

    public Task<Music> MaterializeAndFavoriteAsync(WebDavSource source, Music ephemeralMusic, CancellationToken token = default) =>
        _database.MaterializeOnDemandTrackAsync(source, ephemeralMusic, setFavorite: true, token);

    /// <summary>
    /// 切换在线点播单曲收藏态（不在此处修改 XAML 绑定的 ephemeralMusic，调用方应在 UI 线程同步状态）。
    /// 返回切换后的最新 IsFavorite 状态。
    /// </summary>
    public async Task<bool> ToggleTrackFavoriteAsync(
        WebDavSource source,
        Music ephemeralMusic,
        bool addOnly = false,
        CancellationToken token = default)
    {
        var online = ephemeralMusic.OnlineTrack ?? throw new InvalidOperationException("Track is not an ephemeral online track.");
        if (online.IsLiveStream || string.IsNullOrWhiteSpace(online.ExternalId))
            throw new InvalidOperationException("Track cannot be materialized as a favorite.");

        var existing = await _database.GetRemoteMusicAsync(source.Id, online.ExternalId.Trim()).ConfigureAwait(false);
        if (existing is not null)
        {
            bool currentlyFav = await _database.IsMusicFavoritedAsync(existing.Id, token).ConfigureAwait(false);
            if (addOnly && currentlyFav) return true;
            bool nextFav = !currentlyFav;
            existing.IsFavorite = nextFav;
            existing.Order = nextFav ? await _database.GetNextFavoriteOrderAsync(token).ConfigureAwait(false) : 0;
            await _database.SaveFavouriteCoreAsync(existing).ConfigureAwait(false);
            return nextFav;
        }

        var row = await _database.MaterializeOnDemandTrackAsync(source, ephemeralMusic, setFavorite: false, token).ConfigureAwait(false);
        row.IsFavorite = true;
        row.Order = await _database.GetNextFavoriteOrderAsync(token).ConfigureAwait(false);
        await _database.SaveFavouriteCoreAsync(row).ConfigureAwait(false);
        return true;
    }

    public async Task<Music> MaterializeAndAddToPlaylistAsync(WebDavSource source, Music ephemeralMusic, int playlistId, CancellationToken token = default)
    {
        var row = await _database.MaterializeOnDemandTrackAsync(source, ephemeralMusic, setFavorite: false, token).ConfigureAwait(false);
        await _database.AddMusicToPlayList(playlistId, row.Id).ConfigureAwait(false);
        return row;
    }

    public static bool SupportsSearchKind(OnDemandCapabilities caps, string kind) =>
        (kind ?? "track").Trim().ToLowerInvariant() switch
        {
            "track" => caps.SearchTracks,
            "album" => caps.SearchAlbums,
            "artist" => caps.SearchArtists,
            "playlist" => caps.SearchPlaylists,
            "radio" => caps.LiveStreams,
            _ => caps.HasSearch
        };

    private void OnSourcesOrPluginsChanged()
    {
        _browseCache.Clear();
        _ = RefreshSourceAvailabilityCoreAsync(notifyCatalogChanged: true, CancellationToken.None);
    }

    private void OnPinnedStationsChanged() => PinnedRadioStationsChanged?.Invoke();

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _library.SourcesChanged -= OnSourcesOrPluginsChanged;
        _database.PinnedRadioStationsChanged -= OnPinnedStationsChanged;
        _browseCache.Clear();
    }
}
