using System;
using System.Threading;
using System.Threading.Tasks;
using SQLite;
using SQLitePCL;
using WinUIMusicPlayer.Model.Stats;

namespace WinUIMusicPlayer.Services;

internal sealed partial class ListeningReportQuery(MusicDatabaseService library)
{
    internal async Task<ListeningReport> ReadAsync(ListeningReportRequest request, CancellationToken token)
    {
        await library.WhenInitialized.WaitAsync(token).ConfigureAwait(false);
        string path = library.GetDbConnection().DatabasePath;
        return await Task.Run(() => Read(path, request, token), token).ConfigureAwait(false);
    }

    internal static ListeningReport Read(string path, ListeningReportRequest request, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        using var connection = new SQLiteConnection(path, SQLiteOpenFlags.ReadOnly | SQLiteOpenFlags.FullMutex);
        // 排行分组按曲库规模增长。私有只读连接使用小页面缓存，排序可溢写到临时文件。
        connection.Execute("PRAGMA temp_store=FILE");
        connection.Execute("PRAGMA temp.cache_size=-512");
        connection.Execute("PRAGMA cache_size=-2048");
        connection.ExecuteScalar<long>("PRAGMA mmap_size=0");
        connection.BusyTimeout = TimeSpan.FromMilliseconds(400);
        var handle = connection.Handle;
        raw.sqlite3_progress_handler(handle, 4096, static state => ((CancellationToken)state).IsCancellationRequested ? 1 : 0, token);
        try
        {
            ListeningReport? report = null;
            connection.RunInTransaction(() => report = ReadSnapshot(handle, request, token));
            return report!;
        }
        finally
        {
            raw.sqlite3_progress_handler(handle, 0, null, null);
        }
    }
}
