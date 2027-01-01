#nullable enable
using Microsoft.Extensions.Logging;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.Services;
using WinUIMusicPlayer.Services.Online;
using WinUIMusicPlayer.Services.RemoteSources;
using WinUIMusicPlayer.Utils;

namespace WinUIMusicPlayer.ViewModel.Pages;

internal enum DiscoverEntry { None, Replace, Forward, Back }

public sealed partial class DiscoverViewModel
{
    internal event Action<DiscoverFrame>? CaptureRequested;
    internal event Action<DiscoverFrame>? RestoreRequested;
    internal event Action<DiscoverEntry>? FrameEntered;
    internal DiscoverFrame? CurrentFrame => _navigator.Current;
    public bool CanGoBack => IsInDetailMode || _navigator.CanGoBack;

    private void NotifyBack()
    {
        OnPropertyChanged(nameof(CanGoBack));
        if (_active) _app.IsBackBtnEnable = CanGoBack;
    }

    private void CaptureViewport()
    {
        if (_navigator.Current is not { } frame) return;
        frame.Draft = SearchQuery;
        if (frame.RestorePages == 0) CaptureRequested?.Invoke(frame);
    }

    public void SubmitExternalSearch(string query)
    {
        string trimmed = query.Trim();
        if (trimmed.Length == 0 || _stopped) return;
        if (!_active || _sourcesDirty || !_sourcesLoaded)
        {
            _pendingNavigation = (trimmed, null);
            return;
        }
        _ = SubmitAsync(trimmed);
    }

    private sealed record EntityNavigation(int SourceId, SourceStamp Stamp, string Kind, string Id, string Name);

    internal void SubmitExternalEntity(int sourceId, SourceStamp stamp, string kind, string id, string name)
    {
        if (_stopped || sourceId <= 0 || stamp is null || kind is not ("album" or "artist")) return;
        var entity = new EntityNavigation(sourceId, stamp, kind, id, name.Trim());
        if (!_active || _sourcesDirty || !_sourcesLoaded || _loadedCatalogRevision != _discovery.CatalogRevision)
        {
            _pendingNavigation = (null, entity);
            return;
        }
        _pendingNavigation = default;
        _ = VisitEntityAsync(entity);
    }

    private Task VisitEntityAsync(EntityNavigation entity)
    {
        var target = SourceOptions.FirstOrDefault(option => option.SourceId == entity.SourceId);
        if (target?.Source is not { Enabled: true } source || source.Id != entity.SourceId ||
            target.Stamp != entity.Stamp || MusicIdentityResolver.CaptureStamp(source) != entity.Stamp ||
            _loadedCatalogRevision != _discovery.CatalogRevision)
        {
            ErrorMessage = WebDavText.Error("SourceUnavailable");
            return Task.CompletedTask;
        }

        bool detail = target.Capabilities.HasCollectionExport && !string.IsNullOrWhiteSpace(entity.Id);
        if (!detail && (entity.Name.Length == 0 || !OnlineDiscoveryService.SupportsSearchKind(target.Capabilities, entity.Kind)))
            return VisitAsync(_navigator.Home(source.Id, entity.Kind), entry: DiscoverEntry.Replace);

        var current = _navigator.Current;
        if (current != null && current.SourceId == source.Id &&
            (detail ? current.Route == DiscoverRoute.Collection && current.Kind == entity.Kind && current.EntityId == entity.Id
                    : current.Route == DiscoverRoute.Search && current.Scope == entity.Kind && current.Query == entity.Name))
        {
            ClearSuggestions();
            current.ExpectedStamp = entity.Stamp;
            current.Viewport = default;
            if (!detail) current.Draft = SearchQuery = entity.Name;
            if (!_session.IsCurrent(_ticket) || (!IsLoading && (!current.Loaded || ErrorMessage.Length > 0)))
                return VisitAsync(current);
            if (!IsLoading) RestoreRequested?.Invoke(current);
            return Task.CompletedTask;
        }

        // Do not select the source through its setter. That would replay the previous query
        // against a different provider before visiting the requested album or artist.
        if (_session.IsCurrent(_ticket)) CaptureViewport();
        if (current is null) _navigator.Home(source.Id, entity.Kind);
        if (detail)
            return VisitAsync(_navigator.Open(source.Id, entity.Kind, entity.Kind, entity.Id, entity.Name, "", entity.Stamp),
                entry: DiscoverEntry.Forward);
        var frame = _navigator.Search(source.Id, entity.Kind, entity.Name, drillDown: true);
        frame.ExpectedStamp = entity.Stamp;
        return VisitAsync(frame, entry: DiscoverEntry.Forward);
    }

