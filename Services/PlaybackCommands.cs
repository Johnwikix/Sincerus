using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Dispatching;
using System;
using System.ComponentModel;
using System.Collections.Specialized;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.ViewModel;

namespace WinUIMusicPlayer.Services;

/// <summary>所有交互入口共用命令与就绪判定。执行时才进入现有播放实现。</summary>
public sealed class PlaybackCommands : IDisposable, INotifyPropertyChanged
{
    private readonly AppLifecycle _lifecycle;
    private readonly AppViewModel _state;
    private readonly IServiceProvider _services;
    private bool _toggleInFlight;
    private long _playbackIntent;
    private long _lastPauseIntent;
    private long _pendingIntent;
    private bool? _pendingPlaying;
    private long _pendingSelectionVersion;
    private CancellationToken _pendingRequest;
    private TaskCompletionSource<bool>? _pendingReply;
    private volatile bool _disposed;
    private readonly DispatcherQueueHandler _refreshAvailability;
    private INotifyCollectionChanged? _listChanges;
    private Music? _currentMusic;
    public IAsyncRelayCommand ToggleCommand { get; }
    public IAsyncRelayCommand PlayCommand { get; }
    public IAsyncRelayCommand PauseCommand { get; }
    public IRelayCommand NextCommand { get; }
    public IAsyncRelayCommand PreviousCommand { get; }
    public IRelayCommand<long> SeekCommand { get; }
    // 引擎就绪（IPC 连接 + 首曲推送完成）是播放的前提；IsPlaybackEngineReady 只在置位时包含 Ready，
    // 退出转 Stopping 后不会复位，生命周期守卫须单独保留。
    private bool CanPlay => !_disposed && _lifecycle.IsReady && _state.IsPlaybackEngineReady && _state.CurrentPlayingMusic is not null;
    private bool CanSeek => CanPlay && _state.CanSeekDisplayedPlayback && _state.CurrentPlayingMusic is { IsPlayable: true };
    /// <summary>切歌按钮在 UI 上显示的可用状态，与 Next/PreviousCommand 共用同一守卫。</summary>
    public bool CanSwitch => NavigationReady && HasCandidateEntry();
    internal bool NavigationReady => !_disposed && _lifecycle.IsReady && _state.IsPlaybackEngineReady;
    private BassPlayerCommandService Player => _services.GetRequiredService<BassPlayerCommandService>();

    public event PropertyChangedEventHandler? PropertyChanged;

    public PlaybackCommands(AppLifecycle lifecycle, AppViewModel state, IServiceProvider services)
    {
        _lifecycle = lifecycle;
        _state = state;
        _services = services;
        _refreshAvailability = RefreshAvailability;
        ToggleCommand = new AsyncRelayCommand(() => ToggleAsync(null), () => CanPlay, AsyncRelayCommandOptions.AllowConcurrentExecutions);
        // 保持显式命令可用，让 Play -> Pause -> Play 的最后一次意图能够覆盖待执行意图。
        PlayCommand = new AsyncRelayCommand(() => ToggleAsync(true), () => CanPlay, AsyncRelayCommandOptions.AllowConcurrentExecutions);
        PauseCommand = new AsyncRelayCommand(() => ToggleAsync(false), () => CanPlay, AsyncRelayCommandOptions.AllowConcurrentExecutions);
        NextCommand = new RelayCommand(Next, () => CanSwitch);
        PreviousCommand = new AsyncRelayCommand(PreviousAsync, () => CanSwitch, AsyncRelayCommandOptions.AllowConcurrentExecutions);
        SeekCommand = new RelayCommand<long>(Seek, _ => CanSeek);
        lifecycle.Changed += Changed;
        state.PropertyChanged += StateChanged;
        ObserveList();
        ObserveCurrentMusic();
    }
    internal Task<bool> PauseForQueueClearAsync()
    {
        // 清队必须取得自己的暂停回执，不能只给在途的本地切换留下一个待执行标记。
        _playbackIntent++;
        ClearPendingControl();
        return CanPlay ? _services.GetRequiredService<PlaybackCoordinator>().PauseOutputAsync() : Task.FromResult(true);
    }

