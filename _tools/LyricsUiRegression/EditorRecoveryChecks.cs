using Microsoft.Extensions.Logging.Abstractions;
using SQLite;
using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.Services;
using WinUIMusicPlayer.Services.Lyrics;
using WinUIMusicPlayer.ViewModel;

internal static class EditorRecoveryChecks
{
    public static async Task RunAsync(SQLiteAsyncConnection db, MusicDatabaseService database, LyricsParser parser, ApplicationTasks tasks)
    {
        var failures = new List<string>();
        async Task Scenario(string name, Func<Task> test)
        {
            try { await test(); }
            catch (Exception ex) { failures.Add(name + ": " + ex); }
        }
        var online = new LyricsOnlineSearch();
        var resolver = new LyricsRefreshService(database, parser, online, new(), NullLogger<LyricsRefreshService>.Instance);
        string root = Path.Combine(Path.GetTempPath(), "lyrics-editor-recovery-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);

        await Scenario("metadata snapshots and edits during commit", async () =>
        {
            var music = new Music { Id = 20, Path = Path.Combine(root, "snapshot.flac"), Title = "Original" };
            await db.InsertAsync(music);
            using var editor = new LyricsEditorViewModel(music, database, parser, online, tasks);
            await editor.LoadAsync();
            var snapshot = new Music { Id = music.Id, SourceId = music.SourceId, Path = music.Path, Title = "Snapshot title" };
            Check(await editor.SaveAsync(metadataDraft: snapshot), "private metadata snapshot saves");
            Check(music.Title == "Original" && (await db.FindAsync<Music>(20)).Title == "Snapshot title" &&
                ReferenceEquals(editor.LastCommittedMetadata, snapshot), "transaction saves the immutable draft without premature shared-model edits");
            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            database.BeforeSave = () => { entered.TrySetResult(); return release.Task; };
            try
            {
                var next = new Music { Id = music.Id, SourceId = music.SourceId, Path = music.Path, Title = "Committed while typing" };
                var save = editor.SaveAsync(metadataDraft: next);
                await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
                editor.OriginalText = "[00:01.000]Newer lyric draft";
                release.TrySetResult();
                Check(!await save && ReferenceEquals(editor.LastCommittedMetadata, next) &&
                    (await db.FindAsync<Music>(20)).Title == next.Title, "committed metadata remains publishable while newer lyrics keep the window open");
            }
            finally { release.TrySetResult(); database.BeforeSave = null; }
            try
            {
                await editor.SaveAsync(metadataDraft: new Music { Id = 21, Path = music.Path });
                throw new Exception("wrong-track metadata snapshot accepted");
            }
            catch (InvalidOperationException ex) when (ex.Message.Contains("different track")) { }
        });

        await Scenario("metadata with unchanged unknown lyrics", async () =>
        {
            var music = new Music { Id = 2, Path = Path.Combine(root, "unknown.flac") };
            await db.InsertAsync(music);
            await db.InsertAsync(new MusicLyrics { MusicId = 2, Lyrics = "Untimed original retained by migration" });
            using var editor = new LyricsEditorViewModel(music, database, parser, online, tasks);
            await editor.LoadAsync();
            var before = await database.Lyrics.GetAsync(2);
            music.Title = "Only the title changed";
            Check(await editor.SaveAsync(metadataDraft: music), "metadata save must succeed");
            Check((await db.FindAsync<Music>(2)).Title == music.Title, "edited title must be persisted");
            var after = await database.Lyrics.GetAsync(2);
            Check(after.Document == before.Document && after.SourceKind == before.SourceKind && after.Diagnostic == before.Diagnostic,
                "unchanged raw lyrics, provenance and diagnostic must survive metadata save");
            Check(await editor.SaveAsync(metadataDraft: music), "a second metadata save uses the new revision");
            editor.OriginalText = "New invalid draft";
            Check(!await editor.SaveAsync() && editor.OriginalText == "New invalid draft", "new invalid lyrics must still be rejected without losing the draft");
        });

        await Scenario("recover invalid translation as raw draft", async () =>
        {
            var music = new Music { Id = 3, Path = Path.Combine(root, "recovery.flac") };
            const string original = "[1000,1000]<0,1000,0>Original";
            const string translation = "Translation without timestamps";
            await db.InsertAsync(music);
            await db.InsertAsync(new MusicLyrics { MusicId = 3, Krc = original, TKrc = translation,
                TranslatedLyrics = "Orphan translation" });
            using var editor = new LyricsEditorViewModel(music, database, parser, online, tasks);
            await editor.LoadAsync();
            await editor.RestoreLegacyCommand.ExecuteAsync("Krc");
            Check(editor.OriginalText == original && editor.TranslationText == translation && editor.Error.Length > 0,
                "failed normalization must expose both raw fields and a diagnostic");
            Check(!await editor.SaveAsync() && editor.TranslationText == translation, "invalid restored draft must remain available for repair");
            editor.TranslationText = "[00:01.000]Repaired translation";
            Check(await editor.SaveAsync(), "repaired draft can be saved");
            Check((await database.Lyrics.GetAsync(3)).Document.TranslationLrc == "[00:01.000]Repaired translation\n", "repaired translation is normalized");
            await editor.RestoreLegacyCommand.ExecuteAsync("Lrc");
            Check(editor.OriginalText == "" && editor.TranslationText == "Orphan translation", "orphan legacy translation is also recoverable");
            Check(!await editor.SaveAsync(), "orphan translation cannot silently become active lyrics");
            Check((await db.FindAsync<MusicLyrics>(3)).TKrc == translation, "recovery never rewrites the legacy pair");
        });

        await Scenario("external explicit clear and manual refresh", async () =>
        {
            var music = new Music { Path = Path.Combine(root, "external.flac") };
            var downloaded = parser.Import("[00:01.000]Downloaded");
            OneShotLyricsCache.Save(music.Path, downloaded);
            online.Handler = (_, _, _) => Task.FromResult<LyricsDocument?>(downloaded);
            using var editor = new LyricsEditorViewModel(music, database, parser, online, tasks);
            await editor.LoadAsync();
            editor.OriginalText = "";
            editor.TranslationText = "";
            Check(await editor.SaveAsync(), "external clear must save");
            int calls = online.Calls;
            Check((await resolver.SetLyrics(music, default)).Count == 0 && online.Calls == calls,
                "automatic loading must respect the saved clear");
            await editor.RefreshCommand.ExecuteAsync(null);
            Check(online.Calls == calls + 1 && await editor.SaveAsync(), "explicit refresh remains available after clear");
            Check((await resolver.SetLyrics(music, default)).Count == 1 && online.Calls == calls + 1,
                "manually refreshed content is reused");
        });

        await Scenario("external clear during an automatic download", async () =>
        {
            var music = new Music { Path = Path.Combine(root, "late.flac") };
            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var response = new TaskCompletionSource<LyricsDocument?>(TaskCreationOptions.RunContinuationsAsynchronously);
            online.Handler = (_, _, _) => { entered.TrySetResult(); return response.Task; };
            using var editor = new LyricsEditorViewModel(music, database, parser, online, tasks);
            await editor.LoadAsync();
            var loading = resolver.SetLyrics(music, default);
            await entered.Task;
            // The user explicitly edits and clears an initially empty draft.
            editor.OriginalText = "[00:01.000]Temporary edit";
            editor.OriginalText = "";
            Check(await editor.SaveAsync(), "clear during download must save");
            response.SetResult(parser.Import("[00:01.000]Late result"));
            Check((await loading).Count == 0, "late download cannot overwrite clear");
            int calls = online.Calls;
            Check((await resolver.SetLyrics(music, default)).Count == 0 && online.Calls == calls,
                "future loads also respect the clear");
        });
        await Scenario("manual llm translation saves its draft", async () =>
        {
            var music = new Music { Id = 4, Path = Path.Combine(root, "manual-llm.flac") };
            await db.InsertAsync(music);
            var llm = new TestLlmTranslationService { Result = "[00:01.000]Translated" };
            using var editor = new LyricsEditorViewModel(music, database, parser, online, tasks, llm);
            await editor.LoadAsync();
            editor.OriginalText = "[00:01.000]Original";
            await editor.TranslateCommand.ExecuteAsync(null);
            Check(editor.TranslationText == llm.Result, "manual llm result must return to the draft");
            Check(await editor.SaveAsync(), "manual llm draft must save successfully");
            Check((await database.Lyrics.GetAsync(music.Id)).Document.TranslationLrc == llm.Result + "\n",
                "manual llm translation must be persisted");
        });

        await Scenario("manual llm translation does not overwrite a newer draft", async () =>
        {
            var music = new Music { Id = 5, Path = Path.Combine(root, "manual-llm-conflict.flac") };
            await db.InsertAsync(music);
            var llm = new TestLlmTranslationService
            {
                Pending = new(TaskCreationOptions.RunContinuationsAsynchronously)
            };
            using var editor = new LyricsEditorViewModel(music, database, parser, online, tasks, llm);
            await editor.LoadAsync();
            editor.OriginalText = "[00:01.000]Original";
            var translating = editor.TranslateCommand.ExecuteAsync(null);
            await llm.Started.Task;
            Check(editor.IsBusy && !editor.CanSave, "saving must be disabled while manual llm work is pending");
            editor.OriginalText = "[00:01.000]New draft";
            llm.Pending.SetResult("[00:01.000]Stale translation");
            await translating;
            Check(editor.OriginalText.Contains("New draft") && editor.TranslationText.Length == 0 && editor.Error.Length > 0,
                "a late llm result must not replace a newer draft");
        });

        await Scenario("cli translation overlay loads clean, preserves metadata-only saves, tracks edits and promotes on save", async () =>
        {
            var music = new Music { Id = 30, Path = Path.Combine(root, "cli-overlay.flac"), Title = "Before Title" };
            await db.InsertAsync(music);
            var initial = await database.Lyrics.GetAsync(music.Id);
            var baseDoc = parser.Import("[00:01.000]Hello world");
            Check(await database.Lyrics.SaveAsync(music.Id, baseDoc, initial.Revision, "User"), "seed base original lyrics");
            var storedOrig = await database.Lyrics.GetAsync(music.Id);
            const string cliLrc = "[00:01.000]你好世界\n";
            var prepared = WinUIMusicPlayer.Services.Llm.LyricsTranslationPipeline.Prepare(parser, storedOrig.Document, 0, "简体中文", false, default)!;
            string srcHash = LyricsDocumentPolicy.Digest(storedOrig.Document.Original.Content);
            string locHash = LyricsDocumentPolicy.DatabaseLocatorHash(storedOrig.SourceKind, storedOrig.SourceKey);
            string bindingKey = LyricsDocumentPolicy.ComputeOriginalBindingKey(
                LyricsDocumentPolicy.SourceDatabase, LyricsDocumentPolicy.OwnerSong, storedOrig.OwnerId, srcHash, locHash, prepared.OriginalHash);
            await db.ExecuteAsync("""
                INSERT INTO LyricsTranslation(
                    MusicId,LanguageKey,OriginalBindingKey,OriginalSource,OriginalOwnerKind,OriginalOwnerId,
                    OriginalRevision,OriginalHash,SourceHash,LocatorHash,TranslationLrc,StorageKind,
                    TranslationPathHash,TranslationFileHash,Provenance,Override,Suppressed,Revision)
                VALUES(?,?,?,?,?,?,?,?,?,?,?,'database',NULL,NULL,'Automation',0,0,1)
                """, music.Id, "简体中文", bindingKey, LyricsDocumentPolicy.SourceDatabase, LyricsDocumentPolicy.OwnerSong,
                storedOrig.OwnerId, storedOrig.Revision, prepared.OriginalHash, srcHash, locHash, cliLrc);

            using var editor = new LyricsEditorViewModel(music, database, parser, online, tasks, llm: null);
            await editor.LoadAsync();
            Check(LyricsEditDraft.TextEquals(editor.TranslationText, cliLrc) &&
                !editor.HasChanges &&
                editor.TranslationSourceKind == LyricsTranslationSourceKind.Cli &&
                editor.TranslationSourceNotice.Contains("简体中文"),
                "CLI translation row populates TranslationText without dirtying the draft");

            var metaSnapshot = new Music { Id = music.Id, SourceId = music.SourceId, Path = music.Path, Title = "After Title" };
            Check(await editor.SaveAsync(metadataDraft: metaSnapshot), "metadata-only save succeeds");
            var afterMeta = await database.Lyrics.GetAsync(music.Id);
            Check(string.IsNullOrEmpty(afterMeta.Document.TranslationLrc) &&
                (await db.FindAsync<Music>(music.Id)).Title == "After Title",
                "metadata-only save must not duplicate CLI translation into native TranslatedLyrics");

            editor.TranslationText = "[00:01.000]你好，世界！\n";
            Check(editor.HasChanges && editor.TranslationSourceKind == LyricsTranslationSourceKind.ManualEdit,
                "editing CLI translation marks draft dirty and switches source to ManualEdit");
            editor.TranslationText = cliLrc;
            Check(!editor.HasChanges && editor.TranslationSourceKind == LyricsTranslationSourceKind.Cli,
                "reverting CLI translation restores clean state and Cli source");

            long origRevBefore = afterMeta.Revision;
            editor.TranslationText = "[00:01.000]你好，世界！\n";
            Check(await editor.SaveAsync(), "saving edited translation commits");
            var afterTrans = await database.Lyrics.GetAsync(music.Id);
            var savedRow = await database.Lyrics.GetTranslationAsync(music.Id, "简体中文", bindingKey);
            Check(afterTrans.Revision == origRevBefore &&
                string.IsNullOrEmpty(afterTrans.Document.TranslationLrc) &&
                savedRow is { Provenance: "User", Suppressed: 0 } &&
                LyricsEditDraft.TextEquals(savedRow.TranslationLrc ?? "", "[00:01.000]你好，世界！\n") &&
                editor.TranslationSourceKind == LyricsTranslationSourceKind.Database &&
                !editor.HasChanges,
                "translation-only edit updates LyricsTranslation without rewriting original revision or native TranslatedLyrics");

            editor.TranslationText = "";
            Check(await editor.SaveAsync(), "clearing language translation commits");
            var suppressedRow = await database.Lyrics.GetTranslationAsync(music.Id, "简体中文", bindingKey);
            Check(suppressedRow is { Suppressed: 1, TranslationLrc: null, Provenance: "User" },
                "clearing language translation persists explicit Suppressed=1 state");
        });

        await Scenario("llm cached translation overlay loads clean and distinguishes source", async () =>
        {
            var music = new Music { Id = 31, Path = Path.Combine(root, "llm-cache.flac"), Title = "Cache Song" };
            await db.InsertAsync(music);
            var initial = await database.Lyrics.GetAsync(music.Id);
            var baseDoc = parser.Import("[00:01.000]Starlight");
            Check(await database.Lyrics.SaveAsync(music.Id, baseDoc, initial.Revision, "User"), "seed original for cache test");
            var llm = new TestLlmTranslationService
            {
                CachedTranslation = ("[00:01.000]星光\n", "简体中文", false)
            };
            using var editor = new LyricsEditorViewModel(music, database, parser, online, tasks, llm);
            await editor.LoadAsync();
            Check(LyricsEditDraft.TextEquals(editor.TranslationText, "[00:01.000]星光\n") &&
                !editor.HasChanges &&
                editor.TranslationSourceKind == LyricsTranslationSourceKind.LlmCache &&
                editor.TranslationSourceNotice.Contains("简体中文"),
                "LLM cache overlay populates TranslationText cleanly with LlmCache source");
        });

        await Scenario("manual llm, online refresh, and legacy restore report transient sources until edited", async () =>
        {
            var music = new Music { Id = 32, Path = Path.Combine(root, "transient-sources.flac") };
            await db.InsertAsync(music);
            await db.InsertAsync(new MusicLyrics { MusicId = music.Id, Lyrics = "[00:01.000]Old", TranslatedLyrics = "[00:01.000]旧" });
            var llm = new TestLlmTranslationService { Result = "[00:01.000]手动AI译文" };
            using var editor = new LyricsEditorViewModel(music, database, parser, online, tasks, llm);
            await editor.LoadAsync();
            editor.OriginalText = "[00:01.000]Line";
            await editor.TranslateCommand.ExecuteAsync(null);
            Check(editor.TranslationSourceKind == LyricsTranslationSourceKind.LlmManual, "manual LLM sets LlmManual source");
            editor.TranslationText = "[00:01.000]手动修改";
            Check(editor.TranslationSourceKind == LyricsTranslationSourceKind.ManualEdit, "typing after LlmManual switches to ManualEdit");

            online.Handler = (_, _, _) => Task.FromResult<LyricsDocument?>(parser.Import("[00:01.000]Online", "[00:01.000]在线译文"));
            await editor.RefreshCommand.ExecuteAsync(null);
            Check(editor.TranslationSourceKind == LyricsTranslationSourceKind.OnlineRefresh, "online refresh sets OnlineRefresh source");
            editor.TranslationText = "[00:01.000]在线后修改";
            Check(editor.TranslationSourceKind == LyricsTranslationSourceKind.ManualEdit, "typing after OnlineRefresh switches to ManualEdit");

            await editor.RestoreLegacyCommand.ExecuteAsync("Lrc");
            Check(editor.TranslationSourceKind == LyricsTranslationSourceKind.Database, "restoring identical legacy text keeps Database source");

            var savedCurrent = await database.Lyrics.GetAsync(music.Id);
            Check(await database.Lyrics.SaveAsync(music.Id, parser.Import("[00:01.000]Current", "[00:01.000]当前"), savedCurrent.Revision, "User"), "save newer lyrics before legacy restore");
            using var restoreEditor = new LyricsEditorViewModel(music, database, parser, online, tasks, llm);
            await restoreEditor.LoadAsync();
            await restoreEditor.RestoreLegacyCommand.ExecuteAsync("Lrc");
            Check(restoreEditor.TranslationSourceKind == LyricsTranslationSourceKind.LegacyRestore, "legacy restore sets LegacyRestore source");
            restoreEditor.TranslationText = "[00:01.000]恢复后修改";
            Check(restoreEditor.TranslationSourceKind == LyricsTranslationSourceKind.ManualEdit, "typing after LegacyRestore switches to ManualEdit");
        });

        await Scenario("per-version cli translation does not leak across shared song group drafts", async () =>
        {
            await db.CreateTableAsync<SongRecord>();
            await db.CreateTableAsync<SongLyricsRecord>();
            await db.CreateTableAsync<VersionLyricsOverrideRecord>();
            await database.Lyrics.InitializeAsync();
            var versionA = new Music { Id = 33, SongId = 100, Path = Path.Combine(root, "group-a.flac") };
            var versionB = new Music { Id = 34, SongId = 100, Path = Path.Combine(root, "group-b.flac") };
            await db.ExecuteAsync("INSERT INTO Song(Id,Title,LyricsSourceMusicId) VALUES(?,?,?)", 100, "Group", 33);
            await db.InsertAsync(versionA);
            await db.InsertAsync(versionB);
            await db.InsertAsync(new SongLyricsRecord { SongId = 100, Lyrics = "[00:01.000]Auto original", LyricsFormat = LyricsFormat.Lrc, SourceKind = "User", Revision = 1 });
            var shared = await database.Lyrics.GetAsync(versionA.Id);
            var prep = WinUIMusicPlayer.Services.Llm.LyricsTranslationPipeline.Prepare(parser, shared.Document, 0, "简体中文", false, default)!;
            string sHash = LyricsDocumentPolicy.Digest(shared.Document.Original.Content);
            string lHash = LyricsDocumentPolicy.DatabaseLocatorHash(shared.SourceKind, shared.SourceKey);
            string bKey = LyricsDocumentPolicy.ComputeOriginalBindingKey(
                LyricsDocumentPolicy.SourceDatabase, LyricsDocumentPolicy.OwnerSong, 100, sHash, lHash, prep.OriginalHash);
            await db.ExecuteAsync("""
                INSERT INTO LyricsTranslation(
                    MusicId,LanguageKey,OriginalBindingKey,OriginalSource,OriginalOwnerKind,OriginalOwnerId,
                    OriginalRevision,OriginalHash,SourceHash,LocatorHash,TranslationLrc,StorageKind,
                    TranslationPathHash,TranslationFileHash,Provenance,Override,Suppressed,Revision)
                VALUES(?,?,?,?,?,?,?,?,?,?,?,'database',NULL,NULL,'Automation',0,0,1)
                """, versionA.Id, "简体中文", bKey, LyricsDocumentPolicy.SourceDatabase, LyricsDocumentPolicy.OwnerSong,
                100, shared.Revision, prep.OriginalHash, sHash, lHash, "[00:01.000]版本A译文\n");
            using var editorA = new LyricsEditorViewModel(versionA, database, parser, online, tasks, llm: null);
            using var editorB = new LyricsEditorViewModel(versionB, database, parser, online, tasks);
            await editorA.LoadAsync();
            await editorB.LoadAsync();
            editorB.ShareDraftWith(editorA);
            Check(editorA.TranslationText.Contains("版本A译文") &&
                string.IsNullOrEmpty(editorB.TranslationText) &&
                editorA.TranslationSourceKind == LyricsTranslationSourceKind.Cli &&
                editorB.TranslationSourceKind == LyricsTranslationSourceKind.None,
                "ShareDraftWith must not leak version A CLI translation into version B");
        });

        await Scenario("v28 musicId 63 scenario: opening details preserves Automation original and translation", async () =>
        {
            await db.CreateTableAsync<SongRecord>();
            await db.CreateTableAsync<SongLyricsRecord>();
            await db.CreateTableAsync<VersionLyricsOverrideRecord>();
            await database.Lyrics.InitializeAsync();
            var m = new Music { Id = 63, SongId = 163, Path = Path.Combine(root, "fractal.flac"), Title = "心象的フラクタル" };
            await db.ExecuteAsync("INSERT INTO Song(Id,Title,LyricsSourceMusicId) VALUES(?,?,?)", 163, m.Title, 63);
            await db.InsertAsync(m);
            await db.InsertAsync(new VersionLyricsOverrideRecord
            {
                MusicId = 63, Lyrics = "[00:01.000]心象的フラクタル", LyricsFormat = LyricsFormat.Lrc,
                SourceKind = LyricsDocumentPolicy.AutomationKind, Revision = 1
            });
            var ov = await database.Lyrics.GetAsync(63);
            var prep = WinUIMusicPlayer.Services.Llm.LyricsTranslationPipeline.Prepare(parser, ov.Document, 0, "简体中文", false, default)!;
            string sHash = LyricsDocumentPolicy.Digest(ov.Document.Original.Content);
            string lHash = LyricsDocumentPolicy.DatabaseLocatorHash(ov.SourceKind, ov.SourceKey);
            string bKey = LyricsDocumentPolicy.ComputeOriginalBindingKey(
                LyricsDocumentPolicy.SourceDatabase, LyricsDocumentPolicy.OwnerVersion, 63, sHash, lHash, prep.OriginalHash);
            await db.ExecuteAsync("""
                INSERT INTO LyricsTranslation(
                    MusicId,LanguageKey,OriginalBindingKey,OriginalSource,OriginalOwnerKind,OriginalOwnerId,
                    OriginalRevision,OriginalHash,SourceHash,LocatorHash,TranslationLrc,StorageKind,
                    TranslationPathHash,TranslationFileHash,Provenance,Override,Suppressed,Revision)
                VALUES(?,?,?,?,?,?,?,?,?,?,?,'database',NULL,NULL,'Automation',0,0,1)
                """, 63, "简体中文", bKey, LyricsDocumentPolicy.SourceDatabase, LyricsDocumentPolicy.OwnerVersion,
                63, ov.Revision, prep.OriginalHash, sHash, lHash, "[00:01.000]心象分形\n");

            // Simulate lazy shared SongLyrics materialization with empty LegacyUnknown row
            await db.ExecuteAsync("INSERT INTO SongLyrics(SongId,Lyrics,LyricsFormat,SourceKind,SourceKey,Revision,Diagnostic) VALUES(163,'',0,'LegacyUnknown','',1,'')");
            var afterLazy = await database.Lyrics.GetAsync(63);
            Check(afterLazy.SourceKind == LyricsDocumentPolicy.AutomationKind &&
                afterLazy.Document.Original.Content == "[00:01.000]心象的フラクタル",
                "lazy SongLyrics insert must not wipe VersionLyricsOverride");

            using var editor = new LyricsEditorViewModel(m, database, parser, online, tasks, llm: null);
            await editor.LoadAsync();
            Check(editor.OriginalText.Contains("心象的フラクタル") &&
                editor.TranslationText.Contains("心象分形") &&
                editor.TranslationSourceKind == LyricsTranslationSourceKind.Cli &&
                editor.OriginalSourceKind == LyricsOriginalSourceKind.Cli &&
                editor.PronunciationSourceKind == LyricsPronunciationSourceKind.None &&
                !editor.HasChanges,
                "editor must show both Automation original and CLI zh-CN translation cleanly");
        });

        await Scenario("same-directory sidecar lrc translation and pronunciation sources", async () =>
        {
            string savedOrder = AppSettings.LyricsSourceOrder;
            AppSettings.LyricsSourceOrder = LyricsSourcePriority.DefaultOrder;
            try
            {
                string dir = Path.Combine(root, "sidecar-sources");
                Directory.CreateDirectory(dir);
                string audioPath = Path.Combine(dir, "track.flac");
                await File.WriteAllBytesAsync(audioPath, []);
                await File.WriteAllTextAsync(Path.Combine(dir, "track.lrc"), "[00:01.000]朝の光\n");
                await File.WriteAllTextAsync(Path.Combine(dir, "track_Translated.lrc"), "[00:01.000]晨光\n");
                await File.WriteAllTextAsync(Path.Combine(dir, "track_Pronunciation.lrc"), "[00:01.000]asa no hikari\n");

                var music = new Music { Id = 170, SongId = 1700, Path = audioPath, Title = "Before", Duration = TimeSpan.FromSeconds(10) };
                await db.InsertAsync(music);

                using var editor = new LyricsEditorViewModel(music, database, parser, online, tasks);
                await editor.LoadAsync();
                Check(editor.OriginalSourceKind == LyricsOriginalSourceKind.LocalFile &&
                    editor.OriginalSourceNotice.Contains("track.lrc") &&
                    editor.TranslationSourceKind == LyricsTranslationSourceKind.LocalFile &&
                    editor.TranslationSourceNotice.Contains("track_Translated.lrc") &&
                    editor.PronunciationSourceKind == LyricsPronunciationSourceKind.LocalFile &&
                    editor.PronunciationSourceNotice.Contains("track_Pronunciation.lrc") &&
                    !editor.HasChanges,
                    "editor must display LocalFile source kind and exact sidecar filenames for all 3 tabs");

                // Metadata-only save must NOT write local sidecar lyrics into DB
                var metaDraft = new Music { Id = 170, SongId = 1700, Path = audioPath, Title = "After", Duration = TimeSpan.FromSeconds(10) };
                Check(await editor.SaveAsync(metadataDraft: metaDraft), "metadata-only save with local sidecar must succeed");
                var dbAfterMeta = await database.Lyrics.GetAsync(170);
                Check(string.IsNullOrWhiteSpace(dbAfterMeta.Document.Original.Content),
                    "metadata-only save must not copy local sidecar lyrics into database");

                // Editing only translation saves file-scoped LyricsTranslation without writing DB original
                editor.TranslationText = "[00:01.000]清晨的光\n";
                Check(await editor.SaveAsync(), "translation-only edit on local sidecar must save");
                var dbAfterTrans = await database.Lyrics.GetAsync(170);
                Check(string.IsNullOrWhiteSpace(dbAfterTrans.Document.Original.Content),
                    "translation-only save on local sidecar must not overwrite DB original");
                var transRows = await database.Lyrics.GetTranslationsAsync(170);
                Check(transRows.Any(r => r.OriginalSource == LyricsDocumentPolicy.SourceFile &&
                    r.TranslationLrc?.Contains("清晨的光") == true),
                    "file-scoped translation must be stored in LyricsTranslation with OriginalSource='file'");

                // Cross-version ShareDraftWith isolation: second song member must not inherit sidecar draft
                var sibling = new Music { Id = 171, SongId = 1700, Path = Path.Combine(dir, "other.flac"), Title = "Other" };
                await db.InsertAsync(sibling);
                using var siblingEditor = new LyricsEditorViewModel(sibling, database, parser, online, tasks);
                await siblingEditor.LoadAsync();
                siblingEditor.ShareDraftWith(editor);
                Check(string.IsNullOrEmpty(siblingEditor.OriginalText),
                    "ShareDraftWith must not leak per-file sidecar lyrics to another version");
            }
            finally { AppSettings.LyricsSourceOrder = savedOrder; }
        });

        await Scenario("local generated pronunciation preview does not persist on original edit", async () =>
        {
            bool savedPronEnabled = AppSettings.IsLyricsPronunciationEnabled;
            bool savedJpEnabled = AppSettings.IsJapanesePronunciationEnabled;
            AppSettings.IsLyricsPronunciationEnabled = true;
            AppSettings.IsJapanesePronunciationEnabled = true;
            try
            {
                var music = new Music { Id = 172, SongId = 1720, Path = Path.Combine(root, "localgen.flac"), Title = "Gen", Duration = TimeSpan.FromSeconds(10) };
                await db.InsertAsync(music);
                await db.ExecuteAsync("""
                    INSERT INTO VersionLyricsOverride(MusicId,Lyrics,LyricsFormat,TranslatedLyrics,PronunciationLyrics,Revision,SourceKind,SourceKey,Diagnostic)
                    VALUES(172,'[00:01.000]朝の光',1,NULL,NULL,1,'Automation','','')
                    """);
                using var editor = new LyricsEditorViewModel(music, database, parser, online, tasks, llm: null,
                    generatePronunciation: (_, _, _) => Task.FromResult<string?>("[00:01.000]asa no hikari\n"));
                await editor.LoadAsync();
                Check(editor.OriginalSourceKind == LyricsOriginalSourceKind.Cli &&
                    editor.PronunciationSourceKind == LyricsPronunciationSourceKind.LocalGenerated &&
                    editor.PronunciationText.Contains("asa no hikari") &&
                    !editor.HasChanges,
                    "local generated pronunciation should preview without marking draft dirty");

                // Save original-only edit; transient generated pronunciation must NOT persist
                editor.OriginalText = "[00:01.000]朝の光へ\n";
                Check(await editor.SaveAsync(), "original-only edit should save");
                var afterOrig = await database.Lyrics.GetAsync(172);
                Check(string.IsNullOrWhiteSpace(afterOrig.Document.PronunciationLrc),
                    "transient LocalGenerated pronunciation must not persist on original-only save");

                // Explicitly edit pronunciation -> flips to ManualEdit and persists
                editor.PronunciationText = "[00:01.000]asa no hikari e\n";
                Check(editor.PronunciationSourceKind == LyricsPronunciationSourceKind.ManualEdit,
                    "editing pronunciation must switch source caption to ManualEdit");
                Check(await editor.SaveAsync(), "edited pronunciation must save");
                var afterPron = await database.Lyrics.GetAsync(172);
                Check(afterPron.Document.PronunciationLrc?.Contains("asa no hikari e") == true &&
                    editor.PronunciationSourceKind == LyricsPronunciationSourceKind.Database,
                    "explicitly edited pronunciation must persist and display Database source");
            }
            finally
            {
                AppSettings.IsLyricsPronunciationEnabled = savedPronEnabled;
                AppSettings.IsJapanesePronunciationEnabled = savedJpEnabled;
            }
        });

        await Scenario("cli pronunciation displays Cli source notice", async () =>
        {
            var music = new Music { Id = 173, SongId = 1730, Path = Path.Combine(root, "clipron.flac"), Title = "CliPron", Duration = TimeSpan.FromSeconds(10) };
            await db.InsertAsync(music);
            await db.ExecuteAsync("""
                INSERT INTO VersionLyricsOverride(MusicId,Lyrics,LyricsFormat,TranslatedLyrics,PronunciationLyrics,Revision,SourceKind,SourceKey,Diagnostic)
                VALUES(173,'[00:01.000]朝の光',1,NULL,'[00:01.000]asa no hikari',1,'Automation','','')
                """);
            using var editor = new LyricsEditorViewModel(music, database, parser, online, tasks);
            await editor.LoadAsync();
            Check(editor.OriginalSourceKind == LyricsOriginalSourceKind.Cli &&
                editor.PronunciationSourceKind == LyricsPronunciationSourceKind.Cli &&
                editor.PronunciationText.Contains("asa no hikari"),
                "Automation VersionLyricsOverride pronunciation must display Cli source");
        });

        await Scenario("load raises PropertyChanged on captured UI SynchronizationContext", async () =>
        {
            var prevCtx = SynchronizationContext.Current;
            var uiCtx = new TrackingSyncContext();
            SynchronizationContext.SetSynchronizationContext(uiCtx);
            try
            {
                var music = new Music { Id = 174, SongId = 1740, Path = Path.Combine(root, "uithread.flac"), Title = "UiThread", Duration = TimeSpan.FromSeconds(10) };
                await db.InsertAsync(music);
                await db.ExecuteAsync("""
                    INSERT INTO VersionLyricsOverride(MusicId,Lyrics,LyricsFormat,TranslatedLyrics,PronunciationLyrics,Revision,SourceKind,SourceKey,Diagnostic)
                    VALUES(174,'[00:01.000]朝の光',1,NULL,NULL,1,'Automation','','')
                    """);
                using var editor = new LyricsEditorViewModel(music, database, parser, online, tasks, llm: null,
                    generatePronunciation: (_, _, _) => Task.FromResult<string?>("[00:01.000]asa no hikari\n"));
                var offThreadProps = new List<string>();
                editor.PropertyChanged += (_, e) =>
                {
                    if (!ReferenceEquals(SynchronizationContext.Current, uiCtx))
                        offThreadProps.Add(e.PropertyName ?? "<null>");
                };
                await editor.LoadAsync();
                Check(offThreadProps.Count == 0,
                    "PropertyChanged fired off UI SynchronizationContext: " + string.Join(", ", offThreadProps));
                Check(editor.OriginalSourceKind == LyricsOriginalSourceKind.Cli,
                    "DB Automation track loaded cleanly on UI SynchronizationContext");
            }
            finally { SynchronizationContext.SetSynchronizationContext(prevCtx); }
        });

        await Scenario("H4+M4: queueMetadata saves original edit and language translation atomically", async () =>
        {
            var music = new Music { Id = 180, SongId = 1800, Path = Path.Combine(root, "joint-file.flac"), Title = "Joint", Duration = TimeSpan.FromSeconds(10) };
            await db.InsertAsync(music);
            await db.ExecuteAsync("INSERT INTO Song(Id,Title,LyricsSourceMusicId) VALUES(1800,'Joint',180)");
            await db.InsertAsync(new SongLyricsRecord { SongId = 1800, Lyrics = "[00:01.000]Old line", LyricsFormat = LyricsFormat.Lrc, SourceKind = "User", Revision = 1 });
            var snap = await database.Lyrics.GetAsync(180);
            var prep = WinUIMusicPlayer.Services.Llm.LyricsTranslationPipeline.Prepare(parser, snap.Document, 10000, "简体中文", false, default)!;
            string sHash = LyricsDocumentPolicy.Digest(snap.Document.Original.Content);
            string lHash = LyricsDocumentPolicy.DatabaseLocatorHash(snap.SourceKind, snap.SourceKey);
            string bKey = LyricsDocumentPolicy.ComputeOriginalBindingKey(LyricsDocumentPolicy.SourceDatabase, LyricsDocumentPolicy.OwnerSong, 1800, sHash, lHash, prep.OriginalHash);
            await db.ExecuteAsync("""
                INSERT INTO LyricsTranslation(
                    MusicId,LanguageKey,OriginalBindingKey,OriginalSource,OriginalOwnerKind,OriginalOwnerId,
                    OriginalRevision,OriginalHash,SourceHash,LocatorHash,TranslationLrc,StorageKind,
                    TranslationPathHash,TranslationFileHash,Provenance,Override,Suppressed,Revision)
                VALUES(180,'简体中文',?,'database','song',1800,1,?,?,?,'[00:01.000]旧译文\n','database',NULL,NULL,'Automation',0,0,1)
                """, bKey, prep.OriginalHash, sHash, lHash);

            using var editor = new LyricsEditorViewModel(music, database, parser, online, tasks);
            await editor.LoadAsync();
            editor.OriginalText = "[00:01.000]New line";
            editor.TranslationText = "[00:01.000]新译文";
            Check(await editor.SaveAsync(queueMetadata: true, metadataDraft: new Music { Id = 180, SongId = 1800, Path = music.Path, Title = "Joint Updated", Duration = music.Duration }),
                "joint original + language translation file save must succeed");
            var rows = await database.Lyrics.GetTranslationsAsync(180);
            Check(rows.Any(r => r.TranslationLrc?.Contains("新译文") == true && r.Provenance == "User"),
                "joint file save must persist rebound language translation instead of dropping it");
        });

        await Scenario("H5: editing pronunciation only never leaks overlaid CLI translation into shared SongLyrics", async () =>
        {
            var music = new Music { Id = 181, SongId = 1810, Path = Path.Combine(root, "pron-only.flac"), Title = "PronOnly", Duration = TimeSpan.FromSeconds(10) };
            await db.InsertAsync(music);
            await db.ExecuteAsync("INSERT INTO Song(Id,Title,LyricsSourceMusicId) VALUES(1810,'PronOnly',181)");
            await db.InsertAsync(new SongLyricsRecord { SongId = 1810, Lyrics = "[00:01.000]Hello", LyricsFormat = LyricsFormat.Lrc, TranslatedLyrics = null, SourceKind = "User", Revision = 1 });
            var snap = await database.Lyrics.GetAsync(181);
            var prep = WinUIMusicPlayer.Services.Llm.LyricsTranslationPipeline.Prepare(parser, snap.Document, 10000, "简体中文", false, default)!;
            string sHash = LyricsDocumentPolicy.Digest(snap.Document.Original.Content);
            string lHash = LyricsDocumentPolicy.DatabaseLocatorHash(snap.SourceKind, snap.SourceKey);
            string bKey = LyricsDocumentPolicy.ComputeOriginalBindingKey(LyricsDocumentPolicy.SourceDatabase, LyricsDocumentPolicy.OwnerSong, 1810, sHash, lHash, prep.OriginalHash);
            await db.ExecuteAsync("""
                INSERT INTO LyricsTranslation(
                    MusicId,LanguageKey,OriginalBindingKey,OriginalSource,OriginalOwnerKind,OriginalOwnerId,
                    OriginalRevision,OriginalHash,SourceHash,LocatorHash,TranslationLrc,StorageKind,
                    TranslationPathHash,TranslationFileHash,Provenance,Override,Suppressed,Revision)
                VALUES(181,'简体中文',?,'database','song',1810,1,?,?,?,'[00:01.000]独立版本译文\n','database',NULL,NULL,'Automation',0,0,1)
                """, bKey, prep.OriginalHash, sHash, lHash);

            using var editor = new LyricsEditorViewModel(music, database, parser, online, tasks);
            await editor.LoadAsync();
            editor.PronunciationText = "[00:01.000]he-lo";
            Check(await editor.SaveAsync(), "pronunciation-only edit saves");
            var shared = await db.FindAsync<SongLyricsRecord>(1810);
            Check(shared.TranslatedLyrics is null && shared.PronunciationLyrics?.Contains("he-lo") == true,
                "pronunciation-only save must not copy overlaid CLI translation into SongLyrics.TranslatedLyrics");
            Check(!editor.HasChanges &&
                editor.TranslationSourceKind == LyricsTranslationSourceKind.Cli &&
                editor.TranslationText.Contains("独立版本译文"),
                "pronunciation-only save keeps overlaid CLI translation baseline and clean state while editor stays open");
            Check(await editor.SaveAsync(), "second save while editor stays open is a clean no-op");
            var sharedAfterSecond = await db.FindAsync<SongLyricsRecord>(1810);
            Check(sharedAfterSecond.TranslatedLyrics is null,
                "second save after pronunciation-only edit must still keep SongLyrics.TranslatedLyrics null");
        });

        await Scenario("M2: ShareDraftWith before child LoadAsync does not skip version sidecar loading", async () =>
        {
            string dir = Path.Combine(root, "m2-share");
            Directory.CreateDirectory(dir);
            string pathA = Path.Combine(dir, "a.flac");
            string pathB = Path.Combine(dir, "b.flac");
            await File.WriteAllBytesAsync(pathA, []);
            await File.WriteAllBytesAsync(pathB, []);
            await File.WriteAllTextAsync(Path.Combine(dir, "b.lrc"), "[00:01.000]Version B sidecar\n");
            var vA = new Music { Id = 182, SongId = 1820, Path = pathA, Title = "Group", Duration = TimeSpan.FromSeconds(10) };
            var vB = new Music { Id = 183, SongId = 1820, Path = pathB, Title = "Group", Duration = TimeSpan.FromSeconds(10) };
            await db.ExecuteAsync("INSERT INTO Song(Id,Title,LyricsSourceMusicId) VALUES(1820,'Group',182)");
            await db.InsertAsync(vA);
            await db.InsertAsync(vB);
            await db.InsertAsync(new SongLyricsRecord { SongId = 1820, Lyrics = "[00:01.000]Shared A", LyricsFormat = LyricsFormat.Lrc, SourceKind = "User", Revision = 1 });

            using var editorA = new LyricsEditorViewModel(vA, database, parser, online, tasks);
            await editorA.LoadAsync();
            using var editorB = new LyricsEditorViewModel(vB, database, parser, online, tasks);
            editorB.ShareDraftWith(editorA);
            await editorB.LoadAsync();
            Check(editorB.OriginalText.Contains("Version B sidecar") && editorB.OriginalSourceKind == LyricsOriginalSourceKind.LocalFile,
                "calling ShareDraftWith before version B loads must not skip B's own sidecar");
        });

        await Scenario("M3: concurrent language translation save rejects stale draft", async () =>
        {
            var music = new Music { Id = 184, SongId = 1840, Path = Path.Combine(root, "m3-cas.flac"), Title = "Cas", Duration = TimeSpan.FromSeconds(10) };
            await db.ExecuteAsync("INSERT INTO Song(Id,Title,LyricsSourceMusicId) VALUES(1840,'Cas',184)");
            await db.InsertAsync(music);
            await db.InsertAsync(new SongLyricsRecord { SongId = 1840, Lyrics = "[00:01.000]Line", LyricsFormat = LyricsFormat.Lrc, SourceKind = "User", Revision = 1 });
            var snap = await database.Lyrics.GetAsync(184);
            var prep = WinUIMusicPlayer.Services.Llm.LyricsTranslationPipeline.Prepare(parser, snap.Document, 10000, "简体中文", false, default)!;
            string sHash = LyricsDocumentPolicy.Digest(snap.Document.Original.Content);
            string lHash = LyricsDocumentPolicy.DatabaseLocatorHash(snap.SourceKind, snap.SourceKey);
            string bKey = LyricsDocumentPolicy.ComputeOriginalBindingKey(LyricsDocumentPolicy.SourceDatabase, LyricsDocumentPolicy.OwnerSong, 1840, sHash, lHash, prep.OriginalHash);
            await db.ExecuteAsync("""
                INSERT INTO LyricsTranslation(
                    MusicId,LanguageKey,OriginalBindingKey,OriginalSource,OriginalOwnerKind,OriginalOwnerId,
                    OriginalRevision,OriginalHash,SourceHash,LocatorHash,TranslationLrc,StorageKind,
                    TranslationPathHash,TranslationFileHash,Provenance,Override,Suppressed,Revision)
                VALUES(184,'简体中文',?,'database','song',1840,1,?,?,?,'[00:01.000]v1\n','database',NULL,NULL,'Automation',0,0,1)
                """, bKey, prep.OriginalHash, sHash, lHash);

            using var first = new LyricsEditorViewModel(music, database, parser, online, tasks);
            using var second = new LyricsEditorViewModel(music, database, parser, online, tasks);
            await first.LoadAsync();
            await second.LoadAsync();
            first.TranslationText = "[00:01.000]v2";
            Check(await first.SaveAsync(), "first translation editor save succeeds");
            second.TranslationText = "[00:01.000]stale";
            Check(!await second.SaveAsync(), "stale second translation editor save must report conflict");
            var row = await database.Lyrics.GetTranslationAsync(184, "简体中文", bKey);
            Check(row?.TranslationLrc?.Contains("v2") == true && row.Revision == 2,
                "winning translation must remain untouched after stale conflict");
        });

        await Scenario("M7: editing LLM cache translation with zero LyricsTranslation rows writes LyricsTranslation, not SongLyrics", async () =>
        {
            var music = new Music { Id = 185, SongId = 1850, Path = Path.Combine(root, "m7-llm.flac"), Title = "M7", Duration = TimeSpan.FromSeconds(10) };
            await db.ExecuteAsync("INSERT INTO Song(Id,Title,LyricsSourceMusicId) VALUES(1850,'M7',185)");
            await db.InsertAsync(music);
            await db.InsertAsync(new SongLyricsRecord { SongId = 1850, Lyrics = "[00:01.000]Starlight", LyricsFormat = LyricsFormat.Lrc, SourceKind = "User", Revision = 1 });
            var llm = new TestLlmTranslationService { CachedTranslation = ("[00:01.000]星光\n", "简体中文", false) };
            using var editor = new LyricsEditorViewModel(music, database, parser, online, tasks, llm);
            await editor.LoadAsync();
            editor.TranslationText = "[00:01.000]璀璨星光";
            Check(await editor.SaveAsync(), "edited LLM cache translation saves");
            var shared = await db.FindAsync<SongLyricsRecord>(1850);
            var rows = await database.Lyrics.GetTranslationsAsync(185);
            Check(shared.TranslatedLyrics is null && rows.Any(r => r.TranslationLrc?.Contains("璀璨星光") == true),
                "editing LLM cache translation must persist in LyricsTranslation rather than SongLyrics");
        });

        await Scenario("M5: KRC sidecar LocatorHash uses pre-import content hash matching playback", async () =>
        {
            string dir = Path.Combine(root, "m5-krc");
            Directory.CreateDirectory(dir);
            string audioPath = Path.Combine(dir, "krc.flac");
            await File.WriteAllBytesAsync(audioPath, []);
            const string krcRaw = "[language:eyJjb250ZW50IjpbXX0=]\n[1000,1000]<0,500,0>你<500,500,0>好\n";
            string krcPath = Path.Combine(dir, "krc.krc");
            await File.WriteAllTextAsync(krcPath, krcRaw);
            var (readText, byteHash) = await LyricsFilePolicy.ReadSourceAsync(krcPath, default);
            string preImportLocator = Convert.ToHexString(LyricsSidecarReader.ComputeContentHash(readText));
            var music = new Music { Id = 186, SongId = 1860, Path = audioPath, Title = "Krc", Duration = TimeSpan.FromSeconds(10) };
            await db.InsertAsync(music);
            var imported = parser.Import(readText, token: default);
            var prep = WinUIMusicPlayer.Services.Llm.LyricsTranslationPipeline.Prepare(parser, imported, 10000, "简体中文", false, default)!;
            string bKey = LyricsDocumentPolicy.ComputeOriginalBindingKey(LyricsDocumentPolicy.SourceFile, LyricsDocumentPolicy.OwnerFile, 186, byteHash, preImportLocator, prep.OriginalHash);
            await db.ExecuteAsync("""
                INSERT INTO LyricsTranslation(
                    MusicId,LanguageKey,OriginalBindingKey,OriginalSource,OriginalOwnerKind,OriginalOwnerId,
                    OriginalRevision,OriginalHash,SourceHash,LocatorHash,TranslationLrc,StorageKind,
                    TranslationPathHash,TranslationFileHash,Provenance,Override,Suppressed,Revision)
                VALUES(186,'简体中文',?,'file','file',186,0,?,?,?,'[00:01.000]KRC译文\n','database',NULL,NULL,'Automation',0,0,1)
                """, bKey, prep.OriginalHash, byteHash, preImportLocator);
            using var editor = new LyricsEditorViewModel(music, database, parser, online, tasks);
            await editor.LoadAsync();
            Check(editor.TranslationSourceKind == LyricsTranslationSourceKind.Cli &&
                editor.TranslationText.Contains("KRC译文"),
                "editor must match pre-import LocatorHash for KRC sidecar with [language:] header");
        });

        await Scenario("M8: multiple translation rows prioritize all target-language rows before earlier non-target language", async () =>
        {
            var music = new Music { Id = 187, SongId = 1870, Path = Path.Combine(root, "m8-lang.flac"), Title = "M8", Duration = TimeSpan.FromSeconds(10) };
            await db.ExecuteAsync("INSERT INTO Song(Id,Title,LyricsSourceMusicId) VALUES(1870,'M8',187)");
            await db.InsertAsync(music);
            await db.InsertAsync(new SongLyricsRecord { SongId = 1870, Lyrics = "[00:01.000]Morning", LyricsFormat = LyricsFormat.Lrc, SourceKind = "User", Revision = 1 });
            var snap = await database.Lyrics.GetAsync(187);
            var prep = WinUIMusicPlayer.Services.Llm.LyricsTranslationPipeline.Prepare(parser, snap.Document, 10000, "简体中文", false, default)!;
            string sHash = LyricsDocumentPolicy.Digest(snap.Document.Original.Content);
            string lHash = LyricsDocumentPolicy.DatabaseLocatorHash(snap.SourceKind, snap.SourceKey);
            string validZhKey = LyricsDocumentPolicy.ComputeOriginalBindingKey(LyricsDocumentPolicy.SourceDatabase, LyricsDocumentPolicy.OwnerSong, 1870, sHash, lHash, prep.OriginalHash);
            // Insert an earlier non-target row (English) plus a stale zh-CN row and a valid zh-CN row
            await db.ExecuteAsync("""
                INSERT INTO LyricsTranslation(
                    MusicId,LanguageKey,OriginalBindingKey,OriginalSource,OriginalOwnerKind,OriginalOwnerId,
                    OriginalRevision,OriginalHash,SourceHash,LocatorHash,TranslationLrc,StorageKind,
                    TranslationPathHash,TranslationFileHash,Provenance,Override,Suppressed,Revision)
                VALUES
                    (187,'English',?,'database','song',1870,1,?,?,?,'[00:01.000]English\n','database',NULL,NULL,'Automation',0,0,1),
                    (187,'简体中文','STALE_KEY','database','song',1870,1,'STALE','STALE','STALE','[00:01.000]旧中文\n','database',NULL,NULL,'Automation',0,0,1),
                    (187,'简体中文',?,'database','song',1870,1,?,?,?,'[00:01.000]有效中文\n','database',NULL,NULL,'Automation',0,0,1)
                """, LyricsDocumentPolicy.ComputeOriginalBindingKey(LyricsDocumentPolicy.SourceDatabase, LyricsDocumentPolicy.OwnerSong, 1870, sHash, lHash, prep.OriginalHash),
                prep.OriginalHash, sHash, lHash, validZhKey, prep.OriginalHash, sHash, lHash);
            using var editor = new LyricsEditorViewModel(music, database, parser, online, tasks);
            await editor.LoadAsync();
            Check(editor.TranslationText.Contains("有效中文"),
                "valid target-language row must win over alphabetically earlier English row even when stale target row exists");
        });

        await Scenario("H5b: LocalFile primary original stays intact and clean after language translation-only save", async () =>
        {
            string dir = Path.Combine(root, "local-trans-save");
            Directory.CreateDirectory(dir);
            string audioPath = Path.Combine(dir, "local.flac");
            await File.WriteAllBytesAsync(audioPath, []);
            const string sidecarLrc = "[00:01.000]Sidecar line\n";
            string lrcPath = Path.Combine(dir, "local.lrc");
            await File.WriteAllTextAsync(lrcPath, sidecarLrc);
            var music = new Music { Id = 188, SongId = 1880, Path = audioPath, Title = "LocalTrans", Duration = TimeSpan.FromSeconds(10) };
            await db.ExecuteAsync("INSERT INTO Song(Id,Title,LyricsSourceMusicId) VALUES(1880,'LocalTrans',188)");
            await db.InsertAsync(music);
            await db.InsertAsync(new SongLyricsRecord { SongId = 1880, Lyrics = "[00:01.000]Db line", LyricsFormat = LyricsFormat.Lrc, SourceKind = "User", Revision = 1 });

            using var editor = new LyricsEditorViewModel(music, database, parser, online, tasks);
            await editor.LoadAsync();
            Check(editor.OriginalSourceKind == LyricsOriginalSourceKind.LocalFile &&
                editor.OriginalText.Contains("Sidecar line"),
                "initial load selects local sidecar as primary original");

            editor.TranslationText = "[00:01.000]本地译文";
            Check(await editor.SaveAsync(), "language translation-only save succeeds when LocalFile is primary");
            Check(!editor.HasChanges &&
                editor.OriginalSourceKind == LyricsOriginalSourceKind.LocalFile &&
                editor.OriginalText.Contains("Sidecar line") &&
                editor.TranslationText.Contains("本地译文"),
                "translation-only save preserves LocalFile original baseline and source without leaving draft dirty");
            var sharedAfter = await db.FindAsync<SongLyricsRecord>(1880);
            Check(sharedAfter.Lyrics.Contains("Db line") && sharedAfter.Revision == 1,
                "translation-only save must not overwrite DB original lyrics or revision");
        });

        await Scenario("SaveFieldsAsync rolls back original update when language translation CAS fails", async () =>
        {
            var music = new Music { Id = 189, SongId = 1890, Path = Path.Combine(root, "rollback-cas.flac"), Title = "Rollback", Duration = TimeSpan.FromSeconds(10) };
            await db.ExecuteAsync("INSERT INTO Song(Id,Title,LyricsSourceMusicId) VALUES(1890,'Rollback',189)");
            await db.InsertAsync(music);
            await db.InsertAsync(new SongLyricsRecord { SongId = 1890, Lyrics = "[00:01.000]Original v1", LyricsFormat = LyricsFormat.Lrc, SourceKind = "User", Revision = 1 });
            var updatedDoc = parser.Import("[00:01.000]Original v2");
            var changes = new LyricsFieldChanges(OriginalChanged: true, NativeTranslationChanged: false, LanguageTranslationChanged: true, PronunciationChanged: false);
            bool committed = await database.Lyrics.SaveFieldsAsync(
                music.Id, updatedDoc, expectedRevision: 1, sourceKind: "User", changes: changes,
                expectedOwnerId: 1890,
                languageKey: "简体中文",
                originalBindingKey: "rollback-binding-key",
                originalSource: LyricsDocumentPolicy.SourceDatabase,
                originalOwnerKind: LyricsDocumentPolicy.OwnerSong,
                originalOwnerId: 1890,
                originalRevision: 2,
                originalHash: "oh",
                sourceHash: "sh",
                locatorHash: "lh",
                languageTranslationLrc: "[00:01.000]新译文\n",
                clearLanguageTranslation: false,
                expectedTranslationRevision: 99);
            Check(!committed, "SaveFieldsAsync must return false when translation CAS fails");
            var after = await db.FindAsync<SongLyricsRecord>(1890);
            Check(after.Revision == 1 && after.Lyrics == "[00:01.000]Original v1",
                "original lyrics update must roll back completely when translation CAS fails inside the same transaction");
        });

        if (failures.Count > 0) throw new Exception(string.Join("\n", failures));
    }

    private sealed class TrackingSyncContext : SynchronizationContext
    {
        public override void Post(SendOrPostCallback d, object? state)
        {
            ThreadPool.QueueUserWorkItem(_ =>
            {
                var old = Current;
                SetSynchronizationContext(this);
                try { d(state); }
                finally { SetSynchronizationContext(old); }
            });
        }
    }

    private sealed class TestLlmTranslationService : ILlmTranslationService
    {
        public string? Result { get; init; }
        public (string? TranslationLrc, string? TargetLanguage, bool IsManualOverride) CachedTranslation { get; init; }
        public TaskCompletionSource<string?>? Pending { get; init; }
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<string?> TranslateAsync(Music music, LyricsDocument document, CancellationToken token = default)
            => Task.FromResult<string?>(null);

        public Task<(string? TranslationLrc, string? TargetLanguage, bool IsManualOverride)> TryGetCachedTranslationEntryAsync(
            Music music, LyricsDocument document, CancellationToken token = default)
            => Task.FromResult(CachedTranslation);

        public async Task<string?> TranslateManuallyAsync(Music music, LyricsDocument document, CancellationToken token = default)
        {
            Started.TrySetResult();
            if (Pending is not null) return await Pending.Task.WaitAsync(token);
            return Result;
        }
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
