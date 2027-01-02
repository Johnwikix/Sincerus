using SQLite;
using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.Services;
using WinUIMusicPlayer.Services.Lyrics;

internal static class MigrationBackupChecks
{
    internal static async Task RunAsync(string root, Action<bool, string> check)
    {
        await CheckAutomationUpgradeAsync(root, check);
        await CheckBatchUpgradeAsync(root, check);
        await CheckEditUpgradeAsync(root, check);
        await CheckGuardUpgradeAsync(root, check);
        await CheckLyricsUpgradeAsync(root, check);
        await CheckUnifiedLyricsV28UpgradeAsync(root, check);
        await CheckSameLyricsMergeRebindsTranslationsAsync(root, check);
        CheckTranslationRebindHelper(root, check);
        string local = Directory.CreateDirectory(Path.Combine(root, "package")).FullName;
        string docs = Path.Combine(root, "documents");
        string legacy = Path.Combine(local, LibraryDatabaseMigration.LegacyFile);
        using (var writer = new SQLiteConnection(legacy))
        {
            writer.EnableWriteAheadLogging();
            writer.ExecuteScalar<int>("PRAGMA wal_autocheckpoint=0");
            writer.Execute("CREATE TABLE Music(Id INTEGER PRIMARY KEY, Title TEXT)");
            writer.ExecuteScalar<int>("PRAGMA wal_checkpoint(TRUNCATE)");
            writer.Execute("INSERT INTO Music VALUES(41,'before')");
            writer.BeginTransaction();
            writer.Execute("INSERT INTO Music VALUES(42,'uncommitted')");
            check(new FileInfo(legacy + "-wal").Length > 0, "legacy fixture has uncheckpointed WAL frames");
            string backup = "";
            var migrated = await LibraryDatabaseMigration.OpenAsync(docs, local, async (db, upgrading) =>
            {
                using var saved = new SQLiteConnection(backup, SQLiteOpenFlags.ReadOnly);
                check(upgrading && saved.ExecuteScalar<string>("SELECT Title FROM Music") == "before" &&
                    saved.ExecuteScalar<int>("SELECT COUNT(*) FROM Music") == 1, "backup precedes first write and includes only committed WAL data");
                await db.ExecuteAsync("ALTER TABLE Music ADD COLUMN SongId INTEGER");
                await db.ExecuteAsync("UPDATE Music SET Title='after'");
            }, path => backup = path);
            await migrated.CloseAsync();
            writer.Rollback();
            check(writer.ExecuteScalar<string>("SELECT Title FROM Music") == "before" &&
                writer.ExecuteScalar<int>("SELECT COUNT(*) FROM pragma_table_info('Music') WHERE name='SongId'") == 0,
                "package legacy database retains its original rows and schema");
            var current = await LibraryDatabaseMigration.OpenAsync(docs, local, (db, upgrading) =>
            {
                check(!upgrading, "current generation reopens without migration");
                return Task.CompletedTask;
            }, _ => throw new Exception("Unexpected additional backup"));
            check(await current.ExecuteScalarAsync<string>("SELECT Title FROM Music") == "after", "active database wins over older source on restart");
            await current.CloseAsync();

            // 实际按恢复说明将单文件快照放进一个独立目录，再从正常入口升级。
            string restore = Directory.CreateDirectory(Path.Combine(root, "restore")).FullName;
            File.Copy(backup, Path.Combine(restore, LibraryDatabaseMigration.ActiveFile));
            var restored = await LibraryDatabaseMigration.OpenAsync(null, restore, async (db, upgrading) =>
            {
                check(upgrading && await db.ExecuteScalarAsync<string>("SELECT Title FROM Music") == "before" &&
                    await db.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM pragma_table_info('Music') WHERE name='SongId'") == 0,
                    "standalone backup restores pre-upgrade rows and columns without WAL sidecars");
            }, _ => { });
            await restored.CloseAsync();
        }

        foreach (int songVersion in new[] { 1, 2, 3 })
        {
            string directory = Directory.CreateDirectory(Path.Combine(root, "song-v" + songVersion)).FullName;
            string active = Path.Combine(directory, LibraryDatabaseMigration.ActiveFile);
            using (var source = new SQLiteConnection(active))
            {
                source.Execute("CREATE TABLE SongVersionSchema(Id INTEGER PRIMARY KEY, Version INTEGER)");
                source.Execute("INSERT INTO SongVersionSchema VALUES(1,?)", songVersion);
            }
            string? snapshot = null;
            try
            {
                await LibraryDatabaseMigration.OpenAsync(null, directory, async (db, _) =>
                {
                    await db.ExecuteAsync("CREATE TABLE FirstCommittedStep(Id INTEGER)");
                    throw new InvalidOperationException("injected migration failure");
                }, path => snapshot = path);
                throw new Exception("Expected migration failure");
            }
            catch (InvalidOperationException ex) when (ex.Message == "injected migration failure") { }
            check(snapshot is not null, $"song v{songVersion} has a baseline before schema changes");
            using (var saved = new SQLiteConnection(snapshot!, SQLiteOpenFlags.ReadOnly))
                check(saved.ExecuteScalar<int>("SELECT Version FROM SongVersionSchema") == songVersion &&
                    saved.ExecuteScalar<int>("SELECT COUNT(*) FROM sqlite_master WHERE name='FirstCommittedStep'") == 0,
                    $"song v{songVersion} snapshot retains the original schema after failure");
            if (songVersion == 1)
            {
                File.Move(snapshot!, snapshot + ".hold");
                await ExpectFailureAsync(directory, check, "interrupted migration stops if its original backup is missing");
                using (var replacement = new SQLiteConnection(snapshot!))
                    replacement.Execute("CREATE TABLE Unrelated(Id INTEGER PRIMARY KEY)");
                await ExpectFailureAsync(directory, check, "retry rejects a valid but unrelated database under the checkpoint filename");
                File.Delete(snapshot!);
                File.Move(snapshot + ".hold", snapshot!);
            }
            var retried = await LibraryDatabaseMigration.OpenAsync(Path.Combine(directory, "preferred"), directory, async (db, upgrading) =>
            {
                check(upgrading && await db.ExecuteScalarAsync<int>("PRAGMA user_version") == 0, "failed migration never commits the generation");
            }, path => check(path == snapshot, "retry validates and reuses the original checkpoint"));
            check(retried.DatabasePath == active && await retried.ExecuteScalarAsync<int>("PRAGMA user_version") == LibraryDatabaseMigration.CurrentVersion &&
                Directory.GetFiles(Path.Combine(directory, "Backups")).Length == 1, "retry completes on authoritative database with one backup");
            await retried.CloseAsync();
        }

        string blocked = Directory.CreateDirectory(Path.Combine(root, "blocked")).FullName;
        string blockedActive = Path.Combine(blocked, LibraryDatabaseMigration.ActiveFile);
        using (var db = new SQLiteConnection(blockedActive)) db.Execute("CREATE TABLE Music(Id INTEGER)");
        File.WriteAllText(Path.Combine(blocked, "Backups"), "backup directory unavailable");
        await ExpectFailureAsync(blocked, check, "unwritable backup destination prevents the migration callback");
        using (var db = new SQLiteConnection(blockedActive))
        {
            check(db.ExecuteScalar<int>("SELECT COUNT(*) FROM sqlite_master") == 1 && db.ExecuteScalar<int>("PRAGMA user_version") == 0,
                "backup failure leaves schema and version intact");
            db.Execute("PRAGMA user_version=500");
        }
        await ExpectFailureAsync(blocked, check, "future global generation is rejected before any write", future: true);
        using (var db = new SQLiteConnection(blockedActive))
        {
            db.Execute("PRAGMA user_version=0");
            db.Execute("CREATE TABLE SongVersionSchema(Id INTEGER PRIMARY KEY,Version INTEGER)");
            db.Execute("INSERT INTO SongVersionSchema VALUES(1,500)");
        }
        await ExpectFailureAsync(blocked, check, "future song schema is rejected before any write", future: true);

        string fresh = Path.Combine(root, "fresh");
        var empty = await LibraryDatabaseMigration.OpenAsync(null, fresh, (db, _) => db.ExecuteAsync("CREATE TABLE Music(Id INTEGER)"),
            _ => throw new Exception("Unexpected first-install backup"));
        check(!Directory.Exists(Path.Combine(fresh, "Backups")) &&
            await empty.ExecuteScalarAsync<int>("PRAGMA user_version") == LibraryDatabaseMigration.CurrentVersion, "fresh install records current version without backup");
        await empty.CloseAsync();

        string interruptedInstall = Directory.CreateDirectory(Path.Combine(root, "empty-install")).FullName;
        File.WriteAllBytes(Path.Combine(interruptedInstall, LibraryDatabaseMigration.ActiveFile), []);
        var resumed = await LibraryDatabaseMigration.OpenAsync(null, interruptedInstall, (db, _) => db.ExecuteAsync("CREATE TABLE Music(Id INTEGER)"),
            _ => throw new Exception("Unexpected empty database backup"));
        check(await resumed.ExecuteScalarAsync<int>("PRAGMA user_version") == LibraryDatabaseMigration.CurrentVersion,
            "startup recovers a zero-length database left by an interrupted first install");
        await resumed.CloseAsync();
        await CheckBackupRetentionAsync(root, check);
        await CheckCueUpgradeAsync(root, check);
        await CheckRetainedV8Async(root, check);
        await CheckRemovedLyricsBadgeAsync(root, check);
    }

