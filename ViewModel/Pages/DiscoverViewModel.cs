#nullable enable
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using Microsoft.UI.Dispatching;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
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

public sealed record DiscoverSourceOption(int SourceId, string DisplayName, OnDemandCapabilities Capabilities, WebDavSource? Source);
public sealed record DiscoverQualityOption(string Value, string DisplayName);
public sealed record DiscoverScopeOption(string Kind, string DisplayName);

public sealed partial class DiscoverItemViewModel : ObservableObject
{
    public WebDavSource Source { get; }
    public OnDemandItem Item { get; }
    public Music PreviewMusic { get; }
    public string SourceName => Source.Name;
    public string Title => string.IsNullOrWhiteSpace(Item.Title) ? Item.Id : Item.Title;
    public string Subtitle => !string.IsNullOrWhiteSpace(Item.Subtitle) ? Item.Subtitle : Item.Artist;
    public string DurationText => !IsLiveStream && Item.DurationMs > 0
        ? TimeSpan.FromMilliseconds(Item.DurationMs).ToString(Item.DurationMs >= 3600_000 ? @"hh\:mm\:ss" : @"mm\:ss", CultureInfo.InvariantCulture)
        : "";
    public string BadgeText => IsLiveStream
        ? ToolUtils.GetString("LiveStreamBadge")
        : Item.Badges is { Count: > 0 }
            ? Item.Badges[0]
            : Item.BitRate > 0 ? $"{Item.BitRate}k" : "";
    public bool HasBadge => BadgeText.Length > 0;
    public string ActionLabel => $"{ToolUtils.GetString(IsPlayable ? "IconPlay" : "DiscoverOpen")} · {Title}";
    public bool IsPlayable => Item.IsPlayable || Item.Kind is "track" or "radio";
    public bool IsLiveStream => Item.IsLiveStream || string.Equals(Item.Kind, "radio", StringComparison.OrdinalIgnoreCase);
    public bool IsCollection => !IsPlayable || Item.Kind is "album" or "playlist" or "artist" or "category" or "node" or "chart";
    public string PrimaryActionGlyph => IsPlayable ? "\uE768" : "\uE76C";
    public bool CanFavoriteOrPin => IsPlayable;
    public string FavoriteGlyph => IsFavoriteOrPinned ? "\uEB52" : "\uEB51";
    public bool IsFavoriteOrPinned
    {
        get;
        set
        {
            if (SetProperty(ref field, value))
            {
                PreviewMusic.IsFavorite = value;
                OnPropertyChanged(nameof(FavoriteGlyph));
            }
        }
    }

    public IAsyncRelayCommand<DiscoverItemViewModel> PrimaryActionCommand { get; }
    public IRelayCommand<DiscoverItemViewModel> PlayNextCommand { get; }
    public IAsyncRelayCommand<DiscoverItemViewModel> ToggleFavoriteOrPinCommand { get; }

    public DiscoverItemViewModel(
        WebDavSource source,
        OnDemandItem item,
        bool isPinnedOrFav,
        IAsyncRelayCommand<DiscoverItemViewModel> primaryActionCommand,
        IRelayCommand<DiscoverItemViewModel> playNextCommand,
        IAsyncRelayCommand<DiscoverItemViewModel> toggleFavoriteOrPinCommand)
    {
        Source = source;
        Item = item;
        PreviewMusic = OnlineTrackProjection.ToEphemeralMusic(source, item);
        IsFavoriteOrPinned = isPinnedOrFav;
        PreviewMusic.IsFavorite = isPinnedOrFav;
        PrimaryActionCommand = primaryActionCommand;
        PlayNextCommand = playNextCommand;
        ToggleFavoriteOrPinCommand = toggleFavoriteOrPinCommand;
    }
}

public sealed class DiscoverSectionViewModel(
    string id,
    string title,
    string style,
    WebDavSource source,
    string? moreNodeId,
    List<DiscoverItemViewModel> items,
    IAsyncRelayCommand<DiscoverSectionViewModel> openMoreCommand)
{
    public string Id { get; } = id;
    public string Title { get; } = title;
    public string Style { get; } = style;
    public WebDavSource Source { get; } = source;
    public string SourceName => Source.Name;
    public bool ShowSourceName => Title != SourceName;
    public string? MoreNodeId { get; } = moreNodeId;
    public bool HasMore => !string.IsNullOrWhiteSpace(MoreNodeId);
    public List<DiscoverItemViewModel> Items { get; } = items;
    public IAsyncRelayCommand<DiscoverSectionViewModel> OpenMoreCommand { get; } = openMoreCommand;
}

public sealed class DiscoverSearchGroupViewModel(
    WebDavSource source,
    List<DiscoverItemViewModel> items,
    string? nextCursor,
    string? errorMessage,
    bool showViewAllButton,
    IAsyncRelayCommand<DiscoverSearchGroupViewModel> viewAllFromSourceCommand)
{
    public WebDavSource Source { get; } = source;
    public string SourceName => Source.Name;
    public List<DiscoverItemViewModel> Items { get; } = items;
    public string? NextCursor { get; } = nextCursor;
    public string ErrorMessage { get; } = errorMessage ?? "";
    public bool HasError => ErrorMessage.Length > 0;
    public bool HasItems => Items.Count > 0;
    public bool IsEmpty => !HasItems && !HasError;
    public bool ShowSourceName { get; init; }
    public bool ShowViewAllButton { get; } = showViewAllButton;
    public IAsyncRelayCommand<DiscoverSearchGroupViewModel> ViewAllFromSourceCommand { get; } = viewAllFromSourceCommand;
}

