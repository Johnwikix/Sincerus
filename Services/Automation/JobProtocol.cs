using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json.Serialization;
using System.Text.Json;

namespace WinUIMusicPlayer.Services.Automation;

internal sealed record JobCommand(string Command, string? JobId = null, string? Kind = null, string? State = null,
    int? Limit = null, string? Cursor = null, int? Version = null, string? Label = null, string? WorkerId = null)
{
    [JsonIgnore] internal bool Worker => Command == "jobs step";
    internal static readonly string[] States =
        ["queued", "running", "canceling", "canceled", "paused", "interrupted", "succeeded", "partial", "failed"];

    internal static bool ValidId(string? id) => Guid.TryParseExact(id, "N", out var parsed) && parsed.ToString("N") == id;

    internal void Validate(string? requestId)
    {
        if (Command is "library backup" or "jobs cancel" or "jobs resume" ? requestId == null || !BatchCommand.ValidId(requestId) : requestId != null)
            throw new InvalidDataException("invalid_arguments");
        if (Limit is < 1 or > 200 || Cursor is { Length: 0 or > 4096 } ||
            Label != null && (string.IsNullOrWhiteSpace(Label) || Label.Length > 120 || Label.Any(char.IsControl)))
            throw new InvalidDataException("invalid_arguments");
        var simple = new JobCommand(Command);
        var page = simple with { Limit = Limit, Cursor = Cursor };
        var expected = Command switch
        {
            "library backups" when Kind is null or "manual" or "migration" or "all" => page with { Kind = Kind },
            "library backup" => simple with { Label = Label },
            "jobs list" when (State == null || States.Contains(State)) && Kind is null or "backup" or "doctor" or "convert" or "devices-scan" or "devices-sync" or "scan-local" or "scan-remote" or "analysis-retry" =>
                page with { Kind = Kind, State = State },
            "jobs get" when ValidId(JobId) => page with { JobId = JobId },
            "jobs cancel" when ValidId(JobId) => simple with { JobId = JobId },
            "jobs resume" when ValidId(JobId) && Version > 0 => simple with { JobId = JobId, Version = Version },
            "jobs step" when ValidId(JobId) && ValidId(WorkerId) => simple with { JobId = JobId, WorkerId = WorkerId },
            _ => null
        };
        if (this != expected) throw new InvalidDataException("invalid_arguments");
    }
}

internal sealed record JobSummary(string JobId, string Kind, string State, int Version, DateTimeOffset CreatedAt,
    string? Executor, string Stage, int Completed, int Failed, int Skipped, int CommittedPosition, bool Resumable,
    string? Error = null);
internal sealed record JobItem(int Sequence, string Stage, string? BackupId = null, CatalogResult? Doctor = null,
    JsonElement? Data = null, string? Error = null);
internal sealed record JobResult(string? JobId = null, JobSummary? Job = null, List<JobSummary>? Entries = null,
    List<JobItem>? Items = null, List<BackupSummary>? Backups = null, string? Cursor = null, bool? MoreWork = null);

internal static partial class JobActions
{
    internal static readonly CommandDescription WorkerDescription = new("jobs step", Execution.Extension, Access: 3, Mutates: true, Timeout: 3600);
    internal static readonly CommandDescription[] Descriptions =
    [
        new("library backups", Execution.Extension),
        new("library backup", Execution.Extension, Access: 3, Mutates: true),
        new("jobs list", Execution.Extension, Access: 3),
        new("jobs get", Execution.Extension, Access: 3),
        new("jobs cancel", Execution.Extension, Access: 3, Mutates: true),
        new("jobs resume", Execution.Extension, Access: 3, Mutates: true)
    ];
}
