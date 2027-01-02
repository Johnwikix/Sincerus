#if LIBRARY_MSIX_TEST
using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using SQLite;

namespace WinUIMusicPlayer.Services;

internal static partial class LibraryMsixHost
{
    private static async Task SeedDiscoveryAsync(SQLiteAsyncConnection db, string local)
    {
        string directory = Directory.CreateDirectory(Path.Combine(local, "MusicCoverCache", "Analysis")).FullName;
        using var cache = new SQLiteConnection(Path.Combine(directory, "Features.db"));
        cache.Execute("""
            CREATE TABLE AnalysisRecord (MusicId INTEGER PRIMARY KEY,SourceKey TEXT NOT NULL,
                Fingerprint TEXT NOT NULL,Version INTEGER NOT NULL,Data BLOB NOT NULL,RetryAfterTicks INTEGER NOT NULL)
            """);
        await db.RunInTransactionAsync(c =>
        {
            c.Execute("CREATE TABLE IF NOT EXISTS AnalysisSettings(Id INTEGER PRIMARY KEY,Enabled INTEGER NOT NULL)");
            c.Execute("INSERT OR REPLACE INTO AnalysisSettings VALUES(1,1)");
            c.Execute("UPDATE Music SET SongId=101 WHERE Id=2");
            c.Execute("UPDATE Song SET IsFavorite=1 WHERE Id=103");
            long start = DateTime.UtcNow.AddDays(-150).Ticks;
            c.Execute("""
                INSERT INTO PlaybackHistory(Id,MusicId,SongIdAtPlay,Title,Author,Album,
                    DurationPlayedMs,TotalDurationMs,StartedAt,EndedAt)
                VALUES(1,3,103,'Song','Artist','Album',120000,180000,?,?)
                """, start, start + TimeSpan.TicksPerMinute * 2);
            for (int i = 1; i < 10; i++)
            {
                var file = new FileInfo(Path.Combine(local, $"track{i}.flac"));
                string key = file.FullName;
                if (i == 9)
                {
                    c.Execute("INSERT INTO CueSource(CueSheetId,Path,Length,LastWriteUtcTicks,SampleRate,TotalSamples) VALUES(1,?,?,?,44100,44100)",
                        key, file.Length, file.LastWriteTimeUtc.Ticks);
                    c.Execute("UPDATE Music SET CueSheetId=1,CueTrackNo=1,CueMappingActive=1,SampleRate=44100,StartSample=0,EndSample=44100 WHERE Id=9");
                    key = string.Join("\u001f", key, 1, 1, 44100, 0, 44100, file.Length, file.LastWriteTimeUtc.Ticks);
                }
                if (i == 4) continue;
                string fingerprint = string.Concat(key, "\u001f", file.Length, "\u001f", file.LastWriteTimeUtc.Ticks);
                float[] vector = new float[384];
                for (int j = 0; j < vector.Length; j++) vector[j] = MathF.Sin(i + j);
                if (i == 5) vector[7] = float.NaN;
                cache.Execute("INSERT INTO AnalysisRecord VALUES(?,?,?,2,?,?)", i, key,
                    i == 6 ? "old" : fingerprint, i == 7 ? Array.Empty<byte>() : MemoryMarshal.AsBytes(vector.AsSpan()).ToArray(),
                    i == 7 ? DateTime.UtcNow.AddHours(12).Ticks : 0L);
            }
        });
    }
}
#endif