    internal long IntentVersion => _playbackIntent;
    internal Task<bool> TryControlAsync(bool? playing, CancellationToken request) =>
        ToggleAsync(playing, request, waitForReply: true);

    private async Task<bool> ToggleAsync(bool? playing, CancellationToken request = default, bool waitForReply = false)
    {
        request.ThrowIfCancellationRequested();
        if (!CanPlay) return false;
        var remote = _services.GetRequiredService<RemotePlaybackService>();
        var coordinator = _services.GetRequiredService<PlaybackCoordinator>();
        bool pausing = playing == false || (playing is null &&
            (_state.CurrentPlayingMusic?.IsRemote == true ? remote.WantsPlay : _state.IsPlaying));
        if (_toggleInFlight && playing is null && _state.CurrentPlayingMusic?.IsRemote == false)
            return false;
        long intent = ++_playbackIntent;
        if (pausing) _lastPauseIntent = intent;
        coordinator.SetLocalStartPaused(pausing);
        if (pausing)
        {
            if (_state.State.Playback.PendingSelection is not null) coordinator.CancelPendingSelection();
            long selection = coordinator.SelectionVersion;
            bool applied = false;
            bool dispatched = false;
            await coordinator.RunTransitionControlAsync(async () =>
            {
                if (intent == _playbackIntent && selection == coordinator.SelectionVersion && !request.IsCancellationRequested)
                {
                    dispatched = CanPlay;
                    applied = await ApplyPlaybackIntentAsync(false, remote, coordinator, request, waitForReply, intent);
                }
            });
            // 无缝切换取消期间，下一次暂停也可能在等待，尚未进入本地命令队列。
            if (!dispatched && intent == _lastPauseIntent)
                coordinator.CompleteLocalPause(selection, acknowledged: false, sent: false);
            return applied && intent == _playbackIntent && selection == coordinator.SelectionVersion;
        }

        long version = coordinator.SelectionVersion;
        if (!coordinator.OutputPause.IsCompleted) await coordinator.OutputPause.WaitAsync(request);
        request.ThrowIfCancellationRequested();
        return intent == _playbackIntent && version == coordinator.SelectionVersion &&
            await ApplyPlaybackIntentAsync(playing, remote, coordinator, request, waitForReply, intent) && intent == _playbackIntent;
    }

