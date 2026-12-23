using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading;
using Microsoft.Win32.SafeHandles;
using SQLitePCL;
using static WinUIMusicPlayer.Services.Automation.BatchSql;

namespace WinUIMusicPlayer.Services.Automation;

// 不保存可用于指定任意路径的文件名。恢复时由同一实例、曲目和内部随机票据重新定位。
internal sealed record FileEntry(string Kind, string PathHash, bool Existed,
    string BeforeKey, string BeforeHash, string AfterKey, string AfterHash);

internal sealed record FileIntent(string Ticket, string? RestoreTicket, string PathHash,
    string BeforeKey, string BeforeHash, string AfterKey, string AfterHash,
    string? TargetKind = null, FileEntry[]? Entries = null);

internal sealed class AutomationFiles
{
    private readonly string _path;
    private readonly FileIntent _intent;
    private readonly string? _local;
    private string LocalRoot => _local ?? AutomationIdentity.Local;
    private FileStream? _prepared;
    private FileStream? _installed;
    private readonly List<FileStream> _preparedEntries = [];
    private readonly List<FileStream> _installedEntries = [];
    private bool IsLyrics => _intent.TargetKind == "lyrics";
    internal long LastWriteTicks => File.GetLastWriteTime(_installed!.SafeFileHandle).Ticks;
    internal void CloseInstalled()
    {
        _installed?.Dispose();
        foreach (var stream in _installedEntries) stream.Dispose();
        _installedEntries.Clear();
    }
    private string Staged => _intent.RestoreTicket == null ? Sibling(_intent.Ticket, ".tmp") : Sibling(_intent.RestoreTicket, ".bak");
    private string Backup => Sibling(_intent.Ticket, _intent.RestoreTicket == null ? ".bak" : ".undo");
    private string Sibling(string ticket, string extension) => Path.Combine(Path.GetDirectoryName(_path)!, ".sincerus-" + ticket + extension);
    private string EntryPath(string kind) => kind switch
    {
        "lrc" => LyricTasks.SidecarLrcPath(_path),
        "translated_lrc" => LyricTasks.SidecarTranslatedLrcPath(_path),
        "pronunciation_lrc" => LyricTasks.SidecarPronunciationLrcPath(_path),
        _ => throw new InvalidDataException("invalid_proposal")
    };
    private string EntrySuffix(string kind) => kind switch
    {
        "lrc" => ".lrc",
        "translated_lrc" => ".tlrc",
        "pronunciation_lrc" => ".plrc",
        _ => throw new InvalidDataException("invalid_proposal")
    };
    private string EntryStaged(string kind) => Sibling(_intent.RestoreTicket ?? _intent.Ticket,
        EntrySuffix(kind) + (_intent.RestoreTicket == null ? ".tmp" : ".bak"));
    private string EntryBackup(string kind) => Sibling(_intent.Ticket,
        EntrySuffix(kind) + (_intent.RestoreTicket == null ? ".bak" : ".undo"));
    internal string AfterKey => _intent.AfterKey;
    internal string Ticket => _intent.Ticket;
    internal bool Journaled { get; private set; }
    private bool _replacementStarted;

    private AutomationFiles(string path, FileIntent intent, string? local = null)
    {
        if (intent.PathHash != Wire.Digest(path) || !Guid.TryParseExact(intent.Ticket, "N", out _) ||
            intent.RestoreTicket != null && !Guid.TryParseExact(intent.RestoreTicket, "N", out _))
            throw new InvalidDataException("file_identity_changed");
        _path = path;
        _intent = intent;
        _local = local;
    }

    internal static FileIntent? Original(sqlite3 db, string instance, string parent, int ordinal, int music)
    {
        var json = Scalar(db, """
            SELECT Intent FROM AutomationFileOperation WHERE InstanceId=? AND BatchId=? AND Ordinal=? AND MusicId=?
                AND Committed=1 AND Cleaned=1 AND Reversed=0
            """, instance, parent, ordinal, music);
        return json == null ? null : JsonSerializer.Deserialize(json, AutomationJson.Default.FileIntent);
    }

