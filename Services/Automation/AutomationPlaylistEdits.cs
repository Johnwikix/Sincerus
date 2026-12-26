using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using SQLitePCL;

namespace WinUIMusicPlayer.Services.Automation;

// 由调用方持有唯一写事务，同步意图、条目及回执一起提交。预演执行相同的校验后由调用方回滚。
internal static partial class AutomationPlaylistEdits
{
    internal static Reply Execute(sqlite3 db, Query query, Registration grant, CollectionOperation op, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (grant.Access != 2 || grant.Policy.WriteUntil <= DateTimeOffset.UtcNow.ToUnixTimeSeconds())
            throw new UnauthorizedAccessException();
        if (query is not { Command: "playlists", Playlist: { } command }) throw new InvalidDataException("invalid_arguments");
        command.Validate();
        if (command.Action == "import-m3u8") return new("ok", Playlist: Import(db, command, op, token));
        if (command.Action == "export-m3u8") return new("ok", Playlist: Export(db, command, op, token));
        if (command.Action == "reorder")
        {
            int updated = Reorder(db, null, command.PlaylistIds!, token);
            return new("ok", Playlist: new("reorder",
                Playlists: AutomationCollectionQueries.ReadSummaries(db, null, true, token), UpdatedCount: updated));
        }

        int id;
        if (command.Action == "create")
        {
            id = InsertPlaylist(db, command.Name!.Trim(), imported: false);
        }
        else
        {
            if (command.PlaylistId is not int playlistId) throw new InvalidDataException("invalid_arguments");
            id = playlistId;
            if (BatchSql.Scalar(db, "SELECT 1 FROM PlayList WHERE Id=?", id) == null)
                throw new InvalidDataException("playlist_not_found");
        }

        PlaylistResult result = new(command.Action);
        switch (command.Action)
        {
            case "create" when command.MusicIds == null:
                break;
            case "create":
            case "add-tracks":
                result = AddTracks(db, id, command, token);
                break;
            case "rename":
                Rename(db, id, command.Name!.Trim());
                break;
            case "delete":
                var summary = op.Preview ? AutomationCollectionQueries.ReadSummary(db, id, true, token) : null;
                Delete(db, id);
                return new("ok", Playlist: new("delete", Playlist: summary, RemovedCount: 1));
            case "remove-tracks":
                result = result with { RemovedCount = RemoveTracks(db, id, command, token) };
                break;
            case "reorder-tracks":
                result = result with { UpdatedCount = Reorder(db, id, command.EntryIds!, token) };
                if (result.UpdatedCount > 0) AdvanceRevision(db);
                break;
            default:
                throw new InvalidDataException("invalid_arguments");
        }
        var current = AutomationCollectionQueries.ReadSummary(db, id, true, token)
            ?? throw new InvalidDataException("state_conflict");
        return new("ok", Playlist: result with { Playlist = current });
    }

    internal static void AdvanceRevision(sqlite3 db) => BatchSql.RequireOne(db,
        "UPDATE RemoteSyncConfiguration SET LibraryRevision=LibraryRevision+1 WHERE Id=1");

    internal static int InsertPlaylist(sqlite3 db, string name, bool imported, bool localOnly = false)
    {
        BatchSql.RequireOne(db, """
            INSERT INTO PlayList(Name,CreationOrigin,SongCount,SortOrder)
            SELECT ?,?,0,COALESCE(MAX(SortOrder),0)+1 FROM PlayList
            """, name, imported ? 4 : 0);
        int id = checked((int)raw.sqlite3_last_insert_rowid(db));
        AdvanceRevision(db);
        if (localOnly) return id;
        // 不为未登记账号生成可被下一次登录认领的创建意图。
        BatchSql.Execute(db, """
            INSERT OR IGNORE INTO RemoteSyncPlaylistCreateIntent(SourceId,LocalId,AccountKey)
            SELECT c.SourceId,?,c.AccountKey FROM RemoteSyncSource c JOIN WebDavSource s ON s.Id=c.SourceId
            WHERE s.Enabled=1 AND c.PlaylistsEnabled=1 AND c.AccountKey<>''
            """, id);
        return id;
    }

