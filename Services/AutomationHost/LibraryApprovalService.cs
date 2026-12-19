using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Threading.Tasks;
using SQLite;
using SQLitePCL;
using static WinUIMusicPlayer.Services.Automation.BatchSql;

namespace WinUIMusicPlayer.Services.Automation;

internal sealed record ReviewItem(int Ordinal, PlanItem Plan, string Path, string Digest, HashSet<string>? Remaining);
internal sealed record LibraryReview(BatchHeader Batch, Registration Grant, bool Undo, bool Approved,
    List<ReviewItem> Items, long BackupBytes);

// 此入口仅编入播放器。CLI 和 MCP 只能读取审批结果，不接受批准参数或由客户端生成的凭据。
internal static class LibraryApprovalService
{
    internal static async Task<LibraryReview> ReadAsync(SQLiteAsyncConnection database, string id, bool undo)
    {
        if (string.IsNullOrWhiteSpace(id) || id.Length > 80) throw new InvalidDataException("invalid_arguments");
        LibraryReview? review = null;
        await database.RunInTransactionAsync(db => review = Read(db.Handle, database.DatabasePath, id, undo)).ConfigureAwait(false);
        return review!;
    }

    private static LibraryReview Read(sqlite3 db, string active, string id, bool undo)
    {
        Registration grant = LibraryReader.RegistrationFrom(db);
        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        if (grant.Access != 2 || grant.Policy.WriteUntil <= now || grant != AutomationIdentity.Load(AutomationIdentity.Local) ||
            grant.PhysicalKey != AutomationIdentity.Key(active) || grant.PackageFamily != AutomationIdentity.Family)
            throw new UnauthorizedAccessException();
        string? header = Scalar(db, "SELECT Header FROM AutomationBatch WHERE BatchId=? AND InstanceId=? AND Archived=0", id, grant.InstanceId);
        var batch = header == null ? null : JsonSerializer.Deserialize(header, AutomationJson.Default.BatchHeader);
        // 分块撤销期间仍允许撤回或重新批准原批次的撤销。每次 resume 会再次检查原批次授权。
        if (batch is not { RequiresApproval: true, Parent: null, Count: > 0 and <= 500 } ||
            (undo ? batch.State is not ("paused" or "cancelled" or "completed" or "completed_with_conflicts") ||
                    batch.Changed <= batch.Restored :
                batch.Child != null || batch.State is not ("sealed" or "paused" or "applying") || batch.Grant != grant.GrantRevision ||
                batch.Policy != grant.PolicyRevision || batch.Expires <= now))
            throw new InvalidDataException("invalid_state");

        string chain = "";
        long bytes = 0;
        List<ReviewItem> items = [];
        using var rows = new BatchSql(db, """
            SELECT i.Ordinal,i.Payload,m.Path,
               (SELECT group_concat(c.FieldKey) FROM AutomationChange c WHERE c.BatchId=i.BatchId AND c.Ordinal=i.Ordinal
                   AND NOT EXISTS(SELECT 1 FROM AutomationChange r WHERE r.ReversesChangeId=c.ChangeId))
            FROM AutomationItem i LEFT JOIN Music m ON m.Id=json_extract(i.Payload,'$.proposal.musicId')
            WHERE i.BatchId=? ORDER BY i.Ordinal
            """, id);
        int count = 0;
        while (rows.Next())
        {
            string payload = rows.Text(1)!;
            int ordinal = (int)rows.Number(0);
            if (ordinal != count++) throw new InvalidDataException("plan_changed");
            chain = Wire.Digest(chain + payload);
            string? remaining = rows.Text(3);
            if (undo ? remaining == null : ordinal < batch.Next) continue;
            var plan = JsonSerializer.Deserialize(payload, AutomationJson.Default.PlanItem) ?? throw new InvalidDataException("plan_changed");
            string path = rows.Text(2) ?? throw new InvalidDataException("target_changed");
            if (plan.Edit is { } edit && edit.PathHash != Wire.Digest(path)) throw new InvalidDataException("target_changed");
            items.Add(new(ordinal, plan, path, Wire.Digest(payload), undo ? new(remaining!.Split(','), StringComparer.Ordinal) : null));
            bytes = checked(bytes + (plan.Edit?.File?.Length ?? 0));
        }
        if (chain != batch.ContentHash || count != batch.Count || items.Count == 0) throw new InvalidDataException("plan_changed");
        if (undo) items.Reverse();
        return new(batch, grant, undo, BatchApproval.State(db, batch, grant, undo) == "approved", items, bytes);
    }

    internal static Task DecideAsync(SQLiteAsyncConnection database, LibraryReview seen, bool approve, bool filesConfirmed)
    {
        if (approve && seen.BackupBytes != 0 && !filesConfirmed) throw new InvalidDataException("file_consent_required");
        return database.RunInTransactionAsync(connection =>
        {
            var db = connection.Handle;
            var current = Read(db, database.DatabasePath, seen.Batch.BatchId, seen.Undo);
            if (current.Batch != seen.Batch || current.Grant != seen.Grant || current.Items.Count != seen.Items.Count ||
                current.Approved != seen.Approved) throw new InvalidDataException("plan_changed");
            for (int i = 0; i < seen.Items.Count; i++)
            {
                var item = current.Items[i];
                if (seen.Items[i].Digest != item.Digest || seen.Items[i].Path != item.Path ||
                    seen.Items[i].Ordinal != item.Ordinal) throw new InvalidDataException("plan_changed");
                if (approve)
                    RequireOne(db, "UPDATE AutomationItem SET ApprovedDigest=? WHERE BatchId=? AND Ordinal=?",
                        item.Digest, seen.Batch.BatchId, item.Ordinal);
            }
            string direction = seen.Undo ? "undo" : "apply";
            Execute(db, "DELETE FROM AutomationApproval WHERE BatchId=? AND Direction=?", seen.Batch.BatchId, direction);
            if (!approve) return;
            RequireOne(db, """
                INSERT INTO AutomationApproval(BatchId,Direction,InstanceId,PlanHash,GrantRevision,PolicyRevision,Expires,ApprovedUtc)
                VALUES(?,?,?,?,?,?,?,?)
                """, seen.Batch.BatchId, direction, seen.Grant.InstanceId, BatchApproval.Scope(seen.Batch, seen.Undo),
                seen.Grant.GrantRevision, seen.Grant.PolicyRevision, seen.Grant.Policy.WriteUntil, DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        });
    }
}
