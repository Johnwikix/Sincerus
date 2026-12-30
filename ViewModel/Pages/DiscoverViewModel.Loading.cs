#nullable enable
using Microsoft.Extensions.Logging;
using Microsoft.UI.Dispatching;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.Services.Online;
using WinUIMusicPlayer.Services.RemoteSources;
using WinUIMusicPlayer.Services.WebDav;
using WinUIMusicPlayer.Utils;

namespace WinUIMusicPlayer.ViewModel.Pages;

public sealed partial class DiscoverViewModel
{
    private void ClearPage()
    {
        _presenter.Clear();
        DetailCoverMusic = null;
        DetailInfo = null;
        DetailSourceName = DetailTitle = DetailSubtitle = "";
        SetCursor(null);
        ErrorMessage = "";
        _retryAppend = false;
    }

    private void SetCursor(string? cursor)
    {
        _nextCursor = string.IsNullOrWhiteSpace(cursor) ? null : cursor;
        HasMoreDetailTracks = IsInDetailMode && _nextCursor is not null;
        HasMoreSearchResults = IsInSearchMode && _nextCursor is not null;
        OnPropertyChanged(nameof(ShowAppendRetry));
        LoadMoreSearchCommand.NotifyCanExecuteChanged();
        NotifyDetailCommands();
        NotifyContentState();
    }

    private async Task RefreshActiveViewAsync()
    {
        if (!_active || _stopped) return;
        if (_sourcesDirty || !_sourcesLoaded || !HasSources)
        {
            _sourcesDirty = true;
            await InitializeOrRefreshOnActivateAsync();
            return;
        }
        if (_navigator.Current is { RestorePages: > 0 } pending && _nextCursor == null)
        {
            await VisitAsync(pending, restoring: true);
            return;
        }
        if (_retryAppend && _nextCursor is not null)
        {
            await LoadMoreAsync();
            return;
        }
        if (_navigator.Current is { } frame)
        {
            CaptureViewport();
            await VisitAsync(frame, refresh: true);
        }
        else await ShowHomeAsync(SearchQuery);
    }

    private bool Accept(DiscoverFrame frame, long ticket, CancellationToken token) =>
        _active && !_stopped && !_sourcesDirty && !token.IsCancellationRequested &&
        ReferenceEquals(_navigator.Current, frame) && _session.IsCurrent(ticket);

    private async Task VisitAsync(DiscoverFrame frame, bool restoring = false, bool refresh = false,
        DiscoverEntry entry = DiscoverEntry.None)
    {
        if (!_active || _stopped) return;
        _picker?.Cancel();
        ClearSuggestions();
        if (!SelectFrame(frame))
        {
            _navigator.Clear();
            await ShowHomeAsync("");
            return;
        }

        var operation = ReplaceOperationCts();
        var token = operation.Token;
        if (refresh) _session.Evict(frame.Id);
        long ticket = _ticket = _session.StartVisit(frame.Id);
        _interrupted = false;
        _retryAppend = false;
        IsLoading = true;
        ErrorMessage = "";
        if (!refresh)
        {
            ClearPage();
            IsInSearchMode = frame.Route == DiscoverRoute.Search;
            IsInDetailMode = frame.IsDetail;
            IsArtistDetail = frame.Kind == "artist";
            DetailTitle = frame.Title;
            DetailSubtitle = frame.Subtitle;
            DetailSourceName = frame.IsDetail ? SelectedSource!.DisplayName : "";
        }
        UpdateLayoutPlan(newVisit: !refresh);
        NotifyBack();
        try
        {
            // The title and loading state are visible now. A slow source or a multi-page
            // restore must not animate the same surface again when results arrive.
            if (entry != DiscoverEntry.None && Accept(frame, ticket, token))
                FrameEntered?.Invoke(entry);
            // Replay the provider's current chain. Every cache hit rechecks authorization.
            int pages = frame.BeginVisit(restoring);
            string? cursor = null;
            for (int i = 0; i < pages; i++)
            {
                bool applied = await LoadPageAsync(frame, ticket, cursor, i != 0, refresh, token);
                if (!applied || !Accept(frame, ticket, token) || _nextCursor is null) break;
                // The native search list already displays page one during a cached return.
                // Publish that same batch to the custom repeater without waiting for later
                // cursors. Entity actions and focus restoration still await the whole frame.
                if (i == 0 && pages > 1 && frame.Route == DiscoverRoute.Search &&
                    IsLayoutActive && SearchGroups.Count == 1 && SearchGroups[0].HasItems)
                {
                    LayoutChanged?.Invoke();
                    if (!Accept(frame, ticket, token)) break;
                    // Let input and native layout run before replaying the rest of this
                    // cached search. Navigation and shutdown detach even if the queue stalls.
                    if (_dispatcher is { } queue)
                    {
                        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                        if (queue.TryEnqueue(DispatcherQueuePriority.Low, () => resume.TrySetResult()))
                            await resume.Task.WaitAsync(token);
                        if (!Accept(frame, ticket, token)) break;
                    }
                }
                cursor = _nextCursor;
            }
        }
        catch (Exception ex)
        {
            if (Accept(frame, ticket, token))
            {
                _retryAppend = restoring && _nextCursor is not null;
                HandleLoadError(ex);
            }
        }
        finally
        {
            if (Accept(frame, ticket, token))
            {
                IsLoading = false;
                SetCursor(_nextCursor);
                if (IsLayoutActive) LayoutChanged?.Invoke();
                RestoreRequested?.Invoke(frame);
            }
            ReleaseOperationCts(operation);
        }
    }

