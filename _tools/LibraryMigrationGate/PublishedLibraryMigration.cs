using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Loader;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using SQLite;

const int oldVersion = 19;
const int musicId = 141, songId = 241, playlistId = 341, entryId = 441, orphanEntry = 442, playId = 541;
const string injectedFailure = "published fixture interrupted during storage migration";
const string storedLyrics = "[00:02.00]Published fixture lyrics";
const string oldLyric = "Legacy text from the old Music row";
const string activeName = "MusicDatabase.song-v1.db";
const string legacyName = "MusicDatabase.db";
const string archiveName = "LegacyMusicLyricsArchive";
const string checkpointName = "LibraryMigrationCheckpoint";
if (args.Length is not (2 or 3) || !int.TryParse(args[1], out int currentVersion) || currentVersion <= oldVersion)
    throw new ArgumentException("Supply the new fixture directory and production schema generation.");

var directory = AppContext.BaseDirectory;
RequireLocal(typeof(object).Assembly.Location, "System.Private.CoreLib.dll");
RequireLocal(typeof(SQLiteConnection).Assembly.Location, "SQLite-net.dll");
foreach (string module in new[] { "coreclr.dll", "hostpolicy.dll" })
{
    var path = new StringBuilder(4096);
    Check(Native.GetModuleFileName(Native.GetModuleHandle(module), path, path.Capacity) != 0, "resolve " + module);
    RequireLocal(path.ToString(), module);
}
Check(AppContext.TryGetSwitch("System.Text.Json.JsonSerializer.IsReflectionEnabledByDefault", out bool reflection) && !reflection,
    "trimmed product runtime configuration");
Assembly app = AssemblyLoadContext.Default.LoadFromAssemblyPath(Path.Combine(directory, "Sincerus.dll"));
RequireLocal(app.Location, "Sincerus.dll");

const BindingFlags internalStatic = BindingFlags.Static | BindingFlags.NonPublic;
const BindingFlags internalInstance = BindingFlags.Instance | BindingFlags.NonPublic;
Type migration = app.GetType("WinUIMusicPlayer.Services.LibraryDatabaseMigration", throwOnError: true)!;
Type serviceType = app.GetType("WinUIMusicPlayer.Services.MusicDatabaseService", throwOnError: true)!;
Type parserType = app.GetType("WinUIMusicPlayer.Services.Lyrics.LyricsParser", throwOnError: true)!;
MethodInfo? entryPoint = null;
foreach (var method in migration.GetMethods(internalStatic))
{
    if (method.Name == "OpenAsync" && method.GetParameters()[2].ParameterType == typeof(Action<string>))
    {
        entryPoint = method;
        break;
    }
}
var open = entryPoint ?? throw new InvalidOperationException("The production migration entry point was not present.");
var initialize = serviceType.GetMethod("InitializeSchemaAsync", internalInstance)!;
// The normal top-level service initialization chooses the user's paths and starts UI services.
// Only the real schema callback is needed here. Its analysis cache attachment is lazy.
object service = RuntimeHelpers.GetUninitializedObject(serviceType);
serviceType.GetField("_lyricsParser", internalInstance)!.SetValue(service, Activator.CreateInstance(parserType));
Delegate schema = initialize.CreateDelegate(open.GetParameters()[3].ParameterType, service);

string root = Path.GetFullPath(args[0]);
if (args.Length == 3)
{
    if (args[2] != "--player" || !File.Exists(Path.Combine(root, "preferred", activeName)))
        throw new ArgumentException("Expected the generated active library.");
    // Run the actual trimmed session and schema callback without activating the user's WinUI instance.
    Type sessionType = app.GetType("WinUIMusicPlayer.Services.PlayerLibrarySession", throwOnError: true)!;
    Type locationType = app.GetType("WinUIMusicPlayer.Services.LibraryLocation", throwOnError: true)!;
    object session = Activator.CreateInstance(sessionType, nonPublic: true)!;
    object location = Activator.CreateInstance(locationType, new object[] { Path.Combine(root, "preferred"), Path.Combine(root, "fallback") })!;
    Action<Exception> warning = ex => throw ex;
    Action<string> unexpectedBackup = _ => throw new InvalidOperationException("Unexpected backup");
    var opening = (Task<SQLiteAsyncConnection>)sessionType.GetMethod("OpenAsync", internalInstance)!.Invoke(session,
        new object?[] { location, schema, unexpectedBackup, warning, warning, System.Threading.CancellationToken.None, null })!;
    var connection = opening.GetAwaiter().GetResult();
    CheckVersionAndHealth(connection.GetConnection(), currentVersion);
    Console.WriteLine("PLAYER_READY");
    Native.WaitForRelease(root, "close");
    var closing = (Task)sessionType.GetMethod("CloseAsync", internalInstance)!.Invoke(session, new object[] { true })!;
    closing.GetAwaiter().GetResult();
    Console.WriteLine("PLAYER_CLOSED");
    Native.WaitForRelease(root, "exit");
    return;
}
Check(!Directory.Exists(root) && !File.Exists(root), "fixture directory is fresh");
string preferred = Directory.CreateDirectory(Path.Combine(root, "preferred")).FullName;
string local = Directory.CreateDirectory(Path.Combine(root, "fallback")).FullName;
string seed = Directory.CreateDirectory(Path.Combine(root, "seed")).FullName;
string seedPath = Path.Combine(seed, activeName);
string oldPath = Path.Combine(preferred, legacyName);
string activePath = Path.Combine(preferred, activeName);
string trackPath = Path.Combine(root, "fixture.flac");

var fresh = OpenLibrary(seed, local, path => throw new InvalidOperationException("Unexpected backup for fresh library " + path));
fresh.CloseAsync().GetAwaiter().GetResult();
using (var source = new SQLiteConnection(seedPath))
{
    Check(ReadVersion(source) == currentVersion, "new product library uses the declared generation");
    source.Execute("""
        INSERT INTO Music(Id,Title,Author,Album,Path,SourceId,SongId,MetadataRevision,IsMissing,IsDetached,IsCueContainer)
        VALUES(?, 'Published fixture title', 'Published fixture artist', 'Published fixture album', ?, 0, ?, 7, 0, 0, 0)
        """, musicId, trackPath, songId);
    source.Execute("""
        INSERT INTO Song(Id,Title,Artist,Album,Revision,PreferredMusicId,LyricsSourceMusicId)
        VALUES(?, 'Published fixture title', 'Published fixture artist', 'Published fixture album', 3, ?, ?)
        """, songId, musicId, musicId);
    source.Execute("INSERT INTO PlayList(Id,Name,SortOrder) VALUES(?,'Published fixture playlist',4)", playlistId);
    source.Execute("INSERT INTO PlayListMusic(Id,PlayListId,MusicId,SongId,[Order]) VALUES(?,?,?,?,?)",
        entryId, playlistId, musicId, songId, 9);
    source.Execute("INSERT INTO PlayListMusic(Id,PlayListId,MusicId,SongId,[Order]) VALUES(?,?,9999,0,10)", orphanEntry, playlistId);
    source.Execute("INSERT INTO PlaybackHistory(Id,MusicId,SongIdAtPlay,Title,DurationPlayedMs) VALUES(?,?,0,'Prior title',9876)", playId, musicId);
    source.Execute("INSERT INTO MusicLyrics(MusicId,Lyrics) VALUES(?,?)", musicId, storedLyrics);
    source.Execute("INSERT INTO WebDavSource(Id,Kind,Name,Enabled) VALUES(1,1,'Published fixture sync',1)");
    source.Execute("""
        INSERT INTO RemoteSyncSource(SourceId,AccountKey,FavoritesEnabled,PlaylistsEnabled,PlaybackEnabled,Revision,LastSuccessUnixMs,PlaybackRevision)
        VALUES(1,'jellyfin:fixture',1,1,1,5,123,5)
        """);
    source.Execute("ALTER TABLE RemoteSyncSource DROP COLUMN SyncMode");
    source.Execute("ALTER TABLE RemoteSyncPlaylistBinding DROP COLUMN DeleteSnapshot");
    foreach (string column in new[] { "DeleteSourceId", "DeleteSourceRevision", "DeleteAutoRevision", "DeleteRemoteSnapshot" })
        source.Execute($"ALTER TABLE RemoteSyncPlaylistBinding DROP COLUMN {column}");
    source.Execute("""
        INSERT INTO RemoteSyncPlaylistBinding(AccountKey,LocalId,RemoteGuid,DeleteRequested,DeleteRevision)
        VALUES('1/jellyfin:fixture',?,'historical-delete',1,8)
        """, playlistId);
    source.Execute("ALTER TABLE Music ADD COLUMN Lyrics TEXT");
    source.Execute("UPDATE Music SET Lyrics=? WHERE Id=?", oldLyric, musicId);
    source.Execute("CREATE INDEX Music_SongId ON Music(SongId)");
    foreach (string name in source.QueryScalars<string>("SELECT name FROM sqlite_master WHERE type='trigger' AND (name GLOB 'Automation*' OR name GLOB 'LyricsGuard_*')").ToArray())
        source.Execute($"DROP TRIGGER [{name}]");
    RemoveJobSchema(source);
    foreach (string table in new[] { "AutomationLibrary", "AutomationBatch", "AutomationItem", "AutomationChange",
        "AutomationFieldState", "LyricsTranslation", "LyricsMutationState", "LyricsMigrationConflict", "AutomationReceipt", "AutomationUsage",
        "AutomationFavoriteOwner", "AutomationFavoriteIntent", "AutomationFavoriteScope",
        "AutomationApproval", "AutomationGroupMutation", "AutomationGroupOperation", "AutomationFileOperation" })
        source.Execute($"DROP TABLE [{table}]");
    source.Execute($"PRAGMA main.user_version={oldVersion}");
    source.Execute($"""
        CREATE TRIGGER InterruptPublishedMigration BEFORE UPDATE OF Lyrics ON Music
        BEGIN
          SELECT RAISE(ABORT, '{injectedFailure}');
        END
        """);
}
File.Move(seedPath, oldPath);
string oldHash = Hash(oldPath);
using (var db = new SQLiteConnection(oldPath, SQLiteOpenFlags.ReadOnly))
{
    Report("legacy source", db);
    CheckVersionAndHealth(db, oldVersion);
    CheckIdentity(db, historicalSongId: 0);
}

