using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using SQLitePCL;
using static WinUIMusicPlayer.Services.Automation.BatchSql;

namespace WinUIMusicPlayer.Services.Automation;

// 两种宿主只提供短事务。命令在第一次读取和最终提交之间不持有数据库锁。
internal sealed partial class BatchEngine(Query query, Registration grant, string local)
{
    private readonly BatchCommand _command = query.Batch ?? new("apply",
        "lyric." + Wire.Digest(grant.InstanceId + "|" + query.RequestId), query.Lyric?.PlanHash, query.RequestId, Mode: "atomic");
    private readonly string _digest = Wire.Digest(JsonSerializer.Serialize(
        query.Lyric == null ? query : query with { Lyric = query.Lyric.Normalize() }, AutomationJson.Default.Query));
    private readonly List<Work> _work = [];
    private readonly List<FileStream> _sources = [];
    private readonly HashSet<string> _absent = new(StringComparer.OrdinalIgnoreCase);
    private BatchHeader? _previous;
    private BatchHeader _header = null!;
    private string? _undoHash;
    private string? _pendingTicket;
    private string RequestId => _command.RequestId ?? _digest;
    private static long Now => DateTimeOffset.UtcNow.ToUnixTimeSeconds();
    internal HashSet<int> ChangedTracks { get; } = [];
    internal HashSet<int> ChangedLyrics { get; } = [];

    private sealed class Work(int ordinal, Proposal proposal)
    {
        internal readonly int Ordinal = ordinal;
        internal readonly Proposal Proposal = proposal;
        internal TrackSnapshot? Snapshot;
        internal PlanItem? Plan;
        internal string? Serialized;
        internal string? Conflict;
        internal string? Translation;
        internal FileStream? Audio;
        internal string? CurrentFileKey;
        internal FileIntent? Original;
        internal AutomationFiles? Files;
        internal GroupEdits.Operation? Group;
        internal long? GroupOperationId;
        internal bool BaselineChanged;
    }

    private void Verify(sqlite3 db)
    {
        new LibraryReader(query, grant, _pendingTicket).CheckAccess(db);
        if (grant.Access != 2 || grant.Policy.WriteUntil <= Now) throw new UnauthorizedAccessException();
    }

    private BatchHeader? Load(sqlite3 db, string id)
    {
        var json = Scalar(db, "SELECT CASE WHEN Archived=1 THEN '{}' ELSE Header END FROM AutomationBatch WHERE BatchId=? AND InstanceId=?", id, grant.InstanceId);
        if (json == "{}") throw new InvalidDataException("history_expired");
        return json == null ? null : JsonSerializer.Deserialize(json, AutomationJson.Default.BatchHeader)
            ?? throw new InvalidDataException("storage_error");
    }

    private static void Save(sqlite3 db, BatchHeader header, BatchHeader? previous)
    {
        if (previous == null)
            RequireOne(db, "INSERT INTO AutomationBatch(BatchId,InstanceId,StateVersion,Header,UpdatedUtc) VALUES(?,?,?,?,?)",
                header.BatchId, header.InstanceId, header.Version, BatchJson.Serialize(header), Now);
        else
            RequireOne(db, "UPDATE AutomationBatch SET StateVersion=?,Header=?,UpdatedUtc=? WHERE BatchId=? AND InstanceId=? AND StateVersion=?",
                header.Version, BatchJson.Serialize(header), Now, header.BatchId, header.InstanceId, previous.Version);
    }

    private BatchResult? Receipt(sqlite3 db)
    {
        if (!_command.Writes && _command.Action != "request") return null;
        using var row = new BatchSql(db, "SELECT Digest,Result FROM AutomationReceipt WHERE InstanceId=? AND RequestId=?",
            grant.InstanceId, _command.Action == "request" ? _command.Id : RequestId);
        if (!row.Next())
        {
            if (_command.Action == "request") throw new InvalidDataException("request_not_found");
            return null;
        }
        if (_command.Action != "request" && row.Text(0) != _digest)
            throw new InvalidDataException("request_reused");
        if (row.Text(1) == "{}") throw new InvalidDataException("history_expired");
        return JsonSerializer.Deserialize(row.Text(1)!, AutomationJson.Default.BatchResult)
            ?? throw new InvalidDataException("storage_error");
    }

    private static BatchResult? ReportCleanup(sqlite3 db, BatchResult? result)
    {
        if (result?.Batch is { IncludesFiles: true, Parent: not null } batch &&
            Scalar(db, "SELECT 1 FROM AutomationFileOperation WHERE BatchId=? AND Cleaned=2", batch.BatchId) != null)
            return result with { Recovery = "cleanup_pending" };
        return result;
    }

