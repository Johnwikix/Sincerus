using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.Services.RemoteSources;
using WinUIMusicPlayer.Services.WebDav;

namespace WinUIMusicPlayer.Services.Automation;

internal static class RemoteAutomation
{
    private const string Delete = "playlists remote-delete";

    internal static async Task<Reply> ExecuteAsync(AutomationContext context)
    {
        var query = context.Query;
        var maintenance = query.Maintenance;
        if (maintenance?.Action == "scan-status")
        {
            int count = await context.ReadAsync(db => int.Parse(BatchSql.Scalar(db, """
                SELECT count(*) FROM AutomationJob WHERE InstanceId=? AND Kind IN ('scan-local','scan-remote')
                  AND State IN ('running','canceling') AND LeaseUntil>unixepoch()
                """, context.Grant.InstanceId)!, CultureInfo.InvariantCulture)).ConfigureAwait(false);
            return new("ok", Maintenance: new("scan-status", ScanStatus: new(null, []), Snapshot: true, ActiveScans: count));
        }

        if (await JobActions.ReceiptAsync(context).ConfigureAwait(false) is { } existing) return existing;
        var database = ((IScanRuntime)context.Runtime!).Database;
        if (maintenance?.Action == "scan-trigger") return await QueueAsync(context, database).ConfigureAwait(false);

        var command = query.Playlist;
        int? id = command?.SourceId ?? maintenance?.SourceId;
        bool network = AutomationCommands.Describe(query).NeedsNetwork;
        if (!context.Online && network && command?.Network != "allow") throw new InvalidDataException("network_required");
        if (command?.Action == "remote-delete" && command.SnapshotToken == null)
            throw new InvalidDataException("plan_required");
        if (context.Online && context.Runtime is MaintenanceAutomationService online &&
            (command != null || maintenance?.Action == "sync-resolve"))
            return await RunAsync(context, database, online.Sync).ConfigureAwait(false);

        // No StartAsync, sign-in flow or ambient subscription. Only an explicitly selected provider may use credentials.
        using var transport = new WebDavTransport();
        var library = new WebDavLibraryService(database, transport, new RemoteAudioCache(), NullLogger<WebDavLibraryService>.Instance);
        var sync = new RemoteSyncService(database, library, new RemoteSyncApi(library), NullLogger<RemoteSyncService>.Instance);
        try
        {
            await sync.LoadAutomationAsync(id, context.Token).ConfigureAwait(false);
            if (command != null && id is int selected)
            {
                var source = await database.GetRemoteSourceAsync(selected).ConfigureAwait(false);
                if (source is not { Enabled: true } || source.Kind == RemoteSourceKind.WebDav)
                    throw new InvalidDataException("remote_source_unavailable");
                if (source.Kind == RemoteSourceKind.Plugin)
                    throw new InvalidDataException("online_required");
                var settings = sync.GetSettings(selected);
                if (!settings.PlaylistsEnabled) throw new InvalidDataException("remote_forbidden");
                if (settings.AccountKey.Length == 0) throw new InvalidDataException("remote_auth_required");
                if (network) RequireProvider(source.Kind, command.Action);
            }
            return await RunAsync(context, database, sync).ConfigureAwait(false);
        }
        finally
        {
            try { await sync.StopAsync().ConfigureAwait(false); }
            finally { await library.StopAsync().ConfigureAwait(false); }
        }
    }

