using BassPlayerIpc.Shared;
using Microsoft.Extensions.Logging.Abstractions;

namespace Microsoft.UI.Dispatching
{
    // Bind the queue to the same dedicated thread that starts the coordinator.
    internal sealed class DispatcherQueue(SynchronizationContext context)
    {
        public static DispatcherQueue GetForCurrentThread() => new(SynchronizationContext.Current!);
        public void TryEnqueue(Action callback) => context.Post(_ => callback(), null);
    }
}

namespace WinUIMusicPlayer.Utils
{
    internal static class ToolUtils
    {
        public static string GetString(string key) => key;
    }
}

namespace WinUIMusicPlayer.State
{
    internal readonly record struct PlaybackTransitionPresentation(long EntryId, long Token, long Epoch,
        long PositionMs, long DurationMs);
}

namespace WinUIMusicPlayer.Services
{
    internal static class App
    {
        internal static IServiceProvider Services = null!;
        internal static NullLogger<T> GetLogger<T>() => NullLogger<T>.Instance;
    }

    internal sealed class PlaybackCoordinator
    {
        public long StopIntentVersion { get; private set; }
        private long _resumedVersion;
        public bool IsStopped => StopIntentVersion != _resumedVersion;
        public void ResumeAfterStop(long version) => _resumedVersion = version;
        public long? RestoredId { get; private set; }
        public void NotifyLocalRestored(long previousId) => RestoredId = previousId;
        public void StopPendingSelection() => StopIntentVersion++;
        public Task DisconnectPlayerAsync()
        {
            StopPendingSelection();
            return Task.CompletedTask;
        }
    }

    internal sealed class RemotePlaybackService
    {
        public Task DisconnectPlayerAsync(bool preserve) => Task.CompletedTask;
    }

    internal sealed class PlaybackProgressService
    {
        public Task<long> DisconnectPlayerAsync(long id) => Task.FromResult(id == 42 ? 1200L : 0L);
        public long Remembered { get; private set; }
        public void RememberRestoredPosition(long positionMs) => Remembered = positionMs;
    }

    internal sealed class AudioProcessService(Func<CancellationToken, Task> restart)
    {
        public int Restarts, Stops;
        public Task RestartAsync(CancellationToken token)
        {
            Restarts++;
            return restart(token);
        }
        public Task StopAsync()
        {
            Stops++;
            return Task.CompletedTask;
        }
    }

    internal sealed record Track(bool IsRemote);
    internal sealed class PlaybackView
    {
        public bool IsPlaybackEngineReady { get; set; } = true;
        public bool IsPlaying { get; set; } = true;
        public string RemotePlaybackStatus { get; set; } = "";
        public string InfoBarTitle { get; set; } = "";
        public string InfoBarMessage { get; set; } = "";
        public bool InfoBarIsOpen { get; set; }
        public Track CurrentPlayingMusic { get; } = new(false);
        public PlaybackView State => this;
        public PlaybackView Playback => this;
        public long LocalPlaybackId => 42;
        public void StopProgressTimer() { }
    }

    public partial class StartupCoordinator
    {
        private readonly int _ui = Environment.CurrentManagedThreadId;
        private Task? _engineInitialization = Task.CompletedTask;
        private bool _engineInitialized;
        internal PlaybackView AppViewModel { get; } = new();
        internal Task Recovery => _audioRecovery;
        internal Action? OnReady;
        internal void Ready(IpcService ipc, AppLifecycle lifecycle)
        {
            lifecycle.TransitionTo(AppPhase.Ready);
            BeginAudioRecovery(ipc, lifecycle);
        }
        internal void Start(IpcService ipc, AppLifecycle lifecycle, ShutdownCoordinator shutdown)
            => ObserveAudioConnection(ipc, lifecycle, shutdown);
        private void UpdatePlaybackEngineReady()
        {
            if (_ui != Environment.CurrentManagedThreadId) throw new Exception("Off-thread UI update");
            AppViewModel.IsPlaybackEngineReady = _engineInitialized;
            OnReady?.Invoke();
        }
    }

    public partial class IpcService
    {
        private DspStateSnapshot? _dspSnapshot;
        private long _lastAtmosFailureSequence, _lastSurroundFailureSequence;
        private bool _legacyFft;
        private bool FftRequested => false;
        public bool ShutdownRequested { get; private set; }
        public bool PreparedPausedSession { get; private set; }
        public Action? DuringPreparation;
        public IpcService(AppLifecycle lifecycle)
        {
            _logger = App.GetLogger<IpcService>();
            _stopping = lifecycle.StoppingToken;
        }

        internal Task PrepareInitialOutputAsync(CancellationToken token) => InitializingAsync().WaitAsync(token);
        internal async Task InitializeMusic(Track track, bool preparePausedSession)
        {
            if (_lastAtmosFailureSequence != 0 || _lastSurroundFailureSequence != 0 || _legacyFft)
                throw new Exception("Previous connection state leaked into replacement");
            await Task.Yield();
            DuringPreparation?.Invoke();
            PreparedPausedSession = preparePausedSession;
        }
        internal async Task<MessageTypeId> ToggleAsync()
            => (await _transport!.RequestAsync(CommandId.PlayButton, [], [])).Type;
        internal bool HasProgress => _stateClient?.TryGetProgress(out _) == true;
        private void QueueShutdown() => ShutdownRequested = true;
        private void OnCommandFailed(CommandId command) { }
        private void OnDspState(DspStateSnapshot dsp) => _dspSnapshot = dsp;
        private void OnTransitionProgressChanged() { }
        private void OnFftData() { }
        private void OnNotification(MessageTypeId type, ReadOnlyMemory<byte> payload) { }
        private void PublishFftRequest(bool enabled) { }
        private void NotifyDspStateChanged()
        {
            _lastAtmosFailureSequence = _lastSurroundFailureSequence = 7;
            _legacyFft = true;
        }
        internal async Task StopAsync()
        {
            Interlocked.Exchange(ref _disposed, 1);
            _connectionStop.Cancel();
            await ClosePipesAsync();
            _connectionStop.Dispose();
        }
    }
}
