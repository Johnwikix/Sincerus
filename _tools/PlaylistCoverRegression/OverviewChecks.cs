using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Automation.Provider;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using WinUIMusicPlayer.Helper;
using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.Services;
using WinUIMusicPlayer.Utils;
using WinUIMusicPlayer.View;
using WinUIMusicPlayer.View.Controls;

namespace WinUIMusicPlayer;

public sealed partial class App
{
    private static void Invoke(Button button)
    {
        Check(button.IsEnabled && button.Visibility == Visibility.Visible, $"Cannot invoke {button.Name}.");
        var peer = new ButtonAutomationPeer(button);
        ((IInvokeProvider)peer.GetPattern(PatternInterface.Invoke)).Invoke();
    }

    private static Grid? Template(ListViewBase view, PlayList item) =>
        (view.ContainerFromItem(item) as SelectorItem)?.ContentTemplateRoot as Grid;

    private async Task CheckOverviewAsync(Grid host, PlayListPage page, Music first, Music second)
    {
        var vm = page.ViewModel;
        var shared = vm.AppViewModel.AllPlayList;
        var database = Services.GetRequiredService<MusicDatabaseService>();
        int writes = database.Writes;
        var selector = (SelectorBar)page.FindName("PlaylistViewSelector");
        var sort = (ComboBox)page.FindName("PlaylistSortBox");
        var grid = page.TestGrid;
        var list = page.TestList;
        var c = new PlayList { Id = 2, SortOrder = 1, Name = "C" };
        var b = new PlayList { Id = 1, SortOrder = 2, Name = "B", SongCount = 2, CoverMusic = first };
        var a = new PlayList { Id = 3, SortOrder = 3, Name = "A" };
        await shared.ReplaceAllAsync(new[] { c, b, a });
        await Until(() => HasCover(CoverImage(grid, b), 2), "custom grid loads original cover");
        var retired = CoverImage(grid, b)!;
        var retiredTitle = (TextBlock)Template(grid, b)!.FindName("TitleText");
        selector.SelectedItem = selector.Items[1];
        await Until(() => vm.IsListView && HasCover(CoverImage(list, b), 2) && retired.Source is null,
            "switch to list releases the grid cover");
        var row = Template(list, b)!;
        var title = (TextBlock)row.FindName("TitleText");
        var count = (TextBlock)row.FindName("SongCountText");
        var play = (Button)row.FindName("PlayBtn");
        var more = (Button)row.FindName("MoreBtn");
        var cover = (Border)row.FindName("CoverBorder");
        Check(grid.Visibility == Visibility.Collapsed && row.ActualHeight >= 56 && cover is { ActualWidth: 40, ActualHeight: 40 }
            && play is { ActualWidth: 36, ActualHeight: 36 } && more is { ActualWidth: 36, ActualHeight: 36 }
            && Template(list, a)!.FindName("PlayBtn") is Button { IsEnabled: false },
            "compact rows show a cover, two buttons and disabled playback for empty playlists");
        b.CoverMusic = second;
        b.Name = "Beta";
        b.SongCount = 5;
        await Until(() => HasCover(CoverImage(list, b), 3) && title.Text == b.Name &&
            count.Text == PlaylistOverviewItem.SongCountLabel(5), "list template follows late data");
        Check(!HasCover(retired, 3) && retiredTitle.Text != b.Name,
            "hidden grid template must stop tracking the playlist");
        b.Name = "B";
        await CheckHeaderAsync(page, title, count);
        await CheckHeaderStylesAsync(page, play, more);
        await Until(() => Template(list, b) is { IsLoaded: true }, "current row restored after header checks");
        row = Template(list, b)!;
        play = (Button)row.FindName("PlayBtn");
        more = (Button)row.FindName("MoreBtn");
        Check(database.TrackReads == 0, "layout/sort/realization must not query playlist tracks");

        var available = new PlayListMusicItem { Music = second };
        database.Tracks = [new() { IsUnavailable = true }, available];
        vm.AppViewModel.SearchText = "filtered";
        vm.State.Browse.SourceFilterId = 42;
        Invoke(play);
        await Until(() => ReferenceEquals(MusicCommands.Played, available), "row playback skips unavailable entries");
        Check(!vm.IsInDetailMode && database.LastFilter == (b.Id, "filtered", 42), "play preserves filters and overview");
        database.Tracks = [];
        Invoke(play);
        await Until(() => vm.IsPlaylistNoticeOpen, "no matching track opens a notice");
        Check(ReferenceEquals(MusicCommands.Played, available) && !vm.IsInDetailMode, "empty result preserves playback");
        vm.IsPlaylistNoticeOpen = false;
        var menu = (MenuFlyout)more.Flyout;
        DialogHelper.Confirmation = new(TaskCreationOptions.RunContinuationsAsynchronously);
        menu.ShowAt(more);
        await Until(() => menu.IsOpen && menu.Items.Count == 3, "show row flyout before delete");
        var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void Closed(object? sender, object args) => closed.TrySetResult();
        menu.Closed += Closed;
        var deletePeer = new MenuFlyoutItemAutomationPeer((MenuFlyoutItem)menu.Items[2]);
        ((IInvokeProvider)deletePeer.GetPattern(PatternInterface.Invoke)).Invoke();
        await Until(() => DialogHelper.Confirmations == 1, "row menu invokes delete confirmation before closing");
        DialogHelper.Confirmation.SetResult(false);
        DialogHelper.Confirmation = null;
        DialogHelper.Confirmations = 0;
        menu.Hide();
        await closed.Task.WaitAsync(TimeSpan.FromSeconds(4));
        menu.Closed -= Closed;
        Check(shared.Contains(b) && database.Deleted.Length == 0, "declining row delete preserves the playlist");
        menu.ShowAt(more);
        await Until(() => menu.IsOpen && menu.Items.Count == 3, "row opens the shared playlist menu");
        Check(!vm.IsInDetailMode, "more actions do not enter detail");
        selector.SelectedItem = selector.Items[0];
        await Until(() => !menu.IsOpen && !vm.IsListView && list.Visibility == Visibility.Collapsed, "switch closes the old menu");

        await CheckCoverReuseAsync(page, c, b);
        bool Order(params int[] ids) => vm.DisplayedPlayLists!.Select(p => p.Id).SequenceEqual(ids);
        sort.SelectedIndex = 1;
        await Until(() => Order(3, 1, 2), "ascending names A,B,C");
        sort.SelectedIndex = 0;
        await Until(() => Order(1, 2, 3), "addition order B,C,A");
        sort.SelectedIndex = 3;
        await Until(() => Order(2, 1, 3) && ReferenceEquals(grid.ItemsSource, vm.DisplayedPlayLists) &&
            vm.DisplayedPlayLists!.SequenceEqual(shared), "manual order C,B,A");
        sort.SelectedIndex = 1;
        var same = new PlayList { Id = 4, Name = "b", SortOrder = 4 };
        var kana = new PlayList { Id = 5, Name = "あ", SortOrder = 5 };
        var han = new PlayList { Id = 6, Name = "中文", SortOrder = 6 };
        shared.AddRange(new List<PlayList> { same, kana, han });
        await Until(() => Order(3, 1, 4, 2, 5, 6), "ascending CJK and stable case-insensitive ties");
        sort.SelectedIndex = 2;
        await Until(() => Order(6, 5, 2, 1, 4, 3), "descending CJK with ascending ID ties");
        b.Name = "Z";
        await Until(() => Order(6, 5, 1, 2, 4, 3), "rename without a collection notification");
        b.Name = "B";
        await shared.ReplaceAllAsync(new[] { c, b, a });
        await Until(() => Order(2, 1, 3), "reset and queued rename coalesce");
        Check(shared.SequenceEqual(new[] { c, b, a }) && shared.Select(p => p.SortOrder).SequenceEqual(new[] { 1, 2, 3 })
            && database.Writes == writes && database.TrackReads == 2, "sorting leaves manual order and tracks untouched");
        File.AppendAllText(_resultPath, "PASS: live selectors, inactive grid, row playback/filter, menu, CJK ties, rename and reset.\n");
        selector.SelectedItem = selector.Items[1];
        await Until(() => list.Items.Count == 3 && Template(list, b) is { IsLoaded: true }, "list reattached");
        await CheckEditingAsync(page, database, c, b, a);
        await CheckProjectionLifetimeAsync();
        await CheckNavigationAsync(host, page, database);
        CheckCoverPoolLimits();
    }

