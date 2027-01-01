using System.Collections.Concurrent;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using WinUIMusicPlayer;
using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.Services;
using WinUIMusicPlayer.Services.WebDav;
using WinUIMusicPlayer.Services.RemoteSources;
using WinUIMusicPlayer.ViewModel;
using static WinUIMusicPlayer.Utils.ToolUtils;

Environment.SetEnvironmentVariable("ORIGINALSOUND_IPC_SCOPE", "dav-recovery-" + Guid.NewGuid().ToString("N"));
using var ui = new UiContext();
SynchronizationContext.SetSynchronizationContext(ui);
App.MainWindow.DispatcherQueue.Attach();
Task run = args is ["mixed", string origin, string player, string workspace]
    ? MixedPlaybackChecks.RunAsync(origin, player, workspace)
    : RunAsync();
ui.Run(run);
await run;

static async Task RunAsync()
{
    await OnlineFailureChecksAsync();
    await using var peer = new PlaybackPeer();
    var origin = new Fixture();
    using var transport = new WebDavTransport();
    string directory = Path.Combine(Path.GetTempPath(), "dav-recovery-" + Guid.NewGuid().ToString("N"));
    var cache = new RemoteAudioCache();
    cache.Configure(false, directory, 32L * 1024 * 1024);
    var state = new AppViewModel();
    var network = new Music(1, 10);
    var network2 = new Music(2, 10);
    var local = new Music(3);
    state.CurrentPlayingList = [network, network2, local];
    await using var library = new WebDavLibraryService(new(), transport, cache, NullLogger<WebDavLibraryService>.Instance)
        { Root = origin.Root };
    library.Attach(state);
    var provider = new WebDavSource { Id = 10, Enabled = true };
    network2.IsRemoteCached = true;
    library.Health = SourcePluginHealthState.PluginMissing;
    library.RefreshSourceAvailability([provider]);
    Check(!network.IsPlayable && network2.IsPlayable && local.IsPlayable && library.Connects == 0,
        "removing a provider hides only uncached versions without starting network work");
    provider.Enabled = false;
    library.RefreshSourceAvailability([provider]);
    Check(!network2.IsPlayable, "explicitly disabled sources cannot be played even with cached data");
    provider.Enabled = true;
    library.Health = SourcePluginHealthState.Ready;
    library.RefreshSourceAvailability([provider]);
    Check(network.IsPlayable && network2.IsPlayable && !library.IsSourceOffline(10),
        "the same source and its cached version recover together after approved provider reload");
    network2.IsRemoteCached = false;
    library.MissingAtOrigin = network.Id;
    Check(!await library.CanPlayAsync(network, true, default) && library.Connects == 0,
        "reachable server cannot make an uncached missing track playable or trigger a source probe");
    library.MissingAtOrigin = 0;
    var statistics = new PlaybackStatsService();
    var remote = new RemotePlaybackService(library, cache, state, statistics, NullLogger<RemotePlaybackService>.Instance);
    var player = new BassPlayerCommandService();
    var lifecycle = new AppLifecycle();
    using var coordinator = new PlaybackCoordinator(state, player, statistics, new(lifecycle),
        new(lifecycle, NullLogger<ShutdownCoordinator>.Instance), NullLogger<PlaybackCoordinator>.Instance, remote, library, new IpcService());
    int sourceNotifications = 0;
    network.PropertyChanged += (_, change) =>
    {
        if (change.PropertyName != nameof(Music.IsRemoteOffline)) return;
        Check(App.MainWindow.DispatcherQueue.HasThreadAccess, "song availability notification stays on UI thread");
        sourceNotifications++;
    };
    int failures = 0;
    int confirmedStarts = 0;
    remote.PlaybackStarted += (music, snapshot, _) =>
    {
        Check(App.MainWindow.DispatcherQueue.HasThreadAccess && music.IsRemote && snapshot.Playing && snapshot.Epoch < 0,
            "Last.fm WebDAV confirmation uses actual streaming state and UI dispatcher");
        confirmedStarts++;
    };
    remote.Failed += (_, _, _, _) => failures++;
    state.CurrentPlayingMusic = network;
    state.State.Queue.SelectEntry(state.State.Queue.EntryIdAt(0), network);
    Check(peer.Prepares == 0, "restoring a WebDAV selection does not open its stream before Play");
    await coordinator.ResumeCurrentAsync();
    await WaitAsync(() => state.IsPlaying);
    Check(peer.LastPreparePositionMs == 0, "first explicit Play starts the restored WebDAV track at its beginning");
    Check(confirmedStarts == 1, "first real WebDAV playback confirms one Last.fm occurrence");
    Check((await peer.ReadAsync(0, 1023)).AsSpan().SequenceEqual(origin.Bytes.AsSpan(0, 1024)), "real streaming session supplies origin bytes");
    await origin.DisposeAsync();
    try { await peer.ReadAsync(2 * 1024 * 1024, 2 * 1024 * 1024 + 1023); }
    catch (HttpRequestException) { }
    await WaitAsync(() => state.CurrentPlayingMusic == local);
    Check(library.IsSourceOffline(10) && network.IsRemoteOffline && network2.IsRemoteOffline && sourceNotifications == 1,
        "origin disconnect publishes source and song state through production library");
    Check(player.Played.SequenceEqual([local]) && peer.Prepares == 1 && failures == 1,
        "source read failure advances once to local while decoder still reports Playing");
    int connectsAfterFailure = library.Connects;
    await coordinator.PlayAtAsync(0);
    Check(library.Connects == connectsAfterFailure && state.CurrentPlayingMusic == local,
        "next click within failure deadline does not reconnect the offline source");

    // Seed a complete exact-version cache, with all credential access deliberately rejected.
    cache.Configure(true, directory, 32L * 1024 * 1024);
    await using (var writer = cache.Acquire(network.Path, library.Entry)!)
    {
        for (int offset = 0; offset < origin.Bytes.Length; offset += 65536)
        {
            int count = Math.Min(65536, origin.Bytes.Length - offset);
            Check(writer.TryWrite(offset, origin.Bytes.AsSpan(offset, count)), "cache fixture write");
            while (!writer.Contains(offset, count)) await Task.Delay(1);
        }
    }
    library.RejectCredentials = true;
    await coordinator.PlayAtAsync(0);
    await WaitAsync(() => state.IsPlaying);
    Check(network.IsRemoteCached && network.IsPlayable && library.Connects == connectsAfterFailure,
        "offline cache selection bypasses real availability probe and credential lookup");
    Check((await peer.ReadAsync(0, origin.Bytes.Length - 1)).AsSpan().SequenceEqual(origin.Bytes),
        "real IPC session plays complete cached bytes with origin shut down");
    library.MissingAtOrigin = network.Id;
    Check(await library.CanPlayAsync(network, true, default) && library.Connects == connectsAfterFailure,
        "confirmed missing origin is still playable from the complete file cache");
    library.MissingAtOrigin = 0;
    cache.Clear();
    Check((await peer.ReadAsync(0, 1023)).Length == 1024, "clearing cache preserves current playback lease");
    await coordinator.PlayAsync(local);
    Check(!cache.HasCompleteFile(network.Path, library.Entry), "old cache lease is released after switching local");
    await coordinator.PlayAtAsync(0);
    Check(!network.IsRemoteCached && state.CurrentPlayingMusic == local && library.Connects == connectsAfterFailure,
        "stale cache icon is rechecked and cleared without probing during cooldown");

    // A decoder failure is recoverable but does not prove a source outage.
    var secondOrigin = new Fixture();
    library.Root = secondOrigin.Root;
    library.RejectCredentials = false;
    await coordinator.PlayAsync(network);
    await WaitAsync(() => state.IsPlaying);
    Check(!library.IsSourceOffline(10), "explicit retry bypasses cooldown and restores source status");
    Check(peer.LastPreparePositionMs == 0, "direct WebDAV selection starts at the beginning");
    library.MissingTrack = 99;
    await coordinator.PlayAsync(new Music(99, 10));
    Check(state.CurrentPlayingMusic == network, "failed pending selection preserves current streaming session");
    peer.FailDecoder();
    await WaitAsync(() => state.CurrentPlayingMusic == network2 && peer.Prepares == 4 && state.IsPlaying && state.State.Playback.PendingSelection is null);
    peer.FailDecoder();
    await WaitAsync(() => state.CurrentPlayingMusic == local);
    Check(true, "failed pending selection leaves current session monitoring and recovery alive");
    Check(!library.IsSourceOffline(10) && failures == 3, "decoder failures skip tracks without marking healthy source offline");
    await coordinator.PlayAsync(network);
    await WaitAsync(() => state.IsPlaying);
    await remote.SetIntentAsync(false);
    peer.FailDecoder();
    await WaitAsync(() => failures == 4);
    Check(state.CurrentPlayingMusic == network && !remote.WantsPlay, "failure while paused does not auto-advance or resume playback");
    await remote.StopAsync();
    cache.Clear();
    cache.Configure(false, directory, 32L * 1024 * 1024);
    peer.SetPosition(12000);
    await coordinator.PlayAsync(network);
    await WaitAsync(() => remote.GetProgress()?.CurrentMs == 12000);
    await remote.SetIntentAsync(false);
    await secondOrigin.DisposeAsync();
    try { await peer.ReadAsync(2 * 1024 * 1024, 2 * 1024 * 1024 + 1023); }
    catch (HttpRequestException) { }
    await WaitAsync(() => failures == 5);
    Check(library.IsSourceOffline(10) && !state.IsPlaying, "paused stream failure marks the WebDAV source offline");
    await remote.StopAsync(preserveFailedProgress: true);
    Check(remote.GetProgress()?.CurrentMs == 12000, "stopping an interrupted source keeps its progress snapshot available to the UI");
    await using var recoveredOrigin = new Fixture();
    library.Root = recoveredOrigin.Root;
    long presentedPosition = -1;
    coordinator.TrackStarted += (_, positionMs, _) => presentedPosition = positionMs;
    Task resume = coordinator.ResumeCurrentAsync();
    Check(remote.GetProgress()?.CurrentMs == 12000, "resume request never exposes a zero progress snapshot");
    await resume;
    Check(state.State.Queue.RequestedVersion(state.State.Queue.CurrentEntryId) == 0,
        "resuming an automatic song uses the current file without pinning its future queue occurrence");
    Check(presentedPosition == 12000 && peer.LastPreparePositionMs == 12000, "play after interrupted WebDAV session presents and prepares at the last rendered position");
    await WaitAsync(() => state.IsPlaying && !library.IsSourceOffline(10));
    await coordinator.PlayAsync(network);
    Check(presentedPosition == 0 && peer.LastPreparePositionMs == 0, "explicitly selecting the same song still starts from its beginning");
    await WaitAsync(() => remote.GetProgress()?.CurrentMs == 12000);
    await remote.SetIntentAsync(false);
    peer.SetPosition(0);
    peer.FailDecoder();
    await WaitAsync(() => failures == 6);
    await coordinator.ResumeCurrentAsync();
    Check(peer.LastPreparePositionMs == 12000, "failed decoder reply cannot erase the last rendered position");
    await remote.StopAsync();
    Check(remote.GetProgress() is null, "explicit stop releases the held remote progress snapshot");
    peer.SetPosition(0);
    await coordinator.PlayAsync(network);
    await WaitAsync(() => state.IsPlaying && remote.GetProgress() is { CurrentMs: 0, PlaybackId: > 0 });
    long zeroOccurrence = remote.GetProgress()!.Value.PlaybackId;
    await remote.SetIntentAsync(false);
    await WaitAsync(() => !state.IsPlaying);
    peer.FailDecoder();
    await WaitAsync(() => failures == 7);
    await remote.SetIntentAsync(true);
    Check(remote.NeedsStart && !remote.WantsPlay, "a late Play intent cannot mask a failed stream that needs a retry");
    await coordinator.ResumeCurrentAsync();
    await WaitAsync(() => state.IsPlaying && remote.GetProgress() is { CurrentMs: 0, PlaybackId: > 0 });
    Check(remote.GetProgress()!.Value.PlaybackId == zeroOccurrence, "zero-position remote stream recreation preserves playback occurrence");
    await coordinator.PlayAsync(network);
    await WaitAsync(() => state.IsPlaying && remote.GetProgress() is { CurrentMs: 0, PlaybackId: > 0 });
    Check(remote.GetProgress()!.Value.PlaybackId != zeroOccurrence, "explicit replay receives a different playback occurrence");

    peer.SetPosition(24000);
    await WaitAsync(() => remote.GetProgress()?.CurrentMs == 24000);
    long interruptedOccurrence = remote.GetProgress()!.Value.PlaybackId;
    state.IsPlaying = false;
    await Task.WhenAll(coordinator.DisconnectPlayerAsync(), remote.DisconnectPlayerAsync(preserveProgress: true));
    int starts = statistics.Starts, sessions = statistics.Sessions, flushes = statistics.Flushes, resumes = statistics.Resumes;
    int confirmations = confirmedStarts;
    await coordinator.ResumeCurrentAsync();
    await WaitAsync(() => state.IsPlaying);
    Check(peer.LastPreparePositionMs == 24000 && remote.GetProgress()?.PlaybackId == interruptedOccurrence &&
        confirmedStarts == confirmations + 1, "reconnecting the player resumes the same WebDAV occurrence and notifies subscribers");
    await remote.SetIntentAsync(false);
    await WaitAsync(() => !state.IsPlaying);
    Check(statistics.Starts == starts && statistics.Sessions == sessions && statistics.Flushes == flushes &&
        statistics.Resumes == resumes + 1, "reconnect keeps one listening session without recording another play");
    await coordinator.PlayAsync(network);
    await WaitAsync(() => state.IsPlaying && statistics.Starts == starts + 1);
    Check(statistics.Sessions == sessions + 1 && statistics.Flushes == flushes + 1 &&
        remote.GetProgress()?.PlaybackId != interruptedOccurrence, "explicit replay after recovery counts as a new listen");

    // Lose the player while opening, before the first Playing confirmation of a different occurrence.
    await remote.StopAsync();
    library.SourceKind = RemoteSourceKind.Jellyfin;
    library.Extension = "flac";
    library.Entry = library.Entry with { Href = "/dav/opaque-track-id", Length = -1, ETag = "" };
    var beforeStart = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    library.BlockAudioOpening = beforeStart;
    var unconfirmed = coordinator.PlayAsync(network2);
    await beforeStart.Task.WaitAsync(TimeSpan.FromSeconds(5));
    await Task.WhenAll(coordinator.DisconnectPlayerAsync(), remote.DisconnectPlayerAsync(preserveProgress: true));
    await unconfirmed;
    library.BlockAudioOpening = null;
    await coordinator.ResumeCurrentAsync();
    await WaitAsync(() => state.IsPlaying && statistics.Starts == starts + 2);
    Check(statistics.Sessions == sessions + 2 && statistics.Resumes == resumes + 1,
        "reconnection before Playing records the first successful start once");
    await remote.StopAsync();
    await remote.DisconnectPlayerAsync(preserveProgress: true);
    Check(remote.GetProgress() is null, "a later disconnection cannot revive an already stopped WebDAV occurrence");
    await coordinator.ResumeCurrentAsync();
    await WaitAsync(() => state.IsPlaying && statistics.Starts == starts + 3);
    Check(!remote.IsResumingConfirmedOccurrence, "playing after a normal stop starts a separate occurrence");

    // Hold this UI turn while the real status pipe publishes Ended. Disconnect before dispatching its callback.
    peer.EndTrack();
    Check(SpinWait.SpinUntil(() => remote.GetProgress() is { CurrentMs: 60000, Playing: false },
        TimeSpan.FromSeconds(3)), "the decoder reported Ended before the UI callback");
    await remote.DisconnectPlayerAsync(preserveProgress: true);
    Check(remote.GetProgress() is null, "an in-flight Ended notification cannot restore a completed WebDAV stream");
    peer.SetPosition(0);
    await remote.StopAsync();
    await coordinator.PlayAsync(network);
    await WaitAsync(() => state.IsPlaying && state.State.Playback.CanSeekRemote);
    Check(peer.LastSource is { CanSeek: true, FileExtension: ".flac" } && peer.LastSource.ContentLength == recoveredOrigin.Bytes.Length,
        "catalog stream uses probed size and metadata extension across IPC");
    var segment = await peer.RequestAsync(1024, 2047);
    Check(segment.Status == 206 && segment.Bytes.AsSpan().SequenceEqual(recoveredOrigin.Bytes.AsSpan(1024, 1024)),
        "catalog stream serves the requested range through the real loopback bridge");

    library.SourceKind = RemoteSourceKind.Navidrome;
    library.Entry = library.Entry with { Href = "/dav/no-range" };
    await coordinator.PlayAsync(network2);
    await WaitAsync(() => state.IsPlaying);
    Check(peer.LastSource is { CanSeek: false } && !state.State.Playback.CanSeekRemote,
        "sequential catalog input disables seeking even when length is known");
    var sequential = await peer.RequestAsync(0, 0);
    Check(sequential.Status == 200 && sequential.Bytes.AsSpan().SequenceEqual(recoveredOrigin.Bytes),
        "initial FFmpeg range on a sequential source returns a full response");
    Check((await peer.RequestAsync(1, 2)).Status == 416, "sequential bridge rejects a nonzero range");

    var blockedRead = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    library.BlockAudioOpening = blockedRead;
    var reading = peer.RequestAsync(0, 0);
    await blockedRead.Task.WaitAsync(TimeSpan.FromSeconds(5));
    var stopReceived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    using (var acknowledgeStop = new ManualResetEventSlim())
    {
        peer.StopBarrier = () =>
        {
            stopReceived.TrySetResult();
            if (!acknowledgeStop.Wait(TimeSpan.FromSeconds(8))) throw new TimeoutException("test did not release Stop acknowledgement");
        };
        Task stopping = remote.StopAsync();
        try
        {
            await stopReceived.Task.WaitAsync(TimeSpan.FromSeconds(5));
            try
            {
                await reading.WaitAsync(TimeSpan.FromSeconds(2));
                throw new InvalidOperationException("expected the interrupted bridge read to fail");
            }
            catch (HttpRequestException) { }
            Check(!stopping.IsCompleted, "Stop closes the sequential bridge even while the native acknowledgement is pending");
        }
        finally
        {
            acknowledgeStop.Set();
            await stopping;
            peer.StopBarrier = null;
        }
    }

    int preparesBeforeStop = peer.Prepares;
    var blockedProbe = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    library.BlockAudioOpening = blockedProbe;
    Task opening = coordinator.PlayAsync(network2);
    await blockedProbe.Task.WaitAsync(TimeSpan.FromSeconds(5));
    await remote.StopSourceAsync(11);
    Check(!opening.IsCompleted && remote.IsActive, "disabling another source preserves the in-flight selection");
    await remote.StopSourceAsync(network2.SourceId).WaitAsync(TimeSpan.FromSeconds(5));
    await opening;
    Check(peer.Prepares == preparesBeforeStop && remote.GetProgress() is null,
        "stopping during origin range probing cancels preparation before opening a decoder");

    // Both the occupied candidate and a queued waiter must leave when the service shuts down.
    var stalledCandidate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    library.BlockAudioOpening = stalledCandidate;
    var activeOpening = remote.OpenTransitionCandidateAsync(network, default);
    await stalledCandidate.Task.WaitAsync(TimeSpan.FromSeconds(5));
    var queuedOpening = remote.OpenTransitionCandidateAsync(network2, default);
    await remote.StopForShutdownAsync().WaitAsync(TimeSpan.FromSeconds(5));
    await CheckCancelledAsync(activeOpening);
    await CheckCancelledAsync(queuedOpening);
    await CheckCancelledAsync(remote.OpenTransitionCandidateAsync(network2, default));
    Check(true, "shutdown cancels the active and queued opens and rejects new candidates");

    library.BlockAudioOpening = null;
    var orphan = new RemotePlaybackService(library, cache, state, statistics, NullLogger<RemotePlaybackService>.Instance);
    var openedCandidate = await orphan.OpenTransitionCandidateAsync(network, default);
    await orphan.StopForShutdownAsync().WaitAsync(TimeSpan.FromSeconds(5));
    await orphan.ReleaseTransitionCandidateAsync(openedCandidate);
    using var loopback = new HttpClient { Timeout = TimeSpan.FromSeconds(3) };
    try
    {
        using var response = await loopback.GetAsync(openedCandidate.Source.Location);
        throw new InvalidOperationException("shutdown left the candidate bridge accepting requests");
    }
    catch (HttpRequestException) { }
    Check(true, "shutdown closes a prepared candidate and shares concurrent retirement");
    cache.Clear();
    Console.WriteLine("PASS: remote recovery integration completed");
    await RestoredPluginToggleAsync(peer, recoveredOrigin, ephemeral: true);
    await RestoredPluginToggleAsync(peer, recoveredOrigin, ephemeral: false);
    await DownloadPlaybackAsync(peer, directory);
    await PlaybackAutomationChecks.RunAsync(peer, recoveredOrigin.Root, directory);
}

