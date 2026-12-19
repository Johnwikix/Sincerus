using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using SQLitePCL;
using static WinUIMusicPlayer.Services.Automation.BatchSql;

namespace WinUIMusicPlayer.Services.Automation;

internal static class BatchApproval
{
    internal const string Excluded = "excluded:";

    internal static string Scope(BatchHeader batch, bool reverse) => reverse ?
        Wire.Digest(FormattableString.Invariant($"{batch.PlanHash}|undo|{batch.Next}|{batch.Changed}")) : batch.PlanHash;

    internal static string State(sqlite3 db, BatchHeader batch, Registration grant, bool reverse)
    {
        if (!batch.RequiresApproval) return "not_required";
        bool valid = Scalar(db, """
            SELECT 1 FROM AutomationApproval WHERE BatchId=? AND Direction=? AND InstanceId=? AND PlanHash=?
              AND GrantRevision=? AND PolicyRevision=? AND Expires>?
            """, batch.BatchId, reverse ? "undo" : "apply", grant.InstanceId, Scope(batch, reverse),
            grant.GrantRevision, grant.PolicyRevision, DateTimeOffset.UtcNow.ToUnixTimeSeconds()) != null;
        return valid ? "approved" : "required";
    }
}

internal sealed partial class BatchEngine
{
    private BatchHeader ApprovalParent(sqlite3 db) => _header.Parent == null ? _header :
        Load(db, _header.Parent) ?? throw new InvalidDataException("batch_not_found");

    private void CheckApproval(sqlite3 db)
    {
        if (!_header.RequiresApproval || _command.Action is not ("apply" or "resume" or "undo")) return;
        var batch = ApprovalParent(db);
        if (BatchApproval.State(db, batch, grant, _header.Parent != null) != "approved")
            throw new InvalidDataException("approval_required");
        foreach (var item in _work)
        {
            string? digest = Scalar(db, "SELECT ApprovedDigest FROM AutomationItem WHERE BatchId=? AND Ordinal=?",
                batch.BatchId, item.Ordinal);
            string payload = Wire.Digest(item.Serialized!);
            if (digest == BatchApproval.Excluded + payload) item.Conflict = "target_changed";
            else if (digest != payload) throw new InvalidDataException("plan_changed");
        }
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
}
