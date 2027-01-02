using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using SQLitePCL;

namespace WinUIMusicPlayer.Services.Automation;

internal static partial class AutomationCollectionQueries
{
    private static VersionsResult ListVersions(sqlite3 db, VersionsCommand command, CancellationToken token)
    {
        int minVersions = command.MinVersions ?? 2;
        int offset = command.Offset ?? 0;
        int limit = command.Limit ?? 50;
        // 版本组沿用 SQLite LIKE 和通配符转义，和歌单/收藏的 OrdinalIgnoreCase 比较器不同。
        string searchWhere = "";
        object?[] args = [minVersions];
        if (command.Search != null)
        {
            string pattern = "%" + command.Search.Replace("\\", "\\\\", StringComparison.Ordinal)
                .Replace("%", "\\%", StringComparison.Ordinal)
                .Replace("_", "\\_", StringComparison.Ordinal) + "%";
            searchWhere = " AND (s.Title LIKE ? ESCAPE '\\' OR s.Artist LIKE ? ESCAPE '\\' OR s.Album LIKE ? ESCAPE '\\')";
            args = [pattern, pattern, pattern, minVersions];
        }

        string groupsSql = $"""
            FROM Song s
            JOIN Music m ON m.SongId=s.Id
            WHERE s.MergedIntoSongId IS NULL
              AND COALESCE(m.IsDetached,0)=0
              AND COALESCE(m.IsCueContainer,0)=0{searchWhere}
            GROUP BY s.Id
            HAVING COUNT(m.Id) >= ?
            """;
        int total = Count(db, $"SELECT COUNT(*) FROM (SELECT s.Id {groupsSql})", token, args);
        int expected = Math.Clamp(total - offset, 0, limit);
        var groups = new List<SongVersionGroupInfo>(expected);
        if (expected > 0)
        {
            using var row = new BatchSql(db, $"""
                SELECT s.Id, s.Title, s.Artist, s.Album, s.PreferredMusicId, s.IsFavorite, COUNT(m.Id) AS VersionCount
                {groupsSql}
                ORDER BY VersionCount DESC, s.Id ASC LIMIT ? OFFSET ?
                """, [.. args, limit, offset]);
            while (row.Next(token))
            {
                groups.Add(new(row.Int(0), row.Text(1) ?? "", row.Text(2) ?? "", row.Text(3) ?? "",
                    row.Int(6), row.NullableInt(4), row.Int(5) != 0));
            }
        }
        RequireComplete(groups.Count, expected, token);
        return new("list", Groups: groups, Total: total, Offset: offset, Limit: limit, HasMore: offset + groups.Count < total);
    }

    internal static int ResolveSongId(sqlite3 db, VersionsCommand command, CancellationToken token)
    {
        if (command is { SongId: int songId, MusicId: null }) return songId;
        if (command is not { MusicId: int musicId, SongId: null }) throw new InvalidDataException("invalid_arguments");
        using var row = new BatchSql(db, "SELECT SongId FROM Music WHERE Id=?", musicId);
        return row.Next(token) && row.Int(0) > 0 ? row.Int(0) : throw new InvalidDataException("not_found");
    }

    internal static SongVersionGroupInfo ReadGroup(sqlite3 db, int songId, CancellationToken token)
    {
        using var song = new BatchSql(db, """
            SELECT Title, Artist, Album, PreferredMusicId, IsFavorite
            FROM Song WHERE Id=? AND MergedIntoSongId IS NULL
            """, songId);
        if (!song.Next(token)) throw new InvalidDataException("not_found");
        int? preferredId = song.NullableInt(3);
        using var row = new BatchSql(db, """
            SELECT Id, Title, Author, Album, Duration, IsMissing, SourceId, CueTrackNo,
                   Extension, SampleRate, BitDepth, BitRate, Channel
            FROM Music
            WHERE SongId=? AND COALESCE(IsDetached,0)=0 AND COALESCE(IsCueContainer,0)=0
            ORDER BY IsMissing ASC, Id ASC
            """, songId);
        var members = new List<SongVersionMemberInfo>();
        while (row.Next(token))
        {
            int musicId = row.Int(0);
            members.Add(new(
                MusicId: musicId,
                SongId: songId,
                Title: row.Text(1) ?? "",
                Artist: row.Text(2) ?? "",
                Album: row.Text(3) ?? "",
                DurationMs: Math.Max(0, row.Number(4) / TimeSpan.TicksPerMillisecond),
                IsPreferred: preferredId == musicId,
                IsMissing: row.Int(5) != 0,
                SourceId: Nonzero(row.Int(6)),
                CueTrackNo: Nonzero(row.Int(7)),
                Format: Format(row.Text(8)),
                SampleRate: Positive(row.Int(9)),
                BitDepth: Positive(row.Int(10)),
                BitRate: Positive(row.Int(11)),
                Channels: Positive(row.Int(12))));
        }
        return new(songId, song.Text(0) ?? "", song.Text(1) ?? "", song.Text(2) ?? "",
            members.Count, preferredId, song.Int(4) != 0, members);
    }
}
