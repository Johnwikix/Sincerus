#if LIBRARY_MSIX_TEST
using System.IO;
using System.Threading.Tasks;
using SQLite;
using WinUIMusicPlayer.Services.WebDav;
using WinUIMusicPlayer.Model;

namespace WinUIMusicPlayer.Services;

internal static partial class LibraryMsixHost
{
    private static Task SeedMissingFilesAsync(SQLiteAsyncConnection db, string local) =>
        db.RunInTransactionAsync(c =>
        {
            // 故意不填 LocalLocatorKey，混合非连续的 CUE 行和不同大小写的旧路径。
            string root = Path.Combine(local, "Missing", "Åudio");
            c.Execute("""
                WITH RECURSIVE ids(i) AS (VALUES(1000) UNION ALL SELECT i+1 FROM ids WHERE i<2999)
                INSERT INTO Music(Id,SongId,Path,SourceId,IsMissing,IsDetached,IsCueContainer,CueTrackNo)
                SELECT i,101,?||i||'.flac',0,0,0,0,CASE WHEN i IN (1200,1450) THEN 1 ELSE 0 END FROM ids
                """, root);
            c.Execute("""
                INSERT INTO Music(Id,SongId,Path,SourceId,IsMissing,IsDetached,IsCueContainer,CueTrackNo)
                VALUES(3100,101,?,0,1,0,0,2)
                """, root.ToLowerInvariant() + "1200.flac");
            c.Execute("""
                WITH RECURSIVE ids(i) AS (VALUES(3200) UNION ALL SELECT i+1 FROM ids WHERE i<3300)
                INSERT INTO Music(Id,SongId,Path,SourceId,IsMissing,IsDetached,IsCueContainer,CueTrackNo)
                SELECT i,101,?,0,i=3300,0,0,i-3198 FROM ids
                """, root + "1450.flac");
        });

    private static async Task SeedCatalogAsync(SQLiteAsyncConnection db, string local)
    {
        string root = Path.Combine(local, "Music");
        string rock = Path.Combine(root, "Rock");
        string live = Path.Combine(rock, "Live");
        string sibling = Path.Combine(root, "Rock2");
        Directory.CreateDirectory(live);
        Directory.CreateDirectory(sibling);
        for (int id = 1; id <= 9; id++)
        {
            string folder = id switch { 2 => live, 4 => sibling, 5 => local, _ => rock };
            string path = Path.Combine(folder, $"catalog{(id is 8 or 9 ? 7 : id)}.flac");
            if (id is not (6 or 8 or 9)) File.Copy(Path.Combine(local, $"track{id}.flac"), path);
            await db.ExecuteAsync("UPDATE Music SET Path=?,LocalLocatorKey=?,FolderPath=?,Extension='.flac' WHERE Id=?",
                path, Music.GetLocalLocatorKey(path), folder, id);
        }
        foreach (var directory in new[] { rock, live })
        {
            int id = directory == rock ? 1 : 2;
            using var file = File.OpenWrite(Path.Combine(directory, $"catalog{id}.flac"));
            file.SetLength(9 * 1024 * 1024);
        }
        string audioDirectory = WebDavCachePaths.Audio(Path.Combine(local, "MusicCoverCache"));
        Directory.CreateDirectory(audioDirectory);
        string key = WebDavCachePaths.AudioKey("webdav://1/Rock/Cached.flac", "saved", null, 3);
        File.WriteAllBytes(Path.Combine(audioDirectory, key + ".audio"), [1, 2, 3]);
        await db.RunInTransactionAsync(c =>
        {
            c.Execute("INSERT INTO Folder(Name,Path,Type) VALUES('Music',?,'本地')", root);
            c.Execute("INSERT INTO WebDavSource(Id,Name,Kind,Enabled) VALUES(1,'Indexed',0,0)");
            c.Execute("UPDATE Music SET FolderPath='webdav://1/Rock',Path='webdav://1/Rock/Remote.flac' WHERE Id=10");
            c.Execute("""
                UPDATE Music SET Album='Tour',DiskNumber=1,TrackNumber=1,Year=2020,
                Author='A / Guest / A',Title='Song' WHERE Id IN (1,2,3,4,5,10)
                """);
            c.Execute("UPDATE Music SET SongId=101 WHERE Id=2");
            c.Execute("UPDATE Song SET PreferredMusicId=2 WHERE Id=101");
            c.Execute("UPDATE Music SET TrackNumber=3,Title='Other',Author='Guest' WHERE Id=4");
            c.Execute("UPDATE Music SET DiskNumber=2,Title='Solo',Author='A',Year=2023 WHERE Id=5");
            c.Execute("UPDATE Music SET DiskNumber=2,TrackNumber=0,Title='Remote',Author='Unknown Artist' WHERE Id=10");
            c.Execute("UPDATE Music SET IsMissing=1 WHERE Id IN (6,10)");
            c.Execute("UPDATE Song SET PreferredMusicId=NULL WHERE Id=110");
            c.Execute("""
                INSERT INTO Music(Id,SongId,Title,Author,Album,DiskNumber,TrackNumber,Year,Path,FolderPath,SourceId,
                    IsMissing,IsDetached,IsCueContainer,AdditionalMetadataRead)
                VALUES(11,110,'Remote','Unknown Artist','Tour',2,0,2020,'webdav://1/Rock/Cached.flac','webdav://1/Rock',1,1,0,0,1)
                """);
            c.Execute("UPDATE Music SET Author='Other credit',Album='Shadow' WHERE Id=10");
            c.Execute("INSERT INTO RemoteTrack(MusicId,SourceId,Href,Length,ETag) VALUES(11,1,'/Rock/Cached.flac',3,'saved')");
            c.Execute("UPDATE Song SET LyricsSourceMusicId=905 WHERE Id=105");
            c.Execute("INSERT INTO MusicLyricsV2(MusicId,Lyrics,SchemaVersion) VALUES(905,'fixture',2)");
            c.Execute("UPDATE Music SET CueTrackNo=Id-6,CueMappingActive=1,SampleRate=44100,StartSample=(Id-7)*44100,EndSample=(Id-6)*44100 WHERE Id IN (7,8)");
            c.Execute("UPDATE Music SET IsCueContainer=1 WHERE Id=9");
            c.Execute("INSERT INTO PlayList(Id,Name,SortOrder) VALUES(61,'Catalog',1)");
            c.Execute("INSERT INTO PlayListMusic(Id,PlayListId,MusicId,SongId,RequestedMusicId,[Order]) VALUES(601,61,1,101,9901,1)");
            c.Execute("INSERT INTO PlayListMusic(Id,PlayListId,MusicId,SongId,[Order]) VALUES(602,61,6,106,2)");
        });
    }
}
#endif
