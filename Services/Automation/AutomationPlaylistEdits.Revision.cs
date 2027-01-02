using System;
using System.Security.Cryptography;
using System.Threading;
using SQLitePCL;

namespace WinUIMusicPlayer.Services.Automation;

internal static partial class AutomationPlaylistEdits
{
    // 单歌单绑定所有条目；集合用于新建、重排、按来源替换，额外绑定可被替换的已导入成员。
    // 逐行散列，避免在大歌单上构造整份 JSON 或把本地路径和远端账号写入公开的修订值。
    internal static string Revision(sqlite3 db, int? playlistId, CancellationToken token)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData(playlistId.HasValue ? "playlist-v1"u8 : "playlists-v1"u8);
        Append(playlistId.HasValue ? "WHERE p.Id=?" : "", """
            SELECT json_array(p.Id,p.Name,p.SortOrder,p.CreationOrigin,i.PathKey,i.FileHash,i.ImportedMembers)
            FROM PlayList p LEFT JOIN M3u8ImportSource i ON i.PlaylistId=p.Id
            """, "p.Id");
        Append(playlistId.HasValue ? "WHERE LocalId=?" : "", """
            SELECT json_array(LocalId,AccountKey,RemoteGuid,BaseName,DesiredName,VerificationPending,DeleteRequested,AddPermission,Detached)
            FROM RemoteSyncPlaylistBinding
            """, "LocalId,AccountKey");
        Append(playlistId.HasValue ? "WHERE PlayListId=?" : "WHERE PlayListId IN (SELECT PlaylistId FROM M3u8ImportSource)", """
            SELECT json_array(PlayListId,Id,[Order],MusicId,SongId,RequestedMusicId,RemoteTrackGuid,RemoteSourceId,
                              RemoteAccountKey,M3u8Path,M3u8ExtInfo,M3u8Cue,M3u8CueStart,M3u8CueStop)
            FROM PlayListMusic
            """, "Id");
        if (playlistId.HasValue)
        {
            Append("WHERE p.PlayListId=?", $"""
                SELECT json_array(m.Id,m.Title,m.Author,m.Duration,m.SourceId,m.CueTrackNo,m.IsMissing,
                                  m.IsDetached,m.IsCueContainer,m.CueMappingActive,m.Path,m.CuePath,
                                  m.StartSample,m.EndSample,m.SampleRate)
                FROM PlayListMusic p
                {AutomationCollectionQueries.PlaylistMediaJoin}
                """, "p.Id");
        }
        return Convert.ToHexString(hash.GetHashAndReset());

        void Append(string where, string select, string order)
        {
            token.ThrowIfCancellationRequested();
            BatchSql.Check(raw.sqlite3_prepare_v2(db, $"{select} {where} ORDER BY {order}", out var row), token);
            using (row)
            {
                if (playlistId is int id) BatchSql.Check(raw.sqlite3_bind_int(row, 1, id), token);
                int status;
                while ((status = raw.sqlite3_step(row)) == raw.SQLITE_ROW)
                {
                    token.ThrowIfCancellationRequested();
                    hash.AppendData(raw.sqlite3_column_blob(row, 0));
                }
                if (status != raw.SQLITE_DONE) BatchSql.Check(status, token);
                hash.AppendData("\n"u8);
            }
        }
    }
}
