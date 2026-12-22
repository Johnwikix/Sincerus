using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Text.Json;
using SQLite;
using WinUIMusicPlayer.Services.Lyrics;

namespace WinUIMusicPlayer.Services;

internal static partial class LibraryDatabaseMigration
{
    private static readonly string[] LegacyLyricsTriggers =
    [
        "AutomationLyrics_SongLyrics_INSERT",
        "AutomationLyrics_SongLyrics_UPDATE",
        "AutomationLyrics_SongLyrics_DELETE",
        "AutomationLyrics_VersionLyricsOverride_INSERT",
        "AutomationLyrics_VersionLyricsOverride_UPDATE",
        "AutomationLyrics_VersionLyricsOverride_DELETE",
        "AutomationLyrics_Translation_UPDATE",
        "AutomationLyrics_Translation_DELETE",
        "Automation_SongLyrics_INSERT",
        "Automation_SongLyrics_UPDATE",
        "Automation_SongLyrics_DELETE",
        "Automation_VersionLyricsOverride_INSERT",
        "Automation_VersionLyricsOverride_UPDATE",
        "Automation_VersionLyricsOverride_DELETE"
    ];

    private static void DropLegacyLyricsTriggers(SQLiteConnection db)
    {
        foreach (string name in LegacyLyricsTriggers)
            db.Execute($"DROP TRIGGER IF EXISTS {name}");
    }

    // 升级到 v28 的初始化回调之前执行：解除全部会清空旧歌词表的触发器（含 Music 级 Delete/Rebind），
    // 同时保留 AutomationFieldState / AutomationGroupMutation 的元数据保护语义。
    private static void NeutralizeLegacyLyricsTriggers(SQLiteConnection db)
    {
        DropLegacyLyricsTriggers(db);
        if (!HasTable(db, "Music") || !HasTable(db, "AutomationFieldState")) return;
        db.Execute("DROP TRIGGER IF EXISTS Automation_Delete");
        db.Execute("""
            CREATE TRIGGER Automation_Delete AFTER DELETE ON Music BEGIN
                DELETE FROM AutomationFieldState WHERE MusicId=OLD.Id;
            END
            """);
        if (db.ExecuteScalar<int>("SELECT count(*) FROM pragma_table_info('Music') WHERE name IN ('Path','SongId','SourceId')") != 3)
            return;
        db.Execute("DROP TRIGGER IF EXISTS Automation_Rebind");
        string groupCheck = HasTable(db, "AutomationGroupMutation")
            ? "EXISTS(SELECT 1 FROM AutomationGroupMutation WHERE MusicId=OLD.Id)"
            : "0";
        db.Execute($"""
            CREATE TRIGGER Automation_Rebind AFTER UPDATE OF Path,SongId,SourceId ON Music
            WHEN NEW.Path IS NOT OLD.Path OR NEW.SourceId IS NOT OLD.SourceId OR
                (NEW.SongId IS NOT OLD.SongId AND NOT {groupCheck})
            BEGIN
                UPDATE AutomationFieldState SET Generation=Generation+1,
                    CurrentChangeId=CASE WHEN NEW.SourceId IS OLD.SourceId AND (NEW.Path IS OLD.Path OR {groupCheck}) THEN CurrentChangeId END,
                    Protected=1
                WHERE MusicId=OLD.Id;
                {(HasTable(db, "AutomationGroupMutation") ? "DELETE FROM AutomationGroupMutation WHERE MusicId=OLD.Id AND NEW.Path IS NOT OLD.Path;" : "")}
            END
            """);
    }

