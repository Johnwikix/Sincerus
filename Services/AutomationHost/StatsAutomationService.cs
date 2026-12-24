using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using SQLite;
using SQLitePCL;
using WinUIMusicPlayer.Model.Stats;
using WinUIMusicPlayer.Utils;

namespace WinUIMusicPlayer.Services.Automation;

public sealed class StatsAutomationService(MusicDatabaseService database, PlaybackStatsService statsService)
{
    private SQLiteAsyncConnection Db => database.GetDbConnection();

    [DynamicDependency(DynamicallyAccessedMemberTypes.All, typeof(HistoryRow))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.All, typeof(UnplayedRow))]
    internal async Task<Reply> ExecuteAsync(StatsCommand command, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        return command.Action switch
        {
            "summary" => await SummaryAsync(command, token).ConfigureAwait(false),
            "report" => await ReportAsync(command, token).ConfigureAwait(false),
            "history" => await HistoryAsync(command, token).ConfigureAwait(false),
            "unplayed" => await UnplayedAsync(command, token).ConfigureAwait(false),
            "audio-profile" => await AudioProfileAsync(command, token).ConfigureAwait(false),
            _ => throw new InvalidDataException("invalid_arguments")
        };
    }

    private async Task<Reply> SummaryAsync(StatsCommand command, CancellationToken token)
    {
        var (startUtc, endUtc, fromText, toText) = ResolveSummaryRange(command);
        int topN = command.TopN ?? 10;
        var snapshot = await statsService.GetStatsSnapshotAsync(startUtc, endUtc, topN, topN, topN, token)
            .ConfigureAwait(false);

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
                ActiveDaysCount: snapshot.ActiveDaysCount,
                HourlyCounts: snapshot.HourlyCounts,
                DailyCounts: daily,
                TopSongs: topSongs,
                TopArtists: topArtists,
                TopAlbums: topAlbums)));
    }

    private async Task<Reply> ReportAsync(StatsCommand command, CancellationToken token)
    {
        var period = new ListeningPeriod(command.Year!.Value, command.Month ?? 0);
        var request = new ListeningReportRequest(period, DateTime.UtcNow, TimeZoneInfo.Local);
        var report = await new ListeningReportQuery(database).ReadAsync(request, token).ConfigureAwait(false);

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

    private async Task<Reply> HistoryAsync(StatsCommand command, CancellationToken token)
    {
        int offset = command.Offset ?? 0;
        int limit = command.Limit ?? 50;
        int total = 0;
        var items = new List<StatsHistoryItemInfo>();

        await Db.RunInTransactionAsync(db =>
        {
            token.ThrowIfCancellationRequested();
            var clauses = new List<string>();
            var args = new List<object>();

            if (command.From != null && StatsCommand.TryParseDate(command.From, out var fromDate))
            {
                long startTicks = StartOfLocalDayUtc(fromDate).Ticks;
                clauses.Add("StartedAt >= ?");
                args.Add(startTicks);
            }
            if (command.To != null && StatsCommand.TryParseDate(command.To, out var toDate))
            {
                long endTicks = StartOfLocalDayUtc(toDate.AddDays(1)).Ticks;
                clauses.Add("StartedAt < ?");
                args.Add(endTicks);
            }
            if (command.MusicId is int musicId)
            {
                clauses.Add("MusicId = ?");
                args.Add(musicId);
            }

            string where = clauses.Count > 0 ? " WHERE " + string.Join(" AND ", clauses) : "";
            total = db.ExecuteScalar<int>("SELECT COUNT(*) FROM PlaybackHistory" + where, args.ToArray());
            var pageArgs = new List<object>(args) { limit, offset };
            var rows = db.Query<HistoryRow>(
                $"SELECT Id,MusicId,SongIdAtPlay,Title,Author,Album,DurationPlayedMs,TotalDurationMs,StartedAt,EndedAt FROM PlaybackHistory{where} ORDER BY StartedAt DESC,Id DESC LIMIT ? OFFSET ?",
                pageArgs.ToArray());
            foreach (var r in rows)
            {
                items.Add(new(
                    Id: r.Id,
                    MusicId: r.MusicId,
                    SongIdAtPlay: r.SongIdAtPlay,
                    Title: r.Title ?? "",
                    Artist: r.Author ?? "",
                    Album: r.Album ?? "",
                    PlayedMs: Math.Max(0, (long)Math.Round(Math.Min(r.DurationPlayedMs, r.TotalDurationMs))),
                    TotalDurationMs: Math.Max(0, (long)Math.Round(r.TotalDurationMs)),
                    StartedAtUtc: FormatUtcTicks(r.StartedAt),
                    EndedAtUtc: FormatUtcTicks(r.EndedAt)));
            }
        }).ConfigureAwait(false);

        return new("ok", Stats: new(
            "history",
            History: items,
            Total: total,
            Offset: offset,
            Limit: limit,
            HasMore: offset + items.Count < total));
    }

    private async Task<Reply> UnplayedAsync(StatsCommand command, CancellationToken token)
    {
        int offset = command.Offset ?? 0;
        int limit = command.Limit ?? 50;
        int total = 0;
        var items = new List<StatsUnplayedTrackInfo>();

        await Db.RunInTransactionAsync(db =>
        {
            token.ThrowIfCancellationRequested();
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

            string havingOrFilter;
            if (command.OlderThanDays is int days)
            {
                long cutoffTicks = DateTime.UtcNow.AddDays(-days).Ticks;
                havingOrFilter = "AND (h.LastPlayed IS NULL OR h.LastPlayed < ?)";
                args.Add(cutoffTicks);
            }
            else
            {
                havingOrFilter = "AND COALESCE(m.PlayCount,0)=0 AND h.LastPlayed IS NULL";
            }

            string baseSql = $"""
                FROM Music m
                LEFT JOIN (
                    SELECT MusicId, MAX(StartedAt) AS LastPlayed
                    FROM PlaybackHistory
                    GROUP BY MusicId
                ) h ON h.MusicId=m.Id
                WHERE {string.Join(" AND ", where)} {havingOrFilter}
                """;

            total = db.ExecuteScalar<int>("SELECT COUNT(*) " + baseSql, args.ToArray());
            var pageArgs = new List<object>(args) { limit, offset };
            var rows = db.Query<UnplayedRow>(
                $"""
                SELECT m.Id,m.SongId,m.Title,m.Author,m.Album,m.Genre,m.Year,m.Duration,m.PlayCount,
                       h.LastPlayed,COALESCE(m.SourceId,0) AS SourceId,COALESCE(m.CueTrackNo,0) AS CueTrackNo,
                       m.Extension,m.SampleRate,m.BitDepth
                {baseSql}
                ORDER BY CASE WHEN h.LastPlayed IS NULL THEN 0 ELSE 1 END, h.LastPlayed ASC, m.Id ASC
                LIMIT ? OFFSET ?
                """,
                pageArgs.ToArray());

            foreach (var r in rows)
            {
                items.Add(new(
                    MusicId: r.Id,
                    SongId: r.SongId,
                    Title: r.Title ?? "",
                    Artist: r.Author ?? "",
                    Album: r.Album ?? "",
                    Genre: r.Genre ?? "",
                    Year: r.Year,
                    DurationMs: Math.Max(0, r.Duration / TimeSpan.TicksPerMillisecond),
                    PlayCount: r.PlayCount,
                    LastPlayedAtUtc: r.LastPlayed.HasValue && r.LastPlayed.Value > 0 ? FormatUtcTicks(r.LastPlayed.Value) : null,
                    SourceId: r.SourceId != 0 ? r.SourceId : null,
                    CueTrackNo: r.CueTrackNo != 0 ? r.CueTrackNo : null,
                    Format: string.IsNullOrEmpty(r.Extension) ? null : r.Extension.TrimStart('.').ToLowerInvariant(),
                    SampleRate: r.SampleRate > 0 ? r.SampleRate : null,
                    BitDepth: r.BitDepth > 0 ? r.BitDepth : null));
            }
        }).ConfigureAwait(false);

        return new("ok", Stats: new(
            "unplayed",
            Unplayed: items,
            Total: total,
            Offset: offset,
            Limit: limit,
            HasMore: offset + items.Count < total));
    }

    private async Task<Reply> AudioProfileAsync(StatsCommand command, CancellationToken token)
    {
        int totalTracks = 0, localTracks = 0, remoteTracks = 0, cueTracks = 0, favoriteTracks = 0;
        double totalSeconds = 0;
        var byFormat = new Dictionary<string, (int Count, double Seconds)>(StringComparer.OrdinalIgnoreCase);
        var byTier = new Dictionary<string, (int Count, double Seconds)>(StringComparer.Ordinal);
        var byChannels = new Dictionary<string, (int Count, double Seconds)>(StringComparer.Ordinal);
        var byGenre = new Dictionary<string, (int Count, double Seconds)>(StringComparer.OrdinalIgnoreCase);
        var byDecade = new Dictionary<string, (int Count, double Seconds)>(StringComparer.Ordinal);

        await Db.RunInTransactionAsync(db =>
        {
            token.ThrowIfCancellationRequested();
            string sourceFilter = command.IncludeRemote == true ? "" : " AND COALESCE(SourceId,0)=0";
            string sql = $"""
                SELECT Extension,CodecId,EncodingKind,SampleRate,BitDepth,Channel,Duration,
                       COALESCE(SourceId,0),COALESCE(CueTrackNo,0),COALESCE(IsFavorite,0),Genre,Year
                FROM Music
                WHERE COALESCE(IsDetached,0)=0 AND COALESCE(IsMissing,0)=0 AND COALESCE(IsCueContainer,0)=0{sourceFilter}
                """;

            if (raw.sqlite3_prepare_v2(db.Handle, sql, out var stmt) != raw.SQLITE_OK)
            {
                stmt?.Dispose();
                throw new InvalidDataException("storage_error");
            }
            using (stmt)
            {
                while (true)
                {
                    token.ThrowIfCancellationRequested();
                    int step = raw.sqlite3_step(stmt);
                    if (step == raw.SQLITE_DONE) break;
                    if (step != raw.SQLITE_ROW) throw new InvalidDataException("storage_error");

                    string? rawExt = raw.sqlite3_column_type(stmt, 0) == raw.SQLITE_NULL ? null : raw.sqlite3_column_text(stmt, 0).utf8_to_string();
                    string? codecId = raw.sqlite3_column_type(stmt, 1) == raw.SQLITE_NULL ? null : raw.sqlite3_column_text(stmt, 1).utf8_to_string();
                    int encodingKind = raw.sqlite3_column_int(stmt, 2);
                    int sampleRate = raw.sqlite3_column_int(stmt, 3);
                    int bitDepth = raw.sqlite3_column_int(stmt, 4);
                    int channel = raw.sqlite3_column_int(stmt, 5);
                    long duration = raw.sqlite3_column_int64(stmt, 6);
                    int sourceId = raw.sqlite3_column_int(stmt, 7);
                    int cueTrackNo = raw.sqlite3_column_int(stmt, 8);
                    bool isFavorite = raw.sqlite3_column_int(stmt, 9) != 0;
                    string? rawGenre = raw.sqlite3_column_type(stmt, 10) == raw.SQLITE_NULL ? null : raw.sqlite3_column_text(stmt, 10).utf8_to_string();
                    int year = raw.sqlite3_column_int(stmt, 11);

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
            }
        }).ConfigureAwait(false);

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

    private static (DateTime StartUtc, DateTime EndUtc, string From, string To) ResolveSummaryRange(StatsCommand command)
    {
        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow, TimeZoneInfo.Local));
        if (command.From != null || command.To != null)
        {
            DateOnly from = command.From != null && StatsCommand.TryParseDate(command.From, out var f) ? f : new(2000, 1, 1);
            DateOnly to = command.To != null && StatsCommand.TryParseDate(command.To, out var t) ? t : today;
            DateTime startUtc = StartOfLocalDayUtc(from);
            DateTime endUtc = StartOfLocalDayUtc(to.AddDays(1)).AddTicks(-1);
            return (startUtc, endUtc, from.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), to.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
        }

        string range = command.Range ?? "30d";
        if (range == "all")
        {
            return (new DateTime(1, 1, 1, 0, 0, 0, DateTimeKind.Utc), DateTime.UtcNow, "0001-01-01", today.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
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
        return (StartOfLocalDayUtc(startDay), DateTime.UtcNow,
            startDay.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            today.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
    }

    private static DateTime StartOfLocalDayUtc(DateOnly day)
    {
        var local = day.ToDateTime(TimeOnly.MinValue, DateTimeKind.Unspecified);
        if (TimeZoneInfo.Local.IsInvalidTime(local))
            local = local.AddHours(1);
        return TimeZoneInfo.ConvertTimeToUtc(local, TimeZoneInfo.Local);
    }

    private static string FormatUtcTicks(long ticks) =>
        ticks <= 0 ? "" : new DateTime(ticks, DateTimeKind.Utc).ToString("O", CultureInfo.InvariantCulture);

    private static string EscapeLike(string value) =>
        value.Replace("\\", "\\\\", StringComparison.Ordinal)
            .Replace("%", "\\%", StringComparison.Ordinal)
            .Replace("_", "\\_", StringComparison.Ordinal);

    private sealed class HistoryRow
    {
        public int Id { get; set; }
        public int MusicId { get; set; }
        public int SongIdAtPlay { get; set; }
        public string? Title { get; set; }
        public string? Author { get; set; }
        public string? Album { get; set; }
        public double DurationPlayedMs { get; set; }
        public double TotalDurationMs { get; set; }
        public long StartedAt { get; set; }
        public long EndedAt { get; set; }
    }

    private sealed class UnplayedRow
    {
        public int Id { get; set; }
        public int SongId { get; set; }
        public string? Title { get; set; }
        public string? Author { get; set; }
        public string? Album { get; set; }
        public string? Genre { get; set; }
        public int Year { get; set; }
        public long Duration { get; set; }
        public int PlayCount { get; set; }
        public long? LastPlayed { get; set; }
        public int SourceId { get; set; }
        public int CueTrackNo { get; set; }
        public string? Extension { get; set; }
        public int SampleRate { get; set; }
        public int BitDepth { get; set; }
    }
}