public sealed class DiscoverPinnedRadioViewModel(
    PinnedRadioStation station,
    IAsyncRelayCommand<DiscoverPinnedRadioViewModel> playCommand,
    IAsyncRelayCommand<DiscoverPinnedRadioViewModel> unpinCommand)
{
    public PinnedRadioStation Station { get; } = station;
    public Music PreviewMusic { get; } = OnlineTrackProjection.ToEphemeralMusic(station);
    public string Name => Station.Name;
    public string Subtitle => string.IsNullOrWhiteSpace(Station.Subtitle) ? Station.Tags : Station.Subtitle;
    public IAsyncRelayCommand<DiscoverPinnedRadioViewModel> PlayCommand { get; } = playCommand;
    public IAsyncRelayCommand<DiscoverPinnedRadioViewModel> UnpinCommand { get; } = unpinCommand;
}

/// <summary>独立在线发现页 ViewModel：负责源切换、浏览货架、联邦/单源分页搜索、页内集合详情与电台收藏。</summary>
public sealed partial class DiscoverViewModel : ObservableObject
{
    private readonly OnlineDiscoveryService _discovery;
    private readonly OnlinePlaybackResolver _resolver;
    private readonly AppViewModel _app;
    private readonly PlaybackCoordinator _playback;
    private readonly MusicDatabaseService _database;
    private readonly ILogger<DiscoverViewModel> _logger;

    private DispatcherQueue? _dispatcher;
    private CancellationTokenSource? _operationCts;
    private CancellationTokenSource? _loadMoreCts;
    private bool _started, _active, _stopped;
    private bool _sourcesLoaded;
    private bool _sourcesDirty = true;
    private long _pinsReloadSeq;
    private bool _suppressSelectionReload;
    // 正在编辑的联想词不应替换已提交的分页查询，也不应在切换页面时自动发出搜索。
    private string _submittedQuery = "";
    private string? _singleSourceNextCursor;
    private string? _detailNextCursor;
    private WebDavSource? _detailSource;
    private string _detailKind = "";
    private string _detailId = "";
    private bool _detailIsBrowseNode;
    private readonly HashSet<string> _pinnedKeys = new(StringComparer.Ordinal);

    public ObservableCollection<DiscoverSourceOption> SourceOptions { get; } = [];
    public ObservableCollection<DiscoverQualityOption> QualityOptions { get; } = [];
    public ObservableCollection<DiscoverScopeOption> ScopeOptions { get; } = [];
    public bool HasMultipleScopes => ScopeOptions.Count > 1;
    public bool NeedsSearchSource => SelectedSource is { Source: null } && ScopeOptions.Count == 0;
    public ObservableCollection<DiscoverPinnedRadioViewModel> PinnedStations { get; } = [];
    public ObservableCollection<DiscoverSectionViewModel> BrowseSections { get; } = [];
    public ObservableCollection<DiscoverSearchGroupViewModel> SearchGroups { get; } = [];
    public ObservableCollection<DiscoverItemViewModel> DetailTracks { get; } = [];

    public DiscoverSourceOption? SelectedSource
    {
        get;
        set
        {
            if (!SetProperty(ref field, value) || _suppressSelectionReload) return;
            ClearSuggestions();
            if (value is null) return;
            _suppressSelectionReload = true;
            try { RebuildScopeOptions(); }
            finally { _suppressSelectionReload = false; }
            if (IsInSearchMode && SelectedScope is not null)
            {
                BrowseSections.Clear();
                _ = ExecuteSearchAsync();
            }
            else
            {
                IsInSearchMode = false;
                SearchGroups.Clear();
                _ = LoadBrowseAsync(bypassCache: false);
            }
        }
    }

    public DiscoverQualityOption? SelectedQuality
    {
        get;
        set
        {
            if (!SetProperty(ref field, value) || value is null) return;
            _resolver.PreferredQuality = value.Value;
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
            if (IsInSearchMode) _ = ExecuteSearchAsync();
        }
    }

    public string SearchQuery
    {
        get;
        set
        {
            if (!SetProperty(ref field, value ?? "")) return;
            if (!string.IsNullOrWhiteSpace(field)) return;
            _submittedQuery = "";
            if (IsInSearchMode)
            {
                CancelPendingOperation();
                IsInSearchMode = false;
                ErrorMessage = "";
                SearchGroups.Clear();
                HasMoreSearchResults = false;
                _singleSourceNextCursor = null;
                LoadMoreSearchCommand.NotifyCanExecuteChanged();
                if (_active && BrowseSections.Count == 0 && HasSources) _ = LoadBrowseAsync(bypassCache: false);
            }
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
    public bool ShowSearchStart => IsInBrowseMode && !IsLoading && !HasPinnedStations &&
        BrowseSections.Count == 0 && ErrorMessage.Length == 0;
    public bool ShowNoMatches => IsInSearchMode && !IsInDetailMode && !IsLoading && ErrorMessage.Length == 0 &&
        !HasMoreSearchResults && !SearchGroups.Any(static group => group.HasItems || group.HasError);
    public bool ShowEmptyDetail => IsInDetailMode && !IsLoading && ErrorMessage.Length == 0 &&
        DetailTracks.Count == 0 && !HasMoreDetailTracks;
    public bool HasDetailActions => DetailTracks.Any(static t => t.IsPlayable);

    private void NotifyContentState()
    {
        OnPropertyChanged(nameof(IsEmptyNoSources));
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
                _app.IsBackBtnEnable = value;
            }
        }
    }

    public bool HasPinnedStations => PinnedStations.Count > 0;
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

