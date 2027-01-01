using System.Globalization;
using Microsoft.Extensions.Logging.Abstractions;
using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.Services;
using WinUIMusicPlayer.Services.Online;
using WinUIMusicPlayer.Services.RemoteSources;
using WinUIMusicPlayer.Services.WebDav;
using WinUIMusicPlayer.ViewModel.Pages;

namespace SourcePluginRegression;

internal static class DiscoverDataChecks
{
    private sealed class Fixture : IDisposable
    {
        internal readonly MusicDatabaseService Database = new();
        internal readonly MusicSourceProviderRegistry Registry = new();
        internal readonly WebDavLibraryService Library;
        internal DiscoveryProvider Provider { get; private set; }
        internal readonly OnlineDiscoveryService Service;
        internal readonly DiscoverDataSession Session;

        public Fixture()
        {
            Library = new(Database, Registry);
            Provider = new(new("fixture", false, MusicSourceProviderStatus.Ready, "2.0", "", "",
                SourceCatalogMode.OnDemand, new Dictionary<string, string>(), new Dictionary<string, string>(),
                new(false, false, [], false, []), new(OnDemand: new(SearchTracks: true, SearchArtists: true,
                    Browse: true, Suggest: true)), [], ContentHash: "first") { ExecutionHash = "v3:first" });
            Install(Provider.Descriptor);
            Configure(1);
            Configure(2);
            Service = new(Database, Library, null!, NullLogger<OnlineDiscoveryService>.Instance);
            Session = new(Service);
            Session.StartVisit(1);
        }

        internal void Install(MusicSourceProviderDescriptor descriptor)
        {
            Provider = new(descriptor);
            Registry.ReplacePlugins([descriptor], new Dictionary<string, IMusicSourceProvider>
                { [descriptor.Id] = Provider }, new HashSet<string> { descriptor.Id });
        }

        internal void Configure(int id, bool global = true, bool enabled = true, string user = "a",
            int revision = 1, string? hash = null)
        {
            Database.Sources[id] = new WebDavSource
            {
                Id = id, Name = "fixture", Kind = RemoteSourceKind.Plugin, ProviderId = Provider.Descriptor.Id,
                Enabled = enabled, UserName = user, CredentialKey = "instance-" + id,
                IncludeInGlobalSearch = global, ConfigurationRevision = revision,
                ApprovedPermissionsHash = hash ?? Provider.Descriptor.PermissionsHash
            };
        }

        public void Dispose()
        {
            Session.Dispose();
            Service.Dispose();
        }
    }

    internal static async Task RunAsync()
    {
        CheckNavigation();
        await RoutingAsync();
        await ConcurrentAsync();
        await PaginationAsync();
        await CacheAsync();
        await BoundEntityAsync();
        await RevocationAsync();
        await ExitAsync();
    }

    private static OnDemandPage Page(string id, string? next = null) =>
        new([new OnDemandItem(id, "track", "item", "", "", true)], next);

    private static void Check(bool success, string label)
    {
        if (!success) throw new InvalidOperationException("D01 " + label);
        Console.WriteLine("PASS D01 " + label);
    }

    private static async Task RejectAsync(Task operation, string code, string label)
    {
        try { await operation.WaitAsync(TimeSpan.FromSeconds(2)); }
        catch (WebDavException ex) when (ex.Code == code) { Check(true, label); return; }
        catch (OperationCanceledException) when (code == "cancel") { Check(true, label); return; }
        throw new InvalidOperationException("D01 unexpected success: " + label);
    }

