#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using WinUIMusicPlayer.Services.LastFm;

namespace WinUIMusicPlayer.Services;

internal sealed partial class MusicActionService
{
    private async Task<MusicActionResult> ExecuteAsync(Request request, LastFmStatus owner, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (request.Destination is { } destination)
        {
            var status = await playlists.ValidateDestinationAsync(destination, token).ConfigureAwait(false);
            if (status != MusicActionStatus.Unchanged) return Failure(request, status, "Destination");
        }

        // An ambiguous commit must also fence a second request using an alias of the same song.
        if (await HasConflictAsync(request, token).ConfigureAwait(false))
            return Failure(request, MusicActionStatus.Stale, "ReconciliationRequired");

        bool save = request.Kind == MusicActionKind.AddToPlaylist ||
                    request.Kind == MusicActionKind.Favorite && request.Desired;
        var items = save
            ? await materializer.EnsureManyAsync(request.Targets, token).ConfigureAwait(false)
            : await resolver.ResolveManyAsync(request.Targets, token).ConfigureAwait(false);
        if (items.Any(static item => item.Reason == "MaterializeCommitUnknown") ||
            !items.Any(MusicRelationWrite.IsCandidate)) return new(items);
        if (request.ToggleFrom is { MatchedVersionId: > 0 } displayed && items[0].SongId != displayed.SongId)
            return Failure(request, MusicActionStatus.Stale, "SongChanged");
        if (request.Kind == MusicActionKind.Pin && request.Targets[0].Online?.Kind != "radio" ||
            request.Kind == MusicActionKind.Favorite && request.Targets.Length == 1 && request.Targets[0].Online?.Kind == "radio")
            return Failure(request, MusicActionStatus.Unsupported, "Kind");
        if (request.Kind == MusicActionKind.Favorite && !request.Desired && items[0] is { MusicId: 0, MatchedVersionId: 0 })
            return new(items);

        try
        {
            // Materialization has its own commit. Cancellation from here on cannot erase that result.
            token.ThrowIfCancellationRequested();
            return request.Kind switch
            {
                MusicActionKind.Pin => await favorites.SetPinnedAsync(items[0], request.Desired, token).ConfigureAwait(false),
                MusicActionKind.AddToPlaylist =>
                    await playlists.AddToPlaylistAsync(items, request.Destination!, token).ConfigureAwait(false),
                _ when items.Count == 1 =>
                    await favorites.SetFavoriteAsync(items[0], request.Desired, token, owner).ConfigureAwait(false),
                _ => await favorites.SetFavoritesAsync(items, true, token, owner).ConfigureAwait(false)
            };
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            return RelationFailure(items, MusicActionStatus.Canceled, "Canceled");
        }
        catch (MusicSourceChangedException)
        {
            return RelationFailure(items, MusicActionStatus.Stale, "SourceChanged");
        }
        catch (Exception)
        {
            return RelationFailure(items, MusicActionStatus.Failed, "Storage");
        }
    }

    private static MusicActionResult RelationFailure(IReadOnlyList<MusicIdentity> items,
        MusicActionStatus status, string reason) =>
        new(items.Select(item => MusicRelationWrite.IsCandidate(item)
            ? item with { Status = status, Reason = reason } : item).ToArray());

    private async Task<bool> HasConflictAsync(Request request, CancellationToken token)
    {
        List<MusicIdentity>? uncertain = null;
        lock (_gate)
        {
            foreach (var work in _completed.Values)
            {
                var result = work.Result.Result;
                if (!HasUnknownCommit(result)) continue;
                if (request.Destination is not null && work.Request.Destination == request.Destination) return true;
                (uncertain ??= []).AddRange(result.Items);
            }
        }
        if (uncertain is null) return false;

        var candidates = await resolver.ResolveManyAsync(request.Targets, token).ConfigureAwait(false);
        foreach (var item in candidates)
            foreach (var held in uncertain)
                if (SameTarget(item.Target, held.Target) || item.MusicId > 0 && item.MusicId == held.MusicId ||
                    item.SongId > 0 && item.SongId == held.SongId)
                    return true;
        return false;
    }

    private static bool HasUnknownCommit(MusicActionResult result) =>
        result.Items.Any(static item => item.Reason is "CommitUnknown" or "MaterializeCommitUnknown");

    private static bool NeedsRecovery(MusicActionResult result) =>
        result.RefreshPending || HasUnknownCommit(result);

    private async Task<MusicActionResult> ReconcileAsync(Request request, MusicActionResult receipt, CancellationToken token)
    {
        if (receipt.PlaylistId > 0 && HasUnknownCommit(receipt) && request.Kind == MusicActionKind.AddToPlaylist)
            return await playlists.ReconcileAsync(receipt, token).ConfigureAwait(false);

        var latest = await resolver.ResolveManyAsync(request.Targets, token).ConfigureAwait(false);
        var verified = new MusicIdentity[latest.Count];
        for (int i = 0; i < latest.Count; ++i)
        {
            var current = latest[i];
            var original = receipt.Items[i];
            if (original.Reason == "MaterializeCommitUnknown")
            {
                // Phase two never ran. Only a matching mapping can confirm the version, not a relation.
                bool confirmed = MusicRelationWrite.IsCandidate(current) && current.MusicId > 0 &&
                    current.MusicId == original.MusicId && current.Reason != "VersionUnavailable";
                verified[i] = !MusicRelationWrite.IsCandidate(current) ? original : current with
                {
                    Status = MusicActionStatus.Failed,
                    Materialized = confirmed,
                    Reason = confirmed ? "RelationNotWritten" : "NotCommitted"
                };
                continue;
            }
            if (!MusicRelationWrite.IsCandidate(current))
            {
                verified[i] = original.Reason == "CommitUnknown" ? original : current;
                continue;
            }
            if (original.Reason == "CommitUnknown")
            {
                bool actual = request.Kind == MusicActionKind.Pin ? current.Pinned : current.Favorite;
                if (actual != request.Desired || current.MusicId != original.MusicId || current.SongId != original.SongId)
                {
                    // A different current value does not prove that a separate writer never changed it.
                    verified[i] = original;
                    continue;
                }
                original = original with { Status = MusicActionStatus.Applied, Reason = "" };
            }
            verified[i] = original with
            {
                MusicId = current.MusicId, SongId = current.SongId,
                Favorite = current.Favorite, Pinned = current.Pinned
            };
        }
        return receipt with { Items = verified };
    }

    private async Task<MusicActionResult> PublishAsync(MusicActionKind kind, MusicActionResult result)
    {
        if (!result.RefreshPending)
        {
            try { publisher.NotifyCommitted(kind, result); }
            catch (Exception) { result = result with { Rejection = "NotificationFailed" }; }
        }
        try
        {
            await publisher.PublishAsync(kind, result).ConfigureAwait(false);
            return result with { RefreshPending = false };
        }
        catch (Exception)
        {
            // A dispatch can fail after the durable write. Retain a projection-only recovery ticket.
            return result with { RefreshPending = true };
        }
    }
}
