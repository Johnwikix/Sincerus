using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using SQLite;
using WinUIMusicPlayer.Services.WebDav;
using WinUIMusicPlayer.Services.Lyrics;

namespace WinUIMusicPlayer.Services.Automation
{
    internal interface IScanRuntime
    {
        MusicDatabaseService Database { get; }
    }

    // 连接由外层离线租约持有。只挂接现成曲库，不运行建表、迁移、监听、播放器或网络初始化。
    internal sealed class HeadlessScanRuntime : IMaintenanceRuntime, IScanRuntime, IAsyncDisposable
    {
        private readonly IDisposable _media;
        private readonly AppLifecycle _lifecycle = new();
        private readonly ApplicationTasks _tasks;
        public MusicDatabaseService Database { get; }
        public string CacheRoot { get; }
        public long CacheRevision => 0;
        public (bool Enabled, long? Limit) Policy => (false, null);
        public RemoteSourceBriefInfo WithProgress(RemoteSourceBriefInfo source) => source;
        public void ClearRemote(string root) => throw new InvalidDataException("online_required");
        public void Refresh() { }

        internal static Task<HeadlessScanRuntime> OpenAsync(SQLiteAsyncConnection db, Registration grant, string local,
            CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            return Task.FromResult(new HeadlessScanRuntime(db, grant, local));
        }

        private HeadlessScanRuntime(SQLiteAsyncConnection db, Registration grant, string local)
        {
            CacheRoot = grant.Policy.CacheRoot;
            string root = AutomationAudioCache.ResolveCacheRoot(local, grant.Policy);
            var cache = new RemoteAudioCache();
            // 仅读完整缓存。缓存根不可用不妨碍处理本地媒体，也不在新路径创建目录。
            try
            {
                if (LibraryLocation.IsLocalFile(WebDavCachePaths.Audio(root), local)) cache.Configure(false, root, null);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException) { }
            _media = App.UseMediaServices();
            _tasks = new(_lifecycle);
            try
            {
                Database = MusicDatabaseService.ForAutomation(db, _tasks, cache, root);
            }
            catch
            {
                _media.Dispose();
                throw;
            }
        }

        public async ValueTask DisposeAsync()
        {
            _lifecycle.TryBeginExit(out _);
            try { await _tasks.DrainCommittedAsync().ConfigureAwait(false); }
            finally
            {
                try { await _tasks.DrainAsync().ConfigureAwait(false); }
                finally { _media.Dispose(); }
            }
        }
    }
}

namespace WinUIMusicPlayer.Services
{
    public partial class MusicDatabaseService
    {
        internal static MusicDatabaseService ForAutomation(SQLiteAsyncConnection db, ApplicationTasks tasks,
            RemoteAudioCache cache, string root)
        {
            var parser = new LyricsParser();
            var service = new MusicDatabaseService(NullLogger<MusicDatabaseService>.Instance, parser, tasks, cache)
            {
                _dbConnection = db,
                _initializationStarted = 1,
                Versions = new SongVersionStore(db),
                Lyrics = new LyricsRepository(db, parser),
                Analysis = new AudioAnalysis.AnalysisRepository(db, () => root)
            };
            service._initializedTcs.TrySetResult();
            return service;
        }
    }
}