static async Task DownloadPlaybackAsync(PlaybackPeer peer, string root)
{
    string plugin = Directory.CreateDirectory(Path.Combine(root, "sources", "fixture")).FullName;
    var descriptor = new MusicSourceProviderDescriptor("fixture", false, MusicSourceProviderStatus.Ready, "1", "", "",
        SourceCatalogMode.OnDemand, new Dictionary<string, string>(), new Dictionary<string, string>(),
        MusicSourcePermissions.UserServerDefault, new(Download: true), [], plugin) { SourcesRootDirectory = Path.Combine(root, "sources") };
    var source = new WebDavSource { Id = 17, Kind = RemoteSourceKind.Plugin, ProviderId = descriptor.Id,
        ApprovedPermissionsHash = descriptor.PermissionsHash };
    var store = PluginDownloadStore.For(source, descriptor, "123")!;
    string path = Path.Combine(root, "歌曲 (2).flac");
    var bytes = new byte[128 * 1024];
    new Random(15).NextBytes(bytes);
    "fLaC"u8.CopyTo(bytes);
    await File.WriteAllBytesAsync(path, bytes);
    await store.SaveFolderAsync(root);
    store.Remember(path);

    using var transport = new WebDavTransport();
    var cache = new RemoteAudioCache();
    var state = new AppViewModel();
    var db = new MusicDatabaseService { DownloadSource = source };
    await using var library = new WebDavLibraryService(db, transport, cache, NullLogger<WebDavLibraryService>.Instance)
        { Descriptor = descriptor with { Version = "2" }, RejectCredentials = true };
    library.Attach(state);
    var remote = new RemotePlaybackService(library, cache, state, new(), NullLogger<RemotePlaybackService>.Instance);
    var track = new RemoteTrack { SourceId = source.Id, SeenRun = "ondemand", Href = "123", ResourcePath = "online:17:fixture:123" };
    var row = new Music(0, 17) { OnlineTrack = new(track.ResourcePath, SourceId: 17, ProviderId: "fixture",
        SourceIdentity: OnlineCoverIdentity.CaptureSource(source), ExternalId: "123") };
    var saved = new Music(99, 17);
    library.LiveSources[17] = new(source.Kind, track, _ => throw new InvalidOperationException("probe"),
        (_, _, _, _) => throw new InvalidOperationException("stream"));
    int resolutions = 0;
    remote.OpenEphemeralTargetAsync = (_, _, _) =>
    {
        resolutions++;
        throw new WebDavException("ResourceMissing");
    };
    try
    {
        Check(await library.CanPlayAsync(saved, false, default) && library.Connects == 0,
            "downloaded library entry requires no plugin probe");
        await remote.PlayAsync(row, remote.BeginSelection(row), default);
        Check(resolutions == 0 && (await peer.ReadAsync(4096, 5119)).AsSpan().SequenceEqual(bytes.AsSpan(4096, 1024)),
            "downloaded online occurrence serves a local seek after plugin update, without resolving playback");
        var next = await remote.OpenTransitionCandidateAsync(saved, default);
        try
        {
            using var client = new HttpClient();
            Check(next.StoredOnDemand && next.Source.CanSeek && next.Source.FileExtension == ".flac" &&
                (await client.GetByteArrayAsync(next.Source.Location)).AsSpan().SequenceEqual(bytes),
                "saved occurrence and gapless candidate share the downloaded file");
        }
        finally { await remote.ReleaseTransitionCandidateAsync(next); }
        await remote.StopAsync();
        source.ConfigurationRevision++;
        Check(await library.FindOnlineDownloadAsync(row, default) == null &&
            library.StoredDownload(source, track)!.TryOpen() == null, "account change isolates download records");
        source.ConfigurationRevision--;
        Check(PluginDownloadStore.For(source, descriptor, "124")!.TryOpen() == null,
            "other same-title song cannot reuse another ID");
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddMinutes(-1));
        Check(store.TryOpen() == null, "replaced file rejected even at the same length");
        File.Delete(path);
        await remote.PlayAsync(row, remote.BeginSelection(row), default);
        Check(resolutions == 1, "deleted download falls back to normal online resolution");
    }
    finally { await remote.StopForShutdownAsync(); }
}