    private async Task CheckHeaderAsync(PlayListPage page, TextBlock title, TextBlock count)
    {
        var panel = ToolUtils.FindVisualChild<MusicLibraryHeaderPanel>(page)!;
        var heading = (FrameworkElement)panel.Children[0];
        var selector = (SelectorBar)page.FindName("PlaylistViewSelector");
        var sort = (ComboBox)page.FindName("PlaylistSortBox");
        var add = (Button)page.FindName("AddPlayListButton");
        Windows.Foundation.Rect Bounds(FrameworkElement element) => element.TransformToVisual(page)
            .TransformBounds(new(0, 0, element.ActualWidth, element.ActualHeight));

        MainWindow.AppWindow.Resize(new Windows.Graphics.SizeInt32(2100, 1100));
        page.Width = 1050;
        await Until(() => page.ActualWidth == 1050 && Bounds(selector).Top < Bounds(heading).Bottom, "wide header on one line");
        double left = Bounds(heading).Left, right = page.ActualWidth - Bounds(add).Right;
        double gap = Bounds(sort).Left - Bounds(selector).Right;
        var edit = (Button)page.FindName("EditModeButton");
        double sortEdit = Bounds(edit).Left - Bounds(sort).Right;
        double editAdd = Bounds(add).Left - Bounds(edit).Right;
        File.AppendAllText(_resultPath, $"Header DIP left={left:F1}, right={right:F1}, gaps={gap:F1}/{sortEdit:F1}/{editAdd:F1}.\n");
        Check(Math.Abs(left - 16) < 1.5 && Math.Abs(right - 16) < 1.5 && Math.Abs(gap - 8) < 1.5 &&
            Math.Abs(sortEdit - 8) < 1.5 && Math.Abs(editAdd - 8) < 1.5 && Bounds(count).Left > Bounds(title).Right - 1, "header margins, control spacing and wide song-count alignment");
        page.Width = 330;
        await Until(() => Bounds(selector).Top >= Bounds(heading).Bottom - 1 && Bounds(count).Top >= Bounds(title).Bottom - 1,
            "narrow rows stack count and header wraps below the title");
        page.Width = 850;
        await Until(() => page.ActualWidth == 850, "return to a usable overview width");
    }

