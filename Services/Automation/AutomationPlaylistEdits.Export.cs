using System;
using System.IO;
using System.Text;
using System.Threading;
using SQLitePCL;
using WinUIMusicPlayer.Utils;

namespace WinUIMusicPlayer.Services.Automation;

internal static partial class AutomationPlaylistEdits
{
    private static PlaylistResult Export(sqlite3 db, PlaylistCommand command, CollectionOperation op, CancellationToken token)
    {
        int id = command.PlaylistId!.Value;
        if (op.OutputPath != null && BatchSql.Scalar(db, "SELECT 1 FROM M3u8ImportSource WHERE PathKey=?",
            op.OutputPath.ToUpperInvariant()) != null)
            throw new InvalidDataException("access_denied");
        string name = BatchSql.Scalar(db, "SELECT COALESCE(Name,'') FROM PlayList WHERE Id=?", id)
            ?? throw new InvalidDataException("playlist_not_found");
        var content = new StringBuilder();
        var (count, skipped) = WriteEntries(db, id, name, content, token, op.OutputPath == null);
        return new("export-m3u8", Export: new(id, name, count, skipped, Content: content.ToString()));
    }

    internal static (int Count, int Skipped) WriteEntries(sqlite3 db, int playlistId, string playlistName,
        StringBuilder content, CancellationToken token, bool inline = false)
    {
        int total;
        using (var count = new BatchSql(db, "SELECT COUNT(*) FROM PlayListMusic WHERE PlayListId=?", playlistId))
        {
            if (!count.Next(token)) throw new InvalidDataException("storage_error");
            total = count.Int(0);
        }
        token.ThrowIfCancellationRequested();
        int entryCount = 0;
        int skippedCount = 0;
        content.AppendLine("#EXTM3U");
        content.AppendLine("# Playlist: " + playlistName.Replace('\r', ' ').Replace('\n', ' '));
        content.AppendLine($"# Created: {DateTime.Now:yyyy-MM-dd HH:mm:ss}");
        foreach (var row in AutomationCollectionQueries.ReadEntryDetails(db, playlistId, token))
        {
            if (row.IsUnavailable || row.M3u8Path != null &&
                (row.M3u8ExtInfo != null || row.M3u8Cue != null || row.M3u8CueStart != null || row.M3u8CueStop != null))
            {
                if (string.IsNullOrEmpty(row.M3u8Path))
                {
                    skippedCount++;
                    continue;
                }
                string path = row.IsUnavailable ? row.M3u8Path : row.MusicPath ?? row.M3u8Path;
                MusicPlaylistFile.WriteEntry(content, new MusicPlaylistFile.Entry(path, row.M3u8ExtInfo,
                    row.M3u8Cue, row.M3u8CueStart, row.M3u8CueStop));
            }
            else
            {
                MusicPlaylistFile.WriteEntry(content, row.Title ?? "", row.Author ?? "",
                    TimeSpan.FromTicks(Math.Max(0, row.Duration)), row.CueTrackNo, row.CuePath ?? "",
                    row.StartSample, row.EndSample, row.SampleRate, row.MusicPath ?? "");
            }
            entryCount++;
            if (inline && content.Length > Wire.MaxBytes) throw new InvalidDataException("too_large");
        }
        token.ThrowIfCancellationRequested();
        if (entryCount + skippedCount != total) throw new InvalidDataException("storage_error");
        return (entryCount, skippedCount);
    }
}
