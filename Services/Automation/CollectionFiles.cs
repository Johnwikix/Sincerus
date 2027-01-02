using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace WinUIMusicPlayer.Services.Automation;

internal static class CollectionFiles
{
    internal readonly record struct Target(string? Stamp, string? Digest);
    private const int MaximumBytes = 16 * 1024 * 1024;

    internal static Target Inspect(string path, CancellationToken token, Func<string, string>? validate = null)
    {
        token.ThrowIfCancellationRequested();
        string full = validate?.Invoke(path) ?? AutomationPlaylistEdits.ValidateM3u8Path(path, mustExist: false, overwrite: true);
        if (!File.Exists(full)) return default;
        using var stream = new FileStream(full, FileMode.Open, FileAccess.Read, FileShare.Read);
        var stamp = AutomationIdentity.Stamp(stream, full);
        if (stream.Length > MaximumBytes) throw new InvalidDataException("too_large");
        return new(stamp, Convert.ToHexString(SHA256.HashData(stream)));
    }

    // 禁止其它进程在导入时替换或改写已读正文，持有普通文件句柄直至本次事务结束。
    internal static async Task<FileStream?> ReadAsync(Query query, CollectionOperation op, CancellationToken token)
    {
        if ((query.Playlist?.Path ?? query.Favorites?.Path) is not { } path)
        {
            op.Input = query.Playlist?.Content;
            op.InputStamp = query.PlaylistInputStamp;
            if (op.Input != null) op.InputHash = Wire.Digest(op.Input);
            return null;
        }
        op.InputPath = AutomationPlaylistEdits.ValidateM3u8Path(path, mustExist: true, overwrite: false);
        var stream = new FileStream(op.InputPath, FileMode.Open, FileAccess.Read, FileShare.Read, 8192, useAsync: true);
        try
        {
            op.InputStamp = AutomationIdentity.Stamp(stream, op.InputPath);
            if (stream.Length > MaximumBytes) throw new InvalidDataException("too_large");
            byte[] data = GC.AllocateUninitializedArray<byte>((int)stream.Length);
            await stream.ReadExactlyAsync(data, token).ConfigureAwait(false);
            op.InputHash = Convert.ToHexString(SHA256.HashData(data));
            int offset = data.AsSpan().StartsWith(Encoding.UTF8.Preamble) ? 3 : 0;
            op.Input = new UTF8Encoding(false, true).GetString(data, offset, data.Length - offset);
            return stream;
        }
        catch
        {
            stream.Dispose();
            throw;
        }
    }

    internal static Reply DescribeOutput(Reply reply, string path, out byte[] bytes)
    {
        string content = (reply.Playlist?.Export?.Content ?? reply.Favorites?.Export?.Content)
            ?? throw new InvalidDataException("storage_error");
        bytes = Encoding.UTF8.GetBytes(content);
        if (bytes.Length > MaximumBytes) throw new InvalidDataException("too_large");
        if (reply.Playlist is { Export: { } playlist } p)
            return reply with { Playlist = p with { Export = playlist with { Content = null, OutputPath = path, WrittenBytes = bytes.Length } } };
        var favorites = reply.Favorites!;
        return reply with { Favorites = favorites with { Export = favorites.Export! with { Content = null, OutputPath = path, WrittenBytes = bytes.Length } } };
    }

    internal static async Task PublishAsync(string path, byte[] bytes, Target expected, Func<Action, Task> publish, CancellationToken token,
        Func<string, string>? validate = null)
    {
        string temporary = Path.Combine(Path.GetDirectoryName(path)!, $".sincerus-{Guid.NewGuid():N}.tmp");
        bool created = false;
        try
        {
            string key;
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, 8192, useAsync: true))
            {
                created = true;
                key = AutomationIdentity.Key(stream.SafeFileHandle, temporary);
                await stream.WriteAsync(bytes, token).ConfigureAwait(false);
                stream.Flush(flushToDisk: true);
            }
            if (Inspect(path, token, validate) != expected || AutomationIdentity.Key(temporary) != key)
                throw new InvalidDataException("file_changed");
            // 仅最终的身份复核和同目录原子改名位于所有权保护内。
            await publish(() =>
            {
                _ = validate?.Invoke(path) ?? AutomationPlaylistEdits.ValidateM3u8Path(path, mustExist: false, overwrite: true);
                if (expected.Stamp != null)
                {
                    using var current = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
                    if (AutomationIdentity.Stamp(current, path) != expected.Stamp)
                        throw new InvalidDataException("file_changed");
                }
                if (AutomationIdentity.Key(temporary) != key) throw new InvalidDataException("file_changed");
                token.ThrowIfCancellationRequested();
                File.Move(temporary, path, overwrite: expected.Stamp != null);
                created = false;
            }).ConfigureAwait(false);
        }
        finally
        {
            if (created)
            {
                try { File.Delete(temporary); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
        }
    }
}