    internal static AutomationFiles? Prepare(FileStream current, string key, PlanItem plan, bool reverse,
        FileIntent? original, bool preview, CancellationToken token)
    {
        AudioTags.ValidateWritable(current);
        string path = current.Name;
#if LIBRARY_MSIX_TEST && !SINCERUS_CLI
        if (!preview) LibraryMsixHost.CheckSourceLock(path);
#endif
        var baseline = plan.Edit!.File!;
        string ticket = Guid.NewGuid().ToString("N");
        if (reverse)
        {
            if (original == null) return null;
            if (original.BeforeKey != plan.FileKey || original.BeforeHash != baseline.Hash ||
                key != original.AfterKey || AudioTags.Hash(current, token) != original.AfterHash)
                throw new InvalidDataException("file_changed");
            var undo = new AutomationFiles(path, new(ticket, original.Ticket, original.PathHash, key, original.AfterHash,
                original.BeforeKey, original.BeforeHash));
            undo.Verify(undo.Staged, original.BeforeKey, original.BeforeHash, token);
            return preview ? null : undo;
        }
        if (key != plan.FileKey || AudioTags.Hash(current, token) != baseline.Hash) throw new InvalidDataException("file_changed");
        var prepare = new AutomationFiles(path, new(ticket, null, Wire.Digest(path), key, baseline.Hash, "", ""));
        // 准备阶段不占用曲库。日志提交以前用内核删除标志保护副本，即使进程突然退出也能清理。
        var copy = CreateTemporary(prepare.Staged);
        try
        {
            AudioTags.Copy(current, copy, token);
            if (AudioTags.Hash(copy, token) != baseline.Hash) throw new InvalidDataException("file_changed");
            AudioTags.Edit(copy, path, plan.Proposal.Fields!, token);
            // 关闭最后的写句柄时 Windows 才保证自动时间戳可见。先显式固定，避免在日志和替换之间漂移。
            File.SetLastWriteTimeUtc(copy.SafeFileHandle, DateTime.UtcNow);
#if LIBRARY_MSIX_TEST && !SINCERUS_CLI
            if (Interlocked.Exchange(ref LibraryMsixHost.CrashDuringPreparation, 0) != 0) Environment.Exit(88);
#endif
            return new(path, prepare._intent with
            {
                AfterKey = AutomationIdentity.Stamp(copy, path, deletePending: true),
                AfterHash = AudioTags.Hash(copy, token)
            }) { _prepared = copy };
        }
        catch
        {
            copy.Dispose();
            throw;
        }
    }

