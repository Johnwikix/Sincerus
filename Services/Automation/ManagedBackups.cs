using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using SQLitePCL;
using static WinUIMusicPlayer.Services.Automation.BatchSql;

namespace WinUIMusicPlayer.Services.Automation;

internal static class ManagedBackups
{
    private const string Database = "library.db";
    private const string Manifest = "manifest.json";
    private static string Root(AutomationContext context) => Path.Combine(context.DatabaseDirectory, "ManualBackups");

    internal static async Task RunAsync(AutomationContext context, string id, string? label, Func<sqlite3, Action?, bool> commit)
    {
        string root = Root(context);
        string destination = Path.Combine(root, id);
        string temporary = Path.Combine(root, $".{id}.tmp");
        CleanPrivateCopy(context, temporary);
        string path = Path.Combine(temporary, Database);
        if (LibraryLocation.IsLocalFile(destination, context.Local))
        {
            // 上次已改名但回执事务未提交。只接受同库、同任务且独立复验通过的副本。
            var saved = Load(context, destination);
            string existing = Path.Combine(destination, Database);
            if (saved.InstanceId != context.Grant.InstanceId || saved.BackupId != id ||
                saved.LibraryId != context.Grant.LibraryId || saved.Label != label ||
                saved.Digest != Verify(context, existing, saved.MusicCount, saved.SongCount))
                throw new InvalidDataException("state_conflict");
            await context.WriteAsync(db => commit(db, null)).ConfigureAwait(false);
            return;
        }

        Directory.CreateDirectory(temporary);
        LibraryLocation.IsLocalFile(temporary, context.Local);
        try
        {
            DateTimeOffset created = DateTimeOffset.UtcNow;
            (long tracks, long songs) = await context.ReadAsync(db =>
            {
                var counts = Counts(db);
                Copy(db, path, context);
                return counts;
            }).ConfigureAwait(false);
            string digest = Verify(context, path, tracks, songs);
            var file = new FileInfo(path);
            var manifest = new BackupManifest(id, context.Grant.LibraryId, context.Grant.InstanceId, Wire.SupportedMain,
                tracks, songs, file.Length, created, DateTimeOffset.UtcNow, digest, label,
                ["audio", "separate_covers", "external_lyrics", "credentials", "analysis_cache"], file.LastWriteTimeUtc.Ticks);
            string manifestPath = Path.Combine(temporary, Manifest);
            using (var stream = new FileStream(manifestPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(stream, manifest, AutomationJson.Default.BackupManifest);
                stream.Flush(true);
            }
            string key = AutomationIdentity.Key(path);
            await context.WriteAsync(db => commit(db, () =>
            {
                LibraryLocation.IsLocalFile(path, context.Local);
                if (AutomationIdentity.Key(path) != key || File.GetLastWriteTimeUtc(path).Ticks != manifest.ModifiedTicks ||
                    Load(context, temporary).Digest != digest) throw new InvalidDataException("file_changed");
                context.VerifyHandoff();
                Directory.Move(temporary, destination);
#if LIBRARY_MSIX_TEST
                if (File.Exists(Path.Combine(context.Local, "job.lost"))) throw new IOException("publication interrupted");
#endif
            })).ConfigureAwait(false);
        }
        finally { CleanPrivateCopy(context, temporary); }
    }

    private static void CleanPrivateCopy(AutomationContext context, string temporary)
    {
        // 任务独占执行。仅回收同一任务中断时留下的已知文件，不递归也不跟随目录链接。
        if (!LibraryLocation.IsLocalFile(temporary, context.Local)) return;
        foreach (string name in new[] { Database, Database + "-wal", Database + "-shm", Database + "-journal", Manifest })
        {
            string owned = Path.Combine(temporary, name);
            if (!LibraryLocation.IsLocalFile(owned, context.Local)) continue;
            _ = AutomationIdentity.Key(owned);
            File.Delete(owned);
        }
        Directory.Delete(temporary);
    }

    private static (long Tracks, long Songs) Counts(sqlite3 db)
    {
        using var row = new BatchSql(db, "SELECT (SELECT count(*) FROM Music),(SELECT count(*) FROM Song)");
        if (!row.Next()) throw new InvalidDataException("storage_error");
        return (row.Number(0), row.Number(1));
    }

    private static void Copy(sqlite3 source, string path, AutomationContext context)
    {
        var token = context.Token;
        var (pageSize, pageCount, _) = LibraryCompact.ReadPageStats(source);
        long available = new DriveInfo(Path.GetPathRoot(path)!).AvailableFreeSpace;
#if LIBRARY_MSIX_TEST
        if (File.Exists(Path.Combine(context.Local, "job.full"))) available = 0;
#endif
        if (available < checked(pageSize * pageCount + 65536))
            throw new InvalidDataException("storage_full");
        using var guard = File.OpenHandle(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.ReadWrite);
        _ = AutomationIdentity.Key(guard, path);
        int code = raw.sqlite3_open_v2(path, out var copy, raw.SQLITE_OPEN_PRIVATECACHE | raw.SQLITE_OPEN_READWRITE, null);
        using (copy)
        {
            Check(code);
            Check(raw.sqlite3_exec(copy, "PRAGMA synchronous=FULL"));
            using (var backup = raw.sqlite3_backup_init(copy, "main", source, "main"))
            {
                if (backup == null || backup.IsInvalid) throw new InvalidDataException("storage_error");
                do
                {
                    token.ThrowIfCancellationRequested();
                    code = raw.sqlite3_backup_step(backup, 128);
                } while (code == raw.SQLITE_OK);
                if (code != raw.SQLITE_DONE) Check(code, token);
            }
            if (Scalar(copy, "PRAGMA journal_mode=DELETE") != "delete")
                throw new InvalidDataException("storage_error");
        }
        RandomAccess.FlushToDisk(guard);
    }

    private static string Verify(AutomationContext context, string path, long tracks, long songs)
    {
        LibraryLocation.IsLocalFile(path, context.Local);
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        _ = AutomationIdentity.Key(stream.SafeFileHandle, path);
        if (LibraryLocation.HasJournal(path)) throw new InvalidDataException("recovery_required");
        int code = raw.sqlite3_open_v2(new Uri(path).AbsoluteUri + "?immutable=1", out var db,
            raw.SQLITE_OPEN_READONLY | raw.SQLITE_OPEN_URI | raw.SQLITE_OPEN_PRIVATECACHE, null);
        using (db)
        {
            Check(code);
            LibraryCompact.WithProgressHandler(db, context.Token, () =>
            {
                LibraryCompact.VerifySupportedSchema(db);
                var saved = LibraryReader.RegistrationFrom(db);
                if (Scalar(db, "PRAGMA integrity_check") != "ok" || saved.InstanceId != context.Grant.InstanceId ||
                    saved.LibraryId != context.Grant.LibraryId || saved.PhysicalKey != context.Grant.PhysicalKey ||
                    saved.PackageFamily != context.Grant.PackageFamily || Counts(db) != (tracks, songs)) throw new InvalidDataException("backup_invalid");
            });
        }
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[65536];
        int read;
        while ((read = stream.Read(buffer)) > 0)
        {
            context.Token.ThrowIfCancellationRequested();
            hash.AppendData(buffer.AsSpan(0, read));
        }
        return Convert.ToHexString(hash.GetHashAndReset());
    }

    private static BackupManifest Load(AutomationContext context, string directory)
    {
        string path = Path.Combine(directory, Manifest);
        LibraryLocation.IsLocalFile(path, context.Local);
        using var stream = File.OpenRead(path);
        _ = AutomationIdentity.Key(stream.SafeFileHandle, path);
        if (stream.Length is <= 0 or > 16384) throw new InvalidDataException("backup_invalid");
        return JsonSerializer.Deserialize(stream, AutomationJson.Default.BackupManifest) ?? throw new InvalidDataException("backup_invalid");
    }

    internal static Reply List(AutomationContext context, JobCommand command)
    {
        string scope = "backups." + (command.Kind ?? "manual");
        string? after = command.Cursor == null ? null : AutomationCursor.Decode(context.Grant, scope, command.Cursor);
        int limit = command.Limit ?? 50;
        static string Key(BackupSummary backup) => FormattableString.Invariant($"{backup.CreatedAt.UtcTicks:D19}|{backup.BackupId}");
        List<BackupSummary> items = [];
        void Add(BackupSummary summary)
        {
            if (after != null && string.CompareOrdinal(Key(summary), after) >= 0) return;
            int index = items.BinarySearch(summary, NewestFirst.Instance);
            if (index < 0) items.Insert(~index, summary);
            if (items.Count > limit + 1) items.RemoveAt(limit + 1);
        }
        string root = Root(context);
        if (command.Kind != "migration" && LibraryLocation.IsLocalFile(root, context.Local))
        {
            foreach (var directory in new DirectoryInfo(root).EnumerateDirectories())
            {
                context.Token.ThrowIfCancellationRequested();
                if (!JobCommand.ValidId(directory.Name)) continue;
                try
                {
                    var saved = Load(context, directory.FullName);
                    if (saved.InstanceId != context.Grant.InstanceId || saved.LibraryId != context.Grant.LibraryId ||
                        saved.BackupId != directory.Name) continue;
                    var file = new FileInfo(Path.Combine(directory.FullName, Database));
                    LibraryLocation.IsLocalFile(file.FullName, context.Local);
                    _ = AutomationIdentity.Key(file.FullName);
                    bool unchanged = file.Length == saved.SizeBytes && file.LastWriteTimeUtc.Ticks == saved.ModifiedTicks;
                    Add(new(saved.BackupId, "manual", saved.Version, file.Length, saved.CreatedAt, saved.VerifiedAt,
                        unchanged ? "verified" : "changed"));
                }
                catch (Exception ex) when (ex is IOException or InvalidDataException or JsonException or UnauthorizedAccessException)
                {
                    Add(new(directory.Name, "manual", 0, 0, directory.CreationTimeUtc, null, "unverified"));
                }
            }
        }
        string backups = Path.Combine(context.DatabaseDirectory, "Backups");
        if (command.Kind is "migration" or "all" && LibraryLocation.IsLocalFile(backups, context.Local))
        {
            foreach (var file in new DirectoryInfo(backups).EnumerateFiles("MusicDatabase.v*.db"))
            {
                context.Token.ThrowIfCancellationRequested();
                var parts = file.Name.Split('.');
                if (parts is not ["MusicDatabase", var versions, { Length: 64 } digest, "db"] ||
                    digest.AsSpan().IndexOfAnyExcept("0123456789ABCDEF") >= 0 ||
                    versions.Split("-to-v") is not [var source, var target] ||
                    !int.TryParse(source.AsSpan(1), NumberStyles.None, CultureInfo.InvariantCulture, out int version) ||
                    !int.TryParse(target, NumberStyles.None, CultureInfo.InvariantCulture, out _)) continue;
                LibraryLocation.IsLocalFile(file.FullName, context.Local);
                _ = AutomationIdentity.Key(file.FullName);
                Add(new(Wire.Digest("migration." + file.Name)[..32], "migration", version, file.Length, file.CreationTimeUtc,
                    null, "not_rechecked"));
            }
        }
        string? next = null;
        if (items.Count > limit)
        {
            items.RemoveAt(limit);
            next = AutomationCursor.Encode(context.Grant, scope, Key(items[^1]));
        }
        return new("ok", Jobs: new(Backups: items, Cursor: next));
    }

    private sealed class NewestFirst : IComparer<BackupSummary>
    {
        internal static readonly NewestFirst Instance = new();
        public int Compare(BackupSummary? x, BackupSummary? y)
        {
            int byTime = y!.CreatedAt.CompareTo(x!.CreatedAt);
            return byTime == 0 ? string.CompareOrdinal(y.BackupId, x.BackupId) : byTime;
        }
    }
}
