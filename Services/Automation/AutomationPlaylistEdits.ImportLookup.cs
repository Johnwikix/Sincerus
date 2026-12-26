using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using SQLitePCL;
using WinUIMusicPlayer.Utils;
using Entry = WinUIMusicPlayer.Utils.MusicPlaylistFile.Entry;
using TrackKey = WinUIMusicPlayer.Utils.MusicPlaylistFile.TrackKey;

namespace WinUIMusicPlayer.Services.Automation;

internal static partial class AutomationPlaylistEdits
{
    private sealed class ImportLookup
    {
        private readonly record struct Candidate(Match Track, bool Missing, long Start, long End, int Rate, bool Verified);
        private readonly Dictionary<TrackKey, List<Candidate>> _candidates = [];
        private readonly ImportPlan _plan;

        internal ImportLookup(sqlite3 db, ImportPlan plan, List<Entry> entries, CancellationToken token)
        {
            _plan = plan;
            HashSet<string> local = [], remote = [];
            foreach (var entry in entries)
            {
                token.ThrowIfCancellationRequested();
                if (entry.IsCueSheet)
                {
                    if (plan.ResolveExternal == null && plan.Cues.GetValueOrDefault(entry.Path) != null)
                        throw new InvalidDataException("online_required");
                    continue;
                }
                if (TrackKey.From(entry) is not { } key) continue;
                if (MusicPlaylistFile.IsRemote(entry.Path)) remote.Add(key.Path);
                else if (plan.Readable.ContainsKey(entry.Path)) local.Add(key.Path);
            }
            Load(local, "m.LocalLocatorKey", "m.SourceId=0");
            Load(remote, "m.Path COLLATE NOCASE", "m.SourceId<>0");

            void Load(HashSet<string> paths, string column, string filter)
            {
                foreach (var chunk in paths.Chunk(256))
                {
                    token.ThrowIfCancellationRequested();
                    using var row = new BatchSql(db, $"""
                        SELECT m.Id,m.SongId,m.Path,m.CuePath,m.CueTrackNo,m.CueMappingActive,m.IsMissing,
                            m.StartSample,m.EndSample,m.SampleRate,s.Fingerprint,c.Length,c.LastWriteUtcTicks
                        FROM Music m LEFT JOIN CueSheet s ON s.Id=m.CueSheetId AND s.IsActive=1
                        LEFT JOIN CueSource c ON c.CueSheetId=s.Id AND c.Path=m.Path
                        WHERE {column} IN ({string.Join(',', Enumerable.Repeat("?", chunk.Length))})
                            AND {filter} AND m.IsDetached=0 AND COALESCE(m.IsCueContainer,0)=0
                        ORDER BY m.IsMissing,m.Id
                        """, chunk);
                    while (row.Next(token))
                    {
                        string path = row.Text(2) ?? "";
                        if (TrackKey.From(path, row.Text(3) ?? "", row.Int(4), row.Int(5) != 0) is not { } key) continue;
                        bool verified = key.CueTrack == 0 ||
                            plan.Cues.GetValueOrDefault(key.CuePath) is { } expected &&
                            (row.Text(10) == expected || row.Text(10) == "M3U8:" + expected) &&
                            plan.Readable.GetValueOrDefault(path) == (row.Number(11), row.Number(12));
                        if (!_candidates.TryGetValue(key, out var list)) _candidates[key] = list = [];
                        list.Add(new(new(row.Int(0), row.Int(1)), row.Int(6) != 0, row.Number(7), row.Number(8), row.Int(9), verified));
                    }
                }
            }
        }

        internal Match? Resolve(Entry entry, int? requested = null)
        {
            if (entry.IsCueSheet || TrackKey.From(entry) is not { } key) return null;
            if (_plan.CanResolve?.Invoke(entry) == false) return null;
            bool remote = MusicPlaylistFile.IsRemote(entry.Path);
            if (!remote && !_plan.Readable.ContainsKey(entry.Path) && _plan.ResolveExternal == null) return null;
            bool checkRange = key.CueTrack > 0 && (entry.CueStart != null || entry.CueStop != null);
            if (checkRange && _plan.ResolveExternal == null && _plan.Cues.GetValueOrDefault(key.CuePath) == null) return null;
            if (_candidates.TryGetValue(key, out var candidates))
            {
                foreach (var candidate in candidates)
                {
                    if (requested.HasValue && requested != candidate.Track.MusicId) continue;
                    if (candidate.Missing)
                    {
                        if (!remote) continue;
                        if (_plan.Cached == null) throw new InvalidDataException("online_required");
                        if (!_plan.Cached(candidate.Track.MusicId)) continue;
                    }
                    if (checkRange)
                    {
                        if (!candidate.Verified) continue;
                        if (!MusicPlaylistFile.MatchesCueRange(entry, candidate.Start, candidate.End, candidate.Rate)) return null;
                    }
                    return candidate.Track;
                }
            }
            if (remote) return null;
            // 可读的新音频、旧 CUE 指纹或缺失版本恢复需要扫描管线，不能把这些项悄悄当作缺失导入。
            if (_plan.ResolveExternal == null) throw new InvalidDataException("online_required");
            return _plan.ResolveExternal(entry, requested);
        }
    }
}
