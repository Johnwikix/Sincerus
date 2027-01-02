using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json.Serialization;

namespace WinUIMusicPlayer.Services.Automation;

internal sealed record MaintenanceCommand(
    string Action,
    string? Scope = null,
    int? FolderId = null,
    int? SourceId = null,
    long? IssueId = null,
    string? Resolution = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool DryRun = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool Details = false,
    string? Network = null, string? View = null, string? Cursor = null, int? Limit = null, string? Revision = null)
{
    [JsonIgnore]
    internal bool Writes => Action is "scan-trigger" or "sync-resolve" or "cache-trim";

    [JsonIgnore]
    internal bool Mutates => Writes;

    [JsonIgnore]
    internal bool UsesExtendedTimeout => Action is "cache-trim" or "sync-resolve";

    internal void Validate()
    {
        static InvalidDataException Invalid() => new("invalid_arguments");
        void RequireOnly(bool valid) { if (!valid) throw Invalid(); }

        if (Network != null && (Action != "scan-trigger" || Network != "allow" || SourceId == null && Scope is not ("all" or "remote")) ||
            View != null && (Action != "sync-status" || View is not ("live" or "saved")) ||
            (Cursor != null || Limit != null) && (Action != "sync-issues" || Limit is < 1 or > 200 || Cursor is { Length: 0 or > 4096 }) ||
            Revision != null && (Action != "sync-resolve" || Revision.Length != 64 ||
                Revision.AsSpan().IndexOfAnyExcept("0123456789ABCDEF") >= 0)) throw Invalid();
        if (DryRun && (Action != "cache-trim" || Scope != "cli-audio")) throw Invalid();
        switch (Action)
        {
            case "sources":
            case "scan-status":
            case "analysis-status":
            case "cache-stats":
                RequireOnly(Scope == null && FolderId == null && SourceId == null &&
                    IssueId == null && Resolution == null);
                break;

            case "sync-status":
            case "sync-issues":
                RequireOnly(Scope == null && FolderId == null && IssueId == null && Resolution == null);
                if (SourceId is <= 0) throw Invalid();
                break;

            case "scan-trigger":
                RequireOnly(IssueId == null && Resolution == null);
                int selectors = (Scope != null ? 1 : 0) + (FolderId != null ? 1 : 0) + (SourceId != null ? 1 : 0);
                RequireOnly(selectors <= 1);
                if (Scope != null && Scope is not ("local" or "remote" or "all")) throw Invalid();
                if (FolderId is <= 0 || SourceId is <= 0) throw Invalid();
                break;

            case "sync-resolve":
                RequireOnly(Scope == null && FolderId == null &&
                    SourceId is > 0 && IssueId is > 0 &&
                    Resolution is "keep-local" or "use-remote" or "retry");
                break;

            case "cache-trim":
                RequireOnly(FolderId == null && SourceId == null && IssueId == null && Resolution == null);
                if (Scope != null && Scope is not ("audio" or "cli-audio" or "all")) throw Invalid();
                break;

            default:
                throw Invalid();
        }
    }
}

internal sealed record LocalFolderSummaryInfo(
    int Id,
    string Name,
    string Type,
    bool IsExternalImport,
    int SongCount);

internal sealed record RemoteSourceBriefInfo(
    int SourceId,
    string Name,
    string Kind,
    bool Enabled,
    bool ScanOnStartup,
    string? LastScanUtc = null,
    string? ScanPhase = null,
    int? ScanFound = null,
    int? ScanTagged = null,
    string? ScanError = null);

internal sealed record ScanStatusInfo(
    bool? LocalBusy,
    List<RemoteSourceBriefInfo> RemoteScans);

internal sealed record ScanTriggerInfo(
    bool Queued,
    string Scope,
    List<int> QueuedFolderIds,
    List<int> QueuedSourceIds,
    bool? LocalSkippedBusy = null);

internal sealed record SyncSourceStatusInfo(
    int SourceId,
    string Name,
    string Kind,
    bool SourceEnabled,
    bool FavoritesEnabled,
    bool PlaylistsEnabled,
    bool PlaybackEnabled,
    string SyncMode,
    bool? IsBusy,
    int Pending,
    int Conflicts,
    int PlaybackPending,
    int PlaybackUncertain,
    int PlaybackUnsent,
    string? LastSuccessUtc = null,
    string? Problem = null);

internal sealed record SyncIssueInfo(
    int SourceId,
    long IssueId,
    string Kind,
    string Title,
    bool CanKeepLocal,
    bool CanUseRemote,
    bool CanRetry,
    int? SongId = null,
    int? LocalPlaylistId = null,
    string? RemoteGuid = null,
    string? Revision = null);

internal sealed record AnalysisStatusInfo(
    bool Enabled,
    bool Running,
    int Completed,
    int Discovered,
    int Pending,
    int Failed,
    string Phase,
    bool RetryPending,
    string? CurrentTitle = null);

internal sealed record CacheStatsInfo(
    long TotalBytes,
    long LegacyCoverBytes,
    long CacheBytes,
    long WebDavBytes,
    long RemoteAudioBytes,
    long AnalysisBytes,
    long CliAudioBytes,
    bool RemoteAudioCacheEnabled,
    long? DiskLimitBytes = null, bool? RemoteAudioIncludedInWebDav = null, List<string>? Uncounted = null,
    bool? LivePolicyKnown = null);

internal sealed record CacheTrimInfo(
    string Scope,
    long SizeBeforeBytes,
    long SizeAfterBytes,
    long ReclaimedBytes,
    bool RemoteAudioCleared,
    bool CliAudioCleared, bool? DryRun = null, int? Candidates = null, long? EstimatedBytes = null,
    int? Deleted = null, int? Skipped = null);

internal sealed record MaintenanceResult(
    string Action,
    List<LocalFolderSummaryInfo>? LocalFolders = null,
    List<RemoteSourceBriefInfo>? RemoteSources = null,
    ScanStatusInfo? ScanStatus = null,
    ScanTriggerInfo? ScanTrigger = null,
    List<SyncSourceStatusInfo>? SyncStatuses = null,
    List<SyncIssueInfo>? SyncIssues = null,
    bool? IssueResolved = null,
    AnalysisStatusInfo? Analysis = null,
    CacheStatsInfo? CacheStats = null,
    CacheTrimInfo? CacheTrim = null, bool? Snapshot = null, string? Cursor = null,
    string? ResolutionState = null, int? ActiveScans = null);
