#if LIBRARY_MSIX_TEST
using System;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using SQLite;
using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.Services.Automation;
using WinUIMusicPlayer.Services.Llm;
using WinUIMusicPlayer.Services.Lyrics;
using WinUIMusicPlayer.Utils;
using WinUIMusicPlayer.ViewModel;

namespace WinUIMusicPlayer.Services;

internal static partial class LibraryMsixHost
{
    private static IDisposable? _gate;
    private static string? _waiting;
    private static int _tryRename;
    private static int _lockUndo;

    internal static FileStream? OccupyUndoFile(string path) =>
        Interlocked.Exchange(ref _lockUndo, 0) == 0 ? null : File.Open(path, FileMode.Open, FileAccess.Read, FileShare.None);

    internal static CancellationTokenRegistration ObserveWaitingClient(CancellationToken token)
    {
        if (Volatile.Read(ref _waiting) is not { } path) return default;
        var registration = token.Register(() => File.WriteAllText(path + ".cancelled", "cancelled"));
        File.WriteAllText(path, "waiting");
        return registration;
    }

    private static void ReleaseGate()
    {
        Volatile.Write(ref _waiting, null);
        Interlocked.Exchange(ref _gate, null)?.Dispose();
    }

    internal static void CheckSourceLock(string path)
    {
        if (Interlocked.Exchange(ref _tryRename, 0) == 0) return;
        try { File.Move(path, path + ".renamed"); }
        catch (IOException ex) when ((ex.HResult & 0xffff) == 32)
        {
            File.AppendAllText(Path.Combine(AutomationIdentity.Local, "rename.log"), "blocked\n");
            return;
        }
        File.Move(path + ".renamed", path);
        throw new Exception("Rename succeeded while preparing the file");
    }

    private static async Task CheckPublicationAsync(SQLiteAsyncConnection db, BatchEngine engine)
    {
        var delta = await LibraryChanges.ReadAsync(db) ?? throw new Exception("No publication snapshot");
        int published = 0;
        foreach (var row in delta.Tracks)
        {
            if (!engine.ChangedTracks.Contains(row.Id)) continue;
            var playing = new Music { Id = row.Id, Path = row.Path, SourceId = row.SourceId, Duration = TimeSpan.FromMinutes(11) };
            AppViewModel.ReconcilePlaybackTrack(playing, row);
            if (playing.Title != row.Title || playing.Album != row.Album || playing.Author != row.Author ||
                playing.SongId != row.SongId || playing.MetadataRevision != row.MetadataRevision || playing.Year != row.Year ||
                playing.TrackNumber != row.TrackNumber || playing.DiskNumber != row.DiskNumber ||
                AdditionalMusicMetadata.From(playing) != AdditionalMusicMetadata.From(row) ||
                playing.Duration != TimeSpan.FromMinutes(11))
                throw new Exception("Playback publication lost metadata or changed the active session");
            published++;
            File.AppendAllText(Path.Combine(AutomationIdentity.Local, "published.log"),
                $"{playing.Id}|{playing.Title}|{playing.Genre}|{playing.SongId}\n");
        }
        LibraryScaleFixture.ObservePublication(published);
    }

    private static void CheckUndoReview(LibraryReview review)
    {
        foreach (var item in review.Items)
        {
            if (item.Path == null || item.Plan.Edit?.Group is not { } group) continue;
            if (item.RestoreGroup is not { FromSongId: > 0 } undo || undo.ToSongId != group.Impact.SourceSongId ||
                undo.RemoveCreatedSong != (group.Impact.Action == "split") ||
                undo.RemoveCreatedOverride != group.Impact.PreserveLyrics)
                throw new Exception("Wrong group restoration in player review");
        }
    }