    private static async Task CheckBackupRetentionAsync(string root, Action<bool, string> check)
    {
        string directory = Directory.CreateDirectory(Path.Combine(root, "retention")).FullName;
        string active = Path.Combine(directory, LibraryDatabaseMigration.ActiveFile);
        string backups = Directory.CreateDirectory(Path.Combine(directory, "Backups")).FullName;
        DateTime start = new(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var history = new List<string>();
        for (int version = 1; version <= 7; version++)
        {
            string seed = Path.Combine(directory, "seed.db");
            using (var db = new SQLiteConnection(seed))
            {
                db.Execute("CREATE TABLE Track(Id INTEGER PRIMARY KEY)");
                db.Execute($"PRAGMA user_version={version}");
            }
            string digest = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(seed)));
            string file = Path.Combine(backups, $"MusicDatabase.v{version}-to-v{version + 1}.{digest}.db");
            File.Move(seed, file);
            File.SetLastWriteTimeUtc(file, start.AddDays(version));
            history.Add(file);
        }

        string manual = Path.Combine(backups, "MusicDatabase.v1-to-v2.manual.db");
        File.WriteAllText(manual, "manual backup");
        using (var db = new SQLiteConnection(active))
        {
            db.Execute("CREATE TABLE Track(Id INTEGER PRIMARY KEY)");
            db.Execute("INSERT INTO Track VALUES(42)");
            db.Execute($"PRAGMA user_version={LibraryDatabaseMigration.CurrentVersion}");
        }
        string archived = Path.Combine(directory, "archived.db");
        File.Copy(history[0], archived);
        int warnings = 0;
        using (File.Open(history[0], FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            var locked = await LibraryDatabaseMigration.OpenAsync(null, directory, (_, _) => Task.CompletedTask,
                _ => throw new Exception("Unexpected same-version backup"), _ => warnings++);
            await locked.CloseAsync();
        }
        check(warnings == 1 && File.Exists(history[0]) && !File.Exists(history[1]),
            "a locked old backup warns without blocking startup or cleanup of another expired backup");
        var same = await LibraryDatabaseMigration.OpenAsync(null, directory, (_, _) => Task.CompletedTask,
            _ => throw new Exception("Unexpected same-version backup"));
        await same.CloseAsync();
        check(history.Take(2).All(path => !File.Exists(path)) && history.Skip(2).All(File.Exists) && File.Exists(manual),
            "current-generation startup keeps the newest five managed backups and preserves manual files");

        using (var db = new SQLiteConnection(active)) db.Execute("PRAGMA user_version=8");
        string snapshot = "";
        try
        {
            await LibraryDatabaseMigration.OpenAsync(null, directory, (_, _) => throw new InvalidOperationException("stop migration"),
                path => snapshot = path);
            throw new Exception("Expected migration failure");
        }
        catch (InvalidOperationException ex) when (ex.Message == "stop migration") { }
        check(File.Exists(snapshot), "failed upgrade retains its verified checkpoint");
        // A restored timestamp must not make the checkpoint the next deletion candidate.
        File.SetLastWriteTimeUtc(snapshot, start);
        File.Copy(archived, history[0]);
        File.SetLastWriteTimeUtc(history[0], start.AddHours(1));
        var retry = await LibraryDatabaseMigration.OpenAsync(null, directory, (_, _) => Task.CompletedTask,
            path => check(path == snapshot, "retry verifies the same recovery point during rotation"));
        await retry.CloseAsync();
        check(Directory.GetFiles(backups, "*.db").Length == 6 && history.Take(3).All(path => !File.Exists(path)) &&
            history.Skip(3).All(File.Exists) && File.Exists(manual), "verified checkpoint takes one of the five slots on retry");
        File.Copy(snapshot, Path.Combine(directory, "restored.db"));
        using var restored = new SQLiteConnection(Path.Combine(directory, "restored.db"), SQLiteOpenFlags.ReadOnly);
        check(restored.ExecuteScalar<int>("SELECT Id FROM Track") == 42 && restored.ExecuteScalar<int>("PRAGMA user_version") == 8,
            "retained snapshot restores independently after rotation");
    }

