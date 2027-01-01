using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.Services;
using WinUIMusicPlayer.Services.Online;
using WinUIMusicPlayer.View;
using WinUIMusicPlayer.ViewModel.Pages;

internal sealed partial class TestApp
{
    // Dedicated process, with no fixture rows inserted into the presenter. Page state here is populated
    // solely by actual Jint requests via OnlineDiscoveryService and DiscoverDataSession.
    private async Task CheckDiscoveryRoutesAsync()
    {
        await ResultsAsync(2);
        Check(Calls.Count("a|collection:album|superseded|-") == 0 &&
              Model.SearchQuery == "orchard" && Model.SelectedSource?.Source is null &&
              Calls.Count("a|search:track|orchard|-") == 1 && Calls.Count("b|search:track|orchard|-") == 1,
            "D01 external search before activation fans out once after providers become available");
        int initial = Calls.Total;
        Model.SubmitExternalSearch("orchard");
        await Model.SearchCommand.ExecuteAsync(null);
        Check(!Model.IsLoading && Calls.Total == initial, "D01 repeated identical submit does not dispatch twice");
        var tracks = GroupA.Items;
        var queue = BuildSelection(tracks, tracks[2], out int position);
        Check(queue.Count == 3 && position == 2 && tracks[0].Item.Id == tracks[2].Item.Id &&
              ReferenceEquals(queue[position], tracks[2].PreviewMusic),
            "D01 real response preserves exact duplicate playback position");
        await CheckPlaybackLinksAsync(queue[position]);
        var unsupported = Model.SearchGroups.Single(group => group.Source.Id == SourceB.Id).Items[0];
        Check(tracks[2].CanDownload && !unsupported.CanDownload && unsupported.DownloadMusic is null &&
            !MusicDownloadService.IsCandidate(unsupported.PreviewMusic), "D01 download capability is per source");
        Check(unsupported.DownloadBadgeMusic == unsupported.PreviewMusic &&
            tracks[2].DownloadBadgeMusic == tracks[2].DownloadMusic,
            "D01 availability badges can inspect library copies independently of source download support");
        await CheckDownloadDialogAsync(tracks[2]);
        Model.PlayNextItemCommand.Execute(tracks[2]);
        Check(State.Queue.Playing.Single() == tracks[2].PreviewMusic && State.Queue.EntryIdAt(0) != 0,
            "D01 next item preserves real queue occurrence");
        State.Queue.Replace(null);

        await ExpandAsync(expectAppendError: true);
        var group = GroupA;
        var first = group.Items[0];
        Check(group.Items.Count == 4 && group.Items[3].Item.Id == "tail" && Model.ShowAppendRetry,
            "D01 short pages fill the viewport until an append needs an explicit retry");
        await DrainAsync();
        Check(Model.ErrorMessage.Length > 0 && group.Items.Count == 4 && ReferenceEquals(first, group.Items[0]) &&
              Calls.Count("a|search:track|orchard|last") == 1,
            "D01 repeated cursor rejects the entire bad page without losing loaded rows");
        await ClickAsync(Visible(Page).OfType<Button>().Single(b => b.Command == Model.LoadMoreSearchCommand));
        Check(Model.ErrorMessage.Length == 0 && group.Items.Count == 5 && group.Items[4].Item.Id == "end" &&
              Calls.Count("a|search:track|orchard|last") == 2 && Calls.Count("a|search:track|orchard|more") == 1 &&
              !Model.LoadMoreSearchCommand.CanExecute(null),
            "D01 explicit retry appends only the failed page and then stops");
        int expanded = Calls.Total;
        Check(Model.TryGoBack(), "D01 return from single-source search");
        await ResultsAsync(2);
        await UntilAsync(() => FocusedParameter() == GroupA, "D01 restore aggregate focus");
        Check(Calls.Total == expanded && Model.SearchQuery == "orchard",
            "D01 aggregate return uses cached groups and restores keyboard focus");
        Model.PlayNextItemCommand.Execute(first);
        Check(State.Queue.Playing.Count == 0, "D01 recycled row cannot issue an action on the next page");

        await SuggestAsync();
        await DetailPathAsync();
        await BrowsePathAsync();
        await DuplicateAnchorAsync();
        await ExternalEntitiesAsync();
        await RecoverAndExitAsync();
    }

