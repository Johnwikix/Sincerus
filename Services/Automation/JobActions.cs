using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using SQLitePCL;
using static WinUIMusicPlayer.Services.Automation.BatchSql;

namespace WinUIMusicPlayer.Services.Automation;

internal static partial class JobActions
{
    private const int LeaseSeconds = 120;
    private const string VisibleState = """
        CASE WHEN State='canceling' AND LeaseUntil<=unixepoch() THEN 'canceled'
        WHEN State IN ('running','queued') AND LeaseUntil<=unixepoch()
        THEN 'interrupted' ELSE State END
        """;

    private const string Select = "SELECT JobId,Kind," + VisibleState + """
        ,Version,Created,Executor,Stage,Completed,Failed,Skipped,Error,State
        FROM AutomationJob WHERE InstanceId=? AND Tier<=?
        """;

    internal static async Task<Reply> ExecuteAsync(AutomationContext context)
    {
        var command = context.Query.Jobs;
        if (command?.Worker == true) return await StepAsync(context, command).ConfigureAwait(false);
        if (command?.Command == "library backups") return ManagedBackups.List(context, command);
        if (command?.Command is "jobs list" or "jobs get")
            return await context.ReadAsync(db => Read(db, context, command)).ConfigureAwait(false);

        string digest = Wire.Digest(JsonSerializer.Serialize(context.Query with { RequestId = null }, AutomationJson.Default.Query));
        bool launch = false;
        var reply = await context.WriteAsync(db =>
        {
            var grant = context.Grant;
            string request = context.Query.RequestId!;
            string action = command?.Command ?? "library doctor";
            if (CollectionReceipts.Find(db, grant, request, digest) is { } saved) return saved.Result;
            string id = command?.JobId ?? Guid.NewGuid().ToString("N");
            long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            if (action != "jobs cancel") EnsureCapacity(db, context);

            if (action is "jobs cancel" or "jobs resume")
            {
                var current = Get(db, context, id);
                if (action == "jobs cancel")
                {
                    if (current.State is not ("queued" or "running" or "canceling" or "paused" or "interrupted"))
                        throw new InvalidDataException("state_conflict");
                    RequireOne(db, """
                        UPDATE AutomationJob SET State='canceling',Version=Version+1,LeaseUntil=?
                        WHERE JobId=? AND Version=?
                        """, now + LeaseSeconds, id, current.Version);
                    launch = current.State is "paused" or "interrupted";
                }
                else
                {
                    if (!current.Resumable || command!.Version != current.Version)
                        throw new InvalidDataException("state_conflict");
                    string? resource = Scalar(db, "SELECT Resource FROM AutomationResource WHERE JobId=?", id);
                    if (resource != null) EnsureFree(db, context, resource, id);
                    string? cursor = ResumeCursor(db, grant, id);
                    RequireOne(db, """
                        UPDATE AutomationJob SET State='queued',Stage='resuming',Version=Version+1,LeaseUntil=?,
                            WorkerId=NULL,Error=NULL,GrantRevision=?,PolicyRevision=?,Cursor=?
                        WHERE JobId=? AND Version=? AND State IN ('running','queued','interrupted','paused')
                        """, now + LeaseSeconds, grant.GrantRevision, grant.PolicyRevision, cursor, id, current.Version);
                    launch = true;
                }
            }
            else
            {
                string payload = JsonSerializer.Serialize(context.Query, AutomationJson.Default.Query);
                RequireOne(db, """
                    INSERT INTO AutomationJob(JobId,InstanceId,Kind,GrantRevision,PolicyRevision,Tier,State,Version,
                        Payload,Created,LeaseUntil,Heartbeat,Stage)
                    VALUES(?,?,?,?,?,2,'queued',1,?,?,?,?,'accepted')
                    """, id, grant.InstanceId, command == null ? "doctor" : "backup", grant.GrantRevision,
                    grant.PolicyRevision, payload, now, now + LeaseSeconds, now);
                launch = true;
            }
            var accepted = new Reply("ok", Jobs: new(id, Get(db, context, id)));
            return CollectionReceipts.Save(db, grant, request, action, digest, accepted, null);
        }).ConfigureAwait(false);
        if (launch) StartWorker(reply.Jobs!.JobId!);
        return reply;
    }

    private static string? ResumeCursor(sqlite3 db, Registration grant, string id)
    {
        using var row = new BatchSql(db, """
            SELECT Payload,Cursor,GrantRevision,PolicyRevision FROM AutomationJob WHERE JobId=? AND InstanceId=?
            """, id, grant.InstanceId);
        if (!row.Next()) throw new InvalidDataException("not_found");
        var query = ReadPayload(grant, id, row.Text(0)!);
        AutomationCommands.Authorize(AutomationCommands.Describe(query), grant);
        if (row.Text(1) is not { } cursor) return null;
        // 体检只记录已检查到的固定记录位置。校验旧凭据并绑定新授权，不放宽普通客户端游标。
        if (query.Catalog is not { AsJob: true, Command: "library doctor" } doctor)
            throw new InvalidDataException("state_conflict");
        var previous = grant with { GrantRevision = row.Number(2), PolicyRevision = row.Number(3) };
        string scope = JsonSerializer.Serialize(doctor with { AsJob = false, Cursor = null }, AutomationJson.Default.CatalogCommand);
        string position = AutomationCursor.Decode(previous, scope, cursor);
        return AutomationCursor.Encode(grant, scope, position);
    }

