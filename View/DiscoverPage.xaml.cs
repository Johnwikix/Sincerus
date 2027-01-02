using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.ComponentModel;
using Windows.UI.ViewManagement;
using WinUIMusicPlayer.Utils;
using WinUIMusicPlayer.View.Controls;
using WinUIMusicPlayer.ViewModel.Pages;

namespace WinUIMusicPlayer.View;

public sealed partial class DiscoverPage : Page, IBrowsePage
{
    private readonly SearchTextComposition _searchComposition = new();
    private readonly UISettings _motion = new();
    private readonly DiscoverCardMotion _cardMotion = new();
    private bool _isCurrent = true;
    private bool _active;
    private readonly record struct Row(ItemsRepeater Repeater, object Group, DiscoverItemViewModel Item);
    private readonly Dictionary<UIElement, Row> _realized = new();
    private readonly Dictionary<UIElement, DiscoverPinnedRadioViewModel> _realizedPins = new();
    private readonly Dictionary<ItemsRepeater, object> _pendingRows = new();
    private bool _rowsScheduled;

    public DiscoverViewModel ViewModel { get; }

    public DiscoverPage()
    {
        ViewModel = App.Services.GetRequiredService<DiscoverViewModel>();
        InitializeComponent();
        WinUIMusicPlayer.Services.UiLayoutDiagnostics.Track(this);
        Loaded += Page_Loaded;
        Unloaded += Page_Unloaded;
    }

    void IBrowsePage.Enter(BrowseHost host, bool returning)
    {
        _isCurrent = true;
        if (IsLoaded) ActivateView();
    }

    void IBrowsePage.Leave()
    {
        _isCurrent = false;
        DeactivateView();
    }

    void IBrowsePage.Release()
    {
        DeactivateView();
        foreach (var element in _realized.Keys) _cardMotion.Detach(element);
        _realized.Clear();
        _realizedPins.Clear();
        Bindings.StopTracking();
        // Stopping x:Bind does not detach native collection observers from a singleton VM.
        DetailRows.ItemsSource = null;
        SearchGroups.ItemsSource = null;
        BrowseGroups.ItemsSource = null;
        PinnedRows.ItemsSource = null;
        DiscoverSearchBox.ItemsSource = null;
        DiscoverSourceBox.ItemsSource = null;
        DiscoverQualityBox.ItemsSource = null;
        Loaded -= Page_Loaded;
        Unloaded -= Page_Unloaded;
    }

    private void Page_Loaded(object sender, RoutedEventArgs args) => ActivateView();

    private void Page_Unloaded(object sender, RoutedEventArgs args)
    {
        if (!IsLoaded) DeactivateView();
    }

    private void ActivateView()
    {
        if (!_isCurrent || _active) return;
        _active = true;
        LibraryCoverScope.SetDiscoverActive(this, true);
        Bindings.Initialize();
        Bindings.Update();
        ViewModel.PropertyChanged += OnViewModelChanged;
        ViewModel.CaptureRequested += CaptureViewport;
        ViewModel.RestoreRequested += RestoreViewport;
        ViewModel.FrameEntered += AnimateFrame;
        ViewModel.VideoInfoRequested += ShowVideoInfoAsync;
        UpdateScopeTabs();
        ViewModel.Activate(DispatcherQueue);
        ViewModel.LayoutChanged += UpdateLayoutSurface;
        if (ViewModel.IsLayoutActive) UpdateLayoutSurface();
        else RestorePins();
        ViewModel.SearchGroups.CollectionChanged += GroupsChanged;
        ViewModel.BrowseSections.CollectionChanged += GroupsChanged;
        ViewModel.DetailTracks.CollectionChanged += DetailChanged;
        PruneGroups();
        foreach (var (element, row) in _realized) ViewModel.Realize(element, row.Item);
    }

    private void DeactivateView()
    {
        if (!_active) return;
        _active = false;
        LibraryCoverScope.SetDiscoverActive(this, false);
        _cardMotion.Unload();
        StopPaging();
        ++_restoreVersion;
        ViewModel.Deactivate();
        EndHomeReturn();
        ViewModel.LayoutChanged -= UpdateLayoutSurface;
        ReleaseLayout();
        ViewModel.CaptureRequested -= CaptureViewport;
        ViewModel.RestoreRequested -= RestoreViewport;
        ViewModel.FrameEntered -= AnimateFrame;
        ViewModel.VideoInfoRequested -= ShowVideoInfoAsync;
        _pendingRows.Clear();
        ViewModel.SearchGroups.CollectionChanged -= GroupsChanged;
        ViewModel.BrowseSections.CollectionChanged -= GroupsChanged;
        ViewModel.DetailTracks.CollectionChanged -= DetailChanged;
        foreach (var element in _realized.Keys) ViewModel.Recycle(element);
        ViewModel.PropertyChanged -= OnViewModelChanged;
        _searchComposition.Detach();
        Bindings.StopTracking();
    }

