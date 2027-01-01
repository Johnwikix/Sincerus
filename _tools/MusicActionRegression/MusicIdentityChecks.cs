using SQLite;
using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.Services;
using WinUIMusicPlayer.Services.RemoteSources;

internal sealed partial class Fixture
{
    private static void RegisterIdentityFixture() => SetIdentityPlugin("", MusicSourceProviderStatus.Ready);

    private static readonly MusicSourceProviderDescriptor IdentityDescriptor = new("fixture", false,
            MusicSourceProviderStatus.Ready, "1.0", "", "",
            SourceCatalogMode.OnDemand, new Dictionary<string, string>(), new Dictionary<string, string>(),
            new(false, false, [], false, []), new(OnDemand: new(SearchTracks: true, LiveStreams: true)), [],
            ContentHash: "") { SchemaVersion = 3 };

    private static void SetIdentityPlugin(string content, MusicSourceProviderStatus status)
    {
        var descriptor = IdentityDescriptor with { ContentHash = content, Status = status };
        MusicSourceProviderRegistry.Default.ReplacePlugins([descriptor],
            new Dictionary<string, IMusicSourceProvider>(), new HashSet<string> { "fixture" });
    }

    private void VerifyRestoredCoverKey()
    {
        var old = IdentityDescriptor with { Capabilities = new(Covers: true), ExecutionHash = "old" };
        var updated = old with { ExecutionHash = "new" };
        var saved = new Music
        {
            SourceId = a.Id,
            OnlineTrack = new(a.Id, old.Id, "track", "art", SourceIdentity: OnlineCoverIdentity.CaptureSource(a)),
            ImageHash = OnlineCoverIdentity.Capture(a, old, "art")
        };
        var original = saved.ImageHash;
        OnlineTrackAuthorization.RestoreCoverKey(saved, a, null);
        OnlineTrackAuthorization.RestoreCoverKey(saved, b, updated);
        OnlineTrackAuthorization.RestoreCoverKey(saved, a, updated with { Capabilities = new() });
        OnlineTrackAuthorization.RestoreCoverKey(saved, a, updated with
        {
            Permissions = updated.Permissions with { AllowPrivateNetwork = true }
        });
        a.ConfigurationRevision++;
        OnlineTrackAuthorization.RestoreCoverKey(saved, a, updated);
        a.ConfigurationRevision--;
        Check(saved.ImageHash == original, "M02 missing plugin, disabled covers, new permissions or changed source cannot rebind saved art");
        OnlineTrackAuthorization.RestoreCoverKey(saved, a, updated);
        Check(saved.ImageHash != original && saved.ImageHash == OnlineCoverIdentity.Capture(a, updated, "art") &&
            !OnlineCoverIdentity.Matches(original, saved.ImageHash), "M02 restored cover uses approved replacement execution and saved cover ID");
    }

    private async Task IdentityChecksAsync()
    {
        VerifyRestoredCoverKey();
        var root = Directory.CreateTempSubdirectory("identity-stage-");
        try
        {
            var sql = await LibraryDatabaseMigration.OpenAsync(null, root.FullName, InitializeAsync, _ => { });
            MusicActionTarget[] targets;
            int onlineId;
            MusicActionTarget[] download;
            try
            {
                var test = new Fixture(sql, api, root.FullName);
                await test.library.Lyrics.InitializeAsync();
                await sql.InsertAllAsync(new[] { test.a, test.b });
                (targets, onlineId) = await test.VerifyIdentityMappingAsync();
                download = await test.VerifyDownloadLinksAsync();
                await test.VerifyCrossSourceMatchesAsync();
                await test.VerifyPluginActivationAsync();
            }
            finally
            {
                await sql.CloseAsync();
            }

            var reopened = await LibraryDatabaseMigration.OpenAsync(null, root.FullName, InitializeAsync,
                _ => throw new InvalidOperationException("Identity reopen made another backup"));
            try
            {
                var restored = await new MusicIdentityResolver(new MusicDatabaseService(reopened)).ResolveManyAsync(targets);
                Check(restored[0].MusicId == onlineId && restored[0].Favorite &&
                    restored[0].SongId == restored[1].SongId, "M02 reopen recovers online key, version and shared favorite");
                var linked = await new MusicIdentityResolver(new MusicDatabaseService(reopened)).ResolveManyAsync(download);
                Check(linked[0].MusicId > 0 && linked[0].MusicId != linked[1].MusicId && linked.All(x =>
                    x.Favorite && x.SongId == linked[0].SongId), "Download link and both hearts survive reopen");
            }
            finally
            {
                await reopened.CloseAsync();
            }
        }
        finally
        {
            RegisterIdentityFixture();
            root.Delete(recursive: true);
        }
    }

