using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Markup;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.Xaml.Interactivity;
using System;
using System.Collections.Generic;
using System.ComponentModel;
using Windows.ApplicationModel.DataTransfer;
using WinUIMusicPlayer.Behaviors;
using WinUIMusicPlayer.Helper;
using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.Utils;
using WinUIMusicPlayer.View.Controls;
using WinUIMusicPlayer.ViewModel;

namespace WinUIMusicPlayer.View
{
    public sealed partial class PlayListPage : Page, IBrowsePage
    {
        private readonly ConnectedAnimationScope _coverAnimation;
        private readonly CoverGridItemHover.Tracker _hover;
        public PlayListViewModel ViewModel { get; }
        private ListViewBase? _activeView;
        private Grid? _focusedPlaylistCard;
        private Grid? _playlistMenuCard;
        private MenuFlyout? _openMenu;
        private PlayList? _menuPlaylist;
        private bool _isCurrent;
        private bool _restoringSelection;
        private bool _waitingForDetailHeader;
        private int? _pendingAnchorId;
        private bool _sortResetPending;
        private long _dragToken;
        private int _visit;

        public PlayListPage()
        {
            ViewModel = App.Services.GetRequiredService<PlayListViewModel>();
            InitializeComponent();
            _coverAnimation = new ConnectedAnimationScope(this, "PlaylistCover");
            _hover = CoverGridItemHover.For(PlayListGridView);
            Loaded += OnLoaded;
            Unloaded += OnUnloaded;
        }

        bool IBrowsePage.ReuseOnReturn => true;

        void IBrowsePage.Enter(BrowseHost host, bool returning)
        {
            LibraryCoverScope.SetPlaylistActive(this, true);
            _isCurrent = true;
            ViewModel.ReceiveNavigation();
            ViewModel.SetEditMode(false);
            Bindings.Initialize();
            if (IsLoaded) AttachViewHandlers();
        }

        void IBrowsePage.Leave()
        {
            LibraryCoverScope.SetPlaylistActive(this, false);
            _isCurrent = false;
            _visit++;
            DetachViewHandlers();
            Bindings.StopTracking();
            ViewModel.LeavePage();
        }

        void IBrowsePage.Release()
        {
            CancelAnchorRestore();
            Loaded -= OnLoaded;
            Unloaded -= OnUnloaded;
            Bindings.StopTracking();
            _coverAnimation.Dispose();
            ListTextLayout.Release(PlayListGridView);
            ListTextLayout.Release(PlayListListView);
            DetailView.ReleaseView();
        }

        private void OnLoaded(object sender, RoutedEventArgs e) => AttachViewHandlers();

        private void AttachViewHandlers()
        {
            if (!_isCurrent || _activeView is not null) return;
            Bindings.Initialize();
            ViewModel.PropertyChanged += OnViewModelPropertyChanged;
            SyncModeControls();
            PlaylistViewSelector.SelectionChanged += OnViewSelectionChanged;
            PlaylistSortBox.SelectionChanged += OnSortSelectionChanged;
            AttachActiveView();
            if (_activeView is { } view) ListViewCentering.ResetScrollPosition(view);
            DetailView.ResetScrollPosition();
        }

        private void OnUnloaded(object sender, RoutedEventArgs e)
        {
            if (IsLoaded) DispatcherQueue.TryEnqueue(CheckUnloaded);
            else CheckUnloaded();
        }

        private void CheckUnloaded()
        {
            if (IsLoaded) return;
            DetachViewHandlers();
            Bindings.StopTracking();
        }

        private void DetachViewHandlers()
        {
            CancelAnchorRestore();
            if (_activeView is null) return;
            ViewModel.PropertyChanged -= OnViewModelPropertyChanged;
            PlaylistViewSelector.SelectionChanged -= OnViewSelectionChanged;
            PlaylistSortBox.SelectionChanged -= OnSortSelectionChanged;
            PlaylistSortBox.IsDropDownOpen = false;
            DetachActiveView();
            ClearView(PlayListGridView, retireTemplates: !_isCurrent);
            ClearView(PlayListListView, retireTemplates: !_isCurrent);
        }

