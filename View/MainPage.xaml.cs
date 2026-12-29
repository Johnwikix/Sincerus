using WinUIMusicPlayer.Controls;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using System;
using System.Threading.Tasks;
using Windows.Foundation;
using WinUIEx;
using WinUIMusicPlayer.DesktopLyrics;
using WinUIMusicPlayer.Behaviors;
using WinUIMusicPlayer.Helper;
using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.Services;
using WinUIMusicPlayer.Services.NavigationService;
using WinUIMusicPlayer.Utils;
using WinUIMusicPlayer.View.SubView;
using WinUIMusicPlayer.ViewModel;
using WinUIMusicPlayer.ViewModel.Pages;
using ZLinq;
using static WinUIMusicPlayer.Utils.ToolUtils;

// To learn more about WinUI, the WinUI project structure,
// and more about our project templates, see: http://aka.ms/winui-project-info.

namespace WinUIMusicPlayer.View
{
    /// <summary>
    /// An empty page that can be used on its own or navigated to within a Frame.
    /// </summary>
    public sealed partial class MainPage : Page
    {
        public MainViewModel ViewModel { get; }
        // 首次打开时才创建并缓存，某个对话框加载失败时也可在下次打开时重试。
        public SettingsDialog SettingsDialog { get => field ??= new SettingsDialog(ViewModel.AppViewModel); set; }
        public AddPlayListDialog AddPlayListDialog { get => field ??= new AddPlayListDialog(); set; }
        private readonly PlaybackOverlay _playingNavigation;
        private bool _isPageTransitioning;
        private readonly SearchTextComposition _searchComposition = new();

        private readonly ListViewCentering _queueCentering;
        private readonly PlaybackSelectionTracker _playbackSelection;
        internal MusicBrowsePage? CurrentLibraryPage => MainFrame.Content as MusicBrowsePage;

        public bool IsPlayingDetailVisible => PlaybackHost.Visibility == Visibility.Visible;

        private Image? GetCurrentThumbnail()
        {
            var app = ViewModel.AppViewModel;
            // During a track change the last published hash can still belong
            // to the previous song, even though the title has already changed.
            if (!ReferenceEquals(app.PlaybackCoverMusic, app.DisplayedPlaybackMusic)) return null;
            foreach (var behavior in Microsoft.Xaml.Interactivity.Interaction.GetBehaviors(AlbumCoverPixels))
                if (behavior is FadeImageBehavior fade && fade.CanPreview(app.LyricPageBackgroundHash))
                    return AlbumCoverPixels;
            return null;
        }

