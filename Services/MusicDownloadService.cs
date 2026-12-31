#nullable enable
using System.Threading.Tasks;
using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.View.SubView;

namespace WinUIMusicPlayer.Services;

public sealed class MusicDownloadService
{
    private readonly MusicDownloadBackend _backend;
    private readonly AppLifecycle _lifecycle;
    private Task _active = Task.CompletedTask;

    internal MusicDownloadService(MusicDownloadBackend backend, AppLifecycle lifecycle, ShutdownCoordinator shutdown)
    {
        _backend = backend;
        _lifecycle = lifecycle;
        shutdown.RegisterStop(() => _active);
    }

    public static bool IsCandidate(Music? music) =>
        music is { SourceId: > 0, IsMissing: false, IsDetached: false, IsLiveStream: false,
            IsCueTrack: false, IsCueContainer: false } && music.OnlineTrack?.RequiresMetadataResolution != true;

    /// <summary>由 UI 命令调用。上一次对话框退出且后台写入收尾后，才允许开始下一次下载。</summary>
    public Task ShowAsync(Music music)
    {
        if (!_active.IsCompleted || !_lifecycle.IsReady || !IsCandidate(music)
            || App.MainWindow?.Content?.XamlRoot is not { } root) return Task.CompletedTask;

        var dialog = new MusicDownloadDialog(_backend, music);
        return _active = dialog.RunAsync(root, _lifecycle.StoppingToken);
    }
}
