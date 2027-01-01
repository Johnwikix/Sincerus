using Microsoft.Extensions.Logging.Abstractions;
using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.Services;
using WinUIMusicPlayer.Services.RemoteSources;

internal sealed partial class Fixture
{
    private async Task<MusicActionTarget[]> VerifyDownloadLinksAsync()
    {
        var descriptor = IdentityDescriptor with
        {
            SourcesRootDirectory = directory,
            Capabilities = IdentityDescriptor.Capabilities with { Download = true }
        };
        MusicSourceProviderRegistry.Default.ReplacePlugins([descriptor], new Dictionary<string, IMusicSourceProvider>(),
            new HashSet<string> { descriptor.Id });
        try
        {
            var resolver = new MusicIdentityResolver(library);
            var online = IdentityTarget(a, "dl-01", "Online title");
            var download = PluginDownloadStore.For(a, descriptor, online.Online!.ExternalId, "artwork", "{}")!;
            var local = Local("Private tag title");
            local.Path = Path.Combine(directory, "dl-01.flac");
            local.IsFavorite = true;
            local.Order = 73;
            File.WriteAllBytes(local.Path, new byte[32]);
            download.Remember(local.Path);
            var sources = new Dictionary<int, WebDavSource> { [a.Id] = a, [b.Id] = b };
            var restored = PluginDownloadStore.Pending(descriptor, sources, default).Single();
            var other = PluginDownloadStore.For(b, descriptor, online.Online.ExternalId)!;
            var wrong = Local(online.Track!.Title);
            wrong.Path = Path.Combine(directory, "same-title.flac");
            await AddLocalAsync(wrong);
            Check(await Link(restored) == DownloadLinkResult.AwaitingScan && other.TryOpen() == null &&
                (await resolver.ResolveManyAsync([online]))[0].MusicId == 0,
                "Download alone, equal title and different source do not create a version");

            await AddLocalAsync(local);
            await db.ExecuteAsync("UPDATE WebDavSource SET ConfigurationRevision=ConfigurationRevision+1 WHERE Id=?", a.Id);
            Check(await Link(restored) == DownloadLinkResult.Unavailable, "Download rejects replaced source configuration");
            await db.ExecuteAsync("UPDATE WebDavSource SET ConfigurationRevision=ConfigurationRevision-1 WHERE Id=?", a.Id);
            var disabledTasks = new ApplicationTasks(new AppLifecycle());
            AppContext.SetSwitch(MusicActionService.DisableWritesSwitch, true);
            try
            {
                var blocked = new DownloadLinkService(library, disabledTasks, NullLogger<DownloadLinkService>.Instance);
                blocked.CatalogChanged();
                blocked.Observe(download);
                await disabledTasks.DrainAsync();
                Check((await resolver.ResolveManyAsync([online]))[0].MusicId == 0 &&
                    PluginDownloadStore.Pending(descriptor, sources, default).Any(),
                    "Download read-only mode preserves the pending import without writing");
            }
            finally { AppContext.SetSwitch(MusicActionService.DisableWritesSwitch, false); }

            var tasks = new ApplicationTasks(new AppLifecycle());
            var links = new DownloadLinkService(library, tasks, NullLogger<DownloadLinkService>.Instance);
            int baseline = library.Publications;
            links.LibraryChanged();
            links.LibraryChanged();
            await tasks.DrainAsync();
            MusicActionTarget[] pair = [online, new(local.Id)];
            var joined = await resolver.ResolveManyAsync(pair);
            var song = await library.Versions.GetSongAsync(local.Id);
            Check(joined[0].MusicId > 0 && joined[0].MusicId != local.Id && joined.All(x => x.Favorite &&
                x.SongId == local.SongId) && song!.FavoriteOrder == 73 && library.Publications == baseline + 1 &&
                !PluginDownloadStore.Pending(descriptor, sources, default).Any(),
                "Download scan restores the pending origin once, keeping two versions and one favorite");
            var remote = await db.FindAsync<RemoteTrack>(joined[0].MusicId);
            Check(remote is { CoverId: "artwork", ParentHref: "{}" } && await Link(download) == DownloadLinkResult.Unchanged,
                "Download retains online metadata and repeated verification is idempotent");
            var saved = await db.GetAsync<Music>(joined[0].MusicId);
            Check(SongVersionPolicy.Order([saved, local], forPlayback: true)[0].Id == local.Id &&
                SongVersionPolicy.Order([saved, local], saved.Id, forPlayback: true)[0].Id == saved.Id,
                "Download selects the local version by default and honors a pinned remote version");
            local.IsMissing = true;
            Check(SongVersionPolicy.Order([local, saved], forPlayback: true)[0].Id == saved.Id,
                "Download falls back to the online version when the local file is missing");
            local.IsMissing = false;
            await actions.SetFavoriteAsync(online, false);
            Check((await resolver.ResolveManyAsync(pair)).All(x => !x.Favorite), "Download online unheart updates local");
            await actions.SetFavoriteAsync(new(local.Id), true);
            Check((await resolver.ResolveManyAsync(pair)).All(x => x.Favorite), "Download local heart updates online");

            var existing = IdentityTarget(a, "dl-02", "Different online title");
            await actions.SetFavoriteAsync(existing, true);
            var second = Local("Another private title");
            second.Path = Path.Combine(directory, "dl-02.flac");
            File.WriteAllBytes(second.Path, new byte[32]);
            var legacy = PluginDownloadStore.For(a, descriptor, existing.Online!.ExternalId)!;
            legacy.Remember(second.Path);
            legacy.CompleteImport(legacy.ReadFile()!.Value); // original three-line index, no pending marker
            await AddLocalAsync(second);
            var original = legacy.ReadFile()!.Value;
            File.WriteAllBytes(second.Path, new byte[40]);
            Check(await Link(legacy) == DownloadLinkResult.Unavailable, "Download rejects replaced file");
            legacy.Remember(second.Path);
            legacy.CompleteImport(original);
            Check(PluginDownloadStore.Pending(descriptor, sources, default).Single().ResourceId == legacy.ResourceId,
                "Download delayed completion cannot clear a newer save");
            legacy.CompleteImport(legacy.ReadFile()!.Value);
            var before = (await resolver.ResolveManyAsync([existing]))[0];
            Check(await Link(legacy) == DownloadLinkResult.Linked, "Download legacy badge joins existing versions despite tag changes");
            var after = await resolver.ResolveManyAsync([existing, new(second.Id)]);
            Check(before.MusicId == after[0].MusicId && after.All(x => x.Favorite && x.SongId == after[0].SongId),
                "Download existing online favorite and version survive merge");
            await library.Versions.SplitAsync(before.MusicId, library.Lyrics);
            Check(await Link(legacy) == DownloadLinkResult.Unchanged &&
                (await resolver.ResolveManyAsync([existing, new(second.Id)])).Select(x => x.SongId).Distinct().Count() == 2,
                "Download does not undo a manual split");
            var cue = Local("Cue segment", 1);
            cue.Path = Path.Combine(directory, "disc.flac");
            File.WriteAllBytes(cue.Path, new byte[32]);
            await AddLocalAsync(cue);
            var disc = PluginDownloadStore.For(a, descriptor, "disc")!;
            disc.Remember(cue.Path);
            Check(await Link(disc) == DownloadLinkResult.Unavailable &&
                (await resolver.ResolveManyAsync([IdentityTarget(a, "disc", "Cue segment")]))[0].MusicId == 0,
                "Download never matches an entire file to a CUE segment");
            using var stopped = new CancellationTokenSource();
            stopped.Cancel();
            try
            {
                await library.Versions.LinkDownloadAsync(download, download.ReadFile()!.Value, library.Lyrics, stopped.Token);
                throw new InvalidOperationException("An already canceled download link was accepted");
            }
            catch (OperationCanceledException) when (stopped.IsCancellationRequested) { }
            Check(await Link(download) == DownloadLinkResult.Unchanged, "Download cancel leaves the grouping gate available");
            return pair;
        }
        finally { RegisterIdentityFixture(); }

        Task<DownloadLinkResult> Link(PluginDownloadStore store) => library.Versions.LinkDownloadAsync(
            store, store.ReadFile()!.Value, library.Lyrics, default);
    }
}
