using Microsoft.UI.Composition;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.Services;
using WinUIMusicPlayer.View.Controls;
using WinUIMusicPlayer.ViewModel.Pages;

internal sealed partial class TestApp
{
    private async Task CheckFlatBrowseAsync()
    {
        Check(Model.IsLayoutActive && Model.BrowseSections.Count == 1, "D06 flat v3 root uses the custom home");
        var section = Model.BrowseSections.Single();
        int initial = Calls.Total;
        await ClickAsync(BoundButton(Model.OpenSectionMoreCommand, section));
        await DrainAsync();
        await UntilAsync(() => !Model.IsLoadingMore && Model.DetailTracks.Count == 2, "D06 auto-fill flat root");
        Check(Model.IsInDetailMode && Model.IsLayoutActive && Calls.Total == initial + 1,
            "D06 flat root reuses its first response and only loads one continuation");
        Check(Calls.Count("browse|empty|flat-second|20") == 1 &&
            !Calls.Snapshot().Any(k => k.StartsWith("browse|root|")) &&
            Model.DetailTracks.Count == 2 && Model.DetailTracks[1].Item.Id == "track1" &&
            !Model.LoadMoreDetailCommand.CanExecute(null), "D06 next page preserves empty node, cursor and original page size");
        await CloseMatrixDetailAsync();
    }

