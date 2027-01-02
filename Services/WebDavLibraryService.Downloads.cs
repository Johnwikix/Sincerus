#nullable enable
using System;
using System.Threading;
using System.Threading.Tasks;
using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.Services.RemoteSources;

namespace WinUIMusicPlayer.Services;

public sealed partial class WebDavLibraryService
{
    // UI observers use the same source and account checks as playback. No plugin calls or library writes.
    internal event Action<string>? DownloadSaved;

    internal void NotifyDownloadSaved(string resourceId) =>
        App.MainWindow?.DispatcherQueue.TryEnqueue(() => DownloadSaved?.Invoke(resourceId));

    internal async Task<PluginDownloadStore?> FindDownloadAsync(Music music, CancellationToken token)
    {
        if (music.OnlineTrack != null)
            return (await FindOnlineDownloadAsync(music, token).ConfigureAwait(false))?.Store;
        if (music.Id <= 0) return null;
        var (source, track) = await ResolveAsync(music).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        return StoredDownload(source, track);
    }
}
