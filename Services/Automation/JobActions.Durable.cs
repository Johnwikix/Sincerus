using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using SQLitePCL;
using static WinUIMusicPlayer.Services.Automation.BatchSql;

namespace WinUIMusicPlayer.Services.Automation;

internal sealed record JobPlan(string Fingerprint, string Payload);
internal sealed record JobOutcome(string Stage, JsonElement? Data = null, string? Error = null, bool Skipped = false,
    bool Pause = false, bool NeedsReview = false);

internal sealed class JobLease(AutomationContext context, JobActions.Work work, JobPlan plan, string stage, string? proof)
{
    internal string JobId => work.JobId;
    internal string Kind => work.Kind;
    internal Query Payload => work.Payload;
    internal int Sequence => work.Sequence;
    internal JobPlan Plan => plan;
    internal string Stage { get; private set; } = stage;
    internal string? Proof { get; private set; } = proof;

    internal async Task UpdateAsync(string stage, string? proof = null, Action<sqlite3>? commit = null)
    {
        if (stage is not ("planned" or "prepared" or "publishing" or "verified" or "recorded"))
            throw new InvalidDataException("invalid_arguments");
        string? encoded = proof == null ? null : AutomationCursor.WorkData(context.Grant, $"{JobId}.{Sequence}.proof", proof, true);
        await context.WriteAsync(db =>
        {
            JobActions.ValidateLease(db, work, context.Grant);
            var item = new JobItem(Sequence, stage);
            RequireOne(db, "UPDATE AutomationJobItem SET Stage=?,Result=? WHERE JobId=? AND Sequence=? AND Stage=?",
                stage, JsonSerializer.Serialize(item, AutomationJson.Default.JobItem), JobId, Sequence, Stage);
            if (encoded != null)
                RequireOne(db, "UPDATE AutomationWork SET Proof=? WHERE JobId=? AND Sequence=?", encoded, JobId, Sequence);
            RequireOne(db, "UPDATE AutomationJob SET Stage=?,Version=Version+1 WHERE JobId=? AND Generation=?",
                stage, JobId, work.Generation);
            context.Token.ThrowIfCancellationRequested();
            commit?.Invoke(db);
            return true;
        }).ConfigureAwait(false);
        Stage = stage;
        Proof = proof ?? Proof;
    }
}

internal static partial class JobActions
{
    private static bool Matches(string kind, string command) => (kind, command) switch
    {
        ("backup", "library backup") or ("doctor", "library doctor") or ("convert", "convert") or
        ("devices-scan", "devices scan") or ("devices-sync", "devices sync") or
        ("scan-local" or "scan-remote", "maintenance scan-trigger") or ("analysis-retry", "analysis retry") => true,
        _ => false
    };

    private static Query ReadPayload(Registration grant, string id, string value)
    {
        string json = value.StartsWith("v1.", StringComparison.Ordinal)
            ? AutomationCursor.WorkData(grant, id, value[3..], false) : value;
        return JsonSerializer.Deserialize(json, AutomationJson.Default.Query) ?? throw new InvalidDataException("state_conflict");
    }

    internal static string Digest(Query query) => query.Discovery?.Command == "analysis retry"
        ? Wire.Digest("analysis retry")
        : Wire.Digest(JsonSerializer.Serialize(query with { RequestId = null }, AutomationJson.Default.Query));

    internal static Task<Reply?> ReceiptAsync(AutomationContext context)
    {
        if (context.Query.RequestId is not { } id) return Task.FromResult<Reply?>(null);
        return context.ReadAsync(db => CollectionReceipts.Find(db, context.Grant, id, Digest(context.Query))?.Result);
    }

    private static void EnsureFree(sqlite3 db, Registration grant, string target, string id)
    {
        if (Scalar(db, """
            SELECT 1 FROM AutomationJob j JOIN AutomationResource r ON r.JobId=j.JobId
            WHERE j.InstanceId=? AND r.Resource=? AND j.JobId<>?
              AND j.State IN ('queued','running','canceling') AND j.LeaseUntil>unixepoch() LIMIT 1
            """, grant.InstanceId, target, id) != null) throw new InvalidDataException("owner_busy");
    }

