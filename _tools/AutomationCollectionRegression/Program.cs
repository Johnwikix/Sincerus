using SQLite;
using WinUIMusicPlayer.Services.Automation;
using static WinUIMusicPlayer.Services.Automation.AutomationCollectionReader;
using System.Diagnostics;
using System.Text;
using System.Text.Json;

var connection = new SQLiteAsyncConnection(":memory:");
var db = connection.GetConnection();
db.CreateTable<WinUIMusicPlayer.Model.PlayListMusic>();
db.Execute("CREATE INDEX IX_Playlist_EntryOrder ON PlayListMusic(PlayListId,[Order],Id)");
db.Execute("CREATE TABLE PlayList(Id INTEGER PRIMARY KEY, Name TEXT, SortOrder INTEGER, CreationOrigin INTEGER)");
db.Execute("CREATE TABLE M3u8ImportSource(PathKey TEXT PRIMARY KEY, PlaylistId INTEGER UNIQUE)");
db.Execute("""
    CREATE TABLE RemoteSyncPlaylistBinding(LocalId INTEGER, RemoteGuid TEXT, VerificationPending INTEGER,
        DeleteRequested INTEGER, Detached INTEGER, AccountKey TEXT, PRIMARY KEY(AccountKey, LocalId))
    """);
db.Execute("CREATE TABLE RemoteSyncSource(SourceId, AccountKey)");
db.Execute("CREATE TABLE RemoteSyncScope(SourceId, AccountKey)");
db.Execute("CREATE TABLE WebDavSource(Id INTEGER PRIMARY KEY, Kind INTEGER)");
db.Execute("""
    CREATE TABLE Song(Id INTEGER PRIMARY KEY, PreferredMusicId INTEGER, Title TEXT, Artist TEXT, Album TEXT,
                      IsFavorite INTEGER, FavoriteOrder INTEGER, MergedIntoSongId INTEGER)
    """);
db.Execute("""
    CREATE TABLE Music(Id INTEGER PRIMARY KEY, SongId INTEGER, Title TEXT, Author TEXT, Album TEXT, Duration INTEGER,
                       SourceId INTEGER, CueTrackNo INTEGER, Extension TEXT, SampleRate INTEGER, BitDepth INTEGER,
                       IsMissing INTEGER, IsDetached INTEGER, IsCueContainer INTEGER, CueMappingActive INTEGER,
                       Path TEXT, CuePath TEXT, StartSample INTEGER, EndSample INTEGER)
    """);
db.Execute("CREATE INDEX IX_Music_SongId ON Music(SongId)");
db.Execute("CREATE INDEX IX_Song_FavoriteOrder ON Song(FavoriteOrder) WHERE IsFavorite=1 AND MergedIntoSongId IS NULL");

void Check(bool condition, string name)
{
    if (!condition) throw new InvalidOperationException(name);
    Console.WriteLine("PASS " + name);
}

