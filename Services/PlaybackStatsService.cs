using Microsoft.Extensions.Logging;
using SQLite;
using SQLitePCL;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.Model.Stats;
using WinUIMusicPlayer.ViewModel;

namespace WinUIMusicPlayer.Services
{
    /// <summary>
    /// 播放统计系统核心服务：
    /// 1. 记录每次播放会话（开始时间 / 歌曲元数据快照 / 实际收听时长）；
    /// 2. 参考 scrobble 语义，仅把收听时长达到歌曲总时长一定比例的会话写入历史；
    /// 3. 提供时间段内的汇总查询（总时长、曲目数、Top 歌曲 / 歌手 / 专辑、时段分布）。
    /// 历史表只存入达标会话：未达标会话在结算时直接丢弃，不占用存储。
    /// </summary>
    public class PlaybackStatsService
    {
        /// <summary>一次播放至少听过歌曲时长的该比例，才计入统计。</summary>
        public const double QualifiedRatio = 0.5;

        /// <summary>会话结算写入数据库完成后触发（任意线程）。</summary>
        public event Action? StatsUpdated;

        private readonly AppViewModel _appViewModel;
        private readonly MusicDatabaseService _musicDatabaseService;
        private readonly ILogger<PlaybackStatsService> _logger;
        private readonly Lock _sessionLock = new();

        private PlaybackHistory? _currentSession;

        /// <summary>当前会话上次心跳的播放位置（毫秒），用于按位置差分累计收听时长。</summary>
        private long _lastPositionMs = -1;

        private long _lastErrorLogTicks;

        private long _lastRebaseLogTicks;

        public PlaybackStatsService(AppViewModel appViewModel, MusicDatabaseService musicDatabaseService, ILogger<PlaybackStatsService> logger)
        {
            _appViewModel = appViewModel;
            _musicDatabaseService = musicDatabaseService;
            _logger = logger;
            _appViewModel.CurrentPlayingTimeChanged += OnCurrentPlayingTimeChanged;
        }

        private SQLiteAsyncConnection Db => _musicDatabaseService.GetDbConnection();

        /// <summary>当前正在收听的会话（可能为 null）。</summary>
        public PlaybackHistory? CurrentSession
        {
            get { lock (_sessionLock) return _currentSession; }
        }

        /// <summary>是否达到统计入库阈值（收听时长超过歌曲总时长比例）。</summary>
        public bool IsQualified(PlaybackHistory session)
        {
            return session.TotalDurationMs > 0
                && session.DurationPlayedMs >= session.TotalDurationMs * QualifiedRatio;
        }

        /// <summary>
        /// 结算上一会话并开始一次新的播放会话。必须在 UI 线程调用（播放入口处）。
        /// 会话不在开始时入库，而是在 <see cref="FlushSession"/> 结算且达标后一次性写入。
        /// 同一首歌在短时间内重复进入（自动切歌与手动点击并发等）会被忽略，避免会话被误切短。
        /// </summary>
        public void StartSession(Music music)
        {
            // 未入库曲目（外部文件一次性播放，Id=0）不产生统计会话，避免写出 MusicId=0 的孤儿记录。
            if (music is null || music.Id <= 0) return;

            lock (_sessionLock)
            {
                var existing = _currentSession;
                if (existing is not null
                    && existing.MusicId == music.Id
                    && (DateTime.UtcNow - existing.StartedAt).TotalSeconds < 5)
                {
                    return;
                }
            }

            FlushSession();

            var session = new PlaybackHistory
            {
                MusicId = music.Id,
                SongIdAtPlay = music.SongId,
                Title = music.Title,
                Author = music.Author,
                Album = music.Album,
                TotalDurationMs = music.Duration.TotalMilliseconds,
                StartedAt = DateTime.UtcNow,
            };
            // FlushSession 会同步清空 _currentSession 后才返回，此处赋值无竞态。
            lock (_sessionLock)
            {
                _currentSession = session;
                _lastPositionMs = -1;
            }
        }