        private void AttachActiveView()
        {
            ListViewBase view = ViewModel.IsListView ? PlayListListView : PlayListGridView;
            _activeView = view;
            UpdateViewInteraction(view);
            view.ItemClick += OnItemClick;
            view.RightTapped += OnRightTapped;
            view.DragItemsStarting += OnDragItemsStarting;
            view.DragItemsCompleted += OnDragItemsCompleted;
            view.ContainerContentChanging += OnContainerContentChanging;
            if (view == PlayListGridView)
            {
                view.GotFocus += OnGridFocusChanged;
                view.LostFocus += OnGridFocusChanged;
                _hover.HoverChanged += UpdatePlaylistCardActions;
                _hover.CardRecycled += ResetPlaylistCardActions;
                CoverGridItemHover.SetIsEnabled(PlayListGridView, true);
            }
            if (ReferenceEquals(view.ItemsSource, ViewModel.DisplayedPlayLists))
                ResumeTemplates(view);
            else
                view.ItemsSource = ViewModel.DisplayedPlayLists;
            view.Visibility = Visibility.Visible;
            ApplyEditMode();
            RestoreSelection();
            view.SelectionChanged += OnSelectionChanged;
        }

        private void DetachActiveView()
        {
            if (_activeView is not { } view) return;
            _activeView = null;
            CloseMenu();
            CancelDetailHeaderWait();
            _coverAnimation.Cancel();
            DetailView.ViewModel.IsClosingForTransition = false;
            view.SelectionChanged -= OnSelectionChanged;
            view.ItemClick -= OnItemClick;
            view.RightTapped -= OnRightTapped;
            view.DragItemsStarting -= OnDragItemsStarting;
            view.DragItemsCompleted -= OnDragItemsCompleted;
            view.ContainerContentChanging -= OnContainerContentChanging;
            if (view == PlayListGridView)
            {
                view.GotFocus -= OnGridFocusChanged;
                view.LostFocus -= OnGridFocusChanged;
                _hover.HoverChanged -= UpdatePlaylistCardActions;
                _hover.CardRecycled -= ResetPlaylistCardActions;
                if (_hover.Card is { } hovered) ResetPlaylistCardActions(hovered);
                if (_focusedPlaylistCard is { } focused) ResetPlaylistCardActions(focused);
                CoverGridItemHover.SetIsEnabled(PlayListGridView, false);
            }
            if (_dragToken != 0)
            {
                ViewModel.CancelPlayListReorder(_dragToken);
                _dragToken = 0;
            }
            SetReorderEnabled(view, false);
            ClearSelection(view);
            view.SelectionMode = ListViewSelectionMode.None;
            view.Visibility = Visibility.Collapsed;
        }

        // 仅在页内切换时复用原生虚拟化面板。暂停已实现模板，避免隐藏项监听改名或继续持有封面。
        private static void PauseTemplates(ListViewBase view)
        {
            if (view.ItemsPanelRoot is not { } panel) return;
            foreach (var child in panel.Children)
            {
                if (child is not SelectorItem { ContentTemplateRoot: PlaylistOverviewItem root }) continue;
                XamlBindingHelper.GetDataTemplateComponent(root)?.Recycle();
                if (root.FindName("PlaylistCover") is Image image &&
                    image.GetValue(Interaction.BehaviorsProperty) is BehaviorCollection { Count: > 0 } behaviors &&
                    behaviors[0] is AlbumCoverBehavior cover)
                    cover.Music = null;
            }
        }

        private static void ResumeTemplates(ListViewBase view)
        {
            if (view.ItemsPanelRoot is not { } panel) return;
            foreach (var child in panel.Children)
            {
                if (child is not SelectorItem { ContentTemplateRoot: PlaylistOverviewItem root, Content: PlayList item } container) continue;
                int index = view.IndexFromContainer(container);
                if (index < 0 || index >= view.Items.Count || !ReferenceEquals(view.Items[index], item)) continue;
                XamlBindingHelper.GetDataTemplateComponent(root)?.ProcessBindings(item, index, 0, out _);
            }
        }

