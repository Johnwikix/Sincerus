using System;
using System.Collections.Generic;
using System.IO;

namespace WinUIMusicPlayer.Services.Automation;

internal static partial class AutomationAudioCache
{
    internal const long AutoTranscodeThresholdBytes = 12L * 1024 * 1024;
    internal const long MaxCacheBytes = 256L * 1024 * 1024;
    internal static readonly TimeSpan MaxAge = TimeSpan.FromHours(24);
    internal static readonly TimeSpan StalePartAge = TimeSpan.FromHours(1);
    internal const string SubdirectoryName = "CliAudio";
    private const string Mp3Suffix = ".mp3";
    private const string PartSuffix = ".part";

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

    internal static bool PruneIfExists(string cacheRoot, DateTime? nowUtc = null)
    {
        if (string.IsNullOrWhiteSpace(cacheRoot)) return false;
        string dir = GetDirectory(cacheRoot);
        if (!Directory.Exists(dir)) return false;
        return Prune(dir, nowUtc ?? DateTime.UtcNow);
    }

    internal static bool Prune(string directory, DateTime nowUtc, string? keepPath = null,
        long maxBytes = MaxCacheBytes, TimeSpan? maxAge = null)
    {
        var dirInfo = new DirectoryInfo(directory);
        if (!dirInfo.Exists || (dirInfo.Attributes & FileAttributes.ReparsePoint) != 0) return false;

        TimeSpan effectiveMaxAge = maxAge ?? MaxAge;
        string? normalizedKeep = keepPath is null ? null : Path.GetFullPath(keepPath);
        long totalBytes = 0;
        bool deleted = false;
        var evictable = new List<FileInfo>();

        foreach (var file in dirInfo.EnumerateFiles("*", SearchOption.TopDirectoryOnly))
        {
            if ((file.Attributes & FileAttributes.ReparsePoint) != 0) continue;

            if (IsOwnedPartName(file.Name))
            {
                if (nowUtc - file.LastWriteTimeUtc > StalePartAge)
                    deleted |= TryDelete(file);
                continue;
            }

            if (!IsOwnedMp3Name(file.Name)) continue;

            bool isKeep = normalizedKeep is not null &&
                string.Equals(file.FullName, normalizedKeep, StringComparison.OrdinalIgnoreCase);
            if (!isKeep && nowUtc - file.LastWriteTimeUtc > effectiveMaxAge)
            {
                deleted |= TryDelete(file);
                continue;
            }

            long length;
            try { length = file.Length; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { continue; }

            totalBytes += length;
            if (!isKeep)
                evictable.Add(file);
        }

        if (totalBytes <= maxBytes || evictable.Count == 0) return deleted;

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
            {
                deleted = true;
                totalBytes -= length;
            }
        }
        return deleted;
    }

    internal static bool Clear(string cacheRoot, DateTime? nowUtc = null)
    {
        if (string.IsNullOrWhiteSpace(cacheRoot)) return false;
        string dir = GetDirectory(cacheRoot);
        var dirInfo = new DirectoryInfo(dir);
        if (!dirInfo.Exists || (dirInfo.Attributes & FileAttributes.ReparsePoint) != 0) return false;

        DateTime cutoff = nowUtc ?? DateTime.UtcNow;
        bool deleted = false;
        foreach (var file in dirInfo.EnumerateFiles("*", SearchOption.TopDirectoryOnly))
        {
            if ((file.Attributes & FileAttributes.ReparsePoint) != 0) continue;
            if (IsOwnedMp3Name(file.Name) || (IsOwnedPartName(file.Name) && cutoff - file.LastWriteTimeUtc > StalePartAge))
                deleted |= TryDelete(file);
        }
        return deleted;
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