static async Task RestoredPluginToggleAsync(PlaybackPeer peer, Fixture origin, bool ephemeral)
{
    using var transport = new WebDavTransport();
    var cache = new RemoteAudioCache();
    var state = new AppViewModel();
    await using var library = new WebDavLibraryService(new(), transport, cache, NullLogger<WebDavLibraryService>.Instance);
    library.Attach(state);
    var statistics = new PlaybackStatsService();
    var remote = new RemotePlaybackService(library, cache, state, statistics, NullLogger<RemotePlaybackService>.Instance);
    var lifecycle = new AppLifecycle();
    lifecycle.TransitionTo(AppPhase.Initializing);
    lifecycle.TransitionTo(AppPhase.Ready);
    using var coordinator = new PlaybackCoordinator(state, new(), statistics, new(lifecycle),
        new(lifecycle, NullLogger<ShutdownCoordinator>.Instance), NullLogger<PlaybackCoordinator>.Instance, remote, library, new IpcService());
    using var services = new ServiceCollection().AddSingleton(remote).AddSingleton(coordinator).BuildServiceProvider();
    using var commands = new PlaybackCommands(lifecycle, state, services);
    var source = new WebDavSource { Id = 11, Kind = RemoteSourceKind.Plugin, ProviderId = "fixture" };
    const string path = "online://11/fixture/4";
    var music = ephemeral
        ? new Music(0, source.Id) { Path = path, OnlineTrack = new(path, SourceId: source.Id, ProviderId: source.ProviderId) }
        : new Music(4, source.Id) { Path = path, SongId = 4 };
    var track = WebDavLibraryService.CreateTrack(source.Id, library.Entry, false, "flac", path);
    track.SeenRun = "ondemand";
    var connection = new WebDavConnection(new Uri(origin.Root), "", "");
    Task<WebDavResponse> Open(long? start, long? end, bool foreground, CancellationToken token) =>
        transport.OpenAsync(connection, track.Href, start, end, foreground, token);
    if (ephemeral)
    {
        var target = RemotePlaybackService.ToPlaybackTarget(source, track) with { IsEphemeral = true };
        Func<long?, long?, bool, CancellationToken, Task<WebDavResponse>> opener = Open;
        remote.OpenEphemeralTargetAsync = (_, _, _) => Task.FromResult((source, target, library.Entry, opener));
    }
    else library.LiveSources[source.Id] = new(source.Kind, track, _ => Task.CompletedTask, Open);

    var queue = state.State.Queue;
    state.CurrentPlayingList = [music];
    queue.RestoreEntries([42], [42], [music.Id], 42);
    state.CurrentPlayingMusic = queue.Playing[0];
    int prepares = peer.Prepares;
    string kind = ephemeral ? "ephemeral" : "saved";
    try
    {
        Check(commands.ToggleCommand.CanExecute(null) && !state.IsPlaying && !remote.IsActive,
            $"restored {kind} plugin item awaits a click without opening a stream");
        await commands.ToggleCommand.ExecuteAsync(null);
        Check(peer.Prepares == prepares + 1 && peer.LastPreparePositionMs == 0 && queue.CurrentEntryId == 42,
            $"first toggle starts the restored {kind} plugin occurrence");
        await WaitAsync(() => state.IsPlaying);
        Check((await peer.ReadAsync(0, 1023)).AsSpan().SequenceEqual(origin.Bytes.AsSpan(0, 1024)),
            $"restored {kind} plugin stream delivers fixture bytes");
        peer.SetPosition(12000);
        await WaitAsync(() => remote.GetProgress()?.CurrentMs == 12000);
        await commands.ToggleCommand.ExecuteAsync(null);
        await WaitAsync(() => !state.IsPlaying && !remote.WantsPlay && remote.GetProgress() is { Playing: false });
        await commands.ToggleCommand.ExecuteAsync(null);
        await WaitAsync(() => state.IsPlaying);
        Check(peer.Prepares == prepares + 1 && statistics.Starts == 1 && remote.GetProgress()?.CurrentMs == 12000,
            $"pause and resume retain the restored {kind} plugin session and position");
        remote.CommitTransition(null, null, remote.GetProgress()!.Value);
        Check(remote.NeedsStart && !remote.WantsPlay, $"a gapless handoff from {kind} to local clears remote play intent");
    }
    finally
    {
        await remote.StopForShutdownAsync();
        peer.SetPosition(0);
    }
}

