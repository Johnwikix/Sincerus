#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using WinUIMusicPlayer.Model;

namespace WinUIMusicPlayer.Services.RemoteSources;

public enum SourceCatalogMode
{
    Catalog = 0,
    Tree = 1,
    OnDemand = 2,
    Resolver = 3
}

public enum MusicSourceProviderStatus
{
    Ready = 0,
    ManifestInvalid = 1,
    UnsupportedHostVersion = 2,
    DuplicateId = 3,
    Quarantined = 4,
    DeferredFeature = 5
}

public enum SourceConfigFieldType
{
    Url = 0,
    Text = 1,
    Secret = 2,
    Toggle = 3,
    Choice = 4,
    Number = 5
}

public enum SourcePluginHealthState
{
    Ready = 0,
    PluginMissing = 1,
    PluginInvalid = 2,
    PluginQuarantined = 3,
    PendingPermissionReview = 4,
    DeferredFeature = 5
}

public sealed record SourceConfigVisibilityRule(
    string Field,
    string? EqualsValue = null,
    IReadOnlyList<string>? InValues = null)
{
    public bool IsSatisfied(IReadOnlyDictionary<string, string> values)
    {
        string current = values.TryGetValue(Field, out var value) ? value ?? "" : "";
        if (EqualsValue is not null)
            return string.Equals(current, EqualsValue, StringComparison.OrdinalIgnoreCase);
        if (InValues is { Count: > 0 })
        {
            for (int i = 0; i < InValues.Count; i++)
                if (string.Equals(current, InValues[i], StringComparison.OrdinalIgnoreCase))
                    return true;
            return false;
        }
        return true;
    }
}

public sealed record SourceConfigChoiceOption(
    string Value,
    IReadOnlyDictionary<string, string> LocalizedLabels)
{
    public string ResolveLabel(string? culture) => MusicSourceLocalization.Resolve(LocalizedLabels, culture, Value);
}

public sealed record SourceConfigFieldDefinition(
    string Key,
    SourceConfigFieldType Type,
    IReadOnlyDictionary<string, string> LocalizedLabels,
    bool Required = false,
    bool ImmutableAfterCreate = false,
    string? Placeholder = null,
    string? DefaultValue = null,
    double? Min = null,
    double? Max = null,
    double? Step = null,
    IReadOnlyList<SourceConfigChoiceOption>? Options = null,
    SourceConfigVisibilityRule? VisibleWhen = null)
{
    public string ResolveLabel(string? culture) => MusicSourceLocalization.Resolve(LocalizedLabels, culture, Key);
}

// Implemented by the plugin host. Neither the grant nor the login challenge goes to script.
internal interface ISourceAccount
{
    string IdentityField { get; }
    string Origin { get; }
    string Approval { get; }
    string Slot { get; }
    bool CanAddToPlaylist { get; }
    System.Threading.Tasks.Task<SourceAccountGrant> SignInAsync(string expectedIdentity,
        Action<string?, bool> display, System.Threading.CancellationToken cancellation);
}

internal sealed class SourceAccountGrant(string identity, string value)
{
    internal string Identity { get; } = identity;
    internal string Value { get; } = value;
}

