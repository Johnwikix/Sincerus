#nullable enable
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using SQLite;
using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.Services.Lyrics;
using WinUIMusicPlayer.Services.RemoteSources;

namespace WinUIMusicPlayer.Services;

internal enum DownloadLinkResult { Unavailable, AwaitingScan, Unchanged, Linked }

public partial class MusicDatabaseService
{
    internal async Task PublishDownloadLinksAsync()
    {
        NotifyRemoteSyncSongGroupingChanged();
        await PublishLibraryChangesAsync().ConfigureAwait(false);
    }
}

public sealed partial class SongVersionStore
{
    // A download is evidence for a version only after a library scan has enrolled the exact file.
    // Keep the verified file open through commit. A source reload or a concurrent split invalidates the match.
    internal async Task<DownloadLinkResult> LinkDownloadAsync(PluginDownloadStore store,
        PluginDownloadStore.SavedFile saved, LyricsRepository lyrics, CancellationToken token)
    {
        if (store.Origin is not { } origin || Music.GetLocalLocatorKey(saved.Path) is not { } locator)
            return DownloadLinkResult.Unavailable;

        // Unscanned downloads can be outside the library, even on a disconnected drive.
        // Check the indexed local locator before any filesystem probe or write transaction.
        token.ThrowIfCancellationRequested();
        if (await database.ExecuteScalarAsync<int>("SELECT EXISTS(SELECT 1 FROM Music WHERE LocalLocatorKey=? " +
            "AND SourceId=0 AND IsDetached=0 AND IsMissing=0)", locator).ConfigureAwait(false) == 0)
            return DownloadLinkResult.AwaitingScan;
        using var file = PluginDownloadStore.TryOpen(saved);
        if (file == null) return DownloadLinkResult.Unavailable;

        await _automaticGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (store.ReadFile() != saved) return DownloadLinkResult.Unavailable;
            for (int pass = 0; pass < 2; pass++)
            {
                int[]? missingLyrics = null;
                var result = DownloadLinkResult.Unavailable;
                await database.RunInTransactionAsync(tx =>
                {
                    token.ThrowIfCancellationRequested();
                    var source = tx.Find<WebDavSource>(origin.SourceId);
                    if (source == null) return;
                    var descriptor = MusicSourceProviderRegistry.Default.TryGetDescriptor(source.EffectiveProviderId);
                    if (!store.Matches(source, descriptor)) return;

                    var rows = tx.Query<Music>("SELECT * FROM Music WHERE LocalLocatorKey=? AND SourceId=0 " +
                        "AND IsDetached=0 AND IsMissing=0 LIMIT 2", locator);
                    if (rows.Count == 0)
                    {
                        result = DownloadLinkResult.AwaitingScan;
                        return;
                    }
                    if (rows.Count != 1 || rows[0] is not { IsCueContainer: false, IsCueTrack: false } local ||
                        Music.GetLocalLocatorKey(local.Path) != locator) return;
                    var target = new MusicActionTarget(Online: new(source.Id, source.EffectiveProviderId, "track", origin.TrackId),
                        Stamp: SourceStamp.Capture(source, descriptor));
                    var identity = MusicIdentityResolver.Resolve(tx, new[] { target }, out _, forWrite: true)[0];
                    if (identity.Status != MusicActionStatus.Unchanged) return;
                    if (local.SongId == identity.SongId || Excluded(tx, local.SongId) || Excluded(tx, identity.SongId))
                    {
                        result = DownloadLinkResult.Unchanged;
                        return;
                    }

                    if (tx.Find<SongRecord>(local.SongId) is not { MergedIntoSongId: null } song) return;
                    if (identity.MusicId == 0)
                    {
                        var payload = new OnlineTrackPayload(source.Id, source.EffectiveProviderId, origin.TrackId,
                            origin.CoverId, ExtraMetaJson: origin.ExtraMetaJson);
                        MusicDatabaseService.InsertOnDemandVersion(tx, source, local, payload, false, song);
                        IndexMemberTags(tx, song.Id.ToString(System.Globalization.CultureInfo.InvariantCulture), token);
                    }
                    else
                    {
                        if (tx.Find<SongRecord>(identity.SongId) is not { MergedIntoSongId: null } remote) return;
                        List<SongRecord> group = song.Id < remote.Id ? [song, remote] : [remote, song];
                        if (HasCueAlternatives(tx, group) ||
                            tx.ExecuteScalar<int>("SELECT EXISTS(SELECT 1 FROM sqlite_master WHERE type='table' AND name='AutomationFieldState')") != 0 &&
                            HasOwnedMatchTags(tx, group)) return;
                        if (tx.Find<SongLyricsRecord>(song.Id) == null || tx.Find<SongLyricsRecord>(remote.Id) == null)
                        {
                            missingLyrics = [song.Id, remote.Id];
                            return;
                        }
                        MergeAutomaticBucket(tx, group, token);
                    }
                    token.ThrowIfCancellationRequested();
                    MusicIdentityResolver.RequireUnchangedPlugins(new[] { identity with { Status = MusicActionStatus.Applied } });
                    result = DownloadLinkResult.Linked;
                }).ConfigureAwait(false);

                if (missingLyrics == null || pass != 0) return result;
                // Loading lyrics is asynchronous. Recheck both identities and exclusions in a new transaction.
                await lyrics.EnsureSharedForSongsAsync(missingLyrics, token).ConfigureAwait(false);
            }
            return DownloadLinkResult.Unavailable;
        }
        finally { _automaticGate.Release(); }
    }

    private static bool Excluded(SQLiteConnection db, int songId) =>
        songId > 0 && db.Find<SongAutoLinkRecord>(songId)?.IsExcluded == true;
}