static async Task OnlineFailureChecksAsync()
{
    using var transport = new WebDavTransport();
    var cache = new RemoteAudioCache();
    var state = new AppViewModel();
    await using var library = new WebDavLibraryService(new(), transport, cache, NullLogger<WebDavLibraryService>.Instance);
    library.Attach(state);
    var statistics = new PlaybackStatsService();
    var remote = new RemotePlaybackService(library, cache, state, statistics, NullLogger<RemotePlaybackService>.Instance);
    var player = new BassPlayerCommandService();
    var lifecycle = new AppLifecycle();
    using var coordinator = new PlaybackCoordinator(state, player, statistics, new(lifecycle),
        new(lifecycle, NullLogger<ShutdownCoordinator>.Instance), NullLogger<PlaybackCoordinator>.Instance, remote, library, new IpcService());
    var restricted = new Music(0, 11) { Path = "online://11/1", OnlineTrack = new("online://11/1") };
    var playable = new Music(1);
    var other = new Music(2);
    string failure = "TrackUnavailable";
    int attempts = 0;
    TaskCompletionSource? release = null;
    remote.OpenEphemeralTargetAsync = async (_, _, _) =>
    {
        Interlocked.Increment(ref attempts);
        // Let an old resolution complete even after cancellation.
        if (release != null) await release.Task.ConfigureAwait(false);
        throw new WebDavException(failure);
    };

    state.CurrentPlayMode = PlayMode.SingleLoop;
    state.CurrentPlayingList = [restricted, restricted, playable];
    await coordinator.PlayAsync(restricted, state.State.Queue.SequentialEntryIdAt(0));
    await WaitAsync(() => state.CurrentPlayingMusic == playable && state.State.Playback.PendingSelection == null);
    Check(attempts == 2 && player.Played.SequenceEqual([playable]) && state.CurrentPlayMode == PlayMode.SingleLoop,
        "direct online selection skips consecutive unavailable occurrences and preserves repeat-one");

    state.CurrentPlayMode = PlayMode.ListLoop;
    state.CurrentPlayingList = [restricted, restricted, restricted];
    attempts = 0;
    await coordinator.PlayAtAsync(1);
    await WaitAsync(() => player.Ends == 1 && state.State.Playback.PendingSelection == null);
    Check(attempts == 3 && !library.IsSourceOffline(11), "all unavailable entries stop after one pass without taking the source offline");

    state.CurrentPlayMode = PlayMode.NoRepeat;
    state.CurrentPlayingList = [playable, restricted];
    await coordinator.PlayAtAsync(1);
    await WaitAsync(() => player.Ends == 2);
    Check(player.Played.Count == 1, "an unavailable last online track does not wrap with repeat off");

    state.CurrentPlayMode = PlayMode.ListLoop;
    state.CurrentPlayingList = [restricted, playable, other];
    foreach (var code in new[] { "ConnectionFailed", "AuthenticationFailed", "ResourceMissing", "SourceUnavailable" })
    {
        failure = code;
        attempts = 0;
        await coordinator.PlayAtAsync(0);
        Check(remote.NeedsStart && attempts == 1 && !library.IsSourceOffline(11) && state.CurrentPlayingMusic == restricted &&
            state.State.Playback.PendingSelection == null && state.State.Shell.InfoBarMessage == code,
            $"online {code} keeps the source available and does not skip the queue");
    }

    failure = "TrackUnavailable";
    release = new(TaskCreationOptions.RunContinuationsAsynchronously);
    attempts = 0;
    var paused = coordinator.PlayAtAsync(0);
    await WaitAsync(() => Volatile.Read(ref attempts) == 1);
    Check(remote.WantsPlay && !remote.NeedsStart, "an opening plugin stream can still be paused");
    await remote.SetIntentAsync(false);
    release.SetResult();
    await paused;
    Check(state.CurrentPlayingMusic == restricted && state.State.Playback.PendingSelection == null && player.Played.Count == 1,
        "a delayed track rejection honors pause");

    release = new(TaskCreationOptions.RunContinuationsAsynchronously);
    attempts = 0;
    var superseded = coordinator.PlayAsync(restricted);
    await WaitAsync(() => Volatile.Read(ref attempts) == 1);
    var replacement = coordinator.PlayAsync(other);
    release.SetResult();
    await Task.WhenAll(superseded, replacement);
    Check(state.CurrentPlayingMusic == other && player.Played.SequenceEqual([playable, other]),
        "a delayed track rejection cannot override a newer selection");

    // Replace the queue between publication of the next pending selection and its deferred work.
    release = null;
    void ReplaceQueue()
    {
        if (state.State.Playback.PendingSelection?.Music == playable) state.CurrentPlayingList = [other, other];
    }
    coordinator.SelectionChanged += ReplaceQueue;
    await coordinator.PlayAsync(restricted);
    await WaitAsync(() => state.State.Playback.PendingSelection == null);
    coordinator.SelectionChanged -= ReplaceQueue;
    Check(state.CurrentPlayingList[0] == other && state.CurrentPlayingMusic == restricted && player.Played.Count == 2,
        "a replacement queue cannot inherit a deferred skip by index");

    // A favorite is a real library version. Its first Range probe can fail before a stream session exists.
    var saved = new Music(4, 12) { Path = "online://12/provider/4", SongId = 4 };
    var row = WebDavLibraryService.CreateTrack(12, library.Entry, false, "mp3", saved.Path);
    row.SeenRun = "ondemand";
    library.LiveSources[12] = new(RemoteSourceKind.Plugin, row, _ => Task.CompletedTask,
        (_, _, _, _) => Task.FromException<WebDavResponse>(new WebDavException(failure)));
    state.CurrentPlayingList = [saved, playable];
    await coordinator.PlayAsync(saved);
    await WaitAsync(() => state.CurrentPlayingMusic == playable && state.State.Playback.PendingSelection == null);
    Check(player.Played.SequenceEqual([playable, other, playable]), "saved on-demand tracks skip on explicit unavailability");
    foreach (var code in new[] { "ConnectionFailed", "AuthenticationFailed" })
    {
        failure = code;
        await coordinator.PlayAtAsync(0);
        Check(remote.NeedsStart && !library.IsSourceOffline(12) && state.CurrentPlayingMusic == saved &&
            state.State.Playback.PendingSelection == null && state.State.Shell.InfoBarMessage == code,
            $"saved on-demand {code} does not mark the source offline or advance");
    }
    await remote.StopForShutdownAsync();
}