    private Task SubmitAsync(string query, DiscoverEntry entry = DiscoverEntry.Replace)
    {
        _pendingNavigation = default;
        ClearSuggestions();
        if (!_active || _stopped) return Task.CompletedTask;
        if (query.Length == 0) return IsInSearchMode ? ShowHomeAsync("", DiscoverEntry.Back) : Task.CompletedTask;
        if (!_sourcesLoaded || _sourcesDirty)
        {
            _pendingNavigation = (query, null);
            return Task.CompletedTask;
        }
        if (SelectedSource is not { } source || SelectedScope is not { } scope)
        {
            SearchQuery = query;
            if (SelectedSource is not null && (IsInDetailMode || _navigator.Current is not { Loaded: true }))
                return ShowHomeAsync(query, entry);
            return Task.CompletedTask;
        }

        var current = _navigator.Current;
        if (_session.IsCurrent(_ticket) && current?.Route == DiscoverRoute.Search && current.SourceId == source.SourceId &&
            current.Query == query && current.Scope == scope.Kind && (IsLoading || current.Loaded && ErrorMessage.Length == 0))
        {
            SearchQuery = query;
            return Task.CompletedTask;
        }
        CaptureViewport();
        // Changing category searches the committed term while retaining the text being edited.
        string draft = current?.Query == query && current.Scope != scope.Kind ? SearchQuery : query;
        var frame = _navigator.Search(source.SourceId, scope.Kind, query, drillDown: false);
        frame.Draft = draft;
        if (current?.Query == query && current.SourceId == source.SourceId) frame.ExpectedStamp = current.ExpectedStamp;
        return VisitAsync(frame, entry: entry);
    }

    private void SelectSource(DiscoverSourceOption source)
    {
        _picker?.Cancel();
        ClearSuggestions();
        var previous = _navigator.Current;
        _suppressSelectionReload = true;
        try { RebuildScopeOptions(); }
        finally { _suppressSelectionReload = false; }
        _session.Clear();
        _pendingNavigation = default;
        var home = _navigator.Home(source.SourceId, SelectedScope?.Kind ?? "", previous?.ExpectedStamp is null ? SearchQuery : "");
        if (!_active || _stopped) return;
        if (previous is { Route: DiscoverRoute.Search, ExpectedStamp: null } && SelectedScope is { } scope)
        {
            var search = _navigator.Search(source.SourceId, scope.Kind, previous.Query, drillDown: false);
            search.Draft = SearchQuery;
            _ = VisitAsync(search, entry: DiscoverEntry.Replace);
        }
        else _ = VisitAsync(home, entry: DiscoverEntry.Replace);
    }

    private Task ShowHomeAsync(string draft, DiscoverEntry entry = DiscoverEntry.None)
    {
        if (!_active || _stopped || SelectedSource is not { } source) return Task.CompletedTask;
        return VisitAsync(_navigator.Home(source.SourceId, SelectedScope?.Kind ?? "", draft), entry: entry);
    }

    public bool TryGoBack()
    {
        if (!_active || _stopped || !CanGoBack) return false;
        if (IsInDetailMode && _navigator.Current?.IsDetail != true)
        {
            // A detached detail can outlive its source during a catalog replacement.
            CancelPendingOperation();
            IsInDetailMode = false;
            DetailTracks.Clear();
            DetailCoverMusic = null;
            DetailInfo = null;
            SetCursor(null);
            ErrorMessage = "";
            return true;
        }
        if (_navigator.Back() is { } previous)
            _ = VisitAsync(previous, restoring: true, entry: DiscoverEntry.Back);
        else
            _ = ShowHomeAsync("", DiscoverEntry.Back);
        return true;
    }

