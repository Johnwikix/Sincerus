using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Threading.Tasks;
using SQLite;
using SQLitePCL;
using static WinUIMusicPlayer.Services.Automation.BatchSql;

namespace WinUIMusicPlayer.Services.Automation;

public sealed record ReviewableBatchItem(string BatchId, bool Undo, int Count, bool Approved, bool IncludesFiles)
{
    public string DisplayText
    {
        get
        {
            string dir = Utils.ToolUtils.GetString(Undo ? "LibraryReviewUndoTag" : "LibraryReviewApplyTag");
            string status = Approved ? " · " + Utils.ToolUtils.GetString("LibraryReviewApprovedTag") : "";
            return $"{BatchId} ({Count} · {dir}{status})";
        }
    }
}

internal sealed record ReviewItem(int Ordinal, PlanItem Plan, string? Path, string Digest, HashSet<string>? Remaining,
    GroupRestore? RestoreGroup);
internal sealed record LibraryReview(BatchHeader Batch, Registration Grant, bool Undo, bool Approved,
    List<ReviewItem> Items, long BackupBytes);

// 此入口仅编入播放器。CLI 和 MCP 只能读取审批结果，不接受批准参数或由客户端生成的凭据。
internal static class LibraryApprovalService
{
    internal static async Task<List<ReviewableBatchItem>> ListReviewableAsync(SQLiteAsyncConnection database)
    {
        List<ReviewableBatchItem> result = [];
        await database.RunInTransactionAsync(db => result = ListReviewable(db.Handle, database.DatabasePath)).ConfigureAwait(false);
        return result;
    }

