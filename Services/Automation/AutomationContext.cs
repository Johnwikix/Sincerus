using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using SQLitePCL;

namespace WinUIMusicPlayer.Services.Automation;

internal sealed class AutomationContext(Query query, Registration grant, string local, string databasePath, bool online,
    CancellationToken token, Func<bool, Action<sqlite3>, Task> transaction,
    Func<Task<IDisposable>>? metadata = null, Func<int?, string?, Task<bool>>? publish = null,
    Func<CancellationToken, Task<IDisposable>>? maintenance = null, IMaintenanceRuntime? runtime = null,
    Func<IDisposable>? holdFiles = null, Func<int, bool, Task<bool>>? publishSmart = null)
{
    private readonly long _cacheRevision = runtime?.CacheRevision ?? 0;
    private DiagnosticSession? _diagnostic;

    internal DiagnosticSession BeginDiagnostic(string scope, string? cursor)
    {
        if (_diagnostic != null) throw new InvalidOperationException();
        _diagnostic = DiagnosticSession.Open(this, scope, cursor);
#if LIBRARY_MSIX_TEST && SINCERUS_CLI
        if (File.Exists(Path.Combine(local, "busy-check-open"))) throw new InvalidDataException("owner_busy");
#endif
        return _diagnostic;
    }

    internal IDisposable? HoldFiles()
    {
        var owner = holdFiles?.Invoke();
        try
        {
            Verify();
            VerifyCacheRoot();
            return owner;
        }
        catch
        {
            owner?.Dispose();
            throw;
        }
    }

    internal void VerifyCacheRoot()
    {
        token.ThrowIfCancellationRequested();
        if (runtime != null && (runtime.CacheRevision != _cacheRevision ||
            !string.Equals(runtime.CacheRoot, grant.Policy.CacheRoot, StringComparison.OrdinalIgnoreCase)))
            throw new InvalidDataException("plan_changed");
    }

    internal HashSet<(string Key, long Length)>? CachedMedia { get; private set; }
    internal IMaintenanceRuntime? Runtime => runtime;
#if !SINCERUS_CLI
    internal SQLite.SQLiteAsyncConnection? NativeDb { get; init; }
    internal SQLite.SQLiteConnection Connection => NativeDb?.GetConnection() ?? throw new InvalidOperationException();
#endif
    internal Query Query => query;
    internal Registration Grant => grant;
    internal string Local => local;
    internal string DatabaseDirectory => Path.GetDirectoryName(databasePath)!;
    internal bool Online => online;
    internal CancellationToken Token => token;

    internal Task<bool> PublishSmartAsync(int id, bool created) =>
        publishSmart?.Invoke(id, created) ?? Task.FromResult(false);

    internal Task<bool> PublishArtAsync(int? musicId, string? artist) =>
        publish?.Invoke(musicId, artist) ?? Task.FromResult(false);

    internal async Task<IDisposable?> EnterMetadataAsync() =>
        metadata == null ? null : await metadata().ConfigureAwait(false);

    internal async Task<IDisposable?> EnterMaintenanceAsync() =>
        maintenance == null ? null : await maintenance(token).ConfigureAwait(false);

    internal Task<T> ReadAsync<T>(Func<sqlite3, T> read) => RunAsync(false, read);
    internal Task<T> WriteAsync<T>(Func<sqlite3, T> write) => RunAsync(true, write);

    internal AutomationContext WithToken(CancellationToken linked) =>
        new(query, grant, local, databasePath, online, linked, transaction, metadata, publish, maintenance, runtime, holdFiles, publishSmart)
#if !SINCERUS_CLI
        { NativeDb = NativeDb }
#endif
        ;

    internal AutomationContext ForPage(Query page) =>
        new(page, grant, local, databasePath, online, token, transaction) { WorkerPage = true };

    private bool WorkerPage { get; init; }
    private bool OfflineWorker => !online && (query.Jobs?.Worker == true || WorkerPage);

    internal void VerifyHandoff()
    {
        token.ThrowIfCancellationRequested();
        if (OfflineWorker && LibraryOwnership.IsPlayerWaiting(LibraryLocation.ForUser(local)))
            throw new InvalidDataException("owner_busy");
    }

    internal void Verify()
    {
        token.ThrowIfCancellationRequested();
        AutomationCommands.Authorize(AutomationCommands.Describe(query), grant);
        if (grant != AutomationIdentity.Load(local) || grant.PhysicalKey != AutomationIdentity.Key(databasePath))
            throw new UnauthorizedAccessException();
    }

    private async Task<T> RunAsync<T>(bool write, Func<sqlite3, T> action)
    {
        if (write && !AutomationCommands.Describe(query).Mutates) throw new UnauthorizedAccessException();
        T result = default!;
        // 只重试尚未取得 .owner 的短事务。执行过回调的事务可能已产生外部副作用。
        for (int attempt = 0; ; attempt++)
        {
            bool entered = false;
            try
            {
                await transaction(write, db =>
                {
                    entered = true;
                    Verify();
                    LibraryCompact.WithProgressHandler(db, token, () =>
                    {
                        new LibraryReader(query, grant).CheckAccess(db);
                        result = action(db);
                    });
                }).ConfigureAwait(false);
                break;
            }
            catch (InvalidDataException ex) when (ex.Message == "owner_busy" && OfflineWorker && !entered && attempt < 30)
            {
                VerifyHandoff();
                await Task.Delay(Math.Min(100, 25 * (attempt + 1)), token).ConfigureAwait(false);
            }
        }
        return result;
    }

    internal async Task<Reply> ExecuteAsync(CommandDescription description)
    {
        if (!online && description.OnlineOnly) throw new InvalidDataException("online_required");
        // 文件检查与数据库事务之间可能跨过换库、重新授权或应用退出。
        await ReadAsync(_ => true).ConfigureAwait(false);
        if (query.Catalog?.Command is "albums list" or "albums get" or "albums tracks" or "artists list" or
            "artists get" or "artists tracks" or "artists albums" || query.Art?.Portrait == true)
            CachedMedia = CatalogActions.ReadCachedMedia(this);
        try
        {
            var reply = await (query.Command switch
            {
                "catalog" when !query.Catalog!.AsJob => CatalogActions.ExecuteAsync(this),
                "art" => ArtActions.ExecuteAsync(this),
                "discovery" => DiscoveryActions.ExecuteAsync(this, runtime),
                "smart" => SmartActions.ExecuteAsync(this),
                "transfer" => TransferActions.ExecuteAsync(this),
                "maintenance" => MaintenanceQueries.ExecuteAsync(this, runtime),
                "jobs" or "catalog" => JobActions.ExecuteAsync(this),
                _ => throw new InvalidDataException("invalid_arguments")
            }).ConfigureAwait(false);
#if LIBRARY_MSIX_TEST && SINCERUS_CLI
            if (_diagnostic != null && File.Exists(Path.Combine(local, "busy-check-final")))
                throw new InvalidDataException("owner_busy");
#endif
            if (!description.Mutates) await ReadAsync(_ => true).ConfigureAwait(false);
            _diagnostic?.Commit();
            return reply;
        }
        catch (Exception error) when (_diagnostic != null && Wire.Failure(error).Code is "owner_busy" or "not_ready" or "timeout")
        {
            _diagnostic.Rollback();
            throw;
        }
        finally
        {
            _diagnostic?.Dispose();
            _diagnostic = null;
        }
    }
}
