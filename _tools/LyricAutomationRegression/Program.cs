using SQLitePCL;
using System.Text.Json;
using WinUIMusicPlayer.Services.Lyrics;

namespace WinUIMusicPlayer.Services.Automation;

// 独立回归只建生产查询所需的最小关系。真实迁移、授权、管道、人工接管及文件恢复另由 Lyric.ps1 验证。
internal static class LyricRegression
{
    private static void Check(bool ok, string message)
    {
        if (!ok) throw new InvalidOperationException(message);
    }

    private static async Task Main()
    {
        var parser = new LyricsParser();
        Check(parser.ShiftLrc("[00:01]A<00:02>B", -500, default) == "[00:00.500]A<00:01.500>B", "word shift");
        var root = Directory.CreateTempSubdirectory("Sincerus.Lyric.");
        try
        {
            raw.SetProvider(new SQLite3Provider_e_sqlite3());
            BatchSql.Check(raw.sqlite3_open(":memory:", out var db));
            using (db) await RunAsync(db, root.FullName);
        }
        finally { root.Delete(true); }
    }

    private static async Task RunAsync(sqlite3 db, string local)
    {
        var policy = new ReadPolicy("file,database,online,feiniu", "lrc", true, "zh", "简体中文",
            WriteUntil: 4102444800, AllowFileWrites: true, PronunciationEnabled: true,
            PronunciationLanguages: "mandarin,cantonese,korean,japanese");
        var grant = new Registration("L", "I", 1, 1, 2, "", "", policy, Wire.SupportedMain, Wire.SupportedSong, 1);
        string path = Path.Combine(local, "track.flac");
        File.WriteAllBytes(path, [1, 2]);
        string input = Path.Combine(local, "input.lrc");
        BatchSql.Check(raw.sqlite3_exec(db, """
            CREATE TABLE AutomationLibrary(Id,LibraryId,InstanceId,GrantRevision,PolicyRevision,Access,PackageFamily,PhysicalKey,Policy);
            CREATE TABLE AutomationBatch(BatchId PRIMARY KEY,InstanceId,StateVersion,Header,UpdatedUtc,Archived DEFAULT 0);
            CREATE TABLE AutomationReceipt(InstanceId,RequestId,Digest,Result,BatchId,Command,OutputDigest,ExpiresAt,PRIMARY KEY(InstanceId,RequestId));
            CREATE TABLE AutomationUsage(GrantRevision PRIMARY KEY,Entries,Bytes,Changes,Reversals);
            CREATE TABLE AutomationItem(BatchId,Ordinal,Target,Payload,Result,PRIMARY KEY(BatchId,Ordinal));
            CREATE TABLE AutomationFileOperation(Ticket PRIMARY KEY,InstanceId,BatchId,Ordinal,MusicId,Intent,Committed DEFAULT 0,Cleaned DEFAULT 0,Reversed DEFAULT 0);
            CREATE TABLE AutomationChange(ChangeId INTEGER PRIMARY KEY,BatchId,Ordinal,MusicId,FieldKey,BeforeValue,AfterValue,Generation,ReversesChangeId,CreatedUtc,RestoresChangeId);
            CREATE TABLE Music(Id INTEGER PRIMARY KEY,SongId,MetadataRevision,Title,Author,Album,AdditionalMetadataRead,
                Year,TrackNumber,DiskNumber,AlbumArtist,Genre,Composer,Lyricist,Conductor,CatalogNumber,Path,Duration,
                TitleFromFileName,SourceId,CueTrackNo,IsDetached,IsMissing,IsCueContainer,CueMappingActive,StartSample,EndSample,SampleRate,CuePath,
                LocalLocatorKey TEXT,CueLocatorKey TEXT);
            CREATE INDEX IX_Music_LocalLocatorKey ON Music(LocalLocatorKey) WHERE LocalLocatorKey IS NOT NULL;
            CREATE INDEX IX_Music_CueLocatorKey ON Music(CueLocatorKey,CueTrackNo) WHERE CueLocatorKey IS NOT NULL;
            CREATE INDEX IX_Music_Path_NoCase ON Music(Path COLLATE NOCASE);
            CREATE TABLE Song(Id INTEGER PRIMARY KEY,LyricsSourceMusicId);
            CREATE TABLE PendingMetadataWrite(MusicId,Path);
            CREATE TABLE MusicLyrics(MusicId,Lyrics,Krc,TranslatedLyrics,TKrc);
            CREATE TABLE MusicLyricsV2(MusicId,Lyrics,Diagnostic);
            CREATE TABLE SongLyrics(SongId PRIMARY KEY,Lyrics,LyricsFormat,TranslatedLyrics,PronunciationLyrics,SourceKind,SourceKey,Diagnostic,Revision);
            CREATE TABLE VersionLyricsOverride(MusicId PRIMARY KEY,Lyrics,LyricsFormat,TranslatedLyrics,PronunciationLyrics,SourceKind,SourceKey,Diagnostic,Revision);
            CREATE TABLE LyricsTranslation(MusicId,LanguageKey,OriginalBindingKey,OriginalSource,OriginalOwnerKind,OriginalOwnerId,
                OriginalRevision,OriginalHash,SourceHash,LocatorHash,TranslationLrc,StorageKind,TranslationPathHash,TranslationFileHash,
                Provenance,Override,Suppressed,Revision,PRIMARY KEY(MusicId,LanguageKey,OriginalBindingKey));
            CREATE TABLE LyricsMutationState(ResourceKey PRIMARY KEY,MusicId,Kind,LanguageKey,Generation,CurrentChangeId,Meta);
            CREATE TABLE WebDavSource(Id,Kind,Enabled,ConfigurationRevision);
            CREATE TABLE AutomaticLyrics(MusicId,SourceKind,TrackPath,SourceRevision,Revision,Lyrics,LyricsFormat,TranslatedLyrics,PronunciationLyrics);
            INSERT INTO Song VALUES(10,1);
            """));
        BatchSql.Execute(db, "INSERT INTO AutomationLibrary VALUES(1,'L','I',1,1,2,'','',?)",
            JsonSerializer.Serialize(policy, AutomationJson.Default.ReadPolicy));
        BatchSql.Execute(db, "INSERT INTO Music(Id,SongId,Title,Author,Path,Duration) VALUES(1,10,'A','B',?,?)", path, TimeSpan.FromMinutes(2).Ticks);
        Action? beforeFileCommit = null;
        Task Transaction(bool write, Action<sqlite3> execute)
        {
            if (write && beforeFileCommit != null && BatchSql.Scalar(db, "SELECT 1 FROM AutomationFileOperation WHERE Cleaned=0") != null)
            {
                beforeFileCommit();
                beforeFileCommit = null;
            }
            BatchSql.Check(raw.sqlite3_exec(db, write ? "BEGIN IMMEDIATE" : "BEGIN"));
            try
            {
                execute(db);
                BatchSql.Check(raw.sqlite3_exec(db, "COMMIT"));
            }
            catch
            {
                BatchSql.Check(raw.sqlite3_exec(db, "ROLLBACK"));
                throw;
            }
            return Task.CompletedTask;
        }
        async Task<Reply> Execute(Query query)
        {
            AutomationCommands.Authorize(AutomationCommands.Describe(query), grant);
            var request = JsonSerializer.SerializeToUtf8Bytes(query, AutomationJson.Default.Query);
            var received = JsonSerializer.Deserialize(request, AutomationJson.Default.Query)!;
            var result = await new BatchEngine(received, grant, local).ExecuteAsync(Transaction, default);
            var reply = JsonSerializer.SerializeToUtf8Bytes(result, AutomationJson.Default.Reply);
            return JsonSerializer.Deserialize(reply, AutomationJson.Default.Reply)!;
        }
        Task<Reply> Read(LyricCommand cmd) => Execute(new Query("lyric", Lyric: cmd));
        async Task<string> Apply(LyricCommand cmd, string id)
        {
            var preview = (await Read(cmd)).Lyric!;
            Check(preview.PlanHash != null, $"{id} {preview.State}");
            var query = new Query("lyric", Lyric: cmd with { Apply = true, PlanHash = preview.PlanHash, PlanToken = preview.PlanToken }, RequestId: id);
            var reply = await Execute(query);
            Check(reply.Lyric!.BatchId == (await Execute(query)).Lyric!.BatchId, "retry");
            return reply.Lyric.BatchId!;
        }
        async Task Undo(string id)
        {
            var plan = (await Execute(new Query("batch", Batch: new("undo-plan", id)))).Batch!;
            Check(plan.Items.All(i => i.State == "eligible"), $"eligibility {plan.Items[0].State}");
            var reply = await Execute(new Query("batch", Batch: new("undo", id, plan.UndoHash)));
            Check(reply.Batch!.Items.All(i => i.State == "restored"), "restore");
        }
        var get = new LyricCommand("lyrics get", 1);
        var denied = new Query("lyric", Lyric: new("lyrics export-lrc", 1, Output: Path.Combine(local, "file.lrc")));
        Check(AutomationCommands.Describe(denied).MinTier == 3 && AutomationCommands.Describe(denied).Access == 3, "output tier");
        var one = new Sincerus.Cli.McpTools(1);
        var two = new Sincerus.Cli.McpTools(2);
        Check(!one.List().ToJsonString().Contains("lyrics_get") && two.List().ToJsonString().Contains("lyrics_get"), "catalog access");
        using (var attack = JsonDocument.Parse("""{"musicId":1,"output":"X.lrc"}"""))
        {
            try
            {
                two.Bind("lyrics_export_lrc", attack.RootElement);
                throw new Exception("MCP allowed file output");
            }
            catch (InvalidDataException) { }
        }
        using (var args = JsonDocument.Parse("""{"musicId":1,"ms":-100}"""))
            Check(new Sincerus.Cli.McpTools(3).Bind("lyrics_offset", args.RootElement).Query.Lyric!.Ms == -100, "signed offset");
        Check((await Read(get)).Lyric!.State == "no_match", "missing");
        File.WriteAllText(input, "[00:01]春天来了");
        var import = new LyricCommand("lyrics import", 1, Input: input);
        var stale = (await Read(import)).Lyric!;
        File.WriteAllText(input, "[00:01]Other");
        try
        {
            await Execute(new Query("lyric", Lyric: import with { Apply = true, PlanHash = stale.PlanHash,
                PlanToken = stale.PlanToken }, RequestId: "stale"));
            throw new Exception("stale input accepted");
        }
        catch (InvalidDataException ex) when (ex.Message == "plan_changed") { }
        File.WriteAllText(input, "[00:01]春天来了");
        var original = await Apply(import, "original");
        Check((await Read(import)).Lyric!.State == "already_present", "fill guard");
        Check((await Read(new("lyrics offset", 1, Ms: -2000))).Lyric!.OutOfBounds == 1, "negative");
        var romanized = await Apply(new("lyrics romanize", 1), "pronunciation");
        Check((await Read(get)).Lyric!.Lines![0].Pronunciation.Length > 0, "romanization");
        await Undo(romanized);
        File.WriteAllText(input, "[00:01]Spring");
        var translated = await Apply(import with { Track = "translation", Target = "en" }, "translation");
        var output = Path.Combine(local, "copy.lrc");
        var export = new Query("lyric", Lyric: new("lyrics export-lrc", 1, Target: "en", Layout: "separate", Output: output), RequestId: "export");
        Check((await Execute(export)).ReceiptState == "committed" && (await Execute(export)).ReceiptState == "committed" &&
            File.ReadAllText(Path.Combine(local, "copy_Translated.lrc")).Contains("Spring"), "separate output receipt");
        var shifted = await Apply(new("lyrics offset", 1, Target: "en", Ms: 200), "offset");
        Check((await Read(get with { Target = "en" })).Lyric!.Lines is [{ StartMs: 1200, Translation: "Spring" }], "rebind");
        await Undo(shifted);
        await Undo(translated);
        await Undo(original);
        var diskImport = import with { WriteFile = true };
        var offset = new LyricCommand("lyrics offset", 1, Ms: 500, WriteFile: true);
        var lrc = Path.ChangeExtension(path, ".lrc");
        File.WriteAllText(input, "[00:01]春天来了");
        BatchSql.Execute(db, "INSERT INTO Song VALUES(20,2)");
        void AddPeer(string name)
        {
            var other = Path.Combine(local, name);
            File.WriteAllBytes(other, [3, 4]);
            BatchSql.Execute(db, """
                INSERT OR REPLACE INTO Music(Id,SongId,Title,Author,Path,Duration,LocalLocatorKey,SourceId)
                VALUES(2,20,'Other','B',?,?,?,0)
                """, other, TimeSpan.FromMinutes(2).Ticks, Path.GetFullPath(other).ToUpperInvariant());
        }
        void RemovePeer() => BatchSql.Execute(db, "DELETE FROM Music WHERE Id=2");
        async Task Blocked(LyricCommand command)
        {
            var result = (await Read(command)).Lyric!;
            Check(result is { State: "shared_source", SharedVersions: 2, PlanHash: null, PlanToken: null },
                $"shared {command.Command} {command.Track}: {result.State} {result.SharedVersions}");
        }
        async Task CheckPeerRace(bool afterJournal)
        {
            var preview = (await Read(diskImport)).Lyric!;
            Check(preview.PlanHash != null, "before peer added");
            void InsertPeer() => AddPeer("TrAcK.mp3");
            if (afterJournal) beforeFileCommit = InsertPeer;
            else InsertPeer();
            string id = afterJournal ? "peer-commit" : "peer-preview";
            try
            {
                await Execute(new Query("lyric", Lyric: diskImport with { Apply = true, PlanHash = preview.PlanHash,
                    PlanToken = preview.PlanToken }, RequestId: id));
                throw new Exception($"shared file accepted {id}");
            }
            catch (InvalidDataException ex) when (ex.Message == "plan_changed") { }
            Check(beforeFileCommit == null && !File.Exists(lrc) &&
                BatchSql.Scalar(db, "SELECT 1 FROM AutomationReceipt WHERE RequestId=?", id) == null &&
                BatchSql.Scalar(db, "SELECT 1 FROM AutomationFileOperation WHERE Cleaned=0") == null, $"cleanup {id}");
        }
        await CheckPeerRace(false);
        await Blocked(diskImport);
        var databaseOnly = await Apply(import, "database-only");
        await Undo(databaseOnly);
        RemovePeer();
        await CheckPeerRace(true);
        RemovePeer();
        var disk = await Apply(diskImport, "disk");
        AddPeer("TrAcK.mp3");
        await Blocked(offset);
        var undoShared = await Execute(new Query("batch", Batch: new("undo-plan", disk)));
        Check(undoShared.Batch!.Items[0].State == "shared_source", "undo shared file");
        foreach (var (suffix, kind) in new[] { ("_tRANSLATED", "translation"), ("_Pronunciation", "pronunciation") })
        {
            AddPeer("track" + suffix + ".mp3");
            await Blocked(diskImport with { Track = kind, Target = kind == "translation" ? "en" : null });
            await Blocked(new("lyrics import", 2, Input: input, WriteFile: true));
            Check((await Read(offset)).Lyric!.PlanHash != null, "unaffected original file");
        }
        AddPeer("track.live.mp3");
        Check((await Read(offset)).Lyric!.PlanHash != null, "different stem");
        RemovePeer();
        Check((await Read(new("lyrics sources", 1))).Lyric!.Source == "file", "source round trip");
        Check(File.Exists(Path.ChangeExtension(path, ".lrc")), "file write");
        await Undo(disk);
        Check(!File.Exists(Path.ChangeExtension(path, ".lrc")), "file undo");
        AddPeer("album - 01 - A.mp3");
        var cue = Path.Combine(local, "Album.cue");
        BatchSql.Execute(db, "UPDATE Music SET CueTrackNo=1,CuePath=?,CueLocatorKey=? WHERE Id=1", cue, cue.ToUpperInvariant());
        await Blocked(new("lyrics import", 2, Input: input, WriteFile: true));
        BatchSql.Execute(db, "UPDATE Music SET CueTrackNo=NULL,CuePath=NULL,CueLocatorKey=NULL WHERE Id=1");
        RemovePeer();
        BatchSql.Execute(db, "INSERT INTO SongLyrics VALUES(10,'[00:01]Morning',1,'','','User','','',1)");
        var emptyCompanions = await Apply(new("lyrics offset", 1, Ms: 500), "empty-companions");
        Check((await Read(get)).Lyric!.Lines is [{ StartMs: 1500 }], "empty companion shift");
        await Undo(emptyCompanions);
        BatchSql.Execute(db, "DELETE FROM SongLyrics WHERE SongId=10");
        BatchSql.Execute(db, "INSERT INTO SongLyrics VALUES(10,?,1,NULL,NULL,'User','','',1)", "[ti:Other]\n[02:01]A\n[00:02]B\n[00:02]C\ninvalid");
        var validation = (await Read(new("lyrics validate", 1))).Lyric!;
        Check(validation.Issues!.Any(i => i.Kind == "parse_failed") && validation.Issues!.Any(i => i.Kind == "out_of_order") &&
            validation.Issues!.Any(i => i.Kind == "overlap" && i.Severity == "info"), "validation");
        var scan = (await Read(new("lyrics mismatched"))).Lyric!;
        Check(scan.Items is [{ Confidence: "high" }] && scan.Items[0].Evidence.Contains("title_conflict"), "mismatch");
        var summary = await Read(new("lyrics sources", 1));
        Check(!JsonSerializer.Serialize(summary, AutomationJson.Default.Reply).Contains("Other"), "text leaked");
        Console.WriteLine("PASS Lyric plans, retries, bindings, sidecar collisions, commit races, file compensation and reverse ownership");
    }
}
