using Microsoft.Extensions.Logging.Abstractions;
using SQLite;
using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.Services;
using WinUIMusicPlayer.Services.RemoteSources;
using WinUIMusicPlayer.Services.WebDav;
using static LiveRemoteSyncChecks;
using static Program;
using static ProviderLoopback;
using static SyncHttpFixture;

internal static class HeadlessProviderChecks
{
    internal static async Task RunAsync(CancellationToken token)
    {
        string secret = Guid.NewGuid().ToString("N");
        await using var server = await StartAsync(secret, token);
        using var transport = new WebDavTransport();
        var connection = new WebDavConnection(new(server.Root, "WebDav/"), "listener", secret);
        List<WebDavEntry> entries = [];
        await foreach (var entry in transport.ListAsync(connection, "", token)) entries.Add(entry);
        Check(entries is [{ Href: "/WebDav/sample.flac", IsDirectory: false, Length: 12345 }], "WebDAV authenticated PROPFIND");

        using var http = new RemoteMediaHttp();
        IRemoteSyncProvider[] providers = [new JellyfinProvider(http), new NavidromeProvider(http), new FeiNiuProvider(http)];
        foreach (var provider in providers)
        {
            var directory = Directory.CreateTempSubdirectory("headless-provider-");
            try
            {
                var db = await LibraryDatabaseMigration.OpenAsync(null, directory.FullName, InitializeAsync, _ => { });
                try { await VerifyAsync(db, provider, server, secret, token); }
                finally { await db.CloseAsync(); }
            }
            finally { directory.Delete(recursive: true); }
        }
    }

