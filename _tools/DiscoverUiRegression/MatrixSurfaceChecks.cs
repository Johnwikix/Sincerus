using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.Windows.ApplicationModel.Resources;
using Windows.Foundation;
using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.Services;
using WinUIMusicPlayer.View.Controls;

internal sealed partial class TestApp
{
    private NavigationView? _matrixPane;
    private DiscoverLayoutView CurrentCustomView => Visible(Page).OfType<DiscoverLayoutView>().Single();

    private async Task CheckLayoutSurfaceAsync()
    {
        Check(Model.IsLayoutActive && CurrentCustomView.State == "ready" && Model.BrowseSections.Count == 2,
            "D05 native custom home received Jint sections");
        await CheckPaneAsync();
        await CheckQualitySelectionAsync();
        await CheckScopeLanguagesAsync();
        await ShotAsync("matrix-home", 1060, false, 780);
        await CheckSearchInputAsync();
        await CheckMatrixResultsAsync();
        await CheckInFlightSwitchAsync();
    }

    private async Task CheckQualitySelectionAsync(bool stacked = false)
    {
        var source = (ComboBox)Page.FindName("DiscoverSourceBox");
        var quality = (ComboBox)Page.FindName("DiscoverQualityBox");
        var original = quality.SelectedIndex;
        // Opening a popup can restore the NavigationView's compact inset. Measure the
        // on-screen position against the fixed window root, as the page origin may move.
        double left = source.TransformToVisual(Root).TransformPoint(default).X;
        double sourceWidth = source.ActualWidth;
        double width = quality.ActualWidth;
        void Verify(string step)
        {
            Root.UpdateLayout();
            double x = source.TransformToVisual(Root).TransformPoint(default).X;
            Check(Math.Abs(x - left) <= 1 && Math.Abs(source.ActualWidth - sourceWidth) <= 1 &&
                Math.Abs(quality.ActualWidth - width) <= 1,
                $"D05 {step} quality width={quality.ActualWidth}/{width}, source x={x}/{left}");
        }
        try
        {
            source.IsDropDownOpen = true;
            await Task.Delay(100);
            Verify("source open");
            source.IsDropDownOpen = false;
            await Task.Delay(100);
            for (int i = 0; i < Model.QualityOptions.Count; ++i)
            {
                quality.IsDropDownOpen = true;
                await Task.Delay(100);
                Check(quality.IsDropDownOpen, "D05 quality popup is open");
                Verify($"open {i}");
                quality.SelectedIndex = i;
                quality.IsDropDownOpen = false;
                await Task.Delay(100);
                Verify($"selected {i}");
                Check(ReferenceEquals(Model.SelectedQuality, Model.QualityOptions[i]),
                    $"D05 selected quality {i} reaches the view model");
                var label = Visible(quality).OfType<TextBlock>().First(t =>
                    t.Text == Model.QualityOptions[i].DisplayName && t.ActualWidth > 0);
                Check(!label.IsTextTrimmed, $"D05 full quality label {label.Text}");
                if (!stacked && i == 0) CheckQualityLanguages(label);
            }
            CheckDiscoverHeader(stacked);
        }
        finally
        {
            source.IsDropDownOpen = false;
            quality.IsDropDownOpen = false;
            quality.SelectedIndex = original;
        }
    }

    private void CheckQualityLanguages(TextBlock label)
    {
        var manager = new ResourceManager(Path.Combine(AppContext.BaseDirectory, "resources.pri"));
        var resources = manager.MainResourceMap.GetSubtree("Resources");
        string original = label.Text;
        try
        {
            foreach (var language in new[] { "de", "en", "es", "ja", "ru", "tr", "zh-CN" })
            {
                var context = manager.CreateResourceContext();
                context.QualifierValues["Language"] = language;
                label.Text = resources.GetValue("DiscoverQualityAuto", context).ValueAsString;
                Root.UpdateLayout();
                Check(!string.IsNullOrWhiteSpace(label.Text) && label.Text != "DiscoverQualityAuto" && !label.IsTextTrimmed,
                    $"D05 full automatic quality label {language}: {label.Text}");
            }
        }
        finally { label.Text = original; }
    }

    private async Task CheckPaneAsync()
    {
        var shell = _matrixPane!;
        shell.IsPaneOpen = true;
        await Task.Delay(520);
        double opened = Page.ActualWidth;
        CheckDiscoverHeader();
        shell.IsPaneOpen = false;
        await Task.Delay(520);
        double closed = Page.ActualWidth;
        CheckDiscoverHeader();
        Check(opened > 0 && closed > opened &&
            Visible(Page).OfType<AutoSuggestBox>().Count() == 1,
            $"D05 native NavigationView open={opened:F1}, closed={closed:F1}, one search field");
        shell.IsPaneVisible = false;
        await Task.Delay(400);
        Log($"D05 no pane: page={Page.ActualWidth:F1}, root={Root.ActualWidth:F1}");
    }