    internal bool CanAutoLoad => !_retryAppend && !IsLoading && !IsLoadingMore &&
        _nextCursor != null && ErrorMessage.Length == 0;

    internal Task RequestNextPageAsync() => CanAutoLoad ? LoadMoreAsync() : Task.CompletedTask;

    private Task LoadMoreSearchAsync() => IsInSearchMode ? LoadMoreAsync() : Task.CompletedTask;
    private Task LoadMoreDetailAsync() => IsInDetailMode ? LoadMoreAsync() : Task.CompletedTask;

    private async Task LoadMoreAsync()
    {
        if (IsLoading || IsLoadingMore || _nextCursor is not { } cursor ||
            _navigator.Current is not { } frame || !Accept(frame, _ticket, default)) return;
        var operation = ReplaceLoadMoreCts();
        var token = operation.Token;
        long ticket = _ticket;
        bool resuming = frame.RestorePages > 0;
        IsLoadingMore = true;
        ErrorMessage = "";
        _retryAppend = false;
        SetCursor(cursor);
        try
        {
            do
            {
                if (!await LoadPageAsync(frame, ticket, cursor, append: true, bypassCache: false, token) ||
                    !Accept(frame, ticket, token) || _nextCursor == null) break;
                cursor = _nextCursor;
            } while (frame.RestorePages > 0);
        }
        catch (Exception ex)
        {
            if (Accept(frame, ticket, token))
            {
                _retryAppend = true;
                HandleLoadError(ex);
            }
        }
        finally
        {
            if (Accept(frame, ticket, token))
            {
                IsLoadingMore = false;
                SetCursor(_nextCursor);
                if (IsLayoutActive) LayoutChanged?.Invoke();
                if (resuming && frame.RestorePages == 0) RestoreRequested?.Invoke(frame);
            }
            ReleaseLoadMoreCts(operation);
        }
    }

    private void HandleLoadError(Exception ex)
    {
        ErrorMessage = WebDavText.Error(ex is WebDavException web ? web.Code : "ConnectionFailed");
        _logger.LogDebug("Discovery request failed ({Type}).", ex.GetType().Name);
    }

    private async Task<bool> LoadPageAsync(DiscoverFrame frame, long ticket, string? cursor, bool append,
        bool bypassCache, CancellationToken token)
    {
        if (frame.Route == DiscoverRoute.Home)
        {
            var pages = await Task.WhenAll(BrowseTargets().Select(source => ReadHomeAsync(source, bypassCache, token)));
            if (!Accept(frame, ticket, token)) return false;
            var sections = new List<DiscoverSectionViewModel>();
            var errors = new List<string>();
            foreach (var (source, page, error) in pages)
            {
                if (error is not null) errors.Add(error);
                if (page is not null) PresentSections(source, page, sections);
            }
            if (errors.Count > 0) ErrorMessage = string.Join(" · ", errors);
            if (errors.Count > 0 && errors.Count == pages.Length) return false;
            BrowseSections.Clear();
            foreach (var section in sections) BrowseSections.Add(section);
            SetCursor(null);
        }
        else if (frame.Route == DiscoverRoute.Search && SelectedSource?.Source is null)
        {
            var groups = await _session.SearchFederatedAsync(frame.Query, frame.Scope, 8, token);
            if (!Accept(frame, ticket, token)) return false;
            if (bypassCache && groups.Count > 0 && groups.All(static group => !string.IsNullOrWhiteSpace(group.ErrorMessage)))
            {
                ErrorMessage = groups[0].ErrorMessage!;
                return false;
            }
            SearchGroups.Clear();
            foreach (var group in groups)
            {
                var items = MapItems(group.Source, group.Items);
                SearchGroups.Add(new DiscoverSearchGroupViewModel(group.Source, items, group.NextCursor,
                    group.ErrorMessage, items.Count > 0, ViewAllFromSourceCommand) { ShowSourceName = true });
            }
            SetCursor(null);
        }
        else if (SelectedSource?.Source is { } source)
        {
            var page = await ReadSingleAsync(frame, cursor, bypassCache, token);
            if (!Accept(frame, ticket, token)) return false;
            var mapped = MapItems(source, page.Items);
            if (frame.IsDetail)
            {
                if (!append)
                {
                    DetailTracks.Clear();
                    DetailInfo = BuildDetailInfo(frame, page.Meta);
                    if (!string.IsNullOrWhiteSpace(page.Meta?.Title)) DetailTitle = page.Meta.Title;
                    if (!string.IsNullOrWhiteSpace(page.Meta?.Subtitle)) DetailSubtitle = page.Meta.Subtitle;
                    DetailCoverMusic = !string.IsNullOrWhiteSpace(page.Meta?.CoverId)
                        ? OnlineTrackProjection.ToEphemeralMusic(source, page.Meta)
                        : mapped.FirstOrDefault()?.PreviewMusic;
                }
                foreach (var row in mapped) DetailTracks.Add(row);
            }
            else _presenter.PresentSearch(source, mapped, page.Next, ViewAllFromSourceCommand, append);
            SetCursor(page.Next);
        }
        else return false;

        frame.RecordPage(append, _nextCursor != null);
        _retryAppend = false;
        _loadedAt = DateTimeOffset.UtcNow;
        return true;
    }