string? backup = null;
try
{
    var unexpectedlyOpen = OpenLibrary(preferred, local, path => backup = path);
    unexpectedlyOpen.CloseAsync().GetAwaiter().GetResult();
    throw new InvalidOperationException("The fixture failed to interrupt production migration.");
}
catch (SQLiteException error) when (error.Message.Contains(injectedFailure, StringComparison.Ordinal)) { }
string snapshot = backup ?? throw new InvalidOperationException("Migration did not report a verified backup.");
Check(Path.GetDirectoryName(snapshot) == Path.Combine(preferred, "Backups"), "backup belongs to the isolated destination");
Check(Path.GetFileName(snapshot).StartsWith($"MusicDatabase.v{oldVersion}-to-v{currentVersion}.", StringComparison.Ordinal),
    "backup filename names the source and target generations");

using (var failed = new SQLiteConnection(activePath, SQLiteOpenFlags.ReadWrite))
{
    Report("failed active destination", failed);
    CheckVersionAndHealth(failed, oldVersion);
    CheckIdentity(failed, historicalSongId: songId);
    Check(failed.ExecuteScalar<int>("SELECT count(*) FROM sqlite_master WHERE name=?", archiveName) == 0 &&
        failed.ExecuteScalar<int>("SELECT count(*) FROM sqlite_master WHERE name='Music_SongId'") == 1 &&
        failed.ExecuteScalar<int>($"SELECT count(*) FROM {checkpointName} WHERE TargetVersion=?", currentVersion) == 1,
        "storage changes rolled back while the pre-migration checkpoint was retained");
    failed.Execute("DROP TRIGGER InterruptPublishedMigration");
}

string? automationIdentity = null;
string backupHash = Hash(snapshot);
string recoveryDirectory = Directory.CreateDirectory(Path.Combine(root, "independent-restore")).FullName;
string recovery = Path.Combine(recoveryDirectory, "restored.db");
File.Copy(snapshot, recovery);
using (var restored = new SQLiteConnection(recovery, SQLiteOpenFlags.ReadOnly))
{
    Report("independent backup restore", restored);
    CheckVersionAndHealth(restored, oldVersion);
    CheckIdentity(restored, historicalSongId: 0);
    Check(restored.ExecuteScalar<int>("SELECT count(*) FROM sqlite_master WHERE name GLOB 'Automation*' OR name GLOB 'SmartPlaylistRule*'") == 0,
        "backup predates v23-v32 automation objects");
    Check(restored.ExecuteScalar<string>("SELECT Lyrics FROM Music WHERE Id=?", musicId) == oldLyric &&
        restored.ExecuteScalar<int>("SELECT count(*) FROM PlayListMusic WHERE Id=?", orphanEntry) == 1 &&
        restored.ExecuteScalar<int>("SELECT count(*) FROM sqlite_master WHERE name=?", checkpointName) == 0 &&
        restored.ExecuteScalar<int>("SELECT DeleteRequested FROM RemoteSyncPlaylistBinding WHERE LocalId=?", playlistId) == 1 &&
        restored.ExecuteScalar<int>("SELECT count(*) FROM pragma_table_info('RemoteSyncPlaylistBinding') WHERE name='DeleteSourceId'") == 0,
        "standalone backup contains pre-upgrade lyrics and playlist entries");
}
Console.WriteLine($"Verified backup {snapshot} | version={oldVersion} | bytes={new FileInfo(snapshot).Length} | SHA256={backupHash}");

