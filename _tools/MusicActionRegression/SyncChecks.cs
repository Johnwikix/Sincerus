using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.Services;
using WinUIMusicPlayer.Services.LastFm;

internal sealed partial class Fixture
{
    private async Task SyncAsync()
    {
        var item = Target(a, "sync", "Sync");
        int id = (await actions.SetFavoriteAsync(item, true)).Items.Single().MusicId;
        Check(await favorites.ReadPendingCountAsync() == 0 && await db.ExecuteScalarAsync<int>(
            "SELECT Loved FROM RemoteSyncFavoriteEdit WHERE MusicId=?", id) == 1,
            "M06 disabled sync retains a local edit without Last.fm outbox");
        var identity = (await new MusicIdentityResolver(library).ResolveManyAsync([item])).Single();
        await OfflineAccountChecksAsync(identity);

        var server = new WebDavSource { Kind = RemoteSourceKind.FeiNiu, Name = "Offline" };
        await db.RunInTransactionAsync(tx =>
        {
            tx.Insert(server);
            RemoteSyncStore.RegisterNewSource(tx, server);
            tx.Execute("UPDATE RemoteSyncSource SET AccountKey='fixture', PlaylistsEnabled=0 WHERE SourceId=?", server.Id);
        });
        await VerifySyncFeedbackAsync(id, server.Id);
        int disabled = (await actions.AddToPlaylistAsync([item], new(NewName: "Disabled"))).PlaylistId;
        await db.ExecuteAsync("UPDATE RemoteSyncSource SET PlaylistsEnabled=1 WHERE SourceId=?", server.Id);
        int revisionBeforeFailure = await RevisionAsync();
        await db.ExecuteAsync("""
            CREATE TEMP TRIGGER fail_create BEFORE INSERT ON PlayListMusic
            BEGIN SELECT RAISE(ABORT, 'abort after intent'); END
            """);
        try
        {
            var rolledBack = await actions.AddToPlaylistAsync([item], new(NewName: "With intent"));
            Check(rolledBack.Items.Single().Status == MusicActionStatus.Failed && await RevisionAsync() == revisionBeforeFailure &&
                await db.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM RemoteSyncPlaylistCreateIntent WHERE SourceId=?", server.Id) == 0,
                "M05 transaction failure after create intent rolls back playlist, sync intent and revision");
        }
        finally { await db.ExecuteAsync("DROP TRIGGER fail_create"); }

        int enabled = (await actions.AddToPlaylistAsync([item], new(NewName: "Enabled"))).PlaylistId;
        Check(disabled > 0 && enabled > 0 && await db.ExecuteScalarAsync<int>(
            "SELECT COUNT(*) FROM RemoteSyncPlaylistCreateIntent WHERE LocalId=?", disabled) == 0 &&
            await db.ExecuteScalarAsync<int>(
            "SELECT COUNT(*) FROM RemoteSyncPlaylistCreateIntent WHERE LocalId=? AND SourceId=? AND AccountKey='fixture'",
            enabled, server.Id) == 1, "M06 create intents respect enabled playlist scope");
        int member = (await MembersAsync(enabled)).Single().Id;
        await db.ExecuteAsync("INSERT INTO RemoteSyncPlaylistEntry(AccountKey,LocalId,EntryId,TrackGuid) VALUES(?,?,?,?)",
            server.Id + "/fixture", enabled, member, "mapped");
        await library.RemovePlaylistEntriesAsync(enabled, [member]);
        int revision = await RevisionAsync();
        await library.RemovePlaylistEntriesAsync(enabled, [member]);
        Check(await RevisionAsync() == revision && await db.ExecuteScalarAsync<int>(
            "SELECT DeletedLocally FROM RemoteSyncPlaylistEntry WHERE LocalId=? AND EntryId=?", enabled, member) == 1,
            "M06 removal marked only mapped member; repeat made no revision");
        await db.ExecuteAsync("UPDATE RemoteSyncSource SET AccountKey='' WHERE SourceId=?", server.Id);
        int unbound = (await actions.AddToPlaylistAsync([item], new(NewName: "Unbound"))).PlaylistId;
        Check(unbound > 0 && await db.ExecuteScalarAsync<int>(
            "SELECT COUNT(*) FROM RemoteSyncPlaylistCreateIntent WHERE LocalId=?", unbound) == 0,
            "M06 no unowned intent can be claimed by the next account");
        await db.ExecuteAsync("UPDATE RemoteSyncSource SET PlaylistsEnabled=0 WHERE SourceId=?", server.Id);
    }