    private DiscoverSearchGroupViewModel GroupA => Model.SearchGroups.Single(g => g.Source.Id == SourceA.Id);

    private object? FocusedParameter() =>
        (FocusManager.GetFocusedElement(Root.XamlRoot) as Button)?.CommandParameter;

    private async Task ResultsAsync(int count)
    {
        await UntilAsync(() => !Model.IsLoading && Model.IsInSearchMode && Model.SearchGroups.Count == count,
            $"D01 {count} search groups");
        await DrainAsync();
        Check(Model.ErrorMessage.Length == 0, $"D01 {count} successful group(s)");
    }

    private async Task ExpandAsync(bool expectAppendError = false)
    {
        var more = BoundButton(Model.ViewAllFromSourceCommand, GroupA);
        Check(more.Focus(FocusState.Keyboard), "D01 focus aggregate more");
        await ClickAsync(more);
        if (expectAppendError)
            await UntilAsync(() => Model.ShowAppendRetry, "D01 automatic append stops at a repeated cursor");
        else await ResultsAsync(1);
        Check(Model.SelectedSource?.SourceId == SourceA.Id && Model.CanGoBack,
            "D01 more opens only the requested source with history");
    }

    private async Task SuggestAsync()
    {
        var box = (AutoSuggestBox)Page.FindName("DiscoverSearchBox");
        var input = Visible(box).OfType<TextBox>().Single();
        int choices = 0;
        int submits = 0;
        box.SuggestionChosen += (_, _) => choices++;
        box.QuerySubmitted += (_, _) => submits++;
        Check(input.Focus(FocusState.Keyboard), "D01 search edit receives keyboard focus");
        input.SelectAll();
        await SendPickerKeyAsync(input, 0x31);
        await SendPickerKeyAsync(input, 0x32);
        await UntilAsync(() => Model.SearchSuggestions.Count > 0, "D01 keyboard suggestions");
        Check(Model.SearchSuggestions[0].QueryText == "12 sky" &&
            Calls.Count("a|suggest:track|12|-") == 1 && Calls.Count("b|suggest:track|12|-") == 1 &&
            !Calls.Snapshot().Any(c => c.Contains("|suggest:track|1|-", StringComparison.Ordinal)),
            "D01 two keyboard edits issue one debounced suggestion request per source");
        await SendPickerKeyAsync(input, 0x28);
        await SendPickerKeyAsync(input, 0x0d);
        await ResultsAsync(2);
        Check(choices == 1 && submits == 1 && Model.SearchQuery == "12 sky" &&
            Calls.Count("a|search:track|12 sky|-") == 1 && Calls.Count("b|search:track|12 sky|-") == 1,
            "D01 choosing a suggestion submits the selected query once");
    }