string? retryBackup = null;
var upgraded = OpenLibrary(preferred, local, path => retryBackup = path);
try
{
    var db = upgraded.GetConnection();
    Report("migrated active destination", db);
    Check(retryBackup == snapshot, "retry reported the same verified backup");
    Check(Path.GetFullPath(db.DatabasePath) == activePath, "product opened the expected active database");
    CheckVersionAndHealth(db, currentVersion);
    string identity = db.ExecuteScalar<string>("SELECT LibraryId || InstanceId FROM AutomationLibrary WHERE Id=1 AND Access=0 AND GrantRevision=0");
    Check(identity.Length == 64 && (automationIdentity is null || identity == automationIdentity), "v23 disabled identity survives reopen");
    automationIdentity = identity;
    Check(db.ExecuteScalar<int>("SELECT count(*) FROM AutomationBatch") == 0 &&
        db.ExecuteScalar<int>("SELECT count(*) FROM sqlite_master WHERE type='trigger' AND name='Automation_composer'") == 1,
        "batch schema and ownership trigger available");
    Check(db.ExecuteScalar<int>("SELECT COUNT(*) FROM AutomationApproval") == 0 &&
        db.ExecuteScalar<int>("SELECT COUNT(*) FROM AutomationFileOperation") == 0 &&
        db.ExecuteScalar<int>("SELECT COUNT(*) FROM AutomationGroupOperation") == 0,
        "v25 approvals, file journal and group history available");
    Check(db.ExecuteScalar<int>("SELECT count(*) FROM sqlite_master WHERE type='index' AND name='IX_Song_MergedInto' AND sql LIKE '%IS NOT NULL%'") == 1 &&
        db.ExecuteScalar<int>("SELECT count(*) FROM sqlite_master WHERE type='trigger' AND name='LyricsGuard_SongLyrics_UPDATE'") == 1 &&
        db.ExecuteScalar<int>("SELECT count(*) FROM sqlite_master WHERE type='trigger' AND name='LyricsGuard_SongLyrics_DELETE'") == 1 &&
        db.ExecuteScalar<int>("SELECT count(*) FROM sqlite_master WHERE type='trigger' AND name='LyricsGuard_VersionOverride_UPDATE'") == 1 &&
        db.ExecuteScalar<int>("SELECT count(*) FROM sqlite_master WHERE type='trigger' AND name='LyricsGuard_Translation_UPDATE'") == 1 &&
        db.ExecuteScalar<int>("SELECT count(*) FROM sqlite_master WHERE type='trigger' AND name GLOB 'AutomationLyrics_*'") == 0 &&
        db.ExecuteScalar<int>("SELECT count(*) FROM sqlite_master WHERE type='trigger' AND name GLOB 'Automation_SongLyrics_*'") == 0,
        "v28 metadata-only lyrics guards replace legacy content-wiping triggers");
    Check(db.ExecuteScalar<int>("SELECT COUNT(*) FROM LyricsTranslation") == 0 &&
        db.ExecuteScalar<int>("SELECT COUNT(*) FROM LyricsMutationState") == 0 &&
        db.ExecuteScalar<int>("SELECT COUNT(*) FROM LyricsMigrationConflict") == 0 &&
        db.ExecuteScalar<int>("SELECT count(*) FROM sqlite_master WHERE type='table' AND name IN ('AutomationLyrics','AutomationTranslation')") == 0 &&
        db.ExecuteScalar<int>("SELECT count(*) FROM sqlite_master WHERE type='index' AND name='IX_LyricsTranslation_FilePath'") == 1 &&
        db.ExecuteScalar<int>("SELECT count(*) FROM sqlite_master WHERE type='index' AND name='IX_LyricsMutationState_Active'") == 1,
        "v28 unified LyricsTranslation/LyricsMutationState schema replaces AutomationLyrics/AutomationTranslation");
    CheckIdentity(db, historicalSongId: songId);
    Check(db.ExecuteScalar<string>($"SELECT Value FROM {archiveName} WHERE SourceTable='Music' AND MusicId=? AND Field='Lyrics'", musicId) == oldLyric &&
        db.ExecuteScalar<int>("SELECT count(*) FROM Music WHERE Id=? AND Lyrics IS NULL", musicId) == 1,
        "distinct old lyrics were archived and removed from the legacy field");
    Check(db.ExecuteScalar<int>("SELECT count(*) FROM PlayListMusic WHERE Id=?", orphanEntry) == 0 &&
        db.ExecuteScalar<int>("SELECT count(*) FROM sqlite_master WHERE name='Music_SongId'") == 0 &&
        db.ExecuteScalar<int>("SELECT count(*) FROM Music INDEXED BY IX_Music_SongId WHERE SongId=?", songId) == 1 &&
        db.ExecuteScalar<int>("SELECT count(*) FROM pragma_table_info('RemoteSyncSource') WHERE name='SyncMode'") == 1 &&
        db.ExecuteScalar<int>("SELECT count(*) FROM pragma_table_info('RemoteSyncPlaylistBinding') WHERE name='DeleteSnapshot'") == 1 &&
        db.ExecuteScalar<int>("SELECT count(*) FROM RemoteSyncSource WHERE SourceId=1 AND FavoritesEnabled=1 AND PlaylistsEnabled=1 AND PlaybackEnabled=1 AND Revision=5 AND SyncMode=0") == 1 &&
        db.ExecuteScalar<int>("""
            SELECT count(*) FROM RemoteSyncPlaylistBinding WHERE LocalId=? AND RemoteGuid='historical-delete'
                AND DeleteRequested=1 AND DeleteSourceId=0 AND DeleteAutoRevision=-1 AND DeleteRemoteSnapshot=''
            """, playlistId) == 1 &&
        db.ExecuteScalar<int>($"SELECT count(*) FROM {checkpointName}") == 0,
        "completed v20 cleanup, v21 sync mode defaults and v22 unapproved legacy deletion");
}
finally { upgraded.CloseAsync().GetAwaiter().GetResult(); }

var same = OpenLibrary(preferred, local, path => throw new InvalidOperationException("Unexpected same-generation backup " + path));
try
{
    var db = same.GetConnection();
    Check(Path.GetFullPath(db.DatabasePath) == activePath, "same-generation reopen used the migrated database");
    CheckVersionAndHealth(db, currentVersion);
    string identity = db.ExecuteScalar<string>("SELECT LibraryId || InstanceId FROM AutomationLibrary WHERE Id=1 AND Access=0 AND GrantRevision=0");
    Check(identity.Length == 64 && (automationIdentity is null || identity == automationIdentity), "v23 disabled identity survives reopen");
    automationIdentity = identity;
    Check(db.ExecuteScalar<int>("SELECT count(*) FROM AutomationBatch") == 0 &&
        db.ExecuteScalar<int>("SELECT count(*) FROM sqlite_master WHERE type='trigger' AND name='Automation_composer'") == 1,
        "batch schema and ownership trigger available");
    Check(db.ExecuteScalar<int>("SELECT COUNT(*) FROM AutomationApproval") == 0 &&
        db.ExecuteScalar<int>("SELECT COUNT(*) FROM AutomationFileOperation") == 0 &&
        db.ExecuteScalar<int>("SELECT COUNT(*) FROM AutomationGroupOperation") == 0,
        "v25 approvals, file journal and group history available");
    Check(db.ExecuteScalar<int>("SELECT count(*) FROM sqlite_master WHERE type='index' AND name='IX_Song_MergedInto' AND sql LIKE '%IS NOT NULL%'") == 1 &&
        db.ExecuteScalar<int>("SELECT count(*) FROM sqlite_master WHERE type='trigger' AND name='LyricsGuard_SongLyrics_UPDATE'") == 1 &&
        db.ExecuteScalar<int>("SELECT count(*) FROM sqlite_master WHERE type='trigger' AND name='LyricsGuard_SongLyrics_DELETE'") == 1 &&
        db.ExecuteScalar<int>("SELECT count(*) FROM sqlite_master WHERE type='trigger' AND name='LyricsGuard_VersionOverride_UPDATE'") == 1 &&
        db.ExecuteScalar<int>("SELECT count(*) FROM sqlite_master WHERE type='trigger' AND name='LyricsGuard_Translation_UPDATE'") == 1 &&
        db.ExecuteScalar<int>("SELECT count(*) FROM sqlite_master WHERE type='trigger' AND name GLOB 'AutomationLyrics_*'") == 0 &&
        db.ExecuteScalar<int>("SELECT count(*) FROM sqlite_master WHERE type='trigger' AND name GLOB 'Automation_SongLyrics_*'") == 0,
        "v28 metadata-only lyrics guards replace legacy content-wiping triggers");
    Check(db.ExecuteScalar<int>("SELECT COUNT(*) FROM LyricsTranslation") == 0 &&
        db.ExecuteScalar<int>("SELECT COUNT(*) FROM LyricsMutationState") == 0 &&
        db.ExecuteScalar<int>("SELECT COUNT(*) FROM LyricsMigrationConflict") == 0 &&
        db.ExecuteScalar<int>("SELECT count(*) FROM sqlite_master WHERE type='table' AND name IN ('AutomationLyrics','AutomationTranslation')") == 0 &&
        db.ExecuteScalar<int>("SELECT count(*) FROM sqlite_master WHERE type='index' AND name='IX_LyricsTranslation_FilePath'") == 1 &&
        db.ExecuteScalar<int>("SELECT count(*) FROM sqlite_master WHERE type='index' AND name='IX_LyricsMutationState_Active'") == 1,
        "v28 unified LyricsTranslation/LyricsMutationState schema replaces AutomationLyrics/AutomationTranslation");
    CheckIdentity(db, historicalSongId: songId);
}
finally { same.CloseAsync().GetAwaiter().GetResult(); }
var backups = new DirectoryInfo(Path.Combine(preferred, "Backups")).EnumerateFiles("*.db").ToArray();
Check(backups.Length == 1 && backups[0].FullName == snapshot && Hash(snapshot) == backupHash &&
    Hash(oldPath) == oldHash && !new DirectoryInfo(local).EnumerateFiles("*").Any(),
    "same generation creates no backup; legacy source and verified backup remain intact with no fallback write");

