using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using SQLite;
using WinUIMusicPlayer.Services.Automation;
using static WinUIMusicPlayer.Services.Automation.AutomationPlaylistEdits;

internal static class PlaylistEdits
{
    private static readonly Registration Write = new(2, new(4102444800));

    internal static void Initialize(SQLiteConnection db)
    {
        db.Execute("ALTER TABLE PlayList ADD COLUMN SongCount INTEGER DEFAULT 0");
        db.Execute("ALTER TABLE Music ADD COLUMN LocalLocatorKey TEXT");
        db.Execute("ALTER TABLE Music ADD COLUMN CueSheetId INTEGER");
        db.Execute("CREATE TABLE CueSheet(Id INTEGER PRIMARY KEY, IsActive INTEGER, Fingerprint TEXT)");
        db.Execute("CREATE TABLE CueSource(CueSheetId INTEGER,Path TEXT COLLATE NOCASE,Length INTEGER,LastWriteUtcTicks INTEGER)");
        db.Execute("ALTER TABLE M3u8ImportSource ADD COLUMN FileHash TEXT");
        db.Execute("ALTER TABLE M3u8ImportSource ADD COLUMN ImportedMembers TEXT");
        db.Execute("CREATE TRIGGER M3u8ImportSource_PlaylistDeleted AFTER DELETE ON PlayList BEGIN DELETE FROM M3u8ImportSource WHERE PlaylistId=OLD.Id; END");
        db.Execute("ALTER TABLE RemoteSyncSource ADD COLUMN PlaylistsEnabled INTEGER DEFAULT 1");
        db.Execute("ALTER TABLE WebDavSource ADD COLUMN Enabled INTEGER DEFAULT 1");
        db.Execute("ALTER TABLE RemoteSyncPlaylistBinding ADD COLUMN DesiredName TEXT");
        db.Execute("ALTER TABLE RemoteSyncPlaylistBinding ADD COLUMN BaseName TEXT");
        db.Execute("ALTER TABLE RemoteSyncPlaylistBinding ADD COLUMN AddPermission INTEGER DEFAULT 0");
        db.Execute("ALTER TABLE RemoteSyncPlaylistBinding ADD COLUMN DeleteSnapshot TEXT DEFAULT ''");
        db.Execute("CREATE TABLE RemoteSyncPlaylistNameOrigin(PlaylistId INTEGER PRIMARY KEY, AccountKey TEXT)");
        db.Execute("CREATE TABLE RemoteSyncPlaylistCreateIntent(SourceId INTEGER,LocalId INTEGER,AccountKey TEXT,PRIMARY KEY(SourceId,LocalId))");
        db.Execute("CREATE TABLE RemoteSyncPlaylistEntry(AccountKey TEXT,LocalId INTEGER,EntryId INTEGER,DeletedLocally INTEGER DEFAULT 0)");
        db.Execute("CREATE TABLE RemoteSyncOperation(AccountKey TEXT,LocalId INTEGER,Kind TEXT,Attempted INTEGER,Resolution INTEGER)");
        db.Execute("CREATE TABLE RemoteSyncConfiguration(Id INTEGER PRIMARY KEY, LibraryRevision INTEGER)");
        db.Execute("INSERT INTO RemoteSyncConfiguration VALUES(1,1)");
    }

    private static void Check(bool valid, string name)
    {
        if (!valid) throw new InvalidOperationException(name);
        Console.WriteLine("PASS " + name);
    }

    private static void Reject(string expected, Action action)
    {
        try
        {
            action();
            throw new InvalidOperationException("Expected " + expected);
        }
        catch (InvalidDataException ex) when (ex.Message == expected)
        {
            Check(true, expected);
        }
    }

