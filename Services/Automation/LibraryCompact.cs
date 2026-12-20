using System;
using System.Collections.Generic;
using System.IO;
using SQLitePCL;
using static WinUIMusicPlayer.Services.Automation.BatchSql;

namespace WinUIMusicPlayer.Services.Automation;

internal sealed record CompactOptions(bool ArchiveExpired = false, bool PruneOrphans = false, bool Vacuum = false)
{
    [System.Text.Json.Serialization.JsonIgnore]
    internal bool Mutates => ArchiveExpired || PruneOrphans || Vacuum;
}

internal sealed record CompactReport(
    bool DryRun,
    long SizeBeforeBytes,
    long SizeAfterBytes,
    long ReclaimedBytes,
    long PageSize,
    long PageCount,
    long FreelistBefore,
    long FreelistAfter,
    int ExpiredBatches,
    int ArchivedBatches,
    int OrphanRows,
    int PrunedRows,
    Dictionary<string, int> OrphanBreakdown);

internal static class LibraryCompact
{
    private const int MaxArchivePerCall = 500;

    internal static void RequireWriteGrant(Registration grant)
    {
        if (grant.Access != 2 || grant.Policy.WriteUntil <= DateTimeOffset.UtcNow.ToUnixTimeSeconds())
            throw new UnauthorizedAccessException();
    }

    internal static long FileSize(string dbPath)
    {
        long total = File.Exists(dbPath) ? new FileInfo(dbPath).Length : 0;
        string wal = dbPath + "-wal";
        if (File.Exists(wal)) total += new FileInfo(wal).Length;
        return total;
    }

    internal static (long PageSize, long PageCount, long FreelistCount) ReadPageStats(sqlite3 db) =>
        (ScalarLong(db, "PRAGMA page_size"), ScalarLong(db, "PRAGMA page_count"), ScalarLong(db, "PRAGMA freelist_count"));

    // 仅清理归属于已删除 Music/Song 且未被 Song.LyricsSourceMusicId 或 RemoteTrack.MusicId 引用的派生记录。
    private static List<(string Table, string WhereClause)> BuildSafeOrphanRules(sqlite3 db)
    {
        bool hasMusic = HasTable(db, "Music");
        bool hasSong = HasTable(db, "Song");
        bool hasRemote = HasTable(db, "RemoteTrack");
        var rules = new List<(string, string)>();
        if (hasMusic)
        {
            static string GuardMusicLyrics(string table, bool includeSong, bool includeRemote)
            {
                string where = "MusicId NOT IN (SELECT Id FROM Music)";
                if (includeSong)
                    where += $" AND NOT EXISTS(SELECT 1 FROM Song s WHERE s.LyricsSourceMusicId=\"{table}\".MusicId)";
                if (includeRemote)
                    where += $" AND NOT EXISTS(SELECT 1 FROM RemoteTrack r WHERE r.MusicId=\"{table}\".MusicId)";
                return where;
            }

            foreach (string tbl in new[] { "MusicLyrics", "MusicLyricsV2" })
                if (HasTable(db, tbl)) rules.Add((tbl, GuardMusicLyrics(tbl, hasSong, hasRemote)));
            foreach (string tbl in new[] { "LyricsSearchState", "VersionLyricsOverride", "AutomaticLyrics", "VersionMatch" })
                if (HasTable(db, tbl)) rules.Add((tbl, "MusicId NOT IN (SELECT Id FROM Music)"));
        }
        if (hasSong)
        {
            foreach (string tbl in new[] { "SongAutoLink", "SongLyrics" })
                if (HasTable(db, tbl)) rules.Add((tbl, "SongId NOT IN (SELECT Id FROM Song)"));
        }
        return rules;
    }

    private static string ExpiredBatchWhere(sqlite3 db)
    {
        string fileGuard = HasTable(db, "AutomationFileOperation")
            ? """
              AND NOT EXISTS(SELECT 1 FROM AutomationFileOperation f WHERE f.BatchId=b.BatchId
                  AND (f.Cleaned<>1 OR (f.Reversed=0 AND json_extract(f.Intent,'$.restoreTicket') IS NULL)))
              """
            : "";
        return $"""
            b.Archived=0 AND json_valid(b.Header)
                AND json_extract(b.Header,'$.child') IS NULL
                AND ((json_extract(b.Header,'$.state')='staging' AND UpdatedUtc<=?)
                OR (json_extract(b.Header,'$.state') IN ('completed','completed_with_conflicts','cancelled')
                AND COALESCE(json_extract(b.Header,'$.retainUntil'),UpdatedUtc+2592000)<=?))
                {fileGuard}
            """;
    }

