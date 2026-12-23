using Microsoft.Extensions.Logging;
using Microsoft.UI.Dispatching;
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.Services.Lyrics;
using WinUIMusicPlayer.State;

namespace WinUIMusicPlayer.Services.Llm;

internal interface ILlmUiScheduler
{
    bool HasThreadAccess { get; }
    bool TryPost(Action action);
    Task DelayAsync(TimeSpan delay, CancellationToken token);
}

internal sealed class DispatcherLlmUiScheduler(DispatcherQueue dispatcher) : ILlmUiScheduler
{
    public bool HasThreadAccess => dispatcher.HasThreadAccess;
    public bool TryPost(Action action) => dispatcher.TryEnqueue(() => action());
    public Task DelayAsync(TimeSpan delay, CancellationToken token) => Task.Delay(delay, token);
}

internal sealed record ResolvedLyricsContext(
    int Ticket,
    Music Music,
    LyricsDocument Document,
    string? GeneratedPronunciation,
    LyricsSource SelectedSource,
    bool HasAuthoritativeTranslation,
    string? DisplayedCacheTargetLanguage,
    LocalLyricsSource? LocalSource = null)
{
    internal long CommitVersion { get; init; } = TranslationCommitGate.Version(Music.Id);
    internal string? TargetAtResolution { get; init; }
    internal Action<Music>? Reload { get; init; }
}

/// <summary>
/// 严格可见性门控 + 快速切歌防抖/宽限单飞调度器。
/// 只在播放中且歌词译文表面对用户可见、并在曲目稳定满静置期后才发起自动翻译；
/// 切歌时保留已运行一段时间的请求在有限宽限窗口内落盘缓存，绝不污染新曲目界面。
/// </summary>
public sealed class AutoLyricsTranslationCoordinator : ILyricsTranslationLifecycle
{
    private static readonly TimeSpan QuickCancelThreshold = TimeSpan.FromMilliseconds(1500);
    private static readonly TimeSpan GraceTailTimeout = TimeSpan.FromSeconds(5);

    private readonly AppState _state;
    private readonly LlmTranslationService _llm;
    private readonly LyricsRefreshService _refresh;
    private readonly LyricsParser _parser;
    private readonly ApplicationTasks _tasks;
    private readonly ILogger<AutoLyricsTranslationCoordinator> _logger;
    private readonly Func<DateTimeOffset> _clock;

    private ILlmUiScheduler? _scheduler;
    private bool _started;
    private bool _stopping;
    private int _evaluationGeneration;
    private ResolvedLyricsContext? _current;
    private (Music Music, string Language, Action<Music> Reload)? _authoritativeOverride;
    private string? _currentOriginalHash;
    private CancellationTokenSource? _dwellCts;

    private readonly Lock _jobsLock = new();
    private InFlightJob? _foregroundJob;
    private readonly List<InFlightJob> _graceJobs = [];
    private readonly Dictionary<string, InFlightJob> _jobsByKey = new(StringComparer.Ordinal);
    private readonly HashSet<InFlightJob> _activeJobs = [];

    private sealed class InFlightJob
    {
        public required string JobKey { get; init; }
        public required long SettingsGeneration { get; init; }
        public required long CommitVersion { get; init; }
        public required int MusicId { get; init; }
        public required string OriginalHash { get; init; }
        public required DateTimeOffset StartedUtc { get; init; }
        public required CancellationTokenSource Cts { get; init; }
        public CancellationTokenSource? GraceCts { get; set; }
        public int GraceEpoch { get; set; }
        public bool IsGrace { get; set; }
        public bool IsCancellationRequested { get; set; }
        public bool IsCompleted { get; set; }
        public Task Task { get; set; } = Task.CompletedTask;
    }

    public AutoLyricsTranslationCoordinator(
        AppState state,
        LlmTranslationService llm,
        LyricsRefreshService refresh,
        LyricsParser parser,
        ApplicationTasks tasks,
        ILogger<AutoLyricsTranslationCoordinator> logger)
        : this(state, llm, refresh, parser, tasks, logger, scheduler: null, clock: null) { }

    internal AutoLyricsTranslationCoordinator(
        AppState state,
        LlmTranslationService llm,
        LyricsRefreshService refresh,
        LyricsParser parser,
        ApplicationTasks tasks,
        ILogger<AutoLyricsTranslationCoordinator> logger,
        ILlmUiScheduler? scheduler,
        Func<DateTimeOffset>? clock)
    {
        _state = state;
        _llm = llm;
        _refresh = refresh;
        _parser = parser;
        _tasks = tasks;
        _logger = logger;
        _scheduler = scheduler;
        _clock = clock ?? (() => DateTimeOffset.UtcNow);
    }

    public void Start(DispatcherQueue dispatcher) => Start(new DispatcherLlmUiScheduler(dispatcher));