    private void AnimateFrame(DiscoverEntry entry)
    {
        if (!_active || !IsLoaded) return;
        if (entry == DiscoverEntry.Back && ViewModel.CurrentFrame is { Route: DiscoverRoute.Home, Loaded: true } home)
            BeginHomeReturn(home);
        // A search-only home has no results surface. Its editor is part of the workspace.
        var target = ViewModel.IsInDetailMode ? DiscoverDetailHost :
            ViewModel.IsInBrowseMode ? DiscoverWorkspace : DiscoverResultsHost;
        int direction = entry switch { DiscoverEntry.Forward => 1, DiscoverEntry.Back => -1, _ => 0 };
        try { BrowseHost.AnimateEntry(target, _motion, direction); }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            App.GetLogger<DiscoverPage>().LogWarning(error, "Discovery navigation animation failed");
        }
    }

    private void ItemPrepared(ItemsRepeater sender, ItemsRepeaterElementPreparedEventArgs args)
    {
        TrackRow(sender, args.Element, args.Index);
        if (args.Index == 1 && sender.TryGetElement(0) is { } first && !_realized.ContainsKey(first))
            ScheduleRows(sender);
    }

    private void TrackRow(ItemsRepeater rows, UIElement element, int index)
    {
        if (index < 0 || index >= rows.ItemsSourceView.Count) return;
        var value = rows.ItemsSourceView.GetAt(index);
        var item = value is DiscoverPreviewRow card ? card.Item : value as DiscoverItemViewModel;
        if (item == null) return;
        var group = rows.Tag ?? rows.ItemsSource;
        if (_realized.TryGetValue(element, out var current) &&
            ReferenceEquals(current.Item, item) && ReferenceEquals(current.Group, group)) return;
        RecycleItem(element);
        _realized[element] = new(rows, group, item);
        FindDefaultCover(element)?.SetRealized(true);
        _cardMotion.Attach(element);
        if (_active) ViewModel.Realize(element, item);
    }

    private void GroupPrepared(ItemsRepeater sender, ItemsRepeaterElementPreparedEventArgs args)
    {
        if (args.Element is DiscoverShelf shelf)
        {
            shelf.BindSection(ViewModel.CurrentFrame, sender.ItemsSourceView.GetAt(args.Index) as DiscoverSectionViewModel);
            if (shelf.Rows is { } cards) ScheduleRows(cards);
        }
        else if (args.Element is FrameworkElement group && group.FindName("GroupItems") is ItemsRepeater rows)
            ScheduleRows(rows);
    }

    private void RowsLoaded(object sender, RoutedEventArgs args) => ScheduleRows((ItemsRepeater)sender);

    // The first row of a nested repeater can already be realized before its template
    // hooks ElementPrepared. Reconcile only live visual children after that layout pass.
    private void ScheduleRows(ItemsRepeater rows)
    {
        if (rows.ItemsSource is not { } source) return;
        _pendingRows[rows] = source;
        if (_rowsScheduled) return;
        _rowsScheduled = DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, ReconcileRows);
        if (!_rowsScheduled) _pendingRows.Clear();
    }

    private void ReconcileRows()
    {
        _rowsScheduled = false;
        if (!_active) { _pendingRows.Clear(); return; }
        foreach (var (rows, source) in _pendingRows)
        {
            if (!rows.IsLoaded || !ReferenceEquals(rows.ItemsSource, source)) continue;
            var group = rows.Tag ?? source;
            if (ReferenceEquals(group, ViewModel.DetailTracks) ? !ViewModel.IsInDetailMode : !IsCurrentGroup(group)) continue;
            for (int i = 0, count = VisualTreeHelper.GetChildrenCount(rows); i < count; ++i)
            {
                if (VisualTreeHelper.GetChild(rows, i) is UIElement child)
                    TrackRow(rows, child, rows.GetElementIndex(child));
            }
        }
        _pendingRows.Clear();
    }

    private bool IsCurrentGroup(object source)
    {
        if (ViewModel.IsInSearchMode)
        {
            foreach (var group in ViewModel.SearchGroups)
                if (ReferenceEquals(group.Items, source)) return true;
        }
        else if (ViewModel.IsInBrowseMode)
        {
            foreach (var section in ViewModel.BrowseSections)
                if (ReferenceEquals(section.Items, source)) return true;
        }
        return false;
    }

    // A collapsed group may retain loaded children without raising their ElementClearing.
    private void GroupsChanged(object? sender, NotifyCollectionChangedEventArgs args)
    {
        if (args.Action is not (NotifyCollectionChangedAction.Add or NotifyCollectionChangedAction.Move))
            PruneGroups();
    }

    private void PruneGroups()
    {
        if (_realized.Count == 0) return;
        var current = new HashSet<object>(ReferenceEqualityComparer.Instance) { ViewModel.DetailTracks };
        foreach (var group in ViewModel.SearchGroups) current.Add(group.Items);
        foreach (var section in ViewModel.BrowseSections) current.Add(section.Items);
        foreach (var (element, row) in _realized)
        {
            if (current.Contains(row.Group)) continue;
            RecycleItem(element);
        }
    }

    private void GroupClearing(ItemsRepeater sender, ItemsRepeaterElementClearingEventArgs args)
    {
        if (args.Element is DiscoverShelf { Rows: { } cards } shelf)
        {
            shelf.BindSection(null, null);
            RecycleRows(cards);
        }
        else if (args.Element is FrameworkElement group && group.FindName("GroupItems") is ItemsRepeater rows)
            RecycleRows(rows);
    }

    private void DetailChanged(object? sender, NotifyCollectionChangedEventArgs args)
    {
        if (args.Action == NotifyCollectionChangedAction.Reset) RecycleRows(DetailRows);
    }

    private void RecycleRows(ItemsRepeater rows)
    {
        _pendingRows.Remove(rows);
        foreach (var (element, row) in _realized)
        {
            if (!ReferenceEquals(row.Repeater, rows)) continue;
            RecycleItem(element);
        }
    }

    private void ItemClearing(ItemsRepeater sender, ItemsRepeaterElementClearingEventArgs args)
    {
        RecycleItem(args.Element);
    }

    private void PinnedPrepared(ItemsRepeater sender, ItemsRepeaterElementPreparedEventArgs args)
    {
        if (args.Index < 0 || args.Index >= sender.ItemsSourceView.Count) return;
        if (sender.ItemsSourceView.GetAt(args.Index) is not DiscoverPinnedRadioViewModel station) return;
        if (_realizedPins.TryGetValue(args.Element, out var previous))
        {
            if (ReferenceEquals(previous, station)) return;
            FindPinnedCover(args.Element)?.SetRealized(false);
        }
        _realizedPins[args.Element] = station;
        FindPinnedCover(args.Element)?.SetRealized(true);
    }

    private void PinnedClearing(ItemsRepeater sender, ItemsRepeaterElementClearingEventArgs args)
    {
        _realizedPins.Remove(args.Element);
        FindPinnedCover(args.Element)?.SetRealized(false);
    }

    private void RecycleItem(UIElement element)
    {
        if (!_realized.Remove(element)) return;
        FindDefaultCover(element)?.SetRealized(false);
        _cardMotion.Detach(element);
        ViewModel.Recycle(element);
    }

    private static MusicCoverControl? FindDefaultCover(UIElement element)
    {
        if (element is not FrameworkElement root) return null;
        if (root.FindName("ItemCover") is MusicCoverControl cover) return cover;
        if (root.FindName("ItemPrimary") is Button primary)
        {
            if (primary.Content is MusicCoverControl direct) return direct;
            if (primary.Content is Grid grid && grid.Children.Count > 0 && grid.Children[0] is MusicCoverControl nested)
                return nested;
        }
        return null;
    }

    private static MusicCoverControl? FindPinnedCover(UIElement element)
    {
        if (element is not FrameworkElement root) return null;
        if (root.FindName("PinnedCover") is MusicCoverControl cover) return cover;
        if (root.FindName("PinnedPrimary") is Button primary && primary.Content is MusicCoverControl direct)
            return direct;
        return null;
    }

    public static double WorkspaceWidth(bool start) => start ? 720 : double.PositiveInfinity;
    public static VerticalAlignment WorkspaceAlignment(bool start) => start ? VerticalAlignment.Center : VerticalAlignment.Stretch;
    public static HorizontalAlignment ScopeAlignment(bool start) => start ? HorizontalAlignment.Center : HorizontalAlignment.Left;

    private void OnViewModelChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (_returningHome != null && !ReferenceEquals(_returningHome, ViewModel.CurrentFrame))
            EndHomeReturn();
        if (args.PropertyName == nameof(ViewModel.SelectedSource))
            LibraryCoverScope.Find(this)?.ClearBitmaps();
        if (args.PropertyName == nameof(ViewModel.IsLoading) && ViewModel.IsLoading)
        {
            LibraryCoverScope.Find(this)?.ClearBitmaps();
            StopPaging();
            EndHomeReturn();
            if (ViewModel.CurrentFrame is { IsDetail: false, Viewport.Offset: 0 })
                DiscoverResults.ChangeView(null, 0, null, true);
        }
        if (args.PropertyName == nameof(ViewModel.IsLoadingMore) && !ViewModel.IsLoadingMore) SchedulePaging(false);
        if (args.PropertyName == nameof(ViewModel.ScopeOptions)) UpdateScopeTabs();
        if (args.PropertyName == nameof(ViewModel.IsInDetailMode) && ViewModel.IsInDetailMode)
            DetailScroll.ChangeView(null, 0, null, true);
    }

    // SelectorBar 只有 Items，按来源实际支持的类别更新，避免隐藏项仍可被键盘选中。
    private void UpdateScopeTabs()
    {
        // A detail visit can change the renderer without changing any category.
        // Retain the native focus and scroll range when all visible values still match.
        var options = new List<DiscoverScopeOption>(OrderedScopes());
        if (ScopeTabs.Items.Count == options.Count && ScopeTabs.SelectedItem?.Tag as string == ViewModel.SelectedScope?.Kind)
        {
            bool unchanged = true;
            for (int i = 0; i < options.Count; i++)
            {
                var tab = ScopeTabs.Items[i];
                if (tab.Tag as string == options[i].Kind && tab.Text == options[i].DisplayName) continue;
                unchanged = false;
                break;
            }
            if (unchanged) return;
        }

        ScopeTabs.SelectionChanged -= ScopeTabs_SelectionChanged;
        try
        {
            ScopeTabs.Items.Clear();
            foreach (var option in options)
            {
                var tab = new SelectorBarItem
                {
                    Tag = option.Kind,
                    Text = option.DisplayName,
                    FontSize = 16,
                    Padding = new Thickness(12, 4, 12, 4)
                };
                ScopeTabs.Items.Add(tab);
                if (option == ViewModel.SelectedScope) ScopeTabs.SelectedItem = tab;
            }
        }
        finally { ScopeTabs.SelectionChanged += ScopeTabs_SelectionChanged; }
        if (ViewModel.ShowSearchScopes) DispatcherQueue.TryEnqueue(ShowSelectedScope);
    }

    private void ScopeScroller_SizeChanged(object sender, SizeChangedEventArgs args) => ShowSelectedScope();

    private void ShowSelectedScope()
    {
        if (_active && ViewModel.ShowSearchScopes && ScopeTabs.SelectedItem is { } selected) ShowScope(selected);
    }

    private void ScopeTabs_GotFocus(object sender, RoutedEventArgs args)
    {
        if (args.OriginalSource is SelectorBarItem item) ShowScope(item);
    }

    // 原生 SelectorBar 的内部内容按整行测量。缩窄窗口、换来源或键盘移焦后保持目标可见。
    private void ShowScope(SelectorBarItem item)
    {
        if (item.IsLoaded && ScopeTabs.ActualWidth > ScopeScroller.ActualWidth)
            item.StartBringIntoView(new BringIntoViewOptions { AnimationDesired = false });
    }

    private void ScopeTabs_SelectionChanged(SelectorBar sender, SelectorBarSelectionChangedEventArgs args)
    {
        if (!_active || sender.SelectedItem?.Tag is not string kind || kind == ViewModel.SelectedScope?.Kind) return;
        foreach (var option in ViewModel.ScopeOptions)
        {
            if (option.Kind != kind) continue;
            ViewModel.SelectedScope = option;
            ShowSelectedScope();
            break;
        }
    }

    private void DiscoverSearchBox_GotFocus(object sender, RoutedEventArgs args) =>
        _searchComposition.Attach((AutoSuggestBox)sender, OnSearchInput);

    private void OnSearchInput(string text) => ViewModel.UpdateSearchSuggestions(text);

    private void DiscoverSearchBox_TextChanged(AutoSuggestBox sender, AutoSuggestBoxTextChangedEventArgs args)
    {
        if (args.Reason == AutoSuggestionBoxTextChangeReason.UserInput && !_searchComposition.IsComposing && args.CheckCurrent())
            OnSearchInput(sender.Text);
    }

    private void DiscoverSearchBox_LostFocus(object sender, RoutedEventArgs args)
    {
        _searchComposition.Detach();
        ViewModel.CancelPendingSuggestions(ViewModel.SearchSuggestions);
    }

    private void DiscoverSearchBox_SuggestionChosen(AutoSuggestBox sender, AutoSuggestBoxSuggestionChosenEventArgs args)
    {
        if (args.SelectedItem is GlobalSearchSuggestionItem suggestion)
            sender.Text = suggestion.QueryText;
    }

    private void DiscoverSearchBox_QuerySubmitted(AutoSuggestBox sender, AutoSuggestBoxQuerySubmittedEventArgs args)
    {
        if (_searchComposition.IsComposing) return;
        ViewModel.SearchQuery = (args.ChosenSuggestion as GlobalSearchSuggestionItem)?.QueryText ?? args.QueryText ?? string.Empty;
        _ = ViewModel.SearchCommand.ExecuteAsync(null);
    }
}