    internal static AutomationFiles? PrepareLyrics(string audioPath, LyricsFileBaseline[] baselines,
        string[] contents, bool reverse, FileIntent? original, bool preview, CancellationToken token, string? local = null)
    {
        if (baselines.Length == 0 || baselines.Length != contents.Length)
            throw new InvalidDataException("invalid_proposal");
        string localRoot = local ?? AutomationIdentity.Local;
        string pathHash = Wire.Digest(audioPath);
        string ticket = Guid.NewGuid().ToString("N");
        if (reverse)
        {
            if (original == null) return null;
            if (original.TargetKind != "lyrics" || original.PathHash != pathHash || original.Entries is null || original.Entries.Length == 0)
                throw new InvalidDataException("file_changed");
            var undoEntries = new FileEntry[original.Entries.Length];
            var probe = new AutomationFiles(audioPath, original, local);
            for (int i = 0; i < original.Entries.Length; i++)
            {
                var orig = original.Entries[i];
                string target = probe.EntryPath(orig.Kind);
                if (orig.PathHash != Wire.Digest(target)) throw new InvalidDataException("file_identity_changed");
                probe.VerifyAt(target, target, orig.AfterKey, orig.AfterHash, token);
                if (orig.Existed)
                    probe.VerifyAt(probe.EntryBackup(orig.Kind), target, orig.BeforeKey, orig.BeforeHash, token);
                undoEntries[i] = new(orig.Kind, orig.PathHash, orig.Existed, orig.AfterKey, orig.AfterHash,
                    orig.BeforeKey, orig.BeforeHash);
            }
            var undoIntent = new FileIntent(ticket, original.Ticket, pathHash, "", "", "", "", "lyrics", undoEntries);
            return preview ? null : new(audioPath, undoIntent, local);
        }

        var entries = new FileEntry[baselines.Length];
        var tempStreams = new List<FileStream>(baselines.Length);
        var staging = new AutomationFiles(audioPath, new(ticket, null, pathHash, "", "", "", "", "lyrics", entries), local);
        try
        {
            for (int i = 0; i < baselines.Length; i++)
            {
                token.ThrowIfCancellationRequested();
                var baseline = baselines[i];
                string target = staging.EntryPath(baseline.Kind);
                string targetHash = Wire.Digest(target);
                string beforeKey = "";
                string beforeHash = "";
                if (baseline.Existed)
                {
                    if (!LibraryLocation.Exists(target)) throw new InvalidDataException("file_changed");
                    using var current = AutomationIdentity.HoldAudio(target, localRoot, out beforeKey);
                    AudioTags.ValidateWritable(current);
                    beforeHash = AudioTags.Hash(current, token);
                    if (beforeKey != baseline.BeforeKey || beforeHash != baseline.BeforeHash)
                        throw new InvalidDataException("file_changed");
                }
                else if (LibraryLocation.Exists(target))
                {
                    throw new InvalidDataException("source_changed");
                }

                string stagedPath = staging.EntryStaged(baseline.Kind);
                var copy = CreateTemporary(stagedPath);
                tempStreams.Add(copy);
                byte[] utf8 = new System.Text.UTF8Encoding(false).GetBytes(contents[i]);
                if (utf8.Length > Lyrics.LyricsParser.MaxContentLength) throw new InvalidDataException("too_large");
                copy.Write(utf8);
                copy.Flush(true);
                File.SetLastWriteTimeUtc(copy.SafeFileHandle, DateTime.UtcNow);
                string afterKey = AutomationIdentity.Stamp(copy, target, deletePending: true);
                string afterHash = AudioTags.Hash(copy, token);
                entries[i] = new(baseline.Kind, targetHash, baseline.Existed, beforeKey, beforeHash, afterKey, afterHash);
            }
            var result = new AutomationFiles(audioPath, staging._intent with { Entries = entries }, local);
            result._preparedEntries.AddRange(tempStreams);
            tempStreams.Clear();
            return result;
        }
        finally
        {
            foreach (var s in tempStreams) s.Dispose();
        }
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string name, uint access, uint share, IntPtr security,
        uint disposition, uint attributes, IntPtr template);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetFileInformationByHandle(SafeFileHandle handle, int informationClass, ref byte value, uint size);

    private static FileStream CreateTemporary(string path)
    {
        // GENERIC_READ | GENERIC_WRITE | DELETE, CREATE_NEW
        var handle = CreateFileW(path, 0xC0010000, 0, IntPtr.Zero, 1, 0x80, IntPtr.Zero);
        if (handle.IsInvalid) throw new IOException("CreateFile", new Win32Exception(Marshal.GetLastPInvokeError()));
        try
        {
            DeleteOnClose(handle, true);
            return new FileStream(handle, FileAccess.ReadWrite);
        }
        catch
        {
            handle.Dispose();
            throw;
        }
    }

    private static void DeleteOnClose(SafeFileHandle handle, bool enabled)
    {
        byte value = enabled ? (byte)1 : (byte)0;
        if (!SetFileInformationByHandle(handle, 4 /* FileDispositionInfo */, ref value, 1))
            throw new IOException("FileDispositionInfo", new Win32Exception(Marshal.GetLastPInvokeError()));
    }

    internal void Journal(sqlite3 db, string instance, string batch, int ordinal, int music)
    {
        if (IsLyrics)
        {
            foreach (var entry in _intent.Entries!)
            {
                string target = EntryPath(entry.Kind);
                if (entry.PathHash != Wire.Digest(target)) throw new InvalidDataException("file_identity_changed");
                if (_intent.RestoreTicket != null)
                {
                    VerifyAt(target, target, entry.BeforeKey, null);
                    if (entry.Existed) VerifyAt(EntryStaged(entry.Kind), target, entry.AfterKey, null);
                }
                else if (entry.Existed)
                {
                    VerifyAt(target, target, entry.BeforeKey, null);
                }
                else if (LibraryLocation.Exists(target))
                {
                    throw new InvalidDataException("source_changed");
                }
            }
        }
        else
        {
            Verify(_path, _intent.BeforeKey);
        }
        RequireOne(db, """
            INSERT INTO AutomationFileOperation(Ticket,InstanceId,BatchId,Ordinal,MusicId,Intent) VALUES(?,?,?,?,?,?)
            """, _intent.Ticket, instance, batch, ordinal, music, JsonSerializer.Serialize(_intent, AutomationJson.Default.FileIntent));
    }

