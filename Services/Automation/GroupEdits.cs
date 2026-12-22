using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using SQLitePCL;
using static WinUIMusicPlayer.Services.Automation.BatchSql;

namespace WinUIMusicPlayer.Services.Automation;

internal static partial class GroupEdits
{
    internal sealed record Operation(GroupSnapshot Before, int Destination, long? Id, bool CreatedSong, bool CreatedOverride);

    internal static Operation Check(sqlite3 db, string? parent, int ordinal, int id, GroupPlan plan)
    {
        var impact = plan.Impact;
        if (parent == null)
        {
            var before = Snapshot(db, impact.SourceSongId, impact.TargetSongId, out string digest);
            if (digest != plan.Digest) throw new InvalidDataException("group_changed");
            return new(before, impact.TargetSongId, null, impact.TargetSongId == 0, impact.PreserveLyrics);
        }
        using var saved = new BatchSql(db, """
            SELECT BeforeState,Destination,OperationId,CreatedSong,CreatedOverride,AfterDigest
            FROM AutomationGroupOperation WHERE BatchId=? AND Ordinal=? AND MusicId=? AND Reversed=0
            """, parent, ordinal, id);
        if (!saved.Next()) throw new InvalidDataException("group_changed");
        int target = (int)saved.Number(1);
        string stored = saved.Text(5)!;
        if (!stored.StartsWith("v28:", StringComparison.Ordinal)) throw new InvalidDataException("schema_upgraded");
        Snapshot(db, impact.SourceSongId, target, out var after);
        if (after != stored[4..]) throw new InvalidDataException("group_changed");
        var snapshot = JsonSerializer.Deserialize(saved.Text(0)!, AutomationJson.Default.GroupSnapshot)
            ?? throw new InvalidDataException("group_changed");
        return new(snapshot, target, saved.Number(2), saved.Number(3) != 0, saved.Number(4) != 0);
    }

    internal static long Apply(sqlite3 db, string batch, int ordinal, int id, Operation op, GroupImpact impact)
    {
        RequireOne(db, "INSERT INTO AutomationGroupMutation VALUES(?)", id);
        if (op.Id is long operation)
        {
            Restore(db, op, id);
            RequireOne(db, "DELETE FROM AutomationGroupMutation WHERE MusicId=?", id);
            RequireOne(db, "UPDATE AutomationGroupOperation SET Reversed=1 WHERE OperationId=? AND Reversed=0", operation);
            return operation;
        }

        int target = op.Destination, source = impact.SourceSongId;
        var original = op.Before.Songs.Single(s => s.Id == source);
        if (target != source)
        {
            if (op.CreatedSong)
            {
                RequireOne(db, """
                    INSERT INTO Song(Title,Artist,Album,PreferredMusicId,IsFavorite,FavoriteOrder,Revision,LyricsSourceMusicId)
                    SELECT Title,Author,Album,?,?,?,1,? FROM Music WHERE Id=?
                    """, original.Preferred == id ? id : null, original.Favorite, original.Order, id, id);
                target = checked((int)raw.sqlite3_last_insert_rowid(db));
                CopyLyrics(db, original, target, true);
                RebindGroupTranslations(db, id, "song", source, "song", target, 2);
            }
            else
            {
                if (op.CreatedOverride)
                {
                    CopyLyrics(db, original, id, false);
                    RebindGroupTranslations(db, id, "song", source, "version", id, 2);
                }
                RequireOne(db, """
                    UPDATE Song SET IsFavorite=max(IsFavorite,?),FavoriteOrder=max(FavoriteOrder,?),
                        PreferredMusicId=COALESCE(PreferredMusicId,?) WHERE Id=?
                    """, original.Favorite, original.Order, original.Preferred == id ? id : null, target);
            }
            RequireOne(db, "UPDATE Music SET SongId=? WHERE Id=? AND SongId=?", target, id, source);
            Execute(db, """
                UPDATE Music SET IsFavorite=(SELECT IsFavorite FROM Song WHERE Id=?),
                    [Order]=(SELECT FavoriteOrder FROM Song WHERE Id=?) WHERE SongId=?
                """, target, target, target);
            bool merge = impact.Action == "merge";
            Execute(db, "UPDATE PlayListMusic SET SongId=? WHERE SongId=? AND (?=1 OR RequestedMusicId=?)",
                target, source, merge ? 1 : 0, id);
            if (merge)
            {
                RequireOne(db, "UPDATE Song SET MergedIntoSongId=?,Revision=Revision+1 WHERE Id=?", target, source);
                Execute(db, "DELETE FROM SongAutoLink WHERE SongId=?", source);
            }
            else
            {
                RequireOne(db, "UPDATE Song SET PreferredMusicId=NULLIF(PreferredMusicId,?) WHERE Id=?", id, source);
                Reindex(db, source, original.Excluded);
            }
        }
        Reindex(db, target, impact.ExcludeAutomatic);
        RequireOne(db, "DELETE FROM AutomationGroupMutation WHERE MusicId=?", id);
        Execute(db, "DELETE FROM SongAutoLinkDirty WHERE SongId IN (?,?)", source, target);
        Snapshot(db, source, target, out var after);
        RequireOne(db, """
            INSERT INTO AutomationGroupOperation(BatchId,Ordinal,MusicId,BeforeState,AfterDigest,Destination,CreatedSong,CreatedOverride)
            VALUES(?,?,?,?,?,?,?,?)
            """, batch, ordinal, id, JsonSerializer.Serialize(op.Before, AutomationJson.Default.GroupSnapshot), "v28:" + after,
            target, op.CreatedSong ? 1 : 0, op.CreatedOverride ? 1 : 0);
        return raw.sqlite3_last_insert_rowid(db);
    }

