#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.Services.RemoteSources;
using WinUIMusicPlayer.ViewModel;

namespace WinUIMusicPlayer.Services.Online;

public sealed record OnlineOutOfLibraryDiscoveryItem(
    Music Music,
    string Reason,
    float Score);

public sealed partial class OnlineDiscoveryService
{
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