    private void CheckDiscoverHeader(bool stacked = false)
    {
        var source = (ComboBox)Page.FindName("DiscoverSourceBox");
        var quality = (ComboBox)Page.FindName("DiscoverQualityBox");
        var refresh = (Button)Page.FindName("DiscoverRefreshButton");
        var layout = (Button)Page.FindName("LayoutToggle");
        var title = (TextBlock)Page.FindName("DiscoverTitle");
        Rect Bounds(FrameworkElement element) => element.TransformToVisual(Page)
            .TransformBounds(new Rect(0, 0, element.ActualWidth, element.ActualHeight));
        var picker = Bounds(source);
        var qualityBox = Bounds(quality);
        var first = Bounds(refresh);
        var last = Bounds(layout);
        var label = Bounds(title);
        double center = first.Y + first.Height / 2;
        Check(Page.FindName("DetailSourceBox") == null &&
            picker.Width is >= 95 and <= 169 && qualityBox.Width is >= 127 and <= 185 &&
            (Page.ActualWidth < 700 || Math.Abs(picker.Width - 168) <= 1 && Math.Abs(qualityBox.Width - 184) <= 1) &&
            picker.Left >= 23 &&
            first.Width >= 31 && last.Width >= 31 &&
            Math.Abs(center - picker.Y - picker.Height / 2) <= 1 &&
            Math.Abs(center - qualityBox.Y - qualityBox.Height / 2) <= 1 &&
            Math.Abs(center - last.Y - last.Height / 2) <= 1 &&
            Math.Abs(qualityBox.Left - picker.Right - 8) <= 1 &&
            Math.Abs(first.Left - qualityBox.Right - 8) <= 1 &&
            Math.Abs(last.Left - first.Right - 8) <= 1 &&
            Math.Abs(label.Left - 24) <= 1 && Math.Abs(Page.ActualWidth - last.Right - 24) <= 1 &&
            (stacked ? picker.Top >= label.Bottom + 7 && qualityBox.Top >= label.Bottom + 7
                     : label.Right + 7 <= picker.Left && Math.Abs(center - label.Y - label.Height / 2) <= 1),
            $"D05 header width={Page.ActualWidth}, stacked={stacked}, title={label}, source={picker}, quality={qualityBox}, refresh={first}, layout={last}");
    }

