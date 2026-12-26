using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using SQLite;
using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.Services.RemoteSources;

namespace WinUIMusicPlayer.Services.Automation;

public sealed class PlaylistAutomationService(MusicDatabaseService database, RemoteSyncService remoteSync)
{
    [DynamicDependency(DynamicallyAccessedMemberTypes.All, typeof(RemoteSourceRow))]
    internal async Task<Reply> ExecuteAsync(PlaylistCommand command, Registration grant, CancellationToken token)
    {
        bool canExposePaths = grant.Access == 2 && grant.Policy.WriteUntil > DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        try
        {
            return command.Action switch
            {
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

    internal static InvalidDataException MapRemoteSyncException(RemoteSyncException ex) => new(ex.Failure switch
    {
        RemoteSyncFailure.Authentication => "remote_auth_required",
        RemoteSyncFailure.Forbidden => "remote_forbidden",
        RemoteSyncFailure.NotFound => "not_found",
        RemoteSyncFailure.AccountChanged => "remote_account_changed",
        RemoteSyncFailure.Connection => "remote_connection_failed",
        RemoteSyncFailure.RateLimited => "remote_rate_limited",
        RemoteSyncFailure.PlaylistChanged => "state_conflict",
        RemoteSyncFailure.Rejected => "remote_rejected",
        RemoteSyncFailure.InvalidResponse => "remote_invalid_response",
        RemoteSyncFailure.UnknownWriteOutcome => "outcome_unknown",
        _ => "remote_rejected"
    }, ex);

    private SQLiteAsyncConnection Db => database.GetDbConnection();

    internal Task PrepareImportAsync(Query query, CollectionOperation op, CancellationToken token) =>
        database.PreparePlaylistImportAsync(op, token);

    internal async Task PublishAsync(Query query, Reply result, CollectionOperation op)
    {
        if (query.Playlist?.Action == "import-m3u8")
        {
            if (op.State is AutomationPlaylistEdits.ImportPlan { Publish: { } publish } && result.Playlist?.Import is { } import)
                await publish(import).ConfigureAwait(false);
            return;
        }
        if (result.Playlist is { AddedEntryIds.Count: 0, Action: "add-tracks" } or { RemovedCount: 0 } or { UpdatedCount: 0 })
            return;
        try
        {
            if (query.Playlist?.Action != "reorder") database.NotifyRemoteSyncDataChanged();
        }
        finally
        {
            await database.PublishPlaylistChangesAsync().ConfigureAwait(false);
        }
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
        await Db.RunInTransactionAsync(db => summary = AutomationCollectionQueries.ReadSummary(db.Handle, playlistId, canExposePaths, token)).ConfigureAwait(false);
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
                    nameof(RemoteSyncFailure.RateLimited) => "remote_rate_limited",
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
            summary = AutomationCollectionQueries.ReadSummary(db.Handle, playlistId, canExposePaths, token)
                ?? throw new InvalidDataException("playlist_not_found");
        }).ConfigureAwait(false);
        return summary!;
    }

    private async Task<List<PlaylistSummaryInfo>> ReadSummariesAsync(bool canExposePaths, CancellationToken token)
    {
        List<PlaylistSummaryInfo>? list = null;
        await Db.RunInTransactionAsync(db => list = AutomationCollectionQueries.ReadSummaries(db.Handle, null, canExposePaths, token)).ConfigureAwait(false);
        return list!;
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
