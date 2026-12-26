using SQLitePCL;
using System.Text.Json;

namespace WinUIMusicPlayer.Services.Automation;

// 与生产 CLI 共用实现和 JSON 上下文，固定时点单独验证排序、条目身份、自动刷新和暂停。
internal static partial class SmartActions
{
    private static void Check(bool ok, string message)
    {
        if (!ok) throw new InvalidOperationException(message);
    }

    private static void Main()
    {
        raw.SetProvider(new SQLite3Provider_e_sqlite3());
        BatchSql.Check(raw.sqlite3_open(":memory:", out var db));
        using (db)
        {
            void Run(string sql, params object?[] args) => BatchSql.Execute(db, sql, args);
            string? Get(string sql) => BatchSql.Scalar(db, sql);
            Run("CREATE TABLE PlayList(Id INTEGER PRIMARY KEY,Name,CreationOrigin,SongCount,SortOrder)");
            Run("CREATE TABLE PlayListMusic(Id INTEGER PRIMARY KEY AUTOINCREMENT,PlayListId,MusicId,SongId,RequestedMusicId,[Order],RemoteTrackGuid,RemoteSourceId,M3u8Path)");
            Run("CREATE TABLE SmartPlaylistRule(PlaylistId INTEGER PRIMARY KEY,RuleVersion,RuleJson,Schedule,LastRun,MaterializedHash,GrantRevision,SourceIds,Dirty DEFAULT 0,PauseReason)");
            Run("CREATE TABLE Song(Id INTEGER PRIMARY KEY,PreferredMusicId,IsFavorite,MergedIntoSongId)");
            Run("CREATE TABLE Music(Id INTEGER PRIMARY KEY,SongId INTEGER,Title TEXT,Author TEXT,Year INTEGER,Genre TEXT,BitDepth INTEGER,Extension TEXT,SourceId INTEGER,IsMissing INTEGER,IsDetached INTEGER,IsCueContainer INTEGER,CueTrackNo INTEGER,CueMappingActive INTEGER)");
            Run("CREATE TABLE RemoteSyncConfiguration(Id,LibraryRevision)");
            Run("INSERT INTO RemoteSyncConfiguration VALUES(1,0)");
            Run("CREATE TABLE WebDavSource(Id,Enabled)");
            Run("CREATE TABLE RemoteSyncPlaylistBinding(LocalId,Detached)");
            Run("CREATE TABLE PlaybackHistory(MusicId INTEGER,StartedAt INTEGER)");
            Run("CREATE INDEX IX_PlaybackHistory_StartedAt ON PlaybackHistory(StartedAt)");
            Run("INSERT INTO Song VALUES(1,1,1,NULL),(2,3,0,NULL),(3,4,1,NULL)");
            Run("""
                INSERT INTO Music(Id,SongId,Title,Genre,BitDepth,Extension,Year,SourceId) VALUES
                (1,1,'A','Jazz',16,'.flac',2012,0),(2,1,'A','Jazz',24,'.flac',2012,0),
                (3,2,'Z','JAZZ',24,'.wav',2010,0),(4,3,'B','Rock',24,'.flac',2000,0)
                """);
            var clock = new DateTimeOffset(2026, 12, 20, 23, 59, 0, TimeSpan.Zero);
            long now = clock.ToUnixTimeSeconds();
            Run("INSERT INTO PlaybackHistory VALUES(3,?)", clock.AddDays(-90).AddMinutes(1).UtcTicks);
            var grant = new Registration("library", "instance", 1, 1, 2, "", "",
                new("", "", false, "", "", WriteUntil: 4102444800), Wire.SupportedMain, Wire.SupportedSong, 1);
            var command = new SmartCommand("playlists generate", Name: "Jazz", Genre: "Jazz", MinBitDepth: 24, NotPlayedDays: 90);
            var rule = ReadRule(command, null);
            var first = Select(db, rule, now, default);
            Check(first.Tracks is [{ MusicId: 2 }] && Select(db, rule, now + 61, default).Matched == 2, "cutoff or preferred fallback");
            var created = Materialize(db, grant, Diff(null, rule, "daily", true, first, now), first, "Jazz", default);
            Check(created.PlaylistId == 1 && Get("SELECT RequestedMusicId FROM PlayListMusic") == "2", "pinned version");
            Check(Pending(db, now, 0, default).Due.Count == 0 && Pending(db, now + 61, 0, default).Due is [1], "midnight");
            Check(RunDue(db, 1, grant, now + 61, default) && !RunDue(db, 1, grant, now + 62, default), "daily once");
            Check(Get("SELECT LibraryRevision FROM RemoteSyncConfiguration") == "2", "no-op revision");
            var refresh = new SmartCommand("playlists refresh", PlaylistId: 1);
            long tomorrow = now + 61 + 86400;
            Run("UPDATE Music SET IsMissing=1 WHERE Id=2");
            Check(!RunDue(db, 1, grant, tomorrow, default) &&
                Get("SELECT PauseReason FROM SmartPlaylistRule") == "source_unavailable", "daily source outage pauses");
            try
            {
                CheckMaterialization(db, refresh, Load(db, 1, grant, default), rule, true);
                throw new InvalidOperationException("refresh accepted an unavailable source");
            }
            catch (InvalidDataException ex) when (ex.Message == "state_conflict") { }
            Run("UPDATE Music SET IsMissing=0 WHERE Id=2");
            long restored = tomorrow + 86400;
            var paused = Load(db, 1, grant, default)!;
            Check(Inspect(paused) is { PauseReason: "source_unavailable", NextTrigger: "paused" }
                && Pending(db, restored, 0, default) is { Due.Count: 0, Delay: Timeout.Infinite }
                && !RunDue(db, 1, grant, restored, default), "a recovered source stays paused across midnight");
            CheckMaterialization(db, refresh, paused, rule, true);
            var recovered = Select(db, rule, restored, default);
            var preview = Diff(paused, rule, "daily", true, recovered, restored);
            Check(!preview.Changed!.Value && Inspect(Load(db, 1, grant, default)!).NextTrigger == "paused",
                "refresh preview retains the pause");
            Materialize(db, grant, preview, recovered, null, default);
            Check(Inspect(Load(db, 1, grant, default)!) is { PauseReason: null, NextTrigger: "daily" } &&
                Pending(db, restored, 0, default).Due.Count == 0 && Pending(db, restored + 86400, 0, default).Due is [1] &&
                Get("SELECT LibraryRevision FROM RemoteSyncConfiguration") == "2", "explicit no-op refresh resumes daily");
            Run("UPDATE SmartPlaylistRule SET Schedule='on-library-change',Dirty=1");
            Run("UPDATE Music SET BitDepth=32 WHERE Id=1");
            Check(RunDue(db, 1, grant, now + 63, default) && Get("SELECT RequestedMusicId FROM PlayListMusic WHERE Id=1") == "1", "stable entry on version change");
            Run("UPDATE Music SET Genre='Rock' WHERE Id=3");
            Run("UPDATE SmartPlaylistRule SET Dirty=1");
            Check(RunDue(db, 1, grant, now + 64, default) && Get("SELECT count(*) FROM PlayListMusic") == "1", "remove one");
            var state = Load(db, 1, grant with { GrantRevision = 2 }, default)!;
            Check(state.PauseReason == "authorization_changed", "new grant");
            Run("INSERT INTO RemoteSyncPlaylistBinding VALUES(1,0)");
            Check(Load(db, 1, grant, default)!.PauseReason == "remote_bound", "remote protection");
            Run("DELETE FROM RemoteSyncPlaylistBinding");
            Run("UPDATE Music SET IsMissing=1 WHERE Id=1");
            Check(Load(db, 1, grant, default)!.PauseReason == "source_unavailable", "source protection");
            Run("UPDATE PlayListMusic SET [Order]=9");
            Run("UPDATE SmartPlaylistRule SET Dirty=1");
            Check(!RunDue(db, 1, grant, now + 65, default) && Get("SELECT PauseReason FROM SmartPlaylistRule") == "manual_edit" &&
                Get("SELECT [Order] FROM PlayListMusic") == "9", "manual protection");
            Run("UPDATE SmartPlaylistRule SET Dirty=1");
            Check(Pending(db, restored, 0, default) is { Due.Count: 0, Delay: Timeout.Infinite } &&
                !RunDue(db, 1, grant, restored, default), "dirty marker never bypasses a stored pause");
            var history = JsonSerializer.Deserialize("""
                {"version":1,"any":[{"field":"hasHistory","op":"eq","value":true},{"field":"year","op":"lt","value":2005}],
                 "orderBy":[{"field":"title","direction":"desc"}],"limit":1}
                """, AutomationJson.Default.SmartRule)!.Normalize();
            var selected = Select(db, history, now, default);
            Check(selected.Matched == 2 && selected.Tracks is [{ MusicId: 3 }], "any and truncation");
            using var canceled = new CancellationTokenSource();
            canceled.Cancel();
            try { Select(db, history, now, canceled.Token); throw new InvalidOperationException("did not cancel"); }
            catch (OperationCanceledException) { }
            long reference = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            var proof = AutomationPlan.Create(grant, command.Command, "baseline", reference);
            Check(AutomationPlan.ReferenceTime(grant, proof.PlanHash, proof.PlanToken) == reference, "fixed plan time");
            AutomationPlan.Check(grant, command.Command, "baseline", proof.PlanHash, proof.PlanToken);
            try
            {
                AutomationPlan.Check(grant, command.Command, "changed", proof.PlanHash, proof.PlanToken);
                throw new InvalidOperationException("stale baseline accepted");
            }
            catch (InvalidDataException ex) when (ex.Message == "plan_changed") { }
            var expired = AutomationPlan.Create(grant, command.Command, "baseline", reference - 901);
            try
            {
                AutomationPlan.Check(grant, command.Command, "baseline", expired.PlanHash, expired.PlanToken);
                throw new InvalidOperationException("stale time accepted");
            }
            catch (InvalidDataException ex) when (ex.Message == "plan_expired") { }

            foreach (var invalid in new[]
            {
                """{"version":1,"all":[],"any":[]}""",
                """{"version":1,"all":[],"orderBy":[{"field":"sql","direction":"desc"}]}""",
                """{"version":1,"all":[{"field":"year","op":"gte","value":"2000"}]}""",
                """{"version":1,"any":[{"field":"genre","op":"like","value":"%"}]}""",
                """{"version":1,"all":[],"limit":501}"""
            })
            {
                try
                {
                    JsonSerializer.Deserialize(invalid, AutomationJson.Default.SmartRule)!.Normalize();
                    throw new InvalidOperationException("invalid rule accepted");
                }
                catch (InvalidDataException ex) when (ex.Message == "invalid_arguments") { }
            }

            // 真实 SQLite 枚举十万项，保持命中计数与有界选择集独立。
            Run("""
                WITH RECURSIVE series(id) AS (SELECT 100 UNION ALL SELECT id+1 FROM series WHERE id<100099)
                INSERT INTO Song(Id,PreferredMusicId,IsFavorite) SELECT id,id,0 FROM series
                """);
            Run("""
                INSERT INTO Music(Id,SongId,Title,Genre,BitDepth,Extension,Year,SourceId)
                SELECT Id,Id,'Same title','Jazz',24,'.flac',2025,0 FROM Song WHERE Id>=100
                """);
            Run("INSERT INTO PlaybackHistory(MusicId,StartedAt) SELECT Id,? FROM Song WHERE Id>=100", clock.AddDays(-100).UtcTicks);
            long[] times = new long[10];
            long allocated = 0;
            for (int i = 0; i < times.Length; i++)
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
                Selection large = null!;
                long before = GC.GetAllocatedBytesForCurrentThread();
                long start = System.Diagnostics.Stopwatch.GetTimestamp();
                LibraryCompact.WithProgressHandler(db, timeout.Token, () => large = Select(db, rule, now, timeout.Token));
                times[i] = (long)System.Diagnostics.Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                allocated += GC.GetAllocatedBytesForCurrentThread() - before;
                Check(large.Matched == 100001 && large.Tracks.Count == 50 && large.Tracks[0].MusicId == 2 &&
                    large.Tracks[49].MusicId == 148, "large result or ID tie break");
            }
            Array.Sort(times);
            Console.WriteLine($"100k versions + history n=10 P50={times[4]} ms P95={times[9]} ms managed bytes/query={allocated / times.Length}");
            using (var stop = new CancellationTokenSource(TimeSpan.FromMilliseconds(15)))
            {
                try
                {
                    LibraryCompact.WithProgressHandler(db, stop.Token, () => Select(db, rule, now, stop.Token));
                    throw new InvalidOperationException("in-flight cancellation did not interrupt SQLite");
                }
                catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
                Check(Get("SELECT count(*) FROM Music") == "100004", "connection unusable after cancellation");
            }
            Console.WriteLine("Smart playlist regression passed");
        }
    }
}