    private async Task DetailPathAsync()
    {
        var tabs = (SelectorBar)Page.FindName("ScopeTabs");
        Model.SearchQuery = "draft";
        tabs.SelectedItem = tabs.Items.Single(t => t.Tag as string == "artist");
        await ResultsAsync(2);
        Check(Model.SearchQuery == "draft" && Calls.Count("a|search:artist|12 sky|-") == 1 &&
            Calls.Count("b|search:artist|12 sky|-") == 1 && GroupA.Items[0].Item.Id == "artist-1",
            "D01 category uses committed term without discarding the draft");
        await ExpandAsync();
        var artist = BoundButton(Model.PrimaryItemActionCommand, GroupA.Items[0]);
        Check(artist.Focus(FocusState.Keyboard), "D01 artist anchor");
        await ClickAsync(artist);
        await DrainAsync();
        await UntilAsync(() => Model.DetailTracks.Count == 2 && !Model.IsLoadingMore, "D01 auto-fill artist");
        Check(Model.IsInDetailMode && Model.DetailTracks.Count == 2 &&
            Calls.Count("a|collection:artist|artist-1|-") == 1, "D01 artist detail");
        var song = Model.DetailTracks[0];
        Check(!Model.LoadMoreDetailCommand.CanExecute(null), "D01 artist page appends and ends");
        var album = BoundButton(Model.OpenAlbumCommand, song);
        Check(album.Focus(FocusState.Keyboard), "D01 album anchor");
        await ClickAsync(album);
        Check(Model.DetailTracks.Count == 1 && Calls.Count("a|collection:album|album-1|-") == 1,
            "D01 artist row opens its actual album");
        int prior = Calls.Total;
        Check(MainModel.IsBackBtnEnable && Model.TryGoBack(), "D01 shell back from album");
        await UntilAsync(() => !Model.IsLoading && Model.DetailTracks.Count == 2 &&
            FocusedParameter() == Model.DetailTracks[0], "D01 album anchor restored");
        Check(Calls.Total == prior, "D01 album back restores both artist pages from cache");
        Check(Model.TryGoBack(), "D01 artist back");
        await ResultsAsync(1);
        await UntilAsync(() => FocusedParameter() == GroupA.Items[0], "D01 artist anchor restored");
        Check(Model.TryGoBack(), "D01 single-source artist results back");
        await ResultsAsync(2);
        Check(Model.SelectedSource?.Source is null && Model.SelectedScope?.Kind == "artist" &&
            Model.SearchQuery == "draft" && GroupA.Items[0].Item.Id == "artist-1",
            "D01 aggregate route, draft, category and source restored");
    }

    private async Task BrowsePathAsync()
    {
        Model.SearchQuery = "";
        await Model.SearchCommand.ExecuteAsync(null);
        await DrainAsync();
        Check(Model.IsInBrowseMode && Calls.Count("a|browse|empty|-") == 1,
            "D01 clearing results requests the empty root");
        var shelf = Model.BrowseSections.Single(s => s.Source.Id == SourceA.Id);
        await ClickAsync(BoundButton(Model.OpenSectionMoreCommand, shelf));
        await UntilAsync(() => Model.DetailTracks.Count == 2 && !Model.IsLoadingMore, "D01 auto-fill root");
        Check(Model.IsInDetailMode && Model.DetailTracks.Count == 2 &&
            Calls.Count("a|browse|empty|-") == 1 && Calls.Count("a|browse|empty|browse-more") == 1,
            "D01 flat more reuses the first page and continues with the empty node");
        Check(Model.TryGoBack(), "D01 browse back");
        await UntilAsync(() => !Model.IsLoading && Model.IsInBrowseMode, "D01 browse restored");
        Model.SelectedSource = Model.SourceOptions.Single(s => s.SourceId == SourceA.Id);
        await UntilAsync(() => !Model.IsLoading && Model.BrowseSections.Count == 1, "D01 selected source browse");
    }


    private async Task DuplicateAnchorAsync()
    {
        var tabs = (SelectorBar)Page.FindName("ScopeTabs");
        tabs.SelectedItem = tabs.Items.Single(t => t.Tag as string == "track");
        Model.SubmitExternalSearch("edition");
        await ResultsAsync(1);
        var scroll = (ScrollViewer)Page.FindName("DiscoverResults");
        Check(GroupA.Items.Count == 24 && scroll.ScrollableHeight > 0,
            "D01 duplicate test has enough rows to scroll");
        scroll.ChangeView(null, scroll.ScrollableHeight * .4, null, true);
        await DrainAsync();
        var prior = GroupA.Items[10];
        var album = BoundButton(Model.OpenAlbumCommand, prior);
        Check(album.Focus(FocusState.Keyboard), "D01 second occurrence album action is focused");
        await DrainAsync();
        double top = album.TransformToVisual(scroll).TransformPoint(default).Y;
        double offset = scroll.VerticalOffset;
        Check(offset > 0 && top > 0 && top < scroll.ActualHeight &&
              prior.Item.Id == GroupA.Items[7].Item.Id, "D01 second occurrence is on screen");
        var frame = Model.GetType().GetProperty("CurrentFrame", InstanceMembers)!.GetValue(Model)!;
        long id = (long)frame.GetType().GetProperty("Id", InstanceMembers)!.GetValue(frame)!;
        await ClickAsync(album);
        Check(Model.IsInDetailMode, "D01 second occurrence opens album");
        // Evict only the responses of the page we left. Force its real reread after a new leading row.
        var session = Model.GetType().GetField("_session", InstanceMembers)!.GetValue(Model)!;
        Invoke(session, "Evict", id);
        Check(Model.TryGoBack(), "D01 back after eviction");
        await ResultsAsync(1);
        await UntilAsync(() => GroupA.Items.Count == 25 && FocusedParameter() == GroupA.Items[11],
            "D01 second occurrence moves with leading insertion");
        await DrainAsync();
        var restored = BoundButton(Model.OpenAlbumCommand, GroupA.Items[11]);
        double newTop = restored.TransformToVisual(scroll).TransformPoint(default).Y;
        Log($"D01 offset {offset:F1} -> {scroll.VerticalOffset:F1}; relative position {top:F1} -> {newTop:F1}");
        Check(Calls.Count("a|search:track|edition|-") == 2 && ReferenceEquals(restored, FocusManager.GetFocusedElement(Root.XamlRoot)) &&
              Math.Abs(top - newTop) <= 2 && scroll.VerticalOffset > offset,
            "D01 same occurrence and relative offset restored after a leading insertion");
    }

