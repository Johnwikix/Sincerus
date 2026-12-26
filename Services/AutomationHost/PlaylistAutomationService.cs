using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using SQLite;
using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.Services.RemoteSources;
using static WinUIMusicPlayer.Services.Automation.AutomationCollectionReader;

namespace WinUIMusicPlayer.Services.Automation;

public sealed class PlaylistAutomationService(MusicDatabaseService database, RemoteSyncService remoteSync)
{
    private const long MaxM3u8ImportBytes = 16 * 1024 * 1024;
    private const int ExportContentJsonMarginBytes = 64 * 1024;

    [DynamicDependency(DynamicallyAccessedMemberTypes.All, typeof(RemoteSourceRow))]
    internal async Task<Reply> ExecuteAsync(PlaylistCommand command, Registration grant, CancellationToken token)
    {
        bool canExposePaths = grant.Access == 2 && grant.Policy.WriteUntil > DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        try
        {
            return command.Action switch
            {
                "list" => await ListAsync(command, canExposePaths, token).ConfigureAwait(false),
                "get" => await GetAsync(command, canExposePaths, token).ConfigureAwait(false),
                "create" => await CreateAsync(command, canExposePaths, token).ConfigureAwait(false),
                "rename" => await RenameAsync(command, canExposePaths, token).ConfigureAwait(false),
                "delete" => await DeleteAsync(command, token).ConfigureAwait(false),
                "reorder" => await ReorderAsync(command, canExposePaths, token).ConfigureAwait(false),
                "add-tracks" => await AddTracksAsync(command, canExposePaths, token).ConfigureAwait(false),
                "remove-tracks" => await RemoveTracksAsync(command, canExposePaths, token).ConfigureAwait(false),
                "reorder-tracks" => await ReorderTracksAsync(command, canExposePaths, token).ConfigureAwait(false),
                "export-m3u8" => await ExportM3u8Async(command, token).ConfigureAwait(false),
                "import-m3u8" => await ImportM3u8Async(command, token).ConfigureAwait(false),
                "remote-list" => await RemoteListAsync(command, token).ConfigureAwait(false),
                "remote-pull" => await RemotePullAsync(command, canExposePaths, token).ConfigureAwait(false),
                "remote-publish" => await RemotePublishAsync(command, canExposePaths, token).ConfigureAwait(false),
                "remote-bind" => await RemoteBindAsync(command, canExposePaths, token).ConfigureAwait(false),
                "remote-detach" => await RemoteDetachAsync(command, canExposePaths, token).ConfigureAwait(false),
                "remote-delete" => await RemoteDeleteAsync(command, canExposePaths, token).ConfigureAwait(false),
                "remote-sync" => await RemoteSyncNowAsync(command, token).ConfigureAwait(false),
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

    private SQLiteAsyncConnection Db => database.GetDbConnection();

    private async Task<Reply> ListAsync(PlaylistCommand command, bool canExposePaths, CancellationToken token)
    {
        PlaylistResult? page = null;
        await Db.RunInTransactionAsync(db => page = ListPlaylists(db, command, canExposePaths, token)).ConfigureAwait(false);
        return new("ok", Playlist: page);
    }

    private async Task<Reply> GetAsync(PlaylistCommand command, bool canExposePaths, CancellationToken token)
    {
        PlaylistResult? page = null;
        await Db.RunInTransactionAsync(db => page = GetPlaylist(db, command, canExposePaths, token)).ConfigureAwait(false);
        return new("ok", Playlist: page);
    }

    private async Task<Reply> CreateAsync(PlaylistCommand command, bool canExposePaths, CancellationToken token)
    {
        string name = command.Name!.Trim();
        var playList = new PlayList { Name = name, CreationOrigin = PlaylistCreationOrigin.Local };
        int id = await database.InsertPlayList(playList).ConfigureAwait(false);

        List<int>? added = null;
        List<int>? skipped = null;
        List<int>? invalid = null;
        if (command.MusicIds is { Length: > 0 })
        {
            var result = await database.AddTracksToPlayListForAutomationAsync(
                id, command.MusicIds, position: null, pinCueTracks: command.PinCueTracks == true, token).ConfigureAwait(false);
            added = result.AddedEntryIds;
            skipped = result.SkippedMusicIds;
            invalid = result.InvalidMusicIds;
            if (added.Count == 0)
                await database.PublishPlaylistChangesAsync().ConfigureAwait(false);
        }
        else
        {
            await database.PublishPlaylistChangesAsync().ConfigureAwait(false);
        }

        var summary = await ReadSummaryAsync(id, canExposePaths, token).ConfigureAwait(false);
        return new("ok", Playlist: new(
            "create",
            Playlist: summary,
            AddedEntryIds: added,
            SkippedMusicIds: skipped,
            InvalidMusicIds: invalid));
    }

    private async Task<Reply> RenameAsync(PlaylistCommand command, bool canExposePaths, CancellationToken token)
    {
        int id = command.PlaylistId!.Value;
        string name = command.Name!.Trim();
        await RequirePlaylistExistsAsync(id, token).ConfigureAwait(false);
        await database.UpdatePlayList(new PlayList { Id = id, Name = name }).ConfigureAwait(false);
        await database.PublishPlaylistChangesAsync(token).ConfigureAwait(false);
        var summary = await ReadSummaryAsync(id, canExposePaths, token).ConfigureAwait(false);
        return new("ok", Playlist: new("rename", Playlist: summary));
    }

    private async Task<Reply> DeleteAsync(PlaylistCommand command, CancellationToken token)
    {
        int id = command.PlaylistId!.Value;
        await RequirePlaylistExistsAsync(id, token).ConfigureAwait(false);
        await database.RemovePlayLists([id]).ConfigureAwait(false);
        await database.PublishPlaylistChangesAsync(token).ConfigureAwait(false);
        return new("ok", Playlist: new("delete", RemovedCount: 1));
    }

    private async Task<Reply> ReorderAsync(PlaylistCommand command, bool canExposePaths, CancellationToken token)
    {
        int updated = await database.ReorderPlayListsForAutomationAsync(command.PlaylistIds!, token).ConfigureAwait(false);
        var playlists = await ReadSummariesAsync(canExposePaths, token).ConfigureAwait(false);
        return new("ok", Playlist: new("reorder", Playlists: playlists, UpdatedCount: updated));
    }

    private async Task<Reply> AddTracksAsync(PlaylistCommand command, bool canExposePaths, CancellationToken token)
    {
        int id = command.PlaylistId!.Value;
        var (added, skipped, invalid) = await database.AddTracksToPlayListForAutomationAsync(
            id, command.MusicIds!, command.Position, command.PinCueTracks == true, token).ConfigureAwait(false);
        var summary = await ReadSummaryAsync(id, canExposePaths, token).ConfigureAwait(false);
        return new("ok", Playlist: new(
            "add-tracks",
            Playlist: summary,
            AddedEntryIds: added,
            SkippedMusicIds: skipped,
            InvalidMusicIds: invalid));
    }

    private async Task<Reply> RemoveTracksAsync(PlaylistCommand command, bool canExposePaths, CancellationToken token)
    {
        int id = command.PlaylistId!.Value;
        int removed = await database.RemoveTracksFromPlayListForAutomationAsync(
            id, command.EntryIds, command.MusicIds, token).ConfigureAwait(false);
        var summary = await ReadSummaryAsync(id, canExposePaths, token).ConfigureAwait(false);
        return new("ok", Playlist: new("remove-tracks", Playlist: summary, RemovedCount: removed));
    }

    private async Task<Reply> ReorderTracksAsync(PlaylistCommand command, bool canExposePaths, CancellationToken token)
    {
        int id = command.PlaylistId!.Value;
        int updated = await database.ReorderPlayListTracksForAutomationAsync(id, command.EntryIds!, token).ConfigureAwait(false);
        var summary = await ReadSummaryAsync(id, canExposePaths, token).ConfigureAwait(false);
        return new("ok", Playlist: new("reorder-tracks", Playlist: summary, UpdatedCount: updated));
    }

    private async Task<Reply> ExportM3u8Async(PlaylistCommand command, CancellationToken token)
    {
        int playlistId = command.PlaylistId!.Value;
        string? outputPath = command.OutputPath != null
            ? ValidateM3u8Path(command.OutputPath, mustExist: false, command.Overwrite == true)
            : null;

        string playlistName = "";
        int entryCount = 0;
        int skippedCount = 0;
        var content = new StringBuilder();

        await Db.RunInTransactionAsync(db =>
        {
            token.ThrowIfCancellationRequested();
            var pl = db.Find<PlayList>(playlistId) ?? throw new InvalidDataException("playlist_not_found");
            playlistName = pl.Name ?? "";
            (entryCount, skippedCount) = WriteEntries(db, playlistId, playlistName, content, token);
        }).ConfigureAwait(false);

        string text = content.ToString();
        byte[] bytes = new UTF8Encoding(false).GetBytes(text);
        if (outputPath == null)
        {
            if (bytes.Length > Wire.MaxBytes - ExportContentJsonMarginBytes)
                throw new InvalidDataException("too_large");
            return new("ok", Playlist: new(
                "export-m3u8",
                Export: new(playlistId, playlistName, entryCount, skippedCount, Content: text)));
        }

        string dir = Path.GetDirectoryName(outputPath)!;
        string temporary = Path.Combine(dir, $".{Guid.NewGuid():N}.part");
        try
        {
            await File.WriteAllBytesAsync(temporary, bytes, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            File.Move(temporary, outputPath, overwrite: command.Overwrite == true);
        }
        finally
        {
            try { if (File.Exists(temporary)) File.Delete(temporary); }
            catch { }
        }

        return new("ok", Playlist: new(
            "export-m3u8",
            Export: new(playlistId, playlistName, entryCount, skippedCount, OutputPath: outputPath, WrittenBytes: bytes.Length)));
    }

    private async Task<Reply> ImportM3u8Async(PlaylistCommand command, CancellationToken token)
    {
        if (command.Path != null)
        {
            string fullPath = ValidateM3u8Path(command.Path, mustExist: true, overwrite: false);
            bool replace = command.OnConflict == "replace";
            var results = await database.ImportM3u8FilesAsync(
                [fullPath], (_, _) => Task.FromResult(replace), token, localPathPolicy: IsSafeAutomationLocalPath).ConfigureAwait(false);
            if (results.Count == 0) throw new InvalidDataException("storage_error");
            var r = results[0];
            if (r.Status == M3u8ImportStatus.Failed)
                throw new InvalidDataException(r.FailureCode ?? "invalid_m3u8");
            return new("ok", Playlist: new(
                "import-m3u8",
                Import: new(
                    Mode: "file",
                    Status: r.Status.ToString().ToLowerInvariant(),
                    PlaylistId: r.PlaylistId,
                    PlaylistName: r.PlaylistName,
                    EntryCount: r.EntryCount,
                    UnavailableCount: r.UnavailableCount,
                    SourcePath: r.SourcePath,
                    ConflictReason: r.ConflictReason == M3u8ImportConflictReason.None ? null : r.ConflictReason.ToString())));
        }

        string? baseDir = ValidateBaseDirectory(command.BaseDirectory);
        M3u8ImportResult imported;
        try
        {
            imported = await database.ImportM3u8ContentAsync(command.Name!.Trim(), command.Content!, baseDir, token,
                localPathPolicy: IsSafeAutomationLocalPath).ConfigureAwait(false);
        }
        catch (FormatException ex)
        {
            throw new InvalidDataException("invalid_m3u8", ex);
        }

        return new("ok", Playlist: new(
            "import-m3u8",
            Import: new(
                Mode: "text",
                Status: imported.Status.ToString().ToLowerInvariant(),
                PlaylistId: imported.PlaylistId,
                PlaylistName: imported.PlaylistName,
                EntryCount: imported.EntryCount,
                UnavailableCount: imported.UnavailableCount)));
    }

    private async Task<Reply> RemoteListAsync(PlaylistCommand command, CancellationToken token)
    {
        var sources = await ReadRemoteSourcesAsync(token).ConfigureAwait(false);
        if (command.SourceId is not int sourceId)
        {
            return new("ok", Playlist: new("remote-list", RemoteSources: sources));
        }

        if (!sources.Any(s => s.SourceId == sourceId))
            throw new InvalidDataException("remote_source_unavailable");

        var data = await remoteSync.GetPlaylistsAsync(sourceId, token, allowEnroll: false).ConfigureAwait(false);
        var local = data.Local.Select(p => new RemoteLocalPlaylistInfo(
            p.Id, p.Name, p.IsBound, p.CreationOrigin.ToString(), p.IsPendingCreate, p.RemoteGuid)).ToList();
        var remote = data.Remote.Select(p => new RemotePlaylistItemInfo(
            p.Guid, p.Name, p.IsBound, p.IsOwned, p.IsEditable, p.CanPair, p.CanDelete, p.CanImport)).ToList();
        return new("ok", Playlist: new(
            "remote-list",
            RemoteSources: sources,
            SourceId: sourceId,
            AccountKey: OpaqueAccountToken(data.AccountKey),
            RemoteLocalPlaylists: local,
            RemotePlaylists: remote));
    }

    private async Task<Reply> RemotePullAsync(PlaylistCommand command, bool canExposePaths, CancellationToken token)
    {
        int sourceId = command.SourceId!.Value;
        string accountKey = await ResolveAccountKeyAsync(sourceId, command.AccountKey, token).ConfigureAwait(false);
        int pulled = await remoteSync.PullPlaylistsAsync(sourceId, command.RemoteGuids!, accountKey, token).ConfigureAwait(false);
        var playlists = await ReadSummariesAsync(canExposePaths, token).ConfigureAwait(false);
        return new("ok", Playlist: new(
            "remote-pull",
            Playlists: playlists,
            SourceId: sourceId,
            AccountKey: OpaqueAccountToken(accountKey),
            PulledCount: pulled));
    }

    private async Task<Reply> RemotePublishAsync(PlaylistCommand command, bool canExposePaths, CancellationToken token)
    {
        int sourceId = command.SourceId!.Value;
        int playlistId = command.PlaylistId!.Value;
        await RequirePlaylistExistsAsync(playlistId, token).ConfigureAwait(false);
        await remoteSync.PublishPlaylistAsync(sourceId, playlistId, token).ConfigureAwait(false);
        await database.PublishPlaylistChangesAsync(token).ConfigureAwait(false);
        var summary = await ReadSummaryAsync(playlistId, canExposePaths, token).ConfigureAwait(false);
        return new("ok", Playlist: new("remote-publish", Playlist: summary, SourceId: sourceId));
    }

    private async Task<Reply> RemoteBindAsync(PlaylistCommand command, bool canExposePaths, CancellationToken token)
    {
        int sourceId = command.SourceId!.Value;
        int playlistId = command.PlaylistId!.Value;
        await RequirePlaylistExistsAsync(playlistId, token).ConfigureAwait(false);
        await remoteSync.BindPlaylistAsync(sourceId, playlistId, command.RemoteGuid!, command.ChosenName?.Trim(), token)
            .ConfigureAwait(false);
        await database.PublishPlaylistChangesAsync(token).ConfigureAwait(false);
        var summary = await ReadSummaryAsync(playlistId, canExposePaths, token).ConfigureAwait(false);
        return new("ok", Playlist: new("remote-bind", Playlist: summary, SourceId: sourceId));
    }

    private async Task<Reply> RemoteDetachAsync(PlaylistCommand command, bool canExposePaths, CancellationToken token)
    {
        int sourceId = command.SourceId!.Value;
        int playlistId = command.PlaylistId!.Value;
        await RequirePlaylistExistsAsync(playlistId, token).ConfigureAwait(false);
        if (command.RemoteGuid != null)
        {
            string accountKey = await ResolveAccountKeyAsync(sourceId, command.AccountKey, token).ConfigureAwait(false);
            await remoteSync.DetachPlaylistPairAsync(sourceId, playlistId, command.RemoteGuid, accountKey, token)
                .ConfigureAwait(false);
        }
        else
        {
            await remoteSync.DetachPlaylistAsync(sourceId, playlistId, deleteRemote: false, token).ConfigureAwait(false);
        }
        await database.PublishPlaylistChangesAsync(token).ConfigureAwait(false);
        var summary = await ReadSummaryAsync(playlistId, canExposePaths, token).ConfigureAwait(false);
        return new("ok", Playlist: new("remote-detach", Playlist: summary, SourceId: sourceId));
    }

    private async Task<Reply> RemoteDeleteAsync(PlaylistCommand command, bool canExposePaths, CancellationToken token)
    {
        int sourceId = command.SourceId!.Value;
        int playlistId = command.PlaylistId!.Value;
        await RequirePlaylistExistsAsync(playlistId, token).ConfigureAwait(false);
        string accountKey = await ResolveAccountKeyAsync(sourceId, command.AccountKey, token).ConfigureAwait(false);
        await remoteSync.DeletePlaylistPairAsync(sourceId, playlistId, command.RemoteGuid!, accountKey, token)
            .ConfigureAwait(false);
        await database.PublishPlaylistChangesAsync(token).ConfigureAwait(false);
        PlaylistSummaryInfo? summary = null;
        await Db.RunInTransactionAsync(db => summary = ReadSummary(db, playlistId, canExposePaths, token)).ConfigureAwait(false);
        return new("ok", Playlist: new("remote-delete", Playlist: summary, SourceId: sourceId, AccountKey: OpaqueAccountToken(accountKey)));
    }

    private async Task<Reply> RemoteSyncNowAsync(PlaylistCommand command, CancellationToken token)
    {
        int sourceId = command.SourceId!.Value;
        var row = await RequireRemoteSourceAsync(sourceId, token).ConfigureAwait(false);
        if (!row.Enabled || !row.PlaylistsEnabled) throw new InvalidDataException("remote_forbidden");
        bool push = command.Push == true;
        var result = push
            ? await remoteSync.PushNowAsync(sourceId, token).ConfigureAwait(false)
            : await remoteSync.SyncNowAsync(sourceId, token).ConfigureAwait(false);

        if (result.Outcome is not (RemoteSyncOutcome.Succeeded or RemoteSyncOutcome.NoChanges))
        {
            string code = result.Outcome == RemoteSyncOutcome.Cancelled ? "timeout" :
                result.Problem switch
                {
                    nameof(RemoteSyncFailure.UnknownWriteOutcome) => "outcome_unknown",
                    nameof(RemoteSyncFailure.Authentication) => "remote_auth_required",
                    nameof(RemoteSyncFailure.Forbidden) => "remote_forbidden",
                    nameof(RemoteSyncFailure.Connection) => "remote_connection_failed",
                    nameof(RemoteSyncFailure.AccountChanged) => "remote_account_changed",
                    nameof(RemoteSyncFailure.InvalidResponse) => "remote_invalid_response",
                    nameof(RemoteSyncFailure.NotFound) => "not_found",
                    nameof(RemoteSyncFailure.PlaylistChanged) => "state_conflict",
                    _ => "remote_rejected"
                };
            return new(code, Playlist: new(
                "remote-sync",
                SourceId: sourceId,
                Sync: new(sourceId, push, result.Outcome.ToString(), result.Problem)));
        }

        return new("ok", Playlist: new(
            "remote-sync",
            SourceId: sourceId,
            Sync: new(sourceId, push, result.Outcome.ToString(), result.Problem)));
    }

    internal static string? OpaqueAccountToken(string? raw)
        => string.IsNullOrEmpty(raw) ? null : Wire.Digest(raw);

    private async Task<string> ResolveAccountKeyAsync(int sourceId, string? explicitAccountKey, CancellationToken token)
    {
        var row = await RequireRemoteSourceAsync(sourceId, token).ConfigureAwait(false);
        if (!row.Enabled || !row.PlaylistsEnabled) throw new InvalidDataException("remote_forbidden");
        if (string.IsNullOrEmpty(row.AccountKey)) throw new InvalidDataException("remote_auth_required");
        if (!string.IsNullOrEmpty(explicitAccountKey))
        {
            string expectedDigest = Wire.Digest(row.AccountKey);
            if (!string.Equals(explicitAccountKey, expectedDigest, StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(explicitAccountKey, row.AccountKey, StringComparison.Ordinal))
                throw new InvalidDataException("remote_account_changed");
        }
        return row.AccountKey;
    }

    private async Task<RemoteSourceRow> RequireRemoteSourceAsync(int sourceId, CancellationToken token)
    {
        RemoteSourceRow? row = null;
        await Db.RunInTransactionAsync(db =>
        {
            token.ThrowIfCancellationRequested();
            row = db.FindWithQuery<RemoteSourceRow>("""
                SELECT c.SourceId, s.Name, s.Kind, s.Enabled, c.PlaylistsEnabled, c.SyncMode, c.AccountKey
                FROM RemoteSyncSource c
                JOIN WebDavSource s ON s.Id=c.SourceId
                WHERE c.SourceId=?
                """, sourceId);
        }).ConfigureAwait(false);
        return row ?? throw new InvalidDataException("remote_source_unavailable");
    }

    private async Task<List<RemoteSyncSourceSummary>> ReadRemoteSourcesAsync(CancellationToken token)
    {
        List<RemoteSyncSourceSummary> result = [];
        await Db.RunInTransactionAsync(db =>
        {
            token.ThrowIfCancellationRequested();
            var rows = db.Query<RemoteSourceRow>("""
                SELECT c.SourceId, s.Name, s.Kind, s.Enabled, c.PlaylistsEnabled, c.SyncMode, c.AccountKey
                FROM RemoteSyncSource c
                JOIN WebDavSource s ON s.Id=c.SourceId
                WHERE s.Kind IN (?,?,?)
                ORDER BY c.SourceId
                """, RemoteSourceKind.FeiNiu, RemoteSourceKind.Jellyfin, RemoteSourceKind.Navidrome);
            foreach (var r in rows)
            {
                result.Add(new(
                    r.SourceId,
                    r.Name ?? "",
                    r.Kind.ToString(),
                    r.Enabled,
                    r.PlaylistsEnabled,
                    r.SyncMode.ToString(),
                    !string.IsNullOrEmpty(r.AccountKey)));
            }
        }).ConfigureAwait(false);
        return result;
    }

    private async Task RequirePlaylistExistsAsync(int playlistId, CancellationToken token)
    {
        await Db.RunInTransactionAsync(db =>
        {
            token.ThrowIfCancellationRequested();
            if (db.Find<PlayList>(playlistId) is null)
                throw new InvalidDataException("playlist_not_found");
        }).ConfigureAwait(false);
    }

    private async Task<PlaylistSummaryInfo> ReadSummaryAsync(int playlistId, bool canExposePaths, CancellationToken token)
    {
        PlaylistSummaryInfo? summary = null;
        await Db.RunInTransactionAsync(db =>
        {
            token.ThrowIfCancellationRequested();
            summary = ReadSummary(db, playlistId, canExposePaths, token)
                ?? throw new InvalidDataException("playlist_not_found");
        }).ConfigureAwait(false);
        return summary!;
    }

    private async Task<List<PlaylistSummaryInfo>> ReadSummariesAsync(bool canExposePaths, CancellationToken token)
    {
        List<PlaylistSummaryInfo>? list = null;
        await Db.RunInTransactionAsync(db => list = ReadSummaries(db, null, canExposePaths, token)).ConfigureAwait(false);
        return list!;
    }

    internal static string ValidateM3u8Path(string rawPath, bool mustExist, bool overwrite)
    {
        if (string.IsNullOrWhiteSpace(rawPath) || rawPath.Any(char.IsControl) ||
            rawPath.StartsWith(@"\\.\", StringComparison.Ordinal) || rawPath.StartsWith(@"\\?\", StringComparison.Ordinal))
            throw new InvalidDataException("invalid_arguments");
        if (!Path.IsPathFullyQualified(rawPath))
            throw new InvalidDataException("invalid_arguments");

        string full;
        try { full = Path.GetFullPath(rawPath); }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            throw new InvalidDataException("invalid_arguments", ex);
        }

        EnsureLocalDriveNoAds(full);

        string ext = Path.GetExtension(full);
        if (!ext.Equals(".m3u8", StringComparison.OrdinalIgnoreCase) && !ext.Equals(".m3u", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("invalid_arguments");

        string? parent = Path.GetDirectoryName(full);
        if (string.IsNullOrEmpty(parent) || !Directory.Exists(parent))
            throw new InvalidDataException("not_found");
        EnsureNoReparseAncestors(parent);

        if (mustExist)
        {
            if (!File.Exists(full))
                throw new InvalidDataException("not_found");
            var attrs = File.GetAttributes(full);
            if ((attrs & (FileAttributes.ReparsePoint | FileAttributes.Directory)) != 0)
                throw new InvalidDataException("access_denied");
            if (new FileInfo(full).Length > MaxM3u8ImportBytes)
                throw new InvalidDataException("too_large");
        }
        else
        {
            if (Directory.Exists(full))
                throw new InvalidDataException("access_denied");
            if (File.Exists(full))
            {
                var attrs = File.GetAttributes(full);
                if ((attrs & FileAttributes.ReparsePoint) != 0)
                    throw new InvalidDataException("access_denied");
                if (!overwrite)
                    throw new InvalidDataException("file_exists");
            }
        }
        return full;
    }

    internal static string? ValidateBaseDirectory(string? rawDir)
    {
        if (rawDir == null) return null;
        if (string.IsNullOrWhiteSpace(rawDir) || rawDir.Any(char.IsControl) ||
            rawDir.StartsWith(@"\\.\", StringComparison.Ordinal) || rawDir.StartsWith(@"\\?\", StringComparison.Ordinal) ||
            !Path.IsPathFullyQualified(rawDir))
            throw new InvalidDataException("invalid_arguments");

        string full;
        try { full = Path.GetFullPath(rawDir); }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            throw new InvalidDataException("invalid_arguments", ex);
        }
        EnsureLocalDriveNoAds(full);
        if (!Directory.Exists(full))
            throw new InvalidDataException("not_found");
        EnsureNoReparseAncestors(full);
        return full;
    }

    internal static bool IsSafeAutomationLocalPath(string rawPath)
    {
        if (string.IsNullOrWhiteSpace(rawPath) || rawPath.Any(char.IsControl) ||
            rawPath.StartsWith(@"\\.\", StringComparison.Ordinal) || rawPath.StartsWith(@"\\?\", StringComparison.Ordinal) ||
            !Path.IsPathFullyQualified(rawPath))
            return false;

        string full;
        try { full = Path.GetFullPath(rawPath); }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }

        try
        {
            EnsureLocalDriveNoAds(full);
            string? parent = Path.GetDirectoryName(full);
            if (!string.IsNullOrEmpty(parent) && Directory.Exists(parent))
                EnsureNoReparseAncestors(parent);
            if (File.Exists(full) && (File.GetAttributes(full) & FileAttributes.ReparsePoint) != 0)
                return false;
            return true;
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException or ArgumentException)
        {
            return false;
        }
    }

    private static void EnsureLocalDriveNoAds(string full)
    {
        // Reject UNC shares (\\server\share), non-drive roots, and NTFS alternate data streams (: after drive root).
        if (full.Length < 3 || !char.IsAsciiLetter(full[0]) || full[1] != ':' || full[2] != '\\')
            throw new InvalidDataException("access_denied");
        if (full.IndexOf(':', 2) >= 0)
            throw new InvalidDataException("invalid_arguments");
        try
        {
            var drive = new DriveInfo(full[..3]);
            if (drive.DriveType == DriveType.Network)
                throw new InvalidDataException("access_denied");
        }
        catch (InvalidDataException) { throw; }
        catch (Exception ex) when (ex is ArgumentException or IOException)
        {
            throw new InvalidDataException("access_denied", ex);
        }
    }

    private static void EnsureNoReparseAncestors(string directory)
    {
        string? current = directory;
        while (!string.IsNullOrEmpty(current))
        {
            var attrs = File.GetAttributes(current);
            if ((attrs & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException("access_denied");
            string? next = Path.GetDirectoryName(current);
            if (string.Equals(next, current, StringComparison.OrdinalIgnoreCase)) break;
            current = next;
        }
    }

    private sealed class RemoteSourceRow
    {
        public int SourceId { get; set; }
        public string? Name { get; set; }
        public RemoteSourceKind Kind { get; set; }
        public bool Enabled { get; set; }
        public bool PlaylistsEnabled { get; set; }
        public RemoteSyncMode SyncMode { get; set; }
        public string AccountKey { get; set; } = "";
    }
}
