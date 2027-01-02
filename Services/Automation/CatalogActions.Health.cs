using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using SQLitePCL;

namespace WinUIMusicPlayer.Services.Automation;

internal static partial class CatalogActions
{
    private sealed partial class ReadPage
    {
        private const int Samples = 20;

        private IEnumerable<BrokenEntry> Unavailable(sqlite3 db)
        {
            if (command.PlaylistId.HasValue && BatchSql.Scalar(db, "SELECT Id FROM PlayList WHERE Id=?", command.PlaylistId) == null)
                throw new InvalidDataException("playlist_not_found");
            using var rows = new BatchSql(db, $"""
                SELECT p.Id,p.PlayListId,p.MusicId,p.SongId,p.RequestedMusicId,
                       m.Id,m.IsDetached,m.IsCueContainer,m.CueTrackNo,m.CueMappingActive,m.IsMissing,m.SourceId,
                       p.M3u8Cue,p.M3u8CueStart,p.M3u8CueStop,m.StartSample,m.EndSample,m.SampleRate,
                       p.RemoteSourceId,p.M3u8Path IS NOT NULL
                FROM PlayListMusic p JOIN PlayList pl ON pl.Id=p.PlayListId
                {AutomationCollectionQueries.PlaylistMediaJoin}
                WHERE (?1 IS NULL OR p.PlayListId=?1) ORDER BY p.Id
                """, command.PlaylistId);
            while (rows.Next(Token))
            {
                string? reason = AutomationCollectionQueries.UnavailableReason(rows.NullableInt(5),
                    rows.Int(6) != 0, rows.Int(7) != 0, rows.Int(8), rows.Int(9) != 0, rows.Int(10) != 0, rows.Int(11),
                    rows.Text(12), rows.Text(13), rows.Text(14), rows.Number(15), rows.Number(16), rows.Int(17));
                if (reason == null) continue;
                if (reason == "unresolved")
                {
                    if (rows.NullableInt(4).HasValue) reason = "pinned_missing";
                    else if (rows.Int(18) > 0) reason = "remote_unresolved";
                    else if (rows.Int(19) != 0) reason = "unindexed";
                }
                yield return new(rows.Int(0), rows.Int(1), rows.Int(2), rows.Int(3), rows.NullableInt(4), reason, null);
            }
        }

        private CatalogResult Broken(sqlite3 db)
        {
            int total = 0;
            bool found = after == null;
            var page = new List<BrokenEntry>(limit);
            bool more = false;
            foreach (var item in Unavailable(db))
            {
                total++;
                if (!found) found = Id(item.EntryId) == after;
                else if (page.Count < limit) page.Add(item);
                else more = true;
            }
            if (!found) throw InvalidCursor();
            var songs = page.Where(e => e.SongId > 0 && e.Reason is not ("remote_unresolved" or "cue_range_changed"))
                .Select(e => e.SongId).Distinct().ToArray();
            if (songs.Length != 0)
            {
                string parameters = string.Join(',', Enumerable.Repeat("?", songs.Length));
                using var candidates = new BatchSql(db, $"""
                    SELECT SongId,MIN(Id) FROM Music WHERE SongId IN ({parameters})
                      AND COALESCE(IsDetached,0)=0 AND COALESCE(IsCueContainer,0)=0 AND COALESCE(IsMissing,0)=0
                      AND (COALESCE(CueTrackNo,0)=0 OR CueMappingActive=1) GROUP BY SongId
                    """, songs.Cast<object?>().ToArray());
                Dictionary<int, int> alternatives = [];
                while (candidates.Next(Token)) alternatives.Add(candidates.Int(0), candidates.Int(1));
                for (int i = 0; i < page.Count; i++)
                    if (page[i].Reason is not ("remote_unresolved" or "cue_range_changed") &&
                        alternatives.TryGetValue(page[i].SongId, out int id) && id != page[i].RequestedMusicId)
                        page[i] = page[i] with { AlternativeMusicId = id };
            }
            return Report("playlists", total, page.Select(e => Id(e.EntryId)), "playlists get",
                more ? Next(Id(page[^1].EntryId)) : null) with { Broken = page, Total = total };
        }

