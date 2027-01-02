using CommunityToolkit.WinUI;
using Microsoft.Extensions.Logging;
using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.Services.WebDav;
using WinUIMusicPlayer.State;
using WinUIMusicPlayer.ViewModel;
using static WinUIMusicPlayer.Utils.ToolUtils;

namespace WinUIMusicPlayer.Services;

/// <summary>提供经过来源和录音校验的本地候选，不改变原在线队列项。</summary>
public interface ILocalRecordingResolver
{
    long LibraryVersion { get; }
    bool CanPrefer(Music music);
    Task<List<Music>?> FindAsync(Music music, bool forPlayback, CancellationToken token);
}

/// <summary>所有选曲与失败恢复入口；立即发布待播选择，开始播放时再提交曲目展示与统计。</summary>
public sealed partial class PlaybackCoordinator(AppViewModel state, BassPlayerCommandService player,
    PlaybackStatsService statistics, ApplicationTasks tasks, ShutdownCoordinator shutdown,
    ILogger<PlaybackCoordinator> logger, RemotePlaybackService remote, WebDavLibraryService library, IpcService ipc,
    ILocalRecordingResolver? recordings = null) : IDisposable
{
    private CancellationTokenSource? _presentation;
    private bool _disposed;
    private bool _registered;
    private long _selectionVersion;
    private long _playingVersion, _playingGeneration;
    private readonly AutoAdvanceGate _autoAdvance = new();
    private bool _deferredNaturalEnd;
    private long _stopIntentVersion, _resumeStopIntentVersion;
    private readonly HashSet<long> _failedEntries = [];
    private (Music Music, long Generation, bool Advance)? _deferredFailure;
    private (Music Music, long Entry, bool Exact, bool MayAdvance, bool Confirmed, Music Requested)? _activeIntent;
    private long _activeSelectionVersion, _activeLocalPlaybackId, _lastEndedEpoch;
    private long _failedLocalPlaybackId = -1;
    private (int Version, int Scope)? _manualQueueOptions;
    private readonly HashSet<int> _attemptedVersions = [];
    private readonly HashSet<int> _probedVersionSources = [];
    private Music? _intentMusic;
    private long _intentEntry;
    private int _intentScope = -1;
    private bool _intentExact, _intentMayAdvance, _versionConfirmed;
    private long _versionDeadline;
    private const int LocalStartTimeoutMs = 10_000;
    private LocalStartConfirmation? _localStart;

    // 只在 UI 线程读写。一首曲目可能在第一帧进度到达前多次暂停、恢复。
    private sealed class LocalStartConfirmation(long playbackId, long deadline)
    {
        public long PlaybackId { get; } = playbackId;
        public long Deadline = deadline;
        public long PausedAt;
        public TaskCompletionSource? Resume;
        public bool ResumeRequested;
        public bool PauseConfirmed;
        public bool PauseUncertain;

        public void Suspend()
        {
            if (Resume is not null) return;
            // 回执丢失后的观察期也属于这次暂停，保留最初的时间戳。
            if (!PauseUncertain) PausedAt = Environment.TickCount64;
            Resume = new(TaskCreationOptions.RunContinuationsAsynchronously);
        }
    }

    /// <summary>Committed selection and its starting position, including audio already consumed during a handoff.</summary>
    internal event Action? PlaybackSelecting;
    internal event Action<BassPlayerIpc.Shared.PlaybackEnded>? LocalPlaybackEnded;
    internal event Action<long, long>? LocalPlaybackRestored;
    public event Action<Music, long, CancellationToken>? TrackStarted;
    /// <summary>UI-thread notification after the engine confirms this playback occurrence.</summary>
    public event Action<Music, BassPlayerIpc.Shared.ProgressSnapshot>? PlaybackConfirmed;
    internal long LocalPlaybackOccurrence => _activeLocalPlaybackId;
    public event Action? SelectionChanged;
    internal long SelectionVersion => _selectionVersion;
    internal bool IsConfirmedSelection(long version, long entryId) =>
        version == _selectionVersion && version == _activeSelectionVersion &&
        _activeIntent is { Confirmed: true } active && active.Entry == entryId &&
        ReferenceEquals(active.Music, state.CurrentPlayingMusic);

    internal bool RemoteNeedsStart => remote.NeedsStart;
    private long _preparingRequest;
    internal bool PreparingRemoteRequest => _preparingRequest != 0 && _preparingRequest == _activeSelectionVersion &&
        _selectionVersion == _activeSelectionVersion && state.CurrentPlayingMusic?.IsRemote == true;

    internal Task CancelUnconfirmedRemoteAsync(long version)
    {
        if (_disposed || version != _selectionVersion || version != _activeSelectionVersion ||
            _activeIntent is not { Music.IsRemote: true, Confirmed: false } || !remote.WantsPlay)
            return Task.CompletedTask;
        return remote.StopAsync(preserveFailedProgress: true);
    }
    internal Task<bool> OutputPause { get; private set; } = Task.FromResult(true);

    // 流命令和本地输出走不同管道。远程准备期间，旧本地输出仍可能在播放。
    internal Task<bool> PauseOutputAsync() => OutputPause = PauseOutputCoreAsync();

    private async Task<bool> PauseOutputCoreAsync()
    {
        long selection = _selectionVersion;
        try
        {
            var output = ipc.PauseAsync();
            var stream = state.CurrentPlayingMusic?.IsRemote == true ? remote.PauseAfterCancellationAsync() : null;
            if (stream != null) await Task.WhenAll(output, stream);
            bool paused = await output == false;
            if (stream != null) paused &= await stream;
            if (paused && selection == _selectionVersion && !_disposed && state.CanPublishState)
            {
                state.IsPlaying = false;
                state.StopProgressTimer();
            }
            return paused;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "播放器未确认暂停");
            return false;
        }
    }

    internal bool IsFailedLocalOccurrence(long playbackId) => playbackId > 0 && _failedLocalPlaybackId == playbackId;

    // Restoring a track only prepares the input. The first PlayButton must retain this
    // occurrence even if output configuration has already opened a paused session.
    internal async Task PrepareRestoredLocalAsync(Music music)
    {
        if (_disposed || !state.CanPublishState || music.IsRemote || !ReferenceEquals(music, state.CurrentPlayingMusic)) return;
        long version = _selectionVersion;
        long playbackId = ++_nextToken;
        await ipc.SetAudioOccurrenceAsync(GetAudioInput(music), playbackId);
        if (_disposed || !state.CanPublishState || !ReferenceEquals(music, state.CurrentPlayingMusic)) return;
        // 恢复中停止会取消选曲，但播放器仍保留已确认的输入编号，下一次 Play 仍使用它。
        if (version != _selectionVersion && (state.IsPlaybackEngineReady || _activeLocalPlaybackId != 0)) return;
        SetPreparedOccurrence(playbackId);
    }

    internal async Task<bool> PrepareCoreRetryAsync()
    {
        long failedId = _failedLocalPlaybackId;
        if (failedId <= 0 || failedId != _activeLocalPlaybackId
            || state.CurrentPlayingMusic is not { IsRemote: false } music) return true;
        if (_disposed || !state.CanStartPlayback || state.State.Playback.LocalPlaybackId != failedId
            || state.State.Playback.PendingSelection != null || state.State.Playback.TransitionPresentation != null) return false;
        long version = _selectionVersion;
        long stop = _stopIntentVersion;
        long playbackId = ++_nextToken;
        await ipc.SetAudioOccurrenceAsync(GetAudioInput(music), playbackId);
        if (_disposed || !state.CanStartPlayback || _selectionVersion != version || _stopIntentVersion != stop
            || _activeLocalPlaybackId != failedId || !ReferenceEquals(music, state.CurrentPlayingMusic)) return false;
        SetPreparedOccurrence(playbackId);
        return true;
    }

    internal void NotifyLocalRestored(long previousId) => LocalPlaybackRestored?.Invoke(previousId, _activeLocalPlaybackId);

    internal Task DisconnectPlayerAsync()
    {
        StopPendingSelection();
        SetPreparedOccurrence(0);
        return StopGapless();
    }

    private void SetPreparedOccurrence(long playbackId)
    {
        _activeLocalPlaybackId = playbackId;
        _lastEndedEpoch = 0;
        state.State.Playback.LocalPlaybackId = playbackId;
    }

    /// <summary>连续点击上下首从正在探测的条目继续，不反复命中尚未开始播放的同一首。</summary>
    public int GetNavigationIndex()
    {
        return state.GetSelectedPlaybackIndex();
    }

    public Task PlayAtAsync(int index, int direction = 1, bool stopWhenUnavailable = false, bool wrapAround = true)
        => TryPlayAtAsync(index, default, direction, stopWhenUnavailable, wrapAround);

    internal Task<bool> TryPlayAtAsync(int index, CancellationToken request, int direction = 1,
        bool stopWhenUnavailable = false, bool wrapAround = true)
    {
        request.ThrowIfCancellationRequested();
        if (index < 0 || index >= state.CurrentPlayingList.Count) return Task.FromResult(false);
        if (direction is not (1 or -1)) throw new ArgumentOutOfRangeException(nameof(direction));
        _failedEntries.Clear();
        return RunSelectionAsync(token => PlayQueueCoreAsync(index, direction, stopWhenUnavailable, token, wrapAround: wrapAround),
            state.CurrentPlayingList[index], state.State.Queue.EntryIdAt(index), request: request);
    }

    internal Task PlayNextAsync() => TrySwitchAsync(1);

    // 手动上下首从待播选择继续，允许跨越队尾，不重播唯一一项。自然结束另按模式推进。
    internal Task<bool> TrySwitchAsync(int direction)
    {
        if (direction is not (1 or -1)) throw new ArgumentOutOfRangeException(nameof(direction));
        if (_disposed || !state.CanStartPlayback) return Task.FromResult(false);
        int current = GetNavigationIndex();
        bool next = direction == 1;
        if (!next && current < 0) return Task.FromResult(false);
        int index = PlaybackCommands.FindCandidateIndex(state, current, direction);
        if (index < 0) return Task.FromResult(false);
        if (next && _gaplessIpc == null) StartGapless();
        _failedEntries.Clear();
        long entryId = state.State.Queue.EntryIdAt(index);
        return RunSelectionAsync(token => PlayQueueCoreAsync(index, direction, false, token, manualEntryId: next ? entryId : 0),
            state.CurrentPlayingList[index], entryId, manualNext: next);
    }

    internal bool TryAcceptLocalEnd(BassPlayerIpc.Shared.PlaybackEnded ended)
    {
        if (!CanAdvanceAfterEnd) return false;
        if (ended.PlaybackId != _activeLocalPlaybackId)
        {
            RememberTransitionEnd(ended);
            return false;
        }
        if (state.CurrentPlayingMusic is not { IsRemote: false } || ended.Epoch <= _lastEndedEpoch
            || TryReconcileRenderedTransition()
            || (ipc.TryGetEngineProgressSnapshot(out var latest) && latest.Epoch > ended.Epoch)) return false;
        _lastEndedEpoch = ended.Epoch;
        LocalPlaybackEnded?.Invoke(ended);
        return true;
    }

    internal void HandleLocalEnd(BassPlayerIpc.Shared.PlaybackEnded ended)
    {
        if (!TryAcceptLocalEnd(ended)) return;
        state.IsPlaying = false;
        state.StopProgressTimer();
        long total = state.State.Playback.TransitionPresentation is { IsCommitted: true, DurationMs: > 0 } shown
            ? shown.DurationMs : state.GetTimeProgressCache().totalMs;
        state.MarkPlaybackEnded(total);
        state.UpdateProgressTimerUI();
        _ = AdvanceAfterEndAsync();
    }

    internal async Task AdvanceAfterEndAsync()
    {
        if (!CanAdvanceAfterEnd || DeferEndForPendingSelection() || !_autoAdvance.Request()) return;
        do
        {
            if (!CanAdvanceAfterEnd)
            {
                _autoAdvance.Cancel();
                return;
            }
            if (DeferEndForPendingSelection()) continue;
            try { await PlayFollowingEntryAsync(); }
            catch (OperationCanceledException) when (!CanAdvanceAfterEnd) { }
            catch (Exception ex) { logger.LogError(ex, "曲目结束后切歌失败"); }
        }
        while (_autoAdvance.Complete());
    }

    private bool CanAdvanceAfterEnd => !_disposed && state.CanStartPlayback && !IsStopped;

    internal bool IsStopped => _stopIntentVersion != _resumeStopIntentVersion;

    internal long StopIntentVersion => _stopIntentVersion;

    internal void SetLocalStartPaused(bool paused)
    {
        if (_localStart is not { } start || start.PlaybackId != _activeLocalPlaybackId ||
            _activeSelectionVersion != _selectionVersion || _disposed) return;

        if (paused) start.Suspend();
        start.ResumeRequested = !paused;
    }

    internal void CompleteLocalPause(long selection, bool acknowledged, bool sent = true)
    {
        if (selection != _selectionVersion || _activeSelectionVersion != selection ||
            _localStart is not { Resume: { } resume } start || start.PlaybackId != _activeLocalPlaybackId) return;
        if (acknowledged)
        {
            start.PauseConfirmed = true;
            start.PauseUncertain = false;
            return;
        }

        // 首次暂停没有回执时继续接收同一首歌的播放帧。重复暂停失败不能解除已确认的暂停。
        if (start.PauseConfirmed) return;
        if (sent) start.PauseUncertain = true;
        start.Resume = null;
        resume.TrySetResult();
    }

    internal void ResumeAfterStop(long observedStopIntent)
    {
        if (observedStopIntent != _stopIntentVersion) return;
        _resumeStopIntentVersion = observedStopIntent;

        // 播放回执使上一次已确认的暂停失效。若后面还有暂停请求，仍须等它自己的回执。
        if (_localStart is not { } start ||
            start.PlaybackId != _activeLocalPlaybackId || _activeSelectionVersion != _selectionVersion ||
            _disposed || IsFailedLocalOccurrence(start.PlaybackId)) return;
        var resume = start.Resume;
        if (resume is null && !start.PauseUncertain) return;
        start.PauseUncertain = false;
        start.PauseConfirmed = false;
        // 同一首歌的多个版本共用尝试期限。暂停时间不计入该期限，重复暂停不能重置它。
        long now = Environment.TickCount64;
        _versionDeadline += now - start.PausedAt;
        start.Deadline = Math.Min(now + LocalStartTimeoutMs, _versionDeadline);
        if (!start.ResumeRequested)
        {
            start.PausedAt = now;
            return;
        }
        start.Resume = null;
        resume?.TrySetResult();
    }

    internal void StopPendingSelection()
    {
        // A queued EOF belongs to the playback explicitly stopped by this intent.
        _stopIntentVersion++;
        _autoAdvance.DiscardPending();
        CancelPendingSelection();
        state.State.Playback.TransitionPresentation = null;
    }

    private bool DeferEndForPendingSelection()
    {
        if (state.State.Playback.PendingSelection == null || _activeSelectionVersion == _selectionVersion) return false;
        // 仅在探活或等待交接阶段推迟末尾处理；已提交的短曲仍可再次触发自然切歌。
        _deferredNaturalEnd = true;
        return true;
    }

    private Task PlayFollowingEntryAsync()
    {
        state.StopProgressTimer();
        switch (state.CurrentPlayMode)
        {
            case PlayMode.SingleLoop:
                if (state.CurrentPlayingMusic is { } current) return PlayAsync(current);
                break;
            case PlayMode.ListLoop:
            case PlayMode.RandomLoop:
            {
                int nextIndex = PlaybackCommands.FindCandidateIndex(state, state.GetCurrentIndex(), 1,
                    allowSingleEntryReplay: true);
                if (nextIndex >= 0) return PlayAtAsync(nextIndex, stopWhenUnavailable: true);
                break;
            }
            case PlayMode.NoRepeat:
            {
                int nextIndex = PlaybackCommands.FindCandidateIndex(state, state.GetCurrentIndex(), 1,
                    allowSingleEntryReplay: false, wrapAround: false);
                if (nextIndex >= 0) return PlayAtAsync(nextIndex, stopWhenUnavailable: true, wrapAround: false);
                break;
            }
        }
        player.MusicEnd();
        return Task.CompletedTask;
    }

    public Task PlayAsync(Music music, long entryId = 0, bool exactVersion = false)
        => SelectMusicAsync(music, entryId, resumeInterrupted: false, exactVersion);

    /// <summary>播放按钮恢复同一首断流歌曲；主动选曲仍从曲首开始。</summary>
    public Task ResumeCurrentAsync() => TryResumeAsync(default);

    internal Task<bool> TryResumeAsync(CancellationToken request)
    {
        var music = state.CurrentPlayingMusic;
        if (music is not { IsRemote: true }) return Task.FromResult(false);
        // Restored online rows have no interrupted stream and can resolve their recording normally.
        bool restored = _activeIntent == null && CanUseLocalRecording(music,
            state.State.Queue.SourceScope(state.State.Queue.CurrentEntryId));
        return SelectMusicAsync(music, state.State.Queue.CurrentEntryId, resumeInterrupted: !restored,
            exactVersion: !restored && !music.IsMissing && !music.IsDetached, request);
    }

    internal Task<bool> TryPlayAsync(Music music, long entryId, bool exactVersion, CancellationToken request)
        => SelectMusicAsync(music, entryId, false, exactVersion, request);

    private Task<bool> SelectMusicAsync(Music music, long entryId, bool resumeInterrupted, bool exactVersion,
        CancellationToken request = default)
    {
        request.ThrowIfCancellationRequested();
        if (_disposed || !state.CanStartPlayback || music is null) return Task.FromResult(false);
        _failedEntries.Clear();
        if (entryId == 0) entryId = state.State.Queue.EntryIdAt(state.State.Queue.IndexOf(music));
        if (exactVersion && !resumeInterrupted) state.State.Queue.SetRequestedVersion(entryId, music.Id);
        int requested = state.State.Queue.RequestedVersion(entryId);
        if (!exactVersion && requested == 0 && (music.IsMissing || music.IsDetached) &&
            _activeIntent is { Requested.IsEphemeralOnline: true } active && active.Music == music && active.Entry == entryId)
            music = active.Requested;
        BeginVersionIntent(music, entryId, exactVersion || requested > 0, false);
        return RunSelectionAsync(async token =>
        {
            if (!await PlayVersionIntentAsync(token, resumeInterrupted)) ShowVersionFailure();
        }, music, entryId, request: request);
    }

    private async Task<bool> RunSelectionAsync(Func<CancellationToken, Task> operation, Music music, long entryId,
        bool manualNext = false, CancellationToken request = default)
    {
        if (_disposed || !state.CanStartPlayback) return false;
        long version = ++_selectionVersion;
        BeginSelectionPreview(manualNext, music, entryId, version);
        BeginManualNext(manualNext, entryId, version);
        _presentation?.Cancel(); // 收到新意图即停止上一轮等待，不等 ApplicationTasks 的下一次调度。
        SetPending(new(music, entryId), manualNext);
        RegisterPlaybackLifecycle();
        if (request.CanBeCanceled) _preparingRequest = version;
        try
        {
            await tasks.RunAsync(stoppingToken => RunSelectionCoreAsync(operation, stoppingToken, version, request));
            if (request.IsCancellationRequested)
            {
                await CancelUnconfirmedRemoteAsync(version);
                request.ThrowIfCancellationRequested();
            }
        }
        finally
        {
            if (_preparingRequest == version) _preparingRequest = 0;
        }
        // 普通选曲和无缝交接均在提交时记录代次。探活失败、取消或被新选择覆盖不算切歌成功。
        return !_disposed && state.CanStartPlayback && version == _selectionVersion && version == _activeSelectionVersion;
    }

    private void RegisterPlaybackLifecycle()
    {
        if (_registered) return;
        _registered = true;
        shutdown.RegisterCleanup(Dispose);
        remote.Failed += OnRemoteFailed;
        remote.PlaybackStarted += OnRemotePlaybackStarted;
    }

    private async Task RunSelectionCoreAsync(Func<CancellationToken, Task> operation, CancellationToken stoppingToken,
        long version, CancellationToken request)
    {
        // The notification pipe may have committed the promoted decoder before this task was dispatched.
        if (_disposed || !state.CanStartPlayback || version != _selectionVersion || version == _activeSelectionVersion) return;
        _presentation?.Cancel();
        _presentation?.Dispose();
        // Disconnect only cancels preparation for this selection. After commit, closing the response
        // pipe must not cancel the presentation, its confirmation, or a later Play request.
        using var preparation = request.CanBeCanceled ? CancellationTokenSource.CreateLinkedTokenSource(request) : null;
        _presentation = preparation == null ? CancellationTokenSource.CreateLinkedTokenSource(stoppingToken)
            : CancellationTokenSource.CreateLinkedTokenSource(stoppingToken, preparation.Token);
        var token = _presentation.Token;
        try
        {
            token.ThrowIfCancellationRequested();
            await operation(token);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex) { logger.LogError(ex, "播放音乐失败"); }
        finally
        {
            if (version == _selectionVersion)
            {
                FinishSelectionPreview();
                FinishManualNext(version);
                SetPending(null);
                ReconcileSupersededHandoff();
                bool failedExact = _intentExact && _activeSelectionVersion != version;
                if (_activeSelectionVersion != version && _activeIntent is { } active && ReferenceEquals(state.CurrentPlayingMusic, active.Music))
                {
                    // 新选曲未开始时，当前会话仍由原有播放意图负责失败恢复。
                    BeginVersionIntent(active.Requested, active.Entry, active.Exact, active.MayAdvance);
                    _attemptedVersions.Add(active.Music.Id);
                    _versionConfirmed = active.Confirmed;
                }
                _playingVersion = version;
                var failure = _deferredFailure;
                _deferredFailure = null;
                if (!failedExact && failure is { } deferred) OnRemoteFailed(deferred.Music, deferred.Generation, deferred.Advance);
                if (version == _selectionVersion && _deferredNaturalEnd)
                {
                    _deferredNaturalEnd = false;
                    if (!token.IsCancellationRequested) _ = AdvanceAfterEndAsync();
                }
                RefreshGaplessPlan();
            }
        }
    }

    public void CancelPendingSelection()
    {
        _deferredNaturalEnd = false;
        // 已发出本地播放、但选曲任务尚未退出时，暂停只结束待播展示，保留恢复所需的确认。
        if (!IsStopped && _activeSelectionVersion == _selectionVersion &&
            _localStart is { Resume: not null, ResumeRequested: false } && state.State.Playback.PendingSelection != null)
        {
            FinishManualNext(_selectionVersion);
            SetPending(null);
            return;
        }
        if (CancelManualNext()) return;
        CancelGaplessPlan();
        _playingVersion = ++_selectionVersion;
        _deferredFailure = null;
        FinishSelectionPreview();
        _presentation?.Cancel();
        SetPending(null);
        ReconcileSupersededHandoff();
    }

    private void SetPending(PlaybackSelection? selection, bool manualNext = false)
    {
        var queue = state.State.Queue;
        _manualQueueOptions = manualNext && selection != null
            ? (queue.RequestedVersion(selection.EntryId), queue.SourceScope(selection.EntryId)) : null;
        if (state.State.Playback.PendingSelection == selection) return;
        state.State.Playback.PendingSelection = selection;
        SelectionChanged?.Invoke();
    }

    private void OnRemoteFailed(Music music, long generation, bool advance, string code = "")
    {
        // 已有新选曲时，只保留来源状态更新；旧失败不得取消新等待或夺回选中行。
        if (_disposed || !state.CanStartPlayback || !advance || generation != _playingGeneration ||
            !ReferenceEquals(state.CurrentPlayingMusic, music)) return;
        if (code == "TrackUnavailable")
        {
            // 来源明确拒绝该曲目时，直接选曲和全部播放也可跳过，
            // 但暂停、切曲、清队后不再为旧曲目补做跳过。
            if (_activeSelectionVersion != _selectionVersion || IsStopped || _presentation?.IsCancellationRequested == true ||
                _activeIntent is not { Entry: > 0 } active || active.Entry != state.State.Queue.CurrentEntryId) return;
            AdvanceAfterEntryFailure();
            return;
        }
        if (_playingVersion != _selectionVersion)
        {
            _deferredFailure = (music, generation, advance);
            return;
        }
        if (!_versionConfirmed && !_intentExact && _intentMusic is { } request &&
            (request.SongId > 0 || request.IsEphemeralOnline && !music.IsRemote))
        {
            _ = RunSelectionAsync(async token =>
            {
                if (!await PlayVersionIntentAsync(token)) AdvanceAfterVersionFailure();
            }, _intentMusic, _intentEntry);
            return;
        }
        if (_intentExact || !_intentMayAdvance) { ShowVersionFailure(); return; }
        AdvanceAfterVersionFailure();
    }

    // A failed unfold must also end the pending start confirmation. Its timeout would
    // otherwise try a different version or advance the queue after the decoder stopped.
    internal bool MqaCoreFailed(long playbackId)
    {
        if (_disposed || !state.CanPublishState || playbackId <= 0 || playbackId != _activeLocalPlaybackId
            || state.State.Playback.LocalPlaybackId != playbackId || _failedLocalPlaybackId == playbackId
            || state.CurrentPlayingMusic is not { IsRemote: false, IsCueTrack: false }) return false;
        Volatile.Write(ref _failedLocalPlaybackId, playbackId);
        _localStart?.Resume?.TrySetResult();
        if (state.State.Playback.TransitionPresentation is { IsCommitted: true, Token: 0 })
            state.State.Playback.TransitionPresentation = null;
        state.IsPlaying = false;
        state.StopProgressTimer();
        return state.State.Playback.TransitionPresentation is not { IsCommitted: false };
    }

    internal void LocalPlaybackFailed(long playbackId)
    {
        if (!CanAdvanceAfterEnd || playbackId != _activeLocalPlaybackId
            || state.CurrentPlayingMusic is not { IsRemote: false } music ||
            !music.IsCueTrack && (_versionConfirmed || _intentMusic?.IsEphemeralOnline != true)) return;
        Volatile.Write(ref _failedLocalPlaybackId, playbackId);
        _localStart?.Resume?.TrySetResult();
        if (state.State.Playback.TransitionPresentation is { IsCommitted: true, Token: 0 })
            state.State.Playback.TransitionPresentation = null;
        state.IsPlaying = false;
        state.StopProgressTimer();
        if (_localStart?.Resume is null && _localStart?.PauseUncertain != true)
            OnRemoteFailed(music, _playingGeneration, advance: true);
    }

    private void AdvanceAfterVersionFailure()
    {
        if (!_intentMayAdvance) { ShowVersionFailure(); return; }
        AdvanceAfterEntryFailure();
    }

    private void AdvanceAfterEntryFailure()
    {
        _failedEntries.Add(state.State.Queue.CurrentEntryId);
        int count = state.CurrentPlayingList.Count;
        if (count == 0) { player.MusicEnd(); return; }
        bool wrapAround = state.CurrentPlayMode != PlayMode.NoRepeat;
        int current = state.GetCurrentIndex();
        int index;
        if (wrapAround) index = (current + 1) % count;
        else
        {
            if (current < 0 || current + 1 >= count) { player.MusicEnd(preserveInterruptedProgress: true); return; }
            index = current + 1;
        }
        // RunSelectionAsync 会先发布待播项再让出 UI 线程。队列已替换时不能沿用旧下标。
        var queue = state.State.Queue;
        long entryId = queue.EntryIdAt(index);
        _ = RunSelectionAsync(token => queue.EntryIdAt(index) == entryId
            ? PlayQueueCoreAsync(index, 1, true, token, preserveInterruptedProgress: true, wrapAround: wrapAround)
            : Task.CompletedTask, state.CurrentPlayingList[index], entryId);
    }

    private async Task PlayQueueCoreAsync(int index, int direction, bool stopWhenUnavailable, CancellationToken token,
        bool preserveInterruptedProgress = false, long manualEntryId = 0, bool wrapAround = true)
    {
        var queue = state.State.Queue;
        bool manualNext = manualEntryId > 0;
        if (manualNext && queue.EntryIdAt(index) != manualEntryId) index = queue.IndexOfEntry(manualEntryId);
        var list = state.CurrentPlayingList;
        int count = list.Count;
        long originalEntry = queue.EntryIdAt(state.GetCurrentIndex());
        // 最多一遍队列；跨请求的来源重试期限由 library 负责，不能在此跳过同源的缓存歌曲。
        for (int attempted = 0; attempted < count; attempted++)
        {
            token.ThrowIfCancellationRequested();
            if (_disposed || !state.CanStartPlayback || (uint)index >= list.Count) return;
            var music = list[index];
            long entryId = queue.EntryIdAt(index);
            if (attempted > 0 && entryId == originalEntry) break;
            SetPending(new(music, entryId), manualNext);
            if (!_failedEntries.Contains(entryId))
            {
                BeginVersionIntent(music, entryId, state.State.Queue.RequestedVersion(entryId) > 0, true);
                // A prefetched endpoint has already resolved the enabled source and track.
                // Repeating the availability probe can miss even a fully prepared fade.
                bool attemptedTransition = manualNext &&
                    _nextPlan is { Stream.Bridge.SourceFailure: null } prepared && prepared.EntryId == entryId;
                if (attemptedTransition)
                {
                    var plannedVersion = _nextPlan!.Next;
                    if (await TryManualNextAsync(plannedVersion, entryId, token)) return;
                }
                var available = await ResolveVersionAsync(token);
                token.ThrowIfCancellationRequested();
                // The clicked occurrence can move while its version is being probed.
                if (manualNext)
                {
                    list = state.CurrentPlayingList;
                    if (queue.EntryIdAt(index) != entryId) index = queue.IndexOfEntry(entryId);
                }
                else if (!ReferenceEquals(list, state.CurrentPlayingList) || list.Count != count) return;
                if ((uint)index >= list.Count || queue.EntryIdAt(index) != entryId || !ReferenceEquals(list[index], music)) return;
                if (available is not null)
                {
                    if (manualNext && !attemptedTransition && await TryManualNextAsync(available, entryId, token)) return;
                    token.ThrowIfCancellationRequested();
                    await PlayCoreAsync(available, entryId, token);
                    return;
                }
            }
            if (wrapAround) index = (index + direction + list.Count) % list.Count;
            else
            {
                index += direction;
                if ((uint)index >= (uint)list.Count) break;
            }
        }
        if (stopWhenUnavailable && !_disposed && state.CanStartPlayback && !token.IsCancellationRequested)
            player.MusicEnd(preserveInterruptedProgress);
    }

    private async Task<bool> IsAvailableAsync(Music music, CancellationToken token, bool retryImmediately = false)
    {
        if (!music.IsRemote)
        {
            if (!music.IsPlayable) return false;
            if (music.IsCueTrack)
            {
                try { GetAudioInput(music).Validate(); }
                catch (ArgumentException) { return false; }
            }
            return music.SongId <= 0 || await Task.Run(() => File.Exists(music.Path), token);
        }
        if (music.IsEphemeralOnline)
            return !music.IsDetached && !music.IsMissing;
        try
        {
            return await library.CanPlayAsync(music, retryImmediately, token);
        }
        catch (WebDavException) { return false; }
    }

    private void BeginVersionIntent(Music music, long entryId, bool exact, bool mayAdvance)
    {
        _intentMusic = music;
        _intentEntry = entryId;
        _intentScope = state.State.Queue.SourceScope(entryId);
        _intentExact = exact;
        _intentMayAdvance = mayAdvance;
        _versionConfirmed = false;
        _versionDeadline = Environment.TickCount64 + 30000;
        _attemptedVersions.Clear();
        _probedVersionSources.Clear();
    }

    private List<Music> OrderedVersions(Music music, int sourceScope)
    {
        List<Music> versions = [];
        if (music.SongId > 0)
            foreach (var version in state.FindVersions(music.SongId))
                if (version.SongId == music.SongId && SongVersionPolicy.InScope(version, sourceScope)) versions.Add(version);
        if (versions.Count == 0 && SongVersionPolicy.InScope(music, sourceScope)) versions.Add(music);
        return SongVersionPolicy.Order(versions, music.SongPreferredMusicId, forPlayback: true);
    }

    private bool CanUseLocalRecording(Music music, int scope) =>
        scope == -1 && music.IsEphemeralOnline && recordings?.CanPrefer(music) == true;

    private async Task<List<Music>?> LocalRecordingsAsync(Music request, CancellationToken token)
    {
        try { return await recordings!.FindAsync(request, forPlayback: true, token); }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            logger.LogWarning("本地录音查找失败，继续使用原来源 ({ExceptionType})", ex.GetType().Name);
            return null;
        }
    }

    private async Task<Music?> ResolveVersionAsync(CancellationToken token)
    {
        if (_intentMusic is not { } requested) return null;
        List<Music> versions;
        long? recordingLibrary = null;
        if (!_intentExact && CanUseLocalRecording(requested, _intentScope))
        {
            recordingLibrary = recordings!.LibraryVersion;
            versions = await LocalRecordingsAsync(requested, token) ?? [];
            token.ThrowIfCancellationRequested();
            if (!CanUseLocalRecording(requested, _intentScope)) versions.Clear();
            versions.Add(requested);
        }
        else versions = _intentExact ? [requested] : OrderedVersions(requested, _intentScope);
        int pinned = state.State.Queue.RequestedVersion(_intentEntry);
        if (_intentExact && pinned > 0 && pinned != requested.Id)
        {
            versions.Clear();
            if (state.FindById(pinned) is { IsDetached: false } version) versions.Add(version);
        }
        foreach (var version in versions)
        {
            token.ThrowIfCancellationRequested();
            if (Environment.TickCount64 >= _versionDeadline) return null;
            if (!SongVersionPolicy.InScope(version, _intentScope) || !_attemptedVersions.Add(version.Id)) continue;
            PresentManualCandidate(version, _intentEntry);
            using var probe = CancellationTokenSource.CreateLinkedTokenSource(token);
            probe.CancelAfter(TimeSpan.FromMilliseconds(Math.Max(1, _versionDeadline - Environment.TickCount64)));
            bool retryImmediately = !_intentMayAdvance && _probedVersionSources.Add(version.SourceId);
            try
            {
                if (!await IsAvailableAsync(version, probe.Token, retryImmediately)) continue;
                token.ThrowIfCancellationRequested();
                if (recordingLibrary.HasValue && version != requested &&
                    (recordingLibrary != recordings!.LibraryVersion || !version.IsPlayable ||
                    !CanUseLocalRecording(requested, _intentScope))) continue;
                return version;
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested) { return null; }
        }
        return null;
    }

    private async Task<bool> PlayVersionIntentAsync(CancellationToken token, bool resumeInterrupted = false)
    {
        var version = await ResolveVersionAsync(token);
        if (version is null) return false;
        await PlayCoreAsync(version, _intentEntry, token, resumeInterrupted);
        return true;
    }

    private void ShowVersionFailure()
    {
        state.State.Shell.InfoBarTitle = Utils.ToolUtils.GetString("Error");
        state.State.Shell.InfoBarMessage = Utils.ToolUtils.GetString("SongVersionsUnavailable");
        state.State.Shell.InfoBarIsOpen = true;
    }

    private void OnRemotePlaybackStarted(Music music, BassPlayerIpc.Shared.ProgressSnapshot progress, bool resumed)
        => ConfirmVersion(music);

    private void ConfirmVersion(Music music)
    {
        if (ReferenceEquals(state.CurrentPlayingMusic, music) && _activeIntent is { } active)
        {
            _activeIntent = active with { Confirmed = true, MayAdvance = active.MayAdvance || !active.Exact };
            if (_playingVersion == _selectionVersion)
            {
                _versionConfirmed = true;
                _intentExact = active.Exact;
                _intentMayAdvance |= !_intentExact;
            }
        }
    }

    private async Task PlayCoreAsync(Music music, long entryId, CancellationToken token, bool resumeInterrupted = false)
    {
        token.ThrowIfCancellationRequested();
        if (_disposed || !state.CanStartPlayback || !await WaitForGaplessCancellationAsync(token)) return;
        // 先等前一个输出暂停到达引擎，再允许另一条管道起播新流。
        if (music.IsRemote && !OutputPause.IsCompleted)
            await OutputPause.WaitAsync(token);
        token.ThrowIfCancellationRequested();
        if (_disposed || !state.CanStartPlayback) return;
        bool exact = _intentExact && (!resumeInterrupted || state.State.Queue.RequestedVersion(entryId) > 0);
        bool mayAdvance = _intentMayAdvance;
        long previousEpoch = 0;
        long localPlaybackId = 0;
        long remoteGeneration = 0;
        PlaybackSelecting?.Invoke();
        if (!music.IsRemote)
        {
            // 服务同步登记停止代次，后台执行可能同步 Flush(true) 的缓存收尾。
            await remote.StopAsync().WaitAsync(token);
            token.ThrowIfCancellationRequested();
        }
        await App.MainWindow.DispatcherQueue.EnqueueAsync(() =>
        {
            if (_disposed || !state.CanStartPlayback || token.IsCancellationRequested) return;
            if (music.IsRemote) remoteGeneration = remote.BeginSelection(music, resumeInterrupted);
            else
            {
                previousEpoch = ipc.TryGetProgressSnapshot(out var before) ? before.Epoch : 0;
                localPlaybackId = ++_nextToken;
                player.PlayMusic(music, localPlaybackId);
                _activeLocalPlaybackId = localPlaybackId;
                _lastEndedEpoch = 0;
                var start = new LocalStartConfirmation(localPlaybackId,
                    Math.Min(Environment.TickCount64 + LocalStartTimeoutMs, _versionDeadline));
                _localStart = start;
                // ApplicationTasks 会先让出 UI 线程；在此登记保证后续确认与控制命令共用调度器。
                _ = tasks.RunAsync(stopping => ConfirmLocalStartAsync(music, start, previousEpoch, token, stopping));
            }
            // 普通切歌进入播放队列前，新的选曲仍可取消，已听到的过渡必须能够恢复。
            DiscardSupersededHandoff();
            _playingGeneration = remoteGeneration;
            _playingVersion = _selectionVersion;
            _deferredFailure = null;
            _deferredNaturalEnd = false;
            _resumeStopIntentVersion = _stopIntentVersion;
            state.State.Queue.SelectEntry(entryId, music, _intentMusic);
            _activeIntent = (music, entryId, exact, mayAdvance, false, _intentMusic ?? music);
            _activeSelectionVersion = _selectionVersion;
            bool lyricsAlreadyPresented = IsPresenting(music, entryId);
            bool keepTargetClock = lyricsAlreadyPresented || music.IsCueTrack || state.CurrentPlayingMusic?.IsCueTrack == true;
            state.State.Playback.CanSeekRemote = false;
            state.CurrentPlayingMusic = music;
            state.State.Playback.LocalPlaybackId = localPlaybackId;
            FinishTrackPresentation(music, entryId, previousEpoch, keepTargetClock);
            state.RemotePlaybackStatus = music.IsRemote ? Utils.ToolUtils.GetString("WebDavOpening") : "";
            if (music.IsRemote) { state.IsPlaying = false; state.StopProgressTimer(); }
            try
            {
                if (!music.IsRemote) statistics.StartSession(music);
                else if (!remote.IsResumingConfirmedOccurrence) statistics.FlushSession();
            }
            catch (Exception ex) { logger.LogError(ex, "记录播放统计会话失败"); }
            if (!lyricsAlreadyPresented)
            {
                state.UILyrics = [];
                state.LoadLyricsToUI(music);
            }
            state.UpdateProgressTimerUI();
            long positionMs = resumeInterrupted ? remote.GetProgress()?.CurrentMs ?? 0 : 0;
            TrackStarted?.Invoke(music, positionMs, token);
            StartGapless();
        });
        // 远程准备包含 PasswordVault 和缓存文件前置工作；只有展示发布回 UI 线程。
        if (music.IsRemote && remoteGeneration != 0)
            await Task.Run(() => remote.PlayAsync(music, remoteGeneration, token), token);
    }

    private async Task ConfirmLocalStartAsync(Music music, LocalStartConfirmation start, long previousEpoch,
        CancellationToken selection, CancellationToken stopping)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(selection, stopping);
        var token = linked.Token;
        long playbackId = start.PlaybackId;
        try
        {
            while (!_disposed && !token.IsCancellationRequested && state.CanPublishState &&
                _activeLocalPlaybackId == playbackId && _failedLocalPlaybackId != playbackId &&
                ReferenceEquals(state.CurrentPlayingMusic, music))
            {
                // 暂停不属于起播失败。不要轮询已暂停的播放器，也不要在等待期间自动换版本或切歌。
                if (start.Resume is { } resume)
                {
                    await resume.Task.WaitAsync(token);
                    continue;
                }
                if (ipc.TryGetProgressSnapshot(out var progress) && IsLocalStartProgress(playbackId, previousEpoch, progress))
                {
                    ClearConfirmedPresentation(progress);
                    ConfirmVersion(music);
                    _localStart = null;
                    PlaybackConfirmed?.Invoke(music, progress);
                    await statistics.RecordPlaybackStartAsync(music);
                    return;
                }
                if (Environment.TickCount64 < start.Deadline)
                {
                    await Task.Delay(50, token);
                    continue;
                }
                if (state.State.Playback.TransitionPresentation is { IsCommitted: true, Token: 0 })
                    state.State.Playback.TransitionPresentation = null;
                // 回执丢失时引擎可能已暂停。观察期结束后停止轮询，保留当前编号等待恢复或取消。
                if (start.PauseUncertain)
                {
                    start.Suspend();
                    continue;
                }
                if (_intentExact || _intentMusic == null || _intentMusic.SongId <= 0 && !_intentMusic.IsEphemeralOnline)
                {
                    ShowVersionFailure();
                    return;
                }
                _ = RunSelectionAsync(async retry =>
                {
                    if (!await PlayVersionIntentAsync(retry)) AdvanceAfterVersionFailure();
                }, _intentMusic!, _intentEntry);
                return;
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex) { logger.LogError(ex, "确认播放开始失败"); }
        finally
        {
            if (ReferenceEquals(_localStart, start)) _localStart = null;
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _ = StopGapless();
        _disposed = true;
        _autoAdvance.Cancel();
        _presentation?.Cancel();
        _presentation?.Dispose();
        _presentation = null;
        remote.Failed -= OnRemoteFailed;
        remote.PlaybackStarted -= OnRemotePlaybackStarted;
        state.State.Playback.PendingSelection = null;
        SelectionChanged = null;
        PlaybackSelecting = null;
        LocalPlaybackEnded = null;
        LocalPlaybackRestored = null;
        TrackStarted = null;
        PlaybackConfirmed = null;
    }
}