    // 固定 v25 写入时的列顺序、空结果分隔符和未物化歌词筛选。不能调用待测的 legacy 摘要生成样本。
    private static string DigestV25(SQLiteConnection connection, GroupSnapshot snapshot, int target)
    {
        string ids = FormattableString.Invariant($"(113,{target})");
        string hash = Wire.Digest(JsonSerializer.Serialize(snapshot, AutomationJson.Default.GroupSnapshot));
        void Include(string sql)
        {
            using var row = new BatchSql(connection.Handle, sql);
            while (row.Next()) hash = Wire.Digest(hash + row.Text(0));
            hash = Wire.Digest(hash + "|");
        }
        Include($"SELECT json_array(Id,Revision,MergedIntoSongId) FROM Song WHERE Id IN {ids} OR MergedIntoSongId IN {ids} ORDER BY Id");
        Include($"SELECT json_array(Id,Path,Title,Author,Album,TitleFromFileName,MetadataRevision,LyricsOffsetMs) FROM Music WHERE SongId IN {ids} ORDER BY Id");
        Include($"SELECT json_array(Id,PlayListId,MusicId,RequestedMusicId,[Order]) FROM PlayListMusic WHERE SongId IN {ids} ORDER BY Id");
        const string lyricColumns = "Revision,Lyrics,LyricsFormat,TranslatedLyrics,PronunciationLyrics,SourceKind,SourceKey,Diagnostic";
        Include($"SELECT json_array(SongId,{lyricColumns}) FROM SongLyrics WHERE SongId IN {ids} ORDER BY SongId");
        Include($"SELECT json_array(MusicId,{lyricColumns}) FROM VersionLyricsOverride WHERE MusicId IN (SELECT Id FROM Music WHERE SongId IN {ids}) ORDER BY MusicId");
        Include($"SELECT json_array(MusicId,{lyricColumns}) FROM MusicLyricsV2 WHERE MusicId IN (SELECT LyricsSourceMusicId FROM Song WHERE Id IN {ids} AND Id NOT IN (SELECT SongId FROM SongLyrics)) ORDER BY MusicId");
        Include($"SELECT json_array(MusicId,Lyrics,TranslatedLyrics,Krc,TKrc) FROM MusicLyrics WHERE MusicId IN (SELECT LyricsSourceMusicId FROM Song WHERE Id IN {ids} AND Id NOT IN (SELECT SongId FROM SongLyrics)) ORDER BY MusicId");
        Include($"SELECT json_array(MusicId,LanguageKey,Generation,CurrentChangeId) FROM AutomationTranslation WHERE MusicId IN (SELECT Id FROM Music WHERE SongId IN {ids}) ORDER BY MusicId,LanguageKey");
        return hash;
    }

    private static async Task<bool> HandleConsistencyCheckAsync(string request, SQLiteAsyncConnection db, MusicDatabaseService service)
    {
        switch (request)
        {
            case "hold-gate":
                _gate = await LibraryOperationGate.EnterAsync(default, reportBusy: false);
                string marker = Path.Combine(AutomationIdentity.Local, "waiting.txt");
                File.Delete(marker);
                File.Delete(marker + ".cancelled");
                Volatile.Write(ref _waiting, marker);
                break;
            case "release-gate": ReleaseGate(); break;
            case "try-rename": Interlocked.Exchange(ref _tryRename, 1); break;
            case "lock-undo": Interlocked.Exchange(ref _lockUndo, 1); break;
            case "queue-blocked":
                // 四个更老的失效目标与一个实际可清理的目标。前者不能永远占满每轮名额。
                await db.RunInTransactionAsync(connection =>
                {
                    for (int i = 1; i <= 4; i++)
                    {
                        string ticket = Guid.NewGuid().ToString("N");
                        var intent = new FileIntent(ticket, Guid.NewGuid().ToString("N"), "", "", "", "", "");
                        connection.Execute("""
                            INSERT INTO AutomationFileOperation(rowid,Ticket,InstanceId,BatchId,Ordinal,MusicId,Intent,Committed,Cleaned)
                            SELECT ?,?,InstanceId,'blocked-fixture',?,-1,?,1,2 FROM AutomationLibrary WHERE Id=1
                            """, -i, ticket, i, JsonSerializer.Serialize(intent, AutomationJson.Default.FileIntent));
                    }
                });
                break;
            case "clear-blocked":
                if (await db.ExecuteAsync("DELETE FROM AutomationFileOperation WHERE BatchId='blocked-fixture' AND CleanupAttempts>0") != 4)
                    throw new Exception("Not all blocked entries retried");
                break;
            case "fault-cleanup":
                await db.ExecuteAsync("""
                    CREATE TRIGGER FaultFixture BEFORE UPDATE OF Cleaned ON AutomationFileOperation BEGIN
                        SELECT RAISE(ABORT,'cleanup');
                    END
                    """);
                break;
            case "missing": await db.ExecuteAsync("UPDATE Music SET IsMissing=1 WHERE Id=22"); break;
            case "available": await db.ExecuteAsync("UPDATE Music SET IsMissing=0 WHERE Id=22"); break;
            case "delete-target": await db.ExecuteAsync("DELETE FROM Music WHERE Id=22"); break;
            case "lazy-lyrics":
                await service.Lyrics.GetAsync(26);
                if (await db.ExecuteScalarAsync<int>("SELECT count(*) FROM SongLyrics WHERE SongId=126") != 1 ||
                    await db.ExecuteScalarAsync<int>("SELECT count(*) FROM AutomationTranslation WHERE MusicId=26 AND CurrentChangeId IS NOT NULL") != 1)
                    throw new Exception("First playback lost the accepted translation");
                break;
            case string value when value.StartsWith("cache-copy|", StringComparison.Ordinal):
                var other = new LlmTranslationCache(() => Path.Combine(AutomationIdentity.Local, "LlmTranslationCache"));
                if (!other.Save(value["cache-copy|".Length..], "简体中文", "other-version", "[00:00.00]另一版缓存"))
                    throw new Exception("Cannot prepare matching cache");
                break;
            case "cache-override":
                var parser = new LyricsParser();
                var document = (await service.Lyrics.GetAsync(7)).Document;
                string hash = LyricsTranslationPipeline.ComputeCacheLookupHash(parser, document, default)!;
                var cache = new LlmTranslationCache(() => Path.Combine(AutomationIdentity.Local, "LlmTranslationCache"));
                if (!cache.Save(hash, "简体中文", "test", "[00:01.00]旧覆盖", true, "unrelated translation"))
                    throw new Exception("Cannot prepare stale cache entry");
                break;
            case "legacy-lyrics":
                await db.ExecuteAsync("DELETE FROM SongLyrics WHERE SongId=119");
                await db.ExecuteAsync("INSERT INTO MusicLyrics(MusicId,Lyrics) VALUES(19,'[00:01.00]Legacy')");
                break;
            case "read-legacy":
                if (!(await service.Lyrics.GetAsync(19)).Document.Original.Content.Contains("Legacy"))
                    throw new Exception("Lost legacy lyrics");
                break;
            case "v25-split":
                await db.RunInTransactionAsync(connection =>
                {
                    int target = connection.ExecuteScalar<int>("SELECT Destination FROM AutomationGroupOperation WHERE BatchId='split'");
                    var snapshot = GroupEdits.Snapshot(connection.Handle, 113, target, out _);
                    string digest = DigestV25(connection, snapshot, target);
                    connection.Execute("UPDATE AutomationGroupOperation SET AfterDigest=? WHERE BatchId='split'", digest);
                });
                break;
            case "case-write": await service.CheckCaseWriteAsync(db); break;
            case "rescan-missing": await service.CheckMissingTagsAsync(db); break;
            case "stale-album": await service.CheckStaleAlbumAsync(db); break;
            default: return false;
        }
        return true;
    }
}