    private static async Task VerifyAsync(SQLiteAsyncConnection db, IRemoteSyncProvider provider, ProviderLoopback server,
        string secret, CancellationToken token)
    {
        var kind = provider.Kind;
        var account = server.Accounts[kind];
        var root = new Uri(server.Root, $"{kind}/");
        var session = await provider.AuthenticateAsync(root, account.User, secret, token);
        await provider.ProbeAsync(session, token);
        var database = new MusicDatabaseService(db);
        using var library = new WebDavLibraryService(database);
        var source = new WebDavSource { Kind = kind, UserName = account.User, BaseUri = root.AbsoluteUri, Name = kind.ToString() };
        await database.SaveWebDavSourceAsync(source);
        var other = new WebDavSource { Kind = kind, UserName = "unused", BaseUri = root.AbsoluteUri, Name = "other" };
        await database.SaveWebDavSourceAsync(other);
        library.Connect(source, provider, session);
        var api = new RemoteSyncApi(library);
        int id = source.Id;
        var unloaded = Engine();
        try
        {
            await unloaded.LoadAutomationAsync(id, token);
            await RejectAsync(() => unloaded.GetPlaylistsAsync(other.Id, token), RemoteSyncFailure.NotFound);
            await RejectAsync(() => unloaded.GetPlaylistsAsync(id, token), RemoteSyncFailure.Authentication);
            Check((await RemoteSyncStore.ReadSettingsAsync(db, id)).AccountKey == "", $"{kind} enrolled a new account");
        }
        finally { await unloaded.StopAsync(); }

        var key = (await provider.ReadSyncIdentityAsync(session, token)).AccountKey;
        string favoriteEndpoint = kind switch
        {
            RemoteSourceKind.Jellyfin => $"UserFavoriteItems/{Track}",
            RemoteSourceKind.Navidrome => "rest/star.view",
            RemoteSourceKind.FeiNiu => "music/api/v1/favorite-track/create",
            _ => throw new ArgumentOutOfRangeException(nameof(provider))
        };
        // Only the first request is throttled. An automatic replay would change the server and fail this check.
        server.LimitNextRequest(favoriteEndpoint);
        await RejectAsync(() => provider.SetFavoriteAsync(session, key, Track, true, token), RemoteSyncFailure.RateLimited);
        Check(account.Writes == 0 && account.Favorites.Count == 0, $"{kind} replayed a throttled mutation");
        await db.ExecuteAsync("UPDATE RemoteSyncSource SET AccountKey=?,PlaybackEnabled=0 WHERE SourceId=?", key, id);
        await db.ExecuteAsync("INSERT INTO RemoteSyncScope(AccountKey,SourceId) VALUES(?,?)", key, id);
        List<CatalogTrack> songs = [];
        await foreach (var item in provider.EnumerateAsync(session, token)) songs.Add(item);
        Check(songs is [{ Id: Track }], $"{kind} catalog enumeration");
        await database.CommitCatalogTracksAsync(source, "first", songs, token);
        await database.CompleteCatalogSyncAsync(source, "first", token);

        var local = new PlayList { Name = $"本机 & {kind}" };
        await db.InsertAsync(local);
        await AddLocalAsync(db, local, await FindMusicAsync(db, id, Track));
        var engine = Engine();
        try
        {
            await engine.LoadAutomationAsync(id, token);
            var view = await engine.GetPlaylistsAsync(id, token, allowEnroll: false);
            Check(view.AccountKey == key && view.Remote.Single(p => p.Guid == Shared) is
                { CanDelete: false, CanPair: false, CanImport: true }, $"{kind} read-only ACL");
            await RejectAsync(() => engine.BindPlaylistAsync(id, local.Id, Shared, local.Name, token), RemoteSyncFailure.Forbidden);
            account.ReportedUser = "changed";
            await RejectAsync(() => engine.PullPlaylistsAsync(id, [Owned], key, token), RemoteSyncFailure.AccountChanged);
            account.ReportedUser = account.User;
            Check(account.Writes == 0 && await db.Table<PlayList>().CountAsync() == 1, $"{kind} account change altered data");

            await engine.PublishPlaylistAsync(id, local.Id, token);
            Check(account.Writes == 0, $"{kind} publish ran without explicit sync");
            account.LoseNextMemberResponse = true;
            var lost = await engine.PushNowAsync(id, token);
            Check(lost.Problem == nameof(RemoteSyncFailure.UnknownWriteOutcome), $"{kind} lost response: {lost}");
        }
        finally { await engine.StopAsync(); }

        // Reopen with a fresh worker. Both callers must reconcile the committed member before any replay.
        engine = Engine();
        try
        {
            await engine.LoadAutomationAsync(id, token);
            var results = await Task.WhenAll(engine.PushNowAsync(id, token), engine.PushNowAsync(id, token));
            Check(results.All(result => result.Outcome is RemoteSyncOutcome.Succeeded or RemoteSyncOutcome.NoChanges) &&
                account.Created.Count == 1 && account.TracksNamed(local.Name).SequenceEqual([Track]) && account.Writes == 2,
                $"{kind} replayed a committed request after response loss");
            account.RemovePlaylist(local.Name);
            var missing = await engine.PushNowAsync(id, token);
            var issue = (await engine.GetIssuesAsync(id, token)).Single(row => row.LocalPlaylistId == local.Id);
            Check(missing.Outcome == RemoteSyncOutcome.Partial && issue is
                { Kind: "Unavailable", CanKeepLocal: true, CanUseRemote: false, CanRetry: false, Revision.Length: 64 },
                $"{kind} disappeared playlist did not produce a scoped issue");
            Check(!await engine.ResolveIssueAsync(id, issue.Id, RemoteIssueResolution.KeepLocal, token, "stale") &&
                await engine.ResolveIssueAsync(id, issue.Id, RemoteIssueResolution.KeepLocal, token, issue.Revision),
                $"{kind} stale or current resolution");
            await engine.PushNowAsync(id, token);
            Check(account.Writes == 2 && await db.FindAsync<PlayList>(local.Id) != null &&
                (await engine.GetIssuesAsync(id, token)).Count == 0, $"{kind} detached pairing replayed");
            Console.WriteLine($"PASS {kind} loopback, no enrollment, selected source only, ACLs, HTTP 429, account change, lost write, concurrent retry and conflict resolution");
        }
        finally { await engine.StopAsync(); }

        RemoteSyncService Engine() => new(database, library, api, NullLogger<RemoteSyncService>.Instance);
    }
}
