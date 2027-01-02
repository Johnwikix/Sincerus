using System;
using System.Collections.Generic;
using System.IO;
using SQLitePCL;
using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.Services.Lyrics;

namespace WinUIMusicPlayer.Services.Automation;

internal sealed record LyricCache(string Kind, LyricsDocument? Document, long Revision, bool Changed);

// 仅歌词管理需要的列按页一次取得。缓存必须仍属于相同路径和相同的服务配置。
internal sealed record LyricContext(string SidecarBase, int SharedVersions, int? RemoteKind, LyricCache? Online, LyricCache? Server)
{
    internal static void Capture(sqlite3 db, string ids, Dictionary<int, TrackSnapshot> tracks, ref int size)
    {
        using var rows = new BatchSql(db, $"""
            SELECT m.Id,m.CuePath,(SELECT count(*) FROM Music p WHERE p.SongId=m.SongId AND coalesce(p.IsDetached,0)=0),
                w.Kind,a.SourceKind,a.TrackPath=m.Path AND (a.SourceKind='AutomaticOnline' OR
                    (w.Enabled=1 AND a.SourceRevision=w.ConfigurationRevision)),a.Revision,
                a.Lyrics,a.LyricsFormat,a.TranslatedLyrics,a.PronunciationLyrics
            FROM Music m LEFT JOIN WebDavSource w ON w.Id=m.SourceId
            LEFT JOIN AutomaticLyrics a ON a.MusicId=m.Id AND a.SourceKind IN ('AutomaticOnline','FeiNiu')
            WHERE m.Id IN ({ids})
            """);
        while (rows.Next())
        {
            var track = tracks[rows.Int(0)];
            var context = track.LyricContext ?? new(track.CueTrackNo > 0
                ? LyricsFilePolicy.CueSidecarBase(rows.Text(1) ?? "", track.CueTrackNo, track.Track.Title)
                : track.Path, rows.Int(2), rows.NullableInt(3), null, null);
            if (rows.Text(4) is { } kind)
            {
                bool current = rows.Int(5) != 0;
                LyricsDocument? doc = current
                    ? new(new(rows.Text(7) ?? "", (LyricsFormat)rows.Int(8)), rows.Text(9), rows.Text(10))
                    : null;
                size += (doc?.Original.Content.Length ?? 0) + (doc?.TranslationLrc?.Length ?? 0) + (doc?.PronunciationLrc?.Length ?? 0);
                if (size > Wire.MaxBytes * 2) throw new InvalidDataException("too_large");
                var cache = new LyricCache(kind, doc, rows.Number(6), !current);
                context = kind == LyricsSnapshot.AutomaticOnlineKind ? context with { Online = cache } : context with { Server = cache };
            }
            track.LyricContext = context;
        }
    }
}
