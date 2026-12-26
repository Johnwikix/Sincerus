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
    private bool? _pendingPlaying;
    private long _pendingSelectionVersion;
    private CancellationToken _pendingRequest;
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
    public bool CanSwitch => !_disposed && _lifecycle.IsReady && _state.IsPlaybackEngineReady && HasCandidateEntry();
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
        _pendingPlaying = null;
        return CanPlay ? _services.GetRequiredService<PlaybackCoordinator>().PauseOutputAsync() : Task.FromResult(true);
    }

    internal long IntentVersion => _playbackIntent;
    internal Task<bool> TryPlayRequestedAsync(CancellationToken request) => ToggleAsync(true, request);

    private async Task<bool> ToggleAsync(bool? playing, CancellationToken request = default)
    {
        request.ThrowIfCancellationRequested();
        if (!CanPlay) return false;
        var remote = _services.GetRequiredService<RemotePlaybackService>();
        var coordinator = _services.GetRequiredService<PlaybackCoordinator>();
        bool pausing = playing == false || (playing is null &&
            (_state.CurrentPlayingMusic?.IsRemote == true ? remote.WantsPlay : _state.IsPlaying));
        long intent = ++_playbackIntent;
        if (pausing)
        {
            if (_state.State.Playback.PendingSelection is not null) coordinator.CancelPendingSelection();
            long selection = coordinator.SelectionVersion;
            await coordinator.RunTransitionControlAsync(() => intent == _playbackIntent && selection == coordinator.SelectionVersion
                ? ApplyPlaybackIntentAsync(false, remote, coordinator) : Task.CompletedTask);
            return true;
        }
        else
        {
            long selection = coordinator.SelectionVersion;
            if (!coordinator.OutputPause.IsCompleted) await coordinator.OutputPause.WaitAsync(request);
            request.ThrowIfCancellationRequested();
            return intent == _playbackIntent && selection == coordinator.SelectionVersion &&
                await ApplyPlaybackIntentAsync(playing, remote, coordinator, request) && intent == _playbackIntent;
        }
    }

    private async Task<bool> ApplyPlaybackIntentAsync(bool? playing, RemotePlaybackService remote, PlaybackCoordinator coordinator,
        CancellationToken request = default)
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
            // 重复 toggle 合并；显式播放/暂停保存最新意图，在后端确认状态后再判断。
            if (playing.HasValue)
            {
                _pendingPlaying = playing;
                _pendingSelectionVersion = coordinator.SelectionVersion;
                _pendingRequest = request;
            }
            return true;
        }
        // 本地选曲命令可能已排队，尚未收到 IsPlaying 通知。显式暂停必须按顺序发给播放器。
        if (playing == true && _state.IsPlaying) return true;
        _toggleInFlight = true;
        try
        {
            do
            {
                _pendingPlaying = null;
                if (!request.IsCancellationRequested)
                    await Player.PlayButton(pauseOnly: playing == false, request);
                // 等待旧命令回执期间可能已经选了另一首，甚至重新选了同一曲目。
                if (_pendingPlaying.HasValue && _pendingSelectionVersion != coordinator.SelectionVersion)
                    return false;
                playing = _pendingPlaying;
                request = _pendingRequest;
            }
            while (CanPlay && playing.HasValue && (!playing.Value || !_state.IsPlaying));
            return true;
        }
        finally
        {
            _pendingPlaying = null;
            _pendingRequest = default;
            _toggleInFlight = false;
        }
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
        for (int i = 0; i < _state.CurrentPlayingList.Count; i++)
            if (CanAttemptEntry(_state, i)) return true;
        return false;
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
        _lifecycle.Changed -= Changed;
        _state.PropertyChanged -= StateChanged;
        if (_listChanges is not null) _listChanges.CollectionChanged -= ListChanged;
        if (_currentMusic is not null) _currentMusic.PropertyChanged -= CurrentMusicChanged;
    }
}