    private static async Task CheckGuardUpgradeAsync(string root, Action<bool, string> check)
    {
        string directory = Directory.CreateDirectory(Path.Combine(root, "guards-v25")).FullName;
        var old = await LibraryDatabaseMigration.OpenAsync(null, directory, 25, [], async (db, _) =>
        {
            await db.CreateTableAsync<Music>();
            await db.CreateTableAsync<SongRecord>();
            await db.CreateTableAsync<SongLyricsRecord>();
            await db.CreateTableAsync<VersionLyricsOverrideRecord>();
        }, _ => { });
        string identity = await old.ExecuteScalarAsync<string>("SELECT LibraryId || InstanceId FROM AutomationLibrary");
        await old.ExecuteAsync("INSERT INTO Music(Id,SongId,SourceId,Path) VALUES(1,4,0,'fixture.flac')");
        await old.ExecuteAsync("CREATE TABLE PendingMetadataWrite(MusicId INTEGER PRIMARY KEY, Path TEXT)");
        await old.ExecuteAsync("INSERT INTO PendingMetadataWrite VALUES(1,'fixture.flac')");
        await old.ExecuteAsync("INSERT INTO AutomationFieldState(MusicId,FieldKey,Generation,CurrentChangeId,FileKey,FileValue) VALUES(1,'year',2,7,'file','')");
        await old.ExecuteAsync("""
            INSERT INTO AutomationTranslation VALUES(1,'de','{"source":"file"}','first',8,2),
                (1,'fr','{"source":"database"}','second',9,2)
            """);
        await old.CloseAsync();
        var backups = new List<string>();
        try
        {
            await LibraryDatabaseMigration.OpenAsync(null, directory, (db, _) =>
                throw new OperationCanceledException("v26 interruption"), backups.Add);
            throw new Exception("v25 interruption did not propagate");
        }
        catch (OperationCanceledException ex) when (ex.Message == "v26 interruption") { }
        using (var snapshot = new SQLiteConnection(backups.Single(), SQLiteOpenFlags.ReadOnly))
            check(snapshot.ExecuteScalar<int>("PRAGMA user_version") == 25 &&
                snapshot.ExecuteScalar<string>("SELECT LibraryId || InstanceId FROM AutomationLibrary") == identity &&
                snapshot.ExecuteScalar<int>("SELECT count(*) FROM AutomationTranslation WHERE CurrentChangeId IS NOT NULL") == 2 &&
                snapshot.ExecuteScalar<int>("SELECT count(*) FROM sqlite_master WHERE name='IX_Song_MergedInto'") == 0,
                "v25 backup reopens independently with the original instance and both translation sources");

        for (int pass = 0; pass < 2; pass++)
        {
            var db = await LibraryDatabaseMigration.OpenAsync(null, directory, async (connection, upgrade) =>
            {
                check(upgrade == (pass == 0) && await connection.ExecuteScalarAsync<int>("PRAGMA user_version") ==
                    (pass == 0 ? 25 : LibraryDatabaseMigration.CurrentVersion), "interrupted guard upgrade retries once");
            }, backups.Add);
            try
            {
                if (pass == 0)
                {
                    await db.ExecuteAsync("INSERT INTO SongLyrics(SongId,Lyrics,Revision) VALUES(4,'lazy',1)");
                    check(await db.ExecuteScalarAsync<int>("SELECT count(*) FROM LyricsTranslation WHERE MusicId=1 AND LanguageKey IN ('de','fr') AND Suppressed=0") == 2 &&
                        await db.ExecuteScalarAsync<int>("SELECT count(*) FROM sqlite_master WHERE type='table' AND name='AutomationTranslation'") == 0,
                        "lazy shared lyrics preserve both migrated translations without content-wiping triggers");
                    await db.ExecuteAsync("UPDATE Music SET SongId=5 WHERE Id=1");
                }
                check(await db.ExecuteScalarAsync<string>("SELECT LibraryId || InstanceId FROM AutomationLibrary") == identity &&
                    await db.ExecuteScalarAsync<int>("SELECT count(*) FROM sqlite_master WHERE name='IX_Song_MergedInto' AND sql LIKE '%IS NOT NULL%'") == 1 &&
                    await db.ExecuteScalarAsync<int>("SELECT count(*) FROM AutomationFieldState WHERE CurrentChangeId=7 AND Generation=3 AND Protected=1 AND FileKey='file'") == 1,
                    "v26 guards block stale undo without losing the on-disk baseline or library identity");
                check(await db.ExecuteScalarAsync<string>("SELECT PreserveFileFields FROM PendingMetadataWrite WHERE MusicId=1") == "year" &&
                    await db.ExecuteScalarAsync<int>("SELECT count(*) FROM pragma_table_info('AutomationFileOperation') WHERE name='CleanupAttempts'") == 1,
                    "v26 freezes managed tags for existing queued writes and installs cleanup retry ordering once");
            }
            finally { await db.CloseAsync(); }
        }
        check(backups.Count == 2 && backups[0] == backups[1] && Directory.GetFiles(Path.Combine(directory, "Backups")).Length == 1,
            "guard upgrade verifies and reuses the interrupted backup, same-generation restart takes none");
    }

    private static async Task CheckLyricsUpgradeAsync(string root, Action<bool, string> check)
    {
        string directory = Directory.CreateDirectory(Path.Combine(root, "lyrics-v26")).FullName;
        var old = await LibraryDatabaseMigration.OpenAsync(null, directory, 26, [], async (db, _) =>
        {
            await db.CreateTableAsync<Music>();
            await db.CreateTableAsync<SongRecord>();
            await db.CreateTableAsync<SongLyricsRecord>();
            await db.CreateTableAsync<VersionLyricsOverrideRecord>();
        }, _ => { });
        string identity = await old.ExecuteScalarAsync<string>("SELECT LibraryId || InstanceId FROM AutomationLibrary");
        await old.ExecuteAsync("INSERT INTO Music(Id,SongId,SourceId,Path) VALUES(1,4,0,'fixture.flac')");
        await old.ExecuteAsync("INSERT INTO AutomationTranslation VALUES(1,'zh-CN','{\"source\":\"database\"}','old',8,2)");
        await old.CloseAsync();

        var backups = new List<string>();
        try
        {
            await LibraryDatabaseMigration.OpenAsync(null, directory, (db, _) =>
                throw new OperationCanceledException("v27 interruption"), backups.Add);
            throw new Exception("v26 interruption did not propagate");
        }
        catch (OperationCanceledException ex) when (ex.Message == "v27 interruption") { }

        using (var snapshot = new SQLiteConnection(backups.Single(), SQLiteOpenFlags.ReadOnly))
            check(snapshot.ExecuteScalar<int>("PRAGMA user_version") == 26 &&
                snapshot.ExecuteScalar<string>("SELECT LibraryId || InstanceId FROM AutomationLibrary") == identity &&
                snapshot.ExecuteScalar<int>("SELECT count(*) FROM sqlite_master WHERE name='AutomationLyrics'") == 0,
                "v26 backup reopens independently before v27 AutomationLyrics table");

        for (int pass = 0; pass < 2; pass++)
        {
            var db = await LibraryDatabaseMigration.OpenAsync(null, directory, async (connection, upgrade) =>
            {
                check(upgrade == (pass == 0) && await connection.ExecuteScalarAsync<int>("PRAGMA user_version") ==
                    (pass == 0 ? 26 : LibraryDatabaseMigration.CurrentVersion), "interrupted v27 upgrade retries once");
            }, backups.Add);
            try
            {
                check(await db.ExecuteScalarAsync<string>("SELECT LibraryId || InstanceId FROM AutomationLibrary") == identity &&
                    await db.ExecuteScalarAsync<int>("SELECT count(*) FROM sqlite_master WHERE type='table' AND name='LyricsTranslation'") == 1 &&
                    await db.ExecuteScalarAsync<int>("SELECT count(*) FROM sqlite_master WHERE type='table' AND name='LyricsMutationState'") == 1 &&
                    await db.ExecuteScalarAsync<int>("SELECT count(*) FROM sqlite_master WHERE type='table' AND name='AutomationLyrics'") == 0 &&
                    await db.ExecuteScalarAsync<int>("SELECT count(*) FROM sqlite_master WHERE type='table' AND name='AutomationTranslation'") == 0,
                    "v26 -> v28 upgrades schema cleanly to unified LyricsTranslation/LyricsMutationState");
            }
            finally { await db.CloseAsync(); }
        }
        check(backups.Count == 2 && backups[0] == backups[1] && Directory.GetFiles(Path.Combine(directory, "Backups")).Length == 1,
            "v27 upgrade verifies and reuses interrupted backup, same-generation restart takes none");
    }

