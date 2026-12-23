using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using SQLite;
using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.Services.Automation;
using WinUIMusicPlayer.ViewModel;
using WinUIMusicPlayer.Utils;

namespace WinUIMusicPlayer.ViewModel
{
    public sealed partial class MusicMetadataEditorViewModel
    {
        private readonly HashSet<string> _edited = [];
        internal static readonly ConditionalWeakTable<Music, string[]> Edits = new();

        partial void TrackEdits()
        {
            Draft.PropertyChanged += (_, args) =>
            {
                if (_loadingTags || args.PropertyName is not { } name) return;
                foreach (string field in LibraryReader.Fields)
                    if (MetadataEdits.Column(field).Equals(name, StringComparison.OrdinalIgnoreCase)) _edited.Add(field);
            };
        }

        partial void ResetEdits() => _edited.Clear();

        partial void CheckManualEdits(ref bool touched) => touched = _edited.Count != 0;

        partial void IncludeEdits(Music snapshot)
        {
            if (_edited.Count != 0) Edits.Add(snapshot, [.. _edited]);
        }
    }
}

namespace WinUIMusicPlayer.Services
{
    public partial class MusicDatabaseService
    {
        internal async Task<IDisposable> EnterAutomationMetadataAsync(CancellationToken token)
        {
            await _metadataGate.WaitAsync(token).ConfigureAwait(false);
            return new MetadataReservation(_metadataGate);
        }

        private sealed class MetadataReservation(SemaphoreSlim gate) : IDisposable
        {
            public void Dispose() => gate.Release();
        }

        static partial void ObserveManualFields(SQLiteConnection db, Music draft)
        {
            if (!MusicMetadataEditorViewModel.Edits.TryGetValue(draft, out string[]? fields)) return;
            foreach (string field in fields) ProtectField(db, draft.Id, field);
        }

        private static void ProtectField(SQLiteConnection db, int id, string field) =>
            db.Execute("""
                INSERT INTO AutomationFieldState(MusicId,FieldKey,Generation,Protected) VALUES(?,?,1,1)
                ON CONFLICT(MusicId,FieldKey) DO UPDATE SET CurrentChangeId=NULL,Generation=Generation+1,Protected=1
                """, id, field);

        // 只剥离尚属自动补全的值。用户修改过的列已由触发器或显式草稿移交。
        static partial void RestoreFileTags(SQLiteConnection db, PendingMetadataWrite request)
        {
            using var row = new BatchSql(db.Handle, """
                SELECT s.FieldKey,s.FileValue,s.FileKey,s.FileFallback FROM AutomationFieldState s
                WHERE s.MusicId=? AND s.CurrentChangeId IS NOT NULL
                """, request.MusicId);
            string? current = null;
            List<string>? preserved = null;
            while (row.Next())
            {
                current ??= AutomationIdentity.Key(request.Path) +
                    FormattableString.Invariant($"|{request.FileLength}|{request.FileLastWriteTicks}");
                if (row.Text(2) != current) throw new InvalidOperationException("MusicMetadataConflict");
                string text = row.Text(1) ?? "";
                string field = row.Text(0)!;
                (preserved ??= []).Add(field);
                switch (field)
                {
                    case "title": request.Title = row.Number(3) != 0 ? "" : text; break;
                    case "artist": request.Author = text; break;
                    case "album": request.Album = text; break;
                    case "year": request.Year = (int)row.Number(1); break;
                    case "diskNumber": request.DiskNumber = (int)row.Number(1); break;
                    case "trackNumber": request.TrackNumber = (int)row.Number(1); break;
                    case "albumArtist": request.AlbumArtist = text; break;
                    case "genre": request.Genre = text; break;
                    case "composer": request.Composer = text; break;
                    case "lyricist": request.Lyricist = text; break;
                    case "conductor": request.Conductor = text; break;
                    case "catalogNumber": request.CatalogNumber = text; break;
                }
            }
            request.PreserveFileFields = preserved == null ? null : string.Join(',', preserved);
        }

        static partial void ConfirmFileTags(SQLiteConnection db, PendingMetadataWrite request, long writtenLength)
            => ConfirmOwnedFile(db, request.MusicId, request.Path, request.FileLength, request.FileLastWriteTicks, writtenLength);