    private static void Rename(sqlite3 db, int id, string name)
    {
        if (BatchSql.Execute(db, "UPDATE PlayList SET Name=?1 WHERE Id=?2 AND Name IS NOT ?1", name, id) == 0) return;
        BatchSql.Execute(db, "DELETE FROM RemoteSyncPlaylistNameOrigin WHERE PlaylistId=?", id);
        BatchSql.Execute(db, """
            UPDATE RemoteSyncPlaylistBinding SET DesiredName=? WHERE LocalId=? AND Detached=0
            AND BaseName IS NULL AND DesiredName IS NOT NULL
            """, name, id);
        AdvanceRevision(db);
    }

    private static void Delete(sqlite3 db, int id)
    {
        BatchSql.Execute(db, """
            UPDATE RemoteSyncPlaylistBinding SET Detached=1,DeleteRequested=0,DeleteSnapshot='' WHERE LocalId=?
            """, id);
        BatchSql.Execute(db, "DELETE FROM RemoteSyncPlaylistCreateIntent WHERE LocalId=?", id);
        BatchSql.Execute(db, "DELETE FROM RemoteSyncPlaylistNameOrigin WHERE PlaylistId=?", id);
        BatchSql.Execute(db, "DELETE FROM RemoteSyncOperation WHERE Kind NOT IN ('Favorite','TrackChoice') AND LocalId=?", id);
        AdvanceRevision(db);
        BatchSql.Execute(db, "DELETE FROM PlayListMusic WHERE PlayListId=?", id);
        BatchSql.RequireOne(db, "DELETE FROM PlayList WHERE Id=?", id);
    }

    // 只编码协议校验后的正整数，作为一个参数交给 json_each，避免逐个 ID 取行。
    private static string Ids(IEnumerable<int> ids) => "[" + string.Join(',', ids) + "]";

    private static PlaylistResult AddTracks(sqlite3 db, int playlistId, PlaylistCommand command, CancellationToken token)
    {
        Dictionary<int, (int SongId, bool Cue)> candidates = [];
        using (var row = new BatchSql(db, """
            SELECT Id,SongId,CueTrackNo FROM Music WHERE Id IN (SELECT value FROM json_each(?))
              AND COALESCE(IsDetached,0)=0 AND COALESCE(IsCueContainer,0)=0
            """, Ids(command.MusicIds!)))
        {
            while (row.Next(token)) candidates.Add(row.Int(0), (row.Int(1), row.Int(2) > 0));
        }

        HashSet<int> songs = [], pinned = [], unlinked = [];
        using (var row = new BatchSql(db, """
            SELECT SongId,MusicId,RequestedMusicId FROM PlayListMusic WHERE PlayListId=?
            """, playlistId))
        {
            while (row.Next(token))
            {
                if (row.Int(0) > 0) songs.Add(row.Int(0));
                else if (row.Int(1) > 0) unlinked.Add(row.Int(1));
                if (row.NullableInt(2) is int pin) pinned.Add(pin);
            }
        }

        List<int> added = [], skipped = [], invalid = [];
        foreach (int musicId in command.MusicIds!)
        {
            token.ThrowIfCancellationRequested();
            if (!candidates.TryGetValue(musicId, out var track))
            {
                invalid.Add(musicId);
                continue;
            }
            bool pin = command.PinCueTracks == true && track.Cue;
            if (pin ? !pinned.Add(musicId) : track.SongId > 0 ? songs.Contains(track.SongId) : unlinked.Contains(musicId))
            {
                skipped.Add(musicId);
                continue;
            }
            if (track.SongId > 0) songs.Add(track.SongId);
            else unlinked.Add(musicId);
            BatchSql.RequireOne(db, """
                INSERT INTO PlayListMusic(PlayListId,MusicId,SongId,RequestedMusicId,[Order]) VALUES(?,?,?,?,0)
                """, playlistId, musicId, track.SongId, pin ? musicId : null);
            added.Add(checked((int)raw.sqlite3_last_insert_rowid(db)));
        }
        if (added.Count > 0)
        {
            Reorder(db, playlistId, added, token, command.Position ?? int.MaxValue);
            AdvanceRevision(db);
        }
        return new(command.Action, AddedEntryIds: added, SkippedMusicIds: skipped, InvalidMusicIds: invalid);
    }

