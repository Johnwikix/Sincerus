#nullable enable
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using WinUIMusicPlayer.Services.RemoteSources;

namespace WinUIMusicPlayer.Services.Online;

/// <summary>One per discovery view model. A route may be revisited, but its old callers never regain ownership.</summary>
public sealed class DiscoverDataSession(OnlineDiscoveryService discovery) : IDisposable
{
    private readonly object _gate = new();
    private readonly DiscoveryPageCache _pages = new(maxRoutes: 3, maxResponses: 1_000, preservePrefix: true);
    private Visit? _visit;
    private long _ticket;
    private bool _disposed;

    private sealed class Visit(long ticket, long pageId)
    {
        internal readonly long Ticket = ticket;
        internal readonly long PageId = pageId;
        internal readonly CancellationTokenSource Stop = new();
        internal readonly Dictionary<DiscoveryRequest, Task<DiscoveryPage>> Pending = new();
    }

    internal (int Routes, int Responses, int Items) Retained => _pages.Size;

    public long StartVisit(long pageId = 0)
    {
        Visit? previous;
        long ticket;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            previous = _visit;
            ticket = ++_ticket;
            _visit = new Visit(ticket, pageId == 0 ? -ticket : pageId);
        }
        Stop(previous);
        return ticket;
    }

    public bool IsCurrent(long ticket)
    {
        lock (_gate) return _visit?.Ticket == ticket;
    }

    public void Cancel()
    {
        Visit? previous;
        lock (_gate)
        {
            previous = _visit;
            _visit = null;
        }
        Stop(previous);
    }

    public void Evict(long pageId) => _pages.Evict(pageId);

    public void Clear()
    {
        Cancel();
        _pages.Clear();
    }

    public void Dispose()
    {
        lock (_gate) _disposed = true;
        Clear();
    }

    private static void Stop(Visit? visit)
    {
        if (visit is null) return;
        try { visit.Stop.Cancel(); }
        catch (AggregateException ex)
        {
            System.Diagnostics.Trace.TraceWarning("Discovery visit cancellation callbacks failed ({0}).", ex.InnerExceptions.Count);
        }
        finally { visit.Stop.Dispose(); }
    }

    internal const int RootPageSize = 20;

    internal void ExpandRoot(long home, long detail, int sourceId, string cursor) =>
        _pages.ShareFirstPage(home, detail, new(sourceId, DiscoveryOperation.Browse, null, "", null, RootPageSize), cursor);

    internal Task<OnDemandPage> BrowseRootAsync(int sourceId, string? cursor, bool bypassCache, CancellationToken token) =>
        BrowseAsync(sourceId, null, cursor, RootPageSize, bypassCache, token);

    public async Task<OnDemandPage> BrowseAsync(int sourceId, string? nodeId = null, string? cursor = null,
        int pageSize = 24, bool bypassCache = false, CancellationToken token = default) =>
        (await ReadAsync(new(sourceId, DiscoveryOperation.Browse, nodeId, "", cursor, pageSize),
            bypassCache, token).ConfigureAwait(false)).Data;

    public async Task<OnDemandPage> SearchSingleSourceAsync(int sourceId, string query, string kind = "track",
        string? cursor = null, int pageSize = 30, CancellationToken token = default, SourceStamp? expectedStamp = null)
    {
        if (string.IsNullOrWhiteSpace(query)) return new OnDemandPage([]);
        var request = new DiscoveryRequest(sourceId, DiscoveryOperation.Search, query.Trim(), kind, cursor, pageSize,
            ExpectedStamp: expectedStamp);
        return (await ReadAsync(request, false, token).ConfigureAwait(false)).Data;
    }

    public async Task<OnDemandCollectionResult> GetCollectionAsync(int sourceId, string kind, string collectionId,
        string? cursor = null, int pageSize = 50, CancellationToken token = default, SourceStamp? expectedStamp = null)
    {
        var request = new DiscoveryRequest(sourceId, DiscoveryOperation.Collection, collectionId, kind, cursor, pageSize,
            ExpectedStamp: expectedStamp);
        return (await ReadAsync(request, false, token).ConfigureAwait(false)).Collection;
    }

    public async Task<List<OnlineSearchGroupResult>> SearchFederatedAsync(string query, string kind = "track",
        int perSourceLimit = 8, CancellationToken token = default)
    {
        using var linked = ForCurrentVisit(token);
        return await discovery.SearchFederatedCoreAsync(query, kind, perSourceLimit, linked.Token, this).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<string>> SuggestAsync(int? sourceId, string query, string kind, CancellationToken token)
    {
        using var linked = ForCurrentVisit(token);
        return await discovery.SuggestAsync(sourceId, query, kind, linked.Token).ConfigureAwait(false);
    }

    private CancellationTokenSource ForCurrentVisit(CancellationToken token)
    {
        lock (_gate)
        {
            var visit = _visit ?? throw new OperationCanceledException(token);
            return CancellationTokenSource.CreateLinkedTokenSource(visit.Stop.Token, token);
        }
    }

    internal Task<DiscoveryPage> ReadAsync(DiscoveryRequest request, bool bypassCache, CancellationToken token)
    {
        Visit visit;
        CancellationTokenSource linked;
        TaskCompletionSource<DiscoveryPage> result;
        lock (_gate)
        {
            token.ThrowIfCancellationRequested();
            visit = _visit ?? throw new OperationCanceledException(token);
            if (visit.Pending.TryGetValue(request, out var pending)) return pending.WaitAsync(token);

            linked = CancellationTokenSource.CreateLinkedTokenSource(visit.Stop.Token, token);
            result = new(TaskCreationOptions.RunContinuationsAsynchronously);
            visit.Pending.Add(request, result.Task);
        }

        // The first caller owns the request. Canceling a duplicate only stops its own wait.
        _ = CompleteAsync(visit, request, bypassCache, linked, result);
        return result.Task;
    }

    private async Task CompleteAsync(Visit visit, DiscoveryRequest request, bool bypassCache,
        CancellationTokenSource linked, TaskCompletionSource<DiscoveryPage> result)
    {
        DiscoveryPage? page = null;
        Exception? failure = null;
        try
        {
            page = await discovery.ReadAsync(request, _pages, visit.PageId, bypassCache, linked.Token)
                .ConfigureAwait(false);
        }
        catch (Exception ex) { failure = ex; }

        // Remove the flight before waking a retrying caller. Continuations are never run under this lock.
        lock (_gate)
        {
            visit.Pending.Remove(request);
            if (_visit != visit || linked.IsCancellationRequested || failure is OperationCanceledException)
                result.TrySetCanceled();
            else if (failure is not null) result.TrySetException(failure);
            else result.TrySetResult(page!);
        }
        linked.Dispose();
    }
}
