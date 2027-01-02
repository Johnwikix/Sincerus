using System.Runtime.InteropServices;
using System.Text.Json;
using SQLitePCL;
using WinUIMusicPlayer.Services.Automation;

// 真实 sqlite3 句柄、访问登记和受保护的续读令牌。远程输入全部为本地已提交记录。
internal static class DiscoveryRegression
{
    private static void Check(bool value, string message)
    {
        if (!value) throw new InvalidOperationException(message);
    }

    private static async Task Main()
    {
        raw.SetProvider(new SQLite3Provider_e_sqlite3());
        string root = Directory.CreateTempSubdirectory("DiscoveryRegression-").FullName;
        try
        {
            string path = Path.Combine(root, "library.db");
            BatchSql.Check(raw.sqlite3_open(path, out var db));
            using (db) await RunAsync(root, path, db);
        }
        finally { Directory.Delete(root, true); }
    }

    private static async Task RunAsync(string root, string path, sqlite3 db)
    {
        void Run(string sql, params object?[] values) => BatchSql.Execute(db, sql, values);
        var grant = new Registration("library", "instance", 1, 1, 1, "test", AutomationIdentity.Key(path),
            new("", "", false, "", ""), Wire.SupportedMain, Wire.SupportedSong, 1);
        var registration = AutomationIdentity.RegistrationPath(root);
        Directory.CreateDirectory(Path.GetDirectoryName(registration)!);
        File.WriteAllText(registration, JsonSerializer.Serialize(grant, AutomationJson.Default.Registration));
        Run("CREATE TABLE AutomationLibrary(Id,LibraryId,InstanceId,GrantRevision,PolicyRevision,Access,PackageFamily,PhysicalKey,Policy)");
        Run("INSERT INTO AutomationLibrary VALUES(1,'library','instance',1,1,1,'test',?,'')",grant.PhysicalKey);
        Run("CREATE TABLE AutomationFileOperation(InstanceId,Cleaned,Ticket)");
        Run("CREATE TABLE AnalysisSettings(Id,Enabled)");
        Run("CREATE TABLE AnalysisRecord(MusicId INTEGER PRIMARY KEY,SourceKey,Fingerprint,Version,Data,RetryAfterTicks)");
        Run("CREATE TABLE Song(Id INTEGER PRIMARY KEY,PreferredMusicId,IsFavorite,MergedIntoSongId)");
        Run("CREATE TABLE PlayList(Id)");
        Run("CREATE TABLE PlayListMusic(PlayListId,SongId)");
        Run("CREATE TABLE WebDavSource(Id,Enabled)");
        Run("CREATE TABLE RemoteTrack(MusicId,Href,Length,ETag,Modified,Missing)");
        Run("CREATE TABLE CueSource(CueSheetId,Path,SampleRate,TotalSamples,Length,LastWriteUtcTicks)");
        Run("CREATE TABLE PlaybackHistory(MusicId,StartedAt,EndedAt,DurationPlayedMs,TotalDurationMs)");
        Run("""
            CREATE TABLE Music(Id INTEGER PRIMARY KEY,SongId,SourceId,Title,Author,Year,Genre,Album,AlbumArtist,
                EncodingKind,CodecId,BitDepth,Extension,SampleRate,Channel,BitRate,Path,MetadataRevision,
                IsMissing,IsDetached,IsCueContainer,CueSheetId,CueTrackNo,CueMappingActive,StartSample,EndSample)
            """);
        Run("INSERT INTO WebDavSource VALUES(1,1)");
        Run("""
            WITH RECURSIVE ids(n) AS (VALUES (1) UNION ALL SELECT n+1 FROM ids WHERE n<1050)
            INSERT INTO Music(Id,SongId,SourceId,Title,Author,Album,MetadataRevision)
                SELECT n,(n+1)/2,1,'song'||n,'artist'||(n%20),'album'||n,1 FROM ids
            """);
        Run("INSERT INTO Song SELECT SongId,min(Id),SongId=1,NULL FROM Music GROUP BY SongId");
        Run("INSERT INTO RemoteTrack SELECT Id,'/item'||Id,1234,'strong','date',0 FROM Music");
        Run("BEGIN");
        var vector = new float[384];
        for (int id = 1; id <= 1050; id++)
        {
            var random = new Random(id == 1050 ? 1 : id);
            for (int i = 0; i < vector.Length; i++) vector[i] = random.NextSingle();
            string key = string.Join("\u001f", 1, "/item" + id, "strong", "date", 1234);
            string blob = Convert.ToHexString(MemoryMarshal.AsBytes(vector.AsSpan()));
            Run($"INSERT INTO AnalysisRecord VALUES(?,?,?,2,X'{blob}',0)", id, key, key);
        }
        Run("COMMIT");
        async Task<DiscoveryResult> QueryAsync(DiscoveryCommand command, CancellationToken token = default)
        {
            var query = new Query("discovery", Discovery: command);
            var context = new AutomationContext(query, grant, root, path, false, token, (write, action) =>
            {
                Check(!write, "unexpected write");
                Run("BEGIN");
                try { action(db); }
                finally { Run("ROLLBACK"); }
                return Task.CompletedTask;
            });
            return (await context.ExecuteAsync(AutomationCommands.Describe(query))).Discovery!;
        }

        var similar = await QueryAsync(new("recommend similar", 1, Limit: 100));
        Check(similar.Items is { Count: 100 } items && items[0].MusicId == 1050 &&
            items.All(i => i.SongId != 1) && items.DistinctBy(i => i.SongId).Count() == 100, "bounded multi-page selection");
        var explain = new DiscoveryCommand("recommend explain", 1050, ContextToken: similar.ContextToken);
        Check((await QueryAsync(explain)).Explanation?.Rank == 1, "context replay");
        var unheard = await QueryAsync(new("recommend rediscover"));
        Check(unheard.Items?.Count == 0 && unheard.SignalsUsed!.SequenceEqual(["history", "favorite"]), "rediscovery signals");
        var personal = await QueryAsync(new("recommend personal", Limit: 100));
        Check(personal.Items?.Count == 100 && personal.SignalsUsed!.Contains("audio"), "calibrated profile");
        Run("UPDATE RemoteTrack SET ETag='changed' WHERE MusicId=1050");
        Check((await QueryAsync(new("analysis get", 1050))).Track?.State == "stale", "remote fingerprint");
        try { await QueryAsync(explain); throw new Exception("accepted stale context"); }
        catch (InvalidDataException ex) when (ex.Message == "context_changed") { }
        Run("INSERT INTO AnalysisSettings VALUES(1,0)");
        var disabled = await QueryAsync(new("recommend personal"));
        Check(disabled.SignalsUnavailable!.Contains("analysis_disabled"), "ignored disabled switch");
        var fallback = await QueryAsync(new("recommend similar", 1, Fallback: "tags"));
        Check(fallback.Items!.All(x => x.Reason == "tag_fallback"), "missing fallback evidence");
        try { await QueryAsync(new("analysis missing"), new CancellationToken(true)); throw new Exception("ignored cancel"); }
        catch (OperationCanceledException) { }
        Check(!Directory.Exists(Path.Combine(root, "MusicCoverCache")), "cache created");
        Console.WriteLine("PASS 1050 versions, legacy audio pages, profile, disabled analysis, remote changes, replay and cancellation");
    }
}
