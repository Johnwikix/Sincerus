using SQLite;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.Services.LastFm;
using WinUIMusicPlayer.Utils;

namespace WinUIMusicPlayer.Services;

/// <summary>Favorite files transfer logical Song selections. Resolving a locator never opens or imports its media.</summary>
internal static class FavoriteM3u8Transfer
{
    private const int WriteBatchSize = 128;
    internal sealed record Candidate(MusicPlaylistFile.Entry Entry, int DirectCueTrack, int SongId,
        long SongRevision, int MusicId, long MusicRevision, FavoriteM3u8Item Item);
    internal readonly record struct AppliedFavorite(int SongId, int Order);
    internal sealed record Commit(FavoriteM3u8ImportResult Result, List<AppliedFavorite> Applied);
    internal static async Task<FavoriteM3u8ImportPreview> PreviewAsync(SQLiteAsyncConnection db, string path,
        IReadOnlyList<FavoriteM3u8PathMapping>? mappings, CancellationToken token)
    {
        string source = MusicPlaylistFile.NormalizeSourcePath(path);
        var prefixes = ValidateMappings(mappings);
        string content = await File.ReadAllTextAsync(source, token).ConfigureAwait(false);
        var entries = MusicPlaylistFile.Parse(content, source);
        List<FavoriteM3u8Item> items = new(entries.Count);
        List<Candidate> candidates = new(entries.Count);
        if (entries.Count == 0) return new(source, items, candidates);

        var mapped = new MusicPlaylistFile.Entry[entries.Count];
        for (int i = 0; i < entries.Count; i++)
        {
            token.ThrowIfCancellationRequested();
            mapped[i] = MapEntry(entries[i], prefixes);
        }

        // Copy only candidates for the reviewed locators under the database lock.
        FavoriteM3u8Catalog? snapshot = null;
        await db.RunInTransactionAsync(tx =>
        {
            token.ThrowIfCancellationRequested();
            snapshot = new FavoriteM3u8Catalog(tx.Handle, mapped, token);
        }).ConfigureAwait(false);
        var catalog = snapshot!;
        HashSet<int> seen = [];
        for (int i = 0; i < entries.Count; i++)
        {
            token.ThrowIfCancellationRequested();
            var original = entries[i];
            var entry = mapped[i];
            string title = MusicPlaylistFile.DisplayTitle(original);
            if (entry.IsCueSheet && catalog.Cues.TryGetValue(entry.Path, out var tracks))
                foreach (var track in tracks.Keys) Add(entry, original.Path, title, track);
            else Add(entry, original.Path, title, 0);
        }
        return new(source, items, candidates);

        void Add(MusicPlaylistFile.Entry entry, string originalPath, string title, int directCueTrack)
        {
            var (music, match) = catalog.Resolve(entry, directCueTrack);
            var status = match switch
            {
                FavoriteM3u8Catalog.Match.Ambiguous => FavoriteM3u8ItemStatus.Ambiguous,
                FavoriteM3u8Catalog.Match.UnverifiedRemote => FavoriteM3u8ItemStatus.UnverifiedRemote,
                _ => FavoriteM3u8ItemStatus.Unmatched
            };
            if (music is not null)
            {
                if (directCueTrack > 0) title = music.Title;
                if (!seen.Add(music.SongId)) status = FavoriteM3u8ItemStatus.Duplicate;
                else
                {
                    status = music.IsFavorite ? FavoriteM3u8ItemStatus.AlreadyFavorite : FavoriteM3u8ItemStatus.New;
                    var item = new FavoriteM3u8Item(title, originalPath, status);
                    candidates.Add(new(entry, directCueTrack, music.SongId, music.SongRevision, music.Id, music.MetadataRevision, item));
                    items.Add(item);
                    return;
                }
            }
            items.Add(new(title, originalPath, status));
        }
    }

