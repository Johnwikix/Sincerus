using System.Runtime.InteropServices;
using WinUIMusicPlayer.View.Controls;
using WinUIMusicPlayer.ViewModel;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.Services;
using WinUIMusicPlayer.Services.Online;
using WinUIMusicPlayer.Utils;
using WinUIMusicPlayer.View.SubView;

internal sealed partial class TestApp
{
    private async Task CheckEmptyPlaylistPickerAsync()
    {
        Check(await Store.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM PlayList") == 0, "M08 isolated empty library");
        var anchor = new Button { Content = "M08 keyboard origin" };
        Root.Children.Add(anchor);
        try
        {
            await Task.Delay(80);
            Check(anchor.Focus(FocusState.Keyboard), "M08 keyboard origin receives focus");
            var target = new MusicActionTarget(Online: new(SourceA.Id > 0 ? SourceA.Id : 1, SourceA.ProviderId, "track", "preview"),
                Stamp: new(0), Track: new("Preview title", "Fixture", "", "", ""));
            var opening = Picker.PickAsync(new MusicIdentity[] { new(target, 0, 0, false, false) }, Root.XamlRoot, default);
            var dialog = await AwaitPickerAsync(opening);
            var name = PickerPart<TextBox>(dialog, "NameTextBox");
            Check(PickerPart<ComboBox>(dialog, "PlaylistDestinationBox").Items.Count == 1 &&
                PickerPart<Button>(dialog, "ImportM3u8Button").Visibility == Visibility.Collapsed &&
                name.Visibility == Visibility.Visible && !PickerPart<Button>(dialog, "ConfirmButton").IsEnabled,
                "M08 no writable target offers local creation only, empty name blocked");
            Check(AutomationProperties.GetName(name).Contains("Preview title"), "M08 accessible new-name prompt includes title");
            await EnterPlaylistNameAsync(name, "   ");
            Check(!PickerPart<Button>(dialog, "ConfirmButton").IsEnabled, "M08 whitespace rejected");
            await SendPickerKeyAsync(name, 0x1B);
            Check(await opening.WaitAsync(TimeSpan.FromSeconds(5)) is null, "M08 Esc cancels without destination");
            await UntilAsync(() => ReferenceEquals(FocusManager.GetFocusedElement(Root.XamlRoot), anchor), "M08 focus return");
            Check(await Store.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM PlayList") == 0 &&
                await Store.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM Music") == 0,
                "M08 focus restored, Esc did not create a playlist or materialize a track");
        }
        finally { Root.Children.Remove(anchor); }
    }

    private async Task CheckOnlinePlaylistPickerAsync(Music track)
    {
        var service = (OnlineDiscoveryService)Host.GetService(typeof(OnlineDiscoveryService))!;
        var picker = new PlaylistPicker(Database, service);
        var target = MusicIdentityResolver.FromMusic(track, MusicIdentityResolver.CaptureStamp(SourceA));
        var selection = new MusicIdentity[] { new(target, 0, 0, false, false) };
        int before = await Store.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM PlayListMusic");
        var opening = picker.PickAsync(selection, Root.XamlRoot, default);
        var dialog = await AwaitPickerAsync(opening);
        var online = PickerPart<Button>(dialog, "OnlinePlaylistButton");
        Check(online.Visibility == Visibility.Visible && !string.IsNullOrWhiteSpace(AutomationProperties.GetName(online)) &&
            !Calls.Snapshot().Any(x => x.StartsWith("picker|")), "M08 online picker waits for an explicit action");
        await SendPickerKeyAsync(online, 0x0D);
        Check(await opening.WaitAsync(TimeSpan.FromSeconds(8)) is null &&
            Calls.Snapshot().Count(x => x.StartsWith($"picker|{target.Online!.ExternalId}|")) == 1 &&
            before == await Store.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM PlayListMusic"),
            "M08 online picker gets one track and returns no local destination");
    }

    private async Task CheckPlaylistPickerAsync()
    {
        Music[] local = MainModel.SongsSource.Where(x => x.SourceId == 0 && x.SongId > 0).Take(2).ToArray();
        var one = new MusicIdentity(new(local[0].Id), local[0].Id, local[0].SongId, true, false);
        var other = new MusicIdentity(new(local[1].Id), local[1].Id, local[1].SongId, true, false);
        MusicIdentity[] mixed = [one, other, new(new(), 0, 0, false, false, MusicActionStatus.Unsupported)];
        var first = new PlayList { Name = "Picker duplicate" };
        var second = new PlayList { Name = first.Name, CreationOrigin = PlaylistCreationOrigin.M3u8 };
        await Store.RunInTransactionAsync(tx =>
        {
            tx.Insert(first, typeof(PlayList));
            tx.Insert(second, typeof(PlayList));
            tx.Insert(new PlayListMusic { PlayListId = first.Id, MusicId = one.MusicId, SongId = one.SongId }, typeof(PlayListMusic));
        });
        try
        {
            var opening = Picker.PickAsync(mixed, Root.XamlRoot, default);
            var dialog = await AwaitPickerAsync(opening);
            var box = PickerPart<ComboBox>(dialog, "PlaylistDestinationBox");
            int firstIndex = ChoiceIndex(box, first.Id);
            int secondIndex = ChoiceIndex(box, second.Id);
            Check(firstIndex != secondIndex && box.Items[firstIndex].ToString()!.Contains(first.Name) &&
                box.Items[secondIndex].ToString()!.Contains(first.Name), "M08 duplicate names distinguished by ID");
            var action = PickerPart<Button>(dialog, "ConfirmButton");
            string spoken = AutomationProperties.GetName(action);
            Check(spoken.Contains(local[0].Title) && spoken.Contains(string.Format(ToolUtils.GetString("PlaylistPickerSummary"), 2, 3, 1))
                && spoken.Contains(ToolUtils.GetString("FlyoutAddToPlaylist")), "M08 spoken action includes song and 2/3 eligible");
            var name = PickerPart<TextBox>(dialog, "NameTextBox");
            box.SelectedIndex = 0;
            await EnterPlaylistNameAsync(name, "  PICKER duplicate  ");
            Check(!action.IsEnabled && Status(dialog) == ToolUtils.GetString("PlaylistPickerDuplicate"),
                "M08 case-insensitive duplicate name blocked after trimming");
            box.SelectedIndex = firstIndex;
            string Coverage(int count, int total) =>
                string.Format(ToolUtils.GetString("PlaylistPickerCoverage"), count, total);
            Check(Status(dialog) == Coverage(1, 2) && AutomationProperties.GetName(action).Contains(Coverage(1, 2)) &&
                box.Items[firstIndex].ToString()!.Contains(Coverage(1, 2)) &&
                box.Items[secondIndex].ToString()!.Contains(Coverage(0, 2)),
                "M08 actual destination coverage and spoken partial total");
            box.SelectedIndex = secondIndex;
            await Task.Delay(100);
            Check(Status(dialog) == Coverage(0, 2), "M08 empty destination updates coverage");
            await CaptureElementAsync(dialog, "picker-mixed");
            await SendPickerKeyAsync(action, 0x0D);
            Check((await opening.WaitAsync(TimeSpan.FromSeconds(5)))?.PlaylistId == second.Id,
                "M08 one Enter returns only the selected duplicate ID");

            opening = Picker.PickAsync(mixed, Root.XamlRoot, default);
            dialog = await AwaitPickerAsync(opening);
            box = PickerPart<ComboBox>(dialog, "PlaylistDestinationBox");
            box.SelectedIndex = ChoiceIndex(box, second.Id);
            await Store.ExecuteAsync("DELETE FROM PlayList WHERE Id=?", second.Id);
            await SendPickerKeyAsync(PickerPart<Button>(dialog, "ConfirmButton"), 0x0D);
            var replacement = await AwaitPickerAsync(opening, dialog);
            Check(Status(replacement) == ToolUtils.GetString("PlaylistPickerDeleted") &&
                !PickerPart<ComboBox>(replacement, "PlaylistDestinationBox").Items.Cast<string>().Any(s => IsChoice(s, second.Id)),
                "M08 deleted destination rejected and picker reloaded");
            await SendPickerKeyAsync(PickerPart<Button>(replacement, "CancelButton"), 0x1B);
            Check(await opening.WaitAsync(TimeSpan.FromSeconds(5)) is null, "M08 can cancel after stale target");

            opening = Picker.PickAsync(new[] { one, one }, Root.XamlRoot, default);
            dialog = await AwaitPickerAsync(opening);
            box = PickerPart<ComboBox>(dialog, "PlaylistDestinationBox");
            box.SelectedIndex = ChoiceIndex(box, first.Id);
            Check(Status(dialog) == Coverage(1, 1), "M08 full coverage counts duplicate selections once");
            await SendPickerKeyAsync(PickerPart<Button>(dialog, "CancelButton"), 0x1B);
            Check(await opening is null, "M08 duplicate coverage cancellation");

            await Store.ExecuteAsync("PRAGMA query_only=ON");
            try
            {
                opening = Picker.PickAsync(mixed, Root.XamlRoot, default);
                dialog = await AwaitPickerAsync(opening);
                Check(!PickerPart<Button>(dialog, "ConfirmButton").IsEnabled &&
                    !PickerPart<ComboBox>(dialog, "PlaylistDestinationBox").IsEnabled &&
                    Status(dialog) == ToolUtils.GetString("PlaylistPickerReadOnly"), "M08 read-only reason, no creation or writes");
                await SendPickerKeyAsync(PickerPart<Button>(dialog, "CancelButton"), 0x1B);
                Check(await opening.WaitAsync(TimeSpan.FromSeconds(5)) is null, "M08 read-only Esc");
            }
            finally { await Store.ExecuteAsync("PRAGMA query_only=OFF"); }
        }
        finally
        {
            await Store.ExecuteAsync("DELETE FROM PlayListMusic WHERE PlayListId=?", first.Id);
            await Store.ExecuteAsync("DELETE FROM PlayList WHERE Id IN (?,?)", first.Id, second.Id);
        }

        var selection = new List<Music> { local[0], local[1], local[0], new() { Title = "Invalid", IsMissing = true } };
        // Freeze the real library menu's selection even when its live collection changes during the dialog.
        Host.Add(MainModel.UsbDeviceService); // Same inert service as the shell. Never start device discovery.
        var songs = CreateModel<SongListViewModel>();
        songs.SelectedMusic = local[0];
        songs.SelectedMusics.AddRange(selection);
        songs.PrepareMenuCommand.Execute(null);
        var menu = songs.MenuOptions.Single(option => option.Tag is "AddToPlayList");
        Check(menu.IsEnabled && menu.Command == songs.AddToPlayListCommand, "M08 library menu uses shared playlist command");
        var row = new MusicListRowControl { Music = local[0] };
        Root.Children.Add(row);
        try
        {
            Root.UpdateLayout();
            await Task.Delay(90);
            await CancelFromEntryAsync("library selection", (Button)row.FindName("MusicTitleButton"),
                () => songs.AddToPlayListCommand.ExecuteAsync(null));
        }
        finally { Root.Children.Remove(row); }
        var save = songs.AddToPlayListCommand.ExecuteAsync(null);
        var create = await AwaitPickerAsync(save);
        songs.SelectedMusics.Clear();
        PickerPart<ComboBox>(create, "PlaylistDestinationBox").SelectedIndex = 0;
        const string listName = "M08 staged selection";
        PickerPart<TextBox>(create, "NameTextBox").Text = "  " + listName + "  ";
        var confirm = PickerPart<Button>(create, "ConfirmButton");
        await UntilAsync(() => confirm.IsEnabled, "M08 valid name");
        Check(await Store.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM PlayList WHERE Name=?", listName) == 0,
            "M08 confirmation pending, zero writes");
        await SendPickerKeyAsync(confirm, 0x0D);
        await save.WaitAsync(TimeSpan.FromSeconds(15));
        var list = (await Store.QueryAsync<PlayList>("SELECT * FROM PlayList WHERE Name=?", listName)).Single();
        var rows = await Store.QueryAsync<PlayListMusic>("SELECT * FROM PlayListMusic WHERE PlayListId=? ORDER BY [Order] DESC", list.Id);
        Check(rows.Select(x => x.MusicId).SequenceEqual(local.Select(x => x.Id)), "M08 one trimmed playlist and two distinct songs in original order");
        await UntilAsync(() => MainModel.AllPlayList.Any(p => p.Id == list.Id && p.SongCount == 2 &&
            p.CoverMusic?.Id == local[0].Id), "M08 playlist count and first cover refreshed");
        Check(Actions.Message.StartsWith(string.Format(ToolUtils.GetString("MusicActionSummary"), 2, 1, 1)) &&
            Actions.Message.Contains(string.Format(ToolUtils.GetString("MusicActionSkipped"), 1)),
            "M08 exact added, duplicate and unavailable totals with refreshed count and cover");
        songs.SelectedMusic = null!;
        await CheckPickerEntryCommandsAsync(local[0], list.Id);
        await CheckPickerRetryAsync(local[1]);
    }

    private async Task CheckPickerEntryCommandsAsync(Music song, int playlistId)
    {
        var homeModel = CreateModel<HomeViewModel>();
        Set(homeModel, "_active", true);
        var preview = new HomeSongPreview
        {
            ViewModel = homeModel,
            Song = new HomeSong(song, "M08", new[] { song }, null!)
        };
        var details = CreateDetails(song);
        int before = await Store.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM PlayListMusic");
        foreach (var view in new FrameworkElement[] { preview, details })
        {
            Root.Children.Add(view);
            try
            {
                Root.UpdateLayout();
                await Task.Delay(90);
                var button = (Button)view.FindName("PlaylistButton");
                await CancelFromEntryAsync(view.GetType().Name, button, () => ClickAsync(button), view == details);
                var click = ClickAsync(button);
                await ConfirmExistingPlaylistAsync(playlistId);
                await click.WaitAsync(TimeSpan.FromSeconds(10));
                Check(Actions.Message == string.Format(ToolUtils.GetString("MusicActionSummary"), 0, 1, 0) &&
                    await Store.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM PlayListMusic") == before,
                    "M08 existing target from " + view.GetType().Name + " skips duplicate");
                if (view == preview) await CheckReturnFocusGuardsAsync(preview, button);
            }
            finally { Root.Children.Remove(view); }
        }
        Set(homeModel, "_active", false);
    }

    private async Task CheckReturnFocusGuardsAsync(HomeSongPreview preview, Button origin)
    {
        var other = new Button { Content = "M08 next action" };
        Root.Children.Add(other);
        try
        {
            // A normal-priority action can claim focus before the delayed command re-enable.
            Check(origin.Focus(FocusState.Keyboard), "M08 user moves after cancel: original focus");
            var choosing = ClickAsync(origin);
            var dialog = await AwaitPickerAsync(choosing);
            async Task MoveFocusAsync()
            {
                await choosing.WaitAsync(TimeSpan.FromSeconds(8));
                Check(other.Focus(FocusState.Keyboard), "M08 next keyboard action");
            }
            var move = MoveFocusAsync();
            await SendPickerKeyAsync(PickerPart<Button>(dialog, "CancelButton"), 0x1B);
            await move;
            await Task.Delay(160);
            Check(ReferenceEquals(FocusManager.GetFocusedElement(Root.XamlRoot), other),
                "M08 previous picker never steals a new focus target");

            Check(origin.Focus(FocusState.Keyboard), "M08 recycled preview: original focus");
            var original = preview.Song!;
            var different = MainModel.SongsSource.First(s => s.IsLocal && s.Id != original.Music.Id);
            choosing = ClickAsync(origin);
            dialog = await AwaitPickerAsync(choosing);
            preview.Song = new HomeSong(different, "M08", new[] { different }, null!);
            await SendPickerKeyAsync(PickerPart<Button>(dialog, "CancelButton"), 0x1B);
            await choosing.WaitAsync(TimeSpan.FromSeconds(8));
            await Task.Delay(160);
            Check(ReferenceEquals(origin.CommandParameter, different) &&
                !ReferenceEquals(FocusManager.GetFocusedElement(Root.XamlRoot), origin),
                "M08 cancellation does not focus a preview rebound to another song");
        }
        finally { Root.Children.Remove(other); }
    }

    private async Task CancelFromEntryAsync(string entry, Button origin, Func<Task> launch, bool deleteWhileChoosing = false)
    {
        Check(origin.Focus(FocusState.Keyboard), $"M08 {entry} focus before choosing");
        var scratch = new PlayList { Name = "M08 discarded target" };
        int before = await Store.ExecuteScalarAsync<int>("SELECT total_changes()");
        try
        {
            if (deleteWhileChoosing) await Store.InsertAsync(scratch, typeof(PlayList));
            else await Store.ExecuteAsync("PRAGMA query_only=ON");
            var operation = launch();
            var dialog = await AwaitPickerAsync(operation);
            if (deleteWhileChoosing)
            {
                var box = PickerPart<ComboBox>(dialog, "PlaylistDestinationBox");
                box.SelectedIndex = ChoiceIndex(box, scratch.Id);
                await Store.ExecuteAsync("DELETE FROM PlayList WHERE Id=?", scratch.Id);
                await SendPickerKeyAsync(PickerPart<Button>(dialog, "ConfirmButton"), 0x0D);
                dialog = await AwaitPickerAsync(operation, dialog);
                Check(Status(dialog) == ToolUtils.GetString("PlaylistPickerDeleted"), $"M08 {entry} removed target feedback");
            }
            else
                Check(!PickerPart<Button>(dialog, "ConfirmButton").IsEnabled &&
                    Status(dialog) == ToolUtils.GetString("PlaylistPickerReadOnly"), $"M08 {entry} read-only feedback");
            await SendPickerKeyAsync(PickerPart<Button>(dialog, "CancelButton"), 0x1B);
            await operation.WaitAsync(TimeSpan.FromSeconds(8));
            await UntilAsync(() => ReferenceEquals(FocusManager.GetFocusedElement(Root.XamlRoot), origin),
                $"M08 {entry} restore keyboard focus");
            // The scratch destination is inserted and deleted by the fixture only.
            int writes = await Store.ExecuteScalarAsync<int>("SELECT total_changes()") - before;
            Check(writes == (deleteWhileChoosing ? 2 : 0), $"M08 {entry} Esc restores focus without writes");
        }
        finally
        {
            if (deleteWhileChoosing) await Store.ExecuteAsync("DELETE FROM PlayList WHERE Id=?", scratch.Id);
            else await Store.ExecuteAsync("PRAGMA query_only=OFF");
        }
    }

    private async Task CheckPickerRetryAsync(Music song, InfoBar? notice = null)
    {
        const string name = "M08 retry";
        await Store.ExecuteAsync("""
            CREATE TEMP TRIGGER M08Fail BEFORE INSERT ON PlayListMusic
            BEGIN SELECT RAISE(ABORT,'M08 isolated failure'); END
            """);
        try
        {
            var save = Actions.AddToPlaylistAsync(new[] { song });
            var dialog = await AwaitPickerAsync(save);
            PickerPart<ComboBox>(dialog, "PlaylistDestinationBox").SelectedIndex = 0;
            PickerPart<TextBox>(dialog, "NameTextBox").Text = name;
            var confirm = PickerPart<Button>(dialog, "ConfirmButton");
            await UntilAsync(() => confirm.IsEnabled, "M08 retry valid name");
            await SendPickerKeyAsync(confirm, 0x0D);
            await save.WaitAsync(TimeSpan.FromSeconds(10));
            Check(Actions.CanRetry && Actions.Message == ToolUtils.GetString("MusicActionFailed") &&
                await Store.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM PlayList WHERE Name=?", name) == 0,
                "M08 rollback on insert error exposes retry and leaves no empty playlist");
        }
        finally { await Store.ExecuteAsync("DROP TRIGGER M08Fail"); }

        var retry = notice is null
            ? new Button { Content = ToolUtils.GetString("DiscoverRetry"), Command = Actions.RetryCommand }
            : (Button)notice.ActionButton;
        if (notice is null) Root.Children.Add(retry);
        try
        {
            await Task.Delay(300);
            if (notice is not null)
            {
                Check(notice.IsOpen && notice.Message == Actions.Message && retry.Command == Actions.RetryCommand &&
                    Equals(retry.Content, ToolUtils.GetString("DiscoverRetry")) && retry.IsEnabled &&
                    retry.Visibility == Visibility.Visible && retry.ActualHeight > 0 && retry.ActualWidth > 0,
                    $"M08 production shell retry visible, {retry.ActualWidth} x {retry.ActualHeight} DIP");
                await CaptureElementAsync((UIElement)notice.Parent, "shell-retry");
            }
            await SendPickerKeyAsync(retry, 0x0D);
            await UntilAsync(() => !Actions.CanRetry && !Actions.RetryCommand.IsRunning, "M08 keyboard retry");
            Check(await Store.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM PlayList WHERE Name=?", name) == 1 &&
                await Store.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM PlayListMusic WHERE PlayListId IN (SELECT Id FROM PlayList WHERE Name=?)", name) == 1,
                "M08 one keyboard retry creates exactly one playlist and one member");
        }
        finally { if (notice is null) Root.Children.Remove(retry); }
    }

    private async Task ConfirmExistingPlaylistAsync(int playlistId)
    {
        var dialog = await AwaitPickerAsync(Task.Delay(Timeout.Infinite));
        var box = PickerPart<ComboBox>(dialog, "PlaylistDestinationBox");
        box.SelectedIndex = ChoiceIndex(box, playlistId);
        await SendPickerKeyAsync(PickerPart<Button>(dialog, "ConfirmButton"), 0x0D);
    }

    private static bool IsChoice(string label, int id) => label.StartsWith("#" + id + "  ", StringComparison.Ordinal)
        || label.StartsWith("№" + id + "  ", StringComparison.Ordinal);

    private static int ChoiceIndex(ComboBox box, int id) =>
        Enumerable.Range(1, box.Items.Count - 1).Single(i => IsChoice((string)box.Items[i], id));

    private static string Status(AddPlayListDialog dialog) => PickerPart<TextBlock>(dialog, "PickerStatus").Text;
    private static T PickerPart<T>(AddPlayListDialog dialog, string name) where T : FrameworkElement =>
        (T)(dialog.FindName(name) ?? throw new InvalidOperationException("Missing picker control " + name));

    private static async Task EnterPlaylistNameAsync(TextBox name, string text)
    {
        await UntilAsync(() => name.IsLoaded && name.Visibility == Visibility.Visible && name.ActualWidth > 0,
            "M08 editable playlist name");
        // The dialog registers validation before this observer. Check the outcome after
        // the real TextChanged notification rather than guessing when WinUI raises it.
        bool received = false;
        void Changed(object sender, TextChangedEventArgs args) => received |= name.Text == text;
        name.TextChanged += Changed;
        try
        {
            name.Text = text;
            await UntilAsync(() => received, "M08 playlist name TextChanged");
        }
        finally { name.TextChanged -= Changed; }
    }

    private async Task<AddPlayListDialog> AwaitPickerAsync(Task operation, AddPlayListDialog? previous = null)
    {
        AddPlayListDialog? current = null;
        await UntilAsync(() =>
        {
            current = VisualTreeHelper.GetOpenPopupsForXamlRoot(Root.XamlRoot)
                .Where(p => p.Child is not null).SelectMany(p => Visible(p.Child)).OfType<AddPlayListDialog>()
                .FirstOrDefault(d => d.IsLoaded && d.ActualHeight > 0 && !ReferenceEquals(d, previous));
            return current is not null || operation.IsCompleted;
        }, "M08 opening playlist dialog");
        if (current is null)
        {
            await operation;
            throw new InvalidOperationException("M08 picker missing");
        }
        await Task.Delay(350);
        return current;
    }

    // Target only the focused HWND on this fixture's UI thread. Never send global desktop input.
    private async Task SendPickerKeyAsync(Control control, int key)
    {
        if (!control.Focus(FocusState.Keyboard)) throw new InvalidOperationException("Cannot focus " + control.Name);
        await Task.Delay(50);
        nint hwnd = GetFocus();
        // Off-screen windows can lose Win32 focus while XAML focus remains within the dialog.
        // Route to this application's window in that case, never to the desktop foreground window.
        if (hwnd == 0 && ReferenceEquals(FocusManager.GetFocusedElement(Root.XamlRoot), control))
            hwnd = WinRT.Interop.WindowNative.GetWindowHandle(_window!);
        if (hwnd == 0 || GetWindowThreadProcessId(hwnd, out uint pid) == 0 || pid != Environment.ProcessId)
            throw new InvalidOperationException("No in-process picker focus " + control.Name);
        var scan = MapVirtualKeyW((uint)key, 0);
        uint data = 1u | scan << 16;
        if (!PostMessageW(hwnd, 0x100, (nuint)key, (nint)data) ||
            !PostMessageW(hwnd, 0x101, (nuint)key, unchecked((nint)(data | 0xc0000000))))
            throw new InvalidOperationException("Picker key dispatch failed");
        await Task.Delay(120);
    }

    [DllImport("user32.dll")] private static extern nint GetFocus();
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(nint hwnd, out uint pid);
    [DllImport("user32.dll")] private static extern uint MapVirtualKeyW(uint key, uint type);
    [DllImport("user32.dll")] private static extern bool PostMessageW(nint hwnd, uint message, nuint key, nint data);
}
