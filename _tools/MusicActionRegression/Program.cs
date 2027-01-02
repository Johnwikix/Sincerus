using SQLite;
using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.Services;
using WinUIMusicPlayer.Services.LastFm;
using WinUIMusicPlayer.Services.Online;
using WinUIMusicPlayer.Services.RemoteSources;

var root = Directory.CreateTempSubdirectory("music-actions-");
string? player = args is ["--player", var path] ? Path.GetFullPath(path) : null;
// IpcConstants snapshots the scope once per process. Every child inherits the
// same private namespace, with one player at a time and a fresh mutex per run.
string? previousScope = Environment.GetEnvironmentVariable("ORIGINALSOUND_IPC_SCOPE");
if (player is not null) Environment.SetEnvironmentVariable("ORIGINALSOUND_IPC_SCOPE", "m09-" + Guid.NewGuid().ToString("N"));
try
{
    var db = await LibraryDatabaseMigration.OpenAsync(null, root.FullName, Fixture.InitializeAsync, _ => { });
    try
    {
        using var api = new LastFmApiClient(new HttpClient(new OfflineServer()), new Uri("https://offline.invalid/"));
        var test = new Fixture(db, api, root.FullName);
        await test.LastFm.StartAsync();
        try { await test.RunAsync(player is not null); }
        finally { await test.LastFm.StopAsync(); }
    }
    finally
    {
        await db.CloseAsync();
    }

    var reopened = await LibraryDatabaseMigration.OpenAsync(null, root.FullName, Fixture.InitializeAsync,
        _ => throw new InvalidOperationException("Same-version reopen made a backup"));
    try
    {
        Fixture.Check(await reopened.ExecuteScalarAsync<int>(
            "SELECT COUNT(*) FROM RemoteTrack r JOIN PlayListMusic p ON p.MusicId=r.MusicId JOIN PlayList l ON l.Id=p.PlayListId WHERE Href='rollback' AND l.Name='Retry'") == 1,
            "M05 reopen retained one member after rollback and retry");
        if (player is not null) await Fixture.CheckReplayAsync(reopened, player);
        await Fixture.CheckMatrixReopenAsync(reopened, root.FullName, player);
    }
    finally
    {
        await reopened.CloseAsync();
    }
}
finally
{
    if (player is not null) Environment.SetEnvironmentVariable("ORIGINALSOUND_IPC_SCOPE", previousScope);
    root.Delete(recursive: true);
}

internal sealed partial class Fixture
{
    private readonly SQLiteAsyncConnection db;
    private readonly MusicDatabaseService library;
    private readonly MusicActionService actions;
    private readonly OfflinePublisher publication = new();
    private readonly LastFmApiClient api;
    private readonly string directory;
    private readonly LastFmFavoriteStore favorites;
    private readonly WebDavSource a = new() { Kind = RemoteSourceKind.Plugin, Name = "A", ProviderId = "fixture" };
    private readonly WebDavSource b = new() { Kind = RemoteSourceKind.Plugin, Name = "B", ProviderId = "fixture" };
    internal LastFmService LastFm { get; }

    internal Fixture(SQLiteAsyncConnection database, LastFmApiClient api, string directory)
    {
        a.ApprovedPermissionsHash = b.ApprovedPermissionsHash = IdentityDescriptor.PermissionsHash;
        db = database;
        library = new(db);
        this.api = api;
        this.directory = directory;
        favorites = new(() => db, observeLocalEdit: static (tx, change) =>
            RemoteSyncStore.RecordFavoriteEdit(tx, change.MusicId, change.Loved),
            observeLocalBatch: static (tx, batch) =>
                RemoteSyncStore.RecordFavoriteAdds(tx, batch.Select(change => change.MusicId).ToArray()));
        LastFm = new(api, new LastFmStore(new LocalVault(), Path.Combine(directory, "account.json")), favorites);
        actions = new MusicActionService(new(new AppLifecycle()), new MusicIdentityResolver(library),
            new OnlineTrackMaterializer(library),
            new(library, LastFm), new PlaylistService(library), publication);
    }

    internal static async Task InitializeAsync(SQLiteAsyncConnection sql, bool upgrading)
    {
        await sql.CreateTableAsync<Music>();
        await sql.CreateTableAsync<MusicLyrics>();
        await sql.CreateTableAsync<PlayList>();
        await sql.CreateTableAsync<PlayListMusic>();
        await sql.CreateTableAsync<WebDavSource>();
        await sql.CreateTableAsync<RemoteTrack>();
        await sql.ExecuteAsync("CREATE UNIQUE INDEX IF NOT EXISTS IX_RemoteTrack_Resource ON RemoteTrack(SourceId, Href COLLATE BINARY)");
        await sql.CreateTableAsync<PinnedRadioStation>();
        var service = new MusicDatabaseService(sql);
        await service.Versions.InitializeAsync();
        await service.Lyrics.InitializeAsync();
        await FavoriteLocatorSchema.InitializeAsync(sql);
        await RemoteSyncStore.InitializeAsync(sql, upgrading);
    }

    internal static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
        Console.WriteLine($"PASS {message}");
    }

    private static MusicActionTarget Target(WebDavSource source, string id, string title, bool live = false) =>
        new(Online: new(source.Id, source.EffectiveProviderId, live ? "radio" : "track", id),
            Stamp: MusicIdentityResolver.CaptureStamp(source),
            Track: new(title, "Artist", "Album", "", "", 180000));

    private static OnDemandItem Item(string id, string title, bool live = false) =>
        new(id, live ? "radio" : "track", title, "", "", true, live, "Artist", "Album", DurationMs: 180000);

    private static Music Track(WebDavSource source, string id, string title) =>
        OnlineTrackProjection.ToEphemeralMusic(source, Item(id, title));

    private static Music Local(string name, int cue = 0) => new()
    {
        Title = name, Author = "Artist", Album = "Album", Path = name + ".flac",
        Duration = TimeSpan.FromMinutes(3), CueTrackNo = cue, CuePath = cue > 0 ? "disc.cue" : ""
    };

    private async Task<Music> AddLocalAsync(Music row)
    {
        await db.RunInTransactionAsync(tx =>
        {
            tx.Insert(row);
            MusicMetadataStorage.AttachSong(tx, row);
        });
        return row;
    }

    private Task<int> RevisionAsync() => db.ExecuteScalarAsync<int>(
        "SELECT LibraryRevision FROM RemoteSyncConfiguration WHERE Id=1");

    private Task<int> PlaylistAsync(string name) => library.InsertPlayList(new PlayList { Name = name });
    private Task<List<PlayListMusic>> MembersAsync(int id) => db.QueryAsync<PlayListMusic>(
        "SELECT * FROM PlayListMusic WHERE PlayListId=? ORDER BY [Order] DESC, Id", id);

    internal async Task RunAsync(bool replay)
    {
        await library.Lyrics.InitializeAsync();
        await db.InsertAllAsync(new[] { a, b });
        RegisterIdentityFixture();
        await IdentityChecksAsync();
        await IdentitiesAsync();
        await VersionsAsync();
        await ConcurrentActionsAsync();
        await PlaylistOrderAsync();
        await FailuresAsync();
        await NewPlaylistChecksAsync();
        await SyncAsync();
        await CoordinatorChecksAsync();
        if (replay) await SaveReplayTrackAsync();
        await QueueAsync();
        await OfflineAsync();
        await MeasureAsync();
        await SaveMatrixAsync();
    }
}