    internal void MarkJournaled()
    {
        Journaled = true;
        if (_prepared != null)
        {
            try { DeleteOnClose(_prepared.SafeFileHandle, false); }
            finally
            {
                _prepared.Dispose();
                _prepared = null;
            }
        }
        foreach (var stream in _preparedEntries)
        {
            try { DeleteOnClose(stream.SafeFileHandle, false); }
            finally { stream.Dispose(); }
        }
        _preparedEntries.Clear();
    }

    internal void Swap(sqlite3 db, FileStream current, CancellationToken token)
    {
        if (IsLyrics)
        {
            SwapLyrics(db, token);
            return;
        }
        // 替换前复核身份。替换后重新打开实际路径，核对完整内容并禁止写入，直到数据库提交。
        Verify(_path, _intent.BeforeKey);
        Verify(Staged, _intent.AfterKey);
        if (LibraryLocation.Exists(Backup)) throw new InvalidDataException("backup_conflict");
        // 此前一直拒绝删除共享。只在即将原子替换时释放旧句柄，备份仍按原文件身份复核。
        token.ThrowIfCancellationRequested();
        current.Dispose();
        _replacementStarted = true;
        File.Replace(Staged, _path, Backup);
#if LIBRARY_MSIX_TEST && !SINCERUS_CLI
        if (Interlocked.Exchange(ref LibraryMsixHost.CrashAfterReplace, 0) != 0) Environment.Exit(87);
#endif
        _installed = AutomationIdentity.HoldAudio(_path, out string installedKey);
        if (installedKey != _intent.AfterKey || AudioTags.Hash(_installed, token) != _intent.AfterHash)
            throw new InvalidDataException("file_changed");
        Verify(Backup, _intent.BeforeKey);
        RequireOne(db, "UPDATE AutomationFileOperation SET Committed=1 WHERE Ticket=? AND Committed=0", _intent.Ticket);
        if (_intent.RestoreTicket != null)
            RequireOne(db, "UPDATE AutomationFileOperation SET Reversed=1 WHERE Ticket=? AND Committed=1 AND Reversed=0",
                _intent.RestoreTicket);
    }

    private void SwapLyrics(sqlite3 db, CancellationToken token)
    {
        var entries = _intent.Entries!;
        bool reverse = _intent.RestoreTicket != null;
        // Validate every entry before mutating the first file.
        foreach (var entry in entries)
        {
            string target = EntryPath(entry.Kind);
            string staged = EntryStaged(entry.Kind);
            string backup = EntryBackup(entry.Kind);
            if (LibraryLocation.Exists(backup)) throw new InvalidDataException("backup_conflict");
            if (reverse)
            {
                VerifyAt(target, target, entry.BeforeKey, entry.BeforeHash, token);
                if (entry.Existed) VerifyAt(staged, target, entry.AfterKey, entry.AfterHash, token);
            }
            else
            {
                if (entry.Existed) VerifyAt(target, target, entry.BeforeKey, entry.BeforeHash, token);
                else if (LibraryLocation.Exists(target)) throw new InvalidDataException("source_changed");
                VerifyAt(staged, target, entry.AfterKey, entry.AfterHash, token);
            }
        }

        token.ThrowIfCancellationRequested();
        _replacementStarted = true;
        foreach (var entry in entries)
        {
            string target = EntryPath(entry.Kind);
            string staged = EntryStaged(entry.Kind);
            string backup = EntryBackup(entry.Kind);
            if (reverse)
            {
                if (entry.Existed)
                {
                    File.Replace(staged, target, backup);
                    var restored = AutomationIdentity.HoldAudio(target, LocalRoot, out string restoredKey);
                    _installedEntries.Add(restored);
                    if (restoredKey != entry.AfterKey || AudioTags.Hash(restored, token) != entry.AfterHash)
                        throw new InvalidDataException("file_changed");
                    VerifyAt(backup, target, entry.BeforeKey, null);
                }
                else
                {
                    File.Move(target, backup, overwrite: false);
                    VerifyAt(backup, target, entry.BeforeKey, entry.BeforeHash, token);
                }
            }
            else
            {
                if (entry.Existed)
                {
                    File.Replace(staged, target, backup);
                    VerifyAt(backup, target, entry.BeforeKey, null);
                }
                else
                {
                    File.Move(staged, target, overwrite: false);
                }
                var installed = AutomationIdentity.HoldAudio(target, LocalRoot, out string installedKey);
                _installedEntries.Add(installed);
                if (installedKey != entry.AfterKey || AudioTags.Hash(installed, token) != entry.AfterHash)
                    throw new InvalidDataException("file_changed");
            }
        }
        RequireOne(db, "UPDATE AutomationFileOperation SET Committed=1 WHERE Ticket=? AND Committed=0", _intent.Ticket);
        if (reverse)
            RequireOne(db, "UPDATE AutomationFileOperation SET Reversed=1 WHERE Ticket=? AND Committed=1 AND Reversed=0",
                _intent.RestoreTicket);
    }