    private static async Task<Reply> RunAsync(AutomationContext context, MusicDatabaseService database, RemoteSyncService sync)
    {
        try
        {
            if (context.Query.Playlist is { } playlist)
                return await PlaylistsAsync(context, database, sync, playlist).ConfigureAwait(false);

            var cmd = context.Query.Maintenance!;
            var token = context.Token;
            var sources = (await database.GetRemoteSourcesAsync().ConfigureAwait(false))
                .Where(s => s.Kind is RemoteSourceKind.Jellyfin or RemoteSourceKind.Navidrome or RemoteSourceKind.FeiNiu &&
                    (cmd.SourceId == null || cmd.SourceId == s.Id))
                .OrderBy(s => s.Id).ToList();
            if (cmd.SourceId != null && sources.Count == 0) throw new InvalidDataException("remote_source_unavailable");
            if (cmd.Action == "sync-status")
            {
                if (cmd.View != "saved") throw new InvalidDataException("online_required");
                List<SyncSourceStatusInfo> result = [];
                foreach (var source in sources)
                {
                    var cfg = sync.GetSettings(source.Id);
                    var state = sync.GetStatus(source.Id);
                    result.Add(new(source.Id, source.Name ?? "", source.Kind.ToString(), source.Enabled, cfg.FavoritesEnabled,
                        cfg.PlaylistsEnabled, cfg.PlaybackEnabled, cfg.SyncMode.ToString(), null, state.Pending, state.Conflicts,
                        state.PlaybackPending, state.PlaybackUncertain, state.PlaybackUnsent,
                        state.LastSuccessUtc?.ToString("O", CultureInfo.InvariantCulture)));
                }
                return new("ok", Maintenance: new(cmd.Action, SyncStatuses: result, Snapshot: true));
            }
            if (cmd.Action == "sync-resolve")
            {
                int id = cmd.SourceId!.Value;
                var cfg = sync.GetSettings(id);
                if (cmd.Revision == null) throw new InvalidDataException("state_conflict");
                if (!sources.Single().Enabled || !cfg.Enabled || cfg.AccountKey.Length == 0)
                    throw new InvalidDataException("remote_forbidden");
                var resolution = cmd.Resolution switch
                {
                    "keep-local" => RemoteIssueResolution.KeepLocal,
                    "use-remote" => RemoteIssueResolution.UseRemote,
                    _ => RemoteIssueResolution.Retry
                };
                if (!await sync.ResolveIssueAsync(id, cmd.IssueId!.Value, resolution, token, cmd.Revision).ConfigureAwait(false))
                    throw new InvalidDataException("state_conflict");
                return new("ok", Maintenance: new(cmd.Action, IssueResolved: true, ResolutionState: "accepted"));
            }

            string scope = $"issues.{cmd.SourceId}";
            int limit = cmd.Limit ?? 100;
            int first = 0;
            long after = 0;
            if (cmd.Cursor != null)
            {
                var pair = AutomationCursor.Decode(context.Grant, scope, cmd.Cursor).Split('.');
                if (pair.Length != 2 || !int.TryParse(pair[0], out first) || !long.TryParse(pair[1], out after))
                    throw new InvalidDataException("invalid_cursor");
            }
            List<SyncIssueInfo> issues = [];
            string? next = null;
            foreach (var source in sources)
            {
                if (source.Id < first || cmd.SourceId == null && !sync.GetSettings(source.Id).Enabled) continue;
                var rows = await sync.GetIssuesAsync(source.Id, token, first == source.Id ? after : 0, limit + 1 - issues.Count)
                    .ConfigureAwait(false);
                foreach (var row in rows)
                {
                    if (issues.Count == limit)
                    {
                        var last = issues[^1];
                        next = AutomationCursor.Encode(context.Grant, scope, $"{last.SourceId}.{last.IssueId}");
                        break;
                    }
                    issues.Add(new(source.Id, row.Id, row.Kind, row.Title, row.CanKeepLocal, row.CanUseRemote, row.CanRetry,
                        row.SongId > 0 ? row.SongId : null, row.LocalPlaylistId > 0 ? row.LocalPlaylistId : null,
                        row.RemoteGuid, row.Revision));
                }
                if (next != null) break;
            }
            return new("ok", Maintenance: new(cmd.Action, SyncIssues: issues, Snapshot: true, Cursor: next));
        }
        catch (RemoteSyncException ex) { throw PlaylistAutomationService.MapRemoteSyncException(ex); }
    }