    private static async Task CheckPlaybackLinksAsync(Music music)
    {
        var service = Host.GetService(typeof(OnlineDiscoveryService))!;
        Task<(SourceStamp Stamp, string Id)> Resolve(Music song, string kind, string name) =>
            (Task<(SourceStamp, string)>)Invoke(service, "GetPlaybackEntityAsync", song, kind, name, CancellationToken.None)!;

        var album = await Resolve(music, "album", "Night");
        Check(album.Id == "album-1" && album.Stamp == MusicIdentityResolver.CaptureStamp(SourceA) &&
            (await Resolve(music, "artist", "Guest")).Id == "artist-2" &&
            (await Resolve(music, "artist", "Ambiguous")).Id == "" &&
            (await Resolve(music, "artist", "Unknown")).Id == "",
            "D01 playback album and individual artist IDs come from the exact plugin track");
        var saved = new Music { Id = 823145, SourceId = SourceA.Id, Path = music.Path };
        string trackId = music.OnlineTrack!.ExternalId;
        var row = new RemoteTrack { MusicId = saved.Id, SourceId = SourceA.Id, Href = trackId, SeenRun = "ondemand",
            ResourcePath = $"online:{SourceA.Id}:{SourceA.ProviderId}:{trackId}" };
        await Store.InsertAsync(row);
        try
        {
            Check((await Resolve(saved, "album", "Night")) == album, "D01 saved and temporary playback links agree");
        }
        finally { await Store.DeleteAsync(row); }
    }

    private void SubmitEntity(WebDavSource source, string kind, string id, string name, SourceStamp? stamp = null) =>
        Invoke(Model, "SubmitExternalEntity", source.Id, stamp ?? MusicIdentityResolver.CaptureStamp(source), kind, id, name);

