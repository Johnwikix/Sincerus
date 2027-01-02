using WinUIMusicPlayer.Services;
using WinUIMusicPlayer.Model;

internal sealed partial class Fixture
{
    private sealed class LostVersionAcknowledgement(OnlineTrackMaterializer inner) : ITrackMaterializer
    {
        public int Calls;

        public async Task<IReadOnlyList<MusicIdentity>> EnsureManyAsync(IReadOnlyList<MusicActionTarget> targets,
            CancellationToken token)
        {
            Calls++;
            var rows = await inner.EnsureManyAsync(targets, token);
            return rows.Select(row => row with
            {
                Status = MusicActionStatus.Failed, Materialized = false, Reason = "MaterializeCommitUnknown"
            }).ToArray();
        }
    }

    // Only the acknowledgement and UI boundary are fault-injected. Every edit reaches the product SQLite writer.
    private sealed class PlaylistBoundary(PlaylistService inner) : IPlaylistWriter
    {
        public CancellationTokenSource? CancelRelation;
        public bool LoseAcknowledgement;
        public int Calls;

        public Task<MusicActionStatus> ValidateDestinationAsync(PlaylistDestination destination, CancellationToken token) =>
            inner.ValidateDestinationAsync(destination, token);

        public Task<MusicActionResult> ReconcileAsync(MusicActionResult uncertain, CancellationToken token) =>
            inner.ReconcileAsync(uncertain, token);

        public async Task<MusicActionResult> AddToPlaylistAsync(IReadOnlyList<MusicIdentity> identities,
            PlaylistDestination destination, CancellationToken token)
        {
            Calls++;
            CancelRelation?.Cancel();
            var committed = await inner.AddToPlaylistAsync(identities, destination, token);
            return LoseAcknowledgement ? MusicRelationWrite.Unknown(committed) : committed;
        }
    }

    private sealed class DispatchBoundary : IMusicActionPublisher
    {
        public int Signals;
        public int Deliveries;
        public bool Fail;
        public TaskCompletionSource Entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource? Release;

        public void NotifyCommitted(MusicActionKind kind, MusicActionResult change)
        {
            if (change.Items.Any(item => item.Status == MusicActionStatus.Applied)) Signals++;
        }

        public async Task PublishAsync(MusicActionKind kind, MusicActionResult change)
        {
            if (Fail) throw new InvalidOperationException("Dispatch rejected");
            Entered.TrySetResult();
            if (Release is not null) await Release.Task.WaitAsync(TimeSpan.FromSeconds(15));
            Deliveries++;
        }
    }

