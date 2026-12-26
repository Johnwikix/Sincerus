using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;
using SQLitePCL;
using WinUIMusicPlayer.Utils;
using Entry = WinUIMusicPlayer.Utils.MusicPlaylistFile.Entry;

namespace WinUIMusicPlayer.Services.Automation;

internal static partial class AutomationPlaylistEdits
{
    internal readonly record struct Match(int MusicId, int SongId);
    internal sealed class ImportPlan(List<Entry> entries)
    {
        internal List<Entry> Entries { get; set; } = entries;
        internal bool Replace { get; init; }
        internal (int Id, string? Revision)? Source { get; set; }
        internal Dictionary<string, List<Entry>> Sheets { get; } = new(StringComparer.OrdinalIgnoreCase);
        internal Dictionary<string, (long Length, long WriteTime)> Readable { get; } = new(StringComparer.OrdinalIgnoreCase);
        internal Dictionary<string, string?> Cues { get; } = new(StringComparer.OrdinalIgnoreCase);
        internal Func<Entry, int?, Match?>? ResolveExternal { get; set; }
        internal Func<int, bool>? Cached { get; set; }
        internal Func<Entry, bool>? CanResolve { get; set; }
        internal Func<PlaylistImportInfo, System.Threading.Tasks.Task>? Publish { get; set; }
    }

    internal static void Prepare(Query query, CollectionOperation op, CancellationToken token)
    {
        if (query.Playlist is not { Action: "import-m3u8" } command) return;
        string? directory = op.InputPath != null ? Path.GetDirectoryName(op.InputPath) : ValidateBaseDirectory(command.BaseDirectory);
        ImportPlan plan;
        try
        {
            plan = new(MusicPlaylistFile.ParseWithBaseDirectory(op.Input!, directory, token))
            {
                Replace = command.OnConflict == "replace"
            };
        }
        catch (FormatException ex) { throw new InvalidDataException("invalid_m3u8", ex); }
        op.State = plan;
    }

    internal static void VerifyPreparedAudio(ImportPlan plan, string path)
    {
        if (!plan.Readable.TryGetValue(path, out var expected) || !IsSafeAutomationLocalPath(path))
            throw new InvalidDataException("state_conflict");
        try
        {
            var file = new FileInfo(path);
            if (file.Exists && (file.Length, file.LastWriteTimeUtc.Ticks) == expected) return;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new InvalidDataException("state_conflict", ex);
        }
        throw new InvalidDataException("state_conflict");
    }

    internal static void PrepareMedia(CollectionOperation op, CancellationToken token)
    {
        if (op.State is not ImportPlan plan) return;
        HashSet<string> seen = new(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in plan.Entries)
        {
            token.ThrowIfCancellationRequested();
            if (MusicPlaylistFile.IsRemote(entry.Path)) continue;
            if (entry.IsCueSheet) ReadCue(entry.Path);
            else if (entry.TryGetCue(out _, out string sheet) && (entry.CueStart != null || entry.CueStop != null))
                ReadCue(sheet);
            if (entry.IsCueSheet || !MusicFileTypes.Contains(Path.GetExtension(entry.Path)) ||
                !seen.Add(entry.Path) || !IsSafeAutomationLocalPath(entry.Path)) continue;
            try
            {
                using var stream = File.Open(entry.Path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                if (stream.ReadByte() >= 0) plan.Readable.Add(entry.Path, (stream.Length, File.GetLastWriteTimeUtc(stream.SafeFileHandle).Ticks));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException) { }
        }

        void ReadCue(string path)
        {
            if (!plan.Cues.TryAdd(path, null) || !IsSafeAutomationLocalPath(path)) return;
            try
            {
                using var stream = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read);
                if (stream.Length is > 0 and <= 1024 * 1024) plan.Cues[path] = Convert.ToHexString(SHA256.HashData(stream));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException) { }
        }
    }

    // 预读来源后，宿主可能还要准备媒体标签和 CUE。若此时用户手工改了歌单，不能凭旧确认覆盖新内容。
    internal static void CaptureSource(sqlite3 db, CollectionOperation op, CancellationToken token)
    {
        var plan = (ImportPlan)op.State!;
        using var row = new BatchSql(db, "SELECT PlaylistId,FileHash FROM M3u8ImportSource WHERE PathKey=?", op.InputPath!.ToUpperInvariant());
        if (!row.Next(token))
        {
            plan.Source = (0, null);
            return;
        }

        int id = row.Int(0);
        plan.Source = (id, Revision(db, id, token));
        bool same = row.Text(1) == op.InputHash;
        if (!same && plan.Replace) return;

        // 相同来源只修复仍缺失的条目。拒绝替换时也需探测远程缓存，用于统计现有不可用项。
        plan.Entries = [];
        foreach (var existing in AutomationCollectionQueries.ReadEntryDetails(db, id, token))
        {
            if (existing.M3u8Path is not { } path) continue;
            if (existing.IsMissing && existing.MusicSourceId != 0 ||
                same && (existing.IsUnavailable || existing.RequestedMusicId == null))
                plan.Entries.Add(new(path, existing.M3u8ExtInfo, existing.M3u8Cue, existing.M3u8CueStart, existing.M3u8CueStop));
        }
    }

