using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace WinUIMusicPlayer.Services.Automation;

internal readonly record struct PreparedAudio(string? AudioPath, string? Format, long? SizeBytes, bool? Transcoded);

/// <summary>
/// 管理 CLI / MCP 音频识词的轻量 MP3 缓存（位于设置通用缓存目录下的 <c>CliAudio</c> 子目录）。
/// 自动按 24 小时 TTL 与 256 MiB 容量上限执行 LRU 清理，仅操作受控哈希命名文件。
/// </summary>
internal static partial class AutomationAudioCache
{
    private const string ProfileId = "mp3-mono-24k-64k-v1";
    internal static readonly int MaxConcurrentTranscodes = Math.Clamp(Environment.ProcessorCount / 2, 2, 4);
    private static readonly SemaphoreSlim TranscodeGate = new(MaxConcurrentTranscodes, MaxConcurrentTranscodes);

    internal static string ResolveCacheRoot(string local, ReadPolicy policy) =>
        !string.IsNullOrWhiteSpace(policy.CacheRoot) ? policy.CacheRoot : Path.Combine(local, "MusicCoverCache");

    internal static bool ShouldTranscode(string format, long sizeBytes, string? prepareMode) => prepareMode switch
    {
        "none" => false,
        "always" => true,
        _ => !string.Equals(format, "mp3", StringComparison.OrdinalIgnoreCase) || sizeBytes > AutoTranscodeThresholdBytes
    };

    internal static async Task<PreparedAudio> PrepareAsync(string inputPath, string audioStamp, string format, long sizeBytes,
        string local, ReadPolicy policy, string? prepareMode, CancellationToken token,
        Action<string, string, CancellationToken>? transcode = null,
        DateTime? nowUtcOverride = null, long maxBytes = MaxCacheBytes, TimeSpan? maxAge = null)
    {
        if (!TryBeginPrepare(audioStamp, format, sizeBytes, local, policy, prepareMode, nowUtcOverride, maxBytes, maxAge,
                out var fastResult, out string dir, out string key, out string target, out DateTime nowUtc, out TimeSpan effectiveMaxAge))
            return fastResult;

        await TranscodeGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            return await Task.Run(() => TranscodeAndCommit(inputPath, dir, key, target, nowUtc, effectiveMaxAge, maxBytes, token, transcode),
                token).ConfigureAwait(false);
        }
        finally
        {
            TranscodeGate.Release();
        }
    }

    internal static PreparedAudio Prepare(string inputPath, string audioStamp, string format, long sizeBytes,
        string local, ReadPolicy policy, string? prepareMode, CancellationToken token,
        Action<string, string, CancellationToken>? transcode = null,
        DateTime? nowUtcOverride = null, long maxBytes = MaxCacheBytes, TimeSpan? maxAge = null)
    {
        if (!TryBeginPrepare(audioStamp, format, sizeBytes, local, policy, prepareMode, nowUtcOverride, maxBytes, maxAge,
                out var fastResult, out string dir, out string key, out string target, out DateTime nowUtc, out TimeSpan effectiveMaxAge))
            return fastResult;

        TranscodeGate.Wait(token);
        try
        {
            return TranscodeAndCommit(inputPath, dir, key, target, nowUtc, effectiveMaxAge, maxBytes, token, transcode);
        }
        finally
        {
            TranscodeGate.Release();
        }
    }

    private static bool TryBeginPrepare(string audioStamp, string format, long sizeBytes,
        string local, ReadPolicy policy, string? prepareMode, DateTime? nowUtcOverride, long maxBytes, TimeSpan? maxAge,
        out PreparedAudio fastResult, out string dir, out string key, out string target, out DateTime nowUtc, out TimeSpan effectiveMaxAge)
    {
        fastResult = default;
        dir = "";
        key = "";
        target = "";
        nowUtc = default;
        effectiveMaxAge = default;

        string mode = prepareMode ?? "auto";
        if (!ShouldTranscode(format, sizeBytes, mode))
        {
            fastResult = new(null, null, null, mode == "none" ? null : false);
            return false;
        }

        string cacheRoot = ResolveCacheRoot(local, policy);
        if (string.IsNullOrWhiteSpace(cacheRoot))
            throw new InvalidDataException("unsupported_location");

        dir = GetDirectory(cacheRoot);
        EnsureOwnedDirectory(cacheRoot, dir);

        nowUtc = nowUtcOverride ?? DateTime.UtcNow;
        effectiveMaxAge = maxAge ?? MaxAge;
        key = Wire.Digest($"{audioStamp}|{ProfileId}");
        target = Path.Combine(dir, key + Mp3Suffix);

        if (TryReuseExisting(target, nowUtc, effectiveMaxAge, out long cachedLength))
        {
            Prune(dir, nowUtc, target, maxBytes, effectiveMaxAge);
            fastResult = new(target, "mp3", cachedLength, true);
            return false;
        }
        return true;
    }

    private static PreparedAudio TranscodeAndCommit(string inputPath, string dir, string key, string target,
        DateTime nowUtc, TimeSpan effectiveMaxAge, long maxBytes, CancellationToken token,
        Action<string, string, CancellationToken>? transcode)
    {
        // 进入并发门闩后二次检查，避免同曲并发冷转码重复编码。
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
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // 并发写入或读取占用了目标文件时（Windows 常抛 UnauthorizedAccessException），若现有目标已完整有效则直接复用。
                if (!TryReuseExisting(target, nowUtc, effectiveMaxAge, out finalLength, allowExpired: true))
                    throw new InvalidDataException("owner_busy", ex);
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

    private static bool TryReuseExisting(string target, DateTime nowUtc, TimeSpan maxAge, out long length, bool allowExpired = false)
    {
        length = 0;
        try
        {
            var info = new FileInfo(target);
            if (!info.Exists || info.Length <= 0 || (info.Attributes & FileAttributes.ReparsePoint) != 0)
                return false;
            if (!allowExpired && nowUtc - info.LastWriteTimeUtc > maxAge)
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
}
