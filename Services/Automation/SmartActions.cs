using System;
using System.IO;
using System.Text.Json;
using System.Threading.Tasks;
using SQLitePCL;

namespace WinUIMusicPlayer.Services.Automation;

internal static partial class SmartActions
{
    internal static async Task<Reply> ExecuteAsync(AutomationContext context)
    {
        var query = context.Query;
        var command = query.Smart! with { Name = query.Smart.Name?.Trim() };
        var grant = context.Grant;
        var token = context.Token;
        if (command.Get)
            return await context.ReadAsync(db => new Reply("ok", Smart: Inspect(
                Load(db, command.PlaylistId!.Value, grant, token) ?? throw new InvalidDataException("not_found"))))
                .ConfigureAwait(false);

        string request = Wire.Digest("smart/1|" + JsonSerializer.Serialize(command, AutomationJson.Default.SmartCommand));
        if (query.RequestId is { } id)
        {
            var saved = await context.ReadAsync(db => CollectionReceipts.Find(db, grant, id, request)).ConfigureAwait(false);
            if (saved != null) return saved.Result;
        }

        long asOf = command.Apply ? AutomationPlan.ReferenceTime(grant, command.PlanHash!, command.PlanToken!) :
            DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        string? stamp = null;
        using var file = command.Input == null ? null : AutomationIdentity.HoldAudio(command.Input, context.Local, out stamp);
        SmartRule? supplied = command.Generate || command.Set ? ReadRule(command, file) : null;
        string parameters = JsonSerializer.Serialize(command with { Apply = false, PlanHash = null, PlanToken = null },
            AutomationJson.Default.SmartCommand);
        bool publish = false;

        Reply Run(sqlite3 db)
        {
            if (query.RequestId is { } key && CollectionReceipts.Find(db, grant, key, request) is { } existing)
                return existing.Result;
            var previous = command.Generate ? null : Load(db, command.PlaylistId!.Value, grant, token)
                ?? throw new InvalidDataException(command.Apply ? "plan_changed" : "not_found");
            var rule = supplied ?? previous!.Rule;
            string schedule = command.Schedule ?? previous?.Schedule ?? "manual";
            bool dynamic = command.Dynamic || previous != null;
            Selection? selection = null;
            SmartResult result;
            if (command.Detach)
            {
                result = Inspect(previous!) with { Dynamic = false, NextTrigger = null, Changed = false, AsOf = asOf };
            }
            else
            {
                CheckMaterialization(db, command, previous, rule, dynamic);
                selection = Select(db, rule, asOf, token);
                result = Diff(previous, rule, schedule, dynamic, selection, asOf);
            }

            // 将歌单本身、旧规则、无截断的目标顺序及输入来源一起绑定。旧回执已在读取文件前检查。
            string baseline = Wire.Digest(string.Join('\0', "smart/1", parameters, stamp, asOf.ToString(System.Globalization.CultureInfo.InvariantCulture),
                AutomationPlaylistEdits.Revision(db, command.PlaylistId, token),
                previous == null ? "" : JsonSerializer.Serialize(Inspect(previous), AutomationJson.Default.SmartResult),
                JsonSerializer.Serialize(result, AutomationJson.Default.SmartResult),
                selection == null ? "" : JsonSerializer.Serialize(selection.Tracks.ToArray(), AutomationJson.Default.SmartTrackArray)));
            if (!command.Apply)
            {
                var proof = AutomationPlan.Create(grant, command.Command, baseline, asOf);
                return new("ok", DryRun: true, Smart: result with
                {
                    PlanHash = proof.PlanHash, PlanToken = proof.PlanToken, ExpiresAt = proof.ExpiresAt
                });
            }

            AutomationPlan.Check(grant, command.Command, baseline, command.PlanHash, command.PlanToken);
            if (file != null && AutomationIdentity.Stamp(file, command.Input!) != stamp)
                throw new InvalidDataException("plan_changed");
            token.ThrowIfCancellationRequested();
            LibraryCompact.RequireWriteGrant(grant);
            if (command.Detach)
                BatchSql.RequireOne(db, "DELETE FROM SmartPlaylistRule WHERE PlaylistId=?", command.PlaylistId);
            else
                result = Materialize(db, grant, result, selection!, command.Name, token);
            publish = result.Changed == true;
            var reply = new Reply("ok", Smart: result, Publication: publish ? "next_start" : null,
                Revision: AutomationPlaylistEdits.Revision(db, result.PlaylistId, token));
            LibraryCompact.RequireWriteGrant(grant);
            token.ThrowIfCancellationRequested();
            return CollectionReceipts.Save(db, grant, query.RequestId!, command.Command, request, reply, null);
        }

        if (!command.Apply) return await context.ReadAsync(Run).ConfigureAwait(false);
        Reply committed;
        using (await context.EnterMaintenanceAsync().ConfigureAwait(false))
            committed = await context.WriteAsync(Run).ConfigureAwait(false);
        if (!context.Online) return committed;
        try
        {
            // 仅规则或调度变动也要唤醒调度器，只有新建或条目变化才发布 UI 和同步通知。
            bool applied = await context.PublishSmartAsync(publish ? committed.Smart!.PlaylistId!.Value : 0,
                command.Generate).ConfigureAwait(false);
            if (applied && publish)
            {
                var updated = committed with { Publication = "applied" };
                return await context.WriteAsync(db =>
                {
                    BatchSql.RequireOne(db, """
                        UPDATE AutomationReceipt SET Result=? WHERE InstanceId=? AND RequestId=? AND Digest=?
                        """, CollectionReceipts.Serialize(updated), grant.InstanceId, query.RequestId, request);
                    return updated;
                }).ConfigureAwait(false);
            }
        }
        catch (Exception) { /* 事务已提交，保留回执中的保守发布状态。 */ }
        return committed;
    }

    private static void CheckMaterialization(sqlite3 db, SmartCommand command, State? previous, SmartRule rule, bool dynamic)
    {
        if (previous?.CurrentBlock is "remote_bound" or "manual_edit" ||
            previous?.CurrentBlock == "source_unavailable" && !command.Set ||
            dynamic && (command.Generate || command.Set) && SourceUnavailable(db, rule))
            throw new InvalidDataException(command.Apply ? "plan_changed" : "state_conflict");
    }
}