    private static void CheckNavigation()
    {
        var nav = new DiscoverNavigator();
        var home = nav.Home(-1, "artist");
        home.RememberShelf(1, "featured", 125);
        home.RememberShelf(2, "featured", 65);
        for (int i = 0; i < 20; i++) home.RememberShelf(1, "s" + i, 10 + i);
        var search = nav.Search(-1, "artist", "committed", false);
        search.RecordPage(false, true);
        search.RecordPage(true, true);
        search.BeginVisit(true);
        search.RecordPage(false, true);
        Check(search.BeginVisit(true) == 2, "an interrupted return preserves its original target");
        search.RecordPage(true, true);
        search.Draft = "draft";
        var child = nav.Search(2, "artist", search.Query, true);
        nav.Open(2, "artist", "artist", "A:9", "artist", "");
        Check(nav.Back() == child && nav.Back() == search && search.Query == "committed" &&
            search.Draft == "draft" && search.Pages == 2, "Back restores the single-source then aggregate frame and its loaded chain");
        nav.Search(-1, "album", "committed", false);
        Check(home.ShelfOffset(1, "featured") == 125 && home.ShelfOffset(2, "featured") == 65 &&
            home.ShelfOffset(1, "s13") == 23 && home.ShelfOffset(1, "s14") == 0, "bounded per-source shelf offsets");
        home.RememberShelf(1, "featured", 0);
        Check(home.ShelfOffset(1, "featured") == 0, "reset shelf releases its slot");
        Check(nav.Back() == home && !nav.CanGoBack, "scope change replaces the current search, preserving the root");
        nav.Search(-1, "album", "q", false);
        for (int i = 0; i < 9; i++) nav.Open(2, "album", "node", i.ToString(), "node", "");
        int popped = 0;
        while (nav.Back() is not null) popped++;
        Check(popped == 7 && nav.Current == home, "eight-frame limit evicts the earliest non-root frame");
        nav.Open(2, "album", "album", "first", "title", "");
        var replacement = nav.Home(1, "track");
        Check(nav.Current == replacement && nav.Back() is null, "explicit source replacement discards old history");
    }

    private static async Task RoutingAsync()
    {
        using var f = new Fixture();
        var session = f.Session;
        f.Configure(1, global: false);
        f.Configure(2, global: false);
        Check((await session.SearchFederatedAsync("word")).Count == 0 &&
            (await session.SuggestAsync(null, "word", "track", default)).Count == 0 &&
            f.Provider.Calls.IsEmpty, "no participating source makes zero provider calls");
        f.Install(f.Provider.Descriptor with { Capabilities = new(OnDemand: new(SearchTracks: true, Suggest: true)) });
        f.Configure(1);
        Check((await session.SearchFederatedAsync("word", "artist")).Count == 0 &&
            (await session.SearchFederatedAsync("word")).Count == 1 &&
            f.Provider.Calls.Single() == new Request(1, "search", "word", "track", null, 8),
            "single scope, global participation and per-source count");
        Check((await session.SuggestAsync(2, "word", "track", default)).SequenceEqual(["common", "s2"]),
            "explicit selection can suggest from a source excluded from federation");
        f.Install(f.Provider.Descriptor with { Capabilities = new(OnDemand: new(Browse: true)) });
        Check((await session.SearchFederatedAsync("browse")).Count == 0 && f.Provider.Calls.IsEmpty,
            "browse-only source is excluded from federation");
        await RejectAsync(session.SearchSingleSourceAsync(2, "browse"), "SourceUnavailable",
            "browse-only source has no track search");
        await RejectAsync(session.SearchSingleSourceAsync(2, "browse", "artist"), "SourceUnavailable",
            "browse-only source has no artist search");
        f.Install(f.Provider.Descriptor with { Capabilities = new(OnDemand: new(UrlResolver: true)) });
        await RejectAsync(session.SearchSingleSourceAsync(2, "resolver"), "SourceUnavailable",
            "resolver-only source has no track search");
        f.Install(f.Provider.Descriptor with
        {
            Capabilities = new(OnDemand: new(SearchTracks: true, SearchArtists: true, Suggest: true))
        });
        f.Configure(2);
        var suggestions = await session.SuggestAsync(null, "word", "artist", default);
        Check(suggestions.SequenceEqual(["common", "s1", "s2"]) && f.Provider.Calls.All(c => c.Kind == "artist" && c.Size == 8),
            "rank interleave and dedup for actual category");
        f.Provider.Calls.Clear();
        session.StartVisit(10);
        var federated = await session.SearchFederatedAsync("  committed  ", "artist");
        session.StartVisit(11);
        await session.SearchSingleSourceAsync(federated[0].Source.Id, "committed", "artist");
        session.StartVisit(12);
        await session.SearchSingleSourceAsync(1, "committed", "track");
        session.StartVisit(10);
        await session.SearchFederatedAsync("committed", "artist");
        Check(f.Provider.Calls.Count == 4 && f.Provider.Calls.Count(c => c.Kind == "artist" && c.Size == 8) == 2 &&
            f.Provider.Calls.Count(c => c.Kind == "artist" && c.Size == 30) == 1 &&
            f.Provider.Calls.Last() == new Request(1, "search", "committed", "track", null, 30),
            "federated more, switched scope and Back each issue at most one query per eligible source");
        f.Provider.Reply = (r, _) => r.Source == 1 ? throw new WebDavException("PluginTimeout") : Task.FromResult(Page("ok"));
        session.StartVisit(13);
        var partial = await session.SearchFederatedAsync("other");
        Check(partial[0].ErrorMessage == "PluginTimeout" && partial[1].Items.Single().Id == "ok",
            "one source error leaves the other group intact");
    }