    private static PlaylistResult Import(sqlite3 db, PlaylistCommand command, CollectionOperation op, CancellationToken token)
    {
        var plan = (ImportPlan)op.State!;
        string? path = op.InputPath;
        string? pathKey = path?.ToUpperInvariant();
        string name = path == null ? command.Name!.Trim() : Path.GetFileNameWithoutExtension(path);
        int id = 0;
        bool same = false;
        string? baseline = null;
        if (pathKey != null)
        {
            using var source = new BatchSql(db, """
                SELECT p.Id,p.Name,i.FileHash,i.ImportedMembers FROM M3u8ImportSource i
                JOIN PlayList p ON p.Id=i.PlaylistId WHERE i.PathKey=?
                """, pathKey);
            if (source.Next(token))
            {
                id = source.Int(0);
                name = source.Text(1) ?? "";
                same = source.Text(2) == op.InputHash;
                baseline = source.Text(3);
            }
        }

        PlaylistResult Result(string status, int total, int missing, string? reason = null) =>
            new("import-m3u8", Import: new(path == null ? "text" : "file", status, id, name, total, missing, path, reason));

        bool changedDuringImport = plan.Source is { } original &&
            (original.Id != id || id != 0 && original.Revision != Revision(db, id, token));
        if (id == 0 && changedDuringImport) return Result("conflict", 0, 0, "ChangedDuringImport");
        var missing = new List<AutomationCollectionQueries.EntryDetailRow>();
        int existingCount = 0;
        if (id != 0)
        {
            foreach (var row in AutomationCollectionQueries.ReadEntryDetails(db, id, token))
            {
                existingCount++;
                if (row.M3u8Path != null && (row.IsUnavailable || row.RequestedMusicId == null ||
                    row.IsMissing && row.MusicSourceId != 0 && plan.Cached?.Invoke(row.MusicId) != true))
                    missing.Add(row);
            }
            string? block = RemoteBlock(db, id);
            if (same && (missing.Count == 0 || block != null || changedDuringImport)) return Result("unchanged", existingCount, missing.Count);
            if (!same && block != null) return Result("conflict", existingCount, missing.Count, block);
            if (changedDuringImport) return Result("conflict", existingCount, missing.Count, "ChangedDuringImport");
            if (!same && command.OnConflict != "replace") return Result("declined", existingCount, missing.Count);
        }

        var entries = same
            ? missing.Select(row => new Entry(row.M3u8Path!, row.M3u8ExtInfo, row.M3u8Cue, row.M3u8CueStart, row.M3u8CueStop)).ToList()
            : plan.Entries;
        var lookup = new ImportLookup(db, plan, entries, token);
        if (same)
        {
            // 只修复仍保留的不可用项，保留可能存在的手工顺序和原条目 ID。
            bool clean = baseline == Fingerprint(db, id, token);
            int unresolved = missing.Count;
            bool changed = false;
            Dictionary<int, List<int>>? inserted = null;
            for (int i = 0; i < missing.Count; i++)
            {
                token.ThrowIfCancellationRequested();
                var row = missing[i];
                var entry = entries[i];
                if (row.RequestedMusicId == null && entry.IsCueSheet && plan.Sheets.TryGetValue(entry.Path, out var tracks) && tracks.Count > 0)
                {
                    unresolved--;
                    for (int j = 0; j < tracks.Count; j++)
                    {
                        token.ThrowIfCancellationRequested();
                        var track = tracks[j];
                        var match = lookup.Resolve(track);
                        if (match == null) unresolved++;
                        if (j == 0)
                        {
                            BatchSql.RequireOne(db, """
                                UPDATE PlayListMusic SET MusicId=?,SongId=?,RequestedMusicId=?,M3u8Path=?,M3u8ExtInfo=?,
                                    M3u8Cue=?,M3u8CueStart=?,M3u8CueStop=? WHERE PlayListId=? AND Id=?
                                """, match?.MusicId ?? 0, match?.SongId ?? 0, match?.MusicId, track.Path, track.ExtInfo,
                                track.Cue, track.CueStart, track.CueStop, id, row.EntryId);
                        }
                        else
                        {
                            int added = InsertMember(db, id, row.EntryOrder, track, match);
                            inserted ??= [];
                            if (!inserted.TryGetValue(row.EntryId, out var extra)) inserted[row.EntryId] = extra = [];
                            extra.Add(added);
                            existingCount++;
                        }
                    }
                    changed = true;
                }
                else if (lookup.Resolve(entry, row.RequestedMusicId) is { } found)
                {
                    BatchSql.RequireOne(db, """
                        UPDATE PlayListMusic SET MusicId=?1,SongId=?2,RequestedMusicId=?1 WHERE PlayListId=?3 AND Id=?4
                        """, found.MusicId, found.SongId, id, row.EntryId);
                    unresolved--;
                    changed = true;
                }
            }
            if (inserted != null)
            {
                var addedIds = inserted.Values.SelectMany(list => list).ToHashSet();
                var order = new List<int>(existingCount);
                using var rows = new BatchSql(db, "SELECT Id FROM PlayListMusic WHERE PlayListId=? ORDER BY [Order] DESC,Id", id);
                while (rows.Next(token))
                {
                    int member = rows.Int(0);
                    if (addedIds.Contains(member)) continue;
                    order.Add(member);
                    if (inserted.TryGetValue(member, out var extra)) order.AddRange(extra);
                }
                Reorder(db, id, order, token);
            }
            if (!changed) return Result("unchanged", existingCount, unresolved);
            if (clean) BatchSql.RequireOne(db, "UPDATE M3u8ImportSource SET ImportedMembers=? WHERE PlaylistId=?",
                Fingerprint(db, id, token), id);
            AdvanceRevision(db);
            return Result("updated", existingCount, unresolved);
        }

        if (plan.Sheets.Count != 0)
        {
            List<Entry> expanded = new(entries.Count);
            foreach (var entry in entries)
            {
                if (entry.IsCueSheet && plan.Sheets.TryGetValue(entry.Path, out var tracks)) expanded.AddRange(tracks);
                else expanded.Add(entry);
            }
            entries = expanded;
        }
        bool create = id == 0;
        if (create) id = InsertPlaylist(db, name, imported: true);
        else
        {
            RecordRemovals(db, id, null);
            BatchSql.Execute(db, "DELETE FROM PlayListMusic WHERE PlayListId=?", id);
            AdvanceRevision(db);
        }
        int unavailable = 0;
        for (int i = 0; i < entries.Count; i++)
        {
            token.ThrowIfCancellationRequested();
            var entry = entries[i];
            var match = lookup.Resolve(entry);
            if (match == null) unavailable++;
            InsertMember(db, id, entries.Count - i, entry, match);
        }
        if (pathKey != null)
        {
            BatchSql.RequireOne(db, """
                INSERT INTO M3u8ImportSource(PathKey,PlaylistId,FileHash,ImportedMembers) VALUES(?,?,?,?)
                ON CONFLICT(PathKey) DO UPDATE SET FileHash=excluded.FileHash,ImportedMembers=excluded.ImportedMembers
                """, pathKey, id, op.InputHash, Fingerprint(db, id, token));
        }
        return Result(create ? "imported" : "updated", entries.Count, unavailable);
    }