    internal async Task<Reply> ExecuteAsync(Func<bool, Action<sqlite3>, Task> transaction, CancellationToken token,
        Func<IDisposable>? reserveFiles = null)
    {
        if (_command.Action == "request")
        {
            var existing = await CollectionReceipts.StatusAsync(transaction, grant, _command.Id, Verify, token).ConfigureAwait(false);
            if (existing != null) return existing;
        }
        BatchResult? result = null;
        IDisposable? reservation = null;
        IDisposable? mediaGate = null;
        AutomationFiles? files = null;
        bool committed = false;
        bool needsRecovery = false;
        try
        {
            if (query.Lyric != null)
            {
                if (await BeginLyricAsync(transaction, token).ConfigureAwait(false) is { } completed) return completed;
            }
            else await transaction(false, db =>
            {
                Verify(db);
                result = Receipt(db);
                if (_command.Action == "request")
                    needsRecovery = Scalar(db, "SELECT 1 FROM AutomationFileOperation WHERE InstanceId=? AND Cleaned=0", grant.InstanceId) != null;
                if (result == null)
                {
                    result = Begin(db);
                }
                result = ReportCleanup(db, result);
            }).ConfigureAwait(false);
            if (result == null)
            {
                foreach (var item in _work)
                {
                    token.ThrowIfCancellationRequested();
                    if (item.Conflict != null || _header.Parent != null && !Selected(item, null)) continue;
#if !SINCERUS_CLI
                    if (item.Plan?.Edit?.File != null && item.Snapshot != null && _command.Writes)
                        mediaGate = AudioFileWriteGate.BeginWrite(item.Snapshot.Path);
#endif
                    await PrepareAsync(item, token).ConfigureAwait(false);
                }
                // SQLite 无法锁住未创建的文件。最后一次复核紧邻提交，已读取的来源句柄保留至事务结束。
                if (_absent.Any(LibraryLocation.Exists)) throw new InvalidDataException(query.Lyric == null ? "source_changed" : "plan_changed");
                var pending = _work.SingleOrDefault(w => w.Files != null);
                if (pending?.Files is { } operation)
                {
                    files = operation;
                    reservation = reserveFiles?.Invoke();
                    // 持有同一个曲库所有权直至恢复凭据已处理，避免交接期间另一宿主把尚在执行的替换当成崩溃。
                    await transaction(true, db =>
                    {
                        token.ThrowIfCancellationRequested();
                        Verify(db);
                        if (_previous != Load(db, _command.Id)) throw new InvalidDataException("state_conflict");
                        operation.Journal(db, grant.InstanceId, _header.BatchId, pending.Ordinal, pending.Proposal.MusicId);
                    }).ConfigureAwait(false);
                    operation.MarkJournaled();
                    _pendingTicket = operation.Ticket;
                }
                await transaction(_command.Writes, db =>
                {
                    token.ThrowIfCancellationRequested();
                    Verify(db);
                    result = Receipt(db);
                    if (result != null) return;
                    if (_previous != Load(db, _command.Id)) throw new InvalidDataException("state_conflict");
                    if (_header.Expires <= Now && _command.Action != "cancel")
                        throw new InvalidDataException("plan_expired");
                    if (query.Lyric != null)
                    {
                        if (_absent.Any(LibraryLocation.Exists)) throw new InvalidDataException("plan_changed");
                        _ = AutomationPlan.ReferenceTime(grant, query.Lyric.PlanHash!, query.Lyric.PlanToken!);
                        Stage(db);
                        _header = _header with { PlanHash = _command.PlanHash!, State = "sealed" };
                        CheckAtomicLimit();
                    }
                    result = Commit(db, token);
                    if (query.Lyric != null && result.Batch?.State != "completed")
                        throw new InvalidDataException("plan_changed");
                    if (!_command.Writes) return;
                    var json = JsonSerializer.Serialize(result, AutomationJson.Default.BatchResult);
                    if (Encoding.UTF8.GetByteCount(json) > Wire.MaxBytes / 2) throw new InvalidDataException("too_large");
                    RequireOne(db, "INSERT INTO AutomationReceipt(InstanceId,RequestId,Digest,Result,BatchId) VALUES(?,?,?,?,?)",
                        grant.InstanceId, RequestId, _digest, json, _header.BatchId);
                    token.ThrowIfCancellationRequested();
                }).ConfigureAwait(false);
            }
            committed = files?.Journaled == true;
        }
        finally
        {
            files?.CloseInstalled();
            foreach (var stream in _sources) stream.Dispose();
            foreach (var item in _work) item.Audio?.Dispose();
            try
            {
                if (files?.Journaled == true)
                {
                    try
                    {
                        await transaction(true, db =>
                        {
                            files.Finish(db, grant.InstanceId);
                            result = ReportCleanup(db, result);
                        }).ConfigureAwait(false);
                    }
                    catch (Exception error)
                    {
                        if (!committed) throw new InvalidDataException("recovery_required", error);
                        // 业务与回执已经提交，清理失败不能吞掉发布或要求调用方重写。
                        needsRecovery = true;
                    }
                }
                else
                    foreach (var item in _work) item.Files?.Discard();
            }
            finally
            {
                reservation?.Dispose();
                mediaGate?.Dispose();
            }
        }
        if (query.Lyric != null) return LyricCommitted(result!, needsRecovery);
        return new("ok", Batch: needsRecovery ? result! with { Recovery = "recovery_required" } : result);
    }