    private static MusicActionTarget IdentityTarget(WebDavSource source, string externalId, string title, string kind = "track") =>
        new(Online: new(source.Id, source.EffectiveProviderId, kind, externalId),
            Stamp: MusicIdentityResolver.CaptureStamp(source), Track: new(title, "Artist", "Album", "cover", "{}", 180000));

    private async Task<(MusicActionTarget[] Targets, int Id)> VerifyIdentityMappingAsync()
    {
        int changes = 0, stations = 0;
        library.RemoteSyncDataChanged += () => changes++;
        library.PinnedRadioStationsChanged += () => stations++;
        var resolver = new MusicIdentityResolver(library);
        var materializer = new OnlineTrackMaterializer(library);
        var key = IdentityTarget(a, " Mix ", "Source A");
        MusicActionTarget[] batch =
        [
            key, IdentityTarget(b, "Mix", "Source B"), IdentityTarget(a, "mix", "Case"),
            IdentityTarget(a, "Mix", "Duplicate"), IdentityTarget(a, "Mix", "Radio", "radio"),
            IdentityTarget(a, "  ", "Blank"), new(), IdentityTarget(a, "dup", "Category", "album")
        ];
        var liveObject = Track(a, " Mix ", "Source A");
        var projected = MusicIdentityResolver.FromMusic(liveObject, MusicIdentityResolver.CaptureStamp(a));
        liveObject.Title = "Changed after capture";
        Check(projected.Online?.ExternalId == "Mix" && projected.Track?.Title == "Source A" &&
            MusicIdentityResolver.Validate(MusicIdentityResolver.FromMusic(new Music
            {
                SourceId = a.Id,
                Path = "online://9/fixture/guess",
                OnlineTrack = new(a.Id, "fixture", "invalid", RequiresMetadataResolution: true)
            })) == MusicActionStatus.Unsupported, "M01 immutable snapshot rejects unresolved candidate and path guesses");
        var pending = await resolver.ResolveManyAsync(batch);
        Check(pending.Count == batch.Length && pending.Take(5).All(x => x.MusicId == 0 && !x.Favorite) &&
            pending.Skip(5).All(x => x.Status == MusicActionStatus.Unsupported) &&
            await db.Table<Music>().CountAsync() == 0, "M01 read-only identity projection, empty or unstable IDs rejected");

        var items = await materializer.EnsureManyAsync(batch);
        Check(items.Count(x => x.Materialized) == 3 && items.Take(3).Select(x => x.SongId).Distinct().Count() == 3 &&
            items[0].MusicId == items[3].MusicId && items.Skip(4).All(x => x.Status == MusicActionStatus.Unsupported) &&
            await db.Table<RemoteTrack>().CountAsync() == 3 && await db.Table<Music>().CountAsync() == 3 &&
            await db.Table<PinnedRadioStation>().CountAsync() == 0, "M01 A/B, case, whitespace and duplicate batch, no phantom radio");
        Check(library.Publications == 0 && changes == 0 && stations == 0 && library.PreferenceChanges == 0,
            "M01 stage one never publishes relationships");
        await CheckIdentityFailuresAsync(resolver, materializer, key, items[0].MusicId);
        await CheckIdentityQueryCountAsync(resolver, key);

        var local = Local("Identity equivalent");
        local.IsFavorite = true;
        local.Order = 42;
        await AddLocalAsync(local);
        await library.Versions.SetPreferredAsync(local.Id, local.Id);
        var preview = IdentityTarget(a, "equivalent", local.Title);
        var online = await materializer.EnsureAsync(preview);
        var song = await library.Versions.GetSongAsync(local.Id);
        Check(online.Materialized && online.SongId == local.SongId && online.Favorite && song!.FavoriteOrder == 42 &&
            song.PreferredMusicId == local.Id, "M02 first insert re-reads final SongId, local favorite/order/preferred intact");

        MusicActionTarget[] pair = [preview, new(local.Id)];
        var joined = await resolver.ResolveManyAsync(pair);
        Check(joined.All(x => x.SongId == local.SongId && x.Favorite), "M02 online and local map to the same Song");
        var index = new MusicStateIndex();
        var seen = new List<MusicIdentity>();
        using var main = index.Observe(joined[1], seen.Add);
        using var card = index.Observe(joined[0], seen.Add);
        using var other = index.Observe(items[1], _ => throw new InvalidOperationException("Wrong source notified"));
        index.Apply([joined[1] with { Favorite = false }], 2);
        index.Apply(joined, 1);
        Check(seen.Count == 2 && seen.All(x => !x.Favorite) && index.TryGet(preview, out var current) && !current!.Favorite,
            "M02 both aliases notified once, late sequence discarded");
        await library.Versions.SplitAsync(online.MusicId, library.Lyrics);
        index.Invalidate([online.MusicId]);
        Check(!index.TryGet(preview, out _) && index.TryGet(pair[1], out _), "M02 split invalidates only the affected version");
        var split = await resolver.ResolveManyAsync(pair);
        index.Apply(split, 3);
        Check(split[0].SongId != local.SongId && index.TryGet(preview, out current) && current!.SongId == split[0].SongId,
            "M02 split removes the old online alias");
        await library.Versions.UndoAsync(await library.Versions.GetLastOperationIdAsync(local.SongId));
        await library.Versions.SetPreferredAsync(local.Id, online.MusicId);
        var merged = await resolver.ResolveManyAsync(pair);
        index.Apply(merged, 4);
        Check(merged.All(x => x.SongId == local.SongId && x.Favorite) &&
            (await library.Versions.GetSongAsync(local.Id))!.PreferredMusicId == online.MusicId,
            "M02 undo and preferred version selection do not replace either version identity");
        int deliveries = 0;
        using (index.Observe(merged[1], _ =>
        {
            if (++deliveries == 1) throw new InvalidOperationException("Injected projection failure");
        }))
        {
            var change = merged[1] with { Favorite = false };
            try
            {
                index.Apply([change], 5);
                throw new InvalidOperationException("Expected publication failure.");
            }
            catch (AggregateException failure) when (failure.InnerExceptions.Count == 1) { }
            int callbacks = seen.Count;
            index.Apply([change], 5);
            Check(deliveries == 2 && seen.Count == callbacks, "M05 retry only the subscriber whose notification failed");
        }
        index.Invalidate(sourceId: a.Id);
        index.Apply(merged, 6);
        Check(!index.TryGet(preview, out _) && index.TryGet(pair[1], out _),
            "M02 removed source stays invalid after a late shared-song callback");
        card.Dispose();
        card.Dispose();
        main.Dispose();
        other.Dispose();
        Check(index.Count == 0 && !index.TryGet(preview, out _), "M02 subscription disposal releases the reverse index");
        await VerifyOnlineAliasesAsync(materializer, resolver, preview);
        return (pair, online.MusicId);
    }