    private static void EnsureUnifiedLyricsSchema(SQLiteConnection db)
    {
        db.Execute("""
            CREATE TABLE IF NOT EXISTS LyricsTranslation (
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
        db.Execute("""
            CREATE INDEX IF NOT EXISTS IX_LyricsTranslation_FilePath
            ON LyricsTranslation(TranslationPathHash) WHERE TranslationPathHash IS NOT NULL
            """);
        db.Execute("""
            CREATE TABLE IF NOT EXISTS LyricsMutationState (
                ResourceKey TEXT PRIMARY KEY,
                MusicId INTEGER NOT NULL,
                Kind TEXT NOT NULL,
                LanguageKey TEXT,
                Generation INTEGER NOT NULL,
                CurrentChangeId INTEGER,
                Meta TEXT
            )
            """);
        db.Execute("CREATE INDEX IF NOT EXISTS IX_LyricsMutationState_Music ON LyricsMutationState(MusicId)");
        db.Execute("""
            CREATE INDEX IF NOT EXISTS IX_LyricsMutationState_Active
            ON LyricsMutationState(MusicId) WHERE CurrentChangeId IS NOT NULL
            """);
        db.Execute("""
            CREATE TABLE IF NOT EXISTS LyricsMigrationConflict (
                Id INTEGER PRIMARY KEY AUTOINCREMENT,
                SourceTable TEXT NOT NULL,
                MusicId INTEGER NOT NULL,
                LanguageKey TEXT,
                Reason TEXT NOT NULL,
                SourceJson TEXT,
                Content TEXT,
                CreatedUtc INTEGER NOT NULL
            )
            """);
    }

    private static void InstallUnifiedLyricsGuards(SQLiteConnection db)
    {
        if (HasTable(db, "Music"))
        {
            db.Execute("DROP TRIGGER IF EXISTS Automation_Delete");
            db.Execute("""
                CREATE TRIGGER Automation_Delete AFTER DELETE ON Music BEGIN
                    DELETE FROM AutomationFieldState WHERE MusicId=OLD.Id;
                    DELETE FROM LyricsTranslation WHERE MusicId=OLD.Id;
                    DELETE FROM LyricsMutationState WHERE MusicId=OLD.Id;
                END
                """);
            if (db.ExecuteScalar<int>("SELECT count(*) FROM pragma_table_info('Music') WHERE name IN ('Path','SongId','SourceId')") == 3)
            {
                db.Execute("DROP TRIGGER IF EXISTS Automation_Rebind");
                string groupCheck = HasTable(db, "AutomationGroupMutation")
                    ? "EXISTS(SELECT 1 FROM AutomationGroupMutation WHERE MusicId=OLD.Id)"
                    : "0";
                db.Execute($"""
                    CREATE TRIGGER Automation_Rebind AFTER UPDATE OF Path,SongId,SourceId ON Music
                    WHEN NEW.Path IS NOT OLD.Path OR NEW.SourceId IS NOT OLD.SourceId OR
                        (NEW.SongId IS NOT OLD.SongId AND NOT {groupCheck})
                    BEGIN
                        UPDATE AutomationFieldState SET Generation=Generation+1,
                            CurrentChangeId=CASE WHEN NEW.SourceId IS OLD.SourceId AND (NEW.Path IS OLD.Path OR {groupCheck}) THEN CurrentChangeId END,
                            Protected=1
                        WHERE MusicId=OLD.Id;
                        UPDATE LyricsMutationState SET Generation=Generation+1,CurrentChangeId=NULL WHERE MusicId=OLD.Id;
                        {(HasTable(db, "AutomationGroupMutation") ? "DELETE FROM AutomationGroupMutation WHERE MusicId=OLD.Id AND NEW.Path IS NOT OLD.Path;" : "")}
                    END
                    """);
            }
        }

        // 仅元数据级安全触发器：绝不响应空 INSERT，绝不修改任何歌词/译文正文列。
        if (HasTable(db, "SongLyrics"))
        {
            db.Execute("DROP TRIGGER IF EXISTS LyricsGuard_SongLyrics_UPDATE");
            db.Execute("""
                CREATE TRIGGER LyricsGuard_SongLyrics_UPDATE AFTER UPDATE ON SongLyrics
                WHEN OLD.Lyrics IS NOT NEW.Lyrics OR OLD.LyricsFormat IS NOT NEW.LyricsFormat OR
                    OLD.TranslatedLyrics IS NOT NEW.TranslatedLyrics OR
                    OLD.PronunciationLyrics IS NOT NEW.PronunciationLyrics OR
                    OLD.SourceKind IS NOT NEW.SourceKind OR OLD.SourceKey IS NOT NEW.SourceKey
                BEGIN
                    UPDATE LyricsMutationState SET Generation=Generation+1,CurrentChangeId=NULL
                    WHERE ResourceKey='db_orig:s:' || OLD.SongId;
                END
                """);
            db.Execute("DROP TRIGGER IF EXISTS LyricsGuard_SongLyrics_DELETE");
            db.Execute("""
                CREATE TRIGGER LyricsGuard_SongLyrics_DELETE AFTER DELETE ON SongLyrics
                BEGIN
                    UPDATE LyricsMutationState SET Generation=Generation+1,CurrentChangeId=NULL
                    WHERE ResourceKey='db_orig:s:' || OLD.SongId;
                END
                """);
        }
        if (HasTable(db, "VersionLyricsOverride"))
        {
            db.Execute("DROP TRIGGER IF EXISTS LyricsGuard_VersionOverride_UPDATE");
            db.Execute("""
                CREATE TRIGGER LyricsGuard_VersionOverride_UPDATE AFTER UPDATE ON VersionLyricsOverride
                WHEN OLD.Lyrics IS NOT NEW.Lyrics OR OLD.LyricsFormat IS NOT NEW.LyricsFormat OR
                    OLD.TranslatedLyrics IS NOT NEW.TranslatedLyrics OR
                    OLD.PronunciationLyrics IS NOT NEW.PronunciationLyrics OR
                    OLD.SourceKind IS NOT NEW.SourceKind OR OLD.SourceKey IS NOT NEW.SourceKey
                BEGIN
                    UPDATE LyricsMutationState SET Generation=Generation+1,CurrentChangeId=NULL
                    WHERE ResourceKey='db_orig:v:' || OLD.MusicId;
                END
                """);
            db.Execute("DROP TRIGGER IF EXISTS LyricsGuard_VersionOverride_DELETE");
            db.Execute("""
                CREATE TRIGGER LyricsGuard_VersionOverride_DELETE AFTER DELETE ON VersionLyricsOverride
                BEGIN
                    UPDATE LyricsMutationState SET Generation=Generation+1,CurrentChangeId=NULL
                    WHERE ResourceKey='db_orig:v:' || OLD.MusicId;
                END
                """);
        }
        if (HasTable(db, "LyricsTranslation"))
        {
            db.Execute("DROP TRIGGER IF EXISTS LyricsGuard_Translation_UPDATE");
            db.Execute("""
                CREATE TRIGGER LyricsGuard_Translation_UPDATE AFTER UPDATE ON LyricsTranslation
                WHEN OLD.TranslationLrc IS NOT NEW.TranslationLrc OR OLD.StorageKind IS NOT NEW.StorageKind OR
                    OLD.TranslationPathHash IS NOT NEW.TranslationPathHash OR OLD.TranslationFileHash IS NOT NEW.TranslationFileHash OR
                    OLD.Provenance IS NOT NEW.Provenance OR OLD.Override IS NOT NEW.Override OR
                    OLD.Suppressed IS NOT NEW.Suppressed
                BEGIN
                    UPDATE LyricsMutationState SET Generation=Generation+1,CurrentChangeId=NULL
                    WHERE ResourceKey='db_trans:' || OLD.MusicId || ':' || OLD.LanguageKey || ':' || OLD.OriginalBindingKey;
                    UPDATE LyricsMutationState SET Generation=Generation+1,CurrentChangeId=NULL
                    WHERE OLD.StorageKind='file' AND OLD.TranslationPathHash IS NOT NULL
                        AND ResourceKey='file:' || OLD.TranslationPathHash;
                END
                """);
            db.Execute("DROP TRIGGER IF EXISTS LyricsGuard_Translation_DELETE");
            db.Execute("""
                CREATE TRIGGER LyricsGuard_Translation_DELETE AFTER DELETE ON LyricsTranslation
                BEGIN
                    UPDATE LyricsMutationState SET Generation=Generation+1,CurrentChangeId=NULL
                    WHERE ResourceKey='db_trans:' || OLD.MusicId || ':' || OLD.LanguageKey || ':' || OLD.OriginalBindingKey;
                    UPDATE LyricsMutationState SET Generation=Generation+1,CurrentChangeId=NULL
                    WHERE OLD.StorageKind='file' AND OLD.TranslationPathHash IS NOT NULL
                        AND ResourceKey='file:' || OLD.TranslationPathHash;
                END
                """);
        }
    }

    private sealed class LegacyLyricsRow
    {
        public int MusicId { get; set; }
        public string Source { get; set; } = "";
        public string? Lyrics { get; set; }
        public int LyricsFormat { get; set; }
        public long? CurrentChangeId { get; set; }
        public long Generation { get; set; }
    }

    private sealed class LegacyTranslationRow
    {
        public int MusicId { get; set; }
        public string LanguageKey { get; set; } = "";
        public string Source { get; set; } = "";
        public string? TranslationLrc { get; set; }
        public long? CurrentChangeId { get; set; }
        public long Generation { get; set; }
    }

    private sealed class ExistingOverrideRow
    {
        public int MusicId { get; set; }
        public string Lyrics { get; set; } = "";
        public string SourceKind { get; set; } = "";
        public string SourceKey { get; set; } = "";
        public string Diagnostic { get; set; } = "";
        public long Revision { get; set; }
    }

    // v28：消除双真值叠加表与全部内容清零触发器，迁移为单一权威原文 + 一等译文 + 纯元数据归属表。
    private const int MigrationBatchSize = 256;

    [DynamicDependency(DynamicallyAccessedMemberTypes.All, typeof(LegacyLyricsRow))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.All, typeof(LegacyTranslationRow))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.All, typeof(ExistingOverrideRow))]
    private static void UpgradeUnifiedLyricsV28(SQLiteConnection db)
    {
        EnsureUnifiedLyricsSchema(db);
        DropLegacyLyricsTriggers(db);

        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var promotedOriginals = new Dictionary<int, (long Revision, string SourceHash)>();
        bool hasMusic = HasTable(db, "Music");
        bool hasOverride = HasTable(db, "VersionLyricsOverride");

        if (HasTable(db, "AutomationLyrics"))
        {
            int lastMusicId = int.MinValue;
            while (true)
            {
                var rows = db.Query<LegacyLyricsRow>(
                    "SELECT MusicId,Source,Lyrics,LyricsFormat,CurrentChangeId,Generation FROM AutomationLyrics WHERE MusicId>? ORDER BY MusicId LIMIT ?",
                    lastMusicId, MigrationBatchSize);
                if (rows.Count == 0) break;
                foreach (var row in rows)
                {
                    lastMusicId = row.MusicId;
                    string? path = hasMusic ? db.ExecuteScalar<string?>("SELECT Path FROM Music WHERE Id=?", row.MusicId) : null;
                    if (!TryReadJsonObject(row.Source, out var storage, out var pathHash, out var instrumental))
                    {
                        RecordConflict(db, "AutomationLyrics", row.MusicId, null, "invalid_source_json", row.Source, row.Lyrics, now);
                        if (row.Generation > 0)
                            UpsertRetiredState(db, LyricsDocumentPolicy.DbOriginalVersionKey(row.MusicId), row.MusicId,
                                LyricsDocumentPolicy.KindDbOriginal, null, row.Generation);
                        continue;
                    }

                    if (row.CurrentChangeId is null)
                    {
                        if (row.Generation > 0)
                        {
                            string key = storage == "file" && !string.IsNullOrWhiteSpace(path)
                                ? LyricsDocumentPolicy.PhysicalFileKey(LyricsDocumentPolicy.CanonicalPathHash(LyricsDocumentPolicy.SidecarLrcPath(path)))
                                : LyricsDocumentPolicy.DbOriginalVersionKey(row.MusicId);
                            string kind = storage == "file" ? LyricsDocumentPolicy.KindFileOriginal : LyricsDocumentPolicy.KindDbOriginal;
                            UpsertRetiredState(db, key, row.MusicId, kind, null, row.Generation);
                        }
                        continue;
                    }

                    if (storage == "file")
                    {
                        string key = !string.IsNullOrWhiteSpace(path)
                            ? LyricsDocumentPolicy.PhysicalFileKey(LyricsDocumentPolicy.CanonicalPathHash(LyricsDocumentPolicy.SidecarLrcPath(path)))
                            : LyricsDocumentPolicy.PhysicalFileKey(pathHash ?? row.MusicId.ToString(System.Globalization.CultureInfo.InvariantCulture));
                        UpsertRetiredState(db, key, row.MusicId, LyricsDocumentPolicy.KindFileOriginal, null, row.Generation);
                        continue;
                    }

                    if (string.IsNullOrWhiteSpace(path) || !string.Equals(pathHash, LyricsDocumentPolicy.Digest(path), StringComparison.Ordinal))
                    {
                        RecordConflict(db, "AutomationLyrics", row.MusicId, null, "path_mismatch", row.Source, row.Lyrics, now);
                        if (row.Generation > 0)
                            UpsertRetiredState(db, LyricsDocumentPolicy.DbOriginalVersionKey(row.MusicId), row.MusicId,
                                LyricsDocumentPolicy.KindDbOriginal, null, row.Generation);
                        continue;
                    }

                    if (!hasOverride)
                    {
                        RecordConflict(db, "AutomationLyrics", row.MusicId, null, "missing_override_table", row.Source, row.Lyrics, now);
                        continue;
                    }

                    var existing = db.FindWithQuery<ExistingOverrideRow>(
                        "SELECT MusicId,Lyrics,SourceKind,SourceKey,Diagnostic,Revision FROM VersionLyricsOverride WHERE MusicId=?", row.MusicId);
                    var existingState = existing is null
                        ? LyricsSemanticState.Missing
                        : LyricsDocumentPolicy.Classify(existing.Lyrics, existing.SourceKind, existing.SourceKey, existing.Diagnostic);

                    if (existingState != LyricsSemanticState.Missing)
                    {
                        RecordConflict(db, "AutomationLyrics", row.MusicId, null, "authoritative_override_exists", row.Source, row.Lyrics, now);
                        if (row.Generation > 0)
                            UpsertRetiredState(db, LyricsDocumentPolicy.DbOriginalVersionKey(row.MusicId), row.MusicId,
                                LyricsDocumentPolicy.KindDbOriginal, null, row.Generation);
                        continue;
                    }

                    long nextRev = (existing?.Revision ?? 0) + 1;
                    if (instrumental)
                    {
                        db.Execute("""
                            INSERT INTO VersionLyricsOverride(MusicId,Lyrics,LyricsFormat,TranslatedLyrics,PronunciationLyrics,Revision,SourceKind,SourceKey,Diagnostic)
                            VALUES(?,'',0,NULL,NULL,?,'Instrumental','','')
                            ON CONFLICT(MusicId) DO UPDATE SET Lyrics='',LyricsFormat=0,TranslatedLyrics=NULL,PronunciationLyrics=NULL,
                                Revision=excluded.Revision,SourceKind='Instrumental',SourceKey='',Diagnostic=''
                            """, row.MusicId, nextRev);
                        UpsertRetiredState(db, LyricsDocumentPolicy.DbOriginalVersionKey(row.MusicId), row.MusicId,
                            LyricsDocumentPolicy.KindDbOriginal, null, row.Generation);
                    }
                    else if (!string.IsNullOrWhiteSpace(row.Lyrics))
                    {
                        db.Execute("""
                            INSERT INTO VersionLyricsOverride(MusicId,Lyrics,LyricsFormat,TranslatedLyrics,PronunciationLyrics,Revision,SourceKind,SourceKey,Diagnostic)
                            VALUES(?,?,?,NULL,NULL,?,'Automation','','')
                            ON CONFLICT(MusicId) DO UPDATE SET Lyrics=excluded.Lyrics,LyricsFormat=excluded.LyricsFormat,
                                TranslatedLyrics=NULL,PronunciationLyrics=NULL,Revision=excluded.Revision,
                                SourceKind='Automation',SourceKey='',Diagnostic=''
                            """, row.MusicId, row.Lyrics, row.LyricsFormat, nextRev);
                        promotedOriginals[row.MusicId] = (nextRev, LyricsDocumentPolicy.Digest(row.Lyrics));
                        UpsertRetiredState(db, LyricsDocumentPolicy.DbOriginalVersionKey(row.MusicId), row.MusicId,
                            LyricsDocumentPolicy.KindDbOriginal, null, row.Generation);
                    }
                    else
                    {
                        RecordConflict(db, "AutomationLyrics", row.MusicId, null, "empty_active_lyrics", row.Source, row.Lyrics, now);
                    }
                }
                if (rows.Count < MigrationBatchSize) break;
            }
        }

        if (HasTable(db, "AutomationTranslation"))
        {
            bool hasCursor = false;
            int lastMusicId = int.MinValue;
            string lastLang = "";
            while (true)
            {
                var rows = hasCursor
                    ? db.Query<LegacyTranslationRow>(
                        "SELECT MusicId,LanguageKey,Source,TranslationLrc,CurrentChangeId,Generation FROM AutomationTranslation WHERE MusicId>? OR (MusicId=? AND LanguageKey>?) ORDER BY MusicId,LanguageKey LIMIT ?",
                        lastMusicId, lastMusicId, lastLang, MigrationBatchSize)
                    : db.Query<LegacyTranslationRow>(
                        "SELECT MusicId,LanguageKey,Source,TranslationLrc,CurrentChangeId,Generation FROM AutomationTranslation ORDER BY MusicId,LanguageKey LIMIT ?",
                        MigrationBatchSize);
                if (rows.Count == 0) break;
                hasCursor = true;
                foreach (var row in rows)
                {
                    lastMusicId = row.MusicId;
                    lastLang = row.LanguageKey;
                    string lang = LyricsDocumentPolicy.CanonicalLanguage(row.LanguageKey);
                    if (row.CurrentChangeId is null)
                    {
                        if (row.Generation > 0)
                            UpsertRetiredState(db, LyricsDocumentPolicy.DbTranslationKey(row.MusicId, lang, "legacy"),
                                row.MusicId, LyricsDocumentPolicy.KindDbTranslation, lang, row.Generation);
                        continue;
                    }

                    if (!TryReadTranslationSource(row.Source, out var basis))
                    {
                        RecordConflict(db, "AutomationTranslation", row.MusicId, lang, "invalid_source_json", row.Source, row.TranslationLrc, now);
                        if (row.Generation > 0)
                            UpsertRetiredState(db, LyricsDocumentPolicy.DbTranslationKey(row.MusicId, lang, "legacy"),
                                row.MusicId, LyricsDocumentPolicy.KindDbTranslation, lang, row.Generation);
                        continue;
                    }

                    string origSource, origOwnerKind, sourceHash, locatorHash;
                    int origOwnerId;
                    long origRevision;
                    if (basis.Source == "automation")
                    {
                        if (!promotedOriginals.TryGetValue(row.MusicId, out var promoted))
                        {
                            RecordConflict(db, "AutomationTranslation", row.MusicId, lang, "missing_promoted_original", row.Source, row.TranslationLrc, now);
                            continue;
                        }
                        origSource = LyricsDocumentPolicy.SourceDatabase;
                        origOwnerKind = LyricsDocumentPolicy.OwnerVersion;
                        origOwnerId = row.MusicId;
                        origRevision = promoted.Revision;
                        sourceHash = promoted.SourceHash;
                        locatorHash = LyricsDocumentPolicy.DatabaseLocatorHash(LyricsDocumentPolicy.AutomationKind, "");
                    }
                    else if (basis.Source == "database")
                    {
                        origSource = LyricsDocumentPolicy.SourceDatabase;
                        origOwnerKind = basis.OwnerKind;
                        origOwnerId = basis.OwnerId;
                        origRevision = basis.Revision;
                        sourceHash = basis.SourceHash;
                        locatorHash = basis.LocatorHash;
                    }
                    else if (basis.Source == "file")
                    {
                        origSource = LyricsDocumentPolicy.SourceFile;
                        origOwnerKind = LyricsDocumentPolicy.OwnerFile;
                        origOwnerId = row.MusicId;
                        origRevision = 0;
                        sourceHash = basis.SourceHash;
                        locatorHash = basis.LocatorHash;
                    }
                    else
                    {
                        RecordConflict(db, "AutomationTranslation", row.MusicId, lang, "unsupported_source", row.Source, row.TranslationLrc, now);
                        continue;
                    }

                    string bindingKey = LyricsDocumentPolicy.ComputeOriginalBindingKey(
                        origSource, origOwnerKind, origOwnerId, sourceHash, locatorHash, basis.OriginalHash);
                    string? path = hasMusic ? db.ExecuteScalar<string?>("SELECT Path FROM Music WHERE Id=?", row.MusicId) : null;

                    if (basis.Storage == "file")
                    {
                        string? transPathHash = !string.IsNullOrWhiteSpace(path)
                            ? LyricsDocumentPolicy.CanonicalPathHash(LyricsDocumentPolicy.SidecarTranslatedLrcPath(path))
                            : null;
                        // v27 的 storage='file' 可能仍保存有效正文；优先保留为数据库回退，避免失去可播放译文。
                        if (!string.IsNullOrWhiteSpace(row.TranslationLrc))
                        {
                            db.Execute("""
                                INSERT INTO LyricsTranslation(
                                    MusicId,LanguageKey,OriginalBindingKey,OriginalSource,OriginalOwnerKind,OriginalOwnerId,
                                    OriginalRevision,OriginalHash,SourceHash,LocatorHash,TranslationLrc,StorageKind,
                                    TranslationPathHash,TranslationFileHash,Provenance,Override,Suppressed,Revision)
                                VALUES(?,?,?,?,?,?,?,?,?,?,?,'database',?,NULL,'Automation',?,0,1)
                                ON CONFLICT(MusicId,LanguageKey,OriginalBindingKey) DO UPDATE SET
                                    OriginalRevision=excluded.OriginalRevision,TranslationLrc=excluded.TranslationLrc,
                                    StorageKind='database',TranslationPathHash=excluded.TranslationPathHash,
                                    TranslationFileHash=NULL,Provenance='Automation',Override=excluded.Override,
                                    Suppressed=0,Revision=Revision+1
                                """, row.MusicId, lang, bindingKey, origSource, origOwnerKind, origOwnerId,
                                origRevision, basis.OriginalHash, sourceHash, locatorHash, row.TranslationLrc, transPathHash, basis.Override ? 1 : 0);
                            string stateKey = transPathHash is not null
                                ? LyricsDocumentPolicy.PhysicalFileKey(transPathHash)
                                : LyricsDocumentPolicy.DbTranslationKey(row.MusicId, lang, bindingKey);
                            UpsertRetiredState(db, stateKey, row.MusicId,
                                transPathHash is not null ? LyricsDocumentPolicy.KindFileTranslation : LyricsDocumentPolicy.KindDbTranslation,
                                lang, row.Generation);
                        }
                        else if (TryHashSidecarTranslationFile(path, out var verifiedPathHash, out var verifiedFileHash))
                        {
                            db.Execute("""
                                INSERT INTO LyricsTranslation(
                                    MusicId,LanguageKey,OriginalBindingKey,OriginalSource,OriginalOwnerKind,OriginalOwnerId,
                                    OriginalRevision,OriginalHash,SourceHash,LocatorHash,TranslationLrc,StorageKind,
                                    TranslationPathHash,TranslationFileHash,Provenance,Override,Suppressed,Revision)
                                VALUES(?,?,?,?,?,?,?,?,?,?,NULL,'file',?,?,'Automation',?,0,1)
                                ON CONFLICT(MusicId,LanguageKey,OriginalBindingKey) DO UPDATE SET
                                    OriginalRevision=excluded.OriginalRevision,TranslationLrc=NULL,StorageKind='file',
                                    TranslationPathHash=excluded.TranslationPathHash,TranslationFileHash=excluded.TranslationFileHash,
                                    Provenance='Automation',Override=excluded.Override,Suppressed=0,Revision=Revision+1
                                """, row.MusicId, lang, bindingKey, origSource, origOwnerKind, origOwnerId,
                                origRevision, basis.OriginalHash, sourceHash, locatorHash, verifiedPathHash, verifiedFileHash, basis.Override ? 1 : 0);
                            UpsertRetiredState(db, LyricsDocumentPolicy.PhysicalFileKey(verifiedPathHash!),
                                row.MusicId, LyricsDocumentPolicy.KindFileTranslation, lang, row.Generation);
                        }
                        else
                        {
                            RecordConflict(db, "AutomationTranslation", row.MusicId, lang, "missing_file_translation_hash", row.Source, row.TranslationLrc, now);
                            if (row.Generation > 0)
                            {
                                string stateKey = transPathHash is not null
                                    ? LyricsDocumentPolicy.PhysicalFileKey(transPathHash)
                                    : LyricsDocumentPolicy.DbTranslationKey(row.MusicId, lang, bindingKey);
                                UpsertRetiredState(db, stateKey, row.MusicId,
                                    transPathHash is not null ? LyricsDocumentPolicy.KindFileTranslation : LyricsDocumentPolicy.KindDbTranslation,
                                    lang, row.Generation);
                            }
                        }
                    }
                    else if (!string.IsNullOrWhiteSpace(row.TranslationLrc))
                    {
                        db.Execute("""
                            INSERT INTO LyricsTranslation(
                                MusicId,LanguageKey,OriginalBindingKey,OriginalSource,OriginalOwnerKind,OriginalOwnerId,
                                OriginalRevision,OriginalHash,SourceHash,LocatorHash,TranslationLrc,StorageKind,
                                TranslationPathHash,TranslationFileHash,Provenance,Override,Suppressed,Revision)
                            VALUES(?,?,?,?,?,?,?,?,?,?,?,'database',NULL,NULL,'Automation',?,0,1)
                            ON CONFLICT(MusicId,LanguageKey,OriginalBindingKey) DO UPDATE SET
                                OriginalRevision=excluded.OriginalRevision,TranslationLrc=excluded.TranslationLrc,
                                StorageKind='database',TranslationPathHash=NULL,TranslationFileHash=NULL,
                                Provenance='Automation',Override=excluded.Override,Suppressed=0,Revision=Revision+1
                            """, row.MusicId, lang, bindingKey, origSource, origOwnerKind, origOwnerId,
                            origRevision, basis.OriginalHash, sourceHash, locatorHash, row.TranslationLrc, basis.Override ? 1 : 0);
                        UpsertRetiredState(db, LyricsDocumentPolicy.DbTranslationKey(row.MusicId, lang, bindingKey),
                            row.MusicId, LyricsDocumentPolicy.KindDbTranslation, lang, row.Generation);
                    }
                    else
                    {
                        RecordConflict(db, "AutomationTranslation", row.MusicId, lang, "empty_active_translation", row.Source, row.TranslationLrc, now);
                    }
                }
                if (rows.Count < MigrationBatchSize) break;
            }
        }

        db.Execute("DROP INDEX IF EXISTS IX_AutomationLyrics_Active");
        db.Execute("DROP INDEX IF EXISTS IX_AutomationTranslation_Active");
        db.Execute("DROP TABLE IF EXISTS AutomationLyrics");
        db.Execute("DROP TABLE IF EXISTS AutomationTranslation");
        InstallUnifiedLyricsGuards(db);
    }

    private static bool TryHashSidecarTranslationFile(string? audioPath, out string? pathHash, out string? fileHash)
    {
        pathHash = null;
        fileHash = null;
        if (string.IsNullOrWhiteSpace(audioPath)) return false;
        try
        {
            string? folder = Path.GetDirectoryName(audioPath);
            if (string.IsNullOrEmpty(folder)) return false;
            string translatedPath = LyricsDocumentPolicy.SidecarTranslatedLrcPath(audioPath);
            var info = new FileInfo(translatedPath);
            if (!info.Exists || info.Attributes.HasFlag(FileAttributes.ReparsePoint) ||
                info.Length <= 0 || info.Length > LyricsParser.MaxContentLength)
                return false;
            byte[] bytes = File.ReadAllBytes(translatedPath);
            pathHash = LyricsDocumentPolicy.CanonicalPathHash(translatedPath);
            fileHash = LyricsDocumentPolicy.DigestBytes(bytes);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return false;
        }
    }

    private static void RecordConflict(SQLiteConnection db, string table, int musicId, string? lang, string reason,
        string? sourceJson, string? content, long now) =>
        db.Execute("""
            INSERT INTO LyricsMigrationConflict(SourceTable,MusicId,LanguageKey,Reason,SourceJson,Content,CreatedUtc)
            VALUES(?,?,?,?,?,?,?)
            """, table, musicId, lang, reason, sourceJson, content, now);

    // 迁移过来的历史归属不再可撤销：保留代次与来源，清空 CurrentChangeId 避免永久阻断分组。
    private static void UpsertRetiredState(SQLiteConnection db, string resourceKey, int musicId, string kind, string? lang, long generation) =>
        db.Execute("""
            INSERT INTO LyricsMutationState(ResourceKey,MusicId,Kind,LanguageKey,Generation,CurrentChangeId,Meta)
            VALUES(?,?,?,?,?,NULL,NULL)
            ON CONFLICT(ResourceKey) DO UPDATE SET
                Generation=MAX(LyricsMutationState.Generation, excluded.Generation),
                CurrentChangeId=NULL
            """, resourceKey, musicId, kind, lang, generation);

    private static bool TryReadJsonObject(string json, out string storage, out string? pathHash, out bool instrumental)
    {
        storage = "database";
        pathHash = null;
        instrumental = false;
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return false;
            var root = doc.RootElement;
            if (root.TryGetProperty("storage", out var s) && s.ValueKind == JsonValueKind.String)
                storage = s.GetString() ?? "database";
            if (root.TryGetProperty("pathHash", out var p) && p.ValueKind == JsonValueKind.String)
                pathHash = p.GetString();
            if (root.TryGetProperty("instrumental", out var i) && i.ValueKind is JsonValueKind.True or JsonValueKind.False)
                instrumental = i.GetBoolean();
            return true;
        }
        catch (JsonException) { return false; }
    }

    private readonly record struct LegacyTranslationSource(
        string Source, string OwnerKind, int OwnerId, long Revision,
        string OriginalHash, string SourceHash, string LocatorHash, string Storage, bool Override);

    private static bool TryReadTranslationSource(string json, out LegacyTranslationSource parsed)
    {
        parsed = default;
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return false;
            var root = doc.RootElement;
            string source = GetString(root, "source") ?? "";
            if (source.Length == 0) return false;
            string ownerKind = GetString(root, "ownerKind") ?? "version";
            int ownerId = 0;
            if (root.TryGetProperty("ownerId", out var oi) && oi.ValueKind != JsonValueKind.Null)
            {
                if (oi.ValueKind != JsonValueKind.Number || !oi.TryGetInt32(out ownerId)) return false;
            }
            long revision = 0;
            if (root.TryGetProperty("revision", out var rv) && rv.ValueKind != JsonValueKind.Null)
            {
                if (rv.ValueKind != JsonValueKind.Number || !rv.TryGetInt64(out revision)) return false;
            }
            string origHash = GetString(root, "originalHash") ?? "";
            string srcHash = GetString(root, "sourceHash") ?? "";
            string locHash = GetString(root, "locatorHash") ?? "";
            string storage = GetString(root, "storage") ?? "database";
            bool ov = root.TryGetProperty("override", out var ovProp) && ovProp.ValueKind == JsonValueKind.True;
            parsed = new(source, ownerKind, ownerId, revision, origHash, srcHash, locHash, storage, ov);
            return true;
        }
        catch (JsonException) { return false; }
    }

    private static string? GetString(JsonElement root, string name) =>
        root.TryGetProperty(name, out var prop) && prop.ValueKind == JsonValueKind.String ? prop.GetString() : null;
}