    private async Task InitializeOrRefreshOnActivateAsync()
    {
        bool dirty = !_sourcesLoaded || _sourcesDirty;
        if (dirty)
        {
            long sequence = _catalogSequence + 1;
            await ReloadSourcesAndPinsAsync();
            if (sequence != _catalogSequence || _sourcesDirty) return;
        }
        if (!_active || _stopped) return;
        if (!dirty && _pinsDirty) _ = ReloadPinsAsync();
        if (_pendingNavigation.Entity is { } entity)
        {
            _pendingNavigation = default;
            await VisitEntityAsync(entity);
            return;
        }
        if (SelectedSource is not { } source) return;
        if (_pendingNavigation.Search is { } pending)
        {
            _pendingNavigation = default;
            if (_navigator.Current is null) _navigator.Home(source.SourceId, SelectedScope?.Kind ?? "");
            await SubmitAsync(pending, DiscoverEntry.None);
            return;
        }
        if (!dirty && _navigator.Current is { } frame)
        {
            if (!_interrupted && frame.Loaded && DateTimeOffset.UtcNow - _loadedAt < TimeSpan.FromMinutes(15))
            {
                _ticket = _session.StartVisit(frame.Id);
                RestoreRequested?.Invoke(frame);
            }
            else await VisitAsync(frame, restoring: true);
            return;
        }
        await ShowHomeAsync(SearchQuery);
    }

    private long? _loadedCatalogRevision;

    private async Task ReloadSourcesAndPinsAsync()
    {
        long sequence = ++_catalogSequence;
        long revision = _discovery.CatalogRevision;
        long pinsRevision = Interlocked.Increment(ref _pinsReloadSeq);
        try
        {
            var entries = await _discovery.GetEnabledOnDemandSourcesAsync();
            if (sequence != _catalogSequence || _stopped) return;
            var pins = await _discovery.GetPinnedRadioStationsAsync();
            if (sequence != _catalogSequence || _stopped) return;
            _loadedCatalogRevision = revision;
            _sourcesLoaded = true;
            _sourcesDirty = false;
            _suppressSelectionReload = true;
            try
            {
                int previousId = SelectedSource?.SourceId ?? -1;
                SourceOptions.Clear();
                if (entries.Count > 1)
                    SourceOptions.Add(new(-1, ToolUtils.GetString("DiscoverAllSources"), CombineCapabilities(entries), null));
                foreach (var entry in entries)
                    SourceOptions.Add(new(entry.Source.Id, entry.Source.Name, entry.Descriptor.Capabilities.EffectiveOnDemand with
                    {
                        Download = entry.Descriptor.Capabilities.Download
                    }, entry.Source)
                    {
                        Layout = entry.Descriptor.Layout as Services.SourcePlugins.DiscoverLayout,
                        Stamp = Services.SourceStamp.Capture(entry.Source, entry.Descriptor)
                    });
                HasSources = entries.Count > 0;
                if (!HasSources)
                {
                    CancelPendingOperation();
                    _navigator.Clear();
                    ClearPage();
                    IsInSearchMode = IsInDetailMode = false;
                    ErrorMessage = "";
                }
                SelectedSource = SourceOptions.FirstOrDefault(s => s.SourceId == previousId) ?? SourceOptions.FirstOrDefault();
                RebuildScopeOptions();
                UpdateLayoutPlan();
                NotifyBack();
                NotifyContentState();
                OnPropertyChanged(nameof(IsInBrowseMode));
            }
            finally { _suppressSelectionReload = false; }

            if (pinsRevision == Volatile.Read(ref _pinsReloadSeq)) ApplyPinnedStations(pins);
            else if (_active && _pinsDirty) _ = ReloadPinsAsync();
        }
        catch (Exception ex)
        {
            if (sequence != _catalogSequence || _stopped) return;
            _sourcesLoaded = true;
            _sourcesDirty = true;
            ErrorMessage = WebDavText.Error("ConnectionFailed");
            _logger.LogWarning(ex, "加载在线发现源列表失败");
        }
    }

