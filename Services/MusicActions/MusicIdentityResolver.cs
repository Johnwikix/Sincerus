#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using SQLite;
using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.Services.RemoteSources;

namespace WinUIMusicPlayer.Services;

internal sealed class MusicSourceChangedException : InvalidOperationException
{
    public MusicSourceChangedException() : base("Music source changed before transaction commit.") { }
}

/// <summary>只读快照。按具体版本找逻辑歌曲，不信任 UI 上已有的收藏标志或旧 SongId。</summary>
public sealed class MusicIdentityResolver(MusicDatabaseService database)
{
    internal const int BatchSize = 200;

    public static SourceStamp CaptureStamp(WebDavSource source)
    {
        ArgumentNullException.ThrowIfNull(source);
        return SourceStamp.Capture(source, MusicSourceProviderRegistry.Default.TryGetDescriptor(source.EffectiveProviderId));
    }

    /// <summary>复制宿主已知的播放版本，不按标题、临时 URL 或 Path 推测身份。</summary>
    public static MusicActionTarget FromMusic(Music music, SourceStamp? stamp = null, bool pinCue = false)
    {
        ArgumentNullException.ThrowIfNull(music);
        if (music.Id > 0) return new(music.Id, PinCue: pinCue);
        if (music.OnlineTrack is not { RequiresMetadataResolution: false } payload ||
            payload.SourceId <= 0 || payload.SourceId != music.SourceId ||
            string.IsNullOrWhiteSpace(payload.ProviderId) || string.IsNullOrWhiteSpace(payload.ExternalId))
            return new();
        var key = new OnlineKey(payload.SourceId, payload.ProviderId, payload.IsLiveStream ? "radio" : "track", payload.ExternalId);
        var track = new TrackSnapshot(music.Title, music.Author, music.Album, payload.CoverId, payload.ExtraMetaJson,
            music.Duration.Ticks / TimeSpan.TicksPerMillisecond, payload.Codec, music.BitRate, payload.HomepageUrl,
            payload.RadioSubtitle ?? "", payload.RadioTags ?? "", music.Isrc);
        return new(Online: Normalize(key), Stamp: stamp, Track: track);
    }

    public static MusicActionStatus Validate(MusicActionTarget target)
    {
        if (target.MusicId < 0) return MusicActionStatus.Unsupported;
        if (target.Online is not { } key)
            return target.MusicId > 0 ? MusicActionStatus.Unchanged : MusicActionStatus.Unsupported;
        if (key.SourceId <= 0 || string.IsNullOrWhiteSpace(key.ProviderId)
            || string.IsNullOrWhiteSpace(key.ExternalId) || key.ExternalId.Contains('\0')
            || key.Kind is not ("track" or "radio") || (key.Kind == "radio" && target.MusicId != 0))
            return MusicActionStatus.Unsupported;
        return target.Stamp is null ? MusicActionStatus.Stale : MusicActionStatus.Unchanged;
    }

    internal static OnlineKey Normalize(OnlineKey key)
    {
        string provider = key.ProviderId.Trim().ToLowerInvariant();
        string id = key.ExternalId.Trim();
        return provider == key.ProviderId && id == key.ExternalId ? key : key with { ProviderId = provider, ExternalId = id };
    }

    public async Task<IReadOnlyList<MusicIdentity>> ResolveManyAsync(
        IReadOnlyList<MusicActionTarget> targets, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(targets);
        token.ThrowIfCancellationRequested();
        if (targets.Count == 0) return [];
        var snapshot = targets.ToArray();
        await database.WhenInitialized.WaitAsync(token).ConfigureAwait(false);
        var result = new MusicIdentity[snapshot.Length];
        await database.GetDbConnection().RunInTransactionAsync(tx =>
        {
            for (int offset = 0; offset < snapshot.Length; offset += BatchSize)
            {
                token.ThrowIfCancellationRequested();
                int count = Math.Min(BatchSize, snapshot.Length - offset);
                var batch = Resolve(tx, new ArraySegment<MusicActionTarget>(snapshot, offset, count), out _);
                CrossSourceMatch.Apply(tx, batch);
                batch.CopyTo(result, offset);
            }
        }).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        return result;
    }

