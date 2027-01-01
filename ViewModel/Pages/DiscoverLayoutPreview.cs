#nullable enable
using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.Services.SourcePlugins;
using WinUIMusicPlayer.Utils;

namespace WinUIMusicPlayer.ViewModel.Pages;

/// <summary>Projects one already-loaded, single-source response. Never starts requests or mutates a queue.</summary>
internal sealed class DiscoverLayoutPreview
{
    private const int HomeItemBudget = 200;
    public string State { get; private set; } = "ready";
    public string Message { get; private set; } = "";
    public List<DiscoverPreviewPart> Parts { get; } = [];
    public bool Unavailable { get; private set; }

    public static DiscoverLayoutPreview Build(DiscoverLayoutPage page, DiscoverViewModel model, string language)
    {
        var result = new DiscoverLayoutPreview();
        if (model.SelectedSource?.Source is not { } source)
            return result.Fail("error", "DiscoverLayoutUnavailable");

        bool isHome = page.Id == "home";
        bool search = page.Data == "search";
        if (model.SearchGroups.Count > 1 && search) return result.Fail("error", "DiscoverLayoutUnavailable");
        var group = search ? model.SearchGroups.FirstOrDefault() : null;
        IReadOnlyList<DiscoverItemViewModel> rows = search
            ? group?.Items ?? (IReadOnlyList<DiscoverItemViewModel>)Array.Empty<DiscoverItemViewModel>()
            : model.DetailTracks;

        int count = isHome ? 0 : rows.Count;
        if (page.Data == "browse" && isHome)
        {
            foreach (var section in model.BrowseSections)
            {
                if (section.Source.Id != source.Id) return result.Fail("error", "DiscoverLayoutUnavailable");
                count += section.Items.Count;
                if (count > HomeItemBudget) return result.Fail("overflow", "DiscoverLayoutOverflow");
                if (!Valid(section.Items, source)) return result.Fail("error", "DiscoverLayoutUnavailable");
            }
        }
        if (!isHome)
        {
            if (!Valid(rows, source) || group != null && group.Source.Id != source.Id)
                return result.Fail("error", "DiscoverLayoutUnavailable");
        }

        foreach (var block in page.Blocks)
        {
            switch (block)
            {
                case DiscoverHeading heading:
                    result.Parts.Add(new DiscoverPreviewTitle(heading.Localize(language)));
                    break;
                case DiscoverSearchBox box:
                    var scopes = page.SearchOrder.Select(kind => model.ScopeOptions.FirstOrDefault(s => s.Kind == kind))
                        .OfType<DiscoverScopeOption>().ToArray();
                    result.Parts.Add(new DiscoverPreviewSearch(box.Variant, scopes, model.SelectedScope?.Kind, model.SearchQuery));
                    break;
                case DiscoverEntityHeader header:
                    result.Parts.Add(new DiscoverPreviewEntity(model.DetailTitle, model.DetailSubtitle,
                        model.DetailCoverMusic, header.Circle));
                    break;
                case DiscoverActionBar actions when rows.Any(DiscoverPreviewRow.CanPlay):
                    result.Parts.Add(new DiscoverPreviewCommands(actions.Actions));
                    break;
                case DiscoverLayoutItems content when content.Bind == "sections":
                    result.AddSections(model.BrowseSections, content);
                    break;
                // Give the virtualizing panel a viewport while the search is in flight.
                // Deferring the panel itself until data arrives costs another layout frame.
                case DiscoverLayoutItems content when count > 0 || (search && model.IsLoading):
                    var view = content.ViewByKind.GetValueOrDefault(model.SelectedScope?.Kind ?? "", content.View);
                    result.AddItems(content, rows, view, content.CardSize);
                    break;
            }
        }
        result.SetStatus(page, model, count, group);
        return result;
    }

    // Called only for a continuation of the same list. Its prefix was validated on insertion.
    internal static DiscoverLayoutPreview? Append(DiscoverLayoutPage page, DiscoverViewModel model,
        IReadOnlyList<DiscoverItemViewModel> rows, int start)
    {
        if (model.SelectedSource?.Source is not { } source || !Valid(rows, source, start)) return null;
        var result = new DiscoverLayoutPreview();
        result.SetStatus(page, model, rows.Count, null);
        return result;
    }

    private static bool Valid(IReadOnlyList<DiscoverItemViewModel> list, WebDavSource source, int start = 0)
    {
        for (int i = start; i < list.Count; i++)
        {
            var current = list[i].Source;
            if (current.Id != source.Id || current.ProviderId != source.ProviderId ||
                current.ConfigurationRevision != source.ConfigurationRevision) return false;
        }
        return true;
    }

