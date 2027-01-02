#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.Services.RemoteSources;

namespace WinUIMusicPlayer.Services.SourcePlugins;

public sealed class SourcePluginManifest
{
    [JsonPropertyName("schemaVersion")]
    public int SchemaVersion { get; set; }

    [JsonPropertyName("id")]
    public string? Id { get; set; }

    [JsonPropertyName("version")]
    public string? Version { get; set; }

    [JsonPropertyName("minHostVersion")]
    public string? MinHostVersion { get; set; }

    [JsonPropertyName("name")]
    public Dictionary<string, string>? Name { get; set; }

    [JsonPropertyName("description")]
    public Dictionary<string, string>? Description { get; set; }

    [JsonPropertyName("author")]
    public string? Author { get; set; }

    [JsonPropertyName("license")]
    public string? License { get; set; }

    [JsonPropertyName("homepage")]
    public string? Homepage { get; set; }

    [JsonPropertyName("iconGlyph")]
    public string? IconGlyph { get; set; }

    [JsonPropertyName("entry")]
    public string? Entry { get; set; }

    [JsonPropertyName("catalogMode")]
    public string? CatalogMode { get; set; }

    [JsonPropertyName("permissions")]
    public SourcePluginPermissionsManifest? Permissions { get; set; }

    [JsonPropertyName("capabilities")]
    public SourcePluginCapabilitiesManifest? Capabilities { get; set; }

    [JsonPropertyName("coverAssets")]
    public Dictionary<string, string>? CoverAssets { get; set; }

    [JsonPropertyName("account")]
    public System.Text.Json.JsonElement? Account { get; set; }

    [JsonPropertyName("configFields")]
    public List<SourcePluginConfigFieldManifest>? ConfigFields { get; set; }
}

public sealed class SourcePluginPermissionsManifest
{
    [JsonPropertyName("usesUserBaseUri")]
    public bool UsesUserBaseUri { get; set; } = true;

    [JsonPropertyName("allowPrivateNetwork")]
    public bool AllowPrivateNetwork { get; set; }

    [JsonPropertyName("hosts")]
    public List<string>? Hosts { get; set; }

    [JsonPropertyName("allowCrossOriginMediaRedirects")]
    public bool AllowCrossOriginMediaRedirects { get; set; }

    [JsonPropertyName("allowedMediaHeaders")]
    public List<string>? AllowedMediaHeaders { get; set; }
}

public sealed class SourcePluginCapabilitiesManifest
{
    [JsonPropertyName("download")]
    public bool Download { get; set; }

    [JsonPropertyName("certificatePinning")]
    public bool CertificatePinning { get; set; }

    [JsonPropertyName("covers")]
    public bool Covers { get; set; }

    [JsonPropertyName("coverFallbackToOnlineMatch")]
    public bool CoverFallbackToOnlineMatch { get; set; }

    [JsonPropertyName("perTrackCoverKey")]
    public bool PerTrackCoverKey { get; set; }

    [JsonPropertyName("lyrics")]
    public bool Lyrics { get; set; }

    [JsonPropertyName("sidecarLyrics")]
    public bool SidecarLyrics { get; set; }

    [JsonPropertyName("rangeMetadataProbe")]
    public bool RangeMetadataProbe { get; set; }

    [JsonPropertyName("deltaScan")]
    public bool DeltaScan { get; set; }

    [JsonPropertyName("onDemand")]
    public SourcePluginOnDemandManifest? OnDemand { get; set; }

    [JsonPropertyName("sync")]
    public SourcePluginSyncManifest? Sync { get; set; }
}

public sealed class SourcePluginOnDemandManifest
{
    [JsonPropertyName("nativePlaylistPicker")]
    public bool NativePlaylistPicker { get; set; }

    [JsonPropertyName("suggest")]
    public bool Suggest { get; set; }

    [JsonPropertyName("searchTracks")]
    public bool SearchTracks { get; set; }

    [JsonPropertyName("searchAlbums")]
    public bool SearchAlbums { get; set; }

    [JsonPropertyName("searchArtists")]
    public bool SearchArtists { get; set; }

    [JsonPropertyName("searchPlaylists")]
    public bool SearchPlaylists { get; set; }

    [JsonPropertyName("browse")]
    public bool Browse { get; set; }

    [JsonPropertyName("liveStreams")]
    public bool LiveStreams { get; set; }

    [JsonPropertyName("urlResolver")]
    public bool UrlResolver { get; set; }

    [JsonPropertyName("qualities")]
    public List<string>? Qualities { get; set; }
}

public sealed class SourcePluginSyncManifest
{
    [JsonPropertyName("favorites")]
    public bool Favorites { get; set; }

    [JsonPropertyName("playlists")]
    public bool Playlists { get; set; }

    [JsonPropertyName("playback")]
    public bool Playback { get; set; }

    [JsonPropertyName("playHistory")]
    public bool PlayHistory { get; set; }
}

public sealed class SourcePluginVisibilityRuleManifest
{
    [JsonPropertyName("field")]
    public string? Field { get; set; }

    [JsonPropertyName("equals")]
    public string? EqualsValue { get; set; }

    [JsonPropertyName("in")]
    public List<string>? InValues { get; set; }
}

public sealed class SourcePluginChoiceOptionManifest
{
    [JsonPropertyName("value")]
    public string? Value { get; set; }

    [JsonPropertyName("label")]
    public Dictionary<string, string>? Label { get; set; }
}

public sealed class SourcePluginConfigFieldManifest
{
    [JsonPropertyName("key")]
    public string? Key { get; set; }