    private static async Task CheckUnifiedLyricsV28UpgradeAsync(string root, Action<bool, string> check)
    {
        string directory = Directory.CreateDirectory(Path.Combine(root, "unified-v27")).FullName;
        var old = await LibraryDatabaseMigration.OpenAsync(null, directory, 27, [], async (db, _) =>
        {
            await db.CreateTableAsync<Music>();
            await db.CreateTableAsync<SongRecord>();
            await db.CreateTableAsync<SongLyricsRecord>();
            await db.CreateTableAsync<VersionLyricsOverrideRecord>();
        }, _ => { });
        const string trackPath = "C:\\fixture\\fractal.flac";
        const string instPath = "C:\\fixture\\ost.flac";
        string trackPathHash = LyricsDocumentPolicy.Digest(trackPath);
        string instPathHash = LyricsDocumentPolicy.Digest(instPath);
        await old.ExecuteAsync("INSERT INTO Song(Id,Title,LyricsSourceMusicId) VALUES(163,'Fractal',63),(164,'OST',64),(165,'FileBody',65),(166,'BadJson',66),(167,'FileNoBody',67),(168,'FileMissing',68)");
        string fileBodyPath = Path.Combine(directory, "filebody.flac");
        string fileNoBodyPath = Path.Combine(directory, "filenobody.flac");
        string fileMissingPath = Path.Combine(directory, "filemissing.flac");
        string fileNoBodyTrans = Path.Combine(directory, "filenobody_Translated.lrc");
        await File.WriteAllTextAsync(fileNoBodyTrans, "[00:01.000]侧车译文\n");
        string fileNoBodyTransHash = LyricsDocumentPolicy.DigestBytes(await File.ReadAllBytesAsync(fileNoBodyTrans));
        await old.ExecuteAsync("INSERT INTO Music(Id,SongId,SourceId,Path) VALUES(63,163,0,?),(64,164,0,?),(65,165,0,?),(66,166,0,?),(67,167,0,?),(68,168,0,?)",
            trackPath, instPath, fileBodyPath, "C:\\fixture\\badjson.flac", fileNoBodyPath, fileMissingPath);
        await old.ExecuteAsync("INSERT INTO AutomationLyrics VALUES(63,?,'[00:01.000]心象的フラクタル',1,10,1)",
            $"{{\"storage\":\"database\",\"pathHash\":\"{trackPathHash}\",\"instrumental\":false}}");
        await old.ExecuteAsync("INSERT INTO AutomationTranslation VALUES(63,'zh-CN',?,'[00:01.000]心象分形\n',11,1)",
            $"{{\"language\":\"简体中文\",\"source\":\"automation\",\"ownerKind\":\"version\",\"ownerId\":63,\"revision\":1,\"originalHash\":\"OH1\",\"sourceHash\":\"SH1\",\"sourceOrder\":\"file,database,online\",\"locatorHash\":\"LH1\",\"storage\":\"database\",\"override\":false}}");
        await old.ExecuteAsync("INSERT INTO AutomationLyrics VALUES(64,?,NULL,0,12,1)",
            $"{{\"storage\":\"database\",\"pathHash\":\"{instPathHash}\",\"instrumental\":true}}");
        // H3: v27 storage='file' with body -> preserved as database fallback; without body + file present -> verified file hash; missing file -> conflict.
        await old.ExecuteAsync("INSERT INTO AutomationTranslation VALUES(65,'zh-CN',?,'[00:01.000]保留正文\n',13,1)",
            $"{{\"language\":\"简体中文\",\"source\":\"database\",\"ownerKind\":\"song\",\"ownerId\":165,\"revision\":1,\"originalHash\":\"OH65\",\"sourceHash\":\"SH65\",\"sourceOrder\":\"file,database,online\",\"locatorHash\":\"LH65\",\"storage\":\"file\",\"override\":false}}");
        await old.ExecuteAsync("INSERT INTO AutomationTranslation VALUES(67,'zh-CN',?,NULL,14,1)",
            $"{{\"language\":\"简体中文\",\"source\":\"file\",\"ownerKind\":\"file\",\"ownerId\":67,\"revision\":0,\"originalHash\":\"OH67\",\"sourceHash\":\"SH67\",\"sourceOrder\":\"file,database,online\",\"locatorHash\":\"LH67\",\"storage\":\"file\",\"override\":false}}");
        await old.ExecuteAsync("INSERT INTO AutomationTranslation VALUES(68,'zh-CN',?,NULL,15,1)",
            $"{{\"language\":\"简体中文\",\"source\":\"file\",\"ownerKind\":\"file\",\"ownerId\":68,\"revision\":0,\"originalHash\":\"OH68\",\"sourceHash\":\"SH68\",\"sourceOrder\":\"file,database,online\",\"locatorHash\":\"LH68\",\"storage\":\"file\",\"override\":false}}");
        // M11④: non-numeric ownerId/revision JSON must record conflict instead of crashing migration.
        await old.ExecuteAsync("INSERT INTO AutomationTranslation VALUES(66,'zh-CN',?,'[00:01.000]脏数据\n',16,1)",
            "{\"source\":\"database\",\"ownerId\":\"66\",\"revision\":\"bad\",\"storage\":\"database\"}");
        await old.CloseAsync();

        var backups = new List<string>();
        var upgraded = await LibraryDatabaseMigration.OpenAsync(null, directory, async (db, upgrading) =>
        {
            if (upgrading)
            {
                // Simulate pending auto-link lazy SongLyrics insert BEFORE v28 migration transaction runs!
                await db.ExecuteAsync("INSERT INTO SongLyrics(SongId,Lyrics,LyricsFormat,SourceKind,SourceKey,Revision,Diagnostic) VALUES(163,'',0,'LegacyUnknown','',1,'')");
            }
        }, backups.Add);
        try
        {
            check(await upgraded.ExecuteScalarAsync<int>("PRAGMA user_version") == LibraryDatabaseMigration.CurrentVersion, "v27 upgraded to current generation");
            check(await upgraded.ExecuteScalarAsync<string>("SELECT SourceKind FROM VersionLyricsOverride WHERE MusicId=63") == "Automation" &&
                await upgraded.ExecuteScalarAsync<string>("SELECT Lyrics FROM VersionLyricsOverride WHERE MusicId=63") == "[00:01.000]心象的フラクタル",
                "v28 preserves Automation original despite lazy SongLyrics insert during init");
            check(await upgraded.ExecuteScalarAsync<string>("SELECT SourceKind FROM VersionLyricsOverride WHERE MusicId=64") == "Instrumental" &&
                await upgraded.ExecuteScalarAsync<string>("SELECT Lyrics FROM VersionLyricsOverride WHERE MusicId=64") == "",
                "v28 migrates Instrumental marker into VersionLyricsOverride");
            check(await upgraded.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM LyricsTranslation WHERE MusicId=63 AND LanguageKey='简体中文' AND Provenance='Automation' AND TranslationLrc LIKE '%心象分形%'") == 1,
                "v28 migrates and rebinds AutomationTranslation into LyricsTranslation");
            check(await upgraded.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM LyricsMutationState WHERE CurrentChangeId IS NOT NULL") == 0,
                "v28 retires permanently non-undoable legacy ownership so grouping is not blocked");
            check(await upgraded.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM LyricsTranslation WHERE MusicId=65 AND StorageKind='database' AND TranslationLrc LIKE '%保留正文%'") == 1,
                "v28 preserves v27 storage=file translation body as playable database fallback");
            check(await upgraded.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM LyricsTranslation WHERE MusicId=67 AND StorageKind='file' AND TranslationFileHash=?", fileNoBodyTransHash) == 1,
                "v28 hashes existing sidecar translation file when v27 body is null");
            check(await upgraded.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM LyricsMigrationConflict WHERE MusicId=68 AND Reason='missing_file_translation_hash'") == 1,
                "v28 logs conflict instead of inserting dead null-hash file binding");
            check(await upgraded.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM LyricsMigrationConflict WHERE MusicId=66 AND Reason='invalid_source_json'") == 1,
                "v28 tolerates non-numeric JSON ownerId/revision and records conflict");

            // H2: updating a file-backed LyricsTranslation row to database/User must invalidate file:<pathHash>.
            string filePathHash = await upgraded.ExecuteScalarAsync<string>("SELECT TranslationPathHash FROM LyricsTranslation WHERE MusicId=67");
            await upgraded.ExecuteAsync("INSERT OR REPLACE INTO LyricsMutationState(ResourceKey,MusicId,Kind,LanguageKey,Generation,CurrentChangeId) VALUES(?,67,'file_trans','简体中文',5,99)",
                LyricsDocumentPolicy.PhysicalFileKey(filePathHash));
            await upgraded.ExecuteAsync("UPDATE LyricsTranslation SET StorageKind='database',TranslationLrc='[00:01.000]用户修改',TranslationPathHash=NULL,TranslationFileHash=NULL,Provenance='User' WHERE MusicId=67");
            check(await upgraded.ExecuteScalarAsync<long>("SELECT Generation FROM LyricsMutationState WHERE ResourceKey=?", LyricsDocumentPolicy.PhysicalFileKey(filePathHash)) == 6 &&
                await upgraded.ExecuteScalarAsync<long?>("SELECT CurrentChangeId FROM LyricsMutationState WHERE ResourceKey=?", LyricsDocumentPolicy.PhysicalFileKey(filePathHash)) is null,
                "taking over a file-backed translation invalidates its physical file ownership");

            await upgraded.ExecuteAsync("PRAGMA recursive_triggers=OFF");
            await upgraded.ExecuteAsync("INSERT INTO LyricsMutationState(ResourceKey,MusicId,Kind,LanguageKey,Generation,CurrentChangeId) VALUES('db_orig:s:163',163,'db_orig',NULL,10,45)");
            await upgraded.ExecuteAsync("""
                INSERT INTO SongLyrics(SongId,Lyrics,LyricsFormat,SourceKind,SourceKey,Revision,Diagnostic)
                VALUES(163,'[00:01.000]new',1,'User','',2,'')
                ON CONFLICT(SongId) DO UPDATE SET Lyrics=excluded.Lyrics,LyricsFormat=excluded.LyricsFormat,
                    SourceKind=excluded.SourceKind,Revision=excluded.Revision
                """);
            check(await upgraded.ExecuteScalarAsync<long>("SELECT Generation FROM LyricsMutationState WHERE ResourceKey='db_orig:s:163'") == 11 &&
                await upgraded.ExecuteScalarAsync<long?>("SELECT CurrentChangeId FROM LyricsMutationState WHERE ResourceKey='db_orig:s:163'") is null,
                "ON CONFLICT DO UPDATE invalidates LyricsMutationState even with recursive_triggers=OFF");
        }
        finally { await upgraded.CloseAsync(); }
    }