    private void SetStatus(DiscoverLayoutPage page, DiscoverViewModel model, int count,
        DiscoverSearchGroupViewModel? group)
    {
        if (model.IsLoading || model.IsLoadingMore) Fail("loading", "DiscoverLoading");
        else if (model.ErrorMessage.Length > 0 || group?.HasError == true) Fail("error", "DiscoverLayoutLoadFailed");
        else
        {
            bool search = page.Data == "search";
            bool hasMore = page.Id != "home" && (search ? model.HasMoreSearchResults : model.HasMoreDetailTracks);
            if (count == 0 && page.Data != "none" && !hasMore)
                Fail("empty", search ? "DiscoverNoMatches" : "DiscoverEmptyDetail");
        }
    }

    private DiscoverLayoutPreview Fail(string state, string resource)
    {
        Unavailable = resource is "DiscoverLayoutUnavailable" or "DiscoverLayoutOverflow";
        State = state;
        Message = ToolUtils.GetString(resource);
        return this;
    }

    private void AddSections(IReadOnlyList<DiscoverSectionViewModel> sections, DiscoverLayoutItems content)
    {
        // Resolve overrides once. Keep unmentioned sections in provider order, including duplicate source ids.
        var ordered = new Dictionary<string, (int Index, DiscoverSectionOverride Rule)>(StringComparer.Ordinal);
        foreach (var rule in content.Overrides) ordered.Add(rule.SectionId, (ordered.Count, rule));
        foreach (var section in sections.OrderBy(s => ordered.TryGetValue(s.Id, out var match) ? match.Index : int.MaxValue))
        {
            if (section.Items.Count == 0) continue;
            var rule = ordered.TryGetValue(section.Id, out var matched) ? matched.Rule : null;
            AddItems(content, section.Items, rule?.View ?? content.View, rule?.CardSize ?? content.CardSize, section);
        }
    }

    private void AddItems(DiscoverLayoutItems content, IReadOnlyList<DiscoverItemViewModel> items,
        DiscoverItemView view, int size, DiscoverSectionViewModel? section = null)
    {
        var mapped = new List<DiscoverPreviewRow>(items.Count);
        for (int i = 0; i < items.Count; i++) mapped.Add(new(items[i], size, content.Actions));
        Parts.Add(new DiscoverPreviewItems(view, size, mapped, items, section));
    }
}

internal abstract record DiscoverPreviewPart;
internal sealed record DiscoverPreviewTitle(string Text) : DiscoverPreviewPart;
internal sealed record DiscoverPreviewSearch(string Variant, DiscoverScopeOption[] Scopes, string? Kind, string Draft)
    : DiscoverPreviewPart;
internal sealed record DiscoverPreviewEntity(string Title, string Subtitle, Music? Cover, bool Circle) : DiscoverPreviewPart;
internal sealed record DiscoverPreviewCommands(ImmutableArray<string> Actions) : DiscoverPreviewPart;
internal sealed record DiscoverPreviewItems(DiscoverItemView View, int Size, List<DiscoverPreviewRow> Rows,
    IReadOnlyList<DiscoverItemViewModel> Original, DiscoverSectionViewModel? Section) : DiscoverPreviewPart;

public sealed class DiscoverPreviewRow(DiscoverItemViewModel item, int size, ImmutableArray<string> actions)
{
    public DiscoverItemViewModel Item { get; } = item;
    public double Size { get; } = size;
    // Custom cards and rows have one caption line. Keep the original metadata intact.
    public string Caption { get; } = item.Item.Badges is [var badge, ..] && !string.IsNullOrWhiteSpace(badge)
        ? string.IsNullOrWhiteSpace(item.Subtitle) ? badge : $"{badge} · {item.Subtitle}"
        : item.Subtitle;
    internal DiscoverPreviewRow WithItem(DiscoverItemViewModel next) => new(next, (int)Size, actions);
    public bool HasPrimary => CanPlay(Item) || (!Item.IsPlayable &&
        Item.Item.Kind is "artist" or "album" or "playlist" or "node" or "category" or "video" && Item.Item.Id.Length != 0);

    internal static bool CanPlay(DiscoverItemViewModel row) =>
        row.IsPlayable && row.Item.Kind is "track" or "radio" && !string.IsNullOrWhiteSpace(row.Item.Id);

    internal IEnumerable<(string Id, int Slot)> Actions()
    {
        if (!CanPlay(Item)) yield break;
        // Keep the first two slots stable even if one song lacks an album or another action.
        for (int i = 0; i < actions.Length; ++i)
            if (Available(actions[i])) yield return (actions[i], i);
        if (!actions.Contains("favorite") && Available("favorite")) yield return ("favorite", 2);
        if (!actions.Contains("addToPlaylist") && Available("addToPlaylist")) yield return ("addToPlaylist", 2);

        if (Available("download")) yield return ("download", 2);

        bool Available(string action) => action switch
        {
            "download" => Item.CanDownload,
            "openAlbum" => Item.CanOpenAlbum,
            "queueNext" => true,
            "favorite" => Item.CanFavoriteOrPin,
            "addToPlaylist" => Item.CanAddToPlaylist,
            _ => false
        };
    }
}