    private async Task CheckEditingAsync(PlayListPage page, MusicDatabaseService database, PlayList c, PlayList b, PlayList a)
    {
        var vm = page.ViewModel;
        var list = page.TestList;
        var shared = vm.AppViewModel.AllPlayList;
        var edit = (Button)page.FindName("EditModeButton");
        var custom = (Button)page.FindName("UseCustomSortButton");
        var up = (Button)page.FindName("MovePlayListUpButton");
        var down = (Button)page.FindName("MovePlayListDownButton");
        var all = (Button)page.FindName("SelectAllPlayListsButton");
        var delete = (Button)page.FindName("DeleteSelectedPlayListsButton");
        int writes = database.Writes;
        Invoke(edit);
        await Until(() => vm.IsEditMode && list.SelectionMode == ListViewSelectionMode.Extended, "list enters extended selection");
        Check(!list.CanDragItems && !list.CanReorderItems && !list.AllowDrop && vm.BeginPlayListReorder() == 0 &&
            Template(list, b)!.FindName("RowActions") is StackPanel { Visibility: Visibility.Collapsed },
            "name sort hides row actions and disallows drag");
        list.SelectedItems.Add(b);
        Invoke(custom);
        await Until(() => vm.IsCustomSort && list.CanDragItems && list.CanReorderItems && list.AllowDrop &&
            list.SelectedItems.Count == 1 && ReferenceEquals(list.SelectedItems[0], b) &&
            Template(list, b)?.FindName("DragHint") is FontIcon { Visibility: Visibility.Visible },
            "switch to manual order restores selection by ID and shows drag hint");
        Check(vm.SelectedPlayLists.SequenceEqual(new[] { b }) && up.IsEnabled && down.IsEnabled, "middle entry permits both moves");

        int summaryRequests = vm.AppViewModel.SummaryRequests;
        long token = vm.BeginPlayListReorder();
        Check(list.IsEnabled, "native drag keeps the list enabled");
        shared.Move(1, 0);
        await vm.CompletePlayListReorderAsync(token, moved: false);
        await vm.CompletePlayListReorderAsync(vm.BeginPlayListReorder(), moved: true);
        Check(shared.SequenceEqual(new[] { c, b, a }) && database.Writes == writes, "cancel and unchanged order never write");

        Check(vm.AppViewModel.SummaryRequests == summaryRequests, "cancel must not rescan unchanged membership");
        database.SaveOrder = (_, _) => Task.FromException<bool>(new IOException("fixture write failure"));
        Invoke(up);
        await Until(() => vm.IsPlaylistNoticeOpen && vm.PlaylistNoticeSeverity == InfoBarSeverity.Error, "failed save reports error");
        Check(shared.SequenceEqual(new[] { c, b, a }) && b.SortOrder == 2, "failed save restores committed order");
        Check(vm.AppViewModel.SummaryRequests == summaryRequests, "failed reorder must not rescan unchanged membership");
        vm.IsPlaylistNoticeOpen = false;
        var saved = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        database.SaveOrder = (original, target) =>
        {
            Check(original.SequenceEqual(new[] { 2, 1, 3 }) && target.SequenceEqual(new[] { 1, 2, 3 }), "stable commit snapshot");
            return saved.Task;
        };
        Invoke(up);
        await Until(() => vm.IsPlaylistOperationInProgress && shared[0] == b, "retry starts asynchronous commit");
        vm.SetEditMode(false);
        vm.SetListView(false);
        Check(vm.IsEditMode && vm.IsListView && !list.IsEnabled && !all.IsEnabled && !down.IsEnabled && b.SortOrder == 2,
            "pending commit blocks conflicting operations and defers SortOrder updates");
        saved.SetResult(true);
        await Until(() => !vm.IsPlaylistOperationInProgress && b.SortOrder == 1 && list.IsEnabled && !up.IsEnabled && down.IsEnabled,
            "successful retry enables only down at the top");
        database.SaveOrder = async (_, _) =>
        {
            await Task.Yield();
            a.SortOrder = 1;
            c.SortOrder = 2;
            b.SortOrder = 3;
            await shared.ReplaceAllAsync(new[] { a, c, b });
            return false;
        };
        Invoke(down);
        await Until(() => vm.IsPlaylistNoticeOpen && vm.PlaylistNoticeSeverity == InfoBarSeverity.Warning,
            "newer external publication wins and reports conflict");
        Check(shared.SequenceEqual(new[] { a, c, b }) && database.Writes == writes + 3, "conflict preserves newest publication");
        vm.IsPlaylistNoticeOpen = false;
        list.SelectedItems.Clear();
        var external = new PlayList { Id = 4, Name = "D", SortOrder = 4 };
        int beforeReset = vm.AppViewModel.SummaryRequests;
        token = vm.BeginPlayListReorder();
        shared.Move(1, 0);
        await shared.ReplaceAllAsync(new[] { c, a, b, external });
        await vm.CompletePlayListReorderAsync(token, moved: true);
        Check(vm.AppViewModel.SummaryRequests == beforeReset + 1 && database.Writes == writes + 3 &&
            shared.SequenceEqual(new[] { a, c, b, external }), "a real reset during drag must refresh summaries once");
        shared.Remove(external);
        await Task.Yield();

        var noSelection = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        database.SaveOrder = (_, _) => noSelection.Task;
        token = vm.BeginPlayListReorder();
        shared.Move(0, 1);
        var commit = vm.CompletePlayListReorderAsync(token, moved: true);
        Check(ReferenceEquals(commit, vm.CompletePlayListReorderAsync(token, moved: true)) && !list.IsEnabled,
            "duplicate completion shares the in-flight save");
        list.SelectedItems.Add(b);
        noSelection.SetResult(true);
        await commit;
        Check(list.IsEnabled && list.SelectedItems.Count == 0 && vm.SelectedPlayListsCount == 0,
            "late native selection cannot overwrite an empty drag snapshot");
        database.SaveOrder = (_, _) => Task.FromResult(true);

        int selectionChanges = 0;
        void Count(object? _, System.Collections.Specialized.NotifyCollectionChangedEventArgs args) => selectionChanges++;
        vm.SelectedPlayLists.CollectionChanged += Count;
        Invoke(all);
        await Until(() => vm.SelectedPlayListsCount == 3 && list.SelectedItems.Count == 3, "native extended select-all");
        vm.SelectedPlayLists.CollectionChanged -= Count;
        Check(selectionChanges == 1 && !up.IsEnabled && !down.IsEnabled, "one VM selection publication and no multi-item moves");
        list.SelectedItems.Clear();
        list.SelectedItems.Add(a);
        DialogHelper.Confirmation = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Invoke(delete);
        await Until(() => DialogHelper.Confirmations == 1, "delete confirmation requested");
        list.SelectedItems.Clear();
        list.SelectedItems.Add(c);
        DialogHelper.Confirmation.SetResult(true);
        await Until(() => shared.Count == 2, "confirmed deletion applied");
        Check(database.Deleted.SequenceEqual(new[] { a.Id }) && shared.Contains(c), "confirmation captures target IDs before waiting");
        DialogHelper.Confirmation = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Invoke(all);
        await Until(() => list.SelectedItems.Count == 2, "select remaining playlists");
        Invoke(delete);
        await Until(() => DialogHelper.Confirmations == 2, "final confirmation requested");
        DialogHelper.Confirmation.SetResult(true);
        await Until(() => !vm.IsEditMode && !vm.HasPlayLists && list.SelectionMode == ListViewSelectionMode.None &&
            page.FindName("EmptyGrid") is Grid { Visibility: Visibility.Visible }, "final delete exits edit and shows empty state");
        DialogHelper.Confirmation = null;
        File.AppendAllText(_resultPath, "PASS: real list edit, manual order, cancellation, retry, concurrency, select-all and confirmed IDs.\n");
    }