    internal void Start(ILlmUiScheduler scheduler)
    {
        if (_started || _stopping) return;
        _scheduler = scheduler;
        _started = true;
        _state.Playback.PropertyChanged += OnPlaybackChanged;
        _state.DesktopLyrics.PropertyChanged += OnDesktopLyricsChanged;
        _state.Preferences.PropertyChanged += OnPreferencesChanged;
        _llm.SettingsChanged += OnLlmSettingsChanged;
    }

    public async Task StopAsync()
    {
        if (_stopping) return;
        _stopping = true;
        if (_started)
        {
            _state.Playback.PropertyChanged -= OnPlaybackChanged;
            _state.DesktopLyrics.PropertyChanged -= OnDesktopLyricsChanged;
            _state.Preferences.PropertyChanged -= OnPreferencesChanged;
            _llm.SettingsChanged -= OnLlmSettingsChanged;
        }

        Task[] pending;
        if (_scheduler is { } scheduler && !scheduler.HasThreadAccess)
        {
            var tcs = new TaskCompletionSource<Task[]>(TaskCreationOptions.RunContinuationsAsynchronously);
            if (scheduler.TryPost(() => tcs.TrySetResult(CancelAllOnUiThread())))
                pending = await tcs.Task.ConfigureAwait(false);
            else
                pending = CancelAllOnUiThread();
        }
        else
        {
            pending = CancelAllOnUiThread();
        }

        if (pending.Length > 0)
        {
            try { await Task.WhenAll(pending).ConfigureAwait(false); }
            catch (Exception ex) { _logger.LogDebug(ex, "停止自动歌词翻译任务时捕获异常"); }
        }

        // 若停机晚期 UI 调度器未执行 OnJobFinished，Task.WhenAll 结束后在此兜底释放遗留的 CTS/记录。
        InFlightJob[] leftovers;
        lock (_jobsLock)
        {
            leftovers = [.. _activeJobs];
        }
        foreach (var job in leftovers)
            FinishJobRecord(job);
    }

    public void OnTrackChanged(int ticket) => ClearCurrentTrack(ticket);

    public void OnTrackLyricsResolved(int ticket, Music music, Music snapshot, Action<Music> reload)
    {
        if (!_refresh.TryConsumeResolution(snapshot, out LyricsResolutionResult? resolved) ||
            resolved?.Document is null || resolved.HasAuthoritativeTranslation)
        {
            // 权威译轨不进入自动补译队列。仅当右键译文覆盖了它时保留重载入口。
            ClearCurrentTrack(ticket, resolved is { HasAuthoritativeTranslation: true, DisplayedCacheTargetLanguage: { } language }
                ? (music, language, reload) : null);
            return;
        }
        NotifyTrackLyricsResolved(new ResolvedLyricsContext(
            ticket,
            music,
            resolved.Document,
            resolved.GeneratedPronunciation,
            resolved.SelectedSource,
            resolved.HasAuthoritativeTranslation,
            resolved.DisplayedCacheTargetLanguage,
            resolved.LocalSource)
        {
            CommitVersion = resolved.CommitVersion,
            TargetAtResolution = resolved.TargetAtResolution,
            Reload = reload
        });
    }

    internal void ClearCurrentTrack(int ticket, (Music Music, string Language, Action<Music> Reload)? overlay = null)
    {
        RunOnUi(() =>
        {
            if (_stopping) return;
            if (_current is not null && ticket < _current.Ticket) return;
            if (overlay is { } item && !ReferenceEquals(item.Music, _state.Playback.DisplayedPlaybackMusic)) return;
            _authoritativeOverride = overlay;
            _current = null;
            _currentOriginalHash = null;
            _evaluationGeneration++;
            CancelDwell();
            DemoteForegroundJobToGrace();
            ReloadStaleOverride();
        });
    }

    internal void NotifyTrackLyricsResolved(ResolvedLyricsContext context)
    {
        RunOnUi(() =>
        {
            if (_stopping) return;
            if (!ReferenceEquals(context.Music, _state.Playback.DisplayedPlaybackMusic)) return;
            if (_current is not null && context.Ticket < _current.Ticket) return;

            CancelDwell();
            if (_current?.Ticket != context.Ticket)
                DemoteForegroundJobToGrace();

            if (context.HasAuthoritativeTranslation)
            {
                _current = null;
                _currentOriginalHash = null;
                _evaluationGeneration++;
                return;
            }

            _authoritativeOverride = null;
            _current = context;
            if (ReloadStaleResolution()) return;
            _currentOriginalHash = null;
            _evaluationGeneration++;
            _ = EvaluateCurrentTrackAsync(_evaluationGeneration);
        });
    }

