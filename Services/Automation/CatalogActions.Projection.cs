using System;
using System.Collections.Generic;
using System.IO;
using SQLitePCL;
using WinUIMusicPlayer.Services.WebDav;

namespace WinUIMusicPlayer.Services.Automation;

internal static partial class CatalogActions
{
    // 只有缺失的远程版本才会因有完整缓存而改变展示优先级。事务外只读取受管目录的文件信息。
    internal static HashSet<(string Key, long Length)>? ReadCachedMedia(AutomationContext context)
    {
        if (context.Query.Catalog?.SourceId == 0) return null;
        var cache = new HashSet<(string Key, long Length)>();
        context.VerifyCacheRoot();
        try
        {
            var root = AutomationAudioCache.ResolveCacheRoot(context.Local, context.Grant.Policy);
            string directory = WebDavCachePaths.Audio(root);
            if (!LibraryLocation.IsLocalFile(directory, context.Local)) return null;
            foreach (var file in new DirectoryInfo(directory).EnumerateFiles("*.audio"))
            {
                context.Token.ThrowIfCancellationRequested();
                if ((file.Attributes & (FileAttributes.Offline | FileAttributes.ReparsePoint)) != 0 ||
                    file.Name.Length != 70 || file.Length <= 0) continue;
                cache.Add((file.Name[..64].ToUpperInvariant(), file.Length));
            }
        }
        catch (Exception error) when (error is IOException or InvalidDataException or ArgumentException or UnauthorizedAccessException)
        {
            return null;
        }
        return cache.Count > 0 ? cache : null;
    }

    private readonly record struct DisplaySong(int MusicId, int SongId, int Source, string Artist, string Album, int Year,
        bool Cached = false, int Versions = 1, int[]? Sources = null);

    private static bool Cached(BatchSql row, HashSet<(string Key, long Length)>? files)
    {
        if (files == null || row.Int(2) == 0 || row.Int(7) == 0 || row.Number(15) <= 0) return false;
        string? identity = row.Text(16);
        if (string.IsNullOrEmpty(identity)) identity = $"webdav://{row.Int(2)}{row.Text(17)}";
        var modified = DateTimeOffset.TryParse(row.Text(18), out var date) ? date : (DateTimeOffset?)null;
        string key = WebDavCachePaths.AudioKey(identity, row.Text(19) ?? "", modified, row.Number(15));
        return files.Contains((key, row.Number(15)));
    }

    // 和 LibraryQueries.FindDisplayVersion 一样，先在指定来源内选代表，再按专辑或署名过滤。
    // 按 SongId 顺序流式读取，只暂存当前多版本组，单版本不构建排序集合。
    private static IEnumerable<DisplaySong> Projection(sqlite3 db, AutomationContext context, int? source)
    {
        string remote = context.CachedMedia == null ? "" : ", r.Length,r.ResourcePath,r.Href,r.Modified,r.ETag";
        string join = context.CachedMedia == null ? "" :
            " LEFT JOIN RemoteTrack r ON m.IsMissing=1 AND r.MusicId=m.Id AND r.SourceId=m.SourceId ";
        using var rows = new BatchSql(db, $"""
            SELECT m.Id,m.SongId,m.SourceId,m.Author,m.Album,m.Year,s.PreferredMusicId,m.IsMissing,
                   m.EncodingKind,m.CodecId,m.Extension,m.SampleRate,m.Channel,m.BitDepth,m.BitRate{remote}
            {VisibleFrom} {join} {VisibleWhere}
            ORDER BY m.SongId,m.Id
            """, source);
        var pool = new List<(DisplaySong Item, SongVersionPolicy.Selection Rank)>();
        bool more = rows.Next(context.Token);
        while (more)
        {
            int songId = rows.Int(1);
            int? preferred = rows.NullableInt(6);
            pool.Clear();
            do
            {
                bool cached = Cached(rows, context.CachedMedia);
                var item = new DisplaySong(rows.Int(0), songId, rows.Int(2), rows.Text(3) ?? "", rows.Text(4) ?? "", rows.Int(5), cached);
                pool.Add((item, new(item.MusicId, false, item.Source != 0, cached, rows.Int(7) != 0,
                    rows.Int(8), rows.Text(9), rows.Text(10), rows.Int(11), rows.Int(12), rows.Int(13), rows.Int(14))));
                more = rows.Next(context.Token);
            } while (more && rows.Int(1) == songId);

            if (pool.Count == 1) yield return pool[0].Item;
            else
            {
                var selected = SongVersionPolicy.Order(pool, preferred, static v => v.Rank)[0].Item;
                var sources = new int[pool.Count];
                for (int i = 0; i < sources.Length; i++) sources[i] = pool[i].Item.Source;
                yield return selected with { Versions = pool.Count, Sources = sources };
            }
        }
    }
}