    public bool HasDetailCover => DetailCoverMusic is not null;
    public Music? DetailCoverMusic
    {
        get;
        private set
        {
            if (SetProperty(ref field, value)) OnPropertyChanged(nameof(HasDetailCover));
        }
    }
    public string DetailTitle { get; private set => SetProperty(ref field, value); } = "";
    public string DetailSubtitle { get; private set => SetProperty(ref field, value); } = "";
    public string DetailSourceName { get; private set => SetProperty(ref field, value); } = "";

    public IRelayCommand ManageSourcesCommand { get; }
    public IAsyncRelayCommand RefreshCommand { get; }
    public IAsyncRelayCommand SearchCommand { get; }
    public IAsyncRelayCommand LoadMoreSearchCommand { get; }
    public IAsyncRelayCommand LoadMoreDetailCommand { get; }
    public IAsyncRelayCommand PlayAllDetailCommand { get; }
    public IRelayCommand QueueAllDetailNextCommand { get; }
    public IRelayCommand CloseDetailCommand { get; }
    public IAsyncRelayCommand<DiscoverItemViewModel> PrimaryItemActionCommand { get; }
    public IRelayCommand<DiscoverItemViewModel> PlayNextItemCommand { get; }
    public IAsyncRelayCommand<DiscoverItemViewModel> ToggleFavoriteOrPinCommand { get; }
    public IAsyncRelayCommand<DiscoverSectionViewModel> OpenSectionMoreCommand { get; }
    public IAsyncRelayCommand<DiscoverSearchGroupViewModel> ViewAllFromSourceCommand { get; }
    public IAsyncRelayCommand<DiscoverPinnedRadioViewModel> PlayPinnedRadioCommand { get; }
    public IAsyncRelayCommand<DiscoverPinnedRadioViewModel> UnpinRadioCommand { get; }

    public DiscoverViewModel(
        OnlineDiscoveryService discovery,
        OnlinePlaybackResolver resolver,
        AppViewModel app,
        PlaybackCoordinator playback,
        MusicDatabaseService database,
        ILogger<DiscoverViewModel> logger,
        LibraryNavigationService navigation)
    {
        _discovery = discovery;
        _resolver = resolver;
        _app = app;
        _playback = playback;
        _database = database;
        _logger = logger;

        InitQualityOptions();

        ManageSourcesCommand = new RelayCommand(navigation.ShowMusicSources);
        RefreshCommand = new AsyncRelayCommand(() => RefreshActiveViewAsync(bypassCache: true));
        SearchCommand = new AsyncRelayCommand(() =>
        {
            _submittedQuery = SearchQuery.Trim();
            return ExecuteSearchAsync();
        }, AsyncRelayCommandOptions.AllowConcurrentExecutions);
        LoadMoreSearchCommand = new AsyncRelayCommand(LoadMoreSearchAsync, () => HasMoreSearchResults && !IsLoadingMore);
        LoadMoreDetailCommand = new AsyncRelayCommand(LoadMoreDetailAsync, () => HasMoreDetailTracks && !IsLoadingMore);
        PlayAllDetailCommand = new AsyncRelayCommand(PlayAllDetailAsync, () => DetailTracks.Any(static t => t.IsPlayable) && _app.CanStartPlayback);
        QueueAllDetailNextCommand = new RelayCommand(QueueAllDetailNext, () => DetailTracks.Any(static t => t.IsPlayable));
        CloseDetailCommand = new RelayCommand(CloseDetail);
        PrimaryItemActionCommand = new AsyncRelayCommand<DiscoverItemViewModel>(HandlePrimaryItemActionAsync, AsyncRelayCommandOptions.AllowConcurrentExecutions);
        PlayNextItemCommand = new RelayCommand<DiscoverItemViewModel>(PlayNextItem);
        ToggleFavoriteOrPinCommand = new AsyncRelayCommand<DiscoverItemViewModel>(ToggleFavoriteOrPinAsync, AsyncRelayCommandOptions.AllowConcurrentExecutions);
        OpenSectionMoreCommand = new AsyncRelayCommand<DiscoverSectionViewModel>(OpenSectionMoreAsync);
        ViewAllFromSourceCommand = new AsyncRelayCommand<DiscoverSearchGroupViewModel>(ViewAllFromSourceAsync);
        PlayPinnedRadioCommand = new AsyncRelayCommand<DiscoverPinnedRadioViewModel>(PlayPinnedRadioAsync, AsyncRelayCommandOptions.AllowConcurrentExecutions);
        UnpinRadioCommand = new AsyncRelayCommand<DiscoverPinnedRadioViewModel>(UnpinRadioAsync, AsyncRelayCommandOptions.AllowConcurrentExecutions);
    }

    private void InitQualityOptions()
    {
        QualityOptions.Clear();
        QualityOptions.Add(new("auto", ToolUtils.GetString("DiscoverQualityAuto")));
        QualityOptions.Add(new("128k", "128 kbps"));
        QualityOptions.Add(new("320k", "320 kbps"));
        QualityOptions.Add(new("flac", "FLAC"));
        QualityOptions.Add(new("flac24bit", "Hi-Res (24-bit)"));
        SelectedQuality = QualityOptions.FirstOrDefault(q => q.Value == _resolver.PreferredQuality) ?? QualityOptions[0];
    }

