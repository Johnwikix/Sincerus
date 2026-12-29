using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.Services;
using WinUIMusicPlayer.Utils;

internal sealed partial class TestApp
{
    // Exercise the real singleton and SQLite connection after the standard M07–M10 scenario.
    private async Task CheckDiscoveryReviewAsync()
    {
        Model.SearchQuery = "";
        await UntilAsync(() => !Model.IsLoading && Model.IsInBrowseMode && Model.IsLayoutActive, "D05 source root");
        var heading = (StackPanel)Page.FindName("SearchPrelude");
        var input = (AutoSuggestBox)Page.FindName("DiscoverSearchBox");
        var tools = (StackPanel)Page.FindName("DiscoverSearchTools");
        await DrainAsync();
        var origin = new Windows.Foundation.Point(0, 0);
        double left = input.TransformToVisual(tools).TransformPoint(origin).X;
        Check(heading.Children.Count > 0 && Math.Abs(input.ActualWidth - Math.Min(400, tools.ActualWidth)) < 1 && Math.Abs(left) < 1,
            "D05 inline search is aligned with the plugin heading");
        await SelectMatrixSourceAsync(-1);
        Check(heading.Children.Count == 0 && heading.Visibility == Visibility.Collapsed &&
            Math.Abs(input.ActualWidth - tools.ActualWidth) < 1,
            "D05 aggregate clears plugin heading and inline width");
        await SelectMatrixSourceAsync(SourceA.Id);

        // Shadow one table in this fixture's private connection. The production batch read
        // now fails without modifying the real schema, the selected song or the write service.
        int changes = await Store.ExecuteScalarAsync<int>("SELECT total_changes()");
        await Store.ExecuteAsync("CREATE TEMP TABLE PinnedRadioStation (Broken INTEGER)");
        try
        {
            await SubmitMatrixAsync("声景");
            var waiting = GroupA.Items[0];
            var button = BoundButton(Model.ToggleFavoriteOrPinCommand, waiting);
            Check(waiting.PreviewMusic.IsFavoriteUnknown && AutomationProperties.GetName(button)
                .Contains(ToolUtils.GetString("MusicActionStateUnknown")), "M07 failed state read presents an unknown action");
            await ClickAsync(button);
            Check(Actions.Message == ToolUtils.GetString("MusicActionStateRetry"), "M07 failed reread gives feedback");
        }
        finally { await Store.ExecuteAsync("DROP TABLE temp.PinnedRadioStation"); }

        var row = GroupA.Items[0];
        await ClickAsync(BoundButton(Model.ToggleFavoriteOrPinCommand, row));
        Check(row.PreviewMusic.IsFavorite && !row.PreviewMusic.IsFavoriteUnknown && GroupA.Items[3].PreviewMusic.IsFavorite &&
            changes == await Store.ExecuteScalarAsync<int>("SELECT total_changes()"),
            "M07 first confirmed read preserves an existing favorite without toggling");
        Actions.IsOpen = false;

        var observer = new object();
        int reads = 0;
        Store.Tracer = sql => { if (sql.Contains("SELECT", StringComparison.OrdinalIgnoreCase)) Interlocked.Increment(ref reads); };
        Store.Trace = true;
        try
        {
            await Actions.Projection.AttachAsync(observer, new[] { row.PreviewMusic });
            await Actions.Projection.AttachAsync(observer, new[] { row.PreviewMusic });
            Check(reads == 0, "R01 rebind an observed song under two owners without SQL");
        }
        finally
        {
            Store.Trace = false;
            Store.Tracer = null;
            Actions.Projection.Detach(observer);
        }

        var radio = GroupA.Items[1].PreviewMusic;
        int calls = Calls.Total;
        Model.Deactivate();
        await Actions.SetPinnedAsync(radio, true);
        await DrainAsync();
        Model.Activate(Page.DispatcherQueue);
        await UntilAsync(() => Model.PinnedStations.Count == 1, "M07 inactive station add");
        Check(Calls.Total == calls && radio.IsFavorite, "M07 refresh inactive pin without rerunning the search");
        Model.Deactivate();
        await Actions.SetPinnedAsync(radio, false);
        await DrainAsync();
        Model.Activate(Page.DispatcherQueue);
        await UntilAsync(() => Model.PinnedStations.Count == 0, "M07 inactive station removal");
        Check(Calls.Total == calls && !radio.IsFavorite, "M07 refresh inactive unpin without rerunning the search");

        await Actions.SetPinnedAsync(radio, true);
        await UntilAsync(() => Model.PinnedStations.Count == 1, "M07 pin before source change");
        var station = Model.PinnedStations[0];
        var order = State.Queue.CaptureOrderIds();
        try
        {
            await Store.ExecuteAsync("UPDATE WebDavSource SET Enabled=0 WHERE Id=?", SourceA.Id);
            await (Task)Invoke(Model, "ReloadSourcesAndPinsAsync")!;
            await station.PlayCommand.ExecuteAsync(station);
            Check(Model.PinnedStations.Count == 0 && State.Queue.CaptureOrderIds().SequenceEqual(order) &&
                await Store.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM PinnedRadioStation WHERE SourceId=?", SourceA.Id) == 1,
                "M10 inactive station cannot replace the queue and saved metadata is retained");
        }
        finally
        {
            await Store.ExecuteAsync("UPDATE WebDavSource SET Enabled=1 WHERE Id=?", SourceA.Id);
            await (Task)Invoke(Model, "ReloadSourcesAndPinsAsync")!;
            await Actions.SetPinnedAsync(radio, false);
            await UntilAsync(() => Model.PinnedStations.Count == 0, "M07 cleanup station");
        }
    }
}
