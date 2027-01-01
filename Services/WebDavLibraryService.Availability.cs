using CommunityToolkit.WinUI;
using Microsoft.Extensions.Logging;
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.Services.WebDav;
using WinUIMusicPlayer.Services.RemoteSources;

namespace WinUIMusicPlayer.Services;

public sealed partial class WebDavLibraryService
{
    private readonly Dictionary<int, (long Version, CancellationTokenSource Cancel, Task Work)> _probes = [];
    private readonly HashSet<Task> _probeWork = [];
    private readonly WebDavAvailability _availability = new();
    // A missing/disabled provider cannot be made available by a late successful network probe.
    // Replace the set on the UI thread, never mutate a snapshot held by a background reader.
    private volatile HashSet<int> _blockedSources = [];
    private HashSet<int> _disabledSources = [];
    public bool IsSourceOffline(int sourceId) => _blockedSources.Contains(sourceId) || _availability.IsOffline(sourceId);

    internal void RefreshSourceAvailability(IReadOnlyList<WebDavSource> sources)
    {
        HashSet<int> blocked = [], disabled = [];
        foreach (var source in sources)
        {
            if (!source.Enabled) disabled.Add(source.Id);
            if (!source.Enabled || GetSourceHealth(source) != SourcePluginHealthState.Ready)
                blocked.Add(source.Id);
            else if (_blockedSources.Contains(source.Id))
                _availability.Invalidate(source.Id, offline: false);
        }
        _disabledSources = disabled;
        _blockedSources = blocked;
        ApplyAvailability(null);
    }

    private void UpdateSourceState(Music music)
    {
        music.IsSourceDisabled = _disabledSources.Contains(music.SourceId);
        music.IsRemoteOffline = IsSourceOffline(music.SourceId);
    }

    private void ApplyAvailability(int? sourceId)
    {
        if (_library == null || _stop.IsCancellationRequested) return;
        bool changed = false;
        foreach (var music in _library.SongsSource)
        {
            if (!music.IsRemote || sourceId.HasValue && music.SourceId != sourceId.Value) continue;
            bool wasPlayable = music.IsPlayable;
            UpdateSourceState(music);
            changed |= wasPlayable != music.IsPlayable;
        }
        foreach (var music in _library.CurrentPlayingList)
            if (music.IsRemote && (!sourceId.HasValue || music.SourceId == sourceId.Value))
                UpdateSourceState(music);
        if (_library.CurrentPlayingMusic is { IsRemote: true } current && (!sourceId.HasValue || current.SourceId == sourceId.Value))
            UpdateSourceState(current);
        if (changed) _library.NotifyVersionAvailabilityChanged();
    }

    public void ReportSourceFailure(int sourceId)
    {
        _availability.ReportFailure(sourceId);
        PublishAvailability(sourceId);
    }

    internal async Task<(WebDavSource Source, PluginDownloadStore Store)?> FindOnlineDownloadAsync(
        Music music, CancellationToken token)
    {
        if (music.OnlineTrack is not { IsLiveStream: false, RequiresMetadataResolution: false } item ||
            GetProviderDescriptor(item.ProviderId)?.Capabilities.Download != true) return null;
        var source = await database.GetRemoteSourceAsync(item.SourceId).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        if (source == null || GetSourceHealth(source) != SourcePluginHealthState.Ready) return null;
        var descriptor = GetProviderDescriptor(source);
        if (!OnlineTrackAuthorization.Matches(music, source, descriptor) ||
            PluginDownloadStore.For(source, descriptor, item.ExternalId, item.CoverId, item.ExtraMetaJson) is not { } store) return null;
        return (source, store);
    }

    internal PluginDownloadStore? StoredDownload(WebDavSource source, RemoteTrack track)
    {
        if (source.Kind != RemoteSourceKind.Plugin || track.SourceId != source.Id ||
            GetSourceHealth(source) != SourcePluginHealthState.Ready) return null;
        var descriptor = GetProviderDescriptor(source);
        bool online = track.SeenRun == "ondemand";
        if (online != (descriptor?.CatalogMode == SourceCatalogMode.OnDemand) ||
            online && track.ResourcePath != $"online:{source.Id}:{source.EffectiveProviderId}:{track.Href}") return null;
        return PluginDownloadStore.For(source, descriptor, track.Href);
    }

