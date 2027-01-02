#nullable enable
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.Linq;
using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.Services;
using WinUIMusicPlayer.Services.Online;
using WinUIMusicPlayer.Services.RemoteSources;
using WinUIMusicPlayer.Services.SourcePlugins;
using WinUIMusicPlayer.Utils;

namespace WinUIMusicPlayer.ViewModel.Pages;

public sealed record DiscoverSourceOption(int SourceId, string DisplayName, OnDemandCapabilities Capabilities, WebDavSource? Source)
{
    internal DiscoverLayout? Layout { get; init; }
    internal Services.SourceStamp? Stamp { get; init; }
}
public sealed record DiscoverScopeOption(string Kind, string DisplayName);
public sealed record DiscoverQualityOption(string Value, string DisplayName);

public sealed partial class DiscoverItemViewModel : ObservableObject
{
    public WebDavSource Source { get; }
    public OnDemandItem Item { get; }
    internal DiscoverItemTicket? Ticket { get; set; }
    internal OnlineTrackPayload Track { get; }
    private readonly MusicActionProjection? _projection;
    private WeakReference<Music>? _preview;
    private bool _pinned;

    // Realized controls, projection leases and the queue own live Music instances.
    // Scrolling past a row must not retain its cover state or subscriptions.
    internal Music? LivePreview => _preview != null && _preview.TryGetTarget(out var music) ? music : null;
    public Music PreviewMusic
    {
        get
        {
            if (LivePreview is { } current) return current;
            var music = OnlineTrackProjection.ProjectMusic(Source, Item, Track);
            music.IsFavorite = _pinned;
            music.IsFavoriteUnknown = CanFavoriteOrPin && !IsLiveStream;
            if (CanFavoriteOrPin) _projection?.Remember(music, Source);
            if (_preview == null) _preview = new(music);
            else _preview.SetTarget(music);
            return music;
        }
    }
    public string SourceName => Source.Name;
    public string Title => string.IsNullOrWhiteSpace(Item.Title) ? Item.Id : Item.Title;
    public string Subtitle => !string.IsNullOrWhiteSpace(Item.Subtitle) ? Item.Subtitle : Item.Artist;
    public string DurationText => !IsLiveStream && Item.DurationMs > 0
        ? TimeSpan.FromMilliseconds(Item.DurationMs).ToString(Item.DurationMs >= 3600_000 ? @"hh\:mm\:ss" : @"mm\:ss", CultureInfo.InvariantCulture)
        : "";
    public string BadgeText => IsLiveStream
        ? ToolUtils.GetString("LiveStreamBadge")
        : Item.Badges is { Count: > 0 }
            ? Item.Badges[0]
            : Item.BitRate > 0 ? $"{Item.BitRate}k" : "";
    public bool HasBadge => BadgeText.Length > 0;
    public string ActionLabel => $"{ToolUtils.GetString(IsPlayable ? "IconPlay" : "DiscoverOpen")} · {Title}";
    public bool IsPlayable => Item.IsPlayable || Item.Kind is "track" or "radio";
    public bool IsLiveStream => Item.IsLiveStream || string.Equals(Item.Kind, "radio", StringComparison.OrdinalIgnoreCase);
    public bool IsCollection => !IsPlayable || Item.Kind is "album" or "playlist" or "artist" or "category" or "node" or "chart";
    public bool CanFavoriteOrPin => IsPlayable && !string.IsNullOrWhiteSpace(Item.Id);
    public bool CanDownload { get; }
    public bool CanAddToPlaylist => CanFavoriteOrPin && !IsLiveStream && Item.Kind == "track";
    public Music? DownloadMusic => CanDownload ? PreviewMusic : null;
    public Music? DownloadBadgeMusic => DownloadMusic ?? (CanAddToPlaylist ? PreviewMusic : null);
    public string DownloadActionLabel => $"{ToolUtils.GetString("DownloadMusic")} · {Title}";
    public bool CanOpenAlbum { get; }
    public string AlbumActionLabel => $"{ToolUtils.GetString("AlbumDetailTitle")} · {(string.IsNullOrWhiteSpace(Item.Album) ? Title : Item.Album)}";
    public IAsyncRelayCommand<DiscoverItemViewModel> OpenAlbumCommand { get; }
    public string PlaylistActionLabel => $"{ToolUtils.GetString("FlyoutAddToPlaylist")} · {Title}";
    public string FavoriteActionLabel(bool value) => BindUtils.FavoriteActionName(PreviewMusic, value);
    public string FavoriteGlyph(bool value) => BindUtils.FavoriteStateGlyph(PreviewMusic, value);
    public bool IsFavoriteOrPinned
    {
        get => PreviewMusic.IsFavorite;
        set
        {
            _pinned = value;
            if (LivePreview is { } music) music.IsFavorite = value;
        }
    }