    internal static (int ExpiredBatches, int OrphanRows, Dictionary<string, int> Breakdown) ScanCandidates(sqlite3 db, long now)
    {
        int expired = 0;
        if (HasTable(db, "AutomationBatch"))
            expired = (int)ScalarLong(db, $"SELECT COUNT(*) FROM AutomationBatch b WHERE {ExpiredBatchWhere(db)}", now - 86400, now);

        var breakdown = new Dictionary<string, int>(StringComparer.Ordinal);
        int totalOrphans = 0;
        foreach (var (table, where) in BuildSafeOrphanRules(db))
        {
            int count = (int)ScalarLong(db, $"SELECT COUNT(*) FROM \"{table}\" WHERE {where}");
            if (count > 0)
            {
                breakdown[table] = count;
                totalOrphans += count;
            }
        }
        return (expired, totalOrphans, breakdown);
    }

    internal static CompactReport Inspect(sqlite3 db, string dbPath, Registration grant)
    {
        new LibraryReader(new Query("status"), grant).CheckAccess(db);
        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        long size = FileSize(dbPath);
        var (pageSize, pageCount, freelist) = ReadPageStats(db);
        var (expired, orphans, breakdown) = ScanCandidates(db, now);
        return new(
            DryRun: true,
            SizeBeforeBytes: size,
            SizeAfterBytes: size,
            ReclaimedBytes: 0,
            PageSize: pageSize,
            PageCount: pageCount,
            FreelistBefore: freelist,
            FreelistAfter: freelist,
            ExpiredBatches: expired,
            ArchivedBatches: 0,
            OrphanRows: orphans,
            PrunedRows: 0,
            OrphanBreakdown: breakdown);
    }

    internal static int ArchiveExpired(sqlite3 db, long now)
    {
        if (!HasTable(db, "AutomationBatch")) return 0;
        string where = ExpiredBatchWhere(db);
        int archived = 0;
        while (archived < MaxArchivePerCall)
        {
            string? id = Scalar(db, $"SELECT BatchId FROM AutomationBatch b WHERE {where} ORDER BY UpdatedUtc LIMIT 1",
                now - 86400, now);
            if (string.IsNullOrEmpty(id)) break;
            if (HasTable(db, "AutomationApproval")) Execute(db, "DELETE FROM AutomationApproval WHERE BatchId=?", id);
            if (HasTable(db, "AutomationItem")) Execute(db, "DELETE FROM AutomationItem WHERE BatchId=?", id);
            if (HasTable(db, "AutomationGroupOperation")) Execute(db, "DELETE FROM AutomationGroupOperation WHERE BatchId=?", id);
            if (HasTable(db, "AutomationFileOperation")) Execute(db, "DELETE FROM AutomationFileOperation WHERE BatchId=? AND Cleaned=1", id);
            if (HasTable(db, "AutomationChange"))
                Execute(db, """
                    UPDATE AutomationChange SET BeforeValue=NULL,AfterValue=CASE WHEN FieldKey NOT IN ('translation','additionalBaseline')
                        THEN AfterValue END WHERE BatchId=?
                    """, id);
            if (HasTable(db, "AutomationReceipt")) Execute(db, "UPDATE AutomationReceipt SET Result='{}' WHERE BatchId=?", id);
            Execute(db, "UPDATE AutomationBatch SET Archived=1 WHERE BatchId=?", id);
            archived++;
        }
        return archived;
    }

    internal static int PruneOrphans(sqlite3 db)
    {
        int pruned = 0;
        foreach (var (table, where) in BuildSafeOrphanRules(db))
            pruned += Execute(db, $"DELETE FROM \"{table}\" WHERE {where}");
        return pruned;
    }

    internal static void Vacuum(sqlite3 db)
    {
        Check(raw.sqlite3_exec(db, "VACUUM"));
        string? mode = Scalar(db, "PRAGMA journal_mode");
        if (string.Equals(mode, "wal", StringComparison.OrdinalIgnoreCase))
        {
            using var stmt = new BatchSql(db, "PRAGMA wal_checkpoint(TRUNCATE)");
            if (stmt.Next() && stmt.Number(0) != 0)
                throw new InvalidDataException("owner_busy");
        }
    }

    internal static void VerifySupportedSchema(sqlite3 db)
    {
        long main = ScalarLong(db, "PRAGMA main.user_version");
        long song = HasTable(db, "SongVersionSchema") ? ScalarLong(db, "SELECT Version FROM SongVersionSchema WHERE Id=1") : 0;
        long checkpoint = HasTable(db, "LibraryMigrationCheckpoint")
            ? ScalarLong(db, "SELECT COALESCE(MAX(TargetVersion),0) FROM LibraryMigrationCheckpoint") : 0;
        var versions = new WinUIMusicPlayer.Services.LibraryVersions((int)main, (int)song, (int)checkpoint);
        if (versions.ProbeError(Wire.SupportedMain, Wire.SupportedSong) is { } error)
            throw new InvalidDataException(error);
    }

    private static bool HasTable(sqlite3 db, string name) =>
        ScalarLong(db, "SELECT EXISTS(SELECT 1 FROM sqlite_master WHERE type='table' AND name=?)", name) == 1;

    private static long ScalarLong(sqlite3 db, string sql, params object?[] args)
    {
        using var stmt = new BatchSql(db, sql, args);
        return stmt.Next() ? stmt.Number(0) : 0;
    }
}