    internal static async Task<Reply> AcceptAsync(AutomationContext context, string kind, string resource,
        IReadOnlyList<JobPlan> plans, Action<sqlite3, string>? check = null, Func<Reply, Reply>? decorate = null)
    {
        if (plans.Count is < 1 or > 10_000 || string.IsNullOrWhiteSpace(resource)) throw new InvalidDataException("invalid_arguments");
        var query = context.Query;
        var action = AutomationCommands.Describe(query);
        if (!Matches(kind, action.Command) || !action.Mutates) throw new InvalidDataException("invalid_arguments");
        string request = query.RequestId ?? Guid.NewGuid().ToString("N");
        string digest = Digest(query);
        string id = Guid.NewGuid().ToString("N");
        var grant = context.Grant;
        string payload = "v1." + AutomationCursor.WorkData(grant, id,
            JsonSerializer.Serialize(query, AutomationJson.Default.Query), true);
        string target = Wire.Digest(resource);
        var prepared = new (string Plan, string Result)[plans.Count];
        long bytes = 0;
        // Do not hold a database lock while encrypting the potentially large item plans.
        for (int i = 0; i < plans.Count; i++)
        {
            context.Token.ThrowIfCancellationRequested();
            string plan = JsonSerializer.Serialize(plans[i], AutomationJson.Default.JobPlan);
            int length = Encoding.UTF8.GetByteCount(plan);
            bytes += length;
            if (length > 256 * 1024 || bytes > 24 * 1024 * 1024) throw new InvalidDataException("too_large");
            prepared[i] = (AutomationCursor.WorkData(grant, $"{id}.{i + 1}.plan", plan, true),
                JsonSerializer.Serialize(new JobItem(i + 1, "planned"), AutomationJson.Default.JobItem));
        }

        bool launch = false;
        var reply = await context.WriteAsync(db =>
        {
            if (CollectionReceipts.Find(db, grant, request, digest) is { } saved) return saved.Result;
            EnsureFree(db, grant, target, id);
            if (Scalar(db, """
                SELECT 1 FROM AutomationJob WHERE InstanceId=? AND State IN ('queued','running','canceling')
                  AND LeaseUntil>unixepoch() LIMIT 1 OFFSET 7
                """, grant.InstanceId) != null) throw new InvalidDataException("owner_busy");
            check?.Invoke(db, id);
            RequireOne(db, """
                INSERT INTO AutomationJob(JobId,InstanceId,Kind,GrantRevision,PolicyRevision,Tier,State,Version,
                    Payload,Created,LeaseUntil,Heartbeat,Stage)
                VALUES(?,?,?,?,?,?,'queued',1,?,unixepoch(),unixepoch()+?,unixepoch(),'planned')
                """, id, grant.InstanceId, kind, grant.GrantRevision, grant.PolicyRevision, action.MinTier, payload, LeaseSeconds);
            RequireOne(db, "INSERT INTO AutomationResource(JobId,Resource,Total,Version) VALUES(?,?,?,1)", id, target, plans.Count);
            for (int i = 0; i < plans.Count; i++)
            {
                context.Token.ThrowIfCancellationRequested();
                RequireOne(db, "INSERT INTO AutomationWork(JobId,Sequence,Plan) VALUES(?,?,?)", id, i + 1, prepared[i].Plan);
                RequireOne(db, """
                    INSERT INTO AutomationJobItem(JobId,Sequence,SourceVersion,Fingerprint,Stage,Result)
                    VALUES(?,?,?,?,'planned',?)
                    """, id, i + 1, Wire.SupportedMain, plans[i].Fingerprint, prepared[i].Result);
            }
            launch = true;
            var result = new Reply("ok", Jobs: new(id, Get(db, grant, id)));
            return CollectionReceipts.Save(db, grant, request, action.Command, digest, decorate?.Invoke(result) ?? result, null);
        }).ConfigureAwait(false);
        if (launch) StartWorker(id);
        return reply;
    }

    internal static void ValidateLease(sqlite3 db, Work work, Registration grant)
    {
        AutomationCommands.Authorize(AutomationCommands.Describe(work.Payload), grant);
        RequireOne(db, """
            UPDATE AutomationJob SET Heartbeat=unixepoch(),LeaseUntil=unixepoch()+?
            WHERE JobId=? AND Generation=? AND InstanceId=? AND GrantRevision=? AND PolicyRevision=? AND State='running'
            """, LeaseSeconds, work.JobId, work.Generation, grant.InstanceId, grant.GrantRevision, grant.PolicyRevision);
    }

