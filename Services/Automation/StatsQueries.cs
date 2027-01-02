using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using SQLitePCL;
using WinUIMusicPlayer.Model.Stats;
using WinUIMusicPlayer.Utils;

namespace WinUIMusicPlayer.Services.Automation;

internal static class StatsQueries
{
    internal static Reply Execute(sqlite3 db, Query query, Registration grant, CancellationToken token)
    {
        if (grant.Access is < 1 or > 2) throw new UnauthorizedAccessException();
        if (query.Command != "stats" || query.Stats is not { } command)
            throw new InvalidDataException("invalid_arguments");
        return Read(db, command, DateTime.UtcNow, TimeZoneInfo.Local, token);
    }

    internal static Reply Read(sqlite3 db, StatsCommand command, DateTime nowUtc, TimeZoneInfo zone, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        command.Validate();
        Reply result = command.Action switch
        {
            "summary" => Summary(db, command, nowUtc, zone, token),
            "report" => Report(db, command, nowUtc, zone, token),
            "history" => History(db, command, zone, token),
            "unplayed" => Unplayed(db, command, nowUtc, token),
            "audio-profile" => AudioProfile(db, command, token),
            _ => throw new InvalidDataException("invalid_arguments")
        };
        token.ThrowIfCancellationRequested();
        return result;
    }

    private static Reply Summary(sqlite3 db, StatsCommand command, DateTime nowUtc, TimeZoneInfo zone, CancellationToken token)
    {
        var (startUtc, endUtc, fromText, toText) = ResolveSummaryRange(command, nowUtc, zone);
        int topN = command.TopN ?? 10;
        var snapshot = ListeningSummaryQuery.Read(db, startUtc.Ticks, endUtc.Ticks, zone, topN, topN, topN, token);

        var daily = snapshot.DailyCounts
            .OrderBy(static kv => kv.Key)
            .Select(static kv => new StatsDailyCountInfo(kv.Key.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), kv.Value))
            .ToList();
        var topSongs = snapshot.TopSongs
            .Select(static s => new StatsTopSongInfo(s.MusicId, s.Title, s.Artist, s.Album, s.PlayCount, Math.Round(s.TotalDurationSeconds, 2)))
            .ToList();
        var topArtists = snapshot.TopArtists
            .Select(static a => new StatsTopNameInfo(a.Artist, a.PlayCount, Math.Round(a.TotalDurationSeconds, 2)))
            .ToList();
        var topAlbums = snapshot.TopAlbums
            .Select(static a => new StatsTopNameInfo(a.Album, a.PlayCount, Math.Round(a.TotalDurationSeconds, 2)))
            .ToList();

