#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using WinUIMusicPlayer.Services.RemoteSources;
using WinUIMusicPlayer.Services.WebDav;

namespace WinUIMusicPlayer.Services.Online;

// Keys never hold the provider, an authenticated connection, the account name or the raw configuration.
internal readonly record struct DiscoverySourceKey(
    int Id, string Provider, string Version, long Generation, SourceStamp Stamp, string Language, bool Global);

internal enum DiscoveryOperation { Browse, Search, Collection }

internal readonly record struct DiscoveryRequest(int SourceId, DiscoveryOperation Operation, string? Value,
    string Kind, string? Cursor, int PageSize, bool Global = false, SourceStamp? ExpectedStamp = null);

internal sealed record DiscoveryPage(OnDemandPage Data, OnDemandItem? Meta = null)
{
    internal int Count => Data.Items.Count + (Data.Sections?.Sum(s => s.Items.Count) ?? 0);
    internal OnDemandCollectionResult Collection => new(Meta!, Data.Items, Data.NextCursor);
}

/// <summary>Bound standard data only. The navigator owns the cursor chain and the UI owns realized rows.</summary>
internal sealed class DiscoveryPageCache(int maxRoutes, int maxResponses, bool preservePrefix = false)
{
    internal const int MaxItems = 1_000;
    private static readonly TimeSpan BrowseTtl = TimeSpan.FromMinutes(15);
    private readonly object _gate = new();
    private readonly LinkedList<Route> _routes = new();
    private int _items;
    private int _responses;
    private long _sequence;

    private sealed class Route(long id)
    {
        internal readonly long Id = id;
        internal readonly Dictionary<DiscoveryRequest, Entry> Pages = new();

        // Beyond the replay budget keep only recent cursor guards, never response bodies.
        internal Queue<DiscoveryRequest>? Tail;
        internal DiscoveryRequest? AfterEmpty;

        internal void RememberTail(DiscoveryRequest request, Entry entry)
        {
            Tail ??= new();
            if (Tail.Count == MaxItems) Tail.Dequeue();
            Tail.Enqueue(request);
            AfterEmpty = entry.Count == 0 ? request with { Cursor = entry.Page.Data.NextCursor } : null;
        }
    }

    private sealed record Entry(DiscoverySourceKey Source, DiscoveryPage Page, DateTimeOffset Expires, int Count, long Sequence);

    internal (int Routes, int Responses, int Items) Size
    {
        get { lock (_gate) return (_routes.Count, _responses, _items); }
    }

    internal DiscoveryPage? Find(long routeId, DiscoveryRequest request, DiscoverySourceKey source)
    {
        lock (_gate)
        {
            var node = FindRoute(routeId);
            if (node is null) return null;
            var pages = node.Value.Pages;
            if (!pages.TryGetValue(request, out var entry))
            {
                // A continuation belongs to the exact account/version that supplied that cursor.
                if (request.Cursor is not null && pages.Values.Any(row => row.Source.Id == source.Id && row.Source != source))
                {
                    EvictSource(source.Id);
                    throw new WebDavException("ResourceChanged");
                }
                return null;
            }
            if (entry.Source != source)
            {
                EvictSource(source.Id);
                if (request.Cursor is not null) throw new WebDavException("ResourceChanged");
                return null;
            }
            if (entry.Expires <= DateTimeOffset.UtcNow)
            {
                if (preservePrefix) RemoveRoute(node);
                else Remove(node, request);
                return null;
            }
            if (request.Cursor == null)
            {
                node.Value.Tail?.Clear();
                node.Value.AfterEmpty = null;
            }
            Touch(node);
            return entry.Page;
        }
    }

