using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.Services;
using WinUIMusicPlayer.Services.Online;
using WinUIMusicPlayer.View.Controls;
using WinUIMusicPlayer.ViewModel.Pages;

internal sealed partial class TestApp
{
    private async Task CheckMatrixAsync()
    {
        Log("D06 scenario " + Scenario);
        Root.Height = 712;
        Root.Width = 1060;
        if (IsRestart)
        {
            await CheckRestartAsync();
            return;
        }
        await UntilAsync(() => !Model.IsLoading && Model.SourceOptions.Count == 3, "D06 initial catalogue");
        if (Scenario == "matrix-cost")
        {
            await MeasureVisibleCostAsync();
            return;
        }
        if (Scenario == "matrix-search-only")
        {
            await CheckSearchOnlyAsync();
            return;
        }
        await CheckEmptyPlaylistPickerAsync();
        await PopulateLibraryAsync();
        await EnterMatrixSourceAsync();
        if (Scenario == "matrix-lazy")
        {
            await CheckLazyPagingAsync();
            return;
        }
        if (Scenario is "matrix-active" or "matrix-off")
        {
            Check(Page.FindName("PreviewLayer") == null && Page.FindName("SongPreview") == null,
                "D15 discovery uses inline controls without the Home hover overlay");
            await CheckShelfPagingAsync();
            await CheckCardMotionAsync();
        }
        if (Scenario == "matrix-active") await CheckLayoutSurfaceAsync();
        if (Scenario == "matrix-flat") await CheckFlatBrowseAsync();
        if (Scenario is "matrix-active" or "matrix-bad" or "matrix-off") await CheckCollectionsAsync();
        if (Scenario == "matrix-active") await CheckAlbumCoversAsync();
        await SubmitMatrixAsync("声景", MatrixAggregate ? 2 : 1);
        Check(Model.IsLayoutActive == MatrixCustom &&
              Visible(Page).OfType<DiscoverLayoutView>().Count() == (MatrixCustom ? 1 : 0),
            $"D06 selected search renderer {Scenario} custom={Model.IsLayoutActive}");
        Check(Calls.Snapshot().Count(c => c.StartsWith("search|声景|")) == (MatrixAggregate ? 2 : 1) &&
            Model.ShowLayoutWarning == (Scenario == "matrix-bad"),
            "D06 one request per participant and warning limited to the invalid route");
        var rows = GroupA.Items;
        Check(rows.Count == 4 && rows[0].Item.Id == rows[3].Item.Id && rows[1].IsLiveStream &&
            !rows[2].IsPlayable, "D04 response contains two occurrences of one track, a radio and an artist");
        var other = MatrixAggregate ? Model.SearchGroups.Single(g => g.Source.Id == SourceB.Id).Items[0].PreviewMusic :
            OnlineTrackProjection.ToEphemeralMusic(SourceB, rows[0].Item);
        if (Scenario is "matrix-active" or "matrix-off") await CheckDownloadBadgesAsync(LibraryRoot, rows[0]);
        Check(rows[0].CanDownload == (Scenario is "matrix-active" or "matrix-off" or "matrix-bad"),
            "D04 download follows the track source capability in default and custom layouts");
        await CheckMatrixCommandsAsync(rows);
        if (Scenario == "matrix-active")
        {
            await CheckOverflowAsync(rows[3]);
            await CheckOnlinePlaylistPickerAsync(rows[0].PreviewMusic);
            await CheckNativePlaylistDialogAsync();
        }
        int jsCalls = Calls.Total;
        await CheckActionsAsync(rows, other);
        Check(Calls.Total == jsCalls && !Calls.Snapshot().Any(c => c is "media" or "personal"),
            "D04 personal commands never re-entered the plugin and no personal fields were visible");
        await CheckExpiredRowsAsync(rows[0]);
        if (Scenario == "matrix-active")
        {
            await CheckDiscoveryReviewAsync();
            await CheckQueueAuthorityAsync(rows[0].PreviewMusic, "in memory");
            await CheckAccountEditorAsync();
        }
        Invoke(_host, "Shutdown");
        Model.Stop();
        await DrainAsync();
        await CheckRestoredAndOfflineAsync();
        await CheckPlaylistPickerAsync();
        Check(Subscribers() == 0 && Owners() == 0, "D06 transient UI owners released");
        Log($"D06 {Scenario} completed with {Calls.Total} traced calls");
    }