    // Updating selection and scope must not re-enter their setters and submit a second request.
    private bool SelectFrame(DiscoverFrame frame)
    {
        var target = SourceOptions.FirstOrDefault(option => option.SourceId == frame.SourceId);
        if (target is null) return false;
        _suppressSelectionReload = true;
        try
        {
            if (!ReferenceEquals(SelectedSource, target))
            {
                SelectedSource = target;
                RebuildScopeOptions();
            }
            SelectedScope = ScopeOptions.FirstOrDefault(option => option.Kind == frame.Scope) ?? SelectedScope;
            OnPropertyChanged(nameof(ScopeOptions));
            SearchQuery = frame.Draft;
        }
        finally { _suppressSelectionReload = false; }
        return true;
    }

    private Task ViewAllFromSourceAsync(DiscoverSearchGroupViewModel? group)
    {
        if (!_active || group is null || !SearchGroups.Contains(group) ||
            _navigator.Current is not { Route: DiscoverRoute.Search } frame ||
            _stopped || !IsInSearchMode || frame.SourceId == group.Source.Id ||
            !AcceptsGroup(group.Items) || group.Source.Id != group.Items[0].Source.Id) return Task.CompletedTask;
        CaptureViewport();
        var search = _navigator.Search(group.Source.Id, frame.Scope, frame.Query, drillDown: true);
        search.Draft = frame.Draft;
        return VisitAsync(search, entry: DiscoverEntry.Forward);
    }

    private Task OpenSectionMoreAsync(DiscoverSectionViewModel? section)
    {
        if (section is null || !IsCurrentSection(section) || !section.HasMore) return Task.CompletedTask;
        if (section.FlatRootCursor is { Length: > 0 } cursor && _navigator.Current is { Route: DiscoverRoute.Home } home)
        {
            CaptureViewport();
            var detail = _navigator.ExpandRoot(section.Source.Id, SelectedScope?.Kind ?? "", section.Title);
            _session.ExpandRoot(home.Id, detail.Id, section.Source.Id, cursor);
            return VisitAsync(detail, entry: DiscoverEntry.Forward);
        }
        // Legacy flat shelves deliberately pass their synthetic 'root' id.
        if (string.IsNullOrWhiteSpace(section.MoreNodeId)) return Task.CompletedTask;
        return OpenAsync(section.Source, "node", section.MoreNodeId, section.Title, "");
    }

    private Task OpenAsync(WebDavSource source, string kind, string id, string title, string subtitle)
    {
        if (string.IsNullOrWhiteSpace(id)) return Task.CompletedTask;
        if (_navigator.Current is { IsDetail: true } current &&
            current.SourceId == source.Id && current.Kind == kind && current.EntityId == id) return Task.CompletedTask;
        CaptureViewport();
        var detail = _navigator.Open(source.Id, SelectedScope?.Kind ?? "", kind, id, title, subtitle);
        return VisitAsync(detail, entry: DiscoverEntry.Forward);
    }

    private bool ActionsEnabled => _active && !_stopped && !_sourcesDirty;

    private bool AcceptsGroup(IReadOnlyList<DiscoverItemViewModel> rows) => ActionsEnabled &&
        _actions.AcceptsAll(rows, _navigator.Current?.Id ?? 0, _discovery.CatalogRevision);

    internal bool IsCurrentSection(DiscoverSectionViewModel section) =>
        IsInBrowseMode && BrowseSections.Contains(section) && AcceptsGroup(section.Items) &&
        section.Source.Id == section.Items[0].Source.Id;

    internal bool IsCurrentItem(DiscoverItemViewModel item) => CurrentGroup(item) is not null;

    private IReadOnlyList<DiscoverItemViewModel>? CurrentGroup(DiscoverItemViewModel? item) =>
        ActionsEnabled && item is not null &&
        _actions.Accepts(item, _navigator.Current?.Id ?? 0, _discovery.CatalogRevision)
            ? _presenter.GroupOf(item, IsInDetailMode, IsInSearchMode) : null;

