using SQLite;
using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.Services;
using WinUIMusicPlayer.Services.Online;
using WinUIMusicPlayer.State;

internal sealed partial class Fixture
{
    private async Task FailuresAsync()
    {
        int target = await PlaylistAsync("Retry");
        var item = Target(a, "rollback", "Rollback");
        int revision = await RevisionAsync();
        await db.ExecuteAsync("""
            CREATE TEMP TRIGGER fail_add BEFORE INSERT ON PlayListMusic
            BEGIN SELECT RAISE(ABORT, 'injected rollback'); END
            """);
        try
        {
            var failure = await actions.AddToPlaylistAsync([item], new(target));
            Check(failure.Items.Single() is { Status: MusicActionStatus.Failed, Materialized: true },
                "M05 relation error reports already committed version");
            var create = await actions.AddToPlaylistAsync([item], new(NewName: "Failed create"));
            Check(create.Items.Single().Status == MusicActionStatus.Failed &&
                await db.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM PlayList WHERE Name='Failed create'") == 0,
                "M05 failed create rolled back playlist and members together");
        }
        finally { await db.ExecuteAsync("DROP TRIGGER fail_add"); }
        var row = await db.FindWithQueryAsync<RemoteTrack>("SELECT * FROM RemoteTrack WHERE SourceId=? AND Href='rollback'", a.Id);
        Check(row is not null && (await MembersAsync(target)).Count == 0 && await RevisionAsync() == revision,
            "M05 failed transaction retained mapping, no relation and no revision");
        var retry = await actions.AddToPlaylistAsync([item], new(target));
        Check(retry.Items.Single().MusicId == row!.MusicId && (await MembersAsync(target)).Single().MusicId == row.MusicId,
            "M05 retry reused the mapping");

        using var cancel = new CancellationTokenSource();
        int canceled = await PlaylistAsync("Cancel");
        revision = await RevisionAsync();
        db.Tracer = sql =>
        {
            // Fire inside the relation transaction, after the member insert and before commit.
            if (sql.Contains("UPDATE RemoteSyncConfiguration SET LibraryRevision", StringComparison.Ordinal)) cancel.Cancel();
        };
        db.Trace = true;
        MusicActionResult interrupted;
        try { interrupted = await actions.AddToPlaylistAsync([Target(a, "cancel", "Cancel")], new(canceled), cancel.Token); }
        finally { db.Trace = false; db.Tracer = null; }
        Check(interrupted.Items.Single() is { Status: MusicActionStatus.Canceled, Materialized: true }
            && (await MembersAsync(canceled)).Count == 0 && revision == await RevisionAsync(),
            "M05 cancel before commit rolls back relation and revision; mapping survives");

        db.Tracer = sql =>
        {
            if (sql.Contains("UPDATE RemoteSyncConfiguration SET LibraryRevision", StringComparison.Ordinal))
                SetIdentityPlugin("replaced", WinUIMusicPlayer.Services.RemoteSources.MusicSourceProviderStatus.Ready);
        };
        db.Trace = true;
        try
        {
            var stale = await actions.AddToPlaylistAsync([item], new(canceled));
            Check(stale.Items.Single().Status == MusicActionStatus.Stale &&
                (await MembersAsync(canceled)).Count == 0 && revision == await RevisionAsync(),
                "M05 plugin replaced inside relation transaction rolls back member and revision");
        }
        finally
        {
            db.Trace = false;
            db.Tracer = null;
            RegisterIdentityFixture();
        }

        int failed = await PlaylistAsync("Dispatch");
        publication.FailOnce = true;
        int before = publication.Notifications;
        var result = await actions.AddToPlaylistAsync([new(row.MusicId)], new(failed));
        Check(result.RefreshPending && (await MembersAsync(failed)).Count == 1 && publication.Notifications - before == 1,
            "M05 post-commit publication exception leaves one committed member and one sync notification");
        var refreshed = await actions.RecoverAsync(result.OperationId);
        await actions.AddToPlaylistAsync([new(row.MusicId)], new(failed));
        Check(!refreshed.RefreshPending && publication.Notifications - before == 1,
            "M05 retry after publication failure: sync notifications +1");
    }