        public MainPage(MainViewModel viewModel)
        {
            InitializeComponent();
            WinUIMusicPlayer.Services.UiLayoutDiagnostics.Track(this);
            WinUIMusicPlayer.Services.UiLayoutDiagnostics.TrackShell(NavigationViewControl);
            ViewModel = viewModel;
            ViewModel.AttachDispatcher(DispatcherQueue);
            ViewModel.OnlineSourcesVisibilityChanged += OnOnlineSourcesVisibilityChanged;
            DataContext = this;
            var input = new PlaybackBarInput(viewModel);
            input.Attach(ProgressSlider, VolumeButton, VolumeSlider);
            _playingNavigation = new PlaybackOverlay(PlaybackContent,
                () => new PlayingDetailControl(App.Services.GetRequiredService<PlayingDetailViewModel>(), input, OpenQueue, PlaybackCanvasHost),
                App.GetLogger<PlaybackOverlay>(), BrowseSurface, AlbumCoverImageGrid, GetCurrentThumbnail, PlaybackHost);
            MainFrame.CreatePage = CreateBrowsePage;
            MainFrame.ReportError = static error => App.GetLogger<BrowseHost>().LogWarning(error, "浏览导航动画或清理失败");
            _detailsPresenter = new MusicDetailsPresenter(MainFrame);
            MainFrame.Navigating += _detailsPresenter.Dismiss;
            var shutdown = App.Services.GetRequiredService<ShutdownCoordinator>();
            shutdown.RegisterCleanup(() => ViewModel.OnlineSourcesVisibilityChanged -= OnOnlineSourcesVisibilityChanged);
            shutdown.RegisterCleanup(MainFrame.Shutdown);
            shutdown.RegisterCleanup(_detailsPresenter.Dispose);
            shutdown.RegisterCleanup(() =>
            {
                try { _playingNavigation.Dispose(); }
                finally
                {
                    if (PlaybackCanvasHost.Child is Microsoft.Graphics.Canvas.UI.Xaml.CanvasAnimatedControl canvas)
                    {
                        PlaybackCanvasHost.Child = null;
                        canvas.RemoveFromVisualTree();
                    }
                }
            });
            _queueCentering = new ListViewCentering(CurrentPlayListView);
            _playbackSelection = new PlaybackSelectionTracker(CurrentPlayListView, ViewModel.AppViewModel, queue: true);
            Loaded += MainPage_Loaded;
            Loaded += (_, _) => UpdateNavigationChrome();
            Unloaded += MainPage_Unloaded;
            PlaybackBarLayout.OverflowChanged += mask => MainPlaybackMoreButton.OverflowMask = mask;
            PlaybackBarLayout.CompactModeChanged += compact =>
            {
                var textMargin = compact ? new Thickness(8, 0, 4, 0) : new Thickness(10, 0, 10, 0);
                MusicTitleScroll.Margin = textMargin;
                MusicAlbumButton.Margin = textMargin;
                MusicAuthorButton.Margin = textMargin;
                MusicInfoRow.Margin = new Thickness(compact ? 9 : 12, 0, 0, 0);
                MusicInfoTextBlock.Margin = new Thickness(0, 0, compact ? 6 : 10, 0);
            };
            MainPlaybackMoreButton.PopulateOverflowItems = (mask, items) =>
                PlaybackBarOverflowMenuBuilder.Populate(
                    mask,
                    items,
                    ViewModel.AppViewModel,
                    ViewModel.MusicBrowseVM.PlayModeChangedCommand,
                    () => ViewModel.DesktopLyrics.IsEnabled = !ViewModel.DesktopLyrics.IsEnabled,
                    () => ViewModel.DesktopLyrics.IsEnabled,
                    openQueue: null,
                    openSettings: null,
                    openLyricsOffset: null);
        }

        private void DesktopLyricsButton_Click(object sender, RoutedEventArgs e)
        {
            ViewModel.DesktopLyrics.IsEnabled = !ViewModel.DesktopLyrics.IsEnabled;
        }

        private void AppTitleBar_PointerEntered(object sender, PointerRoutedEventArgs e)
        {
            if (!ViewModel.AppViewModel.IsPlayingDetailVisible) return;
            ViewModel.AppViewModel.IsPointerOverTitleBar = true;
        }

        private void AppTitleBar_PointerExited(object sender, PointerRoutedEventArgs e)
        {
            if (!ViewModel.AppViewModel.IsPlayingDetailVisible) return;
            ViewModel.AppViewModel.IsPointerOverTitleBar = false;
        }

        private void MinimizeButton_Click(object sender, RoutedEventArgs e)
        {
            App.MainWindow?.Minimize();
        }

        private void MaximizeButton_Click(object sender, RoutedEventArgs e)
        {
            var window = App.MainWindow;
            if (window?.AppWindow.Presenter is OverlappedPresenter overlapped)
            {
                if (overlapped.State == OverlappedPresenterState.Maximized)
                    window.Restore();
                else
                    window.Maximize();
            }
            ViewModel.AppViewModel.UpdateMaximizeState();
        }

        private void FullscreenTitleBarButton_Click(object sender, RoutedEventArgs e)
        {
            ViewModel.AppViewModel.ToggleFullScreen();
        }

