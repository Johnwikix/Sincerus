#nullable enable
using SQLite;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.Services.LastFm;

namespace WinUIMusicPlayer.Services;

/// <summary>Persists explicit favorite and radio intents. Publication belongs to the action coordinator.</summary>
internal sealed class FavoriteService(MusicDatabaseService database, LastFmService lastFm)
{
    internal LastFmStatus Owner => lastFm.Status;

    internal Task<MusicActionResult> SetFavoriteAsync(MusicIdentity identity, bool desired,
        CancellationToken token, LastFmStatus? owner = null) =>
        SetFavoritesAsync(new[] { identity }, desired, token, owner);

    internal async Task<MusicActionResult> SetFavoritesAsync(IReadOnlyList<MusicIdentity> identities,
        bool desired, CancellationToken token, LastFmStatus? owner = null)
    {
        if (!desired && identities.Count != 1)
            throw new ArgumentException("Unfavorite requires one explicit target.", nameof(identities));

        owner ??= Owner;
        await database.WhenInitialized.WaitAsync(token).ConfigureAwait(false);
        MusicActionResult? changes = null;
        bool prepared = false;
        try
        {
            return await lastFm.SaveFavoriteBatchAsync<MusicActionResult>(tx =>
            {
                var items = MusicRelationWrite.Resolve(tx, identities);
                // A detached version is not playable, but its existing favorite is still managed locally.
                if (!desired && items[0] is { Status: MusicActionStatus.Stale, Reason: "VersionUnavailable",
                    MusicId: > 0, SongId: > 0, Target.Online: null })
                    items[0] = items[0] with { Status = MusicActionStatus.Unchanged, Reason = "" };
                var writes = ApplyFavorites(tx, items, desired, token);
                changes = new(items);
                return (writes, changes);
            }, token, owner, () =>
            {
                MusicIdentityResolver.RequireUnchangedPlugins(changes!.Items);
                prepared = true;
            }).ConfigureAwait(false);
        }
        catch (Exception error) when (prepared && changes is not null && error is not OutOfMemoryException)
        {
            return MusicRelationWrite.Unknown(changes);
        }
    }

    private List<LastFmFavoriteChange> ApplyFavorites(SQLiteConnection tx, MusicIdentity[] items,
        bool desired, CancellationToken token)
    {
        var added = new HashSet<int>();
        var positions = new List<int>(items.Length);
        for (int i = 0; i < items.Length; i++)
        {
            var item = items[i];
            if (!MusicRelationWrite.IsCandidate(item)) continue;
            if (item.Target.Online is { Kind: not "track" })
            {
                items[i] = item with { Status = MusicActionStatus.Unsupported, Reason = "NotTrack" };
                continue;
            }
            if (item.MusicId <= 0 && item.MatchedVersionId <= 0 || item.SongId <= 0)
            {
                if (desired) items[i] = item with { Status = MusicActionStatus.Stale, Reason = "Unmapped" };
                continue;
            }
            if (!added.Add(item.SongId))
            {
                items[i] = item with { Favorite = desired, Reason = "Duplicate" };
                continue;
            }
            if (item.Favorite == desired) continue;
            positions.Add(i);
        }

        if (positions.Count == 0) return [];
        int max = desired ? tx.ExecuteScalar<int>(
            "SELECT COALESCE(MAX(FavoriteOrder),0) FROM Song WHERE IsFavorite=1 AND MergedIntoSongId IS NULL") : 0;
        int order = desired ? checked(Math.Max(0, max) + positions.Count) : 0;
        static int MetadataId(MusicIdentity item) => item.MusicId > 0 ? item.MusicId : item.MatchedVersionId;
        string ids = string.Join(',', positions.Select(i => MetadataId(items[i])));
        var tracks = tx.Query<LastFmFavoriteStore.FavoriteMusicRow>($"SELECT Id,Title,Author FROM Music WHERE Id IN ({ids})")
            .ToDictionary(row => row.Id);

        List<LastFmFavoriteChange> changes = new(positions.Count);
        var rows = new object[positions.Count * 2 + 1];
        foreach (int index in positions)
        {
            var item = items[index];
            var track = tracks[MetadataId(item)];
            rows[changes.Count * 2] = item.SongId;
            rows[changes.Count * 2 + 1] = order;
            changes.Add(new(track.Id, new(track.Title?.Trim() ?? "", track.Author?.Trim() ?? "", "", 0), desired, order));
            items[index] = item with { Status = MusicActionStatus.Applied, Favorite = desired };
            order--;
        }
        rows[^1] = desired;
        string incoming = string.Join(',', Enumerable.Repeat("(?,?)", positions.Count));
        token.ThrowIfCancellationRequested();
        int updated = tx.Execute($"""
            WITH Incoming(SongId,Position) AS (VALUES {incoming})
            UPDATE Song SET IsFavorite=?,FavoriteOrder=Incoming.Position,Revision=Revision+1
            FROM Incoming WHERE Song.Id=Incoming.SongId AND Song.MergedIntoSongId IS NULL
            """, rows);
        if (updated != changes.Count) throw new InvalidOperationException("Favorite ownership changed");
        tx.Execute($"""
            WITH Incoming(SongId,Position) AS (VALUES {incoming})
            UPDATE Music SET IsFavorite=?,[Order]=Incoming.Position FROM Incoming WHERE Music.SongId=Incoming.SongId
            """, rows);
        foreach (int position in positions) database.ObserveFavoriteTransferEdit(items[position].SongId);
        return changes;
    }

    internal async Task<MusicActionResult> SetPinnedAsync(MusicIdentity identity, bool desired, CancellationToken token)
    {
        await database.WhenInitialized.WaitAsync(token).ConfigureAwait(false);
        return await MusicRelationWrite.CommitAsync(database.GetDbConnection(), tx =>
        {
            var item = MusicRelationWrite.Resolve(tx, new[] { identity })[0];
            if (!MusicRelationWrite.IsCandidate(item)) return new(new[] { item });
            var data = item.Target.Track;
            if (item.Target.Online is not { Kind: "radio" } key || (desired && data is null))
                return new(new[] { item with { Status = MusicActionStatus.Unsupported, Reason = "NotStation" } });

            var station = new PinnedRadioStation
            {
                SourceId = key.SourceId, ProviderId = key.ProviderId, StationId = key.ExternalId.Trim(),
                Name = data?.Title ?? "", Subtitle = data?.Subtitle ?? "", CoverId = data?.CoverId ?? "",
                Tags = data?.Tags ?? "", Codec = data?.Codec ?? "", BitRate = data?.BitRate ?? 0,
                HomepageUrl = data?.HomepageUrl ?? "", ExtraMetaJson = data?.ExtraMetaJson ?? "",
                PinnedAtUtcTicks = DateTime.UtcNow.Ticks
            };
            bool applied = MusicDatabaseService.SaveStation(tx, station, desired);
            var updated = item with
            {
                Status = applied ? MusicActionStatus.Applied : MusicActionStatus.Unchanged,
                Pinned = desired
            };
            return new(new[] { updated });
        }, token).ConfigureAwait(false);
    }
}
