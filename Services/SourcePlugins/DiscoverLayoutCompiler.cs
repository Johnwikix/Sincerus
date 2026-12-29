#nullable enable
using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Text.Json;
using WinUIMusicPlayer.Services.RemoteSources;

namespace WinUIMusicPlayer.Services.SourcePlugins;

/// <summary>UI v1 has its own strict, case-sensitive grammar, independent of manifest deserialization.</summary>
public static partial class DiscoverLayoutCompiler
{
    public const int MaxBytes = 64 * 1024;
    private const int MaxPages = 6;
    private const int MaxBlocks = 12;

    // Only fixed diagnostic codes and validated ids may leave the compiler.
    private sealed class InvalidLayout(string code, bool global = false) : Exception(code)
    {
        internal bool Global { get; } = global;
    }

    public static DiscoverLayout Compile(ReadOnlyMemory<byte> utf8, OnDemandCapabilities capabilities,
        IEnumerable<string> exports)
    {
        if (utf8.Length > MaxBytes) return DiscoverLayout.Invalid("LayoutBudget");
        if (utf8.Span.StartsWith("\uFEFF"u8)) utf8 = utf8[3..];
        try
        {
            using var doc = JsonDocument.Parse(utf8, new JsonDocumentOptions { MaxDepth = 12 });
            return CompileRoot(doc.RootElement, capabilities, new HashSet<string>(exports, StringComparer.Ordinal));
        }
        catch (InvalidLayout error) { return DiscoverLayout.Invalid(error.Message); }
        catch (JsonException) { return DiscoverLayout.Invalid("LayoutJson"); }
        catch (InvalidOperationException) { return DiscoverLayout.Invalid("LayoutEncoding"); }
    }

    private static DiscoverLayout CompileRoot(JsonElement root, OnDemandCapabilities caps, HashSet<string> exports)
    {
        Fields(root, "pages");
        var pages = Array(root, "pages");
        Limit(pages.GetArrayLength() is > 0 and <= MaxPages);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var valid = ImmutableDictionary.CreateBuilder<string, DiscoverLayoutPage>(StringComparer.Ordinal);
        var diagnostics = ImmutableArray.CreateBuilder<DiscoverLayoutDiagnostic>();
        var kinds = SearchKinds(caps, exports);
        foreach (var page in pages.EnumerateArray())
        {
            // A missing/ambiguous identity cannot be attributed to just one route.
            if (page.ValueKind != JsonValueKind.Object ||
                page.EnumerateObject().Count(static p => p.NameEquals("id")) != 1)
                throw new InvalidLayout("PageIdentity");
            string route = String(page, "id");
            if (!seen.Add(route)) throw new InvalidLayout("PageIdentity");
            string? blockId = null;
            bool known = route is "home" or "search" or "node" or "artist" or "album" or "playlist";
            try
            {
                if (!known) throw new InvalidLayout("UnknownRoute");
                Fields(page, "id", "data", "blocks");
                string data = String(page, "data");
                Require((route, data) switch
                {
                    ("home", "none") or ("search", "search") => !kinds.IsEmpty,
                    ("home" or "node", "browse") => caps.Browse && exports.Contains("browse"),
                    ("artist" or "album" or "playlist", "collection") => exports.Contains("getCollection"),
                    _ => false
                }, "RouteData");
                valid.Add(route, CompilePage(page, route, data, kinds, ref blockId));
            }
            catch (InvalidLayout error) when (!error.Global)
            {
                diagnostics.Add(new(error.Message, known ? route : null, blockId));
            }
        }

        // Resolve inheritance after both routes have independently passed validation, regardless of JSON order.
        if (valid.TryGetValue("search", out var search) && search.SearchOrder.IsDefault)
        {
            var order = valid.TryGetValue("home", out var home) ? home.SearchOrder : kinds;
            valid["search"] = search with { SearchOrder = order };
        }
        return new(valid.ToImmutable(), diagnostics.ToImmutable());
    }

