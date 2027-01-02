using System.Threading.Tasks;
using WinUIMusicPlayer.Model;

namespace WinUIMusicPlayer.Services;

public partial class MusicDatabaseService
{
    // 与同步和自动化的发布顺序一致。事务完成前，旧快照不能跨过这次手排再覆盖 UI。
    internal async Task<bool> UpdatePlayListOrderBatch(int[] expectedIds, int[] targetIds)
    {
        await _remoteSyncPublishGate.WaitAsync();
        try
        {
            await _libraryPublishGate.WaitAsync();
            try
            {
                bool saved = false;
                await _dbConnection.RunInTransactionAsync(db => saved = PlaylistOrderStore.TryUpdate(db, expectedIds, targetIds));
                if (AppViewModel.CanPublishState && (!saved || !HasTargetOrder(targetIds)))
                {
                    // 等待发布锁时，之前的快照可能已将临时拖放顺序覆盖。只在发生竞争时重读。
                    var latest = await _dbConnection.QueryAsync<PlayList>("SELECT * FROM PlayList ORDER BY SortOrder,Id");
                    if (AppViewModel.CanPublishState) AppViewModel.ApplyLibraryPlaylists(latest);
                }
                return saved;
            }
            finally { _libraryPublishGate.Release(); }
        }
        finally { _remoteSyncPublishGate.Release(); }
    }

    private bool HasTargetOrder(int[] targetIds)
    {
        var current = AppViewModel.AllPlayList;
        if (current.Count != targetIds.Length) return false;
        for (int i = 0; i < targetIds.Length; i++)
            if (current[i].Id != targetIds[i]) return false;
        return true;
    }
}
