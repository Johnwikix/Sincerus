using BassPlayerIpc.Shared;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.Services;
using WinUIMusicPlayer.Services.Automation;
using WinUIMusicPlayer.Services.WebDav;
using WinUIMusicPlayer.ViewModel;
using static WinUIMusicPlayer.Utils.ToolUtils;

internal static class PlaybackAutomationChecks
{
    public static async Task RunAsync(PlaybackPeer peer, string origin, string directory)
    {
        using var transport = new WebDavTransport();
        var cache = new RemoteAudioCache();
        cache.Configure(false, directory, 32L * 1024 * 1024);
        var state = new AppViewModel();
        var database = new MusicDatabaseService();
        await using var library = new WebDavLibraryService(database, transport, cache, NullLogger<WebDavLibraryService>.Instance)
            { Root = origin };
        library.Attach(state);
        var statistics = new PlaybackStatsService();
        var remote = new RemotePlaybackService(library, cache, state, statistics, NullLogger<RemotePlaybackService>.Instance);
        var player = new BassPlayerCommandService { State = state };
        var lifecycle = new AppLifecycle();
        lifecycle.TransitionTo(AppPhase.Initializing);
        lifecycle.TransitionTo(AppPhase.Ready);
        var ipc = new IpcService();
        using var coordinator = new PlaybackCoordinator(state, player, statistics, new(lifecycle),
            new(lifecycle, NullLogger<ShutdownCoordinator>.Instance), NullLogger<PlaybackCoordinator>.Instance, remote, library, ipc);
        player.Coordinator = coordinator;
        using var services = new ServiceCollection().AddSingleton(player).AddSingleton(remote).AddSingleton(coordinator).BuildServiceProvider();
        using var commands = new PlaybackCommands(lifecycle, state, services);
        var host = new PlaybackAutomationService(state, commands, coordinator, database, lifecycle);
        var local = new Music(1);
        var other = new Music(2);
        var stream = new Music(3, 10);
        var cue = new Music(4) { IsCueTrack = true, StartSample = 48_000, EndSample = 528_000, SampleRate = 48_000 };
        var queue = state.State.Queue;
        state.LibrarySongs = [local, other, stream, cue];
        state.CurrentPlayingMusic = local;
        try
        {
            state.CurrentPlayingList = [local];
            state.IsPlaying = false;
            player.ControlSucceeded = false;
            foreach (string control in new[] { "play", "pause", "toggle" })
            {
                var failed = await host.ExecuteAsync(new(control), default);
                Check(failed.Code == "device_failed", $"{control} without an acknowledgement cannot report success");
            }
            player.ControlSucceeded = true;
            bool enginePlaying = true;
            player.OnPlayButton = pauseOnly =>
            {
                enginePlaying = !pauseOnly && (player.LastPlayOnly || !enginePlaying);
                state.IsPlaying = enginePlaying;
                return Task.CompletedTask;
            };
            await ExecuteAsync(new("play"));
            Check(player.LastPlayOnly && enginePlaying, "Play sent before the UI receives the selection state cannot toggle off");
            await ExecuteAsync(new("play"));
            Check(enginePlaying, "An explicit Play is idempotent when already playing");
            await ExecuteAsync(new("toggle"));
            Check(!enginePlaying && !player.LastPlayOnly, "Toggle retains its pause behavior");

            var releaseControl = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            player.OnPlayButton = async pauseOnly =>
            {
                if (!pauseOnly) await releaseControl.Task;
                else player.ControlSucceeded = false;
            };
            var inFlight = commands.PlayCommand.ExecuteAsync(null);
            long previousIntent = commands.IntentVersion;
            var pendingPause = host.ExecuteAsync(new("pause"), default);
            using (var controlTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(5)))
                while (commands.IntentVersion == previousIntent) await Task.Delay(5, controlTimeout.Token);
            Check(!pendingPause.IsCompleted, "Queued CLI pause waits for its own acknowledgement");
            releaseControl.SetResult();
            await inFlight;
            Check((await pendingPause).Code == "device_failed", "A queued command reports its own failure");
            player.ControlSucceeded = true;
            player.OnPlayButton = null;

            foreach (var mode in new[] { PlayMode.ListLoop, PlayMode.RandomLoop })
            {
                state.CurrentPlayMode = mode;
                state.CurrentPlayingList = [local];
                Check(!commands.CanSwitch && !commands.NextCommand.CanExecute(null) && !commands.PreviousCommand.CanExecute(null),
                    "A sole current entry disables manual switching without changing natural repeat behavior");
                await ExpectConflictAsync("next");
                await ExpectConflictAsync("previous");
                Check(player.Played.Count == 0, $"{mode} manual navigation rejects a single entry without replay");
            }
            state.CurrentPlayMode = PlayMode.NoRepeat;
            state.CurrentPlayingList = [local, other];
            Check((await ExecuteAsync(new("previous"))).Status?.QueueIndex == 1 &&
                (await ExecuteAsync(new("next"))).Status?.QueueIndex == 0 && player.Played.SequenceEqual([other, local]),
                "NoRepeat wraps both manual directions and returns the committed selection");
            state.CurrentPlayingList = [local, stream];
            library.MissingTrack = stream.Id;
            await ExpectConflictAsync("next");
            library.MissingTrack = 0;
            Check(state.CurrentPlayingMusic == local, "failed source probe cannot report a successful manual switch");

            // Supersede an accepted selection before its first stream is prepared.
            var originalEntry = library.Entry;
            library.SourceKind = RemoteSourceKind.Jellyfin;
            library.Entry = library.Entry with { Length = -1, ETag = "" };
            var opening = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            library.BlockAudioOpening = opening;
            var superseded = ExpectConflictAsync("next");
            await opening.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await coordinator.PlayAsync(local);
            await superseded;
            library.BlockAudioOpening = null;
            library.Entry = originalEntry;
            library.SourceKind = RemoteSourceKind.WebDav;
            Check(state.CurrentPlayingMusic == local, "superseded switch cannot report the newer selection as its own");

            state.CurrentPlayingList = new(Enumerable.Repeat(local, 50_000));
            int versions = 0, persisted = 0;
            queue.PropertyChanged += (_, change) =>
            {
                if (change.PropertyName == nameof(queue.Version)) versions++;
                if (change.PropertyName == nameof(queue.PersistenceVersion)) persisted++;
            };
            var batch = await ExecuteAsync(new("queue-add", MusicIds: Enumerable.Repeat(cue.Id, 500).ToArray()));
            Check(versions == 1 && persisted == 1 && batch.AddedQueueEntryIds is { Count: 500 } ids &&
                ids.Distinct().Count() == 500 && queue.Playing.Count == 50_500 &&
                ids.All(entry => queue.RequestedVersion(entry) == cue.Id),
                "50k queue plus 500 CUE entries publishes one version and one persistence notification");
            var mixed = await ExecuteAsync(new("queue-add", MusicIds: [999, local.Id, cue.Id, 998, other.Id], Position: 1));
            Check(mixed.InvalidMusicIds is [999, 998] && mixed.AddedQueueEntryIds is { Count: 3 } added &&
                added.Select(queue.RequestedVersion).SequenceEqual([0, cue.Id, 0]) && queue.EntryIdAt(2) == added[1],
                "invalid IDs and ordinary songs keep the requested CUE version aligned");

            state.CurrentPlayingList = [local];
            state.IsPlaying = false;
            var playReply = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var intents = new List<bool>();
            ipc.PauseReply = () =>
            {
                intents.Add(true);
                return Task.FromResult<bool?>(false);
            };
            player.OnPlayButton = async pauseOnly =>
            {
                intents.Add(pauseOnly);
                long stop = coordinator.StopIntentVersion;
                if (!pauseOnly) await playReply.Task;
                if (stop == coordinator.StopIntentVersion) state.IsPlaying = !pauseOnly;
            };
            var play = commands.PlayCommand.ExecuteAsync(null);
            await ExecuteAsync(new("queue-clear"));
            playReply.SetResult();
            await play;
            Check(intents.SequenceEqual([false, true]) && !state.IsPlaying && queue.Playing.Count == 0,
                "queue-clear keeps the explicit pause while a local Play acknowledgement is in flight");
            var launch = await host.ExecuteAsync(new("play", Launch: true), default);
            Check(launch.Code == "queue_empty" && intents.Count == 2,
                "launch does not replay the retained track after the queue was cleared");
            state.CurrentPlayingList = [local];
            await coordinator.PlayAtAsync(0);
            await ExecuteAsync(new("queue-clear"));
            Check(intents.SequenceEqual([false, true, true]), "local selection queued before IsPlaying still receives a pause");

            var pauseStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var pauseReply = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            ipc.PauseReply = async () =>
            {
                pauseStarted.SetResult();
                await pauseReply.Task;
                return false;
            };
            state.CurrentPlayingList = [local];
            var clearing = ExecuteAsync(new("queue-clear"));
            await pauseStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await ExecuteAsync(new("queue-add", MusicIds: [other.Id]));
            pauseReply.SetResult();
            var clearedLocal = await clearing;
            Check(clearedLocal.RemovedCount == 1 && queue.Playing.SequenceEqual([other]),
                "a delayed pause acknowledgement cannot clear a newer queue addition");

            ipc.PauseReply = () => Task.FromResult<bool?>(null);
            var unconfirmed = await host.ExecuteAsync(new("queue-clear"), default);
            Check(unconfirmed is { Code: "queue_cleared_pause_unconfirmed", Playback.RemovedCount: 1 } && queue.Playing.Count == 0,
                "an unconfirmed pause reports that the queue was already cleared");
            ipc.PauseReply = null;
            var delayedPlay = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            player.OnPlayButton = async pauseOnly =>
            {
                intents.Add(pauseOnly);
                if (!pauseOnly) await delayedPlay.Task;
            };
            var oldPlay = commands.PlayCommand.ExecuteAsync(null);
            await ExecuteAsync(new("queue-clear"));
            await ExecuteAsync(new("start", MusicId: other.Id));
            int pendingCalls = intents.Count;
            delayedPlay.SetResult();
            await oldPlay;
            Check(intents.Count == pendingCalls && state.CurrentPlayingMusic == other,
                "a delayed Play acknowledgement cannot pause a newer occurrence");

            state.CurrentPlayingList = [stream];
            library.SourceKind = RemoteSourceKind.Jellyfin;
            library.Entry = library.Entry with { Length = -1, ETag = "" };
            var blocked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            library.BlockAudioOpening = blocked;
            var preparing = coordinator.PlayAtAsync(0);
            await blocked.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await ExecuteAsync(new("queue-clear"));
            await preparing;
            Check(remote.NeedsStart && !remote.WantsPlay,
                "an interrupted remote opening can be resumed after clearing the queue");
            library.BlockAudioOpening = null;
            library.Entry = originalEntry;
            library.SourceKind = RemoteSourceKind.WebDav;

            state.CurrentPlayingList = [stream];
            peer.BufferOnPlay = true;
            await ExecuteAsync(new("play"));
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            while (state.RemotePlaybackStatus != "WebDavBuffering") await Task.Delay(10, timeout.Token);
            Check(!state.IsPlaying && remote.WantsPlay && (await peer.ReadAsync(0, 1023)).Length == 1024,
                "loopback stream is buffering with a live play intent");
            var cleared = await ExecuteAsync(new("queue-clear"));
            Check(cleared.RemovedCount == 1 && !remote.WantsPlay && queue.Playing.Count == 0 &&
                peer.CompleteBuffering() == StreamPhase.Paused, "buffer completion cannot start a cleared stream");
            while (state.RemotePlaybackStatus != "WebDavPaused") await Task.Delay(10, timeout.Token);
            Check(!state.IsPlaying && statistics.Starts == 0, "paused stream never publishes a late playback start");

            await ExecuteAsync(new("play"));
            while (!state.IsPlaying) await Task.Delay(10, timeout.Token);
            Check(remote.WantsPlay && !coordinator.IsStopped, "explicit Play restores normal EOF handling for the retained stream");
            peer.RejectPause = true;
            Check((await host.ExecuteAsync(new("pause"), default)).Code == "device_failed",
                "An unconfirmed remote pause must not report success");
            state.CurrentPlayingList = [stream];
            var rejected = await host.ExecuteAsync(new("queue-clear"), default);
            Check(rejected is { Code: "queue_cleared_pause_unconfirmed", Playback.RemovedCount: 1 } &&
                state.IsPlaying && queue.Playing.Count == 0, "rejected stream pause cannot report a confirmed stop");
            peer.RejectPause = false;

            int changes = 0;
            state.PropertyChanged += (_, changed) =>
            {
                if (changed.PropertyName == nameof(state.IsPlaying)) changes++;
            };
            var statusRead = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseStatus = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            peer.StatusBarrier = () =>
            {
                statusRead.TrySetResult();
                releaseStatus.Task.Wait(TimeSpan.FromSeconds(5));
            };
            await statusRead.Task.WaitAsync(timeout.Token);
            var gate = new TaskCompletionSource<bool?>(TaskCreationOptions.RunContinuationsAsynchronously);
            ipc.PauseReply = () => gate.Task;
            var oldClear = ExecuteAsync(new("queue-clear"));
            while (remote.WantsPlay || coordinator.OutputPause.IsCompleted) await Task.Delay(10, timeout.Token);
            var resume = commands.PlayCommand.ExecuteAsync(null);
            Check(!resume.IsCompleted, "a new remote Play waits for the previous output pause");
            gate.SetResult(false);
            try
            {
                await Task.WhenAll(oldClear, resume).WaitAsync(timeout.Token);
                Check(!state.IsPlaying && changes == 1, "pause is confirmed before the held Playing poll returns");
            }
            finally { releaseStatus.TrySetResult(); }
            while (!state.IsPlaying) await Task.Delay(10, timeout.Token);
            Check(remote.WantsPlay && !coordinator.IsStopped && changes == 2 && statistics.Starts == 1,
                "new Play wins after both pause acknowledgements and a stale poll without duplicate starts");

            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            var stopping = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            peer.StopBarrier = () =>
            {
                stopping.TrySetResult();
                release.Task.Wait(TimeSpan.FromSeconds(5));
            };
            int plays = player.Played.Count;
            using (var request = new CancellationTokenSource())
            {
                var start = host.ExecuteAsync(new("start", MusicId: other.Id, Launch: true), request.Token);
                try
                {
                    await stopping.Task.WaitAsync(limit.Token);
                    request.Cancel();
                    await RequireCancelledAsync(start);
                }
                finally
                {
                    peer.StopBarrier = null;
                    release.TrySetResult();
                }
            }
            await coordinator.PlayAsync(local);
            Check(player.Played.Count == plays + 1 && state.CurrentPlayingMusic == local,
                "disconnect while retiring a remote stream cancels only the pending launch");

            stream.Album = "Missing";
            library.MissingTrack = stream.Id;
            state.IsPlaying = true;
            var unavailable = await host.ExecuteAsync(new("start", Album: stream.Album, Launch: true), limit.Token);
            library.MissingTrack = 0;
            Check(unavailable.Code == "no_playable_items" && state.CurrentPlayingMusic == local,
                "a stale album cannot reuse the previous playing occurrence");

            state.CurrentPlayingList = [other];
            var pending = host.ExecuteAsync(new("start", MusicId: other.Id, Launch: true), limit.Token);
            while (state.CurrentPlayingMusic != other) await Task.Delay(10, limit.Token);
            long occurrence = coordinator.LocalPlaybackOccurrence;
            ipc.Progress = new ProgressSnapshot(0, 1201, 0, 30000, 0, true, PlaybackId: occurrence - 1);
            await Task.Delay(120, limit.Token);
            Check(!pending.IsCompleted, "old Playing and another occurrence cannot confirm launch");
            ipc.Progress = new ProgressSnapshot(0, 1202, 0, 30000, 0, true, PlaybackId: occurrence);
            Check((await pending.WaitAsync(limit.Token)).Code == "ok", "the matching local engine start confirms launch");

            state.CurrentPlayingList = [stream];
            library.SourceKind = RemoteSourceKind.Jellyfin;
            var probing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var finishProbe = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            library.CatalogProbe = token =>
            {
                probing.TrySetResult();
                return finishProbe.Task.WaitAsync(token);
            };
            using (var request = new CancellationTokenSource())
            {
                var start = host.ExecuteAsync(new("start", MusicId: stream.Id, Launch: true), request.Token);
                try
                {
                    await probing.Task.WaitAsync(limit.Token);
                    request.Cancel();
                    await RequireCancelledAsync(start);
                    Check(state.CurrentPlayingMusic == other && state.State.Playback.PendingSelection == null,
                        "disconnect during a shared probe cancels the selection without waiting for the probe");
                }
                finally
                {
                    finishProbe.TrySetResult();
                    library.CatalogProbe = null;
                    library.SourceKind = RemoteSourceKind.WebDav;
                }
            }
            peer.RejectPrepare = true;
            var rejectedOpen = await host.ExecuteAsync(new("start", MusicId: stream.Id, Launch: true), limit.Token);
            peer.RejectPrepare = false;
            Check(rejectedOpen.Code == "device_failed" && !state.IsPlaying, "a rejected remote prepare cannot confirm launch");
            peer.BufferOnPlay = true;
            using (var request = new CancellationTokenSource())
            {
                var buffering = host.ExecuteAsync(new("play", Launch: true), request.Token);
                while (state.RemotePlaybackStatus != "WebDavBuffering") await Task.Delay(10, limit.Token);
                request.Cancel();
                await RequireCancelledAsync(buffering);
                Check(remote.NeedsStart && !remote.WantsPlay, "disconnect retires an unconfirmed buffering launch");
            }
            int beforeRestart = peer.Prepares;
            var starting = host.ExecuteAsync(new("play", Launch: true), limit.Token);
            while (peer.Prepares == beforeRestart || state.RemotePlaybackStatus != "WebDavBuffering") await Task.Delay(10, limit.Token);
            Check(!starting.IsCompleted, "remote buffering does not confirm playback");
            peer.CompleteBuffering();
            Check((await starting.WaitAsync(limit.Token)).Code == "ok", "remote PlaybackStarted confirms the requested occurrence");

            // IPC accepted the request, but the decoder or output failed before the next status poll.
            try
            {
                foreach (string control in new[] { "pause", "toggle", "play" })
                {
                    peer.ControlFailure = control == "pause" ? "ReadFailed" : "OutputFailed";
                    var failed = await host.ExecuteAsync(new(control), limit.Token);
                    Check(failed.Code == "device_failed",
                        $"remote {control} cannot acknowledge an accepted command in the Failed phase");
                }
            }
            finally { peer.ControlFailure = null; }
            await ExecuteAsync(new("pause"));
            await ExecuteAsync(new("play"));
            while (!state.IsPlaying) await Task.Delay(10, limit.Token);
            Check(remote.WantsPlay, "healthy controls after a failed remote acknowledgement still resume playback");

            static async Task RequireCancelledAsync(Task task)
            {
                try { await task.WaitAsync(TimeSpan.FromSeconds(3)); }
                catch (OperationCanceledException) { return; }
                throw new Exception("cancelled launch returned success");
            }
        }
        finally
        {
            await remote.StopForShutdownAsync();
        }