    private async Task VerifyOnlineAliasesAsync(OnlineTrackMaterializer materializer, MusicIdentityResolver resolver,
        MusicActionTarget preview)
    {
        var second = IdentityTarget(b, "equivalent", preview.Track!.Title);
        await materializer.EnsureAsync(second);
        var pair = await resolver.ResolveManyAsync([preview, second]);
        Check(pair[0].SongId > 0 && pair[0].SongId == pair[1].SongId && pair[0].MusicId != pair[1].MusicId,
            "M02 two distinct online versions joined the same favorite");
        var index = new MusicStateIndex();
        var delivered = new List<MusicIdentity>();
        using var first = index.Observe(pair[0], delivered.Add);
        index.Apply([pair[0] with { Favorite = false }], 10);
        using var late = index.Observe(pair[1] with { Favorite = false }, delivered.Add);
        index.Apply([pair[1]], 9);
        Check(delivered.Count == 1 && index.TryGet(second, out var current) && !current!.Favorite,
            "M02 late subscription rejects an older sequence already superseded on another version");
        index.Apply([pair[1]], 11);
        Check(delivered.Count == 3 && delivered[^1].Favorite && delivered[^2].Favorite &&
            delivered[^1].MusicId != delivered[^2].MusicId, "M02 both online versions receive the shared favorite");
        index.Invalidate(sourceId: a.Id);
        index.Apply([pair[1] with { Favorite = false }], 12);
        Check(!index.TryGet(preview, out _) && index.TryGet(second, out current) && !current!.Favorite,
            "M02 source invalidation leaves the other online version active");
        first.Dispose();
        late.Dispose();
        Check(index.Count == 0, "M02 no alias subscriptions retained");
    }

