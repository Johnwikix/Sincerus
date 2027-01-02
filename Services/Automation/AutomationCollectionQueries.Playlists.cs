using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using SQLitePCL;
using WinUIMusicPlayer.Utils;

namespace WinUIMusicPlayer.Services.Automation;

internal static partial class AutomationCollectionQueries
{
    private static PlaylistResult ListPlaylists(sqlite3 db, PlaylistCommand command, bool canExposePaths, CancellationToken token)
    {
        int offset = command.Offset ?? 0;
        int limit = command.Limit ?? 100;
        var (ids, total) = ReadIds(db, "FROM PlayList", "Id", "SortOrder, Id",
            "SELECT Id, Name FROM PlayList", command.Search, offset, limit, token);
        var page = ReadSummaries(db, ids, canExposePaths, token);
        RequireComplete(page.Count, Math.Clamp(total - offset, 0, limit), token);
        return new("list", Playlists: page, TotalPlaylists: total, Offset: offset, Limit: limit, HasMore: offset + page.Count < total);
    }

    private static PlaylistResult GetPlaylist(sqlite3 db, PlaylistCommand command, bool canExposePaths, CancellationToken token)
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
            foreach (var row in ReadEntryDetails(db, playlistId, token, limit, offset))
            {
                token.ThrowIfCancellationRequested();
                bool isUnavailable = row.IsUnavailable;
                string? title = isUnavailable && row.M3u8Path != null
                    ? ImportedTitle(row.M3u8Path, row.M3u8ExtInfo)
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
                    SourceId: Nonzero(row.MusicSourceId),
                    CueTrackNo: Nonzero(row.CueTrackNo),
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

    private static string ImportedTitle(string path, string? extInfo)
    {
        // #EXTINF 可能带艺人前缀、引号或多段路径。发现地址时整体丢弃标签，
        // 从条目自身提取文件名，避免 MCP 只读访问在裁掉路径字段后仍通过标题拿到地址。
        string? label = MusicPlaylistEntry.ExtInfoTitle(extInfo);
        if (label != null && !ContainsLocation(label)) return label;
        int scheme = path.IndexOf("://", StringComparison.Ordinal);
        if (scheme >= 0)
        {
            int end = path.AsSpan().IndexOfAny('?', '#');
            if (end >= 0) path = path[..end];
            if (path.Length <= scheme + 3 || path.IndexOf('/', scheme + 3) < 0) return "";
        }
        return MusicPlaylistEntry.FileName(path);
    }

    private static bool ContainsLocation(ReadOnlySpan<char> label)
    {
        for (int i = 0; i + 2 < label.Length; i++)
        {
            if (char.IsAsciiLetter(label[i]) && label[i + 1] == ':' && label[i + 2] is '/' or '\\')
                return true;
            if (label[i] is '/' or '\\' && label[i + 1] is '/' or '\\' && !char.IsWhiteSpace(label[i + 2]))
                return true;
        }
        return false;
    }

    internal static PlaylistSummaryInfo? ReadSummary(sqlite3 db, int playlistId, bool canExposePaths, CancellationToken token) =>
        ReadSummaries(db, [playlistId], canExposePaths, token).SingleOrDefault();

    internal static List<PlaylistSummaryInfo> ReadSummaries(sqlite3 db, List<int>? page, bool canExposePaths, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (page is { Count: 0 }) return [];
        // 仅重排和远程拉取返回所有歌单，其余查询只绑定本页 ID。
        object?[] ids = page?.Cast<object?>().ToArray() ?? [];
        string? parameters = page == null ? null : Placeholders(ids.Length);
        string source = canExposePaths ? "(SELECT PathKey FROM M3u8ImportSource WHERE PlaylistId=p.Id)" : "NULL";
        var bindings = ReadBindings(db, parameters, ids, token);
        using var row = new BatchSql(db, $"""
            SELECT p.Id, p.Name, p.SortOrder, p.CreationOrigin, {source},
                   (SELECT COUNT(*) FROM PlayListMusic WHERE PlayListId=p.Id)
            FROM PlayList p {(parameters is null ? "" : $"WHERE p.Id IN ({parameters})")}
            ORDER BY p.SortOrder, p.Id
            """, ids);
        var summaries = new List<PlaylistSummaryInfo>(ids.Length);
        while (row.Next(token))
        {
            int id = row.Int(0);
            bindings.TryGetValue(id, out var plBindings);
            summaries.Add(new(id, row.Text(1) ?? "", row.Int(2), row.Int(5), CreationOrigin(row.Int(3)), row.Text(4), plBindings));
        }
        return summaries;
    }

    // 按持久化枚举值返回既有协议名称。CLI 不引用 WinUI 模型及其 sqlite-net 特性。
    private static string CreationOrigin(int value) => value switch
    {
        0 => "Local",
        1 => "FeiNiu",
        2 => "Jellyfin",
        3 => "Navidrome",
        4 => "M3u8",
        _ => value.ToString(CultureInfo.InvariantCulture)
    };

    private static string SourceKind(int value) => value switch
    {
        0 => "WebDav",
        1 => "Jellyfin",
        2 => "Navidrome",
        3 => "FeiNiu",
        _ => value.ToString(CultureInfo.InvariantCulture)
    };

    private static Dictionary<int, List<PlaylistRemoteBindingInfo>> ReadBindings(sqlite3 db, string? parameters,
        object?[] ids, CancellationToken token)
    {
        var result = new Dictionary<int, List<PlaylistRemoteBindingInfo>>();
        using var row = new BatchSql(db, $"""
            SELECT DISTINCT b.LocalId, c.SourceId, s.Kind AS SourceKind,
                   b.RemoteGuid, b.VerificationPending, b.DeleteRequested
            FROM RemoteSyncPlaylistBinding b
            JOIN RemoteSyncSource c ON c.AccountKey<>''
            LEFT JOIN RemoteSyncScope z ON z.AccountKey=c.AccountKey
            JOIN WebDavSource s ON s.Id=c.SourceId
            WHERE b.Detached=0 {(parameters is null ? "" : $"AND b.LocalId IN ({parameters})")}
              AND b.AccountKey=(CAST(COALESCE(z.SourceId,c.SourceId) AS TEXT)||'/'||c.AccountKey)
            ORDER BY b.LocalId, c.SourceId
            """, ids);
        while (row.Next(token))
        {
            int localId = row.Int(0);
            if (!result.TryGetValue(localId, out var list)) result[localId] = list = [];
            string guid = row.Text(3) ?? "";
            list.Add(new(row.Int(1), SourceKind(row.Int(2)), guid, guid.Length == 0, row.Int(4) != 0, row.Int(5) != 0));
        }
        return result;
    }

    internal readonly record struct EntryDetailRow(
        int EntryId, int EntryOrder, int MusicId, int SongId, int? RequestedMusicId,
        string? RemoteTrackGuid, int? RemoteSourceId, string? M3u8Path, string? M3u8ExtInfo,
        string? M3u8Cue, string? M3u8CueStart, string? M3u8CueStop,
        int? ResolvedMusicId, string? Title, string? Author, string? Album, long Duration,
        int MusicSourceId, int CueTrackNo, bool IsMissing, bool IsDetached, bool IsCueContainer, bool CueMappingActive,
        string? MusicPath, string? CuePath, long StartSample, long EndSample, int SampleRate)
    {
        internal bool IsUnavailable => UnavailableReason(ResolvedMusicId, IsDetached, IsCueContainer, CueTrackNo,
            CueMappingActive, IsMissing, MusicSourceId, M3u8Cue, M3u8CueStart, M3u8CueStop,
            StartSample, EndSample, SampleRate) != null;
    }

    internal static string? UnavailableReason(int? resolved, bool detached, bool container, int cueTrackNo,
        bool cueActive, bool missing, int source, string? cue, string? start, string? stop,
        long startSample, long endSample, int sampleRate)
    {
        if (resolved is not > 0) return "unresolved";
        if (detached) return "detached";
        if (container) return "container";
        if (cueTrackNo > 0 && !cueActive) return "cue_inactive";
        if (missing && source == 0) return "missing";
        return cue != null && !MusicPlaylistEntry.MatchesCueRange(start, stop, startSample, endSample, sampleRate)
            ? "cue_range_changed" : null;
    }

    // 修订值与导出必须选择相同版本。
    internal const string PlaylistMediaJoin = """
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
            """;

    // 先用窄索引确定页内条目，再解析固定/首选版本。只有不分页的导出需要媒体和 CUE 文件路径。
    internal static IEnumerable<EntryDetailRow> ReadEntryDetails(sqlite3 db, int playlistId, CancellationToken token,
        int? limit = null, int offset = 0)
    {
        string source = limit.HasValue
            ? "(SELECT Id FROM PlayListMusic WHERE PlayListId=? ORDER BY [Order] DESC, Id LIMIT ? OFFSET ?) page JOIN PlayListMusic p ON p.Id=page.Id"
            : "PlayListMusic p";
        string filter = limit.HasValue ? "" : "WHERE p.PlayListId=?";
        using var row = new BatchSql(db, $"""
            SELECT p.Id AS EntryId, p.[Order] AS EntryOrder, p.MusicId, p.SongId, p.RequestedMusicId,
                   p.RemoteTrackGuid, p.RemoteSourceId, p.M3u8Path, p.M3u8ExtInfo, p.M3u8Cue, p.M3u8CueStart, p.M3u8CueStop,
                   m.Id AS ResolvedMusicId, m.Title, m.Author, m.Album, m.Duration,
                   m.SourceId AS MusicSourceId, m.CueTrackNo, m.IsMissing, m.IsDetached, m.IsCueContainer, m.CueMappingActive,
                   {(limit.HasValue ? "NULL, NULL" : "m.Path, m.CuePath")}, m.StartSample, m.EndSample, m.SampleRate
            FROM {source}
            {PlaylistMediaJoin}
            {filter}
            ORDER BY p.[Order] DESC, p.Id ASC
            """, limit.HasValue ? [playlistId, limit.Value, offset] : [playlistId]);
        while (row.Next(token))
        {
            yield return new(
                row.Int(0), row.Int(1), row.Int(2), row.Int(3), row.NullableInt(4),
                row.Text(5), row.NullableInt(6), row.Text(7), row.Text(8), row.Text(9), row.Text(10), row.Text(11),
                row.NullableInt(12), row.Text(13), row.Text(14), row.Text(15), row.Number(16),
                row.Int(17), row.Int(18), row.Int(19) != 0, row.Int(20) != 0, row.Int(21) != 0, row.Int(22) != 0,
                row.Text(23), row.Text(24), row.Number(25), row.Number(26), row.Int(27));
        }
    }
}
