using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using SQLitePCL;
using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.Services.Lyrics;

namespace WinUIMusicPlayer.Services.Automation;

// 同名音频可同时共享三个文件。按每个其它版本的碰撞组合计数，避免多轨写入时重复计入同一个版本。
internal sealed class LyricSidecarUsers
{
    private const int Original = 1, Translation = 2, Pronunciation = 4;
    private readonly int[] _counts = new int[8];

    private static int Mask(string kind) => kind switch
    {
        "lrc" => Original,
        "translated_lrc" => Translation,
        "pronunciation_lrc" => Pronunciation,
        _ => throw new InvalidDataException("invalid_proposal")
    };

    internal int Others(LyricsFileBaseline[]? files, LyricsFileBaseline? single = null)
    {
        int requested = single == null ? 0 : Mask(single.Kind);
        if (files != null)
            foreach (var file in files) requested |= Mask(file.Kind);
        int count = 0;
        for (int i = 1; i < _counts.Length; i++)
            if ((requested & i) != 0) count += _counts[i];
        return count;
    }

    private static string[] Targets(string path)
    {
        string key = LocalMusicLocator.GetKey(path) ?? throw new InvalidDataException("unsupported_track");
        return [LyricTasks.SidecarLrcPath(key), LyricTasks.SidecarTranslatedLrcPath(key), LyricTasks.SidecarPronunciationLrcPath(key)];
    }

    private static string? CuePrefix(string key)
    {
        // CueSidecarBase 的分轨名为“表名 - 轨号 - 标题”，长表名只保留开头 64 个字符及哈希。
        string file = Path.GetFileName(key);
        int split = file.IndexOf(" - ", StringComparison.Ordinal);
        if (split < 0 || file.IndexOf(" - ", split + 3, StringComparison.Ordinal) < 0) return null;
        int length = Math.Min(split, 64);
        if (length > 0 && char.IsHighSurrogate(file[length - 1])) length--;
        return key[..(key.Length - file.Length + length)];
    }

    internal static void Capture(sqlite3 db, Query query, Dictionary<int, TrackSnapshot> tracks)
    {
        List<object?> parameters = [];
        Dictionary<int, string[]> targets = [];
        foreach (var (id, track) in tracks)
        {
            if (track.SourceId != 0 || track.CueTrackNo > 0 ||
                query.Lyric?.WriteFile != true && query.Items?.Any(p => p.MusicId == id && p.Fields == null && p.WriteFile == true) != true)
                continue;
            var files = Targets(track.Path);
            targets.Add(id, files);
            track.SidecarUsers = new();
            // 目标 X_Translated.lrc 也可能是 X.flac 的译文或 X_Translated.mp3 的原词。发音同理。
            string original = Path.ChangeExtension(Path.GetFullPath(track.Path), null)!;
            var stems = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { original };
            foreach (string suffix in new[] { "_Translated", "_Pronunciation" })
            {
                stems.Add(original + suffix);
                if (original.EndsWith(suffix, StringComparison.OrdinalIgnoreCase)) stems.Add(original[..^suffix.Length]);
            }
            string? cue = CuePrefix(files[0]);
            foreach (string stem in stems)
            {
                parameters.Add(id);
                parameters.Add(LocalMusicLocator.GetKey(stem) ?? throw new InvalidDataException("unsupported_track"));
                parameters.Add(stem);
                parameters.Add(cue);
                parameters.Add(cue == null ? null : cue + "\U0010FFFF");
                cue = null;
            }
        }
        if (targets.Count == 0) return;

        // CROSS JOIN 固定由候选范围驱动索引查找，防止查询计划改成对整张 Music 扫描。
        // 查询“基名.”范围（下一个字符为“/”），再按实际完整路径核实。
        // Path 的索引还覆盖未回填定位键的记录。UNION 在同一版本命中多个范围时去重。
        string ranges = string.Join(',', Enumerable.Repeat("(?,?,?,?,?)", parameters.Count / 5));
        using var rows = new BatchSql(db, $"""
            WITH ranges(owner,locator,stem,cueLo,cueHi) AS (VALUES {ranges}),
            peers(owner,id) AS (
                SELECT r.owner,m.Id FROM ranges r CROSS JOIN Music m
                WHERE m.LocalLocatorKey>=r.locator||'.' AND m.LocalLocatorKey<r.locator||'/'
                UNION
                SELECT r.owner,m.Id FROM ranges r CROSS JOIN Music m
                WHERE m.Path COLLATE NOCASE>=r.stem||'.' AND m.Path COLLATE NOCASE<r.stem||'/'
                UNION
                SELECT r.owner,m.Id FROM ranges r CROSS JOIN Music m
                WHERE r.cueLo IS NOT NULL AND m.CueLocatorKey>=r.cueLo AND m.CueLocatorKey<r.cueHi
            )
            SELECT p.owner,m.Path,m.CueTrackNo,m.CuePath,m.Title
            FROM peers p CROSS JOIN Music m ON m.Id=p.id
            WHERE m.Id<>p.owner AND COALESCE(m.SourceId,0)=0
            """, parameters.ToArray());
        while (rows.Next())
        {
            int owner = rows.Int(0);
            string path = rows.Text(1)!;
            if (rows.Int(2) > 0)
            {
                string? cue = rows.Text(3);
                if (string.IsNullOrEmpty(cue)) continue;
                if (!Path.IsPathFullyQualified(cue)) cue = Path.GetFullPath(cue, Path.GetDirectoryName(path)!);
                path = LyricsFilePolicy.CueSidecarBase(cue, rows.Int(2), rows.Text(4) ?? "");
            }
            var other = Targets(path);
            int mask = 0;
            for (int i = 0; i < 3; i++)
                if (other.Contains(targets[owner][i], StringComparer.OrdinalIgnoreCase)) mask |= 1 << i;
            tracks[owner].SidecarUsers!._counts[mask]++;
        }
    }
}