    private async Task CheckCollectionsAsync()
    {
        if (!Model.IsInBrowseMode)
        {
            Model.SearchQuery = "";
            await Model.SearchCommand.ExecuteAsync(null);
            await DrainAsync();
        }
        int writes = await Store.ExecuteScalarAsync<int>("SELECT total_changes()");
        var source = Model.SelectedSource;
        bool useLayout = Scenario != "matrix-off";
        foreach (string kind in new[] { "album", "artist", "playlist" })
        {
            var entity = Model.BrowseSections[0].Items.First(i => i.Item.Kind == kind);
            var link = BoundButton(Model.PrimaryItemActionCommand, entity);
            Check(link.Focus(FocusState.Keyboard), "D05 focus " + kind + " from home");
            double oldHeight = Page.Height;
            double vertical = 0, extent = 0, cardTop = 0;
            if (kind == "playlist")
            {
                Page.Height = 480;
                Root.UpdateLayout();
                var home = HomeScroll(useLayout);
                home.ChangeView(null, 32, null, true);
                await UntilAsync(() => home.VerticalOffset > 20, "D05 scrolled home before playlist");
                await DrainAsync();
                vertical = home.VerticalOffset;
                extent = home.ExtentHeight;
                cardTop = link.TransformToVisual(home).TransformPoint(default).Y;
            }
            var entering = ClickAsync(link);
            if (kind == "album") await CheckEntryMotionAsync("DiscoverDetailHost");
            await entering;
            await DrainAsync();
            Check(Model.IsInDetailMode && Model.DetailTracks.Count == 3 && Model.IsLayoutActive == useLayout &&
                !Model.ShowLayoutWarning && Calls.Snapshot().Count(k => k.StartsWith("collection|" + entity.Item.Id + "|")) == 1,
                $"D05 {kind} uses its own route exactly once, custom={useLayout}");
            if (kind is "artist" or "album")
            {
                var bar = Visible(Page).OfType<DiscoverDetailBar>().Single();
                var buttons = Visible(bar).OfType<Button>().ToArray();
                var info = bar.Info!;
                Check(info.Facts == (kind == "artist" ? "22 张专辑 · 6 部 MV" : "2025-09-12 · EP · 林间唱片 · 3 首") &&
                    info.Links.Count == (kind == "artist" ? 3 : 1) &&
                    info.Links.All(link => buttons.Count(button => button.Command == link.Command) == 1),
                    "D14 detail metadata and related destinations rendered on " + kind);
                await CheckDetailLayoutAsync(kind, bar);
                if (kind == "artist")
                {
                    Check(buttons.Any(b => b.Flyout is Flyout), "D14 biography is available without a network request");
                    foreach (string related in new[] { "album", "video" })
                    {
                        var active = Visible(Page).OfType<DiscoverDetailBar>().Single();
                        var command = active.Info!.Links[related == "album" ? 0 : 1].Command;
                        await ClickAsync(Visible(active).OfType<Button>().Single(b => b.Command == command));
                        await DrainAsync();
                        Check(Model.DetailTracks.Count == 1 && Model.DetailTracks[0].Item.Kind == related &&
                            !Model.HasDetailActions && Model.DetailInfo == null, "D14 related " + related + " is not a song");
                        Check(Model.TryGoBack(), "D14 back to artist");
                        await UntilAsync(() => !Model.IsLoading && Model.DetailTracks.Count == 3, "D14 artist restored");
                        await DrainAsync();
                    }
                }
            }
            if (useLayout)
            {
                var cover = Visible(Page).OfType<MusicCoverControl>().Single(c => c.Name == "EntityCover");
                var layer = (Grid)cover.FindName("CoverPresentation");
                var clip = ElementCompositionPreview.GetElementVisual(layer).Clip as CompositionGeometricClip;
                double radius = kind == "artist" ? cover.ActualWidth / 2 : 8;
                Check(clip?.Geometry is CompositionRoundedRectangleGeometry geometry &&
                    geometry.CornerRadius.X == radius && geometry.CornerRadius.Y == radius,
                    $"D05 {kind} artwork clip has radius {radius}");
            }
            if (kind == "album")
            {
                CheckDiscoverHeader();
                await CheckDiscoverRowsAsync();
                await CheckPlayAllAsync();
            }
            if (kind == "playlist")
            {
                await CheckHomeFramesAsync(useLayout, vertical, extent, current =>
                {
                    var item = Model.BrowseSections[0].Items.First(i => i.Item.Id == entity.Item.Id);
                    var button = BoundButton(Model.PrimaryItemActionCommand, item);
                    var top = button.TransformToVisual(current).TransformPoint(default).Y;
                    return Math.Abs(top - cardTop) <= 1 ? null : $"playlist y={top}/{cardTop}";
                });
                Page.Height = oldHeight;
                Root.UpdateLayout();
            }
            else await CloseMatrixDetailAsync();
            await UntilAsync(() => FocusedParameter() is DiscoverItemViewModel row && row.Item.Id == entity.Item.Id,
                "D05 return focus to " + kind);
            Check(ReferenceEquals(Model.SelectedSource, source) && Model.IsLayoutActive == useLayout,
                "D05 home and focus restored from " + kind);
        }
        double width = Page.Width, height = Page.Height;
        try
        {
            // Force a multi-row grid above the shelf in v3 and a scrollable native home.
            Page.Width = 610;
            Page.Height = 480;
            Root.UpdateLayout();
            await DrainAsync();
            await CheckScrolledHomeReturnAsync(useLayout);
        }
        finally
        {
            Page.Width = width;
            Page.Height = height;
            Root.UpdateLayout();
        }
        Check(writes == await Store.ExecuteScalarAsync<int>("SELECT total_changes()") &&
              MainModel.AllPlayList.Count == 100 && MainModel.SongsSource.Count == 10_000,
            "D06 opening a provider playlist or other entity never creates a personal playlist or imports songs");
    }

