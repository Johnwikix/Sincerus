using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using SourcePluginRegression;
using SQLite;
using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.Services;
using WinUIMusicPlayer.Services.Online;
using WinUIMusicPlayer.Services.RemoteSources;
using WinUIMusicPlayer.Services.WebDav;
using WinUIMusicPlayer.State;

internal sealed partial class Fixture
{
    private async Task SaveMatrixAsync()
    {
        try
        {
            foreach (string name in DiscoveryMatrix.Cases)
            {
                using var test = new DiscoveryMatrix(directory, name);
                test.Install(MusicSourceProviderRegistry.Default);
                await SaveCaseAsync(test);
            }
        }
        finally { RegisterIdentityFixture(); }
    }

    private async Task SaveCaseAsync(DiscoveryMatrix test)
    {
        string tag = "D06 " + test.Scenario;
        var source = test.CreateSource();
        await db.InsertAsync(source);
        int lists = await db.Table<PlayList>().CountAsync();
        int tracks = await db.Table<RemoteTrack>().CountAsync();
        int events = publication.Publications;
        var session = await test.ConnectAsync(source);
        var provider = test.Provider;
        var collection = await provider.GetCollectionAsync(session, "playlist", "remote", null, 50, default);
        int pageSize = test.Scenario == "aggregate" ? 8 : 30;
        var rows = (await provider.SearchAsync(session, "声景", "track", null, pageSize, default)).Items;
        var music = rows.Select(row => OnlineTrackProjection.ToEphemeralMusic(source, row)).ToArray();
        Check(collection.Meta.Id == "remote" && music.Length == 4 &&
            music[0].OnlineTrack!.ExternalId == "same" && music[1].IsLiveStream &&
            music[3].OnlineTrack!.ExtraMetaJson == test.Metadata && await db.Table<PlayList>().CountAsync() == lists &&
            await db.Table<RemoteTrack>().CountAsync() == tracks, tag + " Jint collection and search without import");

        var queue = new PlaybackQueueState();
        queue.Replace([music[0], music[3]]);
        var order = queue.CaptureEntryIds();
        queue.SelectEntry(order[1], music[3]);
        var stamp = MusicIdentityResolver.CaptureStamp(source);
        var target = MusicIdentityResolver.FromMusic(music[3], stamp);
        var radio = MusicIdentityResolver.FromMusic(music[1], stamp);

        var spoof = await actions.AddToPlaylistAsync([target], new(int.MaxValue));
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        var cancelled = await actions.AddToPlaylistAsync([target], new(NewName: tag), cancellation.Token);
        Check(spoof.Items.Single().Status == MusicActionStatus.Stale &&
            cancelled.Items.Single().Status == MusicActionStatus.Canceled &&
            publication.Publications == events && await db.Table<PlayList>().CountAsync() == lists &&
            await db.Table<RemoteTrack>().CountAsync() == tracks, tag + " M08 false destination and cancel are read-only");

        var pinned = await actions.SetPinnedAsync(radio, true);
        var removed = await actions.SetPinnedAsync(radio, false);
        Check(pinned.Items.Single().Pinned && !removed.Items.Single().Pinned && !actions.GetCapabilities(radio).CanAddToPlaylist &&
            await db.Table<RemoteTrack>().CountAsync() == tracks, tag + " M07 live-only pin and unpin");

        int snapshot = publication.Publications;
        var saved = (await actions.SetFavoriteAsync(target, true)).Items.Single();
        var repeats = await new MusicIdentityResolver(library).ResolveManyAsync(
            [MusicIdentityResolver.FromMusic(music[0], stamp), target]);
        var unsaved = (await actions.SetFavoriteAsync(new(saved.MusicId), false)).Items.Single();
        Check(saved.Favorite && saved.MusicId > 0 && repeats.All(x => x.Favorite && x.MusicId == saved.MusicId) &&
            !unsaved.Favorite && publication.Publications == snapshot + 2, tag + " M07 shared song and two publications");

        var receipt = await actions.AddToPlaylistAsync([target], new(NewName: tag));
        var again = await actions.AddToPlaylistAsync([target], new(receipt.PlaylistId));
        var member = (await MembersAsync(receipt.PlaylistId)).Single();
        Check(receipt.CreatedPlaylist && member.MusicId == saved.MusicId && member.SongId == saved.SongId &&
            again.Items.Single().Status == MusicActionStatus.Unchanged && await db.Table<PlayList>().CountAsync() == lists + 1 &&
            await db.Table<RemoteTrack>().CountAsync() == tracks + 1 && publication.Publications == snapshot + 3,
            tag + " M08 one version, playlist, relation and publication despite duplicate");

        int revision = await RevisionAsync();
        queue.InsertNext(music[3], [music[1]]);
        Check(queue.CurrentEntryId == order[1] && queue.SequentialEntryIdAt(0) == order[0] &&
            queue.SequentialEntryIdAt(1) == order[1] && ReferenceEquals(queue.Playing[2], music[1]) &&
            music[3].Id == 0 && await RevisionAsync() == revision, tag + " M09 exact occurrence and queue-only insert");

        await db.ExecuteAsync("UPDATE WebDavSource SET Enabled=0 WHERE Id=?", source.Id);
        var denied = await actions.AddToPlaylistAsync([target], new(NewName: tag + "-denied"));
        Check(denied.Items.Single().Status is MusicActionStatus.Denied or MusicActionStatus.Stale &&
            await RevisionAsync() == revision && publication.Publications == snapshot + 3 &&
            await db.Table<PlayList>().CountAsync() == lists + 1, tag + " M10 disabled instance rejected by current DB state");
        await db.ExecuteAsync("UPDATE WebDavSource SET Enabled=1 WHERE Id=?", source.Id);
        if (test.Scenario == "active")
            Check((await actions.SetPinnedAsync(radio, true)).Items.Single().Pinned, "M07 save radio metadata for reopen");
    }