    private async Task<bool> ApplyPlaybackIntentAsync(bool? playing, RemotePlaybackService remote, PlaybackCoordinator coordinator,
        CancellationToken request, bool waitForReply, long intent)
    {
        if (!CanPlay) return false;
        if (playing != false && !_state.IsPlaying && _state.State.Playback.PendingSelection is null &&
            _state.CurrentPlayingMusic is { IsRemote: false, SongId: > 0 } current && (current.IsMissing || current.IsDetached) &&
            _state.State.Queue.RequestedVersion(_state.State.Queue.CurrentEntryId) == 0)
        {
            return await coordinator.TryPlayAsync(current, _state.State.Queue.CurrentEntryId, false, request);
        }
        if (_state.CurrentPlayingMusic?.IsRemote == true)
        {
            if (playing == false) return await coordinator.PauseOutputAsync();
            if (remote.NeedsStart || coordinator.PreparingRemoteRequest) return await coordinator.TryResumeAsync(request);
            long stop = coordinator.StopIntentVersion;
            if (!await remote.SetIntentAsync(true, request) || !remote.WantsPlay) return false;
            coordinator.ResumeAfterStop(stop);
            return true;
        }
        if (_toggleInFlight)
        {
            // UI 连点只保留最新明确意图。自动化调用还需等待自己的回执，不能把入队当成成功。
            if (!playing.HasValue) return false;
            ClearPendingControl();
            _pendingPlaying = playing;
            _pendingIntent = intent;
            _pendingSelectionVersion = coordinator.SelectionVersion;
            _pendingRequest = request;
            if (!waitForReply) return true;
            _pendingReply = new(TaskCreationOptions.RunContinuationsAsynchronously);
            return await _pendingReply.Task.WaitAsync(request);
        }

        _toggleInFlight = true;
        TaskCompletionSource<bool>? reply = null;
        try
        {
            while (true)
            {
                long selection = coordinator.SelectionVersion;
                bool sent = !request.IsCancellationRequested;
                bool applied = sent &&
                    await Player.PlayButton(pauseOnly: playing == false, request, playOnly: playing == true) &&
                    CanPlay && selection == coordinator.SelectionVersion;
                // 切换时状态通知可能落后于引擎，待播确认应遵循实际暂停回执。
                if (playing == false && (applied || intent == _lastPauseIntent))
                    coordinator.CompleteLocalPause(selection, applied, sent);
                else if (playing == true && !applied && intent > _lastPauseIntent)
                {
                    // Play 覆盖了尚未发出的暂停。等在途命令都已返回，才可解除临时等待。
                    // 已确认的暂停仍由下一次成功播放的回执解除。
                    coordinator.CompleteLocalPause(selection, acknowledged: false, sent: false);
                }
                else if (applied && playing is null && !_state.IsPlaying)
                {
                    coordinator.SetLocalStartPaused(true);
                    coordinator.CompleteLocalPause(selection, true);
                    if (_pendingPlaying == true && _pendingIntent > _lastPauseIntent) coordinator.SetLocalStartPaused(false);
                }
                reply?.TrySetResult(applied);
                if (!_pendingPlaying.HasValue) return applied;
                if (!CanPlay || _pendingSelectionVersion != coordinator.SelectionVersion) return false;
                playing = _pendingPlaying;
                intent = _pendingIntent;
                request = _pendingRequest;
                reply = _pendingReply;
                _pendingReply = null;
                _pendingPlaying = null;
                _pendingRequest = default;
            }
        }
        finally
        {
            reply?.TrySetResult(false);
            ClearPendingControl();
            _toggleInFlight = false;
        }
    }

    private void ClearPendingControl()
    {
        _pendingReply?.TrySetResult(false);
        _pendingReply = null;
        _pendingPlaying = null;
        _pendingRequest = default;
    }

    private void Next() { if (CanSwitch) Player.PlayNextTrack(); }
    private async Task PreviousAsync()
    {
        if (!CanSwitch) return;
        var coordinator = _services.GetRequiredService<PlaybackCoordinator>();
        await coordinator.TrySwitchAsync(-1);
    }
    private bool HasCandidateEntry()
    {
        // 手动上下首不重播当前条目。找到两个候选即可确定可切换，不必每次都扫描当前索引。
        int candidate = -1;
        for (int i = 0; i < _state.CurrentPlayingList.Count; i++)
        {
            if (!CanAttemptEntry(_state, i)) continue;
            if (candidate >= 0) return true;
            candidate = i;
        }
        return candidate >= 0 && candidate != _state.GetSelectedPlaybackIndex();
    }
    internal static int FindCandidateIndex(AppViewModel state, int current, int direction,
        bool allowSingleEntryReplay = false, bool wrapAround = true)
    {
        var list = state.CurrentPlayingList;
        if (list.Count == 0) return -1;
        if (!wrapAround)
        {
            if (current < 0 || current >= list.Count) return -1;
            for (int index = current + direction; (uint)index < (uint)list.Count; index += direction)
                if (CanAttemptEntry(state, index)) return index;
            return -1;
        }
        int wrapped = current;
        for (int i = 0; i < list.Count; i++)
        {
            wrapped = (wrapped + direction + list.Count) % list.Count;
            // 来源状态只是上次探活的结果；实际可用性由协调器重新确认。
            if (CanAttemptEntry(state, wrapped) &&
                (wrapped != current || (allowSingleEntryReplay && list.Count == 1))) return wrapped;
        }
        return -1;
    }
    internal static bool CanAttemptEntry(AppViewModel state, int index)
    {
        var row = state.CurrentPlayingList[index];
        var queue = state.State.Queue;
        long entry = queue.EntryIdAt(index);
        int pinned = queue.RequestedVersion(entry);
        int scope = queue.SourceScope(entry);
        if (pinned > 0 && pinned != row.Id)
        {
            var exact = state.FindById(pinned);
            return exact is not null && Eligible(exact, scope);
        }
        if (Eligible(row, scope)) return true;
        if (pinned > 0 || row.SongId <= 0) return false;
        foreach (var version in state.FindVersions(row.SongId))
            if (Eligible(version, scope)) return true;
        return false;

        static bool Eligible(Music music, int scope) => SongVersionPolicy.InScope(music, scope) && (music.IsRemote || music.IsPlayable);
    }