    private static ImmutableArray<string> SearchKinds(OnDemandCapabilities caps, HashSet<string> exports)
    {
        if (!exports.Contains("search")) return [];
        var kinds = ImmutableArray.CreateBuilder<string>();
        if (caps.SearchTracks) kinds.Add("track");
        if (caps.SearchArtists) kinds.Add("artist");
        if (caps.SearchAlbums) kinds.Add("album");
        if (caps.SearchPlaylists) kinds.Add("playlist");
        if (caps.LiveStreams && caps.SearchRadio) kinds.Add("radio");
        return kinds.ToImmutable();
    }

    private static DiscoverLayoutPage CompilePage(JsonElement page, string route, string data,
        ImmutableArray<string> kinds, ref string? blockId)
    {
        var blocks = Array(page, "blocks");
        int count = blocks.GetArrayLength();
        Limit(count <= MaxBlocks);
        Require(count > 0, "EmptyPage");
        bool hasSearch = false, header = false, bar = false, content = false;
        int headings = 0;
        var ids = new HashSet<string>(StringComparer.Ordinal);
        var result = ImmutableArray.CreateBuilder<DiscoverLayoutBlock>();
        ImmutableArray<string> order = route == "search" ? default : kinds;
        foreach (var block in blocks.EnumerateArray())
        {
            blockId = null;
            string id = String(block, "id");
            Require(IsId(id), "BlockIdentity");
            blockId = id;
            Require(ids.Add(id), "DuplicateBlock");
            string type = String(block, "type");
            switch (type)
            {
                case "heading":
                    Require(++headings <= 2, "HeadingCount");
                    result.Add(Heading(block, id));
                    break;
                case "searchBox":
                    Require(!hasSearch && route is "home" or "search" && !kinds.IsEmpty, "SearchPosition");
                    hasSearch = true;
                    Fields(block, "id", "type", "variant", "order");
                    string variant = String(block, "variant", "compact");
                    Require(variant is "compact" or "centered" or "inline", "SearchVariant");
                    if (variant == "centered" && data != "none") variant = "compact";
                    if (block.TryGetProperty("order", out _))
                    {
                        var requested = Values(block, "order", "track", "artist", "album", "playlist", "radio");
                        order = requested.Where(kinds.Contains).Union(kinds).ToImmutableArray();
                    }
                    result.Add(new DiscoverSearchBox(id, variant));
                    break;
                case "entityHeader":
                    Require(data == "collection" && !header, "HeaderPosition");
                    header = true;
                    Fields(block, "id", "type", "bind", "shape");
                    string shape = String(block, "shape", "square");
                    Require(String(block, "bind") == "meta" && shape is "square" or "circle", "EntityHeader");
                    result.Add(new DiscoverEntityHeader(id, shape == "circle"));
                    break;
                case "actionBar":
                    Require(data == "collection" && !bar, "BarPosition");
                    bar = true;
                    Fields(block, "id", "type", "actions");
                    var actions = Values(block, "actions", "playAll", "queueAllNext");
                    Require(!actions.IsEmpty, "MissingActions");
                    result.Add(new DiscoverActionBar(id, actions));
                    break;
                case "sections":
                case "items":
                    Require(data != "none" && result.Count == count - 1, "ContentPosition");
                    string bind = route == "home" ? "sections" : data == "collection" ? "tracks" : "items";
                    Require(type == (route == "home" ? "sections" : "items") && String(block, "bind") == bind, "Binding");
                    result.Add(Items(block, id, bind, route, kinds));
                    content = true;
                    break;
                default:
                    throw new InvalidLayout("UnknownBlock");
            }
        }

        blockId = null;
        Require(content || data == "none", "MissingContent");
        // A custom layout cannot remove an existing search capability.
        if (route is "home" or "search" && !kinds.IsEmpty && !hasSearch)
            result.Insert(0, new DiscoverSearchBox(HostSearchId(ids), data == "none" ? "centered" : "compact"));
        return new(route, data, result.ToImmutable(), order);
    }

    private static string HostSearchId(HashSet<string> ids)
    {
        string name = "host_search";
        while (ids.Contains(name)) name += "_";
        return name;
    }
}
