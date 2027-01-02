#nullable enable
using System;
using System.Collections.Generic;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using SQLite;
using WinUIMusicPlayer.Model;

namespace WinUIMusicPlayer.Services;

public partial class MusicDatabaseService
{
    public event Action? PinnedRadioStationsChanged;

    partial void RemoveOnDemandSourceArtifacts(SQLiteConnection db, int sourceId)
    {
        db.Execute("DELETE FROM PinnedRadioStation WHERE SourceId = ?", sourceId);
    }

    public async Task<List<PinnedRadioStation>> GetPinnedRadioStationsAsync(CancellationToken token = default)
    {
        await WhenInitialized.ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        return await _dbConnection.QueryAsync<PinnedRadioStation>(
            "SELECT * FROM PinnedRadioStation ORDER BY SortOrder ASC, PinnedAtUtcTicks DESC").ConfigureAwait(false);
    }

    public async Task<bool> IsRadioStationPinnedAsync(int sourceId, string stationId, CancellationToken token = default)
    {
        if (sourceId <= 0 || string.IsNullOrWhiteSpace(stationId)) return false;
        await WhenInitialized.ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        int count = await _dbConnection.ExecuteScalarAsync<int>(
            "SELECT COUNT(*) FROM PinnedRadioStation WHERE SourceId = ? AND StationId = ? COLLATE BINARY",
            sourceId, stationId.Trim()).ConfigureAwait(false);
        return count > 0;
    }

    public async Task PinRadioStationAsync(PinnedRadioStation station, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(station);
        if (station.SourceId <= 0 || string.IsNullOrWhiteSpace(station.StationId))
            throw new ArgumentException("Invalid radio station identity.", nameof(station));

        await WhenInitialized.ConfigureAwait(false);
        token.ThrowIfCancellationRequested();

        station.PinnedAtUtcTicks = station.PinnedAtUtcTicks > 0 ? station.PinnedAtUtcTicks : DateTime.UtcNow.Ticks;
        await _dbConnection.RunInTransactionAsync(db =>
        {
            token.ThrowIfCancellationRequested();
            SaveStation(db, station, desired: true, refresh: true);
        }).ConfigureAwait(false);

        PinnedRadioStationsChanged?.Invoke();
    }

    internal static bool SaveStation(SQLiteConnection db, PinnedRadioStation station, bool desired, bool refresh = false)
    {
        if (station.SourceId <= 0 || string.IsNullOrWhiteSpace(station.StationId))
            throw new ArgumentException("Invalid radio station identity.", nameof(station));
        station.StationId = station.StationId.Trim();
        if (!desired)
            return db.Execute("DELETE FROM PinnedRadioStation WHERE SourceId=? AND StationId=? COLLATE BINARY",
                station.SourceId, station.StationId) > 0;
        var existing = db.FindWithQuery<PinnedRadioStation>(
            "SELECT * FROM PinnedRadioStation WHERE SourceId = ? AND StationId = ? COLLATE BINARY",
            station.SourceId, station.StationId);
        if (existing is not null)
        {
            if (!refresh) return false;
            existing.ProviderId = station.ProviderId;
            existing.Name = station.Name;
            existing.Subtitle = station.Subtitle;
            existing.Tags = station.Tags;
            existing.CoverId = station.CoverId;
            existing.Codec = station.Codec;
            existing.BitRate = station.BitRate;
            existing.HomepageUrl = station.HomepageUrl;
            existing.ExtraMetaJson = station.ExtraMetaJson;
            db.Update(existing);
            station.Id = existing.Id;
        }
        else
        {
            station.PinnedAtUtcTicks = station.PinnedAtUtcTicks > 0 ? station.PinnedAtUtcTicks : DateTime.UtcNow.Ticks;
            int maxOrder = db.ExecuteScalar<int>("SELECT COALESCE(MAX(SortOrder), 0) FROM PinnedRadioStation");
            station.SortOrder = maxOrder + 1;
            db.Insert(station);
        }
        return true;
    }

    public async Task UnpinRadioStationAsync(int sourceId, string stationId, CancellationToken token = default)
    {
        if (sourceId <= 0 || string.IsNullOrWhiteSpace(stationId)) return;
        await WhenInitialized.ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        int affected = await _dbConnection.ExecuteAsync(
            "DELETE FROM PinnedRadioStation WHERE SourceId = ? AND StationId = ? COLLATE BINARY",
            sourceId, stationId.Trim()).ConfigureAwait(false);
        if (affected > 0) PinnedRadioStationsChanged?.Invoke();
    }

