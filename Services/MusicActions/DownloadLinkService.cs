#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.Services.RemoteSources;

namespace WinUIMusicPlayer.Services;

/// <summary>Coalesces verified downloads and completed scans without retaining cards or starting a watcher.</summary>
public sealed class DownloadLinkService(MusicDatabaseService database, ApplicationTasks tasks,
    ILogger<DownloadLinkService> logger)
{
    private readonly bool _writesEnabled = MusicActionService.ReadWritePolicy();
    private readonly Lock _gate = new();
    private Dictionary<string, PluginDownloadStore> _observed = [];
    private bool _running, _scan;
    private bool _mayHavePending = true;

    internal void Observe(PluginDownloadStore store)
    {
        if (store.Origin != null) Schedule(store, false);
    }

    internal void LibraryChanged() => Schedule(null, false);
    internal void CatalogChanged() => Schedule(null, true);

    private void Schedule(PluginDownloadStore? store, bool force)
    {
        if (!_writesEnabled) return;
        lock (_gate)
        {
            if (store != null) _observed[store.ResourceId] = store;
            else if (force || _mayHavePending || _running) _scan = true;
            else return;
            if (_running) return;
            _running = true;
        }
        _ = tasks.RunAsync(token => Task.Run(() => DrainAsync(token)));
    }

    private async Task DrainAsync(CancellationToken token)
    {
        try
        {
            await database.WhenInitialized.WaitAsync(token).ConfigureAwait(false);
            while (!token.IsCancellationRequested)
            {
                Dictionary<string, PluginDownloadStore> batch;
                bool scan;
                lock (_gate)
                {
                    if (!_scan && _observed.Count == 0) return;
                    scan = _scan;
                    _scan = false;
                    batch = _observed;
                    _observed = [];
                }
                if (scan)
                {
                    var providers = MusicSourceProviderRegistry.Default.GetReadyPluginDescriptors();
                    if (providers.Count != 0)
                    {
                        var rows = await database.GetDbConnection().Table<WebDavSource>().ToListAsync().ConfigureAwait(false);
                        var sources = rows.ToDictionary(row => row.Id);
                        foreach (var provider in providers)
                            foreach (var pending in PluginDownloadStore.Pending(provider, sources, token))
                                batch.TryAdd(pending.ResourceId, pending);
                    }
                }

                bool pendingScan = false;
                bool changed = false;
                foreach (var store in batch.Values)
                {
                    if (token.IsCancellationRequested) break;
                    try
                    {
                        if (store.ReadFile() is not { } saved) continue;
                        var result = await database.Versions.LinkDownloadAsync(store, saved, database.Lyrics, token)
                            .ConfigureAwait(false);
                        if (result == DownloadLinkResult.AwaitingScan)
                        {
                            pendingScan = true;
                            store.MarkPending();
                        }
                        else if (result is DownloadLinkResult.Linked or DownloadLinkResult.Unchanged)
                        {
                            changed |= result == DownloadLinkResult.Linked;
                            store.CompleteImport(saved);
                        }
                    }
                    catch (OperationCanceledException) when (token.IsCancellationRequested) { break; }
                    catch (Exception ex)
                    {
                        pendingScan = true;
                        Warn(ex);
                    }
                }
                lock (_gate) _mayHavePending = pendingScan || !scan && _mayHavePending;
                if (changed) await database.PublishDownloadLinksAsync().ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex) { Warn(ex); }
        finally
        {
            bool restart;
            lock (_gate)
            {
                _running = false;
                restart = _scan || _observed.Count != 0;
            }
            if (restart && !token.IsCancellationRequested) CatalogChanged();
        }
    }

    private void Warn(Exception error) =>
        logger.LogWarning("Could not reconcile downloaded versions ({Reason})", error.GetType().Name);
}
