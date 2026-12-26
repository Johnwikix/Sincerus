using System;
using System.Collections.Generic;
using System.Threading;
using SQLitePCL;
using static WinUIMusicPlayer.Services.ListeningSql;

namespace WinUIMusicPlayer.Services;

internal readonly record struct ListeningRank(int MusicId, string Title, string Artist, string Album,
    int PlayCount, double TotalDurationSeconds);

internal sealed record ListeningSummary(double TotalListeningSeconds, int TracksPlayedCount,
    int[] HourlyCounts, Dictionary<DateTime, int> DailyCounts, List<ListeningRank> TopSongs,
    List<ListeningRank> TopArtists, List<ListeningRank> TopAlbums);

// Both UI and automation supply a transaction. PlaybackHistory only contains settled, qualified sessions.
internal static class ListeningSummaryQuery
{
    private const string Songs = """
        SELECT h.Title, h.Author, MAX(h.Album), MAX(h.MusicId), COUNT(*) AS Plays,
               SUM(MIN(h.DurationPlayedMs,h.TotalDurationMs)) AS Ms
        FROM PlaybackHistory h LEFT JOIN Music m ON m.Id=h.MusicId
        WHERE h.StartedAt >= ?1 AND h.StartedAt <= ?2
        GROUP BY COALESCE(NULLIF(m.SongId,0),NULLIF(h.SongIdAtPlay,0),-h.MusicId),
                 CASE WHEN h.MusicId=0 THEN h.Title END,
                 CASE WHEN h.MusicId=0 THEN h.Author END,
                 CASE WHEN h.MusicId=0 THEN h.Album END
        ORDER BY Plays DESC, Ms DESC LIMIT ?3
        """;

    private const string Artists = """
        SELECT NULL, COALESCE(Author,'') AS Artist, NULL, MAX(MusicId),
               COUNT(*) AS Plays, SUM(MIN(DurationPlayedMs,TotalDurationMs)) AS Ms
        FROM PlaybackHistory WHERE StartedAt >= ?1 AND StartedAt <= ?2
        GROUP BY Artist ORDER BY Plays DESC, Ms DESC LIMIT ?3
        """;

    private const string Albums = """
        SELECT NULL, NULL, COALESCE(Album,''), MAX(MusicId),
               COUNT(*) AS Plays, SUM(MIN(DurationPlayedMs,TotalDurationMs)) AS Ms
        FROM PlaybackHistory WHERE StartedAt >= ?1 AND StartedAt <= ?2
        GROUP BY Album ORDER BY Plays DESC, Ms DESC LIMIT ?3
        """;

    internal static ListeningSummary Read(sqlite3 db, long start, long end, TimeZoneInfo zone,
        int songLimit, int artistLimit, int albumLimit, CancellationToken token)
    {
        const string sql = """
            SELECT StartedAt, MIN(DurationPlayedMs, TotalDurationMs)
            FROM PlaybackHistory WHERE StartedAt >= ?1 AND StartedAt <= ?2
            """;
        var daily = new Dictionary<DateTime, int>();
        int[] hourly = new int[24];
        double milliseconds = 0;
        int tracks = 0;
        using (var statement = Prepare(db, sql, token))
        {
            BindRange(db, statement, start, end, token);
            while (Step(db, statement, token))
            {
                // SQLite localtime uses the host zone, which may differ from the requested zone.
                DateTime utc = new(raw.sqlite3_column_int64(statement, 0), DateTimeKind.Utc);
                DateTime local = TimeZoneInfo.ConvertTimeFromUtc(utc, zone);
                hourly[local.Hour]++;
                daily[local.Date] = daily.GetValueOrDefault(local.Date) + 1;
                tracks++;
                milliseconds += raw.sqlite3_column_double(statement, 1);
            }
        }
        if (tracks == 0) return new(0, 0, hourly, daily, [], [], []);
        return new(milliseconds / 1000.0, tracks, hourly, daily,
            ReadRanks(db, Songs, start, end, songLimit, token),
            ReadRanks(db, Artists, start, end, artistLimit, token),
            ReadRanks(db, Albums, start, end, albumLimit, token));
    }

    private static List<ListeningRank> ReadRanks(sqlite3 db, string sql, long start, long end, int limit,
        CancellationToken token)
    {
        using var statement = Prepare(db, sql, token);
        BindRange(db, statement, start, end, token);
        Check(db, raw.sqlite3_bind_int(statement, 3, limit), token);
        var rows = new List<ListeningRank>();
        while (Step(db, statement, token))
        {
            rows.Add(new(raw.sqlite3_column_int(statement, 3), ReadText(statement, 0),
                ReadText(statement, 1), ReadText(statement, 2), raw.sqlite3_column_int(statement, 4),
                raw.sqlite3_column_double(statement, 5) / 1000.0));
        }
        return rows;
    }
}
