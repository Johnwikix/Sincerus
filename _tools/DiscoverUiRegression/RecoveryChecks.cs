using Microsoft.UI.Xaml;
using SQLite;
using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.Services;
using WinUIMusicPlayer.Services.RemoteSources;
using WinUIMusicPlayer.ViewModel.Pages;
using Microsoft.Extensions.Logging.Abstractions;

internal sealed partial class TestApp
{
    private async Task CheckSourceChangesAsync(DiscoverSourceOption initial)
    {
        var rows = await ShowFixtureRowAsync(SourceA, "unsubmitted");
        var oldCount = await Store.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM PlayListMusic");
        var target = MainModel.AllPlayList[0].Id;
        // Change the actual selection, with no browse request available on the new scope.
        var pending = ClickAsync(BoundButton(rows.AddToPlaylistCommand, rows));
        await AwaitPickerAsync(pending);
        var alternate = Model.SourceOptions.Single(s => s.SourceId == SourceB.Id);
        try
        {
            Model.SelectedSource = alternate;
            await pending.WaitAsync(TimeSpan.FromSeconds(8));
            await UntilAsync(() => !Model.IsLoading, "M10 switching source completed");
            Check(await Store.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM RemoteTrack WHERE Href='unsubmitted'") == 0,
                "M10 switching source cancels the active discovery picker before persistence");
        }
        finally
        {
            SelectOffline(initial);
        }

        foreach (var (label, sql) in new[]
        {
            ("disabled", "UPDATE WebDavSource SET Enabled=0 WHERE Id=?"),
            ("account", "UPDATE WebDavSource SET UserName='changed',ConfigurationRevision=ConfigurationRevision+1 WHERE Id=?"),
            ("deleted", "DELETE FROM WebDavSource WHERE Id=?")
        })
        {
            var source = new WebDavSource
            {
                Kind = RemoteSourceKind.Plugin,
                Name = label,
                ProviderId = "fixture",
                ApprovedPermissionsHash = SourceA.ApprovedPermissionsHash
            };
            await Store.InsertAsync(source);
            var card = await ShowFixtureRowAsync(source, label);
            var operation = ClickAsync(BoundButton(card.AddToPlaylistCommand, card));
            await AwaitPickerAsync(operation);
            await Store.ExecuteAsync(sql, source.Id);
            await ConfirmExistingPlaylistAsync(target);
            await operation.WaitAsync(TimeSpan.FromSeconds(10));
            Check(await Store.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM RemoteTrack WHERE SourceId=?", source.Id) == 0 &&
                await Store.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM PlayListMusic") == oldCount,
                $"M10 {label} while choosing a destination does not save a version or membership");
            await Store.ExecuteAsync("DELETE FROM WebDavSource WHERE Id=?", source.Id);
            Actions.IsOpen = false;
        }
        Model.SearchGroups.Clear();
        Set(Model, nameof(Model.IsInSearchMode), false);
        Invoke(Model, "NotifyContentState");
        await UntilAsync(() => Subscribers() == 0, "M10 changed sources detached from the view");
    }

    private async Task<DiscoverItemViewModel> ShowFixtureRowAsync(WebDavSource source, string id)
    {
        var rows = (List<DiscoverItemViewModel>)Invoke(Model, "MapItems", source,
            new[] { new OnDemandItem(id, "track", "云端录音", "", "", true) })!;
        Model.SearchGroups.Clear();
        Model.SearchGroups.Add(new(source, rows, null, null, false, Model.ViewAllFromSourceCommand));
        Set(Model, nameof(Model.IsInSearchMode), true);
        Invoke(Model, "NotifyContentState");
        Root.UpdateLayout();
        await UntilAsync(() => Subscribers() == 1, "M10 active row projection");
        return rows.Single();
    }

    private static string QueueFile => Path.Combine(LibraryRoot, "test-queue.json");

    private static object CheckpointStore() => Activator.CreateInstance(
        typeof(PlaybackStatePersistence).Assembly.GetType("WinUIMusicPlayer.Services.PlaybackCheckpointStore", true)!,
        new object[] { QueueFile })!;

    private static void SaveQueue()
    {
        State.Queue.Sequential[1].Isrc = "USABC2600001";
        var persistence = new PlaybackStatePersistence(Database, MainModel, NullLogger<PlaybackStatePersistence>.Instance);
        Invoke(persistence, "InitializeSelection");
        var snapshot = (SavePlayState)Invoke(persistence, "Capture", WinUIMusicPlayer.App.MainWindow)!;
        Check(snapshot.QueueOnlineItems?.Length == 4 && snapshot.CurrentQueueEntryId == State.Queue.CurrentEntryId,
            "M09 actual checkpoint captures all four non-live remote occurrences");
        Check(snapshot.QueueOnlineItems![0].Isrc == "USABC2600001" &&
            snapshot.QueueOnlineItems[0].PreferredQuality == State.Queue.Sequential[1].OnlineTrack!.PreferredQuality,
            "M09 capture persists recording identity and per-track quality");
        snapshot.QueueOnlineItems[0].PreferredQuality = "320k";
        Invoke(CheckpointStore(), "Write", snapshot);
    }