    private static void CopyLyrics(sqlite3 db, SongState original, int target, bool split)
    {
        const string columns = "Lyrics,LyricsFormat,TranslatedLyrics,PronunciationLyrics,SourceKind,SourceKey,Diagnostic";
        string destination = split ? "SongLyrics(SongId" : "VersionLyricsOverride(MusicId";
        string insert = $"INSERT INTO {destination},{columns},Revision) ";
        // 与 SongVersionStore.InitializeAsync 对版本歌词的规范化保持一致，跨启动不能改变撤销摘要。
        const string source = "Lyrics,LyricsFormat,TranslatedLyrics,PronunciationLyrics,COALESCE(SourceKind,'VersionOverride'),COALESCE(SourceKey,''),COALESCE(Diagnostic,'')";
        if (Execute(db, insert + $"SELECT ?,{source},Revision+1 FROM SongLyrics WHERE SongId=?", target, original.Id) != 0) return;
        if (Execute(db, insert + $"SELECT ?,{source},Revision+1 FROM MusicLyricsV2 WHERE MusicId=? AND SchemaVersion=2",
            target, original.LyricsSource) != 0) return;
        RequireOne(db, insert + "VALUES(?,'',0,NULL,NULL,'VersionOverride','','',1)", target);
    }

    private static void Reindex(sqlite3 db, int song, bool excluded)
    {
        var members = ReadTags(db, song);
        if (members.Count == 0) throw new InvalidDataException("group_changed");
        var representative = members.MaxBy(m => m.Credits.Count)!;
        var key = Compatible(members) ? representative.Bucket : null;
        if (key == null && members.Count > 1)
            RequireOne(db, "UPDATE Song SET Revision=Revision+1 WHERE Id=?", song);
        else
            RequireOne(db, "UPDATE Song SET Title=?,Artist=?,Album=?,Revision=Revision+1 WHERE Id=?",
                representative.Title, representative.Artist, representative.Album, song);
        Execute(db, "INSERT OR REPLACE INTO SongAutoLink(SongId,MatchKey,IsExcluded) VALUES(?,?,?)", song, key, excluded ? 1 : 0);
        using var ids = new BatchSql(db, "SELECT Id FROM Music WHERE SongId=? ORDER BY Id", song);
        int index = 0;
        while (ids.Next())
        {
            var member = members[index++];
            SetKey(db, (int)ids.Number(0), member.Credits.Count == 0 ? null : member.Bucket);
        }
    }

    private static void SetKey(sqlite3 db, int id, string? key)
    {
        if (key == null) Execute(db, "DELETE FROM VersionMatch WHERE MusicId=?", id);
        else Execute(db, "INSERT OR REPLACE INTO VersionMatch(MusicId,MatchKey) VALUES(?,?)", id, key);
    }

