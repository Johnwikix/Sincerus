using System;
using System.IO;
using System.IO.Pipes;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using SQLite;
using SQLitePCL;

namespace WinUIMusicPlayer.Services.Automation;

// One request from a verified peer. This entry runs before the player singleton, XAML, DI and audio startup.
internal static class HeadlessAutomation
{
    internal static async Task<int> RunAsync(string nonce)
    {
        if (!JobCommand.ValidId(nonce)) return 2;
        using var pipe = new NamedPipeClientStream(".", AutomationPipe.Name + ".task." + nonce,
            PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        try
        {
            await pipe.ConnectAsync(5000, timeout.Token).ConfigureAwait(false);
            AutomationPipe.VerifyPeer(pipe, false);
            var input = await AutomationPipe.ReceiveAsync(pipe, timeout.Token).ConfigureAwait(false);
            Task monitor = ObserveAsync(pipe, timeout);
            Reply reply;
            try
            {
                using var document = JsonDocument.Parse(input, new JsonDocumentOptions { AllowDuplicateProperties = false, MaxDepth = 16 });
                var request = document.Deserialize(AutomationJson.Default.Query) ?? throw new InvalidDataException("invalid_arguments");
                var description = AutomationCommands.Describe(request);
                if (!Accepts(request)) throw new InvalidDataException("invalid_arguments");
                timeout.CancelAfter(TimeSpan.FromSeconds(request.Jobs?.Worker == true ? 3600 : description.Timeout));
                reply = await ExecuteAsync(request, description, timeout.Token).ConfigureAwait(false);
            }
            catch (Exception ex) { reply = Wire.Failure(ex); }
            finally
            {
                await timeout.CancelAsync().ConfigureAwait(false);
                await monitor.ConfigureAwait(false);
            }
            using var delivery = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await AutomationPipe.SendAsync(pipe, AutomationPipe.Serialize(reply), delivery.Token).ConfigureAwait(false);
            return 0;
        }
        catch (Exception) { return 6; }
    }

    private static bool Accepts(Query query) => query.Jobs?.Worker == true || query.Playlist?.Action == "import-m3u8" ||
        query.Playlist?.Action.StartsWith("remote-", StringComparison.Ordinal) == true ||
        query.Maintenance?.Action is "scan-trigger" or "scan-status" or "sync-status" or "sync-issues" or "sync-resolve" ||
        query.Discovery?.Command == "analysis retry";

    private static async Task ObserveAsync(Stream pipe, CancellationTokenSource lifetime)
    {
        try { await pipe.ReadAsync(new byte[1], lifetime.Token).ConfigureAwait(false); }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { return; }
        catch (IOException) { }
        await lifetime.CancelAsync().ConfigureAwait(false);
    }

    private static async Task ServeScanControlsAsync(Registration grant, string local, string path,
        Func<bool, Action<sqlite3>, Task> run, CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            try
            {
                using var pipe = new NamedPipeServerStream(AutomationPipe.Name + ".scan", PipeDirection.InOut, 1,
                    PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly | PipeOptions.FirstPipeInstance);
                await pipe.WaitForConnectionAsync(token).ConfigureAwait(false);
                AutomationPipe.VerifyPeer(pipe, true);
                using var wait = CancellationTokenSource.CreateLinkedTokenSource(token);
                wait.CancelAfter(TimeSpan.FromSeconds(5));
                Reply result;
                try
                {
                    var payload = await AutomationPipe.ReceiveAsync(pipe, wait.Token).ConfigureAwait(false);
                    var query = JsonSerializer.Deserialize(payload, AutomationJson.Default.Query) ?? throw new InvalidDataException("invalid_arguments");
                    var description = AutomationCommands.Describe(query);
                    if (description.Command is not ("jobs get" or "jobs list" or "jobs cancel" or "maintenance scan-status"))
                        throw new UnauthorizedAccessException();
                    int tier = AutomationCommands.EffectiveTier(grant);
                    AutomationCommands.Authorize(description, grant);
                    var context = new AutomationContext(query, grant, local, path, false, wait.Token, run);
                    result = await (query.Jobs != null ? JobActions.ExecuteAsync(context) : RemoteAutomation.ExecuteAsync(context))
                        .ConfigureAwait(false);
                    AutomationCommands.RecheckRead(description, grant, tier);
                }
                catch (Exception ex) { result = Wire.Failure(ex); }
                await AutomationPipe.SendAsync(pipe, AutomationPipe.Serialize(result), wait.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { return; }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or UnauthorizedAccessException)
            {
                await Task.Delay(50).ConfigureAwait(false);
            }
        }
    }

    private static async Task<Reply> ExecuteAsync(Query query, CommandDescription description, CancellationToken caller)
    {
        string local = AutomationIdentity.Local;
        var location = LibraryLocation.ForUser(local);
        Registration grant = AutomationIdentity.Load(local) ?? throw new UnauthorizedAccessException();
        if (grant.PackageFamily != AutomationIdentity.Family || grant.Schema != Wire.SupportedMain ||
            grant.SongSchema != Wire.SupportedSong) throw new UnauthorizedAccessException();
        AutomationCommands.Authorize(description, grant);
        int tier = AutomationCommands.EffectiveTier(grant);
        using var handoff = CancellationTokenSource.CreateLinkedTokenSource(caller);
        var token = handoff.Token;
        var gate = new SemaphoreSlim(1, 1);
        void Validate(string path)
        {
            token.ThrowIfCancellationRequested();
            if (AutomationIdentity.Key(path) != grant.PhysicalKey || AutomationIdentity.Load(local) != grant)
                throw new UnauthorizedAccessException();
            AutomationCommands.Authorize(description, grant);
        }
        LibraryOwnership Reserve() => LibraryOwnership.TryAcquireOffline(location, path =>
        {
            Validate(path);
            if (LibraryLocation.HasJournal(path)) throw new InvalidDataException("recovery_required");
        })
            ?? throw new InvalidDataException("owner_busy");

        bool chunked = query.Jobs?.Worker == true;
        using var fixedOwner = chunked ? null : Reserve();
        // A provider owns its own database checkpoints. Hold the owner only for its current source,
        // never between sources or for a local scan's directory enumeration.
        LibraryOwnership? providerOwner = null;
        string path;
        using (var first = chunked ? Reserve() : null) path = (first ?? fixedOwner!).ActivePath;
        using var protection = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        if (AutomationIdentity.Key(protection, path) != grant.PhysicalKey) throw new UnauthorizedAccessException();
        var db = new SQLiteAsyncConnection(path, SQLiteOpenFlags.ReadWrite | SQLiteOpenFlags.FullMutex);
        await using var watch = new Timer(_ =>
        {
            try
            {
                if (LibraryOwnership.IsPlayerWaiting(location) || AutomationCommands.EffectiveTier(grant) < description.MinTier)
                    handoff.Cancel();
            }
            catch (Exception) { handoff.Cancel(); }
        }, null, 250, 250);

        async Task Run(bool write, Action<sqlite3> callback)
        {
            await gate.WaitAsync(token).ConfigureAwait(false);
            try
            {
                using var owner = chunked && providerOwner == null ? Reserve() : null;
                if (owner != null && owner.ActivePath != path) throw new InvalidDataException("state_conflict");
                Validate(path);
                try
                {
                    await db.RunInTransactionAsync(connection =>
                    {
                        token.ThrowIfCancellationRequested();
                        new LibraryReader(new Query("status"), grant).CheckAccess(connection.Handle);
                        callback(connection.Handle);
                    }).ConfigureAwait(false);
                }
                finally { if (chunked && providerOwner == null) await db.CloseAsync().ConfigureAwait(false); }
            }
            finally { gate.Release(); }
        }

        try
        {
            await Run(false, handle =>
            {
                if (BatchSql.Scalar(handle, "PRAGMA main.user_version") != Wire.SupportedMain.ToString() ||
                    BatchSql.Scalar(handle, "SELECT 1 FROM sqlite_master WHERE type='table' AND name='LibraryMigrationCheckpoint'") != null &&
                    BatchSql.Scalar(handle, "SELECT 1 FROM LibraryMigrationCheckpoint LIMIT 1") != null)
                    throw new InvalidDataException("upgrade_required");
                if (chunked && BatchSql.Scalar(handle, "SELECT Kind FROM AutomationJob WHERE JobId=? AND InstanceId=?",
                    query.Jobs!.JobId, grant.InstanceId) is not ("scan-local" or "scan-remote" or "analysis-retry"))
                    throw new InvalidDataException("invalid_arguments");
            }).ConfigureAwait(false);
            if (chunked)
            {
                bool provider = false;
                await Run(false, handle => provider = BatchSql.Scalar(handle, """
                    SELECT 1 FROM AutomationJob j JOIN AutomationJobItem i ON i.JobId=j.JobId
                    WHERE j.JobId=? AND j.Kind='scan-remote' AND i.Sequence=j.Completed+j.Failed+j.Skipped+1
                      AND i.Fingerprint LIKE 'remote.%'
                    """, query.Jobs!.JobId) != null).ConfigureAwait(false);
                if (provider)
                {
                    providerOwner = Reserve();
                    if (providerOwner.ActivePath != path) throw new InvalidDataException("state_conflict");
                }
            }
            await using var runtime = await HeadlessScanRuntime.OpenAsync(db, grant, local, token).ConfigureAwait(false);
            var context = new AutomationContext(query, grant, local, path, false, token, Run, runtime: runtime) { NativeDb = db };
            Reply result;
            if (query.Playlist?.Action == "import-m3u8")
            {
                var op = new CollectionOperation { Online = false, Preview = query.DryRun };
                try
                {
                    var service = new PlaylistAutomationService(runtime.Database, null!);
                    var edits = new CollectionEdits(query, description, grant, op, (write, action) => Run(write, handle =>
                    {
                        op.Connection = db.GetConnection();
                        try { action(handle); }
                        finally { op.Connection = null; }
                    }), () =>
                    {
                        token.ThrowIfCancellationRequested();
                        if (AutomationIdentity.Load(local) != grant || AutomationIdentity.Key(path) != grant.PhysicalKey)
                            throw new UnauthorizedAccessException();
                    });
                    result = await edits.ExecuteAsync(token, () => service.PrepareImportAsync(query, op, token)).ConfigureAwait(false);
                }
                finally { op.Release?.Invoke(); }
            }
            else if (providerOwner != null)
            {
                // Provider repositories share one connection. Let status and cancellation requests use that
                // same serialized transaction path while the provider owns it, never a second SQLite owner.
                using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
                Task controls = ServeScanControlsAsync(grant, local, path, Run, stop.Token);
                try { result = await JobActions.ExecuteAsync(context).ConfigureAwait(false); }
                finally
                {
                    await stop.CancelAsync().ConfigureAwait(false);
                    await controls.ConfigureAwait(false);
                }
            }
            else if (chunked)
                result = await JobActions.ExecuteAsync(context).ConfigureAwait(false);
            else if (query.Discovery != null || query.Maintenance is { Action: "scan-trigger", Scope: "local" } or
                { Action: "scan-trigger", FolderId: not null })
                result = await ScanActions.ExecuteAsync(context).ConfigureAwait(false);
            else
                result = await RemoteAutomation.ExecuteAsync(context).ConfigureAwait(false);
            if (!description.Mutates) Validate(path);
            AutomationCommands.RecheckRead(description, grant, tier);
            return result;
        }
        catch (OperationCanceledException) when (!caller.IsCancellationRequested)
        {
            AutomationCommands.Authorize(description, grant);
            return new("owner_busy");
        }
        finally
        {
            try { await db.CloseAsync().ConfigureAwait(false); }
            finally
            {
                providerOwner?.Dispose();
                gate.Dispose();
            }
        }
    }
}