    // 每批读取来源和去重的关联，未入库的单曲再按索引批量匹配。写路径沿用同一事务和校验，避免检查后换源。
    internal static MusicIdentity[] Resolve(SQLiteConnection tx, IReadOnlyList<MusicActionTarget> targets,
        out Dictionary<int, WebDavSource> sources, bool forWrite = false)
    {
        if (targets.Count > BatchSize) throw new ArgumentOutOfRangeException(nameof(targets));
        var sourceIds = new HashSet<int>();
        foreach (var target in targets)
            if (target.Online is { SourceId: > 0 } key) sourceIds.Add(key.SourceId);
        sources = sourceIds.Count == 0 ? [] : tx.Query<WebDavSource>(
            $"SELECT * FROM WebDavSource WHERE Id IN ({string.Join(',', sourceIds)})").ToDictionary(s => s.Id);
        var authorizations = new Dictionary<int, Authorization>();
        foreach (var source in sources.Values)
            authorizations.Add(source.Id, Authorize(source));

        var result = new MusicIdentity[targets.Count];
        var indices = new int[targets.Count];
        var lookups = new Dictionary<(int Id, OnlineKey? Key), int>();
        for (int i = 0; i < targets.Count; i++)
        {
            var target = targets[i];
            var status = Validate(target);
            if (status == MusicActionStatus.Unchanged && target.Online is { } key)
            {
                key = Normalize(key);
                if (!ReferenceEquals(key, target.Online)) target = target with { Online = key };
                status = authorizations.TryGetValue(key.SourceId, out var authorization)
                    ? authorization.Check(target) : MusicActionStatus.Stale;
            }
            result[i] = new(target, 0, 0, false, false, status);
            if (status != MusicActionStatus.Unchanged) continue;
            var lookup = (target.Online is null ? target.MusicId : 0, target.Online);
            if (!lookups.TryGetValue(lookup, out int index))
            {
                index = lookups.Count;
                lookups.Add(lookup, index);
            }
            indices[i] = index;
        }
        if (lookups.Count == 0) return result;
        Row?[] rows = Query(tx, lookups);
        for (int i = 0; i < targets.Count; i++)
        {
            if (result[i].Status != MusicActionStatus.Unchanged) continue;
            var row = rows[indices[i]];
            result[i] = row is null
                ? result[i] with { Status = MusicActionStatus.Stale, Reason = "AmbiguousMapping" }
                : Project(result[i].Target, row, forWrite);
        }
        return result;
    }

    private readonly record struct Authorization(string Provider, SourceStamp Stamp, bool Ready, bool Radio)
    {
        public MusicActionStatus Check(MusicActionTarget target)
        {
            var key = target.Online!;
            if (!string.Equals(key.ProviderId, Provider, StringComparison.OrdinalIgnoreCase) || target.Stamp != Stamp)
                return MusicActionStatus.Stale;
            if (!Ready) return MusicActionStatus.Denied;
            return key.Kind == "radio" && !Radio ? MusicActionStatus.Unsupported : MusicActionStatus.Unchanged;
        }
    }

    private static Authorization Authorize(WebDavSource source)
    {
        var descriptor = MusicSourceProviderRegistry.Default.TryGetDescriptor(source.EffectiveProviderId);
        bool ready = source.Enabled && source.Kind == RemoteSourceKind.Plugin &&
            descriptor is { Status: MusicSourceProviderStatus.Ready, CatalogMode: SourceCatalogMode.OnDemand } &&
            descriptor.AcceptsApproval(source.ApprovedPermissionsHash);
        return new(source.EffectiveProviderId, SourceStamp.Capture(source, descriptor), ready,
            descriptor?.Capabilities.EffectiveOnDemand.LiveStreams == true);
    }

    // SQLite protects the source row throughout the transaction. The in-memory plugin registry
    // is independent, so check only providers actually mutated immediately before commit.
    internal static void RequireUnchangedPlugins(IReadOnlyList<MusicIdentity> identities) =>
        VerifyPlugins(identities, materialization: false);

    internal static void VerifyPlugins(IReadOnlyList<MusicIdentity> identities, bool materialization)
    {
        HashSet<(string Provider, SourceStamp Stamp)>? verified = null;
        foreach (var item in identities)
        {
            if (materialization ? !item.Materialized : item.Status != MusicActionStatus.Applied) continue;
            if (item.Target.Online is not { } key) continue;
            if (item.Target.Stamp is not { } stamp) throw new MusicSourceChangedException();
            if (!(verified ??= []).Add((key.ProviderId, stamp))) continue;
            var descriptor = MusicSourceProviderRegistry.Default.TryGetDescriptor(key.ProviderId);
            if (descriptor is not { Status: MusicSourceProviderStatus.Ready, CatalogMode: SourceCatalogMode.OnDemand } ||
                descriptor.ActivationGeneration != stamp.ActivationGeneration ||
                (descriptor.ContentHash ?? "") != stamp.ContentHash ||
                !descriptor.AcceptsApproval(stamp.ApprovedPermissionsHash))
                throw new MusicSourceChangedException();
        }
    }