    private async Task ExternalEntitiesAsync()
    {
        Navigate(typeof(Page));
        Root.UpdateLayout();
        Model.SubmitExternalSearch("superseded");
        SubmitEntity(SourceB, "artist", "", "Studio B");
        Navigate(typeof(DiscoverPage));
        Page = (DiscoverPage)_host.Content;
        Root.UpdateLayout();
        await ResultsAsync(1);
        Check(Model.SearchGroups.Single().Source.Id == SourceB.Id && Model.SearchQuery == "Studio B" &&
            Model.SelectedScope?.Kind == "artist" && Calls.Count("b|search:artist|Studio B|-") == 1 &&
            !Calls.Snapshot().Any(call => call.Contains("|superseded|") || call.Contains("b|search:track|edition|")),
            "D01 inactive page takes only the last intent and searches the selected artist source");

        SubmitEntity(SourceB, "artist", "late", "Delayed");
        await UntilAsync(() => Calls.Count("b|collection:artist|late|-") == 1, "D01 pending artist detail");
        SubmitEntity(SourceA, "album", "player-album", "Night");
        SubmitEntity(SourceA, "album", "player-album", "Night");
        await UntilAsync(() => !Model.IsLoading && Model.DetailTitle == "player-album", "D01 playback album");
        await DrainAsync();
        Check(Model.SelectedSource?.SourceId == SourceA.Id && Model.IsInDetailMode && !Model.IsArtistDetail &&
            Model.DetailTitle == "player-album" && Calls.Count("a|collection:album|player-album|-") == 1 &&
            !Calls.Snapshot().Any(call => call.Contains("a|search:artist|Studio B|")),
            "D01 repeated album click shares one visit and the slow artist cannot replace it");

        Check(Model.TryGoBack(), "D01 album did not duplicate the history entry");
        await UntilAsync(() => !Model.IsLoading && Model.IsArtistDetail && Model.DetailTitle == "late",
            "D01 replay the interrupted artist");
        Check(Model.TryGoBack(), "D01 artist back to bound search");
        await ResultsAsync(1);
        Check(Model.SelectedSource?.SourceId == SourceB.Id && Model.SelectedScope?.Kind == "artist" &&
            Calls.Count("b|search:artist|Studio B|-") == 1, "D01 bound search is restored from the original source");
        int before = Calls.Total;
        SubmitEntity(SourceB, "album", "revoked", "Private", new SourceStamp(-1));
        Check(Calls.Total == before && !Model.IsLoading && Model.ErrorMessage.Length > 0,
            "D01 stale source identity cannot open a collection");
        Model.SelectedSource = Model.SourceOptions.Single(option => option.SourceId == SourceA.Id);
        await UntilAsync(() => !Model.IsLoading && Model.BrowseSections.Count == 1, "D01 switch to source home");
        Check(Model.SearchQuery.Length == 0 && !Calls.Snapshot().Any(call => call.Contains("a|search:artist|Studio B|")),
            "D01 switching source never resubmits a playback query");

        SubmitEntity(SourceB, "album", "", "Missing category");
        await UntilAsync(() => !Model.IsLoading && Model.IsInBrowseMode && Model.SelectedSource?.SourceId == SourceB.Id,
            "D01 category unavailable");
        Check(Model.BrowseSections.Single().Source.Id == SourceB.Id && Model.SearchQuery.Length == 0 &&
            !Calls.Snapshot().Any(call => call.Contains("|Missing category|")),
            "D01 missing album search stays on that source's home without submitting another category");
        Model.SelectedSource = Model.SourceOptions.Single(option => option.SourceId == SourceA.Id);
        await UntilAsync(() => !Model.IsLoading && Model.BrowseSections.Count == 1, "D01 return to source A");
    }

    private async Task RecoverAndExitAsync()
    {
        string kind = Model.SelectedScope!.Kind;
        Model.SubmitExternalSearch("broken");
        await UntilAsync(() => !Model.IsLoading && Model.ErrorMessage.Length > 0, "D01 provider failure");
        await Model.RefreshCommand.ExecuteAsync(null);
        await ResultsAsync(1);
        Check(Calls.Count($"a|search:{kind}|broken|-") == 2, "D01 one explicit retry after transient failure");
        Model.SubmitExternalSearch("late");
        await UntilAsync(() => Calls.Count($"a|search:{kind}|late|-") > 0, "D01 started slow query");
        Check(Model.IsLoading && Model.TryGoBack(), "D01 back during a real in-flight request");
        await Task.Delay(450);
        Check(!Model.IsLoading && !Model.IsInSearchMode && Model.BrowseSections.Count == 1,
            "D01 delayed response cannot overwrite a restored home");
        Model.SubmitExternalSearch("exit");
        await UntilAsync(() => Calls.Count($"a|search:{kind}|exit|-") > 0, "D01 slow query at exit");
        Check(Model.IsLoading, "D01 pending request during exit");
        Invoke(_host, "Shutdown");
        Model.Stop();
        int changes = 0;
        Model.SearchGroups.CollectionChanged += (_, _) => changes++;
        await Task.Delay(450);
        await DrainAsync();
        Check(_navigationFailure is null && changes == 0 && DetailSubscribers() == 0 &&
            Subscribers() == 0 && ModelSubscribers() == 0, "D01 exit invalidates pending request and releases observers");
    }
}
