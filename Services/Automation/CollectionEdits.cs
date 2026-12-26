using System;
using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using SQLitePCL;

namespace WinUIMusicPlayer.Services.Automation;

// 两个执行端只提供授权复核和短事务，准备文件、序列化大正文和发布不占用 SQLite 句柄。
internal sealed class CollectionEdits(Query query, CommandDescription command, Registration grant, CollectionOperation op,
    Func<bool, Action<sqlite3>, Task> transaction, Action checkOwner)
{
    private sealed class PreviewComplete : Exception { }

    private void Verify(sqlite3 db)
    {
        checkOwner();
        AutomationCommands.Authorize(command, grant);
        new LibraryReader(query, grant).CheckAccess(db);
    }

    private void CheckDestination(sqlite3 db)
    {
        if (op.OutputPath != null && BatchSql.Scalar(db, "SELECT 1 FROM M3u8ImportSource WHERE PathKey=?",
            op.OutputPath.ToUpperInvariant()) != null)
            throw new InvalidDataException("access_denied");
    }

    private string Revision(sqlite3 db, CancellationToken token, bool after = false)
    {
        if (query.Playlist is not { } playlist) return AutomationFavoriteEdits.Revision(db, query, token, after ? null : op);
        int? id = after && playlist.Action == "delete" ? null : playlist.PlaylistId;
        return AutomationPlaylistEdits.Revision(db, id, token);
    }

    private string Digest()
    {
        var canonical = query with { RequestId = null, CollectionMetadata = false, PlaylistInputStamp = null };
        if (query.Playlist is { } p)
            canonical = canonical with { Playlist = p with
            {
                Name = p.Name?.Trim(), OnConflict = p.Path != null ? p.OnConflict ?? "skip" : p.OnConflict,
                PinCueTracks = p.PinCueTracks == true ? true : null, Overwrite = p.Overwrite == true ? true : null
            } };
        return Wire.Digest("collections/1|" + JsonSerializer.Serialize(canonical, AutomationJson.Default.Query));
    }

    internal async Task<Reply> ExecuteAsync(CancellationToken token, Func<Task>? prepareImport = null)
    {
        string? id = op.Preview ? null : query.RequestId;
        string digest = Digest();
        CollectionReceipts.Saved? existing = null;
        await transaction(false, db =>
        {
            Verify(db);
            if (id != null) existing = CollectionReceipts.Find(db, grant, id, digest);
        }).ConfigureAwait(false);
        if (existing != null)
            return await CollectionReceipts.ResolveAsync(existing, transaction, grant, Verify, token).ConfigureAwait(false);

        using var input = await CollectionFiles.ReadAsync(query, op, token).ConfigureAwait(false);
        CollectionFiles.Target target = default;
        if ((query.Playlist?.OutputPath ?? query.Favorites?.OutputPath) is { } path)
        {
            bool overwrite = query.Playlist?.Overwrite == true || query.Favorites?.Overwrite == true;
            op.OutputPath = AutomationPlaylistEdits.ValidateM3u8Path(path, mustExist: false, overwrite);
            target = CollectionFiles.Inspect(op.OutputPath, token);
            if (!op.Preview) id ??= Guid.NewGuid().ToString("N");
        }
        if (query.Playlist != null)
        {
            AutomationPlaylistEdits.Prepare(query, op, token);
            if (op.InputPath != null)
                await transaction(false, db =>
                {
                    Verify(db);
                    AutomationPlaylistEdits.CaptureSource(db, op, token);
                }).ConfigureAwait(false);
            AutomationPlaylistEdits.PrepareMedia(op, token);
            if (prepareImport != null && query.Playlist.Action == "import-m3u8")
                await prepareImport().ConfigureAwait(false);
        }
        else AutomationFavoriteEdits.Prepare(query, op, token);

        bool export = query.Playlist?.Action == "export-m3u8" || query.Favorites?.Action == "export-m3u8";
        string? snapshot = null;
        Reply? reply = null;
        token.ThrowIfCancellationRequested();
        try
        {
            await transaction(!export, db => LibraryCompact.WithProgressHandler(db, token, () =>
            {
                Verify(db);
                if (id != null && (existing = CollectionReceipts.Find(db, grant, id, digest)) != null) return;
                CheckDestination(db);
                snapshot = Revision(db, token);
                string baseline = op.OutputPath != null ? Wire.Digest($"{snapshot}|{op.OutputPath}|{target.Stamp}|{target.Digest}") :
                    op.InputHash != null ? Wire.Digest($"{snapshot}|{op.InputStamp}|{query.Playlist?.BaseDirectory}|{op.InputHash}") : snapshot;
                if (query.IfRevision != null && query.IfRevision != baseline) throw new InvalidDataException("state_conflict");
                reply = query.Playlist != null ? AutomationPlaylistEdits.Execute(db, query, grant, op, token)
                    : AutomationFavoriteEdits.Execute(db, query, grant, op, token);
                if (reply.Code != "ok") throw new InvalidDataException(reply.Code);
                reply = reply with
                {
                    Revision = op.Preview || export ? baseline : Revision(db, token, after: true),
                    DryRun = op.Preview ? true : null
                };
                if (op.Preview && !export) throw new PreviewComplete();
                if (export) return;
                reply = reply with { Publication = "next_start" };
                if (id != null) reply = CollectionReceipts.Save(db, grant, id, command.Command, digest, reply, null);
                else CollectionReceipts.Serialize(reply);
                Verify(db);
                token.ThrowIfCancellationRequested();
            })).ConfigureAwait(false);
        }
        catch (PreviewComplete) { } // 整个预演事务回滚，包括触发器、副表和自增序号。
        if (existing != null)
            return await CollectionReceipts.ResolveAsync(existing, transaction, grant, Verify, token).ConfigureAwait(false);
        op.Committed = !op.Preview && !export;
        if (op.OutputPath == null) return reply!;

        if (reply!.Favorites is { Export: { WrittenCount: 0 } empty } favorites)
        {
            // 空收藏沿用旧语义，保留已经存在的目标。
            reply = reply with { Favorites = favorites with { Export = empty with { Content = null, WrittenBytes = 0, OutputPath = op.OutputPath } } };
            if (op.Preview || id == null) return reply;
            await transaction(true, db =>
            {
                Verify(db);
                if ((existing = CollectionReceipts.Find(db, grant, id, digest)) != null) return;
                if (Revision(db, token, after: true) != snapshot) throw new InvalidDataException("state_conflict");
                reply = CollectionReceipts.Save(db, grant, id, command.Command, digest, reply, null);
            }).ConfigureAwait(false);
            return existing?.Result ?? reply;
        }
        reply = CollectionFiles.DescribeOutput(reply!, op.OutputPath, out var bytes);
        if (op.Preview) return reply;
        string outputDigest = Convert.ToHexString(SHA256.HashData(bytes));
        await transaction(true, db => LibraryCompact.WithProgressHandler(db, token, () =>
        {
            Verify(db);
            if ((existing = CollectionReceipts.Find(db, grant, id!, digest)) != null) return;
            if (Revision(db, token, after: true) != snapshot) throw new InvalidDataException("state_conflict");
            CheckDestination(db);
            reply = CollectionReceipts.Save(db, grant, id!, command.Command, digest, reply, outputDigest);
            token.ThrowIfCancellationRequested();
        })).ConfigureAwait(false);
        if (existing != null)
            return await CollectionReceipts.ResolveAsync(existing, transaction, grant, Verify, token).ConfigureAwait(false);
        bool published = false;
        try
        {
            await CollectionFiles.PublishAsync(op.OutputPath, bytes, target, publish => transaction(false, db =>
            {
                Verify(db);
                CheckDestination(db);
                publish();
                published = true;
            }), token).ConfigureAwait(false);
            return await CollectionReceipts.ResolveAsync(new(reply, outputDigest, command.Command), transaction, grant, Verify, token).ConfigureAwait(false);
        }
        catch (Exception) when (published)
        {
            return reply with { Code = "outcome_unknown" };
        }
    }
}
