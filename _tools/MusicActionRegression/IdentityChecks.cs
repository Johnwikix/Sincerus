using SQLite;
using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.Services;
using WinUIMusicPlayer.Services.Online;
using WinUIMusicPlayer.State;

internal sealed partial class Fixture
{
    private async Task IdentitiesAsync()
    {
        var first = await library.MaterializeOnDemandTrackAsync(a, Track(a, "Id", "One"));
        var second = await library.MaterializeOnDemandTrackAsync(b, Track(b, "Id", "Two"));
        var third = await library.MaterializeOnDemandTrackAsync(a, Track(a, "id", "Three"));
        var again = await library.MaterializeOnDemandTrackAsync(a, Track(a, "Id", "One"));
        Check(new[] { first.SongId, second.SongId, third.SongId }.Distinct().Count() == 3 &&
            first.Id == again.Id && await db.Table<RemoteTrack>().CountAsync() == 3,
            "M01 two sources + binary IDs create three distinct songs; repeat reuses MusicId");
        var radio = Target(a, "live", "Station", live: true);
        var pin = await actions.SetPinnedAsync(radio, true);
        var repeated = await actions.SetPinnedAsync(radio, true);
        var invalid = await actions.SetFavoriteAsync(radio, true);
        var empty = await actions.SetFavoriteAsync(Target(a, " ", "Empty"), true);
        Check(pin.Items.Single().Status == MusicActionStatus.Applied &&
            repeated.Items.Single().Status == MusicActionStatus.Unchanged &&
            invalid.Items.Single().Status == MusicActionStatus.Unsupported && empty.Items.Single().Status == MusicActionStatus.Unsupported &&
            await db.Table<Music>().CountAsync() == 3 && await library.IsRadioStationPinnedAsync(a.Id, "live"),
            "M01 radio only pinned; live and empty identifiers rejected as tracks");
        await actions.SetPinnedAsync(radio, false);
        Check(publication.Stations == 2 && await db.Table<PinnedRadioStation>().CountAsync() == 0,
            "M01 pin/unpin two notifications");

        // Simulate corrected catalog tags before the user previews a manual merge.
        await db.ExecuteAsync("UPDATE Music SET Title=? WHERE Id=?", first.Title, second.Id);
        var preview = await library.Versions.PreviewMergeAsync(first.Id, second.Id, library.Lyrics);
        await library.Versions.MergeAsync(preview, first.SongId, collapseDuplicates: false);
        await actions.SetFavoriteAsync(Target(a, "Id", "One"), true);
        int target = await PlaylistAsync("Merged");
        await actions.AddToPlaylistAsync([new(first.Id), new(second.Id)], new(target));
        Check(await library.IsMusicFavoritedAsync(second.Id) && !await library.IsMusicFavoritedAsync(third.Id)
            && (await MembersAsync(target)).Count == 1 && await db.Table<RemoteTrack>().CountAsync() == 3,
            "M01 merged identities share favorite and one playlist entry; external mappings retained");
    }

    private async Task VersionsAsync()
    {
        var local = Local("Linked");
        local.IsFavorite = true;
        local.Order = 42;
        await AddLocalAsync(local);
        var versions = library.Versions;
        await versions.SetPreferredAsync(local.Id, local.Id);
        int before = publication.Preferences;
        var result = await actions.SetFavoriteAsync(Target(a, "linked", local.Title), true);
        var online = await db.FindAsync<Music>(result.Items.Single().MusicId);
        var song = await versions.GetSongAsync(local.Id);
        Check(online is not null && online.SongId == local.SongId && song is { IsFavorite: true }
            && song.PreferredMusicId == local.Id, "M02 first online favorite auto-links to preferred local version");
        int notifications = publication.Preferences - before;
        Check(song!.FavoriteOrder == 42 && notifications == 0 && result.Items.Single().Status == MusicActionStatus.Unchanged,
            $"M02 newly linked favorite order 42 -> {song.FavoriteOrder}, preference notifications +{notifications}");
        await versions.SplitAsync(online!.Id, library.Lyrics);
        var split = await versions.GetSongAsync(online.Id);
        Check(split!.Id != local.SongId && split.IsFavorite && await library.IsMusicFavoritedAsync(local.Id),
            "M02 split preserved favorite in both songs");
        await versions.UndoAsync(await versions.GetLastOperationIdAsync(local.SongId));
        await versions.SetPreferredAsync(local.Id, online.Id);
        var restored = await versions.GetSongAsync(online.Id);
        Check(restored!.Id == local.SongId && restored.IsFavorite && restored.PreferredMusicId == online.Id,
            "M02 undo and change of preferred version preserved shared favorite");
    }