    private async Task EnterMatrixSourceAsync()
    {
        Check(!Model.IsLayoutActive && Model.SelectedSource?.Source is null, "D06 aggregate launches on default page");
        var settings = (DiscoverLayoutSettings)Host.GetService(typeof(DiscoverLayoutSettings))!;
        if (MatrixAggregate)
        {
            settings.SetEnabled(SourceA, true);
            settings.SetEnabled(SourceB, true);
            settings.SetGlobal(true);
            await DrainAsync();
            Check(!Model.CanUseLayout && !Model.IsLayoutActive, "D06 opted-in aggregate never activates either layout");
            return;
        }
        await SelectMatrixSourceAsync(SourceA.Id);
        bool hasUi = Scenario != "matrix-no-ui";
        Check(Model.CanUseLayout == hasUi && !Model.IsLayoutActive, "D06 source defaults to native discovery");
        if (!hasUi) return;
        int prior = Calls.Total;
        var toggle = (Button)Page.FindName("LayoutToggle");
        var icon = (FontIcon)toggle.Content;
        string originalGlyph = icon.Glyph;
        Check(toggle.IsEnabled && toggle.Command == Model.ToggleLayoutCommand,
            "D06 current source has a host-owned opt-in");
        if (Environment.GetEnvironmentVariable("DISCOVER_UI_PHASE") == "OptIn")
        {
            Check(toggle.IsLoaded && toggle.ActualWidth > 0 && toggle.Focus(FocusState.Keyboard),
                "R02 optional user control ready");
            await SendPickerKeyAsync(toggle, 0x0D);
        }
        else toggle.Command.Execute(toggle.CommandParameter);
        await UntilAsync(() => Model.IsLayoutActive, "D06 enable layout");
        Check(icon.Glyph != originalGlyph, "D06 layout toggle changes glyph with its action");
        if (Scenario == "matrix-off")
        {
            Model.DisableLayoutsCommand.Execute(null);
            await UntilAsync(() => !Model.IsLayoutActive, "D06 disable globally");
            Check(icon.Glyph == originalGlyph, "D06 layout toggle restores its glyph");
        }
        await DrainAsync();
        Check(!settings.IsEnabled(SourceB) && Calls.Total == prior && Model.SelectedSource?.SourceId == SourceA.Id,
            "D06 enabling or disabling keeps source, makes no new provider calls and preserves sibling preference");
    }

    private async Task SelectMatrixSourceAsync(int id)
    {
        Model.SelectedSource = Model.SourceOptions.Single(s => s.SourceId == id);
        await DrainAsync();
        await UntilAsync(() => !Model.IsLoading && Model.SelectedSource?.SourceId == id, "D06 switching source");
        await DrainAsync();
    }

    private async Task SubmitMatrixAsync(string query, int groups = 1)
    {
        Model.SearchQuery = query;
        await Model.SearchCommand.ExecuteAsync(null);
        await ResultsAsync(groups);
        Check(Model.SearchQuery == query, "D06 current term " + query);
    }

