using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using SQLitePCL;

namespace WinUIMusicPlayer.Services.Automation;

internal sealed record ArtScan(long FirstKey, long FirstDigest, long Offset, int WithinBlock, int KeyCount,
    long? Results = null);

[JsonSerializable(typeof(ArtScan))]
[JsonSerializable(typeof(ArtGroup[]))]
internal partial class ArtScanJson : JsonSerializerContext;

internal static partial class ArtActions
{
    private const int KeyBytes = sizeof(int) + 32;
    private const int MemberBytes = 3 * sizeof(int);

    private readonly record struct Member(int MusicId, int Album, int Key);

    private readonly record struct ImageKey(int Owner, string Cover, string Hash)
    {
        internal static ImageKey From(int musicId, string? cover, string? hash)
        {
            bool manual = cover?.EndsWith(".manual", StringComparison.OrdinalIgnoreCase) == true;
            return new(manual ? musicId : 0, cover ?? "", manual ? "" : hash ?? "");
        }

        internal byte[] Digest() => SHA256.HashData(Encoding.UTF8.GetBytes($"{Owner}\0{Cover}\0{Hash}"));
    }

    private sealed class CoverIndex
    {
        internal readonly List<Member> Members = [];
        internal readonly List<(int Id, ImageKey Key)> Keys = [];
    }

    // Capture membership only once. Store no artwork, artist/album names or paths in the
    // session. The representative's key is checked again before we consult a managed file.
    private static CoverIndex CaptureIndex(sqlite3 db, CancellationToken token)
    {
        var result = new CoverIndex();
        var keys = new Dictionary<ImageKey, int>();
        var albums = new Dictionary<string, int>(StringComparer.Ordinal);
        using var rows = new BatchSql(db, """
            SELECT Id,Album,CoverOverridePath,ImageHash
            FROM Music WHERE coalesce(IsDetached,0)=0 AND coalesce(IsCueContainer,0)=0 AND Id>0
                AND (coalesce(ImageHash,'')<>'' OR coalesce(CoverOverridePath,'')<>'') ORDER BY Id
            """);
        while (rows.Next(token))
        {
            int id = rows.Int(0);
            string album = rows.Text(1) ?? "";
            if (!albums.TryGetValue(album, out int albumId)) albums.Add(album, albumId = albums.Count);
            var key = ImageKey.From(id, rows.Text(2), rows.Text(3));
            if (!keys.TryGetValue(key, out int index))
            {
                keys.Add(key, index = keys.Count);
                result.Keys.Add((id, key));
            }
            result.Members.Add(new(id, albumId, index));
            if ((long)result.Members.Count * MemberBytes + (long)keys.Count * (KeyBytes + 32) > 64L * 1024 * 1024)
                throw new InvalidDataException("too_large");
        }
        return result;
    }

    private static ArtScan SaveIndex(DiagnosticSession session, CoverIndex index, CancellationToken token)
    {
        byte[] buffer = new byte[Math.Min(index.Members.Count, 4096) * MemberBytes];
        int position = 0;
        foreach (var member in index.Members)
        {
            if (position == buffer.Length)
            {
                session.Append(buffer);
                position = 0;
            }
            BinaryPrimitives.WriteInt32LittleEndian(buffer.AsSpan(position), member.MusicId);
            BinaryPrimitives.WriteInt32LittleEndian(buffer.AsSpan(position + 4), member.Album);
            BinaryPrimitives.WriteInt32LittleEndian(buffer.AsSpan(position + 8), member.Key);
            position += MemberBytes;
        }
        if (position > 0) session.Append(buffer.AsSpan(0, position));
        long first = session.Length;
        foreach (var keys in index.Keys.Chunk(32))
        {
            token.ThrowIfCancellationRequested();
            byte[] entries = new byte[keys.Length * KeyBytes];
            for (int i = 0; i < keys.Length; i++)
            {
                BinaryPrimitives.WriteInt32LittleEndian(entries.AsSpan(i * KeyBytes), keys[i].Id);
                keys[i].Key.Digest().CopyTo(entries, i * KeyBytes + 4);
            }
            session.Append(entries);
        }
        return new(first, session.Length, first, 0, index.Keys.Count);
    }

    private static List<(int Id, ImageKey Key)> ResolveKeys(sqlite3 db, byte[] block, int start, int count,
        CancellationToken token)
    {
        object[] ids = new object[count];
        for (int i = 0; i < count; i++)
            ids[i] = BinaryPrimitives.ReadInt32LittleEndian(block.AsSpan((start + i) * KeyBytes));
        string marks = string.Join(',', Enumerable.Repeat("?", count));
        using var rows = new BatchSql(db, $"""
            SELECT Id,CoverOverridePath,ImageHash FROM Music
            WHERE Id IN ({marks}) AND coalesce(IsDetached,0)=0 AND coalesce(IsCueContainer,0)=0 ORDER BY Id
            """, ids);
        var result = new List<(int, ImageKey)>(count);
        while (rows.Next(token))
        {
            int id = rows.Int(0);
            var key = ImageKey.From(id, rows.Text(1), rows.Text(2));
            var entry = block.AsSpan((start + result.Count) * KeyBytes, KeyBytes);
            if (BinaryPrimitives.ReadInt32LittleEndian(entry) != id || !entry[4..].SequenceEqual(key.Digest()))
                throw new InvalidDataException("invalid_cursor");
            result.Add((id, key));
        }
        if (result.Count != count) throw new InvalidDataException("invalid_cursor");
        return result;
    }

    private sealed class MatchesByAlbum
    {
        private readonly HashSet<int> _albums = [];
        private readonly List<int> _sample = [];
        private int _count;