public sealed record MusicSourcePermissions(
    bool UsesUserBaseUri,
    bool AllowPrivateNetwork,
    IReadOnlyList<string> Hosts,
    bool AllowCrossOriginMediaRedirects,
    IReadOnlyList<string> AllowedMediaHeaders)
{
    internal ISourceAccount? Account { get; init; }

    public static MusicSourcePermissions UserServerDefault { get; } = new(
        UsesUserBaseUri: true,
        AllowPrivateNetwork: true,
        Hosts: [],
        AllowCrossOriginMediaRedirects: false,
        AllowedMediaHeaders: []);

    internal string ComputePermissionsHash(RemoteSyncCapabilities? sync)
    {
        var sb = new StringBuilder(256);
        sb.Append("v1|baseUri=").Append(UsesUserBaseUri ? '1' : '0')
          .Append("|private=").Append(AllowPrivateNetwork ? '1' : '0')
          .Append("|xredir=").Append(AllowCrossOriginMediaRedirects ? '1' : '0')
          .Append("|hosts=");
        foreach (string host in Hosts.Select(static h => h.Trim().ToLowerInvariant()).Where(static h => h.Length > 0).Distinct(StringComparer.Ordinal).OrderBy(static h => h, StringComparer.Ordinal))
            sb.Append(host).Append(',');
        sb.Append("|hdrs=");
        foreach (string header in AllowedMediaHeaders.Select(static h => h.Trim().ToLowerInvariant()).Where(static h => h.Length > 0).Distinct(StringComparer.Ordinal).OrderBy(static h => h, StringComparer.Ordinal))
            sb.Append(header).Append(',');
        if (Account is { } account) sb.Append("|account=").Append(account.Approval);
        sb.Append("|sync=").Append(sync is not null ? '1' : '0');
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString())));
    }
}

public sealed record OnDemandCapabilities(
    bool SearchTracks = false,
    bool SearchAlbums = false,
    bool SearchArtists = false,
    bool SearchPlaylists = false,
    bool Browse = false,
    bool LiveStreams = false,
    bool UrlResolver = false,
    IReadOnlyList<string>? Qualities = null,
    bool Suggest = false)
{
    public bool SearchRadio { get; init; } = true;
    public bool Download { get; init; }
    internal bool HasTrackExport { get; init; }
    internal bool HasCollectionExport { get; init; }
    internal bool NativePlaylistPicker { get; init; }
    public static OnDemandCapabilities None { get; } = new();
    public bool HasAny => SearchTracks || SearchAlbums || SearchArtists || SearchPlaylists || Browse || LiveStreams || UrlResolver;
    public bool HasSearch => SearchTracks || SearchAlbums || SearchArtists || SearchPlaylists;
    public IReadOnlyList<string> EffectiveQualities => Qualities ?? [];
}

public sealed record MusicSourceProviderCapabilities(
    bool CertificatePinning = false,
    bool Covers = false,
    bool CoverFallbackToOnlineMatch = false,
    bool PerTrackCoverKey = false,
    bool Lyrics = false,
    bool SidecarLyrics = false,
    bool RangeMetadataProbe = false,
    bool DeltaScan = false,
    OnDemandCapabilities? OnDemand = null,
    bool SupportsSyncFavorites = false,
    bool SupportsSyncPlaylists = false,
    bool SupportsSyncPlayback = false,
    bool SupportsSyncPlayHistory = false,
    bool Download = false)
{
    public OnDemandCapabilities EffectiveOnDemand => OnDemand ?? OnDemandCapabilities.None;
    public bool HasAnySync => SupportsSyncFavorites || SupportsSyncPlaylists || SupportsSyncPlayback;
    internal RemoteSyncCapabilities? SyncDescriptor { get; init; }
}

public interface IDiscoverLayout { }

public sealed record MusicSourceProviderDescriptor(
    string Id,
    bool IsBuiltIn,
    MusicSourceProviderStatus Status,
    string Version,
    string Author,
    string IconGlyph,
    SourceCatalogMode CatalogMode,
    IReadOnlyDictionary<string, string> LocalizedNames,
    IReadOnlyDictionary<string, string> LocalizedDescriptions,
    MusicSourcePermissions Permissions,
    MusicSourceProviderCapabilities Capabilities,
    IReadOnlyList<SourceConfigFieldDefinition> ConfigFields,
    string? PluginDirectory = null,
    string? ContentHash = null,
    string? ErrorMessage = null)
{
    public int SchemaVersion { get; init; }
    public string? SourcesRootDirectory { get; init; }
    public string? ExecutionHash { get; init; }
    public IDiscoverLayout? Layout { get; init; }
    internal long ActivationGeneration { get; init; }
    public string PermissionsHash => Permissions.ComputePermissionsHash(Capabilities.SyncDescriptor);
    internal bool AcceptsApproval(string? approved) => !string.IsNullOrWhiteSpace(approved) &&
        string.Equals(approved, PermissionsHash, StringComparison.OrdinalIgnoreCase);
    public string ResolveLocalizedName(string? culture) => MusicSourceLocalization.Resolve(LocalizedNames, culture, Id);
    public string ResolveLocalizedDescription(string? culture) => MusicSourceLocalization.Resolve(LocalizedDescriptions, culture, "");
}