    private static async Task<Reply> PlaylistsAsync(AutomationContext context, MusicDatabaseService database,
        RemoteSyncService sync, PlaylistCommand command)
    {
        var host = new PlaylistAutomationService(database, sync);
        var grant = context.Grant;
        var token = context.Token;
        if (command.SourceId is not int id) return await host.ExecuteAsync(command, grant, token).ConfigureAwait(false);
        var settings = sync.GetSettings(id);
        var source = await database.GetRemoteSourceAsync(id).ConfigureAwait(false);
        if (source is not { Enabled: true }) throw new InvalidDataException("remote_source_unavailable");
        if (settings.AccountKey.Length == 0) throw new InvalidDataException("remote_auth_required");
        if (!settings.PlaylistsEnabled) throw new InvalidDataException("remote_forbidden");
        if (command.Action is "remote-delete" or "remote-list")
        {
            var list = await host.ExecuteAsync(new PlaylistCommand("remote-list", SourceId: id), grant, token).ConfigureAwait(false);
            string digest = Wire.Digest(JsonSerializer.Serialize(list, AutomationJson.Default.Reply));
            string scope = $"list.{id}.{settings.Revision}.{source.ConfigurationRevision}.{digest}";
            long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            if (command.Action == "remote-list")
                return list with { Playlist = list.Playlist! with
                {
                    SnapshotToken = AutomationCursor.Encode(grant, scope, (now + 900).ToString(CultureInfo.InvariantCulture))
                }};
            if (list.Playlist!.AccountKey != command.AccountKey ||
                PlaylistAutomationService.OpaqueAccountToken(settings.AccountKey) != command.AccountKey)
                throw new InvalidDataException("remote_account_changed");
            string stamp;
            try { stamp = AutomationCursor.Decode(grant, scope, command.SnapshotToken!); }
            catch (InvalidDataException) { throw new InvalidDataException("plan_changed"); }
            if (!long.TryParse(stamp, CultureInfo.InvariantCulture, out long until) || until <= now)
                throw new InvalidDataException("plan_expired");
            var remote = list.Playlist.RemotePlaylists!.Find(p => p.Guid == command.RemoteGuid && p.IsBound && p.CanDelete);
            var local = list.Playlist.RemoteLocalPlaylists!.Find(p => p.Id == command.PlaylistId && p.RemoteGuid == command.RemoteGuid);
            if (remote == null || local == null) throw new InvalidDataException("remote_forbidden");
            var impact = new PlaylistResult("remote-delete", SourceId: id, AccountKey: command.AccountKey,
                RemoteLocalPlaylists: [local], RemotePlaylists: [remote]);
            Reply? result = null;
            await sync.DeletePlaylistPairAsync(id, local.Id, remote.Guid, settings.AccountKey, token, (db, left, right) =>
            {
                context.Verify();
                if (DateTimeOffset.UtcNow.ToUnixTimeSeconds() >= until) throw new InvalidDataException("plan_expired");
                RemoteSyncStore.RequireCurrent(db, settings, source.ConfigurationRevision, source.Kind);
                string baseline = Wire.Digest($"{scope}|{local.Id}|{Wire.Digest(remote.Guid)}|{command.SnapshotToken}|{left}|{right}");
                if (command.Apply != true)
                {
                    var plan = AutomationPlan.Create(grant, Delete, baseline);
                    result = new("ok", DryRun: true, Playlist: impact with { State = "preview", PlanHash = plan.PlanHash,
                        PlanToken = plan.PlanToken, ExpiresAt = plan.ExpiresAt });
                    return false;
                }
                AutomationPlan.Check(grant, Delete, baseline, command.PlanHash, command.PlanToken);
                result = CollectionReceipts.Save(db.Handle, grant, context.Query.RequestId!, Delete,
                    JobActions.Digest(context.Query), new("ok", Playlist: impact with { State = "pending" }), null);
                return true;
            }).ConfigureAwait(false);
            if (command.Apply == true && context.Online)
            {
                sync.RequestSync(id);
                await database.PublishPlaylistChangesAsync(token).ConfigureAwait(false);
            }
            return result ?? throw new InvalidDataException("state_conflict");
        }

        var reply = await host.ExecuteAsync(command, grant, token).ConfigureAwait(false);
        if (reply.Playlist is not { } info) return reply;
        if (command.Action == "remote-publish")
            return reply with { Playlist = info with { State = "pending" } };
        if (command.Action == "remote-pull")
            return reply with { Playlist = info with { SkippedCount = command.RemoteGuids!.Length - info.PulledCount,
                ConflictCount = sync.GetStatus(id).Conflicts } };
        if (command.Action != "remote-sync") return reply;
        List<string> included = ["playlists"];
        if (settings.FavoritesEnabled) included.Add("favorites");
        if (context.Online && settings.PlaybackEnabled) included.Add("playback");
        // Providers may require a later observation before a successful rename or ownership change is certain.
        // Preserve the provider outcome and never replay mutations merely to turn Partial into Succeeded.
        int conflicts = sync.GetStatus(id).Conflicts;
        bool pending = info.Sync is { Outcome: nameof(RemoteSyncOutcome.Partial), Problem: null };
        string code = pending ? conflicts == 0 ? "ok" : "state_conflict" : reply.Code;
        return reply with
        {
            Code = code,
            Playlist = info with
            {
                State = pending ? "pending" : code == "ok" ? "finished" : "failed",
                ConflictCount = conflicts, SyncScope = included.ToArray()
            }
        };
    }