    private static async Task<Reply> ExecuteWorkAsync(AutomationContext context, Work work)
    {
        var grant = context.Grant;
        string id = work.JobId;
        int n = work.Sequence;
        var row = await context.ReadAsync(db =>
        {
            using var item = new BatchSql(db, """
                SELECT r.Resource,r.Total,i.Stage,w.Plan,w.Proof,i.Fingerprint
                FROM AutomationJobItem i JOIN AutomationWork w USING(JobId,Sequence)
                JOIN AutomationResource r ON r.JobId=i.JobId
                WHERE i.JobId=? AND i.Sequence=? AND r.Version=1 AND i.SourceVersion=?
                """, id, n, Wire.SupportedMain);
            if (!item.Next()) throw new InvalidDataException("state_conflict");
            return (Resource: item.Text(0)!, Total: item.Int(1), Stage: item.Text(2)!, Plan: item.Text(3)!,
                Proof: item.Text(4), Fingerprint: item.Text(5));
        }).ConfigureAwait(false);

        string guard = Path.Combine(context.Local, "LibraryAutomation", Wire.Digest(row.Resource) + ".resource");
        LibraryLocation.IsLocalFile(guard, context.Local);
        using var exclusive = Acquire(guard);
        var plan = JsonSerializer.Deserialize(AutomationCursor.WorkData(grant, $"{id}.{n}.plan", row.Plan, false),
            AutomationJson.Default.JobPlan);
        if (plan == null || plan.Fingerprint != row.Fingerprint) throw new InvalidDataException("state_conflict");
        string? proof = row.Proof == null ? null : AutomationCursor.WorkData(grant, $"{id}.{n}.proof", row.Proof, false);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(context.Token);
        var active = context.WithToken(stop.Token);
        var lease = new JobLease(active, work, plan, row.Stage, proof);
        Task watch = MonitorAsync(context, work, stop);
        JobOutcome outcome;
        try
        {
            await context.WriteAsync(db => { ValidateLease(db, work, grant); return true; }).ConfigureAwait(false);
            if (work.Payload.Transfer != null)
                outcome = await TransferActions.StepAsync(active, lease).ConfigureAwait(false);
            else
            {
#if SINCERUS_CLI
                throw new InvalidDataException("not_ready");
#else
                outcome = work.Kind == "scan-remote" && plan.Fingerprint.StartsWith("remote.", StringComparison.Ordinal)
                    ? await RemoteAutomation.StepAsync(active, lease).ConfigureAwait(false)
                    : await ScanActions.StepAsync(active, lease).ConfigureAwait(false);
#endif
            }
        }
        catch (Exception ex) when (!context.Token.IsCancellationRequested)
        {
            string code = Wire.Failure(ex).Code;
            if (code is "owner_busy" or "not_ready") throw;
            outcome = new(lease.Stage, Error: code, Pause: true);
        }
        finally
        {
            await stop.CancelAsync().ConfigureAwait(false);
            await watch.ConfigureAwait(false);
        }
        bool more = await context.WriteAsync(db => Finish(db, work, outcome, row.Total)).ConfigureAwait(false);
        return new("ok", Jobs: new(MoreWork: more));
    }

    private static FileStream Acquire(string path)
    {
        try { return new(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose); }
        catch (IOException ex) { throw new InvalidDataException("owner_busy", ex); }
    }

    private static async Task MonitorAsync(AutomationContext context, Work work, CancellationTokenSource stop)
    {
        try
        {
            int polls = 0;
            while (true)
            {
                await Task.Delay(1000, stop.Token).ConfigureAwait(false);
                if (++polls % 20 == 0)
                    await context.WriteAsync(db => { ValidateLease(db, work, context.Grant); return true; }).ConfigureAwait(false);
                else if (await context.ReadAsync(db => Scalar(db,
                    "SELECT State FROM AutomationJob WHERE JobId=? AND Generation=?", work.JobId, work.Generation))
                    .ConfigureAwait(false) != "running") break;
                AutomationCommands.Authorize(AutomationCommands.Describe(work.Payload), context.Grant);
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { return; }
        catch (Exception) { /* Losing the owner or permission must stop the underlying operation. */ }
        await stop.CancelAsync().ConfigureAwait(false);
    }

    private static bool Finish(sqlite3 db, Work work, JobOutcome outcome, int total)
    {
        string? state = Scalar(db, "SELECT State FROM AutomationJob WHERE JobId=? AND Generation=?", work.JobId, work.Generation);
        if (state is not ("running" or "canceling")) throw new InvalidDataException("state_conflict");
        string? error = outcome.NeedsReview ? "needs_review" : outcome.Error;
        bool pause = outcome.Pause || outcome.NeedsReview;
        bool failed = !pause && !outcome.Skipped && error != null;
        bool more = work.Sequence < total && state == "running" && !pause;
        bool previousFailure = Scalar(db, "SELECT 1 FROM AutomationJob WHERE JobId=? AND Failed>0", work.JobId) != null;
        string terminal = state == "canceling" ? "canceled" : pause ? "paused" : more ? "running" :
            previousFailure || failed ? "partial" : "succeeded";
        var item = new JobItem(work.Sequence, outcome.Stage, Data: outcome.Data, Error: error);
        string json = JsonSerializer.Serialize(item, AutomationJson.Default.JobItem);
        if (Encoding.UTF8.GetByteCount(json) > Wire.MaxBytes - 8192) throw new InvalidDataException("too_large");
        RequireOne(db, "UPDATE AutomationJobItem SET Result=?,Stage=? WHERE JobId=? AND Sequence=?",
            json, outcome.Stage, work.JobId, work.Sequence);
        RequireOne(db, """
            UPDATE AutomationJob SET State=?,Stage=?,Completed=Completed+?,Failed=Failed+?,Skipped=Skipped+?,
                Error=?,Version=Version+1,Heartbeat=unixepoch(),LeaseUntil=unixepoch()+?
            WHERE JobId=? AND Generation=? AND State=?
            """, terminal, outcome.Stage, pause || failed || outcome.Skipped ? 0 : 1,
            failed ? 1 : 0, !pause && outcome.Skipped ? 1 : 0, error, LeaseSeconds, work.JobId, work.Generation, state);
        return more;
    }
}
