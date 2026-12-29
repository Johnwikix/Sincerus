#nullable enable
using Microsoft.Extensions.Logging;
using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using WinUIMusicPlayer.Model;
using ZLinq;

namespace WinUIMusicPlayer.Services;

public partial class MusicDatabaseService
{
    public async Task UpdatePlayListMusicOrderBatch(int playListId, IEnumerable<PlayListMusicItem> musicList)
    {
        try
        {
            var items = musicList.AsValueEnumerable().Select(static row => (row.EntryId, row.PlayListOrder)).ToArray();
            if (items.Length == 0) return;

            await _dbConnection.RunInTransactionAsync(conn =>
            {
                int changed = 0;
                for (int i = 0; i < items.Length; i++)
                {
                    var m = items[i];
                    changed += conn.Execute(
                        "UPDATE PlayListMusic SET [Order]=? WHERE PlayListId=? AND Id=? AND [Order]<>?",
                        m.PlayListOrder, playListId, m.EntryId, m.PlayListOrder);
                }
                if (changed != 0) RemoteSyncStore.AdvanceRevision(conn);
            });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, $"UpdatePlayListMusicOrderBatch 批量更新播放列表音乐排序时出错: {ex.Message}");
        }
    }

    public async Task<int> InsertPlayList(PlayList playList)
    {
        await _dbConnection.RunInTransactionAsync(db =>
            PlaylistService.InsertNew(db, playList, requireAccount: false));
        RemoteSyncDataChanged?.Invoke();
        return playList.Id;
    }

    internal async Task<List<PlayList>> ReadStartupPlaylistsAsync()
    {
        try
        {
            return await _dbConnection.QueryAsync<PlayList>("SELECT * FROM PlayList ORDER BY SortOrder,Id")
                .ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "初始化播放列表失败");
            return [];
        }
    }
}
