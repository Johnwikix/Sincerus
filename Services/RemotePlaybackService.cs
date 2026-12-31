using BassPlayerIpc.Shared;
using CommunityToolkit.WinUI;
using Microsoft.Extensions.Logging;
using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.Services.WebDav;
using WinUIMusicPlayer.Utils;
using WinUIMusicPlayer.ViewModel;

namespace WinUIMusicPlayer.Services;

/// <summary>远程播放控制与供数生命周期。会话身份隔离迟到状态，显式意图独立于实际缓冲状态。</summary>
public sealed partial class RemotePlaybackService(WebDavLibraryService library, RemoteAudioCache cache,
    AppViewModel state, PlaybackStatsService statistics, ILogger<RemotePlaybackService> logger)
{
    private readonly StreamingClient _client = new();
    private readonly SemaphoreSlim _switch = new(1, 1);
    private readonly SemaphoreSlim _control = new(1, 1);
    private readonly object _gate = new();
    private readonly SemaphoreSlim _sessionSlots = new(2, 2);
    private readonly SemaphoreSlim _candidateSlot = new(1, 1);
    private readonly CancellationTokenSource _candidateLifetime = new();
    private StreamSession? _session;
    private StreamSession? _candidate;
    private CancellationTokenSource? _opening;
    private Task _retiring = Task.CompletedTask;
    private Task? _shutdown;
    private long _generation, _intentVersion, _seekId, _engineEpoch;
    private long _playbackOccurrence, _confirmedOccurrence;
    private long _failedPositionMs, _startPositionMs;
    private bool _intent, _active, _needsRestart, _holdFailedProgress;
    private bool _canResumeOccurrence, _resumedOccurrence;
    private ProgressSnapshot? _snapshot;
    private Music? _music;
    private int _activeSourceId;
    private bool _activeOnDemand;
    public event Action? Ended;
    internal event Action<ProgressSnapshot>? PlaybackCompleted;
    internal event Action<long, long, long>? TransitionCommitted;
    internal event Func<bool>? ReconcileTransition;
    public event Action<Music, ProgressSnapshot, bool>? PlaybackStarted;
    public event Action<Music, long, bool, string>? Failed;
    internal bool IsResumingConfirmedOccurrence
    {
        get { lock (_gate) return _resumedOccurrence && _confirmedOccurrence == _playbackOccurrence; }
    }

    public bool IsActive { get { lock (_gate) return _active; } }
    // 首次恢复、断流待重试或已交接给本地时，切换按钮应发起播放。正在打开的远程会话仍可暂停。
    public bool WantsPlay { get { lock (_gate) return _active && !_needsRestart && _intent; } }
    public bool NeedsStart { get { lock (_gate) return !_active || _needsRestart; } }
    public ProgressSnapshot? GetProgress() => GetProgress(default);

    internal ProgressSnapshot? GetProgress(ProgressSnapshot engineProgress)
    {
        lock (_gate)
        {
            if (!_active && !_holdFailedProgress) return null;
            var progress = _snapshot ?? new ProgressSnapshot(0, -_generation, _failedPositionMs, 0, Stopwatch.GetTimestamp(), false);
            if (engineProgress.TransitionToken == 0 || engineProgress.Epoch != _engineEpoch) return progress;
            // The display occurrence keeps its remote identity. Only the matching mix clock comes from IPC.
            return progress with
            {
                TransitionToken = engineProgress.TransitionToken,
                TransitionEpoch = engineProgress.TransitionEpoch,
                TransitionCurrentMs = engineProgress.TransitionCurrentMs,
                TransitionTotalMs = engineProgress.TransitionTotalMs,
                TransitionPlaybackRate = engineProgress.TransitionPlaybackRate
            };
        }
    }

    internal bool IsEngineEpoch(long epoch)
    {
        lock (_gate) return _active && _engineEpoch == epoch;
    }

    public long BeginSelection(Music music, bool resumeInterrupted = false)
    {
        lock (_gate)
        {
            bool sameTrack = ReferenceEquals(_music, music) ||
                (music.Id > 0 && _music?.Id == music.Id) ||
                (music.IsEphemeralOnline && _music?.IsEphemeralOnline == true &&
                    string.Equals(music.OnlineTrack!.IdentityKey, _music.OnlineTrack!.IdentityKey, StringComparison.Ordinal));
            _resumedOccurrence = resumeInterrupted && _needsRestart && _canResumeOccurrence && sameTrack && !music.IsLiveStream;
            _engineEpoch = 0;
            _startPositionMs = _resumedOccurrence ? _failedPositionMs : 0;
            long totalMs = _snapshot?.TotalMs ?? (long)music.Duration.TotalMilliseconds;
            _music = music;
            _activeSourceId = music.SourceId > 0 ? music.SourceId : 0;
            _activeOnDemand = music.IsEphemeralOnline;
            _failedPositionMs = 0;
            _active = true;
            _needsRestart = false;
            _holdFailedProgress = false;
            _canResumeOccurrence = true;
            _intent = true;
            _intentVersion++;
            long generation = ++_generation;
            if (!_resumedOccurrence) _playbackOccurrence = generation;
            _snapshot = _startPositionMs > 0
                ? new ProgressSnapshot(0, -generation, _startPositionMs, Math.Max(0, totalMs),
                    Stopwatch.GetTimestamp(), false, PlaybackId: _playbackOccurrence) : null;
            return generation;
        }
    }
    public async Task PlayAsync(Music music, long generation, CancellationToken token)
    {
        await _switch.WaitAsync(token).ConfigureAwait(false);
        StreamSession? opened = null;
        using var opening = CancellationTokenSource.CreateLinkedTokenSource(token);
        CancellationToken sessionToken = default;
        try
        {
            lock (_gate)
            {
                if (_shutdown is not null || generation != _generation) return;
                _opening = opening;
            }
            await StopSessionCoreAsync().ConfigureAwait(false);
            opening.Token.ThrowIfCancellationRequested();
            opened = await OpenSessionAsync(music, generation, opening.Token).ConfigureAwait(false);
            long positionMs;
            StreamSession session;
            lock (_gate)
            {
                if (generation != _generation) return;
                if (!opened.Bridge.CanSeek && _startPositionMs > 0)
                {
                    _startPositionMs = 0;
                    _snapshot = null;
                }
                positionMs = _startPositionMs;
                opened.Generation = generation;
                session = _session = opened;
                _activeSourceId = opened.EffectiveSourceId;
                opened = null;
            }

            sessionToken = session.Token;
            using var preparation = CancellationTokenSource.CreateLinkedTokenSource(opening.Token, sessionToken);
            var prepareToken = preparation.Token;
            var reply = await _client.PrepareAsync(session.Source, session.Id, positionMs, prepareToken).ConfigureAwait(false);
            if (!reply.Accepted) throw new WebDavException("PlaybackFailed");
            prepareToken.ThrowIfCancellationRequested();
            bool accepted = await SetIntentAsync(null, prepareToken).ConfigureAwait(false);
            prepareToken.ThrowIfCancellationRequested();
            if (!accepted) throw new WebDavException("PlaybackFailed");
            StartMonitoring(session, music, generation);
        }
        catch (OperationCanceledException) when (opening.IsCancellationRequested || sessionToken.IsCancellationRequested)
        {
            await StopSessionCoreAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            int effectiveSourceId;
            lock (_gate) effectiveSourceId = _session?.EffectiveSourceId ?? (_activeSourceId > 0 ? _activeSourceId : music.SourceId);
            var failure = _session?.Bridge.SourceFailure ?? (sessionToken.CanBeCanceled
                ? new WebDavReadFailure("PlaybackFailed", false) : WebDavReadFailure.From(ex));
            await StopSessionCoreAsync().ConfigureAwait(false);
            ReportFailure(failure.Code, generation, music, failure.SourceUnavailable, effectiveSourceId);
        }
        finally
        {
            lock (_gate)
            {
                if (ReferenceEquals(_opening, opening)) _opening = null;
            }
            if (opened is not null) await RetireSessionAsync(opened, stopEngine: false).ConfigureAwait(false);
            _switch.Release();
        }
    }

    private bool IsCurrent(long generation)
    {
        lock (_gate) return generation == _generation;
    }

    // 选曲的令牌已取消时，打开中的会话会被回收。同步登记重开，避免下一次 Play 发给空会话。
    internal async Task<bool> PauseAfterCancellationAsync()
    {
        bool interrupted;
        lock (_gate)
            interrupted = _active && !_needsRestart && (_opening != null || _session?.Generation != _generation);
        if (!interrupted) return await SetIntentAsync(false).ConfigureAwait(false);
        await StopAsync(preserveFailedProgress: true).ConfigureAwait(false);
        return true;
    }

    public async Task<bool> SetIntentAsync(bool? playing, CancellationToken request = default)
    {
        request.ThrowIfCancellationRequested();
        long generation;
        Music? music;
        StreamSession? session;
        lock (_gate)
        {
            if (!_active) return true;
            if (playing.HasValue) { _intent = playing.Value; _intentVersion++; }
            if (_needsRestart) return true;
            generation = _generation;
            music = _music;
            session = _session;
        }
        if (session is null) return true;
        await _control.WaitAsync(request).ConfigureAwait(false);
        try
        {
            while (true)
            {
                if (request.IsCancellationRequested) return false;
                if (session.Token.IsCancellationRequested) return !IsCurrent(generation);
                bool intent; long version;
                lock (_gate)
                {
                    if (generation != _generation || session.Generation != generation || !ReferenceEquals(_session, session)) return true;
                    intent = _intent;
                    version = _intentVersion;
                }
                var response = intent
                    ? await _client.PlayAsync(session.Id, session.Token).ConfigureAwait(false)
                    : await _client.PauseAsync(session.Id, session.Token).ConfigureAwait(false);
                if (!response.Accepted) return false;
                session.Bridge.SetPlaying(intent && response.Phase == StreamPhase.Playing);
                // Accepted 表示命令已接收，解码或输出可能已在同一回执中失败。
                if (response.Phase == StreamPhase.Failed) return false;
                lock (_gate) { if (version == _intentVersion) return true; }
            }
        }
        catch (OperationCanceledException) { return !IsCurrent(generation); }
        catch (Exception)
        {
            if (music is not null) ReportFailure("PlaybackFailed", generation, music, effectiveSourceId: session.EffectiveSourceId);
            return false;
        }
        finally { _control.Release(); }
    }
    public async Task SeekAsync(long milliseconds)
    {
        StreamSession? session;
        lock (_gate) session = _session is { } ready && ready.Generation == _generation ? ready : null;
        if (session is null || session.Token.IsCancellationRequested || !session.Bridge.CanSeek) return;
        long seekId = Interlocked.Increment(ref _seekId);
        state.BeginProgressSeek(milliseconds, seekId);
        try
        {
            var response = await _client.SeekAsync(session.Id, milliseconds, seekId, session.Token);
            if (!response.Accepted) state.CancelProgressSeek(seekId);
        }
        catch { state.CancelProgressSeek(seekId); }
    }
    private bool StartMonitoring(StreamSession session, Music music, long generation, ProgressSnapshot? confirmed = null)
    {
        lock (_gate)
        {
            if (generation != _generation || !ReferenceEquals(session, _session) || session.Retirement is not null ||
                session.Token.IsCancellationRequested) return false;
            session.Monitor = MonitorAsync(session, music, generation, confirmed);
            return true;
        }
    }

    private async Task MonitorAsync(StreamSession session, Music music, long generation, ProgressSnapshot? confirmed)
    {
        var token = session.Token;
        bool started = confirmed.HasValue;
        // 同一个播放实例可能多次打开流。只有实际起播过的实例才能延续原统计。
        bool resumeSession = IsResumingConfirmedOccurrence;
        bool previousCanSeek = false;
        StreamPhase? previous = confirmed is { Playing: true } ? StreamPhase.Playing : null;
        long? previousDuration = confirmed?.TotalMs;
        long previousIntent = Volatile.Read(ref _intentVersion);
        try
        {
            using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(100));
            do
            {
                // 先识别已渲染成交接的旧 ID，再处理旧来源断流或结束。
                long intent = Volatile.Read(ref _intentVersion);
                var reply = await _client.StatusAsync(session.Id, token).ConfigureAwait(false);
                if (reply is { Accepted: true, Phase: StreamPhase.Stopped, GaplessToken: > 0, TimelineEpoch: > 0 })
                {
                    PublishRetiredTransition(generation, reply.GaplessToken, reply.TimelineEpoch, reply.PositionMs);
                    return;
                }
                if (session.Bridge.SourceFailure is { } readFailure)
                {
                    ReportFailure(readFailure.Code, generation, music, readFailure.SourceUnavailable, session.EffectiveSourceId);
                    return;
                }
                if (!reply.Accepted || reply.SessionId != session.Id) throw new WebDavException("PlaybackFailed");
                ProgressSnapshot progress;
                lock (_gate)
                {
                    if (generation != _generation) return;
                    if (intent != _intentVersion && reply.Phase is StreamPhase.Playing or StreamPhase.Paused) continue;
                    _engineEpoch = reply.TimelineEpoch;
                    long positionMs = reply.PositionMs;
                    // 解码器失败回复可能已清掉当前位置；同一次定位内保留最后一次实际播放进度。
                    if (reply.Phase == StreamPhase.Failed && _snapshot is { } lastProgress &&
                        lastProgress.SeekId == reply.SeekId)
                        positionMs = Math.Max(positionMs, lastProgress.CurrentMs);
                    progress = new ProgressSnapshot(0, -generation, positionMs, reply.DurationMs ?? 0,
                        Stopwatch.GetTimestamp(), reply.Phase == StreamPhase.Playing, reply.SeekId,
                        double.IsFinite(reply.PlaybackRate) ? Math.Clamp(reply.PlaybackRate, 0.25, 5) : 1,
                        GaplessToken: reply.GaplessToken, PlaybackId: _playbackOccurrence);
                    _snapshot = progress;
                    // 断线处理可能排在 UI 的 Ended 回调之前，终态快照与续播资格必须同步更新。
                    if (reply.Phase == StreamPhase.Ended) _canResumeOccurrence = false;
                }
                // Opening and initial buffering can report the descriptor's hint before the decoder is ready.
                bool canSeek = reply.CanSeek && session.Bridge.CanSeek &&
                    (reply.Phase is StreamPhase.Ready or StreamPhase.Playing or StreamPhase.Paused ||
                    reply.Phase == StreamPhase.Buffering && previousCanSeek);
                bool seekChanged = canSeek != previousCanSeek;
                previousCanSeek = canSeek;
                // Duration may arrive while the stream stays in Buffering; its timer is stopped then.
                if (seekChanged || reply.DurationMs != previousDuration)
                    PublishTimelineChange(generation, seekChanged ? canSeek : null, reply.DurationMs, token);
                previousDuration = reply.DurationMs;
                session.Bridge.SetPlaying(reply.Phase == StreamPhase.Playing);
                // 直播电台不存在自然曲终：上游正常关闭 HTTP 响应属于断流，避免单曲电台队列在 ListLoop 下 0ms 紧循环重连。
                if (reply.Phase == StreamPhase.Ended && music.IsLiveStream)
                {
                    ReportFailure("ConnectionFailed", generation, music, sourceUnavailable: false, effectiveSourceId: session.EffectiveSourceId);
                    return;
                }
                // 暂停和恢复可能都落在两次轮询之间，下一次 Playing 仍须同步已暂停的 UI。
                if (reply.Phase != previous || (reply.Phase == StreamPhase.Playing && intent != previousIntent))
                {
                    previous = reply.Phase;
                    previousIntent = intent;
                    if (await PublishPhaseAsync(session, music, generation, intent, reply.Phase, progress, started, resumeSession).ConfigureAwait(false))
                    {
                        started = true;
                        if (!resumeSession) await statistics.RecordPlaybackStartAsync(music).ConfigureAwait(false);
                    }
                }
                if (reply.Phase is StreamPhase.Failed)
                {
                    ReportFailure(session.Bridge.Error ?? "PlaybackFailed", generation, music, effectiveSourceId: session.EffectiveSourceId);
                    return;
                }
                if (reply.Phase is StreamPhase.Ended or StreamPhase.Stopped) return;
            } while (await timer.WaitForNextTickAsync(token).ConfigureAwait(false));
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception) { ReportFailure("PlaybackFailed", generation, music, effectiveSourceId: session.EffectiveSourceId); }
    }
    private void PublishRetiredTransition(long generation, long token, long epoch, long positionMs)
    {
        App.MainWindow.DispatcherQueue.TryEnqueue(() =>
        {
            if (IsCurrent(generation) && state.CanPublishState)
                TransitionCommitted?.Invoke(token, epoch, positionMs);
        });
    }

    private void PublishTimelineChange(long generation, bool? canSeek, long? durationMs, CancellationToken token)
    {
        App.MainWindow.DispatcherQueue.TryEnqueue(() =>
        {
            if (token.IsCancellationRequested || !IsCurrent(generation) || !state.CanPublishState) return;
            if (canSeek.HasValue) state.State.Playback.CanSeekRemote = canSeek.Value;
            if (durationMs is > 0 && state.ProgressSliderMax != durationMs.Value / 1000.0)
                state.UpdateProgressTimerUI();
        });
    }

    private async Task<bool> PublishPhaseAsync(StreamSession session, Music music, long generation, long intent,
        StreamPhase phase, ProgressSnapshot progress, bool started, bool resumeSession)
    {
        bool confirmedStart = false;
        await App.MainWindow.DispatcherQueue.EnqueueAsync(() =>
        {
            if (session.Token.IsCancellationRequested || !IsCurrent(generation) || !state.CanPublishState) return;
            if (phase is StreamPhase.Playing or StreamPhase.Paused)
            {
                lock (_gate)
                    if (intent != _intentVersion || (phase == StreamPhase.Playing && !_intent)) return;
                if (started && phase == StreamPhase.Playing && state.IsPlaying) return;
            }
            // EOF can race a handoff on a separate telemetry pipe.
            if (phase == StreamPhase.Ended)
            {
                if (ReconcileTransition?.Invoke() == true) return;
                PlaybackCompleted?.Invoke(progress);
            }
            state.IsPlaying = phase == StreamPhase.Playing;
            state.RemotePlaybackStatus = ToolUtils.GetString("WebDav" + phase);
            if (progress.TotalMs > 0) music.Duration = TimeSpan.FromMilliseconds(progress.TotalMs);
            if (state.IsPlaying)
            {
                if (!started)
                {
                    if (resumeSession) statistics.ResumeSession(music);
                    else statistics.StartSession(music);
                    lock (_gate) _confirmedOccurrence = progress.PlaybackId;
                    confirmedStart = true;
                    PlaybackStarted?.Invoke(music, progress, resumeSession);
                }
                state.StartProgressTimer();
            }
            else state.StopProgressTimer();
            state.UpdateProgressTimerUI();
            if (phase == StreamPhase.Ended)
            {
                lock (_gate) { _intent = false; _needsRestart = true; }
                Ended?.Invoke();
            }
        }).ConfigureAwait(false);
        return confirmedStart;
    }

    private void ReportFailure(string code, long generation, Music music, bool sourceUnavailable = false, int? effectiveSourceId = null)
    {
        bool advance;
        long intentVersion;
        lock (_gate)
        {
            if (generation != _generation || _needsRestart) return;
            // 点播只在来源明确拒绝该曲目时跳过。账号、网络和直播故障不能触发连续切歌。
            advance = _intent && (!_activeOnDemand || (!music.IsLiveStream && code == "TrackUnavailable"));
            // 临时直链及其 CDN 故障不能证明整个目录来源离线。
            sourceUnavailable &= !_activeOnDemand;
            intentVersion = _intentVersion;
        }
        int reportSourceId = effectiveSourceId ?? music.SourceId;
        App.MainWindow.DispatcherQueue.TryEnqueue(() =>
        {
            if (!IsCurrent(generation) || !state.CanPublishState || ReconcileTransition?.Invoke() == true) return;
            bool shouldAdvance;
            lock (_gate)
            {
                if (generation != _generation || _needsRestart) return;
                // 准备阶段再次失败时尚无新快照，仍保留上次断流位置供下次重试。
                _failedPositionMs = Math.Max(0, _snapshot?.CurrentMs ?? _startPositionMs);
                shouldAdvance = advance && intentVersion == _intentVersion;
                _intent = false;
                _needsRestart = true;
            }
            if (sourceUnavailable && reportSourceId > 0) library.ReportSourceFailure(reportSourceId);
            logger.LogWarning("Remote playback failed: {Code}", code);
            state.IsPlaying = false;
            state.State.Playback.CanSeekRemote = false;
            state.StopProgressTimer();
            state.RemotePlaybackStatus = ToolUtils.GetString("WebDavFailed");
            state.State.Shell.InfoBarTitle = ToolUtils.GetString("Error");
            state.State.Shell.InfoBarMessage = WebDavText.Error(code);
            state.State.Shell.InfoBarIsOpen = true;
            Failed?.Invoke(music, generation, shouldAdvance, code);
        });
    }
    internal async Task DisconnectPlayerAsync(bool preserveProgress)
    {
        await StopAsync(preserveProgress).ConfigureAwait(false);
        // 每条流控制通道独立缓存连接，旧进程的空闲通道也必须释放。
        await _client.DisconnectAsync().ConfigureAwait(false);
    }

    public Task StopAsync() => StopAsync(preserveFailedProgress: false);

    public Task StopAsync(bool preserveFailedProgress) => StopAsync(preserveFailedProgress, sourceId: null);

    /// <summary>停止刚禁用或移除的来源，已经接手的新选曲受会话代次保护。</summary>
    public Task StopSourceAsync(int sourceId) => StopAsync(preserveFailedProgress: false, sourceId);

    private Task StopAsync(bool preserveFailedProgress, int? sourceId)
    {
        long generation;
        lock (_gate)
        {
            if (sourceId is int disabled && (!_active || (_music?.SourceId != disabled && _activeSourceId != disabled))) return Task.CompletedTask;
            if (preserveFailedProgress && _music is not null && _canResumeOccurrence)
            {
                _failedPositionMs = Math.Max(_failedPositionMs, _snapshot?.CurrentMs ?? 0);
                _needsRestart = true;
                _holdFailedProgress = true;
                if (_snapshot is { } last)
                    _snapshot = last with { Playing = false, Timestamp = Stopwatch.GetTimestamp() };
            }
            else
            {
                // 正常结束和显式停止立刻撤销旧播放身份，后台收尾期间的断线不能使它重新可恢复。
                _music = null;
                _activeSourceId = 0;
                _failedPositionMs = 0;
                _needsRestart = false;
                _holdFailedProgress = false;
                _canResumeOccurrence = false;
                _snapshot = null;
            }
            generation = ++_generation;
            _engineEpoch = 0;
            _intent = false;
            _opening?.Cancel();
            _session?.Cancel.Cancel();
        }
        // 先同步记录停止意图，磁盘 Flush 和会话清理留在后台；迟到的停止不能覆盖新选曲。
        return Task.Run(() => StopCoreAsync(generation, sourceId));
    }
    private async Task StopCoreAsync(long generation, int? sourceId)
    {
        await _switch.WaitAsync();
        try
        {
            await StopSessionCoreAsync(generation).ConfigureAwait(false);
            lock (_gate)
            {
                if (generation == _generation)
                {
                    _active = false;
                    if (!_holdFailedProgress) _snapshot = null;
                }
            }
            App.MainWindow?.DispatcherQueue.TryEnqueue(() =>
            {
                if (generation != _generation || !state.CanPublishState) return;
                state.State.Playback.CanSeekRemote = false;
                if (sourceId is not int disabled || state.CurrentPlayingMusic?.SourceId != disabled) return;
                state.IsPlaying = false;
                state.StopProgressTimer();
                state.RemotePlaybackStatus = "";
                statistics.FlushSession();
            });
        }
        finally { _switch.Release(); }
    }
    private async Task StopSessionCoreAsync(long? generation = null)
    {
        StreamSession? session;
        Task retiring;
        lock (_gate)
        {
            if (generation.HasValue && generation != _generation) return;
            session = _session;
            _session = null;
            retiring = _retiring;
        }
        if (session is not null) await RetireSessionAsync(session, stopEngine: true).ConfigureAwait(false);
        await retiring.ConfigureAwait(false);
    }
}