// Additional CLI read fixtures derive from the same closed, production-initialized database.
CreateProbeCase("clean-wal", "PRAGMA journal_mode=WAL");
CreateProbeCase("shared", "INSERT OR REPLACE INTO SongLyrics(SongId,Lyrics,Revision,SourceKind,SourceKey) VALUES(241,'fixture',5,'User','')");
CreateProbeCase("automatic", "INSERT OR REPLACE INTO SongLyrics(SongId,Lyrics,Revision,SourceKind,SourceKey) VALUES(241,'fixture',6,'RemoteSidecar','remote://fixture')");
CreateProbeCase("version", "INSERT OR REPLACE INTO VersionLyricsOverride(MusicId,Lyrics,Revision,SourceKind,SourceKey) VALUES(141,'fixture',9,'VersionOverride','')");
CreateProbeCase("newer", $"PRAGMA main.user_version={currentVersion + 1}");
CreateProbeCase("incomplete", $"PRAGMA main.user_version={oldVersion}",
    $"INSERT INTO LibraryMigrationCheckpoint(TargetVersion,Sha256) VALUES({currentVersion},'incomplete')");

// H1: Verify Release-trimmed Sincerus.dll deserializes non-empty v27 AutomationLyrics/AutomationTranslation rows.
string v27Dir = Directory.CreateDirectory(Path.Combine(root, "v27-trimmed")).FullName;
string v27Path = Path.Combine(v27Dir, activeName);
string v27Track = Path.Combine(v27Dir, "trimmed-track.flac");
string v27TrackHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(v27Track)));
var v27Db = OpenLibrary(v27Dir, local, _ => { });
v27Db.CloseAsync().GetAwaiter().GetResult();
using (var seed27 = new SQLiteConnection(v27Path, SQLiteOpenFlags.ReadWrite))
{
    seed27.Execute("INSERT INTO Music(Id,Title,Author,Album,Path,SourceId,SongId,MetadataRevision,IsMissing,IsDetached,IsCueContainer) VALUES(301,'Trim','Art','Alb',?,0,401,1,0,0,0)", v27Track);
    seed27.Execute("INSERT INTO Song(Id,Title,Artist,Album,Revision,PreferredMusicId,LyricsSourceMusicId) VALUES(401,'Trim','Art','Alb',1,301,301)");
    foreach (string name in seed27.QueryScalars<string>("SELECT name FROM sqlite_master WHERE type='trigger' AND name GLOB 'LyricsGuard_*'").ToArray())
        seed27.Execute($"DROP TRIGGER [{name}]");
    RemoveCollectionSchema(seed27);
    seed27.Execute("DROP TABLE IF EXISTS LyricsTranslation");
    seed27.Execute("DROP TABLE IF EXISTS LyricsMutationState");
    seed27.Execute("DROP TABLE IF EXISTS LyricsMigrationConflict");
    seed27.Execute("CREATE TABLE AutomationLyrics(MusicId INTEGER PRIMARY KEY, Source TEXT NOT NULL, Lyrics TEXT, LyricsFormat INTEGER NOT NULL DEFAULT 0, CurrentChangeId INTEGER, Generation INTEGER NOT NULL DEFAULT 0)");
    seed27.Execute("CREATE TABLE AutomationTranslation(MusicId INTEGER NOT NULL, LanguageKey TEXT NOT NULL, Source TEXT NOT NULL, TranslationLrc TEXT, CurrentChangeId INTEGER, Generation INTEGER NOT NULL DEFAULT 0, PRIMARY KEY(MusicId, LanguageKey))");
    seed27.Execute("INSERT INTO AutomationLyrics VALUES(301,?,'[00:01.000]Trimmed v27 original',1,50,1)",
        $"{{\"storage\":\"database\",\"pathHash\":\"{v27TrackHash}\",\"instrumental\":false}}");
    seed27.Execute("INSERT INTO AutomationTranslation VALUES(301,'zh-CN',?,'[00:01.000]剪裁译文\n',51,1)",
        "{\"language\":\"简体中文\",\"source\":\"automation\",\"ownerKind\":\"version\",\"ownerId\":301,\"revision\":1,\"originalHash\":\"OH301\",\"sourceHash\":\"SH301\",\"sourceOrder\":\"file,database,online\",\"locatorHash\":\"LH301\",\"storage\":\"database\",\"override\":false}");
    seed27.Execute("PRAGMA main.user_version=27");
}
string? v27Backup = null;
var v27Upgraded = OpenLibrary(v27Dir, local, path => v27Backup = path);
try
{
    var db27 = v27Upgraded.GetConnection();
    Check(v27Backup != null, "v27 trimmed upgrade created verified backup");
    CheckVersionAndHealth(db27, currentVersion);
    Check(db27.ExecuteScalar<string>("SELECT SourceKind FROM VersionLyricsOverride WHERE MusicId=301") == "Automation" &&
        db27.ExecuteScalar<string>("SELECT Lyrics FROM VersionLyricsOverride WHERE MusicId=301") == "[00:01.000]Trimmed v27 original" &&
        db27.ExecuteScalar<int>("SELECT COUNT(*) FROM LyricsTranslation WHERE MusicId=301 AND LanguageKey='简体中文' AND TranslationLrc LIKE '%剪裁译文%'") == 1 &&
        db27.ExecuteScalar<int>("SELECT COUNT(*) FROM LyricsMigrationConflict") == 0,
        "Release-trimmed DLL preserved non-empty v27 AutomationLyrics and AutomationTranslation rows");
}
finally { v27Upgraded.CloseAsync().GetAwaiter().GetResult(); }
// 已有 v28 仍保留旧批次回执和库身份。模拟升级在写入 user_version 前中断。
string v28Dir = Directory.CreateDirectory(Path.Combine(root, "v28-collections")).FullName;
string v28Path = Path.Combine(v28Dir, activeName);
OpenLibrary(v28Dir, local, _ => { }).CloseAsync().GetAwaiter().GetResult();
using (var seed28 = new SQLiteConnection(v28Path, SQLiteOpenFlags.ReadWrite))
{
    RemoveCollectionSchema(seed28);
    seed28.Execute("INSERT INTO AutomationReceipt(InstanceId,RequestId,Digest,Result,BatchId) VALUES('i','r','d','unchanged','b')");
    seed28.Execute("PRAGMA main.user_version=28");
    // 冲突对象阻断 v29 的索引创建，保留其它迁移表，验证整个升级事务回滚。
    seed28.Execute("CREATE TABLE IX_AutomationReceipt_Expiry (Id INTEGER)");
}
string? v28Backup = null;
try
{
    OpenLibrary(v28Dir, local, path => v28Backup = path).CloseAsync().GetAwaiter().GetResult();
    throw new InvalidOperationException("v29 interruption not exercised");
}
catch (SQLiteException error) when (error.Message.Contains("IX_AutomationReceipt_Expiry", StringComparison.Ordinal)) { }
using (var failed28 = new SQLiteConnection(v28Path, SQLiteOpenFlags.ReadWrite))
{
    CheckVersionAndHealth(failed28, 28);
    Check(failed28.ExecuteScalar<int>("SELECT COUNT(*) FROM pragma_table_info('AutomationReceipt') WHERE name='Command'") == 0,
        "failed v29 DDL rolled back");
    failed28.Execute("DROP TABLE IX_AutomationReceipt_Expiry");
}
string? v28Retry = null;
var upgraded28 = OpenLibrary(v28Dir, local, path => v28Retry = path);
try
{
    var db28 = upgraded28.GetConnection();
    CheckVersionAndHealth(db28, currentVersion);
    Check(v28Backup != null && v28Retry == v28Backup, "v28 backup reused");
    Check(db28.ExecuteScalar<int>("SELECT COUNT(*) FROM AutomationReceipt WHERE Result='unchanged' AND BatchId='b' AND Command IS NULL") == 1 &&
          db28.ExecuteScalar<int>("SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name IN ('AutomationFavoriteOwner','AutomationFavoriteIntent','AutomationFavoriteScope')") == 3, "v29 schema and receipt");
}
finally { upgraded28.CloseAsync().GetAwaiter().GetResult(); }
string copy28 = Path.Combine(root, "v28-restored.db");
File.Copy(v28Backup!, copy28);
using (var restored28 = new SQLiteConnection(copy28, SQLiteOpenFlags.ReadOnly))
{
    CheckVersionAndHealth(restored28, 28);
    Check(restored28.ExecuteScalar<string>("SELECT Result FROM AutomationReceipt WHERE RequestId='r'") == "unchanged", "v28 restored receipt");
}
OpenLibrary(v28Dir, local, _ => throw new InvalidOperationException("Repeated v29 backup")).CloseAsync().GetAwaiter().GetResult();
Console.WriteLine("PASS v28 receipt, DDL rollback, independent backup restore, reuse, v29 reopen");

