#nullable enable
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using Microsoft.UI.Dispatching;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.Services;
using WinUIMusicPlayer.Services.Online;
using WinUIMusicPlayer.Services.RemoteSources;
using WinUIMusicPlayer.Services.WebDav;
using WinUIMusicPlayer.Utils;

namespace WinUIMusicPlayer.ViewModel.Pages;

/// <summary>The shell and native templates share this single discovery context.</summary>
public sealed partial class DiscoverViewModel : ObservableObject
{
    private readonly OnlineDiscoveryService _discovery;
    private readonly AppViewModel _app;
    private readonly DiscoverDataSession _session;
    private readonly DiscoverNavigator _navigator = new();
    private readonly DiscoverPresenter _presenter;
    private readonly DiscoverActions _actions;
    private readonly ILogger<DiscoverViewModel> _logger;
    private readonly MusicActionUiService? _musicActions;
    private CancellationTokenSource? _picker;
    public IAsyncRelayCommand<DiscoverItemViewModel> DownloadCommand { get; }
    public IAsyncRelayCommand<DiscoverItemViewModel> AddToPlaylistCommand { get; }

    private DispatcherQueue? _dispatcher;
    private CancellationTokenSource? _operationCts;
    private CancellationTokenSource? _loadMoreCts;
    private bool _started, _active, _stopped;
    private bool _sourcesLoaded;
    private bool _sourcesDirty = true;
    private long _pinsReloadSeq;
    private bool _suppressSelectionReload;
    private long _ticket;
    private long _catalogSequence;
    private (string? Search, EntityNavigation? Entity) _pendingNavigation;
    private string? _nextCursor;
    private bool _pinsDirty;
    private bool _interrupted;
    private bool _retryAppend;
    private bool _suppressQualitySync;
    private DateTimeOffset _loadedAt;
    private readonly HashSet<string> _pinnedKeys = new(StringComparer.Ordinal);

    public ObservableCollection<DiscoverSourceOption> SourceOptions { get; } = [];
    public ObservableCollection<DiscoverScopeOption> ScopeOptions { get; } = [];
    public IReadOnlyList<DiscoverQualityOption> QualityOptions { get; }

    public DiscoverQualityOption? SelectedQuality
    {
        get;
        set
        {
            if (!SetProperty(ref field, value) || value is null || _suppressQualitySync) return;
            _app.State.Preferences.OnlinePlaybackQuality = value.Value;
        }
    }
    public bool HasMultipleScopes => ScopeOptions.Count > 1;
    public bool ShowSearchScopes => HasMultipleScopes && IsInSearchMode && !string.IsNullOrWhiteSpace(SearchQuery);
    public bool CanSearch => ScopeOptions.Count > 0;
    public bool NeedsSearchSource => SelectedSource is not null && ScopeOptions.Count == 0;
    public string SearchSourceHint => ToolUtils.GetString(SelectedSource?.Source is null
        ? "DiscoverChooseSearchSource" : "DiscoverBrowseOnly");
    public ObservableCollection<DiscoverPinnedRadioViewModel> PinnedStations { get; } = [];
    public ObservableCollection<DiscoverSectionViewModel> BrowseSections => _presenter.Sections;
    public ObservableCollection<DiscoverSearchGroupViewModel> SearchGroups => _presenter.Groups;
    public ObservableCollection<DiscoverItemViewModel> DetailTracks => _presenter.Tracks;

    public DiscoverSourceOption? SelectedSource
    {
        get;
        set
        {
            if (!SetProperty(ref field, value) || _suppressSelectionReload) return;
            if (value is not null) SelectSource(value);
        }
    }

    public DiscoverScopeOption? SelectedScope
    {
        get;
        set
        {
            if (!SetProperty(ref field, value) || _suppressSelectionReload) return;
            ClearSuggestions();
            if (value is null) return;
            if (IsInSearchMode && _navigator.Current is { Query.Length: > 0 } frame)
                _ = SubmitAsync(frame.Query);
            else if (_navigator.Current is { Route: DiscoverRoute.Home } home)
                home.Scope = value.Kind;
        }
    }

