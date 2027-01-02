#if LIBRARY_MSIX_TEST
using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using SQLite;
using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.ViewModel;
using WinUIMusicPlayer.Services.Automation;
using WinUIMusicPlayer.Services.Lyrics;
using WinUIMusicPlayer.Services.Llm;
using WinUIMusicPlayer.Services.LastFm;
using WinUIMusicPlayer.Services.WebDav;

namespace WinUIMusicPlayer.Services;

// 仅测试发布编入。执行别名启动真实播放器入口，跳过 UI、单实例互斥和音频。
internal static partial class LibraryMsixHost
{
    private sealed class FixtureCache(string local, MusicDatabaseService database, RemoteAudioCache cache) : IMaintenanceRuntime, IScanRuntime
    {
        internal readonly RemoteAudioCache Cache = cache;
        public MusicDatabaseService Database => database;
        internal string Root => Path.Combine(local, "MusicCoverCache");
        internal string LeasedPath { get; private set; } = "";
        internal RemoteAudioCache.CacheFile? Lease;
        public long CacheRevision { get; set; }
        public string CacheRoot => "";
        public RemoteSourceBriefInfo WithProgress(RemoteSourceBriefInfo source) => source;
        public (bool Enabled, long? Limit) Policy => (Cache.Enabled, Cache.Policy?.LimitBytes);
        public void ClearRemote(string root) => Cache.Clear(root, local);
        public void Refresh() { }
        public (string State, Action<bool>? Finish) ReserveAnalysisRetry(DateTime cutoff) => ("no_failures", null);

        internal void Acquire()
        {
            Cache.Configure(true, Root, null);
            var entry = new WebDavEntry("/sample", "sample", false, 3, "tag", null);
            var directory = Directory.CreateDirectory(WebDavCachePaths.Audio(Root)).FullName;
            LeasedPath = Path.Combine(directory, RemoteAudioCache.GetKey("fixture", entry) + ".audio");
            File.WriteAllBytes(LeasedPath, new byte[] { 1, 2, 3 });
            Lease = Cache.AcquireCompleteRead("fixture", entry) ?? throw new IOException("Audio lease missing");
        }
    }

    internal static int CrashDuringPreparation;
    internal static int CrashAfterReplace;
    internal static int CrashCollection;