    public void Activate(DispatcherQueue dispatcher)
    {
        if (!_started && !_stopped)
        {
            _started = true;
            _dispatcher = dispatcher;
            _discovery.SourcesChanged += OnSourcesChanged;
            _discovery.PinnedRadioStationsChanged += OnPinnedStationsChanged;
            _app.PropertyChanged += OnAppPropertyChanged;
            _app.State.Lifecycle.Changed += OnLifecycleChanged;
        }
        _active = true;
        _app.IsBackBtnEnable = IsInDetailMode;
        NotifyDetailCommands();
        _ = InitializeOrRefreshOnActivateAsync();
    }

    public void Deactivate()
    {
        _active = false;
        ClearSuggestions();
        _app.IsBackBtnEnable = false;
        CancelPendingOperation();
    }

    public void Stop()
    {
        if (_stopped) return;
        _stopped = true;
        Deactivate();
        if (_started)
        {
            _discovery.SourcesChanged -= OnSourcesChanged;
            _discovery.PinnedRadioStationsChanged -= OnPinnedStationsChanged;
            _app.PropertyChanged -= OnAppPropertyChanged;
            _app.State.Lifecycle.Changed -= OnLifecycleChanged;
        }
    }

    private void OnAppPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(AppViewModel.IsPlaybackEngineReady) or nameof(AppViewModel.IsInitialized))
            NotifyDetailCommands();
    }

    private void OnLifecycleChanged(object? sender, EventArgs e)
    {
        if (_app.State.Lifecycle.Phase == AppPhase.Stopping) Deactivate();
        else NotifyDetailCommands();
    }

    /// <summary>全局搜索跳转后沿用发现页选择的来源和类别。</summary>
    public void SubmitExternalSearch(string query)
    {
        string trimmed = (query ?? string.Empty).Trim();
        if (trimmed.Length == 0) return;
        CloseDetail();
        SearchQuery = trimmed;
        _submittedQuery = trimmed;
        if (_active) _ = ExecuteSearchAsync();
    }

    public void CloseDetail()
    {
        if (!IsInDetailMode) return;
        CancelPendingOperation();
        IsInDetailMode = false;
        ErrorMessage = "";
        DetailTracks.Clear();
        DetailCoverMusic = null;
        _detailNextCursor = null;
        HasMoreDetailTracks = false;
        LoadMoreDetailCommand.NotifyCanExecuteChanged();
        PlayAllDetailCommand.NotifyCanExecuteChanged();
        QueueAllDetailNextCommand.NotifyCanExecuteChanged();
    }

    private async Task InitializeOrRefreshOnActivateAsync()
    {
        bool sourcesWereDirty = _sourcesDirty || !_sourcesLoaded;
        await ReloadSourcesAndPinsAsync();
        if (!_active || _stopped) return;
        if (_submittedQuery.Length != 0)
            await ExecuteSearchAsync();
        else if (!IsInDetailMode && (sourcesWereDirty || BrowseSections.Count == 0) && HasSources)
            await LoadBrowseAsync(bypassCache: sourcesWereDirty);
    }

    private async Task ReloadSourcesAndPinsAsync()
    {
        try
        {
            var entries = await _discovery.GetEnabledOnDemandSourcesAsync();
            var pins = await _discovery.GetPinnedRadioStationsAsync();
            if (_stopped) return;

            _sourcesLoaded = true;
            _sourcesDirty = false;

            if (IsInDetailMode && _detailSource is not null && !entries.Any(e => e.Source.Id == _detailSource.Id))
                CloseDetail();

            _suppressSelectionReload = true;
            try
            {
                int previousId = SelectedSource?.SourceId ?? -1;
                SourceOptions.Clear();
                if (entries.Count > 1)
                {
                    var combinedCaps = CombineCapabilities(entries);
                    SourceOptions.Add(new(-1, ToolUtils.GetString("DiscoverAllSources"), combinedCaps, null));
                }
                foreach (var entry in entries)
                {
                    SourceOptions.Add(new(entry.Source.Id, entry.Source.Name, entry.Descriptor.Capabilities.EffectiveOnDemand, entry.Source));
                }

                HasSources = entries.Count > 0;
                if (!HasSources)
                {
                    CancelPendingOperation();
                    IsInSearchMode = false;
                    BrowseSections.Clear();
                    SearchGroups.Clear();
                    ErrorMessage = "";
                }
                OnPropertyChanged(nameof(IsEmptyNoSources));
                OnPropertyChanged(nameof(IsInBrowseMode));

                SelectedSource = SourceOptions.FirstOrDefault(s => s.SourceId == previousId) ?? SourceOptions.FirstOrDefault();
                RebuildScopeOptions();
            }
            finally
            {
                _suppressSelectionReload = false;
            }

            ApplyPinnedStations(pins);
        }
        catch (Exception ex)
        {
            _sourcesLoaded = true;
            ErrorMessage = WebDavText.Error("ConnectionFailed");
            _logger.LogWarning(ex, "加载在线发现源列表失败");
        }
    }

    private void ApplyPinnedStations(List<PinnedRadioStation> pins)
    {
        _pinnedKeys.Clear();
        PinnedStations.Clear();
        foreach (var pin in pins)
        {
            _pinnedKeys.Add(PinnedKey(pin.SourceId, pin.StationId));
            PinnedStations.Add(new DiscoverPinnedRadioViewModel(pin, PlayPinnedRadioCommand, UnpinRadioCommand));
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
        if (caps.LiveStreams) ScopeOptions.Add(new("radio", ToolUtils.GetString("DiscoverScopeRadio")));
        // 保留旧版单源的默认单曲入口，不为没有参与者的全局搜索虚构分类。
        if (ScopeOptions.Count == 0 && SelectedSource?.Source is not null)
            ScopeOptions.Add(new("track", ToolUtils.GetString("DiscoverScopeTracks")));
        SelectedScope = ScopeOptions.FirstOrDefault(s => s.Kind == prev) ?? ScopeOptions.FirstOrDefault();
        OnPropertyChanged(nameof(NeedsSearchSource));
        OnPropertyChanged(nameof(HasMultipleScopes));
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
            live |= c.LiveStreams;
            suggest |= c.Suggest;
        }
        return new OnDemandCapabilities(tracks, albums, artists, playlists, browse, live, resolver, Suggest: suggest);
    }

    private async Task RefreshActiveViewAsync(bool bypassCache)
    {
        ClearSuggestions();
        await ReloadSourcesAndPinsAsync();
        if (!_active || _stopped || !HasSources) return;
        if (IsInDetailMode && _detailSource is not null)
        {
            if (_detailIsBrowseNode) await OpenBrowseNodeCoreAsync(_detailSource, _detailId, DetailTitle, bypassCache);
            else await OpenCollectionCoreAsync(_detailSource, _detailKind, _detailId, DetailTitle, DetailSubtitle, DetailCoverMusic);
        }
        else if (IsInSearchMode)
        {
            await ExecuteSearchAsync();
        }
        else
        {
            await LoadBrowseAsync(bypassCache);
        }
    }

    private async Task LoadBrowseAsync(bool bypassCache)
    {
        if (!HasSources || SelectedSource is null) return;
        var cts = ReplaceOperationCts();
        var token = cts.Token;
        IsLoading = true;
        ErrorMessage = "";
        BrowseSections.Clear();
        try
        {
            var targets = SelectedSource.Source is { } single
                ? (SelectedSource.Capabilities.Browse ? [single] : new List<WebDavSource>())
                : SourceOptions.Where(static o => o.Source is not null && o.Capabilities.Browse).Select(static o => o.Source!).ToList();

            if (targets.Count == 0) return;

            var sections = new List<DiscoverSectionViewModel>();
            var errors = new List<string>();

            var tasks = targets.Select(async src =>
            {
                try
                {
                    var page = await _discovery.BrowseAsync(src.Id, nodeId: null, cursor: null, pageSize: 20, bypassCache: bypassCache, token);
                    return (Source: src, Page: (OnDemandPage?)page, Error: (string?)null);
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
                catch (WebDavException ex) { return (src, null, $"{src.Name}: {WebDavText.Error(ex.Code)}"); }
                catch (Exception) { return (src, null, $"{src.Name}: {WebDavText.Error("ConnectionFailed")}"); }
            }).ToArray();

            var results = await Task.WhenAll(tasks);
            if (token.IsCancellationRequested || _stopped) return;

            foreach (var res in results)
            {
                if (res.Error is not null)
                {
                    errors.Add(res.Error);
                    continue;
                }
                if (res.Page is null) continue;

                if (res.Page.Sections is { Count: > 0 } pageSections)
                {
                    foreach (var sec in pageSections)
                    {
                        var mapped = MapItems(res.Source, sec.Items);
                        if (mapped.Count == 0) continue;
                        string title = string.IsNullOrWhiteSpace(sec.Title) ? res.Source.Name : sec.Title;
                        sections.Add(new DiscoverSectionViewModel(sec.Id, title, sec.Style, res.Source, sec.MoreNodeId, mapped, OpenSectionMoreCommand));
                    }
                }
                else if (res.Page.Items.Count > 0)
                {
                    var mapped = MapItems(res.Source, res.Page.Items);
                    string title = string.IsNullOrWhiteSpace(res.Page.Title) ? res.Source.Name : res.Page.Title;
                    sections.Add(new DiscoverSectionViewModel("root", title, "shelf", res.Source, res.Page.NextCursor is not null ? "root" : null, mapped, OpenSectionMoreCommand));
                }
            }

            foreach (var sec in sections) BrowseSections.Add(sec);
            if (errors.Count > 0) ErrorMessage = string.Join(" · ", errors);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        finally
        {
            if (_operationCts is null || ReferenceEquals(_operationCts, cts)) IsLoading = false;
            ReleaseOperationCts(cts);
        }
    }

    private async Task ExecuteSearchAsync()
    {
        ClearSuggestions();
        string query = _submittedQuery;
        if (!_active || _stopped || query.Length == 0 || !HasSources || SelectedSource is null || SelectedScope is null)
        {
            CancelPendingOperation();
            IsInSearchMode = false;
            return;
        }

        CloseDetail();
        var cts = ReplaceOperationCts();
        var token = cts.Token;
        IsInSearchMode = true;
        IsLoading = true;
        ErrorMessage = "";
        SearchGroups.Clear();
        _singleSourceNextCursor = null;
        HasMoreSearchResults = false;
        LoadMoreSearchCommand.NotifyCanExecuteChanged();

        string kind = SelectedScope?.Kind ?? "track";
        try
        {
            if (SelectedSource.Source is { } single)
            {
                var page = await _discovery.SearchSingleSourceAsync(single.Id, query, kind, cursor: null, pageSize: 30, token);
                if (token.IsCancellationRequested || _stopped) return;
                var items = MapItems(single, page.Items);
                SearchGroups.Add(new DiscoverSearchGroupViewModel(single, items, page.NextCursor, null, showViewAllButton: false, ViewAllFromSourceCommand));
                _singleSourceNextCursor = page.NextCursor;
                HasMoreSearchResults = !string.IsNullOrWhiteSpace(page.NextCursor);
            }
            else
            {
                var groups = await _discovery.SearchFederatedAsync(query, kind, perSourceLimit: 8, token);
                if (token.IsCancellationRequested || _stopped) return;
                foreach (var group in groups)
                {
                    var items = MapItems(group.Source, group.Items);
                    SearchGroups.Add(new DiscoverSearchGroupViewModel(
                        group.Source,
                        items,
                        group.NextCursor,
                        group.ErrorMessage,
                        showViewAllButton: items.Count > 0,
                        ViewAllFromSourceCommand) { ShowSourceName = true });
                }
            }
            LoadMoreSearchCommand.NotifyCanExecuteChanged();
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (WebDavException ex) { ErrorMessage = WebDavText.Error(ex.Code); }
        catch (Exception) { ErrorMessage = WebDavText.Error("ConnectionFailed"); }
        finally
        {
            if (_operationCts is null || ReferenceEquals(_operationCts, cts)) IsLoading = false;
            ReleaseOperationCts(cts);
        }
    }

    private async Task LoadMoreSearchAsync()
    {
        if (IsLoadingMore || !IsInSearchMode || SelectedSource?.Source is not { } single || string.IsNullOrWhiteSpace(_singleSourceNextCursor)) return;
        string query = _submittedQuery;
        string kind = SelectedScope?.Kind ?? "track";
        string cursor = _singleSourceNextCursor;
        int sourceId = single.Id;

        var cts = ReplaceLoadMoreCts();
        var token = cts.Token;
        IsLoadingMore = true;
        ErrorMessage = "";
        LoadMoreSearchCommand.NotifyCanExecuteChanged();
        try
        {
            var page = await _discovery.SearchSingleSourceAsync(sourceId, query, kind, cursor, 30, token);
            if (token.IsCancellationRequested || _stopped) return;
            if (!IsInSearchMode || SelectedSource?.Source?.Id != sourceId ||
                !string.Equals(_submittedQuery, query, StringComparison.Ordinal) ||
                !string.Equals(SelectedScope?.Kind ?? "track", kind, StringComparison.Ordinal))
                return;

            var appended = MapItems(single, page.Items);
            if (SearchGroups.Count > 0 && appended.Count > 0)
            {
                var combined = new List<DiscoverItemViewModel>(SearchGroups[0].Items.Count + appended.Count);
                combined.AddRange(SearchGroups[0].Items);
                combined.AddRange(appended);
                SearchGroups[0] = new DiscoverSearchGroupViewModel(single, combined, page.NextCursor, null, false, ViewAllFromSourceCommand);
            }
            _singleSourceNextCursor = page.NextCursor;
            HasMoreSearchResults = !string.IsNullOrWhiteSpace(page.NextCursor);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (WebDavException ex) { ErrorMessage = WebDavText.Error(ex.Code); }
        catch (Exception) { ErrorMessage = WebDavText.Error("ConnectionFailed"); }
        finally
        {
            if (_loadMoreCts is null || ReferenceEquals(_loadMoreCts, cts)) IsLoadingMore = false;
            ReleaseLoadMoreCts(cts);
            LoadMoreSearchCommand.NotifyCanExecuteChanged();
        }
    }

    private async Task ViewAllFromSourceAsync(DiscoverSearchGroupViewModel? group)
    {
        if (group is null) return;
        var match = SourceOptions.FirstOrDefault(o => o.SourceId == group.Source.Id);
        if (match is null) return;
        SelectedSource = match;
        await Task.CompletedTask;
    }

    private async Task HandlePrimaryItemActionAsync(DiscoverItemViewModel? item)
    {
        if (item is null) return;
        ClearSuggestions();
        if (item.IsPlayable)
        {
            if (!_app.CanStartPlayback) return;
            List<Music> queue = BuildContextQueue(item);
            _app.SetBrowseQueue(new BulkObservableCollection<Music>(queue), exactFiles: false, sourceScope: -1);
            long entryId = _app.State.Queue.EntryIdAt(_app.State.Queue.IndexOf(item.PreviewMusic));
            await _playback.PlayAsync(item.PreviewMusic, entryId);
            return;
        }

        if (string.Equals(item.Item.Kind, "category", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(item.Item.Kind, "node", StringComparison.OrdinalIgnoreCase))
        {
            await OpenBrowseNodeCoreAsync(item.Source, item.Item.Id, item.Title, bypassCache: false);
        }
        else
        {
            await OpenCollectionCoreAsync(item.Source, item.Item.Kind, item.Item.Id, item.Title, item.Subtitle, item.PreviewMusic);
        }
    }

    private List<Music> BuildContextQueue(DiscoverItemViewModel clicked)
    {
        if (clicked.IsLiveStream) return [clicked.PreviewMusic];

        if (IsInDetailMode && DetailTracks.Contains(clicked))
            return DetailTracks.Where(static t => t.IsPlayable && !t.IsLiveStream).Select(static t => t.PreviewMusic).ToList();

        if (IsInSearchMode)
        {
            foreach (var group in SearchGroups)
                if (group.Items.Contains(clicked))
                    return group.Items.Where(static t => t.IsPlayable && !t.IsLiveStream).Select(static t => t.PreviewMusic).ToList();
        }
        else
        {
            foreach (var sec in BrowseSections)
                if (sec.Items.Contains(clicked))
                    return sec.Items.Where(static t => t.IsPlayable && !t.IsLiveStream).Select(static t => t.PreviewMusic).ToList();
        }
        return [clicked.PreviewMusic];
    }

    private void PlayNextItem(DiscoverItemViewModel? item)
    {
        if (item is null || !item.IsPlayable) return;
        _app.State.Queue.InsertNext(_app.CurrentPlayingMusic, [item.PreviewMusic]);
    }

    private async Task ToggleFavoriteOrPinAsync(DiscoverItemViewModel? item)
    {
        if (item is null || !item.CanFavoriteOrPin) return;
        try
        {
            if (item.IsLiveStream)
            {
                string key = PinnedKey(item.Source.Id, item.Item.Id);
                if (_pinnedKeys.Contains(key))
                {
                    await _discovery.UnpinRadioStationAsync(item.Source.Id, item.Item.Id);
                    item.IsFavoriteOrPinned = false;
                }
                else
                {
                    await _discovery.PinRadioStationAsync(item.Source, item.Item);
                    item.IsFavoriteOrPinned = true;
                }
            }
            else
            {
                bool nextFav = await _discovery.ToggleTrackFavoriteAsync(item.Source, item.PreviewMusic);
                if (_stopped) return;
                item.IsFavoriteOrPinned = nextFav;
                _app.NotifyIdIndexChanged();
                _app.NotifySharedFavoriteChanged();
                _app.RefreshAllViews();
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "在线收藏/固定电台失败");
            ErrorMessage = ToolUtils.GetString("Error");
        }
    }

    private async Task OpenSectionMoreAsync(DiscoverSectionViewModel? section)
    {
        if (section is null || string.IsNullOrWhiteSpace(section.MoreNodeId)) return;
        await OpenBrowseNodeCoreAsync(section.Source, section.MoreNodeId, section.Title, bypassCache: false);
    }

    private async Task OpenBrowseNodeCoreAsync(WebDavSource source, string nodeId, string title, bool bypassCache)
    {
        var cts = ReplaceOperationCts();
        var token = cts.Token;
        _detailSource = source;
        _detailKind = "node";
        _detailId = nodeId;
        _detailIsBrowseNode = true;
        DetailTitle = title;
        DetailSubtitle = "";
        DetailSourceName = source.Name;
        DetailCoverMusic = null;
        DetailTracks.Clear();
        _detailNextCursor = null;
        HasMoreDetailTracks = false;
        NotifyDetailCommands();
        IsInDetailMode = true;
        IsLoading = true;
        ErrorMessage = "";

        try
        {
            var page = await _discovery.BrowseAsync(source.Id, nodeId, cursor: null, pageSize: 40, bypassCache: bypassCache, token);
            if (token.IsCancellationRequested || _stopped) return;
            var items = page.Items.Count > 0
                ? page.Items
                : page.Sections?.SelectMany(static s => s.Items).ToList() ?? [];
            foreach (var vm in MapItems(source, items)) DetailTracks.Add(vm);
            if (DetailTracks.Count > 0) DetailCoverMusic = DetailTracks[0].PreviewMusic;
            _detailNextCursor = page.NextCursor;
            HasMoreDetailTracks = !string.IsNullOrWhiteSpace(page.NextCursor);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (WebDavException ex) { ErrorMessage = WebDavText.Error(ex.Code); }
        catch (Exception) { ErrorMessage = WebDavText.Error("ConnectionFailed"); }
        finally
        {
            if (_operationCts is null || ReferenceEquals(_operationCts, cts)) IsLoading = false;
            ReleaseOperationCts(cts);
            NotifyDetailCommands();
        }
    }

    private async Task OpenCollectionCoreAsync(WebDavSource source, string kind, string collectionId, string title, string subtitle, Music? coverMusic)
    {
        var cts = ReplaceOperationCts();
        var token = cts.Token;
        _detailSource = source;
        _detailKind = kind;
        _detailId = collectionId;
        _detailIsBrowseNode = false;
        DetailTitle = title;
        DetailSubtitle = subtitle;
        DetailSourceName = source.Name;
        DetailCoverMusic = coverMusic;
        DetailTracks.Clear();
        _detailNextCursor = null;
        HasMoreDetailTracks = false;
        NotifyDetailCommands();
        IsInDetailMode = true;
        IsLoading = true;
        ErrorMessage = "";

        try
        {
            var collection = await _discovery.GetCollectionAsync(source.Id, kind, collectionId, cursor: null, pageSize: 50, token);
            if (token.IsCancellationRequested || _stopped) return;
            if (!string.IsNullOrWhiteSpace(collection.Meta.Title)) DetailTitle = collection.Meta.Title;
            if (!string.IsNullOrWhiteSpace(collection.Meta.Subtitle)) DetailSubtitle = collection.Meta.Subtitle;
            if (!string.IsNullOrWhiteSpace(collection.Meta.CoverId))
                DetailCoverMusic = OnlineTrackProjection.ToEphemeralMusic(source, collection.Meta);

            foreach (var vm in MapItems(source, collection.Tracks)) DetailTracks.Add(vm);
            _detailNextCursor = collection.NextCursor;
            HasMoreDetailTracks = !string.IsNullOrWhiteSpace(collection.NextCursor);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (WebDavException ex) { ErrorMessage = WebDavText.Error(ex.Code); }
        catch (Exception) { ErrorMessage = WebDavText.Error("ConnectionFailed"); }
        finally
        {
            if (_operationCts is null || ReferenceEquals(_operationCts, cts)) IsLoading = false;
            ReleaseOperationCts(cts);
            NotifyDetailCommands();
        }
    }

    private async Task LoadMoreDetailAsync()
    {
        if (IsLoadingMore || !IsInDetailMode || _detailSource is null || string.IsNullOrWhiteSpace(_detailNextCursor)) return;
        var source = _detailSource;
        string kind = _detailKind;
        string detailId = _detailId;
        bool isBrowseNode = _detailIsBrowseNode;
        string cursor = _detailNextCursor;

        var cts = ReplaceLoadMoreCts();
        var token = cts.Token;
        IsLoadingMore = true;
        ErrorMessage = "";
        LoadMoreDetailCommand.NotifyCanExecuteChanged();
        try
        {
            if (isBrowseNode)
            {
                var page = await _discovery.BrowseAsync(source.Id, detailId, cursor, 40, bypassCache: false, token);
                if (token.IsCancellationRequested || _stopped) return;
                if (!IsInDetailMode || _detailSource?.Id != source.Id || !_detailIsBrowseNode || !string.Equals(_detailId, detailId, StringComparison.Ordinal))
                    return;
                foreach (var vm in MapItems(source, page.Items)) DetailTracks.Add(vm);
                _detailNextCursor = page.NextCursor;
            }
            else
            {
                var col = await _discovery.GetCollectionAsync(source.Id, kind, detailId, cursor, 50, token);
                if (token.IsCancellationRequested || _stopped) return;
                if (!IsInDetailMode || _detailSource?.Id != source.Id || _detailIsBrowseNode ||
                    !string.Equals(_detailKind, kind, StringComparison.Ordinal) ||
                    !string.Equals(_detailId, detailId, StringComparison.Ordinal))
                    return;
                foreach (var vm in MapItems(source, col.Tracks)) DetailTracks.Add(vm);
                _detailNextCursor = col.NextCursor;
            }
            HasMoreDetailTracks = !string.IsNullOrWhiteSpace(_detailNextCursor);
            NotifyDetailCommands();
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (WebDavException ex) { ErrorMessage = WebDavText.Error(ex.Code); }
        catch (Exception) { ErrorMessage = WebDavText.Error("ConnectionFailed"); }
        finally
        {
            if (_loadMoreCts is null || ReferenceEquals(_loadMoreCts, cts)) IsLoadingMore = false;
            ReleaseLoadMoreCts(cts);
            LoadMoreDetailCommand.NotifyCanExecuteChanged();
        }
    }

    private async Task PlayAllDetailAsync()
    {
        var tracks = DetailTracks.Where(static t => t.IsPlayable).Select(static t => t.PreviewMusic).ToList();
        if (tracks.Count == 0 || !_app.CanStartPlayback) return;
        _app.SetBrowseQueue(new BulkObservableCollection<Music>(tracks), exactFiles: false, sourceScope: -1);
        long entryId = _app.State.Queue.SequentialEntryIdAt(0);
        await _playback.PlayAsync(tracks[0], entryId);
    }

    private void QueueAllDetailNext()
    {
        var tracks = DetailTracks.Where(static t => t.IsPlayable).Select(static t => t.PreviewMusic).ToList();
        if (tracks.Count == 0) return;
        _app.State.Queue.InsertNext(_app.CurrentPlayingMusic, tracks);
    }

    private async Task PlayPinnedRadioAsync(DiscoverPinnedRadioViewModel? item)
    {
        if (item is null || !_app.CanStartPlayback) return;
        _app.SetBrowseQueue(new BulkObservableCollection<Music>([item.PreviewMusic]), exactFiles: false, sourceScope: -1);
        long entryId = _app.State.Queue.SequentialEntryIdAt(0);
        await _playback.PlayAsync(item.PreviewMusic, entryId);
    }

    private async Task UnpinRadioAsync(DiscoverPinnedRadioViewModel? item)
    {
        if (item is null) return;
        try
        {
            await _discovery.UnpinRadioStationAsync(item.Station.SourceId, item.Station.StationId);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "取消固定电台失败");
            ErrorMessage = ToolUtils.GetString("Error");
        }
    }

    private List<DiscoverItemViewModel> MapItems(WebDavSource source, IReadOnlyList<OnDemandItem> items)
    {
        HashSet<string>? favPaths = null;
        if (_app.FavoriteSongs.Count > 0)
        {
            foreach (var fav in _app.FavoriteSongs)
            {
                if (fav.SourceId == source.Id && !string.IsNullOrEmpty(fav.Path))
                    (favPaths ??= new HashSet<string>(StringComparer.Ordinal)).Add(fav.Path);
            }
        }

        string providerId = source.EffectiveProviderId;
        var list = new List<DiscoverItemViewModel>(items.Count);
        foreach (var item in items)
        {
            bool isRadio = item.IsLiveStream || string.Equals(item.Kind, "radio", StringComparison.OrdinalIgnoreCase);
            bool pinnedOrFav = isRadio
                ? _pinnedKeys.Contains(PinnedKey(source.Id, item.Id))
                : favPaths is not null &&
                  (favPaths.Contains($"online://{source.Id}/{providerId}/{item.Id}") ||
                   favPaths.Contains($"online://{providerId}/{item.Id}"));
            list.Add(new DiscoverItemViewModel(source, item, pinnedOrFav, PrimaryItemActionCommand, PlayNextItemCommand, ToggleFavoriteOrPinCommand));
        }
        return list;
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
            _sourcesDirty = true;
            if (_active) _ = RefreshActiveViewAsync(bypassCache: true);
        });
    }

    private void OnPinnedStationsChanged()
    {
        _dispatcher?.TryEnqueue(async () =>
        {
            if (_stopped) return;
            long seq = Interlocked.Increment(ref _pinsReloadSeq);
            try
            {
                var pins = await _discovery.GetPinnedRadioStationsAsync();
                if (!_stopped && seq == Volatile.Read(ref _pinsReloadSeq))
                    ApplyPinnedStations(pins);
            }
            catch { }
        });
    }

    private static string PinnedKey(int sourceId, string stationId) => $"{sourceId}:{stationId}";
}