    private async Task CheckIdentityFailuresAsync(MusicIdentityResolver resolver, OnlineTrackMaterializer materializer,
        MusicActionTarget mapped, int version)
    {
        var candidate = IdentityTarget(a, "cold", "Pending");
        await db.ExecuteAsync("UPDATE WebDavSource SET ConfigurationRevision=ConfigurationRevision+1 WHERE Id=?", a.Id);
        Check((await materializer.EnsureAsync(candidate)).Status == MusicActionStatus.Stale,
            "M01 changed configuration rejected before insertion");
        await db.ExecuteAsync("UPDATE WebDavSource SET ConfigurationRevision=0 WHERE Id=?", a.Id);
        await db.ExecuteAsync("UPDATE WebDavSource SET Enabled=0 WHERE Id=?", a.Id);
        Check((await materializer.EnsureAsync(candidate)).Status == MusicActionStatus.Denied,
            "M01 disabled instance cannot materialize");
        await db.ExecuteAsync("UPDATE WebDavSource SET Enabled=1 WHERE Id=?", a.Id);
        SetIdentityPlugin("replacement", MusicSourceProviderStatus.Ready);
        Check((await materializer.EnsureAsync(candidate)).Status == MusicActionStatus.Stale, "M01 plugin content changed");
        SetIdentityPlugin("", MusicSourceProviderStatus.Quarantined);
        Check((await materializer.EnsureAsync(candidate)).Status == MusicActionStatus.Denied, "M01 quarantined plugin");
        RegisterIdentityFixture();
        await db.ExecuteAsync("UPDATE WebDavSource SET UserName='another-account' WHERE Id=?", a.Id);
        Check((await materializer.EnsureAsync(candidate)).Status == MusicActionStatus.Stale, "M01 account changed");
        await db.ExecuteAsync("UPDATE WebDavSource SET UserName='', ApprovedPermissionsHash='review' WHERE Id=?", a.Id);
        Check((await materializer.EnsureAsync(candidate with { Stamp = candidate.Stamp! with { ApprovedPermissionsHash = "review" } })).Status == MusicActionStatus.Denied,
            "M01 permissions pending review");
        await db.ExecuteAsync("UPDATE WebDavSource SET ApprovedPermissionsHash=? WHERE Id=?", a.ApprovedPermissionsHash, a.Id);
        Check(await db.Table<Music>().CountAsync() == 3 &&
            (await resolver.ResolveManyAsync([mapped with { MusicId = version + 1 }]))[0].Status == MusicActionStatus.Stale,
            "M01 stale targets made zero writes and cannot claim a different version");

        await db.ExecuteAsync("UPDATE Music SET IsDetached=1 WHERE Id=?", version);
        var recovered = await materializer.EnsureAsync(mapped);
        Check(recovered.MusicId == version && recovered.Materialized && !recovered.Favorite, "M01 restore the exact detached mapping");

        db.Tracer = statement =>
        {
            if (statement.Contains("INSERT", StringComparison.OrdinalIgnoreCase) && statement.Contains("RemoteTrack"))
                SetIdentityPlugin("reloaded-after-insert", MusicSourceProviderStatus.Ready);
        };
        db.Trace = true;
        MusicIdentity stale;
        try { stale = await materializer.EnsureAsync(candidate); }
        finally
        {
            db.Trace = false;
            db.Tracer = null;
            RegisterIdentityFixture();
        }
        Check(stale.Status == MusicActionStatus.Stale && stale.MusicId == 0 && !stale.Materialized &&
            await db.Table<Music>().CountAsync() == 3 && await db.Table<RemoteTrack>().CountAsync() == 3,
            "M01 reload after INSERT rolls back the full stage before commit");

        using var cancel = new CancellationTokenSource();
        db.Tracer = message =>
        {
            if (message.Contains("INSERT", StringComparison.OrdinalIgnoreCase) && message.Contains("RemoteTrack"))
                cancel.Cancel();
        };
        db.Trace = true;
        try
        {
            await materializer.EnsureAsync(candidate, cancel.Token);
            throw new InvalidOperationException("Expected cancellation after writing RemoteTrack.");
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested)
        {
            // Probe rollback below.
        }
        finally
        {
            db.Trace = false;
            db.Tracer = null;
        }
        Check(cancel.IsCancellationRequested && await db.Table<Music>().CountAsync() == 3 &&
            await db.Table<RemoteTrack>().CountAsync() == 3, "M05 in-transaction cancellation rolled back music and remote mapping");
        using var afterCommit = new CancellationTokenSource();
        db.Tracer = statement =>
        {
            if (statement.Contains("SELECT * FROM SongAutoLinkDirty", StringComparison.Ordinal))
                afterCommit.Cancel();
        };
        db.Trace = true;
        MusicIdentity first;
        try { first = await materializer.EnsureAsync(candidate, afterCommit.Token); }
        finally
        {
            db.Trace = false;
            db.Tracer = null;
        }
        Check(afterCommit.IsCancellationRequested && first is { Materialized: true, SongId: > 0, Favorite: false },
            "M05 cancellation after version commit preserves a valid unliked version");
        var retry = await materializer.EnsureAsync(candidate);
        Check(first.Materialized && first.MusicId == retry.MusicId && !retry.Materialized &&
            await db.Table<Music>().CountAsync() == 4, "M05 retry reuses a single committed version");
    }

    private async Task CheckIdentityQueryCountAsync(MusicIdentityResolver resolver, MusicActionTarget first)
    {
        foreach (int count in new[] { 20, 200 })
        {
            var targets = Enumerable.Range(0, count).Select(i => i == 0 ? first : IdentityTarget(a, $"absent-{i}", $"Title {i}")).ToArray();
            int reads = 0;
            db.Tracer = message =>
            {
                if (message.Contains("SELECT ", StringComparison.OrdinalIgnoreCase)) Interlocked.Increment(ref reads);
            };
            db.Trace = true;
            try
            {
                var identities = await resolver.ResolveManyAsync(targets);
                Check(reads == 3 && identities.Count == count && identities[0].MusicId > 0 &&
                    identities.Skip(1).All(x => x.MusicId == 0), $"R01 {count} rows use {reads} SELECTs, no per-row queries");
                var index = new MusicStateIndex();
                using var active = index.Observe(identities[0], _ => { });
                Check(index.TryGet(first, out _) && reads == 3, "R01 active row re-read uses no SQL");
            }
            finally
            {
                db.Trace = false;
                db.Tracer = null;
            }
        }
    }
}