        private void CloseTitleBarButton_Click(object sender, RoutedEventArgs e)
        {
            if (App.MainWindow is null) return;
            if (AppSettings.IsRunningBackend)
            {
                App.MainWindow.Hide();
            }
            else
            {
                _ = App.Current_Exit();
            }
        }

        // 仅云端曲目需要让出空格式文本的位置。本地曲目仍保留原有行高。
        private Visibility MusicInfoVisibility(string? format, bool isRemote)
            => isRemote ? BindUtils.NonEmptyTextVisibility(format) : Visibility.Visible;

        // MQA 标记可以先于音频格式信息到达。
        private Thickness RemoteSourceMargin(Visibility formatVisibility, bool isMqa)
            => isMqa || formatVisibility == Visibility.Visible ? new Thickness(8, 0, 0, 0) : default;

        private static Page CreateBrowsePage(Type type)
        {
            if (type == typeof(HomePage)) return new HomePage();
            if (type == typeof(DiscoverPage)) return new DiscoverPage();
            if (type == typeof(AddFolderPage)) return new AddFolderPage();
            if (type == typeof(MusicBrowsePage)) return new MusicBrowsePage();
            if (type == typeof(FolderBrowsePage)) return new FolderBrowsePage();
            if (type == typeof(PlayListPage)) return new PlayListPage();
            if (type == typeof(StatsPage)) return new StatsPage();
            if (type == typeof(ListeningReportPage)) return new ListeningReportPage();
            if (type == typeof(SettingsPage)) return new SettingsPage();
            throw new ArgumentOutOfRangeException(nameof(type));
        }

        private void OnOnlineSourcesVisibilityChanged(bool hasOnlineSources)
        {
            if (hasOnlineSources || MainFrame.Content is not DiscoverPage) return;
            foreach (var item in NavigationViewControl.MenuItems)
            {
                if (item is NavigationViewItem navigationViewItem && navigationViewItem.Tag?.ToString() == "Home")
                {
                    NavigationViewControl.SelectedItem = navigationViewItem;
                    break;
                }
            }
            NavigateTo(typeof(HomePage));
        }

        internal void NavigateToMusicSourcesPage() => NavigateToStartupEntry("AddFolder");

        private void NavigateToStartupEntry(string entry)
        {
            foreach (var item in NavigationViewControl.MenuItems)
            {
                if (item is NavigationViewItem navigationViewItem && navigationViewItem.Tag?.ToString() == entry)
                {
                    NavigationViewControl.SelectedItem = navigationViewItem;
                    break;
                }
            }
            var pageType = entry switch
            {
                "Discover" => typeof(DiscoverPage),
                "AddFolder" => typeof(AddFolderPage),
                "MusicBrowse" => typeof(MusicBrowsePage),
                "Folders" => typeof(FolderBrowsePage),
                "PlayLists" => typeof(PlayListPage),
                "Stats" => typeof(StatsPage),
                _ => typeof(HomePage)
            };
            if (!NavigateTo(pageType))
                throw new InvalidOperationException($"Navigation to {pageType.Name} failed.");
        }

        public void NavigateToSettingsPage()
        {
            if (IsPlayingDetailVisible) NavigatebackToMusicBrowsePage();
            if (MainFrame.Content is not SettingsPage)
            {
                NavigationViewControl.SelectedItem = NavigationViewControl.SettingsItem;
                NavigateTo(typeof(SettingsPage));
            }
        }