    private async Task CheckProjectionLifetimeAsync()
    {
        var source = new BulkObservableCollection<PlayList>();
        await source.ReplaceAllAsync(Enumerable.Range(1, 5000).Select(id => new PlayList { Id = id, Name = $"Name {id:D5}" }));
        int callbacks = 0;
        int thread = Environment.CurrentManagedThreadId;
        using var projection = new PlaylistOverviewProjection(source, "NameAsc", () =>
        {
            Check(Environment.CurrentManagedThreadId == thread, "projection callback on UI thread");
            callbacks++;
        });
        var removed = source[0];
        var replacement = new PlayList { Id = 1, Name = removed.Name };
        source[0] = replacement;
        await Until(() => ReferenceEquals(projection.Items[0], replacement), "same ID refresh replaces the object");
        removed.Name = "Z";
        replacement.SongCount++;
        replacement.CoverMusic = new Music();
        await Task.Yield();
        Check(callbacks == 1, "old reference and summary fields no longer schedule a sort");
        for (int i = 0; i < 25; i++) source[i].Name = "Z";
        await Until(() => projection.Items[^1].Id == 25, "coalesced bulk rename");
        Check(callbacks == 2 && projection.Items.Count == 5000, "one publication per batch");
        projection.SetSort("Added");
        source[0].Name = "A";
        await Task.Yield();
        Check(callbacks == 2, "name subscriptions detached outside name sort");
        projection.SetSort("NameAsc");
        source[1].Name = "A";
        projection.Dispose();
        source[2].Name = "B";
        await Task.Yield();
        Check(callbacks == 2, "leaving cancels queued callbacks and removes subscriptions");
        File.AppendAllText(_resultPath, "PASS: 5000 playlists, object replacement, coalesced rename and inactive projection.\n");
    }