    [JsonPropertyName("type")]
    public string? Type { get; set; }

    [JsonPropertyName("label")]
    public Dictionary<string, string>? Label { get; set; }

    [JsonPropertyName("required")]
    public bool Required { get; set; }

    [JsonPropertyName("immutableAfterCreate")]
    public bool ImmutableAfterCreate { get; set; }

    [JsonPropertyName("placeholder")]
    public string? Placeholder { get; set; }

    [JsonPropertyName("default")]
    public string? DefaultValue { get; set; }

    [JsonPropertyName("min")]
    public double? Min { get; set; }

    [JsonPropertyName("max")]
    public double? Max { get; set; }

    [JsonPropertyName("step")]
    public double? Step { get; set; }

    [JsonPropertyName("options")]
    public List<SourcePluginChoiceOptionManifest>? Options { get; set; }

    [JsonPropertyName("visibleWhen")]
    public SourcePluginVisibilityRuleManifest? VisibleWhen { get; set; }
}

public sealed class SourcePluginActiveProbeRecord
{
    [JsonPropertyName("pluginId")]
    public string PluginId { get; set; } = string.Empty;

    [JsonPropertyName("contentHash")]
    public string ContentHash { get; set; } = string.Empty;

    [JsonPropertyName("startedAtUtc")]
    public DateTimeOffset StartedAtUtc { get; set; }
}

public sealed class SourcePluginQuarantineEntry
{
    [JsonPropertyName("pluginId")]
    public string PluginId { get; set; } = string.Empty;

    [JsonPropertyName("contentHash")]
    public string ContentHash { get; set; } = string.Empty;

    [JsonPropertyName("reason")]
    public string Reason { get; set; } = string.Empty;

    [JsonPropertyName("quarantinedAtUtc")]
    public DateTimeOffset QuarantinedAtUtc { get; set; }
}

public sealed class SourcePluginQuarantineState
{
    [JsonPropertyName("entries")]
    public List<SourcePluginQuarantineEntry> Entries { get; set; } = [];
}

// --- Bridge JSON DTOs (100% reflection-free for PublishTrimmed=true) ---

internal sealed class PluginInvocationEnvelope
{
    [JsonPropertyName("session")]
    public PluginSessionDto? Session { get; set; }

    [JsonPropertyName("config")]
    public Dictionary<string, string>? Config { get; set; }

    [JsonPropertyName("baseUri")]
    public string? BaseUri { get; set; }

    [JsonPropertyName("deviceId")]
    public string? DeviceId { get; set; }

    [JsonPropertyName("locale")]
    public string? Locale { get; set; }

    [JsonPropertyName("secretKeys")]
    public List<string>? SecretKeys { get; set; }

    [JsonPropertyName("path")]
    public string? Path { get; set; }

    [JsonPropertyName("cursor")]
    public string? Cursor { get; set; }

    [JsonPropertyName("limit")]
    public int? Limit { get; set; }

    [JsonPropertyName("pageSize")]
    public int? PageSize { get; set; }

    [JsonPropertyName("trackId")]
    public string? TrackId { get; set; }

    [JsonPropertyName("coverId")]
    public string? CoverId { get; set; }

    [JsonPropertyName("reason")]
    public string? Reason { get; set; }

    [JsonPropertyName("query")]
    public string? Query { get; set; }

    [JsonPropertyName("kind")]
    public string? Kind { get; set; }

    [JsonPropertyName("nodeId")]
    public string? NodeId { get; set; }

    [JsonPropertyName("collectionId")]
    public string? CollectionId { get; set; }

    [JsonPropertyName("preferredQuality")]
    public string? PreferredQuality { get; set; }

    [JsonPropertyName("extraMeta")]
    public string? ExtraMeta { get; set; }

    [JsonPropertyName("resolverQuery")]
    public PluginResolverQueryDto? ResolverQuery { get; set; }
}

internal sealed class PluginResolverQueryDto
{
    [JsonPropertyName("title")]
    public string Title { get; set; } = string.Empty;

    [JsonPropertyName("artist")]
    public string Artist { get; set; } = string.Empty;

    [JsonPropertyName("album")]
    public string? Album { get; set; }

    [JsonPropertyName("durationMs")]
    public double DurationMs { get; set; }

    [JsonPropertyName("preferredQuality")]
    public string? PreferredQuality { get; set; }

    [JsonPropertyName("platformHint")]
    public string? PlatformHint { get; set; }

    [JsonPropertyName("externalIdHint")]
    public string? ExternalIdHint { get; set; }

    [JsonPropertyName("isrcHint")]
    public string? IsrcHint { get; set; }
}

internal sealed class PluginSessionDto
{
    [JsonPropertyName("accountId")]
    public string? AccountId { get; set; }

    [JsonPropertyName("token")]
    public string? Token { get; set; }

    [JsonPropertyName("expiresAt")]
    public string? ExpiresAt { get; set; }

    [JsonPropertyName("state")]
    public Dictionary<string, string>? State { get; set; }
}

internal sealed class PluginHttpRequestDto
{
    [JsonPropertyName("account")]
    public bool Account { get; set; }

    [JsonPropertyName("method")]
    public string? Method { get; set; }

    [JsonPropertyName("url")]
    public string? Url { get; set; }

    [JsonPropertyName("headers")]
    public Dictionary<string, string>? Headers { get; set; }

    [JsonPropertyName("body")]
    public string? Body { get; set; }

    [JsonPropertyName("contentType")]
    public string? ContentType { get; set; }

    [JsonPropertyName("timeoutMs")]
    public int? TimeoutMs { get; set; }

