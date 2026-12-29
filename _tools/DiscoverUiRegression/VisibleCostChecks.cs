using System.Diagnostics;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media.Imaging;
using WinUIMusicPlayer.View.Controls;
using WinUIMusicPlayer.ViewModel.Pages;

internal sealed partial class TestApp
{
    private async Task MeasureVisibleCostAsync()
    {
        Root.Height = 640;
        await PopulateLibraryAsync();
        await EnterMatrixSourceAsync();
        int ui = Environment.CurrentManagedThreadId;
        int onUi = 0;
        int sql = 0;
        Store.Tracer = statement =>
        {
            Interlocked.Increment(ref sql);
            if (statement.Contains("FROM PlayList", StringComparison.OrdinalIgnoreCase))
                Interlocked.Increment(ref _playlistReads);
            if (Environment.CurrentManagedThreadId == ui) Interlocked.Increment(ref onUi);
        };
        Store.Trace = true;
        try
        {
            using var csv = new StreamWriter(Path.Combine(Program.Evidence, "visible.csv"));
            csv.WriteLine("size,custom,trial,submitTicks,visibleTicks,elapsedMs,thread,rowsAtLayout," +
                "commandReturnTicks,completedTicks,gcPauseMs,gc0,gc1,gc2,firstLayoutTicks," +
                "firstDataLayoutTicks,layoutEvents,uiPollMaxGapMs");
            Log($"R01 {Stopwatch.Frequency} ticks/s, same 1060x640 content, alternating AB/BA, warmup=5, repeats=30");
            foreach (int count in new[] { 20, 200 })
            {
                await SubmitMatrixAsync("cache" + count);
                while (Model.LoadMoreSearchCommand.CanExecute(null))
                    await Model.LoadMoreSearchCommand.ExecuteAsync(null);
                await DrainAsync();
                Check(GroupA.Items.Count == count && Page.ActualWidth == 1060 && Page.ActualHeight == 640,
                    $"R01 {count} entries with identical initial viewport");
                await CompareRenderersAsync(count, csv);
            }
            await CheckLayoutLifetimeAsync();
            Check(sql > 0 && onUi == 0, $"R01 traced SQLite executions={sql}, UI thread={onUi}");
        }
        finally
        {
            Store.Trace = false;
            Store.Tracer = null;
        }
    }

    private async Task CompareRenderersAsync(int count, TextWriter csv)
    {
        double[] standard = new double[30], custom = new double[30];
        int searchCalls = CountPageReads();
        for (int trial = -5; trial < 30; trial++)
        {
            // Alternate order to avoid giving one renderer every first pass after a layout switch.
            foreach (bool layout in new[] { trial % 2 == 0, trial % 2 != 0 })
            {
                if (Model.IsLayoutActive != layout)
                {
                    Model.ToggleLayoutCommand.Execute(null);
                    await UntilAsync(() => Model.IsLayoutActive == layout, "R01 select renderer");
                    await Task.Delay(35);
                }
                var link = GroupA.Items[0];
                // Switching to a different renderer may outlive a frame. Wait for the
                // actual artist button to be clickable before navigating away.
                await UntilAsync(() => Visible(Page).OfType<Button>().Any(button =>
                    ReferenceEquals(button.CommandParameter, link) &&
                    button.Command == Model.PrimaryItemActionCommand &&
                    button.IsLoaded && button.IsEnabled && button.ActualWidth > 0 && button.ActualHeight > 0),
                    "R01 active first artist button");
                var linkButton = BoundButton(Model.PrimaryItemActionCommand, link);
                var searchRoot = layout && trial == 29
                    ? Visible(Page).OfType<DiscoverLayoutView>().Single() : null;
                var searchRows = searchRoot is null ? null :
                    ((StackPanel)searchRoot.FindName("LayoutBlocks")).Children.OfType<ItemsRepeater>().Single();
                if (!linkButton.Focus(FocusState.Keyboard))
                    throw new InvalidOperationException("R01 cannot focus first artist");
                await Model.PrimaryItemActionCommand.ExecuteAsync(link);
                await UntilAsync(() => Model.IsInDetailMode && !Model.IsLoading, "R01 artist ready");
                Root.UpdateLayout();
                await Task.Delay(35);
                if (searchRows != null)
                    Check(searchRows.ItemsSource is null && searchRows.Tag is null &&
                        ((Grid)Page.FindName("CustomLayout")).Visibility == Visibility.Collapsed,
                        "R01 hidden search list detached from old items and source");
                var gcBefore = GC.GetTotalPauseDuration();
                int gen0 = GC.CollectionCount(0), gen1 = GC.CollectionCount(1), gen2 = GC.CollectionCount(2);
                var sample = await SubmitCachedReturnAsync();
                await UntilAsync(() => !Model.IsLoading && GroupA.Items.Count == count, "R01 restore cached pages");
                long completed = Stopwatch.GetTimestamp();
                var pause = GC.GetTotalPauseDuration() - gcBefore;
                double ms = Stopwatch.GetElapsedTime(sample.Start, sample.End).TotalMilliseconds;
                if (trial >= 0) (layout ? custom : standard)[trial] = ms;
                int threadId = Environment.CurrentManagedThreadId;
                csv.Write(FormattableString.Invariant(
                    $"{count},{layout},{trial + 1},{sample.Start},{sample.End},{ms:F6},{threadId},{sample.Rows},"));
                csv.Write(FormattableString.Invariant(
                    $"{sample.CommandReturn},{completed},{pause.TotalMilliseconds:F3},"));
                csv.Write(FormattableString.Invariant(
                    $"{GC.CollectionCount(0) - gen0},{GC.CollectionCount(1) - gen1},{GC.CollectionCount(2) - gen2},"));
                csv.WriteLine(FormattableString.Invariant(
                    $"{sample.FirstLayout},{sample.DataLayout},{sample.Events},{sample.PollGapMs:F3}"));
                if (!ReferenceEquals(sample.Row, GroupA.Items[0]) || (bool)Invoke(Model, "IsCurrentItem", link)!)
                    throw new InvalidOperationException("R01 appended pages changed the first item or accepted the old ticket");
                if (searchRoot != null && searchRows != null)
                    Check(ReferenceEquals(searchRoot, Visible(Page).OfType<DiscoverLayoutView>().Single()) &&
                        searchRows.ItemsSource is not null && ReferenceEquals(searchRows.Tag, GroupA.Items) &&
                        searchRows.TryGetElement(0) is not null,
                        "R01 restored the same search viewport with fresh rows");
                if (count == 200 && trial == 29 && layout)
                {
                    await UntilAsync(() => ReferenceEquals(FocusedParameter(), sample.Row), "R01 restored first-row focus");
                    var cover = Visible(BoundButton(Model.PrimaryItemActionCommand, sample.Row)).OfType<MusicCoverControl>().Single();
                    await UntilAsync(() => ReferenceEquals(cover.Music, sample.Row.PreviewMusic) &&
                        ((Image)cover.FindName("CoverImage")).Source is WriteableBitmap, "R01 first-row artwork");
                    Check(GroupA.Items.Count == count, "R01 all pages loaded, first item, focus and artwork preserved");
                }
                if (Model.IsLayoutActive != layout || CountPageReads() != searchCalls)
                    throw new InvalidOperationException("R01 cache miss or unexpected renderer");
                await Task.Delay(35);
            }
        }
        double a = P95(standard), b = P95(custom);
        Log($"RESULT R01 rows={count} defaultP95={a:F3}ms customP95={b:F3}ms delta={b - a:F3}ms");
        Check(b - a <= 30, $"R01 {count} cached first visible row overhead <= 30 ms, no search re-execution");

        int CountPageReads() => Calls.Snapshot().Count(c => c.StartsWith("search|cache", StringComparison.Ordinal));
    }

