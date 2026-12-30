using Microsoft.UI.Xaml.Controls;
using WinUIMusicPlayer.Model;

internal sealed partial class TestApp
{
    private async Task CheckLazyPagingAsync()
    {
        await SubmitMatrixAsync("deep");
        var group = GroupA;
        var first = group.Items[0];
        var oldPreview = new WeakReference<Music>(first.PreviewMusic);
        var scroll = (ScrollViewer)CurrentCustomView.FindName("LayoutScroll");
        var rows = Visible(CurrentCustomView).OfType<ItemsRepeater>().Single(r => r.ItemsSourceView?.Count == 30);
        long baseline = GC.GetTotalMemory(false);
        // Drive the real ScrollViewer, including a first trigger above the bottom.
        for (int count = 60; count <= 1080; count += 30)
        {
            scroll.UpdateLayout();
            scroll.ChangeView(null, scroll.ScrollableHeight - scroll.ViewportHeight / 2, null, true);
            await UntilAsync(() => group.Items.Count == count && !Model.IsLoadingMore, $"lazy search {count}");
            await Task.Delay(75);
        }
        await DrainAsync();
        long delta = GC.GetTotalMemory(false) - baseline;
        Check(ReferenceEquals(first, group.Items[0]) && ReferenceEquals(group, GroupA) &&
            rows.ItemsSourceView.Count == 1080 && !Model.HasMoreSearchResults && Model.IsLayoutActive &&
            Calls.Snapshot().Count(c => c.StartsWith("search|deep|")) == 36,
            "D07 search appends 36 pages in the same custom list without truncation or duplicate calls");
        Check(rows.TryGetElement(0) == null && !oldPreview.TryGetTarget(out _) && Subscribers() < 60 &&
            Owners() < 60, $"D07 released first preview, owners={Owners()}, subscriptions={Subscribers()}, managed delta={delta}");
        double offset = scroll.VerticalOffset;
        var anchor = group.Items[1040];
        await Model.OpenAlbumCommand.ExecuteAsync(anchor);
        await UntilAsync(() => Model.DetailTracks.Count == 50 && !Model.IsLoading, "D07 deep detail");
        await DrainAsync();
        var detail = (ScrollViewer)CurrentCustomView.FindName("LayoutScroll");
        for (int count = 100; count <= 250; count += 50)
        {
            detail.UpdateLayout();
            detail.ChangeView(null, detail.ScrollableHeight, null, true);
            await UntilAsync(() => Model.DetailTracks.Count == count && !Model.IsLoadingMore, $"lazy album {count}");
            await Task.Delay(75);
        }
        Check(Model.IsLayoutActive && !Model.HasMoreDetailTracks, "D07 custom detail stays active after 200");
        int calls = Calls.Total;
        Check(Model.TryGoBack(), "D07 back to search");
        await UntilAsync(() => !Model.IsLoading && !Model.IsInDetailMode && Model.SearchGroups.Count == 1,
            "D07 return complete");
        await DrainAsync();
        scroll = (ScrollViewer)CurrentCustomView.FindName("LayoutScroll");
        Check(GroupA.Items.Count == 1080 && Calls.Total - calls <= 11 && Math.Abs(scroll.VerticalOffset - offset) < 2,
            $"D07 back restores offset {offset:F1} -> {scroll.VerticalOffset:F1}, {GroupA.Items.Count} items, {Calls.Total - calls} calls");
        // Force a transient failure in the uncached tail during a second return.
        await Model.OpenAlbumCommand.ExecuteAsync(GroupA.Items[1040]);
        await DrainAsync();
        Check(Model.TryGoBack(), "D07 return with a failing continuation");
        await UntilAsync(() => !Model.IsLoading && Model.ShowAppendRetry, "D07 failed replay");
        await DrainAsync();
        var retry = (Button)CurrentCustomView.FindName("LayoutNext");
        Check(GroupA.Items.Count == 990 && retry.ActualHeight > 0 &&
            Calls.Count("search|deep|990|30") == 3, "D07 preserved prefix without retry loop");
        await ClickAsync(retry);
        await DrainAsync();
        Check(GroupA.Items.Count == 1080 && !Model.ShowAppendRetry && Calls.Count("search|deep|990|30") == 4 &&
            Math.Abs(scroll.VerticalOffset - offset) < 2, "D07 retry resumes the missing tail and restores the anchor");
        Model.ToggleLayoutCommand.Execute(null);
        await UntilAsync(() => !Model.IsLayoutActive, "D07 default renderer");
        await DrainAsync();
        var native = (ScrollViewer)Page.FindName("DiscoverResults");
        Check(native.VerticalOffset > native.ViewportHeight && Owners() < 60, "D07 native keeps deep anchor and virtualizes");
        await SubmitMatrixAsync("长列表");
        native.UpdateLayout();
        native.ChangeView(null, native.ScrollableHeight, null, true);
        await UntilAsync(() => GroupA.Items.Count == 50 && !Model.IsLoadingMore, "D07 native continuation");
        Check(!Model.IsLayoutActive && GroupA.Items.Count == 50, "D07 native search loads one page on scroll");
        await SubmitMatrixAsync("delayed");
        native.ChangeView(null, native.ScrollableHeight, null, true);
        await UntilAsync(() => Model.IsLoadingMore && Calls.Count("search|delayed|late|30") == 1,
            "D07 slow continuation in flight");
        await SubmitMatrixAsync("replacement");
        await Task.Delay(420);
        Check(!Model.IsLoadingMore && GroupA.Items.Count == 1 && GroupA.Items[0].Item.Id == "replacement",
            "D07 late continuation cannot append to the next query");
        await CheckGridPagingAsync();
        Invoke(_host, "Shutdown");
        Model.Stop();
        await DrainAsync();
        Check(Subscribers() == 0 && Owners() == 0, "D07 releases all projection leases");
    }