    [JsonPropertyName("followRedirects")]
    public bool? FollowRedirects { get; set; }
}

internal sealed class PluginHttpResponseDto
{
    [JsonPropertyName("status")]
    public int Status { get; set; }

    [JsonPropertyName("ok")]
    public bool Ok { get; set; }

    [JsonPropertyName("url")]
    public string Url { get; set; } = string.Empty;

    [JsonPropertyName("headers")]
    public Dictionary<string, string> Headers { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    [JsonPropertyName("text")]
    public string Text { get; set; } = string.Empty;
}

internal sealed class PluginTreeEntryDto
{
    [JsonPropertyName("id")]
    public string? Id { get; set; }

    [JsonPropertyName("path")]
    public string? Path { get; set; }

    [JsonPropertyName("name")]
    public string? Name { get; set; }

    [JsonRequired, JsonPropertyName("isDirectory")]
    public bool IsDirectory { get; set; }

    [JsonPropertyName("length")]
    public long Length { get; set; }

    [JsonPropertyName("etag")]
    public string? ETag { get; set; }

    [JsonPropertyName("modified")]
    public string? Modified { get; set; }

    [JsonPropertyName("coverHint")]
    public string? CoverHint { get; set; }
}

internal sealed class PluginTreePageDto
{
    [JsonPropertyName("entries")]
    public List<PluginTreeEntryDto>? Entries { get; set; }

    [JsonPropertyName("nextCursor")]
    public string? NextCursor { get; set; }
}

internal sealed class PluginCatalogTrackDto
{
    [JsonPropertyName("id")]
    public string? Id { get; set; }

    [JsonPropertyName("title")]
    public string? Title { get; set; }

    [JsonPropertyName("artist")]
    public string? Artist { get; set; }

    [JsonPropertyName("album")]
    public string? Album { get; set; }

    [JsonPropertyName("albumId")]
    public string? AlbumId { get; set; }

    [JsonPropertyName("albumArtist")]
    public string? AlbumArtist { get; set; }

    [JsonPropertyName("genre")]
    public string? Genre { get; set; }

    [JsonPropertyName("trackNumber")]
    public int TrackNumber { get; set; }

    [JsonPropertyName("discNumber")]
    public int DiscNumber { get; set; }

    [JsonPropertyName("year")]
    public int Year { get; set; }

    [JsonPropertyName("durationMs")]
    public double DurationMs { get; set; }

    [JsonPropertyName("extension")]
    public string? Extension { get; set; }

    [JsonPropertyName("length")]
    public long Length { get; set; }

    [JsonPropertyName("coverId")]
    public string? CoverId { get; set; }

    [JsonPropertyName("coverVersion")]
    public string? CoverVersion { get; set; }

    [JsonPropertyName("bitRate")]
    public int BitRate { get; set; }

    [JsonPropertyName("sampleRate")]
    public int SampleRate { get; set; }

    [JsonPropertyName("channels")]
    public int Channels { get; set; }

    [JsonPropertyName("bitDepth")]
    public int BitDepth { get; set; }

    [JsonPropertyName("codecId")]
    public string? CodecId { get; set; }

    [JsonPropertyName("etag")]
    public string? ETag { get; set; }

    [JsonPropertyName("modifiedUtc")]
    public string? ModifiedUtc { get; set; }
}

internal sealed class PluginCatalogPageDto
{
    [JsonPropertyName("tracks")]
    public List<PluginCatalogTrackDto>? Tracks { get; set; }

    [JsonPropertyName("nextCursor")]
    public string? NextCursor { get; set; }
}

internal sealed class PluginDownloadTagsDto
{
    [JsonPropertyName("title")]
    public string? Title { get; set; }

    [JsonPropertyName("artist")]
    public string? Artist { get; set; }

    [JsonPropertyName("album")]
    public string? Album { get; set; }

    [JsonPropertyName("albumArtist")]
    public string? AlbumArtist { get; set; }

    [JsonPropertyName("genre")]
    public string? Genre { get; set; }

    [JsonPropertyName("trackNumber")]
    public int TrackNumber { get; set; }

    [JsonPropertyName("discNumber")]
    public int DiscNumber { get; set; }

    [JsonPropertyName("year")]
    public int Year { get; set; }

    [JsonPropertyName("coverId")]
    public string? CoverId { get; set; }

    [JsonPropertyName("lyrics")]
    public string? Lyrics { get; set; }
}

internal sealed class PluginDownloadDto : PluginMediaStreamDto
{
    [JsonPropertyName("id")]
    public string? Id { get; set; }

    [JsonPropertyName("tags")]
    public PluginDownloadTagsDto? Tags { get; set; }
}

internal class PluginMediaStreamDto
{
    [JsonPropertyName("url")]
    public string? Url { get; set; }

    [JsonPropertyName("method")]
    public string? Method { get; set; }

    [JsonPropertyName("headers")]
    public Dictionary<string, string>? Headers { get; set; }

    [JsonPropertyName("canSeek")]
    public bool? CanSeek { get; set; }

    [JsonPropertyName("length")]
    public long? Length { get; set; }

    [JsonPropertyName("etag")]
    public string? ETag { get; set; }

    [JsonPropertyName("modified")]
    public string? Modified { get; set; }

    [JsonPropertyName("extension")]
    public string? Extension { get; set; }

    [JsonPropertyName("expiresAt")]
    public string? ExpiresAt { get; set; }

    [JsonPropertyName("expiresInSeconds")]
    public double? ExpiresInSeconds { get; set; }

    [JsonPropertyName("followRedirects")]
    public bool? FollowRedirects { get; set; }

