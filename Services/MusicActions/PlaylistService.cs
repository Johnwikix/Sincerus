#nullable enable
using SQLite;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using WinUIMusicPlayer.Model;

namespace WinUIMusicPlayer.Services;

/// <summary>Owns local playlist membership. No UI or network side effects inside the transaction.</summary>
internal sealed class PlaylistService(MusicDatabaseService database) : IPlaylistWriter
{
    public async Task<MusicActionStatus> ValidateDestinationAsync(PlaylistDestination destination, CancellationToken token)
    {
        await database.WhenInitialized.WaitAsync(token).ConfigureAwait(false);
        MusicActionStatus status = MusicActionStatus.Stale;
        await database.GetDbConnection().RunInTransactionAsync(tx =>
        {
            token.ThrowIfCancellationRequested();
            status = Validate(tx, destination, out _);
        }).ConfigureAwait(false);
        return status;
    }

    private static MusicActionStatus Validate(SQLiteConnection tx, PlaylistDestination target, out string reason)
    {
        reason = "";
        if (tx.ExecuteScalar<int>("PRAGMA query_only") != 0)
        {
            reason = "ReadOnly";
            return MusicActionStatus.Denied;
        }
        if (target.PlaylistId > 0 && target.NewName is null)
        {
            // Only a persisted local row is editable. Origin metadata does not grant or revoke access.
            if (tx.ExecuteScalar<int>("SELECT EXISTS(SELECT 1 FROM PlayList WHERE Id=?)", target.PlaylistId) != 0)
                return MusicActionStatus.Unchanged;
            reason = "PlaylistDeleted";
            return MusicActionStatus.Stale;
        }

        var name = target.NewName?.Trim();
        if (target.PlaylistId != 0 || string.IsNullOrWhiteSpace(name))
        {
            reason = "InvalidPlaylist";
            return MusicActionStatus.Unsupported;
        }
        foreach (var row in tx.Query<PlayList>("SELECT Name FROM PlayList"))
        {
            if (!string.Equals(row.Name?.Trim(), name, StringComparison.OrdinalIgnoreCase)) continue;
            reason = "DuplicateName";
            return MusicActionStatus.Unsupported;
        }
        return MusicActionStatus.Unchanged;
    }

    public async Task<MusicActionResult> AddToPlaylistAsync(IReadOnlyList<MusicIdentity> identities,
        PlaylistDestination destination, CancellationToken token)
    {
        await database.WhenInitialized.WaitAsync(token).ConfigureAwait(false);
        return await MusicRelationWrite.CommitAsync(database.GetDbConnection(),
            tx => Insert(tx, identities, destination, token), token).ConfigureAwait(false);
    }

    internal static void InsertNew(SQLiteConnection tx, PlayList list, bool requireAccount)
    {
        if (list.SortOrder <= 0)
            list.SortOrder = checked(tx.ExecuteScalar<int>("SELECT COALESCE(MAX(SortOrder),0) FROM PlayList") + 1);
        tx.Insert(list, typeof(PlayList));
        RemoteSyncStore.RecordPlaylistInsert(tx, list, requireAccount);
    }

    private static MusicActionResult Insert(SQLiteConnection tx, IReadOnlyList<MusicIdentity> identities,
        PlaylistDestination destination, CancellationToken token)
    {
        int id = destination.PlaylistId;
        var status = Validate(tx, destination, out var reason);
        if (status != MusicActionStatus.Unchanged)
            return new(identities.Select(x => MusicRelationWrite.IsCandidate(x)
                ? x with { Status = status, Reason = reason } : x).ToArray(), id, Rejection: reason);

        var items = MusicRelationWrite.Resolve(tx, identities);
        var additions = SelectAdditions(tx, items, id);
        if (additions.Count == 0) return new(items, id);

        token.ThrowIfCancellationRequested();
        bool create = id == 0;
        int max = 0;
        if (create)
        {
            var list = new PlayList { Name = destination.NewName!.Trim() };
            InsertNew(tx, list, requireAccount: true);
            id = list.Id;
        }
        else
        {
            max = tx.ExecuteScalar<int>("SELECT COALESCE(MAX([Order]),0) FROM PlayListMusic WHERE PlayListId=?", id);
        }

        // Projection sorts by descending order. Preserve both the submitted order and existing member IDs.
        int order = checked(max + additions.Count);
        foreach (int index in additions)
        {
            token.ThrowIfCancellationRequested();
            var item = items[index];
            var row = new PlayListMusic
            {
                PlayListId = id, MusicId = item.MusicId, SongId = item.SongId,
                RequestedMusicId = item.Target.PinCue ? item.MusicId : null, Order = order--
            };
            tx.Insert(row, typeof(PlayListMusic));
            items[index] = item with { Status = MusicActionStatus.Applied, EntryId = row.Id };
        }
        if (!create) RemoteSyncStore.AdvanceRevision(tx);
        return new(items, id, CreatedPlaylist: create);
    }

