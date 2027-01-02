#nullable enable
using System;
using System.Collections.Immutable;
using WinUIMusicPlayer.Services.RemoteSources;

namespace WinUIMusicPlayer.Services.SourcePlugins;

/// <summary>Compiled from one scan snapshot. No JSON DOM, delegates, account or view data survive compilation.</summary>
public sealed record DiscoverLayout(
    ImmutableDictionary<string, DiscoverLayoutPage> Pages,
    ImmutableArray<DiscoverLayoutDiagnostic> Diagnostics) : IDiscoverLayout
{
    public bool IsValid => !Pages.IsEmpty;

    public static DiscoverLayout Invalid(string code) =>
        new(ImmutableDictionary<string, DiscoverLayoutPage>.Empty, [new(code)]);
}

public sealed record DiscoverLayoutDiagnostic(string Code, string? Route = null, string? BlockId = null);

public sealed record DiscoverLayoutPage(string Id, string Data, ImmutableArray<DiscoverLayoutBlock> Blocks,
    ImmutableArray<string> SearchOrder);

public abstract record DiscoverLayoutBlock(string Id);

public sealed record DiscoverHeading(string Id, ImmutableDictionary<string, string> Labels) : DiscoverLayoutBlock(Id)
{
    public string Localize(string language)
    {
        if (Labels.TryGetValue(language, out var label)) return label;
        int dash = language.IndexOf('-');
        return dash > 0 && Labels.TryGetValue(language[..dash], out label) ? label : Labels["default"];
    }
}

public sealed record DiscoverSearchBox(string Id, string Variant) : DiscoverLayoutBlock(Id);
public sealed record DiscoverEntityHeader(string Id, bool Circle) : DiscoverLayoutBlock(Id);
public sealed record DiscoverActionBar(string Id, ImmutableArray<string> Actions) : DiscoverLayoutBlock(Id);

public enum DiscoverItemView { List, Grid, Shelf }

public sealed record DiscoverSectionOverride(string SectionId, DiscoverItemView View, int CardSize);

/// <summary>Primary and section navigation are implicit once the only legal handlers have been checked.</summary>
public sealed record DiscoverLayoutItems(string Id, string Bind, DiscoverItemView View, int CardSize,
    ImmutableArray<string> Actions, ImmutableDictionary<string, DiscoverItemView> ViewByKind,
    ImmutableArray<DiscoverSectionOverride> Overrides) : DiscoverLayoutBlock(Id);