    private static int RemoveTracks(sqlite3 db, int id, PlaylistCommand command, CancellationToken token)
    {
        var matches = new List<int>();
        using (var row = new BatchSql(db, """
            WITH entries AS (SELECT value FROM json_each(?1)), tracks AS (SELECT value FROM json_each(?2)),
                 songs AS (SELECT SongId FROM Music WHERE Id IN tracks AND SongId>0
                           AND COALESCE(IsDetached,0)=0 AND COALESCE(IsCueContainer,0)=0)
            SELECT Id FROM PlayListMusic WHERE PlayListId=?3 AND
                (Id IN entries OR MusicId IN tracks OR RequestedMusicId IN tracks OR
                    (RequestedMusicId IS NULL AND SongId IN songs))
            """, Ids(command.EntryIds ?? []), Ids(command.MusicIds ?? []), id))
        {
            while (row.Next(token)) matches.Add(row.Int(0));
        }
        if (matches.Count == 0) return 0;
        string entries = Ids(matches);
        RecordRemovals(db, id, entries);
        int removed = BatchSql.Execute(db, """
            DELETE FROM PlayListMusic WHERE PlayListId=? AND Id IN (SELECT value FROM json_each(?))
            """, id, entries);
        if (removed != matches.Count) throw new InvalidDataException("state_conflict");
        AdvanceRevision(db);
        return removed;
    }

    private static void RecordRemovals(sqlite3 db, int id, string? entries)
    {
        BatchSql.Execute(db, """
            UPDATE RemoteSyncPlaylistEntry SET DeletedLocally=1
            WHERE LocalId=?1 AND EntryId IN (
                SELECT Id FROM PlayListMusic WHERE PlayListId=?1 AND (?2 IS NULL OR Id IN (SELECT value FROM json_each(?2))))
            AND AccountKey IN (
                SELECT CAST(COALESCE(z.SourceId,c.SourceId) AS TEXT)||'/'||c.AccountKey
                FROM RemoteSyncSource c JOIN WebDavSource s ON s.Id=c.SourceId
                LEFT JOIN RemoteSyncScope z ON z.AccountKey=c.AccountKey WHERE c.PlaylistsEnabled=1 AND s.Enabled=1 AND c.AccountKey<>'')
            """, id, entries);
    }

    private static int Reorder(sqlite3 db, int? playlistId, IReadOnlyList<int> requested, CancellationToken token, int position = 0)
    {
        bool tracks = playlistId.HasValue;
        var remaining = requested.ToHashSet();
        if (remaining.Count != requested.Count) throw new InvalidDataException("invalid_arguments");
        var ordered = new List<int>();
        using (var row = new BatchSql(db, tracks
            ? "SELECT Id FROM PlayListMusic WHERE PlayListId=? ORDER BY [Order] DESC,Id"
            : "SELECT Id FROM PlayList ORDER BY SortOrder,Id", tracks ? [playlistId] : []))
        {
            while (row.Next(token))
            {
                int id = row.Int(0);
                if (!remaining.Remove(id)) ordered.Add(id);
            }
        }
        if (remaining.Count != 0) throw new InvalidDataException(tracks ? "not_found" : "playlist_not_found");
        ordered.InsertRange(Math.Min(position, ordered.Count), requested);
        token.ThrowIfCancellationRequested();
        // json_each.key 是从零开始的原数组下标。只更新顺序有变化的行，触发器不会收到无效修改。
        // NOT INDEXED 避免按 PlayListId 索引逐条扫描整个 json_each；按数组逐项查整数主键。
        return tracks
            ? BatchSql.Execute(db, """
                UPDATE PlayListMusic NOT INDEXED SET [Order]=?1-j.key FROM json_each(?2) j
                WHERE PlayListMusic.Id=j.value AND PlayListId=?3 AND [Order] IS NOT ?1-j.key
                """, ordered.Count, Ids(ordered), playlistId)
            : BatchSql.Execute(db, """
                UPDATE PlayList SET SortOrder=j.key+1 FROM json_each(?) j
                WHERE PlayList.Id=j.value AND SortOrder IS NOT j.key+1
                """, Ids(ordered));
    }
}
