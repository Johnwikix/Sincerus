using SQLite;
using System;
using System.Security.Cryptography;
using System.Text;

namespace WinUIMusicPlayer.Model;

public enum RemoteSourceKind { WebDav = 0, Jellyfin = 1, Navidrome = 2, FeiNiu = 3, Plugin = 100 }

public static class BuiltInSourceProviderIds
{
    public const string BuiltInPrefix = "builtin:";
    public const string WebDav = "builtin:webdav";
    public const string Jellyfin = "builtin:jellyfin";
    public const string Navidrome = "builtin:navidrome";
    public const string FeiNiu = "builtin:feiniu";

    public static bool IsBuiltIn(string? providerId) =>
        !string.IsNullOrWhiteSpace(providerId) &&
        providerId.Trim().StartsWith(BuiltInPrefix, StringComparison.OrdinalIgnoreCase);

    public static string FromKind(RemoteSourceKind kind) => kind switch
    {
        RemoteSourceKind.WebDav => WebDav,
        RemoteSourceKind.Jellyfin => Jellyfin,
        RemoteSourceKind.Navidrome => Navidrome,
        RemoteSourceKind.FeiNiu => FeiNiu,
        _ => ""
    };

    public static RemoteSourceKind ToKind(string? providerId) => (providerId ?? "").Trim().ToLowerInvariant() switch
    {
        WebDav => RemoteSourceKind.WebDav,
        Jellyfin => RemoteSourceKind.Jellyfin,
        Navidrome => RemoteSourceKind.Navidrome,
        FeiNiu => RemoteSourceKind.FeiNiu,
        "" => RemoteSourceKind.WebDav,
        _ => RemoteSourceKind.Plugin
    };
}

/// <summary>远程来源的持久配置。密码与插件密文单独保存在 Windows 凭据库。</summary>
public sealed class WebDavSource
{
    [PrimaryKey, AutoIncrement] public int Id { get; set; }
    public string Name { get; set; } = "";
    public string BaseUri { get; set; } = "";
    public string UserName { get; set; } = "";
    public string CredentialKey { get; set; } = Guid.NewGuid().ToString("N");
    public string TrustedCertificateOrigin { get; set; } = "";
    public string TrustedCertificateSha256 { get; set; } = "";
    public string Roots { get; set; } = "";
    public bool Enabled { get; set; } = true;
    public bool ScanOnStartup { get; set; }
    public bool ReadMetadata { get; set; } = true;
    public DateTime LastScanUtc { get; set; }
    public RemoteSourceKind Kind { get; set; }
    public int ConfigurationRevision { get; set; }
    public string ProviderId { get; set; } = "";
    public string ProviderConfigJson { get; set; } = "";
    public string ApprovedPermissionsHash { get; set; } = "";

    // One edit confirmation, bound to the revision shown in the connection dialog.
    [Ignore, System.Text.Json.Serialization.JsonIgnore]
    internal int? ConfirmedOnlineAccountRevision { get; set; }
    /// <summary>在线发现源是否在首页展示精选/电台货架。</summary>
    public bool ShowInHome { get; set; } = true;
    /// <summary>在线发现源是否参与全局联邦搜索。</summary>
    public bool IncludeInGlobalSearch { get; set; } = true;
    /// <summary>直链解析器回退优先级（数值越小越优先）。</summary>
    public int ResolverPriority { get; set; }

    [Ignore, System.Text.Json.Serialization.JsonIgnore]
    public string EffectiveProviderId => string.IsNullOrWhiteSpace(ProviderId)
        ? BuiltInSourceProviderIds.FromKind(Kind)
        : ProviderId.Trim();

    [Ignore, System.Text.Json.Serialization.JsonIgnore]
    public bool IsPlugin => Kind == RemoteSourceKind.Plugin ||
        (!string.IsNullOrWhiteSpace(ProviderId) && !BuiltInSourceProviderIds.IsBuiltIn(ProviderId));

    // Portable identity for an authenticated DAV catalog; neither the URI nor the login is exported.
    internal static string? GetDavCatalogNamespace(string address, string login)
    {
        if (string.IsNullOrWhiteSpace(login) || !Uri.TryCreate(address, UriKind.Absolute, out var uri) ||
            uri.Scheme is not ("http" or "https") || uri.UserInfo.Length != 0 || uri.Query.Length != 0 || uri.Fragment.Length != 0)
            return null;
        string endpoint = uri.GetLeftPart(UriPartial.Path).TrimEnd('/');
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"0\n{endpoint}\n{login}"))).ToLowerInvariant();
    }
}

/// <summary>稳定的远程文件映射。Href 保存 DAV 路径或协议的曲目 ID。</summary>
public sealed class RemoteTrack
{
    [PrimaryKey] public int MusicId { get; set; }
    [Indexed] public int SourceId { get; set; }
    private string? _locatorHrefHash;
    public string Href
    {
        get;
        set
        {
            if (field != value) _locatorHrefHash = null;
            field = value;
        }
    } = "";

    [System.Text.Json.Serialization.JsonIgnore]
    public string? LocatorHrefHash
    {
        get => _locatorHrefHash ??= string.IsNullOrWhiteSpace(Href) ? null
            : Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Href))).ToLowerInvariant();
        set => _locatorHrefHash = value;
    }
    public string ParentHref { get; set; } = "";
    public long Length { get; set; } = -1;
    public string ETag { get; set; } = "";
    public string Modified { get; set; } = "";
    public string MetadataState { get; set; } = "Pending";
    public string SeenRun { get; set; } = "";
    public bool Missing { get; set; }
    public string ResourcePath { get; set; } = "";
    public string Extension { get; set; } = "";
    public string CoverId { get; set; } = "";
}

/// <summary>保留原表结构。第 1 行控制播放缓存，第 2 行控制整个缓存目录的容量。</summary>
public sealed class WebDavCacheSettings
{
    [PrimaryKey] public int Id { get; set; } = 1;
    public bool Enabled { get; set; }
    public int LimitGiB { get; set; } = 10;
    [Ignore] public bool DiskLimitEnabled { get; set; }
}
