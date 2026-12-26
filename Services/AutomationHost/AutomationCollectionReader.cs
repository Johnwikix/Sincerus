using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using SQLite;
using SQLitePCL;
using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.Utils;

namespace WinUIMusicPlayer.Services.Automation;

// 调用者持有同一读事务，保证总数、分页和版本选择来自同一份快照。
internal static class AutomationCollectionReader
{
    internal static PlaylistResult ListPlaylists(SQLiteConnection db, PlaylistCommand command, bool canExposePaths, CancellationToken token)
    {
        int offset = command.Offset ?? 0;
        int limit = command.Limit ?? 100;
        var (ids, total) = ReadIds(db, "FROM PlayList", "Id", "SortOrder, Id",
            "SELECT Id, Name FROM PlayList", command.Search, offset, limit, token);
        var page = ReadSummaries(db, ids, canExposePaths, token);
        RequireComplete(page.Count, Math.Clamp(total - offset, 0, limit), token);
        return new("list", Playlists: page, TotalPlaylists: total, Offset: offset, Limit: limit, HasMore: offset + page.Count < total);
    }

    internal static PlaylistResult GetPlaylist(SQLiteConnection db, PlaylistCommand command, bool canExposePaths, CancellationToken token)
    {
        int playlistId = command.PlaylistId!.Value;
        int offset = command.Offset ?? 0;
        int limit = command.Limit ?? 100;
        var summary = ReadSummary(db, playlistId, canExposePaths, token)
            ?? throw new InvalidDataException("playlist_not_found");
        int totalTracks = summary.SongCount;
        List<PlaylistTrackItemInfo> tracks = [];
        if (offset < totalTracks)
        {
            foreach (var row in ReadEntryDetails(db, playlistId, limit, offset))
            {
                token.ThrowIfCancellationRequested();
                bool isUnavailable = row.IsUnavailable();
                string? title = isUnavailable && row.M3u8Path != null
                    ? MusicPlaylistFile.DisplayTitle(new(row.M3u8Path, row.M3u8ExtInfo, row.M3u8Cue, row.M3u8CueStart, row.M3u8CueStop))
                    : row.Title;
                tracks.Add(new(
                    EntryId: row.EntryId,
                    Position: offset + tracks.Count,
                    Order: row.EntryOrder,
                    MusicId: row.MusicId,
                    ResolvedMusicId: isUnavailable ? null : row.ResolvedMusicId,
                    SongId: row.SongId,
                    RequestedMusicId: row.RequestedMusicId,
                    Title: title ?? "",
                    Artist: row.Author ?? "",
                    Album: row.Album ?? "",
                    DurationMs: Math.Max(0, row.Duration / TimeSpan.TicksPerMillisecond),
                    SourceId: row.MusicSourceId != 0 ? row.MusicSourceId : null,
                    CueTrackNo: row.CueTrackNo != 0 ? row.CueTrackNo : null,
                    IsUnavailable: isUnavailable,
                    RemoteTrackGuid: string.IsNullOrEmpty(row.RemoteTrackGuid) ? null : row.RemoteTrackGuid,
                    RemoteSourceId: row.RemoteSourceId is > 0 ? row.RemoteSourceId : null,
                    M3u8Path: canExposePaths ? row.M3u8Path : null));
            }
        }

        RequireComplete(tracks.Count, Math.Clamp(totalTracks - offset, 0, limit), token);
        return new(
            "get",
            Playlist: summary,
            Tracks: tracks,
            TotalTracks: totalTracks,
            Offset: offset,
            Limit: limit,
            HasMore: offset + tracks.Count < totalTracks);
    }