    [JsonPropertyName("isLiveStream")]
    public bool IsLiveStream { get; set; }

    [JsonPropertyName("quality")]
    public string? Quality { get; set; }

    [JsonPropertyName("mimeType")]
    public string? MimeType { get; set; }

    [JsonPropertyName("contentType")]
    public string? ContentType { get; set; }

    [JsonPropertyName("isHls")]
    public bool IsHls { get; set; }
}

internal sealed class PluginLyricsResultDto
{
    [JsonPropertyName("candidates")]
    public List<string>? Candidates { get; set; }
}

internal sealed class PluginOnDemandItemDto
{
    [JsonPropertyName("artistLinks")]
    public System.Text.Json.JsonElement ArtistLinks { get; set; }

    [JsonPropertyName("details")]
    public System.Text.Json.JsonElement Details { get; set; }

    [JsonPropertyName("id")]
    public string? Id { get; set; }

    [JsonPropertyName("kind")]
    public string? Kind { get; set; }

    [JsonPropertyName("title")]
    public string? Title { get; set; }

    [JsonPropertyName("subtitle")]
    public string? Subtitle { get; set; }

    [JsonPropertyName("artist")]
    public string? Artist { get; set; }

    [JsonPropertyName("artists")]
    public List<string>? Artists { get; set; }

    [JsonPropertyName("album")]
    public string? Album { get; set; }

    [JsonPropertyName("albumId")]
    public string? AlbumId { get; set; }

    [JsonPropertyName("durationMs")]
    public double DurationMs { get; set; }

    [JsonPropertyName("coverId")]
    public string? CoverId { get; set; }

    [JsonPropertyName("coverUrl")]
    public string? CoverUrl { get; set; }

    [JsonPropertyName("isPlayable")]
    public bool? IsPlayable { get; set; }

    [JsonPropertyName("isLiveStream")]
    public bool IsLiveStream { get; set; }

    [JsonPropertyName("qualities")]
    public List<string>? Qualities { get; set; }

    [JsonPropertyName("badges")]
    public List<string>? Badges { get; set; }

    [JsonPropertyName("tags")]
    public List<string>? Tags { get; set; }

    [JsonPropertyName("bitRate")]
    public int BitRate { get; set; }

    [JsonPropertyName("codec")]
    public string? Codec { get; set; }

    [JsonPropertyName("homepageUrl")]
    public string? HomepageUrl { get; set; }

    [JsonPropertyName("extraMeta")]
    public string? ExtraMeta { get; set; }

    [JsonPropertyName("trackCount")]
    public int TrackCount { get; set; }

    [JsonPropertyName("isrc")]
    public string? Isrc { get; set; }

    [JsonPropertyName("albumArtist")]
    public string? AlbumArtist { get; set; }

    [JsonPropertyName("genre")]
    public string? Genre { get; set; }

    [JsonPropertyName("trackNumber")]
    public int TrackNumber { get; set; }

    [JsonPropertyName("discNumber")]
    public int DiscNumber { get; set; }

    [JsonPropertyName("year")]
    public int Year { get; set; }
}

internal sealed class PluginOnDemandSectionDto
{
    [JsonPropertyName("id")]
    public string? Id { get; set; }

    [JsonPropertyName("title")]
    public string? Title { get; set; }

    [JsonPropertyName("style")]
    public string? Style { get; set; }

    [JsonPropertyName("items")]
    public List<PluginOnDemandItemDto>? Items { get; set; }

    [JsonPropertyName("moreNodeId")]
    public string? MoreNodeId { get; set; }
}

internal sealed class PluginSuggestionsDto
{
    [JsonPropertyName("items")]
    public List<string?>? Items { get; set; }
}

internal sealed class PluginOnDemandPageDto
{
    [JsonPropertyName("items")]
    public List<PluginOnDemandItemDto>? Items { get; set; }

    [JsonPropertyName("sections")]
    public List<PluginOnDemandSectionDto>? Sections { get; set; }

    [JsonPropertyName("nextCursor")]
    public string? NextCursor { get; set; }

    [JsonPropertyName("title")]
    public string? Title { get; set; }

    [JsonPropertyName("totalHint")]
    public int? TotalHint { get; set; }
}

internal sealed class PluginOnDemandCollectionDto
{
    [JsonPropertyName("meta")]
    public PluginOnDemandItemDto? Meta { get; set; }

    [JsonPropertyName("tracks")]
    public List<PluginOnDemandItemDto>? Tracks { get; set; }

    [JsonPropertyName("nextCursor")]
    public string? NextCursor { get; set; }
}

[JsonSourceGenerationOptions(WriteIndented = false, PropertyNameCaseInsensitive = true, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(SourcePluginManifest))]
[JsonSerializable(typeof(SourcePluginActiveProbeRecord))]
[JsonSerializable(typeof(SourcePluginQuarantineState))]
[JsonSerializable(typeof(PluginInvocationEnvelope))]
[JsonSerializable(typeof(PluginResolverQueryDto))]
[JsonSerializable(typeof(PluginSessionDto))]
[JsonSerializable(typeof(PluginHttpRequestDto))]
[JsonSerializable(typeof(PluginHttpResponseDto))]
[JsonSerializable(typeof(PluginTreePageDto))]
[JsonSerializable(typeof(PluginCatalogPageDto))]
[JsonSerializable(typeof(PluginMediaStreamDto))]
[JsonSerializable(typeof(PluginDownloadTagsDto))]
[JsonSerializable(typeof(PluginDownloadDto))]
[JsonSerializable(typeof(PluginLyricsResultDto))]
[JsonSerializable(typeof(PluginOnDemandItemDto))]
[JsonSerializable(typeof(PluginOnDemandSectionDto))]
[JsonSerializable(typeof(PluginSuggestionsDto))]
[JsonSerializable(typeof(PluginOnDemandPageDto))]
[JsonSerializable(typeof(PluginOnDemandCollectionDto))]
[JsonSerializable(typeof(List<string>))]
internal partial class SourcePluginJsonContext : JsonSerializerContext;

public static partial class SourcePluginManifestValidator
{
    public const int SupportedSchemaVersion = 3;
    private static readonly Version MinimumHost = new(1, 5, 0, 0);
    public const int MaxConfigFields = 16;
    public const int MaxAllowedHosts = 32;
    public const int MaxAllowedMediaHeaders = 16;
    public const int MaxQualities = 16;
    public const string DefaultIconGlyph = "\uE753";

