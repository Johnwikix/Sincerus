using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using SQLitePCL;

namespace WinUIMusicPlayer.Services.Automation;

// 调用者负责校验登记、持有同一读事务并在返回连接前移除取消回调。
internal static partial class AutomationCollectionQueries
{
    internal static Reply Execute(sqlite3 db, Query query, Registration grant, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        bool paths = grant.Access == 2 && grant.Policy.WriteUntil > DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        Reply result = query switch
        {
            { Command: "playlists", Playlist: { Action: "list" } command } =>
                new("ok", Playlist: ListPlaylists(db, command, paths, token),
                    Revision: query.CollectionMetadata ? AutomationPlaylistEdits.Revision(db, null, token) : null),
            { Command: "playlists", Playlist: { Action: "get" } command } =>
                new("ok", Playlist: GetPlaylist(db, command, paths, token),
                    Revision: query.CollectionMetadata ? AutomationPlaylistEdits.Revision(db, command.PlaylistId, token) : null),
            { Command: "favorites", Favorites: { Action: "list" } command } =>
                new("ok", Favorites: ListFavorites(db, command, token)),
            { Command: "versions", Versions: { Action: "list" } command } =>
                new("ok", Versions: ListVersions(db, command, token)),
            { Command: "versions", Versions: { Action: "get" } command } =>
                new("ok", Versions: new("get", Group: ReadGroup(db, ResolveSongId(db, command, token), token))),
            _ => throw new InvalidDataException("invalid_arguments")
        };
        token.ThrowIfCancellationRequested();
        if (paths && result.Playlist != null && grant.Policy.WriteUntil <= DateTimeOffset.UtcNow.ToUnixTimeSeconds())
            throw new UnauthorizedAccessException();
        return result;
    }

    private static int? Nonzero(int value) => value != 0 ? value : null;
    private static int? Positive(int value) => value > 0 ? value : null;
    private static string? Format(string? extension) =>
        string.IsNullOrEmpty(extension) ? null : extension.TrimStart('.').ToLowerInvariant();

    private static void RequireComplete(int actual, int expected, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (actual != expected) throw new InvalidDataException("storage_error");
    }

    private static int Count(sqlite3 db, string sql, CancellationToken token, params object?[] args)
    {
        using var statement = new BatchSql(db, sql, args);
        if (!statement.Next(token)) throw new InvalidDataException("storage_error");
        return statement.Int(0);
    }

    private static string Placeholders(int count) => string.Join(',', Enumerable.Repeat("?", count));