    internal static async Task<int> RunAsync()
    {
        if (!Windows.ApplicationModel.Package.Current.Id.Name.StartsWith("Sincerus.LibraryTest.", StringComparison.Ordinal))
            return 3;
        string local = AutomationIdentity.Local;
        string marker = Path.Combine(local, "state.txt");
        try
        {
            using var fixture = App.UseMediaServices();
            CheckGrantExpiry();
            var location = LibraryLocation.ForUser(local);
            var session = new PlayerLibrarySession();
            var audioCache = new RemoteAudioCache();
            audioCache.Configure(false, Path.Combine(local, "MusicCoverCache"), null);
            var service = new MusicDatabaseService(NullLogger<MusicDatabaseService>.Instance, new LyricsParser(), null!, audioCache);
            var db = await session.OpenAsync(location, service.InitializeFixtureSchemaAsync, _ => { }, _ => { }, _ => { }, default);
            service.CompleteFixtureInitialization();
            // 只启用隔离包内的空账号，测试过程中不得读取用户凭据或启动网络同步。
            using var lastFmApi = new LastFmApiClient();
            await using var lastFmStore = new LastFmStore(null!, Path.Combine(local, "test-lastfm.json"));
            var lastFm = new LastFmService(lastFmApi, lastFmStore, new LastFmFavoriteStore(() => db));
            var editors = new EditorSessions();
            IDisposable? editor = null;
            int exitAfterCommit = 0;
            int quit = 0;
            Task<Reply> RunControl(Query query, Registration grant, CancellationToken token)
            {
                token.ThrowIfCancellationRequested();
                var option = query.Control!;
                var result = option.Command switch
                {
                    "app status" => new Reply("ok", App: new("ready", true, true)),
                    "app quit" when editors.IsEditing => new Reply("editor_busy"),
                    "app quit" when option.ExpectedStart == Program.Session?.Start =>
                        new Reply("ok", App: new("stopping", Accepted: true)),
                    "dsp presets" or "dsp correction-list" => ControlActions.Snapshot(option, local),
                    _ => new Reply("not_ready")
                };
                return Task.FromResult(result);
            }

            Task<Reply> RunPlayback(Query query, Registration grant, CancellationToken token)
            {
                token.ThrowIfCancellationRequested();
                if (query.Playback?.Launch != true) return Task.FromResult(new Reply("not_ready"));
                File.AppendAllText(Path.Combine(local, "launch-count.txt"), "play\r\n");
                return Task.FromResult(new Reply("queue_empty"));
            }
            Task<Reply> ShaderError(Query query, Registration grant, CancellationToken cancellation)
            {
                const string plugin = "test.error";
                const string status = "ManifestInvalid";
                string message = new IOException(Path.Combine(local, "private-error.hlsl")).Message;
                var result = new ShadersResult(query.Shaders!.Action, RootDirectory: local,
                    Shaders: [new(plugin, "Test", false, status, "1", "", false, false, 0, false, ErrorMessage: message)],
                    Shader: new(plugin, "Test", "", false, status, "1", "", false, false, "default", 1, 0, 0,
                        false, [], ErrorMessage: message),
                    Diagnostics: [new(plugin, status, message), new(plugin, "StartupQuarantined", message)]);
                return Task.FromResult(new Reply("ok", Shaders: result));
            }
            var cacheRuntime = new FixtureCache(local, service, audioCache);
            var host = new LibraryAutomationHost(db, location, service, editors, async engine =>
            {
                // 发布回调已离开提交事务，此时结束宿主使调用者收不到回执。
                if (Interlocked.Exchange(ref exitAfterCommit, 0) != 0) Environment.Exit(86);
                await CheckPublicationAsync(db, engine);
            }, runPlaylists: new PlaylistAutomationService(service, null!),
                runFavorites: new FavoritesAutomationService(service, lastFm),
                runVersions: new VersionsAutomationService(service), runtime: cacheRuntime,
                runShaders: ShaderError, runControl: RunControl, runPlayback: RunPlayback, quitAccepted: () => Interlocked.Exchange(ref quit, 1));
            try
            {
                await lastFm.StartAsync();
                if (await db.ExecuteScalarAsync<int>("SELECT count(*) FROM Music") == 0) await SeedAsync(db, local);
                await using var scale = new LibraryScaleFixture(db, service);
                await LibraryChanges.ReadSnapshotAsync(db, includePlaylists: true);
                var policy = new ReadPolicy("file,database,online,feiniu", "krc,qrc,lrc,ttml", true, "zh", "简体中文");
                int access = await host.ConfigureAsync(null, policy);
                Program.Session?.Ready();
                string command = Path.Combine(local, "request.txt");
                using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(8));
                while (true)
                {
                    await File.WriteAllTextAsync(marker, access.ToString());
                    while (!File.Exists(command) && Volatile.Read(ref quit) == 0) await Task.Delay(50, timeout.Token);
                    if (Volatile.Read(ref quit) != 0) break;
                    string request = await File.ReadAllTextAsync(command);
                    File.Delete(command);
                    if (request == "stop") break;
                    if (await scale.HandleAsync(request)) continue;
                    if (await HandleScanFixtureAsync(request, db, local)) continue;
                    if (await HandleConsistencyCheckAsync(request, db, service)) continue;
                    if (request.Split('|') is ["rebind-track", var rebindMusicText, var rebindSongText])
                    {
                        await db.ExecuteAsync("UPDATE Music SET SongId=?,MetadataRevision=MetadataRevision+1 WHERE Id=?",
                            int.Parse(rebindSongText), int.Parse(rebindMusicText));
                        continue;
                    }
                    switch (request)
                    {
                        case string setup when setup.StartsWith("provider-fixture|", StringComparison.Ordinal):
                            await ConfigureProvidersAsync(db, setup["provider-fixture|".Length..]);
                            continue;
                        case "revoke|multi|undo":
                            await db.ExecuteAsync("DELETE FROM AutomationApproval WHERE BatchId=? AND Direction=?", "multi", "undo");
                            continue;
                        case "collection-crash":
                            Interlocked.Exchange(ref CrashCollection, 1);
                            continue;
                        case "collection-output-fault":
                            await db.ExecuteAsync("""
                                CREATE TRIGGER LoseOutputReceipt BEFORE UPDATE ON AutomationReceipt
                                WHEN NEW.RequestId='collection.lost-output'
                                BEGIN SELECT RAISE(ABORT,'test'); END
                                """);
                            continue;
                        case "collection-output-recover":
                            await db.ExecuteAsync("DROP TRIGGER LoseOutputReceipt");
                            continue;
                        case "collection-fault":
                            for (int i = 1; i <= 3; i++)
                            {
                                string path = Path.Combine(Path.GetDirectoryName(db.DatabasePath)!, $"track{i}.flac");
                                File.WriteAllBytes(path, File.ReadAllBytes(Path.Combine(local, $"track{i}.flac")));
                                await db.ExecuteAsync("UPDATE Music SET Path=?,LocalLocatorKey=? WHERE Id=?", path, Music.GetLocalLocatorKey(path), i);
                            }
                            await db.ExecuteAsync("""
                                CREATE TRIGGER FailCollectionReceipt BEFORE INSERT ON AutomationReceipt
                                WHEN NEW.RequestId='collection.fault'
                                BEGIN SELECT RAISE(ABORT,'test'); END
                                """);
                            continue;
                        case "art-remote":
                            await db.ExecuteAsync("""
                                UPDATE Music SET SourceId=1, Album=CASE WHEN Id<=5 THEN 'First' ELSE 'Second' END,
                                    ImageHash=printf('%064X',Id), CoverOverridePath=''
                                WHERE Id BETWEEN 1 AND 10
                                """);
                            continue;
                        case "art-rescan":
                            string hash = "1-" + Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
                                File.ReadAllBytes(Path.Combine(local, "rescan.png"))));
                            await db.ExecuteAsync("UPDATE Music SET ImageHash=? WHERE Id=1", hash);
                            continue;
                        case "seed-settings":
                        case "check-settings":
                        {
                            string settingsPath = Path.Combine(SavedSettings.DirectoryFor(local), "Settings.json");
                            var format = WinUIMusicPlayer.Helper.SettingsJsonContext.Default.SaveSettings;
                            if (request == "seed-settings")
                            {
                                Directory.CreateDirectory(Path.GetDirectoryName(settingsPath)!);
                                File.WriteAllBytes(settingsPath, System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(
                                    SaveSettings.CreateForNewUser(), format));
                                continue;
                            }
                            var saved = System.Text.Json.JsonSerializer.Deserialize(File.ReadAllBytes(settingsPath), format);
                            if (saved?.DefaultEntry != "Stats" || saved.DefaultPlayList != "album")
                                throw new InvalidDataException("Startup settings mismatch");
                            continue;
                        }
                        case "seed-remote":
                            await db.RunInTransactionAsync(c =>
                            {
                                c.Execute("""
                                    INSERT INTO WebDavSource(Id,Name,Kind,Enabled,ConfigurationRevision,BaseUri,UserName)
                                    VALUES(95,'Isolated',1,1,1,'https://127.0.0.1:1','private-test')
                                    """);
                                c.Execute("""
                                    INSERT INTO RemoteSyncSource(SourceId,AccountKey,FavoritesEnabled,PlaylistsEnabled,Revision)
                                    VALUES(95,'isolated-secret',1,1,1)
                                    """);
                                for (int i = 1; i <= 2; i++)
                                    c.Execute("""
                                        INSERT INTO RemoteSyncOperation(AccountKey,Kind,Title,LocalId,Conflict)
                                        VALUES('95/isolated-secret','Favorite','Visible',?,1)
                                        """, i);
                            });
                            continue;
                        case "seed-snapshots":
                            await db.RunInTransactionAsync(c =>
                            {
                                c.Execute("INSERT INTO PlayList(Id,Name,SortOrder) VALUES(51,'离线查询',1)");
                                c.Execute("INSERT INTO PlayListMusic(Id,PlayListId,MusicId,SongId,[Order]) VALUES(510,51,1,101,1)");
                                c.Execute("UPDATE Song SET IsFavorite=1,FavoriteOrder=1 WHERE Id=101");
                                var started = new DateTime(2020, 1, 5, 12, 0, 0, DateTimeKind.Utc);
                                c.Execute("""
                                    INSERT INTO PlaybackHistory(Id,MusicId,SongIdAtPlay,Title,Author,Album,
                                        DurationPlayedMs,TotalDurationMs,StartedAt,EndedAt)
                                    VALUES(1,1,101,'原始标题','Artist','Album',120000,180000,?,?)
                                    """, started.Ticks, started.AddMinutes(2).Ticks);
                            });
                            continue;
                        case "audio-lease":
                            cacheRuntime.Acquire();
                            continue;
                        case "audio-release":
                            if (!File.Exists(cacheRuntime.LeasedPath)) throw new IOException("Playing file was removed");
                            await cacheRuntime.Lease!.DisposeAsync();
                            cacheRuntime.Lease = null;
                            if (File.Exists(cacheRuntime.LeasedPath)) throw new IOException("Cache did not release the played file");
                            continue;
                        case "audio-move":
                            cacheRuntime.Cache.Configure(true, Path.Combine(local, "ChangedCache"), null);
                            continue;
                        case "job-expire":
                            await db.ExecuteAsync("UPDATE AutomationJob SET LeaseUntil=0 WHERE State IN ('canceling','running')");
                            continue;
                        case "lyric-language":
                            policy = policy with { PronunciationEnabled = true, PronunciationLanguages = "mandarin,cantonese,japanese,korean" };
                            access = await host.ConfigureAsync(null, policy);
                            continue;
                        case "lyric-manual":
                            await db.ExecuteAsync("UPDATE VersionLyricsOverride SET Lyrics='[00:01]Manual',SourceKind='User',Revision=Revision+1 WHERE MusicId=5");
                            continue;
                        case "lyric-instrumental":
                            await db.ExecuteAsync("UPDATE SongLyrics SET Lyrics='',SourceKind='Instrumental',Revision=Revision+1 WHERE SongId=106");
                            continue;
                        case "seed-discovery": await SeedDiscoveryAsync(db, local); continue;
                        case "seed-catalog": await SeedCatalogAsync(db, local); continue;
                        case "seed-missing-files": await SeedMissingFilesAsync(db, local); continue;
                        case "seed-edits": await SeedEditsAsync(db, local); continue;
                        case "crash-prepare": Interlocked.Exchange(ref CrashDuringPreparation, 1); continue;
                        case "crash-replace": Interlocked.Exchange(ref CrashAfterReplace, 1); continue;
                        case "check-merge": await CheckGroupAsync(db, true); continue;
                        case "check-restored": await CheckGroupAsync(db, false); continue;
                        case "change-playlist": await db.ExecuteAsync("UPDATE PlayListMusic SET [Order]=901 WHERE Id=813"); continue;
                        case "manual-genre":
                            await db.ExecuteAsync("UPDATE Music SET Genre='Manual',MetadataRevision=MetadataRevision+1 WHERE Id=16");
                            continue;
                        case "queue-unrelated":
                            await db.ExecuteAsync("INSERT OR IGNORE INTO SongAutoLinkDirty(SongId) VALUES(101)");
                            continue;
                        case "check-queue":
                            if (await db.ExecuteScalarAsync<int>("SELECT count(*) FROM SongAutoLinkDirty WHERE SongId=101") != 1)
                                throw new Exception("Unrelated automatic queue was consumed");
                            continue;
                        case "baseline-aba":
                            await db.ExecuteAsync("UPDATE Music SET Composer='Manual' WHERE Id=15");
                            await db.ExecuteAsync("UPDATE Music SET Composer='Writer' WHERE Id=15");
                            continue;
                        case "check-scan": await service.CheckRescanEditsAsync(db); continue;
                        case "archive":
                            await db.ExecuteAsync("""
                                UPDATE AutomationBatch SET UpdatedUtc=1,Header=json_set(Header,'$.retainUntil',1)
                                WHERE BatchId='history'
                                """);
                            continue;
                        case "seed-compact":
                            await db.RunInTransactionAsync(c =>
                            {
                                c.Execute("""
                                    INSERT OR REPLACE INTO AutomationBatch(BatchId,InstanceId,StateVersion,Header,UpdatedUtc,Archived)
                                    VALUES('expired-compact',(SELECT InstanceId FROM AutomationLibrary WHERE Id=1),1,
                                        json('{"batchId":"expired-compact","state":"completed","retainUntil":1}'),1,0)
                                    """);
                                c.Execute("""
                                    INSERT OR REPLACE INTO AutomaticLyrics(MusicId,SourceKind,TrackPath,SourceRevision,Revision,Lyrics,LyricsFormat)
                                    VALUES(999901,'Auto','',1,1,'[00:01.00]Orphan',1)
                                    """);
                                c.Execute("""
                                    INSERT OR REPLACE INTO MusicLyrics(MusicId,Lyrics,TranslatedLyrics,Krc,TKrc)
                                    VALUES(999902,'[00:01.00]Protected','','','')
                                    """);
                                c.Execute("UPDATE Song SET LyricsSourceMusicId=999902 WHERE Id=101");
                            });
                            continue;
                        case "check-compact":
                            await db.RunInTransactionAsync(c =>
                            {
                                if (c.ExecuteScalar<int>("SELECT Archived FROM AutomationBatch WHERE BatchId='expired-compact'") != 1 ||
                                    c.ExecuteScalar<int>("SELECT count(*) FROM AutomaticLyrics WHERE MusicId=999901") != 0 ||
                                    c.ExecuteScalar<int>("SELECT count(*) FROM MusicLyrics WHERE MusicId=999902") != 1)
                                    throw new Exception("Compact archive, orphan prune or protected lyrics guard failed");
                                c.Execute("UPDATE Song SET LyricsSourceMusicId=1 WHERE Id=101");
                                c.Execute("DELETE FROM MusicLyrics WHERE MusicId=999902");
                            });
                            continue;
                        case "check-album-unread":
                            await service.CheckAlbumUnreadProtectionAsync(db);
                            continue;
                        case "open-editor": editor = editors.Attach(() => Task.CompletedTask); continue;
                        case "close-editor": editor?.Dispose(); continue;
                        case "check-applied": await service.CheckBatchAsync(db); continue;
                        case "edit": await service.EditFixtureAsync(db); continue;
                        case "check-undo": await service.CheckUndoAsync(db); continue;
                        case "write-ack": await service.CheckWriteAcknowledgementAsync(db); continue;
                        case "lose-reply": Interlocked.Exchange(ref exitAfterCommit, 1); continue;
                        case "fault-log":
                        case "fault":
                            string table = request == "fault-log" ? "AutomationChange" : "AutomationReceipt";
                            await db.ExecuteAsync($"""
                                CREATE TRIGGER FaultFixture BEFORE INSERT ON {table} BEGIN
                                    SELECT RAISE(ABORT,'fixture');
                                END
                                """);
                            continue;
                        case "recover": await db.ExecuteAsync("DROP TRIGGER FaultFixture"); continue;
                        case "policy": policy = policy with { Separate = !policy.Separate }; break;
                    }
                    access = await host.ConfigureAsync(request == "policy" ? null : int.Parse(request), policy);
                }
            }
            finally
            {
                Program.Session?.Stopping();
                ReleaseGate();
                await host.StopAsync();
                if (cacheRuntime.Lease != null) await cacheRuntime.Lease.DisposeAsync();
                await lastFm.StopAsync();
                await session.CloseAsync(true);
            }
            await File.WriteAllTextAsync(marker, "closed");
            return 0;
        }
        catch (Exception ex)
        {
            await File.WriteAllTextAsync(marker, ex.ToString());
            return 1;
        }
    }

    private static async Task ConfigureProvidersAsync(SQLiteAsyncConnection db, string portText)
    {
        // Only this random test package can name its four disposable vault entries.
        string package = Windows.ApplicationModel.Package.Current.Id.Name;
        if (!package.StartsWith("Sincerus.LibraryTest.", StringComparison.Ordinal) ||
            !ushort.TryParse(portText, out var port) || port is > 0 and < 1024)
            throw new InvalidOperationException("Invalid test endpoint");
        var vault = new Windows.Security.Credentials.PasswordVault();
        foreach (var kind in new[] { RemoteSourceKind.WebDav, RemoteSourceKind.Jellyfin, RemoteSourceKind.Navidrome, RemoteSourceKind.FeiNiu })
        {
            bool dav = kind == RemoteSourceKind.WebDav;
            string resource = dav ? "OriginalSoundPlayer.WebDav" : "OriginalSoundPlayer.MediaCatalog";
            string key = $"{package}.{kind}";
            if (port == 0)
            {
                try { vault.Remove(vault.Retrieve(resource, key)); }
                catch (Exception ex) when (ex.HResult == unchecked((int)0x80070490)) { }
                continue;
            }

            var source = new WebDavSource
            {
                Kind = kind, Name = kind.ToString(), BaseUri = $"http://127.0.0.1:{port}/{kind}/",
                CredentialKey = key, UserName = "listener", ReadMetadata = false
            };
            vault.Add(new Windows.Security.Credentials.PasswordCredential(resource, key, dav ? package : "v1:" + package));
            await db.RunInTransactionAsync(sql =>
            {
                sql.Insert(source);
                if (dav) return;
                var identity = kind switch
                {
                    RemoteSourceKind.Jellyfin => new RemoteSources.RemoteAccountIdentity(kind, 4.ToString("x32"), 1.ToString("x32")),
                    RemoteSourceKind.Navidrome => new RemoteSources.RemoteAccountIdentity(kind, source.BaseUri.TrimEnd('/'), source.UserName),
                    _ => new RemoteSources.RemoteAccountIdentity(kind, "fixture-server", source.UserName)
                };
                RemoteSyncStore.RegisterNewSource(sql, source);
                sql.Execute("UPDATE RemoteSyncSource SET AccountKey=?,PlaybackEnabled=0 WHERE SourceId=?", identity.AccountKey, source.Id);
                sql.Execute("INSERT INTO RemoteSyncScope(AccountKey,SourceId) VALUES(?,?)", identity.AccountKey, source.Id);
                sql.Execute("INSERT INTO PlayList(Id,Name,SortOrder) VALUES(?,?,1)", 700 + (int)kind, $"Publish {kind}");
            });
        }
    }

    private static void CheckGrantExpiry()
    {
        var policy = new ReadPolicy("", "", false, "", "", WriteUntil: 1, AllowFileWrites: true);
        var expired = new Registration("", "", 1, 1, 2, "", "", policy, Wire.SupportedMain, Wire.SupportedSong, 1);
        if (AutomationCommands.EffectiveTier(expired) != 1) throw new Exception("Expired grant");
        foreach (int version in new[] { 27, 28, 29, 30 })
        {
            var active = expired with { Policy = policy with { WriteUntil = 1234 } };
            var earlier = active with { Schema = version };
            if (!LibraryAutomationHost.CompatibleUpgrade(active, earlier) ||
                LibraryAutomationHost.CompatibleUpgrade(active, earlier with { GrantRevision = 2 }) ||
                LibraryAutomationHost.CompatibleUpgrade(active, earlier with { PolicyRevision = 2 }) ||
                LibraryAutomationHost.CompatibleUpgrade(active, earlier with { PhysicalKey = "moved" }) ||
                LibraryAutomationHost.ResolveExistingTier(active, true, true, 1233) != 3 ||
                LibraryAutomationHost.ResolveExistingTier(active, true, true, 1234) != 1)
                throw new Exception("Incompatible registration upgrade");
        }
        Query[] protectedReads =
        [
            new("audio_export", MusicId: 1),
            new("playlists", Playlist: new("export-m3u8", PlaylistId: 1)),
            new("batch", Batch: new("show", "test")),
            new("playlists", Playlist: new("list"))
        ];
        foreach (var query in protectedReads)
        {
            try { AutomationCommands.RecheckRead(AutomationCommands.Describe(query), expired, 3); }
            catch (UnauthorizedAccessException) { continue; }
            throw new Exception("Grant expired during " + query.Command);
        }
        AutomationCommands.RecheckRead(AutomationCommands.Describe(new("compact", Compact: new(Vacuum: true))), expired, 3);
    }

    private static async Task SeedEditsAsync(SQLiteAsyncConnection db, string local)
    {
        await db.RunInTransactionAsync(c =>
        {
            for (int id = 11; id <= 26; id++)
            {
                string name = id switch { 11 or 15 or 16 => "Old", 12 => "Group", 13 or 14 => "Shared", _ => $"Title {id}" };
                int song = id == 14 ? 113 : id + 100;
                string album = id is 11 or 12 or 13 or 14 ? "Collection" : $"Collection {id}";
                string directory = id == 20 ? local : LibraryLocation.ForUser(local).Preferred;
                string path = Path.Combine(directory, $"edit{id}." + (id == 16 ? "mp3" : "flac"));
                if (!File.Exists(path)) throw new FileNotFoundException(path);
                if (id != 14)
                {
                    c.Execute("""
                        INSERT INTO Song(Id,Title,Artist,Album,Revision,PreferredMusicId,LyricsSourceMusicId,IsFavorite,FavoriteOrder)
                        VALUES(?,?,'Artist',?,1,?,?,?,?)
                        """, song, name, album, id, id, id == 11 ? 1 : 0, id == 11 ? 12 : 0);
                    c.Execute("""
                        INSERT INTO SongLyrics(SongId,Lyrics,LyricsFormat,SourceKind,SourceKey,Revision)
                        VALUES(?,?,1,'User','',2)
                        """, song, $"[00:01.00]Song {song}");
                    c.Execute("INSERT INTO SongAutoLink(SongId,MatchKey,IsExcluded) VALUES(?,?,0)",
                        song, SongVersionPolicy.GetBucketKey(name, album));
                    c.Execute("DELETE FROM SongAutoLinkDirty WHERE SongId=?", song);
                }
                c.Execute("""
                    INSERT INTO Music(Id,SongId,Title,TitleFromFileName,Author,Album,Path,Duration,MetadataRevision,SourceId,
                        IsMissing,IsDetached,IsCueContainer,CueTrackNo,AdditionalMetadataRead,Year,Genre,Composer,TrackNumber,
                        IsFavorite,[Order],LyricsOffsetMs)
                    VALUES(?,?,?,0,'Artist',?,?,?,7,0,0,0,0,0,?,2001,?,?,1,?,?,?)
                    """, id, song, name, album, path, TimeSpan.FromSeconds(2).Ticks, id == 15 ? 0 : 1,
                    id == 15 ? "" : "Blues", id == 15 ? "" : "Writer", id == 11 ? 1 : 0, id == 11 ? 12 : 0, id * 10);
                c.Execute("INSERT INTO VersionMatch VALUES(?,?)", id, SongVersionPolicy.GetBucketKey(name, album));
                c.Execute("INSERT INTO PlayListMusic(Id,PlayListId,MusicId,SongId,RequestedMusicId,[Order]) VALUES(?,12,?,?,?,?)",
                    id + 800, id, song, id == 14 ? null : id, id + 3);
            }
            c.Execute("INSERT INTO PlayListMusic(Id,PlayListId,MusicId,SongId,[Order]) VALUES(899,12,11,111,100)");
            c.Execute("UPDATE Music SET Composer='' WHERE Id=24");
            c.Execute("DELETE FROM SongLyrics WHERE SongId IN (121,126)");
        });
    }

    private static async Task CheckGroupAsync(SQLiteAsyncConnection db, bool merged)
    {
        int destination = merged ? 112 : 111;
        var song = await db.GetAsync<SongRecord>(111);
        var target = await db.GetAsync<SongRecord>(112);
        var music = await db.FindWithQueryAsync<Music>("SELECT Id,SongId,Title,Year,Genre,Path FROM Music WHERE Id=11");
        string? lyrics = (await db.FindAsync<VersionLyricsOverrideRecord>(11))?.Lyrics;
        if (music.SongId != destination || await db.ExecuteScalarAsync<int>("SELECT LyricsOffsetMs FROM Music WHERE Id=11") != 110 || song.MergedIntoSongId != (merged ? 112 : null) ||
            !song.IsFavorite || target.IsFavorite != merged || target.PreferredMusicId != 12 ||
            lyrics != (merged ? "[00:01.00]Song 111" : null) ||
            await db.ExecuteScalarAsync<int>("SELECT count(*) FROM PlayListMusic WHERE Id IN (811,899) AND SongId=?", destination) != 2 ||
            await db.ExecuteScalarAsync<int>("SELECT count(*) FROM SongAutoLinkDirty WHERE SongId IN (111,112)") != 0 ||
            await db.ExecuteScalarAsync<int>("SELECT count(*) FROM AutomationGroupMutation") != 0)
            throw new Exception("Group membership, favorite, lyrics or playlist changed unexpectedly");
    }

    private static async Task SeedAsync(SQLiteAsyncConnection db, string local)
    {
        const string words = "[00:01.00]Morning sun\n[00:03.00]Open the door\n[00:05.00]Morning sun";
        for (int id = 1; id <= 10; id++)
        {
            string path = Path.Combine(local, $"track{id}.flac");
            File.Copy(Path.Combine(AppContext.BaseDirectory, "blank.flac"), path);
            File.SetAttributes(path, FileAttributes.Normal);
            await db.ExecuteAsync("""
                INSERT INTO Music(Id,SongId,Title,Author,Album,Path,Duration,MetadataRevision,SourceId,
                    IsMissing,IsDetached,IsCueContainer,AdditionalMetadataRead,Year,Composer)
                VALUES(?,?,?,'Artist','Album',?,?,7,?,0,0,0,?,0,'')
                """, id, id + 100, $"歌曲 {id}", path, TimeSpan.FromMinutes(3).Ticks, id == 10 ? 1 : 0, id == 6 ? 0 : 1);
            await db.ExecuteAsync("""
                INSERT INTO Song(Id,Title,Artist,Album,Revision,PreferredMusicId,LyricsSourceMusicId)
                VALUES(?,?,'Artist','Album',1,?,?)
                """, id + 100, $"歌曲 {id}", id, id);
            if (id != 10) await db.ExecuteAsync("UPDATE Music SET LocalLocatorKey=? WHERE Id=?", Music.GetLocalLocatorKey(path), id);
            string original = words + (id is 7 or 8 ? id.ToString() : "");
            if (id != 5)
                await db.ExecuteAsync("""
                    INSERT INTO SongLyrics(SongId,Lyrics,LyricsFormat,TranslatedLyrics,SourceKind,SourceKey,Revision)
                    VALUES(?,?,1,?,'User','',2)
                    """, id + 100, original, id == 4 ? "[00:01.00]朝阳" : "");
            if (id == 2)
                await db.ExecuteAsync("""
                    INSERT INTO VersionLyricsOverride(MusicId,Lyrics,LyricsFormat,SourceKind,SourceKey,Revision)
                    VALUES(?,?,1,'VersionOverride','',3)
                    """, id, "[00:01.00]Another version");
            if (id == 3) await File.WriteAllTextAsync(Path.ChangeExtension(path, ".lrc"), "[00:01.00]Local sidecar");
            if (id == 9) await File.WriteAllTextAsync(Path.Combine(local, "track9_Translated.lrc"), "[00:01.00]朝阳");
            if (id is 7 or 8)
            {
                var parser = new LyricsParser();
                string hash = LyricsTranslationPipeline.ComputeCacheLookupHash(parser, parser.Import(original), default)!;
                string cache = Directory.CreateDirectory(Path.Combine(local, "LlmTranslationCache")).FullName;
                if (id == 7)
                {
                    var store = new LlmTranslationCache(() => cache);
                    if (!store.Save(hash, "简体中文", "test", "[00:01.00]朝阳")) throw new InvalidDataException("cache");
                }
                else await File.WriteAllTextAsync(Path.Combine(cache, Wire.Digest(hash + "|简体中文") + ".json"), "{");
            }
        }
    }
}