public partial class MusicDatabaseService
{
    internal async Task CheckMissingTagsAsync(SQLiteAsyncConnection db)
    {
        var song = await db.GetAsync<Music>(21);
        await Lyrics.GetAsync(21);
        var file = await Windows.Storage.StorageFile.GetFileFromPathAsync(song.Path);
        var (scanned, _) = await ToolUtils.GetMusicInfo(file);
        if (scanned?.Author != ToolUtils.MissingArtist || scanned.Album != ToolUtils.MissingAlbum ||
            scanned.TitleFromFileName != true)
            throw new Exception($"Unexpected physical tags {scanned?.Title} {scanned?.Author} {scanned?.Album} {scanned?.TitleFromFileName}");
        await db.RunInTransactionAsync(connection =>
        {
            var (_, updated) = CommitScanMusic(connection, scanned, null, replaceExistingPath: true);
            var after = connection.Get<Music>(21);
            if (updated != 1 || song.Title != after.Title || song.Author != after.Author || song.Album != after.Album ||
                after.MetadataRevision != song.MetadataRevision + 1 ||
                connection.ExecuteScalar<int>("SELECT count(*) FROM AutomationFieldState WHERE MusicId=21 AND CurrentChangeId IS NOT NULL") != 3)
                throw new Exception("Rescan replaced corrected tags with display placeholders");
        });
        await Versions.ApplyAutomaticLinksAsync(Lyrics);
    }

