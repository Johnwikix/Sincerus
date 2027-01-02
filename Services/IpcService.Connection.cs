using BassPlayerIpc.Shared;
using Microsoft.Extensions.Logging;
using System;
using System.Threading;
using System.Threading.Tasks;

namespace WinUIMusicPlayer.Services
{
    public partial class IpcService
    {
        private readonly object _lifecycleGate = new();
        private readonly CancellationTokenSource _connectionStop = new();
        private Task? _initializationTask;
        private PipeStateClient? _stateClient;
        private PipeCommandClient? _transport;
        private int _connected;
        private int _disposed;
        private int _faulted;

        /// <summary>命令与状态管道属于同一播放进程；只有两条管道同时有效时才可用。</summary>
        public bool IsConnected => Volatile.Read(ref _connected) == 1;

        private readonly ILogger<IpcService> _logger;
        private readonly CancellationToken _stopping;
        internal event Action? Disconnected;
        internal bool HasDisconnected => Volatile.Read(ref _faulted) != 0;

        public Task InitializingAsync()
        {
            lock (_lifecycleGate)
            {
                if (_disposed != 0) return Task.CompletedTask;
                return _initializationTask ??= ConnectAsync(reconnecting: false);
            }
        }

        private async Task ConnectAsync(bool reconnecting)
        {
            PipeCommandClient? commands = null;
            PipeStateClient? state = null;
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_connectionStop.Token, _stopping);
            timeout.CancelAfter(TimeSpan.FromSeconds(20));
            try
            {
                commands = await PipeCommandClient.ConnectAsync(IpcConstants.ControlPipeName, timeout.Token).ConfigureAwait(false);
                state = await PipeStateClient.ConnectAsync(IpcConstants.StatePipeName, timeout.Token).ConfigureAwait(false);
                if (commands.InstanceId != state.InstanceId) throw new InvalidOperationException("Audio pipe instance mismatch.");
                lock (_lifecycleGate)
                {
                    timeout.Token.ThrowIfCancellationRequested();
                    if (_disposed != 0) return;
                    _faulted = 0;
                    _legacyFft = false;
                    _lastAtmosFailureSequence = _lastSurroundFailureSequence = 0;
                    _transport = commands;
                    _stateClient = state;
                    commands.CommandFailed += OnCommandFailed;
                    commands.Faulted += OnTransportFault;
                    state.Faulted += OnTransportFault;
                    state.DspStateChanged += OnDspState;
                    state.TransitionProgressChanged += OnTransitionProgressChanged;
                    state.FftUpdated += OnFftData;
                    state.NotificationReceived += OnNotification;
                    Volatile.Write(ref _connected, 1);
                    // Visualizers may request FFT before connection.
                    if (FftRequested)
                        PublishFftRequest(enabled: true);
                    state.Start();
                    commands = null;
                    state = null;
                }
            }
            catch (Exception) when (_connectionStop.IsCancellationRequested || _stopping.IsCancellationRequested) { }
            catch (Exception ex) when (!reconnecting)
            {
                _logger.LogCritical(ex, "Audio pipe connection failed; exiting.");
                QueueShutdown();
                throw;
            }
            finally
            {
                if (state is not null) await state.DisposeAsync().ConfigureAwait(false);
                if (commands is not null) await commands.DisposeAsync().ConfigureAwait(false);
            }
        }

        private void OnTransportFault(Exception exception)
        {
            lock (_lifecycleGate)
            {
                if (_disposed != 0 || Interlocked.Exchange(ref _faulted, 1) != 0) return;
                Volatile.Write(ref _connected, 0);
                Volatile.Write(ref _dspSnapshot, null);
            }
            if (_stopping.IsCancellationRequested) return;
            _logger.LogWarning(exception, "Audio pipe disconnected");
            NotifyDspStateChanged();
            Disconnected?.Invoke();
        }

        internal void RestorePosition(long positionMs)
        {
            // 恢复时轮询还未启动，不能建立等待 SeekId 的用户定位屏障。直接换曲可能覆盖确认帧。
            if (!TryPublishPosition(positionMs, seekId: 0))
                throw new InvalidOperationException("Audio recovery seek could not be queued.");
        }

        private bool TryPublishPosition(long positionMs, long seekId)
        {
            var request = new ChangePositionRequest { PositionMs = positionMs, SeekId = seekId };
            Span<byte> payload = stackalloc byte[BinarySerializer.ChangePositionRequestSize];
            BinarySerializer.WriteChangePositionRequest(payload, request);
            return _transport?.Publish(CommandId.ChangePosition, payload, coalesce: false) == true;
        }

        internal Task ReconnectAsync()
        {
            lock (_lifecycleGate)
            {
                ObjectDisposedException.ThrowIf(_disposed != 0, this);
                _stopping.ThrowIfCancellationRequested();
                return _initializationTask = ConnectAsync(reconnecting: true);
            }
        }

        // 先移除两个入口，等旧读写任务连同回调全部返回后才允许发布下一代连接。
        internal async Task ClosePipesAsync()
        {
            PipeStateClient? state;
            PipeCommandClient? commands;
            lock (_lifecycleGate)
            {
                state = _stateClient;
                commands = _transport;
                _stateClient = null;
                _transport = null;
                Volatile.Write(ref _connected, 0);
                Volatile.Write(ref _dspSnapshot, null);
            }
            if (state is not null)
            {
                state.Faulted -= OnTransportFault;
                state.DspStateChanged -= OnDspState;
                state.TransitionProgressChanged -= OnTransitionProgressChanged;
                state.FftUpdated -= OnFftData;
                state.NotificationReceived -= OnNotification;
                try { await state.DisposeAsync().ConfigureAwait(false); }
                catch (Exception ex) { _logger.LogWarning(ex, "Audio state pipe cleanup failed"); }
            }
            if (commands is not null)
            {
                commands.Faulted -= OnTransportFault;
                commands.CommandFailed -= OnCommandFailed;
                try { await commands.DisposeAsync().ConfigureAwait(false); }
                catch (Exception ex) { _logger.LogWarning(ex, "Audio command pipe cleanup failed"); }
            }
        }
    }
}
