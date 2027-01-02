#nullable enable
using CommunityToolkit.Mvvm.Input;
using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using WinUIMusicPlayer.Services.RemoteSources;
using WinUIMusicPlayer.Utils;

namespace WinUIMusicPlayer.ViewModel.Pages;

public sealed record DiscoverDetailLink(string Label, string Glyph, IAsyncRelayCommand Command, bool IsArtist);
public sealed record DiscoverDetailInfo(string Facts, string Description, IReadOnlyList<DiscoverDetailLink> Links);

public sealed partial class DiscoverViewModel
{
    internal event Func<DiscoverItemViewModel, Task>? VideoInfoRequested;
    public bool IsArtistDetail { get; private set => SetProperty(ref field, value); }
    public DiscoverDetailInfo? DefaultDetailInfo => IsLayoutActive ? null : DetailInfo;
    public DiscoverDetailInfo? DetailInfo
    {
        get;
        private set
        {
            if (SetProperty(ref field, value)) OnPropertyChanged(nameof(DefaultDetailInfo));
        }
    }

    private DiscoverDetailInfo? BuildDetailInfo(DiscoverFrame frame, OnDemandItem? meta)
    {
        if (meta?.Details is not { } details || SelectedSource?.Source is not { } source) return null;
        var links = new List<DiscoverDetailLink>(3);
        var revision = _discovery.CatalogRevision;
        void Link(string id, string label, string glyph, string kind = "node")
        {
            if (id.Length == 0 || label.Length == 0) return;
            string title = kind == "node" ? meta.Title + " · " + label : label;
            var command = new AsyncRelayCommand(() =>
                ActionsEnabled && ReferenceEquals(frame, _navigator.Current) && revision == _discovery.CatalogRevision &&
                SelectedSource?.Source == source && !IsLoading && !IsLoadingMore
                    ? OpenAsync(source, kind, id, title, "") : Task.CompletedTask);
            links.Add(new(label, glyph, command, kind == "artist"));
        }
        Link(details.ArtistId, details.ArtistName, "\uE77B", "artist");
        Link(details.AlbumsNode, ToolUtils.GetString("DiscoverScopeAlbums"), "\uE93C");
        Link(details.VideosNode, "MV", "\uE714");
        Link(details.SimilarNode, ToolUtils.GetString("DiscoverSimilarArtists"), "\uE716");
        return details.Facts.Length == 0 && details.Description.Length == 0 && links.Count == 0
            ? null : new(details.Facts, details.Description, links);
    }
}