        private static void ClearView(ListViewBase view, bool retireTemplates)
        {
            if (view.ItemsSource is null) return;
            if (view.ItemsPanelRoot is { } panel)
            {
                foreach (var child in panel.Children)
                {
                    if (child is not SelectorItem { ContentTemplateRoot: PlaylistOverviewItem root }) continue;
                    XamlBindingHelper.GetDataTemplateComponent(root)?.Recycle();
                    if (retireTemplates) root.Retire();
                }
            }
            view.ItemsSource = null;
        }

        private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
        {
            if (_activeView is not { } view) return;
            switch (e.PropertyName)
            {
                case nameof(PlayListViewModel.IsListView):
                    int? first = _pendingAnchorId ?? FirstVisibleId(view);
                    _sortResetPending = false;
                    DetachActiveView();
                    PauseTemplates(view);
                    AttachActiveView();
                    SyncModeControls();
                    RequestAnchorRestore(first);
                    break;
                case nameof(PlayListViewModel.DisplayedPlayLists):
                    CloseMenu();
                    // 手排编辑切回共享源后，旧投影不再接收删除与重载，隐藏面板不能继续保留它。
                    ListViewBase inactive = view == PlayListListView ? PlayListGridView : PlayListListView;
                    if (inactive.ItemsSource is { } previous &&
                        !ReferenceEquals(previous, ViewModel.DisplayedPlayLists) &&
                        !ReferenceEquals(previous, ViewModel.AppViewModel.AllPlayList))
                        ClearView(inactive, retireTemplates: true);
                    if (!ReferenceEquals(view.ItemsSource, ViewModel.DisplayedPlayLists))
                    {
                        // 进入手排编辑只替换数据源，保持正在浏览的歌单。主动改排序会另行回到首项。
                        if (ViewModel.IsEditMode && ViewModel.IsCustomSort)
                            RequestAnchorRestore(FirstVisibleId(view));
                        _restoringSelection = true;
                        try { view.ItemsSource = ViewModel.DisplayedPlayLists; }
                        finally { _restoringSelection = false; }
                        RestoreSelection();
                    }
                    break;
                case nameof(PlayListViewModel.PlaylistSortIndex):
                    CancelAnchorRestore();
                    SyncModeControls();
                    // ChangeView 后可见范围要到下一帧才更新，此时切布局也应以新顺序首项为准。
                    if (view.Items.Count > 0 && view.Items[0] is PlayList top)
                    {
                        RequestAnchorRestore(top.Id);
                        _sortResetPending = _pendingAnchorId.HasValue;
                        ListViewCentering.ResetScrollPosition(view);
                        view.ScrollIntoView(top, ScrollIntoViewAlignment.Leading);
                    }
                    break;
                case nameof(PlayListViewModel.IsEditMode):
                case nameof(PlayListViewModel.IsCustomSort):
                    ApplyEditMode();
                    break;
                case nameof(PlayListViewModel.CanReorderPlayLists):
                    SetReorderEnabled(view, ViewModel.CanReorderPlayLists);
                    break;
                case nameof(PlayListViewModel.IsPlaylistOperationInProgress):
                case nameof(PlayListViewModel.IsReorderingPlayLists):
                    UpdateViewInteraction(view);
                    break;
                case nameof(PlayListViewModel.SelectedPlayLists):
                    RestoreSelection();
                    break;
                case nameof(PlayListViewModel.IsInDetailMode):
                    CancelAnchorRestore();
                    UpdateViewInteraction(view);
                    CloseMenu();
                    if (!ViewModel.IsInDetailMode) CancelDetailHeaderWait();
                    UpdateActivePlaylistCardActions();
                    break;
            }
        }

        // 同帧连续切换时，中间面板还停在上次滚动位置。只记住首次离开的 ID，等最终布局就绪再定位。
        private void RequestAnchorRestore(int? id)
        {
            if (_pendingAnchorId is not null || id is null || _activeView is not { } view || view.Items.Count == 0) return;
            if (view.Items[0] is PlayList first && first.Id == id && FirstVisibleId(view) == id) return;
            _pendingAnchorId = id;
            CompositionTarget.Rendering += OnAnchorRendering;
        }

