#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.Services.WebDav;
using WinUIMusicPlayer.Services.RemoteSources;
using WinUIMusicPlayer.ViewModel;

namespace WinUIMusicPlayer.Services.Online;

public sealed record OnlineOutOfLibraryDiscoveryItem(
    Music Music,
    string Reason,
    float Score);

public sealed partial class OnlineDiscoveryService
{
    // Resolve links on demand. Never persist an expiring media URL or infer the account from a song title.
    internal async Task<(SourceStamp Stamp, string Id)> GetPlaybackEntityAsync(
        Music music, string kind, string name, CancellationToken token)
    {
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(token, _stopping);
        var current = await CurrentAsync(music.SourceId, lifetime.Token).ConfigureAwait(false);
        var descriptor = current.Provider.Descriptor;
        string trackId;
        if (music.OnlineTrack is { } track)
        {
            if (track.IsLiveStream || !OnlineTrackAuthorization.Matches(music, current.Source, descriptor))
                throw new WebDavException("ResourceChanged");
            trackId = track.ExternalId;
        }
        else
        {
            var stored = await _database.GetRemoteTrackAsync(music.Id).ConfigureAwait(false);
            if (music.IsMissing || music.IsDetached || stored is not { SeenRun: "ondemand", Missing: false } ||
                stored.SourceId != current.Source.Id ||
                stored.ResourcePath != $"online:{current.Source.Id}:{current.Key.Provider}:{stored.Href}" ||
                !descriptor.AcceptsApproval(current.Source.ApprovedPermissionsHash))
                throw new WebDavException("ResourceChanged");
            trackId = stored.Href;
        }
        if (string.IsNullOrWhiteSpace(trackId)) throw new WebDavException("ResourceMissing");

        var caps = descriptor.Capabilities.EffectiveOnDemand;
        string id = "";
        if (caps.HasTrackExport && caps.HasCollectionExport)
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
            deadline.CancelAfter(TimeSpan.FromSeconds(5));
            try
            {
                var session = await _library.ConnectPluginSessionAsync(current.Source, current.Provider, deadline.Token).ConfigureAwait(false);
                await VerifyCurrentAsync(current, deadline.Token).ConfigureAwait(false);
                var item = await current.Provider.GetTrackAsync(session, trackId, deadline.Token).ConfigureAwait(false);
                if (item is { Kind: "track" } && item.Id == trackId)
                {
                    if (kind == "album") id = item.AlbumId;
                    else if (item.ArtistLinks?.TryGetValue(name, out var artistId) == true) id = artistId;
                }
            }
            catch (Exception ex) when (!lifetime.IsCancellationRequested &&
                ex is not WebDavException { Code: "ResourceChanged" or "AuthenticationFailed" or "SourceUnavailable" })
            {
                _logger.LogDebug("点播曲目详情不可用，将在原来源查找 {Kind}: {Type}", kind, ex.GetType().Name);
            }
        }
        await VerifyCurrentAsync(current, lifetime.Token).ConfigureAwait(false);
        return (current.Key.Stamp, id);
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
}