    private static async Task ConcurrentAsync()
    {
        using var f = new Fixture();
        var session = f.Session;
        var hold = new TaskCompletionSource<OnDemandPage>(TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationToken sent = default;
        f.Provider.Reply = (request, token) =>
        {
            if (request.Value != "late") return Task.FromResult(Page("current"));
            sent = token;
            return hold.Task;
        };
        long ticket = session.StartVisit(5);
        var pending = session.SearchSingleSourceAsync(1, "late");
        using var cancel = new CancellationTokenSource();
        var same = session.SearchSingleSourceAsync(1, "late", token: cancel.Token);
        cancel.Cancel();
        await RejectAsync(same, "cancel", "cancel duplicate wait only");
        Check(!sent.IsCancellationRequested && f.Provider.Calls.Count == 1, "single flight for same route and cursor");
        var current = session.StartVisit(6);
        await RejectAsync(pending, "cancel", "Back detaches immediately from an uncooperative provider");
        var next = session.SearchSingleSourceAsync(1, "new");
        var other = await session.SearchSingleSourceAsync(2, "new");
        Check(!session.IsCurrent(ticket) && session.IsCurrent(current) && sent.IsCancellationRequested &&
            !next.IsCompleted && other.Items.Count == 1 && f.Provider.Calls.Count == 2,
            "only one in-flight page per instance, different instance independent");
        hold.SetResult(Page("old"));
        Check((await next).Items.Single().Id == "current" && session.Retained.Responses == 2,
            "late response cannot enter the cache or replace a new result");
        session.StartVisit(5);
        f.Provider.Reply = (_, _) => Task.FromResult(Page("retry"));
        Check((await session.SearchSingleSourceAsync(1, "late")).Items.Single().Id == "retry",
            "revisit a canceled page requests fresh data");

        var delayed = new TaskCompletionSource<IReadOnlyList<string>>(TaskCreationOptions.RunContinuationsAsynchronously);
        f.Provider.Suggestions = (_, _) => delayed.Task;
        var suggestions = session.SuggestAsync(1, "old", "track", default);
        session.Cancel();
        await RejectAsync(suggestions, "cancel", "leave cancels an in-flight suggestion");
        delayed.SetResult(["not visible"]);
        session.Clear();
        Check(session.Retained == (0, 0, 0), "clear releases every retained page");
    }

    private static async Task PaginationAsync()
    {
        using var f = new Fixture();
        var session = f.Session;
        f.Provider.Reply = (r, _) => Task.FromResult(Page("id", r.Cursor switch
        {
            null => "a", "a" => "b", "b" => "a", _ => null
        }));
        await session.BrowseAsync(1, null, null, 20);
        await session.BrowseAsync(1, null, "a", 20);
        session.StartVisit(2);
        await session.BrowseAsync(1, "root", null, 40);
        await session.BrowseAsync(1, "root", "a", 40);
        Check(f.Provider.Calls.ElementAt(1) == new Request(1, "browse", null, "", "a", 20) &&
            f.Provider.Calls.Last() == new Request(1, "browse", "root", "", "a", 40),
            "explicit root and null-root continuation keep their original node, cursor and page size");
        await RejectAsync(session.BrowseAsync(1, "root", "b", 40), "PluginInvalid", "A to B to A cursor cycle stopped");
        f.Provider.Reply = (_, _) => Task.FromResult(Page("final"));
        Check((await session.BrowseAsync(1, "root", "b", 40)).Items.Single().Id == "final",
            "manual retry of a failed cursor is not poisoned by the rejected response");
        int calls = f.Provider.Calls.Count;
        session.StartVisit(2);
        await session.BrowseAsync(1, "root", "a", 40);
        Check(f.Provider.Calls.Count == calls, "accepted historical cursor replays once from cache");

        session.StartVisit(3);
        f.Provider.Reply = (r, _) => Task.FromResult(new OnDemandPage([], r.Cursor is null ? "x" : "y"));
        await session.SearchSingleSourceAsync(1, "empty");
        await RejectAsync(session.SearchSingleSourceAsync(1, "empty", cursor: "x"), "PluginInvalid",
            "consecutive empty pages stop automatic continuation");
        session.StartVisit(4);
        f.Provider.Reply = (_, _) => Task.FromResult(Page("part", "same"));
        var collection = await session.GetCollectionAsync(1, "artist", "A:09");
        Check(collection.Meta.Id == "A:09" && collection.Tracks.Count == 1, "collection uses exact source-local ID");
        await RejectAsync(session.GetCollectionAsync(1, "artist", "A:09", "same"), "PluginInvalid",
            "collection self-loop stopped");
        session.Clear();
        session.StartVisit(40);
        var batch = Enumerable.Range(0, 200).Select(i => new OnDemandItem(i.ToString(), "track", "item", "", "", true)).ToArray();
        f.Provider.Reply = (r, _) => Task.FromResult(new OnDemandPage(batch,
            r.Cursor == "7" ? "5" : (int.Parse(r.Cursor ?? "0") + 1).ToString()));
        for (int page = 0; page < 7; page++)
            await session.SearchSingleSourceAsync(1, "deep", cursor: page == 0 ? null : page.ToString());
        Check(session.Retained.Items == 1000, "deep paging keeps a bounded replay prefix");
        await RejectAsync(session.SearchSingleSourceAsync(1, "deep", cursor: "7"), "PluginInvalid",
            "cursor cycles outside the replay prefix are rejected");
        session.StartVisit(41);
        f.Provider.Reply = (_, _) => Task.FromResult(Page("child"));
        await session.BrowseAsync(1);
        session.StartVisit(40);
        calls = f.Provider.Calls.Count;
        for (int page = 0; page < 4; page++)
            await session.SearchSingleSourceAsync(1, "deep", cursor: page == 0 ? null : page.ToString());
        Check(f.Provider.Calls.Count == calls, "opening a child evicts only the tail of the previous route");

        session.StartVisit(5);
        int attempts = 0;
        f.Provider.Reply = (_, _) => ++attempts == 1 ? throw new WebDavException("AuthenticationFailed") : Task.FromResult(Page("new"));
        Check((await session.BrowseAsync(1)).Items.Single().Id == "new" && attempts == 2 && f.Library.Reconnected == 1,
            "authentication recovery retries once after revalidation");
        session.Evict(5);
        f.Provider.Reply = (_, _) => throw new IOException();
        await RejectIoAsync();
        f.Provider.Reply = (_, _) => Task.FromResult(Page("fresh"));
        Check((await session.BrowseAsync(1)).Items.Single().Id == "fresh", "failed first request remains retryable");
        async Task RejectIoAsync()
        {
            try { await session.BrowseAsync(1); }
            catch (IOException) { return; }
            throw new InvalidOperationException("Expected fixture read error");
        }
    }

    private static async Task CacheAsync()
    {
        using var f = new Fixture();
        var session = f.Session;
        await session.BrowseAsync(1, "a|b", "c");
        await session.BrowseAsync(1, "a", "b|c");
        await session.BrowseAsync(1, "a", "b|c");
        Check(f.Provider.Calls.Count == 2, "structured cache keys cannot collide at delimiters");
        await session.BrowseAsync(1);
        int count = f.Provider.Calls.Count;
        int beforeRead = f.Database.Reads;
        await session.BrowseAsync(1);
        Check(f.Database.Reads == beforeRead + 2 && f.Provider.Calls.Count == count, "cache hits validate before and after, no plugin I/O");
        f.Configure(1, user: "b");
        await session.BrowseAsync(1);
        f.Configure(1, user: "b", revision: 2);
        await session.BrowseAsync(1);
        var culture = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(culture.Name == "de" ? "ja" : "de");
            await session.BrowseAsync(1);
        }
        finally { CultureInfo.CurrentUICulture = culture; }
        Check(f.Provider.Calls.Count == count + 3, "account, configuration and language each partition cache");
        f.Install(f.Provider.Descriptor with { ContentHash = "replacement", ExecutionHash = "v3:replacement" });
        await session.BrowseAsync(1);
        Check(f.Provider.Calls.Count == 1, "replacement provider cannot use old content");
        int reads = f.Database.Reads;
        f.Database.AfterRead = n => { if (n == reads + 1) f.Configure(1, hash: "review-required"); };
        await RejectAsync(session.BrowseAsync(1), "SourceUnavailable", "permission revoked during cache hit");
        f.Database.AfterRead = null;
        await RejectAsync(session.BrowseAsync(1), "SourceUnavailable", "unapproved source cannot read old content");
        Check(f.Provider.Calls.Count == 1, "no call before renewed approval");
        f.Configure(1);
        f.Provider.Reply = (_, _) =>
        {
            f.Configure(1, enabled: false);
            return Task.FromResult(Page("invalid"));
        };
        await RejectAsync(session.BrowseAsync(1), "SourceUnavailable", "disabled during request cannot publish or cache");
        f.Configure(1);
        f.Provider.Reply = (_, _) => Task.FromResult(Page("new", "c"));
        await session.SearchSingleSourceAsync(1, "saved");
        f.Configure(1, user: "another");
        await RejectAsync(session.SearchSingleSourceAsync(1, "saved", cursor: "c"), "ResourceChanged",
            "old account cursor never passed to another account");
        session.Clear();
        f.Provider.Reply = (_, _) => Task.FromResult(new OnDemandPage(Enumerable.Range(0, 200)
            .Select(i => new OnDemandItem(i.ToString(), "track", "item", "", "", true)).ToArray()));
        for (int route = 1; route <= 4; route++)
        {
            session.StartVisit(route);
            await session.BrowseAsync(1);
        }
        Check(session.Retained == (3, 3, 600), "four visits retain three non-visual pages");
        for (int i = 0; i < 6; i++) await session.BrowseAsync(1, "node" + i);
        Check(session.Retained == (1, 5, 1000), "active segment evicts older routes and caps retained rows at 1000");
        var oversized = await session.BrowseAsync(1, "last");
        Check(oversized.Items.Count == 200 && session.Retained.Items == 1000, "eviction never truncates returned data");
        await f.Service.BrowseAsync(1);
        await f.Service.BrowseAsync(2);
        count = f.Provider.Calls.Count;
        f.Configure(1, enabled: false);
        f.Library.NotifyChanged();
        f.Configure(1);
        await f.Service.BrowseAsync(2);
        await f.Service.BrowseAsync(1);
        Check(f.Provider.Calls.Count == count + 1, "shared browse cache evicts only the changed instance");
    }

