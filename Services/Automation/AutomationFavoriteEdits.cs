using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;
using SQLitePCL;
using WinUIMusicPlayer.Services.LastFm;
using WinUIMusicPlayer.Utils;

namespace WinUIMusicPlayer.Services.Automation;

internal static class AutomationFavoriteEdits
{
    internal readonly record struct Change(int SongId, int MusicId, int Order);
    private const int WriteBatch = 128;

    internal static void Prepare(Query query, CollectionOperation op, CancellationToken token)
    {
        if (query.Favorites?.Action != "import-m3u8") return;
        try
        {
            op.State = MusicPlaylistFile.ParseWithBaseDirectory(op.Input!, Path.GetDirectoryName(op.InputPath!), token);
        }
        catch (FormatException ex) { throw new InvalidDataException("invalid_m3u8", ex); }
    }

    internal static string Revision(sqlite3 db, Query query, CancellationToken token, CollectionOperation? op = null)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData(query.Versions != null ? "preferred-v1"u8 : "favorites-v1"u8);
        Span<byte> buffer = stackalloc byte[32];
        // Include membership, even for currently unselected tracks. A regroup can change an add target.
        int? song = query.Versions is { } version ? AutomationCollectionQueries.ResolveSongId(db, version, token) : null;
        using var rows = new BatchSql(db, """
            SELECT s.Id,s.Revision,m.Id,m.MetadataRevision
            FROM Song s LEFT JOIN Music m ON m.SongId=s.Id AND COALESCE(m.IsDetached,0)=0 AND COALESCE(m.IsCueContainer,0)=0
            WHERE s.MergedIntoSongId IS NULL
            """ + (song != null ? " AND s.Id=?" : "") + " ORDER BY s.Id,m.Id", song != null ? [song.Value] : []);
        while (rows.Next(token))
        {
            for (int i = 0; i < 4; i++) BinaryPrimitives.WriteInt64LittleEndian(buffer[(i * 8)..], rows.Number(i));
            hash.AppendData(buffer);
        }
        // Rebuild the file plan inside this transaction. The write uses exactly these matches,
        // and a later export receipt transaction independently rebuilds the same ordered output.
        if (query.Favorites?.Action == "export-m3u8")
        {
            hash.AppendData("export-m3u8-v2"u8);
            var export = FavoriteM3u8Catalog.Export(db, token, new(hash));
            if (op != null) op.State = export;
        }
        else if (query.Favorites?.Action == "import-m3u8" && op != null)
        {
            hash.AppendData("import-m3u8-v2"u8);
            op.State = ResolveImport(db, (List<MusicPlaylistFile.Entry>)op.State!, token, new(hash));
        }
        return Convert.ToHexString(hash.GetHashAndReset());
    }

    internal static Reply Execute(sqlite3 db, Query query, Registration grant, CollectionOperation op, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (grant.Access != 2 || grant.Policy.WriteUntil <= DateTimeOffset.UtcNow.ToUnixTimeSeconds())
            throw new UnauthorizedAccessException();
        if (query.Command == "versions" && query.Versions is { Action: "set-preferred" } version)
        {
            version.Validate();
            int songId = AutomationCollectionQueries.ResolveSongId(db, version, token);
            using var check = new BatchSql(db, """
                SELECT 1 FROM Music m JOIN Song s ON s.Id=m.SongId
                WHERE s.Id=? AND s.MergedIntoSongId IS NULL AND COALESCE(m.IsDetached,0)=0
                  AND COALESCE(m.IsCueContainer,0)=0 AND (?2 IS NULL OR m.Id=?2)
                LIMIT 1
                """, songId, version.PreferredMusicId);
            if (!check.Next(token)) throw new InvalidDataException("not_found");
            if (version.MusicId is int anchor && BatchSql.Scalar(db, """
                SELECT 1 FROM Music WHERE Id=? AND SongId=? AND COALESCE(IsDetached,0)=0 AND COALESCE(IsCueContainer,0)=0
                """, anchor, songId) == null) throw new InvalidDataException("not_found");
            BatchSql.RequireOne(db, "UPDATE Song SET PreferredMusicId=?,Revision=Revision+1 WHERE Id=? AND MergedIntoSongId IS NULL",
                version.PreferredMusicId, songId);
            AdvancePending(db, "?", [songId]);
            return new("ok", Versions: new("set-preferred", Group: AutomationCollectionQueries.ReadGroup(db, songId, token)));
        }

        if (query.Command != "favorites" || query.Favorites is not { } command) throw new InvalidDataException("invalid_arguments");
        command.Validate();
        if (command.Action == "export-m3u8")
        {
            var result = op.State as FavoriteM3u8Catalog.ExportResult ?? FavoriteM3u8Catalog.Export(db, token);
            op.State = null;
            return new("ok", Favorites: new(command.Action, Export: new(result.Total, result.Written,
                result.Total - result.Written, Content: result.Content)));
        }
        if (command.Action == "import-m3u8") return Import(db, command, op, token);
        if (command.Action is not ("add" or "remove" or "reorder")) throw new InvalidDataException("invalid_arguments");
        var ids = command.MusicIds!;
        var members = new Dictionary<int, (int SongId, bool Favorite)>();
        using (var row = new BatchSql(db, $"""
            SELECT m.Id,m.SongId,s.IsFavorite FROM Music m JOIN Song s ON s.Id=m.SongId
            WHERE m.Id IN ({Placeholders(ids.Length)}) AND m.SongId>0 AND s.MergedIntoSongId IS NULL
              AND COALESCE(m.IsDetached,0)=0 AND COALESCE(m.IsCueContainer,0)=0
            """, Array.ConvertAll(ids, static id => (object)id)))
        {
            while (row.Next(token)) members.Add(row.Int(0), (row.Int(1), row.Int(2) != 0));
        }

        bool reorder = command.Action == "reorder";
        bool loved = command.Action == "add";
        int order = loved ? MaxOrder(db, token) : 0;
        var changes = new List<Change>();
        HashSet<int> seen = [];
        List<int> skipped = [], invalid = [];
        foreach (int id in ids)
        {
            if (!members.TryGetValue(id, out var member) || reorder && !member.Favorite)
            {
                if (reorder) throw new InvalidDataException("not_found");
                invalid.Add(id);
            }
            else if (!seen.Add(member.SongId) || !reorder && member.Favorite == loved)
            {
                if (reorder) throw new InvalidDataException("invalid_arguments");
                skipped.Add(id);
            }
            else
            {
                if (loved && order == int.MaxValue) throw new InvalidDataException("state_conflict");
                changes.Add(new(member.SongId, id, loved ? ++order : 0));
            }
        }
        if (reorder)
        {
            var current = new Dictionary<int, int>();
            using var row = new BatchSql(db, """
                SELECT Id,FavoriteOrder FROM Song WHERE IsFavorite=1 AND MergedIntoSongId IS NULL
                ORDER BY FavoriteOrder DESC,Id
                """);
            while (row.Next(token))
            {
                int songId = row.Int(0);
                current.Add(songId, row.Int(1));
                if (!seen.Contains(songId)) changes.Add(new(songId, 0, 0));
            }
            int index = 0;
            for (int i = 0; i < changes.Count; i++)
            {
                int desired = changes.Count - i;
                if (current[changes[i].SongId] != desired)
                    changes[index++] = changes[i] with { Order = desired };
            }
            changes.RemoveRange(index, changes.Count - index);
            Save(db, changes, op, reorder: true, token);
            return new("ok", Favorites: new(command.Action, UpdatedCount: changes.Count));
        }

        string sync = Save(db, changes, op, reorder: false, token);
        return new("ok", Favorites: new(command.Action, ChangedMusicIds: changes.ConvertAll(static c => c.MusicId),
            SkippedMusicIds: skipped, InvalidMusicIds: invalid, SyncState: sync));
    }

    private sealed record ImportPlan(List<Change> Changes, int Already, int Duplicates, int Unmatched, int Ambiguous, int Unverified);

    private static Reply Import(sqlite3 db, FavoritesCommand command, CollectionOperation op, CancellationToken token)
    {
        var (changes, already, duplicates, unmatched, ambiguous, unverified) = op.State as ImportPlan
            ?? ResolveImport(db, (List<MusicPlaylistFile.Entry>)op.State!, token);
        bool apply = command.Apply == true && !op.Preview;
        string? sync = null;
        if (command.Apply == true)
        {
            int order = MaxOrder(db, token);
            if ((long)order + changes.Count > int.MaxValue) throw new InvalidDataException("state_conflict");
            for (int i = 0; i < changes.Count; i++)
                changes[i] = changes[i] with { Order = order + changes.Count - i };
            sync = Save(db, changes, op, reorder: false, token);
        }
        return new("ok", Favorites: new(command.Action, Import: new(apply, op.InputPath!, changes.Count, already,
            duplicates, unmatched, ambiguous, unverified, apply ? changes.Count : null, apply ? 0 : null), SyncState: sync));
    }

    private static ImportPlan ResolveImport(sqlite3 db, List<MusicPlaylistFile.Entry> entries, CancellationToken token,
        FavoriteM3u8Catalog.Revision? revision = null)
    {
        var catalog = new FavoriteM3u8Catalog(db, entries, token, revision);
        var changes = new List<Change>();
        HashSet<int> seen = [];
        int already = 0, duplicates = 0, unmatched = 0, ambiguous = 0, unverified = 0;
        foreach (var entry in entries)
        {
            token.ThrowIfCancellationRequested();
            if (entry.IsCueSheet && catalog.Cues.TryGetValue(entry.Path, out var tracks))
                foreach (int track in tracks.Keys) Match(entry, track);
            else Match(entry, 0);
        }
        return new(changes, already, duplicates, unmatched, ambiguous, unverified);

        void Match(MusicPlaylistFile.Entry entry, int track)
        {
            token.ThrowIfCancellationRequested();
            var (music, status) = catalog.Resolve(entry, track);
            revision?.Target(music?.SongId ?? 0, music, status, track);
            if (music == null)
            {
                if (status == FavoriteM3u8Catalog.Match.Ambiguous) ambiguous++;
                else if (status == FavoriteM3u8Catalog.Match.UnverifiedRemote) unverified++;
                else unmatched++;
            }
            else if (!seen.Add(music.SongId)) duplicates++;
            else if (music.IsFavorite) already++;
            else changes.Add(new(music.SongId, music.Id, 0));
        }
    }

    private static int MaxOrder(sqlite3 db, CancellationToken token)
    {
        using var row = new BatchSql(db, "SELECT MAX(FavoriteOrder) FROM Song WHERE IsFavorite=1 AND MergedIntoSongId IS NULL");
        if (!row.Next(token)) throw new InvalidDataException("storage_error");
        return Math.Max(0, row.Int(0));
    }

    private static string Placeholders(int count) => string.Join(',', Enumerable.Repeat("?", count));

    private static void AdvancePending(sqlite3 db, string parameters, object[] songIds) =>
        BatchSql.Execute(db, $"""
            UPDATE AutomationFavoriteIntent SET SongRevision=SongRevision+1
            WHERE SongId IN ({parameters}) AND SongRevision+1=(SELECT Revision FROM Song WHERE Id=SongId)
            """, songIds);

    private static string Save(sqlite3 db, List<Change> changes, CollectionOperation op, bool reorder, CancellationToken token)
    {
        op.State = changes;
        bool pending = false, review = false;
        foreach (var batch in changes.Chunk(WriteBatch))
        {
            token.ThrowIfCancellationRequested();
            object[] args = new object[batch.Length * 2];
            for (int i = 0; i < batch.Length; i++)
            {
                args[2*i] = batch[i].SongId;
                args[2*i+1] = batch[i].Order;
            }
            string input = "WITH Incoming(SongId,Position) AS (VALUES " + string.Join(',', Enumerable.Repeat("(?,?)", batch.Length)) + ") ";
            if (BatchSql.Execute(db, input + """
                UPDATE Song SET IsFavorite=(d.Position>0),FavoriteOrder=d.Position,Revision=Revision+1
                FROM Incoming d WHERE Song.Id=d.SongId AND Song.MergedIntoSongId IS NULL
                """, args) != batch.Length) throw new InvalidDataException("state_conflict");
            BatchSql.Execute(db, input + """
                UPDATE Music SET IsFavorite=(d.Position>0),[Order]=d.Position FROM Incoming d WHERE Music.SongId=d.SongId
                """, args);
            object[] songs = Array.ConvertAll(batch, static c => (object)c.SongId);
            string parameters = Placeholders(batch.Length);
            if (reorder) AdvancePending(db, parameters, songs);
            else SaveSync(db, batch, parameters, songs, ref pending, ref review, token);
        }

        if (!op.Preview && !reorder && changes.Count != 0 && op.Context is Action<object> enqueue)
            enqueue(op.Connection!);
        return review ? "needs_review" : pending ? "pending" : "disabled";
    }

    private static void SaveSync(sqlite3 db, Change[] batch, string parameters, object[] songs,
        ref bool pending, ref bool review, CancellationToken token)
    {
        BatchSql.RequireOne(db, "UPDATE RemoteSyncConfiguration SET LibraryRevision=LibraryRevision+? WHERE Id=1", batch.Length);
        using var revision = new BatchSql(db, "SELECT LibraryRevision FROM RemoteSyncConfiguration WHERE Id=1");
        if (!revision.Next(token)) throw new InvalidDataException("storage_error");
        long last = revision.Number(0);
        object[] edits = new object[batch.Length * 3];
        for (int i = 0; i < batch.Length; i++)
        {
            edits[i*3] = batch[i].MusicId;
            edits[i*3+1] = last - batch.Length + i + 1;
            edits[i*3+2] = batch[i].Order > 0 ? 1 : 0;
        }
        string values = string.Join(',', Enumerable.Repeat("(?,?,?)", batch.Length));
        BatchSql.Execute(db, $"""
            INSERT INTO RemoteSyncFavoriteEdit(MusicId,Revision,Loved) VALUES {values}
            ON CONFLICT(MusicId) DO UPDATE SET Revision=excluded.Revision,Loved=excluded.Loved
            """, edits);
        BatchSql.Execute(db, $"""
            DELETE FROM RemoteSyncFavoriteOrigin WHERE MusicId IN (SELECT Id FROM Music WHERE SongId IN ({parameters}))
            """, songs);
        BatchSql.Execute(db, $"DELETE FROM AutomationFavoriteScope WHERE SongId IN ({parameters})", songs);
        BatchSql.Execute(db, $"DELETE FROM AutomationFavoriteIntent WHERE SongId IN ({parameters})", songs);
        object[] targets = Array.ConvertAll(batch, static c => (object)c.MusicId);
        BatchSql.Execute(db, $"""
            INSERT INTO AutomationFavoriteScope(SongId,SourceId,EditRevision,MusicId)
            SELECT m.SongId,0,e.Revision,e.MusicId FROM RemoteSyncFavoriteEdit e JOIN Music m ON m.Id=e.MusicId
            WHERE e.MusicId IN ({parameters})
            """, targets);
        pending |= BatchSql.Execute(db, $"""
            INSERT OR IGNORE INTO AutomationFavoriteScope(SongId,SourceId,EditRevision,MusicId,AccountKey,ConfigurationRevision)
            SELECT a.SongId,c.SourceId,a.EditRevision,a.MusicId,c.AccountKey,w.ConfigurationRevision
            FROM AutomationFavoriteScope a JOIN Music m ON m.SongId=a.SongId
            JOIN RemoteSyncSource c ON c.SourceId=m.SourceId AND c.FavoritesEnabled=1 AND c.AccountKey<>''
            JOIN WebDavSource w ON w.Id=c.SourceId AND w.Enabled=1
            WHERE a.SourceId=0 AND a.SongId IN ({parameters}) AND m.IsDetached=0 AND m.IsCueContainer=0
            """, songs) > 0;
        review |= BatchSql.Scalar(db, $"""
            SELECT 1 FROM Music m JOIN RemoteSyncSource c ON c.SourceId=m.SourceId
            JOIN WebDavSource w ON w.Id=c.SourceId AND w.Enabled=1
            WHERE m.SongId IN ({parameters}) AND c.FavoritesEnabled=1 AND c.AccountKey='' LIMIT 1
            """, songs) != null;

        using var owner = new BatchSql(db, "SELECT Generation,OwnerHash,Enabled FROM AutomationFavoriteOwner WHERE Id=1");
        if (!owner.Next(token)) return;
        bool known = !string.IsNullOrEmpty(owner.Text(1));
        bool enabled = owner.Int(2) != 0;
        if (!enabled && (!known || BatchSql.Scalar(db, "SELECT 1 FROM LastFmFavoriteOutbox LIMIT 1") == null)) return;
        long generation = known ? owner.Number(0) : 0;
        using var rows = new BatchSql(db, $"""
            SELECT s.Id,s.Revision,m.Id,e.Loved,e.Revision,m.Title,m.Author FROM RemoteSyncFavoriteEdit e
            JOIN Music m ON m.Id=e.MusicId JOIN Song s ON s.Id=m.SongId
            WHERE e.MusicId IN ({parameters}) ORDER BY e.Revision
            """, targets);
        var args = new List<object>(batch.Length * (enabled ? 7 : 1));
        while (rows.Next(token))
        {
            if (enabled)
            {
                args.Add(rows.Int(0));
                args.Add(rows.Number(1));
                args.Add(rows.Int(2));
                args.Add(rows.Int(3));
                args.Add(generation);
                args.Add(rows.Number(4));
            }
            args.Add(LastFmTrackIdentity.TrackKey(rows.Text(5) ?? "", rows.Text(6) ?? ""));
        }
        if (!enabled)
        {
            // BindAutomation retains only this owner's outbox. Never schedule a disabled edit,
            // but cancel a contrary queued request, even for another copy of the same track.
            BatchSql.Execute(db, $"""
                DELETE FROM LastFmFavoriteOutbox WHERE Loved<>? AND substr([Key],-64) IN ({parameters})
                """, [batch[0].Order > 0 ? 1 : 0, .. args]);
            return;
        }
        string intents = string.Join(',', Enumerable.Repeat("(?,?,?,?,?,?,?)", batch.Length));
        BatchSql.Execute(db, $"""
            INSERT INTO AutomationFavoriteIntent(SongId,SongRevision,MusicId,Loved,Generation,EditRevision,TrackKey)
            VALUES {intents}
            ON CONFLICT(Generation,TrackKey) DO UPDATE SET SongId=excluded.SongId,SongRevision=excluded.SongRevision,
                MusicId=excluded.MusicId,Loved=excluded.Loved,EditRevision=excluded.EditRevision
            WHERE excluded.EditRevision>AutomationFavoriteIntent.EditRevision
            """, args.ToArray());
        pending |= known;
        review |= !known;
    }
}