    private async Task CheckScrolledHomeReturnAsync(bool useLayout)
    {
        var home = HomeScroll(useLayout);
        ScrollViewer FeaturedScroll()
        {
            var repeater = (ItemsRepeater)Page.FindName("BrowseGroups");
            int index = -1;
            for (int i = 0; i < Model.BrowseSections.Count; i++)
                if (Model.BrowseSections[i].Id == "featured-albums") { index = i; break; }
            var first = (DiscoverShelf)repeater.TryGetElement(index)!;
            return (ScrollViewer)first.FindName("ShelfScroll");
        }
        // The custom layout renders the first section as a grid. Native mode has two shelves.
        double firstOffset = 0;
        if (!useLayout)
        {
            var first = FeaturedScroll();
            await UntilAsync(() => first.ScrollableWidth > 1, "D05 first shelf measured");
            firstOffset = Math.Min(96, first.ScrollableWidth);
            first.ChangeView(firstOffset, null, null, true);
            await UntilAsync(() => Math.Abs(first.HorizontalOffset - firstOffset) < 1, "D05 first shelf scrolled");
        }
        home.ChangeView(null, home.ScrollableHeight, null, true);
        await UntilAsync(() => home.VerticalOffset > 50, "D05 scrolled down to the second shelf");
        await DrainAsync();
        var section = Model.BrowseSections.Single(s => s.Id == "popular-tracks");
        var more = BoundButton(Model.OpenSectionMoreCommand, section);
        Check(Visible(more).OfType<FontIcon>().Any(icon => icon.Glyph == "\uE76C") &&
            !string.IsNullOrWhiteSpace(Microsoft.UI.Xaml.Automation.AutomationProperties.GetName(more)),
            "D05 section link has chevron and accessible label");
        var shelf = TrackShelf();
        var scroll = (ScrollViewer)shelf.FindName("ShelfScroll");
        const double requested = 320;
        scroll.ChangeView(requested, null, null, true);
        await UntilAsync(() => Math.Abs(scroll.HorizontalOffset - requested) < 1, "D05 scrolled shelf before more");
        Check(more.Focus(FocusState.Keyboard), "D05 focus the section link");
        await DrainAsync();
        double offset = scroll.HorizontalOffset;
        Check(offset > 1, "D05 shelf retains its position on focus");
        double vertical = home.VerticalOffset, extent = home.ExtentHeight;
        double top = shelf.TransformToVisual(home).TransformPoint(default).Y;
        double shelfWidth = shelf.ActualWidth;
        Check(vertical > 50 && top >= -1 && top < home.ViewportHeight, "D05 scrolled shelf header in view");
        await ClickAsync(more);
        await DrainAsync();
        Check(Model.IsInDetailMode && Model.IsLayoutActive == useLayout && Model.DetailTracks.Count == 2 &&
            Calls.Count("browse|field|-|40") == 1, "D05 node forwards the host-issued section ID and node page size");
        if (useLayout)
            Check(shelf.Rows!.ItemsSource == null && shelf.Rows.Tag == null,
                "D05 hidden home released shelf items and original group");
        await CheckHomeFramesAsync(useLayout, vertical, extent, current =>
        {
            var group = Model.BrowseSections.Single(s => s.Id == section.Id).Items;
            var target = Visible(current).OfType<DiscoverShelf>().FirstOrDefault(s =>
                ReferenceEquals(s.Rows?.Tag ?? s.Rows?.ItemsSource, group));
            if (target == null || target.Rows!.TryGetElement(4) == null) return "missing current shelf or card";
            double y = target.TransformToVisual(current).TransformPoint(default).Y;
            double x = ((ScrollViewer)target.FindName("ShelfScroll")).HorizontalOffset;
            return Math.Abs(target.ActualWidth - shelfWidth) <= 1 && Math.Abs(y - top) <= 1 && Math.Abs(x - offset) <= 1
                ? null : $"shelf y={y}/{top}, width={target.ActualWidth}/{shelfWidth}, horizontal={x}/{offset}";
        });
        var restored = (ScrollViewer)TrackShelf().FindName("ShelfScroll");
        await UntilAsync(() => Math.Abs(restored.HorizontalOffset - offset) < 1 &&
            FocusedParameter() == Model.BrowseSections.Single(s => s.Id == "popular-tracks"),
            "D05 section link focus and nonzero horizontal offset restored");
        if (!useLayout)
        {
            HomeScroll(false).ChangeView(null, 0, null, true);
            await DrainAsync();
            await UntilAsync(() => Math.Abs(FeaturedScroll().HorizontalOffset - firstOffset) < 1,
                "D05 returning home also restores the other shelf");
        }
    }

    private ScrollViewer HomeScroll(bool custom) => custom
        ? (ScrollViewer)CurrentCustomView.FindName("LayoutScroll")
        : (ScrollViewer)Page.FindName("DiscoverResults");

