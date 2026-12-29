using System.Diagnostics;
using System.Runtime.CompilerServices;
using Microsoft.Extensions.Logging.Abstractions;
using WinUIMusicPlayer.Services;
using WinUIMusicPlayer.Services.Online;
using WinUIMusicPlayer.Services.RemoteSources;
using WinUIMusicPlayer.Services.SourcePlugins;
using WinUIMusicPlayer.Services.WebDav;

namespace SourcePluginRegression;

internal static class ServiceLifetimeChecks
{
    internal static async Task RunAsync(string root)
    {
        using var package = new DiscoveryMatrix(Path.Combine(root, "lifetime"), "active");
        var registry = new MusicSourceProviderRegistry();
        package.Install(registry);
        var database = new MusicDatabaseService();
        var storage = new Dictionary<string, object>();
        var settings = new DiscoverLayoutSettings(storage);
        foreach (int id in new[] { 1, 2 })
        {
            var source = package.CreateSource(id);
            database.Sources.Add(id, source);
            settings.SetEnabled(source, true);
        }
        settings.SetGlobal(true);

        var library = new WebDavLibraryService(database, registry);
        var sessions = new List<WeakReference>();
        var pages = new List<WeakReference>();
        library.Connected = s => sessions.Add(new(((PluginCatalogSession)s).ConnectionContext));
        using (var service = new OnlineDiscoveryService(database, library, null!, NullLogger<OnlineDiscoveryService>.Instance))
        using (var session = new DiscoverDataSession(service))
        {
            // The test adapter authenticates each cache miss independently, without a long-lived credential cache.
            await VisitRangeAsync(session, pages, 1, 5);
            Snapshot("warm", package.Pool, sessions, pages);
            await VisitRangeAsync(session, pages, 6, 25);
            Snapshot("25", package.Pool, sessions, pages);
            await VisitRangeAsync(session, pages, 31, 25);
            Snapshot("50", package.Pool, sessions, pages);
            Check(sessions.Count == 55 && session.Retained == (3, 3, 12) && Alive(pages) <= 3 &&
                Alive(sessions) <= 2 && PluginIsolationChecks.Occupancy(package.Pool) is (1, <= 2),
                "50 alternating Jint visits keep three cached responses and at most two interactive slots");

            settings.SetGlobal(false);
            database.Sources.Remove(1);
            database.Sources[2].Enabled = false;
            library.NotifyChanged();
            await DeniedAsync(session, 1);
            await DeniedAsync(session, 2);
            Check(sessions.Count == 55, "deleted and disabled sources cannot reach authentication or script after rollback");
        }
        package.Pool.InvalidatePlugin(DiscoveryMatrix.Id);
        Snapshot("released", package.Pool, sessions, pages);
        Check(Alive(pages) == 0 && Alive(sessions) == 0 && PluginIsolationChecks.Occupancy(package.Pool) is (0, 0),
            "disposed data session and retired plugin retain no response, account or idle engine");

        // Rebuild both the data service and the JS pool. The disabled/deleted source table and preference store survive.
        using var reloaded = new DiscoveryMatrix(Path.Combine(root, "lifetime"), "active", reopen: true);
        reloaded.Install(registry);
        using var restart = new OnlineDiscoveryService(database, library, null!, NullLogger<OnlineDiscoveryService>.Instance);
        var preferences = new DiscoverLayoutSettings(storage);
        await restart.RefreshSourceAvailabilityAsync();
        var entries = await restart.GetEnabledOnDemandSourcesAsync();
        var result = await restart.SearchFederatedAsync("声景");
        Check(!preferences.Enabled && !preferences.IsEnabled(database.Sources[2]) &&
            !restart.HasEnabledOnDemandSources && entries.Count == 0 && result.Count == 0 &&
            sessions.Count == 55 && PluginIsolationChecks.Occupancy(reloaded.Pool) is (0, 0),
            "restart after global rollback and removal performs zero authentication and JS invocations");
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static async Task VisitRangeAsync(DiscoverDataSession session, List<WeakReference> pages, int start, int count)
    {
        for (int i = start; i < start + count; i++)
        {
            int id = i % 2 + 1;
            session.StartVisit(i);
            var page = await session.SearchSingleSourceAsync(id, "声景");
            if (page.Items.Count != 4 || !ReferenceEquals(page, await session.SearchSingleSourceAsync(id, "声景")))
                throw new InvalidOperationException("R01 wrong response or unrecognized cache hit");
            pages.Add(new WeakReference(page));
        }
    }

    private static async Task DeniedAsync(DiscoverDataSession session, int id)
    {
        try { await session.SearchSingleSourceAsync(id, "声景"); }
        catch (WebDavException ex) when (ex.Code == "SourceUnavailable") { return; }
        throw new InvalidOperationException("R01 disabled or removed source returned a cached response");
    }

    private static int Alive(List<WeakReference> entries) => entries.Count(e => e.IsAlive);

    private static void Snapshot(string label, JintPluginRuntimePool pool, List<WeakReference> sessions, List<WeakReference> pages)
    {
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        using var p = Process.GetCurrentProcess();
        var occupancy = PluginIsolationChecks.Occupancy(pool);
        Console.WriteLine($"R01 service {label}: managed={GC.GetTotalMemory(false)}, private={p.PrivateMemorySize64}, " +
            $"handles={p.HandleCount}, live pages={Alive(pages)}, contexts={Alive(sessions)}, idle slots={occupancy.Slots}");
    }

    private static void Check(bool ok, string message)
    {
        if (!ok) throw new InvalidOperationException("R01 " + message);
        Console.WriteLine("PASS R01 " + message);
    }
}
