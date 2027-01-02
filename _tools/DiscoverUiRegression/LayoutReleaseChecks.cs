using System.Collections;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media.Imaging;
using WinUIMusicPlayer.Services;
using WinUIMusicPlayer.View.Controls;

internal sealed partial class TestApp
{
    private int _playlistReads;

    private async Task CheckLayoutLifetimeAsync()
    {
        await SelectMatrixSourceAsync(SourceA.Id);
        if (!Model.IsLayoutActive) Model.ToggleLayoutCommand.Execute(null);
        await SubmitMatrixAsync("cache20");
        await DrainAsync();

        var local = MainModel.SongsSource.First(x => x.SourceId == 0 && x.SongId > 0);
        var selection = new MusicIdentity[] { new(new(local.Id), local.Id, local.SongId, true, false) };
        List<WeakReference> views = [], rows = [], images = [], dialogs = [];
        int high = 0;
        Snapshot("layout-start");
        for (int round = 1; round <= 50; round++)
        {
            await RememberVisualAsync(views, rows, images);
            await SwitchAndRenderAsync(SourceB.Id);
            EnsureNoCustomTree();
            int calls = Calls.Total;
            int before = Volatile.Read(ref _playlistReads);
            await DismissPickerAsync(selection, dialogs);
            int reads = Volatile.Read(ref _playlistReads) - before;
            high = Math.Max(high, reads);
            if (reads is < 1 or > 2 || Calls.Total != calls)
                throw new InvalidOperationException($"R01 menu {round} executed {reads} playlist queries, JS delta={Calls.Total - calls}");
            if (round % 10 == 0)
            {
                await DrainAsync();
                Snapshot($"layout-{round}");
                int Alive(List<WeakReference> list) => list.Count(r => r.IsAlive);
                int engines = IdleEngines();
                Log($"R01 turns={round} oldViews={Alive(views)} rows={Alive(rows)} images={Alive(images)} " +
                    $"dialogs={Alive(dialogs)} owners={Owners()} realized={RealizedRows()} subscriptions={Subscribers()} engines={engines}");
                Check(Alive(views) <= 1 && Alive(rows) <= 1 && Alive(dialogs) <= 1 &&
                    Alive(images) <= 16 && Owners() == CountMusicRows() && Subscribers() == Owners() &&
                    engines is > 0 and <= 2, $"R01 bounded live objects on turn {round}");
            }
            await SwitchAndRenderAsync(SourceA.Id);
        }
        Check(high <= 2, $"R01 fifty source round trips and canceled pickers, {high} playlist queries at most");
        int prior = Calls.Total;
        Model.DisableLayoutsCommand.Execute(null);
        await DrainAsync();
        EnsureNoCustomTree();
        Check(Calls.Total == prior, "R01 disabling layouts has no provider request");
        Invoke(_host, "Shutdown");
        Model.Stop();
        await DrainAsync();
        Check(Owners() == 0 && Subscribers() == 0, "R01 no extra owners after layout shutdown");
        await _plugins!.ShutdownAsync();
        Check(IdleEngines() == 0, "R01 shutdown evicts idle engines");
        _plugins = null;
        Snapshot("layout-release");
    }

    // Drain the dispatcher and collect only at ten-turn checkpoints, not between every pair.
    private async Task SwitchAndRenderAsync(int id)
    {
        Model.SelectedSource = Model.SourceOptions.Single(s => s.SourceId == id);
        await UntilAsync(() => !Model.IsLoading && Model.SearchGroups.Count == 1 &&
            Model.SearchGroups[0].Source.Id == id && Model.SearchGroups[0].Items.Count == 20, "R01 switched results");
        Root.UpdateLayout();
        await Task.Delay(65);
    }

    private int CountMusicRows()
    {
        // The first entity is the artist used for drill-down. Unlike the remaining tracks,
        // it owns no favorite projection. Count only current, realized music entries.
        var outer = (ItemsRepeater)Page.FindName("SearchGroups");
        var group = (FrameworkElement)outer.TryGetElement(0);
        var inner = (ItemsRepeater)group.FindName("GroupItems");
        var entries = Model.SearchGroups[0].Items;
        int count = 0, eligible = 0;
        for (int i = 0; i < entries.Count; i++)
        {
            if (inner.TryGetElement(i) is not { } element || inner.GetElementIndex(element) != i) continue;
            count++;
            if (entries[i].CanFavoriteOrPin) eligible++;
        }
        if (count != RealizedRows() || eligible != count - 1 || eligible <= 0)
            throw new InvalidOperationException($"R01 expected one artist: tracks={eligible} total={count} realized={RealizedRows()}");
        return eligible;
    }

    private void EnsureNoCustomTree()
    {
        var view = Page.GetType().GetField("_layoutView", InstanceMembers)!.GetValue(Page);
        if (view is not null || Model.IsLayoutActive ||
            ((Grid)Page.FindName("CustomLayout")).Children.Count != 0 ||
            ((Grid)Page.FindName("CustomDetailLayout")).Children.Count != 0)
            throw new InvalidOperationException("R01 retained a disabled custom subtree");
    }

    private async Task DismissPickerAsync(MusicIdentity[] selection, List<WeakReference> dialogs)
    {
        var opening = Picker.PickAsync(selection, Root.XamlRoot, default);
        var dialog = await AwaitPickerAsync(opening);
        dialogs.Add(new(dialog));
        await SendPickerKeyAsync(PickerPart<Button>(dialog, "CancelButton"), 0x1B);
        if (await opening.WaitAsync(TimeSpan.FromSeconds(4)) != null)
            throw new InvalidOperationException("R01 Esc confirmed a selection");
    }

    private async Task RememberVisualAsync(List<WeakReference> views, List<WeakReference> rows, List<WeakReference> images)
    {
        var layout = CurrentCustomView;
        var row = GroupA.Items[0];
        var image = (Image)Visible(layout).OfType<MusicCoverControl>()
            .First(c => ReferenceEquals(c.Music, row.PreviewMusic)).FindName("CoverImage");
        await UntilAsync(() => image.Source is WriteableBitmap, "R01 displayed thumbnail");
        views.Add(new(layout));
        rows.Add(new(row));
        images.Add(new(image.Source));
    }

    private static int IdleEngines()
    {
        object Read(object owner, string name) => owner.GetType().GetField(name, InstanceMembers)!.GetValue(owner)!;
        var pool = Read(_plugins!, "_runtimePool");
        var buckets = (IDictionary)Read(pool, "_buckets");
        int idle = 0;
        foreach (var bucket in buckets.Values)
        {
            if ((int)Read(bucket!, "Borrowers") != 0) throw new InvalidOperationException("R01 provider still busy");
            idle += ((ICollection)Read(bucket!, "_idle")).Count;
        }
        return idle;
    }
}