    private async Task CoordinatorChecksAsync()
    {
        var lifetime = new AppLifecycle();
        lifetime.TransitionTo(AppPhase.Initializing);
        lifetime.TransitionTo(AppPhase.Ready);
        var tasks = new ApplicationTasks(lifetime);
        var ui = new DispatchBoundary();
        var writer = new PlaylistBoundary(new(library));
        var resolver = new MusicIdentityResolver(library);
        MusicActionService OpenCoordinator() => new(tasks, resolver, new OnlineTrackMaterializer(library),
            new(library, LastFm), writer, ui);

        MusicActionService readOnly;
        AppContext.SetSwitch(MusicActionService.DisableWritesSwitch, true);
        try { readOnly = OpenCoordinator(); }
        finally { AppContext.SetSwitch(MusicActionService.DisableWritesSwitch, false); }
        var song = await AddLocalAsync(Local("P1 reverse intent"));
        var local = new MusicActionTarget(song.Id);
        var first = (await resolver.ResolveManyAsync([local]))[0];
        Check(!first.Favorite, "M03 reverse clicks begin with an unliked song");

        int revision = await RevisionAsync();
        int changes = await db.ExecuteScalarAsync<int>("SELECT total_changes()");
        var forbidden = await Task.WhenAll(
            readOnly.ToggleAsync(first), readOnly.SetFavoriteAsync(local, true), readOnly.SetFavoritesAsync([local]),
            readOnly.SetPinnedAsync(new(Online: new(a.Id, "fixture", "radio", "blocked-station")), true),
            readOnly.AddToPlaylistAsync([local], new(NewName: "Blocked destination")));
        Check(!readOnly.WritesEnabled && !readOnly.GetCapabilities(local).CanFavorite &&
            !readOnly.GetCapabilities(local).CanAddToPlaylist && forbidden.All(r => r.Rejection == "WritesDisabled"),
            "M05 disabled coordinator rejects every intent before storage");
        Check(changes == await db.ExecuteScalarAsync<int>("SELECT total_changes()") &&
            revision == await RevisionAsync() && writer.Calls == 0 && ui.Signals == 0 && ui.Deliveries == 0 &&
            !(await resolver.ResolveManyAsync([local]))[0].Favorite,
            "R02 disabled writes leave SQLite and sync unchanged while projections remain readable");

        var coordinator = OpenCoordinator();
        ui.Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var click1 = coordinator.ToggleAsync(first);
        await ui.Entered.Task.WaitAsync(TimeSpan.FromSeconds(15));
        var click2 = coordinator.ToggleAsync(first with { });
        ui.Release.SetResult();
        var clicks = await Task.WhenAll(click1, click2);
        Check(clicks[0].Sequence < clicks[1].Sequence && clicks[0].Items[0].Favorite &&
            !clicks[1].Items[0].Favorite && !(await resolver.ResolveManyAsync([local]))[0].Favorite &&
            ui.Signals == 2 && ui.Deliveries == 2, "M03 stale second card reverses the first accepted intent in order");
        await CheckRecoveryReceiptsAsync(tasks, resolver, first);
        Check(coordinator.WritesEnabled && coordinator.GetCapabilities(local).CanFavorite &&
            !readOnly.WritesEnabled && ui.Signals == 2,
            "R02 new coordinator accepts edits again without reviving the disabled one");
        Check((await coordinator.SetFavoritesAsync(Enumerable.Repeat(local, 201).ToArray())).Rejection == "SelectionSize",
            "M03 refused oversized selection before any storage call");

        var otherVersion = Local("P1 reverse intent");
        otherVersion.Path = "P1 alternate.flac";
        await AddLocalAsync(otherVersion);
        if (song.SongId != otherVersion.SongId)
        {
            var merge = await library.Versions.PreviewMergeAsync(song.Id, otherVersion.Id, library.Lyrics);
            await library.Versions.MergeAsync(merge, song.SongId, collapseDuplicates: false);
        }
        var second = (await resolver.ResolveManyAsync([new(otherVersion.Id)]))[0];
        var aliasUi = new DispatchBoundary { Release = new(TaskCreationOptions.RunContinuationsAsynchronously) };
        var aliases = new MusicActionService(tasks, resolver, new OnlineTrackMaterializer(library),
            new(library, LastFm), writer, aliasUi);
        var explicitAdd = aliases.SetFavoritesAsync([local]);
        await aliasUi.Entered.Task.WaitAsync(TimeSpan.FromSeconds(15));
        var reverseAlias = aliases.ToggleAsync(second);
        aliasUi.Release.SetResult();
        var versionsResult = await Task.WhenAll(explicitAdd, reverseAlias);
        Check(second.MusicId != first.MusicId && second.SongId == first.SongId &&
            versionsResult[0].Items[0].Favorite && !versionsResult[1].Items[0].Favorite &&
            !(await resolver.ResolveManyAsync([local]))[0].Favorite && aliasUi.Signals == 2,
            "M03 explicit add then reverse on another version uses the committed SongId");

        int listId = await PlaylistAsync("P1 coordination");
        var target = new MusicActionTarget(Online: new(a.Id, "fixture", "track", "p1-partial"),
            Stamp: MusicIdentityResolver.CaptureStamp(a), Track: new("P1 partial", "Artist", "Album", "", "", 180000));
        var versions = new LostVersionAcknowledgement(new(library));
        var versionUi = new DispatchBoundary();
        var losing = new MusicActionService(tasks, resolver, versions, new(library, LastFm), writer, versionUi);
        var newTrack = target with
        {
            Online = target.Online! with { ExternalId = "p1-unknown-version" },
            Track = target.Track! with { Title = "P1 uncertain mapping" }
        };
        var unknownVersion = await losing.AddToPlaylistAsync([newTrack], new(listId));
        var versionFence = await losing.SetFavoriteAsync(newTrack, true);
        var versionProof = await losing.RecoverAsync(unknownVersion.OperationId);
        Check(unknownVersion.Items[0].Reason == "MaterializeCommitUnknown" &&
            versionFence.Items[0].Reason == "ReconciliationRequired" && versions.Calls == 1 &&
            versionProof.Items[0] is { Materialized: true, MusicId: > 0, Reason: "RelationNotWritten" } &&
            versionUi.Deliveries == 1 && versionUi.Signals == 0 && writer.Calls == 0 &&
            (await MembersAsync(listId)).Count == 0, "M05 uncertain version reconciled without issuing relation");
        using var cancel = new CancellationTokenSource();
        writer.CancelRelation = cancel;
        var canceled = await coordinator.AddToPlaylistAsync([target], new(listId), cancel.Token);
        writer.CancelRelation = null;
        var saved = (await resolver.ResolveManyAsync([target]))[0];
        Check(canceled.Items[0] is { Status: MusicActionStatus.Canceled, Materialized: true } &&
            saved.MusicId > 0 && saved.MusicId == canceled.Items[0].MusicId &&
            (await MembersAsync(listId)).Count == 0 && ui.Signals == 2 && ui.Deliveries == 3,
            "M05 cancellation between commits keeps one version, no member or relationship signal");

        ui.Fail = true;
        var id = Guid.NewGuid();
        var failedUi = await coordinator.AddToPlaylistAsync([target], new(listId), operationId: id);
        var duplicate = await coordinator.AddToPlaylistAsync([target], new(listId), operationId: id);
        var different = await coordinator.AddToPlaylistAsync([local], new(listId), operationId: id);
        Check(different.Rejection == "OperationMismatch", "M05 receipt cannot be claimed with a different selection");
        Check(failedUi is { RefreshPending: true } && failedUi.Items[0].Status == MusicActionStatus.Applied &&
            failedUi.Sequence == duplicate.Sequence && ui.Signals == 3 && ui.Deliveries == 3 && writer.Calls == 2,
            "M05 committed dispatch failure and duplicate receipt do not repeat membership");
        ui.Fail = false;
        var repaired = await coordinator.RecoverAsync(id);
        var again = await coordinator.RecoverAsync(id);
        Check(!repaired.RefreshPending && again.Sequence == repaired.Sequence && writer.Calls == 2 &&
            ui.Signals == 3 && ui.Deliveries == 4 && (await MembersAsync(listId)).Single().MusicId == saved.MusicId,
            "M05 recovery re-reads, publishes once and never replays synchronization");

        writer.LoseAcknowledgement = true;
        var uncertain = await coordinator.AddToPlaylistAsync([local], new(listId));
        writer.LoseAcknowledgement = false;
        var blocked = await coordinator.AddToPlaylistAsync([local], new(listId));
        Check(uncertain.Items[0].Reason == "CommitUnknown" && blocked.Items[0].Reason == "ReconciliationRequired" &&
            writer.Calls == 3 && ui.Signals == 3 && ui.Deliveries == 4,
            "M05 uncertain transaction fences duplicate request and does not signal a guess");
        var proof = await coordinator.RecoverAsync(uncertain.OperationId);
        Check(proof.Items[0].Status == MusicActionStatus.Applied &&
            (await MembersAsync(listId)).Single(item => item.MusicId == song.Id).Id == proof.Items[0].EntryId &&
            ui.Signals == 4 && ui.Deliveries == 5 && writer.Calls == 3,
            "M05 exact entry reconciliation confirms the write once without replay");

        ui.Entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        ui.Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        id = Guid.NewGuid();
        var running = coordinator.SetFavoriteAsync(local, true, operationId: id);
        await ui.Entered.Task.WaitAsync(TimeSpan.FromSeconds(15));
        var joined = coordinator.SetFavoriteAsync(local, true, operationId: id);
        using var pendingCancel = new CancellationTokenSource();
        var stopped = coordinator.SetFavoriteAsync(local, false, pendingCancel.Token);
        pendingCancel.Cancel();
        var waiting = Enumerable.Range(0, 62).Select(_ => coordinator.SetFavoriteAsync(local, true)).ToArray();
        var overflow = await coordinator.SetFavoriteAsync(local, false);
        lifetime.TryBeginExit(out _);
        var draining = tasks.DrainCommittedAsync();
        var rejected = await coordinator.SetFavoriteAsync(local, false);
        Check(overflow.Rejection == "Busy" && rejected.Rejection == "Stopping" &&
            tasks.HasPendingCommit && !draining.IsCompleted, "M03 64 accepted edits, backpressure and exit barrier");
        ui.Release.SetResult();
        await draining.WaitAsync(TimeSpan.FromSeconds(30));
        var results = await Task.WhenAll(waiting);
        Check((await joined).Sequence == (await running).Sequence && (await stopped).Items[0].Status == MusicActionStatus.Canceled &&
            results.All(result => result.Items[0].Status == MusicActionStatus.Unchanged) &&
            results.Select(result => result.Sequence).SequenceEqual(results.Select(result => result.Sequence).Order()) &&
            (await resolver.ResolveManyAsync([local]))[0].Favorite && ui.Signals == 5 && ui.Deliveries == 6,
            "M05 drain observes all accepted edits, no lost intent or duplicate publication");
        await tasks.DrainAsync();
    }