        private void OnAnchorRendering(object? sender, object args)
        {
            // 排序已同步请求回顶，同帧没有再换布局时，不覆盖后续显式的滚动请求。
            int? id = _sortResetPending ? null : _pendingAnchorId;
            CancelAnchorRestore();
            if (_isCurrent && IsLoaded && !ViewModel.IsInDetailMode && _activeView is { } view &&
                FindPlaylist(id) is { } anchor)
                view.ScrollIntoView(anchor, ScrollIntoViewAlignment.Leading);
        }

        private void CancelAnchorRestore()
        {
            if (_pendingAnchorId is null) return;
            CompositionTarget.Rendering -= OnAnchorRendering;
            _pendingAnchorId = null;
            _sortResetPending = false;
        }

        private static int? FirstVisibleId(ListViewBase view)
        {
            int index = view.ItemsPanelRoot switch
            {
                ItemsStackPanel list => list.FirstVisibleIndex,
                ItemsWrapGrid grid => grid.FirstVisibleIndex,
                _ => -1
            };
            return index >= 0 && index < view.Items.Count ? (view.Items[index] as PlayList)?.Id : null;
        }

        private PlayList? FindPlaylist(int? id)
        {
            if (id is null || ViewModel.DisplayedPlayLists is not { } items) return null;
            foreach (var playlist in items.AsSpan())
                if (playlist.Id == id) return playlist;
            return null;
        }

        private void SyncModeControls()
        {
            PlaylistViewSelector.SelectedItem = ViewModel.IsListView ? ListMode : GridMode;
            PlaylistSortBox.SelectedIndex = ViewModel.PlaylistSortIndex;
        }

        private void OnViewSelectionChanged(SelectorBar sender, SelectorBarSelectionChangedEventArgs args)
        {
            if (sender.SelectedItem is not { } item || (item == ListMode) == ViewModel.IsListView) return;
            ViewModel.SetListView(item == ListMode);
            SyncModeControls();
        }

        private void OnSortSelectionChanged(object sender, SelectionChangedEventArgs args)
        {
            int index = PlaylistSortBox.SelectedIndex;
            if (index < 0 || index == ViewModel.PlaylistSortIndex) return;
            ViewModel.SetPlaylistSortIndex(index);
            SyncModeControls();
        }

        private Visibility CustomSortActionVisibility(bool editing, bool custom) =>
            editing && !custom ? Visibility.Visible : Visibility.Collapsed;

        private Visibility MoveActionVisibility(bool editing, bool custom) =>
            editing && custom ? Visibility.Visible : Visibility.Collapsed;

        private void UseCustomSortButton_Click(object sender, RoutedEventArgs args)
        {
            if (ViewModel.CanSwitchToCustomSort) ViewModel.SetPlaylistSortIndex(3);
        }

        private static void ClearSelection(ListViewBase view)
        {
            // WinUI 在 SelectionMode=None 时禁止修改 SelectedItems。
            if (view.SelectionMode != ListViewSelectionMode.None && view.SelectedItems.Count > 0)
                view.SelectedItems.Clear();
        }

        private void ApplyEditMode()
        {
            if (_activeView is not { } view) return;
            if (ViewModel.IsEditMode) CloseMenu();
            else ClearSelection(view);
            view.SelectionMode = ViewModel.IsEditMode ? ListViewSelectionMode.Extended : ListViewSelectionMode.None;
            view.IsItemClickEnabled = !ViewModel.IsEditMode;
            SetReorderEnabled(view, ViewModel.CanReorderPlayLists);
            if (view == PlayListGridView) UpdateActivePlaylistCardActions();
            else if (view.ItemsPanelRoot is { } panel)
            {
                foreach (var child in panel.Children)
                    if (child is ListViewItem { ContentTemplateRoot: Grid row }) UpdateRowActions(row);
            }
        }

        private void UpdateViewInteraction(ListViewBase view)
        {
            // 进行中的原生拖放仍需接收输入，落下后等待事务时才冻结选择。
            view.IsEnabled = !ViewModel.IsInDetailMode &&
                !(ViewModel.IsReorderingPlayLists && ViewModel.IsPlaylistOperationInProgress);
        }