    private static readonly HashSet<string> ReservedWindowsNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9"
    };

    private static readonly HashSet<string> ForbiddenMediaHeaders = new(StringComparer.OrdinalIgnoreCase)
    {
        "Host", "Content-Length", "Transfer-Encoding", "Connection", "Keep-Alive",
        "Upgrade", "TE", "Trailer", "Proxy-Authorization", "Proxy-Connection"
    };

    [GeneratedRegex("^[a-z0-9][a-z0-9._-]{2,63}$", RegexOptions.CultureInvariant)]
    private static partial Regex ValidIdRegex();

    [GeneratedRegex("^[A-Za-z_][A-Za-z0-9_]{0,39}$", RegexOptions.CultureInvariant)]
    private static partial Regex ValidFieldKeyRegex();

    [GeneratedRegex("^[A-Za-z0-9-]{1,64}$", RegexOptions.CultureInvariant)]
    private static partial Regex ValidHeaderNameRegex();

    public static bool TryValidate(
        SourcePluginManifest manifest,
        Version hostVersion,
        out MusicSourceProviderStatus failureStatus,
        out string? errorMessage,
        out SourceCatalogMode catalogMode,
        out string iconGlyph,
        out MusicSourcePermissions permissions,
        out MusicSourceProviderCapabilities capabilities,
        out List<SourceConfigFieldDefinition> configFields)
    {
        catalogMode = SourceCatalogMode.Catalog;
        iconGlyph = DefaultIconGlyph;
        permissions = MusicSourcePermissions.UserServerDefault;
        capabilities = new MusicSourceProviderCapabilities();
        configFields = [];

        if (manifest.SchemaVersion != SupportedSchemaVersion && !(manifest.SchemaVersion == 4 && manifest.Account.HasValue))
        {
            failureStatus = MusicSourceProviderStatus.ManifestInvalid;
            errorMessage = $"Unsupported schemaVersion '{manifest.SchemaVersion}'. Expected {SupportedSchemaVersion} or 4 with an account declaration.";
            return false;
        }

        string id = (manifest.Id ?? string.Empty).Trim();
        if (!ValidIdRegex().IsMatch(id) ||
            BuiltInSourceProviderIds.IsBuiltIn(id) ||
            id.StartsWith("builtin", StringComparison.OrdinalIgnoreCase) && id.Length > 7 && id[7] is ':' or '.' ||
            ReservedWindowsNames.Contains(id) ||
            id.Contains("..", StringComparison.Ordinal))
        {
            failureStatus = MusicSourceProviderStatus.ManifestInvalid;
            errorMessage = $"Invalid plugin id '{manifest.Id}'. Must match ^[a-z0-9][a-z0-9._-]{{2,63}}$.";
            return false;
        }

        if (string.IsNullOrWhiteSpace(manifest.MinHostVersion) ||
            !TryParseVersion(manifest.MinHostVersion, out var minVersion) || minVersion < MinimumHost)
        {
            failureStatus = MusicSourceProviderStatus.ManifestInvalid;
            errorMessage = "minHostVersion must be at least 1.5.0.";
            return false;
        }
        if (NormalizeVersion(hostVersion) < minVersion)
        {
            failureStatus = MusicSourceProviderStatus.UnsupportedHostVersion;
            errorMessage = $"Requires host version >= {minVersion} (current: {NormalizeVersion(hostVersion)}).";
            return false;
        }

        string entry = (manifest.Entry ?? string.Empty).Trim();
        string entryExt = Path.GetExtension(entry);
        if (string.IsNullOrWhiteSpace(entry) ||
            (!string.Equals(entryExt, ".js", StringComparison.OrdinalIgnoreCase) &&
             !string.Equals(entryExt, ".mjs", StringComparison.OrdinalIgnoreCase)))
        {
            failureStatus = MusicSourceProviderStatus.ManifestInvalid;
            errorMessage = "manifest.entry must specify a relative .js or .mjs file.";
            return false;
        }

        if (manifest.Name is null || manifest.Name.Count == 0 ||
            !manifest.Name.Values.Any(static v => !string.IsNullOrWhiteSpace(v)))
        {
            failureStatus = MusicSourceProviderStatus.ManifestInvalid;
            errorMessage = "manifest.name must contain at least one non-empty entry.";
            return false;
        }

        string modeText = (manifest.CatalogMode ?? "catalog").Trim().ToLowerInvariant();
        switch (modeText)
        {
            case "catalog":
                catalogMode = SourceCatalogMode.Catalog;
                break;
            case "tree":
                catalogMode = SourceCatalogMode.Tree;
                break;
            case "ondemand":
                catalogMode = SourceCatalogMode.OnDemand;
                break;
            case "resolver":
                catalogMode = SourceCatalogMode.Resolver;
                break;
            default:
                failureStatus = MusicSourceProviderStatus.ManifestInvalid;
                errorMessage = $"Unsupported catalogMode '{manifest.CatalogMode}'. Expected 'catalog', 'tree', 'ondemand', or 'resolver'.";
                return false;
        }

        if (!TryNormalizeIconGlyph(manifest.IconGlyph, out iconGlyph))
        {
            failureStatus = MusicSourceProviderStatus.ManifestInvalid;
            errorMessage = $"Invalid iconGlyph '{manifest.IconGlyph}'. Expected 4-hex codepoint (e.g. 'E753') or single symbol.";
            return false;
        }

        if (!TryParsePermissions(manifest.Permissions, out permissions, out errorMessage))
        {
            failureStatus = MusicSourceProviderStatus.ManifestInvalid;
            return false;
        }

        var capManifest = manifest.Capabilities;
        List<string>? qualities = null;
        if (capManifest?.OnDemand?.Qualities is { Count: > 0 } rawQualities)
        {
            if (rawQualities.Count > MaxQualities)
            {
                failureStatus = MusicSourceProviderStatus.ManifestInvalid;
                errorMessage = $"capabilities.onDemand.qualities exceeds maximum count ({MaxQualities}).";
                return false;
            }
            qualities = new List<string>(rawQualities.Count);
            var seenQualities = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string? q in rawQualities)
            {
                string trimmed = (q ?? string.Empty).Trim();
                if (trimmed.Length is 0 or > 24)
                {
                    failureStatus = MusicSourceProviderStatus.ManifestInvalid;
                    errorMessage = $"Invalid quality label '{q}' in capabilities.onDemand.qualities.";
                    return false;
                }
                if (seenQualities.Add(trimmed)) qualities.Add(trimmed);
            }
        }
        bool effectiveUrlResolver = (capManifest?.OnDemand?.UrlResolver ?? false) || catalogMode == SourceCatalogMode.Resolver;
        var onDemand = capManifest?.OnDemand is { } od
            ? new OnDemandCapabilities(od.SearchTracks, od.SearchAlbums, od.SearchArtists, od.SearchPlaylists, od.Browse, od.LiveStreams, effectiveUrlResolver, qualities, od.Suggest)
                { NativePlaylistPicker = od.NativePlaylistPicker }
            : catalogMode == SourceCatalogMode.Resolver
                ? new OnDemandCapabilities(UrlResolver: true, Qualities: qualities)
                : OnDemandCapabilities.None;
        capabilities = new MusicSourceProviderCapabilities(
            CertificatePinning: capManifest?.CertificatePinning ?? false,
            Covers: capManifest?.Covers ?? false,
            CoverFallbackToOnlineMatch: capManifest?.CoverFallbackToOnlineMatch ?? false,
            PerTrackCoverKey: capManifest?.PerTrackCoverKey ?? false,
            Lyrics: capManifest?.Lyrics ?? false,
            SidecarLyrics: capManifest?.SidecarLyrics ?? false,
            RangeMetadataProbe: capManifest?.RangeMetadataProbe ?? false,
            DeltaScan: capManifest?.DeltaScan ?? false,
            OnDemand: onDemand,
            SupportsSyncFavorites: capManifest?.Sync?.Favorites ?? false,
            SupportsSyncPlaylists: capManifest?.Sync?.Playlists ?? false,
            SupportsSyncPlayback: capManifest?.Sync?.Playback ?? false,
            SupportsSyncPlayHistory: capManifest?.Sync?.PlayHistory ?? false,
            Download: capManifest?.Download ?? false);