        return new("ok", Stats: new(
            "summary",
            Summary: new(
                From: fromText,
                To: toText,
                TotalListeningSeconds: Math.Round(snapshot.TotalListeningSeconds, 2),
                TracksPlayedCount: snapshot.TracksPlayedCount,
                ActiveDaysCount: snapshot.DailyCounts.Count,
                HourlyCounts: snapshot.HourlyCounts,
                DailyCounts: daily,
                TopSongs: topSongs,
                TopArtists: topArtists,
                TopAlbums: topAlbums)));
    }

    private static Reply Report(sqlite3 db, StatsCommand command, DateTime nowUtc, TimeZoneInfo zone, CancellationToken token)
    {
        var period = new ListeningPeriod(command.Year!.Value, command.Month ?? 0);
        var request = new ListeningReportRequest(period, nowUtc, zone);
        var report = ListeningReportQuery.ReadSnapshot(db, request, token, includeArtworkAndSongHistory: false);

        var songs = report.Songs.Select(static s => new StatsReportSongInfo(s.Title, s.PlayCount)).ToList();
        var artists = report.Artists.Select(static a => new StatsReportRankInfo(a.Name, a.PlayCount)).ToList();
        var albums = report.Albums.Select(static a => new StatsReportRankInfo(a.Name, a.PlayCount)).ToList();
        var monthly = report.MonthlyArtists.Length > 0
            ? report.MonthlyArtists.Select(static m => new StatsReportMonthlyArtistInfo(m.Month, m.Name, Math.Round(m.Milliseconds, 0))).ToList()
            : null;

        return new("ok", Stats: new(
            "report",
            Report: new(
                Year: command.Year.Value,
                Month: command.Month,
                InProgress: report.InProgress,
                PlayCount: report.PlayCount,
                TotalSeconds: Math.Round(report.Milliseconds / 1000.0, 2),
                ActiveDays: report.ActiveDays,
                DistinctSongs: report.Habits.DistinctSongs,
                LongestStreak: report.Habits.LongestStreak,
                PeriodCounts: report.Counts,
                WeekdayCounts: report.Habits.WeekdayCounts,
                HourCounts: report.Habits.HourCounts,
                TopSongs: songs,
                TopArtists: artists,
                TopAlbums: albums,
                MonthlyArtists: monthly,
                FirstRecordDate: report.FirstRecord?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                LatestRecordDate: report.LatestRecord?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture))));
    }

    private static Reply History(sqlite3 db, StatsCommand command, TimeZoneInfo zone, CancellationToken token)
    {
        int offset = command.Offset ?? 0;
        int limit = command.Limit ?? 50;
        var clauses = new List<string>();
        var args = new List<object>();
        if (StatsCommand.TryParseDate(command.From, out var from))
        {
            clauses.Add("StartedAt >= ?");
            args.Add(ListeningReportQuery.StartOfDayUtc(from, zone).Ticks);
        }
        if (StatsCommand.TryParseDate(command.To, out var to))
        {
            clauses.Add("StartedAt < ?");
            args.Add(ListeningReportQuery.StartOfDayUtc(to.AddDays(1), zone).Ticks);
        }
        if (command.MusicId is int musicId)
        {
            clauses.Add("MusicId = ?");
            args.Add(musicId);
        }

        string where = clauses.Count > 0 ? " WHERE " + string.Join(" AND ", clauses) : "";
        int total;
        using (var count = new BatchSql(db, "SELECT COUNT(*) FROM PlaybackHistory" + where, args.ToArray()))
        {
            if (!count.Next(token)) throw new InvalidDataException("storage_error");
            total = count.Int(0);
        }
        var items = new List<StatsHistoryItemInfo>();
        using var row = new BatchSql(db, $"""
            SELECT Id,MusicId,SongIdAtPlay,Title,Author,Album,DurationPlayedMs,TotalDurationMs,StartedAt,EndedAt
            FROM PlaybackHistory{where} ORDER BY StartedAt DESC,Id DESC LIMIT ? OFFSET ?
            """, [.. args, limit, offset]);
        while (row.Next(token))
        {
            double duration = row.Double(7);
            items.Add(new(
                Id: row.Int(0),
                MusicId: row.Int(1),
                SongIdAtPlay: row.Int(2),
                Title: row.Text(3) ?? "",
                Artist: row.Text(4) ?? "",
                Album: row.Text(5) ?? "",
                PlayedMs: Math.Max(0, (long)Math.Round(Math.Min(row.Double(6), duration))),
                TotalDurationMs: Math.Max(0, (long)Math.Round(duration)),
                StartedAtUtc: FormatUtcTicks(row.Number(8)),
                EndedAtUtc: FormatUtcTicks(row.Number(9))));
        }

        return new("ok", Stats: new("history", History: items, Total: total, Offset: offset,
            Limit: limit, HasMore: (long)offset + items.Count < total));
    }

    private static Reply Unplayed(sqlite3 db, StatsCommand command, DateTime nowUtc, CancellationToken token)
    {
        int offset = command.Offset ?? 0;
        int limit = command.Limit ?? 50;
        var where = new List<string>
        {
            "COALESCE(m.IsDetached,0)=0",
            "COALESCE(m.IsMissing,0)=0",
            "COALESCE(m.IsCueContainer,0)=0"
        };
        var args = new List<object>();

        if (command.IncludeRemote != true)
            where.Add("COALESCE(m.SourceId,0)=0");
        if (command.Genre != null)
        {
            string pattern = "%" + EscapeLike(command.Genre) + "%";
            where.Add("m.Genre LIKE ? ESCAPE '\\'");
            args.Add(pattern);
        }
        if (command.YearMin is int yMin)
        {
            where.Add("m.Year >= ?");
            args.Add(yMin);
        }
        if (command.YearMax is int yMax)
        {
            where.Add("m.Year <= ?");
            args.Add(yMax);
        }

        string lastPlayedFilter;
        if (command.OlderThanDays is int days)
        {
            long cutoffTicks = nowUtc.AddDays(-days).Ticks;
            lastPlayedFilter = "AND (h.LastPlayed IS NULL OR h.LastPlayed < ?)";
            args.Add(cutoffTicks);
        }
        else
        {
            lastPlayedFilter = "AND COALESCE(m.PlayCount,0)=0 AND h.LastPlayed IS NULL";
        }

        // Count and page share one history aggregation. Materialize only IDs and timestamps,
        // then fetch metadata for this page. The left join keeps the count even past the last page.
        var items = new List<StatsUnplayedTrackInfo>();
        using var row = new BatchSql(db, $"""
            WITH eligible AS MATERIALIZED (
                SELECT m.Id, h.LastPlayed
                FROM Music m
                LEFT JOIN (
                    SELECT MusicId, MAX(StartedAt) AS LastPlayed
                    FROM PlaybackHistory GROUP BY MusicId
                ) h ON h.MusicId=m.Id
                WHERE {string.Join(" AND ", where)} {lastPlayedFilter}
            ), page AS (
                SELECT Id,LastPlayed FROM eligible ORDER BY LastPlayed,Id LIMIT ? OFFSET ?
            )
            SELECT m.Id,m.SongId,m.Title,m.Author,m.Album,m.Genre,m.Year,m.Duration,m.PlayCount,
                   p.LastPlayed,NULLIF(m.SourceId,0),NULLIF(m.CueTrackNo,0),
                   m.Extension,m.SampleRate,m.BitDepth,c.Total
            FROM (SELECT COUNT(*) AS Total FROM eligible) c
            LEFT JOIN page p ON 1 LEFT JOIN Music m ON m.Id=p.Id
            ORDER BY p.LastPlayed,p.Id
            """, [.. args, limit, offset]);
        if (!row.Next(token)) throw new InvalidDataException("storage_error");
        int total = row.Int(15);
        do
        {
            if (row.NullableInt(0) is not int musicId) break;
            long lastPlayed = row.Number(9);
            string? extension = row.Text(12);
            int sampleRate = row.Int(13);
            int bitDepth = row.Int(14);
            items.Add(new(
                MusicId: musicId,
                SongId: row.Int(1),
                Title: row.Text(2) ?? "",
                Artist: row.Text(3) ?? "",
                Album: row.Text(4) ?? "",
                Genre: row.Text(5) ?? "",
                Year: row.Int(6),
                DurationMs: Math.Max(0, row.Number(7) / TimeSpan.TicksPerMillisecond),
                PlayCount: row.Int(8),
                LastPlayedAtUtc: lastPlayed > 0 ? FormatUtcTicks(lastPlayed) : null,
                SourceId: row.NullableInt(10),
                CueTrackNo: row.NullableInt(11),
                Format: string.IsNullOrEmpty(extension) ? null : extension.TrimStart('.').ToLowerInvariant(),
                SampleRate: sampleRate > 0 ? sampleRate : null,
                BitDepth: bitDepth > 0 ? bitDepth : null));
        } while (row.Next(token));

        return new("ok", Stats: new("unplayed", Unplayed: items, Total: total, Offset: offset,
            Limit: limit, HasMore: (long)offset + items.Count < total));
    }

    private static Reply AudioProfile(sqlite3 db, StatsCommand command, CancellationToken token)
    {
        int totalTracks = 0, localTracks = 0, remoteTracks = 0, cueTracks = 0, favoriteTracks = 0;
        double totalSeconds = 0;
        var byFormat = new Dictionary<string, (int Count, double Seconds)>(StringComparer.OrdinalIgnoreCase);
        var byTier = new Dictionary<string, (int Count, double Seconds)>(StringComparer.Ordinal);
        var byChannels = new Dictionary<string, (int Count, double Seconds)>(StringComparer.Ordinal);
        var byGenre = new Dictionary<string, (int Count, double Seconds)>(StringComparer.OrdinalIgnoreCase);
        var byDecade = new Dictionary<string, (int Count, double Seconds)>(StringComparer.Ordinal);

        string sourceFilter = command.IncludeRemote == true ? "" : " AND COALESCE(SourceId,0)=0";
        string sql = $"""
            SELECT Extension,CodecId,EncodingKind,SampleRate,BitDepth,Channel,Duration,
                   COALESCE(SourceId,0),COALESCE(CueTrackNo,0),COALESCE(IsFavorite,0),Genre,Year
            FROM Music
            WHERE COALESCE(IsDetached,0)=0 AND COALESCE(IsMissing,0)=0 AND COALESCE(IsCueContainer,0)=0{sourceFilter}
            """;

        using var row = new BatchSql(db, sql);
        while (row.Next(token))
        {
            string? rawExt = row.Text(0);
            string? codecId = row.Text(1);
            int encodingKind = row.Int(2);
            int sampleRate = row.Int(3);
            int bitDepth = row.Int(4);
            int channel = row.Int(5);
            long duration = row.Number(6);
            int sourceId = row.Int(7);
            int cueTrackNo = row.Int(8);
            bool isFavorite = row.Int(9) != 0;
            string? rawGenre = row.Text(10);
            int year = row.Int(11);

            totalTracks++;
            if (sourceId != 0) remoteTracks++;
            else localTracks++;
            if (cueTrackNo != 0) cueTracks++;
            if (isFavorite) favoriteTracks++;
            double sec = Math.Max(0, duration / (double)TimeSpan.TicksPerSecond);
            totalSeconds += sec;

            string ext = string.IsNullOrWhiteSpace(rawExt) ? "unknown" : rawExt.Trim().TrimStart('.').ToLowerInvariant();
            Accumulate(byFormat, ext, sec);

            string tier = SourceAudioFormat.ClassifyQualityTier(rawExt, codecId, encodingKind, sampleRate, bitDepth);
            Accumulate(byTier, tier, sec);

            string ch = channel switch
            {
                1 => "mono",
                2 => "stereo",
                > 2 => $"multichannel_{channel}",
                _ => "unknown"
            };
            Accumulate(byChannels, ch, sec);

            string genre = string.IsNullOrWhiteSpace(rawGenre) ? "unknown" : rawGenre.Trim();
            Accumulate(byGenre, genre, sec);

            string decade = year is >= 1000 and <= 9999 ? $"{year / 10 * 10}s" : "unknown";
            Accumulate(byDecade, decade, sec);
        }

        return new("ok", Stats: new(
            "audio-profile",
            AudioProfile: new(
                TotalTracks: totalTracks,
                LocalTracks: localTracks,
                RemoteTracks: remoteTracks,
                CueTracks: cueTracks,
                FavoriteTracks: favoriteTracks,
                TotalDurationSeconds: Math.Round(totalSeconds, 2),
                ByFormat: ToBuckets(byFormat),
                ByQualityTier: ToBuckets(byTier),
                ByChannels: ToBuckets(byChannels),
                TopGenres: ToBuckets(byGenre, 20),
                ByDecade: byDecade.OrderBy(static kv => kv.Key, StringComparer.Ordinal)
                    .Select(static kv => new StatsBucketInfo(kv.Key, kv.Value.Count, Math.Round(kv.Value.Seconds, 2)))
                    .ToList())));
    }

    private static void Accumulate(Dictionary<string, (int Count, double Seconds)> map, string key, double sec)
    {
        if (map.TryGetValue(key, out var existing))
            map[key] = (existing.Count + 1, existing.Seconds + sec);
        else
            map[key] = (1, sec);
    }

    private static List<StatsBucketInfo> ToBuckets(Dictionary<string, (int Count, double Seconds)> map, int? take = null)
    {
        IEnumerable<KeyValuePair<string, (int Count, double Seconds)>> ordered = map
            .OrderByDescending(static kv => kv.Value.Count)
            .ThenBy(static kv => kv.Key, StringComparer.Ordinal);
        if (take.HasValue) ordered = ordered.Take(take.Value);
        return ordered.Select(static kv => new StatsBucketInfo(kv.Key, kv.Value.Count, Math.Round(kv.Value.Seconds, 2))).ToList();
    }

    private static (DateTime StartUtc, DateTime EndUtc, string From, string To) ResolveSummaryRange(
        StatsCommand command, DateTime nowUtc, TimeZoneInfo zone)
    {
        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(nowUtc, zone));
        if (command.From != null || command.To != null)
        {
            DateOnly from = command.From != null && StatsCommand.TryParseDate(command.From, out var f) ? f : new(2000, 1, 1);
            DateOnly to = command.To != null && StatsCommand.TryParseDate(command.To, out var t) ? t : today;
            DateTime startUtc = ListeningReportQuery.StartOfDayUtc(from, zone);
            DateTime endUtc = ListeningReportQuery.StartOfDayUtc(to.AddDays(1), zone).AddTicks(-1);
            return (startUtc, endUtc, from.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), to.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
        }

        string range = command.Range ?? "30d";
        if (range == "all")
        {
            return (new DateTime(1, 1, 1, 0, 0, 0, DateTimeKind.Utc), nowUtc, "0001-01-01", today.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
        }
        int days = range switch
        {
            "7d" => 7,
            "30d" => 30,
            "90d" => 90,
            "365d" => 365,
            _ => 30
        };
        DateOnly startDay = today.AddDays(-(days - 1));
        return (ListeningReportQuery.StartOfDayUtc(startDay, zone), nowUtc,
            startDay.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            today.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
    }

    private static string FormatUtcTicks(long ticks) =>
        ticks <= 0 ? "" : new DateTime(ticks, DateTimeKind.Utc).ToString("O", CultureInfo.InvariantCulture);

    private static string EscapeLike(string value) =>
        value.Replace("\\", "\\\\", StringComparison.Ordinal)
            .Replace("%", "\\%", StringComparison.Ordinal)
            .Replace("_", "\\_", StringComparison.Ordinal);
}