    public string SearchQuery
    {
        get;
        set
        {
            bool wasVisible = ShowSearchScopes;
            if (!SetProperty(ref field, value ?? "")) return;
            if (wasVisible != ShowSearchScopes) OnPropertyChanged(nameof(ShowSearchScopes));
            if (!_suppressSelectionReload && string.IsNullOrWhiteSpace(field) && IsInSearchMode)
                _ = ShowHomeAsync("", DiscoverEntry.Back);
        }
    } = "";

    public bool IsLoading
    {
        get;
        private set
        {
            if (SetProperty(ref field, value)) NotifyContentState();
        }
    }
    public bool IsLoadingMore { get; private set => SetProperty(ref field, value); }
    public bool HasSources
    {
        get;
        private set
        {
            if (SetProperty(ref field, value))
            {
                NotifyContentState();
                OnPropertyChanged(nameof(IsInBrowseMode));
            }
        }
    }
    public bool IsEmptyNoSources => _sourcesLoaded && !IsLoading && !HasSources && ErrorMessage.Length == 0;
    public bool ShowSearchStart => IsInBrowseMode && (CanSearch || NeedsSearchSource) && !IsLoading && !HasPinnedStations &&
        BrowseSections.Count == 0 && ErrorMessage.Length == 0 && (!IsLayoutActive ||
        _activeLayout!.Blocks.Any(static block => block is Services.SourcePlugins.DiscoverSearchBox { Variant: "centered" }));
    public bool ShowNoMatches => !IsLayoutActive && IsInSearchMode && !IsInDetailMode && !IsLoading && ErrorMessage.Length == 0 &&
        !HasMoreSearchResults && !SearchGroups.Any(static group => group.HasItems || group.HasError);
    public bool ShowEmptyDetail => IsInDetailMode && !IsLoading && ErrorMessage.Length == 0 &&
        DetailTracks.Count == 0 && !HasMoreDetailTracks;
    public bool HasDetailActions => DetailTracks.Any(static t => t.IsPlayable);

    private void NotifyContentState()
    {
        OnPropertyChanged(nameof(IsEmptyNoSources));
        OnPropertyChanged(nameof(ShowDefaultResults));
        OnPropertyChanged(nameof(ShowSearchStart));
        OnPropertyChanged(nameof(ShowNoMatches));
        OnPropertyChanged(nameof(ShowEmptyDetail));
    }

    public bool IsInSearchMode
    {
        get;
        private set
        {
            if (SetProperty(ref field, value))
            {
                NotifyContentState();
                OnPropertyChanged(nameof(ShowSearchScopes));
                OnPropertyChanged(nameof(IsInBrowseMode));
            }
        }
    }
    public bool IsInBrowseMode => HasSources && !IsInSearchMode && !IsInDetailMode;
    public bool IsInDetailMode
    {
        get;
        private set
        {
            if (SetProperty(ref field, value))
            {
                NotifyContentState();
                OnPropertyChanged(nameof(IsInBrowseMode));
                NotifyBack();
            }
        }
    }

    public bool HasPinnedStations => PinnedStations.Count > 0;
    public bool ShowAppendRetry => _retryAppend && _nextCursor != null && !IsLoadingMore && !IsLoading;
    public bool HasMoreSearchResults { get; private set => SetProperty(ref field, value); }
    public bool HasMoreDetailTracks { get; private set => SetProperty(ref field, value); }
    public string ErrorMessage
    {
        get;
        private set
        {
            if (SetProperty(ref field, value)) NotifyContentState();
        }
    } = "";

    public Music? DefaultDetailCover => IsLayoutActive ? null : DetailCoverMusic;
    public Music? DetailCoverMusic
    {
        get;
        private set
        {
            if (SetProperty(ref field, value)) OnPropertyChanged(nameof(DefaultDetailCover));
        }
    }
    public string DetailTitle { get; private set => SetProperty(ref field, value); } = "";
    public string DetailSubtitle { get; private set => SetProperty(ref field, value); } = "";
    public string DetailSourceName { get; private set => SetProperty(ref field, value); } = "";