    private async Task CheckRecoveryReceiptsAsync(ApplicationTasks tasks, MusicIdentityResolver resolver, MusicIdentity first)
    {
        var ui = new DispatchBoundary { Release = new(TaskCreationOptions.RunContinuationsAsynchronously) };
        var lists = new PlaylistService(library);
        var service = new MusicActionService(tasks, resolver, new OnlineTrackMaterializer(library),
            new(library, LastFm), lists, ui);

        var add = service.ToggleAsync(first);
        await ui.Entered.Task.WaitAsync(TimeSpan.FromSeconds(15));
        await db.ExecuteAsync("""
            CREATE TEMP TRIGGER RejectRemoval BEFORE UPDATE OF IsFavorite ON Song WHEN NEW.IsFavorite=0
            BEGIN SELECT RAISE(ABORT,'isolated reverse failure'); END
            """);
        MusicActionResult reversed;
        try
        {
            var remove = service.ToggleAsync(first);
            ui.Release.SetResult();
            await add;
            reversed = await remove;
        }
        finally { await db.ExecuteAsync("DROP TRIGGER RejectRemoval"); }
        Check(reversed.Items[0].Status == MusicActionStatus.Failed && reversed.Desired == false &&
            (await resolver.ResolveManyAsync([first.Target]))[0].Favorite,
            "M03 failed reverse click carries its actual FIFO unlove intent");
        await service.SetFavoriteAsync(first.Target, reversed.Desired!.Value);
        Check(!(await resolver.ResolveManyAsync([first.Target]))[0].Favorite,
            "M03 explicit retry reaches the intended state");

        MusicActionResult? provisional = null;
        try
        {
            await db.RunInTransactionAsync(tx =>
            {
                var list = new PlayList { Name = "Tentative ID" };
                tx.Insert(list);
                var member = new PlayListMusic { PlayListId = list.Id, MusicId = first.MusicId, SongId = first.SongId };
                tx.Insert(member);
                provisional = MusicRelationWrite.Unknown(new([first with
                {
                    Status = MusicActionStatus.Applied, EntryId = member.Id
                }], list.Id, CreatedPlaylist: true));
                throw new InvalidOperationException("isolated rollback");
            });
        }
        catch (InvalidOperationException) when (provisional is not null) { }
        int unrelated = await PlaylistAsync("Real owner of reused ID");
        var proof = await lists.ReconcileAsync(provisional!, default);
        Check(provisional!.PlaylistId == unrelated && proof.PlaylistId == 0 && !proof.CreatedPlaylist &&
            proof.Rejection == "ReselectPlaylist" && proof.Items.Single().Reason == "NotCommitted" &&
            (await MembersAsync(unrelated)).Count == 0,
            "M05 rollback and reuse of tentative playlist ID requires a fresh destination");

        ui.Fail = true;
        var ids = new List<Guid>();
        for (int n = 0; n < MusicActionService.MaxPending; n++)
        {
            var result = await service.SetFavoriteAsync(first.Target, n % 2 == 0);
            if (!result.RefreshPending) throw new InvalidOperationException("Expected refresh receipt");
            ids.Add(result.OperationId);
        }
        int signals = ui.Signals;
        var full = await service.SetFavoriteAsync(first.Target, true);
        Check(full.Rejection == "Busy" && service.PendingRecovery() == (ids.Count, ids[0]),
            "M05 bounded refresh receipts remain reachable after 64 failures and rejection");
        await service.RecoverAsync(ids[0]);
        Check(service.PendingRecovery().Oldest == ids[1], "M05 unresolved first receipt cannot starve later checks");
        ui.Fail = false;
        for (int n = 0; n < ids.Count; n++) await service.RecoverAsync(service.PendingRecovery().Oldest);
        Check(service.PendingRecovery().Count == 0 && signals == ui.Signals &&
            !(await resolver.ResolveManyAsync([first.Target]))[0].Favorite &&
            (await service.SetFavoriteAsync(first.Target, false)).Items.Single().Status == MusicActionStatus.Unchanged,
            "M05 recovery drains the full ledger without a second write or sync and reopens admission");
    }
}
