using System.Diagnostics;
using System.Reflection;
using Microsoft.Extensions.Logging.Abstractions;
using SQLite;
using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.Services;
using WinUIMusicPlayer.Services.LastFm;
using WinUIMusicPlayer.Services.Online;
using WinUIMusicPlayer.Services.RemoteSources;
using WinUIMusicPlayer.State;
using WinUIMusicPlayer.ViewModel;
using Product = WinUIMusicPlayer.App;

internal sealed partial class TestApp
{
    private static readonly OfflineServices Host = new();
    private static AppState State { get; set; } = null!;
    private static AppViewModel MainModel { get; set; } = null!;
    private static MusicDatabaseService Database { get; set; } = null!;
    private static SQLiteAsyncConnection Store { get; set; } = null!;
    private static MusicActionUiService Actions { get; set; } = null!;
    private static MusicStateIndex Hearts { get; set; } = null!;
    private static PlaylistPicker Picker { get; set; } = null!;
    private static readonly WebDavSource SourceA = new() { Kind = RemoteSourceKind.Plugin, Name = "声音档案馆", ProviderId = "fixture" };
    private static readonly WebDavSource SourceB = new() { Kind = RemoteSourceKind.Plugin, Name = "模拟声场", ProviderId = "fixture" };
    private static readonly string LibraryRoot = Path.Combine(AppContext.BaseDirectory, "isolated-library-" + FixtureId());

    private static async Task InitializeLibraryAsync()
    {
        typeof(Product).GetProperty("Services")!.SetValue(null, Host);
        Host.Add(new ApplicationFontService());
        var lifecycle = Host.Add(new AppLifecycle());
        lifecycle.TransitionTo(AppPhase.Initializing);
        var tasks = Host.Add(new ApplicationTasks(lifecycle));
        Check(AppSettings.ArtistSplitSymbols.Length > 0, "sorting keys need no package storage");
        string coverRoot = Directory.CreateDirectory(Path.Combine(LibraryRoot, "covers")).FullName;
        var revision = typeof(AppSettings).GetProperty("CacheRevision", BindingFlags.Static | BindingFlags.NonPublic)!
            .GetGetMethod(true)!.CreateDelegate<Func<long>>();
        long before = revision();
        AppSettings.MusicCoverCache = coverRoot;
        AppSettings.MusicCoverCache = coverRoot.ToUpperInvariant();
        Check(AppSettings.MusicCoverCache == coverRoot && revision() == before + 1,
            "explicit cache path without package storage, same path is revision-neutral");
        AppData.SystemLanguage = System.Globalization.CultureInfo.CurrentUICulture.TwoLetterISOLanguageName;
        if (IsMatrix)
        {
            var playback = Host.Add((PlaybackCoordinator)System.Runtime.CompilerServices.RuntimeHelpers
                .GetUninitializedObject(typeof(PlaybackCoordinator)));
            Set(playback, "_disposed", true);
        }
        Host.Add(OpenTestSettings()); // Never use the application preference store.
        State = Host.Add(new AppState(lifecycle));
        State.Preferences.MusicCoverCache = coverRoot;
        Database = Host.Add(new MusicDatabaseService(NullLogger<MusicDatabaseService>.Instance, new(), tasks, new()));
        var queries = Host.Add(new LibraryQueries(State.Library));
        var projections = Host.Add(new LibraryProjectionService(State, queries, NullLogger<LibraryProjectionService>.Instance));
        Host.Add(new LibraryBrowseCoordinator(State, queries, projections));
        Actions = CreateActions(lifecycle, tasks);
        MainModel = Host.Add(new AppViewModel(Database, null!, NullLogger<AppViewModel>.Instance,
            new(Database, NullLogger<UsbDeviceService>.Instance), new(NullLogger<LicenseService>.Instance),
            lifecycle, State, queries, new(State, null!, NullLogger<PlaybackProgressService>.Instance), projections, Actions,
            Host.Add(new DownloadLinkService(Database, tasks, NullLogger<DownloadLinkService>.Instance))));
        Set(Database, "AppViewModel", MainModel);
        Log("Opening private library with published migration");
        Store = await OpenFixtureAsync(Database);
        if (Scenario == "routes") await InstallRouteFixturesAsync();
        else if (Scenario == "layout" || IsMatrix) await InstallLayoutFixtureAsync();
        else RegisterCatalog();
        // No external media transport. The route scenario registers only self-contained local fixtures.
        var catalog = Host.Add(new WebDavLibraryService(Database, null!, new(),
            NullLogger<WebDavLibraryService>.Instance, MusicSourceProviderRegistry.Default));
        Host.Add(new OnlineDiscoveryService(Database, catalog, null!, NullLogger<OnlineDiscoveryService>.Instance));
        var recordings = typeof(Product).Assembly.GetType("WinUIMusicPlayer.Services.LocalRecordingResolver", true)!;
        Host.Add((ILocalRecordingResolver)recordings.GetConstructors(InstanceMembers).Single()
            .Invoke([Actions.Projection, MainModel, catalog]));
        if (Scenario != "shell")
            lifecycle.TransitionTo(AppPhase.Ready);
        ((LibraryBrowseCoordinator)Host.GetService(typeof(LibraryBrowseCoordinator))!).Start();
    }

