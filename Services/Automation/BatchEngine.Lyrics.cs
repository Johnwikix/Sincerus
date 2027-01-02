using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using SQLitePCL;

namespace WinUIMusicPlayer.Services.Automation;

internal sealed partial class BatchEngine
{
    private Reply LyricCommitted(BatchResult result, bool recovery = false) => new("ok",
        Batch: recovery ? result with { Recovery = "recovery_required" } : result,
        RequestId: result.RequestId, ReceiptState: "committed", Publication: "next_start",
        Lyric: new("applied", query.Lyric!.MusicId, BatchId: result.Batch!.BatchId));

    private void VerifyLyric(sqlite3 db)
    {
        new LibraryReader(query, grant).CheckAccess(db);
        AutomationCommands.Authorize(AutomationCommands.Describe(query), grant);
    }

    private Task<ResolvedLyric> ResolveUndoSourceAsync(TrackSnapshot snapshot, CancellationToken token) =>
        new LyricTasks(local, grant, _header.Target, sources: _sources, absent: _absent)
            .ResolveDocumentAsync(snapshot, new("lyrics get", snapshot.Track.MusicId), token);

    private static bool CheckRebound(TrackSnapshot track, string binding, TranslationRowSnapshot[]? rebound)
    {
        var current = track.TranslationRows!.Where(row => row.OriginalBindingKey == binding);
        return current.SequenceEqual(rebound ?? []);
    }

    private async Task<Reply?> BeginLyricAsync(Func<bool, Action<sqlite3>, Task> transaction, CancellationToken token)
    {
        var command = query.Lyric!;
        string language = LyricTasks.Canonical(command.Target ?? grant.Policy.CacheLanguage);
        if (language.Length == 0) language = "简体中文";
        var reader = new LibraryReader(query with { Cursor = command.Cursor, Lyric = command with { Cursor = null } }, grant);
        BatchResult? receipt = null;
        CollectionReceipts.Saved? output = null;
        await transaction(false, db => LibraryCompact.WithProgressHandler(db, token, () =>
        {
            VerifyLyric(db);
            if (command.Apply) receipt = Receipt(db);
            if (command.Output != null && query.RequestId != null)
                output = CollectionReceipts.Find(db, grant, query.RequestId, _digest);
            if (receipt == null && output == null) reader.Capture(db);
        })).ConfigureAwait(false);
        if (receipt != null) return LyricCommitted(receipt);
        if (output != null)
            return await CollectionReceipts.ResolveAsync(output, transaction, grant, VerifyLyric, token).ConfigureAwait(false);

        // 一页一次读取原文和关联记录，逐项释放文件句柄。提交时保留指定版本的来源至最终复核。
        var tasks = new LyricTasks(local, grant, language,
            sources: command.Scan ? null : _sources, absent: command.Scan ? null : _absent);
        Reply reply;
        if (command.Scan)
        {
            List<LyricMismatch> items = [];
            foreach (var track in reader.Tracks)
            {
                token.ThrowIfCancellationRequested();
                var resolved = await tasks.ResolveDocumentAsync(track, command, token).ConfigureAwait(false);
                if (tasks.Mismatch(resolved, token) is { } mismatch) items.Add(mismatch);
            }
            reply = new("ok", Lyric: new("checked", Items: items.ToArray(), Cursor: reader.NextCursor));
        }
        else
        {
            var track = reader.Tracks.SingleOrDefault() ?? throw new InvalidDataException(command.Apply ? "plan_changed" : "not_found");
            var resolved = await tasks.ResolveDocumentAsync(track, command, token).ConfigureAwait(false);
            if (command.Edit)
            {
                if (command.Apply) _ = AutomationPlan.ReferenceTime(grant, command.PlanHash!, command.PlanToken!);
                var preview = await tasks.PlanAsync(resolved, command, token).ConfigureAwait(false);
                if (command.Apply)
                {
                    if (preview.Plan == null) throw new InvalidDataException("plan_changed");
                    AutomationPlan.Check(grant, command.Command, preview.Digest!, command.PlanHash, command.PlanToken);
                    _header = new(_command.Id, grant.InstanceId, grant.GrantRevision, grant.PolicyRevision,
                        grant.Policy.WriteUntil, language, _command.PlanHash!, Mode: "atomic", ChunkSize: 1, PlanVersion: 3);
                    _work.Add(new(0, preview.Plan.Proposal) { Snapshot = track, Plan = preview.Plan });
                    return null;
                }
                var proof = preview.Plan == null ? null : AutomationPlan.Create(grant, command.Command, preview.Digest!);
                reply = new("ok", Lyric: preview.Result with
                {
                    PlanHash = proof?.PlanHash, PlanToken = proof?.PlanToken, ExpiresAt = proof?.ExpiresAt
                }, DryRun: true);
            }
            else
            {
                var result = tasks.Inspect(resolved, command, token);
                if (command.Output != null && result.Outputs != null)
                    return await ExportLyricAsync(transaction, track, result, token).ConfigureAwait(false);
                reply = new("ok", Lyric: result);
            }
        }
        await transaction(false, VerifyLyric).ConfigureAwait(false);
        return reply;
    }
}
