using System;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using SQLitePCL;
using static WinUIMusicPlayer.Services.Automation.BatchSql;

namespace WinUIMusicPlayer.Services.Automation;

internal static partial class JobActions
{
    internal sealed record Work(string JobId, string Kind, Query Payload, int Generation, int Sequence, string? Cursor);

    // 每次领取仅执行一个可核对的单元。执行人持有独占文件句柄，旧管道回调还需通过代次条件。
    private static Work? Claim(sqlite3 db, AutomationContext context, JobCommand command)
    {
        var grant = context.Grant;
        string id = command.JobId!;
        var job = Get(db, context, id, claiming: true);
        if (job.State == "canceling")
        {
            RequireOne(db, "UPDATE AutomationJob SET State='canceled',Stage='stopped',Version=Version+1 WHERE JobId=? AND Version=?",
                id, job.Version);
            return null;
        }
        if (job.State is not ("queued" or "running")) return null;
        using var row = new BatchSql(db, """
            SELECT Payload,Cursor,Generation,GrantRevision,PolicyRevision,WorkerId FROM AutomationJob WHERE JobId=?
            """, id);
        if (!row.Next() || row.Text(5) != null && row.Text(5) != command.WorkerId)
            throw new InvalidDataException("state_conflict");
        if (row.Number(3) != grant.GrantRevision || row.Number(4) != grant.PolicyRevision)
        {
            RequireOne(db, "UPDATE AutomationJob SET State='paused',Stage='authorization',Version=Version+1 WHERE JobId=? AND Version=?",
                id, job.Version);
            return null;
        }
        var payload = ReadPayload(grant, id, row.Text(0)!);
        var expected = AutomationCommands.Describe(payload);
        if (!Matches(job.Kind, expected.Command) || !expected.Mutates)
            throw new InvalidDataException("state_conflict");
        AutomationCommands.Authorize(expected, grant);
        var work = new Work(id, job.Kind, payload, row.Int(2) + 1, job.CommittedPosition + 1, row.Text(1));
        RequireOne(db, """
            UPDATE AutomationJob SET State='running',Stage=?,WorkerId=?,Executor=?,Version=Version+1,
            Heartbeat=unixepoch(),LeaseUntil=unixepoch()+?,Generation=? WHERE JobId=? AND Version=?
            """, job.Kind, command.WorkerId, context.Online ? "online" : "offline", LeaseSeconds,
            work.Generation, id, job.Version);
        return work;
    }