VerifySchemaUpgrade(29, "AutomationJob", "IX_AutomationJob_Created", RemoveJobSchema);
VerifySchemaUpgrade(31, "AutomationResource", "IX_AutomationResource_Target", RemoveWorkSchema);
VerifySchemaUpgrade(30, "SmartPlaylistRule", "IX_SmartPlaylistRule_Due", RemoveSmartSchema);
VerifyV32SourcePluginUpgrade();
VerifyV33OnDemandUpgrade();
VerifyV34VersionIdentityUpgrade();
VerifyPublishedJintSandbox();

void VerifyPublishedJintSandbox()
{
    // Verify Jint 4 ES Modules + async Promise + JSON source-gen boundary + GC allocation limit under trimmed Release/x64 + Satori GC.
    string pluginRoot = Directory.CreateDirectory(Path.Combine(root, "published-jint-plugins")).FullName;
    string okDir = Directory.CreateDirectory(Path.Combine(pluginRoot, "trimmed.ok")).FullName;
    const string manifest = """
    {
      "schemaVersion": 3,
      "minHostVersion": "1.5.0",
      "id": "trimmed.ok",
      "version": "1.0.0",
      "name": { "default": "Trimmed Probe" },
      "entry": "source.js",
      "catalogMode": "catalog",
      "permissions": { "usesUserBaseUri": true, "allowPrivateNetwork": true }
    }
    """;
    File.WriteAllText(Path.Combine(okDir, "manifest.json"), manifest);
    File.WriteAllText(Path.Combine(okDir, "helper.js"), "export const magic = 777;");
    File.WriteAllText(Path.Combine(okDir, "source.js"), """
        import { magic } from './helper.js';
        export async function probe(ctx) {
          return { ok: true, magic, sha: ctx.crypto.sha256('satori') };
        }
        export function authenticate() { return { state: {} }; }
        export function enumerateCatalog() { return { tracks: [] }; }
        export function resolveStream() { return { url: "/audio" }; }
        export async function memBomb() {
          const arr = [];
          for (let i = 0; i < 40000; i++) arr.push('a'.repeat(2048) + i);
          return { n: arr.length };
        }
    """);

    foreach (string id in new[] { "trimmed.legacy", "trimmed.incomplete" })
    {
        string folder = Directory.CreateDirectory(Path.Combine(pluginRoot, id)).FullName;
        string json = manifest.Replace("trimmed.ok", id);
        if (id == "trimmed.legacy")
            json = json.Replace("\"schemaVersion\": 3", "\"schemaVersion\": 1");
        File.WriteAllText(Path.Combine(folder, "manifest.json"), json);
        File.Copy(Path.Combine(okDir, "helper.js"), Path.Combine(folder, "helper.js"));
        string script = File.ReadAllText(Path.Combine(okDir, "source.js"));
        if (id == "trimmed.incomplete")
            script = script.Replace("export function resolveStream", "function resolveStream");
        File.WriteAllText(Path.Combine(folder, "source.js"), script);
    }

    Type scannerType = app.GetType("WinUIMusicPlayer.Services.SourcePlugins.SourcePluginScanner", throwOnError: true)!;
    Type proxyType = app.GetType("WinUIMusicPlayer.Services.SourcePlugins.HostHttpProxy", throwOnError: true)!;
    Type poolType = app.GetType("WinUIMusicPlayer.Services.SourcePlugins.JintPluginRuntimePool", throwOnError: true)!;
    Type envType = app.GetType("WinUIMusicPlayer.Services.SourcePlugins.PluginInvocationEnvelope", throwOnError: true)!;
    Type ctxType = app.GetType("WinUIMusicPlayer.Services.RemoteSources.SourceConnectionContext", throwOnError: true)!;
    Type srcType = app.GetType("WinUIMusicPlayer.Model.WebDavSource", throwOnError: true)!;
    Assembly logAsm = AssemblyLoadContext.Default.LoadFromAssemblyPath(Path.Combine(directory, "Microsoft.Extensions.Logging.Abstractions.dll"));
    object nullLogger = logAsm.GetType("Microsoft.Extensions.Logging.Abstractions.NullLogger", throwOnError: true)!
        .GetProperty("Instance", BindingFlags.Public | BindingFlags.Static)!.GetValue(null)!;

    // Keep production defaults for all optional scanner dependencies, including directory enumeration.
    ConstructorInfo scannerCtor = scannerType.GetConstructors(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)
        .Single(c => c.GetParameters() is [{ ParameterType: var first }, .. var rest] &&
            first == typeof(Version) && rest.All(p => p.IsOptional));
    object?[] scannerArgs = scannerCtor.GetParameters().Select(p => p.DefaultValue).ToArray();
    scannerArgs[0] = new Version(2, 0, 0, 0);
    object scanner = scannerCtor.Invoke(scannerArgs);
    object scanResult = scannerType.GetMethod("Scan")!.Invoke(scanner, new object?[] { pluginRoot, null, false, System.Threading.CancellationToken.None, null })!;
    var descriptors = (System.Collections.IEnumerable)scanResult.GetType().GetProperty("Descriptors")!.GetValue(scanResult)!;
    string? Status(string id)
    {
        var descriptor = descriptors.Cast<object>().Single(d => (string?)d.GetType().GetProperty("Id")!.GetValue(d) == id);
        return descriptor.GetType().GetProperty("Status")!.GetValue(descriptor)?.ToString();
    }
    Check(Status("trimmed.ok") == "Ready", "Trimmed v3 catalog is ready");
    Check(Status("trimmed.legacy") == "ManifestInvalid", "Reject legacy schema");
    Check(Status("trimmed.incomplete") == "ManifestInvalid", "Reject missing catalog export");
    object payloads = scanResult.GetType().GetProperty("Payloads")!.GetValue(scanResult)!;
    object payload = payloads.GetType().GetProperty("Item")!.GetValue(payloads, new object[] { "trimmed.ok" })!;

    using var proxy = (IDisposable)Activator.CreateInstance(proxyType, nonPublic: true)!;
    using var pool = (IDisposable)Activator.CreateInstance(poolType, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance, null,
        new object?[] { proxy, nullLogger, null, null, null }, null)!;

    object src = Activator.CreateInstance(srcType)!;
    srcType.GetProperty("BaseUri")!.SetValue(src, "http://127.0.0.1:9999/");
    object connCtx = Activator.CreateInstance(ctxType, new object[]
    {
        src,
        new System.Collections.Generic.Dictionary<string, string>(),
        new System.Collections.Generic.Dictionary<string, string>(),
        "dev",
        "en"
    })!;

    Type laneType = app.GetType("WinUIMusicPlayer.Services.SourcePlugins.PluginExecutionLane", throwOnError: true)!;
    object bgLane = Enum.ToObject(laneType, 0);
    object fgLane = Enum.ToObject(laneType, 1);

    MethodInfo invokeRaw = poolType.GetMethod("InvokeRawJsonAsync")!;
    var okTask = (Task<string?>)invokeRaw.Invoke(pool, new object?[]
    {
        payload, "probe", Activator.CreateInstance(envType, nonPublic: true)!, connCtx,
        System.Threading.CancellationToken.None, 500_000, null, 32L * 1024 * 1024, fgLane
    })!;
    string? okJson = okTask.GetAwaiter().GetResult();
    Check(okJson != null && okJson.Contains("\"magic\":777", StringComparison.Ordinal),
        "Trimmed Release/x64 Jint 4 ES module + async Promise execution succeeded: " + okJson);

    // Also prove GC.GetAllocatedBytesForCurrentThread() works under Satori GC to stop memory bombs!
    long beforeAlloc = GC.GetAllocatedBytesForCurrentThread();
    bool caughtMemLimit = false;
    try
    {
        var bombTask = (Task<string?>)invokeRaw.Invoke(pool, new object?[]
        {
            payload, "memBomb", Activator.CreateInstance(envType, nonPublic: true)!, connCtx,
            System.Threading.CancellationToken.None, 500_000, null, 4L * 1024 * 1024, bgLane
        })!;
        bombTask.GetAwaiter().GetResult();
    }
    catch (Exception ex) when (ex.GetType().Name == "WebDavException" && ex.Message == "PluginMemoryLimit")
    {
        caughtMemLimit = true;
    }
    long afterAlloc = GC.GetAllocatedBytesForCurrentThread();
    Check(afterAlloc > beforeAlloc && caughtMemLimit,
        $"Trimmed Release/x64 Satori GC allocation constraint enforced (delta={afterAlloc - beforeAlloc}, caught={caughtMemLimit})");

    // Verify Phase 2 trimmed types & x:Bind ViewModel/Model retention in Release/x64 product.
    foreach (string typeName in new[]
    {
        "WinUIMusicPlayer.Model.PinnedRadioStation",
        "WinUIMusicPlayer.Model.OnlineTrackPayload",
        "WinUIMusicPlayer.Model.SavedOnlineQueueItem",
        "WinUIMusicPlayer.Services.Online.OnlineDiscoveryService",
        "WinUIMusicPlayer.Services.Online.OnlinePlaybackResolver",
        "WinUIMusicPlayer.Services.Online.OnlineTrackProjection",
        "WinUIMusicPlayer.ViewModel.Pages.DiscoverViewModel",
        "WinUIMusicPlayer.ViewModel.Pages.DiscoverItemViewModel",
        "WinUIMusicPlayer.View.DiscoverPage"
    })
    {
        var retainedType = app.GetType(typeName, throwOnError: false);
        Check(retainedType is not null, $"Trimmed Release/x64 retained {typeName}");
        if (typeName == "WinUIMusicPlayer.Model.PinnedRadioStation")
        {
            var props = retainedType!.GetProperties(BindingFlags.Public | BindingFlags.Instance);
            Check(props.Length >= 14 && Array.Exists(props, static p => p.Name == "StationId") &&
                Array.Exists(props, static p => p.Name == "ExtraMetaJson"),
                $"Trimmed Release/x64 retained PinnedRadioStation SQLite properties (count={props.Length})");
        }
    }

    Console.WriteLine($"PASS trimmed Release/x64 + Satori GC Jint 4 sandbox & Phase 2 types retained (allocation limit delta={afterAlloc - beforeAlloc} bytes)");
}