    private static async Task CheckEditUpgradeAsync(string root, Action<bool, string> check)
    {
        string directory = Directory.CreateDirectory(Path.Combine(root, "edits-v24")).FullName;
        var old = await LibraryDatabaseMigration.OpenAsync(null, directory, 24, [],
            (db, _) => db.CreateTableAsync<Music>(), _ => { });
        string identity = await old.ExecuteScalarAsync<string>("SELECT LibraryId || InstanceId FROM AutomationLibrary");
        await old.ExecuteAsync("INSERT INTO AutomationBatch VALUES('old','i',3,'{}')");
        await old.ExecuteAsync("""
            INSERT INTO AutomationChange(BatchId,Ordinal,MusicId,FieldKey,BeforeValue,AfterValue,Generation,CreatedUtc)
            VALUES('old',0,42,'genre','  ','Jazz',1,10)
            """);
        await old.ExecuteAsync("INSERT INTO AutomationFieldState VALUES(42,'genre',1,1,'key',0)");
        await old.ExecuteAsync("""INSERT INTO AutomationReceipt VALUES('i','r','digest','{"batch":{"batchId":"old"}}')""");
        await old.CloseAsync();
        var backups = new List<string>();
        try
        {
            await LibraryDatabaseMigration.OpenAsync(null, directory, async (db, _) =>
            {
                await db.ExecuteAsync("""
                    CREATE TRIGGER StopReceiptMigration BEFORE UPDATE ON AutomationReceipt BEGIN
                        SELECT RAISE(ABORT,'v25 interruption');
                    END
                    """);
            }, backups.Add);
            throw new Exception("v24 interruption did not propagate");
        }
        catch (SQLiteException ex) when (ex.Message.Contains("v25 interruption")) { }
        using (var backup = new SQLiteConnection(backups.Single(), SQLiteOpenFlags.ReadOnly))
        {
            check(backup.ExecuteScalar<int>("PRAGMA user_version") == 24 &&
                backup.ExecuteScalar<string>("SELECT LibraryId || InstanceId FROM AutomationLibrary") == identity &&
                backup.ExecuteScalar<int>("SELECT COUNT(*) FROM AutomationChange") == 1 &&
                backup.ExecuteScalar<int>("SELECT count(*) FROM sqlite_master WHERE name='AutomationGroupOperation'") == 0,
                "v24 backup independently restores original identity and change history");
        }
        for (int i = 0; i < 2; i++)
        {
            var db = await LibraryDatabaseMigration.OpenAsync(null, directory, async (db, upgrade) =>
            {
                if (!upgrade) return;
                check(await db.ExecuteScalarAsync<int>("PRAGMA user_version") == 24 &&
                    await db.ExecuteScalarAsync<int>("SELECT count(*) FROM pragma_table_info('AutomationFieldState') WHERE name='FileValue'") == 0,
                    "failed receipt migration rolled back schema and version");
                await db.ExecuteAsync("DROP TRIGGER StopReceiptMigration");
            }, backups.Add);
            check(backups.Count == 2 && backups[0] == backups[1] &&
                await db.ExecuteScalarAsync<string>("SELECT LibraryId || InstanceId FROM AutomationLibrary") == identity &&
                await db.ExecuteScalarAsync<string>("SELECT FileValue FROM AutomationFieldState WHERE CurrentChangeId=1") == "  " &&
                await db.ExecuteScalarAsync<string>("SELECT BatchId FROM AutomationReceipt WHERE RequestId='r'") == "old" &&
                await db.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM AutomationApproval") == 0 &&
                await db.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM AutomationGroupOperation") == 0,
                "v25 retry and same-generation reopen preserve v24 ownership and receipts without granting edits");
            await db.CloseAsync();
        }
    }

    private static async Task CheckBatchUpgradeAsync(string root, Action<bool, string> check)
    {
        string directory = Directory.CreateDirectory(Path.Combine(root, "batch-v23")).FullName;
        var old = await LibraryDatabaseMigration.OpenAsync(null, directory, 23, [],
            (db, _) => db.CreateTableAsync<Music>(), _ => { });
        string identity = await old.ExecuteScalarAsync<string>("SELECT LibraryId || InstanceId FROM AutomationLibrary");
        await old.ExecuteAsync("UPDATE AutomationLibrary SET Access=2, GrantRevision=9");
        await old.CloseAsync();
        var backups = new List<string>();
        try
        {
            await LibraryDatabaseMigration.OpenAsync(null, directory, (_, _) =>
                throw new OperationCanceledException(), backups.Add);
            throw new Exception("v23 interruption did not propagate");
        }
        catch (OperationCanceledException) { }
        using (var backup = new SQLiteConnection(backups.Single(), SQLiteOpenFlags.ReadOnly))
        {
            check(backup.ExecuteScalar<int>("PRAGMA user_version") == 23 &&
                backup.ExecuteScalar<string>("SELECT LibraryId || InstanceId FROM AutomationLibrary") == identity &&
                backup.ExecuteScalar<int>("SELECT count(*) FROM sqlite_master WHERE name='AutomationBatch'") == 0,
                "v23 backup restores original identity without partial batch tables");
        }
        for (int i = 0; i < 2; i++)
        {
            var db = await LibraryDatabaseMigration.OpenAsync(null, directory, (_, _) => Task.CompletedTask, backups.Add);
            check(backups.Count == 2 && backups[0] == backups[1] &&
                await db.ExecuteScalarAsync<string>("SELECT LibraryId || InstanceId FROM AutomationLibrary WHERE Access=2 AND GrantRevision=9 AND Policy=''") == identity &&
                await db.ExecuteScalarAsync<int>("SELECT count(*) FROM AutomationReceipt") == 0,
                "retry and reopen preserve v23 read authorization without granting writes");
            await db.CloseAsync();
        }
    }

    private static async Task CheckAutomationUpgradeAsync(string root, Action<bool, string> check)
    {
        string directory = Directory.CreateDirectory(Path.Combine(root, "automation-v22")).FullName;
        string active = Path.Combine(directory, LibraryDatabaseMigration.ActiveFile);
        using (var source = new SQLiteConnection(active))
        {
            source.Execute("CREATE TABLE Music(Id INTEGER PRIMARY KEY, SongId INTEGER)");
            source.Execute("INSERT INTO Music VALUES(41,81)");
            source.Execute("PRAGMA main.user_version=22");
        }
        var backups = new List<string>();
        try
        {
            await LibraryDatabaseMigration.OpenAsync(null, directory, (_, _) =>
                throw new OperationCanceledException(), backups.Add);
            throw new Exception("v22 interruption did not propagate");
        }
        catch (OperationCanceledException) { }
        using (var restored = new SQLiteConnection(backups.Single(), SQLiteOpenFlags.ReadOnly))
        {
            check(restored.ExecuteScalar<int>("PRAGMA user_version") == 22 &&
                restored.ExecuteScalar<int>("SELECT SongId FROM Music WHERE Id=41") == 81 &&
                restored.ExecuteScalar<int>("SELECT COUNT(*) FROM sqlite_master WHERE name='AutomationLibrary'") == 0,
                "v22 backup independently restores music identity without automation");
        }
        const string identity = "SELECT LibraryId || InstanceId FROM AutomationLibrary WHERE Id=1 AND Access=0 AND GrantRevision=0";
        var db = await LibraryDatabaseMigration.OpenAsync(null, directory, (_, _) => Task.CompletedTask, backups.Add);
        string key = await db.ExecuteScalarAsync<string>(identity);
        check(backups.Count == 2 && backups[0] == backups[1] && key.Length == 64 &&
            await db.ExecuteScalarAsync<int>("SELECT SongId FROM Music WHERE Id=41") == 81,
            "retry reuses the v22 backup and preserves identity with automation disabled");
        await db.CloseAsync();
        db = await LibraryDatabaseMigration.OpenAsync(null, directory, (_, _) => Task.CompletedTask, backups.Add);
        check(backups.Count == 2 && await db.ExecuteScalarAsync<string>(identity) == key,
            "same-generation reopen retains library identity without a backup");
        await db.CloseAsync();
    }