    private static void Restore(sqlite3 db, Operation operation, int id)
    {
        var before = operation.Before;
        foreach (var song in before.Songs)
        {
            RequireOne(db, """
                UPDATE Song SET Title=?,Artist=?,Album=?,PreferredMusicId=?,IsFavorite=?,FavoriteOrder=?,
                    LyricsSourceMusicId=?,MergedIntoSongId=NULL,Revision=Revision+1 WHERE Id=?
                """, song.Title, song.Artist, song.Album, song.Preferred, song.Favorite, song.Order, song.LyricsSource, song.Id);
            Execute(db, "INSERT OR REPLACE INTO SongAutoLink(SongId,MatchKey,IsExcluded) VALUES(?,?,?)",
                song.Id, song.MatchKey, song.Excluded ? 1 : 0);
        }
        foreach (var member in before.Members)
        {
            RequireOne(db, "UPDATE Music SET SongId=?,IsFavorite=?,[Order]=? WHERE Id=?", member.SongId, member.Favorite, member.Order, member.Id);
            SetKey(db, member.Id, member.MatchKey);
        }
        foreach (var entry in before.Entries)
            Execute(db, "UPDATE PlayListMusic SET SongId=? WHERE Id=? AND SongId<>?", entry.SongId, entry.Id, entry.SongId);
        if (operation.CreatedOverride)
        {
            RebindGroupTranslations(db, id, "version", id, "song", before.Songs[0].Id, 1);
            RequireOne(db, "DELETE FROM VersionLyricsOverride WHERE MusicId=?", id);
        }
        if (operation.CreatedSong)
        {
            int created = operation.Destination;
            RebindGroupTranslations(db, id, "song", created, "song", before.Songs[0].Id, 1);
            RequireOne(db, "DELETE FROM SongLyrics WHERE SongId=?", created);
            RequireOne(db, "DELETE FROM SongAutoLink WHERE SongId=?", created);
            RequireOne(db, "DELETE FROM Song WHERE Id=? AND NOT EXISTS(SELECT 1 FROM Music WHERE SongId=?)", created, created);
            Execute(db, "DELETE FROM SongAutoLinkDirty WHERE SongId=?", created);
        }
        foreach (var song in before.Songs)
            Execute(db, "DELETE FROM SongAutoLinkDirty WHERE SongId=?", song.Id);
    }

    private static void RebindGroupTranslations(sqlite3 db, int musicId,
        string fromOwnerKind, int fromOwnerId, string toOwnerKind, int toOwnerId, long newRevision)
    {
        var pending = new List<(string Lang, string OldKey, string NewKey, string OrigSource, string OrigHash,
            string SrcHash, string LocHash, string? Lrc, string Storage, string? TPathHash, string? TFileHash,
            string Prov, long Ov, long Sup, long Rev)>();
        using (var row = new BatchSql(db, """
            SELECT LanguageKey,OriginalBindingKey,OriginalSource,OriginalHash,SourceHash,LocatorHash,
                TranslationLrc,StorageKind,TranslationPathHash,TranslationFileHash,Provenance,Override,Suppressed,Revision
            FROM LyricsTranslation
            WHERE MusicId=? AND OriginalSource='database' AND OriginalOwnerKind=? AND OriginalOwnerId=?
            """, musicId, fromOwnerKind, fromOwnerId))
        {
            while (row.Next())
            {
                string lang = row.Text(0)!;
                string oldKey = row.Text(1)!;
                string origSource = row.Text(2)!;
                string origHash = row.Text(3)!;
                string srcHash = row.Text(4)!;
                string locHash = row.Text(5)!;
                string newKey = Lyrics.LyricsDocumentPolicy.ComputeOriginalBindingKey(
                    origSource, toOwnerKind, toOwnerId, srcHash, locHash, origHash);
                if (newKey == oldKey) continue;
                pending.Add((lang, oldKey, newKey, origSource, origHash, srcHash, locHash, row.Text(6),
                    row.Text(7)!, row.Text(8), row.Text(9), row.Text(10)!, row.Number(11), row.Number(12), row.Number(13)));
            }
        }
        foreach (var p in pending)
        {
            Execute(db, "DELETE FROM LyricsTranslation WHERE MusicId=? AND LanguageKey=? AND OriginalBindingKey=?",
                musicId, p.Lang, p.OldKey);
            Execute(db, """
                INSERT INTO LyricsTranslation(
                    MusicId,LanguageKey,OriginalBindingKey,OriginalSource,OriginalOwnerKind,OriginalOwnerId,
                    OriginalRevision,OriginalHash,SourceHash,LocatorHash,TranslationLrc,StorageKind,
                    TranslationPathHash,TranslationFileHash,Provenance,Override,Suppressed,Revision)
                VALUES(?,?,?,?,?,?,?,?,?,?,?,?,?,?,?,?,?,?)
                ON CONFLICT(MusicId,LanguageKey,OriginalBindingKey) DO UPDATE SET
                    OriginalRevision=excluded.OriginalRevision,TranslationLrc=excluded.TranslationLrc,
                    StorageKind=excluded.StorageKind,TranslationPathHash=excluded.TranslationPathHash,
                    TranslationFileHash=excluded.TranslationFileHash,Provenance=excluded.Provenance,
                    Override=excluded.Override,Suppressed=excluded.Suppressed,Revision=LyricsTranslation.Revision+1
                """, musicId, p.Lang, p.NewKey, p.OrigSource, toOwnerKind, toOwnerId,
                newRevision, p.OrigHash, p.SrcHash, p.LocHash, p.Lrc, p.Storage,
                p.TPathHash, p.TFileHash, p.Prov, p.Ov, p.Sup, p.Rev + 1);
        }
    }
}