    internal void Finish(sqlite3 db, string instance)
    {
        if (_replacementStarted)
        {
            Recover(db, instance, _local);
            return;
        }
        // 调用 File.Replace 之前的取消、路径失效和冲突不需要恢复原件。
        Discard();
        RequireOne(db, "DELETE FROM AutomationFileOperation WHERE Ticket=? AND InstanceId=? AND Committed=0", Ticket, instance);
    }

    internal void Discard()
    {
        if (_prepared != null)
        {
            _prepared.Dispose();
            _prepared = null;
            return;
        }
        if (_preparedEntries.Count > 0)
        {
            foreach (var s in _preparedEntries) s.Dispose();
            _preparedEntries.Clear();
            return;
        }
        if (IsLyrics)
        {
            if (_intent.RestoreTicket == null && _intent.Entries != null)
                foreach (var entry in _intent.Entries)
                {
                    string staged = EntryStaged(entry.Kind);
                    if (LibraryLocation.Exists(staged))
                        DeleteVerifiedCopyAt(staged, EntryPath(entry.Kind), entry.AfterKey, entry.AfterHash, LocalRoot);
                }
            return;
        }
        if (_intent.RestoreTicket == null) DeleteVerifiedCopy(Staged, _intent.AfterKey, _intent.AfterHash);
    }

    // 核验和删除使用同一独占句柄。不能在关闭核验句柄后再按文件名删除，期间路径可能已被替换。
    private void DeleteVerifiedCopy(string path, string key, string hash) =>
        DeleteVerifiedCopyAt(path, _path, key, hash, LocalRoot);

    private static void DeleteVerifiedCopyAt(string path, string identityPath, string key, string hash, string localRoot)
    {
        if (!LibraryLocation.IsLocalFile(path, localRoot)) return;
        // GENERIC_READ | DELETE, OPEN_EXISTING, FILE_FLAG_OPEN_REPARSE_POINT
        using var handle = CreateFileW(path, 0x80010000, 0, IntPtr.Zero, 3, 0x00200000, IntPtr.Zero);
        if (handle.IsInvalid) throw new IOException("CreateFile", new Win32Exception(Marshal.GetLastPInvokeError()));
        using var stream = new FileStream(handle, FileAccess.Read);
        VerifyContentAt(stream, path, identityPath, key, hash, default);
        DeleteOnClose(handle, true);
    }

    private void Verify(string file, string key, string? hash = null, CancellationToken token = default) =>
        VerifyAt(file, _path, key, hash, token);

    private void VerifyAt(string file, string identityPath, string key, string? hash, CancellationToken token = default)
    {
        if (!LibraryLocation.Exists(file)) throw new InvalidDataException("backup_missing");
        using var stream = AutomationIdentity.HoldAudio(file, LocalRoot, out _);
        VerifyContentAt(stream, file, identityPath, key, hash, token);
    }