    private async Task CheckScopeLanguagesAsync()
    {
        var box = (AutoSuggestBox)Page.FindName("DiscoverSearchBox");
        var scroller = (ScrollViewer)Page.FindName("ScopeScroller");
        var tabs = (SelectorBar)Page.FindName("ScopeTabs");
        Check(tabs.Items.Count == 5 && Visible(Page).OfType<AutoSuggestBox>().Single() == box,
            "D05 one native search control, five categories");
        Check(scroller.Visibility == Visibility.Collapsed, "D05 empty draft hides the category row");
        Model.SearchQuery = "  ";
        Root.UpdateLayout();
        Check(scroller.Visibility == Visibility.Collapsed, "D05 blank draft keeps categories hidden");
        Model.SearchQuery = "rain";
        Root.UpdateLayout();
        Check(scroller.Visibility == Visibility.Collapsed, "D05 typing keeps categories hidden until submission");
        await Model.SearchCommand.ExecuteAsync(null);
        await DrainAsync();
        Check(scroller.Visibility == Visibility.Visible, "D05 submitted search exposes categories");
        var originals = tabs.Items.Select(i => (i.Text, i.FontSize)).ToArray();
        var originalOptions = Model.ScopeOptions.ToArray();
        string[] keys = ["DiscoverScopeTracks", "DiscoverScopeArtists", "DiscoverScopeAlbums",
            "DiscoverScopePlaylists", "DiscoverScopeRadio"];
        var manager = new ResourceManager(Path.Combine(AppContext.BaseDirectory, "resources.pri"));
        var resources = manager.MainResourceMap.GetSubtree("Resources");
        try
        {
            // Resolve the actual published PRI labels in a private context. Never change the system's
            // locale, accessibility preferences or installed IME. Enlarge only this native control.
            var title = (TextBlock)Page.FindName("DiscoverTitle");
            var text = title.Text;
            var size = title.FontSize;
            try
            {
                Page.Width = 450;
                title.Text = "发现";
                Root.UpdateLayout();
                CheckDiscoverHeader();
                Page.Width = 397;
                Root.UpdateLayout();
                CheckDiscoverHeader(stacked: true);
                title.Text = "Musik entdecken";
                title.FontSize = 42;
                Root.UpdateLayout();
                await CheckQualitySelectionAsync(stacked: true);
            }
            finally
            {
                title.Text = text;
                title.FontSize = size;
            }
            foreach (string lang in new[] { "de", "en", "es", "ja", "ru", "tr", "zh-CN" })
            {
                var context = manager.CreateResourceContext();
                context.QualifierValues["Language"] = lang;
                for (int i = 0; i < tabs.Items.Count; i++)
                {
                    var label = resources.GetValue(keys[i], context).ValueAsString;
                    if (string.IsNullOrWhiteSpace(label) || label == keys[i])
                        throw new InvalidOperationException($"D05 unresolved PRI {lang} {keys[i]}");
                    // Keyboard focus can commit a category on the active results page.
                    // Keep the simulated locale consistent when selection rechecks its labels.
                    int optionIndex = Array.FindIndex(originalOptions, option => option.Kind == tabs.Items[i].Tag as string);
                    Model.ScopeOptions[optionIndex] = new(originalOptions[optionIndex].Kind, label);
                    tabs.Items[i].Text = label;
                    tabs.Items[i].FontSize = 21;
                }
                foreach (int width in new[] { 397, 400 })
                {
                    Log($"D05 testing {lang} {width} DIP");
                    Root.RequestedTheme = width == 397 ? ElementTheme.Dark : ElementTheme.Light;
                    Page.Width = width;
                    Root.UpdateLayout();
                    await Task.Delay(55);
                    foreach (int i in new[] { 0, 1, 2, 3, 4, 3, 2, 1, 0 })
                    {
                        var tab = tabs.Items[i];
                        if (!ReferenceEquals(FocusManager.GetFocusedElement(Root.XamlRoot), tab) && !tab.Focus(FocusState.Keyboard))
                            throw new InvalidOperationException($"D05 keyboard {lang}/{i} loaded={tab.IsLoaded} width={tab.ActualWidth}");
                        await Task.Delay(i is 4 or 0 ? 165 : 80);
                        double left = tab.TransformToVisual(scroller).TransformPoint(default).X;
                        if (left < -1 || left + tab.ActualWidth > scroller.ActualWidth + 1 || tab.ActualWidth <= 0 ||
                            !ReferenceEquals(FocusManager.GetFocusedElement(Root.XamlRoot), tab))
                            throw new InvalidOperationException($"D05 {lang} {width} item {i}: x={left}, w={tab.ActualWidth}, visible={scroller.ActualWidth}");
                    }
                    var pt = box.TransformToVisual(Page).TransformPoint(default);
                    Check(Page.ActualWidth == width && Math.Abs(box.ActualWidth - (width - 48)) < 1 && pt.X >= 0 &&
                        pt.X + box.ActualWidth <= Page.ActualWidth &&
                        ReferenceEquals(Visible(Page).OfType<AutoSuggestBox>().Single(), box),
                        $"D05 {lang} {width} DIP 21 DIP tabs first/last focus, total={scroller.ExtentWidth:F1}, viewport={scroller.ActualWidth:F1}, " +
                        $"search x={pt.X:F1}, w={box.ActualWidth:F1}; {tabs.Items[3].Text}");
                }
            }
        }
        finally
        {
            for (int i = 0; i < originalOptions.Length; i++) Model.ScopeOptions[i] = originalOptions[i];
            for (int i = 0; i < originals.Length; i++)
            {
                tabs.Items[i].Text = originals[i].Text;
                tabs.Items[i].FontSize = originals[i].FontSize;
            }
            Page.ClearValue(FrameworkElement.WidthProperty);
            Root.Width = 1060;
            tabs.SelectedItem = tabs.Items[0];
            Model.SearchQuery = "";
            await UntilAsync(() => !Model.IsLoading && Model.IsInBrowseMode, "D05 clear returns home");
            await DrainAsync();
            Root.UpdateLayout();
            Check(scroller.Visibility == Visibility.Collapsed && tabs.SelectedItem == tabs.Items[0],
                "D05 clearing the input collapses categories and preserves the scope");
        }
    }