        private static void SetReorderEnabled(ListViewBase view, bool enabled)
        {
            if (view.CanDragItems == enabled && view.CanReorderItems == enabled && view.AllowDrop == enabled) return;
            view.CanDragItems = enabled;
            view.CanReorderItems = enabled;
            view.AllowDrop = enabled;
        }

        private void OnContainerContentChanging(ListViewBase sender, ContainerContentChangingEventArgs args)
        {
            if (sender != _activeView) return;
            if (args.ItemContainer.ContentTemplateRoot is not PlaylistOverviewItem item)
            {
                if (sender == PlayListListView && !args.InRecycleQueue && args.Phase == 0)
                    args.RegisterUpdateCallback(OnContainerContentChanging);
                return;
            }
            if (args.InRecycleQueue)
            {
                if (ReferenceEquals(item, _playlistMenuCard)) CloseMenu();
                return;
            }
            item.CancelRetirement();
            if (sender == PlayListListView) UpdateRowActions(item);
        }

        private void UpdateRowActions(Grid row)
        {
            if (row.FindName("RowActions") is StackPanel actions)
                actions.Visibility = ViewModel.IsEditMode ? Visibility.Collapsed : Visibility.Visible;
            if (row.FindName("DragHint") is FontIcon hint)
                hint.Visibility = MoveActionVisibility(ViewModel.IsEditMode, ViewModel.IsCustomSort);
        }

        private void OnSelectionChanged(object sender, SelectionChangedEventArgs args)
        {
            if (_restoringSelection || !ViewModel.IsEditMode || ViewModel.IsReorderingPlayLists ||
                _activeView is not { } view || !ReferenceEquals(sender, view)) return;
            var selected = new List<PlayList>(view.SelectedItems.Count);
            foreach (var item in view.SelectedItems)
                if (item is PlayList playlist) selected.Add(playlist);
            ViewModel.SetSelectedPlayLists(selected);
        }

        private void RestoreSelection()
        {
            if (!ViewModel.IsEditMode || ViewModel.IsReorderingPlayLists || _activeView is not { } view ||
                view.SelectionMode == ListViewSelectionMode.None || ViewModel.DisplayedPlayLists is not { } items ||
                !ReferenceEquals(view.ItemsSource, items)) return;
            _restoringSelection = true;
            try
            {
                ClearSelection(view);
                if (ViewModel.SelectedPlayLists.Count == 0) return;
                var ids = new HashSet<int>();
                foreach (var selected in ViewModel.SelectedPlayLists) ids.Add(selected.Id);
                if (ids.Count == items.Count) view.SelectAll();
                else
                {
                    foreach (var item in items)
                        if (ids.Contains(item.Id)) view.SelectedItems.Add(item);
                }
            }
            finally { _restoringSelection = false; }
        }

        private void ResetPlaylistCardActions(Grid grid)
        {
            if (ReferenceEquals(grid, _focusedPlaylistCard)) _focusedPlaylistCard = null;
            if (ReferenceEquals(grid, _playlistMenuCard)) CloseMenu();
            SetPlaylistCardActions(grid, false, animate: false);
            if (grid.FindName("CardContent") is Grid content) _hover.Motion.ResetCard(content);
        }

        private void OnGridFocusChanged(object sender, RoutedEventArgs e) => UpdateFocusedPlaylistCard();

        private void UpdateFocusedPlaylistCard()
        {
            var card = GetFocusedPlaylistCard();
            if (ReferenceEquals(card, _focusedPlaylistCard)) return;

            var previous = _focusedPlaylistCard;
            _focusedPlaylistCard = card;
            if (previous is not null) UpdatePlaylistCardActions(previous);
            if (card is not null) UpdatePlaylistCardActions(card);
        }

        private Grid? GetFocusedPlaylistCard()
        {
            if (XamlRoot is not { } root || FocusManager.GetFocusedElement(root) is not Control
                { FocusState: FocusState.Keyboard or FocusState.Programmatic } focus) return null;

            return FindPlaylistContainer(focus)?.ContentTemplateRoot as Grid;
        }