    private async Task ConcurrentActionsAsync()
    {
        var item = Target(a, "race", "Race");
        var row = await new OnlineTrackMaterializer(library).EnsureAsync(item);
        int revision = await RevisionAsync();
        int before = publication.Notifications;
        var favorites = await Task.WhenAll(Enumerable.Range(0, 10)
            .Select(_ => actions.SetFavoriteAsync(item, true)));
        Check(OneChange(favorites) && await library.IsMusicFavoritedAsync(row.MusicId),
            "M03 concurrent add-only requests return one applied and nine unchanged");
        int writes = await RevisionAsync() - revision;
        Check(writes == 1 && publication.Notifications - before == 1,
            $"M03 ten concurrent add-only requests: revision +{writes}, sync notifications +{publication.Notifications - before}");

        int target = await PlaylistAsync("Concurrent");
        revision = await RevisionAsync();
        before = publication.Notifications;
        int publications = publication.Publications;
        var playlists = await Task.WhenAll(Enumerable.Range(0, 10)
            .Select(_ => actions.AddToPlaylistAsync([item], new(target))));
        Check(OneChange(playlists) && (await MembersAsync(target)).Count == 1,
            "M03 ten concurrent playlist adds retain one member");
        writes = await RevisionAsync() - revision;
        Check(writes == 1 && publication.Notifications - before == 1 && publication.Publications - publications == 1,
            $"M03 ten playlist adds: revision +{writes}, sync notifications +{publication.Notifications - before}, refresh calls +{publication.Publications - publications}");

        static bool OneChange(MusicActionResult[] results) =>
            results.Count(x => x.Items.Single().Status == MusicActionStatus.Applied) == 1 &&
            results.Count(x => x.Items.Single().Status == MusicActionStatus.Unchanged) == 9;
    }

    private async Task PlaylistOrderAsync()
    {
        int target = await PlaylistAsync("Order");
        var old = await AddLocalAsync(Local("Existing"));
        var first = await AddLocalAsync(Local("A", 1));
        var second = await AddLocalAsync(Local("B", 2));
        var third = await AddLocalAsync(Local("C"));
        await db.InsertAllAsync(new[]
        {
            new PlayListMusic { PlayListId = target, Order = 1, MusicId = old.Id, SongId = old.SongId },
            new PlayListMusic { PlayListId = target, Order = 2, MusicId = old.Id, SongId = old.SongId },
            new PlayListMusic { PlayListId = target, Order = 3, RemoteTrackGuid = "pending", RemoteSourceId = b.Id }
        });
        var original = await MembersAsync(target);
        var result = await actions.AddToPlaylistAsync([new(old.Id), new(first.Id, PinCue: true),
            new(first.Id, PinCue: true), new(), new(second.Id, PinCue: true), new(third.Id)], new(target));
        Check(result.Items.Count == 6 && result.Items[0].Reason == "AlreadyExists" && result.Items[2].Reason == "Duplicate"
            && result.Items[3].Status == MusicActionStatus.Unsupported &&
            result.Items.Count(x => x.Status == MusicActionStatus.Applied) == 3, "M04 per-item batch accounting");
        var members = await MembersAsync(target);
        Check(members.Count == 6 && members.Skip(3).Select(x => x.Id).SequenceEqual(original.Select(x => x.Id))
            && members.Count(x => x.RequestedMusicId == x.MusicId) == 2,
            "M04 old duplicates and sync placeholder retained; both CUE tracks pinned");
        int[] orders = new[] { first, second, third }.Select(m => members.Single(x => x.MusicId == m.Id).Order).ToArray();
        Check(orders.SequenceEqual([6, 5, 4]), $"M04 m=3 new A,B,C orders={string.Join(',', orders)} (target 6,5,4)");

        int secondOccurrence = original[2].Id;
        await library.UpdatePlayListMusicOrderBatch(target,
            [new PlayListMusicItem { EntryId = secondOccurrence, Music = old, PlayListOrder = 7 }]);
        var moved = await MembersAsync(target);
        Check(moved[0].Id == secondOccurrence && moved[^1].Id == original[1].Id,
            "M04 only second historical occurrence moved");
        await library.RemovePlaylistEntriesAsync(target, [secondOccurrence]);
        Check((await MembersAsync(target)).Select(x => x.Id).SequenceEqual(moved.Skip(1).Select(x => x.Id)),
            "M04 removal kept other occurrence and sync placeholder");

        int revision = await RevisionAsync();
        await db.ExecuteAsync("UPDATE PlayListMusic SET SongId=0 WHERE Id=?", original[1].Id);
        var legacy = await actions.AddToPlaylistAsync([new(old.Id)], new(target));
        Check(legacy.Items.Single().Reason == "AlreadyExists" && revision == await RevisionAsync(),
            "M04 legacy member missing SongId deduplicates by reliable version without rewriting history");
    }
}