public partial class MusicDatabaseService
{
    internal async Task CheckRescanEditsAsync(SQLiteAsyncConnection db)
    {
        var music = await db.FindWithQueryAsync<Music>("SELECT Id,SongId,Title,Year,Genre,Path FROM Music WHERE Id=11");
        using var file = new FileStream(music.Path, FileMode.Open, FileAccess.Read, FileShare.Read);
        var scanned = new Music { Id = 11, Path = music.Path, Title = "Old", Author = "Artist", Album = "Collection",
            AdditionalMetadataRead = true, Year = 2001, Genre = "Blues", Composer = "Writer" };
        await db.RunInTransactionAsync(c =>
        {
            PreserveAutomationFields(c, scanned);
            if (scanned.Year != music.Year || scanned.Genre != music.Genre || scanned.Title != music.Title)
                throw new Exception("Rescan lost correction");
            var request = new PendingMetadataWrite { MusicId = 11, Path = music.Path, FileLength = file.Length,
                FileLastWriteTicks = File.GetLastWriteTimeUtc(music.Path).Ticks, Title = music.Title, Year = music.Year, Genre = music.Genre };
            RestoreFileTags(c, request);
            if (request.Year != 2001 || request.Genre != "Blues" || request.Title != "Old")
                throw new Exception("Correction escaped to pending write");
        });
    }

