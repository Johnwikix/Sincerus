using SQLitePCL;
using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.Services;
using WinUIMusicPlayer.Services.Automation;

namespace Sincerus.Cli;

internal static class LibraryProbe
{
    internal static ProbeResult Read(string path) => WithDatabase(path, (db, versions) =>
    {
#if !LIBRARY_PROBE_HARNESS
        var grant = AutomationIdentity.Load(AutomationIdentity.Local) ?? throw new UnauthorizedAccessException();
        new LibraryReader(new Query("status"), grant).CheckAccess(db);
#endif
        return Sample(db, versions);
    });

    internal static T WithDatabase<T>(string path, Func<sqlite3, LibraryVersions, T> read, bool write = false,
        Registration? expected = null)
    {
        // 普通只读连接也会为干净的 WAL 库创建 -wal/-shm。仅在 Windows 句柄拒绝
        // 写入和替换、且无任何日志需要恢复时，才允许 SQLite 按不可变文件读取。
        using var guard = File.OpenHandle(path, FileMode.Open, FileAccess.Read, write ? FileShare.ReadWrite : FileShare.Read);
#if !LIBRARY_PROBE_HARNESS
        // 持有拒绝删除的实际数据库句柄，先校验授权及物理身份，之后才允许 SQLite 接触该库。
        string local = AutomationIdentity.Local;
        LibraryLocation.IsLocalFile(path, local);
        var current = AutomationIdentity.Load(local) ?? throw new UnauthorizedAccessException();
        if (expected != null && current != expected || current.Access is < 1 or > 2 ||
            current.PackageFamily != AutomationIdentity.Family ||
            current.PhysicalKey != AutomationIdentity.Key(guard, path)) throw new UnauthorizedAccessException();
#endif
        if (LibraryLocation.HasJournal(path)) throw new InvalidDataException("recovery_required");
        if (RandomAccess.GetLength(guard) == 0) throw new InvalidDataException("empty_library");
        string uri = write ? path : new Uri(path).AbsoluteUri + "?immutable=1";
        int flags = raw.SQLITE_OPEN_PRIVATECACHE | (write ? raw.SQLITE_OPEN_READWRITE : raw.SQLITE_OPEN_READONLY | raw.SQLITE_OPEN_URI);
        int result = raw.sqlite3_open_v2(uri, out var db, flags, null);
        using (db)
        {
            Check(result);
            Check(raw.sqlite3_exec(db, write ? "PRAGMA synchronous=FULL" : "PRAGMA query_only=ON"));
            Check(raw.sqlite3_exec(db, write ? "BEGIN IMMEDIATE" : "BEGIN"));
            var versions = new LibraryVersions(
                Scalar(db, "PRAGMA main.user_version"),
                HasTable(db, "SongVersionSchema") ? Scalar(db, "SELECT Version FROM SongVersionSchema WHERE Id=1") : 0,
                HasTable(db, "LibraryMigrationCheckpoint") ? Scalar(db, "SELECT COALESCE(MAX(TargetVersion),0) FROM LibraryMigrationCheckpoint") : 0);
            if (versions.ProbeError(Wire.SupportedMain, Wire.SupportedSong) is { } error)
                throw new InvalidDataException(error);
            // 任何异常均由 using 关闭连接并回滚未提交事务，不在此处自动重放。
            T value = read(db, versions);
            if (write) BatchSql.Check(raw.sqlite3_exec(db, "COMMIT"));
            return value;
        }
    }

    private static ProbeResult Sample(sqlite3 db, LibraryVersions versions)
    {
        using var row = Prepare(db, """
            SELECT m.Id,m.SongId,m.MetadataRevision,v.MusicId,v.Revision,l.SongId,l.Revision,l.SourceKind,l.SourceKey
            FROM Music m INDEXED BY IX_Music_SongId
            JOIN Song s ON s.Id=m.SongId
            LEFT JOIN VersionLyricsOverride v ON v.MusicId=m.Id
            LEFT JOIN SongLyrics l ON l.SongId=s.Id
            LIMIT 1
            """);
        int step = raw.sqlite3_step(row);
        string source = "no_track";
        if (step == raw.SQLITE_ROW)
        {
            var sample = ReadSample(row);
            source = sample.Source;
        }
        else if (step != raw.SQLITE_DONE) Check(step);
        // 诊断只报告读取能力，不输出行 ID、标题、歌词或文件路径。
        return new("ok", versions.Main, versions.Song, source);
    }

    private readonly record struct TrackSample(int Id, int SongId, long MetadataRevision, string Source, long? LyricsRevision);

    private static TrackSample ReadSample(sqlite3_stmt row)
    {
        int id = raw.sqlite3_column_int(row, 0);
        int songId = raw.sqlite3_column_int(row, 1);
        long revision = raw.sqlite3_column_int64(row, 2);
        if (id <= 0 || songId <= 0 || revision < 0) throw new InvalidDataException("invalid_track");
        if (raw.sqlite3_column_type(row, 3) != raw.SQLITE_NULL)
            return new(id, songId, revision, "version", raw.sqlite3_column_int64(row, 4));
        if (raw.sqlite3_column_type(row, 5) == raw.SQLITE_NULL)
            return new(id, songId, revision, "unresolved", null);
        string? kind = raw.sqlite3_column_text(row, 7).utf8_to_string();
        string? key = raw.sqlite3_column_text(row, 8).utf8_to_string();
        return new(id, songId, revision, LyricsSnapshot.IsAutomaticSource(kind, key) ? "automatic" : "shared",
            raw.sqlite3_column_int64(row, 6));
    }

    private static bool HasTable(sqlite3 db, string name)
    {
        using var statement = Prepare(db, "SELECT EXISTS(SELECT 1 FROM sqlite_master WHERE type='table' AND name=?)");
        Check(raw.sqlite3_bind_text(statement, 1, name));
        return ReadInt(statement) == 1;
    }

    private static int Scalar(sqlite3 db, string sql)
    {
        using var statement = Prepare(db, sql);
        return ReadInt(statement);
    }

    private static int ReadInt(sqlite3_stmt statement)
    {
        int result = raw.sqlite3_step(statement);
        if (result == raw.SQLITE_ROW) return raw.sqlite3_column_int(statement, 0);
        if (result == raw.SQLITE_DONE) throw new InvalidDataException("schema_mismatch");
        Check(result);
        throw new InvalidDataException("schema_mismatch");
    }

    private static sqlite3_stmt Prepare(sqlite3 db, string sql)
    {
        int result = raw.sqlite3_prepare_v2(db, sql, out var statement);
        if (result == raw.SQLITE_OK) return statement;
        statement?.Dispose();
        Check(result);
        throw new InvalidDataException("schema_mismatch");
    }

    private static void Check(int code)
    {
        if (code == raw.SQLITE_OK) return;
        throw new InvalidDataException((code & 255) switch
        {
            raw.SQLITE_BUSY or raw.SQLITE_LOCKED => "owner_busy",
            raw.SQLITE_READONLY or raw.SQLITE_CORRUPT or raw.SQLITE_NOTADB => "recovery_required",
            raw.SQLITE_ERROR => "schema_mismatch",
            _ => "storage_error"
        });
    }
}
