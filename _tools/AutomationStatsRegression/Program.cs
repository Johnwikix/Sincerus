using System.Diagnostics;
using SQLite;
using SQLitePCL;
using WinUIMusicPlayer.Services;
using WinUIMusicPlayer.Services.Automation;

using var db = new SQLiteConnection(":memory:");
db.Execute("""
    CREATE TABLE PlaybackHistory(Id INTEGER PRIMARY KEY, MusicId, SongIdAtPlay, Title, Author, Album,
                                 DurationPlayedMs, TotalDurationMs, StartedAt INTEGER, EndedAt INTEGER)
    """);
db.Execute("CREATE INDEX IX_PlaybackHistory_StartedAt ON PlaybackHistory(StartedAt)");
db.Execute("""
    CREATE TABLE Music(Id INTEGER PRIMARY KEY, SongId, Title, Author, Album, Genre, Year, Duration DEFAULT 1200000000,
                       PlayCount DEFAULT 0, SourceId, CueTrackNo, Extension, CodecId, EncodingKind, SampleRate, BitDepth,
                       Channel, IsFavorite, IsDetached, IsMissing, IsCueContainer, ImageHash)
    """);
var zone = TimeZoneInfo.FindSystemTimeZoneById("Eastern Standard Time");
var now = new DateTime(2024, 11, 5, 12, 0, 0, DateTimeKind.Utc);

static void AssertStats(bool condition, string label)
{
    if (!condition) throw new InvalidOperationException(label);
    Console.WriteLine($"PASS {label}");
}

StatsResult Read(StatsCommand command, CancellationToken token = default)
{
    StatsResult? result = null;
    db.RunInTransaction(() => result = StatsQueries.Read(db.Handle, command, now, zone, token).Stats);
    return result!;
}

AssertStats(Read(new("summary")).Summary is { TracksPlayedCount: 0, ActiveDaysCount: 0, TotalListeningSeconds: 0,
    TopSongs: [], TopArtists: [], TopAlbums: [], DailyCounts: [], HourlyCounts.Length: 24 }, "empty summary");
AssertStats(Read(new("report", Year: 2024, Month: 2)).Report is { PeriodCounts.Length: 29, PlayCount: 0,
    LongestStreak: 0, InProgress: false, FirstRecordDate: null, LatestRecordDate: null }, "empty leap month");
AssertStats(Read(new("history")) is { Total: 0, History: [], HasMore: false }
    && Read(new("unplayed")) is { Total: 0, Unplayed: [], HasMore: false }
    && Read(new("audio-profile")).AudioProfile is { TotalTracks: 0, ByFormat: [] }, "empty pages and profile");

db.Execute("""
    INSERT INTO Music(Id,SongId,Title,Genre,Year,PlayCount,Extension,CodecId,EncodingKind,SampleRate,BitDepth,Channel)
    VALUES (1,11,'renamed','pop',2022,0,'.FLAC','flac',1,96000,24,2),
           (2,11,'alternate','pop',2022,0,'.m4a','AV_CODEC_ID_ALAC',1,44100,16,2),
           (3,13,'cleared','folk',1987,8,'.wav','adpcm_ms',1,44100,16,1),
           (4,14,'new','100%_Jazz',1999,0,'.flac','flac',1,192000,0,6),
           (5,15,'remote','100xxJazz',1999,0,'.dsf','DSD_LSBF',1,2822400,1,2),
           (6,16,'missing',NULL,NULL,0,NULL,NULL,NULL,NULL,NULL,NULL),
           (7,17,'detached',NULL,NULL,0,NULL,NULL,NULL,NULL,NULL,NULL),
           (8,18,'container',NULL,NULL,0,NULL,NULL,NULL,NULL,NULL,NULL)
    """);
db.Execute("UPDATE Music SET IsMissing=(Id=6),IsDetached=(Id=7),IsCueContainer=(Id=8),IsFavorite=(Id=1)");
db.Execute("UPDATE Music SET SourceId=22 WHERE Id=5");
db.Execute("UPDATE Music SET CueTrackNo=3 WHERE Id=4");
void Play(int id, int music, DateTime start)
{
    db.Execute("""
        INSERT INTO PlaybackHistory VALUES(?,?,99,'original','band','album',120100.25,120000,?,?)
        """, id, music, start.Ticks, start.AddMinutes(2).Ticks);
}

Play(1, 1, new(2024, 2, 29, 5, 0, 0, DateTimeKind.Utc));
Play(2, 2, new(2024, 3, 10, 5, 0, 0, DateTimeKind.Utc));
Play(3, 2, new(2024, 3, 11, 4, 0, 0, DateTimeKind.Utc));
Play(4, 6, new(2024, 11, 3, 5, 15, 0, DateTimeKind.Utc));
Play(5, 1, new(2024, 11, 3, 6, 15, 0, DateTimeKind.Utc));
Play(6, 1, now.AddDays(-1).AddTicks(-1));
Play(7, 2, now.AddDays(-1));
Play(8, 45, now.AddDays(-1));
db.Execute("PRAGMA query_only=ON");
var summary = Read(new("summary", Range: "all", TopN: 1)).Summary!;
AssertStats(summary is { TracksPlayedCount: 8, ActiveDaysCount: 5, TotalListeningSeconds: 960,
    TopSongs: [{ MusicId: 2, PlayCount: 6 }], TopArtists: [{ PlayCount: 8 }], TopAlbums: [{ PlayCount: 8 }] }
    && summary.HourlyCounts[1] == 2, "logical songs, clamped duration, repeated hour and ranking limits");
AssertStats(Read(new("summary", From: "2024-03-10", To: "2024-03-10")).Summary is
    { TracksPlayedCount: 1, DailyCounts: [{ Date: "2024-03-10" }] }, "short day excludes next midnight");