        if (!TryParseConfigFields(manifest.ConfigFields, out configFields, out errorMessage))
        {
            failureStatus = MusicSourceProviderStatus.ManifestInvalid;
            return false;
        }

        if (catalogMode == SourceCatalogMode.OnDemand && !onDemand.Browse && !onDemand.HasSearch && !onDemand.LiveStreams)
        {
            failureStatus = MusicSourceProviderStatus.ManifestInvalid;
            errorMessage = "On-demand sources require browsing, search or live streams.";
            return false;
        }
        if ((catalogMode != SourceCatalogMode.OnDemand && (onDemand.HasSearch || onDemand.Browse || onDemand.LiveStreams)) ||
            (onDemand.UrlResolver && catalogMode is SourceCatalogMode.Tree or SourceCatalogMode.Catalog) ||
            (capabilities.Download && catalogMode == SourceCatalogMode.Resolver) ||
            (onDemand.Suggest && !onDemand.HasSearch))
        {
            failureStatus = MusicSourceProviderStatus.ManifestInvalid;
            errorMessage = "Capabilities conflict with catalogMode or search declarations.";
            return false;
        }
        if (manifest.SchemaVersion == 4 && manifest.CoverAssets is { } assets &&
            (assets.Count > 32 || assets.Any(p => p.Key.Length is 0 or > 64 ||
                p.Key.Any(c => !(char.IsAsciiLetterOrDigit(c) || c is '-' or '_')) ||
                p.Value is not { Length: 64 } || !p.Value.All(char.IsAsciiHexDigit))))
        {
            failureStatus = MusicSourceProviderStatus.ManifestInvalid;
            errorMessage = "Invalid PNG cover asset map.";
            return false;
        }
        if (manifest.Account is { } declaration)
        {
            if (manifest.SchemaVersion != 4 || catalogMode != SourceCatalogMode.OnDemand ||
                !SourceAccountProfile.TryCompile(id, declaration, permissions, configFields, out var account) ||
                onDemand.NativePlaylistPicker != account.CanAddToPlaylist)
            {
                failureStatus = MusicSourceProviderStatus.ManifestInvalid;
                errorMessage = "Invalid source account declaration.";
                return false;
            }
            permissions = permissions with { Account = account };
        }
        else if (onDemand.NativePlaylistPicker &&
            (catalogMode != SourceCatalogMode.OnDemand || !permissions.AllowPrivateNetwork ||
             !permissions.Hosts.Contains("127.0.0.1") ||
             !configFields.Any(f => f is { Key: "userId", Type: SourceConfigFieldType.Text }) ||
             !configFields.Any(f => f is { Key: "pairingKey", Type: SourceConfigFieldType.Secret })))
        {
            failureStatus = MusicSourceProviderStatus.ManifestInvalid;
            errorMessage = "Native playlist selection requires loopback permission and account pairing fields.";
            return false;
        }