    private static async Task CheckRemovedLyricsBadgeAsync(string root, Action<bool, string> check)
    {
        foreach (int version in new[] { 15, 16 })
        {
            string directory = Directory.CreateDirectory(Path.Combine(root, $"lyrics-badge-v{version}")).FullName;
            string active = Path.Combine(directory, LibraryDatabaseMigration.ActiveFile);
            using (var source = new SQLiteConnection(active))
            {
                source.CreateTable<Music>();
                source.CreateTable<MusicLyrics>();
                source.Insert(new Music { Id = 1, Title = "Original track" });
                source.Insert(new MusicLyrics { MusicId = 1, Lyrics = "[00:01.000]Original lyrics" });
                if (version == 16)
                {
                    source.Execute("ALTER TABLE Music ADD COLUMN EmbeddedLyricsStatus INTEGER");
                    source.Execute("UPDATE Music SET EmbeddedLyricsStatus=3 WHERE Id=1");
                }
                source.Execute($"PRAGMA main.user_version={version}");
            }
            var backups = new List<string>();
            var database = await LibraryDatabaseMigration.OpenAsync(null, directory, (db, upgrading) =>
            {
                check(upgrading == (version < LibraryDatabaseMigration.CurrentVersion), $"v{version} requests the expected migration");
                return db.CreateTableAsync<Music>();
            }, backups.Add);
            try
            {
                var song = await database.FindAsync<Music>(1);
                check(song.Title == "Original track" &&
                    (await database.FindAsync<MusicLyrics>(1)).Lyrics == "[00:01.000]Original lyrics" &&
                    await database.ExecuteScalarAsync<int>("PRAGMA main.user_version") == LibraryDatabaseMigration.CurrentVersion,
                    $"v{version} opens at the current generation and preserves existing tracks and lyrics");
                song.Title = "Updated track";
                await database.UpdateAsync(song);
                check(version == 16
                        ? await database.ExecuteScalarAsync<int>("SELECT EmbeddedLyricsStatus FROM Music WHERE Id=1") == 3
                        : await database.ExecuteScalarAsync<int>("SELECT count(*) FROM pragma_table_info('Music') WHERE name='EmbeddedLyricsStatus'") == 0,
                    version == 16 ? "obsolete badge column is retained during normal updates" : "v15 upgrade does not add the obsolete badge column");
            }
            finally { await database.CloseAsync(); }

            if (version < LibraryDatabaseMigration.CurrentVersion)
            {
                using var snapshot = new SQLiteConnection(backups.Single(), SQLiteOpenFlags.ReadOnly);
                check(snapshot.ExecuteScalar<int>("PRAGMA main.user_version") == version &&
                    snapshot.ExecuteScalar<string>("PRAGMA quick_check") == "ok" &&
                    snapshot.Find<Music>(1).Title == "Original track",
                    $"v{version} backup independently restores pre-upgrade data");
            }
            else check(backups.Count == 0, "the current generation does not create a backup");

            var reopened = await LibraryDatabaseMigration.OpenAsync(null, directory, (db, upgrading) =>
            {
                check(!upgrading, $"v{version} fixture reopens at the same generation");
                return db.CreateTableAsync<Music>();
            }, _ => throw new Exception("Unexpected badge compatibility backup"));
            await reopened.CloseAsync();
        }
    }

