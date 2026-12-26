using System;
using System.Collections.Generic;
using System.IO.Hashing;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.Json;
using SQLitePCL;
using WinUIMusicPlayer.Model.Recommendations;
using WinUIMusicPlayer.Services.Recommendations;
using WinUIMusicPlayer.Utils;
using static WinUIMusicPlayer.Services.AudioAnalysis.AnalysisSourceSql;

namespace WinUIMusicPlayer.Services.Automation;

internal static partial class DiscoveryActions
{
    private sealed record Version(Source Source, RecommendationTrack Track, SongVersionPolicy.Selection Quality,
        int? Preferred, long LastPlayed, int Plays, HomeListening? Listening, long Revision);

    private sealed class Snapshot(Settings settings)
    {
        internal Settings Settings => settings;
        internal readonly List<Source> Sources = [];
        internal readonly Dictionary<int, Version> Versions = [];
        internal HomeRecommendation[] Exposure = [];
        internal string State = "";

        internal string Digest(CommunitySignals community)
        {
            var hash = new XxHash128();
            void Add(string? text)
            {
                hash.Append(BitConverter.GetBytes(text?.Length ?? -1));
                hash.Append(MemoryMarshal.AsBytes(text.AsSpan()));
            }
            Add(State);
            Add(settings.Enabled ? "enabled" : "disabled");
            Add(settings.Legacy ? "legacy" : "cache");
            foreach (var source in Sources)
            {
                var item = Versions[source.MusicId];
                var track = item.Track;
                Add(FormattableString.Invariant($"{track.Id}:{source.SongId}:{source.SourceId}:{item.Revision}:{item.Preferred}:{track.IsFavorite}:{track.IsInPlaylist}:{item.Plays}:{item.LastPlayed}:{item.Listening?.Weight:R}:{source.Status?.State}:{source.VectorHash}:{track.Year}"));
                Add(source.Key);
                Add(track.Title);
                Add(track.Genre);
                Add(track.Album);
                Add(track.AlbumArtist);
                foreach (var artist in track.Artists) Add(artist);
            }
            foreach (var pair in community.Artists.Concat(community.Tracks))
            {
                Add(pair.Key);
                Add(pair.Value.ToString("R", System.Globalization.CultureInfo.InvariantCulture));
            }
            return Convert.ToHexString(hash.GetCurrentHash());
        }
    }