        private void NavigationView_ItemInvoked(NavigationView sender, NavigationViewItemInvokedEventArgs args)
        {
            Type? targetType = null;

            if (args.IsSettingsInvoked)
            {
                targetType = typeof(SettingsPage);
            }
            else
            {
                targetType = args.InvokedItemContainer.Tag.ToString() switch
                {
                    "Home" => typeof(HomePage),
                    "Discover" => typeof(DiscoverPage),
                    "AddFolder" => typeof(AddFolderPage),
                    "MusicBrowse" => typeof(MusicBrowsePage),
                    "Folders" => typeof(FolderBrowsePage),
                    "PlayLists" => typeof(PlayListPage),
                    "Stats" => typeof(StatsPage),
                    _ => null
                };
            }

            if (targetType is not null) PrepareForBrowseNavigation();
            if (targetType == typeof(StatsPage) && MainFrame.Content is ListeningReportPage report && report.CanNavigateBack)
            {
                report.NavigateBack();
                return;
            }

            if (targetType is not null && MainFrame.Content?.GetType() != targetType)
            {
                NavigateTo(targetType);
            }
        }

        private void Search_GotFocus(object sender, RoutedEventArgs args) =>
            _searchComposition.Attach((AutoSuggestBox)sender, OnSearchInput);

        private void Search_TextChanged(AutoSuggestBox sender, AutoSuggestBoxTextChangedEventArgs args)
        {
            if (args.Reason == AutoSuggestionBoxTextChangeReason.UserInput && !_searchComposition.IsComposing && args.CheckCurrent())
                OnSearchInput(sender.Text);
        }

        private void OnSearchInput(string text)
        {
            if (MainFrame.Content is DiscoverPage discover)
                discover.ViewModel.UpdateSearchSuggestions(text, ViewModel.GlobalSearchSuggestions);
            else
                ViewModel.UpdateGlobalSearchSuggestions(text);
        }

        private void Search_LostFocus(object sender, RoutedEventArgs args)
        {
            _searchComposition.Detach();
            if (MainFrame.Content is DiscoverPage discover)
                discover.ViewModel.CancelPendingSuggestions(ViewModel.GlobalSearchSuggestions);
        }

        private void Search_SuggestionChosen(AutoSuggestBox sender, AutoSuggestBoxSuggestionChosenEventArgs args)
        {
            if (args.SelectedItem is GlobalSearchSuggestionItem suggestion)
                sender.Text = suggestion.QueryText;
        }

        private void Search_QuerySubmitted(AutoSuggestBox sender, AutoSuggestBoxQuerySubmittedEventArgs args)
        {
            if (_searchComposition.IsComposing) return;
            string query = (args.ChosenSuggestion is GlobalSearchSuggestionItem chosen ? chosen.QueryText : args.QueryText)?.Trim() ?? string.Empty;
            if (query.Length == 0) return;

            bool explicitOnline = args.ChosenSuggestion is GlobalSearchSuggestionItem { IsOnlineAction: true };
            if (explicitOnline || MainFrame.Content is DiscoverPage ||
                (MainFrame.Content is HomePage && ViewModel.AppViewModel.SongsSource.Count == 0 && ViewModel.HasEnabledOnDemandSources))
            {
                if (ViewModel.HasEnabledOnDemandSources)
                {
                    NavigateToDiscoverPage(query);
                    return;
                }
            }

            if (MainFrame.Content is not HomePage) return;
            ViewModel.AppViewModel.State.Browse.SourceFilterId = -1;
            ViewModel.AppViewModel.SearchText = query;
            NavigateToMusicBrowsePage();
            if (MainFrame.Content is MusicBrowsePage browse) browse.SelectBarItem("song");
        }

        internal void TogglePlayingDetailPage()
        {
            // The host stays visible until dismissal finishes. Toggle the requested destination.
            if (ViewModel.AppViewModel.IsPlayingDetailVisible || _reopenPlayback)
                NavigatebackToMusicBrowsePage();
            else
                NavigateToPlayingDetailPage();
        }

