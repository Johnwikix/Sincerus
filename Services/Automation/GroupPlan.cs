using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using SQLitePCL;
using static WinUIMusicPlayer.Services.Automation.BatchSql;

namespace WinUIMusicPlayer.Services.Automation;

internal sealed record GroupImpact(string Action, int SourceSongId, int TargetSongId, string MusicIds,
    int PlaylistEntries, int MovingEntries, bool PreserveLyrics, bool ExcludeAutomatic, bool CombinesFavorites);
internal sealed record GroupPlan(GroupImpact Impact, string Digest);
internal sealed record SongState(int Id, string Title, string Artist, string Album, int? Preferred, int Favorite,
    int Order, int LyricsSource, bool Excluded, string? MatchKey);
internal sealed record MemberState(int Id, int SongId, int Favorite, int Order, string? MatchKey);
internal sealed record PlaylistState(int Id, int SongId);
internal sealed record GroupSnapshot(List<SongState> Songs, List<MemberState> Members, List<PlaylistState> Entries);

internal static partial class GroupEdits
{
    private sealed record Tags(string Title, string Artist, string Album)
    {
        internal HashSet<string> Credits { get; } = SongVersionPolicy.ArtistCredits(Artist);
        internal string? Bucket { get; } = SongVersionPolicy.GetBucketKey(Title, Album);
    }

    private static bool Compatible(List<Tags> members)
    {
        var representative = members.MaxBy(t => t.Credits.Count)!;
        return representative.Bucket != null && members.All(t => t.Bucket == representative.Bucket &&
            t.Credits.Count > 0 && t.Credits.IsSubsetOf(representative.Credits));
    }

    private static List<Tags> ReadTags(sqlite3 db, int song, int except = 0)
    {
        using var row = new BatchSql(db, "SELECT Title,Author,Album FROM Music WHERE SongId=? AND Id<>? ORDER BY Id LIMIT 257", song, except);
        List<Tags> result = [];
        while (row.Next()) result.Add(new(row.Text(0) ?? "", row.Text(1) ?? "", row.Text(2) ?? ""));
        if (result.Count > 256) throw new InvalidDataException("group_too_large");
        return result;
    }

