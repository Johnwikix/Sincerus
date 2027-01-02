using System;
using System.Buffers;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace WinUIMusicPlayer.Helper;

/// <summary>Publishes cover files atomically and prevents a write started before a cache clear from restoring it.</summary>
internal static class PlaybackCoverCache
{
    private static readonly Lock Publication = new();
    // Windows 上即使读取者共享删除权限，也可能阻止覆盖目标。分片串行同路径的比较和发布。
    private static readonly SemaphoreSlim[] Writers = Array.ConvertAll(new int[32], static _ => new SemaphoreSlim(1, 1));
    private static int _generation;
    private static int _clearing;

    internal static int Generation => Volatile.Read(ref _generation);
    internal static bool IsClearing => Volatile.Read(ref _clearing) != 0;
    internal readonly record struct PublishedFile(string Path, long Length, DateTime Written, int Generation);
    internal static event Action<PublishedFile>? Published;

    internal static IDisposable BeginClear()
    {
        lock (Publication)
        {
            _clearing++;
            _generation++;
        }
        return new ClearLease();
    }

    private sealed class ClearLease : IDisposable
    {
        private bool _disposed;
        public void Dispose()
        {
            lock (Publication)
            {
                if (_disposed) return;
                _disposed = true;
                _generation++;
                _clearing--;
            }
        }
    }

    internal static bool TryPublish(string temporary, string path, int generation, CancellationToken token = default,
        Func<bool>? canPublish = null)
    {
        lock (Publication)
        {
            token.ThrowIfCancellationRequested();
            if (_clearing != 0 || generation != _generation || !IsSafeDestination(path) || canPublish?.Invoke() == false)
                return false;
            var listener = Published;
            // Read the complete temporary file's metadata before moving it to the final path.
            var file = listener is not null ? new FileInfo(temporary) : null;
            long length = file?.Length ?? 0;
            DateTime written = file?.LastWriteTimeUtc ?? default;
            File.Move(temporary, path, overwrite: true);
            listener?.Invoke(new(path, length, written, generation));
        }
        return true;
    }

    private static bool IsSafeDestination(string path)
    {
        var existing = new FileInfo(path);
        if (existing.Exists && (existing.Attributes & FileAttributes.ReparsePoint) != 0)
            return false;
        if (Path.GetDirectoryName(path) is { } directory)
        {
            var leaf = new DirectoryInfo(directory);
            if (leaf.Exists && (leaf.Attributes & FileAttributes.ReparsePoint) != 0)
                return false;
        }
        return true;
    }

    private static SemaphoreSlim WriterFor(string fullPath) =>
        Writers[(uint)StringComparer.OrdinalIgnoreCase.GetHashCode(fullPath) % Writers.Length];

    internal static bool TryEvict(FileInfo file, long length, DateTime written, int generation, Func<bool> current)
    {
        // 与 StoreAsync 保持相同锁序。配额维护跳过忙碌的分片，避免删除比较命中后将直接复用的原图。
        var writer = WriterFor(file.FullName);
        if (!writer.Wait(0)) return false;
        try
        {
            lock (Publication)
            {
                if (_clearing != 0 || generation != _generation) return false;
                file.Refresh();
                if (!file.Exists) return true;
                if (file.Length != length || file.LastWriteTimeUtc != written ||
                    (file.Attributes & FileAttributes.ReparsePoint) != 0 || !current())
                    return false;
                file.Delete();
                return true;
            }
        }
        finally { writer.Release(); }
    }

    // 原图时间决定展示图是否过期。匹配封面与远程版本键未必是内容摘要，不能只看路径和长度。
    private static async ValueTask<bool> HasSameContentAsync(string path, ReadOnlyMemory<byte> bytes, CancellationToken token)
    {
        try
        {
            var existing = new FileInfo(path);
            if (!existing.Exists || existing.Length != bytes.Length || (existing.Attributes & FileAttributes.ReparsePoint) != 0)
                return false;

            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete,
                1, FileOptions.Asynchronous | FileOptions.SequentialScan);
            // 初查后文件可能已被原子替换，以打开的文件为准。零长度也可表示已确认无封面。
            if (file.Length != bytes.Length) return false;
            if (bytes.IsEmpty) return true;

            byte[] buffer = ArrayPool<byte>.Shared.Rent(Math.Min(bytes.Length, 64 * 1024));
            try
            {
                while (!bytes.IsEmpty)
                {
                    int count = Math.Min(buffer.Length, bytes.Length);
                    await file.ReadExactlyAsync(buffer.AsMemory(0, count), token).ConfigureAwait(false);
                    if (!buffer.AsSpan(0, count).SequenceEqual(bytes.Span[..count])) return false;
                    bytes = bytes[count..];
                }
                return true;
            }
            finally { ArrayPool<byte>.Shared.Return(buffer); }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // 缓存被移走或无法确认内容时，仍按原路径尝试发布完整文件。
            return false;
        }
    }

    public static async Task StoreAsync(string path, ReadOnlyMemory<byte> bytes, CancellationToken token,
        int? generation = null, Func<bool>? canPublish = null)
    {
        token.ThrowIfCancellationRequested();
        int expectedGeneration = generation ?? Generation;
        if (path.Length == 0 || IsClearing || expectedGeneration != Generation || canPublish?.Invoke() == false) return;
        path = Path.GetFullPath(path);
        if (!IsSafeDestination(path)) return;
        var writer = WriterFor(path);
        await writer.WaitAsync(token).ConfigureAwait(false);
        try
        {
            // 释放分片可能先于异步取消完成，旧代返回前仍需检查取消。
            token.ThrowIfCancellationRequested();
            if (IsClearing || expectedGeneration != Generation || !IsSafeDestination(path) || canPublish?.Invoke() == false) return;
            bool unchanged = await HasSameContentAsync(path, bytes, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            if (unchanged || IsClearing || expectedGeneration != Generation || !IsSafeDestination(path) || canPublish?.Invoke() == false) return;
            await WriteAndPublishAsync(path, bytes, expectedGeneration, canPublish, token).ConfigureAwait(false);
        }
        finally { writer.Release(); }
    }

    private static async Task WriteAndPublishAsync(string path, ReadOnlyMemory<byte> bytes, int expectedGeneration,
        Func<bool>? canPublish, CancellationToken token)
    {
        if (!IsSafeDestination(path) || canPublish?.Invoke() == false) return;
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        if (!IsSafeDestination(path) || canPublish?.Invoke() == false) return;
        string temporary = path + "." + Guid.NewGuid().ToString("N") + ".part";
        try
        {
            var file = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write,
                FileShare.None, 4096, FileOptions.Asynchronous);
            await using (file.ConfigureAwait(false))
            {
                await file.WriteAsync(bytes, token).ConfigureAwait(false);
            }
            TryPublish(temporary, path, expectedGeneration, token, canPublish);
        }
        finally
        {
            try { File.Delete(temporary); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }
}
