using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using SQLitePCL;
using static WinUIMusicPlayer.Services.Automation.BatchSql;

namespace WinUIMusicPlayer.Services.Automation;

internal static partial class SmartActions
{
    private sealed record Entry(int Id, int Music, int Position);
    private sealed record State(int Id, SmartRule Rule, int Version, string Schedule, long LastRun,
        string MaterializedHash, string ActualHash, string? CurrentBlock, string? StoredPause, Dictionary<int, Entry> Entries,
        bool Dirty, long GrantRevision)
    {
        // An explicit refresh rechecks the live guard. Until it commits, the scheduler stays paused.
        internal string? PauseReason => CurrentBlock ?? StoredPause;
    }

    // 与导出修订不同，媒体元数据更新需要重新筛选，不能被判为人工改动。
    private static string ContentHash(sqlite3 db, int id) => Wire.Digest(Scalar(db, """
        SELECT json_array(p.Name,p.CreationOrigin,(
            SELECT json_group_array(json_array(Id,MusicId,SongId,RequestedMusicId,[Order],RemoteTrackGuid,
                   RemoteSourceId,M3u8Path) ORDER BY [Order] DESC,Id)
            FROM (SELECT * FROM PlayListMusic WHERE PlayListId=p.Id ORDER BY [Order] DESC,Id LIMIT 501)
        )) FROM PlayList p WHERE p.Id=?
        """, id) ?? throw new InvalidDataException("playlist_not_found"));

    private static State? Load(sqlite3 db, int id, Registration grant, CancellationToken token)
    {
        using var row = new BatchSql(db, """
            SELECT r.RuleJson,r.RuleVersion,r.Schedule,r.LastRun,r.MaterializedHash,r.GrantRevision,r.Dirty,
                COALESCE(p.CreationOrigin,0)<>0 OR EXISTS(
                    SELECT 1 FROM RemoteSyncPlaylistBinding WHERE LocalId=p.Id AND Detached=0),
                EXISTS(SELECT 1 FROM json_each(r.SourceIds) WHERE value>0 AND
                    value NOT IN (SELECT Id FROM WebDavSource WHERE Enabled=1)) OR EXISTS(
                    SELECT 1 FROM PlayListMusic e JOIN Music m ON m.Id=e.MusicId
                    WHERE e.PlayListId=p.Id AND COALESCE(m.SourceId,0)=0 AND m.IsMissing=1),r.PauseReason
            FROM SmartPlaylistRule r JOIN PlayList p ON p.Id=r.PlaylistId WHERE p.Id=?
            """, id);
        if (!row.Next(token)) return null;
        var rule = JsonSerializer.Deserialize(row.Text(0)!, AutomationJson.Default.SmartRule)?.Normalize()
            ?? throw new InvalidDataException("state_conflict");
        string actual = ContentHash(db, id);
        string? reason = row.Int(7) != 0 ? "remote_bound" : actual != row.Text(4) ? "manual_edit" :
            row.Int(8) != 0 || SourceUnavailable(db, rule) ? "source_unavailable" :
            row.Text(2) != "manual" && (AutomationCommands.EffectiveTier(grant) < 2 || grant.GrantRevision != row.Number(5))
                ? "authorization_changed" : null;

        Dictionary<int, Entry> entries = [];
        if (reason != "manual_edit")
        {
            using var entry = new BatchSql(db, """
                SELECT Id,SongId,MusicId FROM PlayListMusic WHERE PlayListId=? ORDER BY [Order] DESC,Id LIMIT 501
                """, id);
            while (entry.Next(token))
                if (!entries.TryAdd(entry.Int(1), new(entry.Int(0), entry.Int(2), entries.Count)))
                    reason = "manual_edit";
        }
        return new(id, rule, row.Int(1), row.Text(2)!, row.Number(3), row.Text(4)!, actual, reason, row.Text(9),
            entries, row.Int(6) != 0, row.Number(5));
    }

    private static bool SourceUnavailable(sqlite3 db, SmartRule rule)
    {
        foreach (var filter in rule.All ?? rule.Any!)
        {
            if (filter.Field == "sourceId" && filter.Value.GetInt32() is > 0 and var id &&
                Scalar(db, "SELECT 1 FROM WebDavSource WHERE Enabled=1 AND Id=?", id) == null) return true;
        }
        return false;
    }

    private static SmartResult Inspect(State state) => new(state.Rule, state.Schedule, true, state.Id, state.Version,
        state.MaterializedHash, state.LastRun, state.PauseReason,
        state.PauseReason != null ? "paused" : state.Dirty ? "pending" : state.Schedule);