    internal async Task CheckBatchAsync(SQLiteAsyncConnection db)
    {
        var music = await db.GetAsync<Music>(1);
        var stored = await Lyrics.GetAsync(1);
        var source = new ResolvedLyricsSource(stored.Document, LyricsSource.Database, stored, null, null, 0, 0, null);
        var refresh = new LyricsRefreshService(this, new LyricsParser(), null!, null!, null, new LyricsRomanizer(), Microsoft.Extensions.Logging.Abstractions.NullLogger<LyricsRefreshService>.Instance);
        var result = await refresh.ResolveAcceptedTranslationAsync(music, source, stored.Document, "zh-CN", default);
        if (result == null || result.Value.Text?.Contains("[00:05.000]晨光") != true || !string.IsNullOrEmpty(stored.Document.TranslationLrc))
            throw new Exception("Playback projection mutated the original or lost repeated lines");
        if (await refresh.ResolveAcceptedTranslationAsync(music, source, stored.Document, "en", default) != null)
            throw new Exception("Translation leaked into another language");
        await db.RunInTransactionAsync(connection =>
        {
            var scanned = new Music { Id = 1, Path = music.Path, AdditionalMetadataRead = true };
            PreserveAutomationFields(connection, scanned);
            if (scanned.Composer != "甲" || scanned.Lyricist != "丙") throw new Exception("Rescan lost fields");
            var file = new FileInfo(music.Path);
            var pending = new PendingMetadataWrite
            {
                MusicId = music.Id, Path = music.Path, FileLastWriteTicks = file.LastWriteTimeUtc.Ticks,
                FileLength = file.Length, Composer = music.Composer, Lyricist = music.Lyricist
            };
            RestoreFileTags(connection, pending);
            if (pending.Composer != "" || pending.Lyricist != "") throw new Exception("Patch leaked into file queue");
        });
    }