void VerifyV32SourcePluginUpgrade()
{
    string folder = Directory.CreateDirectory(Path.Combine(root, "v32-SourcePlugins")).FullName;
    string path = Path.Combine(folder, activeName);
    OpenLibrary(folder, local, _ => { }).CloseAsync().GetAwaiter().GetResult();
    using (var seed = new SQLiteConnection(path, SQLiteOpenFlags.ReadWrite))
    {
        seed.Execute("DROP INDEX IF EXISTS IX_WebDavSource_ProviderId");
        seed.Execute("INSERT INTO WebDavSource(Id,Kind,Name,Enabled,ProviderId) VALUES(10,1,'Legacy Jellyfin',1,'')");
        seed.Execute("INSERT INTO PlayList(Id,Name,SortOrder,CreationOrigin,OriginProviderId) VALUES(10,'Legacy JF',1,2,'')");
        seed.Execute("PRAGMA main.user_version=32");
        seed.Execute("CREATE TABLE IX_WebDavSource_ProviderId (Id INTEGER)");
    }
    string? backup = null;
    try
    {
        OpenLibrary(folder, local, value => backup = value).CloseAsync().GetAwaiter().GetResult();
        throw new InvalidOperationException("v33 interruption not exercised");
    }
    catch (SQLiteException error) when (error.Message.Contains("IX_WebDavSource_ProviderId", StringComparison.Ordinal)) { }
    using (var failed = new SQLiteConnection(path, SQLiteOpenFlags.ReadWrite))
    {
        CheckVersionAndHealth(failed, 32);
        Check(failed.ExecuteScalar<string>("SELECT ProviderId FROM WebDavSource WHERE Id=10") == "" &&
              failed.ExecuteScalar<string>("SELECT OriginProviderId FROM PlayList WHERE Id=10") == "",
              "failed v33 backfill rolled back");
        failed.Execute("DROP TABLE IX_WebDavSource_ProviderId");
    }
    string? retry = null;
    var upgraded = OpenLibrary(folder, local, value => retry = value);
    try
    {
        var db = upgraded.GetConnection();
        CheckVersionAndHealth(db, currentVersion);
        Check(backup != null && retry == backup, "v32 backup reused");
        Check(db.ExecuteScalar<string>("SELECT ProviderId FROM WebDavSource WHERE Id=10") == "builtin:jellyfin" &&
              db.ExecuteScalar<string>("SELECT OriginProviderId FROM PlayList WHERE Id=10") == "builtin:jellyfin" &&
              db.ExecuteScalar<int>("SELECT COUNT(*) FROM sqlite_master WHERE type='index' AND name='IX_WebDavSource_ProviderId'") == 1,
              "v33 source plugin columns, backfill and index");
    }
    finally { upgraded.CloseAsync().GetAwaiter().GetResult(); }
    string copy = Path.Combine(root, "v32-restored.db");
    File.Copy(backup!, copy);
    using (var restored = new SQLiteConnection(copy, SQLiteOpenFlags.ReadOnly))
    {
        CheckVersionAndHealth(restored, 32);
        Check(restored.ExecuteScalar<string>("SELECT ProviderId FROM WebDavSource WHERE Id=10") == "", "v32 restored backup");
    }
    OpenLibrary(folder, local, _ => throw new InvalidOperationException("Repeated v33 backup")).CloseAsync().GetAwaiter().GetResult();
    Console.WriteLine($"PASS v32 source plugin schema, backfill rollback, independent backup restore, reuse, v{currentVersion} reopen");
}