    private async Task CheckHomeFramesAsync(bool custom, double vertical, double extent, Func<ScrollViewer, string?> checkAnchor)
    {
        var workspace = (Grid)Page.FindName("DiscoverWorkspace");
        var results = (Grid)Page.FindName("DiscoverResultsHost");
        var native = (ScrollViewer)Page.FindName("DiscoverResults");
        int frames = 0;
        string? failure = null;
        void Sample(object? sender, object args)
        {
            if (failure != null || !Model.IsInBrowseMode || workspace.Visibility != Visibility.Visible ||
                workspace.Opacity == 0 || results.Opacity == 0) return;
            ++frames;
            try
            {
                if (Model.IsLoading || Model.IsLayoutActive != custom ||
                    (native.Visibility == Visibility.Visible) == custom)
                {
                    failure = "exposed loading or wrong renderer";
                    return;
                }
                var current = HomeScroll(custom);
                failure = Math.Abs(current.VerticalOffset - vertical) > 1 || Math.Abs(current.ExtentHeight - extent) > 1
                    ? $"scroll={current.VerticalOffset}/{vertical}, extent={current.ExtentHeight}/{extent}"
                    : checkAnchor(current);
            }
            // Report transient missing/recycled elements through the test, never out of a WinRT callback.
            catch (Exception error) { failure = error.Message; }
        }
        CompositionTarget.Rendering += Sample;
        try
        {
            await CloseMatrixDetailAsync();
            await UntilAsync(() => frames >= 8 || failure != null, "D05 first eight visible home frames");
        }
        finally { CompositionTarget.Rendering -= Sample; }
        Check(failure == null && results.IsHitTestVisible && results.Opacity == 1,
            $"D05 stable home from first visible frame, custom={custom}, frames={frames}, vertical={vertical} {failure}");
    }

    private async Task CheckDetailLayoutAsync(string kind, DiscoverDetailBar bar)
    {
        bool ready = MainModel.IsPlaybackEngineReady;
        MainModel.IsPlaybackEngineReady = true;
        try
        {
            foreach (int width in new[] { 397, 1060 })
            {
                await ShotAsync($"detail-{kind}-{width}", width, width == 1060, 720);
                var buttons = Visible(bar).OfType<Button>().Where(b => b.ActualWidth > 0).ToArray();
                Check(buttons.Count(b => b.Command == Model.PlayAllDetailCommand) == 1 &&
                      buttons.Count(b => b.Command == Model.QueueAllDetailNextCommand) == 1 &&
                      buttons.All(b =>
                      {
                          var origin = b.TransformToVisual(Page).TransformPoint(default);
                          return origin.X >= 0 && origin.X + b.ActualWidth <= Page.ActualWidth + 1;
                      }), $"D15 {kind} playback and related actions fit at {width} DIP");
                if (kind == "album")
                    Check(Visible(bar).OfType<TextBlock>().Count(t => t.Text == Model.DetailSubtitle) == 1,
                        "D15 single album artist link without duplicate subtitle");
            }
        }
        finally { MainModel.IsPlaybackEngineReady = ready; }
    }

    private async Task CheckEntryMotionAsync(string name)
    {
        var target = (UIElement)Page.FindName(name);
        var visual = ElementCompositionPreview.GetElementVisual(target);
        bool Animating() => visual.TryGetAnimationController("Translation") != null &&
            visual.TryGetAnimationController("Opacity") != null;
        if (new Windows.UI.ViewManagement.UISettings().AnimationsEnabled)
            await UntilAsync(Animating, "D05 slide and fade on " + name);
        else
            Check(!Animating(), "D05 motion disabled on " + name);
    }

    private async Task CloseMatrixDetailAsync()
    {
        Check(Page.FindName("DetailBack") == null && MainModel.IsBackBtnEnable && Model.TryGoBack(),
            "D05 shell back is enabled with no duplicate detail arrow");
        await CheckEntryMotionAsync("DiscoverWorkspace");
        await UntilAsync(() => !Model.IsLoading && !Model.IsInDetailMode, "D05 detail back");
        await DrainAsync();
    }

    private async Task CheckPlayAllAsync()
    {
        // The host must actually build the production queue. Its playback coordinator is stopped
        // before the device boundary; the --player regression separately verifies decode and IPC.
        int previousCalls = Calls.Total;
        var expected = Model.DetailTracks.Select(t => t.PreviewMusic).ToArray();
        MainModel.IsPlaybackEngineReady = true;
        try
        {
            await ShotAsync("matrix-album", 860, false);
            var play = Visible(Page).OfType<Button>().Single(b => b.Command == Model.PlayAllDetailCommand);
            await ClickAsync(play);
            Check(State.Queue.Playing.SequenceEqual(expected), "D04 play-all preserves order and repeated occurrences");
            var next = Visible(Page).OfType<Button>().Single(b => b.Command == Model.QueueAllDetailNextCommand);
            Check(next.IsEnabled, "D04 queue-all button enabled");
            State.Queue.Replace(null);
            next.Command.Execute(next.CommandParameter);
            Check(State.Queue.Playing.SequenceEqual(expected) && previousCalls == Calls.Total,
                "D04 queue-all uses only the loaded collection, no new page");
        }
        finally
        {
            MainModel.IsPlaybackEngineReady = false;
            State.Queue.Replace(null);
        }
    }

