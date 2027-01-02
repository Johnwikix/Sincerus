using System;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace WinUIMusicPlayer.Services.WebDav;

/// <summary>WebDAV 与本地封面共用用户配置的缓存根目录；下载和原图分别管理。</summary>
public static class WebDavCachePaths
{
    public static string Root(string cacheRoot) => Path.Combine(Path.GetFullPath(cacheRoot), "WebDav");
    // 保持已发布缓存文件名的日期和长度格式，命令行与播放器共享身份推导。
    internal static string AudioKey(string resource, string etag, DateTimeOffset? modified, long length) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(resource + "\n" + etag + "\n" + modified + "\n" + length)));

    public static string Audio(string cacheRoot) => Path.Combine(Root(cacheRoot), "Audio");
    public static string Covers(string cacheRoot) => Path.Combine(Root(cacheRoot), "Covers");
    public static string OnlineThumbnails(string cacheRoot) => Path.Combine(Root(cacheRoot), "OnlineThumbnails");
    public static string Cover(string cacheRoot, string imageHash) =>
        CoverPath(cacheRoot, GetServerCoverKey(imageHash), "_raw.bin");
    internal static string OnlineThumbnail(string cacheRoot, string imageHash, int size) =>
        string.IsNullOrWhiteSpace(cacheRoot) || !IsOnlineCoverKey(imageHash) || size is < 1 or > 1280
            ? ""
            : Path.Combine(OnlineThumbnails(cacheRoot), FormattableString.Invariant($"{imageHash}_{size}.bmp"));
    internal static string MatchedCover(string cacheRoot, string imageHash) =>
        CoverPath(cacheRoot, imageHash, "_matched_raw.bin");
    internal static string MissingCover(string cacheRoot, string imageHash) =>
        CoverPath(cacheRoot, GetServerCoverKey(imageHash), "_missing_raw.bin");

    public static bool IsCoverKey(string? key) => key is { Length: > 0 and <= 128 } &&
        key.AsSpan().IndexOfAnyExcept("0123456789abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ-_") < 0;

    internal static bool IsOnlineCoverKey(string? key) =>
        key is { Length: 68 } && IsOnlineCoverKey(key.AsSpan());

    internal static bool IsOnlineCoverKey(ReadOnlySpan<char> key) =>
        key.Length == 68 && key.StartsWith("od2_", StringComparison.Ordinal) &&
        key[4..].IndexOfAnyExcept("0123456789abcdefABCDEF") < 0;

    internal static bool TryParseOnlineThumbnailFileName(string name, out int size)
    {
        size = -1;
        if (!name.EndsWith(".bmp", StringComparison.OrdinalIgnoreCase)) return false;
        var stem = name.AsSpan(0, name.Length - ".bmp".Length);
        int separator = stem.LastIndexOf('_');
        if (separator != 68 || !IsOnlineCoverKey(stem[..separator])) return false;
        var sizeText = stem[(separator + 1)..];
        if (sizeText.Length is < 1 or > 4 || sizeText[0] == '0' ||
            !int.TryParse(sizeText, NumberStyles.None, CultureInfo.InvariantCulture, out int parsed) ||
            parsed is < 1 or > 1280)
            return false;
        size = parsed;
        return true;
    }

    internal static bool CanUseCacheDirectory(string root, string directory)
    {
        if (string.IsNullOrWhiteSpace(root) || string.IsNullOrWhiteSpace(directory)) return false;
        string fullRoot = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        string fullDir = Path.GetFullPath(directory).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (!string.Equals(fullDir, fullRoot, StringComparison.OrdinalIgnoreCase) &&
            !fullDir.StartsWith(fullRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            return false;
        for (var current = new DirectoryInfo(fullDir); current is not null; current = current.Parent)
        {
            string normalized = current.FullName.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (string.Equals(normalized, fullRoot, StringComparison.OrdinalIgnoreCase))
                return true;
            if (current.Exists && (current.Attributes & FileAttributes.ReparsePoint) != 0)
                return false;
        }
        return false;
    }

    internal static bool IsOwnedCacheFile(string root, string filePath)
    {
        if (string.IsNullOrEmpty(filePath) || Path.GetDirectoryName(filePath) is not { } directory ||
            !CanUseCacheDirectory(root, directory)) return false;
        var file = new FileInfo(filePath);
        return file.Exists && (file.Attributes & FileAttributes.ReparsePoint) == 0;
    }

    internal static bool CanWriteCacheFile(string root, string filePath)
    {
        if (string.IsNullOrEmpty(filePath) || Path.GetDirectoryName(filePath) is not { } directory ||
            !CanUseCacheDirectory(root, directory)) return false;
        var file = new FileInfo(filePath);
        return !file.Exists || (file.Attributes & FileAttributes.ReparsePoint) == 0;
    }

    internal static bool IsVersionCoverKey(string key)
    {
        int separator = key.IndexOf('-');
        return separator > 0 && key.Length - separator - 1 == 64 &&
            int.TryParse(key.AsSpan(0, separator), NumberStyles.None, CultureInfo.InvariantCulture, out int id) && id > 0 &&
            key.AsSpan(separator + 1).IndexOfAnyExcept("0123456789ABCDEF") < 0;
    }

    internal static string LocalCover(string cacheRoot, string key) =>
        string.IsNullOrWhiteSpace(cacheRoot) || !IsCoverKey(key) ? "" : Path.Combine(cacheRoot, "Cache", key + "_raw.bin");

    private static string CoverPath(string cacheRoot, string key, string suffix) =>
        string.IsNullOrWhiteSpace(cacheRoot) || !IsCoverKey(key) ? "" : Path.Combine(Covers(cacheRoot), key + suffix);

    // The per-song key keeps matched images and thumbnails isolated. The optional final digest still locates the shared server image.
    internal static string GetJellyfinImageHash(int sourceId, string trackId, string serverKey, string title, string artist, string album)
    {
        string identity = string.Create(CultureInfo.InvariantCulture,
            $"jellyfin\n{sourceId}\n{trackId}\n{serverKey}\n{title.Length}:{title}{artist.Length}:{artist}{album}");
        Span<byte> digest = stackalloc byte[32];
        SHA256.HashData(Encoding.UTF8.GetBytes(identity), digest);
        string key = "jf-" + Convert.ToHexString(digest[..16]);
        return serverKey.Length == 64 ? key + "-" + serverKey : key;
    }

    internal static string GetServerCoverKey(string imageHash) =>
        imageHash.Length == 100 && imageHash.StartsWith("jf-", StringComparison.Ordinal) && imageHash[35] == '-'
            ? imageHash[36..]
            : imageHash;

    /// <summary>展示控件只有封面标识，统一查找远程原图与既有本地原图，不复制第二份文件。</summary>
    public static string FindCover(string cacheRoot, string imageHash)
    {
        if (!IsCoverKey(imageHash) || string.IsNullOrWhiteSpace(cacheRoot)) return "";
        string remote = Cover(cacheRoot, imageHash);
        string matched = MatchedCover(cacheRoot, imageHash);
        if (imageHash.StartsWith("jf-", StringComparison.Ordinal) && File.Exists(matched))
        {
            var original = new FileInfo(remote);
            return original.Exists && original.Length > 0 ? remote : matched;
        }
        return File.Exists(remote) ? remote : LocalCover(cacheRoot, imageHash);
    }
}