    private static Snapshot ReadSnapshot(sqlite3 db, AutomationContext context, DateTime now)
    {
        var token = context.Token;
        var result = new Snapshot(ReadSettings(db));
        if (HasTable(db, "HomeRecommendationState"))
            result.State = BatchSql.Scalar(db, "SELECT StateJson FROM HomeRecommendationState WHERE Id=1 AND length(StateJson)<=65536") ?? "";
        var splitters = ArtistNameParser.ParseArtistSplitSymbols(context.Grant.Policy.ArtistSplitSymbols);
        var artists = new Dictionary<string, string[]>(StringComparer.Ordinal);
        // 按歌曲合并有效历史和用户歌单信号。90 天偏好与全时段重听使用同一有效会话定义。
        using var rows = new BatchSql(db, """
            WITH history AS (
                SELECT v.SongId, MAX(h.StartedAt) AS last, COUNT(*) AS plays,
                       SUM(CASE WHEN h.StartedAt>=?2 THEN 1 ELSE 0 END) AS recent,
                       SUM(CASE WHEN h.StartedAt>=?2 THEN MIN(1.0,h.DurationPlayedMs/h.TotalDurationMs) /
                            (1.0+(?1-h.StartedAt)/864000000000.0/30.0) ELSE 0 END) AS weight
                FROM PlaybackHistory h JOIN Music v ON v.Id=h.MusicId
                WHERE h.StartedAt>0 AND h.StartedAt<=?1 AND (h.EndedAt IS NULL OR h.EndedAt<=?1)
                  AND h.TotalDurationMs>0 AND h.DurationPlayedMs>=h.TotalDurationMs*0.5 GROUP BY v.SongId
            ), members AS (
                SELECT DISTINCT pm.SongId FROM PlayListMusic pm JOIN PlayList p ON pm.PlayListId=p.Id
            )
            SELECT
            """ + " " + SourceColumns + """
                ,m.Title,m.Author,m.Album,m.AlbumArtist,m.Genre,m.Year,s.IsFavorite,s.PreferredMusicId,
                h.last,h.plays,h.recent,h.weight,p.SongId,m.MetadataRevision,
                m.EncodingKind,m.CodecId,m.Extension,m.SampleRate,m.Channel,m.BitDepth,m.BitRate
            FROM Music m JOIN Song s ON s.Id=m.SongId AND s.MergedIntoSongId IS NULL
            """ + " " + SourceJoins + """
            LEFT JOIN history h ON h.SongId=m.SongId LEFT JOIN members p ON p.SongId=m.SongId
            WHERE COALESCE(m.IsCueContainer,0)=0 AND COALESCE(m.IsDetached,0)=0 AND COALESCE(m.IsMissing,0)=0
              AND (COALESCE(m.CueTrackNo,0)=0 OR m.CueMappingActive=1)
              AND (m.SourceId=0 OR m.SourceId IN (SELECT Id FROM WebDavSource WHERE Enabled=1))
            ORDER BY m.Id
            """, now.Ticks, now.AddDays(-90).Ticks);
        while (rows.Next(token))
        {
            var source = ReadSource(rows);
            int id = source.MusicId;
            string author = rows.Text(8) ?? "";
            if (!artists.TryGetValue(author, out var names))
                artists[author] = names = HomeRecommendationService.FilterArtists(ArtistNameParser.SplitCore(author, splitters));
            var track = new RecommendationTrack(id, names, rows.Text(9) ?? "", rows.Text(10) ?? "", rows.Text(11) ?? "",
                rows.Int(12), rows.Int(13) != 0, true, rows.Int(16), rows.Text(7) ?? "", rows.Int(19) > 0);
            var quality = new SongVersionPolicy.Selection(id, false, source.SourceId != 0, false, false,
                rows.Int(21), rows.Text(22), rows.Text(23), rows.Int(24), rows.Int(25), rows.Int(26), rows.Int(27));
            HomeListening? listening = rows.Int(17) == 0 ? null : new()
            {
                MusicId = id, LastPlayedTicks = rows.Number(15), Count = rows.Int(17), Weight = rows.Double(18)
            };
            result.Sources.Add(source);
            result.Versions.Add(id, new(source, track, quality, rows.NullableInt(14), rows.Number(15),
                rows.Int(16), listening, rows.Number(20)));
        }
        return result;
    }

    private static string? Filter(Version version, DiscoveryCommand command, DateTime now)
    {
        if (command.SourceId.HasValue && command.SourceId != version.Source.SourceId) return "source_filter";
        if (command.Favorite.HasValue && command.Favorite != version.Track.IsFavorite) return "favorite_filter";
        if (command.ExcludePlayedDays is > 0 && version.LastPlayed > now.AddDays(-command.ExcludePlayedDays.Value).Ticks)
            return "recently_played";
        if (command.Command == "recommend rediscover")
        {
            if (version.Plays == 0) return "no_history";
            if (version.LastPlayed > now.AddDays(-(command.OlderThanDays ?? 90)).Ticks) return "too_recent";
        }
        return null;
    }

    private static IEnumerable<Version> Representatives(Snapshot snapshot, DiscoveryCommand command, DateTime now)
    {
        foreach (var group in snapshot.Versions.Values.GroupBy(x => x.Source.SongId))
        {
            var first = group.First();
            if (group.Count() == 1) yield return Select(first);
            else
            {
                var matches = group.Where(x => Filter(x, command, now) == null).ToList();
                if (matches.Count == 0) matches.AddRange(group);
                yield return Select(SongVersionPolicy.Order(matches, first.Preferred, static x => x.Quality)[0]);
            }
        }

        // 被过滤的种子可提供训练输入，但不能作为推荐结果。
        Version Select(Version item) => Filter(item, command, now) == null ? item :
            item with { Track = item.Track with { IsAvailable = false } };
    }
}