public sealed record RemoteTreeEntry(
    string Id,
    string Path,
    string Name,
    bool IsDirectory,
    long Length,
    string ETag,
    DateTimeOffset? Modified,
    string CoverHint = "");

public sealed record DownloadTrackTags(
    string Title = "",
    string Artist = "",
    string Album = "",
    string AlbumArtist = "",
    string Genre = "",
    int TrackNumber = 0,
    int DiscNumber = 0,
    int Year = 0,
    string CoverId = "",
    string Lyrics = "")
{
    public bool IsEmpty =>
        string.IsNullOrWhiteSpace(Title) &&
        string.IsNullOrWhiteSpace(Artist) &&
        string.IsNullOrWhiteSpace(Album) &&
        string.IsNullOrWhiteSpace(AlbumArtist) &&
        string.IsNullOrWhiteSpace(Genre) &&
        TrackNumber <= 0 &&
        DiscNumber <= 0 &&
        Year <= 0 &&
        string.IsNullOrWhiteSpace(CoverId) &&
        string.IsNullOrWhiteSpace(Lyrics);

    public DownloadTrackTags MergeWith(DownloadTrackTags? higher)
    {
        if (higher is null || higher.IsEmpty) return this;
        return new(
            Title: Prefer(higher.Title, Title),
            Artist: Prefer(higher.Artist, Artist),
            Album: Prefer(higher.Album, Album),
            AlbumArtist: Prefer(higher.AlbumArtist, AlbumArtist),
            Genre: Prefer(higher.Genre, Genre),
            TrackNumber: higher.TrackNumber > 0 ? higher.TrackNumber : TrackNumber,
            DiscNumber: higher.DiscNumber > 0 ? higher.DiscNumber : DiscNumber,
            Year: higher.Year > 0 ? higher.Year : Year,
            CoverId: Prefer(higher.CoverId, CoverId),
            Lyrics: Prefer(higher.Lyrics, Lyrics));
    }

    private static string Prefer(string primary, string fallback) =>
        string.IsNullOrWhiteSpace(primary) ? fallback : primary;
}

public sealed record ResolvedMediaStream(
    Uri Url,
    string Method,
    IReadOnlyDictionary<string, string> Headers,
    bool CanSeek,
    long Length,
    string ETag,
    DateTimeOffset? Modified,
    string Extension,
    DateTimeOffset? ExpiresAtUtc,
    bool FollowRedirects,
    bool IsLiveStream = false,
    string Quality = "",
    bool IsHls = false)
{
    public DownloadTrackTags? DownloadTags { get; init; }

    internal static bool IsHlsMime(string? value) =>
        value?.Split(';', 2)[0].Trim().ToLowerInvariant() is "application/vnd.apple.mpegurl" or
            "application/x-mpegurl" or "audio/mpegurl" or "audio/x-mpegurl" or "application/mpegurl";
}

/// <summary>统一播放解析目标；已入库曲目与二期 ondemand 临时/电台流共用此结构。</summary>
public sealed record RemotePlaybackTarget(
    int SourceId,
    string ProviderId,
    string TrackHref,
    string ResourceIdentity,
    string Extension,
    long Length,
    string ETag,
    DateTimeOffset? Modified,
    bool IsEphemeral = false,
    bool IsLiveStream = false,
    string PreferredQuality = "",
    string ExtraMetaJson = "",
    string Title = "",
    string Artist = "",
    string Album = "",
    double DurationMs = 0,
    bool CanSeek = true);

