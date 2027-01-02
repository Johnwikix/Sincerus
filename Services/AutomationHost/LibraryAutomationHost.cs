using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Pipes;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using SQLite;
using WinUIMusicPlayer.Services.Llm;

namespace WinUIMusicPlayer.Services.Automation;

// 配置与停止由设置 VM 串行调用。有界多实例并发管道：只读与转码并发，变更操作经写入门闩串行，停止时排空全部活动连接与数据库操作。
internal sealed partial class LibraryAutomationHost(SQLiteAsyncConnection database, LibraryLocation location,
    MusicDatabaseService service, EditorSessions editors, Func<BatchEngine, Task>? publish = null, CancellationToken lifetime = default,
    Func<Query, Registration, CancellationToken, Task<Reply>>? runSettings = null,
    PlaylistAutomationService? runPlaylists = null,
    Func<Query, Registration, CancellationToken, Task<Reply>>? runPlayback = null,
    FavoritesAutomationService? runFavorites = null,
    VersionsAutomationService? runVersions = null,
    Func<Query, Registration, CancellationToken, Task<Reply>>? runShaders = null,
    Func<Query, Registration, CancellationToken, Task<Reply>>? runMaintenance = null,
    ArtistImageService? artistImages = null, IMaintenanceRuntime? runtime = null,
    Func<Query, Registration, CancellationToken, Task<Reply>>? runControl = null, Action? quitAccepted = null)
{
    private const int MaxPipeInstances = 16;
    private readonly SemaphoreSlim _writeGate = new(1, 1);
    private readonly object _settingsDrainLock = new();
    private int _activeSettingsMutations;
    private TaskCompletionSource? _settingsMutationsDrained;
    private CancellationTokenSource? _stop;
    private Task? _server;
    private const long PersistentWriteUntil = 4102444800; // 2100-01-01T00:00:00Z
    internal long WriteUntil { get; private set; }
    internal bool AllowFileWrites { get; private set; }

    // 权限三档：1 = 数据库只读，2 = 数据库读写操作，3 = 允许写入文件。
    internal async Task<int> ConfigureAsync(int? requested, ReadPolicy policy)
    {
        WriteUntil = 0;
        string path = AutomationIdentity.RegistrationPath(location.Local);
        try
        {
            await StopAsync().ConfigureAwait(false);
            Registration previous = null!;
            await database.RunInTransactionAsync(db => previous = LibraryReader.RegistrationFrom(db.Handle)).ConfigureAwait(false);
            if (requested == 0)
            {
                await DisableAsync(path).ConfigureAwait(false);
                return 0;
            }

            string active = database.DatabasePath;
            var registered = AutomationIdentity.Load(location.Local);
            bool exactMatch = previous == registered;
            bool match = exactMatch || CompatibleUpgrade(previous, registered);
            long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            location.ValidateAutomationPaths();
            LibraryLocation.IsLocalFile(active + ".owner", location.Local);
            LibraryLocation.IsLocalFile(path, location.Local);
            string key = AutomationIdentity.Key(active);
            string family = AutomationIdentity.Family;
            bool same = key == previous.PhysicalKey && family == previous.PackageFamily;
            int tier = requested ?? ResolveExistingTier(previous, same, match, now);
            int access = tier >= 2 ? 2 : 1;
            // 非用户主动切换档位时始终保留既有有效 WriteUntil，避免有限授权在重启或改策略后被永久化。
            bool preserveExistingGrant = requested is null && same && match && previous.Access == 2 && previous.Policy.WriteUntil > now;
            bool allowFiles = preserveExistingGrant ? previous.Policy.AllowFileWrites : tier == 3;
            long writeUntil = preserveExistingGrant ? previous.Policy.WriteUntil : (tier >= 2 ? PersistentWriteUntil : 0);
            policy = policy with
            {
                Location = string.Equals(active, location.LocalPath, StringComparison.OrdinalIgnoreCase)
                    ? "local" : "documents",
                WriteUntil = writeUntil,
                RequireFileApproval = null,
                AllowFileWrites = allowFiles
            };
            if (!string.Equals(active, location.FindActive(true), StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("ambiguous_library");
            var next = previous with
            {
                Access = access, Policy = policy, PackageFamily = family, PhysicalKey = key,
                InstanceId = same || previous.PhysicalKey.Length == 0 ? previous.InstanceId : Guid.NewGuid().ToString("N"),
                GrantRevision = previous.GrantRevision + (same && match && access == previous.Access && policy.WriteUntil == previous.Policy.WriteUntil && policy.AllowFileWrites == previous.Policy.AllowFileWrites ? 0 : 1),
                PolicyRevision = previous.PolicyRevision + (policy == previous.Policy ? 0 : 1)
            };

            if (next != previous || !exactMatch)
            {
                // 两处都必须相等。中途崩溃后旧文件或新文件单独存在都不能授予访问。
                var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
                try
                {
                    await File.WriteAllBytesAsync(temp, JsonSerializer.SerializeToUtf8Bytes(next, AutomationJson.Default.Registration)).ConfigureAwait(false);
                    await database.ExecuteAsync("""
                        UPDATE AutomationLibrary SET InstanceId=?,Access=?,GrantRevision=?,PolicyRevision=?,
                            PackageFamily=?,PhysicalKey=?,Policy=? WHERE Id=1
                        """, next.InstanceId, next.Access, next.GrantRevision, next.PolicyRevision, next.PackageFamily,
                        next.PhysicalKey, JsonSerializer.Serialize(policy, AutomationJson.Default.ReadPolicy)).ConfigureAwait(false);
                    File.Move(temp, path, true);
                }
                finally { File.Delete(temp); }
            }
            var pipes = OpenPipes();
            _stop = CancellationTokenSource.CreateLinkedTokenSource(lifetime);
            _server = ServeAsync(pipes, next, _stop.Token);
            if (next.Access == 2)
                _server = Task.WhenAll(_server, RunSmartRulesAsync(next, _stop.Token));
            WriteUntil = next.Policy.WriteUntil;
            AllowFileWrites = next.Policy.AllowFileWrites;
            return WriteUntil > 0 ? (AllowFileWrites ? 3 : 2) : 1;
        }
        catch
        {
            await DisableAsync(path).ConfigureAwait(false);
            throw;
        }
    }

    internal static bool CompatibleUpgrade(Registration previous, Registration? registered) =>
        registered is { Schema: 27 or 28 or 29 or 30 or 31 } && previous.Schema == Wire.SupportedMain &&
        registered with { Schema = Wire.SupportedMain } == previous;

    internal static int ResolveExistingTier(Registration previous, bool same, bool match, long now)
    {
        if (same && match && previous.Access == 2 && previous.Policy.WriteUntil > now)
            return previous.Policy.AllowFileWrites ? 3 : 2;
        return 1;
    }

    private async Task DisableAsync(string path)
    {
        try
        {
            await database.ExecuteAsync("UPDATE AutomationLibrary SET Access=0,GrantRevision=GrantRevision+1 WHERE Id=1 AND Access<>0")
                .ConfigureAwait(false);
        }
        finally
        {
            if (LibraryLocation.IsLocalFile(path, location.Local)) File.Delete(path);
        }
    }

    internal async Task StopAsync()
    {
        if (_stop == null) return;
        _stop.Cancel();
        try { await _server!.ConfigureAwait(false); }
        finally
        {
            _stop.Dispose();
            _stop = null;
            _server = null;
        }
    }

    private void BeginSettingsMutation()
    {
        lock (_settingsDrainLock)
        {
            if (_activeSettingsMutations++ == 0)
                _settingsMutationsDrained = new(TaskCreationOptions.RunContinuationsAsynchronously);
        }
    }

    private void EndSettingsMutation()
    {
        TaskCompletionSource? completed = null;
        lock (_settingsDrainLock)
        {
            if (_activeSettingsMutations > 0 && --_activeSettingsMutations == 0)
            {
                completed = _settingsMutationsDrained;
                _settingsMutationsDrained = null;
            }
        }
        completed?.TrySetResult();
    }

    internal async Task WaitForSettingsMutationsAsync(CancellationToken token)
    {
        Task? pending;
        lock (_settingsDrainLock)
            pending = _settingsMutationsDrained?.Task;
        if (pending == null) return;
        try { await pending.WaitAsync(TimeSpan.FromSeconds(5), token).ConfigureAwait(false); }
        catch (TimeoutException) { }
    }

    private async Task<Reply> RunSettingsAsync(Query query, Registration grant, CancellationToken token)
    {
        if (query.Settings!.Writes) LibraryCompact.RequireWriteGrant(grant);
        await database.RunInTransactionAsync(db =>
            new LibraryReader(new Query("status"), grant).CheckAccess(db.Handle)).ConfigureAwait(false);
        if (grant != AutomationIdentity.Load(location.Local) ||
            grant.PhysicalKey != AutomationIdentity.Key(database.DatabasePath)) throw new UnauthorizedAccessException();
        if (query.Settings.View == "saved")
            return SavedSettings.Execute(query.Settings, location.Local, null, token);
        if (runSettings == null) throw new InvalidDataException("not_ready");
        return await runSettings(query, grant, token).ConfigureAwait(false);
    }

    private async Task<Reply> RunPlaylistsAsync(Query query, Registration grant, CancellationToken token)
    {
        if (query.Playlist!.Writes) LibraryCompact.RequireWriteGrant(grant);
        await database.RunInTransactionAsync(db =>
            new LibraryReader(new Query("status"), grant).CheckAccess(db.Handle)).ConfigureAwait(false);
        if (grant != AutomationIdentity.Load(location.Local) ||
            grant.PhysicalKey != AutomationIdentity.Key(database.DatabasePath)) throw new UnauthorizedAccessException();
        if (query.Playlist.SnapshotToken != null || query.Playlist.Network != null ||
            query.CollectionMetadata && query.Playlist.Action != "remote-delete")
            return await RemoteAutomation.ExecuteAsync(MaintenanceContext(query, grant, token)).ConfigureAwait(false);
        if (runPlaylists == null) throw new InvalidDataException("not_ready");
        return await runPlaylists.ExecuteAsync(query.Playlist!, grant, token).ConfigureAwait(false);
    }

    private async Task<Reply> RunControlAsync(Query query, Registration grant, CancellationToken token)
    {
        if (runControl == null) throw new InvalidDataException("not_ready");
        await database.RunInTransactionAsync(db =>
            new LibraryReader(new Query("status"), grant).CheckAccess(db.Handle)).ConfigureAwait(false);
        if (grant != AutomationIdentity.Load(location.Local) ||
            grant.PhysicalKey != AutomationIdentity.Key(database.DatabasePath)) throw new UnauthorizedAccessException();
        AutomationCommands.Authorize(AutomationCommands.Describe(query), grant);
        return await runControl(query, grant, token).ConfigureAwait(false);
    }

    private async Task<Reply> RunPlaybackAsync(Query query, Registration grant, CancellationToken token)
    {
        if (runPlayback == null) throw new InvalidDataException("not_ready");
        if (query.Playback!.Writes) LibraryCompact.RequireWriteGrant(grant);
        await database.RunInTransactionAsync(db =>
            new LibraryReader(new Query("status"), grant).CheckAccess(db.Handle)).ConfigureAwait(false);
        if (grant != AutomationIdentity.Load(location.Local) ||
            grant.PhysicalKey != AutomationIdentity.Key(database.DatabasePath)) throw new UnauthorizedAccessException();
        return await runPlayback(query, grant, token).ConfigureAwait(false);
    }

    private async Task<bool> PublishArtAsync(int? musicId, string? artist)
    {
        if (!service.CanConfirmAutomationPublication) return false;
        if (musicId != null)
        {
            await service.PublishLibraryChangesAsync(CancellationToken.None, refreshAllViews: true).ConfigureAwait(false);
            return service.CanConfirmAutomationPublication;
        }
        if (artist == null || artistImages == null) return false;
        var done = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (App.MainWindow?.DispatcherQueue.TryEnqueue(() =>
        {
            try
            {
                if (service.CanConfirmAutomationPublication) artistImages.InvalidateManual();
                done.TrySetResult(service.CanConfirmAutomationPublication);
            }
            catch (Exception error) { done.TrySetException(error); }
        }) != true) return false;
        return await done.Task.WaitAsync(lifetime).ConfigureAwait(false);
    }

    private async Task<Reply> RunExtensionAsync(Query query, CommandDescription description, Registration grant, CancellationToken token)
    {
        var context = new AutomationContext(query, grant, location.Local, database.DatabasePath, true, token,
            (_, action) => database.RunInTransactionAsync(db => action(db.Handle)),
            () => service.EnterAutomationMetadataAsync(token), PublishArtAsync,
            ct => LibraryOperationGate.EnterAsync(ct, reportBusy: false), runtime, publishSmart: PublishSmartAsync) { NativeDb = database };
        try { return await context.ExecuteAsync(description).ConfigureAwait(false); }
        catch (SQLiteException) when (token.IsCancellationRequested) { throw new OperationCanceledException(token); }
        catch (SQLiteException error) { throw MapSqliteException(error); }
    }

    private async Task<Reply> RunSnapshotAsync(Query query, Registration grant, CancellationToken token)
    {
        Reply? result = null;
        try
        {
            await database.RunInTransactionAsync(db =>
                result = AutomationCommands.ReadSnapshot(db.Handle, query, grant, online: true, token)).ConfigureAwait(false);
        }
        catch (SQLiteException) when (token.IsCancellationRequested) { throw new OperationCanceledException(token); }
        catch (SQLiteException ex) { throw MapSqliteException(ex); }
        token.ThrowIfCancellationRequested();
        if (grant.PhysicalKey != AutomationIdentity.Key(database.DatabasePath)) throw new UnauthorizedAccessException();
        return result!;
    }

    private async Task<Reply> RunCollectionAsync(Query query, CommandDescription description, Registration grant, CancellationToken token)
    {
        var op = new CollectionOperation
        {
            Online = true,
            Preview = query.DryRun || query.Favorites is { Action: "import-m3u8", Apply: not true }
        };
        void CheckOwner()
        {
            if (grant != AutomationIdentity.Load(location.Local) || grant.PhysicalKey != AutomationIdentity.Key(database.DatabasePath))
                throw new UnauthorizedAccessException();
        }

        async Task<Reply> Execute()
        {
            using var maintenance = description.OptionalWrite ? null :
                await LibraryOperationGate.EnterAsync(token, reportBusy: false).ConfigureAwait(false);
            try
            {
                var edits = new CollectionEdits(query, description, grant, op, (_, action) =>
                    database.RunInTransactionAsync(db =>
                    {
                        op.Connection = db;
                        try { action(db.Handle); }
                        finally { op.Connection = null; }
                    }), CheckOwner);
                return await edits.ExecuteAsync(token, runPlaylists == null ? null :
                    () => runPlaylists.PrepareImportAsync(query, op, token)).ConfigureAwait(false);
            }
            catch (SQLiteException) when (token.IsCancellationRequested) { throw new OperationCanceledException(token); }
            catch (SQLiteException ex) { throw MapSqliteException(ex); }
            finally { op.Release?.Invoke(); }
        }

        async Task<Reply> RecordPublicationAsync(Reply published)
        {
            if (!op.Committed || published.Publication != "applied") return published;
            if (!service.CanConfirmAutomationPublication) return published with { Publication = "next_start" };
            if (published.RequestId is not { } id) return published;
            try
            {
                await database.RunInTransactionAsync(db =>
                {
                    CheckOwner();
                    AutomationCommands.Authorize(description, grant);
                    BatchSql.RequireOne(db.Handle, """
                        UPDATE AutomationReceipt SET Result=?
                        WHERE InstanceId=? AND RequestId=? AND Command=?
                        """, CollectionReceipts.Serialize(published), grant.InstanceId, id, description.Command);
                }).ConfigureAwait(false);
                return published;
            }
            catch (Exception)
            {
                // 首次提交已经持久化保守的发布状态。确认落库失败时与查询回执保持一致。
                return published with { Publication = "next_start" };
            }
        }

        using var reservation = description.Mutates && !description.OptionalWrite ? editors.ReserveBatch() : null;
        if (query.Favorites != null && runFavorites != null)
        {
            var favorites = await runFavorites.ExecuteAsync(query, op, Execute, token).ConfigureAwait(false);
            return await RecordPublicationAsync(favorites).ConfigureAwait(false);
        }
        Reply result = await Execute().ConfigureAwait(false);
        if (!op.Committed) return result;
#if LIBRARY_MSIX_TEST
        if (Interlocked.Exchange(ref LibraryMsixHost.CrashCollection, 0) != 0) Environment.Exit(89);
#endif
        // 发布与数据库事务分离。客户端断开不能撤销已提交结果。
        try
        {
            if (query.Playlist != null && runPlaylists != null)
                await runPlaylists.PublishAsync(query, result, op).ConfigureAwait(false);
            else if (query.Versions != null && runVersions != null)
                await runVersions.PublishAsync(query, result, op).ConfigureAwait(false);
            else return result;
            return await RecordPublicationAsync(result with { Publication = "applied" }).ConfigureAwait(false);
        }
        catch (Exception) { return result with { Publication = "next_start" }; }
    }

    private async Task<Reply> RunShadersAsync(Query query, Registration grant, CancellationToken token)
    {
        if (query.Shaders!.Writes) LibraryCompact.RequireWriteGrant(grant);
        await database.RunInTransactionAsync(db =>
            new LibraryReader(new Query("status"), grant).CheckAccess(db.Handle)).ConfigureAwait(false);
        if (grant != AutomationIdentity.Load(location.Local) ||
            grant.PhysicalKey != AutomationIdentity.Key(database.DatabasePath)) throw new UnauthorizedAccessException();
        if (query.Shaders.Static == true) return SavedShaders.Execute(query.Shaders, location.Local, token);
        if (runShaders == null) throw new InvalidDataException("not_ready");
        var result = await runShaders(query, grant, token).ConfigureAwait(false);
        return AutomationCommands.EffectiveTier(grant) < 2 ? SavedShaders.RedactPaths(result) : result;
    }

    private AutomationContext MaintenanceContext(Query query, Registration grant, CancellationToken token) =>
        new(query, grant, location.Local, database.DatabasePath, true, token,
            (_, action) => database.RunInTransactionAsync(db => action(db.Handle)), runtime: runtime) { NativeDb = database };

    private async Task<Reply> RunMaintenanceAsync(Query query, Registration grant, CancellationToken token)
    {
        if (query.Maintenance!.Writes) LibraryCompact.RequireWriteGrant(grant);
        await database.RunInTransactionAsync(db =>
            new LibraryReader(new Query("status"), grant).CheckAccess(db.Handle)).ConfigureAwait(false);
        if (grant != AutomationIdentity.Load(location.Local) ||
            grant.PhysicalKey != AutomationIdentity.Key(database.DatabasePath)) throw new UnauthorizedAccessException();
        if (query.Maintenance is { Action: "scan-trigger", Scope: "local" } or { Action: "scan-trigger", FolderId: not null })
            return await ScanActions.ExecuteAsync(MaintenanceContext(query, grant, token)).ConfigureAwait(false);
        if (query.Maintenance is { Action: "sync-status", View: "saved" } or { Action: "sync-issues" }
            or { Action: "sync-resolve", Revision: not null } or { Action: "scan-trigger", Network: "allow" })
            return await RemoteAutomation.ExecuteAsync(MaintenanceContext(query, grant, token)).ConfigureAwait(false);
        if (runMaintenance == null) throw new InvalidDataException("not_ready");
        return await runMaintenance(query, grant, token).ConfigureAwait(false);
    }

    private static InvalidDataException MapSqliteException(SQLiteException ex) => new(ex.Result switch
    {
        SQLite3.Result.Busy or SQLite3.Result.Locked => "owner_busy",
        SQLite3.Result.Full => "storage_full",
        SQLite3.Result.ReadOnly or SQLite3.Result.Corrupt or SQLite3.Result.NonDBFile => "recovery_required",
        _ => "storage_error"
    }, ex);

    private async Task<Reply> RunCompactAsync(Query query, Registration grant, CancellationToken token)
    {
        var options = query.Compact ?? new CompactOptions();
        if (!options.Mutates)
        {
            CompactReport? preview = null;
            try
            {
                await database.RunInTransactionAsync(db =>
                    LibraryCompact.WithProgressHandler(db.Handle, token, () =>
                        preview = LibraryCompact.Inspect(db.Handle, database.DatabasePath, grant, token))).ConfigureAwait(false);
            }
            catch (SQLiteException ex) when (ex.Result == SQLite3.Result.Interrupt && token.IsCancellationRequested)
            {
                throw new OperationCanceledException(token);
            }
            catch (SQLiteException ex) { throw MapSqliteException(ex); }
            return new("ok", Compact: preview);
        }

        LibraryCompact.RequireWriteGrant(grant);
        using var reservation = editors.ReserveBatch();
        using var maintenance = await LibraryOperationGate.EnterAsync(token, reportBusy: false).ConfigureAwait(false);
        using var metadata = await service.EnterAutomationMetadataAsync(token).ConfigureAwait(false);
        using var lyrics = await TranslationCommitGate.EnterAsync(token).ConfigureAwait(false);

        long sizeBefore = LibraryCompact.FileSize(database.DatabasePath);
        long pageSize = 0, pageCount = 0, freelistBefore = 0;
        int expired = 0, archived = 0, orphans = 0, pruned = 0;
        bool? vacuumed = options.Vacuum ? false : null;
        string? warning = null;
        Dictionary<string, int> breakdown = new(StringComparer.Ordinal);
        try
        {
            await database.RunInTransactionAsync(db =>
            {
                if (grant != AutomationIdentity.Load(location.Local) ||
                    grant.PhysicalKey != AutomationIdentity.Key(database.DatabasePath)) throw new UnauthorizedAccessException();
                LibraryCompact.WithProgressHandler(db.Handle, token, () =>
                {
                    var handle = db.Handle;
                    new LibraryReader(new Query("status"), grant).CheckAccess(handle);
                    LibraryCompact.RequireWriteGrant(grant);
                    long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                    (pageSize, pageCount, freelistBefore) = LibraryCompact.ReadPageStats(handle);
                    (expired, orphans, breakdown) = LibraryCompact.ScanCandidates(handle, now, token);
                    if (options.ArchiveExpired) archived = LibraryCompact.ArchiveExpired(handle, now, token);
                    if (options.PruneOrphans) pruned = LibraryCompact.PruneOrphans(handle, token);
                });
            }).ConfigureAwait(false);
        }
        catch (SQLiteException ex) when (ex.Result == SQLite3.Result.Interrupt && token.IsCancellationRequested)
        {
            throw new OperationCanceledException(token);
        }
        catch (SQLiteException ex) { throw MapSqliteException(ex); }

        if (options.Vacuum)
        {
            token.ThrowIfCancellationRequested();
            if (grant != AutomationIdentity.Load(location.Local) ||
                grant.PhysicalKey != AutomationIdentity.Key(database.DatabasePath)) throw new UnauthorizedAccessException();
            try
            {
                bool checkpointed = false;
                await Task.Run(() =>
                {
                    var connection = database.GetConnection();
                    using (connection.Lock())
                    {
                        LibraryCompact.WithProgressHandler(connection.Handle, token, () =>
                            checkpointed = LibraryCompact.Vacuum(connection.Handle, token));
                    }
                }, token).ConfigureAwait(false);
                vacuumed = true;
                if (!checkpointed)
                {
                    if (archived == 0 && pruned == 0) throw new InvalidDataException("owner_busy");
                    warning = "checkpoint_busy";
                }
            }
            catch (OperationCanceledException) { throw; }
            catch (SQLiteException ex) when (ex.Result == SQLite3.Result.Interrupt && token.IsCancellationRequested)
            {
                throw new OperationCanceledException(token);
            }
            catch (Exception ex) when (ex is SQLiteException or InvalidDataException)
            {
                var mapped = ex is SQLiteException sqlEx ? MapSqliteException(sqlEx) : (InvalidDataException)ex;
                if (archived == 0 && pruned == 0) throw mapped;
                warning = "vacuum_" + mapped.Message;
            }
        }

        long freelistAfter = 0;
        try
        {
            await database.RunInTransactionAsync(db =>
            {
                (pageSize, pageCount, freelistAfter) = LibraryCompact.ReadPageStats(db.Handle);
            }).ConfigureAwait(false);
        }
        catch (SQLiteException ex) { throw MapSqliteException(ex); }
        long sizeAfter = LibraryCompact.FileSize(database.DatabasePath);
        return new("ok", Compact: new(
            DryRun: false,
            SizeBeforeBytes: sizeBefore,
            SizeAfterBytes: sizeAfter,
            ReclaimedBytes: Math.Max(0, sizeBefore - sizeAfter),
            PageSize: pageSize,
            PageCount: pageCount,
            FreelistBefore: freelistBefore,
            FreelistAfter: freelistAfter,
            ExpiredBatches: expired,
            ArchivedBatches: archived,
            OrphanRows: orphans,
            PrunedRows: pruned,
            OrphanBreakdown: breakdown,
            Vacuumed: vacuumed,
            Warning: warning));
    }

    private async Task<Reply> RunBatchAsync(Query query, Registration grant, CancellationToken token)
    {
        var engine = new BatchEngine(query, grant, location.Local);
        bool commit = query.Batch?.Action is "apply" or "resume" or "undo" || query.Lyric?.Apply == true;
        Reply result;
        // 编辑会话覆盖发布。数据库和写入门闩在 UI 调度前释放。
        using var reservation = commit ? editors.ReserveBatch() : null;
#if LIBRARY_MSIX_TEST
        using var observer = commit ? LibraryMsixHost.ObserveWaitingClient(token) : default;
        long started = System.Diagnostics.Stopwatch.GetTimestamp();
#endif
        using (var maintenance = commit ? await LibraryOperationGate.EnterAsync(token, reportBusy: false).ConfigureAwait(false) : null)
        using (var metadata = commit ? await service.EnterAutomationMetadataAsync(token).ConfigureAwait(false) : null)
        using (var lyrics = commit ? await TranslationCommitGate.EnterAsync(token).ConfigureAwait(false) : null)
        {
#if LIBRARY_MSIX_TEST
            if (commit) LibraryScaleFixture.ObserveWait(started);
#endif
            result = await engine.ExecuteAsync((_, action) =>
            {
                if (grant != AutomationIdentity.Load(location.Local) ||
                    grant.PhysicalKey != AutomationIdentity.Key(database.DatabasePath)) throw new UnauthorizedAccessException();
                return database.RunInTransactionAsync(db => action(db.Handle));
            }, token).ConfigureAwait(false);
            if (engine.ChangedLyrics.Count != 0) TranslationCommitGate.Advance(engine.ChangedLyrics);
        }
        if (engine.ChangedTracks.Count == 0 || publish == null) return result;
        // 已提交的数据即使客户端断开也必须完成发布尝试。
        string state;
        try
        {
            await publish(engine).ConfigureAwait(false);
            state = "applied";
        }
        catch (Exception) { state = "next_start"; }
        return result with { Batch = result.Batch! with { Publication = state }, Publication = query.Lyric != null ? state : result.Publication };
    }

    private static NamedPipeServerStream[] OpenPipes()
    {
        var pipes = new NamedPipeServerStream[MaxPipeInstances];
        try
        {
            for (int i = 0; i < MaxPipeInstances; i++)
                pipes[i] = OpenPipe(first: i == 0);
            return pipes;
        }
        catch
        {
            foreach (var pipe in pipes) pipe?.Dispose();
            throw;
        }
    }

    private static NamedPipeServerStream OpenPipe(bool first) => new(
        AutomationPipe.Name, PipeDirection.InOut, MaxPipeInstances,
        PipeTransmissionMode.Byte,
        PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly | (first ? PipeOptions.FirstPipeInstance : PipeOptions.None));

    // 每个管道实例每次只接受一个请求。客户端取消等待、退出或再发额外数据都应立即中止未提交的操作。
    private static async Task MonitorClientAsync(NamedPipeServerStream pipe, CancellationTokenSource request)
    {
        try { await pipe.ReadAsync(new byte[1], request.Token).ConfigureAwait(false); }
        catch (IOException) { }
        catch (InvalidOperationException) when (!pipe.IsConnected) { }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { }
        finally { request.Cancel(); }
    }

    private Task ServeAsync(NamedPipeServerStream[] pipes, Registration grant, CancellationToken stop)
    {
        var workers = new Task[pipes.Length];
        for (int i = 0; i < pipes.Length; i++)
            workers[i] = ServeWorkerAsync(pipes[i], grant, stop);
        return Task.WhenAll(workers);
    }

    private async Task ServeWorkerAsync(NamedPipeServerStream pipe, Registration grant, CancellationToken stop)
    {
        using (pipe)
        {
            while (!stop.IsCancellationRequested)
            {
                bool connected = false;
                try
                {
                    await pipe.WaitForConnectionAsync(stop).ConfigureAwait(false);
                    connected = true;
                    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stop);
                    timeout.CancelAfter(TimeSpan.FromSeconds(25));
                    var token = timeout.Token;
                    AutomationPipe.VerifyPeer(pipe, true);
                    await AutomationPipe.SendAsync(pipe, AutomationPipe.Greeting, token).ConfigureAwait(false);
                    Reply result;
                    Task? client = null;
                    bool settingsMutation = false;
                    try
                    {
                        var input = await AutomationPipe.ReceiveAsync(pipe, token).ConfigureAwait(false);
                        client = MonitorClientAsync(pipe, timeout);
                        using var checkedJson = JsonDocument.Parse(input, new JsonDocumentOptions { AllowDuplicateProperties = false, MaxDepth = 16 });
                        var query = checkedJson.Deserialize(AutomationJson.Default.Query) ?? throw new InvalidDataException("invalid_arguments");
                        var description = AutomationCommands.Describe(query);
                        if (description.Timeout > 30)
                            timeout.CancelAfter(TimeSpan.FromSeconds(description.Timeout - 5));
                        if (grant != AutomationIdentity.Load(location.Local) ||
                            grant.PhysicalKey != AutomationIdentity.Key(database.DatabasePath)) throw new UnauthorizedAccessException();
                        int tier = AutomationCommands.EffectiveTier(grant);
                        AutomationCommands.Authorize(description, grant);
                        bool mutates = description.Mutates;
                        settingsMutation = mutates && query.Jobs?.Worker != true && description.Kind is Execution.Live or Execution.Collection or Execution.Extension or Execution.Saved;
                        if (settingsMutation) BeginSettingsMutation();
                        if (query.Control != null)
                        {
                            if (mutates) await _writeGate.WaitAsync(token).ConfigureAwait(false);
                            try { result = await RunControlAsync(query, grant, token).ConfigureAwait(false); }
                            finally { if (mutates) _writeGate.Release(); }
                        }
                        else if (description.Kind == Execution.Extension)
                        {
                            if (mutates && query.Jobs?.Worker != true) await _writeGate.WaitAsync(token).ConfigureAwait(false);
                            try { result = await RunExtensionAsync(query, description, grant, token).ConfigureAwait(false); }
                            finally { if (mutates && query.Jobs?.Worker != true) _writeGate.Release(); }
                        }
                        else if (description.Kind == Execution.Collection)
                        {
                            await _writeGate.WaitAsync(token).ConfigureAwait(false);
                            try
                            {
                                result = await RunCollectionAsync(query, description, grant, token).ConfigureAwait(false);
                            }
                            finally { _writeGate.Release(); }
                            if (!query.CollectionMetadata)
                                result = result with
                                {
                                    Publication = null, Revision = null, RequestId = null, DryRun = null,
                                    ReceiptState = null, ExpiresAt = null,
                                    Favorites = result.Favorites == null ? null : result.Favorites with { SyncState = null }
                                };
                        }
                        else if (mutates)
                        {
                            await _writeGate.WaitAsync(token).ConfigureAwait(false);
                            try
                            {
                                result = query.Command == "compact"
                                    ? await RunCompactAsync(query, grant, token).ConfigureAwait(false)
                                    : query.Command == "settings"
                                        ? await RunSettingsAsync(query, grant, token).ConfigureAwait(false)
                                        : query.Command == "playlists"
                                            ? await RunPlaylistsAsync(query, grant, token).ConfigureAwait(false)
                                            : query.Command == "playback"
                                                ? await RunPlaybackAsync(query, grant, token).ConfigureAwait(false)
                                                : query.Command == "shaders"
                                                    ? await RunShadersAsync(query, grant, token).ConfigureAwait(false)
                                                    : query.Command == "maintenance"
                                                        ? await RunMaintenanceAsync(query, grant, token).ConfigureAwait(false)
                                                        : await RunBatchAsync(query, grant, token).ConfigureAwait(false);
                            }
                            finally { _writeGate.Release(); }
                        }
                        else if (description.Kind == Execution.Snapshot) result = await RunSnapshotAsync(query, grant, token).ConfigureAwait(false);
                        else if (query.Command == "compact") result = await RunCompactAsync(query, grant, token).ConfigureAwait(false);
                        else if (query.Command == "settings") result = await RunSettingsAsync(query, grant, token).ConfigureAwait(false);
                        else if (query.Command == "playlists") result = await RunPlaylistsAsync(query, grant, token).ConfigureAwait(false);
                        else if (query.Command == "playback") result = await RunPlaybackAsync(query, grant, token).ConfigureAwait(false);
                        else if (query.Command == "shaders") result = await RunShadersAsync(query, grant, token).ConfigureAwait(false);
                        else if (query.Command == "maintenance") result = await RunMaintenanceAsync(query, grant, token).ConfigureAwait(false);
                        else if (query.Batch != null || query.Lyric != null) result = await RunBatchAsync(query, grant, token).ConfigureAwait(false);
                        else
                        {
                            var reader = new LibraryReader(query, grant);
                            await database.RunInTransactionAsync(db => reader.Capture(db.Handle)).ConfigureAwait(false);
                            result = await reader.EvaluateAsync(location.Local, token).ConfigureAwait(false);
                            await database.RunInTransactionAsync(db => reader.CheckAccess(db.Handle)).ConfigureAwait(false);
                        }
                        if (grant != AutomationIdentity.Load(location.Local)) throw new UnauthorizedAccessException();
                        AutomationCommands.RecheckRead(description, grant, tier);
                    }
                    catch (Exception error) { result = Wire.Failure(error); }
                    // Disconnect 会丢弃尚未被客户端读走的字节，等待读完后客户端关闭。
                    // 若本次请求仅因自身超时取消（宿主未停止），使用短回复预算回传 timeout JSON，避免直接断连报 storage_error。
                    CancellationTokenSource? replyTimeout = null;
                    try
                    {
                        var replyToken = token;
                        if (timeout.IsCancellationRequested && !stop.IsCancellationRequested)
                        {
                            if (client != null) await client.ConfigureAwait(false);
                            replyTimeout = CancellationTokenSource.CreateLinkedTokenSource(stop);
                            replyTimeout.CancelAfter(TimeSpan.FromSeconds(2));
                            replyToken = replyTimeout.Token;
                            client = MonitorClientAsync(pipe, replyTimeout);
                        }
                        else
                        {
                            client ??= MonitorClientAsync(pipe, timeout);
                        }
                        try { await AutomationPipe.SendAsync(pipe, AutomationPipe.Serialize(result), replyToken).ConfigureAwait(false); }
                        catch
                        {
                            (replyTimeout ?? timeout).Cancel();
                            throw;
                        }
                        finally { await client.ConfigureAwait(false); }
                    }
                    finally
                    {
                        replyTimeout?.Dispose();
                        if (settingsMutation) EndSettingsMutation();
                        if (result.App?.Accepted == true) quitAccepted?.Invoke();
                    }
                }
                catch (Exception error) when (error is IOException or OperationCanceledException or UnauthorizedAccessException ||
                    error is InvalidOperationException && !pipe.IsConnected)
                {
                    // 连接断开、超时或身份不匹配只结束当前请求。
                    if (!connected && !stop.IsCancellationRequested && error is IOException)
                    {
                        try { await Task.Delay(50, stop).ConfigureAwait(false); }
                        catch (OperationCanceledException) { break; }
                    }
                }
                finally
                {
                    if (connected)
                    {
                        try { pipe.Disconnect(); }
                        catch (IOException) when (!pipe.IsConnected) { }
                        catch (InvalidOperationException) when (!pipe.IsConnected) { }
                    }
                }
            }
        }
    }
}