    internal static bool IsTranslationSurfaceVisible(AppState state)
    {
        bool mainDetailVisible = state.DesktopLyrics.IsMainWindowShown
            && !state.DesktopLyrics.IsMainWindowMinimized
            && state.DesktopLyrics.IsPlayingDetailVisible
            && state.Preferences.IsLyricsTranslationEnabled;

        bool desktopAutoHidden = (state.DesktopLyrics.Mode == DesktopLyricsMode.Taskbar
                ? state.DesktopLyrics.AutoHideTaskbarOnPlayingDetail
                : state.DesktopLyrics.AutoHideFloatingOnPlayingDetail)
            && state.DesktopLyrics.IsPlayingDetailVisible
            && state.DesktopLyrics.IsMainWindowShown;

        bool desktopVisible = state.DesktopLyrics.IsEnabled
            && !desktopAutoHidden
            && state.Preferences.IsDesktopLyricsTranslationEnabled;

        return mainDetailVisible || desktopVisible;
    }

    private void OnPlaybackChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(PlaybackState.IsPlaying) or nameof(PlaybackState.DisplayedPlaybackMusic))
            ScheduleEvaluation();
    }

    private void OnDesktopLyricsChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(DesktopLyricsState.IsEnabled)
            or nameof(DesktopLyricsState.IsMainWindowShown)
            or nameof(DesktopLyricsState.IsMainWindowMinimized)
            or nameof(DesktopLyricsState.IsPlayingDetailVisible)
            or nameof(DesktopLyricsState.Mode)
            or nameof(DesktopLyricsState.AutoHideFloatingOnPlayingDetail)
            or nameof(DesktopLyricsState.AutoHideTaskbarOnPlayingDetail))
        {
            ScheduleEvaluation();
        }
    }

    private void OnPreferencesChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(PreferencesState.IsLyricsTranslationEnabled)
            or nameof(PreferencesState.IsDesktopLyricsTranslationEnabled))
        {
            ScheduleEvaluation();
        }
    }

    private void ReloadStaleOverride()
    {
        if (_authoritativeOverride is not { } overlay ||
            !ReferenceEquals(overlay.Music, _state.Playback.DisplayedPlaybackMusic) ||
            string.Equals(overlay.Language, _llm.CurrentTargetLanguage ?? "简体中文", StringComparison.Ordinal))
            return;
        _authoritativeOverride = null;
        overlay.Reload(overlay.Music);
    }

    private bool ReloadStaleResolution()
    {
        if (_current is not { Reload: { } reload } ctx ||
            !ReferenceEquals(ctx.Music, _state.Playback.DisplayedPlaybackMusic)) return false;
        if (ctx.CommitVersion == TranslationCommitGate.Version(ctx.Music.Id) &&
            string.Equals(ctx.TargetAtResolution, _llm.CurrentTargetLanguage ?? "简体中文",
                StringComparison.Ordinal)) return false;

        // 目标语切换后即使上次没找到译文，也必须重新查库；旧任务不能复用新一轮解析的版本。
        _current = null;
        _currentOriginalHash = null;
        _evaluationGeneration++;
        CancelDwell();
        DemoteForegroundJobToGrace();
        reload(ctx.Music);
        return true;
    }

    private void OnLlmSettingsChanged(object? sender, EventArgs e)
    {
        RunOnUi(() =>
        {
            if (_stopping) return;
            // 即使当前曲目没有可译歌词，也要清理上一曲的宽限任务。
            CancelIncompatibleJobs(_llm.CurrentActiveSnapshot.AutoGeneration);
            ReloadStaleOverride();
            if (!ReloadStaleResolution()) ScheduleEvaluation();
        });
    }

    private void ScheduleEvaluation()
    {
        RunOnUi(() =>
        {
            if (_stopping) return;
            _evaluationGeneration++;
            CancelDwell();
            if (_current is null || _current.HasAuthoritativeTranslation) return;
            _ = EvaluateCurrentTrackAsync(_evaluationGeneration);
        });
    }

    private async Task EvaluateCurrentTrackAsync(int generation)
    {
        if (_stopping || _state.Lifecycle.Phase == AppPhase.Stopping) return;
        ResolvedLyricsContext? ctx = _current;
        if (ctx is null || ctx.HasAuthoritativeTranslation) return;

        CancellationToken stoppingToken = _state.Lifecycle.StoppingToken;
        LlmSettingsFile settings;
        LlmActiveSettingsSnapshot snapshot;
        try { (settings, snapshot) = await _llm.GetSettingsSnapshotAsync(stoppingToken).ConfigureAwait(false); }
        catch (OperationCanceledException) { return; }
        catch (Exception ex) { _logger.LogDebug(ex, "读取 LLM 设置失败"); return; }

        LlmProviderProfile? profile = LlmTranslationService.GetActiveProfile(settings);

        if (profile is not null &&
            !string.IsNullOrWhiteSpace(ctx.DisplayedCacheTargetLanguage) &&
            !string.Equals(
                LlmTranslationCache.NormalizeTargetLanguageKey(ctx.DisplayedCacheTargetLanguage),
                LlmTranslationCache.NormalizeTargetLanguageKey(profile.TargetLanguage),
                StringComparison.Ordinal))
        {
            ctx = await ClearStaleDisplayedTranslationAsync(generation, ctx, stoppingToken).ConfigureAwait(false);
            if (ctx is null) return;
        }

        if (!snapshot.Enabled || profile is null || string.IsNullOrWhiteSpace(profile.Model))
        {
            RunOnUi(() =>
            {
                if (!_stopping && generation == _evaluationGeneration && ReferenceEquals(_current, ctx))
                    CancelForegroundAndGraceJobs();
            });
            return;
        }

        bool passesGates;
        try
        {
            passesGates = await RunOnUiAsync(() =>
            {
                if (_stopping || generation != _evaluationGeneration || !ReferenceEquals(_current, ctx))
                    return false;
                if (!PassesRuntimeGates(ctx))
                {
                    DemoteForegroundJobToGrace();
                    return false;
                }
                return true;
            }).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { return; }
        if (!passesGates) return;

        PreparedLyricTranslation? prepared;
        LlmTranslationCacheEntry? cachedEntry;
        try
        {
            (prepared, cachedEntry) = await Task.Run(() =>
            {
                PreparedLyricTranslation? prep = LyricsTranslationPipeline.Prepare(
                    _parser,
                    ctx.Document,
                    ctx.Music.Duration.TotalMilliseconds,
                    profile.TargetLanguage,
                    skipSameLanguage: true,
                    stoppingToken);
                if (prep is null || prep.SkippedSameLanguage || prep.UniqueLines.Count == 0 || prep.ExceedsLineLimit)
                    return (prep, (LlmTranslationCacheEntry?)null);
                return (prep, _llm.TryGetCacheEntry(prep.OriginalHash, profile.TargetLanguage));
            }, stoppingToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { return; }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "准备歌词翻译失败: {Title}", ctx.Music.Title);
            return;
        }

        if (prepared is null || prepared.SkippedSameLanguage || prepared.UniqueLines.Count == 0 || prepared.ExceedsLineLimit)
            return;

        RunOnUi(() => ContinueEvaluationOnUi(generation, ctx, profile, snapshot.AutoGeneration, prepared, cachedEntry));
    }

    private async Task<ResolvedLyricsContext?> ClearStaleDisplayedTranslationAsync(
        int generation,
        ResolvedLyricsContext ctx,
        CancellationToken stoppingToken)
    {
        List<AnimatedWin2dControls.Controls.AnimatedLyricsLineControl.LyricLine> originalProjected;
        try
        {
            LyricsDocument originalOnlyDoc = ctx.Document with
            {
                TranslationLrc = null,
                PronunciationLrc = ctx.GeneratedPronunciation ?? ctx.Document.PronunciationLrc
            };
            originalProjected = await Task.Run(
                () => _refresh.ProjectForDisplay(originalOnlyDoc, ctx.Music.Duration.TotalMilliseconds, stoppingToken),
                stoppingToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { return null; }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "还原原文字幕投影失败: {Title}", ctx.Music.Title);
            return ctx;
        }

        try
        {
            return await RunOnUiAsync(() =>
            {
                if (_stopping || _state.Lifecycle.Phase == AppPhase.Stopping || generation != _evaluationGeneration)
                    return (ResolvedLyricsContext?)null;
                if (!ReferenceEquals(_current, ctx) || !ReferenceEquals(ctx.Music, _state.Playback.DisplayedPlaybackMusic))
                    return null;
                var updated = ctx with { DisplayedCacheTargetLanguage = null };
                _current = updated;
                _state.Presentation.UILyrics = originalProjected;
                return updated;
            }).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return null;
        }
    }

    private void ContinueEvaluationOnUi(
        int generation,
        ResolvedLyricsContext ctx,
        LlmProviderProfile profile,
        long settingsGeneration,
        PreparedLyricTranslation prepared,
        LlmTranslationCacheEntry? cachedEntry)
    {
        if (_stopping || generation != _evaluationGeneration || !ReferenceEquals(_current, ctx)) return;
        LlmActiveSettingsSnapshot activeSnapshot = _llm.CurrentActiveSnapshot;
        if (activeSnapshot.AutoGeneration != settingsGeneration) return;
        if (!activeSnapshot.Enabled || string.IsNullOrWhiteSpace(activeSnapshot.Model))
        {
            CancelForegroundAndGraceJobs();
            return;
        }
        if (!PassesRuntimeGates(ctx))
        {
            DemoteForegroundJobToGrace();
            return;
        }

        _currentOriginalHash = prepared.OriginalHash;

        if (cachedEntry is not null)
        {
            _ = PublishTranslationOnUiAsync(ctx, cachedEntry.TranslationLrc, false, profile, settingsGeneration, prepared.OriginalHash);
            return;
        }

        if (!_llm.CanAutoTranslate(prepared.OriginalHash, profile.TargetLanguage, profile.DailyAutoLimit, out _))
            return;

        string jobKey = $"{ctx.Music.Id}|{prepared.OriginalHash}|{settingsGeneration}|{ctx.CommitVersion}";

        bool demoteCurrent = false;
        InFlightJob? existingToPromote = null;
        lock (_jobsLock)
        {
            if (_foregroundJob is not null)
            {
                if (_foregroundJob.JobKey == jobKey && !_foregroundJob.IsCancellationRequested) return;
                demoteCurrent = true;
            }
            else if (_jobsByKey.TryGetValue(jobKey, out InFlightJob? existing) &&
                     !existing.IsCompleted &&
                     !existing.IsCancellationRequested)
            {
                existingToPromote = existing;
            }
        }

        if (demoteCurrent)
        {
            DemoteForegroundJobToGrace();
            lock (_jobsLock)
            {
                if (_jobsByKey.TryGetValue(jobKey, out InFlightJob? existing) &&
                    !existing.IsCompleted &&
                    !existing.IsCancellationRequested)
                {
                    existingToPromote = existing;
                }
            }
        }

        if (existingToPromote is not null && PromoteGraceJobToForeground(existingToPromote))
            return;

        _ = WaitDwellAndLaunchAsync(generation, ctx, profile, settingsGeneration, prepared, jobKey);
    }

    private async Task WaitDwellAndLaunchAsync(
        int generation,
        ResolvedLyricsContext ctx,
        LlmProviderProfile profile,
        long settingsGeneration,
        PreparedLyricTranslation prepared,
        string jobKey)
    {
        var dwellCts = new CancellationTokenSource();
        CancellationTokenSource? previousDwell;
        lock (_jobsLock)
        {
            previousDwell = _dwellCts;
            _dwellCts = dwellCts;
        }
        SafeCancel(previousDwell);

        bool cancelled = false;
        try
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(dwellCts.Token, _state.Lifecycle.StoppingToken);
            TimeSpan delay = TimeSpan.FromSeconds(Math.Clamp(profile.DwellSeconds, 1, 15));
            if (_scheduler is { } scheduler)
                await scheduler.DelayAsync(delay, linked.Token).ConfigureAwait(false);
            else
                await Task.Delay(delay, linked.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            cancelled = true;
        }
        finally
        {
            lock (_jobsLock)
            {
                if (ReferenceEquals(_dwellCts, dwellCts)) _dwellCts = null;
            }
            dwellCts.Dispose();
        }

        if (cancelled) return;

        RunOnUi(() =>
        {
            if (_stopping || generation != _evaluationGeneration || !ReferenceEquals(_current, ctx)) return;
            LlmActiveSettingsSnapshot activeSnapshot = _llm.CurrentActiveSnapshot;
            if (activeSnapshot.AutoGeneration != settingsGeneration) return;
            if (!activeSnapshot.Enabled || string.IsNullOrWhiteSpace(activeSnapshot.Model))
            {
                CancelForegroundAndGraceJobs();
                return;
            }
            if (!PassesRuntimeGates(ctx)) return;

            if (!_llm.CanAutoTranslate(prepared.OriginalHash, profile.TargetLanguage, profile.DailyAutoLimit, out _))
                return;

            InFlightJob? existingToPromote = null;
            lock (_jobsLock)
            {
                if (_jobsByKey.TryGetValue(jobKey, out InFlightJob? existing) &&
                    !existing.IsCompleted &&
                    !existing.IsCancellationRequested)
                {
                    existingToPromote = existing;
                }
            }
            if (existingToPromote is not null && PromoteGraceJobToForeground(existingToPromote))
                return;

            // 活跃任务开跑前取消仍占着宽限槽的旧歌请求，保持后台最多 1 条在途请求。
            CancelAllGraceJobs();
            LaunchJob(ctx, profile, settingsGeneration, prepared, jobKey);
        });
    }

    private void LaunchJob(
        ResolvedLyricsContext ctx,
        LlmProviderProfile profile,
        long settingsGeneration,
        PreparedLyricTranslation prepared,
        string jobKey)
    {
        var jobCts = CancellationTokenSource.CreateLinkedTokenSource(_state.Lifecycle.StoppingToken);
        var job = new InFlightJob
        {
            JobKey = jobKey,
            MusicId = ctx.Music.Id,
            CommitVersion = ctx.CommitVersion,
            SettingsGeneration = settingsGeneration,
            OriginalHash = prepared.OriginalHash,
            StartedUtc = _clock(),
            Cts = jobCts
        };

        lock (_jobsLock)
        {
            if (_stopping)
            {
                job.IsCompleted = true;
                job.IsCancellationRequested = true;
                jobCts.Dispose();
                return;
            }
            _foregroundJob = job;
            _jobsByKey[jobKey] = job;
            _activeJobs.Add(job);
        }

        job.Task = _tasks.RunAsync(async stoppingToken =>
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(jobCts.Token, stoppingToken);
            string? result = null;
            bool fromCache = false;
            try
            {
                (result, fromCache) = await Task.Run(async () =>
                {
                    if (_llm.TryGetCacheEntry(prepared.OriginalHash, profile.TargetLanguage) is { } cached)
                        return (cached.TranslationLrc, true);

                    string? translated = await _llm
                        .TranslateAutoPreparedAsync(ctx.Music, prepared, profile, linked.Token, settingsGeneration, ctx.CommitVersion)
                        .ConfigureAwait(false);
                    return (translated, false);
                }, linked.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (linked.IsCancellationRequested) { }
            catch (Exception ex) { _logger.LogDebug(ex, "后台翻译任务异常"); }

            RunOnUi(() => OnJobFinished(job, result, fromCache, profile));
        });

        // ApplicationTasks 关闭期间会拒绝新任务并同步返回 CompletedTask，此时立即清理避免悬空 CTS。
        if (job.Task.IsCompleted)
            FinishJobRecord(job);
    }

    private void OnJobFinished(InFlightJob job, string? translationLrc, bool fromCache, LlmProviderProfile profile)
    {
        bool wasCancelled;
        lock (_jobsLock)
        {
            wasCancelled = job.IsCancellationRequested;
        }
        FinishJobRecord(job);

        if (_stopping || wasCancelled || string.IsNullOrWhiteSpace(translationLrc) ||
            job.CommitVersion != TranslationCommitGate.Version(job.MusicId)) return;
        LlmActiveSettingsSnapshot activeSnapshot = _llm.CurrentActiveSnapshot;
        if (!activeSnapshot.Enabled || activeSnapshot.AutoGeneration != job.SettingsGeneration) return;

        if (_current is { } ctx &&
            ctx.CommitVersion == job.CommitVersion &&
            !ctx.HasAuthoritativeTranslation &&
            ReferenceEquals(ctx.Music, _state.Playback.DisplayedPlaybackMusic) &&
            IsTranslationSurfaceVisible(_state) &&
            string.Equals(_currentOriginalHash, job.OriginalHash, StringComparison.Ordinal))
        {
            _ = PublishTranslationOnUiAsync(ctx, translationLrc, !fromCache, profile, job.SettingsGeneration, job.OriginalHash);
        }
    }

    private void FinishJobRecord(InFlightJob job)
    {
        CancellationTokenSource? graceCts;
        CancellationTokenSource jobCts;
        lock (_jobsLock)
        {
            if (job.IsCompleted) return;
            job.IsCompleted = true;
            job.IsGrace = false;
            job.GraceEpoch++;
            _activeJobs.Remove(job);
            if (_jobsByKey.TryGetValue(job.JobKey, out InFlightJob? current) && ReferenceEquals(current, job))
                _jobsByKey.Remove(job.JobKey);
            graceCts = job.GraceCts;
            job.GraceCts = null;
            jobCts = job.Cts;
            _graceJobs.Remove(job);
            if (ReferenceEquals(_foregroundJob, job)) _foregroundJob = null;
        }
        SafeCancel(graceCts);
        try { jobCts.Dispose(); }
        catch (ObjectDisposedException) { }
    }

    private bool PromoteGraceJobToForeground(InFlightJob job)
    {
        CancellationTokenSource? graceCts;
        lock (_jobsLock)
        {
            if (job.IsCompleted || job.IsCancellationRequested || _stopping)
                return false;
            job.IsGrace = false;
            job.GraceEpoch++;
            graceCts = job.GraceCts;
            job.GraceCts = null;
            _graceJobs.Remove(job);
            _foregroundJob = job;
        }
        SafeCancel(graceCts);
        return true;
    }

    private void DemoteForegroundJobToGrace()
    {
        CancellationTokenSource? ctsToCancel = null;
        CancellationTokenSource? newGraceCts = null;
        InFlightJob? jobToWatch = null;
        int graceEpoch = 0;

        lock (_jobsLock)
        {
            if (_foregroundJob is not { } job) return;
            _foregroundJob = null;
            if (job.IsCompleted || job.IsCancellationRequested) return;

            TimeSpan elapsed = _clock() - job.StartedUtc;
            if (elapsed < QuickCancelThreshold || _graceJobs.Count >= 1)
            {
                job.IsCancellationRequested = true;
                if (_jobsByKey.TryGetValue(job.JobKey, out InFlightJob? current) && ReferenceEquals(current, job))
                    _jobsByKey.Remove(job.JobKey);
                ctsToCancel = job.Cts;
            }
            else
            {
                job.IsGrace = true;
                graceEpoch = ++job.GraceEpoch;
                _graceJobs.Add(job);
                newGraceCts = CancellationTokenSource.CreateLinkedTokenSource(_state.Lifecycle.StoppingToken);
                job.GraceCts = newGraceCts;
                jobToWatch = job;
            }
        }

        if (ctsToCancel is not null)
        {
            SafeCancel(ctsToCancel);
            return;
        }

        if (jobToWatch is not null && newGraceCts is not null)
            _ = RunGraceTimeoutAsync(jobToWatch, newGraceCts, graceEpoch);
    }

    private async Task RunGraceTimeoutAsync(InFlightJob job, CancellationTokenSource graceCts, int graceEpoch)
    {
        bool cancelled = false;
        try
        {
            if (_scheduler is { } scheduler)
                await scheduler.DelayAsync(GraceTailTimeout, graceCts.Token).ConfigureAwait(false);
            else
                await Task.Delay(GraceTailTimeout, graceCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            cancelled = true;
        }
        finally
        {
            lock (_jobsLock)
            {
                if (ReferenceEquals(job.GraceCts, graceCts))
                    job.GraceCts = null;
            }
            graceCts.Dispose();
        }

        if (cancelled) return;
        RunOnUi(() =>
        {
            CancellationTokenSource? ctsToCancel = null;
            lock (_jobsLock)
            {
                if (!job.IsCompleted &&
                    !job.IsCancellationRequested &&
                    job.IsGrace &&
                    job.GraceEpoch == graceEpoch)
                {
                    job.IsCancellationRequested = true;
                    job.IsGrace = false;
                    _graceJobs.Remove(job);
                    if (_jobsByKey.TryGetValue(job.JobKey, out InFlightJob? current) && ReferenceEquals(current, job))
                        _jobsByKey.Remove(job.JobKey);
                    ctsToCancel = job.Cts;
                }
            }
            SafeCancel(ctsToCancel);
        });
    }

    private void CancelAllGraceJobs()
    {
        List<CancellationTokenSource> toCancel = [];
        lock (_jobsLock)
        {
            CancelGraceJobsLocked(toCancel);
        }
        foreach (var cts in toCancel)
            SafeCancel(cts);
    }

    private void CancelForegroundAndGraceJobs()
    {
        List<CancellationTokenSource> toCancel = [];
        lock (_jobsLock)
        {
            if (_foregroundJob is not null)
                MarkJobCancelledLocked(_foregroundJob, toCancel);
            CancelGraceJobsLocked(toCancel);
        }
        foreach (var cts in toCancel)
            SafeCancel(cts);
    }

    private void CancelIncompatibleJobs(long activeGeneration)
    {
        List<CancellationTokenSource> toCancel = [];
        lock (_jobsLock)
        {
            if (_foregroundJob is { } fg && fg.SettingsGeneration != activeGeneration)
                MarkJobCancelledLocked(fg, toCancel);
            CancelGraceJobsLocked(toCancel, activeGeneration);
        }
        foreach (var cts in toCancel)
            SafeCancel(cts);
    }

    private void CancelGraceJobsLocked(List<CancellationTokenSource> toCancel, long? keepGeneration = null)
    {
        // MarkJobCancelledLocked 会移除当前项，倒序摘取，锁外再触发取消回调。
        for (int i = _graceJobs.Count - 1; i >= 0; i--)
            if (_graceJobs[i].SettingsGeneration != keepGeneration)
                MarkJobCancelledLocked(_graceJobs[i], toCancel);
    }

    private void MarkJobCancelledLocked(InFlightJob job, List<CancellationTokenSource> toCancel)
    {
        job.IsCancellationRequested = true;
        job.IsGrace = false;
        job.GraceEpoch++;
        if (_jobsByKey.TryGetValue(job.JobKey, out InFlightJob? current) && ReferenceEquals(current, job))
            _jobsByKey.Remove(job.JobKey);
        if (ReferenceEquals(_foregroundJob, job))
            _foregroundJob = null;
        _graceJobs.Remove(job);
        if (job.GraceCts is not null)
        {
            toCancel.Add(job.GraceCts);
            job.GraceCts = null;
        }
        toCancel.Add(job.Cts);
    }

    private async Task PublishTranslationOnUiAsync(
        ResolvedLyricsContext ctx,
        string translationLrc,
        bool writeSidecar,
        LlmProviderProfile profile,
        long settingsGeneration,
        string originalHash)
    {
        if (_stopping || _state.Lifecycle.Phase == AppPhase.Stopping) return;
        if (!ReferenceEquals(_current, ctx) || !ReferenceEquals(ctx.Music, _state.Playback.DisplayedPlaybackMusic))
            return;

        LlmActiveSettingsSnapshot initialSnapshot = _llm.CurrentActiveSnapshot;
        if (!initialSnapshot.Enabled || initialSnapshot.AutoGeneration != settingsGeneration) return;

        bool Superseded() => ctx.CommitVersion != TranslationCommitGate.Version(ctx.Music.Id) ||
            _llm.TryGetCacheEntry(originalHash, profile.TargetLanguage) is { IsManualOverride: true } entry
            && entry.TranslationLrc != translationLrc;

        if (writeSidecar &&
            initialSnapshot.SaveTranslationFile &&
            !ctx.Music.IsRemote &&
            ctx.SelectedSource == LyricsSource.File)
        {
            _ = _tasks.RunAsync(token => Task.Run(async () =>
            {
                try
                {
                    using var lease = await TranslationCommitGate.EnterAsync(token).ConfigureAwait(false);
                    await _refresh.TrySaveLocalTranslationAsync(ctx.Music, ctx.LocalSource, translationLrc, token,
                        () => _llm.CurrentActiveSnapshot is { Enabled: true, SaveTranslationFile: true } current &&
                            current.AutoGeneration == settingsGeneration && !Superseded()).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    _logger.LogWarning(ex, "无法写入大模型翻译侧车文件: {Path}", ctx.Music.Path);
                }
            }, token));
        }

        // 投影与 UI 回调之间若有右键译文提交，只在后台复查本曲，别的歌曲不影响本次投影。
        long manualRevision = _llm.ManualCacheRevision;
        try
        {
            LyricsDocument displayDoc = ctx.Document with
            {
                TranslationLrc = translationLrc,
                PronunciationLrc = ctx.GeneratedPronunciation ?? ctx.Document.PronunciationLrc
            };
            var token = _state.Lifecycle.StoppingToken;
            var projected = await Task.Run(
                () => Superseded() ? null : _refresh.ProjectForDisplay(displayDoc, ctx.Music.Duration.TotalMilliseconds, token),
                token).ConfigureAwait(false);
            if (projected is null) return;

            bool TryPublish()
            {
                if (_stopping || _state.Lifecycle.Phase == AppPhase.Stopping) return true;
                if (!ReferenceEquals(_current, ctx) || !ReferenceEquals(ctx.Music, _state.Playback.DisplayedPlaybackMusic))
                    return true;
                var current = _llm.CurrentActiveSnapshot;
                if (!current.Enabled || current.AutoGeneration != settingsGeneration) return true;
                if (ctx.CommitVersion != TranslationCommitGate.Version(ctx.Music.Id)) return true;
                if (manualRevision != _llm.ManualCacheRevision) return false;
                _current = ctx with { DisplayedCacheTargetLanguage = profile.TargetLanguage };
                _state.Presentation.UILyrics = projected;
                return true;
            }

            while (!await RunOnUiAsync(TryPublish).ConfigureAwait(false))
            {
                manualRevision = _llm.ManualCacheRevision;
                if (await Task.Run(Superseded, token).ConfigureAwait(false)) return;
            }
        }
        catch (OperationCanceledException) { return; }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "投影本地译文失败: {Title}", ctx.Music.Title);
        }
    }

    private bool PassesRuntimeGates(ResolvedLyricsContext ctx)
    {
        if (_stopping || _state.Lifecycle.Phase == AppPhase.Stopping) return false;
        if (!ReferenceEquals(ctx.Music, _state.Playback.DisplayedPlaybackMusic)) return false;
        if (ctx.CommitVersion != TranslationCommitGate.Version(ctx.Music.Id)) return false;
        if (!_state.Playback.IsPlaying) return false;
        if (!IsTranslationSurfaceVisible(_state)) return false;
        return true;
    }

    private void CancelDwell()
    {
        CancellationTokenSource? cts;
        lock (_jobsLock)
        {
            cts = _dwellCts;
        }
        SafeCancel(cts);
    }

    private Task[] CancelAllOnUiThread()
    {
        _authoritativeOverride = null;
        _current = null;
        _currentOriginalHash = null;
        _evaluationGeneration++;
        List<Task> pending;
        List<CancellationTokenSource> toCancel = [];
        lock (_jobsLock)
        {
            if (_dwellCts is not null) toCancel.Add(_dwellCts);
            pending = new List<Task>(_activeJobs.Count);
            foreach (var job in _activeJobs)
            {
                MarkJobCancelledLocked(job, toCancel);
                pending.Add(job.Task);
            }
        }
        foreach (var cts in toCancel)
            SafeCancel(cts);
        return pending.ToArray();
    }

    private void SafeCancel(CancellationTokenSource? cts)
    {
        try { cts?.Cancel(); }
        catch (ObjectDisposedException) { }
        catch (AggregateException ex) { _logger.LogWarning(ex, "后台翻译取消回调失败"); }
    }

    private Task<T> RunOnUiAsync<T>(Func<T> action)
    {
        if (_scheduler is { } scheduler)
        {
            if (scheduler.HasThreadAccess) return Task.FromResult(action());
            var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
            if (!scheduler.TryPost(() =>
            {
                try { tcs.TrySetResult(action()); }
                catch (Exception ex) { tcs.TrySetException(ex); }
            }))
            {
                tcs.TrySetCanceled();
            }
            return tcs.Task;
        }
        return Task.FromResult(action());
    }

    private void RunOnUi(Action action)
    {
        if (_scheduler is { } scheduler)
        {
            if (scheduler.HasThreadAccess) action();
            else _ = scheduler.TryPost(action);
        }
        else
        {
            action();
        }
    }
}
