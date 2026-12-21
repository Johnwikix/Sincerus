using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;

namespace WinUIMusicPlayer.Services.Automation;

internal readonly record struct PreparedAudio(string? AudioPath, string? Format, long? SizeBytes, bool? Transcoded);

/// <summary>
/// 管理 CLI / MCP 音频识词的轻量 MP3 缓存（位于设置通用缓存目录下的 <c>CliAudio</c> 子目录）。
/// 自动按 24 小时 TTL 与 256 MiB 容量上限执行 LRU 清理，仅操作受控哈希命名文件。
/// </summary>
internal static class AutomationAudioCache
{
    internal const long AutoTranscodeThresholdBytes = 12L * 1024 * 1024;
    internal const long MaxCacheBytes = 256L * 1024 * 1024;
    internal static readonly TimeSpan MaxAge = TimeSpan.FromHours(24);
    internal static readonly TimeSpan StalePartAge = TimeSpan.FromHours(1);
    internal const string SubdirectoryName = "CliAudio";
    private const string ProfileId = "mp3-mono-24k-64k-v1";
    private const string Mp3Suffix = ".mp3";
    private const string PartSuffix = ".part";

    internal static string ResolveCacheRoot(string local, ReadPolicy policy) =>
        !string.IsNullOrWhiteSpace(policy.CacheRoot) ? policy.CacheRoot : Path.Combine(local, "MusicCoverCache");

    internal static string GetDirectory(string cacheRoot) =>
        Path.Combine(Path.GetFullPath(cacheRoot), SubdirectoryName);

    internal static bool IsOwnedMp3Name(string name) =>
        name.Length == 64 + Mp3Suffix.Length &&
        name.EndsWith(Mp3Suffix, StringComparison.OrdinalIgnoreCase) &&
        IsUpperHex(name.AsSpan(0, 64));

    internal static bool IsOwnedPartName(string name) =>
        name.Length == 64 + Mp3Suffix.Length + 1 + 32 + PartSuffix.Length &&
        name.EndsWith(PartSuffix, StringComparison.OrdinalIgnoreCase) &&
        name.AsSpan(64, Mp3Suffix.Length + 1).Equals(".mp3.", StringComparison.OrdinalIgnoreCase) &&
        IsUpperHex(name.AsSpan(0, 64)) &&
        IsHex(name.AsSpan(64 + Mp3Suffix.Length + 1, 32));

    internal static bool ShouldTranscode(string format, long sizeBytes, string? prepareMode) => prepareMode switch
    {
        "none" => false,
        "always" => true,
        _ => !string.Equals(format, "mp3", StringComparison.OrdinalIgnoreCase) || sizeBytes > AutoTranscodeThresholdBytes
    };

