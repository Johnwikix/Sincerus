using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.WinUI;
using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.Utils;
using WinUIMusicPlayer.ViewModel;
using static WinUIMusicPlayer.Utils.ToolUtils;

namespace WinUIMusicPlayer.Services.Automation;

public sealed class PlaybackAutomationService(
    AppViewModel appViewModel,
    PlaybackCommands playbackCommands,
    PlaybackCoordinator coordinator,
    MusicDatabaseService database,
    AppLifecycle lifecycle)
{
    internal async Task<Reply> ExecuteAsync(PlaybackCommand command, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var window = App.MainWindow ?? throw new InvalidDataException("not_ready");
        if (!lifecycle.IsReady || !appViewModel.IsInitialized)
            throw new InvalidDataException("not_ready");

        return await window.DispatcherQueue.EnqueueAsync(async () =>
        {
            token.ThrowIfCancellationRequested();
            if (!lifecycle.IsReady || !appViewModel.IsInitialized)
                throw new InvalidDataException("not_ready");

            if (command.Launch && command.Action == "play")
            {
                if (appViewModel.CurrentPlayingList.Count == 0) return new Reply("queue_empty", Playback: new("play", Status: BuildStatus()));
                if (appViewModel.CurrentPlayingMusic == null) return new Reply("no_playable_items", Playback: new("play", Status: BuildStatus()));
                if (!appViewModel.IsPlaybackEngineReady) return new Reply("device_failed", Playback: new("play", Status: BuildStatus()));
            }
            Reply result = command.Action switch
            {
                "status" => new Reply("ok", Playback: new("status", Status: BuildStatus())),
                "queue-list" => BuildQueueList(command),
                "play" => await ExecuteControlAsync(playbackCommands.PlayCommand.CanExecute(null),
                    () => playbackCommands.PlayCommand.ExecuteAsync(null), "play").ConfigureAwait(true),
                "pause" => await ExecuteControlAsync(playbackCommands.PauseCommand.CanExecute(null),
                    () => playbackCommands.PauseCommand.ExecuteAsync(null), "pause").ConfigureAwait(true),
                "toggle" => await ExecuteControlAsync(playbackCommands.ToggleCommand.CanExecute(null),
                    () => playbackCommands.ToggleCommand.ExecuteAsync(null), "toggle").ConfigureAwait(true),
                "next" => await ExecuteSwitchAsync(1, "next").ConfigureAwait(true),
                "previous" => await ExecuteSwitchAsync(-1, "previous").ConfigureAwait(true),
                "seek" => ExecuteSeek(command),
                "volume" => ExecuteVolume(command),
                "mode" => ExecuteMode(command),
                "start" => await ExecuteStartAsync(command).ConfigureAwait(true),
                "queue-add" => ExecuteQueueAdd(command),
                "queue-remove" => ExecuteQueueRemove(command),
                "queue-reorder" => ExecuteQueueReorder(command),
                "queue-clear" => await ExecuteQueueClearAsync().ConfigureAwait(true),
                _ => throw new InvalidDataException("invalid_arguments")
            };
            if (!command.Launch || result.Code != "ok") return result;

            // The shared play command can finish before the audio process publishes its first acknowledgement.
            // Only observe this occurrence. Never replay a request, or accept a subsequent selection as its result.
            var current = appViewModel.CurrentPlayingMusic;
            if (current == null || command.MusicId is int requested && current.Id != requested)
                return new Reply("no_playable_items", Playback: result.Playback);
            long occurrence = coordinator.LocalPlaybackOccurrence;
            if (!current.IsRemote)
            {
                for (int i = 0; i < 20 && !appViewModel.IsPlaying; i++)
                {
                    if (!lifecycle.IsReady || !appViewModel.IsPlaybackEngineReady ||
                        coordinator.IsFailedLocalOccurrence(occurrence) || occurrence != coordinator.LocalPlaybackOccurrence) break;
                    await Task.Delay(40, token);
                }
                if (occurrence != coordinator.LocalPlaybackOccurrence || current != appViewModel.CurrentPlayingMusic)
                    return new Reply("state_conflict", Playback: new(command.Action, Status: BuildStatus()));
                if (!appViewModel.IsPlaybackEngineReady || coordinator.IsFailedLocalOccurrence(occurrence))
                    return new Reply("device_failed", Playback: new(command.Action, Status: BuildStatus()));
                if (!appViewModel.IsPlaying)
                    return new Reply("not_ready", Playback: new(command.Action, Status: BuildStatus()));
            }
            return new Reply("ok", Playback: new(command.Action, Status: BuildStatus()));
        }).ConfigureAwait(false);
    }

    private async Task<Reply> ExecuteControlAsync(bool canExecute, Func<Task> action, string name)
    {
        if (!canExecute) throw new InvalidDataException("not_ready");
        await action().ConfigureAwait(true);
        return new Reply("ok", Playback: new(name, Status: BuildStatus()));
    }

    private async Task<Reply> ExecuteSwitchAsync(int delta, string name)
    {
        if (!playbackCommands.CanSwitch) throw new InvalidDataException("not_ready");
        if (!await coordinator.TrySwitchAsync(delta).ConfigureAwait(true))
            throw new InvalidDataException("state_conflict");
        return new Reply("ok", Playback: new(name, Status: BuildStatus()));
    }

    private Reply ExecuteSeek(PlaybackCommand command)
    {
        long targetMs = command.PositionMs!.Value;
        if (!playbackCommands.SeekCommand.CanExecute(targetMs))
            throw new InvalidDataException("not_ready");
        var (_, totalMs) = appViewModel.GetDisplayedTimeProgressCache();
        if (totalMs > 0 && targetMs > totalMs) targetMs = totalMs;
        playbackCommands.SeekCommand.Execute(targetMs);
        return new Reply("ok", Playback: new("seek", Status: BuildStatus()));
    }

    private Reply ExecuteVolume(PlaybackCommand command)
    {
        double clamped = Math.Clamp(command.Volume!.Value, 0, 100);
        appViewModel.Volume = clamped;
        return new Reply("ok", Playback: new("volume", Status: BuildStatus()));
    }

    private Reply ExecuteMode(PlaybackCommand command)
    {
        appViewModel.CurrentPlayMode = command.PlayMode switch
        {
            "single" => PlayMode.SingleLoop,
            "list" => PlayMode.ListLoop,
            "random" => PlayMode.RandomLoop,
            "repeat-off" => PlayMode.RepeatOff,
            "no-repeat" => PlayMode.NoRepeat,
            _ => throw new InvalidDataException("invalid_arguments")
        };
        return new Reply("ok", Playback: new("mode", Status: BuildStatus()));
    }

    private async Task<Reply> ExecuteStartAsync(PlaybackCommand command)
    {
        if (!appViewModel.CanStartPlayback)
            throw new InvalidDataException("not_ready");

        if (command.MusicId is int musicId)
        {
            var music = appViewModel.FindById(musicId);
            if (music is null || music.IsDetached || music.IsCueContainer || (music.IsCueTrack && !music.CueMappingActive) || (music.IsMissing && !music.IsRemote))
                throw new InvalidDataException("not_found");

            var queue = appViewModel.State.Queue;
            int index = -1;
            for (int i = 0; i < queue.Playing.Count; i++)
            {
                if (queue.Playing[i].Id != music.Id) continue;
                int req = queue.RequestedVersion(queue.EntryIdAt(i));
                if (req == 0 || req == music.Id)
                {
                    index = i;
                    break;
                }
            }
            long entryId;
            if (index >= 0)
            {
                entryId = queue.EntryIdAt(index);
            }
            else
            {
                var added = queue.InsertAt(queue.Playing.Count, [music], exactFiles: true);
                entryId = added.Length > 0 ? added[0] : 0;
            }
            await coordinator.PlayAsync(music, entryId, exactVersion: true).ConfigureAwait(true);
            return new Reply("ok", Playback: new("start", Status: BuildStatus()));
        }

        if (command.PlaylistId is int playlistId)
        {
            bool exists = appViewModel.AllPlayList.Any(p => p.Id == playlistId);
            if (!exists) throw new InvalidDataException("playlist_not_found");

            var items = database.GetMusicByPlayListIdFromMem(playlistId, sourceScope: -1);
            PlayListMusicItem? target = null;
            if (command.StartEntryId is int startEntryId)
            {
                target = items.FirstOrDefault(i => i.EntryId == startEntryId && !i.IsUnavailable);
            }
            else
            {
                target = items.FirstOrDefault(i => !i.IsUnavailable);
            }
            if (target is null) throw new InvalidDataException(command.Launch && !command.StartEntryId.HasValue
                ? "no_playable_items" : "not_found");
            await MusicCommands.PlayPlaylistEntryAsync(target, playlistItems: items, sourceScope: -1).ConfigureAwait(true);
            return new Reply("ok", Playback: new("start", Status: BuildStatus()));
        }

        if (command.Album is string album)
        {
            string trimmed = album.Trim();
            var tracks = SelectPreferredBrowsableTracks(m => string.Equals(m.Album, trimmed, StringComparison.OrdinalIgnoreCase))
                .OrderBy(m => m.DiskNumber)
                .ThenBy(m => m.TrackNumber)
                .ThenBy(m => m.Id)
                .ToList();
            if (tracks.Count == 0) throw new InvalidDataException(command.Launch ? "no_playable_items" : "not_found");
            appViewModel.SetBrowseQueue(new BulkObservableCollection<Music>(tracks), sourceScope: -1);
            await coordinator.PlayAtAsync(0).ConfigureAwait(true);
            return new Reply("ok", Playback: new("start", Status: BuildStatus()));
        }

        if (command.Artist is string artist)
        {
            string trimmed = artist.Trim();
            var tracks = SelectPreferredBrowsableTracks(m => string.Equals(m.Author, trimmed, StringComparison.OrdinalIgnoreCase))
                .OrderBy(m => m.Album, CjkStringComparer.Instance)
                .ThenBy(m => m.DiskNumber)
                .ThenBy(m => m.TrackNumber)
                .ThenBy(m => m.Id)
                .ToList();
            if (tracks.Count == 0) throw new InvalidDataException(command.Launch ? "no_playable_items" : "not_found");
            appViewModel.SetBrowseQueue(new BulkObservableCollection<Music>(tracks), sourceScope: -1);
            await coordinator.PlayAtAsync(0).ConfigureAwait(true);
            return new Reply("ok", Playback: new("start", Status: BuildStatus()));
        }

        throw new InvalidDataException("invalid_arguments");
    }

    private List<Music> SelectPreferredBrowsableTracks(Func<Music, bool> predicate)
    {
        var seenSongs = new HashSet<int>();
        var result = new List<Music>();
        foreach (var m in appViewModel.SongsSource)
        {
            if (m.IsDetached || m.IsCueContainer || (m.IsCueTrack && !m.CueMappingActive) || (m.IsMissing && !m.IsRemote))
                continue;
            if (!predicate(m)) continue;
            if (m.SongId > 0)
            {
                if (!seenSongs.Add(m.SongId)) continue;
                var preferred = appViewModel.FindDisplayVersion(m.SongId, -1);
                result.Add(preferred ?? m);
            }
            else
            {
                result.Add(m);
            }
        }
        return result;
    }

    private Reply ExecuteQueueAdd(PlaybackCommand command)
    {
        var valid = new List<Music>(command.MusicIds!.Length);
        var invalid = new List<int>();
        int[]? requestedVersions = null;
        foreach (int id in command.MusicIds)
        {
            var music = appViewModel.FindById(id);
            if (music is null || music.IsDetached || music.IsCueContainer || (music.IsMissing && !music.IsRemote))
            {
                invalid.Add(id);
                continue;
            }
            if (music.IsCueTrack)
            {
                requestedVersions ??= new int[command.MusicIds.Length];
                requestedVersions[valid.Count] = music.Id;
            }
            valid.Add(music);
        }

        var queue = appViewModel.State.Queue;
        long[] added = [];
        if (valid.Count > 0)
        {
            int insertIndex;
            if (command.Position.HasValue)
            {
                insertIndex = command.Position.Value;
            }
            else if (command.InsertMode == "next")
            {
                int currentIdx = queue.IndexOf(appViewModel.CurrentPlayingMusic);
                insertIndex = currentIdx < 0 ? queue.Playing.Count : currentIdx + 1;
            }
            else
            {
                insertIndex = queue.Playing.Count;
            }
            added = queue.InsertAt(insertIndex, valid, requestedVersions: requestedVersions);
        }

        return new Reply("ok", Playback: new(
            "queue-add",
            Status: BuildStatus(),
            AddedQueueEntryIds: added.ToList(),
            InvalidMusicIds: invalid.Count > 0 ? invalid : null));
    }

    private Reply ExecuteQueueRemove(PlaybackCommand command)
    {
        int removed = appViewModel.State.Queue.RemoveEntries(command.QueueEntryIds!);
        return new Reply("ok", Playback: new("queue-remove", Status: BuildStatus(), RemovedCount: removed));
    }

    private Reply ExecuteQueueReorder(PlaybackCommand command)
    {
        int updated = appViewModel.State.Queue.ReorderEntries(command.QueueEntryIds!);
        return new Reply("ok", Playback: new("queue-reorder", Status: BuildStatus(), UpdatedCount: updated));
    }

    private async Task<Reply> ExecuteQueueClearAsync()
    {
        coordinator.StopPendingSelection();
        Task<bool> paused = playbackCommands.PauseForQueueClearAsync();
        // 与停止意图在同一轮 UI 调度中清队，等待暂停回执时的新入队不属于本次清理。
        int removed = appViewModel.State.Queue.Clear();
        string code = await paused.ConfigureAwait(true) ? "ok" : "queue_cleared_pause_unconfirmed";
        return new Reply(code, Playback: new("queue-clear", Status: BuildStatus(), RemovedCount: removed));
    }

    private Reply BuildQueueList(PlaybackCommand command)
    {
        var list = appViewModel.CurrentPlayingList;
        var queue = appViewModel.State.Queue;
        int total = list.Count;
        int offset = command.Offset ?? 0;
        int limit = command.Limit ?? 100;
        int end = Math.Min(total, offset + limit);
        long currentEntryId = queue.CurrentEntryId;
        var items = new List<PlaybackQueueItemInfo>(Math.Max(0, end - offset));
        for (int i = offset; i < end; i++)
        {
            var m = list[i];
            long entryId = queue.EntryIdAt(i);
            int plEntry = queue.PlaylistEntry(entryId);
            items.Add(new(
                QueueEntryId: entryId,
                Position: i,
                MusicId: m.Id,
                SongId: m.SongId,
                Title: m.Title ?? "",
                Artist: m.Author ?? "",
                Album: m.Album ?? "",
                DurationMs: Math.Max(0, (long)m.Duration.TotalMilliseconds),
                IsCurrent: entryId != 0 && entryId == currentEntryId,
                SourceId: m.SourceId != 0 ? m.SourceId : null,
                CueTrackNo: m.CueTrackNo != 0 ? m.CueTrackNo : null,
                PlaylistEntryId: plEntry > 0 ? plEntry : null));
        }

        return new Reply("ok", Playback: new(
            "queue-list",
            Status: BuildStatus(),
            Queue: items,
            TotalQueue: total,
            Offset: offset,
            Limit: limit,
            HasMore: offset + items.Count < total));
    }

    private PlaybackStatusInfo BuildStatus()
    {
        var (curMs, totalMs) = appViewModel.GetDisplayedTimeProgressCache();
        var current = appViewModel.State.Playback.DisplayedPlaybackMusic;
        PlaybackTrackBrief? brief = current is null ? null : new(
            MusicId: current.Id,
            SongId: current.SongId,
            Title: current.Title ?? "",
            Artist: current.Author ?? "",
            Album: current.Album ?? "",
            DurationMs: Math.Max(0, (long)current.Duration.TotalMilliseconds),
            SourceId: current.SourceId != 0 ? current.SourceId : null,
            CueTrackNo: current.CueTrackNo != 0 ? current.CueTrackNo : null,
            Format: string.IsNullOrEmpty(current.Extension) ? null : current.Extension.TrimStart('.').ToLowerInvariant(),
            SampleRate: current.SampleRate > 0 ? current.SampleRate : null,
            BitDepth: current.BitDepth > 0 ? current.BitDepth : null,
            BitRate: current.BitRate > 0 ? current.BitRate : null,
            Channels: current.Channel > 0 ? current.Channel : null);

        string mode = appViewModel.CurrentPlayMode switch
        {
            PlayMode.SingleLoop => "single",
            PlayMode.ListLoop => "list",
            PlayMode.RandomLoop => "random",
            PlayMode.RepeatOff => "repeat-off",
            PlayMode.NoRepeat => "no-repeat",
            _ => "list"
        };

        return new(
            EngineReady: appViewModel.IsPlaybackEngineReady,
            IsPlaying: appViewModel.IsPlaying,
            PositionMs: Math.Max(0, curMs),
            DurationMs: Math.Max(0, totalMs),
            Volume: Math.Round(appViewModel.Volume, 2),
            PlayMode: mode,
            QueueCount: appViewModel.CurrentPlayingList.Count,
            QueueIndex: appViewModel.GetSelectedPlaybackIndex(),
            CurrentQueueEntryId: appViewModel.State.Queue.CurrentEntryId,
            CanSeek: appViewModel.CanSeekDisplayedPlayback,
            CanSwitch: playbackCommands.CanSwitch,
            CurrentTrack: brief);
    }
}