        /// <summary>同一播放实例重新起播时保留已听时长，首个心跳重新建立进度基准。</summary>
        internal void ResumeSession(Music music)
        {
            lock (_sessionLock)
            {
                if (_currentSession is { } session && session.MusicId == music.Id)
                {
                    _lastPositionMs = -1;
                    return;
                }
            }
            // 断流后若旧会话已经结算，继续累计后半段，但不重复增加播放次数。
            StartSession(music);
        }

        /// <summary>Called once by a confirmed playback start, independently of lyric loading and history qualification.</summary>
        public async Task RecordPlaybackStartAsync(Music music)
        {
            if (music.Id <= 0) return;
            try
            {
                if (await Db.ExecuteAsync("UPDATE Music SET PlayCount=PlayCount+1 WHERE Id=?", music.Id) == 1)
                    App.MainWindow.DispatcherQueue.TryEnqueue(() => { if (_appViewModel.CanPublishState) music.PlayCount++; });
            }
            catch (Exception ex) { _logger.LogError(ex, "记录播放次数失败"); }
        }

        /// <summary>结算当前会话（达标则写入数据库并触发更新，未达标丢弃）。幂等，可重复调用。</summary>
        public void FlushSession()
        {
            _ = FlushSessionAsync();
        }

        /// <summary>结算当前会话并等待入池完成（退出应用时使用，避免最后会话丢库）。</summary>
        public async Task FlushSessionAsync()
        {
            PlaybackHistory? session;
            lock (_sessionLock)
            {
                session = _currentSession;
                _currentSession = null;
                _lastPositionMs = -1;
            }
            if (session is null) return;

            session.EndedAt = DateTime.UtcNow;
            if (!await PersistSessionAsync(session)) return;
            try
            {
                StatsUpdated?.Invoke();
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "通知统计更新失败: {Message}", ex.Message);
            }
        }

        private void OnCurrentPlayingTimeChanged(long currentMs)
        {
            try
            {
                if (!_appViewModel.IsPlaying) return;

                lock (_sessionLock)
                {
                    var session = _currentSession;
                    if (session is null || session.TotalDurationMs <= 0) return;

                    if (_lastPositionMs < 0)
                    {
                        _lastPositionMs = currentMs;
                        return;
                    }

                    long delta = currentMs - _lastPositionMs;
                    _lastPositionMs = currentMs;

                    // 暂停 / 回跳（seek 后退、切歌过渡）只切基准不累计；
                    // 正向跳变（快进、拖动、UI 卡顿后的追赶）按收听时间计入，防止整段丢时。
                    if (delta <= 0)
                    {
                        if (delta < 0 && (DateTime.UtcNow - session.StartedAt).TotalSeconds >= 2)
                        {
                            long now = Environment.TickCount64;
                            if (now - _lastRebaseLogTicks >= 10_000)
                            {
                                _lastRebaseLogTicks = now;
                                _logger.LogInformation("统计位置回跳切基准: MusicId={MusicId}, delta={Delta}ms, pos={Pos}ms",
                                    session.MusicId, delta, currentMs);
                            }
                        }
                        return;
                    }

                    double played = session.DurationPlayedMs + delta;
                    session.DurationPlayedMs = Math.Min(played, session.TotalDurationMs);
                }
            }
            catch (Exception ex)
            {
                // 125ms 心跳路径：统计失败绝不影响播放器与歌词控件的事件链，限频记录。
                long now = Environment.TickCount64;
                if (now - _lastErrorLogTicks >= 10_000)
                {
                    _lastErrorLogTicks = now;
                    _logger.LogError(ex, "统计心跳处理失败: {Message}", ex.Message);
                }
            }
        }

