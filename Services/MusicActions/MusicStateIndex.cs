#nullable enable
using System;
using System.Collections.Generic;
using System.Threading;

namespace WinUIMusicPlayer.Services;

/// <summary>
/// 仅索引当前有订阅的状态。宿主在 UI 线程提交和通知，后台读取只取得不可变快照。
/// 具体版本、临时在线键和逻辑歌曲各自建索引，解除最后一个订阅后不保留数据。
/// </summary>
public sealed class MusicStateIndex
{
    private readonly object _gate = new();
    private readonly Dictionary<int, HashSet<Subscription>> _versions = [];
    private readonly Dictionary<int, HashSet<Subscription>> _songs = [];
    private readonly Dictionary<OnlineReference, HashSet<Subscription>> _online = [];
    private readonly HashSet<Subscription> _active = [];
    // One shared publication watermark, independent of the number of released screens and keys.
    private long _published = -1;
    internal long PublishedSequence { get { lock (_gate) return _published; } }

    private readonly record struct OnlineReference(OnlineKey Key, SourceStamp Stamp);

    private sealed class Subscription(MusicStateIndex owner, MusicIdentity initial, Action<MusicIdentity> notify)
        : IDisposable
    {
        public MusicIdentity Current = initial;
        public readonly OnlineReference? Reference = ReferenceOf(initial.Target);
        public Action<MusicIdentity>? Notify = notify;
        public long Sequence = -1;
        public bool RetryDelivery;

        public void Dispose() => owner.Remove(this);
    }

    private static OnlineReference? ReferenceOf(MusicActionTarget target) =>
        target is { Online: { } key, Stamp: { } stamp } ? new(MusicIdentityResolver.Normalize(key), stamp) : null;

    public int Count { get { lock (_gate) return _active.Count; } }

    public IDisposable Observe(MusicIdentity initial, Action<MusicIdentity> notify)
    {
        ArgumentNullException.ThrowIfNull(initial);
        ArgumentNullException.ThrowIfNull(notify);
        if (MusicIdentityResolver.Validate(initial.Target) != MusicActionStatus.Unchanged)
            throw new ArgumentException("A stable version or online key is required.", nameof(initial));
        var subscription = new Subscription(this, initial, notify);
        lock (_gate)
        {
            subscription.Sequence = _published;
            _active.Add(subscription);
            if (subscription.Reference is { } reference) Add(_online, reference, subscription);
            AddMappings(subscription);
        }
        return subscription;
    }

    public bool TryGet(MusicActionTarget target, out MusicIdentity? current)
    {
        current = null;
        if (MusicIdentityResolver.Validate(target) != MusicActionStatus.Unchanged) return false;
        lock (_gate)
        {
            var group = ReferenceOf(target) is { } reference
                ? _online.GetValueOrDefault(reference)
                : _versions.GetValueOrDefault(target.MusicId);
            if (group is null) return false;
            long latest = long.MinValue;
            foreach (var item in group)
            {
                if (!Confirmed(item.Current) || item.Sequence <= latest ||
                    (target.MusicId != 0 && item.Current.MusicId != target.MusicId)) continue;
                current = item.Current;
                latest = item.Sequence;
            }
            if (current is null) return false;
            if (current.Target != target) current = current with { Target = target };
            return true;
        }
    }

    public void Apply(IReadOnlyList<MusicIdentity> identities, long sequence)
    {
        List<(Subscription Item, MusicIdentity Value)>? changes = null;
        lock (_gate)
        {
            _published = Math.Max(_published, sequence);
            if (_active.Count == 0) return;
            var touched = new Dictionary<Subscription, MusicIdentity>();
            foreach (var identity in identities)
            {
                if (!Confirmed(identity)) continue;
                if (identity.SongId > 0 && _songs.TryGetValue(identity.SongId, out var aliases))
                {
                    foreach (var item in aliases)
                        touched.TryAdd(item, item.Current with { Favorite = identity.Favorite });
                }
                if (identity.MusicId > 0 && _versions.TryGetValue(identity.MusicId, out var versions))
                    foreach (var item in versions) touched[item] = identity;
                if (ReferenceOf(identity.Target) is { } key && _online.TryGetValue(key, out var online))
                    foreach (var item in online) touched[item] = identity;
            }

            foreach (var (item, value) in touched)
            {
                if (sequence < item.Sequence) continue;
                if (item.Reference is { } reference && value.Target.Online is not null &&
                    ReferenceOf(value.Target) != reference) continue;
                item.Sequence = sequence;
                var previous = item.Current;
                if (previous.MusicId == value.MusicId && previous.SongId == value.SongId &&
                    previous.Favorite == value.Favorite && previous.Pinned == value.Pinned && Confirmed(previous))
                {
                    if (item.RetryDelivery) (changes ??= []).Add((item, previous));
                    continue;
                }
                RemoveMappings(item);
                item.Current = new(previous.Target, value.MusicId, value.SongId, value.Favorite, value.Pinned);
                AddMappings(item);
                (changes ??= []).Add((item, item.Current));
            }
        }
        NotifyChanges(changes);
    }

