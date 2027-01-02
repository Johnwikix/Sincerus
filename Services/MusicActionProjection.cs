#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.Services.RemoteSources;

namespace WinUIMusicPlayer.Services;

/// <summary>Collects realized rows on the UI thread and resolves them in batches. A detached owner accepts no late result.</summary>
public sealed class MusicActionProjection(MusicIdentityResolver resolver, MusicStateIndex state,
    MusicDatabaseService database, ApplicationTasks tasks)
{
    private readonly ConditionalWeakTable<Music, SourceStamp> _stamps = new();
    private readonly Dictionary<object, Lease> _owners = new(ReferenceEqualityComparer.Instance);
    private readonly HashSet<Lease> _pending = [];
    private Task? _scheduled;
    private Task? _reading;
    internal Task PendingRead => _scheduled ?? _reading ?? Task.CompletedTask;
    private long _generation;
    private bool _libraryRefreshPending;
    private bool _newMatchPossible;

    private sealed class Lease(Music[] tracks)
    {
        public Music[] Tracks { get; } = tracks;
        public List<IDisposable> Subscriptions { get; } = [];
        public bool Released;
    }

    // Keep provenance tied to the original object. Never authorize an old card with a replacement account.
    public void Remember(Music music, WebDavSource source)
    {
        if (music.IsEphemeralOnline && source.Id == music.SourceId)
            _stamps.GetValue(music, _ => MusicIdentityResolver.CaptureStamp(source));
    }

    public Task AttachAsync(object owner, IReadOnlyList<Music> songs, CancellationToken token = default)
    {
        if (!token.IsCancellationRequested && songs.Count == 1 &&
            _owners.TryGetValue(owner, out var current) && current.Tracks.Length == 1 &&
            ReferenceEquals(current.Tracks[0], songs[0]) && current.Subscriptions.Count == 1)
            return Task.CompletedTask;

        Detach(owner);
        if (token.IsCancellationRequested || songs.Count == 0) return Task.CompletedTask;
        var lease = new Lease(songs.Count == 1 ? [songs[0]] :
            songs.Distinct<Music>(ReferenceEqualityComparer.Instance).ToArray());
        _owners[owner] = lease;
        if (lease.Tracks.Length == 1 && TryAttachObserved(lease, lease.Tracks[0])) return Task.CompletedTask;
        foreach (var song in lease.Tracks)
            if (song.IsEphemeralOnline && !song.IsLiveStream) song.IsFavoriteUnknown = true;
        _pending.Add(lease);
        // ApplicationTasks yields before executing. All rows realized during this turn share one read.
        return _scheduled ??= tasks.RunAsync(FlushAsync);
    }

    // Reuse only a live, stamped subscription. Invalidate removes every lease first.
    private bool TryAttachObserved(Lease lease, Music music)
    {
        _stamps.TryGetValue(music, out var stamp);
        if (music.IsEphemeralOnline && stamp == null) return false;
        var target = MusicIdentityResolver.FromMusic(music, stamp);
        if (!state.TryGet(target, out var current) || current is null) return false;
        lease.Subscriptions.Add(state.Observe(current, value => Apply(music, value)));
        Apply(music, current);
        return true;
    }

    public void Detach(object owner)
    {
        if (!_owners.Remove(owner, out var lease)) return;
        lease.Released = true;
        _pending.Remove(lease);
        foreach (var subscription in lease.Subscriptions) subscription.Dispose();
        lease.Subscriptions.Clear();
    }

    public void Invalidate()
    {
        _generation++;
        // Drop all prior observations before any new owner can reuse them.
        var active = _owners.ToArray();
        foreach (var (owner, _) in active) Detach(owner);
        foreach (var (owner, lease) in active) _ = AttachAsync(owner, lease.Tracks);
    }

    // A new version may create the first alias for a visible row from a different provider.
    // Existing SongId aliases already received the synchronous state update.
    internal void VersionsAdded(IReadOnlyList<MusicIdentity> items)
    {
        if (_owners.Count == 0) return;
        string? providerId = null;
        for (int i = 0; i < items.Count; i++)
        {
            if (!items[i].Materialized || items[i].Target.Online is not { } key) continue;
            if (providerId != null && !string.Equals(providerId, key.ProviderId, StringComparison.OrdinalIgnoreCase))
            {
                providerId = "";
                break;
            }
            providerId = key.ProviderId;
        }
        if (providerId == null) return;
        foreach (var lease in _owners.Values)
        {
            foreach (var music in lease.Tracks)
            {
                if (music.Id != 0 || music.OnlineTrack is not { IsLiveStream: false } online ||
                    string.Equals(providerId, online.ProviderId, StringComparison.OrdinalIgnoreCase)) continue;
                _newMatchPossible = true;
                LibraryChanged();
                return;
            }
        }
    }

    public void LibraryChanged()
    {
        if (_libraryRefreshPending || _owners.Count == 0) return;
        _libraryRefreshPending = true;
        long previous = state.PublishedSequence;
        _ = tasks.RunAsync(token =>
        {
            _libraryRefreshPending = false;
            // The action publisher updates subscribers in the same Dispatcher turn as the library.
            bool refresh = _newMatchPossible || previous == state.PublishedSequence;
            _newMatchPossible = false;
            if (!token.IsCancellationRequested && refresh) Invalidate();
            return Task.CompletedTask;
        });
    }

    internal async Task<MusicActionTarget[]> CaptureAsync(IReadOnlyList<Music> rows, bool pinCue, CancellationToken token)
    {
        var captured = new MusicActionTarget[rows.Count];
        List<int>? missing = null;
        for (int i = 0; i < rows.Count; ++i)
        {
            var row = rows[i];
            _stamps.TryGetValue(row, out var stamp);
            captured[i] = MusicIdentityResolver.FromMusic(row, stamp, pinCue && row.IsCueTrack);
            if (captured[i].Online is not null && stamp is null) (missing ??= []).Add(i);
        }
        if (missing is null) return captured;
        await database.WhenInitialized.WaitAsync(token);
        var sources = await database.GetRemoteSourcesAsync();
        token.ThrowIfCancellationRequested();
        foreach (int i in missing)
        {
            var target = captured[i];
            var source = sources.Find(s => s.Id == target.Online!.SourceId);
            if (source is null || !OnlineTrackAuthorization.Matches(rows[i], source,
                MusicSourceProviderRegistry.Default.TryGetDescriptor(source.EffectiveProviderId))) continue;
            Remember(rows[i], source);
            if (_stamps.TryGetValue(rows[i], out var stamp)) captured[i] = target with { Stamp = stamp };
        }
        return captured;
    }

    internal Task<IReadOnlyList<MusicIdentity>> ResolveAsync(IReadOnlyList<MusicActionTarget> targets, CancellationToken token)
        => resolver.ResolveManyAsync(targets, token);

    internal bool TryGet(MusicActionTarget target, out MusicIdentity? current) => state.TryGet(target, out current);

    internal bool NeedsRead(Music music) => music.IsFavoriteUnknown;

    internal async Task<bool> ReadAgainAsync(Music music, CancellationToken token)
    {
        // The UI requested a read, never a toggle based on a guessed initial state.
        Task? batch = null;
        var owners = _owners.ToArray();
        // A failed batch can include several still-visible copies. Retry those leases together
        // without disturbing confirmed rows or applying a write to any of the failed items.
        bool attached = false;
        foreach (var (owner, lease) in owners)
        {
            if (!lease.Tracks.Any(static item => item.IsFavoriteUnknown)) continue;
            if (Array.IndexOf(lease.Tracks, music) >= 0) attached = true;
            Detach(owner);
            batch = AttachAsync(owner, lease.Tracks, token);
        }
        if (attached && batch != null) await batch.WaitAsync(token);
        else
        {
            var targets = await CaptureAsync([music], false, token);
            var resolved = await ResolveAsync(targets, token);
            token.ThrowIfCancellationRequested();
            Apply(music, resolved[0]);
        }
        return !music.IsFavoriteUnknown;
    }

    private async Task FlushAsync(CancellationToken token)
    {
        var batch = _scheduled;
        _scheduled = null;
        if (_pending.Count == 0) return;
        _reading = batch;
        var leases = _pending.ToArray();
        _pending.Clear();
        var generation = _generation;
        try
        {
            var tracks = leases.SelectMany(static lease => lease.Tracks).ToArray();
            var targets = await CaptureAsync(tracks, false, token);
            if (token.IsCancellationRequested || generation != _generation) return;
            IReadOnlyList<MusicIdentity> identities;
            long before;
            // A commit can publish while the first observer of a row is awaiting its read.
            // Re-read that batch rather than installing a stale subscription after publication.
            do
            {
                before = state.PublishedSequence;
                identities = await ResolveAsync(targets, token);
                if (token.IsCancellationRequested || generation != _generation || leases.All(static lease => lease.Released)) return;
            }
            while (before != state.PublishedSequence);
            int i = 0;
            foreach (var lease in leases)
            {
                foreach (var music in lease.Tracks)
                {
                    var identity = identities[i++];
                    if (lease.Released || !MusicRelationWrite.IsCandidate(identity)) continue;
                    if (state.TryGet(identity.Target, out var newer)) identity = newer!;
                    lease.Subscriptions.Add(state.Observe(identity, value => Apply(music, value)));
                    Apply(music, identity);
                }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception e)
        {
            // A read failure cannot become an implicit "not liked". A click resolves the identity again.
            System.Diagnostics.Trace.TraceWarning("Music state projection failed ({0}).", e.GetType().Name);
        }
        finally
        {
            if (_reading == batch) _reading = null;
        }
    }

    internal static void Apply(Music music, MusicIdentity identity)
    {
        if (!MusicRelationWrite.IsCandidate(identity)) return;
        music.IsFavorite = identity.Target.Online?.Kind == "radio" ? identity.Pinned : identity.Favorite;
        music.IsFavoriteUnknown = false;
    }
}
