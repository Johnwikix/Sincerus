using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.UI.Dispatching;
using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using WinUIMusicPlayer.Utils;

namespace WinUIMusicPlayer.Services;

public partial class StartupCoordinator
{
    private Task _audioRecovery = Task.CompletedTask;
    private long? _lastAudioRestart;
    private bool _audioRecoveryFailed;

    private void ObserveAudioConnection(IpcService ipc, AppLifecycle lifecycle, ShutdownCoordinator shutdown)
    {
        var dispatcher = DispatcherQueue.GetForCurrentThread();
        void Disconnected() => dispatcher.TryEnqueue(() => BeginAudioRecovery(ipc, lifecycle));
        ipc.Disconnected += Disconnected;
        shutdown.RegisterStop(() =>
        {
            ipc.Disconnected -= Disconnected;
            return _audioRecovery;
        });
    }

    private void BeginAudioRecovery(IpcService ipc, AppLifecycle lifecycle)
    {
        // 只在 UI 线程开始恢复，避免与 EnableInteraction、退出及上一轮首推交错。
        if (!lifecycle.IsReady || !ipc.HasDisconnected || _audioRecoveryFailed || !_audioRecovery.IsCompleted) return;
        _audioRecovery = RecoverAudioAsync(ipc, lifecycle.StoppingToken);
    }

    private async Task RecoverAudioAsync(IpcService ipc, CancellationToken stopping)
    {
        var logger = App.GetLogger<StartupCoordinator>();
        try
        {
            AppViewModel.IsPlaybackEngineReady = false;
            AppViewModel.IsPlaying = false;
            AppViewModel.StopProgressTimer();
            if (_engineInitialization is not null) await _engineInitialization;
            stopping.ThrowIfCancellationRequested();
            _engineInitialized = false;
            var music = AppViewModel.CurrentPlayingMusic;
            var playback = App.Services.GetRequiredService<PlaybackCoordinator>();
            var remote = App.Services.GetRequiredService<RemotePlaybackService>();
            long previousId = AppViewModel.State.Playback.LocalPlaybackId;
            bool interrupted = !playback.IsStopped;
            var progressService = App.Services.GetRequiredService<PlaybackProgressService>();
            var progress = progressService.DisconnectPlayerAsync(previousId);
            AppViewModel.RemotePlaybackStatus = "";
            var pipes = ipc.ClosePipesAsync();
            var disconnect = playback.DisconnectPlayerAsync();
            // DisconnectPlayerAsync 先同步作废旧播放意图。之后的停止命令必须覆盖待恢复的位置。
            long stopIntent = playback.StopIntentVersion;
            await Task.WhenAll(progress, pipes, disconnect,
                remote.DisconnectPlayerAsync(interrupted && music?.IsRemote == true));
            stopping.ThrowIfCancellationRequested();

            long position = await progress;
            // 一次故障只重启一次。反复崩溃时保留曲库与故障提示，避免后台无限拉起。
            if (_lastAudioRestart is long last && Stopwatch.GetElapsedTime(last) < TimeSpan.FromMinutes(1))
                throw new InvalidOperationException("Audio player disconnected again within one minute.");
            _lastAudioRestart = Stopwatch.GetTimestamp();
            await App.Services.GetRequiredService<AudioProcessService>().RestartAsync(stopping);
            stopping.ThrowIfCancellationRequested();
            await ipc.ReconnectAsync();
            await ipc.PrepareInitialOutputAsync(stopping);
            stopping.ThrowIfCancellationRequested();
            // 未确认的 PlayButton 是切换命令，重放可能违背用户暂停或停止意图。
            bool restoringLocal = interrupted && music is { IsRemote: false }
                && ReferenceEquals(music, AppViewModel.CurrentPlayingMusic) && stopIntent == playback.StopIntentVersion;
            await ipc.InitializeMusic(AppViewModel.CurrentPlayingMusic, preparePausedSession: restoringLocal && position > 0);
            stopping.ThrowIfCancellationRequested();
            if (!ipc.IsConnected) throw new InvalidOperationException("Audio player disconnected during recovery.");
            if (interrupted && ReferenceEquals(music, AppViewModel.CurrentPlayingMusic)
                && stopIntent == playback.StopIntentVersion)
            {
                // 只解除内部断线屏障，不发 Play；再次断线时仍能区分暂停与用户主动停止。
                playback.ResumeAfterStop(stopIntent);
                if (restoringLocal)
                {
                    if (position > 0)
                    {
                        ipc.RestorePosition(position);
                        progressService.RememberRestoredPosition(position);
                    }
                    playback.NotifyLocalRestored(previousId);
                }
            }
            _engineInitialized = true;
            UpdatePlaybackEngineReady();
            logger.LogInformation("Audio player reconnected, waiting for playback input");
        }
        catch (Exception) when (stopping.IsCancellationRequested) { }
        catch (Exception ex)
        {
            logger.LogError(ex, "Audio player recovery failed");
            _audioRecoveryFailed = true;
            _engineInitialized = false;
            try
            {
                await ipc.ClosePipesAsync();
                await App.Services.GetRequiredService<AudioProcessService>().StopAsync();
            }
            catch (Exception cleanupError)
            {
                logger.LogWarning(cleanupError, "Failed to stop disconnected audio player");
            }
            if (stopping.IsCancellationRequested) return;
            try
            {
                AppViewModel.IsPlaybackEngineReady = false;
                AppViewModel.InfoBarTitle = ToolUtils.GetString("Error");
                AppViewModel.InfoBarMessage = ToolUtils.GetString("AudioRecoveryFailed");
                AppViewModel.InfoBarIsOpen = true;
            }
            catch (Exception notificationError)
            {
                logger.LogWarning(notificationError, "Unable to show audio recovery failure");
            }
        }
    }
}