    private async Task CheckDeepNavigationAsync(PlayListPage page)
    {
        var vm = page.ViewModel;
        var shared = vm.AppViewModel.AllPlayList;
        const int index = 150;
        var target = shared[index];
        static (int First, int Last) Visible(ListViewBase view) => view.ItemsPanelRoot switch
        {
            ItemsStackPanel list => (list.FirstVisibleIndex, list.LastVisibleIndex),
            ItemsWrapGrid grid => (grid.FirstVisibleIndex, grid.LastVisibleIndex),
            _ => (-1, -1)
        };

        static async Task SettleAsync()
        {
            await PlaylistOrderChecks.FrameAsync();
            await Task.Delay(250);
            await PlaylistOrderChecks.FrameAsync();
        }

        bool preserved = true;
        foreach (bool useList in new[] { false, true })
        {
            ListViewBase view = useList ? page.TestList : page.TestGrid;
            ListViewBase other = useList ? page.TestGrid : page.TestList;
            bool ShowsTarget() => Visible(view) is { First: >= 0 and <= index, Last: >= index } &&
                Template(view, target) is { IsLoaded: true };

            async Task ScrollToTargetAsync()
            {
                view.ScrollIntoView(target, ScrollIntoViewAlignment.Leading);
                await Until(ShowsTarget, "deep item realized before changing layout or edit mode");
                await SettleAsync();
                Check(ShowsTarget(), "the anchor was visible and stable before changing layout or edit mode");
            }

            // Both layouts have a live panel. The hidden one starts at the top, away from the anchor.
            vm.SetListView(!useList);
            vm.SetPlaylistSortIndex(1);
            vm.SetPlaylistSortIndex(3);
            await Until(() => Visible(other).First == 0 && !ReferenceEquals(other.ItemsSource, shared),
                "custom browsing still uses the sorted projection");
            vm.SetListView(useList);
            await Until(() => Visible(view).First == 0 && ReferenceEquals(view.ItemsSource, vm.DisplayedPlayLists),
                "active layout displays the custom projection");
            await ScrollToTargetAsync();
            vm.SetListView(!useList);
            vm.SetListView(useList);
            await SettleAsync();
            var afterSwitch = Visible(view);
            preserved &= ShowsTarget();

            await ScrollToTargetAsync();
            vm.SetPlaylistSortIndex(0);
            vm.SetListView(!useList);
            await SettleAsync();
            var afterSort = Visible(other);
            preserved &= afterSort.First == 0 && Template(other, shared[0]) is { IsLoaded: true };
            vm.SetListView(useList);
            vm.SetPlaylistSortIndex(3);
            await Until(() => Visible(view).First == 0, "custom order starts at the top before editing");

            await ScrollToTargetAsync();
            vm.SetEditMode(true);
            await Until(() => ReferenceEquals(view.ItemsSource, shared), "manual editing uses the shared collection");
            await SettleAsync();
            preserved &= ShowsTarget();
            File.AppendAllText(_resultPath, $"{view.Name} index {index}: same-frame switch {afterSwitch}, sort then switch {afterSort}, edit {Visible(view)}.\n");
            vm.SetEditMode(false);
            view.ScrollIntoView(shared[0], ScrollIntoViewAlignment.Leading);
            await Until(() => Visible(view).First == 0, "restore top of the playlist fixture");
        }
        Check(preserved, "keep the anchor on immediate return and edit, reset on explicit sorting");
    }

