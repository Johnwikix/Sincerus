using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.WinUI;
using Microsoft.Extensions.Logging;
using WinUIMusicPlayer.Helper;
using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.Services.AudioAnalysis;
using WinUIMusicPlayer.Services.RemoteSources;
using WinUIMusicPlayer.Services.WebDav;
using WinUIMusicPlayer.State;
using WinUIMusicPlayer.ViewModel;

namespace WinUIMusicPlayer.Services.Automation;

public sealed class MaintenanceAutomationService(
    MusicDatabaseService database,
    WebDavLibraryService webDavLibrary,
    RemoteSyncService remoteSync,
    AudioAnalysisService audioAnalysis,
    RemoteAudioCache remoteAudioCache,
    AppState appState,
    AddFolderViewModel addFolderViewModel,
    WebDavSourcesViewModel webDavSourcesViewModel,
    ILogger<MaintenanceAutomationService> logger)
{
    internal async Task<Reply> ExecuteAsync(MaintenanceCommand command, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        try
        {
            return command.Action switch
            {
                "sources" => await SourcesAsync(token).ConfigureAwait(false),
                "scan-status" => await ScanStatusAsync(token).ConfigureAwait(false),
                "scan-trigger" => await ScanTriggerAsync(command, token).ConfigureAwait(false),
                "sync-status" => await SyncStatusAsync(command, token).ConfigureAwait(false),
                "sync-issues" => await SyncIssuesAsync(command, token).ConfigureAwait(false),
                "sync-resolve" => await SyncResolveAsync(command, token).ConfigureAwait(false),
                "analysis-status" => AnalysisStatus(),
                "cache-stats" => await CacheStatsAsync(token).ConfigureAwait(false),
                "cache-trim" => await CacheTrimAsync(command, token).ConfigureAwait(false),
                _ => throw new InvalidDataException("invalid_arguments")
            };
        }
        catch (RemoteSyncException ex)
        {
            throw MapRemoteSyncException(ex);
        }
        catch (ArgumentException ex)
        {
            throw new InvalidDataException("invalid_arguments", ex);
        }
        catch (InvalidOperationException ex)
        {
            throw new InvalidDataException("state_conflict", ex);
        }
    }

    private async Task<Reply> SourcesAsync(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var folders = await database.GetFoldersWithSongCountsAsync(token).ConfigureAwait(false);
        var remotes = await database.GetRemoteSourcesAsync().ConfigureAwait(false);

        var localList = folders.Select(f => new LocalFolderSummaryInfo(
            Id: f.Id,
            Name: f.Name ?? "",
            Type: f.Type ?? "",
            IsExternalImport: f.IsExternalImport,
            SongCount: f.SongCount)).ToList();

        var remoteList = remotes.Select(ToRemoteBrief).ToList();
        return new("ok", Maintenance: new(
            "sources",
            LocalFolders: localList,
            RemoteSources: remoteList));
    }

    private async Task<Reply> ScanStatusAsync(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var remotes = await database.GetRemoteSourcesAsync().ConfigureAwait(false);
        return new("ok", Maintenance: new(
            "scan-status",
            ScanStatus: new(
                LocalBusy: LibraryOperationGate.IsBusy,
                RemoteScans: remotes.Select(ToRemoteBrief).ToList())));
    }

    private async Task<Reply> ScanTriggerAsync(MaintenanceCommand command, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var queuedFolders = new List<int>();
        var queuedSources = new List<int>();
        bool? localSkippedBusy = null;
        string effectiveScope;

        if (command.FolderId is int folderId)
        {
            effectiveScope = "folder";
            var folder = (await database.GetFolders().ConfigureAwait(false)).FirstOrDefault(f => f.Id == folderId)
                ?? throw new InvalidDataException("not_found");
            bool accepted = await TryQueueLocalRescansAsync([folder.Id], token).ConfigureAwait(false);
            if (!accepted)
                throw new InvalidDataException("owner_busy");
            queuedFolders.Add(folder.Id);
        }
        else if (command.SourceId is int sourceId)
        {
            effectiveScope = "remote-source";
            var source = await database.GetRemoteSourceAsync(sourceId).ConfigureAwait(false)
                ?? throw new InvalidDataException("not_found");
            if (!source.Enabled)
                throw new InvalidDataException("state_conflict");
            queuedSources.Add(source.Id);
            _ = webDavLibrary.ScanAsync(source);
        }
        else
        {
            effectiveScope = command.Scope ?? "all";
            if (effectiveScope is "local" or "all")
            {
                var folders = await database.GetFolders().ConfigureAwait(false);
                if (folders.Count > 0)
                {
                    int[] ids = folders.Select(f => f.Id).ToArray();
                    bool accepted = await TryQueueLocalRescansAsync(ids, token).ConfigureAwait(false);
                    if (accepted)
                    {
                        queuedFolders.AddRange(ids);
                    }
                    else if (effectiveScope == "local")
                    {
                        throw new InvalidDataException("owner_busy");
                    }
                    else
                    {
                        localSkippedBusy = true;
                    }
                }
            }

            if (effectiveScope is "remote" or "all")
            {
                var remotes = await database.GetRemoteSourcesAsync().ConfigureAwait(false);
                foreach (var source in remotes)
                {
                    if (!source.Enabled) continue;
                    queuedSources.Add(source.Id);
                    _ = webDavLibrary.ScanAsync(source);
                }
            }
        }

        return new("ok", Maintenance: new(
            "scan-trigger",
            ScanTrigger: new(
                Queued: queuedFolders.Count > 0 || queuedSources.Count > 0,
                Scope: effectiveScope,
                QueuedFolderIds: queuedFolders,
                QueuedSourceIds: queuedSources,
                LocalSkippedBusy: localSkippedBusy)));
    }

    private async Task<bool> TryQueueLocalRescansAsync(int[] folderIds, CancellationToken token)
    {
        if (folderIds.Length == 0) return false;
        token.ThrowIfCancellationRequested();
        var window = App.MainWindow ?? throw new InvalidDataException("not_ready");

        return await window.DispatcherQueue.EnqueueAsync(() =>
        {
            if (LibraryOperationGate.IsBusy || addFolderViewModel.IsScanning)
                return false;
            _ = RunSequentialLocalRescansAsync(folderIds);
            return true;
        }).ConfigureAwait(false);
    }

    private async Task RunSequentialLocalRescansAsync(int[] folderIds)
    {
        foreach (int id in folderIds)
        {
            try { await addFolderViewModel.RescanFolderWithLoadingAsync(id); }
            catch (Exception ex) { logger.LogWarning(ex, "自动化触发本地重扫失败: FolderId={FolderId}", id); }
        }
    }

    private async Task<Reply> SyncStatusAsync(MaintenanceCommand command, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var remotes = await ResolveSyncCapableRemotesAsync(command.SourceId).ConfigureAwait(false);
        var statuses = new List<SyncSourceStatusInfo>(remotes.Count);
        foreach (var source in remotes)
        {
            var cfg = remoteSync.GetSettings(source.Id);
            var st = remoteSync.GetStatus(source.Id);
            statuses.Add(new(
                SourceId: source.Id,
                Name: source.Name ?? "",
                Kind: source.Kind.ToString(),
                SourceEnabled: source.Enabled,
                FavoritesEnabled: cfg.FavoritesEnabled,
                PlaylistsEnabled: cfg.PlaylistsEnabled,
                PlaybackEnabled: cfg.PlaybackEnabled,
                SyncMode: cfg.SyncMode.ToString(),
                IsBusy: st.IsBusy,
                Pending: st.Pending,
                Conflicts: st.Conflicts,
                PlaybackPending: st.PlaybackPending,
                PlaybackUncertain: st.PlaybackUncertain,
                PlaybackUnsent: st.PlaybackUnsent,
                LastSuccessUtc: FormatUtc(st.LastSuccessUtc),
                Problem: st.Problem));
        }

        return new("ok", Maintenance: new("sync-status", SyncStatuses: statuses));
    }

    private async Task<Reply> SyncIssuesAsync(MaintenanceCommand command, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var remotes = await ResolveSyncCapableRemotesAsync(command.SourceId).ConfigureAwait(false);
        var result = new List<SyncIssueInfo>();
        foreach (var source in remotes)
        {
            token.ThrowIfCancellationRequested();
            if (command.SourceId == null && !remoteSync.GetSettings(source.Id).Enabled)
                continue;
            IReadOnlyList<RemoteSyncIssue> issues;
            try { issues = await remoteSync.GetIssuesAsync(source.Id, token).ConfigureAwait(false); }
            catch (ArgumentException) when (command.SourceId == null) { continue; }
            catch (InvalidOperationException) when (command.SourceId == null) { continue; }

            foreach (var issue in issues)
            {
                result.Add(new(
                    SourceId: source.Id,
                    IssueId: issue.Id,
                    Kind: issue.Kind,
                    Title: issue.Title ?? "",
                    CanKeepLocal: issue.CanKeepLocal,
                    CanUseRemote: issue.CanUseRemote,
                    CanRetry: issue.CanRetry,
                    SongId: issue.SongId > 0 ? issue.SongId : null,
                    LocalPlaylistId: issue.LocalPlaylistId > 0 ? issue.LocalPlaylistId : null,
                    RemoteGuid: issue.RemoteGuid));
            }
        }

        return new("ok", Maintenance: new("sync-issues", SyncIssues: result));
    }

    private async Task<Reply> SyncResolveAsync(MaintenanceCommand command, CancellationToken token)
    {
        int sourceId = command.SourceId!.Value;
        long issueId = command.IssueId!.Value;
        _ = await database.GetRemoteSourceAsync(sourceId).ConfigureAwait(false)
            ?? throw new InvalidDataException("not_found");

        var issues = await remoteSync.GetIssuesAsync(sourceId, token).ConfigureAwait(false);
        var issue = issues.FirstOrDefault(i => i.Id == issueId)
            ?? throw new InvalidDataException("not_found");

        var resolution = command.Resolution switch
        {
            "keep-local" when issue.CanKeepLocal => RemoteIssueResolution.KeepLocal,
            "use-remote" when issue.CanUseRemote => RemoteIssueResolution.UseRemote,
            "retry" when issue.CanRetry => RemoteIssueResolution.Retry,
            _ => throw new InvalidDataException("state_conflict")
        };

        bool resolved = await remoteSync.ResolveIssueAsync(sourceId, issueId, resolution, token).ConfigureAwait(false);
        if (!resolved) throw new InvalidDataException("state_conflict");
        return new("ok", Maintenance: new("sync-resolve", IssueResolved: true));
    }

    private Reply AnalysisStatus()
    {
        var p = audioAnalysis.Progress;
        return new("ok", Maintenance: new(
            "analysis-status",
            Analysis: new(
                Enabled: p.Enabled,
                Running: p.Running,
                Completed: p.Completed,
                Discovered: p.Discovered,
                Pending: p.Pending,
                Failed: p.Failed,
                Phase: p.Phase ?? "Idle",
                RetryPending: p.RetryPending,
                CurrentTitle: string.IsNullOrEmpty(p.CurrentTitle) ? null : p.CurrentTitle)));
    }

    private async Task<Reply> CacheStatsAsync(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        string root = appState.Preferences.MusicCoverCache ?? "";
        var stats = await Task.Run(() => ComputeCacheStats(root), token).ConfigureAwait(false);
        return new("ok", Maintenance: new("cache-stats", CacheStats: stats));
    }

    private async Task<Reply> CacheTrimAsync(MaintenanceCommand command, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        string scope = command.Scope ?? "all";
        string root = appState.Preferences.MusicCoverCache ?? "";
        bool clearAudio = scope is "audio" or "all";
        bool clearCliAudio = scope is "cli-audio" or "all";

        var (before, after) = await Task.Run(() =>
        {
            long sizeBefore = ComputeCacheStats(root).TotalBytes;
            if (clearAudio) remoteAudioCache.Clear();
            if (clearCliAudio) AutomationAudioCache.Clear(root);
            long sizeAfter = ComputeCacheStats(root).TotalBytes;
            return (sizeBefore, sizeAfter);
        }, token).ConfigureAwait(false);

        App.MainWindow?.DispatcherQueue.TryEnqueue(() => _ = webDavSourcesViewModel.RefreshCacheSizeAsync());

        return new("ok", Maintenance: new(
            "cache-trim",
            CacheTrim: new(
                Scope: scope,
                SizeBeforeBytes: before,
                SizeAfterBytes: after,
                ReclaimedBytes: Math.Max(0, before - after),
                RemoteAudioCleared: clearAudio,
                CliAudioCleared: clearCliAudio)));
    }

    private CacheStatsInfo ComputeCacheStats(string root)
    {
        long legacy = string.IsNullOrWhiteSpace(root) ? 0 : CacheSizeCalculator.GetLegacyCoverBytes(root);
        long cacheDir = string.IsNullOrWhiteSpace(root) ? 0 : SumDirectory(Path.Combine(root, "Cache"));
        long webDav = string.IsNullOrWhiteSpace(root) ? 0 : SumDirectory(Path.Combine(root, "WebDav"));
        long analysis = string.IsNullOrWhiteSpace(root) ? 0 : SumDirectory(Path.Combine(root, "Analysis"));
        long cliAudio = string.IsNullOrWhiteSpace(root) ? 0 : SumDirectory(Path.Combine(root, "CliAudio"));
        long remoteAudio = remoteAudioCache.GetSize();
        long total = legacy + cacheDir + webDav + analysis + cliAudio;
        return new(
            TotalBytes: total,
            LegacyCoverBytes: legacy,
            CacheBytes: cacheDir,
            WebDavBytes: webDav,
            RemoteAudioBytes: remoteAudio,
            AnalysisBytes: analysis,
            CliAudioBytes: cliAudio,
            RemoteAudioCacheEnabled: remoteAudioCache.Enabled,
            DiskLimitBytes: remoteAudioCache.Policy?.LimitBytes);
    }

    private static long SumDirectory(string directory)
    {
        long size = 0;
        try
        {
            var folder = new DirectoryInfo(directory);
            if (!folder.Exists || (folder.Attributes & FileAttributes.ReparsePoint) != 0)
                return 0;
            var options = new EnumerationOptions
            {
                RecurseSubdirectories = true,
                IgnoreInaccessible = false,
                AttributesToSkip = FileAttributes.ReparsePoint
            };
            foreach (var file in folder.EnumerateFiles("*", options))
            {
                try { size += file.Length; }
                catch (FileNotFoundException) { }
                catch (DirectoryNotFoundException) { }
            }
        }
        catch (DirectoryNotFoundException) { }
        catch (UnauthorizedAccessException) { }
        catch (IOException) { }
        return size;
    }

    private async Task<List<WebDavSource>> ResolveSyncCapableRemotesAsync(int? sourceId)
    {
        if (sourceId is int id)
        {
            var source = await database.GetRemoteSourceAsync(id).ConfigureAwait(false)
                ?? throw new InvalidDataException("not_found");
            if (source.Kind == RemoteSourceKind.WebDav)
                throw new InvalidDataException("remote_source_unavailable");
            return [source];
        }
        return (await database.GetRemoteSourcesAsync().ConfigureAwait(false))
            .Where(static s => s.Kind != RemoteSourceKind.WebDav)
            .ToList();
    }

    private RemoteSourceBriefInfo ToRemoteBrief(WebDavSource source)
    {
        var scan = webDavLibrary.GetStatus(source.Id);
        return new(
            SourceId: source.Id,
            Name: source.Name ?? "",
            Kind: source.Kind.ToString(),
            Enabled: source.Enabled,
            ScanOnStartup: source.ScanOnStartup,
            LastScanUtc: source.LastScanUtc == default ? null : FormatUtc(source.LastScanUtc),
            ScanPhase: scan?.Phase,
            ScanFound: scan?.Found,
            ScanTagged: scan?.Tagged,
            ScanError: scan?.Error);
    }

    private static string? FormatUtc(DateTime? value)
        => value is { } dt ? dt.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture) : null;

    private static InvalidDataException MapRemoteSyncException(RemoteSyncException ex) => new(ex.Failure switch
    {
        RemoteSyncFailure.Authentication => "remote_auth_required",
        RemoteSyncFailure.Forbidden => "remote_forbidden",
        RemoteSyncFailure.NotFound => "not_found",
        RemoteSyncFailure.AccountChanged => "remote_account_changed",
        RemoteSyncFailure.Connection => "remote_connection_failed",
        RemoteSyncFailure.PlaylistChanged => "state_conflict",
        RemoteSyncFailure.Rejected => "remote_rejected",
        RemoteSyncFailure.InvalidResponse => "remote_invalid_response",
        RemoteSyncFailure.UnknownWriteOutcome => "outcome_unknown",
        _ => "remote_rejected"
    }, ex);
}
