using System.Text.Json;
using System.Text.Json.Nodes;
using WinUIMusicPlayer.Services;
using WinUIMusicPlayer.Services.Automation;

namespace Sincerus.Cli;

internal static partial class Program
{
    private const string JobsHelp = """
          sincerus-cli.exe library backups [--kind manual|migration|all] [--cursor C] [--limit 1..200]
          sincerus-cli.exe library backup --request-id R [--label N] (managed main database only)
          sincerus-cli.exe jobs list [--kind backup|doctor|convert|devices-scan|devices-sync|scan-local|scan-remote|analysis-retry] [--state S] [--cursor C] [--limit 1..200]
          sincerus-cli.exe jobs get J [--cursor C] [--limit 1..200]
          sincerus-cli.exe jobs cancel J --request-id R
          sincerus-cli.exe jobs resume J --version V --request-id R
        """;
}

internal static partial class Commands
{
    internal static async Task<int> WorkAsync(string id)
    {
        if (!InPackage() || !JobCommand.ValidId(id)) return 3;
        try
        {
            string local = AutomationIdentity.Local;
            string path = Path.Combine(local, "LibraryAutomation", id + ".worker");
            LibraryLocation.IsLocalFile(path, local);
            using var owner = await OwnWorkerAsync(path);
            _ = AutomationIdentity.Key(owner.SafeFileHandle, path, deletePending: true);
            var query = new Query("jobs", Jobs: new("jobs step", id, WorkerId: Guid.NewGuid().ToString("N")));
            int retries = 0;
            while (true)
            {
                var reply = await ExecuteAsync(query, "auto", CancellationToken.None);
                if (reply.Code == "ok")
                {
                    if (reply.Jobs?.MoreWork != true) return 0;
                    retries = 0;
                }
                else if (reply.Code is "owner_busy" or "not_ready" or "outcome_unknown" or "timeout" && retries++ < 240)
                    await Task.Delay(250);
                else return 4;
            }
        }
        catch (Exception) { return 8; }
    }

    private static async Task<FileStream> OwnWorkerAsync(string path)
    {
        // jobs resume 可能在上一个进程提交 paused 后、释放句柄前抵达。只等待上一执行人退出。
        for (int attempt = 0; ; attempt++)
        {
            try { return new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose); }
            catch (IOException) when (attempt < 20) { await Task.Delay(75); }
        }
    }

    private static (Query, string) ParseJobs(string[] args)
    {
        static InvalidDataException Bad() => new("invalid_arguments");
        string action = args[0] + " " + args[1];
        var command = new JobCommand(action);
        int i = 2;
        if (action is "jobs get" or "jobs cancel" or "jobs resume")
            command = command with { JobId = args.Length > i ? args[i++] : throw Bad() };
        string? request = null;
        string mode = "auto";
        HashSet<string> seen = [];
        while (i < args.Length)
        {
            var key = args[i++];
            if (!seen.Add(key)) throw Bad();
            if (key == "--json") continue;
            if (i == args.Length || string.IsNullOrEmpty(args[i])) throw Bad();
            string value = args[i++];
            switch (key)
            {
                case "--request-id": request = value; break;
                case "--mode": mode = value; break;
                case "--kind": command = command with { Kind = value }; break;
                case "--state": command = command with { State = value }; break;
                case "--cursor": command = command with { Cursor = value }; break;
                case "--label": command = command with { Label = value }; break;
                case "--limit" when int.TryParse(value, out int limit): command = command with { Limit = limit }; break;
                case "--version" when int.TryParse(value, out int version): command = command with { Version = version }; break;
                default: throw Bad();
            }
        }
        command.Validate(request);
        return (new("jobs", Jobs: command, RequestId: request), mode);
    }
}

internal sealed partial class McpTools
{
    private static Tool[] JobsTools =>
    [
        new("library_backups", "List managed backups. Does not expose paths or file contents.", Optional: "kind limit cursor"),
        new("library_backup", "Queue a verified, managed copy of the main database. Excludes media and separate caches.", "requestId", "label"),
        new("jobs_list", "List authorized durable jobs, newest first.", Optional: "kind state limit cursor"),
        new("jobs_get", "Read progress, current version and a page of committed job results.", "jobId", "limit cursor"),
        new("jobs_cancel", "Request cancellation after the current item. Completed items are retained.", "jobId requestId"),
        new("jobs_resume", "Resume a paused or interrupted job at its current version.", "jobId version requestId")
    ];

    private static JsonObject JobsSchema(string key, string name) => key switch
    {
        "jobId" => new() { ["type"] = "string", ["pattern"] = "^[0-9a-f]{32}$" },
        "kind" => new() { ["type"] = "string", ["enum"] = name == "library_backups" ?
            Strings("manual", "migration", "all") : Strings("backup", "doctor", "convert", "devices-scan", "devices-sync", "scan-local", "scan-remote", "analysis-retry") },
        "state" => new() { ["type"] = "string", ["enum"] = Strings(JobCommand.States) },
        "requestId" => Identifier(),
        "cursor" => Text(4096),
        "label" => Text(120),
        "version" => Integer(1, int.MaxValue),
        "limit" => Integer(1, 200),
        _ => throw Invalid()
    };

    private static Query BindJobs(string name, JsonElement args)
    {
        bool Get(string key, out JsonElement value)
        {
            value = default;
            return args.ValueKind == JsonValueKind.Object && args.TryGetProperty(key, out value);
        }
        string? Str(string key) => !Get(key, out var v) ? null : v.ValueKind == JsonValueKind.String ? v.GetString() : throw Invalid();
        int? Num(string key) => !Get(key, out var v) ? null :
            v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out int n) ? n : throw Invalid();
        var job = new JobCommand(name.Replace('_', ' '), Str("jobId"), Str("kind"), Str("state"), Num("limit"),
            Str("cursor"), Num("version"), Str("label"));
        return new("jobs", Jobs: job, RequestId: Str("requestId"));
    }
}
