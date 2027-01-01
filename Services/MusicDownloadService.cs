#nullable enable
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using WinUIMusicPlayer.Services.RemoteSources;
using WinUIMusicPlayer.ViewModel;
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

    // UI command and badge checks use the source list already loaded at startup.
    // The backend independently rechecks the database, account and plugin generation.
    public static bool IsCandidate(Music? music)
    {
        if (music is not { SourceId: > 0, IsMissing: false, IsDetached: false, IsLiveStream: false,
            IsCueTrack: false, IsCueContainer: false } || music.OnlineTrack?.RequiresMetadataResolution == true)
            return false;

        if (music.OnlineTrack is { } track)
            return track.SourceId == music.SourceId && SupportsDownload(track.ProviderId);
        if (music.Id <= 0 || App.Services?.GetService<WebDavSourcesViewModel>() is not { } sources) return false;
        foreach (var item in sources.Sources)
        {
            var source = item.Source;
            if (source.Id == music.SourceId)
                return source is { Enabled: true, Kind: RemoteSourceKind.Plugin } && SupportsDownload(source.EffectiveProviderId);
        }
        return false;

        static bool SupportsDownload(string id) => MusicSourceProviderRegistry.Default.TryGetDescriptor(id) is
            { IsBuiltIn: false, Status: MusicSourceProviderStatus.Ready, Capabilities.Download: true };
    }

    /// <summary>由 UI 命令调用。上一次对话框退出且后台写入收尾后，才允许开始下一次下载。</summary>
    public Task ShowAsync(Music music)
    {
        if (!_active.IsCompleted || !_lifecycle.IsReady || !IsCandidate(music)
            || App.MainWindow?.Content?.XamlRoot is not { } root) return Task.CompletedTask;

        var dialog = new MusicDownloadDialog(_backend, music);
        return _active = dialog.RunAsync(root, _lifecycle.StoppingToken);
    }
}