    /// <summary>磁盘缓存优先；绑定的缓存图标只是快照，选曲时核对当前版本的实际完整文件。</summary>
    public async Task<bool> CanPlayAsync(Music music, bool retryImmediately, CancellationToken token)
    {
        var (source, track) = await ResolveAsync(music).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        var download = StoredDownload(source, track);
        bool cached = await Task.Run(() =>
        {
            using var file = download?.TryOpen();
            return file != null || cache.HasCompleteFile(GetResourceIdentity(track), ToEntry(track));
        }, token).ConfigureAwait(false);
        await App.MainWindow.DispatcherQueue.EnqueueAsync(() =>
        {
            if (!token.IsCancellationRequested && !_stop.IsCancellationRequested)
            {
                music.IsRemoteCached = cached;
                UpdateSourceState(music);
            }
        });
        token.ThrowIfCancellationRequested();
        return cached || !track.Missing && await EnsureAvailableAsync(source, token, retryImmediately).ConfigureAwait(false);
    }

    /// <summary>对单个来源执行一次轻量在线检查；不会扫描目录内容。</summary>
    public Task ProbeAsync(WebDavSource source, CancellationToken cancellationToken = default, bool retryImmediately = true)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Task work;
        lock (_gate)
        {
            if (_stop.IsCancellationRequested || !source.Enabled || _changingSources.Contains(source.Id)) return Task.CompletedTask;
            if (!retryImmediately && _availability.ShouldDefer(source.Id)) return Task.CompletedTask;
            long version = _availability.Version(source.Id);
            if (_probes.TryGetValue(source.Id, out var previous) && previous.Version == version && !previous.Work.IsCompleted) work = previous.Work;
            else
            {
                if (previous.Work is { IsCompleted: false }) previous.Cancel.Cancel();
                // 共享探活属于服务生命周期；取消上一次选曲只取消该调用方的等待。
                var cancel = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
                work = Task.Run(() => ProbeCoreAsync(source, version, cancel.Token));
                _probes[source.Id] = (version, cancel, work);
                _probeWork.Add(work);
                _ = ObserveProbeAsync(work, cancel);
            }
        }
        return work.WaitAsync(cancellationToken);
    }

    private async Task ObserveProbeAsync(Task work, CancellationTokenSource cancel)
    {
        try { await work.ConfigureAwait(false); }
        finally
        {
            lock (_gate)
            {
                _probeWork.Remove(work);
                cancel.Dispose();
            }
        }
    }

    public async Task<bool> EnsureAvailableAsync(WebDavSource source, CancellationToken cancellationToken = default, bool retryImmediately = false)
    {
        await ProbeAsync(source, cancellationToken, retryImmediately).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        _stop.Token.ThrowIfCancellationRequested();
        return !IsSourceOffline(source.Id);
    }

    private async Task ProbeCoreAsync(WebDavSource source, long version, CancellationToken token)
    {
        try
        {
            if (!await IsCurrentSourceAsync(source).ConfigureAwait(false)) return;
            token.ThrowIfCancellationRequested();
            if (source.Kind == RemoteSourceKind.Plugin && GetSourceHealth(source) != RemoteSources.SourcePluginHealthState.Ready)
            {
                if (_availability.CompleteProbe(source.Id, version, true)) PublishAvailability(source.Id);
                return;
            }
            if (source.Kind == RemoteSourceKind.WebDav)
                await transport.ProbeAsync(Connect(source), token).ConfigureAwait(false);
            else await ProbeCatalogAsync(source, token).ConfigureAwait(false);
            if (_availability.CompleteProbe(source.Id, version, false)) PublishAvailability(source.Id);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex)
        {
            string error = ex is WebDavException dav ? dav.Code : "ConnectionFailed";
            logger.LogWarning("Music source {SourceId} availability check failed: {Error}", source.Id, error);
            if (_availability.CompleteProbe(source.Id, version, true)) PublishAvailability(source.Id);
        }
    }

    private async Task MonitorAvailabilityAsync(CancellationToken token)
    {
        try
        {
            while (!token.IsCancellationRequested)
            {
                try
                {
                    var sources = await database.GetRemoteSourcesAsync().ConfigureAwait(false);
                    var probes = new List<Task>(sources.Count);
                    foreach (var source in sources)
                        if (source.Enabled) probes.Add(ProbeAsync(source, token, retryImmediately: false));
                    await Task.WhenAll(probes).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { break; }
                catch (Exception ex) { logger.LogWarning(ex, "WebDAV availability monitoring iteration failed"); }

                TimeSpan delay = _library?.CurrentPlayingMusic?.IsRemote == true
                    ? TimeSpan.FromSeconds(30)
                    : TimeSpan.FromMinutes(5);
                await Task.Delay(delay, token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
    }

    private void PublishAvailability(int sourceId)
    {
        App.MainWindow?.DispatcherQueue.TryEnqueue(() =>
        {
            if (_stop.IsCancellationRequested) return;
            ApplyAvailability(sourceId);
            bool offline = IsSourceOffline(sourceId);
            SourceAvailabilityChanged?.Invoke(sourceId, offline);
        });
    }
}