    private static void VerifyContentAt(FileStream stream, string file, string identityPath, string key, string? hash, CancellationToken token)
    {
        AudioTags.ValidateWritable(stream);
        if (AutomationIdentity.Stamp(stream, identityPath) != key || hash != null && AudioTags.Hash(stream, token) != hash)
            throw new InvalidDataException(file == identityPath ? "file_changed" : "backup_changed");
    }

    // 只根据已落盘的 SQLite 决定恢复方向。即使 COMMIT 的调用方没有收到成功返回也不猜测。
    internal static void Recover(sqlite3 db, string instance, string? local = null)
    {
        using var row = new BatchSql(db, """
            SELECT o.Ticket,o.Intent,o.Committed,m.Path FROM AutomationFileOperation o
            LEFT JOIN Music m ON m.Id=o.MusicId WHERE o.InstanceId=? AND o.Cleaned=0
            """, instance);
        if (!row.Next()) return;
        var intent = JsonSerializer.Deserialize(row.Text(1)!, AutomationJson.Default.FileIntent);
        if (intent == null || row.Text(0) != intent.Ticket || !Guid.TryParseExact(intent.Ticket, "N", out _))
            throw new InvalidDataException("recovery_required");
        // 已提交的正向原件留作撤销。已提交的逆向操作只剩清理，失败也不能再回滚或阻塞曲库。
        if (row.Number(2) != 0)
        {
            bool cleaned = intent.RestoreTicket == null || TryRemoveUndoFile(row.Text(3), intent, local);
            RequireOne(db, "UPDATE AutomationFileOperation SET Cleaned=? WHERE Ticket=?", cleaned ? 1 : 2, intent.Ticket);
            return;
        }
        if (row.Text(3) is not { } path) throw new InvalidDataException("recovery_required");
        var files = new AutomationFiles(Path.GetFullPath(path), intent, local);
        if (files.IsLyrics)
        {
            files.RecoverLyricsUncommitted();
            RequireOne(db, "DELETE FROM AutomationFileOperation WHERE Ticket=? AND Committed=0", intent.Ticket);
            return;
        }
        bool rolledBack = LibraryLocation.Exists(files.Backup);
        if (rolledBack)
        {
            files.Verify(files.Backup, intent.BeforeKey, intent.BeforeHash);
            if (LibraryLocation.Exists(files._path))
            {
                files.Verify(files._path, intent.AfterKey, intent.AfterHash);
                if (LibraryLocation.Exists(files.Staged)) throw new InvalidDataException("recovery_required");
                File.Replace(files.Backup, files._path, files.Staged);
            }
            else File.Move(files.Backup, files._path);
        }
        // 若经核验的待装文件仍在原位且没有备份，替换尚未发生或已回滚。
        // 不要求用户后来移动的原曲必须回到旧路径。其余情况仍须验证恢复后的原件。
        if (rolledBack || !LibraryLocation.Exists(files.Staged))
            files.Verify(files._path, intent.BeforeKey, intent.BeforeHash);
        else if (intent.RestoreTicket != null)
            files.Verify(files.Staged, intent.AfterKey, intent.AfterHash);
        files.Discard();
        RequireOne(db, "DELETE FROM AutomationFileOperation WHERE Ticket=? AND Committed=0", intent.Ticket);
    }