    private async Task NewPlaylistChecksAsync()
    {
        int before = await db.Table<PlayList>().CountAsync();
        int revision = await RevisionAsync();
        var target = Target(a, "confirm", "Confirm");
        using var canceled = new CancellationTokenSource();
        canceled.Cancel();
        await actions.AddToPlaylistAsync([target], new(NewName: "Canceled"), canceled.Token);
        await actions.AddToPlaylistAsync([target], new(NewName: "  "));
        await actions.AddToPlaylistAsync([target], new(NewName: " retry "));
        await actions.AddToPlaylistAsync([target], new(int.MaxValue));
        await db.ExecuteAsync("PRAGMA query_only=ON");
        try
        {
            var denied = await actions.AddToPlaylistAsync([target], new(NewName: "Read only"));
            Check(denied.Items.Single().Status == MusicActionStatus.Denied,
                "M04 read-only library rejects before online materialization");
        }
        finally { await db.ExecuteAsync("PRAGMA query_only=OFF"); }
        await actions.AddToPlaylistAsync([new()], new(NewName: "Empty"));
        Check(await db.Table<PlayList>().CountAsync() == before && await RevisionAsync() == revision &&
            await db.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM RemoteTrack WHERE Href='confirm'") == 0,
            "M04 cancel, blank, duplicate names, missing list and invalid selection produce no writes");
        var created = await actions.AddToPlaylistAsync([target, target], new(NewName: "  New list  "));
        Check(created.CreatedPlaylist && created.PlaylistId > 0 && (await MembersAsync(created.PlaylistId)).Count == 1
            && (await db.GetAsync<PlayList>(created.PlaylistId)).Name == "New list", "M04 create and populate one list atomically");
    }

    private async Task QueueAsync()
    {
        var local = await AddLocalAsync(Local("Queue"));
        var cue = await AddLocalAsync(Local("Cue", 3));
        var item = Track(a, "queue", "Queue online");
        var other = Track(b, "queue", "Other source");
        var live = OnlineTrackProjection.ToEphemeralMusic(a, Item("live", "Station", live: true));
        var lazy = OnlineTrackProjection.ToLazyDiscoveryMusic("Lazy", "Artist");
        var queue = new PlaybackQueueState();
        queue.Replace([local, item, other, item, live, cue, lazy], requestedVersions: [0, 0, 0, 0, 0, cue.Id, 0]);
        long[] ids = queue.CaptureEntryIds();
        queue.SelectEntry(ids[3], item);
        int playlist = await PlaylistAsync("Queue");
        var target = Target(a, "queue", "Queue online");
        await actions.SetFavoriteAsync(target, true);
        await actions.AddToPlaylistAsync([target], new(playlist));
        Check(queue.CurrentEntryId == ids[3] && queue.CaptureEntryIds().SequenceEqual(ids) && item.Id == 0
            && queue.RequestedVersion(ids[5]) == cue.Id, "M09 queue occurrence and CUE pin survive direct writes without UI refresh");
        int revision = await RevisionAsync();
        queue.InsertNext(item, [lazy]);
        Check(queue.SequentialEntryIdAt(3) == ids[3] && ReferenceEquals(queue.Playing[4], lazy)
            && await RevisionAsync() == revision, "M09 insert-next uses second occurrence, library revision unchanged");
    }

    private async Task OfflineAsync()
    {
        var item = Target(b, "offline", "Offline");
        int playlist = await PlaylistAsync("Offline");
        var saved = await actions.AddToPlaylistAsync([item], new(playlist));
        int id = saved.Items.Single().MusicId;
        await actions.SetFavoriteAsync(item, true);
        await db.ExecuteAsync("UPDATE WebDavSource SET Enabled=0 WHERE Id=?", b.Id);
        await db.ExecuteAsync("UPDATE Music SET IsDetached=1 WHERE Id=?", id);
        var removed = await actions.SetFavoriteAsync(new(id), false);
        await library.RemovePlaylistEntriesAsync(playlist, [(await MembersAsync(playlist)).Single().Id]);
        Check(removed.Items.Single().Status == MusicActionStatus.Applied &&
            !await library.IsMusicFavoritedAsync(id) && (await MembersAsync(playlist)).Count == 0,
            "M10 disabled source permits offline unfavorite and entry removal");
        var refused = await actions.AddToPlaylistAsync([item], new(playlist));
        Check((refused.Items.Single().Status is MusicActionStatus.Denied or MusicActionStatus.Stale) &&
            (await MembersAsync(playlist)).Count == 0, "M10 stale source rejected by the service");
    }
}
