using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using WinUIMusicPlayer.Services.RemoteSources;
using WinUIMusicPlayer.Services.SourcePlugins;
using WinUIMusicPlayer.View.Controls;

internal sealed partial class TestApp
{
    private async Task CheckLayoutAsync()
    {
        var descriptor = MusicSourceProviderRegistry.Default.TryGetDescriptor(SourceA.ProviderId)!;
        var layout = (DiscoverLayout)descriptor.Layout!;
        foreach (var diagnostic in layout.Diagnostics)
            Log($"D03 {diagnostic.Route}/{diagnostic.BlockId}: {diagnostic.Code}");
        Log("D03 ready routes " + string.Join(", ", layout.Pages.Keys));
        Check(layout.IsValid && layout.Pages.Count == 5, "D03 complete v3 five-route package loaded by production scanner");
        await UntilAsync(() => Model.SourceOptions.Count == 3 && !Model.IsLoading, "D03 aggregate initialized");
        Check(!Visible(Page).OfType<DiscoverLayoutView>().Any(), "D03 production entry retains the default page");
        _host.Opacity = 0;
        _host.IsHitTestVisible = false;
        var preview = new DiscoverLayoutView();
        Root.Children.Add(preview);
        try
        {
            preview.Preview(layout.Pages["home"], Model, "zh-CN");
            Check(preview.State == "error", "D03 aggregate cannot render another instance's layout");
            Model.SelectedSource = Model.SourceOptions.Single(s => s.SourceId == SourceA.Id);
            await UntilAsync(() => !Model.IsLoading && Model.BrowseSections.Count == 2, "D03 single source Jint browse");
            int calls = Calls.Total;
            preview.Preview(layout.Pages["home"], Model, "zh-CN");
            await ShotAsync("layout-home", 1060, false, 712);
            Check(((ScrollViewer)preview.FindName("CategoryScroll")).Visibility == Visibility.Collapsed,
                "D03 preview hides categories for an empty query");
            Check(preview.State == "ready" && preview.SearchInput.IsLoaded &&
                Visible(preview).OfType<TextBlock>().Any(t => t.Text == "浏览音乐") &&
                Visible(preview).OfType<ItemsRepeater>().Any(r => r.Layout is UniformGridLayout) &&
                Calls.Total == calls, "D03 grid and shelf localize and reuse exactly one loaded response");
            preview.Preview(layout.Pages["home"], Model, "en-US");
            await DrainAsync();
            Check(Visible(preview).OfType<TextBlock>().Any(t => t.Text == "Explore"), "D03 default localization fallback");

            var album = Model.BrowseSections[0].Items[0];
            await Model.PrimaryItemActionCommand.ExecuteAsync(album);
            await UntilAsync(() => !Model.IsLoading && Model.DetailTracks.Count == 8, "D03 Jint album tracks");
            preview.Preview(layout.Pages["album"], Model, "zh-CN");
            await ShotAsync("layout-album", 860, false);
            Check(preview.State == "ready" && LayoutTitles(preview).Any(t => t.Text == "雨落松林"),
                "D03 album title and native list template");
            Check(Model.TryGoBack(), "D03 return to selected source");
            await UntilAsync(() => !Model.IsLoading && !Model.IsInDetailMode, "D03 album closed");

            foreach (var query in new[] { "empty", "broken", "自然声景" })
            {
                Model.SearchQuery = query;
                Task search = Model.SearchCommand.ExecuteAsync(null);
                if (query == "自然声景")
                {
                    preview.Preview(layout.Pages["search"], Model, "zh-CN");
                    Check(preview.State == "loading", "D03 pending Jint search renders loading state");
                }
                await search;
                await DrainAsync();
                preview.Preview(layout.Pages["search"], Model, "zh-CN");
                string expected = query == "broken" ? "error" : query == "自然声景" ? "ready" : "empty";
                Check(preview.State == expected, $"D03 search state {expected}, got {preview.State}");
            }
            for (int i = 0; i < 7; i++) await Model.LoadMoreSearchCommand.ExecuteAsync(null);
            Check(GroupA.Items.Count == 200, "D03 eight Jint pages retained");
            preview.Preview(layout.Pages["search"], Model, "zh-CN");
            await ShotAsync("layout-list", 397, true);
            await CheckPreviewRecycleAsync(preview);
            await Model.LoadMoreSearchCommand.ExecuteAsync(null);
            preview.Preview(layout.Pages["search"], Model, "zh-CN");
            Check(preview.State == "overflow" && GroupA.Items.Count == 201 && !LayoutTitles(preview).Any(),
                "D03 excess data declines preview without truncating the default page");
            await CheckGalleryCoversAsync();
        }
        finally
        {
            preview.Clear();
            Root.Children.Remove(preview);
            Invoke(_host, "Shutdown");
        }
    }

    private static IEnumerable<TextBlock> LayoutTitles(DiscoverLayoutView preview) =>
        Visible(preview).OfType<TextBlock>().Where(t => t.Name == "LayoutItemTitle");

    private async Task CheckPreviewRecycleAsync(DiscoverLayoutView preview)
    {
        var rows = Visible(preview).OfType<ItemsRepeater>().Single(r => r.ItemsSourceView?.Count == 200);
        var scroll = (ScrollViewer)preview.FindName("LayoutScroll");
        int initial = LayoutTitles(preview).Count();
        int cleared = 0;
        rows.ElementClearing += (_, _) => cleared++;
        Check(initial is > 0 and < 200 && scroll.ScrollableHeight > 0, $"D03 virtualized list realized {initial}/200");
        scroll.ChangeView(null, scroll.ScrollableHeight, null, true);
        await UntilAsync(() => cleared > 0 && rows.TryGetElement(199) != null, "D03 reach last row");
        Check(rows.TryGetElement(0) is null && LayoutTitles(preview).Any(t => t.Text.EndsWith("200")),
            $"D03 scroll recycled {cleared} rows and rebound item 200");
        preview.Clear();
        await DrainAsync();
        Check(rows.ItemsSource is null && preview.State == "empty" && !LayoutTitles(preview).Any(),
            "D03 clear detaches all preview rows");
    }
}
