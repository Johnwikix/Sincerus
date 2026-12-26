using System;
using System.IO;
using System.Threading.Tasks;

namespace WinUIMusicPlayer.Services.Automation;

internal static partial class DiscoveryActions
{
    internal static readonly CommandDescription[] Descriptions =
    [
        new("analysis get", Execution.Extension),
        new("analysis missing", Execution.Extension),
        new("analysis retry", Execution.Extension, Access: 3, Mutates: true),
        new("recommend similar", Execution.Extension),
        new("recommend personal", Execution.Extension),
        new("recommend rediscover", Execution.Extension),
        new("recommend explain", Execution.Extension)
    ];

    internal static CommandDescription Describe(Query query, CommandDescription description)
    {
        var command = query.Discovery!;
        command.Validate(query.RequestId);
        if (command.Command != description.Command) throw new InvalidDataException("invalid_arguments");
        return description;
    }

    internal static async Task<Reply> ExecuteAsync(AutomationContext context, IMaintenanceRuntime? runtime)
    {
        var command = context.Query.Discovery!;
        if (command.Command == "analysis retry") return await RetryAsync(context, runtime).ConfigureAwait(false);
        var result = command.Command is "analysis get" or "analysis missing"
            ? await StatusAsync(context, command).ConfigureAwait(false)
            : await RecommendAsync(context, command, runtime).ConfigureAwait(false);
        context.VerifyCacheRoot();
        return new("ok", Discovery: result);
    }

    private static async Task<Reply> RetryAsync(AutomationContext context, IMaintenanceRuntime? runtime)
    {
        if (!context.Online) throw new InvalidDataException("online_required");
        if (runtime == null) throw new InvalidDataException("not_ready");
        string id = context.Query.RequestId!;
        const string action = "analysis retry";
        string digest = Wire.Digest(action);
        Action<bool>? finish = null;
        bool committed = false;
        try
        {
            var reply = await context.WriteAsync(db =>
            {
                if (CollectionReceipts.Find(db, context.Grant, id, digest) is { } saved) return saved.Result;
                var cutoff = DateTime.UtcNow;
                var reservation = runtime.ReserveAnalysisRetry(cutoff);
                finish = reservation.Finish;
                if (reservation.State == "not_ready") throw new InvalidDataException("not_ready");
                return CollectionReceipts.Save(db, context.Grant, id, action, digest,
                    new("ok", Discovery: new(action, State: reservation.State,
                        FailureCutoff: reservation.State == "accepted" ? cutoff : null)), null);
            }).ConfigureAwait(false);
            committed = true;
            return reply;
        }
        finally { finish?.Invoke(committed); }
    }

    private static InvalidDataException Changed() => new("context_changed");
    private static InvalidDataException NotFound() => new("not_found");
}
