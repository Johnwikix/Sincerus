using System.Collections;
using System.Diagnostics;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.Services;
using WinUIMusicPlayer.View;
using WinUIMusicPlayer.View.Controls;
using WinUIMusicPlayer.ViewModel;
using WinUIMusicPlayer.ViewModel.Pages;

internal sealed partial class TestApp
{
    // Read only retained production fields. Avoid requiring a test-only Count getter in the linked app.
    private static int Subscribers() => ((IEnumerable)typeof(MusicStateIndex)
        .GetField("_active", InstanceMembers)!.GetValue(Hearts)!).Cast<object>().Count();

    private static int Owners()
    {
        var projection = (MusicActionProjection)Host.GetService(typeof(MusicActionProjection))!;
        return ((IDictionary)typeof(MusicActionProjection).GetField("_owners", InstanceMembers)!.GetValue(projection)!).Count;
    }

    private int RealizedRows() => ((IDictionary)typeof(DiscoverPage)
        .GetField("_realized", InstanceMembers)!.GetValue(Page)!).Count;

    private Button BoundButton(IAsyncRelayCommand command, object argument)
    {
        // ItemsRepeater may keep recycled templates in the visual tree at negative coordinates.
        // Select the actual on-screen command target, not a cached container.
        var candidates = Visible(Page).OfType<Button>().Where(b => ReferenceEquals(b.Command, command) &&
            ReferenceEquals(b.CommandParameter, argument) && b.IsLoaded && b.ActualWidth > 0).ToArray();
        var active = candidates.Where(b =>
        {
            var pt = b.TransformToVisual(Page).TransformPoint(default);
            return pt.X + b.ActualWidth > 0 && pt.Y + b.ActualHeight > 0 && pt.X < Page.ActualWidth && pt.Y < Page.ActualHeight;
        }).ToArray();
        if (active.Length != 1) Log("Visible button candidates " + string.Join(" ", candidates.Select(b =>
            $"{b.TransformToVisual(Page).TransformPoint(default)} {b.ActualWidth}x{b.ActualHeight}")));
        return active.Single();
    }

    private static async Task ClickAsync(Button button)
    {
        Check(button.IsEnabled && button.Command is IAsyncRelayCommand && button.Command.CanExecute(button.CommandParameter),
            "bound button is enabled");
        await ((IAsyncRelayCommand)button.Command).ExecuteAsync(button.CommandParameter);
    }