        public void NavigateToPlayingDetailPage()
        {
            if (!ViewModel.AppViewModel.CanPublishState) return;
            if (_isPageTransitioning)
            {
                // The tray can request playback while the outgoing page still owns the host.
                if (!_playingNavigation.IsPreparingShow)
                {
                    ClearPendingNavigation();
                    _reopenPlayback = true;
                }
                return;
            }
            if (IsPlayingDetailVisible) return;
            _isPageTransitioning = true;
            CloseQueue();
            var app = ViewModel.AppViewModel;
            app.IsPointerOverTitleBar = false;
            app.IsPlayingDetailVisible = true;
            _playingNavigation.Show(400, onCompleted: OnShowCompleted,
                onRevealing: () => NavigationViewControl.Visibility = Visibility.Collapsed,
                onEntranceStarted: app.ResumeBrowsePublication, onPreparingHdr: app.PauseBrowsePublication);

            void OnShowCompleted()
            {
                app.ResumeBrowsePublication();
                if (!IsPlayingDetailVisible)
                {
                    NavigationViewControl.Visibility = Visibility.Visible;
                    app.IsPlayingDetailVisible = false;
                    app.IsPointerOverTitleBar = true;
                }
                FinishPlaybackNavigation();
            }
        }

        private void FinishPlaybackNavigation()
        {
            _isPageTransitioning = false;
            if (!IsLoaded || !ViewModel.AppViewModel.CanPublishState)
            {
                ClearPendingNavigation();
                return;
            }
            if (_reopenPlayback)
            {
                _reopenPlayback = false;
                NavigateToPlayingDetailPage();
            }
            else OpenPendingDetails();
        }

        private void CloseQueue()
        {
            if (!CurrentPlayListTeachingTip.IsOpen && CurrentPlayListTeachingTip.Target is null) return;
            CurrentPlayListTeachingTip.IsOpen = false;
            CurrentPlayListTeachingTip.Target = null;
            _queueCentering.Cancel();
            ViewModel.AppViewModel.State.Queue.EndReorder(CurrentPlayListView);
        }

        public void NavigatebackToMusicBrowsePage()
        {
            CloseQueue();
            _reopenPlayback = false;
            bool cancellingEntrance = _playingNavigation.IsPreparingShow;
            if ((_isPageTransitioning && !cancellingEntrance) || !IsPlayingDetailVisible) return;
            _isPageTransitioning = true;
            NavigationViewControl.Visibility = Visibility.Visible;
            ViewModel.AppViewModel.IsPlayingDetailVisible = false;
            ViewModel.AppViewModel.IsPointerOverTitleBar = true;
            _playingNavigation.Dismiss(280, onCompleted: cancellingEntrance ? null : FinishPlaybackNavigation);
        }

        public void HandleBackNavigation()
        {
            if (IsPlayingDetailVisible)
            {
                if (_isPageTransitioning) ClearPendingNavigation();
                NavigatebackToMusicBrowsePage();
                return;
            }
            if (_detailsPresenter.IsOpen)
            {
                CloseMusicDetails();
                return;
            }
            if (MainFrame.Content is ListeningReportPage reportPage)
            {
                if (reportPage.CanNavigateBack) reportPage.NavigateBack();
                return;
            }
            if (MainFrame.Content is DiscoverPage discoverPage && discoverPage.ViewModel.IsInDetailMode)
            {
                discoverPage.ViewModel.CloseDetail();
                return;
            }
            if (MainFrame.Content is HomePage homePage && homePage.ViewModel.IsInDetailMode)
            {
                homePage.CollapseDetail();
                return;
            }
            if (MainFrame.Content is PlayListPage playListPage && playListPage.ViewModel.IsInDetailMode)
            {
                playListPage.CollapseDetail();
                return;
            }
            // 返回键/全局热键在任意主页面都会进入这里；只让当前曲库页处理，
            // 避免单例 ViewModel 保留的详情状态影响其他主页面。
            if (MainFrame.Content is MusicBrowsePage)
            {
                App.Services.GetRequiredService<MusicBrowseViewModel>().BackButton();
            }
        }

        private void NavigationViewControl_BackRequested(NavigationView sender, NavigationViewBackRequestedEventArgs args)
        {
            HandleBackNavigation();
        }