    internal static GroupPlan Plan(sqlite3 db, TrackSnapshot track, Proposal proposal)
    {
        var music = track.Track;
        int id = music.MusicId, source = music.SongId;
        var tags = new Tags(proposal.Fields!.GetValueOrDefault("title", music.Title),
            proposal.Fields!.GetValueOrDefault("artist", music.Artist), proposal.Fields!.GetValueOrDefault("album", music.Album));
        var peers = ReadTags(db, source, id);
        if (Scalar(db, "SELECT 1 FROM SongAutoLinkDirty WHERE SongId=?", source) != null)
            throw new InvalidDataException("group_pending");
        bool excluded = Scalar(db, "SELECT IsExcluded FROM SongAutoLink WHERE SongId=?", source) == "1";
        bool stays = peers.Count > 0 && Compatible([.. peers, tags]);
        int target = source;
        if (proposal.TargetSongId == source && peers.Count != 0 && !stays)
            throw new InvalidDataException("incompatible_group");
        if (proposal.TargetSongId == 0) target = peers.Count == 0 ? source : 0;
        else if (proposal.TargetSongId is { } requested && requested != source)
        {
            if (Scalar(db, "SELECT 1 FROM SongAutoLink WHERE SongId=? AND IsExcluded=0 AND MatchKey=?", requested, tags.Bucket) == null ||
                !Compatible([.. ReadTags(db, requested), tags])) throw new InvalidDataException("incompatible_group");
            target = requested;
        }
        else if (!stays && proposal.TargetSongId == null)
        {
            target = peers.Count == 0 ? source : 0;
            if (!excluded && tags.Bucket != null && tags.Credits.Count > 0)
            {
                using var candidates = new BatchSql(db, """
                    SELECT a.SongId FROM SongAutoLink a JOIN Song s ON s.Id=a.SongId
                    WHERE a.MatchKey=? AND a.SongId<>? AND a.IsExcluded=0 AND s.MergedIntoSongId IS NULL
                    ORDER BY a.SongId LIMIT 65
                    """, tags.Bucket, source);
                int count = 0;
                while (candidates.Next())
                {
                    if (++count > 64) throw new InvalidDataException("ambiguous_group");
                    int candidate = (int)candidates.Number(0);
                    var others = ReadTags(db, candidate);
                    if (others.Count == 0 || !Compatible([.. others, tags])) continue;
                    if (target != source && target != 0) throw new InvalidDataException("ambiguous_group");
                    target = candidate;
                }
            }
        }

        var snapshot = Snapshot(db, source, target, out var digest);
        if (snapshot.Songs.Count != (target == 0 || target == source ? 1 : 2) ||
            target != 0 && !snapshot.Members.Any(m => m.SongId == target))
            throw new InvalidDataException("group_changed");
        bool move = target != source, empty = move && peers.Count == 0;
        if (move && Scalar(db, "SELECT 1 FROM LyricsMutationState WHERE MusicId=? AND Kind IN ('db_trans','file_trans') AND CurrentChangeId IS NOT NULL", id) != null)
            throw new InvalidDataException("translation_in_use");
        if (move && Scalar(db, "SELECT 1 FROM LyricsMutationState WHERE MusicId=? AND Kind IN ('db_orig','file_orig') AND CurrentChangeId IS NOT NULL", id) != null)
            throw new InvalidDataException("lyrics_in_use");
        bool hasSourceLyrics = Scalar(db, """
            SELECT 1 FROM SongLyrics WHERE SongId=? AND (Lyrics<>'' OR TranslatedLyrics IS NOT NULL OR PronunciationLyrics IS NOT NULL OR SourceKind IN ('User','Instrumental'))
            UNION ALL
            SELECT 1 FROM MusicLyricsV2 WHERE MusicId=(SELECT LyricsSourceMusicId FROM Song WHERE Id=?) AND SchemaVersion=2
              AND (Lyrics<>'' OR TranslatedLyrics IS NOT NULL OR PronunciationLyrics IS NOT NULL OR SourceKind IN ('User','Instrumental'))
            LIMIT 1
            """, source, source) != null;
        bool copy = move && target != 0 && hasSourceLyrics && Scalar(db, "SELECT 1 FROM VersionLyricsOverride WHERE MusicId=?", id) == null;
        if (Scalar(db, """
            SELECT 1 FROM Song s WHERE s.Id IN (?,?) AND NOT EXISTS(SELECT 1 FROM SongLyrics WHERE SongId=s.Id)
              AND NOT EXISTS(SELECT 1 FROM MusicLyricsV2 WHERE MusicId=s.LyricsSourceMusicId AND SchemaVersion=2)
              AND (EXISTS(SELECT 1 FROM MusicLyrics WHERE MusicId=s.LyricsSourceMusicId) OR
                   EXISTS(SELECT 1 FROM MusicLyricsV2 WHERE MusicId=s.LyricsSourceMusicId))
            """, source, target) != null) throw new InvalidDataException("needs_lyrics_read");
        int moving = move ? int.Parse(Scalar(db, "SELECT count(*) FROM PlayListMusic WHERE SongId=? AND (?=1 OR RequestedMusicId=?)",
            source, empty ? 1 : 0, id)!, CultureInfo.InvariantCulture) : 0;
        string action = !move ? "rename" : target == 0 ? "split" : empty ? "merge" : "move";
        return new(new(action, source, target, string.Join(',', snapshot.Members.Select(m => m.Id)),
            snapshot.Entries.Count, moving, copy, target == 0 || target == source && (excluded || proposal.TargetSongId != null),
            target != 0 && move && snapshot.Songs.Any(s => s.Favorite != 0)), digest);
    }