    internal void Remember(long routeId, DiscoveryRequest request, DiscoverySourceKey source,
        DiscoveryPage page, CancellationToken token)
    {
        int count = page.Count;
        lock (_gate)
        {
            token.ThrowIfCancellationRequested();
            if (!string.IsNullOrWhiteSpace(request.Cursor) && request.Cursor == page.Data.NextCursor)
                throw new WebDavException("PluginInvalid");
            var node = FindRoute(routeId);
            if (node is not null)
            {
                var pages = node.Value.Pages;
                if (request.Cursor is not null)
                {
                    // Validate only a new response. Replaying an accepted cursor on Back is legitimate.
                    string? next = page.Data.NextCursor;
                    if (!string.IsNullOrWhiteSpace(next))
                    {
                        var continuation = request with { Cursor = next };
                        if (pages.ContainsKey(continuation) || node.Value.Tail?.Contains(continuation) == true)
                            throw new WebDavException("PluginInvalid");
                        if (count == 0 && (node.Value.AfterEmpty == request || pages.Any(pair => pair.Value.Count == 0 &&
                            pair.Value.Page.Data.NextCursor == request.Cursor &&
                            pair.Key == (request with { Cursor = pair.Key.Cursor }))))
                            throw new WebDavException("PluginInvalid");
                    }
                }
                if (pages.Remove(request, out var previous)) Subtract(previous);
                Touch(node);
            }
            else node = _routes.AddLast(new Route(routeId));

            if (count > MaxItems)
            {
                if (node.Value.Pages.Count == 0) _routes.Remove(node);
                return; // Never truncate a response merely to make it cacheable.
            }
            var expiry = request.Operation == DiscoveryOperation.Browse
                ? DateTimeOffset.UtcNow + BrowseTtl : DateTimeOffset.MaxValue;
            var entry = new Entry(source, page, expiry, count, ++_sequence);
            // A smaller final page may fit after a miss. Never leave a gap followed
            // by cached data from an older chain.
            if (request.Cursor != null && node.Value.Tail is { Count: > 0 })
            {
                node.Value.RememberTail(request, entry);
                return;
            }
            node.Value.Pages.Add(request, entry);
            _items += count;
            _responses++;
            while (_routes.Count > maxRoutes || _responses > maxResponses || _items > MaxItems)
            {
                var oldest = _routes.First!;
                // A return starts at the head and follows authorized cursors. Dropping
                // the head would turn a single eviction into a miss on every next page.
                if (preservePrefix && _routes.Count <= maxRoutes && (oldest != node || request.Cursor != null))
                {
                    var last = oldest.Value.Pages.MaxBy(static pair => pair.Value.Sequence);
                    if (oldest == node) oldest.Value.RememberTail(last.Key, last.Value);
                    Remove(oldest, last.Key);
                }
                else if (oldest != node) RemoveRoute(oldest);
                else Remove(oldest, oldest.Value.Pages.MinBy(static pair => pair.Value.Sequence).Key);
            }
        }
    }

    // Seed a v3 root expansion with the exact response the user opened. Do not
    // reset its lifetime or the authorization key. Find still validates both.
    internal void ShareFirstPage(long from, long to, DiscoveryRequest request, string cursor)
    {
        lock (_gate)
        {
            if (FindRoute(from) is not { } home || FindRoute(to) is not null ||
                !home.Value.Pages.TryGetValue(request, out var first) ||
                first.Page.Data.NextCursor != cursor || first.Expires <= DateTimeOffset.UtcNow) return;

            Touch(home);
            var target = _routes.AddLast(new Route(to));
            target.Value.Pages.Add(request, first with { Sequence = ++_sequence });
            _items += first.Count;
            _responses++;
            while (_routes.Count > maxRoutes || _responses > maxResponses || _items > MaxItems)
                RemoveRoute(_routes.First!);
        }
    }

    internal void Reconcile(IReadOnlyDictionary<int, DiscoverySourceKey> enabled)
    {
        lock (_gate)
        {
            foreach (var id in _routes.SelectMany(route => route.Pages.Values)
                .Where(entry => !enabled.TryGetValue(entry.Source.Id, out var key) || entry.Source != key)
                .Select(entry => entry.Source.Id).Distinct().ToArray())
                EvictSource(id);
        }
    }

    internal void EvictSource(int id)
    {
        lock (_gate)
        {
            for (var node = _routes.First; node is not null;)
            {
                var next = node.Next;
                foreach (var key in node.Value.Pages.Keys.Where(k => k.SourceId == id).ToArray())
                    Remove(node, key);
                node = next;
            }
        }
    }

    internal void Evict(long id)
    {
        lock (_gate)
        {
            if (FindRoute(id) is { } node) RemoveRoute(node);
        }
    }

    internal void Clear()
    {
        lock (_gate)
        {
            _routes.Clear();
            _items = _responses = 0;
        }
    }

    private LinkedListNode<Route>? FindRoute(long id)
    {
        for (var node = _routes.First; node != null; node = node.Next)
            if (node.Value.Id == id) return node;
        return null;
    }

    private void Touch(LinkedListNode<Route> node)
    {
        if (node == _routes.Last) return;
        _routes.Remove(node);
        _routes.AddLast(node);
    }

    private void Remove(LinkedListNode<Route> node, DiscoveryRequest key)
    {
        if (node.Value.Pages.Remove(key, out var entry)) Subtract(entry);
        if (node.Value.Pages.Count == 0) _routes.Remove(node);
    }

    private void RemoveRoute(LinkedListNode<Route> node)
    {
        foreach (var entry in node.Value.Pages.Values) Subtract(entry);
        _routes.Remove(node);
    }

    private void Subtract(Entry entry)
    {
        _items -= entry.Count;
        _responses--;
    }
}