        private SelectorItem? FindPlaylistContainer(DependencyObject? element)
        {
            if (_activeView is null) return null;
            for (; element is not null; element = VisualTreeHelper.GetParent(element))
            {
                if (element is SelectorItem item && ReferenceEquals(ItemsControl.ItemsControlFromItemContainer(item), _activeView))
                    return item;
            }
            return null;
        }

        private void OnPlaylistActionsOpening(object sender, object args)
        {
            if (sender is not MenuFlyout menu) return;
            if (!ViewModel.CanChangePlaylistMode ||
                FindPlaylistContainer(menu.Target) is not { Content: PlayList playlist, ContentTemplateRoot: Grid card })
            {
                menu.Hide();
                return;
            }
            _openMenu = menu;
            _menuPlaylist = playlist;
            _playlistMenuCard = card;
            if (_activeView == PlayListGridView) UpdatePlaylistCardActions(card);
        }

        private void OnPlaylistActionsClosed(object sender, object args)
        {
            if (ReferenceEquals(sender, _openMenu)) ResetMenu();
        }

        private void CloseMenu()
        {
            if (_openMenu is not { } menu) return;
            ResetMenu();
            menu.Hide();
        }

        private void ResetMenu()
        {
            var card = _playlistMenuCard;
            _playlistMenuCard = null;
            _openMenu = null;
            _menuPlaylist = null;
            if (card is not null && _activeView != PlayListListView) UpdatePlaylistCardActions(card);
        }

        private void UpdateActivePlaylistCardActions()
        {
            var hovered = _hover.Card;
            if (hovered is not null) UpdatePlaylistCardActions(hovered);
            if (_focusedPlaylistCard is { } focused && !ReferenceEquals(focused, hovered))
                UpdatePlaylistCardActions(focused);
            if (_playlistMenuCard is { } menuCard && !ReferenceEquals(menuCard, _focusedPlaylistCard) && !ReferenceEquals(menuCard, hovered))
                UpdatePlaylistCardActions(menuCard);
        }

        private void UpdatePlaylistCardActions(Grid grid)
        {
            bool show = _activeView == PlayListGridView && grid.IsLoaded && !ViewModel.IsEditMode && !ViewModel.IsInDetailMode &&
                (ReferenceEquals(grid, _hover.Card) || ReferenceEquals(grid, _focusedPlaylistCard) || ReferenceEquals(grid, _playlistMenuCard));
            SetPlaylistCardActions(grid, show, !ViewModel.IsInDetailMode && !ViewModel.IsEditMode);
        }

        private void SetPlaylistCardActions(Grid grid, bool show, bool animate = false)
        {
            if (grid.FindName("ActionOverlay") is not Grid overlay || overlay.IsHitTestVisible == show ||
                grid.FindName("CardContent") is not Grid content ||
                grid.FindName("PlayBtn") is not Button playButton || grid.FindName("MoreBtn") is not Button moreButton) return;

            overlay.IsHitTestVisible = show;
            _hover.Motion.SetActions(content, overlay, null, show, animate);
            SetPlaylistCardButtonActive(playButton, show);
            SetPlaylistCardButtonActive(moreButton, show);
        }

        private static void SetPlaylistCardButtonActive(Button button, bool active)
        {
            button.IsTabStop = active;
            AutomationProperties.SetAccessibilityView(button, active ? AccessibilityView.Control : AccessibilityView.Raw);
        }

        private void OnItemClick(object sender, ItemClickEventArgs e)
        {
            if (!ReferenceEquals(sender, _activeView) || e.ClickedItem is not PlayList playlist ||
                !ViewModel.CanChangePlaylistMode || DetailView.ViewModel.IsClosingForTransition) return;
            bool animate = _coverAnimation.Prepare(FindCover(playlist));
            SetEntryTransitions();
            ViewModel.EnterPlayList(playlist);
            if (animate && ViewModel.IsInDetailMode) WaitForDetailHeader();
            else _coverAnimation.Cancel();
        }

        private Border? FindCover(PlayList playlist)
        {
            if (_activeView?.ContainerFromItem(playlist) is not SelectorItem
                { ContentTemplateRoot: Grid root, Content: PlayList item } || item.Id != playlist.Id) return null;
            return root.FindName("CoverBorder") as Border;
        }