    internal static PreparedAudio Prepare(string inputPath, string audioStamp, string format, long sizeBytes,
        string local, ReadPolicy policy, string? prepareMode, CancellationToken token,
        Action<string, string, CancellationToken>? transcode = null,
        DateTime? nowUtcOverride = null, long maxBytes = MaxCacheBytes, TimeSpan? maxAge = null)
    {
        string mode = prepareMode ?? "auto";
        if (!ShouldTranscode(format, sizeBytes, mode))
            return new(null, null, null, mode == "none" ? null : false);

        string cacheRoot = ResolveCacheRoot(local, policy);
        if (string.IsNullOrWhiteSpace(cacheRoot))
            throw new InvalidDataException("unsupported_location");

        string dir = GetDirectory(cacheRoot);
        EnsureOwnedDirectory(cacheRoot, dir);

        DateTime nowUtc = nowUtcOverride ?? DateTime.UtcNow;
        TimeSpan effectiveMaxAge = maxAge ?? MaxAge;
        string key = Wire.Digest($"{audioStamp}|{ProfileId}");
        string target = Path.Combine(dir, key + Mp3Suffix);

        if (TryReuseExisting(target, nowUtc, effectiveMaxAge, out long cachedLength))
        {
            Prune(dir, nowUtc, target, maxBytes, effectiveMaxAge);
            return new(target, "mp3", cachedLength, true);
        }

        string part = Path.Combine(dir, $"{key}{Mp3Suffix}.{Guid.NewGuid():N}{PartSuffix}");
        try
        {
            var run = transcode ?? AutomationAudioTranscoder.TranscodeToSpeechMp3;
            run(inputPath, part, token);

            var partInfo = new FileInfo(part);
            if (!partInfo.Exists || partInfo.Length <= 0 || (partInfo.Attributes & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException("transcode_failed");

            long finalLength = partInfo.Length;
            try
            {
                File.Move(part, target, overwrite: true);
            }
            catch (IOException)
            {
                // 并发写入或读取占用了目标文件时，若现有目标已完整有效则直接复用。
                if (!TryReuseExisting(target, nowUtc, effectiveMaxAge, out finalLength))
                    throw;
            }

            TouchBestEffort(target, nowUtc);
            Prune(dir, nowUtc, target, maxBytes, effectiveMaxAge);
            return new(target, "mp3", finalLength, true);
        }
        finally
        {
            TryDelete(part);
        }
    }

    internal static void PruneIfExists(string cacheRoot, DateTime? nowUtc = null)
    {
        if (string.IsNullOrWhiteSpace(cacheRoot)) return;
        string dir = GetDirectory(cacheRoot);
        if (!Directory.Exists(dir)) return;
        Prune(dir, nowUtc ?? DateTime.UtcNow);
    }

    internal static void Prune(string directory, DateTime nowUtc, string? keepPath = null,
        long maxBytes = MaxCacheBytes, TimeSpan? maxAge = null)
    {
        var dirInfo = new DirectoryInfo(directory);
        if (!dirInfo.Exists || (dirInfo.Attributes & FileAttributes.ReparsePoint) != 0) return;

        TimeSpan effectiveMaxAge = maxAge ?? MaxAge;
        string? normalizedKeep = keepPath is null ? null : Path.GetFullPath(keepPath);
        long totalBytes = 0;
        var evictable = new List<FileInfo>();

        foreach (var file in dirInfo.EnumerateFiles("*", SearchOption.TopDirectoryOnly))
        {
            if ((file.Attributes & FileAttributes.ReparsePoint) != 0) continue;

            if (IsOwnedPartName(file.Name))
            {
                if (nowUtc - file.LastWriteTimeUtc > StalePartAge)
                    TryDelete(file);
                continue;
            }

            if (!IsOwnedMp3Name(file.Name)) continue;

            bool isKeep = normalizedKeep is not null &&
                string.Equals(file.FullName, normalizedKeep, StringComparison.OrdinalIgnoreCase);
            if (!isKeep && nowUtc - file.LastWriteTimeUtc > effectiveMaxAge)
            {
                TryDelete(file);
                continue;
            }

            long length;
            try { length = file.Length; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { continue; }

            totalBytes += length;
            if (!isKeep)
                evictable.Add(file);
        }

        if (totalBytes <= maxBytes || evictable.Count == 0) return;

        evictable.Sort(static (a, b) =>
        {
            int cmp = a.LastWriteTimeUtc.CompareTo(b.LastWriteTimeUtc);
            return cmp != 0 ? cmp : StringComparer.OrdinalIgnoreCase.Compare(a.Name, b.Name);
        });

        foreach (var file in evictable)
        {
            if (totalBytes <= maxBytes) break;
            long length;
            try { length = file.Length; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { continue; }

            if (TryDelete(file))
                totalBytes -= length;
        }
    }

    private static void EnsureOwnedDirectory(string cacheRoot, string dir)
    {
        string fullRoot = Path.GetFullPath(cacheRoot);
        var rootInfo = new DirectoryInfo(fullRoot);
        if (rootInfo.Exists && (rootInfo.Attributes & FileAttributes.ReparsePoint) != 0)
            throw new InvalidDataException("unsupported_location");

        var dirInfo = Directory.CreateDirectory(dir);
        if ((dirInfo.Attributes & FileAttributes.ReparsePoint) != 0)
            throw new InvalidDataException("unsupported_location");
    }

    private static bool TryReuseExisting(string target, DateTime nowUtc, TimeSpan maxAge, out long length)
    {
        length = 0;
        try
        {
            var info = new FileInfo(target);
            if (!info.Exists || info.Length <= 0 || (info.Attributes & FileAttributes.ReparsePoint) != 0)
                return false;
            if (nowUtc - info.LastWriteTimeUtc > maxAge)
                return false;
            length = info.Length;
            TouchBestEffort(target, nowUtc);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static void TouchBestEffort(string path, DateTime nowUtc)
    {
        try { File.SetLastWriteTimeUtc(path, nowUtc); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private static bool TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static bool TryDelete(FileInfo file)
    {
        try
        {
            file.Delete();
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static bool IsUpperHex(ReadOnlySpan<char> value)
    {
        foreach (char c in value)
            if (!((c >= '0' && c <= '9') || (c >= 'A' && c <= 'F')))
                return false;
        return true;
    }

    private static bool IsHex(ReadOnlySpan<char> value)
    {
        foreach (char c in value)
            if (!((c >= '0' && c <= '9') || (c >= 'A' && c <= 'F') || (c >= 'a' && c <= 'f')))
                return false;
        return true;
    }
}