static async Task CheckCancelledAsync(Task task)
{
    try { await task.WaitAsync(TimeSpan.FromSeconds(5)); }
    catch (OperationCanceledException) { return; }
    throw new InvalidOperationException("expected remote candidate opening to be cancelled");
}

static async Task WaitAsync(Func<bool> condition)
{
    long deadline = Environment.TickCount64 + 5000;
    while (!condition())
    {
        if (Environment.TickCount64 > deadline) throw new TimeoutException("remote regression condition");
        await Task.Delay(5);
    }
}
static void Check(bool value, string message)
{
    if (!value) throw new Exception(message);
    if (message != "cache fixture write") Console.WriteLine("PASS: " + message);
}

sealed class UiContext : SynchronizationContext, IDisposable
{
    private readonly BlockingCollection<(SendOrPostCallback Callback, object? State)> _queue = new();
    public override void Post(SendOrPostCallback callback, object? state) => _queue.Add((callback, state));
    public void Run(Task task)
    {
        long deadline = Environment.TickCount64 + 90000;
        while (!task.IsCompleted)
        {
            if (Environment.TickCount64 > deadline) throw new TimeoutException("remote regression stalled");
            if (_queue.TryTake(out var item, 50)) item.Callback(item.State);
        }
    }
    public void Dispose() => _queue.Dispose();
}
