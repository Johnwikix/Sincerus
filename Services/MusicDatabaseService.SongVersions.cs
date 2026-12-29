using System.Collections.Generic;
using System.Threading.Tasks;

namespace WinUIMusicPlayer.Services;

public partial class MusicDatabaseService
{
    /// <summary>按歌单出现项移除，保留同歌曲其他位置。</summary>
    public async Task RemovePlaylistEntriesAsync(int playlistId, IReadOnlyList<int> entryIds)
    {
        if (entryIds.Count == 0) return;
        var snapshot = new List<int>(entryIds);
        bool changed = false;
        await _dbConnection.RunInTransactionAsync(db =>
        {
            foreach (int entryId in snapshot)
            {
                if (db.Execute("DELETE FROM PlayListMusic WHERE PlayListId=? AND Id=?", playlistId, entryId) == 0) continue;
                RemoteSyncStore.RecordPlaylistRemoval(db, playlistId, entryId);
                changed = true;
            }
            if (changed) RemoteSyncStore.AdvanceRevision(db);
        });
        if (!changed) return;
        RemoteSyncDataChanged?.Invoke();
        await GetPlayListMusic();
    }
}