    internal async Task EditFixtureAsync(SQLiteAsyncConnection db)
    {
        var music = await db.GetAsync<Music>(1);
        var editor = new MusicMetadataEditorViewModel(music);
        editor.Draft.Conductor = "草稿";
        editor.Draft.Conductor = music.Conductor;
        var draft = editor.Capture();
        if (!editor.HasChanges) throw new InvalidOperationException("Saving the ABA draft would skip the metadata transaction");
        var lyrics = await Lyrics.GetAsync(1);
        await CommitDetailsAsync(draft, lyrics.Document, lyrics.Revision, default, false, lyrics.OwnerId, null);
        await db.RunInTransactionAsync(connection =>
        {
            if (connection.ExecuteScalar<int>("SELECT Protected FROM AutomationFieldState WHERE MusicId=1 AND FieldKey='conductor'") != 1)
                throw new Exception("The editor did not take ownership of the touched field");
            connection.Execute("UPDATE Music SET Composer='乙',Genre='手动',Year=2009,IsFavorite=1,MetadataRevision=MetadataRevision+1 WHERE Id=1");
            connection.Execute("UPDATE Music SET Genre='Jazz',MetadataRevision=MetadataRevision+1 WHERE Id=1");
            var version = connection.Get<VersionLyricsOverrideRecord>(2);
            // v28 将语言译文与原文自带译文分开。两处均由用户接管，撤销不得覆盖其中任何一处。
            var translation = connection.Query<LyricsTranslationRecord>("SELECT * FROM LyricsTranslation WHERE MusicId=2")[0];
            const string edited = "[00:01.000]手动译文";
            LyricsRepository.SaveFieldsInTransaction(connection, 2,
                new(new(version.Lyrics, version.LyricsFormat), edited), version.Revision, "User",
                new(OriginalChanged: false, NativeTranslationChanged: true, LanguageTranslationChanged: true, PronunciationChanged: false),
                expectedOwnerId: -2, languageKey: translation.LanguageKey, originalBindingKey: translation.OriginalBindingKey,
                originalRevision: version.Revision + 1, languageTranslationLrc: edited, expectedTranslationRevision: translation.Revision);
        });
    }