        // 仅播放器自己成功写回后推进基线。卷、文件 ID、写前长度和时间必须仍与原补丁一致。
        private static bool ConfirmOwnedFile(SQLiteConnection db, int id, string path, long length, long ticks, long writtenLength)
        {
            if (db.ExecuteScalar<int>("SELECT EXISTS(SELECT 1 FROM AutomationFieldState WHERE MusicId=? AND CurrentChangeId IS NOT NULL)", id) == 0)
                return false;
            try
            {
                using var audio = AutomationIdentity.HoldAudio(path, out string current);
                if (audio.Length != writtenLength) return false;
                string previous = AutomationIdentity.Key(path) + FormattableString.Invariant($"|{length}|{ticks}");
                return db.Execute("""
                    UPDATE AutomationFieldState SET FileKey=? WHERE MusicId=? AND FileKey=? AND CurrentChangeId IS NOT NULL
                    """, current, id, previous) > 0;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException)
            {
                // 文件已经写完，不能重新排队。保留旧身份，后续扫描或撤销仍需核对。
                return false;
            }
        }

        static partial void PreserveAutomationFields(SQLiteConnection db, Music scanned) =>
            PreserveOwnedTags(db, scanned, false);

        private static void PreserveOwnedTags(SQLiteConnection db, Music scanned, bool additionalOnly)
        {
            using var row = new BatchSql(db.Handle, """
                SELECT s.FieldKey,c.AfterValue,s.FileKey,s.FileValue,s.FileFallback,m.Path FROM AutomationFieldState s
                JOIN Music m ON m.Id=s.MusicId
                JOIN AutomationChange c ON c.ChangeId=s.CurrentChangeId WHERE s.MusicId=?
                """, scanned.Id);
            string? key = null;
            while (row.Next())
            {
                if (key == null)
                {
                    try { using var audio = AutomationIdentity.HoldAudio(scanned.Path, out key); }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
                    {
                        // 无法确认文件身份时不允许扫描以空标签清除现有补丁。
                        throw new IOException("Could not verify scanned media.", ex);
                    }
                    // 扫描按 OrdinalIgnoreCase 复用 Id。让重绑定触发器推进代次，保留同一物理文件的写回保护。
                    // 每个字段还会单独核对 FileKey，不匹配的在更新前解除归属。
                    if (!additionalOnly && row.Text(5) is { } path && path != scanned.Path &&
                        string.Equals(path, scanned.Path, StringComparison.OrdinalIgnoreCase))
                        db.Execute("INSERT INTO AutomationGroupMutation(MusicId) VALUES(?)", scanned.Id);
                }
                string field = row.Text(0)!;
                if (additionalOnly && Array.IndexOf(MetadataEdits.Additional, field) < 0) continue;
                if (key != row.Text(2))
                {
                    ProtectField(db, scanned.Id, field);
                    continue;
                }
                string text = row.Text(1)!;
                string baseline = row.Text(3) ?? "";
                bool Matches(string value) => value == baseline || value == text ||
                    string.IsNullOrWhiteSpace(value) && string.IsNullOrWhiteSpace(baseline);
                // 核对原始标签与扫描展示形式。占位文本和编码修复都不能被当成人工改写。
                bool MatchesDisplay(string value, string fallback) =>
                    Matches(value) || value == ToolUtils.ScannedTag(baseline, fallback);
                switch (field)
                {
                    case "title" when MatchesDisplay(scanned.Title, "") || scanned.TitleFromFileName == true && row.Number(4) == 1:
                        scanned.Title = text;
                        scanned.TitleFromFileName = false;
                        break;
                    case "artist" when MatchesDisplay(scanned.Author, ToolUtils.MissingArtist): scanned.Author = text; break;
                    case "album" when MatchesDisplay(scanned.Album, ToolUtils.MissingAlbum): scanned.Album = text; break;
                    case "year" when scanned.Year == row.Number(3) || scanned.Year == row.Number(1): scanned.Year = int.Parse(text); break;
                    case "diskNumber" when scanned.DiskNumber == row.Number(3) || scanned.DiskNumber == row.Number(1): scanned.DiskNumber = int.Parse(text); break;
                    case "trackNumber" when scanned.TrackNumber == row.Number(3) || scanned.TrackNumber == row.Number(1): scanned.TrackNumber = int.Parse(text); break;
                    case "albumArtist" when Matches(scanned.AlbumArtist): scanned.AlbumArtist = text; break;
                    case "genre" when Matches(scanned.Genre): scanned.Genre = text; break;
                    case "composer" when Matches(scanned.Composer): scanned.Composer = text; break;
                    case "lyricist" when Matches(scanned.Lyricist): scanned.Lyricist = text; break;
                    case "conductor" when Matches(scanned.Conductor): scanned.Conductor = text; break;
                    case "catalogNumber" when Matches(scanned.CatalogNumber): scanned.CatalogNumber = text; break;
                    default: ProtectField(db, scanned.Id, field); break;
                }
            }
        }
    }
}
