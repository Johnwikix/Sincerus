#nullable enable
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.Services;
using WinUIMusicPlayer.Services.Online;

namespace WinUIMusicPlayer.ViewModel.Pages;

// Item and preview references bind an opaque host ticket to a single occurrence.
internal sealed record DiscoverItemTicket(DiscoverActionScope Scope, DiscoverItemViewModel Row, OnlineTrackPayload Track)
{
    internal bool Matches(DiscoverItemViewModel row) =>
        ReferenceEquals(Row, row) && row.Track == Track &&
        (row.LivePreview is not { } music || music.OnlineTrack == Track) &&
        Track.SourceId == Scope.SourceId && Track.ProviderId == Scope.ProviderId &&
        Track.ExternalId == row.Item.Id && Track.IsLiveStream == row.IsLiveStream;
}

/// <summary>将已校验的发现页操作交给播放器或本地编辑服务，不持有页面、路由或条目。</summary>
internal sealed class DiscoverActions(AppViewModel app, PlaybackCoordinator playback, MusicActionUiService? edits)
{
    private readonly object _issuer = new();

    internal void Issue(IReadOnlyList<DiscoverItemViewModel> rows, WebDavSource source, SourceStamp? expected,
        long frame, long revision)
    {
        if (rows.Count == 0 ||
            DiscoverActionScope.Capture(_issuer, frame, revision, source, expected) is not { } scope) return;
        foreach (var row in rows)
        {
            if (!string.IsNullOrWhiteSpace(row.Item.Id))
                row.Ticket = new(scope, row, row.Track);
        }
    }

    internal bool Accepts(DiscoverItemViewModel row, long frame, long revision) =>
        row.Ticket is { } ticket && ticket.Matches(row) &&
        ticket.Scope.Accepts(_issuer, frame, revision, row.Source);

    // Check the current source once. Paging may append batches of the same
    // origin but may never mix in a stale occurrence from another page.
    internal bool AcceptsAll(IReadOnlyList<DiscoverItemViewModel> rows, long frame, long revision)
    {
        if (rows.Count == 0 || !Accepts(rows[0], frame, revision)) return false;
        var scope = rows[0].Ticket!.Scope;
        for (int i = 1; i < rows.Count; i++)
        {
            var row = rows[i];
            if (row.Ticket is not { } ticket || !ticket.Matches(row) || ticket.Scope != scope) return false;
        }
        return true;
    }

    public Task PlayAsync(IReadOnlyList<DiscoverItemViewModel> group, DiscoverItemViewModel clicked)
    {
        if (!app.CanStartPlayback || !clicked.IsPlayable) return Task.CompletedTask;
        var tracks = BuildSelection(group, clicked, out int position);
        return PlaySelectionAsync(tracks, position);
    }

    // 同一首歌可以出现多次。记录过滤后的点击位置，不能按 Music.Id 或曲名反查。
    internal static List<Music> BuildSelection(IReadOnlyList<DiscoverItemViewModel> group,
        DiscoverItemViewModel clicked, out int position)
    {
        position = -1;
        if (!clicked.IsPlayable) return [];
        if (clicked.IsLiveStream)
        {
            foreach (var row in group)
            {
                if (!ReferenceEquals(row, clicked)) continue;
                position = 0;
                return [clicked.PreviewMusic];
            }
            return [];
        }
        var tracks = new List<Music>(group.Count);
        foreach (var row in group)
        {
            if (!row.IsPlayable || row.IsLiveStream) continue;
            if (ReferenceEquals(row, clicked)) position = tracks.Count;
            tracks.Add(row.PreviewMusic);
        }
        return position >= 0 ? tracks : [];
    }

    public Task PlayAllAsync(IReadOnlyList<DiscoverItemViewModel> group) =>
        app.CanStartPlayback ? PlaySelectionAsync(LoadedTracks(group), 0) : Task.CompletedTask;

    public Task PlayPinnedAsync(DiscoverPinnedRadioViewModel item) =>
        app.CanStartPlayback ? PlaySelectionAsync([item.PreviewMusic], 0) : Task.CompletedTask;

    private Task PlaySelectionAsync(List<Music> tracks, int position)
    {
        if (position < 0 || position >= tracks.Count) return Task.CompletedTask;
        app.SetBrowseQueue(new BulkObservableCollection<Music>(tracks), exactFiles: false, sourceScope: -1);
        long entryId = app.State.Queue.SequentialEntryIdAt(position);
        return playback.PlayAsync(tracks[position], entryId);
    }

    public void PlayNext(DiscoverItemViewModel item)
    {
        if (item.IsPlayable) app.State.Queue.InsertNext(app.CurrentPlayingMusic, [item.PreviewMusic]);
    }

    public void QueueAll(IReadOnlyList<DiscoverItemViewModel> group)
    {
        var tracks = LoadedTracks(group);
        if (tracks.Count != 0) app.State.Queue.InsertNext(app.CurrentPlayingMusic, tracks);
    }

    private static List<Music> LoadedTracks(IReadOnlyList<DiscoverItemViewModel> group)
    {
        var tracks = new List<Music>(group.Count);
        foreach (var item in group)
            if (item.IsPlayable) tracks.Add(item.PreviewMusic);
        return tracks;
    }

    public Task ToggleAsync(DiscoverItemViewModel item) =>
        item.CanFavoriteOrPin && edits is not null ? edits.ToggleAsync(item.PreviewMusic) : Task.CompletedTask;

    public Task AddToPlaylistAsync(DiscoverItemViewModel item, CancellationToken token) =>
        item.CanAddToPlaylist && edits is not null
            ? edits.AddToPlaylistAsync([item.PreviewMusic], token: token)
            : Task.CompletedTask;

    public Task UnpinAsync(DiscoverPinnedRadioViewModel item) =>
        edits?.SetPinnedAsync(item.PreviewMusic, false) ?? Task.CompletedTask;
}