        private async Task<bool> PersistSessionAsync(PlaybackHistory session)
        {
            try
            {
                if (!IsQualified(session))
                {
                    _logger.LogInformation("播放会话未达标不入库: MusicId={MusicId}, 收听={PlayedMs:0}ms, 总时长={TotalMs:0}ms, 会话={SessionSec:0}s",
                        session.MusicId, session.DurationPlayedMs, session.TotalDurationMs,
                        (session.EndedAt - session.StartedAt).TotalSeconds);
                    return false;
                }

                _logger.LogInformation("播放会话达标入库: MusicId={MusicId}, 收听={PlayedMs:0}ms, 总时长={TotalMs:0}ms",
                    session.MusicId, session.DurationPlayedMs, session.TotalDurationMs);
                return await Db.InsertAsync(session) == 1;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "记录播放会话失败: {Message}", ex.Message);
                return false;
            }
        }

        /// <summary>在同一个只读快照中逐行累计本地日、小时与时长，三类榜单由 SQLite 聚合。</summary>
        public async Task<StatsSnapshot> GetStatsSnapshotAsync(
            DateTime startUtc, DateTime endUtc, int songLimit = 10, int artistLimit = 5, int albumLimit = 5, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            long startTicks = startUtc.ToUniversalTime().Ticks;
            long endTicks = endUtc.ToUniversalTime().Ticks;
            ListeningSummary summary = null!;
            await Db.RunInTransactionAsync(connection =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                var db = connection.Handle;
                raw.sqlite3_progress_handler(db, 4096, static state => ((CancellationToken)state).IsCancellationRequested ? 1 : 0, cancellationToken);
                try
                {
                    summary = ListeningSummaryQuery.Read(db, startTicks, endTicks, TimeZoneInfo.Local,
                        songLimit, artistLimit, albumLimit, cancellationToken);
                }
                finally
                {
                    raw.sqlite3_progress_handler(db, 0, null, null);
                }
            }).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            return new StatsSnapshot
            {
                TotalListeningSeconds = summary.TotalListeningSeconds,
                TracksPlayedCount = summary.TracksPlayedCount,
                ActiveDaysCount = summary.DailyCounts.Count,
                HourlyCounts = summary.HourlyCounts,
                DailyCounts = summary.DailyCounts,
                TopSongs = summary.TopSongs.ConvertAll(static s => new SongPlayStat
                {
                    MusicId = s.MusicId, Title = s.Title, Artist = s.Artist, Album = s.Album,
                    PlayCount = s.PlayCount, TotalDurationSeconds = s.TotalDurationSeconds
                }),
                TopArtists = summary.TopArtists.ConvertAll(static s => new ArtistPlayStat
                {
                    MusicId = s.MusicId, Artist = s.Artist,
                    PlayCount = s.PlayCount, TotalDurationSeconds = s.TotalDurationSeconds
                }),
                TopAlbums = summary.TopAlbums.ConvertAll(static s => new AlbumPlayStat
                {
                    MusicId = s.MusicId, Album = s.Album,
                    PlayCount = s.PlayCount, TotalDurationSeconds = s.TotalDurationSeconds
                })
            };
        }

        /// <summary>
        /// 按本地日期聚合会话数（热度图用，可独立于统计时间范围查询）。
        /// </summary>
        public async Task<Dictionary<DateTime, int>> GetDailyCountsAsync(DateTime startUtc, DateTime endUtc, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            long startTicks = startUtc.ToUniversalTime().Ticks;
            long endTicks = endUtc.ToUniversalTime().Ticks;

            var result = new Dictionary<DateTime, int>();
            var days = await Db.QueryAsync<SqlDayRow>(
                "SELECT strftime('%Y-%m-%d', datetime((StartedAt / 10000000) - 62135596800, 'unixepoch', 'localtime')) AS Day, " +
                "COUNT(*) AS Cnt FROM PlaybackHistory WHERE StartedAt >= ? AND StartedAt <= ? GROUP BY Day",
                startTicks, endTicks);
            cancellationToken.ThrowIfCancellationRequested();
            for (int i = 0; i < days.Count; i++)
            {
                var d = days[i];
                if (DateTime.TryParseExact(d.Day, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
                {
                    result[day] = d.Cnt;
                }
            }
            return result;
        }

        private sealed class SqlDayRow
        {
            public string Day { get; set; } = string.Empty;
            public int Cnt { get; set; }
        }
    }
}