    internal static async Task<FavoriteM3u8ExportPreview> PreviewExportAsync(SQLiteAsyncConnection db, CancellationToken token)
    {
        FavoriteM3u8Catalog.ExportResult result = null!;
        await db.RunInTransactionAsync(tx => result = FavoriteM3u8Catalog.Export(tx.Handle, token)).ConfigureAwait(false);
        return new(result.Written, result.Skipped.ConvertAll(static title =>
            new FavoriteM3u8Item(title, "", FavoriteM3u8ItemStatus.Unmatched)), result.Content);
    }

    internal static async Task<FavoriteM3u8ExportResult> WriteAsync(string path, FavoriteM3u8ExportPreview preview,
        CancellationToken token, bool overwrite = true)
    {
        token.ThrowIfCancellationRequested();
        if (preview.Writable == 0) return new(0, preview.SkippedItems.Count);
        string target = Path.GetFullPath(path);
        string temporary = Path.Combine(Path.GetDirectoryName(target)!, $".{Guid.NewGuid():N}.part");
        try
        {
            await File.WriteAllTextAsync(temporary, preview.Content, Encoding.UTF8, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            File.Move(temporary, target, overwrite: overwrite);
        }
        finally
        {
            try { File.Delete(temporary); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
        return new(preview.Writable, preview.SkippedItems.Count);
    }

    // Called within the favorite store's transaction and under the same service gate as a favorite toggle.
    internal static (IReadOnlyList<LastFmFavoriteChange> Changes, Commit Result) ApplyInTransaction(SQLiteConnection db,
        FavoriteM3u8ImportPreview preview, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var catalog = new FavoriteM3u8Catalog(db.Handle, preview.Candidates.Select(candidate => candidate.Entry), token);
        List<FavoriteM3u8Catalog.Track> add = new(preview.NewCount);
        int already = 0;
        List<FavoriteM3u8Rejection> rejected = [];
        foreach (var candidate in preview.Candidates)
        {
            token.ThrowIfCancellationRequested();
            var (music, status) = catalog.Resolve(candidate.Entry, candidate.DirectCueTrack);
            if (music is null)
            {
                Reject(candidate, status switch
                {
                    FavoriteM3u8Catalog.Match.Ambiguous => FavoriteM3u8RejectionReason.Ambiguous,
                    FavoriteM3u8Catalog.Match.UnverifiedRemote => FavoriteM3u8RejectionReason.UnverifiedRemote,
                    _ => FavoriteM3u8RejectionReason.Unmatched
                });
                continue;
            }
            if (music.SongId != candidate.SongId || music.Id != candidate.MusicId || music.MetadataRevision != candidate.MusicRevision)
            {
                Reject(candidate, FavoriteM3u8RejectionReason.VersionChanged);
                continue;
            }
            if (music.IsFavorite) already++;
            else if (candidate.Item.Status == FavoriteM3u8ItemStatus.AlreadyFavorite || music.SongRevision != candidate.SongRevision)
                Reject(candidate, FavoriteM3u8RejectionReason.FavoriteChanged);
            else add.Add(music);
        }

        List<LastFmFavoriteChange> changes = new(add.Count);
        List<AppliedFavorite> applied = new(add.Count);
        if (add.Count == 0) return (changes, new(new(0, already, rejected.AsReadOnly()), applied));
        int highestOrder = db.ExecuteScalar<int>("SELECT COALESCE(MAX(FavoriteOrder),0) FROM Song WHERE IsFavorite=1 AND MergedIntoSongId IS NULL");
        if ((long)highestOrder + add.Count > int.MaxValue)
            throw new InvalidOperationException("The favorite order cannot accommodate new entries.");
        int order = Math.Max(0, highestOrder) + add.Count;
        foreach (var music in add)
        {
            applied.Add(new(music.SongId, order));
            changes.Add(new(music.Id, new(music.Title?.Trim() ?? "", music.Author?.Trim() ?? "", "", 0), true, order));
            order--;
        }
        for (int offset = 0; offset < applied.Count; offset += WriteBatchSize)
        {
            token.ThrowIfCancellationRequested();
            int size = Math.Min(WriteBatchSize, applied.Count - offset);
            object[] args = new object[size * 2];
            for (int index = 0; index < size; index++)
            {
                args[index * 2] = applied[offset + index].SongId;
                args[index * 2 + 1] = applied[offset + index].Order;
            }
            string values = string.Join(',', Enumerable.Repeat("(?,?)", size));
            db.Execute($"""
                WITH Incoming(SongId,Position) AS (VALUES {values})
                UPDATE Song SET IsFavorite=1,FavoriteOrder=Incoming.Position,Revision=Revision+1
                FROM Incoming WHERE Song.Id=Incoming.SongId
                """, args);
            db.Execute($"""
                WITH Incoming(SongId,Position) AS (VALUES {values})
                UPDATE Music SET IsFavorite=1,[Order]=Incoming.Position FROM Incoming WHERE Music.SongId=Incoming.SongId
                """, args);
        }
        token.ThrowIfCancellationRequested();
        return (changes, new(new(applied.Count, already, rejected.AsReadOnly()), applied));

        void Reject(Candidate candidate, FavoriteM3u8RejectionReason reason) =>
            rejected.Add(new(candidate.Item.Title, candidate.Item.Path, reason));
    }

    internal static async Task<List<SongRecord>> ReadCurrentFavoritesAsync(SQLiteAsyncConnection db,
        IReadOnlyList<AppliedFavorite> favorites)
    {
        List<SongRecord> rows = new(favorites.Count);
        await db.RunInTransactionAsync(tx =>
        {
            for (int offset = 0; offset < favorites.Count; offset += WriteBatchSize)
            {
                int size = Math.Min(WriteBatchSize, favorites.Count - offset);
                object[] ids = new object[size];
                for (int i = 0; i < size; i++) ids[i] = favorites[offset + i].SongId;
                string parameters = string.Join(',', Enumerable.Repeat("?", size));
                rows.AddRange(tx.Query<SongRecord>(
                    $"SELECT Id,IsFavorite,FavoriteOrder FROM Song WHERE MergedIntoSongId IS NULL AND Id IN ({parameters})", ids));
            }
        }).ConfigureAwait(false);
        return rows;
    }

    private static List<FavoriteM3u8PathMapping> ValidateMappings(IReadOnlyList<FavoriteM3u8PathMapping>? mappings)
    {
        List<FavoriteM3u8PathMapping> result = [];
        if (mappings is null) return result;
        HashSet<string> seen = new(StringComparer.OrdinalIgnoreCase);
        foreach (var mapping in mappings)
        {
            string? source = MusicPlaylistFile.NormalizeLocalPath(mapping.SourceDirectory);
            string? target = MusicPlaylistFile.NormalizeLocalPath(mapping.TargetDirectory);
            if (source is null || target is null)
                throw new ArgumentException("Favorite path mappings require absolute local or UNC directories.", nameof(mappings));
            if (!seen.Add(Path.TrimEndingDirectorySeparator(source)))
                throw new ArgumentException("A favorite source directory can only be mapped once.", nameof(mappings));
            result.Add(new(source, target));
        }
        result.Sort(static (a, b) => b.SourceDirectory.Length.CompareTo(a.SourceDirectory.Length));
        return result;
    }

    private static MusicPlaylistFile.Entry MapEntry(MusicPlaylistFile.Entry entry, List<FavoriteM3u8PathMapping> mappings)
    {
        if (mappings.Count == 0 || MusicPlaylistFile.IsRemote(entry.Path)) return entry;
        string path = Map(entry.Path, mappings);
        string? marker = entry.Cue;
        if (entry.TryGetCue(out int track, out string cue))
            marker = MusicPlaylistFile.CueMarker(track, Map(cue, mappings), path);
        return entry with { Path = path, Cue = marker };
    }

    private static string Map(string path, List<FavoriteM3u8PathMapping> mappings)
    {
        foreach (var mapping in mappings)
            if (LibraryPath.IsWithin(path, mapping.SourceDirectory))
                return Path.GetFullPath(Path.GetRelativePath(mapping.SourceDirectory, path), mapping.TargetDirectory);
        return path;
    }
}