    internal async Task CheckCaseWriteAsync(SQLiteAsyncConnection db)
    {
        var song = await db.GetAsync<Music>(24);
        string upper = Path.Combine(Path.GetDirectoryName(song.Path)!, "EDIT24.flac");
        File.Move(song.Path, song.Path + ".rename");
        File.Move(song.Path + ".rename", upper);
        var file = new FileInfo(upper);
        var request = new PendingMetadataWrite
        {
            MusicId = 24, Path = upper, FileLength = file.Length, FileLastWriteTicks = file.LastWriteTimeUtc.Ticks,
            MetadataVersion = 1, LyricsSchemaVersion = 2, PreserveFileLyrics = true, Title = "Old", Author = "Artist",
            Album = "Collection", TrackNumber = 1, Genre = "Jazz", Year = song.Year, Composer = song.Composer
        };
        await db.RunInTransactionAsync(connection =>
        {
            var scanned = connection.Get<Music>(24);
            scanned.Path = upper;
            scanned.Year = 2001;
            scanned.Composer = "Writer";
            var (_, updated) = CommitScanMusic(connection, scanned, null, replaceExistingPath: true);
            var after = connection.Get<Music>(24);
            if (updated != 1 || after.Path != upper || after.Year != 2011 || after.Composer != "Library only" ||
                connection.ExecuteScalar<int>("SELECT count(*) FROM AutomationGroupMutation") != 0 ||
                connection.ExecuteScalar<int>("SELECT count(*) FROM AutomationFieldState WHERE MusicId=24 AND Protected=1 AND CurrentChangeId IS NOT NULL") != 2)
                throw new Exception("Case-only scan lost ownership");
            // 模拟 v24 只保存了曲库空值的旧补丁。不能用空值清除文件原有的 Writer。
            connection.Execute("UPDATE AutomationFieldState SET FileValue='' WHERE MusicId=24 AND FieldKey='composer'");
            RestoreFileTags(connection, request);
            if (request.Year != 2001 || request.Composer != "") throw new Exception("Patch leaked to queue");
            connection.Insert(request, typeof(PendingMetadataWrite));
        });
        // 另一个窗口只存曲库，显式接管后旧任务仍须使用排队时的跳过范围。
        var current = await db.GetAsync<Music>(24);
        var editor = new MusicMetadataEditorViewModel(current);
        editor.Draft.Composer = "Changed";
        editor.Draft.Composer = current.Composer;
        var lyrics = await Lyrics.GetAsync(24);
        await CommitDetailsAsync(editor.Capture(), lyrics.Document, lyrics.Revision, default, false, lyrics.OwnerId, null);
        if (await db.ExecuteScalarAsync<int>("SELECT count(*) FROM AutomationFieldState WHERE MusicId=24 AND FieldKey='composer' AND CurrentChangeId IS NOT NULL") != 0)
            throw new Exception("Manual takeover did not release the composer");
        if (!await TryFlushMetadataWriteAsync(upper, default) ||
            await db.ExecuteScalarAsync<int>("SELECT count(*) FROM PendingMetadataWrite WHERE MusicId=24") != 0)
            throw new Exception("Player did not write unrelated genre");
    }

    internal async Task CheckStaleAlbumAsync(SQLiteAsyncConnection db)
    {
        _initializedTcs.TrySetResult();
        // 持锁时启动另一窗口的单曲保存。取消后不得留下已提交的字段或修订。
        var stale = await db.GetAsync<Music>(24);
        var lyrics = await Lyrics.GetAsync(24);
        using (await EnterAutomationMetadataAsync(default))
        using (var cancel = new CancellationTokenSource())
        {
            var task = CommitDetailsAsync(stale, lyrics.Document, lyrics.Revision, cancel.Token, false, lyrics.OwnerId, null);
            if (task.IsCompleted) throw new Exception("Editor bypassed the album lock");
            cancel.Cancel();
            try { await task; throw new Exception("Editor committed across cancellation"); }
            catch (OperationCanceledException) when (cancel.IsCancellationRequested) { }
        }
        if (stale.MetadataRevision != (await db.GetAsync<Music>(24)).MetadataRevision)
            throw new Exception("Cancelled editor changed the revision");
        stale.MetadataRevision--;
        foreach (bool file in new[] { false, true })
        {
            try
            {
                var edit = new AlbumTagEdit(Year: 2077);
                if (file) await WriteAlbumTagsAsync(new[] { stale }, edit, default);
                else await SaveAlbumTagsAsync(new[] { stale }, edit, default);
                throw new Exception("Album editor wrote a stale member");
            }
            catch (InvalidOperationException ex) when (ex.Message == "MusicMetadataConflict") { }
        }
    }

    internal async Task CheckAlbumUnreadProtectionAsync(SQLiteAsyncConnection db)
    {
        _initializedTcs.TrySetResult();
        var unread = await db.GetAsync<Music>(15);
        if (unread.AdditionalMetadataRead) throw new Exception("Expected track 15 to remain unread");
        await SaveAlbumTagsAsync(new[] { unread }, new AlbumTagEdit(AlbumArtist: "Album Artist", Genre: "Ambient"), default);
        int protectedAdditional = await db.ExecuteScalarAsync<int>("""
            SELECT count(*) FROM AutomationFieldState
            WHERE MusicId=15 AND FieldKey IN ('albumArtist','genre') AND Protected=1
            """);
        if (protectedAdditional != 0)
            throw new Exception("SaveAlbumTagsAsync locked optional fields on an unread track");
    }
}
#endif