    [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.All)]
    private sealed class Row
    {
        public int Slot { get; set; }
        public int MusicId { get; set; }
        public int SourceId { get; set; }
        public int SongId { get; set; }
        public int RemoteId { get; set; }
        public string? ResourcePath { get; set; }
        public bool Favorite { get; set; }
        public bool Hidden { get; set; }
        public bool Container { get; set; }
        public string? StationProvider { get; set; }
    }

    private static Row?[] Query(SQLiteConnection tx, Dictionary<(int Id, OnlineKey? Key), int> lookups)
    {
        var sql = new StringBuilder("WITH wanted(slot, version, source, href, radio) AS (VALUES ");
        var args = new object[lookups.Count * 3];
        int offset = 0;
        foreach (var ((id, key), index) in lookups)
        {
            if (offset > 0) sql.Append(',');
            sql.Append('(').Append(index).Append(",?,?,?,").Append(key?.Kind == "radio" ? 1 : 0).Append(')');
            args[offset++] = id;
            args[offset++] = key?.SourceId ?? 0;
            args[offset++] = key?.ExternalId ?? "";
        }
        sql.Append("""
            )
            SELECT w.slot AS Slot, m.Id AS MusicId, m.SourceId, s.Id AS SongId,
                   r.MusicId AS RemoteId, r.ResourcePath, s.IsFavorite AS Favorite,
                   (m.IsDetached OR m.IsMissing OR IFNULL(r.Missing,0)) AS Hidden,
                   m.IsCueContainer AS Container, p.ProviderId AS StationProvider
            FROM wanted w
            LEFT JOIN RemoteTrack r ON w.source>0 AND w.radio=0 AND r.SourceId=w.source AND r.Href=w.href COLLATE BINARY
            LEFT JOIN Music m ON m.Id=CASE WHEN w.source>0 THEN r.MusicId ELSE w.version END
            LEFT JOIN Song s ON s.Id=m.SongId AND s.MergedIntoSongId IS NULL
            LEFT JOIN PinnedRadioStation p ON w.radio=1 AND p.SourceId=w.source AND p.StationId=w.href COLLATE BINARY
            """);
        var rows = new Row?[lookups.Count];
        var seen = new bool[lookups.Count];
        foreach (var row in tx.Query<Row>(sql.ToString(), args))
        {
            rows[row.Slot] = seen[row.Slot] ? null : row;
            seen[row.Slot] = true;
        }
        return rows;
    }

    private static MusicIdentity Project(MusicActionTarget target, Row row, bool forWrite)
    {
        if (target.Online is { Kind: "radio" } radio)
        {
            bool pinned = row.StationProvider is not null;
            bool mismatch = pinned && !string.Equals(row.StationProvider, radio.ProviderId, StringComparison.OrdinalIgnoreCase);
            return new(target, 0, 0, false, pinned && !mismatch,
                mismatch ? MusicActionStatus.Stale : MusicActionStatus.Unchanged);
        }
        if (target.Online is { } key)
        {
            if (row.RemoteId == 0 && target.MusicId == 0)
                return new(target, 0, 0, false, false);
            string expected = $"online:{key.SourceId}:{key.ProviderId}:";
            if (row.SourceId != key.SourceId || row.ResourcePath is not { } path ||
                !path.StartsWith(expected, StringComparison.OrdinalIgnoreCase) || !path.AsSpan(expected.Length).SequenceEqual(key.ExternalId))
                return new(target, 0, 0, false, false, MusicActionStatus.Stale, Reason: "MappingMismatch");
        }
        if (row.MusicId == 0 || row.SongId == 0 || target.MusicId > 0 && row.MusicId != target.MusicId)
            return new(target, 0, 0, false, false, MusicActionStatus.Stale, Reason: "VersionMissing");
        if (row.Container)
            return new(target, row.MusicId, row.SongId, row.Favorite, false, MusicActionStatus.Unsupported);
        if (row.Hidden)
            return new(target, row.MusicId, row.SongId, row.Favorite, false,
                forWrite ? MusicActionStatus.Stale : MusicActionStatus.Unchanged,
                Reason: "VersionUnavailable");
        return new(target, row.MusicId, row.SongId, row.Favorite, false);
    }
}