        private void CurrentPlayListView_DoubleTapped(object sender, DoubleTappedRoutedEventArgs e)
        {
            if (ListViewInteraction.IsAction(e.OriginalSource as DependencyObject, CurrentPlayListView)) return;
            int index = ListViewInteraction.IndexFromSource(e.OriginalSource as DependencyObject, CurrentPlayListView);
            if (index < 0 || index >= CurrentPlayListView.Items.Count) return;
            e.Handled = true;
            _ = App.Services.GetRequiredService<PlaybackCoordinator>().PlayAtAsync(index);
        }

        private void CurrentPlayListView_DragItemsStarting(object sender, DragItemsStartingEventArgs args)
            => ViewModel.AppViewModel.State.Queue.BeginReorder(CurrentPlayListView);

        private void CurrentPlayListView_DragItemsCompleted(ListViewBase sender, DragItemsCompletedEventArgs args)
            => ViewModel.AppViewModel.State.Queue.EndReorder(CurrentPlayListView);

        private void AutoScrollHover_PointerEntered(object sender, PointerRoutedEventArgs e)
        {
            if (sender is AutoScrollView autoScrollView)
            {
                autoScrollView.IsPlaying = true;
            }
        }

        private void AutoScrollHover_PointerCanceled(object sender, PointerRoutedEventArgs e)
        {
            if (sender is AutoScrollView autoScrollView)
            {
                autoScrollView.IsPlaying = false;
            }
        }

        private void AutoScrollHover_PointerExited(object sender, PointerRoutedEventArgs e)
        {
            if (sender is AutoScrollView autoScrollView)
            {
                autoScrollView.IsPlaying = false;
            }
        }

        private void CurrentPlayListButton_Click(object sender, RoutedEventArgs e) => OpenQueue(CurrentPlayListButton);

        private void OpenQueue(Button target)
        {
            CurrentPlayListTeachingTip.Target = target;
            CurrentPlayListTeachingTip.IsOpen = true;
        }

        private void CurrentPlayListTeachingTipCloseButton_Click(object sender, RoutedEventArgs e)
        {
            CurrentPlayListTeachingTip.IsOpen = false;
        }

        private async void LocateCurrentTrackButton_Click(object sender, RoutedEventArgs e)
        {
            if (!CurrentPlayListTeachingTip.IsOpen) return;
            int index = ViewModel.LocateCurrentTrack();
            if (index < 0 || index >= CurrentPlayListView.Items.Count) return;
            CurrentPlayListView.SelectedIndex = index;
            await _queueCentering.LocateIndexAsync(index);
        }

        private void CurrentPlayListTeachingTip_Closed(TeachingTip sender, TeachingTipClosedEventArgs args)
        {
            CurrentPlayListTeachingTip.Target = null;
            // 弹层可能在拖拽未完成时关闭，提交兜底避免队列一直冻结在重排中。
            ViewModel.AppViewModel.State.Queue.EndReorder(CurrentPlayListView);
            _queueCentering.Cancel();
        }

        private void CancelPlayingDetailButton_Click(object sender, RoutedEventArgs e)
        {
            NavigatebackToMusicBrowsePage();
        }

        private void TitleBarBackButton_Click(object sender, RoutedEventArgs e) => HandleBackNavigation();

        private void TitleBarPaneToggleButton_Click(object sender, RoutedEventArgs e) => NavigationViewControl.IsPaneOpen = !NavigationViewControl.IsPaneOpen;

        private void NavigationViewControl_DisplayModeChanged(NavigationView sender, NavigationViewDisplayModeChangedEventArgs args)
            => UpdateNavigationChrome();

        private void UpdateNavigationChrome()
        {
            bool isMinimal = NavigationViewControl.DisplayMode == NavigationViewDisplayMode.Minimal;
            NavigationViewControl.IsPaneToggleButtonVisible = !isMinimal;
            TitleBarPaneToggleButton.Visibility = isMinimal ? Visibility.Visible : Visibility.Collapsed;
            UpdateTitleBarDragRectangle();
        }
    }
}