db.RunInTransaction(() =>
{
    db.Execute("INSERT INTO PlayList VALUES(1,'中文É_%',1,4),(2,'中文é_%',1,0),(3,'中文éX%',0,0)");
    db.Execute("INSERT INTO M3u8ImportSource VALUES('D:\\input.m3u8',1)");
    db.Execute("INSERT INTO RemoteSyncPlaylistBinding VALUES(1,'remote',1,0,0,'11/key'),(1,'detached',0,0,1,'9/old'),(2,'',0,1,0,'11/key')");
    db.Execute("INSERT INTO RemoteSyncSource VALUES(8,'key'),(9,'old')");
    db.Execute("INSERT INTO RemoteSyncScope VALUES(11,'key')");
    db.Execute("INSERT INTO WebDavSource VALUES(8,2),(9,1)");
    db.Execute("""
        INSERT INTO Song VALUES(1,11,'fallback','歌手','专辑',1,30,NULL),
        (2,22,'original','artist','album',1,30,NULL),(3,NULL,'local','artist','album',1,20,NULL),
        (4,NULL,'remote only','artist','album',1,10,NULL),(5,NULL,'no version','','',1,40,NULL),
        (6,NULL,'merged','','',1,50,1),(7,NULL,'invalid','','',1,60,NULL),(8,NULL,'not favorite','','',0,70,NULL)
        """);
    db.Execute("""
        INSERT INTO Music(Id,SongId,Title,SourceId,IsMissing,IsDetached,IsCueContainer,Path) VALUES
          (10,1,'original',0,0,0,0,'D:\old.flac'),(11,1,'中文É_%',0,0,0,0,'D:\new.flac'),
          (20,2,'local',0,0,0,0,'D:\local.flac'),(22,2,'remote',8,0,0,0,'8://remote'),
          (30,3,'missing',0,1,0,0,NULL),(31,3,NULL,NULL,0,NULL,NULL,'D:\album.flac'),
          (40,4,'remote only',8,0,0,0,'8://only'),(60,6,'merged',0,0,0,0,NULL),
          (70,7,'detached',0,0,1,0,NULL),(71,7,'container',0,0,0,1,NULL),(80,8,'not favorite',0,0,0,0,NULL)
        """);
    db.Execute(@"UPDATE Music SET CueTrackNo=2,CueMappingActive=1,StartSample=102900,EndSample=132300,
                 SampleRate=44100,BitDepth=16,CuePath='D:\album.cue',Extension='.FLAC' WHERE Id=31");
    db.Execute("""
        INSERT INTO PlayListMusic(Id,PlayListId,MusicId,SongId,RequestedMusicId,[Order]) VALUES
        (101,1,10,1,NULL,9),(102,1,10,1,10,9),(103,1,31,3,31,8),(104,1,30,3,30,7),(105,1,10,1,99,6)
        """);
    db.Execute("""
        UPDATE PlayListMusic SET M3u8Path='D:\album.flac',M3u8ExtInfo='1,原始标题',M3u8Cue='2|album.cue',
               M3u8CueStart='2.333333333',M3u8CueStop='3.000000' WHERE Id=103
        """);

});

if (args is ["--verify-publish", var path])
{
    // sqlite-net caches mappings by full type name. Do not mix source-linked and published types in one run.
    db.Execute("UPDATE Music SET EndSample=100000 WHERE Id=31");
    db.Execute("INSERT INTO PlayListMusic(Id,PlayListId,MusicId,SongId,RequestedMusicId,[Order]) VALUES(106,1,10,1,10,9)");
    await PublishedQueries.VerifyAsync(path, connection);
    await connection.CloseAsync();
    return;
}

db.RunInTransaction(() =>
{
    var list = ListPlaylists(db, new("list", Search: "中文é_%", Limit: 1), false, default);
    Check(list is { TotalPlaylists: 2, HasMore: true, Playlists: [{ Id: 1, SongCount: 5, M3u8SourcePath: null,
        RemoteBindings: [{ SourceId: 8, RemoteGuid: "remote", VerificationPending: true }] }] }, "playlist search, scope, counts and tier-1 redaction");
    Check(ListPlaylists(db, new("list", Offset: 2), true, default) is
        { TotalPlaylists: 3, HasMore: false, Playlists: [{ Id: 2, RemoteBindings: [{ IsPendingCreate: true, DeleteRequested: true }] }] },
        "playlist stable tie order and paged binding");
    var page = GetPlaylist(db, new("get", 1), true, default);
    Check(page is { Playlist.M3u8SourcePath: @"D:\input.m3u8", TotalTracks: 5, Tracks: [
        { MusicId: 10, ResolvedMusicId: 11, Title: "中文É_%" },
        { MusicId: 10, RequestedMusicId: 10, ResolvedMusicId: 10 },
        { ResolvedMusicId: 31, IsUnavailable: false, M3u8Path: not null },
        { IsUnavailable: true, ResolvedMusicId: null }, { IsUnavailable: true, ResolvedMusicId: null }] },
        "original ID, preferred version, pin, matching range, missing and deleted versions");
    string json = JsonSerializer.Serialize(page, RegressionJson.Default.PlaylistResult);
    using var payload = JsonDocument.Parse(json);
    var tracks = payload.RootElement.GetProperty("tracks");
    Check(tracks[0].GetProperty("resolvedMusicId").GetInt32() == 11 && !tracks[3].TryGetProperty("resolvedMusicId", out _),
        "wire exposes resolvedMusicId only for available tracks");
    db.Execute("UPDATE Music SET StartSample=44100 WHERE Id=31");
    Check(GetPlaylist(db, new("get", 1, Offset: 2, Limit: 1), false, default) is
        { HasMore: true, Tracks: [{ Position: 2, Title: "原始标题", M3u8Path: null, IsUnavailable: true, ResolvedMusicId: null }] },
        "rescan invalidates imported range");
    Check(ListPlaylists(db, new("list", Search: "not present"), true, default) is
        { Playlists.Count: 0, TotalPlaylists: 0, HasMore: false }, "empty playlist search");
    var output = new StringBuilder();
    var result = WriteEntries(db, 1, "test", output, default);
    var text = output.ToString();
    Check(result == (3, 2) && text.IndexOf(@"D:\new.flac", StringComparison.Ordinal) < text.IndexOf(@"D:\old.flac", StringComparison.Ordinal)
        && text.Contains(@"D:\new.flac") && text.Contains("""
        #EXTINF:1,原始标题
        #OSP-CUE:2|album.cue
        #EXTVLCOPT:start-time=2.333333333
        #EXTVLCOPT:stop-time=3.000000
        D:\album.flac
        """), "export preferred, pinned and original M3U8 range");
    db.Execute("UPDATE Music SET StartSample=102900,EndSample=100000 WHERE Id=31");
    Check(GetPlaylist(db, new("get", 1, Offset: 2, Limit: 1), true, default).Tracks![0].IsUnavailable, "stop-only CUE drift");
    db.Execute("UPDATE Music SET EndSample=132300 WHERE Id=31");
    db.Execute("UPDATE PlayListMusic SET M3u8CueStop='not-a-time' WHERE Id=103");
    var malformed = new StringBuilder();
    Check(GetPlaylist(db, new("get", 1, Offset: 2, Limit: 1), false, default).Tracks is
        [{ IsUnavailable: true, ResolvedMusicId: null, M3u8Path: null }] &&
        WriteEntries(db, 1, "test", malformed, default) == (3, 2) &&
        malformed.ToString().Contains("#EXTVLCOPT:stop-time=not-a-time"),
        "invalid imported CUE boundary is unavailable and retained verbatim");
    db.Execute("UPDATE PlayListMusic SET M3u8CueStop='3.000000' WHERE Id=103");
    db.Execute("UPDATE Music SET CueMappingActive=0 WHERE Id=31");
    Check(GetPlaylist(db, new("get", 1, Offset: 2, Limit: 1), true, default).Tracks is
        [{ IsUnavailable: true, ResolvedMusicId: null }], "inactive CUE with matching range");
    db.Execute("UPDATE Music SET CueMappingActive=1 WHERE Id=31");
    Check(GetPlaylist(db, new("get", 1, Offset: int.MaxValue), true, default) is
        { Tracks.Count: 0, TotalTracks: 5, HasMore: false }, "out-of-range offset");
    Check(ListFavorites(db, new("list"), default) is { Total: 3, Items: [
        { MusicId: 11, Artist: "歌手" }, { MusicId: 20 }, { MusicId: 31, Title: "local", Format: "flac", CueTrackNo: 2 }] },
        "local favorites use visible representatives with metadata fallbacks");
    Check(ListFavorites(db, new("list", IncludeRemote: true, Offset: 1, Limit: 1), default) is
        { Total: 4, HasMore: true, Items: [{ MusicId: 22, SourceId: 8, Position: 1 }] }, "remote preferred, order and pagination");
    Check(ListFavorites(db, new("list", Search: "中文é_%"), default) is { Total: 1, Items: [{ MusicId: 11 }] } &&
        ListFavorites(db, new("list", Search: "original"), default).Total == 0 &&
        ListFavorites(db, new("list", Search: "专辑"), default).Total == 1, "literal Unicode representative-only search");
    db.Execute("INSERT INTO PlayListMusic(Id,PlayListId,MusicId,SongId,RequestedMusicId,[Order]) VALUES(106,1,10,1,10,9)");
    Check(GetPlaylist(db, new("get", 1, Offset: 1, Limit: 2), false, default) is
        { TotalTracks: 6, Tracks: [{ EntryId: 102, ResolvedMusicId: 10 }, { EntryId: 106, ResolvedMusicId: 10 }] },
        "preserve repeated occurrences with the same order, song and fixed ID");
    db.Execute("UPDATE Music SET Author=? WHERE Id=11", new string('歌', 512) + "Δ");
    Check(ListFavorites(db, new("list", Search: "歌δ"), default) is { Total: 1, Items: [{ MusicId: 11 }] },
        "long representative fields preserve Unicode case folding");
    db.Execute("UPDATE Music SET IsMissing=1 WHERE Id=11");
    Check(ListFavorites(db, new("list", Limit: 1), default).Items![0].MusicId == 11 &&
        GetPlaylist(db, new("get", 1, Limit: 1), false, default).Tracks![0].ResolvedMusicId == 10,
        "preserve distinct favorite and playlist policies for missing preferred version");
});

db.RunInTransaction(() =>
{
    db.Execute("DELETE FROM PlayListMusic");
    db.Execute("DELETE FROM PlayList");
    db.Execute("DELETE FROM Song");
    db.Execute("DELETE FROM Music");
    db.Execute("""
        WITH RECURSIVE seq(n) AS (SELECT 1 UNION ALL SELECT n+1 FROM seq WHERE n<50000)
        INSERT INTO Song(Id,Title,IsFavorite,FavoriteOrder) SELECT n,'中文É'||n,1,50001-n FROM seq
        """);
    db.Execute("INSERT INTO PlayList SELECT Id,Title,Id,0 FROM Song");
    db.Execute("INSERT INTO Music(Id,SongId,Title,Author,Album,SourceId,IsMissing) SELECT Id,Id,Title,'歌手','专辑',0,0 FROM Song");
    db.Execute("INSERT INTO Music(Id,SongId,Title,SourceId,IsMissing) SELECT Id+50000,Id,'missing',0,1 FROM Song");
    db.Execute("INSERT INTO PlayListMusic(Id,PlayListId,MusicId,SongId,[Order]) SELECT Id,1,Id,Id,FavoriteOrder FROM Song");
});

void Measure(string name, Func<bool> run)
{
    if (!run()) throw new InvalidOperationException(name);
    long before = GC.GetAllocatedBytesForCurrentThread();
    var started = Stopwatch.GetTimestamp();
    bool valid = run();
    long bytes = GC.GetAllocatedBytesForCurrentThread() - before;
    double elapsed = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
    Check(valid && bytes < 1024 * 1024, $"{name} allocated={bytes:N0} bytes elapsed={elapsed:F1} ms");
}

db.RunInTransaction(() =>
{
    Measure("50k playlist first", () => GetPlaylist(db, new("get", 1, Limit: 1), false, default) is
        { TotalTracks: 50000, HasMore: true, Tracks: [{ EntryId: 1, ResolvedMusicId: 1 }] });
    Measure("50k playlist deep", () => GetPlaylist(db, new("get", 1, Offset: 49999, Limit: 1), false, default) is
        { TotalTracks: 50000, HasMore: false, Tracks: [{ EntryId: 50000, Position: 49999 }] });
    Measure("50k playlist list", () => ListPlaylists(db, new("list", Limit: 1), false, default) is
        { TotalPlaylists: 50000, Playlists: [{ Id: 1, SongCount: 50000 }] });
    Measure("50k playlist search", () => ListPlaylists(db, new("list", Search: "中文é", Offset: 49999, Limit: 1), false, default) is
        { TotalPlaylists: 50000, Playlists: [{ Id: 50000 }] });
    Measure("50k favorites first", () => ListFavorites(db, new("list", Limit: 1), default) is
        { Total: 50000, HasMore: true, Items: [{ MusicId: 1 }] });
    Measure("50k favorites deep", () => ListFavorites(db, new("list", Offset: 49999, Limit: 1), default) is
        { Total: 50000, HasMore: false, Items: [{ MusicId: 50000, Position: 49999 }] });
    Measure("50k favorites search", () => ListFavorites(db, new("list", Search: "专辑", Offset: 49999, Limit: 1), default) is
        { Total: 50000, HasMore: false, Items: [{ MusicId: 50000 }] });
    Measure("50k favorites full page", () => ListFavorites(db, new("list", Offset: 49500, Limit: 500), default) is
        { Total: 50000, HasMore: false, Items.Count: 500 });
    var statements = new List<string>();
    db.Tracer = statements.Add;
    db.Trace = true;
    try
    {
        var tracks = GetPlaylist(db, new("get", 1, Offset: 49500, Limit: 500), false, default);
        Check(tracks is { Tracks.Count: 500, HasMore: false } && statements.Count == 3,
            "500-entry final playlist page uses three statements");
        statements.Clear();
        ListFavorites(db, new("list", Offset: 49500, Limit: 500), default);
        Check(statements.Count == 3, "500-entry final favorite page uses three statements");
    }
    finally
    {
        db.Trace = false;
        db.Tracer = null;
    }

    void RejectPartial(string sql, Action action, string name)
    {
        using var interrupt = new StatementInterruption(db, sql);
        try
        {
            action();
            throw new InvalidOperationException(name + " returned a partial result");
        }
        catch (InvalidDataException ex) when (ex.Message == "storage_error" && interrupt.Triggered)
        {
            Check(true, name);
        }
    }

    var partial = new StringBuilder();
    RejectPartial("SELECT p.Id AS EntryId", () => WriteEntries(db, 1, "test", partial, default), "interrupted export");
    Check(partial.Length > 256, "interruption occurs after some entries have been exported");
    RejectPartial("SELECT p.Id AS EntryId", () => GetPlaylist(db, new("get", 1, Limit: 500), false, default),
        "interrupted playlist page");
    RejectPartial("SELECT Id FROM PlayList", () => ListPlaylists(db, new("list", Limit: 500), false, default),
        "interrupted playlist list");
    RejectPartial("SELECT s.Id FROM Song", () => ListFavorites(db, new("list", Limit: 500), default),
        "interrupted favorites page");

    using (var countCancellation = new CancellationTokenSource())
    using (var cancelCount = new StatementInterruption(db, "SELECT COUNT(*) FROM PlayListMusic", countCancellation))
    {
        var content = new StringBuilder();
        try
        {
            WriteEntries(db, 1, "test", content, countCancellation.Token);
            throw new InvalidOperationException("Export did not observe cancellation while counting");
        }
        catch (OperationCanceledException) when (countCancellation.IsCancellationRequested)
        {
            Check(content.Length == 0, "cancel export while counting entries");
        }
    }

    using var cancellation = new CancellationTokenSource();
    SQLitePCL.raw.sqlite3_progress_handler(db.Handle, 4096, static state =>
    {
        ((CancellationTokenSource)state).Cancel();
        return 0;
    }, cancellation);
    try
    {
        ListFavorites(db, new("list", Search: "专辑"), cancellation.Token);
        throw new InvalidOperationException("cancellation was not observed");
    }
    catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
    {
        Check(db.ExecuteScalar<int>("SELECT COUNT(*) FROM Song") == 50000, "cancel search and reuse connection");
    }
    finally
    {
        SQLitePCL.raw.sqlite3_progress_handler(db.Handle, 0, null, null);
    }
});

await connection.CloseAsync();
