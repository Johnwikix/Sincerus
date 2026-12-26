using System.Globalization;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using SQLitePCL;
using WinUIMusicPlayer.Services;
using WinUIMusicPlayer.Services.Automation;

namespace Sincerus.Cli;

internal static partial class Commands
{
    internal static bool InPackage()
    {
        try
        {
#if LIBRARY_MSIX_TEST
            return Windows.ApplicationModel.Package.Current.Id.Name.StartsWith("Sincerus.LibraryTest.", StringComparison.Ordinal);
#else
            return Windows.ApplicationModel.Package.Current.Id.Name == "SennpaiStudio.528762A6196EF";
#endif
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.Runtime.InteropServices.COMException)
        {
            return false;
        }
    }

    internal static async Task<int> RunAsync(string[] args)
    {
        Reply result;
        try
        {
            var (query, mode) = await ParseAsync(args);
            result = await ExecuteAsync(query, mode, CancellationToken.None);
        }
        catch (Exception error) { result = Wire.Failure(error); }

        var bytes = JsonSerializer.SerializeToUtf8Bytes(result, AutomationJson.Default.Reply);
        if (bytes.Length > Wire.MaxBytes)
        {
            result = new("too_large");
            bytes = AutomationPipe.Serialize(result);
        }
        using var output = Console.OpenStandardOutput();
        output.Write(bytes);
        output.WriteByte(10);
        return result.Code switch
        {
            "ok" => 0,
            "invalid_arguments" or "invalid_cursor" or "unknown_setting" or "invalid_m3u8" => 2,
            "network_required" or "access_denied" or "package_required" or "file_write_disabled" or "license_required" or "remote_auth_required" or "remote_forbidden" => 3,
            "owner_busy" or "not_ready" or "timeout" or "online_required" or "remote_connection_failed" or "remote_rate_limited" => 4,
            "outcome_unknown" => 7,
            "storage_error" or "too_large" or "storage_full" or "remote_invalid_response" => 8,
            "queue_cleared_pause_unconfirmed" or "state_conflict" or "queue_empty" or "no_playable_items" or "device_failed" or "context_changed" or "analysis_missing" or "request_reused" or "plan_required" or "plan_expired" or "plan_changed" or "already_undone" or "editor_busy" or "playlist_not_found" or "not_found" or "file_exists" or "file_changed" or "remote_account_changed" or "remote_source_unavailable" or "remote_rejected" => 5,
            _ => 6
        };
    }

    // CLI 和 stdio MCP 都从这里进入。长期运行的适配器只保留 SQLite 提供程序，每次请求重新选路和检查授权。
    private static readonly Lazy<bool> Provider = new(() =>
    {
        raw.SetProvider(new SQLite3Provider_e_sqlite3());
        return true;
    });

