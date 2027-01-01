#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Text;
using SQLite;
using WinUIMusicPlayer.Model;

namespace WinUIMusicPlayer.Services;

// A preview may observe a song without claiming the local file's ID or creating a RemoteTrack.
// The same indexed query is repeated under the writing transaction before accepting a match.
internal static class CrossSourceMatch
{
    private sealed class Candidate
    {
        public int Slot { get; set; }
        public int Id { get; set; }
        public int SongId { get; set; }
        public bool IsFavorite { get; set; }
        public string Author { get; set; } = "";
        public string? Isrc { get; set; }
        public long Ticks { get; set; }
        public bool Strong { get; set; }
        public bool Excluded { get; set; }
    }

    [DynamicDependency(DynamicallyAccessedMemberTypes.All, typeof(Candidate))]
    internal static void Apply(SQLiteConnection tx, MusicIdentity[] items)
    {
        StringBuilder? sql = null;
        List<object>? args = null;
        bool hasCodes = false;
        for (int i = 0; i < items.Length; i++)
        {
            var item = items[i];
            if (item is not { Status: MusicActionStatus.Unchanged, MusicId: 0, Target.Online.Kind: "track",
                Target.Track: { } track } || item.Target.MusicId != 0) continue;
            string? code = Music.NormalizeIsrc(track.Isrc);
            string? bucket = track.DurationMs > 0 && SongVersionPolicy.IsKnownTag(track.Artist.AsSpan().Trim())
                ? SongVersionPolicy.GetBucketKey(track.Title, track.Album) : null;
            if (code == null && bucket == null) continue;
            if (sql == null)
            {
                sql = new("WITH wanted(slot,source,bucket,code) AS (VALUES ");
                args = new(items.Length * 2);
            }
            else sql.Append(',');
            sql.Append('(').Append(i).Append(',').Append(item.Target.Online.SourceId).Append(",?,?)");
            args!.Add(bucket!);
            args.Add(code!);
            hasCodes |= code != null;
        }
        if (sql == null) return;
        sql.Append("""
            ), hits(slot,source,id,strong) AS (
              SELECT w.slot,w.source,v.MusicId,0 FROM wanted w
              CROSS JOIN VersionMatch v INDEXED BY IX_VersionMatch_Key ON v.MatchKey=w.bucket
            """);
        if (hasCodes)
            sql.Append("""
                 UNION ALL SELECT w.slot,w.source,r.Id,1 FROM wanted w
                CROSS JOIN Music r ON r.Isrc=w.code WHERE w.code IS NOT NULL AND r.Isrc IS NOT NULL
                """);
        // Separate installations of the same plugin may represent different accounts.
        // Never use a sibling account as proof. A local file remains an independent candidate.
        sql.Append($"""
            )
            SELECT h.slot AS Slot,h.strong AS Strong,m.Id,m.SongId,m.Author,m.Isrc,m.Duration AS Ticks,s.IsFavorite,a.IsExcluded AS Excluded
            FROM hits h JOIN Music m ON m.Id=h.id JOIN Song s ON s.Id=m.SongId
            LEFT JOIN SongAutoLink a ON a.SongId=s.Id
            LEFT JOIN WebDavSource src ON src.Id=m.SourceId
            LEFT JOIN WebDavSource requested ON requested.Id=h.source
            WHERE m.SourceId<>h.source AND m.IsDetached=0 AND m.IsMissing=0
              AND m.IsCueContainer IS NOT 1 AND COALESCE(m.CueTrackNo,0)=0
              AND s.MergedIntoSongId IS NULL
              AND (h.strong=1 OR m.TitleFromFileName IS NOT 1)
              AND (m.SourceId=0 OR (src.Enabled=1 AND
                   (a.IsExcluded=1 OR src.Kind<>{(int)RemoteSourceKind.Plugin} OR src.ProviderId<>requested.ProviderId COLLATE NOCASE)))
            """);

        var hits = tx.Query<Candidate>(sql.ToString(), args!.ToArray());
        if (hits.Count == 0) return;
        var best = new Candidate?[items.Length];
        var ambiguous = new bool[items.Length];
        foreach (var hit in hits)
        {
            int slot = hit.Slot;
            var track = items[slot].Target.Track!;
            if (track.DurationMs > 0 && hit.Ticks > 0 &&
                Math.Abs(track.DurationMs - hit.Ticks / TimeSpan.TicksPerMillisecond) > 2000) continue;
            if (!hit.Strong)
            {
                if (hit.Ticks <= 0 || hit.Isrc != null && Music.NormalizeIsrc(track.Isrc) is { } code && code != hit.Isrc)
                    continue;
                var names = SongVersionPolicy.ArtistCredits(track.Artist);
                if (names.Count == 0 || !names.SetEquals(SongVersionPolicy.ArtistCredits(hit.Author))) continue;
            }
            var prior = best[slot];
            if (prior == null || hit.Strong && !prior.Strong)
            {
                best[slot] = hit;
                ambiguous[slot] = false;
            }
            else if (prior.Strong == hit.Strong && prior.SongId != hit.SongId)
                ambiguous[slot] = true;
        }
        for (int i = 0; i < items.Length; i++)
            // A user-separated version still counts as evidence of ambiguity, never as a target.
            if (!ambiguous[i] && best[i] is { Excluded: false } match)
                items[i] = items[i] with { SongId = match.SongId, Favorite = match.IsFavorite, MatchedVersionId = match.Id };
    }
}