    private static void RequireProvider(RemoteSourceKind kind, string action)
    {
        if (kind is RemoteSourceKind.Jellyfin or RemoteSourceKind.Navidrome or RemoteSourceKind.FeiNiu ||
            kind == RemoteSourceKind.WebDav && action == "scan-trigger") return;
        throw new InvalidDataException("online_required");
    }

    private static JobPlan RemoteRoot(WebDavSource source) =>
        new("remote." + Wire.Digest($"{source.Id}|{source.ConfigurationRevision}|{source.Kind}"),
            source.Id.ToString(CultureInfo.InvariantCulture));

    private static async Task<Reply> QueueAsync(AutomationContext context, MusicDatabaseService database)
    {
        var command = context.Query.Maintenance!;
        if (command.Scope == null && command.SourceId == null) throw new InvalidDataException("invalid_arguments");
        if (command.Network != "allow") throw new InvalidDataException("network_required");
        var plans = command.Scope == "all" ? await ScanActions.PlanAsync(context).ConfigureAwait(false) : [];
        var folders = plans.Select(ScanActions.FolderId).ToList();
        List<int> ids = [];
        foreach (var source in await database.GetRemoteSourcesAsync().ConfigureAwait(false))
        {
            if (!source.Enabled || command.SourceId != null && command.SourceId != source.Id) continue;
            if (!context.Online) RequireProvider(source.Kind, "scan-trigger");
            ids.Add(source.Id);
            plans.Add(RemoteRoot(source));
        }
        if (ids.Count == 0 && command.SourceId != null) throw new InvalidDataException("remote_source_unavailable");
        Reply Describe(Reply response) => response with { Maintenance = new("scan-trigger",
            ScanTrigger: new(plans.Count != 0, command.Scope ?? "remote-source", folders, ids)) };
        if (plans.Count == 0) return Describe(new("ok"));
        return await JobActions.AcceptAsync(context, "scan-remote", "scan-local", plans, decorate: Describe).ConfigureAwait(false);
    }

    internal static async Task<JobOutcome> StepAsync(AutomationContext context, JobLease work)
    {
        int id = int.Parse(work.Plan.Payload, CultureInfo.InvariantCulture);
        if (work.Payload.Maintenance?.Network != "allow") throw new UnauthorizedAccessException();
        var database = ((IScanRuntime)context.Runtime!).Database;
        var source = await database.GetRemoteSourceAsync(id).ConfigureAwait(false);
        if (source is not { Enabled: true } || RemoteRoot(source) != work.Plan)
            return new("planned", Error: "state_conflict");
        if (!context.Online) RequireProvider(source.Kind, "scan-trigger");
        await work.UpdateAsync("prepared").ConfigureAwait(false);
        await work.UpdateAsync("publishing", work.Plan.Fingerprint).ConfigureAwait(false);
        WebDavScanStatus? state;
        if (context.Runtime is MaintenanceAutomationService online)
        {
            state = await online.Library.ScanAutomationAsync(source, context.Token).ConfigureAwait(false);
        }
        else
        {
            using var transport = new WebDavTransport();
            var library = new WebDavLibraryService(database, transport, new RemoteAudioCache(), NullLogger<WebDavLibraryService>.Instance);
            try
            {
                state = await library.ScanAutomationAsync(source, context.Token).ConfigureAwait(false);
            }
            finally { await library.StopAsync().ConfigureAwait(false); }
        }
        context.Token.ThrowIfCancellationRequested();
        if (state is null || state.Error == "SourceUnavailable")
            return new("publishing", Error: "state_conflict");
        var report = new RemoteSourceBriefInfo(id, source.Name ?? "", source.Kind.ToString(), true, source.ScanOnStartup,
            ScanPhase: state.Phase, ScanFound: state.Found, ScanTagged: state.Tagged);
        var data = JsonSerializer.SerializeToElement(report, AutomationJson.Default.RemoteSourceBriefInfo);
        if (state.Phase != "Completed")
            return new("publishing", data, Error: state.Error switch
            {
                "AuthenticationFailed" => "remote_auth_required",
                "Forbidden" or "AccessDenied" => "remote_forbidden",
                "NotFound" => "not_found",
                "RateLimited" => "remote_rate_limited",
                _ => "remote_connection_failed"
            });
        await work.UpdateAsync("verified").ConfigureAwait(false);
        return new("recorded", data);
    }
}