    private Task HandlePrimaryItemActionAsync(DiscoverItemViewModel? item)
    {
        if (item is null || CurrentGroup(item) is not { } group ||
            item.IsPlayable && !AcceptsGroup(group)) return Task.CompletedTask;
        ClearSuggestions();
        if (item.Item.Kind == "video") return VideoInfoRequested?.Invoke(item) ?? Task.CompletedTask;
        return item.IsPlayable
            ? _actions.PlayAsync(group, item)
            : OpenAsync(item.Source, item.Item.Kind, item.Item.Id, item.Title, item.Subtitle);
    }

    private Task OpenAlbumAsync(DiscoverItemViewModel? item) =>
        item is { CanOpenAlbum: true } && IsCurrentItem(item)
            ? OpenAsync(item.Source, "album", item.Item.AlbumId, item.Item.Album, item.Item.Artist)
            : Task.CompletedTask;

    private void PlayNextItem(DiscoverItemViewModel? item)
    {
        if (item is not null && IsCurrentItem(item)) _actions.PlayNext(item);
    }

    private Task ToggleFavoriteOrPinAsync(DiscoverItemViewModel? item) =>
        item is not null && IsCurrentItem(item) ? _actions.ToggleAsync(item) : Task.CompletedTask;

    private Task DownloadAsync(DiscoverItemViewModel? item) =>
        item is { CanDownload: true } && IsCurrentItem(item)
            ? MusicCommands.DownloadAsync(item.PreviewMusic)
            : Task.CompletedTask;

    private async Task AddToPlaylistAsync(DiscoverItemViewModel? item)
    {
        if (item is not { CanAddToPlaylist: true } || !IsCurrentItem(item)) return;
        using var visit = new CancellationTokenSource();
        _picker = visit;
        try { await _actions.AddToPlaylistAsync(item, visit.Token); }
        finally { if (ReferenceEquals(_picker, visit)) _picker = null; }
    }

    private Task PlayAllDetailAsync() =>
        IsInDetailMode && AcceptsGroup(DetailTracks) ? _actions.PlayAllAsync(DetailTracks) : Task.CompletedTask;

    private void QueueAllDetailNext()
    {
        if (IsInDetailMode && AcceptsGroup(DetailTracks)) _actions.QueueAll(DetailTracks);
    }

    private bool IsCurrentStation(DiscoverPinnedRadioViewModel item) =>
        ActionsEnabled && !_pinsDirty && _loadedCatalogRevision == _discovery.CatalogRevision &&
        PinnedStations.Contains(item) && StationSource(item.Station) is not null;

    private Task PlayPinnedRadioAsync(DiscoverPinnedRadioViewModel? item) =>
        item is not null && IsCurrentStation(item) ? _actions.PlayPinnedAsync(item) : Task.CompletedTask;

    private Task UnpinRadioAsync(DiscoverPinnedRadioViewModel? item) =>
        item is not null && IsCurrentStation(item) ? _actions.UnpinAsync(item) : Task.CompletedTask;

    internal void Realize(object owner, DiscoverItemViewModel row)
    {
        if (row.CanFavoriteOrPin && _musicActions is not null)
            _ = _musicActions.Projection.AttachAsync(owner, new[] { row.PreviewMusic });
    }

    internal void Recycle(object owner) => _musicActions?.Projection.Detach(owner);

    private List<DiscoverItemViewModel> MapItems(WebDavSource source, IReadOnlyList<OnDemandItem> items)
    {
        var option = SourceOptions.FirstOrDefault(o => o.SourceId == source.Id);
        // Browsing can return a real album even when the plugin has no album search.
        bool albums = option?.Capabilities.HasCollectionExport == true;
        var rows = _presenter.Map(source, items, albums, option?.Capabilities.Download == true, IsPinned);
        // Layout fallback may remap old data while a catalog refresh waits for the dispatcher.
        // Its authority can never be newer than the original source list.
        _actions.Issue(rows, source, option?.Stamp, _navigator.Current?.Id ?? 0,
            _loadedCatalogRevision ?? _discovery.CatalogRevision);
        return rows;
    }

    private bool IsPinned(int sourceId, string itemId) => _pinnedKeys.Contains(PinnedKey(sourceId, itemId));
}