    public IAsyncRelayCommand<DiscoverItemViewModel> OpenAlbumCommand { get; }
    public IRelayCommand ManageSourcesCommand { get; }
    public IAsyncRelayCommand RefreshCommand { get; }
    public IAsyncRelayCommand SearchCommand { get; }
    public IAsyncRelayCommand LoadMoreSearchCommand { get; }
    public IAsyncRelayCommand LoadMoreDetailCommand { get; }
    public IAsyncRelayCommand PlayAllDetailCommand { get; }
    public IRelayCommand QueueAllDetailNextCommand { get; }
    public IAsyncRelayCommand<DiscoverItemViewModel> PrimaryItemActionCommand { get; }
    public IRelayCommand<DiscoverItemViewModel> PlayNextItemCommand { get; }
    public IAsyncRelayCommand<DiscoverItemViewModel> ToggleFavoriteOrPinCommand { get; }
    public IAsyncRelayCommand<DiscoverSectionViewModel> OpenSectionMoreCommand { get; }
    public IAsyncRelayCommand<DiscoverSearchGroupViewModel> ViewAllFromSourceCommand { get; }
    public IAsyncRelayCommand<DiscoverPinnedRadioViewModel> PlayPinnedRadioCommand { get; }
    public IAsyncRelayCommand<DiscoverPinnedRadioViewModel> UnpinRadioCommand { get; }

    public DiscoverViewModel(
        OnlineDiscoveryService discovery,
        AppViewModel app,
        PlaybackCoordinator playback,
        ILogger<DiscoverViewModel> logger,
        LibraryNavigationService navigation,
        MusicActionUiService? musicActions = null,
        DiscoverLayoutSettings? layoutSettings = null)
    {
        LayoutSettings = layoutSettings ?? DiscoverLayoutSettings.Default;
        ToggleLayoutCommand = new RelayCommand(ToggleLayout, () => CanUseLayout);
        DisableLayoutsCommand = new RelayCommand(() => LayoutSettings.SetGlobal(false));
        _musicActions = musicActions;
        DownloadCommand = new AsyncRelayCommand<DiscoverItemViewModel>(DownloadAsync, item => item?.CanDownload == true);
        AddToPlaylistCommand = new AsyncRelayCommand<DiscoverItemViewModel>(AddToPlaylistAsync, _ => _musicActions?.WritesEnabled == true);
        _discovery = discovery;
        _app = app;
        QualityOptions =
        [
            new(OnlineAudioQuality.Auto, ToolUtils.GetString("DiscoverQualityAuto")),
            new(OnlineAudioQuality.Flac24Bit, "FLAC 24-bit"),
            new(OnlineAudioQuality.Flac, "FLAC"),
            new(OnlineAudioQuality.Mp3320k, "320 kbps"),
            new(OnlineAudioQuality.Mp3128k, "128 kbps")
        ];
        SyncSelectedQuality();
        _session = new DiscoverDataSession(discovery);
        _actions = new DiscoverActions(app, playback, musicActions);
        _logger = logger;

        ManageSourcesCommand = new RelayCommand(navigation.ShowMusicSources);
        RefreshCommand = new AsyncRelayCommand(RefreshActiveViewAsync);
        SearchCommand = new AsyncRelayCommand(() => SubmitAsync(SearchQuery.Trim()), AsyncRelayCommandOptions.AllowConcurrentExecutions);
        LoadMoreSearchCommand = new AsyncRelayCommand(LoadMoreSearchAsync, () => HasMoreSearchResults && !IsLoading && !IsLoadingMore);
        LoadMoreDetailCommand = new AsyncRelayCommand(LoadMoreDetailAsync, () => HasMoreDetailTracks && !IsLoading && !IsLoadingMore);
        PlayAllDetailCommand = new AsyncRelayCommand(PlayAllDetailAsync, () => DetailTracks.Any(static t => t.IsPlayable) && _app.CanStartPlayback);
        QueueAllDetailNextCommand = new RelayCommand(QueueAllDetailNext, () => DetailTracks.Any(static t => t.IsPlayable));
        PrimaryItemActionCommand = new AsyncRelayCommand<DiscoverItemViewModel>(HandlePrimaryItemActionAsync, AsyncRelayCommandOptions.AllowConcurrentExecutions);
        PlayNextItemCommand = new RelayCommand<DiscoverItemViewModel>(PlayNextItem);
        ToggleFavoriteOrPinCommand = new AsyncRelayCommand<DiscoverItemViewModel>(ToggleFavoriteOrPinAsync,
            _ => _musicActions?.WritesEnabled == true, AsyncRelayCommandOptions.AllowConcurrentExecutions);
        OpenSectionMoreCommand = new AsyncRelayCommand<DiscoverSectionViewModel>(OpenSectionMoreAsync);
        ViewAllFromSourceCommand = new AsyncRelayCommand<DiscoverSearchGroupViewModel>(ViewAllFromSourceAsync);
        PlayPinnedRadioCommand = new AsyncRelayCommand<DiscoverPinnedRadioViewModel>(PlayPinnedRadioAsync, AsyncRelayCommandOptions.AllowConcurrentExecutions);
        UnpinRadioCommand = new AsyncRelayCommand<DiscoverPinnedRadioViewModel>(UnpinRadioAsync,
            _ => _musicActions?.WritesEnabled == true, AsyncRelayCommandOptions.AllowConcurrentExecutions);
        OpenAlbumCommand = new AsyncRelayCommand<DiscoverItemViewModel>(OpenAlbumAsync);
        _presenter = new DiscoverPresenter(PrimaryItemActionCommand, PlayNextItemCommand, ToggleFavoriteOrPinCommand,
            DownloadCommand, AddToPlaylistCommand, OpenAlbumCommand, musicActions?.Projection);
    }

