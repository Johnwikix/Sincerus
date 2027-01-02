using System.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using WinUIMusicPlayer.Services;
using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.Services.Automation;
using WinUIMusicPlayer.Services.LastFm;

// The envelope is a fixture, while command validation, raw SQL, migration and both sync stores are production code.
namespace WinUIMusicPlayer.Services.Automation
{
    internal sealed record Query(string Command, FavoritesCommand? Favorites = null, VersionsCommand? Versions = null,
        PlaylistCommand? Playlist = null, bool CollectionMetadata = false);
    internal sealed record Reply(string Code, FavoritesResult? Favorites = null, VersionsResult? Versions = null,
        PlaylistResult? Playlist = null, string? Revision = null);
    internal sealed record Registration(int Access, ReadPolicy Policy);
    internal sealed record ReadPolicy(long WriteUntil);
    internal static class Wire { internal const int MaxBytes = 4 * 1024 * 1024; }
}

internal static partial class FavoriteM3u8Regression
{
    private static async Task CheckAutomationAsync(string root)
    {
        await CheckAutomationOwnersAsync(root);
        await CheckFileRevisionsAsync(root);
        var db = await OpenAsync(NewDirectory(root, "library"));
        try
        {
            var first = await AddSongAsync(db, Path.Combine(root, "中文.flac"), "First");
            var other = await AddVersionAsync(db, first.SongId, Path.Combine(root, "other.flac"), "First");
            var second = await AddSongAsync(db, Path.Combine(root, "second.wav"), "Second");
            var remote = await AddRemoteAsync(db, "https://fixture.invalid", "listener", "remote-id");
            var api = new RemoteFixture();
            await db.ExecuteAsync("UPDATE WebDavSource SET Kind=?", RemoteSourceKind.FeiNiu);
            await db.ExecuteAsync("UPDATE RemoteSyncSource SET AccountKey=?,FavoritesEnabled=1,Revision=Revision+1", api.Identity.AccountKey);
            var favorites = CreateFavoriteStore(db);
            var owner = new LastFmIdentity(new(ApiKey, "fixture"), new(AccountName, "session"));
            await favorites.BindAutomationAsync(owner, true);
            var grant = new Registration(2, new(long.MaxValue));
            var handle = db.GetConnection().Handle;
            Reply Execute(Query query, CollectionOperation? operation = null)
            {
                operation ??= new();
                AutomationFavoriteEdits.Prepare(query, operation, default);
                Reply result = null!;
                db.GetConnection().RunInTransaction(() =>
                {
                    AutomationFavoriteEdits.Revision(handle, query, default, operation);
                    result = AutomationFavoriteEdits.Execute(handle, query, grant, operation, default);
                });
                return result;
            }
            FavoritesResult Edit(string action, params int[] ids) =>
                Execute(new("favorites", new(action, MusicIds: ids))).Favorites!;
            string Revision() => AutomationFavoriteEdits.Revision(handle, new("favorites", new("list")), default);
            var revision = Revision();
            var added = Edit("add", first.Id, other.Id, int.MaxValue, second.Id, remote.Id);
            Check(added.ChangedMusicIds!.SequenceEqual([first.Id, second.Id, remote.Id]) &&
                added.SkippedMusicIds!.SequenceEqual([other.Id]) && added.InvalidMusicIds!.SequenceEqual([int.MaxValue])
                && revision != Revision() && added.SyncState == "pending", "automation add de-duplicates by song and advances revision");
            Check(await db.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM Music WHERE IsFavorite=1") == 4 &&
                await db.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM AutomationFavoriteScope WHERE SourceId>0") == 1,
                "all versions mirror favorites and only the verified source is targeted");
            try
            {
                Edit("reorder", first.Id, other.Id);
                throw new Exception("duplicate song accepted");
            }
            catch (InvalidDataException ex) when (ex.Message == "invalid_arguments") { }
            long remoteRevision = await db.ExecuteScalarAsync<long>("SELECT LibraryRevision FROM RemoteSyncConfiguration");
            Check(Edit("reorder", other.Id).UpdatedCount == 3 &&
                await db.ExecuteScalarAsync<long>("SELECT LibraryRevision FROM RemoteSyncConfiguration") == remoteRevision,
                "reorder rejects duplicate songs and emits no love changes");
            var preferred = Execute(new("versions", Versions: new("set-preferred", MusicId: first.Id, PreferredMusicId: other.Id)));
            Check(preferred.Versions!.Group!.PreferredMusicId == other.Id &&
                Execute(new("versions", Versions: new("set-preferred", SongId: first.SongId, Clear: true))).Versions!.Group!.PreferredMusicId == null,
                "preferred version and clear are both reflected in the returned group");
            Edit("remove", other.Id);
            Check(await db.ExecuteScalarAsync<int>("SELECT Loved FROM RemoteSyncFavoriteEdit WHERE MusicId=?", other.Id) == 0 &&
                await db.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM AutomationFavoriteIntent") == 3,
                "unlove supersedes the previous intent even when using another version");
            Check(await favorites.BindAutomationAsync(owner, true) == 3 &&
                await db.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM LastFmFavoriteOutbox WHERE Loved=0") == 1,
                "same account recovers final intent after order and preference edits");

            var import = new Query("favorites", new("import-m3u8", Path: Path.Combine(root, "import.m3u8")));
            var input = "#EXTM3U\n中文.flac\nother.flac\nsecond.wav\nmissing.wav\nhttps://fixture.invalid/t\n";
            CollectionOperation Input() => new() { Input = input, InputPath = import.Favorites!.Path };
            Check(Execute(import, Input()).Favorites!.Import is { NewCount: 1, AlreadyFavoriteCount: 1, DuplicateCount: 1,
                UnmatchedCount: 1, UnverifiedRemoteCount: 1, Applied: false }, "automation M3U8 preview classifies entries");
            Check(Execute(import with { Favorites = import.Favorites! with { Apply = true } }, Input()).Favorites!.Import!.AddedCount == 1 &&
                Execute(new("favorites", new("export-m3u8"))).Favorites!.Export is { WrittenCount: 3, SkippedCount: 0 },
                "M3U8 apply preserves the previous favorites and exports one version per song");
            var replacement = owner with { Account = new("bob", "other-session") };
            Check(await favorites.BindAutomationAsync(replacement, true) == 0 &&
                await favorites.BindAutomationAsync(owner, true) == 0, "an account switch cannot claim another generation");
            await favorites.BindAutomationAsync(owner, false);
            Check(Edit("remove", first.Id).SyncState == "disabled" &&
                await favorites.BindAutomationAsync(owner, true) == 0, "disabled favorites are never queued retroactively");
            await favorites.BindAutomationAsync(owner with { Account = new(AccountName, "") }, true);
            Check(Edit("add", first.Id).SyncState == "needs_review" &&
                await favorites.BindAutomationAsync(owner, true) == 0, "an unverified account never pushes to the next login");
            await db.ExecuteAsync("UPDATE RemoteSyncSource SET PlaybackEnabled=1-PlaybackEnabled,Revision=Revision+1");
            var sync = new RemoteSyncService(new(db), new(), api, NullLogger<RemoteSyncService>.Instance);
            try
            {
                await sync.PushNowAsync(remote.SourceId);
                Check(api.Favorites.Contains("remote-id"), "unrelated playback settings do not revoke a verified favorite");
                await sync.PushNowAsync(remote.SourceId);
                Edit("remove", remote.Id);
                await sync.PushNowAsync(remote.SourceId);
                Check(!api.Favorites.Contains("remote-id"), "remote removal uses the latest unlove");
                Edit("add", remote.Id);
            }
            finally { await sync.StopAsync(); }

            api.Identity = new(RemoteSourceKind.FeiNiu, "server", "other");
            await db.ExecuteAsync("UPDATE RemoteSyncSource SET AccountKey=?,Revision=Revision+1", api.Identity.AccountKey);
            sync = new RemoteSyncService(new(db), new(), api, NullLogger<RemoteSyncService>.Instance);
            try
            {
                int writes = api.FavoriteWrites;
                await sync.PushNowAsync(remote.SourceId);
                Check(api.FavoriteWrites == writes && sync.GetStatus(remote.SourceId).Problem == null,
                    "a replacement remote account cannot claim an old local heart");
            }
            finally { await sync.StopAsync(); }
            await db.ExecuteAsync("""
                CREATE TRIGGER FailIntent BEFORE INSERT ON AutomationFavoriteIntent BEGIN SELECT RAISE(ABORT,'fixture'); END
                """);
            revision = Revision();
            try
            {
                Edit("remove", first.Id);
                throw new Exception("intent error did not abort");
            }
            catch (InvalidDataException ex) when (ex.Message == "constraint_failed") { }
            Check(revision == Revision(), "intent failure rolls back all local changes");

            await db.RunInTransactionAsync(tx =>
            {
                tx.Execute("CREATE INDEX IF NOT EXISTS IX_Music_SongId ON Music(SongId)");
                const string series = "WITH RECURSIVE n(i) AS (VALUES(100) UNION ALL SELECT i+1 FROM n WHERE i<100099) ";
                tx.Execute(series + "INSERT INTO Song(Id,Revision,IsFavorite,FavoriteOrder) SELECT i,1,0,0 FROM n");
                tx.Execute(series + "INSERT INTO Music(Id,SongId,IsDetached,IsCueContainer,MetadataRevision) SELECT i,i,0,0,1 FROM n");
            });
            var samples = new double[10];
            string expected = Revision();
            long start = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < samples.Length; i++)
            {
                long before = Stopwatch.GetTimestamp();
                if (Revision() != expected) throw new Exception("unstable revision");
                samples[i] = Stopwatch.GetElapsedTime(before).TotalMilliseconds;
            }
            long allocated = GC.GetAllocatedBytesForCurrentThread() - start;
            Array.Sort(samples);
            Console.WriteLine($"100k non-favorites, 10 warm revision reads: median {(samples[4]+samples[5])/2:F2} ms, max {samples[^1]:F2} ms, {allocated/10} B managed/read");
        }
        finally { await db.CloseAsync(); }
    }

    private static async Task CheckFileRevisionsAsync(string root)
    {
        var db = await OpenAsync(NewDirectory(root, "file-revisions"));
        try
        {
            var remote = await AddRemoteAsync(db, "https://fixture.invalid", "listener", "first", favoriteOrder: 2);
            var detached = await AddSongAsync(db, Path.Combine(root, "retired.wav"), "Retired", favoriteOrder: 1);
            await db.ExecuteAsync("UPDATE Music SET IsDetached=1 WHERE Id=?", detached.Id);
            var connection = db.GetConnection();
            var grant = new Registration(2, new(long.MaxValue));
            var export = new Query("favorites", new("export-m3u8"));
            var import = new Query("favorites", new("import-m3u8", Path: Path.Combine(root, "favorites.m3u8")));
            (string Revision, FavoritesResult Result) Preview(Query query, string? text = null)
            {
                var operation = new CollectionOperation { Preview = true, InputPath = query.Favorites?.Path, Input = text };
                AutomationFavoriteEdits.Prepare(query, operation, default);
                string revision = "";
                FavoritesResult result = null!;
                connection.RunInTransaction(() =>
                {
                    revision = AutomationFavoriteEdits.Revision(connection.Handle, query, default, operation);
                    result = AutomationFavoriteEdits.Execute(connection.Handle, query, grant, operation, default).Favorites!;
                });
                return (revision, result);
            }

            var original = Preview(export);
            string input = original.Result.Export!.Content!;
            var resolve = Preview(import, input);
            Check(original.Result.Export.WrittenCount == 2 && resolve.Result.Import!.AlreadyFavoriteCount == 1 &&
                Preview(export).Revision == original.Revision && Preview(import, input).Revision == resolve.Revision,
                "stable file revisions include a detached fallback for export only");
            await db.ExecuteAsync("UPDATE RemoteSyncSource SET AccountKey='other'");
            Check(Preview(export).Revision != original.Revision && Preview(import, input).Revision != resolve.Revision &&
                Preview(import, input).Result.Import!.UnverifiedRemoteCount == 1,
                "account-only changes invalidate both M3U8 revisions");
            await db.ExecuteAsync("UPDATE RemoteSyncSource SET AccountKey='verified-account:listener'");
            await db.ExecuteAsync("UPDATE RemoteTrack SET Href='second'");
            Check(Preview(export).Revision != original.Revision && Preview(import, input).Revision != resolve.Revision,
                "a changed remote href invalidates the original export and import targets");
            await db.ExecuteAsync("UPDATE RemoteTrack SET Href='first'");
            await db.ExecuteAsync("UPDATE Music SET Title='Revised' WHERE Id=?", detached.Id);
            Check(Preview(export).Revision != original.Revision, "detached fallback text participates in export revision");
            await db.ExecuteAsync("UPDATE Music SET Title='Retired' WHERE Id=?", detached.Id);
            await db.ExecuteAsync("UPDATE Song SET FavoriteOrder=3 WHERE Id=?", detached.SongId);
            Check(Preview(export).Revision != original.Revision, "export order participates independently of metadata revisions");

            await db.ExecuteAsync("UPDATE WebDavSource SET Kind=?", RemoteSourceKind.WebDav);
            string scope = WebDavSource.GetDavCatalogNamespace("https://fixture.invalid", "listener")!;
            await db.ExecuteAsync("UPDATE RemoteTrack SET SeenRun=?", "scan1/" + scope);
            var davExport = Preview(export);
            string dav = davExport.Result.Export!.Content!;
            var davImport = Preview(import, dav);
            await db.ExecuteAsync("UPDATE RemoteTrack SET SeenRun=?", "scan2/" + scope);
            Check(davImport.Result.Import!.AlreadyFavoriteCount == 1 &&
                Preview(export).Result.Export!.Content == dav && Preview(export).Revision != davExport.Revision &&
                Preview(import, dav).Revision != davImport.Revision, "new WebDAV scan invalidates a plan even with identical text");
            var before = Preview(import, dav);
            await db.ExecuteAsync("UPDATE WebDavSource SET ConfigurationRevision=ConfigurationRevision+1");
            Check(Preview(import, dav).Revision != before.Revision, "source configuration generation invalidates import");
            await db.ExecuteAsync("UPDATE RemoteTrack SET SeenRun='stale/other' WHERE MusicId=?", remote.Id);
            Check(Preview(import, dav).Result.Import!.UnverifiedRemoteCount == 1 &&
                Preview(export).Result.Export!.SkippedCount == 1, "stale WebDAV identity cannot use previously resolved entries");

            string localPath = Path.Combine(root, "local.wav");
            var local = await AddSongAsync(db, localPath, "Original");
            var replacement = await AddSongAsync(db, Path.Combine(root, "other-local.wav"), "Replacement");
            var localBefore = Preview(import, "#EXTM3U\n" + localPath);
            string library = AutomationFavoriteEdits.Revision(connection.Handle, new("favorites", new("list")), default);
            local.Path = Path.Combine(root, "renamed.wav");
            replacement.Path = localPath;
            await db.UpdateAsync(local);
            await db.UpdateAsync(replacement);
            var localAfter = Preview(import, "#EXTM3U\n" + localPath);
            Check(localBefore.Result.Import!.NewCount == 1 && localAfter.Result.Import!.NewCount == 1 &&
                library == AutomationFavoriteEdits.Revision(connection.Handle, new("favorites", new("list")), default) &&
                localBefore.Revision != localAfter.Revision, "a new matching song invalidates import even when counts and library revision agree");
        }
        finally { await db.CloseAsync(); }
    }

    private static async Task CheckAutomationOwnersAsync(string root)
    {
        var db = await OpenAsync(NewDirectory(root, "ownership"));
        try
        {
            var grant = new Registration(2, new(long.MaxValue));
            void Edit(string action, params int[] ids)
            {
                var query = new Query("favorites", new(action, MusicIds: ids));
                var connection = db.GetConnection();
                connection.RunInTransaction(() =>
                {
                    var reply = AutomationFavoriteEdits.Execute(connection.Handle, query, grant, new(), default);
                    if (reply.Favorites?.ChangedMusicIds?.Count() != ids.Length)
                        throw new InvalidOperationException("Expected every fixture edit to apply");
                });
            }

            var lower = await AddSongAsync(db, Path.Combine(root, "lower.flac"), "Same title");
            var higher = await AddSongAsync(db, Path.Combine(root, "higher.flac"), " SAME TITLE ", favoriteOrder: 1);
            var store = CreateFavoriteStore(db);
            var owner = new LastFmIdentity(new(ApiKey, "fixture"), new(AccountName, "session"));
            await store.BindAutomationAsync(owner, true);
            Edit("add", lower.Id);
            Edit("remove", higher.Id);
            Check(await db.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM AutomationFavoriteIntent") == 1 &&
                await store.BindAutomationAsync(owner, true) == 1 &&
                await db.ExecuteScalarAsync<int>("SELECT Loved FROM LastFmFavoriteOutbox") == 0,
                "the latest unlove wins across unmerged songs sharing a normalized Last.fm key");
            Edit("remove", lower.Id);
            Edit("add", higher.Id);
            Check(await store.BindAutomationAsync(owner, true) == 1 &&
                await db.ExecuteScalarAsync<int>("SELECT Loved FROM LastFmFavoriteOutbox") == 1,
                "the latest love also wins when the older edit has the lower song id");
            await store.BindAutomationAsync(owner, false);
            Edit("remove", higher.Id);
            Check(await db.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM AutomationFavoriteIntent") == 0 &&
                await store.BindAutomationAsync(owner, true) == 0,
                "an opposite edit while disabled cancels a queued love without scheduling an unlove");
            Edit("add", lower.Id, higher.Id);
            Check(await db.ExecuteScalarAsync<int>("SELECT MusicId FROM AutomationFavoriteIntent") == higher.Id &&
                await store.BindAutomationAsync(owner, true) == 1,
                "a single batch also coalesces same-key songs in edit order");
            Edit("remove", higher.Id);
            await store.BindAutomationAsync(owner, true);
            await store.BindAutomationAsync(owner, false);
            Edit("remove", lower.Id);
            Edit("add", lower.Id);
            Check(await store.BindAutomationAsync(owner, true) == 0,
                "a disabled love on another copy cancels the old unlove");

            var remote = await AddRemoteAsync(db, "https://fixture.invalid", "listener", "remote-ownership");
            var other = await AddVersionAsync(db, remote.SongId, Path.Combine(root, "other.wav"), "Other");
            var target = await AddSongAsync(db, Path.Combine(root, "destination.wav"), "Destination");
            var api = new RemoteFixture();
            await db.ExecuteAsync("UPDATE WebDavSource SET Kind=?", RemoteSourceKind.FeiNiu);
            await db.ExecuteAsync("UPDATE RemoteSyncSource SET AccountKey=?,FavoritesEnabled=1,Revision=Revision+1", api.Identity.AccountKey);
            async Task PushAsync(string reason, bool expectWrite = false)
            {
                var sync = new RemoteSyncService(new(db), new(), api, NullLogger<RemoteSyncService>.Instance);
                try
                {
                    int before = api.FavoriteWrites;
                    await sync.PushNowAsync(remote.SourceId);
                    Check(sync.GetStatus(remote.SourceId).Problem == null &&
                        (expectWrite ? api.FavoriteWrites > before : api.FavoriteWrites == before), reason);
                }
                finally { await sync.StopAsync(); }
            }

            Edit("add", remote.Id);
            await db.RunInTransactionAsync(tx =>
            {
                tx.Execute("UPDATE Song SET IsFavorite=1,FavoriteOrder=1 WHERE Id=?", target.SongId);
                tx.Execute("UPDATE Music SET SongId=?,IsFavorite=1,[Order]=1 WHERE SongId IN (?,?)",
                    target.SongId, target.SongId, remote.SongId);
                tx.Execute("UPDATE Song SET MergedIntoSongId=? WHERE Id=?", target.SongId, remote.SongId);
            });
            api.Identity = new(RemoteSourceKind.FeiNiu, "server", "other");
            await db.ExecuteAsync("UPDATE RemoteSyncSource SET AccountKey=?,Revision=Revision+1", api.Identity.AccountKey);
            await PushAsync("a merged favorite never follows its version to a replacement account");
            Edit("remove", remote.Id);
            Edit("add", other.Id);
            await db.RunInTransactionAsync(tx =>
            {
                SongRecord split = new() { Title = remote.Title, Artist = FixtureArtist, IsFavorite = true, FavoriteOrder = 1 };
                tx.Insert(split);
                tx.Execute("UPDATE Music SET SongId=? WHERE Id=?", split.Id, remote.Id);
            });
            await PushAsync("splitting a non-edited version cannot turn an inherited favorite into an unrestricted edit");
            Edit("remove", remote.Id);
            await db.ExecuteAsync("UPDATE RemoteSyncSource SET FavoritesEnabled=0,Revision=Revision+1");
            Edit("add", remote.Id);
            await db.ExecuteAsync("UPDATE RemoteSyncSource SET FavoritesEnabled=1,Revision=Revision+1");
            await PushAsync("enabling a remote source does not claim favorites created while disabled");
            Edit("remove", remote.Id);
            Edit("add", remote.Id);
            await db.ExecuteAsync("UPDATE RemoteSyncSource SET FavoritesEnabled=0,Revision=Revision+1");
            await db.ExecuteAsync("UPDATE RemoteSyncSource SET FavoritesEnabled=1,Revision=Revision+1");
            await PushAsync("disabled and re-enabled source does not resurrect a previous authorization");
            await db.RunInTransactionAsync(tx => RemoteSyncStore.RecordFavoriteEdit(tx, remote.Id, true));
            await PushAsync("a subsequent explicit manual edit supersedes quarantined ownership", expectWrite: true);
            await PushAsync("the next read confirms the manual edit");
            Edit("remove", remote.Id);
            await PushAsync("a fresh scoped unlove replaces an earlier manual edit", expectWrite: true);
            await PushAsync("the next read confirms the scoped unlove");
            await db.ExecuteAsync("UPDATE RemoteSyncSource SET PlaylistsEnabled=1-PlaylistsEnabled,Revision=Revision+1");
            api.Favorites.Add("remote-ownership");
            await PushAsync("a playlist preference change never causes a spurious favorite write");
            Check(await db.ExecuteScalarAsync<int>("SELECT IsFavorite FROM Music WHERE Id=?", remote.Id) == 1,
                "a playlist preference change still permits a subsequent remote favorite pull");
            api.Favorites.Remove("remote-ownership");
            await PushAsync("a remote unlove is also pulled without pushing");
            Check(await db.ExecuteScalarAsync<int>("SELECT IsFavorite FROM Music WHERE Id=?", remote.Id) == 0,
                "the remote unlove is reflected by all local versions");
        }
        finally { await db.CloseAsync(); }
    }
}