    private readonly record struct FirstLayoutSample(long Start, long End, long CommandReturn,
        int Rows, DiscoverItemViewModel Row, long FirstLayout, long DataLayout, int Events, double PollGapMs);

    private async Task<FirstLayoutSample> SubmitCachedReturnAsync()
    {
        // The session caches by frame. A second identical Search submission is deliberately a
        // no-op. The detail Back command really replays a cached response into an empty page.
        var back = (Button)Page.FindName("DetailBack");
        if (!back.IsEnabled || back.Command != Model.CloseDetailCommand)
            throw new InvalidOperationException("R01 missing enabled detail back button");
        long visible = 0, firstLayout = 0, firstDataLayout = 0;
        int layoutEvents = 0;
        int count = 0;
        DiscoverItemViewModel? current = null;
        bool usable = false;
        void AfterLayout(object? sender, object args)
        {
            if (visible != 0) return;
            long now = Stopwatch.GetTimestamp();
            if (layoutEvents++ == 0) firstLayout = now;
            if (Model.IsInDetailMode || Model.SearchGroups.Count != 1 ||
                GroupA.Items.Count == 0 || GroupA.Items[0].Item.Id != "cached-artist") return;
            if (firstDataLayout == 0) firstDataLayout = now;
            var first = GroupA.Items[0];
            foreach (var candidate in Visible(Page).OfType<Button>())
            {
                if (!ReferenceEquals(candidate.CommandParameter, first) || !candidate.IsLoaded ||
                    candidate.Command != Model.PrimaryItemActionCommand ||
                    candidate.ActualHeight <= 0 || candidate.ActualWidth <= 0) continue;
                var pt = candidate.TransformToVisual(Page).TransformPoint(default);
                if (pt.X >= 0 && pt.X < Page.ActualWidth && pt.Y >= 0 && pt.Y + candidate.ActualHeight <= Page.ActualHeight)
                {
                    visible = now;
                    count = GroupA.Items.Count;
                    current = first;
                    usable = candidate.IsEnabled && candidate.Command.CanExecute(first) &&
                        (bool)Invoke(Model, "IsCurrentItem", first)!;
                    return;
                }
            }
        }

        Page.LayoutUpdated += AfterLayout;
        try
        {
            long start = Stopwatch.GetTimestamp();
            back.Command.Execute(back.CommandParameter);
            long commandReturn = Stopwatch.GetTimestamp();
            // Record gaps in the existing UI wait without issuing additional dispatcher
            // work. Report stalls separately from the actual layout timestamp.
            long lastPoll = commandReturn, longest = 0;
            await UntilAsync(() =>
            {
                long now = Stopwatch.GetTimestamp();
                longest = Math.Max(now - lastPoll, longest);
                lastPoll = now;
                return visible != 0;
            }, "R01 first visible current response at layout completion");
            if (!usable) throw new InvalidOperationException("R01 visible artist was disabled on first layout");
            return new(start, visible, commandReturn, count, current!, firstLayout, firstDataLayout,
                layoutEvents, Stopwatch.GetElapsedTime(0, longest).TotalMilliseconds);
        }
        finally { Page.LayoutUpdated -= AfterLayout; }
    }
}
