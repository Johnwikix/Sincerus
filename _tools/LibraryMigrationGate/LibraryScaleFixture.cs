#if LIBRARY_MSIX_TEST
using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using SQLite;
using WinUIMusicPlayer.Services.Automation;
using WinUIMusicPlayer.Utils;

namespace WinUIMusicPlayer.Services;

// 仅在随机身份的开发包内运行。读写真实曲库服务，使用独立文件不断重扫，记录门闩等待与增量发布次数。
internal sealed class LibraryScaleFixture(SQLiteAsyncConnection db, MusicDatabaseService service) : IAsyncDisposable
{
    private static LibraryScaleFixture? _running;
    private readonly CancellationTokenSource _stop = new();
    private readonly ConcurrentQueue<long> _waits = new();
    private Task? _scanner;
    private int _scans, _publications, _publishedTracks;

    internal static void ObserveWait(long started) =>
        Volatile.Read(ref _running)?._waits.Enqueue(Stopwatch.GetElapsedTime(started).Ticks);

    internal static void ObservePublication(int count)
    {
        if (Volatile.Read(ref _running) is not { } instance) return;
        Interlocked.Increment(ref instance._publications);
        Interlocked.Add(ref instance._publishedTracks, count);
    }

    internal async Task<bool> HandleAsync(string request)
    {
        switch (request)
        {
            case "scale-seed":
                await SeedAsync();
                return true;
            case "scale-start":
                if (_scanner != null) throw new InvalidOperationException("Repeated scale session");
                Volatile.Write(ref _running, this);
                _scanner = ScanAsync(_stop.Token);
                return true;
            case "scale-stop":
                await StopAsync();
                var output = Path.Combine(AutomationIdentity.Local, "scale.txt");
                await File.WriteAllLinesAsync(output, (string[])[FormattableString.Invariant($"{_scans} {_publications} {_publishedTracks}"),
                    string.Join(' ', _waits)]);
                return true;
            default:
                return false;
        }
    }

    private Task SeedAsync() => db.RunInTransactionAsync(connection =>
    {
        if (connection.ExecuteScalar<int>("SELECT count(*) FROM Music") != 10)
            throw new InvalidOperationException("Expected a fresh library fixture");
        string folder = Path.GetDirectoryName(db.DatabasePath)!;
        if (!File.Exists(Path.Combine(folder, "scale-1320.flac"))) throw new FileNotFoundException("Missing scan file");
        connection.Execute("""
            WITH RECURSIVE seq(n) AS (VALUES(1000) UNION ALL SELECT n+1 FROM seq WHERE n<30999)
            INSERT INTO Song(Id,Title,Artist,Album,Revision,PreferredMusicId,LyricsSourceMusicId,IsFavorite,FavoriteOrder)
            SELECT n,'Scale','Artist','Collection',1,n,n,0,0 FROM seq
            """);
        connection.Execute("""
            INSERT INTO Music(Id,SongId,Title,TitleFromFileName,Author,Album,Path,Duration,MetadataRevision,SourceId,
                IsMissing,IsDetached,IsCueContainer,CueTrackNo,AdditionalMetadataRead,Year,Genre,Composer,TrackNumber,
                IsFavorite,[Order],LyricsOffsetMs)
            SELECT Id,Id,'Scale',0,'Artist','Collection',? || Id || '.flac',60000000,1,0,0,0,0,0,1,2001,'Blues','',1,0,0,0
            FROM Song WHERE Id>=1000
            """, Path.Combine(folder, "scale-"));
        connection.Execute("""
            INSERT INTO SongLyrics(SongId,Lyrics,LyricsFormat,SourceKind,SourceKey,Revision)
            SELECT Id,'[00:01.00]Scale',1,'User','',1 FROM Song WHERE Id>=1000
            """);
        connection.Execute("DELETE FROM SongAutoLinkDirty WHERE SongId>=1000");
        if (connection.ExecuteScalar<int>("SELECT count(*) FROM Music") != 30010)
            throw new InvalidOperationException("Wrong scale library size");
    });

    private async Task ScanAsync(CancellationToken token)
    {
        string path = Path.Combine(Path.GetDirectoryName(db.DatabasePath)!, "scale-1320.flac");
        var file = await Windows.Storage.StorageFile.GetFileFromPathAsync(path);
        while (!token.IsCancellationRequested)
        {
            using (await LibraryOperationGate.EnterAsync(token, reportBusy: false))
            {
                var (music, lyrics) = await ToolUtils.GetMusicInfo(file);
                if (music == null) throw new InvalidDataException("Could not read scan sample");
                music.Id = 1320;
                var result = await service.CommitScanBatchAsync(new[] { (music, lyrics ?? "") }, null, replaceExistingPath: true);
                if (result.Updated != 1 || result.Added.Count != 0) throw new InvalidDataException("Scan lost track");
                _scans++;
            }
            await Task.Delay(35, token);
        }
    }

    private async Task StopAsync()
    {
        if (_scanner is not { } scan) return;
        _scanner = null;
        Interlocked.CompareExchange(ref _running, null, this);
        _stop.Cancel();
        try { await scan; }
        catch (OperationCanceledException ex) when (ex.CancellationToken == _stop.Token) { }
    }

    public async ValueTask DisposeAsync()
    {
        try { await StopAsync(); }
        finally { _stop.Dispose(); }
    }
}
#endif