    private static PlaylistResult Edit(SQLiteConnection db, PlaylistCommand command, string? input = null,
        CancellationToken token = default, bool preview = false)
    {
        Query query = new("playlists", Playlist: command);
        var op = new CollectionOperation
        {
            Input = input ?? command.Content,
            InputPath = command.Path,
            InputHash = input == null ? null : Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(input))),
            OutputPath = command.OutputPath,
            Preview = preview
        };
        Prepare(query, op, token);
        if (op.InputPath != null) CaptureSource(db.Handle, op, token);
        PrepareMedia(op, token);
        Reply? result = null;
        try
        {
            db.RunInTransaction(() =>
            {
                result = Execute(db.Handle, query, Write, op, token);
                if (preview) throw new Rollback();
            });
        }
        catch (Rollback) { }
        return result!.Playlist!;
    }

    private sealed class Rollback : Exception;

    internal static void Verify(SQLiteConnection db)
    {
        int Count(string table) => db.ExecuteScalar<int>("SELECT COUNT(*) FROM " + table);
        string RevisionOf(int? id) => Revision(db.Handle, id, default);
        db.Execute("UPDATE Music SET IsMissing=0 WHERE Id=11");
        string beforePreferred = RevisionOf(1);
        db.Execute("UPDATE Song SET PreferredMusicId=10 WHERE Id=1");
        Check(RevisionOf(1) != beforePreferred, "preferred version selection invalidates the export revision");
        db.Execute("UPDATE Song SET PreferredMusicId=11 WHERE Id=1");
        Check(RevisionOf(1) == beforePreferred, "restoring the selected media restores the export revision");
        db.Execute("UPDATE Music SET IsMissing=1 WHERE Id=11");
        string initial = RevisionOf(null);
        int intentCount = Count("RemoteSyncPlaylistCreateIntent");
        db.Execute("""
            CREATE TRIGGER TestFailure BEFORE INSERT ON PlayListMusic
            WHEN NEW.MusicId=20 BEGIN SELECT RAISE(ABORT,'fail in middle'); END
            """);
        Reject("constraint_failed", () => Edit(db, new("create", Name: "failed", MusicIds: [10, 20])));
        db.Execute("DROP TRIGGER TestFailure");
        Check(RevisionOf(null) == initial && Count("RemoteSyncPlaylistCreateIntent") == intentCount && Count("PlayList") == 3,
            "failure rolls back creation, first entry and sync intents");
        var created = Edit(db, new("create", Name: "  我的音乐 ", MusicIds: [10, 11, 70, 71, 999, 31, 31], PinCueTracks: true));
        int id = created.Playlist!.Id;
        Check(created is { Playlist: { Name: "我的音乐", SongCount: 2 }, AddedEntryIds.Count: 2,
            SkippedMusicIds: [11, 31], InvalidMusicIds: [70, 71, 999] } && RevisionOf(null) != initial,
            "create and classify initial entries with fixed cue and same song");
        Check(db.ExecuteScalar<int>("SELECT COUNT(*) FROM RemoteSyncPlaylistCreateIntent WHERE LocalId=?", id) == 2,
            "new playlist queues enabled account-scoped creation intents");
        var duplicate = Edit(db, new("create", Name: "我的音乐"));
        Check(duplicate.Playlist is { SongCount: 0 } && duplicate.Playlist.Id != id, "same name distinct empty playlist");
        var added = Edit(db, new("add-tracks", id, Position: 1, MusicIds: [20, 22, 40]));
        Check(added is { SkippedMusicIds: [22], AddedEntryIds.Count: 2 } &&
            db.QueryScalars<int>("SELECT MusicId FROM PlayListMusic WHERE PlayListId=? ORDER BY [Order] DESC", id)
                .SequenceEqual([10, 20, 40, 31]), "ordered insertion at requested position");
        string beforeBind = RevisionOf(id);
        db.Execute("INSERT INTO RemoteSyncPlaylistBinding(LocalId,RemoteGuid,AccountKey,Detached,DesiredName) VALUES(?,'remote','11/key',0,'old')", id);
        Check(beforeBind != RevisionOf(id), "binding invalidates playlist revision");
        db.Execute("INSERT INTO RemoteSyncPlaylistNameOrigin VALUES(?,'11/key')", id);
        Edit(db, new("rename", id, Name: "  renamed "));
        Check(db.ExecuteScalar<string>("SELECT DesiredName FROM RemoteSyncPlaylistBinding WHERE LocalId=?", id) == "renamed" &&
            Count("RemoteSyncPlaylistNameOrigin") == 0, "rename updates pending remote name");
        var reorder = Edit(db, new("reorder", PlaylistIds: [id, 3]));
        Check(reorder.Playlists![0].Id == id && reorder.Playlists[1].Id == 3, "partial playlist reorder");
        Reject("invalid_arguments", () => Edit(db, new("reorder", PlaylistIds: [id, id])));
        Reject("playlist_not_found", () => Edit(db, new("reorder", PlaylistIds: [id, 999])));
        Reject("not_found", () => Edit(db, new("reorder-tracks", id, EntryIds: [101])));
        int last = added.AddedEntryIds![1];
        Check(Edit(db, new("reorder-tracks", id, EntryIds: [last])).UpdatedCount > 0 &&
            Edit(db, new("reorder-tracks", id, EntryIds: [last])).UpdatedCount == 0, "reorder changes only moved entries");
        db.Execute("INSERT INTO RemoteSyncPlaylistEntry(AccountKey,LocalId,EntryId) SELECT '11/key',PlayListId,Id FROM PlayListMusic WHERE PlayListId=?", id);
        Check(Edit(db, new("remove-tracks", id, MusicIds: [11, 30], EntryIds: [last])).RemovedCount == 2 &&
            db.ExecuteScalar<int>("SELECT COUNT(*) FROM RemoteSyncPlaylistEntry WHERE DeletedLocally=1") == 2,
            "entry union, same-song unpinned removal and remote tombstones");
        var beforeDelete = RevisionOf(id);
        Check(Edit(db, new("delete", id), preview: true).Playlist is { SongCount: 2 } && RevisionOf(id) == beforeDelete,
            "delete preview rolls back all changes");
        int music = Count("Music");
        Check(Edit(db, new("delete", id)).RemovedCount == 1 && Count("Music") == music &&
            db.ExecuteScalar<int>("SELECT Detached FROM RemoteSyncPlaylistBinding WHERE LocalId=?", id) == 1,
            "delete leaves media and detaches pairing");
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        try
        {
            Edit(db, new("create", Name: "cancelled"), token: cancelled.Token);
            throw new InvalidOperationException("cancel ignored");
        }
        catch (OperationCanceledException) when (cancelled.IsCancellationRequested) { }
        try
        {
            Execute(db.Handle, new("playlists", Playlist: new("create", Name: "denied")), new(1, new(0)), new(), default);
            throw new InvalidOperationException("grant ignored");
        }
        catch (UnauthorizedAccessException) { }
        Check(db.ExecuteScalar<int>("SELECT COUNT(*) FROM PlayList WHERE Name IN ('cancelled','denied')") == 0,
            "pre-cancel and read-only grant leave no mutations");
        VerifyM3u8(db);
    }

    private static void VerifyM3u8(SQLiteConnection db)
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            string source = Path.Combine(directory.FullName, "歌曲.m3u8");
            string audio = Path.Combine(directory.FullName, "原始.flac");
            string extra = Path.Combine(directory.FullName, "extra.flac");
            const string contents = "#EXTM3U\r\n#EXTINF:12,原始标签\r\n#EXTVLCOPT:start-time=2.5\r\n#EXTVLCOPT:stop-time=5\r\n原始.flac\r\n#EXTINF:-1,保留\r\nmissing.flac\r\nwebdav://8/remote\r\n";
            File.WriteAllText(source, contents);
            File.WriteAllText(audio, "fixture");
            db.Execute("UPDATE Music SET Path=?,LocalLocatorKey=?,IsMissing=0 WHERE Id=10", audio, audio.ToUpperInvariant());
            db.Execute("UPDATE Music SET Path='webdav://8/remote' WHERE Id=22");
            PlaylistCommand command = new("import-m3u8", Path: source);
            var file = Edit(db, command, contents).Import!;
            Check(file is { Status: "imported", EntryCount: 3, UnavailableCount: 1, PlaylistName: "歌曲" },
                "file import pins indexed local and remote, retains unresolved");
            Check(Edit(db, command, contents).Import is { Status: "unchanged", EntryCount: 3 }, "same file is idempotent");
            string changed = contents + "other.flac\r\n";
            Check(Edit(db, command, changed).Import is { Status: "declined" }, "changed source defaults to skip");
            var replacing = new Query("playlists", Playlist: command with { OnConflict = "replace" });
            var prepared = new CollectionOperation { InputPath = source, Input = changed, InputHash = "different" };
            Prepare(replacing, prepared, default);
            CaptureSource(db.Handle, prepared, default);
            Edit(db, new("rename", file.PlaylistId, Name: "手动改名"));
            db.RunInTransaction(() =>
                Check(Execute(db.Handle, replacing, Write, prepared, default).Playlist!.Import is
                    { Status: "conflict", ConflictReason: "ChangedDuringImport", PlaylistName: "手动改名" },
                    "a concurrent edit invalidates a prepared replacement"));
            db.Execute("INSERT INTO RemoteSyncPlaylistBinding(LocalId,RemoteGuid,AccountKey,Detached,DeleteRequested) VALUES(?,'remote','11/key',0,1)", file.PlaylistId);
            var replace = command with { OnConflict = "replace" };
            Check(Edit(db, replace, changed).Import is { Status: "conflict", ConflictReason: "RemoteOperationPending" },
                "replacement blocked by pending remote operation");
            db.Execute("UPDATE RemoteSyncPlaylistBinding SET DeleteRequested=0 WHERE LocalId=?", file.PlaylistId);
            Check(Edit(db, replace, changed).Import is { Status: "updated", EntryCount: 4 } updated && updated.PlaylistId == file.PlaylistId,
                "replace preserves playlist identity");
            var text = Edit(db, new("export-m3u8", file.PlaylistId)).Export!.Content!;
            Check(text.Contains(audio) && text.Contains("#EXTINF:-1,保留") && text.Contains("missing.flac"),
                "M3U8 export preserves unresolved metadata");
            Check(text.Contains("#EXTINF:12,原始标签\r\n#EXTVLCOPT:start-time=2.5\r\n#EXTVLCOPT:stop-time=5\r\n" + audio),
                "matched entries retain source EXTINF and VLC playback ranges");
            Reject("access_denied", () => Edit(db, new("export-m3u8", file.PlaylistId, OutputPath: source, Overwrite: true)));
            Check(Edit(db, new("import-m3u8", Name: "新建", Content: contents, BaseDirectory: directory.FullName)).Import is
                { Mode: "text", Status: "imported", EntryCount: 3, UnavailableCount: 1 }, "text import with base directory");
            var missing = Path.Combine(directory.FullName, "missing.flac");
            File.WriteAllText(missing, "fixture");
            db.Execute("UPDATE Music SET Path=?,LocalLocatorKey=? WHERE Id=20", missing, missing.ToUpperInvariant());
            int missingId = db.ExecuteScalar<int>("SELECT Id FROM PlayListMusic WHERE M3u8Path=? AND PlayListId=?", missing, file.PlaylistId);
            Check(Edit(db, command, changed).Import is { Status: "updated", UnavailableCount: 1 } &&
                db.ExecuteScalar<int>("SELECT RequestedMusicId FROM PlayListMusic WHERE Id=?", missingId) == 20,
                "same-source recovery preserves the unavailable occurrence identity");

            string cue = Path.Combine(directory.FullName, "test.cue");
            string cueAudio = Path.Combine(directory.FullName, "album.flac");
            File.WriteAllText(cue, "FILE \"album.flac\" WAVE\r\n  TRACK 02 AUDIO\r\n    INDEX 01 00:02:25");
            File.WriteAllText(cueAudio, "cue audio fixture");
            string digest = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(cue)));
            db.Execute("INSERT INTO CueSheet VALUES(1,1,?)", digest);
            db.Execute("INSERT INTO CueSource VALUES(1,?,?,?)", cueAudio, new FileInfo(cueAudio).Length, File.GetLastWriteTimeUtc(cueAudio).Ticks);
            db.Execute("UPDATE Music SET Path=?,LocalLocatorKey=?,CueSheetId=1,CuePath=?,IsDetached=0,SourceId=0 WHERE Id=31",
                cueAudio, cueAudio.ToUpperInvariant(), cue);
            const string cueText = "#EXTM3U\r\n#OSP-CUE:2|test.cue\r\n#EXTVLCOPT:start-time=2.333333333\r\n#EXTVLCOPT:stop-time=3\r\nalbum.flac";
            var cueCommand = new PlaylistCommand("import-m3u8", Name: "CUE", Content: cueText, BaseDirectory: directory.FullName);
            Check(Edit(db, cueCommand).Import is { EntryCount: 1, UnavailableCount: 0 },
                "verified mapped CUE imports without a scan");
            Check(Edit(db, cueCommand with { Content = cueText.Replace("stop-time=3", "stop-time=5") }).Import is
                { EntryCount: 1, UnavailableCount: 1 }, "mismatched range is retained as unavailable");
            File.AppendAllText(cue, "\r\n");
            Reject("online_required", () => Edit(db, cueCommand));
            Reject("online_required", () => Edit(db, cueCommand with { Content = "#EXTM3U\r\ntest.cue" }));
            db.Execute("UPDATE Music SET IsMissing=1 WHERE Id=22");
            Reject("online_required", () => Edit(db, new("import-m3u8", Name: "cache", Content: contents)));
            File.WriteAllText(extra, "unindexed");
            var stale = new CollectionOperation { Input = "#EXTM3U\r\n" + extra };
            Prepare(new("playlists", Playlist: new("import-m3u8", Name: "scan", Content: stale.Input)), stale, default);
            PrepareMedia(stale, default);
            VerifyPreparedAudio((ImportPlan)stale.State!, extra);
            File.AppendAllText(extra, "changed");
            Reject("state_conflict", () => VerifyPreparedAudio((ImportPlan)stale.State!, extra));
            File.Delete(extra);
            Reject("state_conflict", () => VerifyPreparedAudio((ImportPlan)stale.State!, extra));
            File.WriteAllText(extra, "unindexed");
            int before = db.ExecuteScalar<int>("SELECT COUNT(*) FROM PlayList");
            Reject("online_required", () => Edit(db, new("import-m3u8", Name: "unindexed", Content: "#EXTM3U\r\n" + extra)));
            Check(db.ExecuteScalar<int>("SELECT COUNT(*) FROM PlayList") == before, "no partial import when a new scan is needed");
            Reject("invalid_m3u8", () => Edit(db, new("import-m3u8", Name: "invalid", Content: "invalid")));
            Reject("access_denied", () => ValidateM3u8Path(@"\\server\private\file.m3u8", true, false));
            Reject("invalid_arguments", () => ValidateM3u8Path(source + ":name.m3u8", true, false));
            Reject("invalid_arguments", () => ValidateM3u8Path(Path.Combine(directory.FullName, "..", "test.m3u8"), false, true));
            Reject("file_exists", () => ValidateM3u8Path(source, false, false));
        }
        finally { directory.Delete(recursive: true); }
    }

    internal static void MeasureReorder(SQLiteConnection db)
    {
        var query = new Query("playlists", Playlist: new("get", 1, Limit: 1), CollectionMetadata: true);
        var current = AutomationCollectionQueries.Execute(db.Handle, query, Write, default);
        Check(current.Revision == Revision(db.Handle, 1, default) && current.Revision!.Length == 64,
            "pagination does not affect the single-playlist digest");
        var started = Stopwatch.GetTimestamp();
        var result = Edit(db, new("reorder-tracks", 1, EntryIds: [50000]));
        Check(current.Revision != Revision(db.Handle, 1, default), "entry reorder invalidates the digest");
        Check(result.UpdatedCount == 50000 && db.ExecuteScalar<int>("SELECT Id FROM PlayListMusic ORDER BY [Order] DESC LIMIT 1") == 50000,
            $"50k reorder elapsed={Stopwatch.GetElapsedTime(started).TotalMilliseconds:F1} ms");
    }
}
