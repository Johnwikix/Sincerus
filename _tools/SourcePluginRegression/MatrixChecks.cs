using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.Services;
using WinUIMusicPlayer.Services.Online;
using WinUIMusicPlayer.Services.RemoteSources;
using WinUIMusicPlayer.Services.SourcePlugins;
using WinUIMusicPlayer.Services.WebDav;
using WinUIMusicPlayer.ViewModel.Pages;

namespace SourcePluginRegression;

internal static class MatrixChecks
{
    private static void Check(bool ok, string message)
    {
        if (!ok) throw new InvalidOperationException(message);
        Console.WriteLine("PASS " + message);
    }

    internal static async Task RunAsync(string root)
    {
        var registry = MusicSourceProviderRegistry.Default;
        try
        {
            await AlbumAccessAsync(root, exported: true);
            await AlbumAccessAsync(root, exported: false);
            foreach (string name in DiscoveryMatrix.Cases)
            {
                using var test = new DiscoveryMatrix(root, name);
                test.Install(registry);
                var source = test.CreateSource(1);
                var db = new MusicDatabaseService();
                db.Sources.Add(1, source);
                db.Sources.Add(2, test.CreateSource(2));
                var library = new WebDavLibraryService(db, registry);
                using var service = new OnlineDiscoveryService(db, library, null!, NullLogger<OnlineDiscoveryService>.Instance);
                using var session = new DiscoverDataSession(service);
                session.StartVisit(1);
                var layout = test.Provider.Descriptor.Layout as DiscoverLayout;
                bool absent = name is "legacy" or "no-ui";
                Check(absent ? layout is null : layout is { IsValid: true } &&
                    layout.Pages.ContainsKey("home") && layout.Pages.ContainsKey("search") == (name != "bad"),
                    $"D06 {name} admitted correct pages without changing data access");

                IReadOnlyList<OnDemandItem> rows;
                if (name == "aggregate")
                {
                    var groups = await session.SearchFederatedAsync("声景", "track", 8, default);
                    Check(groups.Count == 2 && groups.All(g => g.Items.Count == 4), "D06 separate aggregate participants");
                    rows = groups.Single(g => g.Source.Id == 1).Items;
                }
                else rows = (await session.SearchSingleSourceAsync(1, "声景")).Items;
                Check(rows.Select(r => r.Id).SequenceEqual(["same", "station", "artist2", "same"]) &&
                    rows[1].IsLiveStream && !rows[2].IsPlayable && rows[3].ExtraMetaJson == test.Metadata,
                    $"D06 {name} same host identity and selection order at the plugin boundary");
                if (name == "active")
                {
                    Settings(source, db.Sources[2]);
                    Authority(service, library, source, db.Sources[2]);
                    await InvalidAsync(session);
                }
                if (name == "flat") await FlatRootAsync(session, source);
            }
        }
        finally { registry.ReplacePlugins([], new Dictionary<string, IMusicSourceProvider>(), new HashSet<string>()); }
    }