    public async Task<bool> IsMusicFavoritedAsync(int musicId, CancellationToken token = default)
    {
        if (musicId <= 0) return false;
        await WhenInitialized.ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        return await _dbConnection.ExecuteScalarAsync<int>("""
            SELECT COALESCE(
                (SELECT s.IsFavorite FROM Song s JOIN Music m ON m.SongId = s.Id WHERE m.Id = ?),
                (SELECT IsFavorite FROM Music WHERE Id = ?),
                0)
            """, musicId, musicId).ConfigureAwait(false) != 0;
    }

    public async Task<int> GetNextFavoriteOrderAsync(CancellationToken token = default)
    {
        await WhenInitialized.ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        int maxOrder = 0;
        await _dbConnection.RunInTransactionAsync(db =>
        {
            maxOrder = ComputeNextFavoriteOrder(db);
        }).ConfigureAwait(false);
        return maxOrder;
    }

    private static int ComputeNextFavoriteOrder(SQLiteConnection db) =>
        MusicMetadataStorage.HasSongs(db)
            ? db.ExecuteScalar<int>("SELECT COALESCE(MAX(FavoriteOrder), 0) FROM Song WHERE IsFavorite = 1 AND MergedIntoSongId IS NULL") + 1
            : db.ExecuteScalar<int>("SELECT COALESCE(MAX(\"Order\"), 0) FROM Music WHERE IsFavorite = 1") + 1;

    /// <summary>
    /// 按需单曲物化：仅在用户显式收藏或加入歌单时，把在线点播单曲沉淀为一条轻量远程 Music + RemoteTrack，
    /// 复用歌单、歌词、统计与多版本归并能力；直播电台不允许调用此接口。
    /// </summary>
    public async Task<Music> MaterializeOnDemandTrackAsync(
        WebDavSource source,
        Music ephemeralMusic,
        bool setFavorite = false,
        CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(ephemeralMusic);
        var online = ephemeralMusic.OnlineTrack ?? throw new InvalidOperationException("Track is not an ephemeral online track.");
        if (online.IsLiveStream)
            throw new InvalidOperationException("Live radio streams cannot be materialized into the Music library table.");
        if (string.IsNullOrWhiteSpace(online.ExternalId))
            throw new InvalidOperationException("Online track requires a stable external ID to materialize.");

        await WhenInitialized.ConfigureAwait(false);
        token.ThrowIfCancellationRequested();

        string externalId = online.ExternalId.Trim();
        string providerId = source.EffectiveProviderId;
        string resourceIdentity = $"online:{source.Id}:{providerId}:{externalId}";
        string imageHash = !string.IsNullOrWhiteSpace(ephemeralMusic.ImageHash)
            ? ephemeralMusic.ImageHash
            : ComputeOnlineCoverHash(providerId, online.CoverId);

        Music? materialized = null;
        bool newlyInsertedOrRestored = false;
        bool favoriteChanged = false;

        await _dbConnection.RunInTransactionAsync(db =>
        {
            token.ThrowIfCancellationRequested();
            var existingRemote = db.FindWithQuery<RemoteTrack>(
                "SELECT * FROM RemoteTrack WHERE SourceId = ? AND Href = ? COLLATE BINARY",
                source.Id, externalId);
            var existingMusic = existingRemote is null ? null : db.Find<Music>(existingRemote.MusicId);

            if (existingMusic is not null)
            {
                bool changed = false;
                if (existingMusic.IsDetached || existingMusic.IsMissing)
                {
                    existingMusic.IsDetached = false;
                    existingMusic.IsMissing = false;
                    newlyInsertedOrRestored = true;
                    changed = true;
                }
                bool hasSongs = MusicMetadataStorage.HasSongs(db);
                bool alreadyFav = hasSongs && existingMusic.SongId > 0
                    ? db.ExecuteScalar<int>("SELECT COALESCE(IsFavorite, 0) FROM Song WHERE Id = ?", existingMusic.SongId) != 0
                    : existingMusic.IsFavorite;
                if (setFavorite && !alreadyFav)
                {
                    int nextOrder = ComputeNextFavoriteOrder(db);
                    existingMusic.IsFavorite = true;
                    existingMusic.Order = nextOrder;
                    changed = true;
                    favoriteChanged = true;
                    if (hasSongs && existingMusic.SongId > 0)
                    {
                        db.Execute("UPDATE Song SET IsFavorite = 1, FavoriteOrder = ?, Revision = Revision + 1 WHERE Id = ?", nextOrder, existingMusic.SongId);
                        db.Execute("UPDATE Music SET IsFavorite = 1, [Order] = ? WHERE SongId = ?", nextOrder, existingMusic.SongId);
                    }
                }
                if (string.IsNullOrWhiteSpace(existingMusic.ImageHash) && imageHash.Length > 0)
                {
                    existingMusic.ImageHash = imageHash;
                    changed = true;
                }
                if (changed)
                {
                    existingMusic.UpdateTime = DateTime.Now;
                    db.Update(existingMusic);
                }
                if (existingRemote is not null &&
                    (existingRemote.Missing || existingRemote.CoverId != online.CoverId ||
                     existingRemote.ResourcePath != resourceIdentity || existingRemote.ParentHref != online.ExtraMetaJson))
                {
                    existingRemote.Missing = false;
                    existingRemote.SeenRun = "ondemand";
                    existingRemote.ResourcePath = resourceIdentity;
                    if (!string.IsNullOrEmpty(online.CoverId)) existingRemote.CoverId = online.CoverId;
                    if (!string.IsNullOrEmpty(online.ExtraMetaJson)) existingRemote.ParentHref = online.ExtraMetaJson;
                    db.Update(existingRemote);
                }
                materialized = existingMusic;
            }
            else
            {
                favoriteChanged = setFavorite;
                materialized = InsertOnDemandTrack(db, source, ephemeralMusic, setFavorite);
                newlyInsertedOrRestored = true;
            }
        }).ConfigureAwait(false);

        if (newlyInsertedOrRestored && materialized is not null)
        {
            await ApplyAutomaticSongLinksAsync(new[] { materialized }).ConfigureAwait(false);
        }
        await PublishLibraryChangesAsync(token).ConfigureAwait(false);
        if (favoriteChanged)
        {
            NotifyRemoteSyncDataChanged();
            NotifyRecommendationPreferencesChanged();
        }
        return materialized!;
    }