    private void RecoverLyricsUncommitted()
    {
        var entries = _intent.Entries ?? throw new InvalidDataException("recovery_required");
        bool reverse = _intent.RestoreTicket != null;
        for (int i = entries.Length - 1; i >= 0; i--)
        {
            var entry = entries[i];
            string target = EntryPath(entry.Kind);
            string staged = EntryStaged(entry.Kind);
            string backup = EntryBackup(entry.Kind);
            if (reverse)
            {
                if (LibraryLocation.Exists(backup))
                {
                    VerifyAt(backup, target, entry.BeforeKey, entry.BeforeHash);
                    if (entry.Existed)
                    {
                        if (LibraryLocation.Exists(target))
                        {
                            VerifyAt(target, target, entry.AfterKey, entry.AfterHash);
                            if (LibraryLocation.Exists(staged)) throw new InvalidDataException("recovery_required");
                            File.Replace(backup, target, staged);
                        }
                        else File.Move(backup, target);
                    }
                    else
                    {
                        if (LibraryLocation.Exists(target)) throw new InvalidDataException("recovery_required");
                        File.Move(backup, target);
                    }
                }
                VerifyAt(target, target, entry.BeforeKey, entry.BeforeHash);
                if (entry.Existed) VerifyAt(staged, target, entry.AfterKey, entry.AfterHash);
            }
            else
            {
                if (entry.Existed)
                {
                    if (LibraryLocation.Exists(backup))
                    {
                        VerifyAt(backup, target, entry.BeforeKey, entry.BeforeHash);
                        if (LibraryLocation.Exists(target))
                        {
                            VerifyAt(target, target, entry.AfterKey, entry.AfterHash);
                            if (LibraryLocation.Exists(staged)) throw new InvalidDataException("recovery_required");
                            File.Replace(backup, target, staged);
                        }
                        else File.Move(backup, target);
                    }
                    if (LibraryLocation.Exists(target))
                        VerifyAt(target, target, entry.BeforeKey, entry.BeforeHash);
                }
                else
                {
                    if (LibraryLocation.Exists(target))
                        DeleteVerifiedCopyAt(target, target, entry.AfterKey, entry.AfterHash, LocalRoot);
                }
                if (LibraryLocation.Exists(staged))
                    DeleteVerifiedCopyAt(staged, target, entry.AfterKey, entry.AfterHash, LocalRoot);
            }
        }
    }

    private static bool TryRemoveUndoFile(string? path, FileIntent intent, string? local = null)
    {
        if (path == null) return false;
        try
        {
            var files = new AutomationFiles(Path.GetFullPath(path), intent, local);
            if (files.IsLyrics)
            {
                if (intent.Entries == null) return false;
                bool allClean = true;
                foreach (var entry in intent.Entries)
                {
                    string undoFile = files.EntryBackup(entry.Kind);
                    if (!LibraryLocation.Exists(undoFile)) continue;
                    try { DeleteVerifiedCopyAt(undoFile, files.EntryPath(entry.Kind), entry.BeforeKey, entry.BeforeHash, files.LocalRoot); }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException
                        or ArgumentException or NotSupportedException or Win32Exception)
                    {
                        allClean = false;
                    }
                }
                return allClean;
            }
            if (!LibraryLocation.Exists(files.Backup)) return true;
#if LIBRARY_MSIX_TEST && !SINCERUS_CLI
            using var occupied = LibraryMsixHost.OccupyUndoFile(files.Backup);
#endif
            files.DeleteVerifiedCopy(files.Backup, intent.BeforeKey, intent.BeforeHash);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException
            or ArgumentException or NotSupportedException or Win32Exception)
        {
            // 无法证明仍为该次撤销产生的文件时原样保留，批次和请求查询均提示用户。
            return false;
        }
    }

    internal static void RetryCleanup(sqlite3 db, string instance, string? justRecovered)
    {
        // 每次只核验四份文件，先取尝试次数少的记录。关闭游标再更新排序键，避免重复访问或漏项。
        List<(string Ticket, string Json, string? Path)> pending = [];
        using (var row = new BatchSql(db, """
            SELECT o.Ticket,o.Intent,m.Path FROM AutomationFileOperation o LEFT JOIN Music m ON m.Id=o.MusicId
            WHERE o.InstanceId=? AND o.Committed=1 AND o.Cleaned=2 AND o.Ticket IS NOT ?
            ORDER BY o.CleanupAttempts,o.rowid LIMIT ?
            """, instance, justRecovered, justRecovered == null ? 4 : 3))
            while (row.Next()) pending.Add((row.Text(0)!, row.Text(1)!, row.Text(2)));
        foreach (var entry in pending)
        {
            FileIntent? intent = null;
            try { intent = JsonSerializer.Deserialize(entry.Json, AutomationJson.Default.FileIntent); }
            catch (JsonException) { }
            bool cleaned = intent?.RestoreTicket != null && entry.Ticket == intent.Ticket && TryRemoveUndoFile(entry.Path, intent);
            RequireOne(db, """
                UPDATE AutomationFileOperation SET CleanupAttempts=CleanupAttempts+1, Cleaned=?
                WHERE Ticket=? AND Cleaned=2
                """, cleaned ? 1 : 2, entry.Ticket);
        }
    }
}