    private async Task CheckMatrixResultsAsync()
    {
        foreach (string query in new[] { "empty", "broken" })
        {
            Model.SearchQuery = query;
            await Model.SearchCommand.ExecuteAsync(null);
            await DrainAsync();
            string state = query == "empty" ? "empty" : "error";
            Check(CurrentCustomView.State == state && Model.IsLayoutActive &&
                Visible(Page).OfType<AutoSuggestBox>().Count() == 1, "D05 " + state + " keeps the custom renderer");
        }
        await SubmitMatrixAsync("长标题");
        await ShotAsync("matrix-long", 397, true);
        var row = GroupA.Items[0];
        var primary = BoundButton(Model.PrimaryItemActionCommand, row);
        var title = Visible(primary.Parent).OfType<TextBlock>().Single(t => t.Name == "LayoutItemTitle");
        var favorite = BoundButton(Model.ToggleFavoriteOrPinCommand, row);
        var playlist = BoundButton(row.AddToPlaylistCommand, row);
        double right = title.TransformToVisual(Page).TransformPoint(default).X + title.ActualWidth;
        double heart = favorite.TransformToVisual(Page).TransformPoint(default).X;
        double trailing = playlist.TransformToVisual(Page).TransformPoint(default).X + playlist.ActualWidth;
        Check(right <= heart + 1 && trailing <= Page.ActualWidth && favorite.ActualWidth > 0 && playlist.ActualWidth > 0,
            $"D05 long title ends at {right:F1}, controls {heart:F1}..{trailing:F1} inside 397 DIP");
        await SubmitMatrixAsync("长列表");
        for (int page = 1; page < 8; page++) await Model.LoadMoreSearchCommand.ExecuteAsync(null);
        await DrainAsync();
        await ShotAsync("matrix-list", 400, true, 720);
        var layout = CurrentCustomView;
        var rows = Visible(layout).OfType<ItemsRepeater>().Single(r => r.ItemsSourceView?.Count == 200);
        var scroll = (ScrollViewer)layout.FindName("LayoutScroll");
        int cleared = 0;
        rows.ElementClearing += (_, _) => cleared++;
        int active = LayoutTitles(layout).Count();
        string[]? firstCovers = Scenario == "matrix-search-only" ? await ReadRowCoversAsync(rows, 0) : null;
        scroll.ChangeView(null, scroll.ScrollableHeight, null, true);
        await UntilAsync(() => cleared > 0 && rows.TryGetElement(199) != null, "D05 last row realized");
        await Task.Delay(180);
        if (firstCovers is not null)
        {
            var recycledCovers = await ReadRowCoversAsync(rows, 192);
            Check(firstCovers.Distinct().Count() == 8 && firstCovers.SequenceEqual(recycledCovers),
                "D05 eight distinct decoded covers match the rebound data at rows 193 through 200");
        }
        var last = GroupA.Items[199];
        var lastHeart = BoundButton(Model.ToggleFavoriteOrPinCommand, last);
        Check(lastHeart.IsEnabled && LayoutTitles(layout).Any(t => t.Text == last.Title) &&
            active < 200 && rows.TryGetElement(0) == null && Subscribers() < 200,
            $"D05 {active}/200 rows initially realized, {cleared} cleared, last command rebound, subscribers={Subscribers()}");
        var stale = GroupA.Items[0];
        int calls = Calls.Total;
        Model.ToggleLayoutCommand.Execute(null);
        await UntilAsync(() => !Model.IsLayoutActive, "D05 user requested default");
        await DrainAsync();
        Check(Model.SearchQuery == "长列表" && GroupA.Items.Count == 200 && Calls.Total == calls &&
            Visible(Page).OfType<AutoSuggestBox>().Count() == 1 && !Visible(Page).OfType<DiscoverLayoutView>().Any(),
            "D05 default restores all rows, term and single search slot without replaying JS");
        await RejectMatrixRowAsync(stale, "retired template after disabling the custom layout");
        Model.ToggleLayoutCommand.Execute(null);
        await UntilAsync(() => Model.IsLayoutActive, "D05 re-enable layout");
        await DrainAsync();
        Check(GroupA.Items.Count == 200 && Calls.Total == calls, "D05 re-enabled layout reuses existing data");
    }

    private async Task CheckInFlightSwitchAsync()
    {
        Root.Width = 1060;
        Root.Height = 740;
        Root.RequestedTheme = ElementTheme.Light;
        Model.SubmitExternalSearch("late");
        await CheckEntryMotionAsync("DiscoverResultsHost");
        await UntilAsync(() => Calls.Snapshot().Any(c => c.StartsWith("search|late|")), "D05 in-flight search");
        Check(Model.IsLoading && CurrentCustomView.State == "loading", "D05 loading state before switching source");
        var source = (ComboBox)Page.FindName("DiscoverSourceBox");
        var quality = (ComboBox)Page.FindName("DiscoverQualityBox");
        double sourceWidth = source.ActualWidth, qualityWidth = quality.ActualWidth;
        await SelectMatrixSourceAsync(SourceB.Id);
        await ResultsAsync(1);
        Root.UpdateLayout();
        Check(Math.Abs(source.ActualWidth - sourceWidth) <= 1 && Math.Abs(quality.ActualWidth - qualityWidth) <= 1,
            "D05 both pickers retain their normal width across sources");
        Check(!Model.IsLayoutActive && Model.SearchGroups[0].Source.Id == SourceB.Id &&
            Model.SearchGroups[0].Items.All(row => row.Source.Id == SourceB.Id),
            "D05 late callback cannot overwrite switched account");
        await SelectMatrixSourceAsync(SourceA.Id);
    }
}