void VerifyV33OnDemandUpgrade()
{
    string folder = Directory.CreateDirectory(Path.Combine(root, "v33-OnDemandSources")).FullName;
    string path = Path.Combine(folder, activeName);
    OpenLibrary(folder, local, _ => { }).CloseAsync().GetAwaiter().GetResult();
    using (var seed = new SQLiteConnection(path, SQLiteOpenFlags.ReadWrite))
    {
        seed.Execute("DROP INDEX IF EXISTS UX_PinnedRadioStation_SourceStation");
        seed.Execute("DROP TABLE IF EXISTS PinnedRadioStation");
        seed.Execute("ALTER TABLE WebDavSource DROP COLUMN ShowInHome");
        seed.Execute("ALTER TABLE WebDavSource DROP COLUMN IncludeInGlobalSearch");
        seed.Execute("ALTER TABLE WebDavSource DROP COLUMN ResolverPriority");
        seed.Execute("INSERT INTO WebDavSource(Id,Kind,Name,Enabled,ProviderId) VALUES(11,100,'Online Radio',1,'community.radio')");
        seed.Execute("PRAGMA main.user_version=33");
        seed.Execute("CREATE TABLE UX_PinnedRadioStation_SourceStation (Id INTEGER)");
    }
    string? backup = null;
    try
    {
        OpenLibrary(folder, local, value => backup = value).CloseAsync().GetAwaiter().GetResult();
        throw new InvalidOperationException("v34 interruption not exercised");
    }
    catch (SQLiteException error) when (error.Message.Contains("UX_PinnedRadioStation_SourceStation", StringComparison.Ordinal)) { }
    using (var failed = new SQLiteConnection(path, SQLiteOpenFlags.ReadWrite))
    {
        CheckVersionAndHealth(failed, 33);
        Check(failed.ExecuteScalar<int>("SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name='PinnedRadioStation'") == 0,
            "failed v34 PinnedRadioStation DDL rolled back");
        Check(failed.ExecuteScalar<int>("SELECT COUNT(*) FROM WebDavSource WHERE Id=11 AND ShowInHome IS NULL AND IncludeInGlobalSearch IS NULL AND ResolverPriority IS NULL") == 1,
            "failed v34 WebDavSource default backfill rolled back");
        failed.Execute("DROP TABLE UX_PinnedRadioStation_SourceStation");
    }
    string? retry = null;
    var upgraded = OpenLibrary(folder, local, value => retry = value);
    try
    {
        var db = upgraded.GetConnection();
        CheckVersionAndHealth(db, currentVersion);
        Check(backup != null && retry == backup, "v33 backup reused");
        Check(db.ExecuteScalar<int>("SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name='PinnedRadioStation'") == 1 &&
              db.ExecuteScalar<int>("SELECT COUNT(*) FROM sqlite_master WHERE type='index' AND name='UX_PinnedRadioStation_SourceStation'") == 1 &&
              db.ExecuteScalar<int>("SELECT ShowInHome FROM WebDavSource WHERE Id=11") == 1 &&
              db.ExecuteScalar<int>("SELECT IncludeInGlobalSearch FROM WebDavSource WHERE Id=11") == 1 &&
              db.ExecuteScalar<int>("SELECT ResolverPriority FROM WebDavSource WHERE Id=11") == 0,
              "v34 PinnedRadioStation table, index, and WebDavSource routing columns");
    }
    finally { upgraded.CloseAsync().GetAwaiter().GetResult(); }
    string copy = Path.Combine(root, "v33-restored.db");
    File.Copy(backup!, copy);
    using (var restored = new SQLiteConnection(copy, SQLiteOpenFlags.ReadOnly))
    {
        CheckVersionAndHealth(restored, 33);
        Check(restored.ExecuteScalar<int>("SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name='PinnedRadioStation'") == 0,
            "v33 restored backup predates PinnedRadioStation");
    }
    OpenLibrary(folder, local, _ => throw new InvalidOperationException("Repeated v34 backup")).CloseAsync().GetAwaiter().GetResult();
    Console.WriteLine($"PASS v33 on-demand schema, DDL rollback, independent backup restore, reuse, v{currentVersion} reopen");
}

void VerifyV34VersionIdentityUpgrade()
{
    string folder = Directory.CreateDirectory(Path.Combine(root, "v34-Versions")).FullName;
    string path = Path.Combine(folder, activeName);
    OpenLibrary(folder, local, _ => { }).CloseAsync().GetAwaiter().GetResult();
    using (var seed = new SQLiteConnection(path, SQLiteOpenFlags.ReadWrite))
    {
        seed.Execute("DROP INDEX IX_Music_Isrc");
        seed.Execute("ALTER TABLE Music DROP COLUMN Isrc");
        seed.Execute("ALTER TABLE Music DROP COLUMN IsRetired");
        seed.Execute("INSERT INTO Song(Id,Title,Artist,Album,Revision,PreferredMusicId,IsFavorite) VALUES(81,'kept','artist','album',3,82,1)");
        seed.Execute("INSERT INTO Music(Id,Path,Title,Author,Album,SongId,IsMissing,IsDetached,SourceId,IsCueContainer) " +
            "VALUES(82,'kept.flac','kept','artist','album',81,1,0,0,0)");
        seed.Execute("PRAGMA main.user_version=34");
        seed.Execute("CREATE TABLE IX_Music_Isrc (Id INTEGER)");
    }
    string? backup = null;
    try
    {
        OpenLibrary(folder, local, value => backup = value).CloseAsync().GetAwaiter().GetResult();
        throw new InvalidOperationException("v35 interruption not exercised");
    }
    catch (SQLiteException error) when (error.Message.Contains("IX_Music_Isrc", StringComparison.Ordinal)) { }
    using (var failed = new SQLiteConnection(path, SQLiteOpenFlags.ReadWrite))
    {
        CheckVersionAndHealth(failed, 34);
        failed.Execute("DROP TABLE IX_Music_Isrc");
    }
    string? retry = null;
    var upgraded = OpenLibrary(folder, local, value => retry = value);
    try
    {
        var db = upgraded.GetConnection();
        CheckVersionAndHealth(db, currentVersion);
        Check(backup != null && retry == backup, "v34 backup reused");
        Check(db.ExecuteScalar<int>("SELECT COUNT(*) FROM sqlite_master WHERE type='index' AND name='IX_Music_Isrc'") == 1 &&
            db.ExecuteScalar<int>("SELECT COUNT(*) FROM Music m JOIN Song s ON m.SongId=s.Id WHERE m.Id=82 AND m.Isrc IS NULL " +
                "AND m.IsRetired IS NOT 1 AND m.IsDetached=0 AND m.IsMissing=1 AND s.Id=81 AND s.PreferredMusicId=82 AND s.IsFavorite=1") == 1,
            "v35 migration preserves missing files, song IDs, favorites and preferences");
    }
    finally { upgraded.CloseAsync().GetAwaiter().GetResult(); }
    string copy = Path.Combine(root, "v34-restored.db");
    File.Copy(backup!, copy);
    using (var restored = new SQLiteConnection(copy, SQLiteOpenFlags.ReadOnly))
    {
        CheckVersionAndHealth(restored, 34);
        Check(restored.ExecuteScalar<int>("SELECT COUNT(*) FROM pragma_table_info('Music') WHERE name IN ('Isrc','IsRetired')") == 0 &&
            restored.ExecuteScalar<int>("SELECT SongId FROM Music WHERE Id=82") == 81, "independent v34 restore");
    }
    OpenLibrary(folder, local, _ => throw new InvalidOperationException("Repeated v35 backup")).CloseAsync().GetAwaiter().GetResult();
    Console.WriteLine($"PASS v34 version identities, interrupted upgrade, independent backup restore, reuse, v{currentVersion} reopen");
}

void VerifySchemaUpgrade(int sourceVersion, string table, string index, Action<SQLiteConnection> remove)
{
    string folder = Directory.CreateDirectory(Path.Combine(root, $"v{sourceVersion}-{table}")).FullName;
    string path = Path.Combine(folder, activeName);
    OpenLibrary(folder, local, _ => { }).CloseAsync().GetAwaiter().GetResult();
    using (var seed = new SQLiteConnection(path, SQLiteOpenFlags.ReadWrite))
    {
        remove(seed);
        seed.Execute("INSERT INTO AutomationReceipt(InstanceId,RequestId,Digest,Result,BatchId) VALUES('i','r','d','unchanged','b')");
        if (sourceVersion >= 30)
            seed.Execute("""
                INSERT INTO AutomationJob(JobId,InstanceId,Kind,GrantRevision,PolicyRevision,Tier,State,Version,Payload,
                    Created,LeaseUntil,Heartbeat,Stage) VALUES('j','i','doctor',1,2,2,'paused',7,'{}',10,0,10,'files')
                """);
        seed.Execute($"PRAGMA main.user_version={sourceVersion}");
        // 冲突对象阻断索引创建，验证表和版本号在同一事务回滚。
        seed.Execute($"CREATE TABLE {index} (Id INTEGER)");
    }
    string? backup = null;
    try
    {
        OpenLibrary(folder, local, value => backup = value).CloseAsync().GetAwaiter().GetResult();
        throw new InvalidOperationException($"{table} interruption not exercised");
    }
    catch (SQLiteException error) when (error.Message.Contains(index, StringComparison.Ordinal)) { }
    using (var failed = new SQLiteConnection(path, SQLiteOpenFlags.ReadWrite))
    {
        CheckVersionAndHealth(failed, sourceVersion);
        Check(failed.ExecuteScalar<int>("SELECT COUNT(*) FROM pragma_table_info(?)", table) == 0,
            $"failed {table} DDL rolled back");
        failed.Execute($"DROP TABLE {index}");
    }
    string? retry = null;
    var upgraded = OpenLibrary(folder, local, value => retry = value);
    try
    {
        var db = upgraded.GetConnection();
        CheckVersionAndHealth(db, currentVersion);
        Check(backup != null && retry == backup, $"v{sourceVersion} backup reused");
        Check(db.ExecuteScalar<int>("SELECT COUNT(*) FROM AutomationReceipt WHERE Result='unchanged' AND BatchId='b' AND Command IS NULL") == 1 &&
              db.ExecuteScalar<int>("SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name IN ('AutomationJob','AutomationJobItem','SmartPlaylistRule','AutomationResource','AutomationWork','AutomationTransferLedger')") == 6 &&
              db.ExecuteScalar<int>("SELECT COUNT(*) FROM sqlite_master WHERE type='index' AND name=?", index) == 1,
              $"{table} schema and receipt");
        if (sourceVersion >= 30)
            Check(db.ExecuteScalar<int>("SELECT Version FROM AutomationJob WHERE JobId='j' AND Stage='files' AND State='paused'") == 7,
                "v30 job identity retained");
    }
    finally { upgraded.CloseAsync().GetAwaiter().GetResult(); }
    string copy = Path.Combine(root, $"v{sourceVersion}-restored.db");
    File.Copy(backup!, copy);
    using (var restored = new SQLiteConnection(copy, SQLiteOpenFlags.ReadOnly))
    {
        CheckVersionAndHealth(restored, sourceVersion);
        Check(restored.ExecuteScalar<string>("SELECT Result FROM AutomationReceipt WHERE RequestId='r'") == "unchanged" &&
            restored.ExecuteScalar<int>("SELECT COUNT(*) FROM pragma_table_info(?)", table) == 0, $"v{sourceVersion} restored receipt");
    }
    OpenLibrary(folder, local, _ => throw new InvalidOperationException($"Repeated {table} backup")).CloseAsync().GetAwaiter().GetResult();
    Console.WriteLine($"PASS v{sourceVersion} receipt, DDL rollback, independent backup restore, reuse, v{currentVersion} reopen");
}