        async Task<PlaybackResult> ExecuteAsync(PlaybackCommand command)
        {
            command.Validate();
            var reply = await host.ExecuteAsync(command, default);
            return reply is { Code: "ok", Playback: { } result } ? result : throw new Exception(reply.Code);
        }

        async Task ExpectConflictAsync(string action)
        {
            try { await ExecuteAsync(new(action)); }
            catch (InvalidDataException ex) when (ex.Message == "state_conflict") { return; }
            throw new Exception($"{action} reported success without a switch");
        }
    }

    internal static async Task CheckNativeClearAsync(string workspace, Func<Task> pause, Func<bool?> playing, CancellationToken token)
    {
        await using var origin = new Fixture();
        using var transport = new WebDavTransport();
        var cache = new RemoteAudioCache();
        cache.Configure(false, workspace, 32L * 1024 * 1024);
        var database = new MusicDatabaseService();
        await using var library = new WebDavLibraryService(database, transport, cache, NullLogger<WebDavLibraryService>.Instance)
        {
            Root = origin.Root,
            SourceKind = RemoteSourceKind.Jellyfin,
            BlockAudioOpening = new(TaskCreationOptions.RunContinuationsAsynchronously)
        };
        library.Entry = library.Entry with { Length = -1, ETag = "" };
        var local = new Music(1);
        var remoteSong = new Music(2, 10);
        var state = new AppViewModel { CurrentPlayingList = [local, remoteSong], CurrentPlayingMusic = local, IsPlaying = true };
        library.Attach(state);
        var stats = new PlaybackStatsService();
        var remote = new RemotePlaybackService(library, cache, state, stats, NullLogger<RemotePlaybackService>.Instance);
        var player = new BassPlayerCommandService { State = state };
        var lifecycle = new AppLifecycle();
        lifecycle.TransitionTo(AppPhase.Initializing);
        lifecycle.TransitionTo(AppPhase.Ready);
        var ipc = new IpcService { PauseReply = async () => { await pause(); return false; } };
        using var coordinator = new PlaybackCoordinator(state, player, stats, new(lifecycle),
            new(lifecycle, NullLogger<ShutdownCoordinator>.Instance), NullLogger<PlaybackCoordinator>.Instance, remote, library, ipc);
        using var services = new ServiceCollection().AddSingleton(player).AddSingleton(remote).AddSingleton(coordinator).BuildServiceProvider();
        using var commands = new PlaybackCommands(lifecycle, state, services);
        var host = new PlaybackAutomationService(state, commands, coordinator, database, lifecycle);
        try
        {
            var pending = coordinator.PlayAtAsync(1);
            await library.BlockAudioOpening.Task.WaitAsync(TimeSpan.FromSeconds(5), token);
            Check(playing() == true && !state.IsPlaying && state.CurrentPlayingMusic == remoteSong,
                "native local output remains active while remote opening reports not playing");
            var result = await host.ExecuteAsync(new("queue-clear"), token);
            await pending.WaitAsync(token);
            while (playing() != false) await Task.Delay(10, token);
            Check(result is { Code: "ok", Playback.RemovedCount: 2 } && remote.NeedsStart && !remote.WantsPlay &&
                state.CurrentPlayingList.Count == 0, "clearing an opening stream pauses the previous native output");
        }
        finally
        {
            await remote.StopForShutdownAsync();
        }
    }

    private static void Check(bool value, string message)
    {
        if (!value) throw new Exception(message);
        Console.WriteLine("PASS: " + message);
    }
}