    private static MusicActionUiService CreateActions(AppLifecycle lifecycle, ApplicationTasks tasks)
    {
        // Internal writes are exercised through the released UI service, never via test SQL.
        // Supply no network client or account, and never call the Last.fm sign-in/start paths.
        const BindingFlags flags = BindingFlags.Static | BindingFlags.NonPublic;
        var store = typeof(Product).Assembly.GetType("WinUIMusicPlayer.Services.RemoteSyncStore", true)!;
        var edit = store.GetMethod("RecordFavoriteEdit", flags)!.CreateDelegate<Action<SQLiteConnection, int, bool>>();
        var add = store.GetMethod("RecordFavoriteAdds", flags)!.CreateDelegate<Action<SQLiteConnection, IReadOnlyList<int>>>();
        var favorites = new LastFmFavoriteStore(() => Store, observeLocalEdit: (db, row) => edit(db, row.MusicId, row.Loved),
            observeLocalBatch: (db, rows) => add(db, rows.Select(row => row.MusicId).ToArray()));
        var lastFm = Host.Add(new LastFmService(null!, null!, favorites));
        object Service(string name, params object[] arguments)
        {
            var type = typeof(Product).Assembly.GetType("WinUIMusicPlayer.Services." + name, true)!;
            return type.GetConstructors(InstanceMembers).Single().Invoke(arguments);
        }
        var resolver = Host.Add(new MusicIdentityResolver(Database));
        Hearts = Host.Add(new MusicStateIndex());
        Picker = Host.Add(new PlaylistPicker(Database));
        var projection = Host.Add(new MusicActionProjection(resolver, Hearts, Database, tasks));
        var actions = Service("MusicActionService", tasks, resolver, new OnlineTrackMaterializer(Database),
            Service("FavoriteService", Database, lastFm), Service("PlaylistService", Database),
            Service("MusicActionPublisher", Database, Hearts));
        return Host.Add((MusicActionUiService)Service("MusicActionUiService", actions, projection, Picker, lifecycle));
    }

    // Use the same entry and schema callback as the publish gate, avoiding the production user's paths.
    private static async Task<SQLiteAsyncConnection> OpenFixtureAsync(MusicDatabaseService database)
    {
        string root = Directory.CreateDirectory(LibraryRoot).FullName;
        var migration = typeof(Product).Assembly.GetType("WinUIMusicPlayer.Services.LibraryDatabaseMigration", true)!;
        var open = migration.GetMethods(BindingFlags.Static | BindingFlags.NonPublic)
            .Single(m => m.Name == "OpenAsync" && m.GetParameters()[2].ParameterType == typeof(Action<string>));
        var schema = typeof(MusicDatabaseService).GetMethod("InitializeSchemaAsync", InstanceMembers)!
            .CreateDelegate(open.GetParameters()[3].ParameterType, database);
        var store = await (Task<SQLiteAsyncConnection>)open.Invoke(null,
            [null, root, (Action<string>)(_ => throw new InvalidOperationException("Unexpected backup")), schema, null, null, null])!;
        Set(database, "_dbConnection", store);
        var ready = (TaskCompletionSource)typeof(MusicDatabaseService).GetField("_initializedTcs", InstanceMembers)!.GetValue(database)!;
        ready.TrySetResult();
        return store;
    }