        private void WaitForDetailHeader()
        {
            if (_waitingForDetailHeader) return;
            _waitingForDetailHeader = true;
            CompositionTarget.Rendering += OnDetailHeaderRendering;
        }

        private void OnDetailHeaderRendering(object? sender, object args)
        {
            CompositionTarget.Rendering -= OnDetailHeaderRendering;
            _waitingForDetailHeader = false;
            if (_isCurrent && IsLoaded && ViewModel.IsInDetailMode)
                _coverAnimation.StartNow(DetailView.DetailCoverBorder);
            else
                _coverAnimation.Cancel();
        }

        private void CancelDetailHeaderWait()
        {
            if (!_waitingForDetailHeader) return;
            CompositionTarget.Rendering -= OnDetailHeaderRendering;
            _waitingForDetailHeader = false;
        }

        private void OnRightTapped(object sender, RightTappedRoutedEventArgs e) => e.Handled = true;

        public void CollapseDetail()
        {
            if (!ViewModel.IsInDetailMode) return;
            bool headerPending = _waitingForDetailHeader;
            CancelDetailHeaderWait();
            int? id = ViewModel.AppViewModel.CurrentPlayList?.Id;
            var selected = FindPlaylist(id);
            bool animate = !headerPending && selected is not null && FindCover(selected) is not null &&
                _coverAnimation.Prepare(DetailView.DetailCoverBorder);
            if (!animate) _coverAnimation.Cancel();
            SetExitTransitions();
            DetailView.ViewModel.IsClosingForTransition = animate;
            ViewModel.AppViewModel.CurrentPlayList = null;
            ViewModel.IsInDetailMode = false;
            if (selected is not null) _activeView?.ScrollIntoView(selected);
            // 延迟启动时模板可能已复用，重新按 ID 找容器，不持有旧封面。
            if (animate) _coverAnimation.StartDeferred(
                () => FindPlaylist(id) is { } target ? FindCover(target) : null, FinishCoverTransition);
        }

        private void FinishCoverTransition()
        {
            DetailView.ViewModel.IsClosingForTransition = false;
            DetailView.ViewModel.RefreshFromAppState();
        }

        public void RefreshDetailView() { }

        private void SetEntryTransitions()
        {
            DetailView.OpacityTransition = TransitionCache.Slow;
            PlayListGrid.OpacityTransition = TransitionCache.Fast;
        }

        private void SetExitTransitions()
        {
            DetailView.OpacityTransition = TransitionCache.Fast;
            PlayListGrid.OpacityTransition = TransitionCache.Slow;
        }

        private async void PlayPlayList_Click(object sender, RoutedEventArgs e)
        {
            if (FindPlaylistContainer(sender as DependencyObject)?.Content is not PlayList playlist) return;
            try
            {
                await ViewModel.PlayPlayList(playlist);
            }
            catch (Exception ex)
            {
                ReportPlaylistOperationError(ex, "播放歌单失败");
            }
        }

        private void EditModeButton_Click(object sender, RoutedEventArgs e)
        {
            ViewModel.SetEditMode(!ViewModel.IsEditMode);
        }

        private void SelectAllPlayListsButton_Click(object sender, RoutedEventArgs e)
        {
            if (!ViewModel.CanSelectAllPlayLists || _activeView is not { } view ||
                ViewModel.DisplayedPlayLists is not { } items) return;
            _restoringSelection = true;
            try { view.SelectAll(); }
            finally { _restoringSelection = false; }
            ViewModel.SetSelectedPlayLists(items);
        }

        private async void DeleteSelectedPlayListsButton_Click(object sender, RoutedEventArgs e)
        {
            if (!ViewModel.CanDeleteSelectedPlayLists) return;
            int visit = _visit;
            var ids = new int[ViewModel.SelectedPlayLists.Count];
            for (int i = 0; i < ids.Length; i++) ids[i] = ViewModel.SelectedPlayLists[i].Id;
            if (!await DialogHelper.ShowConfirmAsync(XamlRoot, "AreUSureDeletePlayLists") || visit != _visit) return;
            try
            {
                await ViewModel.DeleteSelectedPlayListsAsync(ids);
            }
            catch (Exception ex)
            {
                ReportPlaylistOperationError(ex, "批量删除播放列表失败");
            }
        }

