using BassPlayerIpc.Shared;
using Microsoft.Extensions.Logging;
using System;
using System.Threading;
using System.Threading.Tasks;
using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.Services.RemoteSources;
using WinUIMusicPlayer.Services.WebDav;
using WinUIMusicPlayer.Utils;

namespace WinUIMusicPlayer.Services;

public sealed partial class RemotePlaybackService
{
    // 播放与候播共用两个租约。旧桥释放前，排队的候播不能再打开第三个读取会话。
    internal sealed class StreamSession
    {
        public readonly Guid Id = Guid.NewGuid();
        public readonly WebDavPlaybackBridge Bridge;
        public readonly PlaybackSource Source;
        public readonly int EffectiveSourceId;
        public readonly CancellationTokenSource Cancel = new();
        public readonly CancellationToken Token;
        public Task Monitor = Task.CompletedTask;
        public Task? Retirement;
        public long Generation;
        public int OwnsCandidateSlot;
        public bool StoredOnDemand;

        public StreamSession(WebDavPlaybackBridge bridge, PlaybackSource source, int effectiveSourceId, bool speculative)
        {
            Bridge = bridge;
            Source = source;
            EffectiveSourceId = effectiveSourceId;
            Token = Cancel.Token;
            OwnsCandidateSlot = speculative ? 1 : 0;
        }
    }

    internal static RemotePlaybackTarget ToPlaybackTarget(WebDavSource source, RemoteTrack track) => new(
        SourceId: source.Id,
        ProviderId: source.EffectiveProviderId,
        TrackHref: track.Href,
        ResourceIdentity: WebDavLibraryService.GetResourceIdentity(track),
        Extension: track.Extension.Length == 0 ? System.IO.Path.GetExtension(track.Href) : "." + track.Extension,
        Length: track.Length,
        ETag: track.ETag,
        Modified: DateTimeOffset.TryParse(track.Modified, out var dt) ? dt : null,
        IsEphemeral: false,
        IsLiveStream: false);

    internal Func<Music, bool, CancellationToken, Task<(WebDavSource Source, RemotePlaybackTarget Target, WebDavEntry Entry,
        Func<long?, long?, bool, CancellationToken, Task<WebDavResponse>> Opener)>>? OpenEphemeralTargetAsync { get; set; }