    private static FavoritesResult ListFavorites(sqlite3 db, FavoritesCommand command, CancellationToken token)
    {
        int offset = command.Offset ?? 0;
        int limit = command.Limit ?? 100;
        const string order = "s.FavoriteOrder DESC, s.Id ASC";
        const string favorites = "s.IsFavorite=1 AND s.MergedIntoSongId IS NULL";
        const string fields = "COALESCE(m.Title,s.Title), COALESCE(m.Author,s.Artist), COALESCE(m.Album,s.Album)";
        string eligible = "v.SongId=s.Id AND COALESCE(v.IsDetached,0)=0 AND COALESCE(v.IsCueContainer,0)=0";
        if (command.IncludeRemote != true) eligible += " AND COALESCE(v.SourceId,0)=0";

        // 收藏按歌曲去重。可见的首选版本优先（包括缺失项），其次按缺失标记和版本 ID 排序。
        string representative = $"""
            FROM Song s JOIN Music m ON m.Id=COALESCE(
                (SELECT v.Id FROM Music v WHERE v.Id=s.PreferredMusicId AND {eligible}),
                (SELECT v.Id FROM Music v WHERE {eligible} ORDER BY v.IsMissing, v.Id LIMIT 1))
            WHERE {favorites}
            """;
        var (ids, total) = ReadIds(db,
            $"FROM Song s WHERE {favorites} AND EXISTS (SELECT 1 FROM Music v WHERE {eligible})",
            "s.Id", order, $"SELECT s.Id, {fields} {representative}", command.Search, offset, limit, token);
        var items = new List<FavoriteItemInfo>(ids.Count);
        if (ids.Count > 0)
        {
            using var row = new BatchSql(db, $"""
                SELECT s.Id, s.FavoriteOrder, m.Id, {fields},
                       m.Duration, m.SourceId, m.CueTrackNo, m.Extension, m.SampleRate, m.BitDepth
                {representative} AND s.Id IN ({Placeholders(ids.Count)}) ORDER BY {order}
                """, ids.Cast<object?>().ToArray());
            while (row.Next(token))
            {
                items.Add(new(
                    Position: offset + items.Count,
                    Order: row.Int(1),
                    MusicId: row.Int(2),
                    SongId: row.Int(0),
                    Title: row.Text(3) ?? "",
                    Artist: row.Text(4) ?? "",
                    Album: row.Text(5) ?? "",
                    DurationMs: Math.Max(0, row.Number(6) / TimeSpan.TicksPerMillisecond),
                    SourceId: Nonzero(row.Int(7)),
                    CueTrackNo: Nonzero(row.Int(8)),
                    Format: Format(row.Text(9)),
                    SampleRate: Positive(row.Int(10)),
                    BitDepth: Positive(row.Int(11))));
            }
        }

        RequireComplete(items.Count, Math.Clamp(total - offset, 0, limit), token);
        return new("list", Items: items, Total: total, Offset: offset, Limit: limit, HasMore: offset + items.Count < total);
    }

    private static (List<int> Ids, int Total) ReadIds(sqlite3 db, string from, string id, string order,
        string searchSql, string? search, int offset, int limit, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (search is null)
        {
            int count = Count(db, $"SELECT COUNT(*) {from}", token);
            if (offset >= count) return ([], count);
            using var row = new BatchSql(db, $"SELECT {id} {from} ORDER BY {order} LIMIT ? OFFSET ?", limit, offset);
            var page = new List<int>(limit);
            while (row.Next(token)) page.Add(row.Int(0));
            return (page, count);
        }

        // SQLite NOCASE 只折叠 ASCII，LIKE 还会解释通配符。仅流式读取 ID 和匹配列，
        // 逐项沿用 OrdinalIgnoreCase；扫描完整结果用于精确计数，只保留本页 ID。
        var ids = new List<int>(limit);
        int total = 0;
        BatchSql.Check(raw.sqlite3_prepare_v2(db, $"{searchSql} ORDER BY {order}", out var statement), token);
        using (statement)
        {
            int columns = raw.sqlite3_column_count(statement);
            int step;
            while ((step = raw.sqlite3_step(statement)) == raw.SQLITE_ROW)
            {
                token.ThrowIfCancellationRequested();
                for (int column = 1; column < columns; column++)
                {
                    if (!Contains(statement, column, search)) continue;
                    if (total >= offset && ids.Count < limit) ids.Add(raw.sqlite3_column_int(statement, 0));
                    total++;
                    break;
                }
            }
            if (step != raw.SQLITE_DONE) BatchSql.Check(step, token);
        }
        return (ids, total);
    }

    private static bool Contains(sqlite3_stmt statement, int column, string search)
    {
        // 先请求 UTF-8 文本，再同步读取当前列，避免在遍历大库时为每个短字段分配字符串。
        _ = raw.sqlite3_column_text(statement, column);
        ReadOnlySpan<byte> bytes = raw.sqlite3_column_blob(statement, column);
        if (bytes.Length > 512) return Encoding.UTF8.GetString(bytes).Contains(search, StringComparison.OrdinalIgnoreCase);
        Span<char> buffer = stackalloc char[512];
        int length = Encoding.UTF8.GetChars(bytes, buffer);
        return buffer[..length].Contains(search, StringComparison.OrdinalIgnoreCase);
    }
}