    private async Task CheckExpiredRowsAsync(DiscoverItemViewModel old)
    {
        int existing = await Store.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM PlayListMusic");
        int id = MainModel.AllPlayList[0].Id;
        await SubmitMatrixAsync("unsubmitted", MatrixAggregate ? 2 : 1);
        await RejectMatrixRowAsync(old, "expired item after navigation");
        var row = GroupA.Items[0];
        var opening = ClickAsync(BoundButton(row.AddToPlaylistCommand, row));
        await AwaitPickerAsync(opening);
        await SelectMatrixSourceAsync(SourceB.Id);
        await opening.WaitAsync(TimeSpan.FromSeconds(5));
        Check(!Model.IsLayoutActive || MatrixAggregate, "M10 switching source closes the host picker");
        await RejectMatrixRowAsync(row, "old instance after source switch");
        await SelectMatrixSourceAsync(MatrixAggregate ? -1 : SourceA.Id);
        await ResultsAsync(MatrixAggregate ? 2 : 1);
        Check(Model.IsLayoutActive == MatrixCustom, "D06 original renderer recovered after source switch");
        foreach (var (change, sql) in new[]
        {
            ("disabled", "UPDATE WebDavSource SET Enabled=0 WHERE Id=?"),
            ("changed-account", "UPDATE WebDavSource SET UserName='next', ConfigurationRevision=ConfigurationRevision+1 WHERE Id=?"),
            ("expired-permission", "UPDATE WebDavSource SET ApprovedPermissionsHash='expired' WHERE Id=?"),
            ("deleted", "DELETE FROM WebDavSource WHERE Id=?")
        })
        {
            string track = "unsubmitted-" + change;
            await SubmitMatrixAsync(track, MatrixAggregate ? 2 : 1);
            var current = GroupA.Items[0];
            Check(current.Item.Id == track && (bool)Invoke(Model, "IsCurrentItem", current)!, "M10 valid prior ticket " + change);
            var pending = ClickAsync(BoundButton(current.AddToPlaylistCommand, current));
            try { await AwaitPickerAsync(pending); }
            catch { Log($"M10 {change} feedback={Actions.IsOpen}: {Actions.Message}"); throw; }
            int calls = Calls.Total;
            // The normal writer controls transaction depth. Restore from an isolated test-table copy
            // outside its transaction, including the original primary key when simulating deletion.
            await Store.ExecuteAsync("CREATE TEMP TABLE BeforeInvalidation AS SELECT * FROM WebDavSource WHERE Id=?", SourceA.Id);
            try
            {
                // Apply one stale-source condition, retaining the other 10k fixture rows.
                await Store.ExecuteAsync(sql, SourceA.Id);
                await ConfirmExistingPlaylistAsync(id);
                await pending.WaitAsync(TimeSpan.FromSeconds(8));
                Check(await Store.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM RemoteTrack WHERE Href=?", track) == 0 &&
                    await Store.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM PlayListMusic") == existing && Calls.Total == calls,
                    "M10 " + change + " blocks the pending write, no JS or personal side effects");
            }
            finally
            {
                await Store.ExecuteAsync("INSERT OR REPLACE INTO WebDavSource SELECT * FROM BeforeInvalidation");
                await Store.ExecuteAsync("DROP TABLE temp.BeforeInvalidation");
                Actions.IsOpen = false;
            }
            var persisted = await Store.FindAsync<WebDavSource>(SourceA.Id);
            Check(persisted != null && persisted.Enabled && persisted.ConfigurationRevision == SourceA.ConfigurationRevision &&
                  persisted.ApprovedPermissionsHash == SourceA.ApprovedPermissionsHash,
                "M10 restore source snapshot after " + change);
        }
    }
}
