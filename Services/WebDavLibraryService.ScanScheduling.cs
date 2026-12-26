using Microsoft.Extensions.Logging;
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using WinUIMusicPlayer.Model;

namespace WinUIMusicPlayer.Services;

public sealed partial class WebDavLibraryService
{
    private readonly record struct ScheduledScan(WebDavScanStatus? Status, bool RefreshPending);
    private readonly Dictionary<int, (RemoteSourceKind Kind, int Revision, CancellationTokenSource Cancel, Task<ScheduledScan> Work)> _scans = [];
    private Task _configuredScans = Task.CompletedTask;

    internal async Task<WebDavScanStatus?> ScanAutomationAsync(WebDavSource source, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var run = await ScanAsync(source, refreshScope: false, caller: token).ConfigureAwait(false);
        return run.Status;
    }

    public Task ScanAsync(WebDavSource source) => ScanAsync(source, refreshScope: false);

    private Task<ScheduledScan> ScanAsync(WebDavSource source, bool refreshScope, bool deferRefresh = false, CancellationToken caller = default)
    {
        lock (_gate)
        {
            if (_stop.IsCancellationRequested || !source.Enabled || _changingSources.Contains(source.Id))
                return Task.FromResult(default(ScheduledScan));
            if (_scans.TryGetValue(source.Id, out var previous) && !previous.Work.IsCompleted)
            {
                // Only the same configuration may share work. A joining caller can cancel its own wait.
                return previous.Kind == source.Kind && previous.Revision == source.ConfigurationRevision
                    ? previous.Work.WaitAsync(caller) : Task.FromResult(default(ScheduledScan));
            }
            previous.Cancel?.Dispose();
            var cancel = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token, caller);
            var work = Task.Run(() => RunScanAsync(source, refreshScope, deferRefresh, cancel.Token));
            _scans[source.Id] = (source.Kind, source.ConfigurationRevision, cancel, work);
            return work;
        }
    }

    private readonly record struct ScanResult(WebDavScanStatus Status, bool Changed);

    private async Task<ScheduledScan> RunScanAsync(WebDavSource source, bool refreshScope, bool deferRefresh, CancellationToken token)
    {
        if (refreshScope)
        {
            // The committed scope must be visible even if the follow-up scan is paused.
            await RefreshSavedScopeAsync(source.Id, _stop.Token).ConfigureAwait(false);
            if (token.IsCancellationRequested) return default;
        }
        if (!CanPublishCommittedSource) return default;
        var result = source.Kind == RemoteSourceKind.WebDav
            ? await ScanCoreAsync(source, token).ConfigureAwait(false)
            : await ScanCatalogAsync(source, token).ConfigureAwait(false);
        if (result is not { } completed) return default;
        if (completed.Changed && !deferRefresh) await RefreshScannedSongsAsync().ConfigureAwait(false);
        Publish(completed.Status);
        return new(completed.Status, completed.Changed && deferRefresh);
    }

    private async Task FinishConfiguredScansAsync(List<Task<ScheduledScan>> scans)
    {
        var changes = await Task.WhenAll(scans).ConfigureAwait(false);
        if (Array.Exists(changes, static scan => scan.RefreshPending)) await RefreshScannedSongsAsync().ConfigureAwait(false);
    }

    private async Task RefreshScannedSongsAsync()
    {
        if (_library is null || !CanPublishCommittedSource) return;
        // Cancel stops provider work. Earlier commits still need to reach the UI until application shutdown.
        try { await database.PublishLibraryChangesAsync(_stop.Token).ConfigureAwait(false); }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested) { }
        catch (Exception ex)
        {
            logger.LogWarning("Remote library publication failed: {ErrorType}", ex.GetType().Name);
        }
    }

    public async Task CancelScanAsync(int sourceId)
    {
        Task? work = null;
        lock (_gate)
        {
            if (_scans.TryGetValue(sourceId, out var scan))
            {
                scan.Cancel.Cancel();
                work = scan.Work;
            }
        }
        if (work is not null) await work.ConfigureAwait(false);
    }
}