    private static void RegisterCatalog()
    {
        var descriptor = new MusicSourceProviderDescriptor("fixture", false, MusicSourceProviderStatus.Ready, "1.0", "", "",
            SourceCatalogMode.OnDemand, new Dictionary<string, string>(), new Dictionary<string, string>(),
            new(false, false, [], false, []), new(OnDemand: new(SearchTracks: true, SearchAlbums: true, SearchArtists: true, LiveStreams: true)), [])
        {
            SchemaVersion = WinUIMusicPlayer.Services.SourcePlugins.SourcePluginManifestValidator.SupportedSchemaVersion
        };
        SourceA.ApprovedPermissionsHash = descriptor.PermissionsHash;
        SourceB.ApprovedPermissionsHash = descriptor.PermissionsHash;
        var registry = MusicSourceProviderRegistry.Default;
        var replace = registry.GetType().GetMethod("ReplacePlugins", InstanceMembers)!;
        var providers = typeof(Dictionary<,>).MakeGenericType(replace.GetParameters()[1].ParameterType.GenericTypeArguments);
        replace.Invoke(registry, [new[] { descriptor }, Activator.CreateInstance(providers), new HashSet<string> { "fixture" }]);
    }

    private static async Task PopulateLibraryAsync()
    {
        var insert = typeof(MusicDatabaseService).GetMethod("InsertOnDemandVersion", BindingFlags.Static | BindingFlags.NonPublic)!
            .CreateDelegate<Func<SQLiteConnection, WebDavSource, Music, OnlineTrackPayload, bool, SongRecord?, Music>>();
        await Store.RunInTransactionAsync(db =>
        {
            if (!IsMatrix)
            {
                db.Insert(SourceA);
                db.Insert(SourceB);
            }
            // Match P0's 10,000 hearts and alternating discovery hits. The first 100 online records
            // cover all 200 candidate rows. The remaining records are local and never opened.
            for (int i = 1; i <= 100; i++)
            {
                db.Insert(new PlayList { Name = $"夹具歌单 {i}" });
                var song = Track(i * 2);
                var online = new Music
                {
                    SourceId = SourceA.Id, Title = song.Title, Author = "林野录音室", Album = "初夏的声音",
                    OnlineTrack = new(SourceA.Id, SourceA.ProviderId, $"local{i * 2}")
                };
                insert(db, SourceA, online, online.OnlineTrack!, true, null);
            }
            for (int i = 101; i <= 10_000; i++)
            {
                var row = new SongRecord { Title = $"夹具 {i}", IsFavorite = true, FavoriteOrder = i };
                db.Insert(row);
                db.Insert(new Music
                {
                    SongId = row.Id, Title = row.Title, Author = "林野录音室", Album = "本地录音",
                    CueTrackNo = i == 101 ? 2 : 0, CuePath = i == 101 ? Path.Combine(LibraryRoot, "fixture.cue") : "",
                    Path = Path.Combine(LibraryRoot, $"{i}.wav"), Extension = "wav", IsFavorite = true, Order = i
                });
            }
        });
        Set(Database, "_librarySnapshotRequired", true);
        await (Task)Invoke(Database, "PublishLibraryChangesCoreAsync", CancellationToken.None, true, true, null)!;
        await UntilAsync(() => MainModel.FavoriteSongs.Count == 10_000, "Initial library publication");
        Check(MainModel.AllPlayList.Count == 100 && MainModel.SongsSource.Count == 10_000,
            "SQLite fixture: 10,000 favorites and 100 playlists in published AppViewModel");
    }

    private static async Task UntilAsync(Func<bool> ready, string action)
    {
        long start = Stopwatch.GetTimestamp();
        while (!ready())
        {
            if (Stopwatch.GetElapsedTime(start).TotalSeconds > 15)
                throw new TimeoutException(action);
            await Task.Delay(15);
        }
    }

    private static async Task CloseLibraryAsync()
    {
        if (Host.GetService(typeof(ApplicationTasks)) is ApplicationTasks tasks)
            await tasks.DrainCommittedAsync();
        if (Host.GetService(typeof(LibraryProjectionService)) is LibraryProjectionService projections)
            await projections.StopAsync();
        (Host.GetService(typeof(OnlineDiscoveryService)) as OnlineDiscoveryService)?.Dispose();
        if (Host.GetService(typeof(WebDavLibraryService)) is WebDavLibraryService library)
            await library.StopAsync();
        if (_plugins is not null) await _plugins.ShutdownAsync();
        if (Store is not null) await Store.CloseAsync();
    }
}