    private BatchResult? Begin(sqlite3 db)
    {
        string action = _command.Action;
        if (action == "list") return ListHistory(db);
        _previous = Load(db, _command.Id);
        _header = _previous ?? (action == "stage"
            ? new BatchHeader(_command.Id, grant.InstanceId, grant.GrantRevision, grant.PolicyRevision, grant.Policy.WriteUntil,
                LyricTasks.Canonical(query.Target), Wire.Digest(JsonSerializer.Serialize(grant, AutomationJson.Default.Registration)),
                PlanVersion: 2)
            : throw new InvalidDataException("batch_not_found"));
        if (_command.Version != null && _command.Version != _header.Version)
            throw new InvalidDataException("state_conflict");
        if (action is "status" or "show") return Inspect(db);
        if (action == "cancel")
        {
            if (_header.State is "completed" or "completed_with_conflicts" or "cancelled")
                throw new InvalidDataException("invalid_state");
            return null;
        }
        bool legacyPlan = _previous != null && _header.PlanVersion < 2;
        if (legacyPlan && action is "stage" or "seal" or "apply" or "resume")
            throw new InvalidDataException("schema_upgraded");
        if (action is "undo-plan" or "undo")
        {
            if (_header.Parent != null || _header.Child != null || _header.State is "applying" or "staging" or "sealed")
                throw new InvalidDataException("invalid_state");
            if (_header.Changed == 0 || _header.Changed == _header.Restored)
                throw new InvalidDataException("already_undone");
            if (legacyPlan)
            {
                bool containsLyrics = _header.ContainsLyrics || BatchContainsLyrics(db, _header.BatchId);
                bool requestsLyricsField = _command.OnlyFields != null &&
                    _command.OnlyFields.Split(',').Any(k => k is "lyrics" or "translation");
                if (requestsLyricsField || (containsLyrics && _command.OnlyFields == null))
                    throw new InvalidDataException("schema_upgraded");
                if (_header.IncludesGrouping)
                    throw new InvalidDataException("schema_upgraded");
            }
            _undoHash = Wire.Digest(BatchJson.Serialize(_header) + SettingsHash());
            if (action == "undo" && _command.PlanHash != _undoHash) throw new InvalidDataException("plan_changed");
            // 兼容历史纯元数据撤销子批次升级为 PlanVersion=2，确保多块 undo 可继续 resume/pause/cancel。
            _header = new("undo." + _undoHash, grant.InstanceId, grant.GrantRevision, grant.PolicyRevision, grant.Policy.WriteUntil,
                _header.Target, _undoHash, "sealed", Count: _header.Next, Mode: _command.Mode, OnConflict: _command.OnConflict,
                ChunkSize: _header.IncludesFiles || _header.IncludesGrouping ? 1 : _command.ChunkSize,
                Parent: _command.Id, Bytes: _header.Bytes,
                IncludesFiles: _header.IncludesFiles, IncludesGrouping: _header.IncludesGrouping,
                OnlyMusicId: _command.OnlyMusicId, OnlyFields: _command.OnlyFields,
                PlanVersion: 2, ContainsLyrics: _header.ContainsLyrics);
            CheckAtomicLimit();
            ReadWork(db, action == "undo-plan" ? _command.Offset : 0);
        }
        else
        {
            if (_header.Grant != grant.GrantRevision || _header.Policy != grant.PolicyRevision)
                throw new InvalidDataException("grant_changed");
            switch (action)
            {
                case "stage":
                    if (_header.State != "staging" || _header.Frames != _command.Frame ||
                        _header.Target != LyricTasks.Canonical(query.Target)) throw new InvalidDataException("frame_conflict");
                    if (!grant.Policy.AllowFileWrites && query.Items!.Any(p => p.WriteFile == true))
                        throw new InvalidDataException("file_write_disabled");
                    foreach (var proposal in query.Items!)
                        _work.Add(new(_header.Count + _work.Count, proposal));
                    break;
                case "seal":
                    if (_header.State != "staging" || _header.Frames != _command.Frames ||
                        ((_header.Frames > 1 || _command.PlanHash != null) && _command.PlanHash != _header.PlanHash))
                        throw new InvalidDataException("frame_conflict");
                    return null;
                case "pause":
                    if (_header.State is not ("sealed" or "applying")) throw new InvalidDataException("invalid_state");
                    return null;
                case "apply":
                case "resume":
                    if (_command.PlanHash != _header.PlanHash) throw new InvalidDataException("plan_changed");
                    if (action == "apply" ? _header.State != "sealed" : _header.State is not ("applying" or "paused"))
                        throw new InvalidDataException("invalid_state");
                    ReadWork(db, _header.Next);
                    break;
                default: throw new InvalidDataException("invalid_arguments");
            }
        }
        var snapshots = Capture(db);
        foreach (var item in _work)
        {
            item.Snapshot = snapshots.GetValueOrDefault(item.Proposal.MusicId);
            if (_header.Parent != null && (item.Plan?.Edit?.File != null || item.Plan?.Lyrics?.Files != null || item.Plan?.Translation?.File != null))
                item.Original = AutomationFiles.Original(db, grant.InstanceId, _header.Parent, item.Ordinal, item.Proposal.MusicId);
        }
        return null;
    }