    private static async Task BoundEntityAsync()
    {
        using var f = new Fixture();
        var stamp = SourceStamp.Capture(f.Database.Sources[1], f.Provider.Descriptor);
        var held = new TaskCompletionSource<OnDemandPage>(TaskCreationOptions.RunContinuationsAsynchronously);
        f.Provider.Reply = (_, _) => held.Task;
        var busy = f.Session.BrowseAsync(1);
        var artist = f.Session.SearchSingleSourceAsync(1, "private name", "artist", expectedStamp: stamp);
        Check(!artist.IsCompleted && f.Provider.Calls.Count == 1, "entity search waits for its source slot");
        f.Configure(1, user: "replacement");
        held.SetResult(Page("stale"));
        await RejectAsync(busy, "ResourceChanged", "account change retires preceding browse");
        await RejectAsync(artist, "ResourceChanged", "queued artist name cannot cross accounts");

        f.Configure(1);
        f.Provider.Reply = (_, _) => Task.FromResult(Page("track", "next"));
        await f.Session.GetCollectionAsync(1, "album", "album:17", expectedStamp: stamp);
        f.Session.StartVisit(1);
        await f.Session.GetCollectionAsync(1, "album", "album:17", expectedStamp: stamp);
        f.Configure(1, revision: 2);
        await RejectAsync(f.Session.GetCollectionAsync(1, "album", "album:17", expectedStamp: stamp),
            "ResourceChanged", "return to an album revalidates its original account before cache access");
        await RejectAsync(f.Session.GetCollectionAsync(1, "album", "album:17", "next", expectedStamp: stamp),
            "ResourceChanged", "evicted album continuation still binds its original account");
        f.Configure(1, enabled: false);
        await RejectAsync(f.Session.SearchSingleSourceAsync(1, "disabled", "artist", expectedStamp: stamp),
            "SourceUnavailable", "disabled entity source cannot run a search");
        Check(f.Provider.Calls.Count == 2, "only the original browse and authorized album reached the provider");
    }