    internal static (int Count, int Skipped) WriteEntries(SQLiteConnection db, int playlistId, string playlistName,
        StringBuilder content, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        int total = db.ExecuteScalar<int>("SELECT COUNT(*) FROM PlayListMusic WHERE PlayListId=?", playlistId);
        token.ThrowIfCancellationRequested();
        int entryCount = 0;
        int skippedCount = 0;
        content.AppendLine("#EXTM3U");
        content.AppendLine("# Playlist: " + playlistName.Replace('\r', ' ').Replace('\n', ' '));
        content.AppendLine($"# Created: {DateTime.Now:yyyy-MM-dd HH:mm:ss}");
        foreach (var row in ReadEntryDetails(db, playlistId))
        {
            token.ThrowIfCancellationRequested();
            if (row.IsUnavailable())
            {
                if (!string.IsNullOrEmpty(row.M3u8Path))
                {
                    var relation = new PlayListMusic
                    {
                        M3u8Path = row.M3u8Path,
                        M3u8ExtInfo = row.M3u8ExtInfo,
                        M3u8Cue = row.M3u8Cue,
                        M3u8CueStart = row.M3u8CueStart,
                        M3u8CueStop = row.M3u8CueStop
                    };
                    MusicPlaylistFile.WriteEntry(content, new PlayListMusicItem { IsUnavailable = true, M3u8Relation = relation });
                    entryCount++;
                }
                else
                {
                    skippedCount++;
                }
                continue;
            }
            var music = new Music
            {
                Author = row.Author ?? "",
                Title = row.Title ?? "",
                Duration = TimeSpan.FromTicks(Math.Max(0, row.Duration)),
                Path = row.MusicPath ?? "",
                CueTrackNo = row.CueTrackNo,
                CuePath = row.CuePath ?? "",
                StartSample = row.StartSample,
                EndSample = row.EndSample,
                SampleRate = row.SampleRate
            };
            MusicPlaylistFile.WriteEntry(content, music);
            entryCount++;
        }
        RequireComplete(entryCount + skippedCount, total, token);
        return (entryCount, skippedCount);
    }

    // sqlite-net 的行枚举在 sqlite3_step 出错时也可能提前结束。按同一事务的总数检查，
    // 防止把不完整的分页或导出作为成功结果，尤其是覆盖已有 M3U8 时。
    private static void RequireComplete(int actual, int expected, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (actual != expected) throw new InvalidDataException("storage_error");
    }

    internal static PlaylistSummaryInfo? ReadSummary(SQLiteConnection db, int playlistId, bool canExposePaths, CancellationToken token) =>
        ReadSummaries(db, [playlistId], canExposePaths, token).SingleOrDefault();