    private string SettingsHash() => FormattableString.Invariant(
        $"|{_command.Mode}|{_command.OnConflict}|{_command.ChunkSize}|{grant.GrantRevision}|{grant.PolicyRevision}|{_command.OnlyMusicId}|{_command.OnlyFields}");

    private void CheckAtomicLimit()
    {
        if (_header.Mode == "atomic" && (_header.Count > _header.ChunkSize || _header.Bytes > Wire.MaxBytes / 2))
            throw new InvalidDataException("atomic_limit");
    }

    private BatchResult Inspect(sqlite3 db)
    {
        var entries = new List<BatchEntry>();
        if (_command.Action == "show")
        {
            int limit = Math.Min(16, query.Limit);
            // 撤销只复用原提案。按实际逆序游标分页，未处理的行不能显示为正向提交成功。
            using var row = _header.Parent is { } parent
                ? new BatchSql(db, """
                    SELECT p.Ordinal,p.Payload,r.Result FROM AutomationItem p
                    LEFT JOIN AutomationItem r ON r.BatchId=? AND r.Ordinal=p.Ordinal
                    WHERE p.BatchId=? AND p.Ordinal<? ORDER BY p.Ordinal DESC LIMIT ?
                    """, _header.BatchId, parent, _header.Count - _command.Offset, limit)
                : new BatchSql(db, """
                    SELECT Ordinal,Payload,Result FROM AutomationItem WHERE BatchId=? AND Ordinal>=? ORDER BY Ordinal LIMIT ?
                    """, _header.BatchId, _command.Offset, limit);
            int bytes = 0;
            while (row.Next())
            {
                string json = row.Text(1)!;
                bytes += Encoding.UTF8.GetByteCount(json);
                if (bytes > Wire.MaxBytes / 2 && entries.Count != 0) break;
                var plan = JsonSerializer.Deserialize(json, AutomationJson.Default.PlanItem)!;
                entries.Add(new((int)row.Number(0), plan.Proposal.MusicId, row.Text(2) ?? "pending", Proposal: plan.Proposal,
                    Edit: plan.Edit?.Preview(plan.Before!, plan.Proposal)));
            }
        }
        return new(RequestId, _header, entries);
    }

    private void ReadWork(sqlite3 db, int offset)
    {
        bool reverse = _header.Parent != null;
        using var row = new BatchSql(db, reverse
            ? "SELECT Ordinal,Payload FROM AutomationItem WHERE BatchId=? AND Ordinal<? ORDER BY Ordinal DESC LIMIT ?"
            : "SELECT Ordinal,Payload FROM AutomationItem WHERE BatchId=? AND Ordinal>=? ORDER BY Ordinal LIMIT ?",
            _header.Parent ?? _header.BatchId, reverse ? _header.Count - offset : offset, _header.ChunkSize);
        int bytes = 0;
        while (row.Next())
        {
            string json = row.Text(1)!;
            bytes += Encoding.UTF8.GetByteCount(json);
            if (bytes > Wire.MaxBytes / 2 && _work.Count > 0) break;
            var plan = JsonSerializer.Deserialize(json, AutomationJson.Default.PlanItem)!;
            if (plan.Proposal.WriteFile == true && !grant.Policy.AllowFileWrites) throw new InvalidDataException("file_write_disabled");
            _work.Add(new((int)row.Number(0), plan.Proposal) { Plan = plan, Serialized = json });
        }
        if (_work.Count == 0) throw new InvalidDataException("invalid_cursor");
    }

    private Dictionary<int, TrackSnapshot> Capture(sqlite3 db)
    {
        var reader = new LibraryReader(query with { Target = _header.Target, Items = _work.Select(w => w.Proposal).ToArray(),
            Lyric = query.Lyric ?? (_work.Any(w => w.Plan?.LyricEdit != null) ? new("lyrics get") : null) },
            grant, _pendingTicket);
        reader.Capture(db, _header.Parent == null);
        return reader.Tracks.ToDictionary(s => s.Track.MusicId);
    }

