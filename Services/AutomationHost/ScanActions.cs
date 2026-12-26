using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.Tasks;
using Microsoft.Win32.SafeHandles;
using SQLitePCL;
using WinUIMusicPlayer.Model;

namespace WinUIMusicPlayer.Services.Automation;

internal sealed record ScanRoot(int FolderId, string Path, string? Identity, string? Error);
internal sealed record ScanSummary(int FolderId, int Checked = 0, int Added = 0, int Updated = 0,
    int CueChanges = 0, int Missing = 0, int Skipped = 0, int Failed = 0);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(ScanRoot))]
[JsonSerializable(typeof(ScanSummary))]
[JsonSerializable(typeof(RetryPage))]
[JsonSerializable(typeof(RetryProgress))]
internal sealed partial class ScanJson : JsonSerializerContext;

internal static partial class ScanActions
{
    internal static async Task<Reply> ExecuteAsync(AutomationContext context)
    {
        if (await JobActions.ReceiptAsync(context).ConfigureAwait(false) is { } saved) return saved;
        if (context.Query.Discovery?.Command == "analysis retry")
            return await RetryAsync(context).ConfigureAwait(false);

        var plans = await PlanAsync(context).ConfigureAwait(false);
        var targets = plans.Select(ParseRoot).ToList();
        string scope = context.Query.Maintenance!.FolderId.HasValue ? "folder" : "local";
        Reply Describe(Reply reply) => reply with
        {
            Maintenance = new("scan-trigger", ScanTrigger: new(targets.Count != 0, scope,
                targets.Select(root => root.FolderId).ToList(), []))
        };
        if (targets.Count == 0) return Describe(new("ok"));
        return await JobActions.AcceptAsync(context, "scan-local", "scan-local", plans, (db, _) =>
        {
            foreach (var root in targets) VerifyRegistration(db, root);
        }, Describe).ConfigureAwait(false);
    }

    internal static async Task<List<JobPlan>> PlanAsync(AutomationContext context)
    {
        var command = context.Query.Maintenance!;
        int? id = command.FolderId;
        if (command.Action != "scan-trigger" || (id == null && command.Scope is not ("all" or "local") && !context.Online))
            throw new InvalidDataException("invalid_arguments");
        var roots = await context.ReadAsync(db =>
        {
            List<ScanRoot> result = [];
            using var row = new BatchSql(db, "SELECT Id,Path,Type FROM Folder WHERE ?1 IS NULL OR Id=?1 ORDER BY length(Path),Id", id);
            while (row.Next(context.Token))
            {
                if (row.Text(2) != Folder.TypeLocal)
                {
                    if (id.HasValue) throw new UnauthorizedAccessException();
                    continue;
                }
                result.Add(new(row.Int(0), row.Text(1) ?? "", null, null));
            }
            return result;
        }).ConfigureAwait(false);
        if (id.HasValue && roots.Count == 0) throw new InvalidDataException("not_found");
        List<JobPlan> plans = [];
        List<string> included = [];
        foreach (var item in roots)
        {
            context.Token.ThrowIfCancellationRequested();
            var root = item;
            try
            {
                using var hold = OpenRoot(root.Path, out var key);
                if (included.Any(parent => LibraryPath.IsWithin(root.Path, parent))) continue;
                included.Add(root.Path);
                root = root with { Identity = key };
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException)
            {
                if (id.HasValue && ex is UnauthorizedAccessException or InvalidDataException { Message: "access_denied" })
                    throw new UnauthorizedAccessException();
                root = root with { Error = ex is UnauthorizedAccessException ? "access_denied" : "folder_unavailable" };
            }
            string payload = JsonSerializer.Serialize(root, ScanJson.Default.ScanRoot);
            plans.Add(new(Wire.Digest(payload), payload));
        }
        return plans;
    }

    internal static int FolderId(JobPlan plan) => ParseRoot(plan).FolderId;
    private static ScanRoot ParseRoot(JobPlan plan)
    {
        if (plan.Fingerprint != Wire.Digest(plan.Payload)) throw new InvalidDataException("state_conflict");
        return JsonSerializer.Deserialize(plan.Payload, ScanJson.Default.ScanRoot) ?? throw new InvalidDataException("state_conflict");
    }