    public void Activate(DispatcherQueue dispatcher)
    {
        if (_stopped) return;
        if (!_started && !_stopped)
        {
            _started = true;
            _dispatcher = dispatcher;
            LayoutSettings.Changed += OnLayoutSettingsChanged;
            _discovery.SourcesChanged += OnSourcesChanged;
            _discovery.PinnedRadioStationsChanged += OnPinnedStationsChanged;
            _app.PropertyChanged += OnAppPropertyChanged;
            _app.State.Preferences.PropertyChanged += OnPreferencesChanged;
            _app.State.Lifecycle.Changed += OnLifecycleChanged;
        }
        _active = true;
        SyncSelectedQuality();
        UpdateLayoutPlan();
        NotifyBack();
        NotifyDetailCommands();
        _ = InitializeOrRefreshOnActivateAsync();
    }

    public void Deactivate()
    {
        if (_active) CaptureViewport();
        _interrupted |= IsLoading || IsLoadingMore && _navigator.Current is { RestorePages: > 0 };
        _active = false;
        _pendingNavigation = default;
        _catalogSequence++;
        Interlocked.Increment(ref _pinsReloadSeq);
        _picker?.Cancel();
        ClearSuggestions();
        _app.IsBackBtnEnable = false;
        CancelPendingOperation();
    }

    public void Stop()
    {
        if (_stopped) return;
        _stopped = true;
        Deactivate();
        _session.Dispose();
        _navigator.Clear();
        if (_started)
        {
            _discovery.SourcesChanged -= OnSourcesChanged;
            _discovery.PinnedRadioStationsChanged -= OnPinnedStationsChanged;
            _app.PropertyChanged -= OnAppPropertyChanged;
            _app.State.Preferences.PropertyChanged -= OnPreferencesChanged;
            _app.State.Lifecycle.Changed -= OnLifecycleChanged;
            LayoutSettings.Changed -= OnLayoutSettingsChanged;
        }
    }