        failureStatus = MusicSourceProviderStatus.Ready;
        errorMessage = null;
        return true;
    }

    private static bool TryNormalizeIconGlyph(string? raw, out string glyph)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            glyph = DefaultIconGlyph;
            return true;
        }
        string trimmed = raw.Trim();
        if (trimmed.Length == 1 && !char.IsSurrogate(trimmed[0]))
        {
            glyph = trimmed;
            return true;
        }
        string hex = trimmed;
        if (hex.StartsWith("\\u", StringComparison.OrdinalIgnoreCase) || hex.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
            hex = hex[2..];
        else if (hex.StartsWith("&#x", StringComparison.OrdinalIgnoreCase) && hex.EndsWith(';'))
            hex = hex[3..^1];
        if (hex.Length == 4 && ushort.TryParse(hex, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out ushort code) && code >= 0xE000)
        {
            glyph = ((char)code).ToString();
            return true;
        }
        glyph = DefaultIconGlyph;
        return false;
    }

    private static bool TryParsePermissions(
        SourcePluginPermissionsManifest? raw,
        out MusicSourcePermissions permissions,
        out string? error)
    {
        bool usesUserBaseUri = raw?.UsesUserBaseUri ?? true;
        bool allowPrivate = raw?.AllowPrivateNetwork ?? false;
        bool allowXRedir = raw?.AllowCrossOriginMediaRedirects ?? false;
        var hosts = new List<string>();
        var mediaHeaders = new List<string>();

        if (raw?.Hosts is { Count: > 0 } rawHosts)
        {
            if (rawHosts.Count > MaxAllowedHosts)
            {
                permissions = MusicSourcePermissions.UserServerDefault;
                error = $"permissions.hosts exceeds maximum count ({MaxAllowedHosts}).";
                return false;
            }
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string? entry in rawHosts)
            {
                string host = (entry ?? string.Empty).Trim().ToLowerInvariant();
                if (!IsValidHostPattern(host))
                {
                    permissions = MusicSourcePermissions.UserServerDefault;
                    error = $"Invalid host allowlist entry '{entry}'.";
                    return false;
                }
                if (seen.Add(host)) hosts.Add(host);
            }
        }

        if (!usesUserBaseUri && hosts.Count == 0)
        {
            permissions = MusicSourcePermissions.UserServerDefault;
            error = "Plugin must either set permissions.usesUserBaseUri=true or declare at least one entry in permissions.hosts.";
            return false;
        }

        if (raw?.AllowedMediaHeaders is { Count: > 0 } rawHeaders)
        {
            if (rawHeaders.Count > MaxAllowedMediaHeaders)
            {
                permissions = MusicSourcePermissions.UserServerDefault;
                error = $"permissions.allowedMediaHeaders exceeds maximum count ({MaxAllowedMediaHeaders}).";
                return false;
            }
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string? entry in rawHeaders)
            {
                string header = (entry ?? string.Empty).Trim();
                if (!ValidHeaderNameRegex().IsMatch(header) || ForbiddenMediaHeaders.Contains(header))
                {
                    permissions = MusicSourcePermissions.UserServerDefault;
                    error = $"Header '{entry}' is not allowed in permissions.allowedMediaHeaders.";
                    return false;
                }
                if (seen.Add(header)) mediaHeaders.Add(header);
            }
        }

        permissions = new MusicSourcePermissions(usesUserBaseUri, allowPrivate, hosts, allowXRedir, mediaHeaders);
        error = null;
        return true;
    }

    internal static bool IsValidHostPattern(string host)
    {
        if (string.IsNullOrWhiteSpace(host) || host.Length > 253) return false;
        if (host.Contains("://", StringComparison.Ordinal) || host.Contains('/') || host.Contains('@') ||
            host.Contains(' ') || host.Contains('?') || host.Contains('#') || host.Contains(':'))
            return false;

        string domain = host;
        bool wildcard = false;
        if (host.StartsWith("*.", StringComparison.Ordinal))
        {
            wildcard = true;
            domain = host[2..];
        }
        if (domain.Contains('*') || domain.Length == 0 || domain.StartsWith('.') || domain.EndsWith('.'))
            return false;

        string[] labels = domain.Split('.');
        if (wildcard && labels.Length < 2)
            return false;
        foreach (string label in labels)
        {
            if (label.Length is 0 or > 63 || label.StartsWith('-') || label.EndsWith('-'))
                return false;
            foreach (char c in label)
                if (!char.IsAsciiLetterOrDigit(c) && c != '-') return false;
        }
        return true;
    }

    private static bool TryParseConfigFields(
        List<SourcePluginConfigFieldManifest>? rawFields,
        out List<SourceConfigFieldDefinition> fields,
        out string? error)
    {
        fields = [];
        if (rawFields is null || rawFields.Count == 0)
        {
            error = null;
            return true;
        }
        if (rawFields.Count > MaxConfigFields)
        {
            error = $"Too many configFields ({rawFields.Count}). Maximum allowed is {MaxConfigFields}.";
            return false;
        }

        var seenKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var raw in rawFields)
        {
            if (raw is null)
            {
                error = "manifest.configFields must not contain null entries.";
                return false;
            }
            string key = (raw.Key ?? string.Empty).Trim();
            if (!ValidFieldKeyRegex().IsMatch(key) || !seenKeys.Add(key))
            {
                error = $"Invalid or duplicate configField key '{raw.Key}'.";
                return false;
            }
            var labels = raw.Label is { Count: > 0 }
                ? new Dictionary<string, string>(raw.Label, StringComparer.OrdinalIgnoreCase)
                : new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["default"] = key };

            string typeText = (raw.Type ?? string.Empty).Trim().ToLowerInvariant();
            SourceConfigFieldType type;
            List<SourceConfigChoiceOption>? options = null;
            double? min = null, max = null, step = null;

            switch (typeText)
            {
                case "url":
                    type = SourceConfigFieldType.Url;
                    break;
                case "text":
                    type = SourceConfigFieldType.Text;
                    break;
                case "secret":
                    type = SourceConfigFieldType.Secret;
                    break;
                case "toggle":
                    type = SourceConfigFieldType.Toggle;
                    break;
                case "choice":
                    type = SourceConfigFieldType.Choice;
                    if (raw.Options is not { Count: > 0 })
                    {
                        error = $"Choice configField '{key}' must specify at least one option.";
                        return false;
                    }
                    options = new List<SourceConfigChoiceOption>(raw.Options.Count);
                    var seenOptValues = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    foreach (var opt in raw.Options)
                    {
                        if (opt is null || string.IsNullOrWhiteSpace(opt.Value))
                        {
                            error = $"Choice configField '{key}' has an option with missing value.";
                            return false;
                        }
                        string optVal = opt.Value.Trim();
                        if (!seenOptValues.Add(optVal))
                        {
                            error = $"Choice configField '{key}' has duplicate option value '{optVal}'.";
                            return false;
                        }
                        var optLabels = opt.Label is { Count: > 0 }
                            ? new Dictionary<string, string>(opt.Label, StringComparer.OrdinalIgnoreCase)
                            : new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["default"] = optVal };
                        options.Add(new SourceConfigChoiceOption(optVal, optLabels));
                    }
                    break;
                case "number":
                    type = SourceConfigFieldType.Number;
                    min = raw.Min;
                    max = raw.Max;
                    step = raw.Step ?? 1.0;
                    if ((min.HasValue && !double.IsFinite(min.Value)) ||
                        (max.HasValue && !double.IsFinite(max.Value)) ||
                        !double.IsFinite(step.Value) || step.Value <= 0 ||
                        (min.HasValue && max.HasValue && max.Value <= min.Value))
                    {
                        error = $"Invalid number bounds for configField '{key}'.";
                        return false;
                    }
                    break;
                default:
                    error = $"Unsupported configField type '{raw.Type}' for '{key}'.";
                    return false;
            }

            SourceConfigVisibilityRule? visibleWhen = null;
            if (raw.VisibleWhen is { } vw)
            {
                string targetField = (vw.Field ?? string.Empty).Trim();
                if (!ValidFieldKeyRegex().IsMatch(targetField) || string.Equals(targetField, key, StringComparison.OrdinalIgnoreCase))
                {
                    error = $"Invalid visibleWhen.field '{vw.Field}' for configField '{key}'.";
                    return false;
                }
                if (vw.EqualsValue is null && (vw.InValues is null || vw.InValues.Count == 0))
                {
                    error = $"visibleWhen for configField '{key}' must specify 'equals' or 'in'.";
                    return false;
                }
                visibleWhen = new SourceConfigVisibilityRule(targetField, vw.EqualsValue, vw.InValues?.Where(static v => v is not null).ToList());
            }

            fields.Add(new SourceConfigFieldDefinition(
                Key: key,
                Type: type,
                LocalizedLabels: labels,
                Required: raw.Required,
                ImmutableAfterCreate: raw.ImmutableAfterCreate,
                Placeholder: raw.Placeholder,
                DefaultValue: raw.DefaultValue,
                Min: min,
                Max: max,
                Step: step,
                Options: options,
                VisibleWhen: visibleWhen));
        }

        // Verify visibleWhen references point to declared fields.
        foreach (var field in fields)
        {
            if (field.VisibleWhen is { } vw && !seenKeys.Contains(vw.Field))
            {
                error = $"configField '{field.Key}' visibleWhen references unknown field '{vw.Field}'.";
                return false;
            }
        }

        error = null;
        return true;
    }

    public static Version NormalizeVersion(Version version)
        => new(
            Math.Max(0, version.Major),
            Math.Max(0, version.Minor),
            Math.Max(0, version.Build),
            Math.Max(0, version.Revision));

    public static bool TryParseVersion(string text, out Version version)
    {
        string cleaned = text.Trim();
        int suffix = cleaned.IndexOfAny(['-', '+']);
        if (suffix > 0) cleaned = cleaned[..suffix];
        if (Version.TryParse(cleaned, out var parsed))
        {
            version = NormalizeVersion(parsed);
            return true;
        }
        version = new Version(0, 0, 0, 0);
        return false;
    }
}