    private static async Task CheckRetainedV8Async(string root, Action<bool, string> check)
    {
        int current = LibraryDatabaseMigration.CurrentVersion;
        int futureVersion = current + 1;
        string fromV7 = Directory.CreateDirectory(Path.Combine(root, "library-v7")).FullName;
        await SeedLibraryAsync(fromV7, 7);
        string backup = "";
        try
        {
            await LibraryDatabaseMigration.OpenAsync(null, fromV7, async (db, upgrading) =>
            {
                check(upgrading, "v7 still uses the versioned backup path");
                await InitializeLibraryAsync(db);
                await db.ExecuteAsync("CREATE TABLE InterruptedFixtureStep(Id INTEGER)");
                throw new InvalidOperationException("Interrupted library upgrade");
            }, path => backup = path);
            throw new Exception("Expected migration interruption");
        }
        catch (InvalidOperationException ex) when (ex.Message == "Interrupted library upgrade") { }

        check(Path.GetFileName(backup).StartsWith($"MusicDatabase.v7-to-v{current}.", StringComparison.Ordinal), "v7 snapshot records original and target generations");
        string backupCopy = Path.Combine(fromV7, "restored-v7.db");
        File.Copy(backup, backupCopy);
        using (var restored = new SQLiteConnection(backupCopy, SQLiteOpenFlags.ReadOnly))
        {
            check(restored.ExecuteScalar<int>("PRAGMA user_version") == 7 && restored.ExecuteScalar<string>("PRAGMA quick_check") == "ok" &&
                restored.Find<Music>(1).Title == "Preserved song" && restored.Find<PlayListMusic>(1).Order == 17 &&
                restored.ExecuteScalar<int>("SELECT COUNT(*) FROM sqlite_master WHERE name='InterruptedFixtureStep'") == 0,
                "standalone v7 snapshot restores user data from before migration");
        }

        var upgraded = await LibraryDatabaseMigration.OpenAsync(null, fromV7, async (db, upgrading) =>
        {
            check(upgrading && await db.ExecuteScalarAsync<int>("PRAGMA user_version") == 7, "partial upgrade leaves v7 until retry succeeds");
            await InitializeLibraryAsync(db);
        }, path => check(path == backup, "v7 retry validates and reuses the original snapshot"));
        try
        {
            check(await upgraded.ExecuteScalarAsync<int>("PRAGMA user_version") == current &&
                await upgraded.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM sqlite_master WHERE name='PlaybackStartHistory'") == 0 &&
                (await upgraded.FindAsync<Music>(1)).Title == "Preserved song", "v7 advances to the current generation and retains songs without adding a playback history table");
        }
        finally { await upgraded.CloseAsync(); }

        var reopened = await LibraryDatabaseMigration.OpenAsync(null, fromV7, (db, upgrading) =>
        {
            check(!upgrading && Directory.GetFiles(Path.Combine(fromV7, "Backups")).Length == 1, "same-version reopen creates no additional snapshot");
            return InitializeLibraryAsync(db);
        }, _ => throw new Exception("Unexpected same-generation snapshot"));
        await reopened.CloseAsync();

        string existingV8 = Directory.CreateDirectory(Path.Combine(root, "library-existing-v8")).FullName;
        await SeedLibraryAsync(existingV8, 8);
        string existingPath = Path.Combine(existingV8, LibraryDatabaseMigration.ActiveFile);
        using (var existing = new SQLiteConnection(existingPath))
        {
            existing.Execute("""
                CREATE TABLE PlaybackStartHistory (
                    Id INTEGER PRIMARY KEY AUTOINCREMENT, MusicId INTEGER NOT NULL, SongIdAtPlay INTEGER NOT NULL,
                    Title TEXT NOT NULL, Author TEXT NOT NULL, Album TEXT NOT NULL, StartedAt INTEGER NOT NULL
                )
                """);
            existing.Execute("CREATE INDEX IX_PlaybackStartHistory_StartedAt ON PlaybackStartHistory(StartedAt)");
            existing.Execute("INSERT INTO PlaybackStartHistory VALUES(11,1,1,'Historical song','Artist','Album',15)");
        }
        string v8Backup = "";
        try
        {
            await LibraryDatabaseMigration.OpenAsync(null, existingV8, async (db, upgrading) =>
            {
                check(upgrading, "the existing v8 database takes a pre-upgrade snapshot");
                await InitializeLibraryAsync(db);
                throw new InvalidOperationException("Interrupted automatic lyrics migration");
            }, path => v8Backup = path);
            throw new Exception("Expected the v8 upgrade to fail once");
        }
        catch (InvalidOperationException ex) when (ex.Message == "Interrupted automatic lyrics migration") { }

        var restoredV8 = Path.Combine(existingV8, "restored-v8.db");
        File.Copy(v8Backup, restoredV8);
        using (var backupDb = new SQLiteConnection(restoredV8, SQLiteOpenFlags.ReadOnly))
            check(backupDb.ExecuteScalar<int>("PRAGMA user_version") == 8 && backupDb.ExecuteScalar<string>("PRAGMA quick_check") == "ok" &&
                backupDb.ExecuteScalar<int>("SELECT COUNT(*) FROM sqlite_master WHERE name='AutomaticLyrics'") == 0 &&
                backupDb.Find<PlayListMusic>(1).Order == 17, "the v8 backup opens independently at the original generation");

        var retained = await LibraryDatabaseMigration.OpenAsync(null, existingV8, async (db, upgrading) =>
        {
            check(upgrading && await db.ExecuteScalarAsync<int>("PRAGMA user_version") == 8, "retry keeps v8 until migration completes");
            await InitializeLibraryAsync(db);
        }, path => check(path == v8Backup, "v8 retry reuses the verified snapshot"));
        try
        {
            var lyrics = new LyricsRepository(retained, new LyricsParser());
            await lyrics.InitializeAsync();
            check(await retained.ExecuteScalarAsync<int>("PRAGMA user_version") == current &&
                await retained.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM sqlite_master WHERE name='AutomaticLyrics'") == 1 &&
                (await retained.FindAsync<Music>(1)).Title == "Preserved song" && (await retained.FindAsync<PlayListMusic>(1)).Order == 17 &&
                (await lyrics.GetAsync(1)).Document.Original.Content.Contains("Preserved lyrics", StringComparison.Ordinal),
                "the existing v8 database preserves songs, playlists and lyrics");
            check(await retained.ExecuteScalarAsync<string>("SELECT Title FROM PlaybackStartHistory WHERE Id=11 AND StartedAt=15") == "Historical song" &&
                await retained.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM sqlite_master WHERE name='IX_PlaybackStartHistory_StartedAt'") == 1,
                "the unused history table retains its rows and index");
        }
        finally { await retained.CloseAsync(); }

        var latest = await LibraryDatabaseMigration.OpenAsync(null, existingV8, (db, upgrading) =>
        {
            check(!upgrading && Directory.GetFiles(Path.Combine(existingV8, "Backups")).Length == 1,
                "reopening upgraded v8 does not create another backup");
            return InitializeLibraryAsync(db);
        }, _ => throw new Exception("Unexpected same-generation snapshot"));
        await latest.CloseAsync();

        using (var future = new SQLiteConnection(existingPath)) future.Execute($"PRAGMA user_version={futureVersion}");
        await ExpectFailureAsync(existingV8, check, "the next unreleased database generation is rejected", future: true);
        using (var future = new SQLiteConnection(existingPath, SQLiteOpenFlags.ReadOnly))
            check(future.ExecuteScalar<int>("PRAGMA user_version") == futureVersion && future.ExecuteScalar<int>("SELECT COUNT(*) FROM PlaybackStartHistory") == 1,
                "rejecting a future generation leaves the newer source untouched");

        static async Task SeedLibraryAsync(string directory, int version)
        {
            var db = new SQLiteAsyncConnection(Path.Combine(directory, LibraryDatabaseMigration.ActiveFile));
            try
            {
                await InitializeLibraryAsync(db);
                var song = new Music { Title = "Preserved song", Path = "preserved.flac" };
                await db.InsertAsync(song);
                await db.InsertAsync(new PlayListMusic { PlayListId = 1, MusicId = song.Id, Order = 17 });
                await db.InsertAsync(new MusicLyrics { MusicId = song.Id, Lyrics = "[00:01.000]Preserved lyrics" });
                await new SongVersionStore(db).InitializeAsync();
                await db.ExecuteAsync("DROP TABLE AutomaticLyrics");
                await db.ExecuteAsync($"PRAGMA user_version={version}");
            }
            finally { await db.CloseAsync(); }
        }

        static async Task InitializeLibraryAsync(SQLiteAsyncConnection db)
        {
            await db.CreateTableAsync<Music>();
            await db.CreateTableAsync<PlayListMusic>();
            await db.CreateTableAsync<MusicLyrics>();
            await new SongVersionStore(db).InitializeAsync();
            await new LyricsRepository(db, new LyricsParser()).InitializeAsync();
        }
    }

    private static async Task CheckCueUpgradeAsync(string root, Action<bool, string> check)
    {
        string directory = Directory.CreateDirectory(Path.Combine(root, "cue-v4")).FullName;
        string active = Path.Combine(directory, LibraryDatabaseMigration.ActiveFile);
        using (var v4 = new SQLiteConnection(active))
        {
            v4.Execute("CREATE TABLE Music(Id INTEGER PRIMARY KEY,Path TEXT,SourceId INTEGER,SongId INTEGER)");
            v4.Execute("INSERT INTO Music VALUES(17,'X:/offline/local.flac',0,61),(18,'remote.flac',4,62)");
            v4.Execute("PRAGMA user_version=4");
        }
        string backup = "";
        try
        {
            await LibraryDatabaseMigration.OpenAsync(null, directory, async (db, _) =>
            {
                await CreateCueSchemaAsync(db);
                throw new InvalidOperationException("Interrupted CUE upgrade");
            }, path => backup = path);
            throw new Exception("Expected interrupted CUE upgrade");
        }
        catch (InvalidOperationException ex) when (ex.Message == "Interrupted CUE upgrade") { }
        string restoredPath = Path.Combine(directory, "independent-v4.db");
        File.Copy(backup, restoredPath);
        using (var restored = new SQLiteConnection(restoredPath, SQLiteOpenFlags.ReadOnly))
            check(restored.ExecuteScalar<int>("PRAGMA user_version") == 4 &&
                restored.ExecuteScalar<int>("SELECT COUNT(*) FROM Music WHERE Id IN (17,18)") == 2 &&
                restored.ExecuteScalar<int>("SELECT COUNT(*) FROM sqlite_master WHERE name='CueSheet'") == 0,
                "the isolated v4 backup independently restores original local and remote identities");
        var migrated = await LibraryDatabaseMigration.OpenAsync(null, directory, async (db, upgrading) =>
        {
            check(upgrading && await db.ExecuteScalarAsync<int>("PRAGMA user_version") == 4, "interrupted CUE upgrade leaves the global version uncommitted");
            await CreateCueSchemaAsync(db);
        }, path => check(path == backup, "CUE migration reuses the original v4 backup"));
        var rows = await migrated.QueryAsync<Music>("SELECT * FROM Music ORDER BY Id");
        check(rows.Count == 2 && rows[0].Id == 17 && rows[0].SongId == 61 && rows[1].Id == 18 && rows[1].SourceId == 4 &&
            rows.All(row => !row.IsCueTrack && !row.IsCueContainer) &&
            await migrated.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM sqlite_master WHERE name='IX_Music_CurrentCueTrack' AND sql LIKE '%WHERE CueMappingActive=1%'") == 1,
            "v4 upgrades without mounting the source and preserves old rows with active-only track uniqueness");
        await migrated.CloseAsync();
        var reopened = await LibraryDatabaseMigration.OpenAsync(null, directory, async (db, upgrading) =>
        {
            check(!upgrading, "same-generation CUE schema reopens without a backup");
            await CreateCueSchemaAsync(db);
        }, _ => throw new Exception("Unexpected v5 backup"));
        await reopened.CloseAsync();

        static async Task CreateCueSchemaAsync(SQLiteAsyncConnection database)
        {
            await database.CreateTableAsync<Music>();
            await CueLibrarySchema.InitializeAsync(database);
            await CueMetadataOverrides.EnsureSchemaAsync(database);
        }
    }