    private async Task PrepareAsync(Work item, CancellationToken token)
    {
        var snapshot = item.Snapshot;
        if (snapshot == null) { item.Conflict = "target_changed"; return; }
        if (snapshot.Pending) { item.Conflict = "pending_file_write"; return; }
        var track = snapshot.Track;
        string key;
        try { item.Audio = AutomationIdentity.HoldAudio(snapshot.Path, local, out key); }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException)
        {
            item.Conflict = "target_changed";
            return;
        }
        item.CurrentFileKey = key;
        bool reverse = _header.Parent != null;
        var proposal = item.Proposal;
        // 播放器写回其他标签后，字段归属记录保存经确认的新文件基线。撤销时逐字段核对。
        bool checkFieldStamp = reverse && proposal.Fields != null;
        if (item.Plan != null && (track.SongId != item.Plan.SongId && !(reverse && item.Plan.Edit?.Group != null) ||
            !checkFieldStamp && key != item.Plan.FileKey))
        {
            item.Conflict = "target_changed";
            return;
        }
        if (proposal.Fields != null)
        {
            try
            {
                if (!reverse)
                {
                    var fresh = MetadataEdits.Prepare(snapshot, proposal, item.Audio, key, token);
                    if (item.Plan != null)
                    {
                        string? conflict = MetadataEdits.Conflict(item.Plan, snapshot);
                        if (conflict != null) throw new InvalidDataException(conflict);
                        if (item.Plan.Edit != null && BatchJson.Serialize(fresh) != BatchJson.Serialize(item.Plan))
                            throw new InvalidDataException("source_changed");
                    }
                    item.Plan ??= fresh;
                }
                if (reverse && item.Plan!.Edit is { File: null, Baseline: { } baseline })
                {
                    var disk = AudioTags.Read(item.Audio, snapshot.Path, null, token);
                    item.BaselineChanged = baseline.Tags.Any(pair => pair.Value != disk[pair.Key]);
                }
                if (item.Plan!.Edit?.File != null && _command.Action != "stage")
                    item.Files = AutomationFiles.Prepare(item.Audio, key, item.Plan, reverse, item.Original,
                        _command.Action == "undo-plan", token);
            }
            catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException)
            {
                item.Conflict = Wire.Failure(ex).Code;
                return;
            }
        }
        else if (proposal.IsLyricsProposal)
        {
            try
            {
                if (!reverse && item.Plan?.LyricEdit == null)
                {
                    LyricsPlan? built = null;
                    var resolver = new LyricTasks(local, grant, _header.Target, sources: _sources, absent: _absent,
                        captureLyrics: plan => built = plan);
                    var preview = await resolver.ResolveLyricsProposalAsync(snapshot, proposal, token).ConfigureAwait(false);
                    if (built == null) { item.Conflict = preview.State; return; }
                    if (item.Plan != null)
                    {
                        var existing = item.Plan.Lyrics!;
                        if (built.PathHash != existing.PathHash || built.Source != existing.Source ||
                            built.NormalizedLyrics != existing.NormalizedLyrics || built.Format != existing.Format ||
                            built.NormalizedTranslation != existing.NormalizedTranslation ||
                            built.NormalizedPronunciation != existing.NormalizedPronunciation ||
                            built.TranslationSource != existing.TranslationSource)
                        {
                            item.Conflict = "source_changed";
                            return;
                        }
                    }
                    item.Plan ??= new(proposal, track.SongId, key, built.TranslationSource, null, Lyrics: built);
                }
                if (item.Plan!.Lyrics?.Files is { Length: > 0 } baselines && _command.Action != "stage")
                {
                    var contents = new string[baselines.Length];
                    for (int i = 0; i < baselines.Length; i++)
                        contents[i] = baselines[i].Kind switch
                        {
                            "lrc" => item.Plan.Lyrics.NormalizedLyrics!,
                            "translated_lrc" => item.Plan.Lyrics.NormalizedTranslation ?? item.Plan.LyricEdit!.NativeTranslation!,
                            "pronunciation_lrc" => item.Plan.Lyrics.NormalizedPronunciation!,
                            _ => throw new InvalidDataException("invalid_proposal")
                        };
                    item.Files = AutomationFiles.PrepareLyrics(snapshot.Path, baselines, contents, reverse, item.Original,
                        _command.Action == "undo-plan", token, local);
                }
            }
            catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException)
            {
                item.Conflict = Wire.Failure(ex).Code;
                return;
            }
        }
        else
        {
            try
            {
                if (item.Plan?.LyricEdit is { } edit)
                {
                    if (reverse)
                    {
                        var resolved = await ResolveUndoSourceAsync(snapshot, token).ConfigureAwait(false);
                        if (resolved.Binding != item.Plan.Translation!.OriginalBindingKey)
                        {
                            item.Conflict = "source_changed";
                            return;
                        }
                    }
                    item.Translation = edit.RawTranslation;
                }
                else
                {
                    TranslationSource? source = null;
                    TranslationPlan? tPlan = null;
                    var resolver = new LyricTasks(local, grant, _header.Target, (basis, text) =>
                    {
                        source = basis;
                        item.Translation = text;
                    }, reverse, _sources, _absent, captureTranslationPlan: p => tPlan = p);
                    var preview = await resolver.ResolveAsync(snapshot, false, reverse ? null : proposal, token).ConfigureAwait(false);
                    if (source == null) { item.Conflict = preview.State; return; }
                    if (item.Plan != null)
                    {
                        var expectedSource = item.Plan.Source!;
                        bool matches = reverse
                            ? source.Language == expectedSource.Language && source.Source == expectedSource.Source &&
                              source.OwnerKind == expectedSource.OwnerKind && source.OwnerId == expectedSource.OwnerId &&
                              expectedSource.MatchesRevision(source.Revision) && source.OriginalHash == expectedSource.OriginalHash &&
                              source.SourceHash == expectedSource.SourceHash && source.SourceOrder == expectedSource.SourceOrder &&
                              source.LocatorHash == expectedSource.LocatorHash
                            : source == expectedSource;
                        if (!matches) { item.Conflict = "source_changed"; return; }
                    }
                    item.Plan ??= new(proposal, track.SongId, key, source, null, Translation: tPlan);
                }
                if (item.Plan.Translation?.File is { } tFile && _command.Action != "stage")
                {
                    item.Files = AutomationFiles.PrepareLyrics(snapshot.Path, [tFile],
                        [reverse ? "" : item.Translation!], reverse, item.Original, _command.Action == "undo-plan", token, local);
                }
            }
            catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException)
            {
                item.Conflict = Wire.Failure(ex).Code;
                return;
            }
        }
        item.Serialized ??= BatchJson.Serialize(item.Plan);
    }

    private BatchResult Commit(sqlite3 db, CancellationToken token)
    {
        var entries = new List<BatchEntry>();
        switch (_command.Action)
        {
            case "stage":
                Stage(db);
                break;
            case "seal":
                CheckDependencies(db);
                _header = _header with
                {
                    State = "sealed", Mode = _command.Mode, OnConflict = _command.OnConflict,
                    ChunkSize = _header.IncludesFiles || _header.IncludesGrouping ? 1 : _command.ChunkSize,
                    PlanHash = Wire.Digest(BatchJson.Serialize(_header) + SettingsHash())
                };
                CheckAtomicLimit();
                break;
            case "pause":
                _header = _header with { State = "paused" };
                break;
            case "cancel":
                _header = _header with { State = "cancelled" };
                break;
            default:
                entries = ExecuteBlock(db, token);
                if (_command.Action == "undo-plan") return new(RequestId, _previous!, entries, _undoHash);
                break;
        }

        if (_header.Parent != null)
        {
            var parent = Load(db, _header.Parent) ?? throw new InvalidDataException("batch_not_found");
            bool creating = _command.Action == "undo";
            if (!creating && parent.Child != _header.BatchId) throw new InvalidDataException("state_conflict");
            bool done = _header.State is "cancelled" or "completed" or "completed_with_conflicts";
            Save(db, Retain(parent with
            {
                State = parent.State == "paused" ? "cancelled" : parent.State,
                Child = done ? null : _header.BatchId, Version = parent.Version + 1,
                Restored = parent.Restored + _header.Changed - (creating ? 0 : _previous!.Changed)
            }), parent);
        }
        _header = Retain(_header with { Version = _header.Version + 1 });
        Save(db, _header, _command.Action == "undo" ? null : _previous);
        return new(RequestId, _header, entries);
    }

    private void Stage(sqlite3 db)
    {
        string hash = _header.PlanHash;
        string content = _header.ContentHash ?? "";
        int bytes = 0;
        var snapshots = Capture(db);
        foreach (var item in _work)
        {
            var conflict = Conflict(item, snapshots.GetValueOrDefault(item.Proposal.MusicId));
            if (conflict != null) throw new InvalidDataException(conflict);
            var plan = item.Plan!;
            string json = item.Serialized!;
            int size = Encoding.UTF8.GetByteCount(json);
            if (size > Wire.MaxBytes / 2) throw new InvalidDataException("too_large");
            bytes += size;
            string target = item.Proposal.Fields != null
                ? FormattableString.Invariant($"{item.Proposal.MusicId}|fields")
                : item.Proposal.IsLyricsProposal
                    ? FormattableString.Invariant($"{item.Proposal.MusicId}|lyrics")
                    : FormattableString.Invariant($"{item.Proposal.MusicId}|{plan.Source!.Language}");
            if (Execute(db, "INSERT OR IGNORE INTO AutomationItem(BatchId,Ordinal,Target,Payload) VALUES(?,?,?,?)",
                _header.BatchId, item.Ordinal, target, json) != 1) throw new InvalidDataException("duplicate_target");
            hash = Wire.Digest(hash + json);
            content = Wire.Digest(content + json);
        }
        if (!grant.Policy.AllowFileWrites && _work.Any(w => w.Proposal.WriteFile == true))
            throw new InvalidDataException("file_write_disabled");
        Charge(db, _work.Count, bytes, 0, 0);
        _header = _header with { Frames = _header.Frames + 1, Count = _header.Count + _work.Count,
            PlanHash = hash, ContentHash = content, Bytes = _header.Bytes + bytes,
            IncludesFiles = _header.IncludesFiles || _work.Any(w => w.Proposal.WriteFile == true),
            IncludesGrouping = _header.IncludesGrouping || _work.Any(w => w.Proposal.Intent == "regroup"),
            ContainsLyrics = _header.ContainsLyrics || _work.Any(w => w.Proposal.IsLyricsProposal || w.Proposal.Lines != null) };
    }

    private static bool BatchContainsLyrics(sqlite3 db, string batchId) =>
        Scalar(db, """
            SELECT 1 FROM AutomationItem WHERE BatchId=?
                AND (json_extract(Payload,'$.proposal.lyrics') IS NOT NULL
                  OR json_extract(Payload,'$.proposal.instrumental') = 1
                  OR json_extract(Payload,'$.proposal.lines') IS NOT NULL)
            LIMIT 1
            """, batchId) != null;

    // 不能让本批前一块的关系或文件变化使下一项已核准的基线失效。
    private void CheckDependencies(sqlite3 db)
    {
        var targeted = new HashSet<int>();
        var reserved = new HashSet<int>();
        var lyricsTargeted = new HashSet<int>();
        var translationTargeted = new HashSet<int>();
        var fileMutated = new HashSet<string>(StringComparer.Ordinal);
        var fileDeps = new HashSet<string>(StringComparer.Ordinal);
        using var row = new BatchSql(db, """
            SELECT json_extract(Payload,'$.proposal.musicId'),json_extract(Payload,'$.edit.group.impact.musicIds'),
                json_extract(Payload,'$.proposal.writeFile'),
                (json_extract(Payload,'$.proposal.lyrics') IS NOT NULL OR json_extract(Payload,'$.proposal.instrumental') = 1),
                json_extract(Payload,'$.proposal.lines') IS NOT NULL,
                json_extract(Payload,'$.lyrics.physicalFileKeys'),
                json_extract(Payload,'$.translation.physicalFileKeys'),
                json_extract(Payload,'$.lyrics.dependencyFileKeys'),
                json_extract(Payload,'$.translation.dependencyFileKeys')
            FROM AutomationItem WHERE BatchId=? ORDER BY Ordinal
            """, _header.BatchId);
        while (row.Next())
        {
            int id = (int)row.Number(0);
            bool isLyrics = row.Number(3) != 0;
            bool isLines = row.Number(4) != 0;
            if (reserved.Contains(id)) throw new InvalidDataException("overlapping_dependencies");
            if (isLyrics && translationTargeted.Contains(id) || isLines && lyricsTargeted.Contains(id))
                throw new InvalidDataException("overlapping_dependencies");
            if (row.Text(1) is { } members)
            {
                foreach (string member in members.Split(','))
                {
                    int number = int.Parse(member, System.Globalization.CultureInfo.InvariantCulture);
                    if (targeted.Contains(number) || !reserved.Add(number))
                        throw new InvalidDataException("overlapping_dependencies");
                }
            }
            else if (row.Number(2) != 0 && (!reserved.Add(id) || targeted.Contains(id)))
                throw new InvalidDataException("overlapping_dependencies");
            CheckFileKeys(row.Text(5), row.Text(6), isMutating: true, fileMutated, fileDeps);
            CheckFileKeys(row.Text(7), row.Text(8), isMutating: false, fileMutated, fileDeps);
            targeted.Add(id);
            if (isLyrics) lyricsTargeted.Add(id);
            if (isLines) translationTargeted.Add(id);
        }
    }

    private static void CheckFileKeys(string? a, string? b, bool isMutating,
        HashSet<string> mutated, HashSet<string> deps)
    {
        foreach (string? json in new[] { a, b })
        {
            if (string.IsNullOrEmpty(json)) continue;
            var keys = JsonSerializer.Deserialize(json, AutomationJson.Default.StringArray);
            if (keys == null) continue;
            foreach (string key in keys)
            {
                if (isMutating)
                {
                    if (deps.Contains(key) || !mutated.Add(key))
                        throw new InvalidDataException("overlapping_dependencies");
                }
                else
                {
                    if (mutated.Contains(key))
                        throw new InvalidDataException("overlapping_dependencies");
                    deps.Add(key);
                }
            }
        }
    }

    private void Charge(sqlite3 db, int entries, int bytes, int changes, int reversals)
    {
        Execute(db, "INSERT OR IGNORE INTO AutomationUsage VALUES(?,0,0,0,0)", grant.GrantRevision);
        if (Execute(db, """
            UPDATE AutomationUsage SET Entries=Entries+?,Bytes=Bytes+?,Changes=Changes+?,Reversals=Reversals+?
            WHERE GrantRevision=? AND Entries+?<=50000 AND Bytes+?<=268435456 AND Changes+?<=50000 AND Reversals+?<=50000
            """, entries, bytes, changes, reversals, grant.GrantRevision, entries, bytes, changes, reversals) != 1)
            throw new InvalidDataException("quota_exceeded");
    }

    private string? Conflict(Work item, TrackSnapshot? current)
    {
        if (item.Conflict != null) return item.Conflict;
        var previous = item.Snapshot!;
        if (current == null || current.Path != previous.Path || current.Track.SongId != previous.Track.SongId ||
            current.Track.MetadataRevision != previous.Track.MetadataRevision || current.Track.TaskId != previous.Track.TaskId)
            return "target_changed";
        if (current.Pending) return "pending_file_write";
        if (current.SharedSource) return "shared_source";
        if (current.SidecarUsers?.Others(item.Plan?.Lyrics?.Files, item.Plan?.Translation?.File) > 0)
            return query.Lyric?.Apply == true ? "plan_changed" : "shared_source";
        if (_header.Parent == null && item.Proposal.Fields != null)
            return MetadataEdits.Conflict(item.Plan!, current);
        if (item.Plan?.LyricEdit != null)
        {
            if (previous.Duration != current.Duration || previous.LyricContext != current.LyricContext ||
                !previous.TranslationRows!.SequenceEqual(current.TranslationRows!)) return "source_changed";
            if (_header.Parent != null && item.Plan.LyricEdit.Binding is { } binding &&
                !CheckRebound(current, binding, item.Plan.LyricEdit.Rebound)) return "translation_dependency";
        }
        if (item.Plan?.LyricEdit == null && item.Proposal.IsLyricsProposal && Selected(item, "lyrics") && current.HasDependentTranslation)
            return "translation_dependency";
        if (item.Proposal.Lines != null && (previous.Document != current.Document || previous.Kind != current.Kind ||
            previous.SourceKey != current.SourceKey || previous.Revision != current.Revision || previous.Version != current.Version ||
            previous.Duration != current.Duration || previous.OriginalGeneration != current.OriginalGeneration ||
            !MutationStatesMatch(previous, current)))
            return "source_changed";
        if (item.Proposal.IsLyricsProposal && (previous.Document != current.Document || previous.Kind != current.Kind ||
            previous.SourceKey != current.SourceKey || previous.Revision != current.Revision || previous.Version != current.Version ||
            previous.OriginalGeneration != current.OriginalGeneration || !MutationStatesMatch(previous, current)))
            return "source_changed";
        return null;
    }

    private static bool MutationStatesMatch(TrackSnapshot a, TrackSnapshot b)
    {
        if (a.MutationStates == null && b.MutationStates == null) return true;
        if (a.MutationStates == null || b.MutationStates == null || a.MutationStates.Count != b.MutationStates.Count) return false;
        foreach (var pair in a.MutationStates)
            if (!b.MutationStates.TryGetValue(pair.Key, out var value) || value != pair.Value) return false;
        return true;
    }

    private BatchResult ListHistory(sqlite3 db)
    {
        var headers = new List<BatchHeader>();
        using var rows = new BatchSql(db, """
            SELECT Header FROM AutomationBatch WHERE InstanceId=? AND Archived=0 ORDER BY UpdatedUtc DESC,BatchId LIMIT ? OFFSET ?
            """, grant.InstanceId, query.Limit, _command.Offset);
        while (rows.Next())
            headers.Add(JsonSerializer.Deserialize(rows.Text(0)!, AutomationJson.Default.BatchHeader)
                ?? throw new InvalidDataException("storage_error"));
        return new(RequestId, null, [], Batches: headers);
    }

    private static bool Finished(string state) => state is "cancelled" or "completed" or "completed_with_conflicts";

    private static BatchHeader Retain(BatchHeader batch) => Finished(batch.State)
        ? batch with { RetainUntil = batch.IncludesFiles && batch.Restored != batch.Changed && batch.Parent == null ? null : Now + 30 * 86400 }
        : batch;

    private void ReleaseSourceHandlesFor(string audioPath)
    {
        string lrc = LyricTasks.SidecarLrcPath(audioPath);
        string tlrc = LyricTasks.SidecarTranslatedLrcPath(audioPath);
        string plrc = LyricTasks.SidecarPronunciationLrcPath(audioPath);
        for (int i = _sources.Count - 1; i >= 0; i--)
        {
            var stream = _sources[i];
            if (string.Equals(stream.Name, lrc, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(stream.Name, tlrc, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(stream.Name, plrc, StringComparison.OrdinalIgnoreCase))
            {
                stream.Dispose();
                _sources.RemoveAt(i);
            }
        }
    }
}