    private static async Task RevocationAsync()
    {
        using var f = new Fixture();
        var delayed = new TaskCompletionSource<OnDemandPage>(TaskCreationOptions.RunContinuationsAsynchronously);
        f.Provider.Reply = (request, _) => request.Source == 2 ? delayed.Task : Task.FromResult(Page("accepted"));
        var searching = f.Session.SearchFederatedAsync("committed");
        Check(f.Provider.Calls.Count == 2 && !searching.IsCompleted, "fast result waits for the other source");
        f.Configure(1, enabled: false);
        f.Library.NotifyChanged();
        delayed.SetResult(Page("slow"));
        await RejectAsync(searching, "ResourceChanged", "prior group revoked while the slow source was pending");

        f.Configure(1);
        int count = f.Provider.Calls.Count;
        int first = f.Database.Reads + 1;
        f.Database.AfterRead = n => { if (n == first) f.Configure(1, user: "changed"); };
        await RejectAsync(f.Session.BrowseAsync(1, "before-send"), "ResourceChanged", "account replaced before request dispatch");
        Check(f.Provider.Calls.Count == count, "stale request never reaches the provider");
        f.Database.AfterRead = null;
        f.Session.StartVisit(9);
        f.Provider.Reply = (_, _) => Task.FromResult(Page("self", "same"));
        await RejectAsync(f.Session.BrowseAsync(1, null, "same"), "PluginInvalid",
            "self-loop detected even when replay begins in the middle of a segment");
    }

    private static async Task ExitAsync()
    {
        using var f = new Fixture();
        var delayed = new TaskCompletionSource<OnDemandPage>(TaskCreationOptions.RunContinuationsAsynchronously);
        f.Provider.Reply = (_, _) => delayed.Task;
        var waiting = f.Session.BrowseAsync(1);
        f.Service.Dispose();
        await RejectAsync(waiting, "cancel", "shutdown releases waiting caller and stops admission");
        delayed.SetResult(Page("late"));
        await RejectAsync(f.Session.BrowseAsync(1), "cancel", "post-shutdown calls are refused");
        f.Session.Dispose();
        Check(f.Session.Retained == (0, 0, 0), "shutdown keeps no visit data");
    }
}