        private async void MovePlayList_Click(object sender, RoutedEventArgs e)
        {
            int visit = _visit;
            try
            {
                await ViewModel.MoveSelectedPlayListAsync(ReferenceEquals(sender, MovePlayListUpButton) ? -1 : 1);
                if (visit == _visit && ViewModel.SelectedPlayLists.Count == 1)
                    _activeView?.ScrollIntoView(ViewModel.SelectedPlayLists[0]);
            }
            catch (Exception ex)
            {
                ReportPlaylistOperationError(ex, "移动播放列表失败");
            }
        }

        private void OnDragItemsStarting(object sender, DragItemsStartingEventArgs args)
        {
            if (!ReferenceEquals(sender, _activeView) || _dragToken != 0 || args.Cancel)
            {
                args.Cancel = true;
                return;
            }
            _dragToken = ViewModel.BeginPlayListReorder();
            args.Cancel = _dragToken == 0;
        }

        private async void OnDragItemsCompleted(ListViewBase sender, DragItemsCompletedEventArgs args)
        {
            if (!ReferenceEquals(sender, _activeView) || _dragToken == 0) return;
            long token = _dragToken;
            _dragToken = 0;
            try
            {
                await ViewModel.CompletePlayListReorderAsync(token, args.DropResult == DataPackageOperation.Move);
            }
            catch (Exception ex)
            {
                ViewModel.CancelPlayListReorder(token);
                ReportPlaylistOperationError(ex, "保存播放列表排序失败");
            }
        }

        private void ReportPlaylistOperationError(Exception exception, string operation)
        {
            App.GetLogger<PlayListPage>().LogError(exception, operation);
            if (!ViewModel.AppViewModel.CanPublishState) return;
            ViewModel.AppViewModel.InfoBarTitle = ToolUtils.GetString("Error");
            ViewModel.AppViewModel.InfoBarMessage = exception.Message;
            ViewModel.AppViewModel.InfoBarIsOpen = true;
        }

        private async void RemovePlayListButton_Click(object sender, RoutedEventArgs e)
        {
            if (_menuPlaylist is not { } playList || !ViewModel.CanChangePlaylistMode) return;
            int visit = _visit;
            if (await DialogHelper.ShowConfirmAsync(XamlRoot, "AreUSureDeletePlayList") && visit == _visit)
            {
                try
                {
                    await ViewModel.RemovePlayList(playList);
                }
                catch (Exception ex)
                {
                    ReportPlaylistOperationError(ex, "删除播放列表失败");
                }
            }
        }

        private async void EditPlayListNameButton_Click(object sender, RoutedEventArgs e)
        {
            if (_menuPlaylist is not { } playList || !ViewModel.CanChangePlaylistMode) return;
            try
            {
                var root = XamlRoot;
                await ViewModel.AppViewModel.EditPlayListName(playList, () =>
                    DialogHelper.ShowInputAsync(root, "ModifyPlaylist", playList.Name));
            }
            catch (Exception ex)
            {
                ReportPlaylistOperationError(ex, "重命名播放列表失败");
            }
        }

        private void ExportPlayList_Click(object sender, RoutedEventArgs e)
        {
            if (_menuPlaylist is { } playList && ViewModel.CanChangePlaylistMode)
            {
                _ = ViewModel.ExportPlayList(playList);
            }
        }

        private async void AddPlayList_Click(object sender, RoutedEventArgs e)
        {
            if (!ViewModel.CanAddPlayList) return;
            var mainPage = App.Services.GetRequiredService<MainPage>();
            int visit = _visit;
            var root = XamlRoot;
            var (name, importRequested) = await mainPage.AddPlayListDialog.ShowForActionAsync(root);
            if (visit != _visit || !ViewModel.CanAddPlayList) return;
            if (importRequested)
            {
                await ViewModel.ImportM3u8Async((conflict, token) =>
                    SubView.AddPlayListDialog.ConfirmM3u8UpdateAsync(root, conflict, token));
            }
            else if (name is not null)
            {
                await ViewModel.InsertPlayList(new PlayList { Name = name });
            }
        }
    }
}