    internal static async Task CheckMatrixReopenAsync(SQLiteAsyncConnection database, string root, string? player)
    {
        foreach (string name in DiscoveryMatrix.Cases)
        {
            using var test = new DiscoveryMatrix(root, name, reopen: true);
            var entry = (await database.QueryAsync<PlayListMusic>(
                "SELECT m.* FROM PlayListMusic m JOIN PlayList p ON p.Id=m.PlayListId WHERE p.Name=?", "D06 " + name)).Single();
            var track = (await database.QueryAsync<RemoteTrack>("SELECT * FROM RemoteTrack WHERE MusicId=?", entry.MusicId)).Single();
            var source = await database.GetAsync<WebDavSource>(track.SourceId);
            var music = await database.GetAsync<Music>(entry.MusicId);
            Check(source.Enabled && source.Name == "matrix-" + name && source.ProviderId == DiscoveryMatrix.Id &&
                source.ApprovedPermissionsHash == test.Provider.Descriptor.PermissionsHash &&
                track.ParentHref == test.Metadata && track.Href == "same" && music.SongId == entry.SongId &&
                music.SourceId == source.Id && !music.IsFavorite, $"D06 {name} M09 reopened exact version, metadata and source");
            if (name == "active")
            {
                var pinned = await database.Table<PinnedRadioStation>().FirstAsync(s => s.SourceId == source.Id);
                var restored = OnlineTrackProjection.ToEphemeralMusic(pinned, source);
                var metadata = MusicIdentityResolver.FromMusic(restored, MusicIdentityResolver.CaptureStamp(source)).Track;
                Check(restored.OnlineTrack is { SourceIdentity.Length: > 0 } && pinned.Subtitle == "live subtitle" && pinned.Tags == "field, water" &&
                    metadata is { Subtitle: "live subtitle", Tags: "field, water" },
                    "M07 reopened station preserves original subtitle and tags independently of artist");
            }
            if (player is not null) await ReplayCaseAsync(test, player, source, track);
        }
    }

    private static async Task ReplayCaseAsync(DiscoveryMatrix test, string player, WebDavSource source, RemoteTrack track)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(35));
        var token = deadline.Token;
        var wave = MakeTone(test.Hertz);
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        await using var origin = builder.Build();
        string path = "/" + test.Scenario + ".wav";
        origin.MapGet(path, () => Results.File(wave, "audio/wav", enableRangeProcessing: true));
        await origin.StartAsync(token);
        var endpoint = new Uri(new Uri(origin.Urls.Single()), path);
        var session = await test.ConnectAsync(source, endpoint);
        int resolutions = 0;
        var opener = ExpiringStreamOpener.ForStoredTrack(source, track, () => "auto",
            async (key, quality, metadata, reason, ct) =>
            {
                Interlocked.Increment(ref resolutions);
                var media = await test.Provider.ResolveStreamAsync(session, key, quality, metadata, reason, ct);
                if (media.Url != endpoint || media.Length != wave.Length) throw new InvalidOperationException("Unexpected test media");
                return media;
            },
            (media, from, to, foreground, ct) => test.Provider.OpenResolvedMediaAsync(session, media, from, to, foreground, ct));
        var audio = new WebDavEntry(track.Href, path, false, wave.Length, "", null);
        await using var remote = await RemoteReadSession.CreateAsync(opener.OpenAsync, audio, new(),
            "matrix-" + test.Scenario, probeRange: true, token, allowCache: false);
        await using var bridge = new WebDavPlaybackBridge(remote);
        bridge.Start();
        bridge.SetPlaying(true);
        await Task.Run(() => WithNativePlayer(player, bridge, token), token);
        Check(resolutions == 1 && remote.NetworkBytes > 0 && bridge.Error is null,
            $"D06 {test.Scenario} M09 Jint resolved once for {test.Hertz} Hz, native player read {remote.NetworkBytes} bytes");
    }
}