    private async Task CheckActionsAsync(IReadOnlyList<DiscoverItemViewModel> rows, Music remote)
    {
        var first = rows[0];
        var second = rows[3];
        var a = first.PreviewMusic;
        var playing = second.PreviewMusic;
        var local = MainModel.SongsSource.First(m => m.IsLocal && !m.IsCueTrack);
        var cue = MainModel.SongsSource.First(m => m.IsCueTrack);
        var queue = State.Queue;
        queue.Replace([local, a, playing, remote, rows[1].PreviewMusic, cue]);
        long selected = queue.EntryIdAt(2);
        queue.SelectEntry(selected, playing);
        queue.SetRequestedVersion(queue.EntryIdAt(5), cue.Id);
        var order = queue.CaptureOrderIds();
        var requested = queue.CaptureRequestedVersions();
        MainModel.CurrentPlayingMusic = playing;
        State.Playback.CurrentPlayingTime = TimeSpan.FromSeconds(11);
        using var tray = CreateModel<TrayViewModel>();
        var stamp = MusicIdentityResolver.CaptureStamp(SourceA);
        var target = MusicIdentityResolver.FromMusic(playing, stamp);
        int expectedOwners = Scenario == "matrix-aggregate" ? 7 : IsMatrix ? 4 : 5;
        await UntilAsync(() => Hearts.TryGet(target, out _) && Subscribers() == expectedOwners,
            $"M07 {Scenario} realization, expected {expectedOwners} owners");
        var left = BoundButton(Model.ToggleFavoriteOrPinCommand, first);
        var right = BoundButton(Model.ToggleFavoriteOrPinCommand, second);
        // The artist row isn't a music target. Each live track/radio and the playback bar owns one subscription.
        int visibleHearts = Visible(Page).OfType<Button>().Count(b => b.IsLoaded &&
            b.Command == Model.ToggleFavoriteOrPinCommand && b.CommandParameter is DiscoverItemViewModel);
        Check((IsMatrix ? visibleHearts == expectedOwners - 1 : RealizedRows() == 5) &&
            Owners() == expectedOwners && Subscribers() == expectedOwners,
            $"M07 realized={visibleHearts} owners={Owners()} subscriptions={Subscribers()} including the playback bar");
        var before = await Store.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM Song WHERE IsFavorite=1");
        int notifications = 0;
        void Changed() => notifications++;
        MainModel.SharedFavoriteChanged += Changed;
        try
        {
            async Task ConfirmAsync(string origin, bool favorite, int expected)
            {
                await UntilAsync(() => notifications >= expected && MainModel.FavoriteSongs.Count == before + (favorite ? 1 : 0),
                    $"M07 {origin} {Actions.Message}");
                Root.UpdateLayout();
                var id = await Store.ExecuteScalarAsync<int>("SELECT MusicId FROM RemoteTrack WHERE SourceId=? AND Href='same'", SourceA.Id);
                Log($"M07 publish={notifications} state={Subscribers()} id={id} tray={tray.IsCurrentFavorite} " +
                    $"first={a.IsFavorite} second={playing.IsFavorite} remote={remote.IsFavorite} " +
                    $"library={MainModel.FavoriteSongs.Any(m => m.Id == id)} left={((FontIcon)left.Content).Glyph == first.FavoriteGlyph(favorite)} " +
                    $"right={((FontIcon)right.Content).Glyph == second.FavoriteGlyph(favorite)}");
                Check(id > 0 && (await Store.ExecuteScalarAsync<bool>(
                    "SELECT IsFavorite FROM Song WHERE Id=(SELECT SongId FROM Music WHERE Id=?)", id)) == favorite &&
                    MainModel.FavoriteSongs.Any(m => m.Id == id) == favorite && tray.IsCurrentFavorite == favorite &&
                    first.PreviewMusic.IsFavorite == favorite && second.PreviewMusic.IsFavorite == favorite && !remote.IsFavorite &&
                    ((FontIcon)left.Content).Glyph == first.FavoriteGlyph(favorite) &&
                    ((FontIcon)right.Content).Glyph == second.FavoriteGlyph(favorite) && notifications == expected,
                    $"M07 {origin}: two hearts, tray, library, SQLite, other instance isolated, publication #{expected}");
            }

            await ClickAsync(left);
            await ConfirmAsync("discovery", true, 1);
            await CaptureElementAsync(Root, "shared-favorite");
            await ((IAsyncRelayCommand)MainModel.DisplayedPlaybackMusic!.UpdateFavouriteCommand).ExecuteAsync(playing);
            await ConfirmAsync("playback bar", false, 2);
            await CaptureElementAsync(Root, "shared-unfavorite");

            var home = new HomeSongPreview { Song = new HomeSong(a, "收藏回归", new[] { a }, null!) };
            await ClickHeartAsync(home, a);
            await ConfirmAsync("home preview", true, 3);
            Check(tray.ToggleFavoriteCommand.CanExecute(null), "M07 tray toggle enabled");
            tray.ToggleFavoriteCommand.Execute(null);
            await ConfirmAsync("tray command", false, 4);

            var details = CreateDetails(playing);
            await ClickHeartAsync(details, playing);
            await ConfirmAsync("song details", true, 5);
            var saved = MainModel.FavoriteSongs.Single(m => m.Id == HeartsId());
            await ClickHeartAsync(new MusicListRowControl { Music = saved }, saved);
            await ConfirmAsync("favorites list", false, 6);

            await ClickAsync(right);
            await ConfirmAsync("second occurrence", true, 7);
            var addButton = BoundButton(second.AddToPlaylistCommand, second);
            await CancelFromEntryAsync("discovery", addButton, () => ClickAsync(addButton));
            var save = ClickAsync(addButton);
            int playlist = MainModel.AllPlayList[0].Id;
            await ConfirmExistingPlaylistAsync(playlist);
            await save;
            Check(await Store.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM PlayListMusic WHERE PlayListId=?", playlist) == 1 &&
                queue.CurrentEntryId == selected && order.SequenceEqual(queue.CaptureOrderIds()) &&
                requested.SequenceEqual(queue.CaptureRequestedVersions()) && queue.Playing[2] == playing &&
                State.Playback.CurrentPlayingTime == TimeSpan.FromSeconds(11) && notifications == 7,
                "M09 favorite and playlist preserve the second occurrence, queue order, CUE version and position");
            int persisted = await Store.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM PlayListMusic");
            // The matrix always queues a currently visible row, including single-source layouts.
            var next = IsMatrix ? first : Model.SearchGroups.Single(group => group.Source.Id == SourceB.Id).Items[0];
            Model.PlayNextItemCommand.Execute(next);
            Check(queue.Playing.Count == 7 && queue.Playing[3] == next.PreviewMusic && queue.CurrentEntryId == selected &&
                await Store.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM PlayListMusic") == persisted,
                "M09 play-next only updates the queue");
            SaveQueue();
            if (!IsMatrix) await MeasureFavoriteAsync(left, right, tray, HeartsId());
            int HeartsId() => Hearts.TryGet(target, out var current) ? current!.MusicId : 0;
        }
        finally
        {
            MainModel.SharedFavoriteChanged -= Changed;
            MainModel.CurrentPlayingMusic = null;
            queue.Replace(null);
        }
    }

    private async Task ClickHeartAsync(FrameworkElement control, Music song)
    {
        Root.Children.Add(control);
        try
        {
            Root.UpdateLayout();
            await Task.Delay(90);
            var button = Visible(control).OfType<Button>().Single(b => ReferenceEquals(b.Command, song.UpdateFavouriteCommand)
                && ReferenceEquals(b.CommandParameter, song));
            await ClickAsync(button);
        }
        finally { Root.Children.Remove(control); }
    }

    private static MusicDetailControl CreateDetails(Music song)
    {
        var tasks = (ApplicationTasks)Host.GetService(typeof(ApplicationTasks))!;
        var lyrics = new LyricsEditorViewModel(song, Database, new(), null!, tasks);
        var editor = new MusicDetailsEditorViewModel(song, Database, lyrics, null!, null!, NullLogger<MusicDetailsEditorViewModel>.Instance);
        var spectrum = new SpectrogramViewModel(song, MainModel, null!, NullLogger.Instance);
        return new MusicDetailControl
        {
            ViewModel = new MusicDetailsViewModel(editor, MainModel, Database, null!, NullLogger.Instance, song.PlayCommand, song, spectrum)
        };
    }
}