    private sealed class Diagnostics : ILogger
    {
        internal readonly List<string> Warnings = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel level) => level >= LogLevel.Warning;
        public void Log<TState>(LogLevel level, EventId id, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (IsEnabled(level)) Warnings.Add(formatter(state, exception));
        }
    }

    private static async Task AlbumAccessAsync(string root, bool exported)
    {
        const string manifest = """
            {"schemaVersion":3,"minHostVersion":"1.5.0","id":"fixture.album","entry":"source.js",
             "name":{"default":"Album"},"catalogMode":"ondemand","capabilities":{"onDemand":{"browse":true}}}
            """;
        const string browse = """
            export function probe() {}
            export function resolveStream() {}
            export function browse() {
              return {items:[{id:"song",kind:"track",albumId:"real-id"},
                {id:"private-id",kind:"artist",isPlayable:true},
                {id:"bad",kind:"unknown"}]};
            }
            """;
        const string collection = """
            export function getCollection(ctx,input) {
              return {meta:{id:input.collectionId,kind:input.kind},tracks:[{id:"song",kind:"track"}]};
            }
            """;
        string parent = Path.Combine(root, "album-" + exported);
        string dir = Directory.CreateDirectory(Path.Combine(parent, "fixture.album")).FullName;
        File.WriteAllText(Path.Combine(dir, "manifest.json"), manifest);
        File.WriteAllText(Path.Combine(dir, "source.js"), exported ? browse + "\n" + collection : browse);
        var payload = new SourcePluginScanner(new(1, 5, 0, 0)).Scan(parent).Payloads["fixture.album"];
        var log = new Diagnostics();
        using var http = new HostHttpProxy();
        using var pool = new JintPluginRuntimePool(http, log);
        var provider = new JintMusicSourceProvider(payload, pool, http);
        var source = new WebDavSource { Id = 1, Kind = RemoteSourceKind.Plugin, ProviderId = payload.Descriptor.Id,
            ApprovedPermissionsHash = payload.Descriptor.PermissionsHash };
        var session = await provider.AuthenticateAsync(new SourceConnectionContext(source,
            new Dictionary<string, string>(), new Dictionary<string, string>(), "", "en"), default);
        var page = await provider.BrowseAsync(session, null, null, 20, default);
        var caps = provider.Descriptor.Capabilities.EffectiveOnDemand;
        Check(caps.HasCollectionExport == exported && !caps.SearchAlbums &&
            page.Items.Single().AlbumId == (exported ? "real-id" : ""),
            $"D04 browse-only album id follows getCollection export={exported}");
        Check(log.Warnings is [var message] && message.Contains("skipped 2") && !message.Contains("private-id"),
            $"D04 one sanitized invalid-item diagnostic for browse, export={exported}");
        if (exported)
        {
            var album = await provider.GetCollectionAsync(session, "album", "real-id", null, 50, default);
            Check(album.Meta.Id == "real-id" && album.Tracks is [{ Id: "song" }],
                "D04 opens actual album independently of album search");
        }
        else
        {
            try { await provider.GetCollectionAsync(session, "album", "real-id", null, 50, default); }
            catch (WebDavException ex) when (ex.Code == "PluginInvalid")
            {
                Check(true, "D04 rejects album without getCollection");
                return;
            }
            throw new InvalidOperationException("D04 album was opened without getCollection");
        }
    }

    private static void Settings(WebDavSource a, WebDavSource b)
    {
        var storage = new Dictionary<string, object>();
        var prefs = new DiscoverLayoutSettings(storage);
        int changes = 0;
        prefs.Changed += () => changes++;
        Check(!prefs.Enabled && !prefs.IsEnabled(a) && storage.Count == 0, "D06 closed settings do not initialize an instance");
        prefs.SetEnabled(a, true);
        prefs.SetEnabled(a, true);
        prefs.SetGlobal(true);
        Check(changes == 2 && new DiscoverLayoutSettings(storage).IsEnabled(a) && !prefs.IsEnabled(b),
            "D06 instance opt-in persists with idempotent notifications");
        prefs.SetEnabled(b, true);
        prefs.SetGlobal(false);
        Check(!prefs.IsEnabled(a) && !prefs.IsEnabled(b), "D06 global rollback applies to both instances");
        prefs.SetEnabled(a, true);
        prefs.SetGlobal(true);
        var replacement = new WebDavSource { Id = a.Id, ProviderId = a.ProviderId };
        Check(prefs.IsEnabled(a) && !prefs.IsEnabled(b) && !prefs.IsEnabled(replacement) &&
            storage.Keys.All(k => !k.Contains(a.CredentialKey)), "D06 no silent reactivation or key reuse after replacement");
        prefs.SetEnabled(a, false);
        Check(!new DiscoverLayoutSettings(storage).IsEnabled(a), "D06 instance rollback survives reopen");
    }

    private static void Authority(OnlineDiscoveryService service, WebDavLibraryService library, WebDavSource a, WebDavSource b)
    {
        object issuer = new();
        var stamp = SourceStamp.Capture(a, MusicSourceProviderRegistry.Default.TryGetDescriptor(a.ProviderId));
        var scope = DiscoverActionScope.Capture(issuer, 1, service.CatalogRevision, a, stamp)!;
        bool Current() => scope.Accepts(issuer, 1, service.CatalogRevision, a);
        Check(Current() && !scope.Accepts(new object(), 1, service.CatalogRevision, a) &&
            !scope.Accepts(issuer, 2, service.CatalogRevision, a) && !scope.Accepts(issuer, 1, service.CatalogRevision, b),
            "D04 issuer, frame and source must all match");
        a.UserName = "other";
        Check(!Current() && DiscoverActionScope.Capture(issuer, 1, service.CatalogRevision, a, stamp) is null,
            "D04 abandoned account cannot issue or reuse a ticket");
        a.UserName = "";
        a.ApprovedPermissionsHash = "";
        Check(!Current(), "D04 revoked approval invalidates an already mapped ticket");
        a.ApprovedPermissionsHash = stamp.ApprovedPermissionsHash;
        a.Enabled = false;
        Check(!Current(), "D04 disabled instance cannot run old actions");
        a.Enabled = true;
        Check(Current(), "D04 valid source before catalog change");
        library.NotifyChanged();
        Check(!Current(), "D04 catalog change invalidates before VM dispatcher refresh");
    }

    private static async Task InvalidAsync(DiscoverDataSession session)
    {
        var invalid = await session.SearchSingleSourceAsync(1, "invalid");
        Check(invalid.Items is [{ Id: "same", AlbumId: "" }],
            "D04 v3 rejects absent, truncated, mistyped, disabled and forged playable identities; invalid album id removed");
        var list = await session.GetCollectionAsync(1, "playlist", "remote");
        Check(list.Tracks is [{ Id: "same" }, { Id: "same" }] && list.Meta.Id == "remote",
            "D04 remote playlist tracks only, preserving duplicate occurrences");
        foreach (string id in new[] { "wrong", new string('x', 513) })
        {
            try { await session.GetCollectionAsync(1, "playlist", id); }
            catch (WebDavException ex) when (ex.Code == "PluginInvalid")
            {
                Check(true, "D04 rejected " + (id.Length == 5 ? "wrong collection response" : "invalid collection target"));
                continue;
            }
            throw new InvalidOperationException("D04 bad collection identity accepted");
        }
    }

    private static async Task FlatRootAsync(DiscoverDataSession session, WebDavSource source)
    {
        var nav = new DiscoverNavigator();
        var home = nav.Home(1, "track");
        session.StartVisit(home.Id);
        var first = await session.BrowseRootAsync(1, null, false, default);
        var detail = nav.ExpandRoot(1, "track", "test");
        session.ExpandRoot(home.Id, detail.Id, 1, first.NextCursor!);
        session.StartVisit(detail.Id);
        var opened = await session.BrowseRootAsync(1, null, false, default);
        Check(detail.IsFlatRoot && ReferenceEquals(first, opened), "D06 flat v3 expands the original page with no second script call");
        var next = await session.BrowseRootAsync(1, opened.NextCursor, false, default);
        Check(next.Items is [{ Id: "second" }] && next.NextCursor is null, "D06 v3 script enforced null nodeId, original cursor and pageSize=20");
        session.StartVisit(nav.Back()!.Id);
        Check(ReferenceEquals(first, await session.BrowseRootAsync(1, null, false, default)), "D06 Back reuses authorized home");
        source.ApprovedPermissionsHash = "";
        try { await session.BrowseRootAsync(1, null, false, default); }
        catch (WebDavException ex) when (ex.Code == "SourceUnavailable")
        {
            Check(true, "D06 cache rejects revoked root");
            return;
        }
        throw new InvalidOperationException("D06 root cache bypassed authorization");
    }
}