    internal static async Task<Reply> ExecuteAsync(Query query, string mode, CancellationToken token)
    {
        try
        {
            var description = AutomationCommands.Describe(query);
            if (mode is not ("auto" or "online" or "offline")) throw new InvalidDataException("invalid_arguments");
            if (!InPackage()) return new("package_required");
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromSeconds(description.Timeout));
            timeout.Token.ThrowIfCancellationRequested();
            if (query.Maintenance != null && description.Kind == Execution.Extension)
                query = query with { Maintenance = query.Maintenance with { Details = true } };
            if (query.Command is "favorites" or "playlists" or "versions")
                query = query with { CollectionMetadata = true };
            byte[] payload = JsonSerializer.SerializeToUtf8Bytes(query, AutomationJson.Default.Query);
            if (payload.Length > Wire.MaxBytes) throw new InvalidDataException("too_large");
            if (query.Control?.Command.StartsWith("app ", StringComparison.Ordinal) == true || query.Playback?.Launch == true)
                return await ExecuteAppAsync(query, mode, timeout.Token);
            var reply = mode == "offline" ? null : await RequestAsync(description.Mutates, payload, timeout.Token);
            if (reply == null && mode == "online") return new("not_ready");
            if (reply == null && description.OnlineOnly) return new("online_required");
            reply = reply != null ? reply with { Route = "online" } :
                (await OfflineAsync(query, description, timeout.Token)) with { Route = "offline" };
            // v1 客户端拒绝未知字段。状态的新增显示字段仅由输出端根据原有授权字段换算。
            if (query.Command == "status" && reply.Data is { } status)
            {
                int tier = status.Access == 3 && status.WriteUntil > DateTimeOffset.UtcNow.ToUnixTimeSeconds()
                    ? status.AllowFileWrites == true ? 3 : 2 : 1;
                reply = reply with { Data = status with { EffectiveTier = tier } };
            }
            return reply;
        }
        catch (Exception error) { return Wire.Failure(error); }
    }

    private static async Task<Reply?> RequestAsync(bool mutates, byte[] payload, CancellationToken token)
    {
        for (int attempt = 0; attempt < 2; attempt++)
        {
            using var pipe = new NamedPipeClientStream(".", AutomationPipe.Name, PipeDirection.InOut,
                PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            try { await pipe.ConnectAsync(250, token); }
            catch (TimeoutException) { return null; }
            catch (IOException)
            {
                if (attempt == 0 && !token.IsCancellationRequested)
                {
                    await Task.Delay(80, token);
                    continue;
                }
                return null;
            }
            AutomationPipe.VerifyPeer(pipe, false);
            byte[] greeting;
            try { greeting = await AutomationPipe.ReceiveAsync(pipe, token); }
            catch (IOException)
            {
                if (attempt == 0 && !token.IsCancellationRequested)
                {
                    await Task.Delay(80, token);
                    continue;
                }
                return null;
            }
            if (!greeting.AsSpan().SequenceEqual(AutomationPipe.Greeting)) throw new InvalidDataException("protocol_mismatch");
            try
            {
                await AutomationPipe.SendAsync(pipe, payload, token);
                var reply = JsonSerializer.Deserialize(await AutomationPipe.ReceiveAsync(pipe, token), AutomationJson.Default.Reply);
                return reply is { Protocol: 1 } ? reply : throw new InvalidDataException("protocol_mismatch");
            }
            catch (Exception ex) when (mutates && ex is IOException or InvalidDataException or OperationCanceledException or JsonException)
            {
                return new("outcome_unknown");
            }
            // 已开始发帧，不能重连或改走离线路径。
            catch (IOException) { return new("not_ready"); }
            catch (JsonException) { return new("protocol_mismatch"); }
        }
        return null;
    }

    private static async Task<Reply> OfflineAsync(Query query, CommandDescription description, CancellationToken token)
    {
        var location = LibraryLocation.ForUser(AutomationIdentity.Local);
        var grant = AutomationIdentity.Load(location.Local);
        if (grant == null && query.Capabilities != null)
            return AutomationCommands.Discover(query.Capabilities, null, online: false);
        if (grant == null) throw new UnauthorizedAccessException();
        int tier = AutomationCommands.EffectiveTier(grant);
        AutomationCommands.Authorize(description, grant);
        _ = Provider.Value;
        Reply result;
        try { result = await RunOfflineAsync(location, grant, query, description, token); }
        catch (InvalidDataException ex) when (ex.Message == "owner_busy" &&
            (query.Jobs?.Command is "jobs list" or "jobs get" or "jobs cancel" || query.Maintenance?.Action == "scan-status"))
        {
            result = await HeadlessClient.ForwardControlAsync(query, token);
        }
        if (!description.Mutates && grant != AutomationIdentity.Load(location.Local))
            throw new UnauthorizedAccessException();
        AutomationCommands.RecheckRead(description, grant, tier);
        return result;
    }

    private static async Task<Reply> RunOfflineAsync(LibraryLocation location, Registration grant, Query query,
        CommandDescription description, CancellationToken token)
    {

        void Validate(string path)
        {
            if (grant.PackageFamily != AutomationIdentity.Family || grant.Access is < 1 or > 2 ||
                grant.PhysicalKey != AutomationIdentity.Key(path)) throw new UnauthorizedAccessException();
        }

        LibraryOwnership? fileOwner = null;
        void Read(Action<sqlite3> consume, bool write = false)
        {
            using var temporary = fileOwner == null ? LibraryOwnership.TryAcquireOffline(location, Validate) : null;
            var lease = fileOwner ?? temporary ?? throw new InvalidDataException("owner_busy");
            LibraryProbe.WithDatabase(lease.ActivePath, (db, _) =>
            {
                consume(db);
                return true;
            }, write, grant);
        }

        bool worker = query.Jobs?.Worker == true;
        if (worker || HeadlessClient.Accepts(query))
        {
            bool headless = !worker;
            Read(db =>
            {
                new LibraryReader(new Query("status"), grant).CheckAccess(db);
                if (worker)
                    headless = BatchSql.Scalar(db, "SELECT Kind FROM AutomationJob WHERE JobId=? AND InstanceId=?",
                        query.Jobs!.JobId, grant.InstanceId) is "scan-local" or "scan-remote" or "analysis-retry";
            });
            if (headless) return await HeadlessClient.ExecuteAsync(query, description, grant, token);
        }

        if (query.Control != null || description.Kind == Execution.Saved)
        {
            using var owner = LibraryOwnership.TryAcquireOffline(location, Validate) ?? throw new InvalidDataException("owner_busy");
            void Verify()
            {
                token.ThrowIfCancellationRequested();
                Validate(owner.ActivePath);
                if (grant != AutomationIdentity.Load(location.Local)) throw new UnauthorizedAccessException();
                AutomationCommands.Authorize(description, grant);
                LibraryProbe.WithDatabase(owner.ActivePath, (db, _) =>
                {
                    new LibraryReader(new Query("status"), grant).CheckAccess(db);
                    return true;
                }, false, grant);
            }
            Verify();
            if (query.Control != null) return ControlActions.Snapshot(query.Control, location.Local);
            if (query.Settings != null) return SavedSettings.Execute(query.Settings, location.Local, Verify, token);
            return SavedShaders.Execute(query.Shaders!, location.Local, token);
        }

        if (query.Command == "compact")
            return await Task.Run(() => CompactOffline(location, grant, Validate, query.Compact ?? new CompactOptions(), token), token);

        if (query.Batch != null || query.Lyric != null)
        {
            var engine = new BatchEngine(query, grant, location.Local);
            return await engine.ExecuteAsync((write, action) =>
            {
                Read(action, write);
                return Task.CompletedTask;
            }, token, () => fileOwner = LibraryOwnership.TryAcquireOffline(location, Validate) ?? throw new InvalidDataException("owner_busy"));
        }

        if (description.Kind is Execution.Snapshot or Execution.Collection or Execution.Extension)
        {
            using var handoff = CancellationTokenSource.CreateLinkedTokenSource(token);
            // 离线端不持有 player.gate。长查询期间低频探测播放器接管请求，由 SQLite 进度回调让出 .owner。
            await using var watch = new Timer(_ =>
            {
                try
                {
                    if (LibraryOwnership.IsPlayerWaiting(location)) handoff.Cancel();
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
                {
                    handoff.Cancel();
                }
            }, null, 250, 250);
            try
            {
                if (description.Kind == Execution.Extension)
                {
                    string path;
                    using (var initial = LibraryOwnership.TryAcquireOffline(location, Validate) ?? throw new InvalidDataException("owner_busy"))
                        path = initial.ActivePath;
                    var context = new AutomationContext(query, grant, location.Local, path, false, handoff.Token, (write, action) =>
                    {
                        Read(action, write);
                        return Task.CompletedTask;
                    }, holdFiles: () => LibraryOwnership.TryAcquireOffline(location, Validate) ?? throw new InvalidDataException("owner_busy"));
                    return await context.ExecuteAsync(description);
                }
                if (description.Kind == Execution.Collection)
                {
                    var op = new CollectionOperation { Preview = query.DryRun || query.Favorites is { Action: "import-m3u8", Apply: not true } };
                    var edits = new CollectionEdits(query, description, grant, op, (write, action) =>
                    {
                        Read(action, write);
                        return Task.CompletedTask;
                    }, () =>
                    {
                        if (grant != AutomationIdentity.Load(location.Local)) throw new UnauthorizedAccessException();
                    });
                    return await edits.ExecuteAsync(handoff.Token);
                }
                using var lease = LibraryOwnership.TryAcquireOffline(location, Validate) ?? throw new InvalidDataException("owner_busy");
                var snapshot = LibraryProbe.WithDatabase(lease.ActivePath, (db, _) =>
                    AutomationCommands.ReadSnapshot(db, query, grant, online: false, handoff.Token), expected: grant);
                if (grant != AutomationIdentity.Load(location.Local) || grant.PhysicalKey != AutomationIdentity.Key(lease.ActivePath))
                    throw new UnauthorizedAccessException();
                handoff.Token.ThrowIfCancellationRequested();
                return snapshot;
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested && handoff.IsCancellationRequested)
            {
                throw new InvalidDataException("owner_busy");
            }
        }

        var reader = new LibraryReader(query, grant);
        Read(reader.Capture);
        var result = await reader.EvaluateAsync(location.Local, token);
        token.ThrowIfCancellationRequested();
        Read(reader.CheckAccess);
        return result;
    }

    private static Reply CompactOffline(LibraryLocation location, Registration grant, Action<string> validate,
        CompactOptions options, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        using var lease = LibraryOwnership.TryAcquireOffline(location, validate) ?? throw new InvalidDataException("owner_busy");
        string path = lease.ActivePath;
        if (!options.Mutates)
        {
            CompactReport? report = null;
            LibraryProbe.WithDatabase(path, (db, _) =>
            {
                LibraryCompact.WithProgressHandler(db, token, () =>
                    report = LibraryCompact.Inspect(db, path, grant, token));
                return true;
            }, write: false, expected: grant);
            return new("ok", Compact: report);
        }

        LibraryCompact.RequireWriteGrant(grant);
        using var guard = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        LibraryLocation.IsLocalFile(path, AutomationIdentity.Local);
        var current = AutomationIdentity.Load(AutomationIdentity.Local) ?? throw new UnauthorizedAccessException();
        if (current != grant || current.PackageFamily != AutomationIdentity.Family ||
            current.PhysicalKey != AutomationIdentity.Key(guard, path)) throw new UnauthorizedAccessException();
        if (LibraryLocation.HasJournal(path)) throw new InvalidDataException("recovery_required");
        long sizeBefore = RandomAccess.GetLength(guard);
        if (sizeBefore == 0) throw new InvalidDataException("empty_library");

        long pageSize = 0, pageCount = 0, freelistBefore = 0, freelistAfter = 0;
        int expired = 0, archived = 0, orphans = 0, pruned = 0;
        bool? vacuumed = options.Vacuum ? false : null;
        string? warning = null;
        Dictionary<string, int> breakdown = new(StringComparer.Ordinal);
        int openResult = raw.sqlite3_open_v2(path, out var db, raw.SQLITE_OPEN_PRIVATECACHE | raw.SQLITE_OPEN_READWRITE, null);
        using (db)
        {
            BatchSql.Check(openResult, token);
            LibraryCompact.WithProgressHandler(db, token, () =>
            {
                BatchSql.Check(raw.sqlite3_exec(db, "PRAGMA synchronous=FULL"), token);
                BatchSql.Check(raw.sqlite3_exec(db, "BEGIN IMMEDIATE"), token);
                try
                {
                    LibraryCompact.VerifySupportedSchema(db);
                    new LibraryReader(new Query("status"), grant).CheckAccess(db);
                    LibraryCompact.RequireWriteGrant(grant);
                    long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                    (pageSize, pageCount, freelistBefore) = LibraryCompact.ReadPageStats(db);
                    (expired, orphans, breakdown) = LibraryCompact.ScanCandidates(db, now, token);
                    if (options.ArchiveExpired) archived = LibraryCompact.ArchiveExpired(db, now, token);
                    if (options.PruneOrphans) pruned = LibraryCompact.PruneOrphans(db, token);
                    BatchSql.Check(raw.sqlite3_exec(db, "COMMIT"), token);
                }
                catch
                {
                    raw.sqlite3_exec(db, "ROLLBACK");
                    throw;
                }
                if (options.Vacuum)
                {
                    token.ThrowIfCancellationRequested();
                    try
                    {
                        bool checkpointed = LibraryCompact.Vacuum(db, token);
                        vacuumed = true;
                        if (!checkpointed)
                        {
                            if (archived == 0 && pruned == 0) throw new InvalidDataException("owner_busy");
                            warning = "checkpoint_busy";
                        }
                    }
                    catch (OperationCanceledException) { throw; }
                    catch (InvalidDataException ex) when (archived > 0 || pruned > 0)
                    {
                        warning = "vacuum_" + ex.Message;
                    }
                }
                (pageSize, pageCount, freelistAfter) = LibraryCompact.ReadPageStats(db);
            });
        }
        long sizeAfter = LibraryCompact.FileSize(path);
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

    private static async Task<(Query, string)> ParseAsync(string[] args)
    {
        static InvalidDataException Invalid() => new("invalid_arguments");
        static int Number(string value) => int.TryParse(value, out int number) && number > 0 ? number : throw Invalid();
        if (args.Length >= 2)
        {
            string action = args[0] + " " + args[1];
            if (args[0] == "convert" || TransferActions.Descriptions.Any(d => d.Command == action)) return ParseTransfer(args);
            if (ControlActions.Descriptions.Any(d => d.Command == action)) return ParseControl(args);
            if (LyricActions.Descriptions.Any(d => d.Command == action)) return ParseLyric(args);
            if (DiscoveryActions.Descriptions.Any(d => d.Command == action)) return ParseDiscovery(args);
            if (SmartActions.Descriptions.Any(d => d.Command == action)) return ParseSmart(args);
            if (CatalogActions.Descriptions.Any(d => d.Command == action)) return ParseCatalog(args);
            if (ArtActions.Descriptions.Any(d => d.Command == action)) return ParseArt(args);
            if (JobActions.Descriptions.Any(d => d.Command == action)) return ParseJobs(args);
        }
        string command = args switch
        {
            ["capabilities", ..] => "capabilities",
            ["library", "status", ..] => "status",
            ["library", "compact", ..] => "compact",
            ["tracks", "list", ..] => "tracks",
            ["lyrics", "missing", ..] => "missing",
            ["lyrics", "export", ..] => "export",
            ["lyrics", "original-missing", ..] => "original_missing",
            ["lyrics", "audio-export", ..] => "audio_export",
            ["batch", "preview", ..] => "preview",
            ["batch", _, ..] or ["request", "status", ..] => "batch",
            ["settings", "list" or "get" or "set" or "reset", ..] => "settings",
            ["playlists", _, ..] => "playlists",
            ["playback", _, ..] => "playback",
            ["stats", _, ..] => "stats",
            ["favorites", _, ..] => "favorites",
            ["versions", _, ..] => "versions",
            ["shaders", _, ..] => "shaders",
            ["maintenance", _, ..] => "maintenance",
            _ => throw Invalid()
        };
        if (command == "settings")
            return await ParseSettingsAsync(args);
        if (command == "playlists")
            return await ParsePlaylistsAsync(args);
        if (command == "playback")
            return ParsePlayback(args);
        if (command == "stats")
            return ParseStats(args);
        if (command == "favorites")
            return ParseFavorites(args);
        if (command == "versions")
            return ParseVersions(args);
        if (command == "shaders")
            return await ParseShadersAsync(args);
        if (command == "maintenance")
            return ParseMaintenance(args);
        int start = command == "capabilities" ? 1 : 2;
        BatchCommand? batch = null;
        if (command == "batch")
        {
            var action = args[0] == "request" ? "request" : args[1];
            string id = action == "list" ? "list" : action == "stage" ? "" : args.Length > 2 ? args[start++] : throw Invalid();
            batch = new(action, id);
        }
        var query = new Query(command, Capabilities: command == "capabilities" ? new() : null);
        string mode = "auto";
        string? input = null;
        bool compactDryRun = false, compactArchive = false, compactPrune = false, compactVacuum = false;
        var seen = new HashSet<string>();
        for (int i = start; i < args.Length; i++)
        {
            string option = args[i];
            if (!seen.Add(option)) throw Invalid();
            if (option == "--json") continue;
            if (option == "--available" && query.Capabilities != null)
            {
                query = query with { Capabilities = query.Capabilities with { Available = true } };
                continue;
            }
            if (option == "--include-remote" && command == "tracks")
            {
                query = query with { IncludeRemote = true };
                continue;
            }
            if (command == "compact")
            {
                switch (option)
                {
                    case "--dry-run": compactDryRun = true; continue;
                    case "--archive-expired": compactArchive = true; continue;
                    case "--prune-orphans": compactPrune = true; continue;
                    case "--vacuum": compactVacuum = true; continue;
                }
            }
            if (++i >= args.Length) throw Invalid();
            string value = args[i];
            switch (option)
            {
                case "--command" when query.Capabilities != null:
                    query = query with { Capabilities = query.Capabilities with { Command = value } };
                    break;
                case "--mode" when value is "offline" or "online" or "auto": mode = value; break;
                case "--limit" when command is "tracks" or "missing" or "original_missing" || batch?.Action is "show" or "list": query = query with { Limit = Number(value) }; break;
                case "--cursor": query = query with { Cursor = value }; break;
                case "--missing": query = query with { Missing = value }; break;
                case "--search" when command == "tracks": query = query with { Search = value }; break;
                case "--genre" when command == "tracks": query = query with { Genre = value }; break;
                case "--artist" when command == "tracks": query = query with { Artist = value }; break;
                case "--album" when command == "tracks": query = query with { Album = value }; break;
                case "--year-min" when command == "tracks": query = query with { YearMin = Number(value) }; break;
                case "--year-max" when command == "tracks": query = query with { YearMax = Number(value) }; break;
                case "--favorite" when command == "tracks" && value is "true" or "false": query = query with { Favorite = value == "true" }; break;
                case "--source-id" when command == "tracks":
                    query = query with { SourceId = value == "0" ? 0 : Number(value) };
                    break;
                case "--format" when command == "tracks": query = query with { Format = value }; break;
                case "--min-sample-rate" when command == "tracks": query = query with { MinSampleRate = Number(value) }; break;
                case "--min-bit-depth" when command == "tracks": query = query with { MinBitDepth = Number(value) }; break;
                case "--music-id" when command is "export" or "audio_export": query = query with { MusicId = Number(value) }; break;
                case "--prepare" when command == "audio_export" && value is "auto" or "always" or "none": query = query with { Prepare = value }; break;
                case "--target" when command is "missing" or "export" or "audio_export" or "preview" || batch?.Action == "stage": query = query with { Target = value }; break;
                case "--input" when command == "preview" || batch?.Action == "stage": input = value; break;
                case "--batch-id" when batch?.Action == "stage": batch = batch with { Id = value }; break;
                case "--request-id" when batch?.Writes == true: batch = batch with { RequestId = value }; break;
                case "--plan-hash" when batch?.Action is "seal" or "apply" or "resume" or "undo":
                    batch = batch with { PlanHash = value };
                    break;
                case "--version" when batch != null: batch = batch with { Version = Number(value) }; break;
                case "--frame" when batch?.Action == "stage": batch = batch with { Frame = value == "0" ? 0 : Number(value) }; break;
                case "--frames" when batch?.Action == "seal": batch = batch with { Frames = Number(value) }; break;
                case "--only-music-id" when batch?.Action is "undo" or "undo-plan":
                    batch = batch with { OnlyMusicId = Number(value) }; break;
                case "--only-fields" when batch?.Action is "undo" or "undo-plan":
                    batch = batch with { OnlyFields = value }; break;
                case "--offset" when batch?.Action is "show" or "undo-plan" or "list":
                    batch = batch with { Offset = value == "0" ? 0 : Number(value) };
                    break;
                case "--chunk-size" when batch?.Action is "seal" or "undo" or "undo-plan":
                    batch = batch with { ChunkSize = Number(value) };
                    break;
                case "--on-conflict" when batch?.Action is "seal" or "undo" or "undo-plan":
                    batch = batch with { OnConflict = value };
                    break;
                case "--commit-mode" when batch?.Action is "seal" or "undo" or "undo-plan":
                    batch = batch with { Mode = value };
                    break;
                default: throw Invalid();
            }
        }
        if (input != null)
        {
            using var stream = input == "-" ? Console.OpenStandardInput() : File.OpenRead(input);
            using var buffer = new MemoryStream();
            var bytes = new byte[8192];
            int count;
            while ((count = await stream.ReadAsync(bytes)) != 0)
            {
                if (buffer.Length + count > Wire.MaxBytes) throw Invalid();
                buffer.Write(bytes, 0, count);
            }
            buffer.Position = buffer.GetBuffer().AsSpan(0, (int)buffer.Length).StartsWith(Encoding.UTF8.Preamble) ? 3 : 0;
            using var lines = new StreamReader(buffer, new UTF8Encoding(false, true), detectEncodingFromByteOrderMarks: false);
            var items = new List<Proposal>();
            while (lines.ReadLine() is { } line)
            {
                if (string.IsNullOrWhiteSpace(line)) continue;
                if (items.Count == 16) throw Invalid();
                BatchJson.Validate(line);
                items.Add(JsonSerializer.Deserialize(line, AutomationJson.Default.Proposal) ?? throw Invalid());
            }
            query = query with { Items = items.ToArray() };
        }
        if (command == "compact" && compactDryRun && (compactArchive || compactPrune || compactVacuum))
            throw Invalid();
        query = query with
        {
            Batch = batch,
            Compact = command == "compact"
                ? new CompactOptions(compactArchive, compactPrune, compactVacuum)
                : null
        };
        return (query, mode);
    }

    private static async Task<(Query, string)> ParseSettingsAsync(string[] args)
    {
        static InvalidDataException Invalid() => new("invalid_arguments");
        string action = args[1];
        int start = 2;
        string? category = null;
        string? view = null;
        string[]? keys = null;
        Dictionary<string, JsonElement>? values = null;
        string? input = null;
        bool dryRun = false;
        string mode = "auto";

        if (action is "get" or "reset" && args.Length > 2 && !args[2].StartsWith("--", StringComparison.Ordinal))
        {
            keys = [args[start++]];
        }
        else if (action == "set" && args.Length > 2 && !args[2].StartsWith("--", StringComparison.Ordinal))
        {
            string key = args[start++];
            if (start >= args.Length) throw Invalid();
            string raw = args[start++];
            if (raw.StartsWith("--", StringComparison.Ordinal)) throw Invalid();
            values = new Dictionary<string, JsonElement>(StringComparer.Ordinal)
            {
                [key] = ParseCliSettingValue(raw)
            };
        }

        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (int i = start; i < args.Length; i++)
        {
            string option = args[i];
            if (!seen.Add(option)) throw Invalid();
            if (option == "--json") continue;
            if (option == "--dry-run" && action is "set" or "reset")
            {
                dryRun = true;
                continue;
            }
            if (++i >= args.Length) throw Invalid();
            string value = args[i];
            switch (option)
            {
                case "--mode" when value is "offline" or "online" or "auto":
                    mode = value;
                    break;
                case "--view" when action == "get": view = value; break;
                case "--category" when action is "list" or "reset":
                    if (keys != null) throw Invalid();
                    category = value;
                    break;
                case "--keys" when action is "get" or "reset":
                    if (keys != null || category != null) throw Invalid();
                    keys = value.Split(',');
                    break;
                case "--input" when action == "set":
                    if (values != null) throw Invalid();
                    input = value;
                    break;
                default:
                    throw Invalid();
            }
        }

        if (input != null)
        {
            using var stream = input == "-" ? Console.OpenStandardInput() : File.OpenRead(input);
            using var buffer = new MemoryStream();
            var bytes = new byte[8192];
            int count;
            while ((count = await stream.ReadAsync(bytes)) != 0)
            {
                if (buffer.Length + count > Wire.MaxBytes) throw Invalid();
                buffer.Write(bytes, 0, count);
            }
            int offset = buffer.GetBuffer().AsSpan(0, (int)buffer.Length).StartsWith(Encoding.UTF8.Preamble) ? 3 : 0;
            var jsonBytes = buffer.GetBuffer().AsMemory(offset, (int)buffer.Length - offset);
            using var doc = JsonDocument.Parse(jsonBytes, new JsonDocumentOptions { AllowDuplicateProperties = false, MaxDepth = 16 });
            if (doc.RootElement.ValueKind != JsonValueKind.Object) throw Invalid();
            values = doc.RootElement.Deserialize(AutomationJson.Default.DictionaryStringJsonElement) ?? throw Invalid();
        }

        var settings = new SettingsCommand(
            action,
            Category: category,
            Keys: keys,
            Values: values,
            DryRun: dryRun ? true : null,
            View: view, Details: true);
        var query = new Query("settings", Settings: settings);
        query.Validate();
        return (query, mode);
    }

    private sealed class CollectionOptions
    {
        private string? _requestId;
        private string? _revision;
        private bool _dryRun;

        internal bool Parse(string[] args, ref int i)
        {
            switch (args[i])
            {
                case "--dry-run": _dryRun = true; break;
                case "--request-id" when i + 1 < args.Length: _requestId = args[++i]; break;
                case "--if-revision" when i + 1 < args.Length: _revision = args[++i]; break;
                default: return false;
            }
            return true;
        }

        internal Query Apply(Query query)
        {
            query = query with { RequestId = _requestId, IfRevision = _revision, DryRun = _dryRun };
            AutomationCommands.Describe(query);
            return query;
        }
    }

    private static async Task<(Query, string)> ParsePlaylistsAsync(string[] args)
    {
        static InvalidDataException Invalid() => new("invalid_arguments");
        static int Positive(string value) => int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out int n) && n > 0 ? n : throw Invalid();
        static int NonNegative(string value) => int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out int n) && n >= 0 ? n : throw Invalid();
        static int[] IdList(string value)
        {
            if (string.IsNullOrWhiteSpace(value)) throw Invalid();
            string[] parts = value.Split(',');
            int[] ids = new int[parts.Length];
            for (int i = 0; i < parts.Length; i++) ids[i] = Positive(parts[i]);
            return ids;
        }

        string action = args[1];
        int start = 2;
        int? playlistId = null;
        string? name = null;
        string? search = null;
        int? offset = null;
        int? limit = null;
        int[]? playlistIds = null;
        int[]? musicIds = null;
        int[]? entryIds = null;
        int? position = null;
        bool? pinCueTracks = null;
        string? path = null;
        string? content = null;
        string? inputStamp = null;
        string? input = null;
        string? baseDirectory = null;
        string? onConflict = null;
        string? outputPath = null;
        bool? overwrite = null;
        int? sourceId = null;
        string? remoteGuid = null;
        string[]? remoteGuids = null;
        string? accountKey = null;
        string? network = null, snapshotToken = null, planHash = null, planToken = null;
        bool? applyDelete = null;
        string? chosenName = null;
        bool? push = null;
        string mode = "auto";

        bool expectsPlaylistId = action is "get" or "rename" or "delete" or "add-tracks" or "remove-tracks" or
            "reorder-tracks" or "export-m3u8" or "remote-publish" or "remote-bind" or "remote-detach" or "remote-delete";
        if (expectsPlaylistId)
        {
            if (start >= args.Length) throw Invalid();
            playlistId = Positive(args[start++]);
        }

        var edit = new CollectionOptions();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (int i = start; i < args.Length; i++)
        {
            string option = args[i];
            if (!seen.Add(option)) throw Invalid();
            if (option == "--json" || edit.Parse(args, ref i)) continue;
            if (option == "--pin-cue-tracks" && action is "create" or "add-tracks") { pinCueTracks = true; continue; }
            if (option == "--overwrite" && action == "export-m3u8") { overwrite = true; continue; }
            if (option == "--apply" && action == "remote-delete") { applyDelete = true; continue; }
            if (option == "--push" && action == "remote-sync") { push = true; continue; }
            if (++i >= args.Length) throw Invalid();
            string value = args[i];
            switch (option)
            {
                case "--mode" when value is "offline" or "online" or "auto": mode = value; break;
                case "--name" when action is "create" or "rename" or "import-m3u8": name = value; break;
                case "--search" when action == "list": search = value; break;
                case "--offset" when action is "list" or "get": offset = NonNegative(value); break;
                case "--limit" when action is "list" or "get": limit = Positive(value); break;
                case "--playlist-ids" when action == "reorder": playlistIds = IdList(value); break;
                case "--music-ids" when action is "create" or "add-tracks" or "remove-tracks": musicIds = IdList(value); break;
                case "--entry-ids" when action is "remove-tracks" or "reorder-tracks": entryIds = IdList(value); break;
                case "--position" when action == "add-tracks": position = NonNegative(value); break;
                case "--path" when action == "import-m3u8": path = value; break;
                case "--input" when action == "import-m3u8": input = value; break;
                case "--base-dir" when action == "import-m3u8": baseDirectory = value; break;
                case "--on-conflict" when action == "import-m3u8": onConflict = value; break;
                case "--output" when action == "export-m3u8": outputPath = value; break;
                case "--source-id" when action.StartsWith("remote-", StringComparison.Ordinal): sourceId = Positive(value); break;
                case "--network": network = value; break;
                case "--snapshot-token": snapshotToken = value; break;
                case "--plan-hash": planHash = value; break;
                case "--plan-token": planToken = value; break;
                case "--remote-guid" when action is "remote-bind" or "remote-detach" or "remote-delete": remoteGuid = value; break;
                case "--remote-guids" when action == "remote-pull":
                    if (string.IsNullOrWhiteSpace(value)) throw Invalid();
                    remoteGuids = value.Split(',');
                    break;
                case "--account-key" when action is "remote-pull" or "remote-detach" or "remote-delete": accountKey = value; break;
                case "--chosen-name" when action == "remote-bind": chosenName = value; break;
                default: throw Invalid();
            }
        }

        if (input != null)
        {
            string? source = input == "-" ? null :
                AutomationPlaylistEdits.ValidateM3u8Path(Path.GetFullPath(input), mustExist: true, overwrite: false);
            using var stream = source == null ? Console.OpenStandardInput() : File.OpenRead(source);
            if (source != null)
            {
                inputStamp = Wire.Digest(AutomationIdentity.Stamp((FileStream)stream, source));
                baseDirectory ??= Path.GetDirectoryName(source);
            }
            using var buffer = new MemoryStream();
            var bytes = new byte[8192];
            int count;
            while ((count = await stream.ReadAsync(bytes)) != 0)
            {
                if (buffer.Length + count > Wire.MaxBytes) throw Invalid();
                buffer.Write(bytes, 0, count);
            }
            int offsetBom = buffer.GetBuffer().AsSpan(0, (int)buffer.Length).StartsWith(Encoding.UTF8.Preamble) ? 3 : 0;
            content = new UTF8Encoding(false, true).GetString(buffer.GetBuffer(), offsetBom, (int)buffer.Length - offsetBom);
        }

        var playlist = new PlaylistCommand(
            action,
            PlaylistId: playlistId,
            Name: name,
            Search: search,
            Offset: offset,
            Limit: limit,
            PlaylistIds: playlistIds,
            MusicIds: musicIds,
            EntryIds: entryIds,
            Position: position,
            PinCueTracks: pinCueTracks,
            Path: path,
            Content: content,
            BaseDirectory: baseDirectory,
            OnConflict: onConflict,
            OutputPath: outputPath,
            Overwrite: overwrite,
            SourceId: sourceId,
            RemoteGuid: remoteGuid,
            RemoteGuids: remoteGuids,
            AccountKey: accountKey,
            ChosenName: chosenName,
            Push: push, Network: network, SnapshotToken: snapshotToken, Apply: applyDelete, PlanHash: planHash, PlanToken: planToken);
        var query = new Query("playlists", Playlist: playlist, PlaylistInputStamp: inputStamp);
        query = edit.Apply(query);
        return (query, mode);
    }

    private static (Query, string) ParsePlayback(string[] args)
    {
        static InvalidDataException Invalid() => new("invalid_arguments");
        static int PositiveInt(string value) => int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out int n) && n > 0 ? n : throw Invalid();
        static int NonNegativeInt(string value) => int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out int n) && n >= 0 ? n : throw Invalid();
        static long PositiveLong(string value) => long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out long n) && n > 0 ? n : throw Invalid();
        static long NonNegativeLong(string value) => long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out long n) && n >= 0 ? n : throw Invalid();
        static int[] IntList(string value)
        {
            if (string.IsNullOrWhiteSpace(value)) throw Invalid();
            string[] parts = value.Split(',');
            int[] ids = new int[parts.Length];
            for (int i = 0; i < parts.Length; i++) ids[i] = PositiveInt(parts[i]);
            return ids;
        }
        static long[] LongList(string value)
        {
            if (string.IsNullOrWhiteSpace(value)) throw Invalid();
            string[] parts = value.Split(',');
            long[] ids = new long[parts.Length];
            for (int i = 0; i < parts.Length; i++) ids[i] = PositiveLong(parts[i]);
            return ids;
        }

        string action = args[1];
        int start = 2;
        int? offset = null;
        int? limit = null;
        long? positionMs = null;
        double? volume = null;
        string? playMode = null;
        int? musicId = null;
        int? playlistId = null;
        int? startEntryId = null;
        string? album = null;
        string? artist = null;
        int[]? musicIds = null;
        long[]? queueEntryIds = null;
        string? insertMode = null;
        bool launch = false;
        int? position = null;
        string mode = "auto";

        if (action == "seek" && start < args.Length && !args[start].StartsWith("--", StringComparison.Ordinal))
            positionMs = NonNegativeLong(args[start++]);
        else if (action == "volume" && start < args.Length && !args[start].StartsWith("--", StringComparison.Ordinal))
        {
            if (!double.TryParse(args[start++], NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out double v))
                throw Invalid();
            volume = v;
        }
        else if (action == "mode" && start < args.Length && !args[start].StartsWith("--", StringComparison.Ordinal))
            playMode = args[start++];

        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (int i = start; i < args.Length; i++)
        {
            string option = args[i];
            if (!seen.Add(option)) throw Invalid();
            if (option == "--json") continue;
            if (option == "--launch") { launch = true; continue; }
            if (++i >= args.Length) throw Invalid();
            string value = args[i];
            switch (option)
            {
                case "--mode" when value is "offline" or "online" or "auto": mode = value; break;
                case "--offset" when action == "queue-list": offset = NonNegativeInt(value); break;
                case "--limit" when action == "queue-list": limit = PositiveInt(value); break;
                case "--position-ms" when action == "seek" && positionMs == null: positionMs = NonNegativeLong(value); break;
                case "--volume" when action == "volume" && volume == null:
                    if (!double.TryParse(value, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out double v))
                        throw Invalid();
                    volume = v;
                    break;
                case "--play-mode" when action == "mode" && playMode == null: playMode = value; break;
                case "--music-id" when action == "start": musicId = PositiveInt(value); break;
                case "--playlist-id" when action == "start": playlistId = PositiveInt(value); break;
                case "--start-entry-id" when action == "start": startEntryId = PositiveInt(value); break;
                case "--album" when action == "start": album = value; break;
                case "--artist" when action == "start": artist = value; break;
                case "--music-ids" when action == "queue-add": musicIds = IntList(value); break;
                case "--insert-mode" when action == "queue-add": insertMode = value; break;
                case "--position" when action == "queue-add": position = NonNegativeInt(value); break;
                case "--queue-entry-ids" when action is "queue-remove" or "queue-reorder": queueEntryIds = LongList(value); break;
                default: throw Invalid();
            }
        }

        var playback = new PlaybackCommand(
            action,
            Offset: offset,
            Limit: limit,
            PositionMs: positionMs,
            Volume: volume,
            PlayMode: playMode,
            MusicId: musicId,
            PlaylistId: playlistId,
            StartEntryId: startEntryId,
            Album: album,
            Artist: artist,
            MusicIds: musicIds,
            QueueEntryIds: queueEntryIds,
            InsertMode: insertMode,
            Position: position, Launch: launch);
        if (launch && mode == "offline") throw Invalid();
        var query = new Query("playback", Playback: playback);
        query.Validate();
        return (query, mode);
    }

    private static (Query, string) ParseStats(string[] args)
    {
        static InvalidDataException Invalid() => new("invalid_arguments");
        static int PositiveInt(string value) => int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out int n) && n > 0 ? n : throw Invalid();
        static int NonNegativeInt(string value) => int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out int n) && n >= 0 ? n : throw Invalid();

        string action = args[1];
        string? range = null;
        string? from = null;
        string? to = null;
        int? topN = null;
        int? year = null;
        int? month = null;
        int? musicId = null;
        int? olderThanDays = null;
        string? genre = null;
        int? yearMin = null;
        int? yearMax = null;
        bool? includeRemote = null;
        int? offset = null;
        int? limit = null;
        string mode = "auto";

        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (int i = 2; i < args.Length; i++)
        {
            string option = args[i];
            if (!seen.Add(option)) throw Invalid();
            if (option == "--json") continue;
            if (option == "--include-remote" && action is "unplayed" or "audio-profile")
            {
                includeRemote = true;
                continue;
            }
            if (++i >= args.Length) throw Invalid();
            string value = args[i];
            switch (option)
            {
                case "--mode" when value is "offline" or "online" or "auto": mode = value; break;
                case "--range" when action == "summary": range = value; break;
                case "--from" when action is "summary" or "history": from = value; break;
                case "--to" when action is "summary" or "history": to = value; break;
                case "--top-n" when action == "summary": topN = PositiveInt(value); break;
                case "--year" when action == "report": year = PositiveInt(value); break;
                case "--month" when action == "report": month = PositiveInt(value); break;
                case "--music-id" when action == "history": musicId = PositiveInt(value); break;
                case "--older-than-days" when action == "unplayed": olderThanDays = PositiveInt(value); break;
                case "--genre" when action == "unplayed": genre = value; break;
                case "--year-min" when action == "unplayed": yearMin = PositiveInt(value); break;
                case "--year-max" when action == "unplayed": yearMax = PositiveInt(value); break;
                case "--offset" when action is "history" or "unplayed": offset = NonNegativeInt(value); break;
                case "--limit" when action is "history" or "unplayed": limit = PositiveInt(value); break;
                default: throw Invalid();
            }
        }

        var stats = new StatsCommand(
            action,
            Range: range,
            From: from,
            To: to,
            TopN: topN,
            Year: year,
            Month: month,
            MusicId: musicId,
            OlderThanDays: olderThanDays,
            Genre: genre,
            YearMin: yearMin,
            YearMax: yearMax,
            IncludeRemote: includeRemote,
            Offset: offset,
            Limit: limit);
        var query = new Query("stats", Stats: stats);
        query.Validate();
        return (query, mode);
    }

    private static (Query, string) ParseFavorites(string[] args)
    {
        static InvalidDataException Invalid() => new("invalid_arguments");
        static int PositiveInt(string value) => int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out int n) && n > 0 ? n : throw Invalid();
        static int NonNegativeInt(string value) => int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out int n) && n >= 0 ? n : throw Invalid();
        static int[] IdList(string value)
        {
            if (string.IsNullOrWhiteSpace(value)) throw Invalid();
            string[] parts = value.Split(',');
            int[] ids = new int[parts.Length];
            for (int i = 0; i < parts.Length; i++) ids[i] = PositiveInt(parts[i]);
            return ids;
        }

        string action = args[1];
        string? search = null;
        bool? includeRemote = null;
        int? offset = null;
        int? limit = null;
        int[]? musicIds = null;
        string? outputPath = null;
        bool? overwrite = null;
        string? path = null;
        bool? apply = null;
        string mode = "auto";

        var edit = new CollectionOptions();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (int i = 2; i < args.Length; i++)
        {
            string option = args[i];
            if (!seen.Add(option)) throw Invalid();
            if (option == "--json" || edit.Parse(args, ref i)) continue;
            if (option == "--include-remote" && action == "list") { includeRemote = true; continue; }
            if (option == "--overwrite" && action == "export-m3u8") { overwrite = true; continue; }
            if (option == "--apply" && action == "import-m3u8") { apply = true; continue; }
            if (++i >= args.Length) throw Invalid();
            string value = args[i];
            switch (option)
            {
                case "--mode" when value is "offline" or "online" or "auto": mode = value; break;
                case "--search" when action == "list": search = value; break;
                case "--offset" when action == "list": offset = NonNegativeInt(value); break;
                case "--limit" when action == "list": limit = PositiveInt(value); break;
                case "--music-ids" when action is "add" or "remove" or "reorder": musicIds = IdList(value); break;
                case "--output" when action == "export-m3u8": outputPath = value; break;
                case "--path" when action == "import-m3u8": path = value; break;
                default: throw Invalid();
            }
        }

        var favorites = new FavoritesCommand(action, search, includeRemote, offset, limit, musicIds, outputPath, overwrite, path, apply);
        var query = new Query("favorites", Favorites: favorites);
        query = edit.Apply(query);
        return (query, mode);
    }

    private static (Query, string) ParseVersions(string[] args)
    {
        static InvalidDataException Invalid() => new("invalid_arguments");
        static int PositiveInt(string value) => int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out int n) && n > 0 ? n : throw Invalid();
        static int NonNegativeInt(string value) => int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out int n) && n >= 0 ? n : throw Invalid();

        string action = args[1];
        int start = 2;
        int? songId = null;
        int? musicId = null;
        int? preferredMusicId = null;
        bool? clear = null;
        int? minVersions = null;
        string? search = null;
        int? offset = null;
        int? limit = null;
        string mode = "auto";

        if (action is "get" or "set-preferred" && start < args.Length && !args[start].StartsWith("--", StringComparison.Ordinal))
            songId = PositiveInt(args[start++]);

        var edit = new CollectionOptions();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (int i = start; i < args.Length; i++)
        {
            string option = args[i];
            if (!seen.Add(option)) throw Invalid();
            if (option == "--json" || edit.Parse(args, ref i)) continue;
            if (option == "--clear" && action == "set-preferred") { clear = true; continue; }
            if (++i >= args.Length) throw Invalid();
            string value = args[i];
            switch (option)
            {
                case "--mode" when value is "offline" or "online" or "auto": mode = value; break;
                case "--song-id" when action is "get" or "set-preferred" && songId == null: songId = PositiveInt(value); break;
                case "--music-id" when action is "get" or "set-preferred": musicId = PositiveInt(value); break;
                case "--preferred-music-id" when action == "set-preferred": preferredMusicId = PositiveInt(value); break;
                case "--min-versions" when action == "list": minVersions = PositiveInt(value); break;
                case "--search" when action == "list": search = value; break;
                case "--offset" when action == "list": offset = NonNegativeInt(value); break;
                case "--limit" when action == "list": limit = PositiveInt(value); break;
                default: throw Invalid();
            }
        }

        var versions = new VersionsCommand(action, songId, musicId, preferredMusicId, clear, minVersions, search, offset, limit);
        var query = new Query("versions", Versions: versions);
        query = edit.Apply(query);
        return (query, mode);
    }

    private static async Task<(Query, string)> ParseShadersAsync(string[] args)
    {
        static InvalidDataException Invalid() => new("invalid_arguments");
        string action = args[1];
        int start = 2;
        string? shaderId = null;
        bool staticCheck = false;
        Dictionary<string, double>? paramMap = null;
        string? input = null;
        string[]? keys = null;
        string mode = "auto";

        if (action is "get" or "select" or "set-params" or "reset-params" &&
            start < args.Length && !args[start].StartsWith("--", StringComparison.Ordinal))
        {
            shaderId = args[start++];
        }

        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (int i = start; i < args.Length; i++)
        {
            string option = args[i];
            if (option != "--param" && !seen.Add(option)) throw Invalid();
            if (option == "--static" && action == "diagnostics") { staticCheck = true; continue; }
            if (option == "--json") continue;
            if (++i >= args.Length) throw Invalid();
            string value = args[i];
            switch (option)
            {
                case "--mode" when value is "offline" or "online" or "auto":
                    mode = value;
                    break;
                case "--shader-id" when action is "get" or "select" or "set-params" or "reset-params" && shaderId == null:
                    shaderId = value;
                    break;
                case "--param" when action == "set-params":
                    if (input != null) throw Invalid();
                    int eq = value.IndexOf('=');
                    if (eq <= 0 || eq == value.Length - 1) throw Invalid();
                    string pKey = value[..eq];
                    string pValText = value[(eq + 1)..];
                    if (!double.TryParse(pValText, NumberStyles.Float, CultureInfo.InvariantCulture, out double pVal) || !double.IsFinite(pVal))
                        throw Invalid();
                    paramMap ??= new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
                    if (!paramMap.TryAdd(pKey, pVal)) throw Invalid();
                    break;
                case "--input" when action == "set-params":
                    if (paramMap != null) throw Invalid();
                    input = value;
                    break;
                case "--keys" when action == "reset-params":
                    if (string.IsNullOrWhiteSpace(value)) throw Invalid();
                    keys = value.Split(',');
                    break;
                default:
                    throw Invalid();
            }
        }

        if (input != null)
        {
            using var stream = input == "-" ? Console.OpenStandardInput() : File.OpenRead(input);
            using var buffer = new MemoryStream();
            var bytes = new byte[8192];
            int count;
            while ((count = await stream.ReadAsync(bytes)) != 0)
            {
                if (buffer.Length + count > Wire.MaxBytes) throw Invalid();
                buffer.Write(bytes, 0, count);
            }
            int offsetBom = buffer.GetBuffer().AsSpan(0, (int)buffer.Length).StartsWith(Encoding.UTF8.Preamble) ? 3 : 0;
            var jsonBytes = buffer.GetBuffer().AsMemory(offsetBom, (int)buffer.Length - offsetBom);
            using var doc = JsonDocument.Parse(jsonBytes, new JsonDocumentOptions { AllowDuplicateProperties = false, MaxDepth = 8 });
            if (doc.RootElement.ValueKind != JsonValueKind.Object) throw Invalid();
            paramMap = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
            foreach (var prop in doc.RootElement.EnumerateObject())
            {
                if (prop.Value.ValueKind != JsonValueKind.Number || !prop.Value.TryGetDouble(out double d) || !double.IsFinite(d))
                    throw Invalid();
                if (!paramMap.TryAdd(prop.Name, d)) throw Invalid();
            }
        }

        var shaders = new ShadersCommand(action, shaderId, paramMap, keys, Static: staticCheck ? true : null);
        var query = new Query("shaders", Shaders: shaders);
        query.Validate();
        return (query, mode);
    }

    private static (Query, string) ParseMaintenance(string[] args)
    {
        static InvalidDataException Invalid() => new("invalid_arguments");
        static int PositiveInt(string value) => int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out int n) && n > 0 ? n : throw Invalid();
        static long PositiveLong(string value) => long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out long n) && n > 0 ? n : throw Invalid();

        string action = args[1];
        string? scope = null;
        int? folderId = null;
        int? sourceId = null;
        long? issueId = null;
        string? network = null, view = null, requestId = null, cursor = null, revision = null;
        int? limit = null;
        string? resolution = null;
        bool dryRun = false;
        string mode = "auto";

        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (int i = 2; i < args.Length; i++)
        {
            string option = args[i];
            if (!seen.Add(option)) throw Invalid();
            if (option == "--json") continue;
            if (option == "--dry-run") { dryRun = true; continue; }
            if (++i >= args.Length) throw Invalid();
            string value = args[i];
            switch (option)
            {
                case "--mode" when value is "offline" or "online" or "auto": mode = value; break;
                case "--scope" when action is "scan-trigger" or "cache-trim": scope = value; break;
                case "--folder-id" when action == "scan-trigger": folderId = PositiveInt(value); break;
                case "--source-id" when action is "scan-trigger" or "sync-status" or "sync-issues" or "sync-resolve": sourceId = PositiveInt(value); break;
                case "--request-id" when action == "scan-trigger": requestId = value; break;
                case "--network": network = value; break;
                case "--view": view = value; break;
                case "--limit": limit = PositiveInt(value); break;
                case "--cursor": cursor = value; break;
                case "--if-revision": revision = value; break;
                case "--issue-id" when action == "sync-resolve": issueId = PositiveLong(value); break;
                case "--resolution" when action == "sync-resolve": resolution = value; break;
                default: throw Invalid();
            }
        }

        var maintenance = new MaintenanceCommand(action, scope, folderId, sourceId, issueId, resolution, dryRun,
            Details: true, Network: network, View: view, Cursor: cursor, Limit: limit, Revision: revision);
        var query = new Query("maintenance", Maintenance: maintenance, RequestId: requestId);
        query.Validate();
        return (query, mode);
    }

    internal static JsonElement ParseCliSettingValue(string raw)
    {
        if (string.Equals(raw, "true", StringComparison.Ordinal)) return SettingsJson.ToElement(true);
        if (string.Equals(raw, "false", StringComparison.Ordinal)) return SettingsJson.ToElement(false);
        if (int.TryParse(raw, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out int intValue))
            return SettingsJson.ToElement(intValue);
        if (double.TryParse(raw, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out double doubleValue)
            && double.IsFinite(doubleValue))
            return SettingsJson.ToElement(doubleValue);
        return SettingsJson.ToElement(raw);
    }
}