// Only the host envelope and unrelated playlist/browse operations are adapted here.
namespace WinUIMusicPlayer.Services.Automation
{
    internal sealed record Reply(string Code, PlaybackResult? Playback);
}

namespace WinUIMusicPlayer.Model
{
    public sealed record PlayListMusicItem(int EntryId, bool IsUnavailable);
}

namespace WinUIMusicPlayer.Services
{
    internal static class MusicCommands
    {
        internal static Task<bool> TryPlayPlaylistEntryAsync(PlayListMusicItem target, List<PlayListMusicItem> playlistItems, int sourceScope, CancellationToken request)
            => throw new NotSupportedException();
    }
}

namespace WinUIMusicPlayer.ViewModel
{
    public sealed partial class AppViewModel
    {
        internal void NotifyVersionAvailabilityChanged() { }
        public bool IsInitialized => true;
        public double Volume { get; set; }
        public List<Music> AllPlayList => throw new NotSupportedException();
        public (long, long) GetDisplayedTimeProgressCache() => GetTimeProgressCache();
        public Music? FindDisplayVersion(int songId, int scope) => throw new NotSupportedException();
        public void SetBrowseQueue(BulkObservableCollection<Music> songs, int sourceScope) => CurrentPlayingList = songs;
    }
}

namespace WinUIMusicPlayer.Utils
{
    internal static class CjkStringComparer { public static StringComparer Instance => StringComparer.Ordinal; }
}

namespace CommunityToolkit.WinUI
{
    internal static class AutomationDispatch
    {
        internal static Task<T> EnqueueAsync<T>(this WinUIMusicPlayer.UiQueue queue, Func<Task<T>> operation)
        {
            var result = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
            queue.Post(async () =>
            {
                try { result.SetResult(await operation()); }
                catch (Exception ex) { result.SetException(ex); }
            });
            return result.Task;
        }
    }
}