    private void Seek(long milliseconds) { if (CanSeek) Player.ChangeWaveChannelTime(Math.Max(0, milliseconds)); }
    private void StateChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(AppViewModel.CanSeekDisplayedPlayback)) SeekCommand.NotifyCanExecuteChanged();
        if (e.PropertyName is nameof(AppViewModel.CurrentPlayingMusic) or nameof(AppViewModel.CurrentPlayingList)
            or nameof(AppViewModel.IsPlaybackEngineReady))
        {
            if (e.PropertyName == nameof(AppViewModel.CurrentPlayingMusic)) ObserveCurrentMusic();
            Changed(sender, EventArgs.Empty);
        }
    }
    private void ObserveCurrentMusic()
    {
        if (ReferenceEquals(_currentMusic, _state.CurrentPlayingMusic)) return;
        if (_currentMusic is not null) _currentMusic.PropertyChanged -= CurrentMusicChanged;
        _currentMusic = _state.CurrentPlayingMusic;
        if (_currentMusic is not null) _currentMusic.PropertyChanged += CurrentMusicChanged;
    }
    private void CurrentMusicChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(Music.IsRemoteOffline) or nameof(Music.IsPlayable)) Changed(sender, EventArgs.Empty);
    }
    private void ObserveList()
    {
        if (ReferenceEquals(_listChanges, _state.CurrentPlayingList)) return;
        if (_listChanges is not null) _listChanges.CollectionChanged -= ListChanged;
        _listChanges = _state.CurrentPlayingList as INotifyCollectionChanged;
        if (_listChanges is not null) _listChanges.CollectionChanged += ListChanged;
    }
    private void ListChanged(object? sender, NotifyCollectionChangedEventArgs e) => Changed(sender, EventArgs.Empty);
    private void Changed(object? sender, EventArgs e)
    {
        if (_disposed) return;
        var queue = App.MainWindow.DispatcherQueue;
        if (queue.HasThreadAccess) RefreshAvailability();
        else queue.TryEnqueue(_refreshAvailability);
    }
    private void RefreshAvailability()
    {
        if (_disposed) return;
        ObserveList();
        ToggleCommand.NotifyCanExecuteChanged();
        PlayCommand.NotifyCanExecuteChanged();
        PauseCommand.NotifyCanExecuteChanged();
        NextCommand.NotifyCanExecuteChanged();
        PreviousCommand.NotifyCanExecuteChanged();
        SeekCommand.NotifyCanExecuteChanged();
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(CanSwitch)));
    }
    public void Dispose()
    {
        _disposed = true;
        ClearPendingControl();
        _lifecycle.Changed -= Changed;
        _state.PropertyChanged -= StateChanged;
        if (_listChanges is not null) _listChanges.CollectionChanged -= ListChanged;
        if (_currentMusic is not null) _currentMusic.PropertyChanged -= CurrentMusicChanged;
    }
}