        internal void Add(int id, int album)
        {
            _albums.Add(album);
            if (_count++ < 24) _sample.Add(id);
        }

        internal ArtGroup? Result(string digest, bool sameAlbum) =>
            _count > 1 && (sameAlbum || _albums.Count > 1)
                ? new(digest, _count, _albums.Count, _sample, _count > _sample.Count)
                : null;
    }

    // Read the digest log and the compact membership map once. Result pages are separate
    // authenticated blocks, so continuing them does not have to sort, probe or decode again.
    private static List<ArtGroup> GroupCovers(DiagnosticSession session, ArtScan scan, bool sameAlbum, CancellationToken token)
    {
        string?[] hashes = new string?[scan.KeyCount];
        int index = 0;
        foreach (var block in session.Read(scan.FirstDigest))
        {
            for (int offset = 0; offset < block.Length; offset += 32)
            {
                var digest = block.AsSpan(offset, 32);
                if (digest.ContainsAnyExcept((byte)0)) hashes[index] = Convert.ToHexString(digest);
                index++;
            }
        }
        if (index != scan.KeyCount) throw new InvalidDataException("invalid_cursor");
        var groups = new Dictionary<string, MatchesByAlbum>(StringComparer.Ordinal);
        foreach (var block in session.Read())
        {
            for (int offset = 0; offset < block.Length; offset += MemberBytes)
            {
                token.ThrowIfCancellationRequested();
                int key = BinaryPrimitives.ReadInt32LittleEndian(block.AsSpan(offset + 8));
                if (hashes[key] is not { } digest) continue;
                if (!groups.TryGetValue(digest, out var group)) groups.Add(digest, group = new());
                group.Add(BinaryPrimitives.ReadInt32LittleEndian(block.AsSpan(offset)),
                    BinaryPrimitives.ReadInt32LittleEndian(block.AsSpan(offset + 4)));
            }
            if (session.Position == scan.FirstKey) break;
        }
        List<ArtGroup> result = [];
        foreach (var (digest, group) in groups)
            if (group.Result(digest, sameAlbum) is { } match) result.Add(match);
        result.Sort(static (a, b) => a.MusicIds[0].CompareTo(b.MusicIds[0]));
        return result;
    }

    private static async Task<Reply> DuplicatesAsync(AutomationContext context, int limit, string scope)
    {
        context.VerifyCacheRoot();
        var command = context.Query.Art!;
        var session = context.BeginDiagnostic("covers-v2|" + scope, command.Cursor);
        var token = context.Token;
        var format = ArtScanJson.Default;
        var scan = session.IsNew
            ? SaveIndex(session, await context.ReadAsync(db => CaptureIndex(db, token)).ConfigureAwait(false), token)
            : JsonSerializer.Deserialize(session.State, format.ArtScan) ?? throw new InvalidDataException("invalid_cursor");
        var inspector = new Inspector(context.Local, token);
        int checkedFiles = 0;

        Reply Page(List<ArtGroup> items, ArtScan? next)
        {
            context.VerifyCacheRoot();
            string? continuation = next == null ? null : session.Continue(JsonSerializer.Serialize(next, format.ArtScan));
            return new("ok", Art: new(Groups: items, Cursor: continuation, CheckedFiles: checkedFiles, ReadBytes: inspector.ReadBytes));
        }

        if (scan.Results is { } offset)
        {
            var block = session.Read(offset).First();
            var items = JsonSerializer.Deserialize(block, format.ArtGroupArray) ?? throw new InvalidDataException("invalid_cursor");
            return Page([.. items], session.Position < session.Length ? scan with { Results = session.Position } : null);
        }
        if (scan.KeyCount == 0) return Page([], null);

        // Each key is consumed once, even when every remote key points to different bytes of
        // the same encoded length. One last file can add at most 16 MiB to the 32 MiB budget.
        int budget = Math.Clamp(limit, 8, 32);
        byte[] digests = new byte[budget * 32];
        while (scan.Offset < scan.FirstDigest && checkedFiles < budget && inspector.ReadBytes < 32L * 1024 * 1024)
        {
            var block = session.Read(scan.Offset).First();
            int available = block.Length / KeyBytes - scan.WithinBlock;
            int count = Math.Min(available, budget - checkedFiles);
            var keys = await context.ReadAsync(db => ResolveKeys(db, block, scan.WithinBlock, count, token)).ConfigureAwait(false);
            int processed = 0;
            foreach (var (id, key) in keys)
            {
                context.VerifyCacheRoot();
                var asset = SongAsset(context.Local, CacheRoot(context), context.DatabaseDirectory, id, key.Cover, key.Hash);
                var image = await inspector.InspectAsync(asset).ConfigureAwait(false);
                if (image.Image.Status == "available" && image.Digest != null)
                    Convert.FromHexString(image.Digest).CopyTo(digests, checkedFiles * 32);
                checkedFiles++;
                processed++;
                if (inspector.ReadBytes >= 32L * 1024 * 1024) break;
            }
            scan = processed == available
                ? scan with { Offset = session.Position, WithinBlock = 0 }
                : scan with { WithinBlock = scan.WithinBlock + processed };
        }
        session.Append(digests.AsSpan(0, checkedFiles * 32));
        if (scan.Offset < scan.FirstDigest) return Page([], scan);

        var groups = GroupCovers(session, scan, command.Scope == "tracks", token);
        if (groups.Count <= limit) return Page(groups, null);
        long results = session.Length;
        foreach (var items in groups.Skip(limit).Chunk(limit))
            session.Append(JsonSerializer.SerializeToUtf8Bytes(items, format.ArtGroupArray));
        return Page(groups.GetRange(0, limit), scan with { Results = results });
    }
}