    private void OnAppPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(AppViewModel.IsPlaybackEngineReady) or nameof(AppViewModel.IsInitialized))
            NotifyDetailCommands();
    }

    private void OnPreferencesChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(State.PreferencesState.OnlinePlaybackQuality)) return;
        if (_dispatcher is { HasThreadAccess: false } queue)
            queue.TryEnqueue(SyncSelectedQuality);
        else
            SyncSelectedQuality();
    }

    private void SyncSelectedQuality()
    {
        if (_stopped) return;
        string normalized = OnlineAudioQuality.NormalizePreference(_app.State.Preferences.OnlinePlaybackQuality);
        var match = QualityOptions.FirstOrDefault(q => string.Equals(q.Value, normalized, StringComparison.OrdinalIgnoreCase))
            ?? QualityOptions[0];
        if (ReferenceEquals(SelectedQuality, match)) return;
        _suppressQualitySync = true;
        try { SelectedQuality = match; }
        finally { _suppressQualitySync = false; }
    }

    private void OnLifecycleChanged(object? sender, EventArgs e)
    {
        if (_app.State.Lifecycle.Phase == AppPhase.Stopping) Deactivate();
        else NotifyDetailCommands();
    }

    private WebDavSource? StationSource(PinnedRadioStation pin)
    {
        var option = SourceOptions.FirstOrDefault(s => s.SourceId == pin.SourceId);
        return OnlineTrackProjection.CanProjectStation(pin, option?.Source, option?.Capabilities.LiveStreams == true)
            ? option?.Source : null;
    }

    private void ApplyPinnedStations(List<PinnedRadioStation> pins)
    {
        _pinsDirty = false;
        _pinnedKeys.Clear();
        PinnedStations.Clear();
        foreach (var pin in pins)
        {
            // Keep inactive stations in storage. Only the current, authorized catalog may present them.
            if (StationSource(pin) is not { } source) continue;
            _pinnedKeys.Add(PinnedKey(pin.SourceId, pin.StationId));
            PinnedStations.Add(new DiscoverPinnedRadioViewModel(pin, source, PlayPinnedRadioCommand, UnpinRadioCommand));
        }
        OnPropertyChanged(nameof(HasPinnedStations));
        OnPropertyChanged(nameof(ShowSearchStart));
        SyncPinnedStateToVisibleCards();
    }

    private void SyncPinnedStateToVisibleCards()
    {
        foreach (var sec in BrowseSections)
            SyncList(sec.Items);
        foreach (var group in SearchGroups)
            SyncList(group.Items);
        SyncList(DetailTracks);

        void SyncList(IList<DiscoverItemViewModel> items)
        {
            for (int i = 0; i < items.Count; i++)
            {
                var item = items[i];
                if (item.IsLiveStream)
                    item.IsFavoriteOrPinned = _pinnedKeys.Contains(PinnedKey(item.Source.Id, item.Item.Id));
            }
        }
    }

    private void RebuildScopeOptions()
    {
        var caps = SelectedSource?.Capabilities ?? OnDemandCapabilities.None;
        string? prev = SelectedScope?.Kind;
        ScopeOptions.Clear();
        if (caps.SearchTracks) ScopeOptions.Add(new("track", ToolUtils.GetString("DiscoverScopeTracks")));
        if (caps.SearchArtists) ScopeOptions.Add(new("artist", ToolUtils.GetString("DiscoverScopeArtists")));
        if (caps.SearchAlbums) ScopeOptions.Add(new("album", ToolUtils.GetString("DiscoverScopeAlbums")));
        if (caps.SearchPlaylists) ScopeOptions.Add(new("playlist", ToolUtils.GetString("DiscoverScopePlaylists")));
        if (caps.LiveStreams && caps.SearchRadio) ScopeOptions.Add(new("radio", ToolUtils.GetString("DiscoverScopeRadio")));
        SelectedScope = ScopeOptions.FirstOrDefault(s => s.Kind == prev) ?? ScopeOptions.FirstOrDefault();
        OnPropertyChanged(nameof(NeedsSearchSource));
        OnPropertyChanged(nameof(SearchSourceHint));
        OnPropertyChanged(nameof(CanSearch));
        OnPropertyChanged(nameof(ShowSearchStart));
        OnPropertyChanged(nameof(HasMultipleScopes));
        OnPropertyChanged(nameof(ShowSearchScopes));
        OnPropertyChanged(nameof(ScopeOptions));
    }

    private static OnDemandCapabilities CombineCapabilities(List<OnlineSourceEntry> entries)
    {
        bool tracks = false, albums = false, artists = false, playlists = false, browse = false, live = false, resolver = false;
        bool suggest = false;
        foreach (var e in entries)
        {
            var c = e.Descriptor.Capabilities.EffectiveOnDemand;
            browse |= c.Browse;
            resolver |= c.UrlResolver;
            // 是否参与全局搜索不影响首页浏览，也不移除可单独选择的来源。
            if (!e.Source.IncludeInGlobalSearch) continue;
            tracks |= c.SearchTracks;
            albums |= c.SearchAlbums;
            artists |= c.SearchArtists;
            playlists |= c.SearchPlaylists;
            live |= c.LiveStreams && c.SearchRadio;
            suggest |= c.Suggest;
        }
        return new OnDemandCapabilities(tracks, albums, artists, playlists, browse, live, resolver, Suggest: suggest);
    }

    private void NotifyDetailCommands()
    {
        OnPropertyChanged(nameof(HasDetailActions));
        OnPropertyChanged(nameof(ShowEmptyDetail));
        LoadMoreDetailCommand.NotifyCanExecuteChanged();
        PlayAllDetailCommand.NotifyCanExecuteChanged();
        QueueAllDetailNextCommand.NotifyCanExecuteChanged();
    }

    private CancellationTokenSource ReplaceOperationCts()
    {
        CancelPendingOperation();
        var next = new CancellationTokenSource();
        _operationCts = next;
        return next;
    }

    private void ReleaseOperationCts(CancellationTokenSource cts)
    {
        if (ReferenceEquals(_operationCts, cts)) _operationCts = null;
        cts.Dispose();
    }

    private CancellationTokenSource ReplaceLoadMoreCts()
    {
        var prev = Interlocked.Exchange(ref _loadMoreCts, null);
        if (prev is not null)
        {
            try { prev.Cancel(); }
            catch (ObjectDisposedException) { }
        }
        var next = new CancellationTokenSource();
        _loadMoreCts = next;
        return next;
    }

    private void ReleaseLoadMoreCts(CancellationTokenSource cts)
    {
        if (ReferenceEquals(_loadMoreCts, cts)) _loadMoreCts = null;
        cts.Dispose();
    }

    private void CancelPendingOperation()
    {
        _session.Cancel();
        var prevOp = Interlocked.Exchange(ref _operationCts, null);
        if (prevOp is not null)
        {
            try { prevOp.Cancel(); }
            catch (ObjectDisposedException) { }
        }
        var prevMore = Interlocked.Exchange(ref _loadMoreCts, null);
        if (prevMore is not null)
        {
            try { prevMore.Cancel(); }
            catch (ObjectDisposedException) { }
        }
        IsLoading = false;
        IsLoadingMore = false;
    }

    private void OnSourcesChanged()
    {
        _dispatcher?.TryEnqueue(() =>
        {
            if (_stopped) return;
            _picker?.Cancel();
            _musicActions?.Projection.Invalidate();
            _sourcesDirty = true;
            _failedLayouts.Clear();
            _session.Clear();
            if (_navigator.Current?.ExpectedStamp is not null)
            {
                IsInSearchMode = false;
                SearchQuery = "";
            }
            _navigator.Clear();
            UpdateLayoutPlan();
            ClearSuggestions();
            CancelPendingOperation();
            ClearPage();
            NotifyBack();
            if (_active) _ = InitializeOrRefreshOnActivateAsync();
        });
    }

    private void OnPinnedStationsChanged()
    {
        _dispatcher?.TryEnqueue(() =>
        {
            if (_stopped) return;
            _pinsDirty = true;
            Interlocked.Increment(ref _pinsReloadSeq);
            if (_active && _sourcesLoaded && !_sourcesDirty) _ = ReloadPinsAsync();
        });
    }

    private async Task ReloadPinsAsync()
    {
        long sequence = Interlocked.Increment(ref _pinsReloadSeq);
        try
        {
            var pins = await _discovery.GetPinnedRadioStationsAsync();
            if (_active && !_stopped && !_sourcesDirty && sequence == Volatile.Read(ref _pinsReloadSeq))
                ApplyPinnedStations(pins);
        }
        catch (Exception error)
        {
            _logger.LogWarning(error, "Unable to refresh pinned radio stations.");
        }
    }

    private static string PinnedKey(int sourceId, string stationId) => $"{sourceId}:{stationId}";
}