    private static async Task CheckRestoredAndOfflineAsync()
    {
        // Dispose every row and the SQLite pool connection before reading the saved queue.
        // No app startup path may open the actual user's playback checkpoint or library.
        await UntilAsync(() => Subscribers() == 0, "M07 recycled rows retain subscriptions");
        Log("PASS M07 reverse subscriptions released before reopening");
        await Store.CloseAsync();
        Store = await OpenFixtureAsync(Database);
        var saved = (SavePlayState)Invoke(CheckpointStore(), "Read", (object?)null)!;
        var loaded = await (Task<List<Music>>)Invoke(Database, "LoadPlayList", MainModel.SongsSource, saved)!;
        Check(loaded[1].Isrc == "USABC2600001" && loaded[1].OnlineTrack?.PreferredQuality == "320k",
            "M09 reopen restores recording identity and explicit quality");
        Check(loaded.Count == 6 && loaded[0].IsLocal && loaded[1].SourceId == SourceA.Id && loaded[2].SourceId == SourceA.Id &&
            loaded[3].SourceId == (IsMatrix ? SourceA.Id : SourceB.Id) && loaded[4].SourceId == SourceB.Id && loaded[5].IsCueTrack &&
            loaded.All(row => !row.IsLiveStream) && saved.QueueEntryIds![2] == saved.CurrentQueueEntryId &&
            saved.QueueRequestedVersionIds![5] == loaded[5].Id,
            "M09 reopened checkpoint retains duplicate occurrences, both sources, current selection and CUE, excluding radio");
        if (Scenario == "library")
        {
            foreach (var item in saved.QueueOnlineItems!) item.SourceIdentity = null;
            var legacy = await (Task<List<Music>>)Invoke(Database, "LoadPlayList", MainModel.SongsSource, saved)!;
            var observer = new object();
            await Actions.Projection.AttachAsync(observer, legacy);
            Check(legacy.Count == loaded.Count && legacy[1].IsFavorite && legacy[2].IsFavorite &&
                legacy[1].OnlineTrack!.SourceIdentity is null,
                "M09 legacy public source without login or configuration can restore existing favorite mappings");
            Actions.Projection.Detach(observer);
        }
        var owner = new object();
        await Actions.Projection.AttachAsync(owner, loaded);
        Check(loaded[1].IsFavorite && loaded[2].IsFavorite && loaded[3].IsFavorite == IsMatrix && !loaded[4].IsFavorite,
            "M07 restored non-library tracks rehydrate favorite state from reopened SQLite");
        Actions.Projection.Detach(owner);
        int id = await Store.ExecuteScalarAsync<int>("SELECT MusicId FROM RemoteTrack WHERE SourceId=? AND Href='same'", SourceA.Id);
        var library = MainModel.SongsSource.Single(row => row.Id == id);
        int listId = MainModel.AllPlayList[0].Id;
        int entry = await Store.ExecuteScalarAsync<int>("SELECT Id FROM PlayListMusic WHERE PlayListId=?", listId);
        Check(id > 0 && entry > 0 && library.IsFavorite, "M10 committed favorite and membership survive leaving discovery");
        await Store.ExecuteAsync("UPDATE WebDavSource SET Enabled=0 WHERE Id=?", SourceA.Id);
        try
        {
            await Actions.SetFavoritesAsync(new[] { library }, false);
            await Database.RemovePlaylistEntriesAsync(listId, new[] { entry });
            await UntilAsync(() => !MainModel.FavoriteSongs.Any(row => row.Id == id), "offline favorite list");
            Check(await Store.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM PlayListMusic WHERE Id=?", entry) == 0 &&
                !await Store.ExecuteScalarAsync<bool>("SELECT IsFavorite FROM Song WHERE Id=?", library.SongId) &&
                MainModel.AllPlayList.First(p => p.Id == listId).SongCount == 0 && Subscribers() == 0,
                "M10 offline unlove and exact removal use local identities only, no stale subscriptions");
        }
        finally { await Store.ExecuteAsync("UPDATE WebDavSource SET Enabled=1 WHERE Id=?", SourceA.Id); }
    }
}