    private static List<int> SelectAdditions(SQLiteConnection tx, MusicIdentity[] items, int playlistId)
    {
        var songs = new HashSet<int>();
        var versions = new HashSet<int>();
        var cues = new HashSet<int>();
        var cueIds = items.Where(x => x.Target.PinCue && x.MusicId > 0).Select(x => x.MusicId).Distinct().ToArray();
        if (cueIds.Length > 0)
        {
            foreach (var track in tx.Query<Music>($"SELECT Id FROM Music WHERE CueTrackNo>0 AND Id IN ({string.Join(',', cueIds)})"))
                cues.Add(track.Id);
        }

        if (playlistId > 0)
        {
            // Restrict the projection to this selection, including legacy entries with a concrete version only.
            // These SQL lists contain positive database integers, never caller-provided names or external IDs.
            var songIds = string.Join(',', items.Where(x => x.SongId > 0).Select(x => x.SongId).Distinct());
            if (songIds.Length == 0) songIds = "NULL";
            string pinned = cueIds.Length == 0 ? "NULL" : string.Join(',', cueIds);
            foreach (var row in tx.Query<PlayListMusic>($"""
                SELECT DISTINCT COALESCE(NULLIF(p.SongId,0),m.SongId,0) AS SongId,p.RequestedMusicId
                FROM PlayListMusic p LEFT JOIN Music m ON COALESCE(p.SongId,0)=0
                    AND m.Id=COALESCE(NULLIF(p.RequestedMusicId,0),p.MusicId)
                WHERE p.PlayListId=? AND (p.SongId IN ({songIds}) OR m.SongId IN ({songIds})
                    OR p.RequestedMusicId IN ({pinned}))
                """, playlistId))
            {
                if (row.SongId > 0) songs.Add(row.SongId);
                if (row.RequestedMusicId is > 0) versions.Add(row.RequestedMusicId.Value);
            }
        }
        List<int> additions = [];
        HashSet<int> batchSongs = [];
        HashSet<int> batchVersions = [];
        for (int i = 0; i < items.Length; i++)
        {
            var item = items[i];
            if (!MusicRelationWrite.IsCandidate(item)) continue;
            bool pin = item.Target.PinCue;
            if (item.MusicId <= 0 || item.SongId <= 0 || (pin && !cues.Contains(item.MusicId)))
            {
                items[i] = item with { Status = MusicActionStatus.Unsupported, Reason = "InvalidMember" };
                continue;
            }
            if (pin ? versions.Contains(item.MusicId) : songs.Contains(item.SongId))
            {
                items[i] = item with { Reason = "AlreadyExists" };
                continue;
            }
            if (pin ? !batchVersions.Add(item.MusicId) : !batchSongs.Add(item.SongId))
            {
                items[i] = item with { Reason = "Duplicate" };
                continue;
            }
            if (pin) batchSongs.Add(item.SongId);
            additions.Add(i);
        }
        return additions;
    }

    public async Task<MusicActionResult> ReconcileAsync(MusicActionResult uncertain, CancellationToken token)
    {
        if (uncertain.PlaylistId <= 0) return uncertain;
        await database.WhenInitialized.WaitAsync(token).ConfigureAwait(false);
        var results = uncertain.Items.ToArray();
        string ids = string.Join(',', results.Where(x => x.Reason == "CommitUnknown" && x.EntryId > 0).Select(x => x.EntryId));
        if (ids.Length == 0) return uncertain;
        await database.GetDbConnection().RunInTransactionAsync(tx =>
        {
            token.ThrowIfCancellationRequested();
            var matches = tx.Query<PlayListMusic>($"SELECT * FROM PlayListMusic WHERE Id IN ({ids})")
                .ToDictionary(row => row.Id);
            for (int i = 0; i < results.Length; i++)
            {
                var item = results[i];
                if (item.Reason != "CommitUnknown" || item.EntryId <= 0) continue;
                if (!matches.TryGetValue(item.EntryId, out var member))
                    results[i] = item with { Status = MusicActionStatus.Failed, Reason = "NotCommitted" };
                else if (member.PlayListId == uncertain.PlaylistId && member.MusicId == item.MusicId
                    && member.SongId == item.SongId && member.RequestedMusicId == (item.Target.PinCue ? item.MusicId : null))
                    results[i] = item with { Status = MusicActionStatus.Applied, Reason = "" };
            }
        }).ConfigureAwait(false);
        // A provisional autoincrement ID can be reused after rollback. Only a matching
        // committed member confirms the new destination. A retry otherwise needs consent.
        if (uncertain.CreatedPlaylist && results.Any(item => item.Reason == "NotCommitted")
            && !results.Any(item => item.Status == MusicActionStatus.Applied || item.Reason == "CommitUnknown"))
            return uncertain with { Items = results, PlaylistId = 0, CreatedPlaylist = false, Rejection = "ReselectPlaylist" };
        return uncertain with { Items = results };
    }
}