    private async Task CheckMatrixCommandsAsync(IReadOnlyList<DiscoverItemViewModel> rows)
    {
        int before = await Store.ExecuteScalarAsync<int>("SELECT total_changes()");
        var order = BuildSelection(rows, rows[3], out int index);
        var live = BuildSelection(rows, rows[1], out int liveIndex);
        Check(order.Count == 2 && index == 1 && ReferenceEquals(order[1], rows[3].PreviewMusic) &&
            live.Count == 1 && liveIndex == 0 && live[0].IsLiveStream, "D04 second occurrence selected; live queue is isolated");
        await Model.OpenAlbumCommand.ExecuteAsync(rows[0]);
        Check(!Model.IsInDetailMode && !rows[0].CanOpenAlbum, "D04 missing album ID cannot navigate");
        var bogus = (List<DiscoverItemViewModel>)Invoke(Model, "MapItems", SourceA, new[] { rows[0].Item })!;
        await RejectMatrixRowAsync(bogus.Single(), "same-key row outside the current response");
        Check(before == await Store.ExecuteScalarAsync<int>("SELECT total_changes()"), "D04 forged actions write nothing");
        Check(!rows[1].CanDownload && !Model.DownloadCommand.CanExecute(rows[1]),
            "D04 live stations have no download action");
        var radio = BoundButton(Model.ToggleFavoriteOrPinCommand, rows[1]);
        await ClickAsync(radio);
        await UntilAsync(() => Model.PinnedStations.Count == 1, "D04 pin by row");
        Check(await Store.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM PinnedRadioStation WHERE SourceId=?",SourceA.Id) == 1 &&
              !rows[1].CanAddToPlaylist, "D04 live action pins a station and offers no playlist operation");
        await ClickAsync(BoundButton(Model.ToggleFavoriteOrPinCommand, rows[1]));
        await UntilAsync(() => Model.PinnedStations.Count == 0, "D04 unpin");
        await DrainAsync();
    }

    private async Task CheckOverflowAsync(DiscoverItemViewModel row)
    {
        var favorite = BoundButton(Model.ToggleFavoriteOrPinCommand, row);
        var tools = (Grid)favorite.Parent;
        var more = tools.Children.OfType<Button>().Single(button => button.Flyout is MenuFlyout);
        var menu = (MenuFlyout)more.Flyout;
        int before = State.Queue.Playing.Count;
        int calls = Calls.Total;
        Check(menu.Items.Count == 0, "D04 secondary actions are deferred until first opening");
        for (int attempt = 0; attempt < 2; ++attempt)
        {
            menu.ShowAt(more);
            await UntilAsync(() => menu.IsOpen && menu.Items.Count != 0, "D04 open overflow on second occurrence");
            var next = menu.Items.OfType<MenuFlyoutItem>().Single(item => item.Command == Model.PlayNextItemCommand);
            var download = menu.Items.OfType<MenuFlyoutItem>().Single(item => item.Command == Model.DownloadCommand);
            Check(menu.Items.Count == 2 && download.IsEnabled && ReferenceEquals(download.CommandParameter, row),
                $"D04 overflow opening {attempt + 1} targets the current track for download");
            Check(ReferenceEquals(next.Command, Model.PlayNextItemCommand) &&
                ReferenceEquals(next.CommandParameter, row) && next.IsEnabled,
                $"D04 overflow opening {attempt + 1} binds one current next action");
            if (attempt == 1) next.Command.Execute(next.CommandParameter);
            menu.Hide();
            await UntilAsync(() => !menu.IsOpen, "D04 close overflow");
            await DrainAsync();
        }
        Check(State.Queue.Playing.Count == before + 1 &&
            State.Queue.Playing.Contains(row.PreviewMusic) && Calls.Total == calls,
            "D04 overflow next enqueues exactly one track without contacting the provider");
    }

    private async Task RejectMatrixRowAsync(DiscoverItemViewModel row, string reason)
    {
        var queue = State.Queue.CaptureOrderIds();
        int changes = await Store.ExecuteScalarAsync<int>("SELECT total_changes()");
        int calls = Calls.Total;
        Model.PlayNextItemCommand.Execute(row);
        await Model.ToggleFavoriteOrPinCommand.ExecuteAsync(row);
        await Model.AddToPlaylistCommand.ExecuteAsync(row).WaitAsync(TimeSpan.FromSeconds(2));
        await Model.DownloadCommand.ExecuteAsync(row).WaitAsync(TimeSpan.FromSeconds(2));
        Check(State.Queue.CaptureOrderIds().SequenceEqual(queue) && Calls.Total == calls &&
            changes == await Store.ExecuteScalarAsync<int>("SELECT total_changes()"), "D04 rejects " + reason);
    }
}