    public IReadOnlyList<MusicActionTarget> Invalidate(IEnumerable<int>? musicIds = null, int? sourceId = null)
    {
        var ids = musicIds is null ? null : new HashSet<int>(musicIds);
        var reload = new HashSet<MusicActionTarget>();
        List<(Subscription Item, MusicIdentity Value)>? changes = null;
        lock (_gate)
        {
            foreach (var item in _active)
            {
                if ((ids is not null || sourceId.HasValue) &&
                    ids?.Contains(item.Current.MusicId) != true &&
                    (!sourceId.HasValue || item.Reference?.Key.SourceId != sourceId)) continue;
                reload.Add(item.Current.Target);
                if (sourceId.HasValue && item.Reference?.Key.SourceId == sourceId)
                {
                    // Old-instance observers must never be rebound by a late local or online publication.
                    item.Sequence = long.MaxValue;
                    RemoveMappings(item);
                }
                if (item.Current.Status == MusicActionStatus.Stale) continue;
                RemoveMappings(item);
                item.Current = item.Current with { Status = MusicActionStatus.Stale, Reason = "Invalidated" };
                // Keep the version reverse lookup so a fresh read can rebind this observer after a split.
                if (item.Current.MusicId > 0 && item.Sequence != long.MaxValue) Add(_versions, item.Current.MusicId, item);
                (changes ??= []).Add((item, item.Current));
            }
        }
        NotifyChanges(changes);
        return (MusicActionTarget[])[.. reload];
    }

    private static bool Confirmed(MusicIdentity value) =>
        value.Status is MusicActionStatus.Unchanged or MusicActionStatus.Applied;

    private static void NotifyChanges(List<(Subscription Item, MusicIdentity Value)>? changes)
    {
        if (changes is null) return;
        List<Exception>? errors = null;
        foreach (var (item, value) in changes)
        {
            if (!ReferenceEquals(value, item.Current)) continue;
            try
            {
                item.RetryDelivery = false;
                Volatile.Read(ref item.Notify)?.Invoke(value);
            }
            catch (Exception error)
            {
                if (ReferenceEquals(value, item.Current)) item.RetryDelivery = true;
                (errors ??= []).Add(error);
            }
        }
        if (errors is not null) throw new AggregateException(errors);
    }

    private void Remove(Subscription item)
    {
        lock (_gate)
        {
            if (!_active.Remove(item)) return;
            Volatile.Write(ref item.Notify, null);
            if (item.Reference is { } reference) Drop(_online, reference, item);
            RemoveMappings(item);
        }
    }

    private void AddMappings(Subscription item)
    {
        if (item.Current.MusicId > 0) Add(_versions, item.Current.MusicId, item);
        if (item.Current.SongId > 0 && Confirmed(item.Current)) Add(_songs, item.Current.SongId, item);
    }

    private void RemoveMappings(Subscription item)
    {
        Drop(_versions, item.Current.MusicId, item);
        Drop(_songs, item.Current.SongId, item);
    }

    private static void Add<TKey>(Dictionary<TKey, HashSet<Subscription>> map, TKey key, Subscription item) where TKey : notnull
    {
        if (!map.TryGetValue(key, out var set)) map.Add(key, set = []);
        set.Add(item);
    }

    private static void Drop<TKey>(Dictionary<TKey, HashSet<Subscription>> map, TKey key, Subscription item) where TKey : notnull
    {
        if (map.TryGetValue(key, out var set) && set.Remove(item) && set.Count == 0) map.Remove(key);
    }
}