    private async Task CheckNavigationAsync(Grid host, PlayListPage page, MusicDatabaseService database)
    {
        var vm = page.ViewModel;
        var shared = vm.AppViewModel.AllPlayList;
        await shared.ReplaceAllAsync(Enumerable.Range(1, 500).Select(id => new PlayList { Id = id, Name = $"Playlist {id:D4}", SortOrder = id }));
        var list = page.TestList;
        // Exercise actual BrowseHost lifetime, including cached reentry and terminal release.
        ((IBrowsePage)page).Leave();
        host.Children.Remove(page);
        await Until(() => !page.IsLoaded, "switch the fixture to BrowseHost");
        var navigation = new BrowseHost
        {
            CreatePage = type => type == typeof(PlayListPage) ? page : new Page(),
            ReportError = error => throw new InvalidOperationException("BrowseHost failed.", error)
        };
        host.Children.Add(navigation);
        Check(navigation.Navigate(typeof(PlayListPage)), "enter the real browse host");
        await Until(() => Template(list, shared[0]) is { IsLoaded: true }, "list repopulated after empty state");
        var peer = FrameworkElementAutomationPeer.CreatePeerForElement((ListViewItem)list.ContainerFromIndex(0));
        ((IInvokeProvider)peer.GetPattern(PatternInterface.Invoke)).Invoke();
        await Until(() => vm.IsInDetailMode && vm.AppViewModel.CurrentPlayList == shared[0], "invoke row to open detail");
        page.CollapseDetail();
        await Until(() => !vm.IsInDetailMode && !page.DetailView.ViewModel.IsClosingForTransition, "return from detail");

        for (int i = 0; i < 3; i++)
        {
            vm.SetPlaylistSortIndex(1);
            list.ScrollIntoView(shared[150], ScrollIntoViewAlignment.Leading);
            await Until(() => list.ItemsPanelRoot is ItemsStackPanel { FirstVisibleIndex: 150 } &&
                Template(list, shared[150]) is { IsLoaded: true }, "list shows the requested leading item");
            vm.SetListView(false);
            await Until(() => page.TestGrid.ItemsPanelRoot is ItemsWrapGrid { FirstVisibleIndex: >= 0 }, "visible grid panel");
            var gridPanel = (ItemsWrapGrid)page.TestGrid.ItemsPanelRoot;
            await Until(() => gridPanel.FirstVisibleIndex <= 150 && gridPanel.LastVisibleIndex >= 150 &&
                Template(page.TestGrid, shared[150]) is { IsLoaded: true }, "grid restores list scroll anchor");
            vm.SetPlaylistSortIndex(0);
            await Until(() => gridPanel.FirstVisibleIndex == 0 && Template(page.TestGrid, shared[0]) is { IsLoaded: true }, "sorting resets scroll");
            vm.SetListView(true);
            await Until(() => Template(list, shared[0]) is { IsLoaded: true }, "list restores grid scroll anchor");
            var pool = LibraryCoverScope.Find(page)!;
            pool.ReturnBitmap(new Microsoft.UI.Xaml.Media.Imaging.WriteableBitmap(13, 17));
            Check(navigation.Navigate(typeof(Page)), "leave overview");
            Check(pool.TakeBitmap(13, 17) is null, "inactive overview cannot rent a cover");
            await Until(() => !page.IsLoaded && vm.DisplayedPlayLists is null && list.ItemsSource is null &&
                page.TestGrid.ItemsSource is null, "leave detaches both controls and VM projection");
            Check(navigation.Navigate(typeof(PlayListPage)), "reenter the cached overview");
            Check(LibraryCoverScope.Find(page)!.TakeBitmap(13, 17) is null, "reentry starts with no retired buffers");
            await Until(() => Template(list, shared[0])?.FindName("TitleText") is TextBlock { IsLoaded: true } text &&
                text.Text == shared[0].Name, "reuse restores the list and title");
        }
        await CheckDeepNavigationAsync(page);
        vm.SetEditMode(true);
        list.SelectedItems.Add(shared[0]);
        var pending = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        database.SaveOrder = (_, _) => pending.Task;
        var commit = vm.MoveSelectedPlayListAsync(1);
        var drain = Services.GetRequiredService<ApplicationTasks>().DrainCommittedAsync();
        Check(!drain.IsCompleted && !commit.IsCompleted, "shutdown waits for started order commits");
        await Until(() => Template(list, shared[0]) is { IsLoaded: true }, "moved row realized");
        var oldRoot = Template(list, shared[0])!;
        var oldTitle = (TextBlock)oldRoot.FindName("TitleText");
        Check(navigation.Navigate(typeof(Page)), "leave while a commit is pending");
        await Until(() => !page.IsLoaded && !oldTitle.IsLoaded, "leave before final release");
        await Until(() => !navigation.HasPendingPage && page.Content is null, "actual 2.5s browse cache expiry releases the old page");
        navigation.Shutdown();
        Check(oldTitle.Text.Length == 0, "realized row releases its text after cache expiry");
        pending.SetResult(true);
        await Task.WhenAll(drain, commit);
        Check(vm.DisplayedPlayLists is null && vm.SelectedPlayListsCount == 0 && !vm.IsReorderingPlayLists,
            "late commit must not reactivate the retired overview");
        File.AppendAllText(_resultPath, "PASS: row invocation, detail return, scroll anchors, three reentries, retired title cleared and shutdown drain.\n");
    }
}