    private static int InsertMember(sqlite3 db, int id, int order, Entry entry, Match? match)
    {
        BatchSql.RequireOne(db, """
            INSERT INTO PlayListMusic(PlayListId,[Order],MusicId,SongId,RequestedMusicId,M3u8Path,M3u8ExtInfo,M3u8Cue,M3u8CueStart,M3u8CueStop)
            VALUES(?,?,?,?,?,?,?,?,?,?)
            """, id, order, match?.MusicId ?? 0, match?.SongId ?? 0, match?.MusicId,
            entry.Path, entry.ExtInfo, entry.Cue, entry.CueStart, entry.CueStop);
        return checked((int)raw.sqlite3_last_insert_rowid(db));
    }

    // 与播放器 M3u8ImportStore 的冲突条件及成员指纹兼容。
    private static string? RemoteBlock(sqlite3 db, int id) => BatchSql.Scalar(db, """
        SELECT CASE WHEN EXISTS(SELECT 1 FROM RemoteSyncPlaylistBinding WHERE LocalId=?1 AND DeleteRequested=1)
            OR EXISTS(SELECT 1 FROM RemoteSyncOperation o JOIN RemoteSyncPlaylistBinding b
                ON b.LocalId=o.LocalId AND b.AccountKey=o.AccountKey
                WHERE o.LocalId=?1 AND b.Detached=0 AND o.Attempted=1 AND o.Resolution=0
                    AND o.Kind IN ('Create','Member','VerificationAdd','Delete')) THEN 'RemoteOperationPending'
            WHEN EXISTS(SELECT 1 FROM RemoteSyncPlaylistBinding b
                WHERE b.LocalId=?1 AND b.Detached=0 AND b.RemoteGuid<>''
                AND (b.VerificationPending=1 OR b.AddPermission=4 OR EXISTS(
                    SELECT 1 FROM RemoteSyncOperation o WHERE o.AccountKey=b.AccountKey AND o.LocalId=b.LocalId
                    AND o.Kind='Unavailable'))) THEN 'RemoteUnavailable' END
        """, id);

    private static string Fingerprint(sqlite3 db, int id, CancellationToken token)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        using var row = new BatchSql(db, """
            SELECT Id,[Order],MusicId,RequestedMusicId FROM PlayListMusic WHERE PlayListId=? ORDER BY [Order] DESC,Id
            """, id);
        Span<byte> buffer = stackalloc byte[16];
        while (row.Next(token))
        {
            for (int i = 0; i < 4; i++) BinaryPrimitives.WriteInt32LittleEndian(buffer[(i * 4)..], row.Int(i));
            hash.AppendData(buffer);
        }
        return Convert.ToHexString(hash.GetHashAndReset());
    }
}