/// <summary>二期 ondemand 在线搜索/电台/浏览统一条目模型。</summary>
public sealed record OnDemandItem(
    string Id,
    string Kind,
    string Title,
    string Subtitle,
    string CoverId,
    bool IsPlayable,
    bool IsLiveStream = false,
    string Artist = "",
    string Album = "",
    string AlbumId = "",
    double DurationMs = 0,
    IReadOnlyList<string>? Qualities = null,
    IReadOnlyList<string>? Badges = null,
    IReadOnlyList<string>? Tags = null,
    int BitRate = 0,
    string Codec = "",
    string HomepageUrl = "",
    string ExtraMetaJson = "",
    int TrackCount = 0)
{
    public IReadOnlyDictionary<string, string>? ArtistLinks { get; init; }
    public CollectionDetails? Details { get; init; }
    public string? Isrc { get; init; }
    public string AlbumArtist { get; init; } = "";
    public string Genre { get; init; } = "";
    public int TrackNumber { get; init; }
    public int DiscNumber { get; init; }
    public int Year { get; init; }
}

public sealed record CollectionDetails(string Facts, string Description, string ArtistId, string ArtistName,
    string AlbumsNode, string VideosNode, string SimilarNode);

/// <summary>发现页与首页浏览货架分区。</summary>
public sealed record OnDemandBrowseSection(
    string Id,
    string Title,
    string Style,
    IReadOnlyList<OnDemandItem> Items,
    string? MoreNodeId = null);

public sealed record OnDemandPage(
    IReadOnlyList<OnDemandItem> Items,
    string? NextCursor = null,
    string? Title = null,
    IReadOnlyList<OnDemandBrowseSection>? Sections = null,
    int? TotalHint = null);

public sealed record OnDemandCollectionResult(
    OnDemandItem Meta,
    IReadOnlyList<OnDemandItem> Tracks,
    string? NextCursor = null);

/// <summary>按元数据解析音频直链的查询参数（供独立 resolver 插件与库外延伸发现共用）。</summary>
public sealed record OnlineStreamMetadataQuery(
    string Title,
    string Artist,
    string Album = "",
    double DurationMs = 0,
    string? PreferredQuality = null,
    string? PlatformHint = null,
    string? ExternalIdHint = null,
    string? IsrcHint = null);

public sealed record SourceConnectionContext(
    WebDavSource Source,
    IReadOnlyDictionary<string, string> Config,
    IReadOnlyDictionary<string, string> Secrets,
    string DeviceId,
    string Locale)
{
    // Only a saved, live authentication session can lend an engine to another invocation.
    internal SourceAccountGrant? AccountGrant { get; init; }
    internal bool IsDraft { get; init; }
    internal System.Threading.CancellationToken Retirement { get; init; }
}

public static class MusicSourceLocalization
{
    public static string Resolve(IReadOnlyDictionary<string, string>? map, string? culture, string fallback)
    {
        if (map is null || map.Count == 0) return fallback;
        if (!string.IsNullOrWhiteSpace(culture))
        {
            string normalized = culture.Trim();
            if (map.TryGetValue(normalized, out var exact) && !string.IsNullOrWhiteSpace(exact))
                return exact;
            int dash = normalized.IndexOf('-');
            if (dash > 0 && map.TryGetValue(normalized[..dash], out var lang) && !string.IsNullOrWhiteSpace(lang))
                return lang;
        }
        if (map.TryGetValue("default", out var def) && !string.IsNullOrWhiteSpace(def))
            return def;
        if (map.TryGetValue("en", out var en) && !string.IsNullOrWhiteSpace(en))
            return en;
        foreach (var value in map.Values)
            if (!string.IsNullOrWhiteSpace(value)) return value;
        return fallback;
    }
}

internal static class OnlineAccountPolicy
{
    // Plugins must mark provider-specific identity fields immutableAfterCreate. For older
    // manifests reserve explicit account identifiers; arbitrary preferences are not identities.
    private static readonly HashSet<string> AccountFields = new(StringComparer.OrdinalIgnoreCase)
        { "username", "userId", "account", "accountId", "login" };

