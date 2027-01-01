#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using WinUIMusicPlayer.Services.LastFm;

namespace WinUIMusicPlayer.Services;

/// <summary>Serializes explicit library edits. Playback, dialogs and read projections never take this queue.</summary>
internal sealed partial class MusicActionService(
    ApplicationTasks tasks, MusicIdentityResolver resolver, ITrackMaterializer materializer,
    FavoriteService favorites, IPlaylistWriter playlists, IMusicActionPublisher publisher)
{
    // Capture once per host. A rollback cannot abandon accepted edits or activate a second writer.
    internal const string DisableWritesSwitch = "Sincerus.DisableMusicActionWrites";
    internal bool WritesEnabled { get; } = ReadWritePolicy();

    internal static bool ReadWritePolicy() =>
        !(AppContext.TryGetSwitch(DisableWritesSwitch, out var disabled) && disabled) &&
        Environment.GetEnvironmentVariable("SINCERUS_DISABLE_MUSIC_ACTION_WRITES") != "1";

    internal const int MaxPending = 64;
    internal const int MaxSelection = 200;

    private sealed record Request(MusicActionKind Kind, MusicActionTarget[] Targets, bool Desired,
        PlaylistDestination? Destination, Guid Id, bool Retain, MusicIdentity? ToggleFrom = null);

    private sealed record Work(Request Request, Task<MusicActionResult> Result);
    private readonly Lock _gate = new();
    private readonly List<Work> _pending = [];
    private readonly Dictionary<Guid, Work> _completed = [];
    private readonly Queue<Guid> _recent = [];
    private long _sequence;
    private int _recentItems;

    public MusicActionCapabilities GetCapabilities(MusicActionTarget target)
    {
        if (!WritesEnabled) return new(false, false, false, "WritesDisabled");
        var status = MusicIdentityResolver.Validate(target);
        if (status != MusicActionStatus.Unchanged) return new(false, false, false, status.ToString());
        bool radio = target.Online?.Kind == "radio";
        return new(!radio, radio, !radio);
    }

    public Task<MusicActionResult> SetFavoriteAsync(MusicActionTarget target, bool desired,
        CancellationToken token = default, Guid operationId = default) =>
        Accept(MusicActionKind.Favorite, new[] { target }, desired, null, token, operationId);

    public Task<MusicActionResult> SetFavoritesAsync(IReadOnlyList<MusicActionTarget> targets,
        CancellationToken token = default, Guid operationId = default) =>
        Accept(MusicActionKind.Favorite, targets, true, null, token, operationId);

    public Task<MusicActionResult> SetPinnedAsync(MusicActionTarget target, bool desired,
        CancellationToken token = default, Guid operationId = default) =>
        Accept(MusicActionKind.Pin, new[] { target }, desired, null, token, operationId);

    public Task<MusicActionResult> ToggleAsync(MusicIdentity displayed, CancellationToken token = default,
        Guid operationId = default) =>
        Accept(displayed.Target.Online?.Kind == "radio" ? MusicActionKind.Pin : MusicActionKind.Favorite,
            new[] { displayed.Target }, false, null, token, operationId, displayed);

    public Task<MusicActionResult> AddToPlaylistAsync(IReadOnlyList<MusicActionTarget> selection,
        PlaylistDestination destination, CancellationToken token = default, Guid operationId = default) =>
        Accept(MusicActionKind.AddToPlaylist, selection, false, destination, token, operationId);

    // A transient notification is not the owner of a receipt. Rechecking an unresolved
    // receipt advances its sequence, so one unreadable item cannot hide the next one.
    internal (int Count, Guid Oldest) PendingRecovery()
    {
        lock (_gate)
        {
            MusicActionResult? oldest = null;
            int count = 0;
            foreach (var work in _completed.Values)
            {
                var receipt = work.Result.Result;
                if (!NeedsRecovery(receipt)) continue;
                ++count;
                if (oldest is null || receipt.Sequence < oldest.Sequence) oldest = receipt;
            }
            return (count, oldest?.OperationId ?? Guid.Empty);
        }
    }

    // The caller must explicitly request reconciliation. This entry point never writes a second time.
    public Task<MusicActionResult> RecoverAsync(Guid operationId, CancellationToken token = default)
    {
        if (operationId == Guid.Empty) return Reject(operationId, "UnknownOperation");
        return Register(() => Schedule(null, operationId, token), operationId);
    }

    private Task<MusicActionResult> Accept(MusicActionKind kind, IReadOnlyList<MusicActionTarget> targets,
        bool desired, PlaylistDestination? destination, CancellationToken token, Guid operationId,
        MusicIdentity? toggleFrom = null)
    {
        if (!WritesEnabled) return Reject(operationId, "WritesDisabled");
        if (targets.Count is 0 or > MaxSelection) return Reject(operationId, "SelectionSize");
        if (kind == MusicActionKind.AddToPlaylist && destination is null) return Reject(operationId, "Destination");
        bool retain = operationId != Guid.Empty;
        if (!retain) operationId = Guid.NewGuid();
        var request = new Request(kind, targets.ToArray(), desired, destination, operationId, retain, toggleFrom);
        return Register(() => Schedule(request, operationId, token), operationId);
    }

    private Task<MusicActionResult> Register(Func<Task<MusicActionResult>> start, Guid id)
    {
        Task<MusicActionResult>? result = null;
        if (!tasks.TryRunCommittedAsync(() => result = start(), out var observed))
            return Reject(id, "Stopping");
        return AwaitRegisteredAsync(observed, result!);

        static async Task<MusicActionResult> AwaitRegisteredAsync(Task observed, Task<MusicActionResult> result)
        {
            await observed.ConfigureAwait(false);
            return await result.ConfigureAwait(false);
        }
    }

    private Task<MusicActionResult> Schedule(Request? request, Guid id, CancellationToken token)
    {
        lock (_gate)
        {
            var active = _pending.Find(w => w.Request.Id == id);
            if (active is not null) return MatchReceipt(active, request);
            _completed.TryGetValue(id, out var prior);
            if (prior is not null && (request is not null || !NeedsRecovery(prior.Result.Result)))
                return MatchReceipt(prior, request);
            if (request is null && prior is null) return Reject(id, "UnknownOperation");
            if (_pending.Count >= MaxPending) return Reject(id, "Busy");
            bool recover = request is null;
            request ??= prior!.Request;
            Work[]? earlier = null;
            if (!recover)
            {
                if (_completed.Count - _recent.Count + _pending.Count >= MaxPending) return Reject(id, "Busy");
                if (request.ToggleFrom is { } displayed)
                {
                    request = request with { Desired = request.Kind == MusicActionKind.Pin
                        ? !displayed.Pinned : !displayed.Favorite };
                    // A queued online save may not have a MusicId or SongId until its transaction finishes.
                    if (_pending.Count > 0)
                        earlier = _pending.Where(item => item.Request.Kind == request.Kind).ToArray();
                }
            }

            var previous = _pending.Count == 0 ? Task.CompletedTask : _pending[^1].Result;
            var owner = favorites.Owner;
            long sequence = ++_sequence;
            // TryRunCommittedAsync has admitted the operation. Do no work inline under the lifetime lock.
            var result = Task.Run(() => RunAsync(previous, earlier, request, sequence, owner,
                recover ? prior!.Result.Result : null, token));
            _pending.Add(new(request, result));
            return result;
        }
    }

    private static Task<MusicActionResult> MatchReceipt(Work prior, Request? request)
    {
        if (request is null) return prior.Result;
        var original = prior.Request;
        if (original.Kind != request.Kind || original.Destination != request.Destination ||
            (original.ToggleFrom is null) != (request.ToggleFrom is null) ||
            original.ToggleFrom is null && original.Desired != request.Desired ||
            !original.Targets.AsSpan().SequenceEqual(request.Targets))
            return Reject(request.Id, "OperationMismatch");
        return prior.Result;
    }

    private static bool ToggleDesired(Work[] earlier, MusicIdentity displayed, bool fallback)
    {
        // The FIFO predecessor is complete, so all captured results are ready without blocking the UI.
        for (int i = earlier.Length - 1; i >= 0; --i)
        {
            var pending = earlier[i];
            foreach (var item in pending.Result.Result.Items)
            {
                if (item.Target.Online is { } source && source.SourceId == displayed.Target.Online?.SourceId &&
                    item.Target.Stamp != displayed.Target.Stamp) continue;
                if (!SameTarget(item.Target, displayed.Target) &&
                    !(item.MusicId > 0 && item.MusicId == displayed.MusicId) &&
                    !(item.SongId > 0 && item.SongId == displayed.SongId)) continue;
                if (!MusicRelationWrite.IsCandidate(item)) return !(pending.Result.Result.Desired ?? pending.Request.Desired);
                return pending.Request.Kind == MusicActionKind.Pin ? !item.Pinned : !item.Favorite;
            }
        }
        return fallback;
    }

    private static bool SameTarget(MusicActionTarget a, MusicActionTarget b) =>
        a.MusicId > 0 && a.MusicId == b.MusicId ||
        a.Online is not null && b.Online is not null &&
        MusicIdentityResolver.Normalize(a.Online) == MusicIdentityResolver.Normalize(b.Online);

    private async Task<MusicActionResult> RunAsync(Task previous, Work[]? earlier, Request request, long sequence,
        LastFmStatus owner, MusicActionResult? recovery, CancellationToken token)
    {
        MusicActionResult result;
        try
        {
            await previous.ConfigureAwait(false);
            if (earlier is not null && request.ToggleFrom is { } displayed)
                request = request with { Desired = ToggleDesired(earlier, displayed, request.Desired) };
            result = recovery is null
                ? await ExecuteAsync(request, owner, token).ConfigureAwait(false)
                : await ReconcileAsync(request, recovery, token).ConfigureAwait(false);
            result = result with { Sequence = sequence, OperationId = request.Id };
            if (!HasUnknownCommit(result) && (result.HasChanges || result.RefreshPending))
                result = await PublishAsync(request.Kind, result).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            result = recovery ?? Failure(request, MusicActionStatus.Canceled, "Canceled");
        }
        catch (Exception)
        {
            result = recovery ?? Failure(request, MusicActionStatus.Failed, "Storage");
        }

        // Retries use the intent that actually reached the FIFO writer, even when the
        // second click was made before the first click updated the displayed state.
        result = result with
        {
            Sequence = sequence,
            OperationId = request.Id,
            Desired = request.Destination is null ? request.Desired : null,
            Destination = request.Destination,
            Items = Array.AsReadOnly(result.Items.ToArray())
        };
        lock (_gate)
        {
            _pending.RemoveAll(w => w.Request.Id == request.Id);
            _completed.Remove(request.Id);
            if (NeedsRecovery(result) || request.Retain)
            {
                _completed.Add(request.Id, new(request, Task.FromResult(result)));
                if (!NeedsRecovery(result))
                {
                    _recent.Enqueue(request.Id);
                    _recentItems += request.Targets.Length;
                    while (_recent.Count > MaxPending || _recentItems > MaxSelection * 2)
                        _recentItems -= RemoveReceipt(_recent.Dequeue());
                }
            }
        }
        return result;
    }

    private int RemoveReceipt(Guid id)
    {
        if (!_completed.Remove(id, out var work)) return 0;
        return work.Request.Targets.Length;
    }

    private static Task<MusicActionResult> Reject(Guid id, string reason) =>
        Task.FromResult(new MusicActionResult([], OperationId: id, Rejection: reason));

    private static MusicActionResult Failure(Request request, MusicActionStatus status, string reason) =>
        new(Array.ConvertAll(request.Targets, target => new MusicIdentity(target, target.MusicId, 0,
            false, false, status, Reason: reason)));
}