    private static SmartResult Diff(State? previous, SmartRule rule, string schedule, bool dynamic,
        Selection selection, long asOf)
    {
        int kept = 0, moved = 0, replaced = 0;
        var tracks = selection.Tracks;
        for (int index = 0; index < tracks.Count; index++)
        {
            var track = tracks[index];
            if (previous == null || !previous.Entries.TryGetValue(track.SongId, out var old)) continue;
            kept++;
            if (old.Position != index) moved++;
            if (old.Music != track.MusicId) replaced++;
        }
        int removed = (previous?.Entries.Count ?? 0) - kept;
        int added = tracks.Count - kept;
        return new(rule, schedule, dynamic, previous?.Id, previous?.Version, previous?.MaterializedHash,
            previous?.LastRun, AsOf: asOf, MatchedCount: selection.Matched, SelectedCount: tracks.Count,
            TruncatedCount: selection.Matched - tracks.Count, Sample: tracks.Take(20).ToArray(), AddedCount: added,
            RemovedCount: removed, RetainedCount: kept, MovedCount: moved, ReplacedCount: replaced,
            Changed: previous == null || removed + added + moved + replaced != 0);
    }

    private static SmartResult Materialize(sqlite3 db, Registration grant, SmartResult result, Selection selection,
        string? name, CancellationToken token)
    {
        LibraryCompact.RequireWriteGrant(grant);
        int id = result.PlaylistId ?? AutomationPlaylistEdits.InsertPlaylist(db, name!, false, localOnly: result.Dynamic);
        if (result.Changed == true)
        {
            // 只更新保留歌曲中版本或位置变化的条目。固定实际命中版本，避免回退到不符合规则的首选版本。
            string desired = JsonSerializer.Serialize(selection.Tracks.ToArray(), AutomationJson.Default.SmartTrackArray);
            if (result.RemovedCount > 0)
                Execute(db, """
                    DELETE FROM PlayListMusic WHERE PlayListId=? AND SongId NOT IN
                    (SELECT json_extract(value,'$.songId') FROM json_each(?))
                    """, id, desired);
            if (result.MovedCount > 0 || result.ReplacedCount > 0 || result.RemovedCount > 0 || result.AddedCount > 0 && result.RetainedCount > 0)
                Execute(db, """
                    WITH desired AS MATERIALIZED (
                        SELECT json_extract(value,'$.musicId') AS music,json_extract(value,'$.songId') AS song,?1-key AS position
                        FROM json_each(?2))
                    UPDATE PlayListMusic SET MusicId=d.music, RequestedMusicId=d.music,[Order]=d.position
                    FROM desired d WHERE PlayListId=?3 AND SongId=d.song AND (MusicId<>d.music OR [Order]<>d.position)
                    """, selection.Tracks.Count, desired, id);
            if (result.AddedCount > 0)
                Execute(db, """
                    INSERT INTO PlayListMusic(PlayListId,MusicId,SongId,RequestedMusicId,[Order])
                    SELECT ?1,json_extract(value,'$.musicId'),json_extract(value,'$.songId'),
                           json_extract(value,'$.musicId'),?2-key FROM json_each(?3)
                    WHERE json_extract(value,'$.songId') NOT IN (SELECT SongId FROM PlayListMusic WHERE PlayListId=?1)
                    ORDER BY key
                    """, id, selection.Tracks.Count, desired);
            if (result.PlaylistId != null) AutomationPlaylistEdits.AdvanceRevision(db);
        }
        token.ThrowIfCancellationRequested();
        if (!result.Dynamic) return result with { PlaylistId = id };
        string hash = ContentHash(db, id);
        string sources = JsonSerializer.Serialize(selection.Tracks.Select(t => t.SourceId).Distinct().ToArray(), AutomationJson.Default.Int32Array);
        string json = JsonSerializer.Serialize(result.Rule, AutomationJson.Default.SmartRule);
        RequireOne(db, """
            INSERT INTO SmartPlaylistRule(PlaylistId,RuleVersion,RuleJson,Schedule,LastRun,MaterializedHash,GrantRevision,SourceIds)
            VALUES(?,1,?,?,?,?,?,?)
            ON CONFLICT(PlaylistId) DO UPDATE SET
                RuleVersion=RuleVersion+(RuleJson<>excluded.RuleJson OR Schedule<>excluded.Schedule),
                RuleJson=excluded.RuleJson,Schedule=excluded.Schedule,LastRun=excluded.LastRun,
                MaterializedHash=excluded.MaterializedHash,GrantRevision=excluded.GrantRevision,
                SourceIds=excluded.SourceIds,Dirty=0,PauseReason=NULL
            """, id, json, result.Schedule, result.AsOf, hash, grant.GrantRevision, sources);
        using var version = new BatchSql(db, "SELECT RuleVersion FROM SmartPlaylistRule WHERE PlaylistId=?", id);
        if (!version.Next(token)) throw new InvalidDataException("state_conflict");
        return result with { PlaylistId = id, MaterializedHash = hash, RuleVersion = version.Int(0),
            LastRun = result.AsOf, NextTrigger = result.Schedule };
    }
}