    private static List<ReviewableBatchItem> ListReviewable(sqlite3 db, string active)
    {
        Registration grant = LibraryReader.RegistrationFrom(db);
        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        if (grant.Access != 2 || grant.Policy.WriteUntil <= now || grant != AutomationIdentity.Load(AutomationIdentity.Local) ||
            grant.PhysicalKey != AutomationIdentity.Key(active) || grant.PackageFamily != AutomationIdentity.Family)
            return [];

        List<ReviewableBatchItem> items = [];
        using var rows = new BatchSql(db, """
            SELECT Header FROM AutomationBatch WHERE InstanceId=? AND Archived=0 ORDER BY UpdatedUtc DESC, BatchId LIMIT 100
            """, grant.InstanceId);
        while (rows.Next())
        {
            var batch = JsonSerializer.Deserialize(rows.Text(0)!, AutomationJson.Default.BatchHeader);
            if (batch is not { RequiresApproval: true, Parent: null, Count: > 0 and <= 500 }) continue;
            if (batch.IncludesFiles && !grant.Policy.AllowFileWrites) continue;
            bool canApply = batch.Child == null && batch.State is "sealed" or "paused" or "applying" &&
                batch.Grant == grant.GrantRevision && batch.Policy == grant.PolicyRevision && batch.Expires > now;
            if (canApply)
            {
                bool approved = BatchApproval.State(db, batch, grant, false) == "approved";
                items.Add(new(batch.BatchId, false, batch.Count - batch.Next, approved, batch.IncludesFiles));
            }
            bool canUndo = batch.State is "paused" or "cancelled" or "completed" or "completed_with_conflicts" &&
                batch.Changed > batch.Restored;
            if (canUndo)
            {
                bool approved = BatchApproval.State(db, batch, grant, true) == "approved";
                items.Add(new(batch.BatchId, true, batch.Changed - batch.Restored, approved, batch.IncludesFiles));
            }
        }
        return items;
    }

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
            (batch.IncludesFiles && !grant.Policy.AllowFileWrites) ||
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
                   AND NOT EXISTS(SELECT 1 FROM AutomationChange r WHERE r.ReversesChangeId=c.ChangeId)),
               g.Destination,g.CreatedSong,g.CreatedOverride
            FROM AutomationItem i LEFT JOIN Music m ON m.Id=json_extract(i.Payload,'$.proposal.musicId')
                AND COALESCE(m.SourceId,0)=0 AND COALESCE(m.CueTrackNo,0)=0 AND COALESCE(m.IsMissing,0)=0
                AND COALESCE(m.IsDetached,0)=0 AND COALESCE(m.IsCueContainer,0)=0
            LEFT JOIN AutomationGroupOperation g ON g.BatchId=i.BatchId AND g.Ordinal=i.Ordinal
                AND g.MusicId=m.Id AND g.Reversed=0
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
            string? path = rows.Text(2);
            if (string.IsNullOrWhiteSpace(path) || plan.Edit is { } edit && edit.PathHash != Wire.Digest(path) ||
                plan.Lyrics is { } lp && lp.PathHash != Wire.Digest(path) ||
                plan.Translation is { } tp && tp.PathHash != Wire.Digest(path)) path = null;
            GroupRestore? restore = null;
            if (undo && plan.Edit?.Group is { } group)
            {
                if (rows.Number(4) <= 0) path = null;
                else restore = new((int)rows.Number(4), group.Impact.SourceSongId, rows.Number(5) != 0, rows.Number(6) != 0);
            }
            // 不批准当前无法审阅的目标，之后即使恢复了原路径也必须重新审批。
            string digest = Wire.Digest(payload);
            if (path == null) digest = BatchApproval.Excluded + digest;
            else
            {
                bytes = checked(bytes + (plan.Edit?.File?.Length ?? 0));
                if (plan.Lyrics?.Files is { } lyricsFiles)
                    foreach (var f in lyricsFiles) bytes = checked(bytes + f.BackupBytes);
                if (plan.Translation?.File is { } tFile) bytes = checked(bytes + tFile.BackupBytes);
            }
            items.Add(new(ordinal, plan, path, digest, undo ? new(remaining!.Split(','), StringComparer.Ordinal) : null, restore));
        }
        if (chain != batch.ContentHash || count != batch.Count || items.Count == 0) throw new InvalidDataException("plan_changed");
        if (undo) items.Reverse();
        return new(batch, grant, undo, BatchApproval.State(db, batch, grant, undo) == "approved", items, bytes);
    }

    internal static Task DecideAsync(SQLiteAsyncConnection database, LibraryReview seen, bool approve, bool filesConfirmed)
    {
        if (approve && !seen.Items.Exists(item => item.Path != null)) throw new InvalidDataException("target_changed");
        if (approve && seen.BackupBytes != 0 && !filesConfirmed) throw new InvalidDataException("file_consent_required");
        return database.RunInTransactionAsync(connection =>
        {
            var db = connection.Handle;
            string direction = seen.Undo ? "undo" : "apply";
            if (!approve)
            {
                // 撤回仅受签批范围约束。播放器继续提交、移除曲目或文件丢失都不应阻止收回已有权限。
                if (!seen.Approved || LibraryReader.RegistrationFrom(db) != seen.Grant ||
                    AutomationIdentity.Key(database.DatabasePath) != seen.Grant.PhysicalKey)
                    throw new InvalidDataException("plan_changed");
                RequireOne(db, """
                    DELETE FROM AutomationApproval WHERE BatchId=? AND Direction=? AND InstanceId=? AND
                        PlanHash=? AND GrantRevision=? AND PolicyRevision=?
                    """, seen.Batch.BatchId, direction, seen.Grant.InstanceId, BatchApproval.Scope(seen.Batch, seen.Undo),
                    seen.Grant.GrantRevision, seen.Grant.PolicyRevision);
                return;
            }
            var current = Read(db, database.DatabasePath, seen.Batch.BatchId, seen.Undo);
            if (current.Batch != seen.Batch || current.Grant != seen.Grant || current.Items.Count != seen.Items.Count ||
                current.Approved != seen.Approved) throw new InvalidDataException("plan_changed");
            for (int i = 0; i < seen.Items.Count; i++)
            {
                var item = current.Items[i];
                if (seen.Items[i].Digest != item.Digest || seen.Items[i].Path != item.Path ||
                    seen.Items[i].RestoreGroup != item.RestoreGroup || seen.Items[i].Ordinal != item.Ordinal) throw new InvalidDataException("plan_changed");
                RequireOne(db, "UPDATE AutomationItem SET ApprovedDigest=? WHERE BatchId=? AND Ordinal=?",
                    item.Digest, seen.Batch.BatchId, item.Ordinal);
            }
            Execute(db, "DELETE FROM AutomationApproval WHERE BatchId=? AND Direction=?", seen.Batch.BatchId, direction);
            RequireOne(db, """
                INSERT INTO AutomationApproval(BatchId,Direction,InstanceId,PlanHash,GrantRevision,PolicyRevision,Expires,ApprovedUtc)
                VALUES(?,?,?,?,?,?,?,?)
                """, seen.Batch.BatchId, direction, seen.Grant.InstanceId, BatchApproval.Scope(seen.Batch, seen.Undo),
                seen.Grant.GrantRevision, seen.Grant.PolicyRevision, seen.Grant.Policy.WriteUntil, DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        });
    }
}