    [DynamicDependency(DynamicallyAccessedMemberTypes.All, typeof(PlaylistRow))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.All, typeof(BindingRow))]
    internal static List<PlaylistSummaryInfo> ReadSummaries(SQLiteConnection db, List<int>? page, bool canExposePaths, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (page is { Count: 0 }) return [];
        // 仅重排和远程拉取返回所有歌单。其余调用传入本页的整数 ID，批量查询计数、来源及绑定。
        string? ids = page is null ? null : string.Join(',', page);
        string source = canExposePaths ? "(SELECT PathKey FROM M3u8ImportSource WHERE PlaylistId=p.Id)" : "NULL";
        var playlists = db.Query<PlaylistRow>($"""
            SELECT p.Id, p.Name, p.SortOrder, p.CreationOrigin, {source} AS SourcePath,
                   (SELECT COUNT(*) FROM PlayListMusic WHERE PlayListId=p.Id) AS SongCount
            FROM PlayList p {(ids is null ? "" : $"WHERE p.Id IN ({ids})")}
            ORDER BY p.SortOrder, p.Id
            """);
        var bindings = ReadBindings(db, ids, token);
        var summaries = new List<PlaylistSummaryInfo>(playlists.Count);
        foreach (var p in playlists)
        {
            token.ThrowIfCancellationRequested();
            bindings.TryGetValue(p.Id, out var plBindings);
            summaries.Add(new(p.Id, p.Name ?? "", p.SortOrder, p.SongCount, p.CreationOrigin.ToString(), p.SourcePath, plBindings));
        }
        return summaries;
    }

    private static Dictionary<int, List<PlaylistRemoteBindingInfo>> ReadBindings(SQLiteConnection db, string? ids, CancellationToken token)
    {
        var result = new Dictionary<int, List<PlaylistRemoteBindingInfo>>();
        var rows = db.DeferredQuery<BindingRow>($"""
            SELECT DISTINCT b.LocalId, c.SourceId, s.Kind AS SourceKind,
                   b.RemoteGuid, b.VerificationPending, b.DeleteRequested
            FROM RemoteSyncPlaylistBinding b
            JOIN RemoteSyncSource c ON c.AccountKey<>''
            LEFT JOIN RemoteSyncScope z ON z.AccountKey=c.AccountKey
            JOIN WebDavSource s ON s.Id=c.SourceId
            WHERE b.Detached=0 {(ids is null ? "" : $"AND b.LocalId IN ({ids})")}
              AND b.AccountKey=(CAST(COALESCE(z.SourceId,c.SourceId) AS TEXT)||'/'||c.AccountKey)
            ORDER BY b.LocalId, c.SourceId
            """);
        foreach (var r in rows)
        {
            token.ThrowIfCancellationRequested();
            if (!result.TryGetValue(r.LocalId, out var list))
                result[r.LocalId] = list = [];
            list.Add(new(r.SourceId, r.SourceKind.ToString(), r.RemoteGuid ?? "",
                string.IsNullOrEmpty(r.RemoteGuid), r.VerificationPending, r.DeleteRequested));
        }
        return result;
    }

    // 先用窄索引确定页内条目，再解析固定/首选版本。导出直接遍历全表中的本歌单条目。
    [DynamicDependency(DynamicallyAccessedMemberTypes.All, typeof(EntryDetailRow))]
    private static IEnumerable<EntryDetailRow> ReadEntryDetails(SQLiteConnection db, int playlistId, int? limit = null, int offset = 0)
    {
        string source = limit.HasValue
            ? "(SELECT Id FROM PlayListMusic WHERE PlayListId=? ORDER BY [Order] DESC, Id LIMIT ? OFFSET ?) page JOIN PlayListMusic p ON p.Id=page.Id"
            : "PlayListMusic p";
        string filter = limit.HasValue ? "" : "WHERE p.PlayListId=?";
        return db.DeferredQuery<EntryDetailRow>($"""
            SELECT p.Id AS EntryId, p.[Order] AS EntryOrder, p.MusicId, p.SongId, p.RequestedMusicId,
                   p.RemoteTrackGuid, p.RemoteSourceId, p.M3u8Path, p.M3u8ExtInfo, p.M3u8Cue, p.M3u8CueStart, p.M3u8CueStop,
                   m.Id AS ResolvedMusicId, m.Title, m.Author, m.Album, m.Duration,
                   m.SourceId AS MusicSourceId, m.CueTrackNo, m.IsMissing, m.IsDetached, m.IsCueContainer, m.CueMappingActive,
                   m.Path AS MusicPath, m.CuePath, m.StartSample, m.EndSample, m.SampleRate
            FROM {source}
            LEFT JOIN Song s ON s.Id=p.SongId AND s.MergedIntoSongId IS NULL
            LEFT JOIN Music m ON m.Id=COALESCE(
                p.RequestedMusicId,
                CASE WHEN p.SongId > 0 THEN COALESCE(
                    (SELECT pm.Id FROM Music pm
                     WHERE pm.Id=s.PreferredMusicId AND pm.SongId=p.SongId
                       AND COALESCE(pm.IsDetached,0)=0 AND COALESCE(pm.IsCueContainer,0)=0 AND COALESCE(pm.IsMissing,0)=0),
                    (SELECT am.Id FROM Music am
                     WHERE am.SongId=p.SongId
                       AND COALESCE(am.IsDetached,0)=0 AND COALESCE(am.IsCueContainer,0)=0
                     ORDER BY am.IsMissing ASC, am.Id ASC LIMIT 1),
                    p.MusicId)
                ELSE p.MusicId END)
            {filter}
            ORDER BY p.[Order] DESC, p.Id ASC
            """, limit.HasValue ? [playlistId, limit.Value, offset] : [playlistId]);
    }

    [DynamicDependency(DynamicallyAccessedMemberTypes.All, typeof(FavoriteRow))]
    internal static FavoritesResult ListFavorites(SQLiteConnection db, FavoritesCommand command, CancellationToken token)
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
            var rows = db.DeferredQuery<FavoriteRow>($"""
                SELECT s.Id AS SongId, s.FavoriteOrder, m.Id, COALESCE(m.Title,s.Title) AS Title,
                       COALESCE(m.Author,s.Artist) AS Artist, COALESCE(m.Album,s.Album) AS Album,
                       m.Duration, m.SourceId, m.CueTrackNo, m.Extension, m.SampleRate, m.BitDepth
                {representative} AND s.Id IN ({string.Join(',', ids)}) ORDER BY {order}
                """);
            foreach (var row in rows)
            {
                token.ThrowIfCancellationRequested();
                items.Add(new(
                    Position: offset + items.Count,
                    Order: row.FavoriteOrder,
                    MusicId: row.Id,
                    SongId: row.SongId,
                    Title: row.Title ?? "",
                    Artist: row.Artist ?? "",
                    Album: row.Album ?? "",
                    DurationMs: Math.Max(0, row.Duration / TimeSpan.TicksPerMillisecond),
                    SourceId: row.SourceId != 0 ? row.SourceId : null,
                    CueTrackNo: row.CueTrackNo != 0 ? row.CueTrackNo : null,
                    Format: string.IsNullOrEmpty(row.Extension) ? null : row.Extension.TrimStart('.').ToLowerInvariant(),
                    SampleRate: row.SampleRate > 0 ? row.SampleRate : null,
                    BitDepth: row.BitDepth > 0 ? row.BitDepth : null));
            }
        }

        RequireComplete(items.Count, Math.Clamp(total - offset, 0, limit), token);
        return new("list", Items: items, Total: total, Offset: offset, Limit: limit, HasMore: offset + items.Count < total);
    }

    private static (List<int> Ids, int Total) ReadIds(SQLiteConnection db, string from, string id, string order,
        string searchSql, string? search, int offset, int limit, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (search is null)
        {
            int count = db.ExecuteScalar<int>($"SELECT COUNT(*) {from}");
            token.ThrowIfCancellationRequested();
            if (offset >= count) return ([], count);
            var page = db.QueryScalars<int>($"SELECT {id} {from} ORDER BY {order} LIMIT ? OFFSET ?", limit, offset);
            token.ThrowIfCancellationRequested();
            return (page, count);
        }

        // SQLite NOCASE 只折叠 ASCII，LIKE 还会解释通配符。仅流式读取 ID 和匹配列，
        // 逐项沿用 OrdinalIgnoreCase；扫描完整结果用于精确计数，只保留本页 ID。
        var ids = new List<int>(limit);
        int total = 0;
        BatchSql.Check(raw.sqlite3_prepare_v2(db.Handle, $"{searchSql} ORDER BY {order}", out var statement), token);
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

    private sealed class FavoriteRow
    {
        public int Id { get; set; }
        public int SongId { get; set; }
        public int FavoriteOrder { get; set; }
        public string? Title { get; set; }
        public string? Artist { get; set; }
        public string? Album { get; set; }
        public long Duration { get; set; }
        public int SourceId { get; set; }
        public int CueTrackNo { get; set; }
        public string? Extension { get; set; }
        public int SampleRate { get; set; }
        public int BitDepth { get; set; }
    }

    private sealed class PlaylistRow
    {
        public int Id { get; set; }
        public string? Name { get; set; }
        public int SortOrder { get; set; }
        public PlaylistCreationOrigin CreationOrigin { get; set; }
        public int SongCount { get; set; }
        public string? SourcePath { get; set; }
    }

    private sealed class BindingRow
    {
        public int LocalId { get; set; }
        public int SourceId { get; set; }
        public RemoteSourceKind SourceKind { get; set; }
        public string? RemoteGuid { get; set; }
        public bool VerificationPending { get; set; }
        public bool DeleteRequested { get; set; }
    }

    private sealed class EntryDetailRow
    {
        internal bool IsUnavailable() =>
            ResolvedMusicId is not > 0 || IsDetached || IsCueContainer ||
            CueTrackNo > 0 && !CueMappingActive || IsMissing && MusicSourceId == 0 ||
            M3u8Cue is not null && !MusicPlaylistFile.MatchesCueRange(M3u8CueStart, M3u8CueStop, StartSample, EndSample, SampleRate);

        public int EntryId { get; set; }
        public int EntryOrder { get; set; }
        public int MusicId { get; set; }
        public int SongId { get; set; }
        public int? RequestedMusicId { get; set; }
        public string? RemoteTrackGuid { get; set; }
        public int? RemoteSourceId { get; set; }
        public string? M3u8Path { get; set; }
        public string? M3u8ExtInfo { get; set; }
        public string? M3u8Cue { get; set; }
        public string? M3u8CueStart { get; set; }
        public string? M3u8CueStop { get; set; }
        public int? ResolvedMusicId { get; set; }
        public string? Title { get; set; }
        public string? Author { get; set; }
        public string? Album { get; set; }
        public long Duration { get; set; }
        public int MusicSourceId { get; set; }
        public int CueTrackNo { get; set; }
        public bool IsMissing { get; set; }
        public bool IsDetached { get; set; }
        public bool IsCueContainer { get; set; }
        public bool CueMappingActive { get; set; }
        public string? MusicPath { get; set; }
        public string? CuePath { get; set; }
        public long StartSample { get; set; }
        public long EndSample { get; set; }
        public int SampleRate { get; set; }
    }
}
