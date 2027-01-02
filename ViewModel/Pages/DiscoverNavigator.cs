#nullable enable
using System;
using System.Collections.Generic;
using WinUIMusicPlayer.Services;

namespace WinUIMusicPlayer.ViewModel.Pages;

internal enum DiscoverRoute { Home, Search, Node, Collection }

// History contains no controls, commands, Music objects, credentials or provider instances.
// The page id owns the data cache. Each visit to that same page gets a different request ticket.
internal sealed class DiscoverFrame(long id, DiscoverRoute route, int sourceId, string scope,
    string query = "", string kind = "", string entityId = "", string title = "", string subtitle = "")
{
    public long Id { get; } = id;
    public DiscoverRoute Route { get; } = route;
    public int SourceId { get; } = sourceId;
    public SourceStamp? ExpectedStamp { get; set; }
    public string Scope { get; set; } = scope;
    public string Query { get; } = query;
    public string Draft { get; set; } = query;
    public string Kind { get; } = kind;
    public string EntityId { get; } = entityId;
    public string Title { get; } = title;
    public string Subtitle { get; } = subtitle;
    public bool IsFlatRoot => Route == DiscoverRoute.Node && EntityId.Length == 0;
    public bool IsDetail => Route is DiscoverRoute.Node or DiscoverRoute.Collection;
    public DiscoverViewport Viewport { get; set; }
    private const int MaxShelfOffsets = 16;
    private Dictionary<(int Source, string Section), double>? _shelfOffsets;

    internal double ShelfOffset(int sourceId, string section) =>
        _shelfOffsets?.GetValueOrDefault((sourceId, section)) ?? 0;

    internal void RememberShelf(int sourceId, string section, double offset)
    {
        if (Route != DiscoverRoute.Home) return;
        var key = (sourceId, section);
        if (offset <= 0 || !double.IsFinite(offset))
        {
            _shelfOffsets?.Remove(key);
            return;
        }
        _shelfOffsets ??= [];
        if (_shelfOffsets.Count < MaxShelfOffsets || _shelfOffsets.ContainsKey(key))
            _shelfOffsets[key] = offset;
    }
    public int RestorePages { get; private set; }
    public int Pages { get; private set; }
    public bool Loaded => Pages != 0;

    // Remember the target independently of partial progress. If a return is
    // interrupted, the original anchor still belongs to the complete list.
    public int BeginVisit(bool restoring)
    {
        RestorePages = restoring ? Math.Max(Pages, RestorePages) : 0;
        return Math.Max(1, RestorePages);
    }

    public void RecordPage(bool append, bool hasMore)
    {
        Pages = append ? Pages + 1 : 1;
        if (!hasMore || Pages >= RestorePages) RestorePages = 0;
    }
}

internal readonly record struct DiscoverViewport(double Offset, int SourceId = 0, string? ItemKind = null,
    string? ItemId = null, int Occurrence = -1, double RelativeTop = 0, double Horizontal = 0,
    string? Focus = null, string? Section = null);

internal sealed class DiscoverNavigator
{
    private const int MaxFrames = 8;
    private readonly List<DiscoverFrame> _stack = new(MaxFrames);
    private long _serial;

    public DiscoverFrame? Current => _stack.Count == 0 ? null : _stack[^1];
    public bool CanGoBack => _stack.Count > 1;

    public void Clear() => _stack.Clear();

    public DiscoverFrame Home(int sourceId, string scope, string draft = "")
    {
        Clear();
        return Push(new(++_serial, DiscoverRoute.Home, sourceId, scope) { Draft = draft });
    }

    public DiscoverFrame Search(int sourceId, string scope, string query, bool drillDown)
    {
        if (!drillDown)
        {
            // A main-window submission leaves the detail stack in one transition.
            while (Current is { IsDetail: true }) _stack.RemoveAt(_stack.Count - 1);
            if (Current?.SourceId != sourceId) Home(sourceId, scope);
            if (Current?.Route == DiscoverRoute.Search) _stack.RemoveAt(_stack.Count - 1);
        }
        return Push(new(++_serial, DiscoverRoute.Search, sourceId, scope, query));
    }

    public DiscoverFrame Open(int sourceId, string scope, string kind, string entityId, string title, string subtitle,
        SourceStamp? expectedStamp = null)
    {
        var route = kind is "node" or "category" ? DiscoverRoute.Node : DiscoverRoute.Collection;
        // An external entity starts without the preceding page's query, even on the same source.
        string query = expectedStamp is null ? Current?.Query ?? "" : "";
        return Push(new(++_serial, route, sourceId, scope, query, kind, entityId, title, subtitle)
        {
            ExpectedStamp = expectedStamp ?? (Current?.SourceId == sourceId ? Current.ExpectedStamp : null)
        });
    }

    public DiscoverFrame ExpandRoot(int sourceId, string scope, string title) =>
        Push(new(++_serial, DiscoverRoute.Node, sourceId, scope, kind: "node", title: title));

    public DiscoverFrame? Back()
    {
        if (!CanGoBack) return null;
        _stack.RemoveAt(_stack.Count - 1);
        return Current;
    }

    private DiscoverFrame Push(DiscoverFrame frame)
    {
        if (_stack.Count == MaxFrames) _stack.RemoveAt(1); // Preserve the root and evict the oldest intermediate route.
        _stack.Add(frame);
        return frame;
    }
}