    private static void StartWorker(string id)
    {
        // 包内固定程序，参数只含本地生成的任务标识。子进程不读取调用方 stdin 或 MCP 管道。
        try
        {
            using var worker = AutomationProcess.StartTask(id, worker: true);
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or IOException or InvalidOperationException)
        {
            // 接受事务已提交。过期租约显示为 interrupted，允许按版本恢复。
        }
    }

    private static string StepPath(string local, string id)
    {
        if (!JobCommand.ValidId(id)) throw new InvalidDataException("storage_error");
        return Path.Combine(local, "LibraryAutomation", id + ".step");
    }

    // 每一步由实际执行进程持有 DeleteOnClose，确保 CLI 退出、租约过期或授权失效
    // 都不会在原生 I/O 尚未返回时允许恢复或将任务显示为已取消。
    private static bool HasExecutor(string local, string id) => LibraryLocation.Exists(StepPath(local, id));

    private static void EnsureCapacity(sqlite3 db, AutomationContext context)
    {
        using var row = new BatchSql(db, """
            SELECT JobId,LeaseUntil>unixepoch() FROM AutomationJob
            WHERE InstanceId=? AND State IN ('queued','running','canceling')
            """, context.Grant.InstanceId);
        int count = 0;
        while (row.Next(context.Token))
            if ((row.Int(1) != 0 || HasExecutor(context.Local, row.Text(0)!)) && ++count >= 8)
                throw new InvalidDataException("owner_busy");
    }

    private static JobSummary Summary(BatchSql row, string local, bool claiming = false)
    {
        string state = row.Text(2)!;
        string stored = row.Text(11)!;
        if (!claiming && state != stored && HasExecutor(local, row.Text(0)!)) state = stored;
        return new(row.Text(0)!, row.Text(1)!, state, row.Int(3), DateTimeOffset.FromUnixTimeSeconds(row.Number(4)),
            row.Text(5), row.Text(6)!, row.Int(7), row.Int(8), row.Int(9), row.Int(7) + row.Int(8) + row.Int(9),
            state is "paused" or "interrupted", row.Text(10));
    }

    private static JobSummary Get(sqlite3 db, AutomationContext context, string id, bool claiming = false)
    {
        var grant = context.Grant;
        using var row = new BatchSql(db, Select + " AND JobId=?", grant.InstanceId, AutomationCommands.EffectiveTier(grant), id);
        return row.Next() ? Summary(row, context.Local, claiming) : throw new InvalidDataException("not_found");
    }

    private static Reply Read(sqlite3 db, AutomationContext context, JobCommand command)
    {
        var grant = context.Grant;
        string scope = $"jobs.{command.JobId}|{command.Kind}|{command.State}";
        string? after = command.Cursor == null ? null : AutomationCursor.Decode(grant, scope, command.Cursor);
        int limit = command.Limit ?? 50;
        string? cursor = null;
        if (command.JobId is { } id)
        {
            var job = Get(db, context, id);
            int sequence = after == null ? 0 : int.Parse(after, CultureInfo.InvariantCulture);
            List<JobItem> items = [];
            using var rows = new BatchSql(db, """
                SELECT Result FROM AutomationJobItem WHERE JobId=? AND Sequence>? ORDER BY Sequence LIMIT ?
                """, id, sequence, limit + 1);
            int size = 0;
            while (rows.Next(context.Token))
            {
                string item = rows.Text(0)!;
                size += Encoding.UTF8.GetByteCount(item);
                if (items.Count == limit || size > Wire.MaxBytes - 8192)
                {
                    if (items.Count == 0) throw new InvalidDataException("too_large");
                    cursor = AutomationCursor.Encode(grant, scope, items[^1].Sequence.ToString(CultureInfo.InvariantCulture));
                    break;
                }
                items.Add(JsonSerializer.Deserialize(item, AutomationJson.Default.JobItem)!);
            }
            return new("ok", Jobs: new(id, job, Items: items, Cursor: cursor));
        }
        List<JobSummary> entries = [];
        long time = after == null ? long.MaxValue : long.Parse(after.AsSpan(0, after.IndexOf('|')), CultureInfo.InvariantCulture);
        using var jobs = new BatchSql(db, Select +
            " AND (? IS NULL OR Kind=?) AND (? IS NULL OR State=? OR (" + VisibleState + ")=?)" +
            " AND (Created,JobId)<(?,?) ORDER BY Created DESC,JobId DESC",
            grant.InstanceId, AutomationCommands.EffectiveTier(grant), command.Kind, command.Kind,
            command.State, command.State, command.State, time, after == null ? "" : after[(after.IndexOf('|') + 1)..]);
        while (jobs.Next(context.Token))
        {
            var entry = Summary(jobs, context.Local);
            if (command.State != null && entry.State != command.State) continue;
            if (entries.Count == limit)
            {
                var last = entries[^1];
                cursor = AutomationCursor.Encode(grant, scope, FormattableString.Invariant($"{last.CreatedAt.ToUnixTimeSeconds()}|{last.JobId}"));
                break;
            }
            entries.Add(entry);
        }
        return new("ok", Jobs: new(Entries: entries, Cursor: cursor));
    }
}