void RemoveWorkSchema(SQLiteConnection db)
{
    db.Execute("DROP TRIGGER IF EXISTS AutomationResource_Delete");
    db.Execute("DROP TABLE IF EXISTS AutomationResource");
    db.Execute("DROP TABLE IF EXISTS AutomationWork");
    db.Execute("DROP TABLE IF EXISTS AutomationTransferLedger");
}

void RemoveSmartSchema(SQLiteConnection db)
{
    RemoveWorkSchema(db);
    foreach (string table in new[] { "Music", "Song", "WebDavSource", "PlaybackHistory" })
        foreach (string operation in new[] { "INSERT", "UPDATE", "DELETE" })
            db.Execute($"DROP TRIGGER IF EXISTS SmartPlaylistRule_{table}_{operation}");
    db.Execute("DROP TRIGGER IF EXISTS SmartPlaylistRule_Delete");
    db.Execute("DROP TABLE IF EXISTS SmartPlaylistRule");
}

void RemoveJobSchema(SQLiteConnection db)
{
    RemoveSmartSchema(db);
    db.Execute("DROP TABLE IF EXISTS AutomationJobItem");
    db.Execute("DROP TABLE IF EXISTS AutomationJob");
}

void RemoveCollectionSchema(SQLiteConnection db)
{
    RemoveJobSchema(db);
    db.Execute("DROP TRIGGER IF EXISTS AutomationFavorite_Rebind");
    db.Execute("DROP TRIGGER IF EXISTS AutomationFavorite_Revoke");
    db.Execute("DROP INDEX IF EXISTS IX_AutomationReceipt_Expiry");
    foreach (var column in new[] { "Command", "ExpiresAt", "OutputDigest" })
        db.Execute($"ALTER TABLE AutomationReceipt DROP COLUMN {column}");
    foreach (var table in new[] { "AutomationFavoriteScope", "AutomationFavoriteOwner", "AutomationFavoriteIntent" })
        db.Execute($"DROP TABLE {table}");
}

Console.WriteLine("PASS published migration, injected interruption, verified backup reuse, independent restore, same-generation reopen and non-empty v27 trimmed upgrade.");
return;

// The probe uses the product's trimmed framework, whose conventional async method builder may be absent.
SQLiteAsyncConnection OpenLibrary(string documents, string fallback, Action<string> onBackup)
{
    Action<Exception> unexpectedWarning = error => throw new InvalidOperationException("Unexpected migration maintenance failure.", error);
    var pending = (Task<SQLiteAsyncConnection>)open.Invoke(null, new object[] { documents, fallback, onBackup, schema, unexpectedWarning, unexpectedWarning, Path.Combine(documents, activeName) })!;
    return pending.GetAwaiter().GetResult();
}

void CreateProbeCase(string name, params string[] statements)
{
    var path = Path.Combine(Directory.CreateDirectory(Path.Combine(root, name, "preferred")).FullName, activeName);
    File.Copy(activePath, path);
    using var db = new SQLiteConnection(path, SQLiteOpenFlags.ReadWrite);
    foreach (string sql in statements)
    {
        if (sql == "PRAGMA journal_mode=WAL") Check(db.ExecuteScalar<string>(sql) == "wal", "WAL fixture");
        else db.Execute(sql);
    }
}

void CheckIdentity(SQLiteConnection db, int historicalSongId)
{
    Check(db.ExecuteScalar<int>("""
        SELECT count(*) FROM Music m JOIN Song s ON s.Id=m.SongId
        JOIN PlayListMusic e ON e.MusicId=m.Id AND e.SongId=s.Id JOIN PlayList p ON p.Id=e.PlayListId
        WHERE m.Id=? AND s.Id=? AND e.Id=? AND p.Id=? AND m.Path=? AND m.Title='Published fixture title'
          AND m.MetadataRevision=7 AND s.PreferredMusicId=m.Id AND s.LyricsSourceMusicId=m.Id
          AND e.[Order]=9 AND p.Name='Published fixture playlist'
        """, musicId, songId, entryId, playlistId, trackPath) == 1 &&
        db.ExecuteScalar<string>("SELECT Lyrics FROM MusicLyrics WHERE MusicId=?", musicId) == storedLyrics &&
        db.ExecuteScalar<int>("""
            SELECT count(*) FROM PlaybackHistory WHERE Id=? AND MusicId=? AND SongIdAtPlay=?
                AND Title='Prior title' AND DurationPlayedMs=9876
            """, playId, musicId, historicalSongId) == 1, "music, song/preferred version, lyrics, history and playlist identities survived");
}

void RequireLocal(string actual, string file)
{
    Check(string.Equals(actual, Path.Combine(directory, file), StringComparison.OrdinalIgnoreCase), "unexpected runtime path " + actual);
    Console.WriteLine("Published module " + actual);
}

static int ReadVersion(SQLiteConnection db) => db.ExecuteScalar<int>("PRAGMA main.user_version");
static void CheckVersionAndHealth(SQLiteConnection db, int version)
{
    Check(ReadVersion(db) == version && db.ExecuteScalar<string>("PRAGMA main.integrity_check") == "ok" &&
        db.ExecuteScalar<int>("SELECT count(*) FROM pragma_foreign_key_check") == 0, "generation, SQLite integrity and foreign keys");
    Check(db.ExecuteScalar<int>("SELECT count(*) FROM pragma_database_list WHERE name NOT IN ('main','temp')") == 0,
        "only the requested fixture database was attached");
}
static void Report(string label, SQLiteConnection db) =>
    Console.WriteLine($"{label}: {db.DatabasePath} | version={ReadVersion(db)} | bytes={new FileInfo(db.DatabasePath).Length}");
static string Hash(string path)
{
    using var stream = File.OpenRead(path);
    return Convert.ToHexString(SHA256.HashData(stream));
}
static void Check(bool result, string message)
{
    if (!result) throw new InvalidOperationException(message);
}

internal static class Native
{
    internal static void WaitForRelease(string directory, string signal)
    {
        for (int i = 0; i < 1500; i++)
        {
            if (File.Exists(Path.Combine(directory, signal))) return;
            System.Threading.Thread.Sleep(20);
        }
        throw new TimeoutException(signal);
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    internal static extern IntPtr GetModuleHandle(string moduleName);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    internal static extern uint GetModuleFileName(IntPtr module, StringBuilder path, int size);
}
