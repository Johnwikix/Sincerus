#nullable enable
using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Text.Json;

namespace WinUIMusicPlayer.Services.SourcePlugins;

public static partial class DiscoverLayoutCompiler
{
    private static void Require(bool valid, string code)
    {
        if (!valid) throw new InvalidLayout(code);
    }

    private static void Limit(bool valid)
    {
        if (!valid) throw new InvalidLayout("LayoutBudget", global: true);
    }

    private static bool IsId(string id) =>
        id.Length is > 0 and <= 32 && char.IsAsciiLetterLower(id[0]) &&
        id.All(static c => char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c) || c is '_' or '-');

    private static void Fields(JsonElement value, params ReadOnlySpan<string> names)
    {
        Require(value.ValueKind == JsonValueKind.Object, "ExpectedObject");
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var property in value.EnumerateObject())
        {
            Require(names.Contains(property.Name), "UnknownField");
            Require(seen.Add(property.Name), "DuplicateField");
        }
    }

    private static JsonElement Array(JsonElement value, string name)
    {
        if (value.ValueKind != JsonValueKind.Object || !value.TryGetProperty(name, out var array) ||
            array.ValueKind != JsonValueKind.Array)
            throw new InvalidLayout("ExpectedArray");
        return array;
    }

    private static string String(JsonElement value, string name, string? fallback = null)
    {
        Require(value.ValueKind == JsonValueKind.Object, "ExpectedObject");
        return value.TryGetProperty(name, out var property) ? Text(property) :
            fallback ?? throw new InvalidLayout("MissingField");
    }

    private static string Text(JsonElement value)
    {
        Require(value.ValueKind == JsonValueKind.String, "ExpectedString");
        string text = value.GetString()!;
        Require(!string.IsNullOrWhiteSpace(text) && !text.Any(char.IsControl), "InvalidText");
        return text;
    }

    private static ImmutableArray<string> Values(JsonElement block, string name, params ReadOnlySpan<string> allowed)
    {
        var result = ImmutableArray.CreateBuilder<string>();
        foreach (var value in Array(block, name).EnumerateArray())
        {
            var entry = Text(value);
            Require(allowed.Contains(entry) && !result.Contains(entry), "InvalidValue");
            result.Add(entry);
        }
        return result.ToImmutable();
    }

    private static DiscoverHeading Heading(JsonElement block, string id)
    {
        Fields(block, "id", "type", "text");
        if (!block.TryGetProperty("text", out var text) || text.ValueKind != JsonValueKind.Object)
            throw new InvalidLayout("HeadingText");
        var labels = ImmutableDictionary.CreateBuilder<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var field in text.EnumerateObject())
        {
            Limit(labels.Count < 16);
            string key = field.Name;
            if (key != "default")
            {
                Require(key.Length is >= 2 and <= 35, "Language");
                var parts = key.Split('-');
                Require(parts[0].Length is 2 or 3 && parts[0].All(char.IsAsciiLetter) &&
                    parts.All(static part => part.Length is >= 1 and <= 8 && part.All(char.IsAsciiLetterOrDigit)), "Language");
            }
            var label = Text(field.Value);
            Limit(label.Length <= 120);
            Require(!labels.ContainsKey(key), "DuplicateLanguage");
            labels.Add(key, label);
        }
        Require(labels.ContainsKey("default"), "MissingDefault");
        return new(id, labels.ToImmutable());
    }

    private static DiscoverLayoutItems Items(JsonElement block, string id, string bind, string route,
        ImmutableArray<string> kinds)
    {
        bool sections = bind == "sections";
        if (sections)
        {
            Fields(block, "id", "type", "bind", "view", "size", "actions", "onItem", "onMore", "overrides");
            Require(String(block, "onMore") == "openNode", "MoreAction");
        }
        else
        {
            Fields(block, "id", "type", "bind", "view", "size", "actions", "onItem", "viewByKind");
        }

        Require(String(block, "onItem") == "primary", "ItemAction");
        var view = View(String(block, "view"), sections);
        int size = CardSize(String(block, "size", "medium"));
        var actions = block.TryGetProperty("actions", out _)
            ? Values(block, "actions", "openAlbum", "queueNext", "favorite", "addToPlaylist")
            : ImmutableArray.Create("openAlbum", "queueNext", "favorite", "addToPlaylist");
        var byKind = ImmutableDictionary.CreateBuilder<string, DiscoverItemView>(StringComparer.Ordinal);
        if (block.TryGetProperty("viewByKind", out var variants))
        {
            Require(route == "search" && variants.ValueKind == JsonValueKind.Object, "SearchView");
            foreach (var pair in variants.EnumerateObject())
            {
                Require(kinds.Contains(pair.Name) && !byKind.ContainsKey(pair.Name), "UnsupportedKind");
                byKind.Add(pair.Name, View(Text(pair.Value), shelf: false));
            }
        }

        var overrides = ImmutableArray.CreateBuilder<DiscoverSectionOverride>();
        if (block.TryGetProperty("overrides", out _))
        {
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var entry in Array(block, "overrides").EnumerateArray())
            {
                Fields(entry, "sectionId", "view", "size");
                var sectionId = String(entry, "sectionId");
                Require(sectionId.Length <= 512 && seen.Add(sectionId), "SectionId");
                var overrideView = entry.TryGetProperty("view", out var v) ? View(Text(v), shelf: true) : view;
                var overrideSize = entry.TryGetProperty("size", out var s) ? CardSize(Text(s)) : size;
                overrides.Add(new(sectionId, overrideView, overrideSize));
            }
        }
        return new(id, bind, view, size, actions, byKind.ToImmutable(), overrides.ToImmutable());
    }

    private static DiscoverItemView View(string view, bool shelf) => view switch
    {
        "list" => DiscoverItemView.List,
        "grid" => DiscoverItemView.Grid,
        "shelf" when shelf => DiscoverItemView.Shelf,
        _ => throw new InvalidLayout("View")
    };

    private static int CardSize(string size) => size switch
    {
        "small" => 128,
        "medium" => 160,
        "large" => 192,
        _ => throw new InvalidLayout("CardSize")
    };
}