    private async Task CheckGridPagingAsync()
    {
        Model.SearchQuery = "";
        await UntilAsync(() => Model.IsInBrowseMode && !Model.IsLoading, "D07 home before grid");
        Model.ToggleLayoutCommand.Execute(null);
        await UntilAsync(() => Model.IsLayoutActive, "D07 enable grid layout");
        Model.SelectedScope = Model.ScopeOptions.Single(s => s.Kind == "album");
        await SubmitMatrixAsync("grid");
        var layout = CurrentCustomView;
        var scroll = (ScrollViewer)layout.FindName("LayoutScroll");
        var rows = Visible(layout).OfType<ItemsRepeater>().Single(r => r.Layout is UniformGridLayout);
        Model.LayoutSettings.SetEnabled(SourceB, true);
        await DrainAsync();
        for (int count = 60; count <= 240; count += 30)
        {
            scroll.UpdateLayout();
            scroll.ChangeView(null, scroll.ScrollableHeight, null, true);
            await UntilAsync(() => GroupA.Items.Count == count && !Model.IsLoadingMore, $"D07 grid {count}");
            await Task.Delay(100);
        }
        await DrainAsync();
        Check(Model.IsLayoutActive && rows.ItemsSourceView.Count == 240 && rows.TryGetElement(0) == null &&
            Calls.Snapshot().Count(c => c.StartsWith("search|grid|")) == 8, "D07 grid recycles cards after 200");
        double offset = scroll.VerticalOffset;
        await Model.PrimaryItemActionCommand.ExecuteAsync(GroupA.Items[205]);
        await DrainAsync();
        Check(Model.IsInDetailMode && Model.TryGoBack(), "D07 back from grid album");
        await UntilAsync(() => !Model.IsLoading && Model.SearchGroups.Count == 1, "D07 grid replay");
        await DrainAsync();
        Check(GroupA.Items.Count == 240 && Math.Abs(scroll.VerticalOffset - offset) < 2,
            $"D07 grid restores offset {offset:F1} -> {scroll.VerticalOffset:F1}");
    }
}