    internal async Task CheckUndoAsync(SQLiteAsyncConnection db)
    {
        if (await db.ExecuteScalarAsync<int>("""
            SELECT COUNT(*) FROM Music WHERE Id=1 AND Composer='乙' AND Lyricist IS NULL AND Genre='Jazz'
                AND Conductor='指挥' AND Year=2009 AND IsFavorite=1 AND MetadataRevision=12
            """) != 1 || (await Lyrics.GetAsync(2)).Document.TranslationLrc != "[00:01.000]手动译文" ||
            await db.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM LyricsTranslation WHERE MusicId=2 AND Provenance='User' AND TranslationLrc='[00:01.000]手动译文'") != 1 ||
            await db.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM LyricsMutationState WHERE CurrentChangeId IS NOT NULL") != 0 ||
            await db.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM AutomationChange WHERE ReversesChangeId IS NOT NULL") != 3)
            throw new Exception("Undo damaged ownership, NULL, user lyrics, unrelated fields or revisions");
    }

    internal async Task CheckWriteAcknowledgementAsync(SQLiteAsyncConnection db)
    {
        var music = await db.GetAsync<Music>(4);
        var file = new FileInfo(music.Path);
        var request = new PendingMetadataWrite
        {
            MusicId = music.Id, Path = music.Path, Year = music.Year,
            FileLength = file.Length, FileLastWriteTicks = file.LastWriteTimeUtc.Ticks
        };
        await db.RunInTransactionAsync(connection =>
        {
            RestoreFileTags(connection, request);
            if (music.Year != 1998 || request.Year != 0) throw new Exception("Year leaked into queued file");
            connection.Insert(request, typeof(PendingMetadataWrite));
        });
        // 夹具音频是合成字节，只模拟播放器改写其他标签后文件长度变化。确认走生产事务。
        await File.AppendAllTextAsync(music.Path, "-player-write");
        file.Refresh();
        await AcknowledgeMetadataWriteAsync(request, file.Length);
        request.FileLength = file.Length;
        request.FileLastWriteTicks = file.LastWriteTimeUtc.Ticks;
        request.Year = music.Year;
        await db.RunInTransactionAsync(connection =>
        {
            RestoreFileTags(connection, request);
            var scanned = new Music { Id = music.Id, Path = music.Path };
            PreserveAutomationFields(connection, scanned);
            if (request.Year != 0 || scanned.Year != music.Year || connection.ExecuteScalar<int>(
                "SELECT COUNT(*) FROM PendingMetadataWrite WHERE Path=?", request.Path) != 0)
                throw new Exception("Acknowledgement lost active field or pending write");
        });
    }

    internal void CompleteFixtureInitialization() => _initializedTcs.TrySetResult();

    internal Task InitializeFixtureSchemaAsync(SQLiteAsyncConnection db, LibraryDatabaseMigration.DatabaseVersion version)
    {
        _dbConnection = db;
        return InitializeSchemaAsync(db, version);
    }
}
#endif
