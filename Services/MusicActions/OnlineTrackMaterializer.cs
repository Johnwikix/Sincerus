#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using SQLite;
using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.Services.Online;
using WinUIMusicPlayer.Services.RemoteSources;

namespace WinUIMusicPlayer.Services;

/// <summary>显式保存的第一阶段。只写版本和映射，不修改收藏、歌单或发布 UI 通知。</summary>
public sealed class OnlineTrackMaterializer(MusicDatabaseService database) : ITrackMaterializer
{
    internal static MusicIdentity[] ResolveForWrite(
        SQLiteConnection tx, IReadOnlyList<MusicActionTarget> targets) =>
        MusicIdentityResolver.Resolve(tx, targets, out _, forWrite: true);

    public async Task<MusicIdentity> EnsureAsync(MusicActionTarget target, CancellationToken token = default) =>
        (await EnsureManyAsync(new[] { target }, token).ConfigureAwait(false))[0];

    public async Task<IReadOnlyList<MusicIdentity>> EnsureManyAsync(
        IReadOnlyList<MusicActionTarget> targets, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(targets);
        if (targets.Count > MusicIdentityResolver.BatchSize) throw new ArgumentOutOfRangeException(nameof(targets));
        token.ThrowIfCancellationRequested();
        if (targets.Count == 0) return [];
        var snapshot = targets.ToArray();
        await database.WhenInitialized.WaitAsync(token).ConfigureAwait(false);

        MusicIdentity[] staged = [];
        bool link = false;
        var db = database.GetDbConnection();
        bool prepared = false;
        try
        {
            await db.RunInTransactionAsync(tx =>
            {
                token.ThrowIfCancellationRequested();
                staged = MusicIdentityResolver.Resolve(tx, snapshot, out var sources);
                CrossSourceMatch.Apply(tx, staged);
                var inserted = new Dictionary<OnlineKey, MusicIdentity>();
                for (int i = 0; i < staged.Length; i++)
                {
                    token.ThrowIfCancellationRequested();
                    var item = staged[i];
                    if (item.Status != MusicActionStatus.Unchanged || item.Target.Online is not { } key) continue;
                    if (key.Kind != "track")
                    {
                        staged[i] = item with { Status = MusicActionStatus.Unsupported, Reason = "NotTrack" };
                        continue;
                    }

                    if (inserted.TryGetValue(key, out var existing))
                    {
                        staged[i] = existing with { Target = item.Target, Materialized = false };
                        continue;
                    }
                    var next = EnsureTrack(tx, sources[key.SourceId], item);
                    staged[i] = next;
                    if (next.Materialized) inserted.Add(key, next);
                }
                // An earlier committed insertion may have been interrupted before automatic linking.
                link = inserted.Count != 0 || (staged.Any(IsOnlineVersion) &&
                    tx.ExecuteScalar<int>("SELECT EXISTS(SELECT 1 FROM SongAutoLinkDirty) OR EXISTS(SELECT 1 FROM SongAutoLinkPending)") != 0);
                if (inserted.Count != 0) MusicIdentityResolver.VerifyPlugins(staged, materialization: true);
                token.ThrowIfCancellationRequested();
                prepared = true;
            }).ConfigureAwait(false);
        }
        catch (MusicSourceChangedException) when (!prepared)
        {
            // All provisional IDs, including duplicate aliases, were rolled back together.
            for (int i = 0; i < staged.Length; i++)
                if (staged[i].Status == MusicActionStatus.Unchanged)
                    staged[i] = new(snapshot[i], 0, 0, false, false, MusicActionStatus.Stale, Reason: "SourceChanged");
            return staged;
        }
        catch (Exception error) when (prepared && error is not OutOfMemoryException)
        {
            // SQLite returned an error after the transaction delegate completed. An event or
            // relationship write must not be issued until the pending rows have been reconciled.
            for (int i = 0; i < staged.Length; i++)
                if (staged[i].Status == MusicActionStatus.Unchanged)
                    staged[i] = staged[i] with { Status = MusicActionStatus.Failed, Materialized = false, Reason = "MaterializeCommitUnknown" };
            return staged;
        }
        if (!link) return staged;

        try
        {
            // After the version commit, cancellation can still stop the relationship write, but
            // cannot turn committed rows into an unconfirmed cancellation or leave stale SongIds.
            await database.Versions.ApplyAutomaticLinksAsync(database.Lyrics).ConfigureAwait(false);
            await db.RunInTransactionAsync(tx =>
            {
                var current = ResolveForWrite(tx, snapshot);
                for (int i = 0; i < staged.Length; i++)
                {
                    var before = staged[i];
                    if (before.Status != MusicActionStatus.Unchanged) continue;
                    var after = current[i];
                    if (before.MusicId != after.MusicId)
                        staged[i] = before with { Status = MusicActionStatus.Stale, Reason = "VersionChanged" };
                    else
                        staged[i] = after with { Materialized = before.Materialized };
                }
            }).ConfigureAwait(false);
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            for (int i = 0; i < staged.Length; i++)
                if (staged[i].Status == MusicActionStatus.Unchanged)
                    staged[i] = staged[i] with { Status = MusicActionStatus.Failed, Reason = "LinkRefreshFailed" };
        }
        return staged;
    }

    private static bool IsOnlineVersion(MusicIdentity identity) =>
        identity.Status == MusicActionStatus.Unchanged && identity.MusicId > 0 && identity.Target.Online is not null;

    private static MusicIdentity EnsureTrack(SQLiteConnection tx, WebDavSource source, MusicIdentity identity)
    {
        var key = identity.Target.Online!;
        if (identity.MusicId != 0)
        {
            if (identity.Reason != "VersionUnavailable") return identity;
            tx.Execute("UPDATE Music SET IsMissing=0, IsDetached=0, UpdateTime=? WHERE Id=?", DateTime.Now, identity.MusicId);
            tx.Execute("UPDATE RemoteTrack SET Missing=0, SeenRun='ondemand' WHERE MusicId=?", identity.MusicId);
            return identity with { Materialized = true, Reason = "" };
        }

        var data = identity.Target.Track;
        if (data is null || data.DurationMs < 0 || data.DurationMs > TimeSpan.MaxValue.Ticks / TimeSpan.TicksPerMillisecond)
            return identity with { Status = MusicActionStatus.Unsupported, Reason = "MissingTrackSnapshot" };
        var item = new OnDemandItem(key.ExternalId, "track", data.Title, data.Subtitle, data.CoverId,
            IsPlayable: true, Artist: data.Artist, Album: data.Album, DurationMs: data.DurationMs,
            BitRate: data.BitRate, Codec: data.Codec, HomepageUrl: data.HomepageUrl, ExtraMetaJson: data.ExtraMetaJson)
            { Isrc = data.Isrc };
        var preview = OnlineTrackProjection.ToEphemeralMusic(source, item);
        var matched = identity.MatchedVersionId > 0 ? tx.Find<SongRecord>(identity.SongId) : null;
        var row = MusicDatabaseService.InsertOnDemandVersion(tx, source, preview, preview.OnlineTrack!, false, matched);
        if (matched != null)
            tx.Execute("INSERT OR IGNORE INTO SongAutoLinkDirty(SongId) VALUES(?)", matched.Id);
        return identity with { MusicId = row.Id, SongId = row.SongId, Materialized = true, MatchedVersionId = 0 };
    }
}