    private async Task<StreamSession> OpenSessionAsync(Music music, long? generation, CancellationToken token)
    {
        bool speculative = generation is null;
        if (music.IsEphemeralOnline)
        {
            if (await library.FindOnlineDownloadAsync(music, token).ConfigureAwait(false) is { } match &&
                await TryOpenDownloadAsync(match.Source, match.Store, speculative, token).ConfigureAwait(false) is { } local)
                return local;
            var ephemeralOpener = OpenEphemeralTargetAsync ?? throw new WebDavException("SourceUnavailable");
            var (ephemeralSource, ephemeralTarget, ephemeralEntry, opener) = await ephemeralOpener(music, speculative, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            return await OpenTargetSessionAsync(ephemeralSource, ephemeralTarget, ephemeralEntry, opener,
                trackMissing: false, speculative, token).ConfigureAwait(false);
        }
        var (source, track) = await library.ResolveAsync(music).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        bool storedOnDemand = track.SeenRun == "ondemand";
        // 已收藏的点播在探测 Range 时就可能失败。候播在真正交接时才改变当前会话的失败策略。
        if (storedOnDemand && !speculative)
        {
            lock (_gate)
            {
                if (generation == _generation) _activeOnDemand = true;
            }
        }
        var target = ToPlaybackTarget(source, track);
        var session = await TryOpenDownloadAsync(source, library.StoredDownload(source, track), speculative, token)
            .ConfigureAwait(false) ?? await OpenTargetSessionAsync(source, target, WebDavLibraryService.ToEntry(track),
            library.CreateAudioOpener(source, track), track.Missing, speculative, token).ConfigureAwait(false);
        session.StoredOnDemand = storedOnDemand;
        return session;
    }

    private async Task<StreamSession?> TryOpenDownloadAsync(WebDavSource source, PluginDownloadStore? store,
        bool speculative, CancellationToken token)
    {
        if (store == null || await Task.Run(store.TryOpen, token).ConfigureAwait(false) is not { } file) return null;
        // Keep the online queue identity and the same gapless transport. All bytes come from the open local handle.
        var target = new RemotePlaybackTarget(source.Id, source.EffectiveProviderId, store.ResourceId,
            store.ResourceId, System.IO.Path.GetExtension(file.Name), file.Length, "", null, IsEphemeral: true);
        var entry = new WebDavEntry(store.ResourceId, "", false, target.Length, "", null);
        return await OpenTargetSessionAsync(source, target, entry, null, false, speculative, token, file).ConfigureAwait(false);
    }

    private async Task<StreamSession> OpenTargetSessionAsync(
        WebDavSource source,
        RemotePlaybackTarget target,
        WebDavEntry entry,
        Func<long?, long?, bool, CancellationToken, Task<WebDavResponse>>? opener,
        bool trackMissing,
        bool speculative,
        CancellationToken token,
        System.IO.FileStream? download = null)
    {
        bool leased = false, handedOff = false;
        WebDavPlaybackBridge? bridge = null;
        try
        {
            await _sessionSlots.WaitAsync(token).ConfigureAwait(false);
            leased = true;
            token.ThrowIfCancellationRequested();
            bool probeRange = !target.IsLiveStream && target.CanSeek && source.Kind != RemoteSourceKind.WebDav;
            bool cacheOnly = !target.IsEphemeral && (trackMissing || (speculative && library.IsSourceOffline(source.Id)));
            Func<string, CancellationToken, Task<bool>>? bindMediaVersion = null;
            if (!target.IsEphemeral && source.Kind == RemoteSourceKind.Plugin && entry.IsPluginFile &&
                (entry.ETag.Length == 0 || entry.HasMediaVersion))
                bindMediaVersion = (version, ct) => library.TryBindPluginAudioVersionAsync(source, entry, version, ct);

            var session = download != null
                ? RemoteReadSession.FromDownload(download, entry, cache, target.ResourceIdentity, speculative)
                : await RemoteReadSession.CreateAsync(opener!, entry, cache, target.ResourceIdentity, probeRange, token,
                    speculative, cacheOnly: cacheOnly, allowCache: !target.IsEphemeral,
                    bindMediaVersion: bindMediaVersion, configurationRevision: source.ConfigurationRevision,
                    trustWebDavLength: source.Kind == RemoteSourceKind.WebDav && target.CanSeek && !target.IsLiveStream).ConfigureAwait(false);
            bridge = new WebDavPlaybackBridge(session, speculative);
            download = null; // Bridge owns the session and its file from here.
            if (!speculative && !session.HasCompleteCache && library.IsSourceOffline(source.Id) &&
                !await library.EnsureAvailableAsync(source, token).ConfigureAwait(false))
                throw new WebDavException("SourceUnavailable");
            token.ThrowIfCancellationRequested();
            bridge.Start();
            var transport = new StreamSession(bridge, new PlaybackSource
            {
                Kind = PlaybackSourceKind.Http,
                ResourceId = target.ResourceIdentity,
                Location = bridge.Location,
                FileExtension = target.Extension,
                ContentLength = target.IsLiveStream ? -1 : session.Entry.Length,
                ETag = target.IsEphemeral ? "" : session.Entry.ETag,
                CanSeek = !target.IsLiveStream && session.CanSeek
            }, source.Id, speculative);
            handedOff = true;
            return transport;
        }
        finally
        {
            if (!handedOff)
            {
                try
                {
                    if (download != null) await download.DisposeAsync().ConfigureAwait(false);
                    if (bridge is not null) await bridge.DisposeAsync().ConfigureAwait(false);
                }
                finally
                {
                    if (leased) _sessionSlots.Release();
                }
            }
        }
    }

    internal Task<StreamSession> OpenTransitionCandidateAsync(Music music, CancellationToken token)
    {
        lock (_gate)
        {
            if (_shutdown is not null) return Task.FromCanceled<StreamSession>(new CancellationToken(canceled: true));
            var opening = CancellationTokenSource.CreateLinkedTokenSource(token, _candidateLifetime.Token);
            // Register the waiter before scheduling work so shutdown can drain all admitted opens.
            var slot = _candidateSlot.WaitAsync(opening.Token);
            return Task.Run(() => OpenCandidateAsync(music, opening, slot));
        }
    }

    private async Task<StreamSession> OpenCandidateAsync(Music music, CancellationTokenSource opening, Task slot)
    {
        using (opening)
        {
            await slot.ConfigureAwait(false);
            bool handedOff = false;
            try
            {
                var session = await OpenSessionAsync(music, generation: null, opening.Token).ConfigureAwait(false);
                handedOff = true;
                lock (_gate)
                {
                    if (_shutdown is null && !opening.IsCancellationRequested) return _candidate = session;
                }
                await RetireSessionAsync(session, stopEngine: false).ConfigureAwait(false);
                throw new OperationCanceledException(opening.Token);
            }
            finally
            {
                if (!handedOff) _candidateSlot.Release();
            }
        }
    }

    internal Task<StreamReply> QueueTransitionCandidateAsync(StreamSession session, long epoch, long token, bool preserveAlbumBoundary,
        CancellationToken cancellation)
        => _client.QueueNextAsync(session.Id, session.Source, epoch, token, preserveAlbumBoundary, cancellation);

    internal async Task<TransitionNowStatus> StartTransitionCandidateAsync(StreamSession session, long epoch, long token,
        bool preserveAlbumBoundary, CancellationToken cancellation)
    {
        var reply = await _client.TransitionNowAsync(session.Id, session.Source, epoch, token, preserveAlbumBoundary, cancellation);
        return reply.Accepted ? reply.TransitionStatus : TransitionNowStatus.Unavailable;
    }

    internal async Task<TransitionNowStatus> PollTransitionCandidateAsync(StreamSession session, long epoch, long token,
        CancellationToken cancellation)
    {
        var reply = await _client.QueryTransitionAsync(session.Id, epoch, token, cancellation);
        return reply.Accepted ? reply.TransitionStatus : TransitionNowStatus.Unavailable;
    }

    // 在 UI 线程写入远程代次后，旧监控以及其已经排队的状态都不能覆盖新曲目。
    internal long CommitTransition(Music? next, StreamSession? incoming, ProgressSnapshot renderProgress)
    {
        lock (_gate)
        {
            var outgoing = _session;
            _session = incoming;
            long generation = ++_generation;
            ++_intentVersion;
            bool playing = renderProgress.Playing;
            _active = incoming is not null;
            _music = next;
            _activeSourceId = incoming?.EffectiveSourceId ?? 0;
            _activeOnDemand = next?.IsEphemeralOnline == true || incoming?.StoredOnDemand == true;
            _intent = playing;
            _needsRestart = _holdFailedProgress = _resumedOccurrence = false;
            _canResumeOccurrence = incoming is not null;
            _failedPositionMs = _startPositionMs = 0;
            _snapshot = null;
            _engineEpoch = incoming is null ? 0 : renderProgress.Epoch;
            if (incoming is not null)
            {
                incoming.Generation = generation;
                if (ReferenceEquals(_candidate, incoming)) _candidate = null;
                ReleaseCandidateSlot(incoming);
                _playbackOccurrence = generation;
                _confirmedOccurrence = generation;
                _snapshot = renderProgress with { Epoch = -generation, Playing = playing, SeekId = 0, PlaybackId = generation };
            }

            if (outgoing is not null)
            {
                // 精确 ID 已被引擎退役。关闭供数，不再对新时间线发布 Stop。
                var retiring = RetireSessionAsync(outgoing, stopEngine: false);
                _retiring = _retiring.IsCompletedSuccessfully ? retiring : Task.WhenAll(_retiring, retiring);
            }
            return incoming is null ? 0 : generation;
        }
    }

    internal void StartCommittedTransition(Music music, StreamSession session, long generation)
    {
        if (GetProgress() is not { } progress || !IsCurrent(generation)) return;
        session.Bridge.Promote();
        session.Bridge.SetPlaying(progress.Playing);
        if (progress.TotalMs > 0) music.Duration = TimeSpan.FromMilliseconds(progress.TotalMs);
        state.RemotePlaybackStatus = ToolUtils.GetString(progress.Playing ? "WebDavPlaying" : "WebDavPaused");
        if (StartMonitoring(session, music, generation, progress)) PlaybackStarted?.Invoke(music, progress, false);
    }

    internal Task ReleaseTransitionCandidateAsync(StreamSession session) =>
        RetireSessionAsync(session, stopEngine: false);

    private Task RetireSessionAsync(StreamSession session, bool stopEngine)
    {
        lock (_gate)
        {
            if (ReferenceEquals(_candidate, session)) _candidate = null;
            return session.Retirement ??= Task.Run(() => RetireSessionCoreAsync(session, stopEngine));
        }
    }

    private async Task RetireSessionCoreAsync(StreamSession session, bool stopEngine)
    {
        Task cancel = session.Cancel.CancelAsync();
        // Close the transport even if a status callback or native Stop acknowledgement is still pending.
        var bridge = CloseBridgeAsync(session);
        try
        {
            try
            {
                try { await cancel.ConfigureAwait(false); }
                finally { await session.Monitor.ConfigureAwait(false); }
            }
            catch (Exception ex)
            {
                logger.LogWarning("Remote playback monitor cleanup failed: {ExceptionType}", ex.GetType().Name);
            }
            if (stopEngine)
            {
                await _control.WaitAsync().ConfigureAwait(false);
                try { await _client.StopAsync(session.Id).ConfigureAwait(false); }
                catch (Exception) { logger.LogWarning("Remote playback stop was not acknowledged"); }
                finally { _control.Release(); }
            }
        }
        finally
        {
            try { await bridge.ConfigureAwait(false); }
            finally
            {
                session.Cancel.Dispose();
                _sessionSlots.Release();
                ReleaseCandidateSlot(session);
            }
        }
    }

    private async Task CloseBridgeAsync(StreamSession session)
    {
        try { await session.Bridge.DisposeAsync().ConfigureAwait(false); }
        catch (Exception ex)
        {
            logger.LogWarning("Remote playback bridge cleanup failed: {ExceptionType}", ex.GetType().Name);
        }
    }

    private void ReleaseCandidateSlot(StreamSession session)
    {
        if (Interlocked.Exchange(ref session.OwnsCandidateSlot, 0) != 0) _candidateSlot.Release();
    }

    internal Task StopForShutdownAsync()
    {
        lock (_gate) return _shutdown ??= Task.Run(StopForShutdownCoreAsync);
    }

    private async Task StopForShutdownCoreAsync()
    {
        try
        {
            var stop = StopAsync();
            try
            {
                await _candidateLifetime.CancelAsync().ConfigureAwait(false);
                StreamSession? candidate;
                lock (_gate) candidate = _candidate;
                if (candidate is not null) await ReleaseTransitionCandidateAsync(candidate).ConfigureAwait(false);
                // Candidate cancellation can settle on the UI before its transport gives back the lease.
                await _candidateSlot.WaitAsync().ConfigureAwait(false);
                _candidateSlot.Release();
            }
            finally { await stop.ConfigureAwait(false); }
        }
        finally
        {
            _candidateLifetime.Dispose();
            await _client.DisposeAsync().ConfigureAwait(false);
        }
    }
}