        private static HealthCheck Summary(string name, int count, IEnumerable<string> samples, string? suggested,
            string severity = "warning")
        {
            var values = samples.Take(Samples).ToList();
            return new(name, count == 0 ? "ok" : severity, count, values, count > values.Count, count == 0 ? null : suggested);
        }

        private static string Health(List<HealthCheck> checks)
        {
            foreach (var severity in new[] { "error", "warning", "unknown", "ok" })
                if (checks.Exists(c => c.Severity == severity)) return severity;
            return "skipped";
        }

        private CatalogResult Report(string name, int count, IEnumerable<string> samples, string? suggested, string? cursor)
        {
            var summary = Summary(name, count, samples, suggested);
            return new(command.Command, cursor, Health: summary.Severity, Checks: [summary]);
        }

        private HealthCheck CountRows(sqlite3 db, string name, string sql, string? suggestion)
        {
            using var rows = new BatchSql(db, sql);
            var samples = new List<string>();
            int count = 0;
            while (rows.Next(Token))
            {
                count++;
                if (samples.Count < Samples) samples.Add(Id(rows.Int(0)));
            }
            return Summary(name, count, samples, suggestion);
        }

        private HealthCheck CheckIntegrity(sqlite3 db)
        {
            // SQLite 的诊断文本可能含本机文件名或表内容，外层只报告错误类别。
            using var check = new BatchSql(db, "PRAGMA quick_check(20)");
            int failures = 0;
            while (check.Next(Token))
                if (check.Text(0) != "ok") failures++;
            using var references = new BatchSql(db, "PRAGMA foreign_key_check");
            while (references.Next(Token)) failures++;
            return Summary("integrity", failures, failures == 0 ? Array.Empty<string>() : new[] { "sqlite_integrity" }, null, "error");
        }

        private HealthCheck CheckPlaylists(sqlite3 db)
        {
            int count = 0;
            var samples = new List<string>();
            foreach (var entry in Unavailable(db))
            {
                if (samples.Count < Samples) samples.Add(Id(entry.EntryId));
                count++;
            }
            return Summary("playlists", count, samples, "playlists broken");
        }

        private List<HealthCheck> CheckIndex(sqlite3 db, string[] names)
        {
            var checks = new List<HealthCheck>();
            if (names.Contains("version"))
            {
                int version = int.Parse(BatchSql.Scalar(db, "PRAGMA main.user_version")!, CultureInfo.InvariantCulture);
                bool supported = version == Wire.SupportedMain && context.Grant.SongSchema == Wire.SupportedSong;
                checks.Add(new("version", supported ? "ok" : "error", supported ? 0 : 1,
                    ["main=" + Id(version), "song=" + Id(context.Grant.SongSchema)], false, null));
            }
            if (names.Contains("pending"))
                checks.Add(CountRows(db, "pending", """
                    SELECT MusicId FROM PendingMetadataWrite
                    UNION ALL SELECT MusicId FROM AutomationFileOperation WHERE Cleaned<>1 ORDER BY MusicId
                    """, null));
            if (names.Contains("orphans") || names.Contains("expired"))
            {
                var scan = LibraryCompact.ScanCandidates(db, DateTimeOffset.UtcNow.ToUnixTimeSeconds(), Token);
                if (names.Contains("orphans"))
                {
                    var orphan = CountRows(db, "orphans", """
                        SELECT Id FROM Music WHERE SongId>0 AND NOT EXISTS (SELECT 1 FROM Song WHERE Id=Music.SongId)
                        UNION ALL SELECT Id FROM PlayListMusic WHERE NOT EXISTS (SELECT 1 FROM PlayList WHERE Id=PlayListMusic.PlayListId)
                        ORDER BY Id
                        """, "library compact");
                    checks.Add(Summary("orphans", scan.OrphanRows + orphan.AffectedCount,
                        scan.Breakdown.Select(kv => kv.Key + "=" + Id(kv.Value)).Concat(orphan.Samples), "library compact"));
                }
                if (names.Contains("expired")) checks.Add(Summary("expired", scan.ExpiredBatches, Array.Empty<string>(), "library compact"));
            }
            if (names.Contains("preferred"))
                checks.Add(CountRows(db, "preferred", """
                    SELECT s.Id FROM Song s LEFT JOIN Music m ON m.Id=s.PreferredMusicId AND m.SongId=s.Id
                    WHERE s.MergedIntoSongId IS NULL AND s.PreferredMusicId>0 AND (m.Id IS NULL OR m.IsDetached=1
                        OR m.IsCueContainer=1 OR (m.IsMissing=1 AND COALESCE(m.SourceId,0)=0)
                        OR (m.CueTrackNo>0 AND COALESCE(m.CueMappingActive,0)=0)) ORDER BY s.Id
                    """, "versions get"));
            if (names.Contains("metadata"))
                checks.Add(CountRows(db, "metadata", """
                    SELECT Id FROM Music WHERE COALESCE(IsDetached,0)=0 AND COALESCE(IsCueContainer,0)=0 AND
                    (trim(COALESCE(Title,''))='' OR trim(COALESCE(Author,''))='' OR trim(COALESCE(Album,''))=''
                     OR COALESCE(AdditionalMetadataRead,0)=0) ORDER BY Id
                    """, "tracks list"));
            if (names.Contains("playlists")) checks.Add(CheckPlaylists(db));
            if (names.Contains("integrity")) checks.Add(CheckIntegrity(db));
            return checks;
        }