    private async Task VerifySyncFeedbackAsync(int musicId, int sourceId)
    {
        // Apply the persisted state produced by a remote pull while a prior snapshot is still held.
        var resolver = new MusicIdentityResolver(library);
        var item = (await resolver.ResolveManyAsync([new(musicId)])).Single();
        int expectedRevision = await RevisionAsync() + 1;
        await db.RunInTransactionAsync(tx =>
        {
            tx.Execute("UPDATE Song SET IsFavorite=0,FavoriteOrder=0,Revision=Revision+1 WHERE Id=?", item.SongId);
            tx.Execute("UPDATE Music SET IsFavorite=0,[Order]=0 WHERE SongId=?", item.SongId);
            RemoteSyncStore.AdvanceRevision(tx);
        });
        var service = new FavoriteService(library, LastFm);
        var unchanged = await service.SetFavoriteAsync(item, false, default);
        Check(unchanged.Items.Single() is { Status: MusicActionStatus.Unchanged, Favorite: false } &&
            await RevisionAsync() == expectedRevision, "M06 remote unlove already applied; stale local snapshot makes no edit");

        await db.RunInTransactionAsync(tx =>
        {
            tx.Execute("UPDATE Song SET IsFavorite=1,FavoriteOrder=32,Revision=Revision+1 WHERE Id=?", item.SongId);
            tx.Execute("UPDATE Music SET IsFavorite=1,[Order]=32 WHERE SongId=?", item.SongId);
            tx.Execute("INSERT INTO RemoteSyncFavoriteOrigin(MusicId,AccountKey) VALUES(?,?)", musicId, sourceId + "/fixture");
            RemoteSyncStore.AdvanceRevision(tx);
        });
        var repeat = await service.SetFavoriteAsync(unchanged.Items.Single(), true, default);
        Check(repeat.Items.Single() is { Status: MusicActionStatus.Unchanged, Favorite: true } &&
            await RevisionAsync() == expectedRevision + 1 && await db.ExecuteScalarAsync<int>(
                "SELECT COUNT(*) FROM RemoteSyncFavoriteOrigin WHERE MusicId=?", musicId) == 1,
            "M06 simulated remote love is retained without reordering, echo or lost origin");
    }

    private async Task OfflineAccountChecksAsync(MusicIdentity identity)
    {
        var credentials = new LastFmCredentials(new('a', 32), new('b', 32));
        async Task<LastFmService> StartAsync(string name)
        {
            var store = new LastFmStore(new LocalVault(), Path.Combine(directory, name + ".json"));
            await store.SaveIdentityAsync(new(credentials, new(name, "fixture")), default);
            await store.SaveAsync(new() { HasCredentials = true, Enabled = true }, default);
            var service = new LastFmService(api, store, favorites);
            await service.StartAsync();
            return service;
        }

        var one = await StartAsync("one");
        LastFmStatus prior = one.Status;
        try
        {
            var service = new FavoriteService(library, one);
            int revision = await RevisionAsync();
            await db.ExecuteAsync("""
                CREATE TEMP TRIGGER fail_outbox BEFORE INSERT ON LastFmFavoriteOutbox
                BEGIN SELECT RAISE(ABORT, 'outbox interrupted'); END
                """);
            try
            {
                await service.SetFavoriteAsync(identity, false, default);
                throw new InvalidOperationException("Expected an outbox failure");
            }
            catch (SQLite.SQLiteException) { }
            finally { await db.ExecuteAsync("DROP TRIGGER fail_outbox"); }
            Check(await library.IsMusicFavoritedAsync(identity.MusicId) && await RevisionAsync() == revision &&
                await favorites.ReadPendingCountAsync() == 0, "M05 outbox failure rolls back favorite, edit and outbox");
            await service.SetFavoriteAsync(identity, false, default);
            Check((await favorites.PeekAsync(credentials.ApiKey, "one")) is { Loved: false }
                && await favorites.PeekAsync(credentials.ApiKey, "two") is null && await db.ExecuteScalarAsync<int>(
                    "SELECT Loved FROM RemoteSyncFavoriteEdit WHERE MusicId=?", identity.MusicId) == 0,
                "M06 offline unlove pending only for original account; edit direction preserved");
        }
        finally { await one.StopAsync(); }

        var two = await StartAsync("two");
        try
        {
            var service = new FavoriteService(library, two);
            Check(await favorites.ReadPendingCountAsync() == 0, "M06 account switch discarded old pending intent");
            await service.SetFavoriteAsync(identity, true, default, prior);
            Check(await favorites.ReadPendingCountAsync() == 0 && await library.IsMusicFavoritedAsync(identity.MusicId),
                "M06 queued old-owner edit saved locally without delivery to the new account");

            var first = await AddLocalAsync(Local("BatchOne"));
            var second = await AddLocalAsync(Local("BatchTwo"));
            var resolver = new MusicIdentityResolver(library);
            var batch = await resolver.ResolveManyAsync([new(first.Id), new(second.Id), new(first.Id)]);
            int before = await RevisionAsync();
            var applied = await service.SetFavoritesAsync(batch, true, default);
            Check(applied.Items.Count(x => x.Status == MusicActionStatus.Applied) == 2
                && await RevisionAsync() == before + 2 && await favorites.ReadPendingCountAsync() == 2,
                "M06 add-only batch creates exactly two local edits and two offline intents");
            await service.SetFavoritesAsync(batch, true, default);
            Check(await RevisionAsync() == before + 2 && await favorites.ReadPendingCountAsync() == 2,
                "M06 stale snapshot cannot repeat an already applied batch");
            await two.SetEnabledAsync(false);
            var third = await AddLocalAsync(Local("NoDelivery"));
            var fresh = (await resolver.ResolveManyAsync([new(third.Id)])).Single();
            await service.SetFavoriteAsync(fresh, true, default);
            Check(await library.IsMusicFavoritedAsync(third.Id) && await favorites.ReadPendingCountAsync() == 2,
                "M06 disabled authenticated integration creates no new outbox row");
        }
        finally { await two.StopAsync(); }
        await favorites.RetainAsync(null, null);
    }
}
