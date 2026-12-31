using System.Globalization;
using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.Services.RemoteSources;

namespace WinUIMusicPlayer.Utils;

/// <summary>将固定传输错误映射到独立资源键，避免显示内部异常或原始键名。</summary>
public static class WebDavText
{
    public static string SourceName(RemoteSourceKind kind) => SourceName(kind, null);

    public static string SourceName(WebDavSource source) => SourceName(source.Kind, source.EffectiveProviderId);

    public static string SourceName(RemoteSourceKind kind, string? providerId)
    {
        if (kind == RemoteSourceKind.Plugin)
        {
            if (MusicSourceProviderRegistry.Default.TryGetDescriptor(providerId) is { } descriptor)
                return descriptor.ResolveLocalizedName(AppData.SystemLanguage ?? CultureInfo.CurrentUICulture.Name);
            return string.IsNullOrWhiteSpace(providerId) ? ToolUtils.GetString("SourcePluginDefaultName") : providerId;
        }
        return kind switch
        {
            RemoteSourceKind.Jellyfin => "Jellyfin",
            RemoteSourceKind.Navidrome => "Navidrome",
            RemoteSourceKind.FeiNiu => ToolUtils.GetString("MusicSourcesFeiNiu"),
            _ => "WebDAV"
        };
    }

    public static string Error(string code) => ToolUtils.GetString(code switch
    {
        "AuthenticationRequired" or "AuthenticationFailed" => "WebDavAuthenticationError",
        "CertificateUntrusted" => "WebDavCertificateUntrusted",
        "CertificateChanged" => "WebDavCertificateChanged",
        "TlsConnectionFailed" => "WebDavTlsError",
        "InvalidAddress" or "InvalidResource" or "InvalidRedirect" => "WebDavAddressError",
        "NameRequired" => "MusicSourcesNameRequired",
        "NameExists" => "WebDavNameError",
        "ResourceMissing" or "SourceUnavailable" => "WebDavMissingError",
        "ResourceChanged" => "WebDavChangedError",
        "RangeNotSupported" => "WebDavRangeError",
        "Cancelled" => "WebDavCancelled",
        "OnlineAccountChanged" => "SourcePluginNewAccountRequired",
        "OnlineAccountUnconfirmed" => "SourcePluginSameAccount",
        "PluginMissing" => "SourcePluginErrorMissing",
        "PluginInvalid" => "SourcePluginErrorInvalid",
        "PluginQuarantined" => "SourcePluginErrorQuarantined",
        "PluginPermissionChanged" => "SourcePluginErrorPermissionChanged",
        "PluginFeatureDeferred" => "SourcePluginErrorFeatureDeferred",
        "PluginTimeout" => "SourcePluginErrorTimeout",
        "PluginMemoryLimit" => "SourcePluginErrorMemoryLimit",
        "TrackUnavailable" => "OnlineTrackUnavailable",
        "PlaybackRequestFailed" => "OnlinePlaybackRequestFailed",
        "PluginHostBlocked" => "SourcePluginErrorHostBlocked",
        _ => "WebDavErrorConnectionFailed"
    });
}
