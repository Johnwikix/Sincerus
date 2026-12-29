using System;
using System.Security.Cryptography;
using System.Text;

namespace WinUIMusicPlayer.Services.WebDav;

/// <summary>每次读取独立跟踪下载版本；播放窗口并发校验时共用同一个快照。</summary>
internal sealed class RemoteResourceVersion(WebDavEntry entry)
{
    private readonly object _gate = new();
    private bool _initialized, _redirected;
    private string? _etag;
    private DateTimeOffset? _modified;

    // 强 ETag 仅在同一资源内可比较。版本不落盘签名查询串，换源时由配置版本隔离旧文件。
    internal static string? ProbeMediaVersion(WebDavEntry file, WebDavResponse response, int configurationRevision)
    {
        if (!file.IsPluginFile || file.Modified is not { } listed || response.IsRedirected ||
            response.Message.Headers.ETag is not { IsWeak: false, Tag: var tag } || tag.Length < 2 || tag[0] != '"' ||
            response.Message.RequestMessage?.RequestUri is not { IsAbsoluteUri: true } uri)
            return null;
        var modified = response.Message.Content.Headers.LastModified;
        if (modified.HasValue && modified.Value.ToUnixTimeSeconds() != listed.ToUnixTimeSeconds())
            return null;
        var identity = uri.GetLeftPart(UriPartial.Path) + "\n" + tag;
        return string.Concat(WebDavEntry.MediaVersionPrefix, configurationRevision.ToString("X8"),
            Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(identity))));
    }

    /// <returns>能否用已校验的版本持久化当前窗口。</returns>
    public bool Validate(WebDavResponse response)
    {
        string? etag = response.Message.Headers.ETag?.ToString();
        var modified = response.Message.Content.Headers.LastModified;
        bool sourceIsStrong = entry.ETag.Length != 0 && !entry.ETag.StartsWith("W/", StringComparison.Ordinal);
        bool sameStrongTag;
        if (entry.HasMediaVersion)
        {
            int prefixLength = WebDavEntry.MediaVersionPrefix.Length;
            if (entry.ETag.Length != prefixLength + 8 + 64 ||
                !int.TryParse(entry.ETag.AsSpan(prefixLength, 8), System.Globalization.NumberStyles.HexNumber, null, out int revision) ||
                ProbeMediaVersion(entry, response, revision) != entry.ETag)
                throw new WebDavException("ResourceChanged");
            sameStrongTag = true;
        }
        else sameStrongTag = sourceIsStrong && MatchesStrongTag(entry.ETag.AsSpan(), etag.AsSpan());
        if (!response.IsRedirected && sourceIsStrong && etag is not null && !sameStrongTag)
            throw new WebDavException("ResourceChanged");
        lock (_gate)
        {
            if (_initialized && (_redirected != response.IsRedirected || _etag != etag || _modified != modified))
                throw new WebDavException("ResourceChanged");
            _initialized = true;
            _redirected = response.IsRedirected;
            _etag = etag;
            _modified = modified;
        }
        // DAV/直链版本不同或下载缺少版本时只使用内存窗口；相同强版本保留原有持久缓存能力。
        return sameStrongTag;
    }

    private static bool MatchesStrongTag(ReadOnlySpan<char> entryTag, ReadOnlySpan<char> responseTag)
    {
        if (responseTag.Length < 2 || responseTag[0] != '"' || responseTag[^1] != '"') return false;
        // 某些 DAV 服务在 getetag 省略引号。比较时兼容，已有缓存键继续使用原始值。
        if (entryTag.SequenceEqual(responseTag)) return true;
        if (!entryTag.SequenceEqual(responseTag[1..^1]) || entryTag.SequenceEqual("*")) return false;
        foreach (char character in entryTag)
            if (character is < '!' or '"' or '\x7f' or > '\xff') return false;
        return true;
    }
}