AssertStats(Read(new("summary")).Summary is { From: "2024-10-07", To: "2024-11-05", TracksPlayedCount: 5 }
    && Read(new("summary", Range: "7d")).Summary!.From == "2024-10-30"
    && Read(new("summary", Range: "90d")).Summary!.From == "2024-08-08"
    && Read(new("summary", Range: "365d")).Summary!.From == "2023-11-07", "fixed local rolling windows");
var report = Read(new("report", Year: 2024, Month: 11)).Report!;
AssertStats(report is { InProgress: true, PlayCount: 5, TotalSeconds: 600, ActiveDays: 2, LongestStreak: 2, DistinctSongs: 3,
    FirstRecordDate: "2024-02-29", LatestRecordDate: "2024-11-04" } && report.HourCounts[1] == 2,
    "current month, streak, retained bounds and repeated hour");
AssertStats(Read(new("report", Year: 2024, Month: 2)).Report!.PeriodCounts[28] == 1
    && Read(new("report", Year: 2024)).Report is { PeriodCounts.Length: 12,
        MonthlyArtists: [{ Month: 2 }, { Month: 3 }, { Month: 11, Milliseconds: 600000 }] }, "leap day and monthly leaders");
var page = new StatsCommand("history", From: "2024-11-04", To: "2024-11-04", Limit: 1);
AssertStats(Read(page) is { Total: 3, HasMore: true, History: [{ Id: 8, MusicId: 45, SongIdAtPlay: 99, PlayedMs: 120000 }] }
    && Read(page with { Offset = 1 }) is { History: [{ Id: 7 }] }
    && Read(page with { Offset = 2 }) is { HasMore: false, History: [{ Id: 6, Title: "original" }] }
    && Read(new("history", MusicId: 6)) is { Total: 1, History: [{ Id: 4 }] }, "tie paging and retained metadata");
AssertStats(Read(new("unplayed")) is { Total: 1, Unplayed: [{ MusicId: 4, DurationMs: 120000, CueTrackNo: 3, BitDepth: null }] }
    && Read(new("unplayed", IncludeRemote: true, Offset: 2)) is { Total: 2, Unplayed: [], HasMore: false },
    "never played, missing versions and past-the-end count");
AssertStats(Read(new("unplayed", IncludeRemote: true, Genre: "%_", YearMin: 1999, YearMax: 1999)) is
    { Total: 1, Unplayed: [{ MusicId: 4 }] }, "literal wildcards and inclusive years");
AssertStats(Read(new("unplayed", OlderThanDays: 1)) is { Total: 3,
    Unplayed: [{ MusicId: 3 }, { MusicId: 4 }, { MusicId: 1, LastPlayedAtUtc: not null }] },
    "cleared history, version-specific strict cutoff and last-played order");
var profile = Read(new("audio-profile", IncludeRemote: true)).AudioProfile!;
AssertStats(profile is { TotalTracks: 5, LocalTracks: 4, RemoteTracks: 1, CueTracks: 1, FavoriteTracks: 1, TotalDurationSeconds: 600 }
    && profile.ByQualityTier.Select(b => b.Key).SequenceEqual(["cd_lossless","dsd","hi_res","lossy","other"])
    && profile.ByFormat[0] is { Key: "flac", TrackCount: 2 } && profile.ByChannels[0] is { Key: "stereo", TrackCount: 3 }
    && Read(new("audio-profile")).AudioProfile!.TotalTracks == 4, "quality tiers, unknown depth and track counts");

db.Execute("PRAGMA query_only=OFF");
db.Execute("""
    WITH RECURSIVE series(n) AS (SELECT 1 UNION ALL SELECT n+1 FROM series WHERE n<100000)
    INSERT INTO PlaybackHistory(MusicId,SongIdAtPlay,Title,Author,Album,DurationPlayedMs,TotalDurationMs,StartedAt)
    SELECT n+100,0,'song'||n,'artist'||n,'album',60000,60000,?+n FROM series
    """, now.AddHours(-1).Ticks);
db.Execute("PRAGMA query_only=ON");
foreach (StatsCommand command in new StatsCommand[] { new("summary"), new("report", Year: 2024), new("unplayed") })
{
    using var cancel = new CancellationTokenSource();
    raw.sqlite3_progress_handler(db.Handle, 4096, _ => { cancel.Cancel(); return 1; }, null);
    try
    {
        Read(command, cancel.Token);
        throw new InvalidOperationException("unobserved cancellation");
    }
    catch (OperationCanceledException) when (cancel.IsCancellationRequested) { }
    finally { raw.sqlite3_progress_handler(db.Handle, 0, null, null); }

    long started = Stopwatch.GetTimestamp();
    long before = GC.GetAllocatedBytesForCurrentThread();
    var result = Read(command);
    long bytes = GC.GetAllocatedBytesForCurrentThread() - before;
    AssertStats(result switch
    {
        { Summary: { TracksPlayedCount: 100005, TopSongs.Count: 10 } } => true,
        { Report: { PlayCount: 100008, TopSongs.Count: 5 } } => true,
        { Unplayed: [{ MusicId: 4 }] } => true,
        _ => false
    }, $"{command.Action} cancelled, then reused SQLite for 100k rows in {Stopwatch.GetElapsedTime(started).TotalMilliseconds:F1} ms, {bytes:N0} B managed");
}

// Only the common envelope is stubbed. The nested command, reply, SQL, and SQLite connection are production types.
namespace WinUIMusicPlayer.Services.Automation
{
    internal sealed record Query(string Command, StatsCommand? Stats);
    internal sealed record Registration(int Access);
    internal sealed record Reply(string Code, StatsResult? Stats);
}