    public IAsyncRelayCommand<DiscoverItemViewModel> DownloadCommand { get; }
    public IAsyncRelayCommand<DiscoverItemViewModel> AddToPlaylistCommand { get; }
    public IAsyncRelayCommand<DiscoverItemViewModel> PrimaryActionCommand { get; }
    public IRelayCommand<DiscoverItemViewModel> PlayNextCommand { get; }
    public IAsyncRelayCommand<DiscoverItemViewModel> ToggleFavoriteOrPinCommand { get; }

    internal DiscoverItemViewModel(
        WebDavSource source,
        OnDemandItem item,
        OnlineTrackPayload track,
        MusicActionProjection? projection,
        bool isPinnedOrFav,
        IAsyncRelayCommand<DiscoverItemViewModel> primaryActionCommand,
        IRelayCommand<DiscoverItemViewModel> playNextCommand,
        IAsyncRelayCommand<DiscoverItemViewModel> toggleFavoriteOrPinCommand,
        IAsyncRelayCommand<DiscoverItemViewModel> downloadCommand,
        IAsyncRelayCommand<DiscoverItemViewModel> addToPlaylistCommand,
        IAsyncRelayCommand<DiscoverItemViewModel> openAlbumCommand, bool supportsAlbums, bool supportsDownload)
    {
        Source = source;
        Item = item;
        Track = track;
        _projection = projection;
        _pinned = isPinnedOrFav;
        CanDownload = supportsDownload && CanAddToPlaylist && !track.RequiresMetadataResolution;
        DownloadCommand = downloadCommand;
        AddToPlaylistCommand = addToPlaylistCommand;
        OpenAlbumCommand = openAlbumCommand;
        CanOpenAlbum = supportsAlbums && CanAddToPlaylist && !string.IsNullOrWhiteSpace(item.AlbumId);
        PrimaryActionCommand = primaryActionCommand;
        PlayNextCommand = playNextCommand;
        ToggleFavoriteOrPinCommand = toggleFavoriteOrPinCommand;
    }
}

public sealed class DiscoverSectionViewModel(
    string id,
    string title,
    string style,
    WebDavSource source,
    string? moreNodeId,
    List<DiscoverItemViewModel> items,
    IAsyncRelayCommand<DiscoverSectionViewModel> openMoreCommand)
{
    public string Id { get; } = id;
    public string Title { get; } = title;
    public string Style { get; } = style;
    public WebDavSource Source { get; } = source;
    public string SourceName => Source.Name;
    public bool ShowSourceName => Title != SourceName;
    public string? MoreNodeId { get; } = moreNodeId;
    internal string? FlatRootCursor { get; init; }
    public bool HasMore => !string.IsNullOrWhiteSpace(MoreNodeId) || !string.IsNullOrWhiteSpace(FlatRootCursor);
    public List<DiscoverItemViewModel> Items { get; } = items;
    public IAsyncRelayCommand<DiscoverSectionViewModel> OpenMoreCommand { get; } = openMoreCommand;
}

public sealed partial class DiscoverSearchGroupViewModel(
    WebDavSource source,
    List<DiscoverItemViewModel> items,
    string? nextCursor,
    string? errorMessage,
    bool showViewAllButton,
    IAsyncRelayCommand<DiscoverSearchGroupViewModel> viewAllFromSourceCommand) : ObservableObject
{
    public WebDavSource Source { get; } = source;
    public string SourceName => Source.Name;
    public ObservableCollection<DiscoverItemViewModel> Items { get; } = new(items);
    public string? NextCursor { get; private set; } = nextCursor;

    internal void Append(List<DiscoverItemViewModel> rows, string? cursor)
    {
        bool hadItems = HasItems;
        foreach (var row in rows) Items.Add(row);
        NextCursor = cursor;
        if (hadItems == HasItems) return;
        OnPropertyChanged(nameof(HasItems));
        OnPropertyChanged(nameof(IsEmpty));
    }
    public string ErrorMessage { get; } = errorMessage ?? "";
    public bool HasError => ErrorMessage.Length > 0;
    public bool HasItems => Items.Count > 0;
    public bool IsEmpty => !HasItems && !HasError;
    public bool ShowSourceName { get; init; }
    public bool ShowViewAllButton { get; } = showViewAllButton;
    public IAsyncRelayCommand<DiscoverSearchGroupViewModel> ViewAllFromSourceCommand { get; } = viewAllFromSourceCommand;
}