    private static async Task CheckSameLyricsMergeRebindsTranslationsAsync(string root, Action<bool, string> check)
    {
        string directory = Directory.CreateDirectory(Path.Combine(root, "same-lyrics-merge")).FullName;
        var db = await LibraryDatabaseMigration.OpenAsync(null, directory, async (conn, _) =>
        {
            await conn.CreateTableAsync<Music>();
            await conn.CreateTableAsync<SongRecord>();
            await conn.CreateTableAsync<SongLyricsRecord>();
            await conn.CreateTableAsync<VersionLyricsOverrideRecord>();
            await conn.CreateTableAsync<PlayListMusic>();
            await conn.CreateTableAsync<SongVersionOperationRecord>();
            await conn.CreateTableAsync<SongVersionSchemaRecord>();
            await conn.CreateTableAsync<SongAutoLinkRecord>();
            await conn.CreateTableAsync<SongAutoLinkDirtyRecord>();
            await conn.CreateTableAsync<SongAutoLinkPendingRecord>();
        }, _ => { });
        try
        {
            await db.ExecuteAsync("INSERT INTO Song(Id,Title,Artist,Album,Revision,LyricsSourceMusicId) VALUES(10,'Same','Art','Alb',1,101),(20,'Same','Art','Alb',1,201)");
            await db.ExecuteAsync("INSERT INTO Music(Id,SongId,Title,Author,Album,Path,SourceId,IsDetached,IsMissing,IsCueContainer) VALUES(101,10,'Same','Art','Alb','C:\\m\\a.flac',0,0,0,0),(201,20,'Same','Art','Alb','C:\\m\\b.flac',0,0,0,0)");
            await db.ExecuteAsync("INSERT INTO SongLyrics(SongId,Lyrics,LyricsFormat,SourceKind,SourceKey,Revision,Diagnostic) VALUES(10,'[00:01.000]Shared',1,'User','',1,''),(20,'[00:01.000]Shared',1,'User','',1,'')");
            string oldKey = LyricsDocumentPolicy.ComputeOriginalBindingKey("database", "song", 20, "src", "loc", "orig");
            await db.ExecuteAsync("""
                INSERT INTO LyricsTranslation(
                    MusicId,LanguageKey,OriginalBindingKey,OriginalSource,OriginalOwnerKind,OriginalOwnerId,
                    OriginalRevision,OriginalHash,SourceHash,LocatorHash,TranslationLrc,StorageKind,
                    TranslationPathHash,TranslationFileHash,Provenance,Override,Suppressed,Revision)
                VALUES(201,'简体中文',?,'database','song',20,1,'orig','src','loc','[00:01.000]译文T\n','database',NULL,NULL,'Automation',0,0,1)
                """, oldKey);
            var parser = new LyricsParser();
            var lyrics = new LyricsRepository(db, parser);
            await lyrics.InitializeAsync();
            var store = new SongVersionStore(db);
            await store.InitializeAsync();
            var preview = await store.PreviewMergeAsync(101, 201, lyrics);
            await store.MergeAsync(preview, 10, collapseDuplicates: false);
            string expectedKey = LyricsDocumentPolicy.ComputeOriginalBindingKey("database", "song", 10, "src", "loc", "orig");
            check(await db.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM LyricsTranslation WHERE MusicId=201 AND OriginalBindingKey=? AND OriginalOwnerKind='song' AND OriginalOwnerId=10", expectedKey) == 1 &&
                await db.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM LyricsTranslation WHERE OriginalBindingKey=?", oldKey) == 0,
                "manual merge of songs with identical original lyrics rebinds non-target song translations to target SongId");
        }
        finally { await db.CloseAsync(); }
    }

    private static void CheckTranslationRebindHelper(string root, Action<bool, string> check)
    {
        string dbPath = Path.Combine(root, "rebind-helper.db");
        using var conn = new SQLiteConnection(dbPath);
        conn.Execute("""
            CREATE TABLE LyricsTranslation (
                MusicId INTEGER NOT NULL,
                LanguageKey TEXT NOT NULL,
                OriginalBindingKey TEXT NOT NULL,
                OriginalSource TEXT NOT NULL,
                OriginalOwnerKind TEXT NOT NULL,
                OriginalOwnerId INTEGER NOT NULL,
                OriginalRevision INTEGER NOT NULL,
                OriginalHash TEXT NOT NULL,
                SourceHash TEXT NOT NULL,
                LocatorHash TEXT NOT NULL,
                TranslationLrc TEXT,
                StorageKind TEXT NOT NULL DEFAULT 'database',
                TranslationPathHash TEXT,
                TranslationFileHash TEXT,
                Provenance TEXT NOT NULL,
                Override INTEGER NOT NULL DEFAULT 0,
                Suppressed INTEGER NOT NULL DEFAULT 0,
                Revision INTEGER NOT NULL DEFAULT 1,
                PRIMARY KEY (MusicId, LanguageKey, OriginalBindingKey)
            )
            """);
        string oldKey = LyricsDocumentPolicy.ComputeOriginalBindingKey("database", "song", 10, "src", "loc", "orig");
        conn.Execute("""
            INSERT INTO LyricsTranslation(
                MusicId,LanguageKey,OriginalBindingKey,OriginalSource,OriginalOwnerKind,OriginalOwnerId,
                OriginalRevision,OriginalHash,SourceHash,LocatorHash,TranslationLrc,StorageKind,
                TranslationPathHash,TranslationFileHash,Provenance,Override,Suppressed,Revision)
            VALUES(1,'简体中文',?,'database','song',10,1,'orig','src','loc','[00:01.000]译文','database',NULL,NULL,'Automation',0,0,1)
            """, oldKey);
        LyricsTranslationRebind.RebindOwner(conn.Handle, 1, "song", 10, "version", 1, 2);
        string expectedKey = LyricsDocumentPolicy.ComputeOriginalBindingKey("database", "version", 1, "src", "loc", "orig");
        int oldCount = conn.ExecuteScalar<int>("SELECT COUNT(*) FROM LyricsTranslation WHERE OriginalBindingKey=?", oldKey);
        int newCount = conn.ExecuteScalar<int>("SELECT COUNT(*) FROM LyricsTranslation WHERE OriginalBindingKey=? AND OriginalOwnerKind='version' AND OriginalOwnerId=1 AND OriginalRevision=2 AND Revision=2", expectedKey);
        check(oldCount == 0 && newCount == 1, "shared LyricsTranslationRebind rebinds owner and binding key cleanly");

        // H7: INSERT failure must throw and roll back the outer transaction rather than committing an orphan DELETE.
        conn.Execute("CREATE TRIGGER reject_rebind_insert BEFORE INSERT ON LyricsTranslation BEGIN SELECT RAISE(ABORT, 'blocked'); END");
        bool threw = false;
        try
        {
            conn.RunInTransaction(() =>
                LyricsTranslationRebind.RebindOwner(conn.Handle, 1, "version", 1, "song", 99, 3));
        }
        catch (InvalidDataException) { threw = true; }
        check(threw && conn.ExecuteScalar<int>("SELECT COUNT(*) FROM LyricsTranslation WHERE OriginalBindingKey=?", expectedKey) == 1,
            "LyricsTranslationRebind rolls back delete when insert fails");
    }

    private static async Task ExpectFailureAsync(string directory, Action<bool, string> check, string message, bool future = false)
    {
        try
        {
            await LibraryDatabaseMigration.OpenAsync(null, directory, (_, _) => throw new Exception("Migration must not run"), _ => { });
        }
        catch (Exception ex) when (future ? ex is InvalidDataException : ex is IOException)
        {
            check(true, message);
            return;
        }
        throw new Exception(message);
    }
}
