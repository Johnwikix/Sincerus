#if LIBRARY_MSIX_TEST
using System;
using System.IO;
using System.Threading.Tasks;
using SQLite;
using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.Services.WebDav;

namespace WinUIMusicPlayer.Services;

internal static partial class LibraryMsixHost
{
    private static async Task<bool> HandleScanFixtureAsync(string request, SQLiteAsyncConnection db, string local)
    {
        if (request is not ("scan-seed" or "scan-check" or "scan-retry" or "scan-disable")) return false;
        string parent = Path.GetDirectoryName(db.DatabasePath)!;
        string root = Path.Combine(parent, "TaskMedia");
        string nested = Path.Combine(root, "Disk");
        string file = Path.Combine(root, "whole.wav");
        string cache = Path.Combine(local, "MusicCoverCache");
        if (request == "scan-seed")
        {
            Directory.CreateDirectory(nested);
            string outside = Directory.CreateDirectory(Path.Combine(parent, "TaskImport")).FullName;
            WriteWave(file);
            File.Copy(file, Path.Combine(nested, "album.wav"));
            File.Copy(file, Path.Combine(outside, "album.wav"));
            File.Copy(file, Path.Combine(outside, "new.wav"));
            File.Copy(file, Path.Combine(outside, "restore.wav"));
            File.WriteAllText(Path.Combine(nested, "album.cue"), TwoTracks);
            File.WriteAllText(Path.Combine(outside, "album.cue"), TwoTracks);
            File.WriteAllText(Path.Combine(outside, "list.m3u8"),
                "#EXTM3U\r\nnew.wav\r\nrestore.wav\r\nalbum.cue\r\nwebdav://1/Cache.wav\r\nlater.wav\r\n");
            string audio = Directory.CreateDirectory(WebDavCachePaths.Audio(cache)).FullName;
            string key = WebDavCachePaths.AudioKey("webdav://1/Cache.wav", "tag", null, 3);
            File.WriteAllBytes(Path.Combine(audio, key + ".audio"), [1, 2, 3]);
            await db.RunInTransactionAsync(c =>
            {
                c.Execute("INSERT INTO Folder(Id,Name,Path,Type) VALUES(611,'Root',?,?)", root, Folder.TypeLocal);
                c.Execute("INSERT INTO Folder(Id,Name,Path,Type) VALUES(612,'Nested',?,?)", nested, Folder.TypeLocal);
                c.Execute("INSERT INTO Folder(Id,Name,Path,Type) VALUES(613,'Offline',?,?)",
                    Path.Combine(parent, "Gone"), Folder.TypeLocal);
                c.Execute("INSERT INTO Folder(Id,Name,Path,Type) VALUES(614,?,?,?)", Folder.TypeExternal, Folder.ExternalPath, Folder.TypeExternal);
                c.Execute("INSERT INTO WebDavSource(Id,Name,Kind,Enabled) VALUES(1,'Fixture',0,1)");
                c.Execute("UPDATE Music SET Path='webdav://1/Cache.wav', IsMissing=1 WHERE Id=10");
                c.Execute("INSERT INTO RemoteTrack(MusicId,SourceId,Href,Length,ETag) VALUES(10,1,'/Cache.wav',3,'tag')");
                string restored = Path.Combine(outside, "restore.wav");
                c.Execute("UPDATE Music SET Path=?,LocalLocatorKey=?,FolderPath=?,IsMissing=1 WHERE Id=4",
                    restored, Music.GetLocalLocatorKey(restored), outside);
                c.Execute("UPDATE Music SET Path=?,FolderPath=? WHERE Id=6", Path.Combine(parent, "Gone", "offline.wav"),
                    Path.Combine(parent, "Gone"));
            });
        }
        else if (request == "scan-retry")
        {
            string folder = Directory.CreateDirectory(Path.Combine(cache, "Analysis")).FullName;
            int id = await db.ExecuteScalarAsync<int>("SELECT Id FROM Music WHERE Path=?", file);
            if (id <= 0) throw new InvalidDataException("Missing scan result");
            await db.ExecuteAsync("INSERT OR REPLACE INTO AnalysisSettings(Id,Enabled) VALUES(1,1)");
            using var features = new SQLiteConnection(Path.Combine(folder, "Features.db"));
            features.Execute("""
                CREATE TABLE AnalysisRecord (MusicId INTEGER PRIMARY KEY,SourceKey TEXT NOT NULL,
                    Fingerprint TEXT NOT NULL,Version INTEGER NOT NULL,Data BLOB NOT NULL,RetryAfterTicks INTEGER NOT NULL)
                """);
            var info = new FileInfo(file);
            features.Execute("INSERT INTO AnalysisRecord VALUES(?,?,?,2,?,?)", id, file,
                string.Concat(file, "\u001f", info.Length, "\u001f", info.LastWriteTimeUtc.Ticks), Array.Empty<byte>(),
                DateTime.UtcNow.AddHours(12).Ticks);
            File.WriteAllText(Path.Combine(local, "scan-id.txt"), id.ToString());
        }
        else if (request == "scan-disable")
            await db.ExecuteAsync("INSERT OR REPLACE INTO AnalysisSettings(Id,Enabled) VALUES(1,0)");
        else
        {
            if (await db.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM Music WHERE Path=? AND IsMissing=0", file) != 1 ||
                await db.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM Music WHERE Path=? AND CueMappingActive=1 AND IsMissing=0",
                    Path.Combine(nested, "album.wav")) != 2 ||
                await db.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM Music WHERE Id IN (4,6) AND IsMissing=0") != 2 ||
                await db.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM Music WHERE Path=?", Path.Combine(root, "race.wav")) != 0 ||
                await db.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM SongLyrics WHERE SongId=104 AND SourceKind='User'") != 1)
                throw new InvalidDataException("Scan lost a track, manual lyric, or offline folder");
        }
        return true;
    }

    private const string TwoTracks = "FILE \"album.wav\" WAVE\r\n TRACK 01 AUDIO\r\n  TITLE \"First\"\r\n  INDEX 01 00:00:00\r\n" +
        " TRACK 02 AUDIO\r\n  TITLE \"Second\"\r\n  INDEX 01 00:02:00\r\n";

    private static void WriteWave(string path)
    {
        const int rate = 44100, samples = 5 * rate;
        using var writer = new BinaryWriter(File.Create(path));
        writer.Write("RIFF"u8);
        writer.Write(36 + 2 * samples);
        writer.Write("WAVEfmt "u8);
        writer.Write(16);
        writer.Write((short)1);
        writer.Write((short)1);
        writer.Write(rate);
        writer.Write(rate * 2);
        writer.Write((short)2);
        writer.Write((short)16);
        writer.Write("data"u8);
        writer.Write(samples * 2);
        for (int i = 0; i < samples; i++) writer.Write((short)(Math.Sin(i * 0.08) * 8000));
    }
}
#endif
