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
    string? DisplayedCacheTargetLanguage);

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
    private string? _currentOriginalHash;
    private CancellationTokenSource? _dwellCts;

    private InFlightJob? _foregroundJob;
    private readonly List<InFlightJob> _graceJobs = [];
    private readonly Dictionary<string, InFlightJob> _jobsByKey = new(StringComparer.Ordinal);

    private sealed class InFlightJob
    {
        public required string JobKey { get; init; }
        public required string OriginalHash { get; init; }
        public required string TargetLanguage { get; init; }
        public required DateTimeOffset StartedUtc { get; init; }
        public required CancellationTokenSource Cts { get; init; }
        public CancellationTokenSource? GraceCts { get; set; }
        public bool IsGrace { get; set; }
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
    }

    public void OnTrackChanged(int ticket) => ClearCurrentTrack(ticket);

    public void OnTrackLyricsResolved(int ticket, Music music, Music snapshot, List<AnimatedWin2dControls.Controls.AnimatedLyricsLineControl.LyricLine> projectedLines)
    {
        if (!_refresh.TryConsumeResolution(snapshot, out LyricsResolutionResult? resolved) ||
            resolved is null ||
            resolved.Document is null ||
            resolved.HasAuthoritativeTranslation)
        {
            ClearCurrentTrack(ticket);
            return;
        }
        NotifyTrackLyricsResolved(new ResolvedLyricsContext(
            ticket,
            music,
            resolved.Document,
            resolved.GeneratedPronunciation,
            resolved.SelectedSource,
            resolved.HasAuthoritativeTranslation,
            resolved.DisplayedCacheTargetLanguage));
    }

    internal void ClearCurrentTrack(int ticket)
    {
        RunOnUi(() =>
        {
            if (_stopping) return;
            if (_current is not null && ticket < _current.Ticket) return;
            _current = null;
            _currentOriginalHash = null;
            _evaluationGeneration++;
            CancelDwell();
            DemoteForegroundJobToGrace();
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
            if (_foregroundJob is not null && _current?.Ticket != context.Ticket)
                DemoteForegroundJobToGrace();

            if (context.HasAuthoritativeTranslation)
            {
                _current = null;
                _currentOriginalHash = null;
                _evaluationGeneration++;
                return;
            }

            _current = context;
            _currentOriginalHash = null;
            _evaluationGeneration++;
            _ = EvaluateCurrentTrackAsync(_evaluationGeneration);
        });
    }

    internal static bool IsTranslationSurfaceVisible(AppState state)
    {
        bool mainDetailVisible = state.DesktopLyrics.IsMainWindowShown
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

    private void OnLlmSettingsChanged(object? sender, EventArgs e) => ScheduleEvaluation();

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
        if (!PassesRuntimeGates(ctx))
        {
            DemoteForegroundJobToGrace();
            return;
        }

        LlmSettingsFile settings;
        try { settings = await _llm.GetSettingsAsync(_state.Lifecycle.StoppingToken).ConfigureAwait(false); }
        catch (OperationCanceledException) { return; }
        catch (Exception ex) { _logger.LogDebug(ex, "读取 LLM 设置失败"); return; }

        if (_scheduler is { } scheduler && !scheduler.HasThreadAccess)
        {
            _ = scheduler.TryPost(() => ContinueEvaluationOnUi(generation, ctx, settings));
        }
        else
        {
            ContinueEvaluationOnUi(generation, ctx, settings);
        }
    }

    private void ContinueEvaluationOnUi(int generation, ResolvedLyricsContext ctx, LlmSettingsFile settings)
    {
        if (_stopping || generation != _evaluationGeneration || !ReferenceEquals(_current, ctx)) return;
        if (!PassesRuntimeGates(ctx))
        {
            DemoteForegroundJobToGrace();
            return;
        }

        LlmProviderProfile? profile = LlmTranslationService.GetActiveProfile(settings);
        if (profile is null || !profile.Enabled || string.IsNullOrWhiteSpace(profile.Model))
        {
            DemoteForegroundJobToGrace();
            return;
        }

        if (!string.IsNullOrWhiteSpace(ctx.DisplayedCacheTargetLanguage) &&
            string.Equals(
                LlmTranslationCache.NormalizeTargetLanguageKey(ctx.DisplayedCacheTargetLanguage),
                LlmTranslationCache.NormalizeTargetLanguageKey(profile.TargetLanguage),
                StringComparison.Ordinal))
        {
            return;
        }

        PreparedLyricTranslation? prepared;
        try
        {
            prepared = LyricsTranslationPipeline.Prepare(
                _parser,
                ctx.Document,
                ctx.Music.Duration.TotalMilliseconds,
                profile.TargetLanguage,
                skipSameLanguage: true,
                _state.Lifecycle.StoppingToken);
        }
        catch (OperationCanceledException) { return; }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "准备歌词翻译失败: {Title}", ctx.Music.Title);
            return;
        }

        if (prepared is null || prepared.SkippedSameLanguage || prepared.UniqueLines.Count == 0)
            return;

        _currentOriginalHash = prepared.OriginalHash;

        if (_llm.TryGetCacheEntry(prepared.OriginalHash, profile.TargetLanguage) is { } cached)
        {
            _ = PublishTranslationOnUiAsync(ctx, cached.TranslationLrc, writeSidecar: false, profile);
            return;
        }

        if (!_llm.CanAutoTranslate(prepared.OriginalHash, profile.TargetLanguage, profile.DailyAutoLimit, out _))
            return;

        string jobKey = $"{prepared.OriginalHash}|{LlmTranslationCache.NormalizeTargetLanguageKey(profile.TargetLanguage)}|{profile.Id}";

        if (_foregroundJob is not null)
        {
            if (_foregroundJob.JobKey == jobKey) return;
            DemoteForegroundJobToGrace();
        }

        if (_jobsByKey.TryGetValue(jobKey, out InFlightJob? existing))
        {
            PromoteGraceJobToForeground(existing);
            return;
        }

        _ = WaitDwellAndLaunchAsync(generation, ctx, profile, prepared, jobKey);
    }

    private async Task WaitDwellAndLaunchAsync(
        int generation,
        ResolvedLyricsContext ctx,
        LlmProviderProfile profile,
        PreparedLyricTranslation prepared,
        string jobKey)
    {
        var dwellCts = new CancellationTokenSource();
        _dwellCts = dwellCts;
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

        RunOnUi(() =>
        {
            if (ReferenceEquals(_dwellCts, dwellCts)) _dwellCts = null;
            dwellCts.Dispose();

            if (cancelled || _stopping || generation != _evaluationGeneration || !ReferenceEquals(_current, ctx)) return;
            if (!PassesRuntimeGates(ctx)) return;

            if (_llm.TryGetCacheEntry(prepared.OriginalHash, profile.TargetLanguage) is { } cached)
            {
                _ = PublishTranslationOnUiAsync(ctx, cached.TranslationLrc, writeSidecar: false, profile);
                return;
            }

            if (!_llm.CanAutoTranslate(prepared.OriginalHash, profile.TargetLanguage, profile.DailyAutoLimit, out _))
                return;

            if (_jobsByKey.TryGetValue(jobKey, out InFlightJob? existing))
            {
                PromoteGraceJobToForeground(existing);
                return;
            }

            // 活跃任务开跑前取消仍占着宽限槽的旧歌请求，保持后台最多 1 条在途请求。
            CancelAllGraceJobs();
            LaunchJob(ctx, profile, prepared, jobKey);
        });
    }

    private void LaunchJob(
        ResolvedLyricsContext ctx,
        LlmProviderProfile profile,
        PreparedLyricTranslation prepared,
        string jobKey)
    {
        var jobCts = CancellationTokenSource.CreateLinkedTokenSource(_state.Lifecycle.StoppingToken);
        var job = new InFlightJob
        {
            JobKey = jobKey,
            OriginalHash = prepared.OriginalHash,
            TargetLanguage = profile.TargetLanguage,
            StartedUtc = _clock(),
            Cts = jobCts
        };

        _foregroundJob = job;
        _jobsByKey[jobKey] = job;

        job.Task = _tasks.RunAsync(async stoppingToken =>
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(jobCts.Token, stoppingToken);
            string? result = null;
            try
            {
                result = await Task.Run(() =>
                    _llm.TranslateAutoPreparedAsync(ctx.Music, prepared, profile, linked.Token), linked.Token)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (linked.IsCancellationRequested) { }
            catch (Exception ex) { _logger.LogDebug(ex, "后台翻译任务异常"); }

            RunOnUi(() => OnJobFinished(job, result, profile));
        });

        // ApplicationTasks 关闭期间会拒绝新任务并同步返回 CompletedTask，此时立即清理避免悬空 CTS。
        if (job.Task.IsCompleted)
        {
            _jobsByKey.Remove(job.JobKey);
            if (ReferenceEquals(_foregroundJob, job)) _foregroundJob = null;
            job.IsCompleted = true;
            job.Cts.Dispose();
        }
    }

    private void OnJobFinished(InFlightJob job, string? translationLrc, LlmProviderProfile profile)
    {
        job.IsCompleted = true;
        job.IsGrace = false;
        if (_jobsByKey.TryGetValue(job.JobKey, out InFlightJob? current) && ReferenceEquals(current, job))
            _jobsByKey.Remove(job.JobKey);
        job.GraceCts?.Cancel();
        job.GraceCts?.Dispose();
        job.GraceCts = null;
        job.Cts.Dispose();
        _graceJobs.Remove(job);
        if (ReferenceEquals(_foregroundJob, job)) _foregroundJob = null;

        if (_stopping || string.IsNullOrWhiteSpace(translationLrc)) return;
        if (_current is { } ctx &&
            !ctx.HasAuthoritativeTranslation &&
            ReferenceEquals(ctx.Music, _state.Playback.DisplayedPlaybackMusic) &&
            IsTranslationSurfaceVisible(_state) &&
            string.Equals(_currentOriginalHash, job.OriginalHash, StringComparison.Ordinal))
        {
            string activeTarget = _llm.CurrentTargetLanguage ?? profile.TargetLanguage;
            if (string.Equals(
                LlmTranslationCache.NormalizeTargetLanguageKey(activeTarget),
                LlmTranslationCache.NormalizeTargetLanguageKey(job.TargetLanguage),
                StringComparison.Ordinal))
            {
                _ = PublishTranslationOnUiAsync(ctx, translationLrc, writeSidecar: true, profile);
            }
        }
    }

    private void PromoteGraceJobToForeground(InFlightJob job)
    {
        job.IsGrace = false;
        job.GraceCts?.Cancel();
        job.GraceCts?.Dispose();
        job.GraceCts = null;
        _graceJobs.Remove(job);
        _foregroundJob = job;
    }

    private void DemoteForegroundJobToGrace()
    {
        if (_foregroundJob is not { } job) return;
        _foregroundJob = null;
        if (job.IsCompleted) return;

        TimeSpan elapsed = _clock() - job.StartedUtc;
        if (elapsed < QuickCancelThreshold || _graceJobs.Count >= 1)
        {
            job.Cts.Cancel();
            return;
        }

        job.IsGrace = true;
        _graceJobs.Add(job);
        var graceCts = CancellationTokenSource.CreateLinkedTokenSource(_state.Lifecycle.StoppingToken);
        job.GraceCts = graceCts;
        _ = RunGraceTimeoutAsync(job, graceCts);
    }

    private async Task RunGraceTimeoutAsync(InFlightJob job, CancellationTokenSource graceCts)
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

        if (cancelled) return;
        RunOnUi(() =>
        {
            if (!job.IsCompleted && job.IsGrace)
                job.Cts.Cancel();
        });
    }

    private void CancelAllGraceJobs()
    {
        foreach (var grace in _graceJobs)
        {
            grace.GraceCts?.Cancel();
            grace.Cts.Cancel();
        }
    }

    private async Task PublishTranslationOnUiAsync(
        ResolvedLyricsContext ctx,
        string translationLrc,
        bool writeSidecar,
        LlmProviderProfile profile)
    {
        if (_stopping || _state.Lifecycle.Phase == AppPhase.Stopping) return;
        if (!ReferenceEquals(_current, ctx) || !ReferenceEquals(ctx.Music, _state.Playback.DisplayedPlaybackMusic))
            return;

        if (writeSidecar && profile.SaveTranslationFile && !ctx.Music.IsRemote && ctx.SelectedSource == LyricsSource.File)
        {
            string basePath = LyricsFilePolicy.SidecarBase(ctx.Music);
            _ = _tasks.RunAsync(async token =>
            {
                try { await LyricsExporter.SaveTranslationFileAsync(basePath, translationLrc, token).ConfigureAwait(false); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                { _logger.LogWarning(ex, "无法写入大模型翻译侧车文件: {Path}", ctx.Music.Path); }
            });
        }

        List<AnimatedWin2dControls.Controls.AnimatedLyricsLineControl.LyricLine> projected;
        try
        {
            LyricsDocument displayDoc = ctx.Document with
            {
                TranslationLrc = translationLrc,
                PronunciationLrc = ctx.GeneratedPronunciation ?? ctx.Document.PronunciationLrc
            };
            projected = await Task.Run(
                () => _refresh.ProjectForDisplay(displayDoc, ctx.Music.Duration.TotalMilliseconds, _state.Lifecycle.StoppingToken),
                _state.Lifecycle.StoppingToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { return; }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "投影本地译文失败: {Title}", ctx.Music.Title);
            return;
        }

        RunOnUi(() =>
        {
            if (_stopping || _state.Lifecycle.Phase == AppPhase.Stopping) return;
            if (!ReferenceEquals(_current, ctx) || !ReferenceEquals(ctx.Music, _state.Playback.DisplayedPlaybackMusic))
                return;
            string activeTarget = _llm.CurrentTargetLanguage ?? profile.TargetLanguage;
            if (!string.Equals(
                LlmTranslationCache.NormalizeTargetLanguageKey(activeTarget),
                LlmTranslationCache.NormalizeTargetLanguageKey(profile.TargetLanguage),
                StringComparison.Ordinal))
            {
                return;
            }
            _current = ctx with { DisplayedCacheTargetLanguage = profile.TargetLanguage };
            _state.Presentation.UILyrics = projected;
        });
    }

    private bool PassesRuntimeGates(ResolvedLyricsContext ctx)
    {
        if (_stopping || _state.Lifecycle.Phase == AppPhase.Stopping) return false;
        if (!ReferenceEquals(ctx.Music, _state.Playback.DisplayedPlaybackMusic)) return false;
        if (!_state.Playback.IsPlaying) return false;
        if (!IsTranslationSurfaceVisible(_state)) return false;
        return true;
    }

    private void CancelDwell()
    {
        _dwellCts?.Cancel();
    }

    private Task[] CancelAllOnUiThread()
    {
        _current = null;
        _currentOriginalHash = null;
        _evaluationGeneration++;
        CancelDwell();
        var pending = new List<Task>(_jobsByKey.Count);
        foreach (var job in _jobsByKey.Values)
        {
            job.GraceCts?.Cancel();
            job.Cts.Cancel();
            pending.Add(job.Task);
        }
        return pending.ToArray();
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