    // 只持久化逆向写入的列，其余受保护关系只记顺序稳定的摘要。歌词、路径、歌单内容不出库。
    internal static GroupSnapshot Snapshot(sqlite3 db, int source, int target, out string digest, bool legacy = false)
    {
        string ids = FormattableString.Invariant($"({source},{target})");
        if (Scalar(db, $"SELECT 1 FROM SongAutoLinkDirty WHERE SongId IN {ids}") != null ||
            Scalar(db, $"SELECT 1 FROM SongAutoLinkPending p JOIN SongAutoLink a ON a.MatchKey=p.MatchKey WHERE a.SongId IN {ids}") != null)
            throw new InvalidDataException("group_pending");
        if (Scalar(db, $"""
            SELECT 1 FROM Music m WHERE m.SongId IN {ids} AND
              (COALESCE(m.SourceId,0)<>0 OR m.CueSheetId IS NOT NULL OR m.CueTrackNo>0 OR m.IsCueContainer=1 OR
               m.IsMissing=1 OR m.IsDetached=1 OR EXISTS(SELECT 1 FROM PendingMetadataWrite p WHERE p.MusicId=m.Id OR p.Path=m.Path))
            """) != null) throw new InvalidDataException("unsupported_group");
        var snapshot = new GroupSnapshot([], [], []);
        using (var row = new BatchSql(db, $"""
            SELECT s.Id,s.Title,s.Artist,s.Album,s.PreferredMusicId,s.IsFavorite,s.FavoriteOrder,s.LyricsSourceMusicId,a.IsExcluded,a.MatchKey
            FROM Song s LEFT JOIN SongAutoLink a ON a.SongId=s.Id WHERE s.Id IN {ids} AND s.MergedIntoSongId IS NULL ORDER BY s.Id
            """))
            while (row.Next()) snapshot.Songs.Add(new((int)row.Number(0), row.Text(1) ?? "", row.Text(2) ?? "", row.Text(3) ?? "",
                row.Text(4) == null ? null : (int)row.Number(4), (int)row.Number(5), (int)row.Number(6), (int)row.Number(7),
                row.Number(8) != 0, row.Text(9)));
        using (var row = new BatchSql(db, $"""
            SELECT m.Id,m.SongId,m.IsFavorite,m.[Order],v.MatchKey FROM Music m
            LEFT JOIN VersionMatch v ON m.Id=v.MusicId WHERE m.SongId IN {ids} ORDER BY m.Id LIMIT 257
            """))
            while (row.Next()) snapshot.Members.Add(new((int)row.Number(0), (int)row.Number(1), (int)row.Number(2), (int)row.Number(3), row.Text(4)));
        using (var row = new BatchSql(db, $"SELECT Id,SongId FROM PlayListMusic WHERE SongId IN {ids} ORDER BY Id LIMIT 2049"))
            while (row.Next()) snapshot.Entries.Add(new((int)row.Number(0), (int)row.Number(1)));
        if (snapshot.Members.Count > 256 || snapshot.Entries.Count > 2048) throw new InvalidDataException("group_too_large");
        string hash = Wire.Digest(JsonSerializer.Serialize(snapshot, AutomationJson.Default.GroupSnapshot));
        void Include(string sql)
        {
            using var row = new BatchSql(db, sql);
            while (row.Next()) hash = Wire.Digest(hash + row.Text(0));
            hash = Wire.Digest(hash + "|");
        }
        Include($"SELECT json_array(Id,Revision,MergedIntoSongId) FROM Song WHERE Id IN {ids} OR MergedIntoSongId IN {ids} ORDER BY Id");
        // 正常重扫也递增 MetadataRevision。关系恢复只依赖成员身份和分组字段，变更字段本身另有归属代次。
        string revision = legacy ? "MetadataRevision," : "";
        Include($"SELECT json_array(Id,Path,Title,Author,Album,TitleFromFileName,{revision}LyricsOffsetMs) FROM Music WHERE SongId IN {ids} ORDER BY Id");
        Include($"SELECT json_array(Id,PlayListId,MusicId,RequestedMusicId,[Order]) FROM PlayListMusic WHERE SongId IN {ids} ORDER BY Id");
        const string lyricColumns = "Revision,Lyrics,LyricsFormat,TranslatedLyrics,PronunciationLyrics,SourceKind,SourceKey,Diagnostic";
        // v25 已提交的批次仍按原摘要核对。新批次比较 GetSharedAsync 惰性复制前后等价的文档。
        if (legacy)
            Include($"SELECT json_array(SongId,{lyricColumns}) FROM SongLyrics WHERE SongId IN {ids} ORDER BY SongId");
        else Include($"""
            SELECT json_array(s.Id,COALESCE(l.Revision,v.Revision,1),COALESCE(l.Lyrics,v.Lyrics,''),
                COALESCE(l.LyricsFormat,v.LyricsFormat,0),COALESCE(l.TranslatedLyrics,v.TranslatedLyrics),
                COALESCE(l.PronunciationLyrics,v.PronunciationLyrics),COALESCE(l.SourceKind,v.SourceKind,'LegacyUnknown'),
                COALESCE(l.SourceKey,v.SourceKey,''),COALESCE(l.Diagnostic,v.Diagnostic,''))
            FROM Song s LEFT JOIN SongLyrics l ON l.SongId=s.Id
            LEFT JOIN MusicLyricsV2 v ON l.SongId IS NULL AND v.MusicId=s.LyricsSourceMusicId AND v.SchemaVersion=2
            WHERE s.Id IN {ids} ORDER BY s.Id
            """);
        Include($"SELECT json_array(MusicId,{lyricColumns}) FROM VersionLyricsOverride WHERE MusicId IN (SELECT Id FROM Music WHERE SongId IN {ids}) ORDER BY MusicId");
        if (!legacy)
            Include($"SELECT json_array(MusicId,Lyrics,TranslatedLyrics,Krc,TKrc) FROM MusicLyrics WHERE MusicId IN (SELECT LyricsSourceMusicId FROM Song WHERE Id IN {ids}) ORDER BY MusicId");
        else
        {
            Include($"SELECT json_array(MusicId,{lyricColumns}) FROM MusicLyricsV2 WHERE MusicId IN (SELECT LyricsSourceMusicId FROM Song WHERE Id IN {ids} AND Id NOT IN (SELECT SongId FROM SongLyrics)) ORDER BY MusicId");
            Include($"SELECT json_array(MusicId,Lyrics,TranslatedLyrics,Krc,TKrc) FROM MusicLyrics WHERE MusicId IN (SELECT LyricsSourceMusicId FROM Song WHERE Id IN {ids} AND Id NOT IN (SELECT SongId FROM SongLyrics)) ORDER BY MusicId");
        }
        Include($"""
            SELECT json_array(MusicId,LanguageKey,OriginalBindingKey,OriginalSource,OriginalOwnerKind,OriginalOwnerId,
                OriginalRevision,OriginalHash,SourceHash,LocatorHash,TranslationLrc,StorageKind,TranslationPathHash,
                TranslationFileHash,Provenance,Override,Suppressed,Revision)
            FROM LyricsTranslation WHERE MusicId IN (SELECT Id FROM Music WHERE SongId IN {ids})
            ORDER BY MusicId,LanguageKey,OriginalBindingKey
            """);
        Include($"SELECT json_array(ResourceKey,MusicId,Kind,LanguageKey,Generation,CurrentChangeId) FROM LyricsMutationState WHERE MusicId IN (SELECT Id FROM Music WHERE SongId IN {ids}) ORDER BY ResourceKey");
        digest = hash;
        return snapshot;
    }
}