    // 兼容入口和批量保存共享同一写入格式。调用方负责在同一事务中确认没有现有映射。
    internal static Music InsertOnDemandTrack(SQLiteConnection db, WebDavSource source, Music ephemeralMusic, bool setFavorite) =>
        InsertOnDemandVersion(db, source, ephemeralMusic, ephemeralMusic.OnlineTrack!, setFavorite, null);

    internal static Music InsertOnDemandVersion(SQLiteConnection db, WebDavSource source, Music ephemeralMusic,
        OnlineTrackPayload online, bool setFavorite, SongRecord? downloadedSong)
    {
        string externalId = online.ExternalId.Trim();
        string providerId = source.EffectiveProviderId;
        string canonicalPath = $"online://{source.Id}/{providerId}/{externalId}";
        string resourceIdentity = $"online:{source.Id}:{providerId}:{externalId}";
        string imageHash = downloadedSong is null && !string.IsNullOrWhiteSpace(ephemeralMusic.ImageHash)
            ? ephemeralMusic.ImageHash
            : ComputeOnlineCoverHash(providerId, online.CoverId);
        int favoriteOrder = downloadedSong?.FavoriteOrder ?? (setFavorite ? ComputeNextFavoriteOrder(db) : 0);
        var row = new Music
        {
            SourceId = source.Id,
            Path = canonicalPath,
            Title = ephemeralMusic.Title,
            Author = ephemeralMusic.Author,
            Album = ephemeralMusic.Album,
            Isrc = ephemeralMusic.Isrc,
            AlbumArtist = ephemeralMusic.AlbumArtist,
            Genre = ephemeralMusic.Genre,
            TrackNumber = ephemeralMusic.TrackNumber,
            DiskNumber = ephemeralMusic.DiskNumber,
            Year = ephemeralMusic.Year,
            Duration = ephemeralMusic.Duration,
            Extension = string.IsNullOrWhiteSpace(ephemeralMusic.Extension) ? "mp3" : ephemeralMusic.Extension.TrimStart('.').ToLowerInvariant(),
            BitRate = ephemeralMusic.BitRate,
            FolderPath = $"online://{source.Id}",
            LastLevelFolderPath = source.Name,
            ImageHash = imageHash,
            SongId = downloadedSong?.Id ?? 0,
            IsFavorite = downloadedSong?.IsFavorite ?? setFavorite,
            Order = favoriteOrder,
            CreateTime = DateTime.Now,
            UpdateTime = DateTime.Now
        };
        db.Insert(row);
        if (downloadedSong is null)
            MusicMetadataStorage.AttachSong(db, row);

        var remote = new RemoteTrack
        {
            MusicId = row.Id,
            SourceId = source.Id,
            Href = externalId,
            ParentHref = online.ExtraMetaJson,
            Length = -1,
            ETag = "",
            Modified = "",
            MetadataState = "Ready",
            SeenRun = "ondemand",
            Missing = false,
            ResourcePath = resourceIdentity,
            Extension = row.Extension,
            CoverId = online.CoverId
        };
        db.InsertOrReplace(remote);
        return row;
    }

    public static string ComputeOnlineCoverHash(string providerId, string? coverId)
    {
        if (string.IsNullOrWhiteSpace(coverId)) return string.Empty;
        string raw = string.Concat("online:", providerId.Trim().ToLowerInvariant(), "\0", coverId.Trim());
        return "ol_" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(raw)))[..40];
    }
}