    internal static IReadOnlyDictionary<string, string> ContextSecrets(MusicSourceProviderDescriptor descriptor,
        IReadOnlyDictionary<string, string>? supplied, Func<IReadOnlyDictionary<string, string>> read)
    {
        if (descriptor.CatalogMode != SourceCatalogMode.OnDemand)
        {
            var secrets = supplied ?? read();
            // A source can change catalog mode after an update. Keep host-only
            // credentials out of legacy script contexts as well.
            if (!secrets.Keys.Any(k => k.StartsWith("@account:", StringComparison.Ordinal))) return secrets;
            return secrets.Where(p => !p.Key.StartsWith("@account:", StringComparison.Ordinal))
                .ToDictionary(p => p.Key, p => p.Value, StringComparer.Ordinal);
        }

        // An upgraded plugin can drop or rename a credential. Do not expose the previous slot
        // under its former name. Public, fieldless sources do not need a vault lookup at all.
        var declared = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var field in descriptor.ConfigFields)
        {
            if (field.Type != SourceConfigFieldType.Secret) continue;
            supplied ??= read();
            if (supplied.TryGetValue(field.Key, out string? value)) declared.Add(field.Key, value);
        }
        return declared;
    }

    internal static bool Changed(WebDavSource previous, WebDavSource next, MusicSourceProviderDescriptor descriptor)
    {
        if (previous.BaseUri != next.BaseUri || previous.UserName != next.UserName) return true;
        if (previous.ProviderConfigJson == next.ProviderConfigJson) return false;
        var before = SourceConfigJson.ParseStringMap(previous.ProviderConfigJson);
        var after = SourceConfigJson.ParseStringMap(next.ProviderConfigJson);
        foreach (string key in before.Keys)
            if (AccountFields.Contains(key) && !after.ContainsKey(key) && !string.IsNullOrEmpty(before[key])) return true;
        foreach (var field in descriptor.ConfigFields)
        {
            if (field.Type == SourceConfigFieldType.Secret ||
                (!field.ImmutableAfterCreate && !AccountFields.Contains(field.Key) && field.Key != descriptor.Permissions.Account?.IdentityField)) continue;
            if ((before.GetValueOrDefault(field.Key) ?? "") != (after.GetValueOrDefault(field.Key) ?? "")) return true;
        }
        return false;
    }
}

public static class SourceConfigJson
{
    public const int MaxConfigJsonBytes = 64 * 1024;

    public static Dictionary<string, string> ParseStringMap(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return new Dictionary<string, string>(StringComparer.Ordinal);
        try
        {
            var raw = JsonSerializer.Deserialize(json, SourceConfigJsonContext.Default.DictionaryStringString);
            return raw is null
                ? new Dictionary<string, string>(StringComparer.Ordinal)
                : new Dictionary<string, string>(raw, StringComparer.Ordinal);
        }
        catch (JsonException)
        {
            return new Dictionary<string, string>(StringComparer.Ordinal);
        }
    }

    public static string SerializeStringMap(IReadOnlyDictionary<string, string>? values)
    {
        if (values is null || values.Count == 0) return "{}";
        var copy = new Dictionary<string, string>(values.Count, StringComparer.Ordinal);
        foreach (var pair in values)
        {
            if (!string.IsNullOrWhiteSpace(pair.Key))
                copy[pair.Key] = pair.Value ?? "";
        }
        string json = JsonSerializer.Serialize(copy, SourceConfigJsonContext.Default.DictionaryStringString);
        if (Encoding.UTF8.GetByteCount(json) > MaxConfigJsonBytes)
            throw new InvalidOperationException("Provider configuration exceeds size limit.");
        return json;
    }
}

[JsonSourceGenerationOptions(WriteIndented = false, PropertyNameCaseInsensitive = false)]
[JsonSerializable(typeof(Dictionary<string, string>))]
internal partial class SourceConfigJsonContext : JsonSerializerContext;