    private async Task<(IReadOnlyList<OnDemandItem> Items, string? Next, OnDemandItem? Meta)> ReadSingleAsync(
        DiscoverFrame frame, string? cursor, bool bypassCache, CancellationToken token)
    {
        if (frame.Route == DiscoverRoute.Collection)
        {
            var collection = await _session.GetCollectionAsync(frame.SourceId, frame.Kind, frame.EntityId, cursor, 50, token);
            return (collection.Tracks, collection.NextCursor, collection.Meta);
        }
        if (frame.Route == DiscoverRoute.Node)
        {
            var node = frame.IsFlatRoot
                ? await _session.BrowseRootAsync(frame.SourceId, cursor, bypassCache, token)
                : await _session.BrowseAsync(frame.SourceId, frame.EntityId, cursor, 40, bypassCache, token);
            var rows = node.Items.Count > 0 ? node.Items : node.Sections?.SelectMany(static s => s.Items).ToList() ?? [];
            return (rows, node.NextCursor, null);
        }
        var results = await _session.SearchSingleSourceAsync(frame.SourceId, frame.Query, frame.Scope, cursor, 30, token);
        return (results.Items, results.NextCursor, null);
    }

    private IEnumerable<WebDavSource> BrowseTargets()
    {
        if (ActiveLayout is { Id: "home", Data: "none" }) yield break;
        foreach (var option in SourceOptions)
            if (option is { Source: { } source, Capabilities.Browse: true } &&
                (SelectedSource?.Source is null || SelectedSource.SourceId == source.Id)) yield return source;
    }

    private async Task<(WebDavSource Source, OnDemandPage? Page, string? Error)> ReadHomeAsync(
        WebDavSource source, bool bypassCache, CancellationToken token)
    {
        try
        {
            return (source, await _session.BrowseRootAsync(source.Id, null, bypassCache, token), null);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            var error = WebDavText.Error(ex is WebDavException web ? web.Code : "ConnectionFailed");
            return (source, null, $"{source.Name}: {error}");
        }
    }

    private void PresentSections(WebDavSource source, OnDemandPage page, List<DiscoverSectionViewModel> sections)
    {
        if (page.Sections is { Count: > 0 } grouped)
        {
            foreach (var section in grouped)
            {
                if (section.Items.Count == 0) continue;
                string title = string.IsNullOrWhiteSpace(section.Title) ? source.Name : section.Title;
                sections.Add(new(section.Id, title, section.Style, source, section.MoreNodeId,
                    MapItems(source, section.Items), OpenSectionMoreCommand));
            }
        }
        else if (page.Items.Count > 0)
        {
            bool legacy = SourceOptions.FirstOrDefault(o => o.SourceId == source.Id)?.SchemaVersion < 3;
            string? more = legacy && !string.IsNullOrWhiteSpace(page.NextCursor) ? "root" : null;
            sections.Add(new("root", string.IsNullOrWhiteSpace(page.Title) ? source.Name : page.Title,
                "shelf", source, more, MapItems(source, page.Items), OpenSectionMoreCommand)
            {
                FlatRootCursor = legacy ? null : page.NextCursor
            });
        }
    }
}