    private static async Task<Reply> StepAsync(AutomationContext context, JobCommand command)
    {
        string path = StepPath(context.Local, command.JobId!);
        LibraryLocation.IsLocalFile(path, context.Local);
        using var executor = Acquire(path);
        var work = await context.WriteAsync(db => Claim(db, context, command)).ConfigureAwait(false);
        if (work == null) return new("ok", Jobs: new(MoreWork: false));
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(context.Token);
        var active = context.WithToken(stop.Token);
        Task watch = MonitorAsync(context, work, stop);
        try
        {
#if LIBRARY_MSIX_TEST
            if (work.Kind == "doctor" && work.Sequence == 2 && File.Exists(Path.Combine(context.Local, "job.page")))
                throw new InvalidDataException("state_conflict");
            if (work.Kind == "convert" && File.Exists(Path.Combine(context.Local, "job.pause")))
                throw new InvalidDataException("state_conflict");
            for (int i = 0; i < 600 && File.Exists(Path.Combine(context.Local, "job.wait")); i++)
            {
                if (active.Token.IsCancellationRequested && File.Exists(Path.Combine(context.Local, "job.drain")))
                {
                    File.WriteAllText(Path.Combine(context.Local, "job.draining"), "cancel");
                    while (i++ < 600 && File.Exists(Path.Combine(context.Local, "job.drain")))
                        await Task.Delay(50).ConfigureAwait(false);
                }
                active.Token.ThrowIfCancellationRequested();
                await Task.Delay(50).ConfigureAwait(false);
            }
            active.Token.ThrowIfCancellationRequested();
#endif
            if (work.Kind == "backup")
            {
                using var gate = await active.EnterMaintenanceAsync().ConfigureAwait(false);
                await ManagedBackups.RunAsync(active, work.JobId, work.Payload.Jobs!.Label,
                    (db, publish) => Commit(db, work, new(work.Sequence, "verified", work.JobId), null, publish)).ConfigureAwait(false);
                return new("ok", Jobs: new(MoreWork: false));
            }

            if (work.Kind != "doctor")
                return await ExecuteWorkAsync(context, active, work).ConfigureAwait(false);
            var page = work.Payload with
            {
                RequestId = null, Catalog = work.Payload.Catalog! with { AsJob = false, Cursor = work.Cursor }
            };
            AutomationCommands.Authorize(AutomationCommands.Describe(page), context.Grant);
            var report = await CatalogActions.ExecuteAsync(active.ForPage(page)).ConfigureAwait(false);
            if (report.Catalog is not { } result) throw new InvalidDataException(report.Code);
            bool more = await active.WriteAsync(db => Commit(db, work,
                new(work.Sequence, "checked", Doctor: result with { Cursor = null }), result.Cursor, null)).ConfigureAwait(false);
            return new("ok", Jobs: new(MoreWork: more));
        }
        catch (Exception ex) when (!context.Token.IsCancellationRequested)
        {
            string code = Wire.Failure(ex).Code;
            if (code is "owner_busy" or "not_ready") return new(code);
            string state = stop.IsCancellationRequested || code is "access_denied" or "state_conflict" or "storage_full" or "storage_error" ? "paused" : "failed";
            await context.WriteAsync(db => Execute(db, """
                UPDATE AutomationJob SET State=CASE State WHEN 'canceling' THEN 'canceled' ELSE ? END,
                    Stage='stopped',Error=?,Failed=Failed+CASE WHEN ?='failed' AND State<>'canceling' THEN 1 ELSE 0 END,
                    Version=Version+1
                WHERE JobId=? AND Generation=? AND State IN ('running','canceling')
                """, state, code, state, work.JobId, work.Generation)).ConfigureAwait(false);
            return new("ok", Jobs: new(MoreWork: false));
        }
        finally
        {
            await stop.CancelAsync().ConfigureAwait(false);
            await watch.ConfigureAwait(false);
        }
    }

    private static bool Commit(sqlite3 db, Work work, JobItem item, string? cursor, Action? publish)
    {
        string? state = Scalar(db, "SELECT State FROM AutomationJob WHERE JobId=? AND Generation=?", work.JobId, work.Generation);
        if (state is not ("running" or "canceling")) throw new InvalidDataException("state_conflict");
        bool canceled = state == "canceling";
        bool more = cursor != null && !canceled;
        if (!canceled || publish == null)
        {
            string json = JsonSerializer.Serialize(item, AutomationJson.Default.JobItem);
            RequireOne(db, """
                INSERT INTO AutomationJobItem(JobId,Sequence,SourceVersion,Fingerprint,Stage,Result) VALUES(?,?,?,?,?,?)
                """, work.JobId, work.Sequence, Wire.SupportedMain, Wire.Digest(json), item.Stage, json);
        }
        RequireOne(db, """
            UPDATE AutomationJob SET State=?,Stage=?,Completed=Completed+?,Cursor=?,Version=Version+1,
                Heartbeat=unixepoch(),LeaseUntil=unixepoch()+?
            WHERE JobId=? AND Generation=? AND State=?
            """, canceled ? "canceled" : more ? "running" : "succeeded", canceled ? "stopped" : item.Stage,
            canceled && publish != null ? 0 : 1, cursor, LeaseSeconds, work.JobId, work.Generation, state);
        if (!canceled) publish?.Invoke();
        return more;
    }
}
