#nullable enable
using SQLite;
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace WinUIMusicPlayer.Services;

/// <summary>Revalidate at the relation boundary. A grouping change may alter SongId, never the chosen version.</summary>
internal static class MusicRelationWrite
{
    internal static bool IsCandidate(MusicIdentity item) =>
        item.Status is MusicActionStatus.Unchanged or MusicActionStatus.Applied;

    internal static MusicIdentity[] Resolve(SQLiteConnection tx, IReadOnlyList<MusicIdentity> selection)
    {
        var targets = new MusicActionTarget[selection.Count];
        for (int i = 0; i < targets.Length; i++) targets[i] = selection[i].Target;
        var resolved = OnlineTrackMaterializer.ResolveForWrite(tx, targets);
        for (int i = 0; i < selection.Count; i++)
        {
            if (selection[i].MatchedVersionId == 0) continue;
            CrossSourceMatch.Apply(tx, resolved);
            break;
        }
        var results = new MusicIdentity[selection.Count];
        for (int i = 0; i < results.Length; i++)
        {
            var prior = selection[i];
            if (!IsCandidate(prior))
            {
                results[i] = prior;
                continue;
            }

            var current = resolved[i] with { Materialized = prior.Materialized };
            if (IsCandidate(current) && prior.MatchedVersionId > 0 && current.SongId != prior.SongId)
                current = current with { Status = MusicActionStatus.Stale, Reason = "SongChanged" };
            if (IsCandidate(current) && prior.MusicId > 0 && prior.MusicId != current.MusicId)
                current = current with { Status = MusicActionStatus.Stale, Reason = "VersionChanged" };
            results[i] = current;
        }
        return results;
    }

    internal static MusicActionResult Unknown(MusicActionResult prepared)
    {
        var items = new MusicIdentity[prepared.Items.Count];
        for (int i = 0; i < items.Length; i++)
        {
            var item = prepared.Items[i];
            items[i] = item.Status == MusicActionStatus.Applied
                ? item with { Status = MusicActionStatus.Failed, Reason = "CommitUnknown" }
                : item;
        }
        return prepared with { Items = items };
    }

    // A storage exception before the final cancellation checkpoint rolls the transaction back.
    // Once the callback has completed, the caller needs the exact tentative IDs for read-only reconciliation.
    internal static async Task<MusicActionResult> CommitAsync(SQLiteAsyncConnection database,
        Func<SQLiteConnection, MusicActionResult> write, CancellationToken token)
    {
        MusicActionResult? prepared = null;
        try
        {
            await database.RunInTransactionAsync(tx =>
            {
                token.ThrowIfCancellationRequested();
                var changes = write(tx);
                MusicIdentityResolver.RequireUnchangedPlugins(changes.Items);
                token.ThrowIfCancellationRequested();
                prepared = changes;
            }).ConfigureAwait(false);
        }
        catch (Exception error) when (prepared is not null && error is not OutOfMemoryException)
        {
            return Unknown(prepared);
        }
        return prepared!;
    }
}
