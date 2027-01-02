using Microsoft.UI.Xaml.Controls;
using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.Services;
using WinUIMusicPlayer.Services.WebDav;

internal sealed partial class TestApp
{
    private async Task CheckAlbumCoversAsync()
    {
        var previousScope = Model.SelectedScope?.Kind;
        Model.SelectedScope = Model.ScopeOptions.Single(s => s.Kind == "album");
        await SubmitMatrixAsync("grid");
        ItemsRepeater GridRows() => Visible(CurrentCustomView).OfType<ItemsRepeater>().Single(r => r.Layout is UniformGridLayout);
        var original = await ReadRowCoversAsync(GridRows(), 0);
        await CheckCardMotionAsync();
        Check(original.Distinct().Count() == 8, "D05 album grid starts with eight distinct decoded images");
        string onlineThumbDir = WinUIMusicPlayer.Services.WebDav.WebDavCachePaths.OnlineThumbnails(AppSettings.MusicCoverCache);
        Check(Directory.Exists(onlineThumbDir) && Directory.EnumerateFiles(onlineThumbDir, "*.bmp").Any(),
            "D05 album grid caches decoded thumbnails under WebDav\\OnlineThumbnails");

        var library = Host.GetService(typeof(WebDavLibraryService))!;
        var remote = (SemaphoreSlim)library.GetType().GetField("_coverSlot", InstanceMembers)!.GetValue(library)!;
        // Simulate a busy remote reader without reaching a provider. Leaving the details page
        // cancels its pending loads. Cached grid entries must recover before the network unblocks.
        await remote.WaitAsync();
        try
        {
            await Model.PrimaryItemActionCommand.ExecuteAsync(GroupA.Items[1]);
            await DrainAsync();
            Check(Model.IsInDetailMode && Model.TryGoBack(), "D05 back from grid album");
            await UntilAsync(() => !Model.IsLoading && Model.SearchGroups.Count == 1, "D05 cached album grid replay");
            await DrainAsync();
            Check((await ReadRowCoversAsync(GridRows(), 0)).SequenceEqual(original),
                "D05 returning from album detail restores cached artwork despite a busy network reader");
            await Model.RefreshCommand.ExecuteAsync(null);
            await DrainAsync();
            Check((await ReadRowCoversAsync(GridRows(), 0)).SequenceEqual(original),
                "D05 refreshed album cards display their own decoded images");
        }
        finally { remote.Release(); }

        Model.SearchQuery = "";
        await UntilAsync(() => Model.IsInBrowseMode && !Model.IsLoading, "D05 home after album grid");
        Model.SelectedScope = Model.ScopeOptions.Single(s => s.Kind == previousScope);
    }
}
