using System;
using System.IO;
using System.Text;
using System.Threading;
using SQLite;
using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.Utils;

namespace WinUIMusicPlayer.Services.Automation;

internal static class AutomationCollectionReader
{
    internal static (int Count, int Skipped) WriteEntries(SQLiteConnection db, int playlistId, string playlistName,
        StringBuilder content, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        int total = db.ExecuteScalar<int>("SELECT COUNT(*) FROM PlayListMusic WHERE PlayListId=?", playlistId);
        token.ThrowIfCancellationRequested();
        int entryCount = 0;
        int skippedCount = 0;
        content.AppendLine("#EXTM3U");
        content.AppendLine("# Playlist: " + playlistName.Replace('\r', ' ').Replace('\n', ' '));
        content.AppendLine($"# Created: {DateTime.Now:yyyy-MM-dd HH:mm:ss}");
        foreach (var row in AutomationCollectionQueries.ReadEntryDetails(db.Handle, playlistId, token))
        {
            token.ThrowIfCancellationRequested();
            if (row.IsUnavailable)
            {
                if (!string.IsNullOrEmpty(row.M3u8Path))
                {
                    var relation = new PlayListMusic
                    {
                        M3u8Path = row.M3u8Path,
                        M3u8ExtInfo = row.M3u8ExtInfo,
                        M3u8Cue = row.M3u8Cue,
                        M3u8CueStart = row.M3u8CueStart,
                        M3u8CueStop = row.M3u8CueStop
                    };
                    MusicPlaylistFile.WriteEntry(content, new PlayListMusicItem { IsUnavailable = true, M3u8Relation = relation });
                    entryCount++;
                }
                else
                {
                    skippedCount++;
                }
                continue;
            }
            var music = new Music
            {
                Author = row.Author ?? "",
                Title = row.Title ?? "",
                Duration = TimeSpan.FromTicks(Math.Max(0, row.Duration)),
                Path = row.MusicPath ?? "",
                CueTrackNo = row.CueTrackNo,
                CuePath = row.CuePath ?? "",
                StartSample = row.StartSample,
                EndSample = row.EndSample,
                SampleRate = row.SampleRate
            };
            MusicPlaylistFile.WriteEntry(content, music);
            entryCount++;
        }
        token.ThrowIfCancellationRequested();
        if (entryCount + skippedCount != total) throw new InvalidDataException("storage_error");
        return (entryCount, skippedCount);
    }
}