public sealed class DiscoverPinnedRadioViewModel(
    PinnedRadioStation station,
    WebDavSource source,
    IAsyncRelayCommand<DiscoverPinnedRadioViewModel> playCommand,
    IAsyncRelayCommand<DiscoverPinnedRadioViewModel> unpinCommand)
{
    public PinnedRadioStation Station { get; } = station;
    public Music PreviewMusic { get; } = OnlineTrackProjection.ToEphemeralMusic(station, source);
    public string Name => Station.Name;
    public string Subtitle => string.IsNullOrWhiteSpace(Station.Subtitle) ? Station.Tags : Station.Subtitle;
    public IAsyncRelayCommand<DiscoverPinnedRadioViewModel> PlayCommand { get; } = playCommand;
    public IAsyncRelayCommand<DiscoverPinnedRadioViewModel> UnpinCommand { get; } = unpinCommand;
}

/// <summary>Projects provider data to the precompiled native templates. Only current-page rows are actionable.</summary>
internal sealed class DiscoverPresenter(
    IAsyncRelayCommand<DiscoverItemViewModel> primary,
    IRelayCommand<DiscoverItemViewModel> next,
    IAsyncRelayCommand<DiscoverItemViewModel> favorite,
    IAsyncRelayCommand<DiscoverItemViewModel> download,
    IAsyncRelayCommand<DiscoverItemViewModel> playlist,
    IAsyncRelayCommand<DiscoverItemViewModel> album,
    MusicActionProjection? projection)
{
    public ObservableCollection<DiscoverSectionViewModel> Sections { get; } = [];
    public ObservableCollection<DiscoverSearchGroupViewModel> Groups { get; } = [];
    public ObservableCollection<DiscoverItemViewModel> Tracks { get; } = [];

    public static string? RouteName(DiscoverFrame frame) => frame.Route switch
    {
        DiscoverRoute.Home => "home",
        DiscoverRoute.Search => "search",
        DiscoverRoute.Node => "node",
        DiscoverRoute.Collection when frame.Kind is "artist" or "album" or "playlist" => frame.Kind,
        _ => null
    };

    public static DiscoverLayoutPage? SelectLayout(DiscoverSourceOption? option, DiscoverFrame? frame,
        DiscoverLayoutSettings settings, out bool failed)
    {
        failed = false;
        if (option is not { Source: { } source, Layout: { } layout } ||
            frame == null || frame.SourceId != source.Id || !settings.IsEnabled(source) ||
            RouteName(frame) is not { } route) return null;
        if (layout.Pages.TryGetValue(route, out var page)) return page;
        failed = !layout.IsValid || layout.Diagnostics.Any(d => d.Route == route);
        return null;
    }

    public List<DiscoverItemViewModel> Map(WebDavSource source, IReadOnlyList<OnDemandItem> items,
        bool supportsAlbums, bool supportsDownload, Func<int, string, bool> pinned)
    {
        var result = new List<DiscoverItemViewModel>(items.Count);
        if (items.Count == 0) return result;
        var identity = OnlineCoverIdentity.CaptureSource(source);
        foreach (var item in items)
        {
            bool isPinned = (item.IsLiveStream || item.Kind == "radio") && pinned(source.Id, item.Id);
            var track = OnlineTrackProjection.CreatePayload(source, item, identity);
            result.Add(new DiscoverItemViewModel(source, item, track, projection, isPinned,
                primary, next, favorite, download, playlist, album, supportsAlbums, supportsDownload));
        }
        return result;
    }

    public void Clear()
    {
        Groups.Clear();
        Sections.Clear();
        Tracks.Clear();
    }

    // Avoid replacing the group or copying the already loaded rows during pagination.
    public void PresentSearch(WebDavSource source, List<DiscoverItemViewModel> rows, string? cursor,
        IAsyncRelayCommand<DiscoverSearchGroupViewModel> more, bool append)
    {
        if (!append)
        {
            Groups.Clear();
            Groups.Add(new(source, rows, cursor, null, false, more));
            return;
        }
        Groups[0].Append(rows, cursor);
    }

    public IReadOnlyList<DiscoverItemViewModel>? GroupOf(DiscoverItemViewModel item, bool detail, bool search)
    {
        if (detail) return Tracks.Contains(item) ? Tracks : null;
        if (search)
        {
            foreach (var group in Groups)
                if (group.Items.Contains(item)) return group.Items;
        }
        else
        {
            foreach (var section in Sections)
                if (section.Items.Contains(item)) return section.Items;
        }
        return null;
    }
}
