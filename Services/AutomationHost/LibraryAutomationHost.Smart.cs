using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace WinUIMusicPlayer.Services.Automation;

internal sealed partial class LibraryAutomationHost
{
    private readonly SemaphoreSlim _smartChanged = new(0, 1);

    // 手动规则命令和自动物化共用宿主写门闩。调度只在当前登记期间生存，StopAsync 会等待退出。
    private async Task<bool> PublishSmartAsync(int id, bool created)
    {
        if (_smartChanged.CurrentCount == 0) _smartChanged.Release();
        if (id == 0) return false;
        await PublishSmartPlaylistAsync().ConfigureAwait(false);
        return service.CanConfirmAutomationPublication;
    }

    private async Task PublishSmartPlaylistAsync()
    {
        try { service.NotifyRemoteSyncDataChanged(); }
        finally { await service.PublishPlaylistChangesAsync().ConfigureAwait(false); }
    }

    private async Task RunSmartRulesAsync(Registration grant, CancellationToken token)
    {
        void Verify()
        {
            token.ThrowIfCancellationRequested();
            LibraryCompact.RequireWriteGrant(grant);
            if (grant != AutomationIdentity.Load(location.Local) ||
                grant.PhysicalKey != AutomationIdentity.Key(database.DatabasePath))
                throw new UnauthorizedAccessException();
        }

        int after = 0;
        try
        {
            while (!token.IsCancellationRequested && AutomationCommands.EffectiveTier(grant) >= 2)
            {
                int delay = 3000;
                try
                {
                    List<int> due = [];
                    await database.RunInTransactionAsync(db =>
                    {
                        Verify();
                        (due, delay) = SmartActions.Pending(db.Handle, DateTimeOffset.UtcNow.ToUnixTimeSeconds(), after, token);
                    }).ConfigureAwait(false);
                    foreach (int id in due)
                    {
                        after = id;
                        await _writeGate.WaitAsync(token).ConfigureAwait(false);
                        try
                        {
                            bool changed = false;
                            using (await LibraryOperationGate.EnterAsync(token, reportBusy: false).ConfigureAwait(false))
                            {
                                await database.RunInTransactionAsync(db =>
                                {
                                    Verify();
                                    new LibraryReader(new Query("status"), grant).CheckAccess(db.Handle);
                                    LibraryCompact.WithProgressHandler(db.Handle, token, () =>
                                        changed = SmartActions.RunDue(db.Handle, id, grant,
                                            DateTimeOffset.UtcNow.ToUnixTimeSeconds(), token));
                                    Verify();
                                }).ConfigureAwait(false);
                            }
                            if (changed) await PublishSmartPlaylistAsync().ConfigureAwait(false);
                        }
                        finally { _writeGate.Release(); }
                    }
                    if (due.Count == 32) continue;
                    after = 0;
                }
                catch (UnauthorizedAccessException) { return; }
                catch (Exception ex) when (!token.IsCancellationRequested)
                {
                    // 失败项保留在库内，先让下一项运行，下一轮再试。只记录错误类别。
                    System.Diagnostics.Trace.TraceWarning("Smart playlist refresh: {0}", Wire.Failure(ex).Code);
                    delay = 5000;
                }
                await _smartChanged.WaitAsync(delay, token).ConfigureAwait(false);
            }
        }
        catch (Exception) when (token.IsCancellationRequested) { }
    }
}