    private static void VerifyRegistration(sqlite3 db, ScanRoot root)
    {
        if (BatchSql.Scalar(db, "SELECT 1 FROM Folder WHERE Id=? AND Path=? COLLATE BINARY AND Type=?",
            root.FolderId, root.Path, Folder.TypeLocal) == null) throw new InvalidDataException("source_changed");
    }

    // 打开实际目录句柄并校验卷号和文件 ID。路径或盘符被复用不能继承原任务授权。
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string name, uint access, uint share, IntPtr security,
        uint disposition, uint attributes, IntPtr template);

    private static SafeFileHandle OpenRoot(string path, out string key)
    {
        if (!AutomationPlaylistEdits.IsSafeAutomationLocalPath(path) ||
            !string.Equals(Path.GetFullPath(path), path, StringComparison.OrdinalIgnoreCase))
            throw new UnauthorizedAccessException();
        string full = Path.TrimEndingDirectorySeparator(path);
        if (!Directory.Exists(full)) throw new DirectoryNotFoundException();
        AutomationPlaylistEdits.ValidateBaseDirectory(full);
        var handle = CreateFileW(full, 0x80, 3, IntPtr.Zero, 3, 0x02200000, IntPtr.Zero);
        try
        {
            if (handle.IsInvalid) throw new IOException();
            key = AutomationIdentity.Key(handle, full);
            return handle;
        }
        catch
        {
            handle.Dispose();
            throw;
        }
    }

    internal static async Task<JobOutcome> StepAsync(AutomationContext context, JobLease work)
    {
        if (work.Kind == "analysis-retry") return await RetryStepAsync(context, work).ConfigureAwait(false);
        var root = ParseRoot(work.Plan);
        var summary = new ScanSummary(root.FolderId);
        JobOutcome Finish(string? code = null) => new("recorded",
            JsonSerializer.SerializeToElement(summary, ScanJson.Default.ScanSummary), code);
        if (root.Error != null) return Finish(root.Error);
        if (context.Runtime is not IScanRuntime runtime) throw new InvalidDataException("not_ready");
        if (work.Payload.Maintenance?.FolderId is int id && id != root.FolderId) throw new InvalidDataException("state_conflict");
        using var gate = await LibraryOperationGate.EnterAsync(context.Token).ConfigureAwait(false);
        bool changed = false;
        try
        {
            using var hold = OpenRoot(root.Path, out string key);
            if (root.Identity != key) return Finish("source_changed");
            void Verify(sqlite3 db)
            {
                VerifyRegistration(db, root);
                using var current = OpenRoot(root.Path, out string stamp);
                if (stamp != key) throw new InvalidDataException("source_changed");
            }
            if (work.Stage is "verified" or "recorded" && work.Proof != null)
            {
                summary = JsonSerializer.Deserialize(work.Proof, ScanJson.Default.ScanSummary)!;
                return Finish(summary.Failed > 0 ? "media_unavailable" : null);
            }
            if (work.Stage == "planned")
                await work.UpdateAsync("prepared", null, Verify).ConfigureAwait(false);
            async Task WriteAsync(Action<SQLite.SQLiteConnection> write)
            {
                await work.UpdateAsync("publishing", null, db =>
                {
                    Verify(db);
                    write(context.Connection!);
                    context.Token.ThrowIfCancellationRequested();
                }).ConfigureAwait(false);
                changed = true;
            }

            summary = await runtime.Database.RunScanRootAsync(root, context, WriteAsync).ConfigureAwait(false);
            string proof = JsonSerializer.Serialize(summary, ScanJson.Default.ScanSummary);
            await work.UpdateAsync("verified", proof, Verify).ConfigureAwait(false);
            await work.UpdateAsync("recorded", proof, Verify).ConfigureAwait(false);
            return Finish(summary.Failed > 0 ? "media_unavailable" : null);
        }
        catch (InvalidDataException ex) when (ex.Message is "source_changed" or "unsupported_location" or "access_denied")
        {
            return Finish(ex.Message);
        }
        catch (IOException) { return Finish("folder_unavailable"); }
        finally
        {
            // 提交后取消或出错也要刷新已落盘的部分。离线只留下现有 SongAutoLinkDirty 待办，启动时统一处理。
            if (context.Online && changed)
            {
                try { await runtime.Database.PublishScanAsync(context.Token).ConfigureAwait(false); }
                catch (Exception ex) { System.Diagnostics.Trace.TraceWarning("Scan publication: {0}", Wire.Failure(ex).Code); }
            }
        }
    }
}
