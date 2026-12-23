using SQLite;
using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.Services;
using WinUIMusicPlayer.Services.Lyrics;

internal static class FeiNiuAliasChecks
{
    internal static async Task RunAsync(string root, Action<bool, string> check)
    {
        string directory = Directory.CreateDirectory(Path.Combine(root, "feiniu-alias")).FullName;
        var db = new SQLiteAsyncConnection(Path.Combine(directory, "library.db"));
        try
        {
            await db.CreateTableAsync<Music>();
            await db.CreateTableAsync<MusicLyrics>();
            await db.CreateTableAsync<PlayListMusic>();
            await db.CreateTableAsync<WebDavSource>();
            await db.CreateTableAsync<RemoteTrack>();
            await db.ExecuteAsync("INSERT INTO WebDavSource(Id,Kind,Enabled) VALUES(9,?,1)", RemoteSourceKind.FeiNiu);
            var store = new SongVersionStore(db);
            await store.InitializeAsync();
            var lyrics = new LyricsRepository(db, new());
            await lyrics.InitializeAsync();

            var local = await AddAsync("飛へ\u3099ない蝶", "トゲナシトゲアリ", 0);
            var recording = await AddAsync("飛べない蝶", "TOGENASHI TOGEARI", 9, disc: 1);
            var similar = await AddAsync("飛べない蝶", "Other artist", 9, length: 97);
            var live = await AddAsync("飛べない蝶 (Live)", "TOGENASHI TOGEARI", 9);
            var otherAlbum = await AddAsync("飛べない蝶", "TOGENASHI TOGEARI", 9, album: "Compilation");
            var splitLocal = await AddAsync("Kept separate", "Artist", 0);
            var splitRemote = await AddAsync("Kept separate", "別名", 9);
            var ambiguousLocal = await AddAsync("Two editions", "Artist", 0);
            var ambiguousRemote = await AddAsync("Two editions", "別名", 9);
            await AddAsync("Two editions", "別名", 9, length: 98);
            await db.ExecuteAsync("INSERT INTO SongAutoLink(SongId,IsExcluded) VALUES(?,1)", splitLocal.SongId);
            await db.ExecuteAsync("UPDATE Music SET IsCueContainer=NULL WHERE Id=?", local.Id);
            await db.InsertAsync(new PlayListMusic { PlayListId = 1, MusicId = local.Id, SongId = local.SongId, Order = 2 });
            await db.InsertAsync(new PlayListMusic { PlayListId = 1, MusicId = otherAlbum.Id, SongId = otherAlbum.SongId, Order = 1 });

            await store.ApplyAutomaticLinksAsync(lyrics);
            int localSong = await SongIdAsync(local);
            check(await SongIdAsync(recording) == localSong && (await db.FindAsync<Music>(recording.Id)).Author == "TOGENASHI TOGEARI",
                "FeiNiu aliases unify matching Unicode metadata and exact file evidence without changing artist credits");
            check(await SongIdAsync(similar) != localSong && await SongIdAsync(live) != localSong && await SongIdAsync(otherAlbum) != localSong,
                "FeiNiu aliases leave differently sized files, alternate recordings and other releases separate");
            check(await SongIdAsync(splitRemote) != await SongIdAsync(splitLocal), "FeiNiu aliases respect excluded groups");
            check(await SongIdAsync(ambiguousRemote) != await SongIdAsync(ambiguousLocal),
                "FeiNiu aliases leave already grouped same-title server versions separate from the local file");
            check(await db.ExecuteScalarAsync<int>("""
                SELECT COUNT(*) FROM PlayListMusic p JOIN Music m ON m.SongId=p.SongId
                WHERE p.PlayListId=1 AND m.SourceId=9 AND m.Id=?
                """, recording.Id) == 1 && await db.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM PlayListMusic WHERE PlayListId=1") == 2,
                "FeiNiu local playlist members resolve by existing SongId without losing other entries");

            // 旧库初始化没有自动化表。以下模拟升级后的批次归属，异名署名阻止普通歌曲合并。
            await db.ExecuteAsync("CREATE TABLE AutomationFieldState(MusicId INTEGER, FieldKey TEXT, CurrentChangeId INTEGER)");
            var discUnknown = await AddAsync("Disc", "Local A", 0);
            var discOne = await AddAsync("Disc", "Local B", 0, disc: 1);
            var server = await AddAsync("Disc", "Remote", 9, disc: 1);
            await store.ApplyAutomaticLinksAsync(lyrics);
            await db.RunInTransactionAsync(sql =>
            {
                sql.Execute("UPDATE Music SET DiskNumber=2 WHERE Id=?", discUnknown.Id);
                sql.Execute("INSERT INTO AutomationFieldState VALUES(?,'diskNumber',1)", discUnknown.Id);
            });
            await store.ApplyAutomaticLinksAsync(lyrics);
            check(await SongIdAsync(discUnknown) == discUnknown.SongId && await SongIdAsync(discOne) == discOne.SongId &&
                await SongIdAsync(server) == server.SongId, "FeiNiu disc fill cannot turn an ambiguous alias into another pair's merge");

            async Task<Music> AddAsync(string title, string artist, int sourceId, int length = 96, int disc = 0, string album = "Album")
            {
                var music = new Music
                {
                    SourceId = sourceId,
                    Path = Path.Combine(directory, Guid.NewGuid().ToString("N") + ".flac"),
                    Title = title,
                    Author = artist,
                    Album = album,
                    Extension = sourceId == 0 ? "FLAC" : "flac",
                    CodecId = "flac",
                    SampleRate = 48_000,
                    BitDepth = 24,
                    TrackNumber = 1,
                    DiskNumber = disc,
                    Duration = TimeSpan.FromMilliseconds(sourceId == 0 ? 158_429 : 158_434)
                };
                if (sourceId == 0) await File.WriteAllBytesAsync(music.Path, new byte[length]);
                await db.RunInTransactionAsync(sql =>
                {
                    sql.Insert(music);
                    SongVersionStore.AttachInTransaction(sql, music);
                    if (sourceId > 0)
                        sql.Insert(new RemoteTrack { MusicId = music.Id, SourceId = sourceId, Length = length, Href = music.Id.ToString() });
                });
                return music;
            }

            Task<int> SongIdAsync(Music item) => db.ExecuteScalarAsync<int>("SELECT SongId FROM Music WHERE Id=?", item.Id);
        }
        finally { await db.CloseAsync(); }
    }
}