        private async Task<CatalogResult> DoctorAsync()
        {
            var selected = command.Checks ?? (command.Scope == "full" ? CatalogCommand.FullChecks : CatalogCommand.QuickChecks);
            bool files = selected.Contains("files"), cache = selected.Contains("cache");
            var checks = after == null ? await context.ReadAsync(db => CheckIndex(db, selected)).ConfigureAwait(false) : [];
            // 首次汇总及其后的抽查可分别让出曲库，续读按实际版本 ID 推进。
            string? cursor = null;
            if (files || cache)
            {
                int start = 0;
                if (after != null && !int.TryParse(after, NumberStyles.None, CultureInfo.InvariantCulture, out start))
                    throw InvalidCursor();
                var page = await context.ReadAsync(db =>
                {
                    var results = new List<(int Source, Cover Item)>();
                    using var rows = new BatchSql(db, """
                        SELECT SourceId,Id,Path,CoverOverridePath,ImageHash FROM Music WHERE Id>?
                        AND COALESCE(IsDetached,0)=0 AND COALESCE(IsCueContainer,0)=0
                        AND (?=1 OR COALESCE(SourceId,0)=0) ORDER BY Id LIMIT ?
                        """, start, cache ? 1 : 0, limit + 1);
                    while (rows.Next(Token))
                        results.Add((rows.Int(0), new(rows.Int(1), rows.Text(2) ?? "", rows.Text(3), rows.Text(4))));
                    return results;
                }).ConfigureAwait(false);
                if (page.Count > limit) cursor = Next(Id(page[limit - 1].Item.Id));
                var probes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                List<string> missing = [], stale = [], unknown = [];
                foreach (var (source, item) in page.Take(limit))
                {
                    Token.ThrowIfCancellationRequested();
                    if (files && source == 0 && !probes.ContainsKey(item.Path))
                    {
                        string state = Probe(item.Path, out _);
                        probes.Add(item.Path, state);
                        if (state == "confirmed_missing") missing.Add(Id(item.Id));
                        else if (state != "present") unknown.Add(Id(item.Id) + ":" + state);
                    }
                    if (cache && (!string.IsNullOrEmpty(item.Hash) || !string.IsNullOrEmpty(item.Override)) &&
                        Status(item).Status != "cached") stale.Add(Id(item.Id));
                }
                if (files) checks.Add(probes.Count == 0 ? new("files", "skipped", 0, [], false, null) :
                    Summary("files", missing.Count + unknown.Count, missing.Concat(unknown), "tracks missing-files --verify-local",
                        missing.Count > 0 ? "warning" : "unknown"));
                if (cache) checks.Add(Summary("cache", stale.Count, stale, "covers missing"));
            }
            return new(command.Command, cursor, Health: Health(checks), Checks: checks);
        }
    }
}
