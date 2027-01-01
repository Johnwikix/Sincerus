#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using WinUIMusicPlayer.Services.RemoteSources;
using WinUIMusicPlayer.Services.WebDav;

namespace WinUIMusicPlayer.Services.SourcePlugins;

internal sealed record PluginCatalogSession(
    Uri Root,
    string UserName,
    string Secret,
    SourceConnectionContext ConnectionContext,
    PluginSessionDto SessionData,
    DateTimeOffset? ExpiresAtUtc)
    : CatalogSession(Root, UserName, Secret, SessionData.AccountId ?? string.Empty, SessionData.Token ?? string.Empty)
{
    public override DateTimeOffset? ExpiresAtUtc { get; } = ExpiresAtUtc;
    internal required CompiledSourcePluginPayload Owner { get; init; }
    public override string ToString() => "Plugin music source connection";
}

/// <summary>
/// 将 Jint JS 音乐来源插件适配为统一宿主能力接口：
/// ICatalogSourceProvider / ITreeSourceProvider / IOnDemandSourceProvider / IStreamResolverProvider / IMusicDownloadProvider / IRemoteCoverProvider / IRemoteLyricsProvider。
/// </summary>
internal sealed class JintMusicSourceProvider(
    CompiledSourcePluginPayload payload,
    JintPluginRuntimePool runtimePool,
    HostHttpProxy httpProxy)
    : ICatalogSourceProvider, ITreeSourceProvider, IOnDemandSourceProvider, IStreamResolverProvider, IMusicDownloadProvider, IRemoteCoverProvider, IRemoteLyricsProvider
{
    private const int MaxPagesPerEnumeration = 10_000;
    private const int MaxExtraMetaChars = 4096;
    private const int MaxSectionsPerPage = 24;
    private const int MaxItemsPerCollection = 200;
    private const int MaxFieldChars = 512;
    private const int MaxUrlChars = 2048;
    private const int InteractiveMaxStatements = 250_000;
    private const long InteractiveMaxAllocatedBytes = 24L * 1024 * 1024;
    private static readonly TimeSpan InteractiveCpuTimeout = TimeSpan.FromSeconds(8);
    private static readonly Uri PlaceholderRoot = new("https://plugin.local/");

    public MusicSourceProviderDescriptor Descriptor => payload.Descriptor;

    internal AccountApi GetAccountApi(SourceConnectionContext context, SourceAccountProfile profile)
        => profile.Client(httpProxy.AccountClient, context);

    public async Task<CatalogSession> AuthenticateAsync(SourceConnectionContext context, CancellationToken token)
    {
        payload.ThrowIfRetired();
        context.Retirement.ThrowIfCancellationRequested();
        if (!Descriptor.AcceptsApproval(context.Source.ApprovedPermissionsHash))
            throw new WebDavException("PluginPermissionChanged");
        // A re-authentication always owns a new slot identity, even when a caller reuses its input.
        context = context with { };
        PluginSessionDto dto;
        if (!runtimePool.HasExport(payload, "authenticate") &&
            Descriptor.CatalogMode is SourceCatalogMode.OnDemand or SourceCatalogMode.Resolver)
        {
            dto = new PluginSessionDto();
        }
        else
        {
            var envelope = CreateBaseEnvelope(context, session: null);
            var lane = Descriptor.CatalogMode is SourceCatalogMode.OnDemand or SourceCatalogMode.Resolver
                ? PluginExecutionLane.Interactive
                : PluginExecutionLane.Background;
            dto = await runtimePool.InvokeAsync(
                payload,
                "authenticate",
                envelope,
                context,
                SourcePluginJsonContext.Default.PluginSessionDto,
                token,
                lane: lane).ConfigureAwait(false) ?? new PluginSessionDto();
        }

        DateTimeOffset? expiresAt = TryParseTimestamp(dto.ExpiresAt);
        Uri root = TryParseRoot(context.Source.BaseUri);
        payload.ThrowIfRetired();
        context.Retirement.ThrowIfCancellationRequested();
        return new PluginCatalogSession(root, context.Source.UserName, string.Empty, context, dto, expiresAt)
        {
            Owner = payload
        };
    }

    public Task ProbeAsync(CatalogSession session, CancellationToken token) => ProbeCoreAsync(session, null, token);

    public Task ProbeAvailabilityAsync(CatalogSession session, CancellationToken token) =>
        ProbeCoreAsync(session, "availability", token);

    private async Task ProbeCoreAsync(CatalogSession session, string? reason, CancellationToken token)
    {
        var pluginSession = RequirePluginSession(session);
        var envelope = CreateBaseEnvelope(pluginSession.ConnectionContext, pluginSession.SessionData);
        envelope.Reason = reason;
        var lane = Descriptor.CatalogMode is SourceCatalogMode.OnDemand or SourceCatalogMode.Resolver
            ? PluginExecutionLane.Interactive
            : PluginExecutionLane.Background;
        await runtimePool.InvokeRawJsonAsync(payload, "probe", envelope, pluginSession.ConnectionContext, token, lane: lane).ConfigureAwait(false);
    }

    public Func<long?, long?, bool, CancellationToken, Task<WebDavResponse>> CreateAudioOpener(
        Func<CancellationToken, Task<CatalogSession>> getSession,
        Action invalidateSession,
        string trackId)
    {
        PluginCatalogSession? latestSession = null;
        string? lockedQuality = null;
        var expiring = new ExpiringStreamOpener(
            resolveStream: async (reason, token) =>
            {
                var session = RequirePluginSession(await getSession(token).ConfigureAwait(false));
                Volatile.Write(ref latestSession, session);
                var media = await ResolveStreamInternalAsync(session, trackId, reason, token, lockedQuality).ConfigureAwait(false);
                lockedQuality ??= media.Quality;
                return media;
            },
            openResolved: (media, start, end, foreground, token) =>
            {
                var session = Volatile.Read(ref latestSession) ?? throw new WebDavException("SourceUnavailable");
                return OpenCurrentMediaAsync(session, media, start, end, foreground, token);
            },
            onAuthenticationFailed: invalidateSession);

        return expiring.OpenAsync;
    }

    public async Task<WebDavResponse> OpenAudioAsync(CatalogSession session, string trackId, long? start, long? end, bool foreground, CancellationToken token)
    {
        var pluginSession = RequirePluginSession(session);
        var media = await ResolveStreamInternalAsync(pluginSession, trackId, "play", token).ConfigureAwait(false);
        return await OpenCurrentMediaAsync(pluginSession, media, start, end, foreground, token).ConfigureAwait(false);
    }

    public async IAsyncEnumerable<CatalogTrack> EnumerateAsync(CatalogSession session, [EnumeratorCancellation] CancellationToken token)
    {
        var pluginSession = RequirePluginSession(session);
        string? cursor = null;
        var seenCursors = new HashSet<string>(StringComparer.Ordinal);

        for (int page = 0; page < MaxPagesPerEnumeration; page++)
        {
            token.ThrowIfCancellationRequested();
            var envelope = CreateBaseEnvelope(pluginSession.ConnectionContext, pluginSession.SessionData);
            envelope.Cursor = cursor;
            envelope.PageSize = 200;

            var pageDto = await runtimePool.InvokeAsync(
                payload,
                "enumerateCatalog",
                envelope,
                pluginSession.ConnectionContext,
                SourcePluginJsonContext.Default.PluginCatalogPageDto,
                token).ConfigureAwait(false);

            if (pageDto?.Tracks is not { } tracks)
                throw new WebDavException("InvalidDirectoryResponse");

            cursor = ValidateNextCursor(pageDto.NextCursor, page, seenCursors);
            foreach (var dto in tracks)
            {
                token.ThrowIfCancellationRequested();
                if (dto is null || string.IsNullOrWhiteSpace(dto.Id) || dto.Id.Length > 1024)
                    throw new WebDavException("InvalidDirectoryResponse");
                yield return MapCatalogTrack(dto);
            }
            if (cursor is null) break;
        }
    }

    public async IAsyncEnumerable<RemoteTreeEntry> ListDirectoryAsync(CatalogSession session, string path, [EnumeratorCancellation] CancellationToken token)
    {
        var pluginSession = RequirePluginSession(session);
        string normalizedPath = NormalizeRootPath(path);
        var seenPaths = new HashSet<string>(StringComparer.Ordinal);
        string? cursor = null;
        var seenCursors = new HashSet<string>(StringComparer.Ordinal);

        for (int page = 0; page < MaxPagesPerEnumeration; page++)
        {
            token.ThrowIfCancellationRequested();
            var envelope = CreateBaseEnvelope(pluginSession.ConnectionContext, pluginSession.SessionData);
            envelope.Path = normalizedPath;
            envelope.Cursor = cursor;
            envelope.PageSize = 200;

            var pageDto = await runtimePool.InvokeAsync(
                payload,
                "listDirectory",
                envelope,
                pluginSession.ConnectionContext,
                SourcePluginJsonContext.Default.PluginTreePageDto,
                token).ConfigureAwait(false);

            if (pageDto?.Entries is not { } entries)
                throw new WebDavException("InvalidDirectoryResponse");

            cursor = ValidateNextCursor(pageDto.NextCursor, page, seenCursors);
            foreach (var dto in entries)
            {
                token.ThrowIfCancellationRequested();
                if (dto is null || string.IsNullOrWhiteSpace(dto.Name))
                    throw new WebDavException("InvalidDirectoryResponse");
                string name = dto.Name.Trim();
                string entryPath = NormalizeEntryPath(normalizedPath, dto.Path, name, dto.IsDirectory);
                if (entryPath.Length == 0 || entryPath == "/" || !seenPaths.Add(entryPath))
                    throw new WebDavException("InvalidDirectoryResponse");
                string id = string.IsNullOrWhiteSpace(dto.Id) ? entryPath : dto.Id.Trim();
                yield return new RemoteTreeEntry(
                    Id: id,
                    Path: entryPath,
                    Name: name,
                    IsDirectory: dto.IsDirectory,
                    Length: dto.Length,
                    ETag: dto.ETag ?? string.Empty,
                    Modified: TryParseTimestamp(dto.Modified),
                    CoverHint: dto.CoverHint ?? string.Empty);
            }
            if (cursor is null) break;
        }
    }

    // A normal return allows CompleteCatalogSyncAsync to mark all unseen tracks missing.
    // Never turn an unfinished scan into a successful one at the page limit.
    private static string? ValidateNextCursor(string? cursor, int page, HashSet<string> seen)
    {
        if (string.IsNullOrEmpty(cursor)) return null;
        if (page + 1 >= MaxPagesPerEnumeration || string.IsNullOrWhiteSpace(cursor) || !seen.Add(cursor))
            throw new WebDavException("InvalidDirectoryResponse");
        return cursor;
    }

    public async Task<WebDavResponse> OpenFileAsync(CatalogSession session, string path, long? start, long? end, bool foreground, CancellationToken token)
    {
        var pluginSession = RequirePluginSession(session);
        string export = runtimePool.HasExport(payload, "resolveFile") ? "resolveFile" : "resolveStream";
        var envelope = CreateBaseEnvelope(pluginSession.ConnectionContext, pluginSession.SessionData);
        envelope.TrackId = path;
        envelope.Path = path;
        envelope.Reason = "file";

        var dto = await runtimePool.InvokeAsync(
            payload,
            export,
            envelope,
            pluginSession.ConnectionContext,
            SourcePluginJsonContext.Default.PluginMediaStreamDto,
            token).ConfigureAwait(false) ?? throw new WebDavException("ResourceMissing");

        var media = MapMediaStream(dto, pluginSession.ConnectionContext.Source.BaseUri);
        return await OpenCurrentMediaAsync(pluginSession, media, start, end, foreground, token).ConfigureAwait(false);
    }

    public string NormalizeRootPath(string path)
    {
        string trimmed = (path ?? string.Empty).Trim().Replace('\\', '/');
        if (trimmed.Length == 0 || trimmed == "/") return "/";
        if (!trimmed.StartsWith('/')) trimmed = "/" + trimmed;
        return trimmed.TrimEnd('/');
    }

    private static async Task<WebDavResponse> OpenAssetAsync(CompiledSourcePluginPayload owner, string key, CancellationToken token)
    {
        if (owner.Descriptor.PluginDirectory is not { } root || owner.CoverAssets == null ||
            !owner.CoverAssets.TryGetValue(key, out string? digest)) throw new WebDavException("ResourceMissing");
        string path = System.IO.Path.Combine(root, "covers", key + ".png");
        if (SourcePluginScanner.HasReparsePointInPath(root, path)) throw new WebDavException("ResourceMissing");
        // Validate exactly the bytes we return. WebDavResponse releases this rental
        // after the content stream is closed, including on decode cancellation.
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1, useAsync: true);
        long length = file.Length;
        if (length is < 24 or > 524288) throw new WebDavException("ResourceMissing");
        var lease = System.Buffers.MemoryPool<byte>.Shared.Rent((int)length);
        try
        {
            Memory<byte> bytes = lease.Memory[..(int)length];
            await file.ReadExactlyAsync(bytes, token).ConfigureAwait(false);
            if (bytes.Span is not [137, 80, 78, 71, 13, 10, 26, 10, ..] ||
                !Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes.Span))
                    .Equals(digest, StringComparison.OrdinalIgnoreCase))
                throw new WebDavException("ResourceMissing");
            token.ThrowIfCancellationRequested();
            owner.ThrowIfRetired();
            var content = new System.Net.Http.ReadOnlyMemoryContent(bytes);
            content.Headers.ContentType = new("image/png");
            var message = new System.Net.Http.HttpResponseMessage { Content = content };
            return new WebDavResponse(message, content.ReadAsStream(), null, null, lease);
        }
        catch
        {
            lease.Dispose();
            throw;
        }
    }

    public async Task<WebDavResponse> OpenCoverAsync(CatalogSession session, string coverId, string? trackId, CancellationToken token)
    {
        var pluginSession = RequirePluginSession(session);
        ResolvedMediaStream media;
        if (payload.CoverAssets != null && coverId.StartsWith("asset:", StringComparison.Ordinal))
            return await OpenAssetAsync(payload, coverId[6..], token).ConfigureAwait(false);
        if (runtimePool.HasExport(payload, "resolveCover"))
        {
            var envelope = CreateBaseEnvelope(pluginSession.ConnectionContext, pluginSession.SessionData);
            envelope.CoverId = coverId;
            envelope.TrackId = trackId;

            var dto = await runtimePool.InvokeAsync(
                payload,
                "resolveCover",
                envelope,
                pluginSession.ConnectionContext,
                SourcePluginJsonContext.Default.PluginMediaStreamDto,
                token,
                maxStatements: InteractiveMaxStatements,
                maxCpuTime: InteractiveCpuTimeout,
                maxAllocatedBytes: InteractiveMaxAllocatedBytes,
                lane: PluginExecutionLane.Interactive).ConfigureAwait(false);

            if (dto is null || string.IsNullOrWhiteSpace(dto.Url))
                throw new WebDavException("ResourceMissing");

            media = MapMediaStream(dto, pluginSession.ConnectionContext.Source.BaseUri);
        }
        else if (!string.IsNullOrWhiteSpace(coverId) &&
            Uri.TryCreate(coverId.Trim(), UriKind.Absolute, out var directCoverUri) &&
            directCoverUri.Scheme is ("http" or "https"))
        {
            media = new ResolvedMediaStream(
                Url: directCoverUri,
                Method: "GET",
                Headers: new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase),
                CanSeek: false,
                Length: -1,
                ETag: string.Empty,
                Modified: null,
                Extension: string.Empty,
                ExpiresAtUtc: null,
                FollowRedirects: true);
        }
        else
        {
            throw new WebDavException("ResourceMissing");
        }

        return await OpenCurrentMediaAsync(pluginSession, media, start: null, end: null, foreground: false, token).ConfigureAwait(false);
    }

    public async Task<List<string>> ReadLyricsAsync(CatalogSession session, string trackId, CancellationToken token)
    {
        var pluginSession = RequirePluginSession(session);
        var envelope = CreateBaseEnvelope(pluginSession.ConnectionContext, pluginSession.SessionData);
        envelope.TrackId = trackId;

        var dto = await runtimePool.InvokeAsync(
            payload,
            "readLyrics",
            envelope,
            pluginSession.ConnectionContext,
            SourcePluginJsonContext.Default.PluginLyricsResultDto,
            token).ConfigureAwait(false);

        var result = new List<string>();
        if (dto?.Candidates is { Count: > 0 })
        {
            foreach (string candidate in dto.Candidates)
                if (!string.IsNullOrWhiteSpace(candidate)) result.Add(candidate);
        }
        return result;
    }

    // --- Phase 2 OnDemand & Stream Resolver implementations (Interactive Lane) ---

    public async Task<IReadOnlyList<string>> SuggestAsync(CatalogSession session, string query, string kind, int limit, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        const int maxChars = 256;
        if (!Descriptor.Capabilities.EffectiveOnDemand.Suggest || limit <= 0 || string.IsNullOrWhiteSpace(query))
            return [];
        string text = query.Trim();
        if (text.Length > maxChars) return [];

        var pluginSession = RequirePluginSession(session);
        var envelope = CreateBaseEnvelope(pluginSession.ConnectionContext, pluginSession.SessionData);
        envelope.Query = text;
        envelope.Kind = string.IsNullOrWhiteSpace(kind) ? "track" : kind.Trim().ToLowerInvariant();
        limit = Math.Min(limit, 20);
        envelope.Limit = limit;
        var dto = await runtimePool.InvokeAsync(payload, "suggest", envelope, pluginSession.ConnectionContext,
            SourcePluginJsonContext.Default.PluginSuggestionsDto, token,
            maxStatements: InteractiveMaxStatements, maxCpuTime: InteractiveCpuTimeout,
            maxAllocatedBytes: InteractiveMaxAllocatedBytes, lane: PluginExecutionLane.Interactive).ConfigureAwait(false);

        token.ThrowIfCancellationRequested();
        if (dto?.Items is not { Count: > 0 } items) return [];
        var result = new List<string>(Math.Min(limit, items.Count));
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var raw in items)
        {
            string? item = raw?.Trim();
            if (item is not { Length: > 0 and <= maxChars } || ContainsControlCharacter(item) || !seen.Add(item))
                continue;
            result.Add(item);
            if (result.Count == limit) break;
        }
        return result;

        static bool ContainsControlCharacter(string item)
        {
            foreach (char ch in item)
                if (char.IsControl(ch)) return true;
            return false;
        }
    }

    public async Task<OnDemandPage> SearchAsync(CatalogSession session, string query, string kind, string? cursor, int pageSize, CancellationToken token)
    {
        var pluginSession = RequirePluginSession(session);
        var envelope = CreateBaseEnvelope(pluginSession.ConnectionContext, pluginSession.SessionData);
        envelope.Query = query;
        envelope.Kind = string.IsNullOrWhiteSpace(kind) ? "track" : kind.Trim().ToLowerInvariant();
        envelope.Cursor = cursor;
        envelope.PageSize = Math.Clamp(pageSize, 1, 100);
        var dto = await runtimePool.InvokeAsync(payload, "search", envelope, pluginSession.ConnectionContext,
            SourcePluginJsonContext.Default.PluginOnDemandPageDto, token,
            maxStatements: InteractiveMaxStatements, maxCpuTime: InteractiveCpuTimeout,
            maxAllocatedBytes: InteractiveMaxAllocatedBytes, lane: PluginExecutionLane.Interactive).ConfigureAwait(false);
        return MapOnDemandPage(dto);
    }

    public async Task<OnDemandPage> BrowseAsync(CatalogSession session, string? nodeId, string? cursor, int pageSize, CancellationToken token)
    {
        var pluginSession = RequirePluginSession(session);
        if (nodeId is not null && !ValidId(nodeId)) throw new WebDavException("PluginInvalid");
        var envelope = CreateBaseEnvelope(pluginSession.ConnectionContext, pluginSession.SessionData);
        envelope.NodeId = nodeId;
        envelope.Cursor = cursor;
        envelope.PageSize = Math.Clamp(pageSize, 1, 100);
        var dto = await runtimePool.InvokeAsync(payload, "browse", envelope, pluginSession.ConnectionContext,
            SourcePluginJsonContext.Default.PluginOnDemandPageDto, token,
            maxStatements: InteractiveMaxStatements, maxCpuTime: InteractiveCpuTimeout,
            maxAllocatedBytes: InteractiveMaxAllocatedBytes, lane: PluginExecutionLane.Interactive).ConfigureAwait(false);
        return MapOnDemandPage(dto);
    }

    public async Task<OnDemandCollectionResult> GetCollectionAsync(
        CatalogSession session, string kind, string collectionId, string? cursor, int pageSize, CancellationToken token)
    {
        var pluginSession = RequirePluginSession(session);
        var envelope = CreateBaseEnvelope(pluginSession.ConnectionContext, pluginSession.SessionData);
        if (kind is not ("album" or "artist" or "playlist") || !ValidId(collectionId) ||
            !runtimePool.HasExport(payload, "getCollection")) throw new WebDavException("PluginInvalid");
        envelope.Kind = kind;
        envelope.CollectionId = collectionId;
        envelope.Cursor = cursor;
        envelope.PageSize = Math.Clamp(pageSize, 1, 200);
        var dto = await runtimePool.InvokeAsync(payload, "getCollection", envelope, pluginSession.ConnectionContext,
            SourcePluginJsonContext.Default.PluginOnDemandCollectionDto, token,
            maxStatements: InteractiveMaxStatements, maxCpuTime: InteractiveCpuTimeout,
            maxAllocatedBytes: InteractiveMaxAllocatedBytes, lane: PluginExecutionLane.Interactive).ConfigureAwait(false);

        if (dto?.Meta is { } identity &&
            (!IsValidItem(identity) || identity.Kind != kind || identity.Id != collectionId))
            throw new WebDavException("PluginInvalid");
        var meta = dto?.Meta is { } m
            ? MapOnDemandItem(m)
            : new OnDemandItem(collectionId, envelope.Kind, collectionId, "", "", IsPlayable: false);
        if (kind is "artist" or "album" && dto?.Meta?.Details is { ValueKind: JsonValueKind.Object } info)
        {
            // Links are opaque identifiers, never URLs or commands. Ignore unknown or malformed options.
            string Read(string name) => info.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
                ? value.GetString() ?? "" : "";
            string Link(string name) => Read(name) is { } id && ValidId(id) ? id : "";
            string Node(string name) => kind == "artist" && Descriptor.Capabilities.EffectiveOnDemand.Browse ? Link(name) : "";
            meta = meta with { Details = new CollectionDetails(
                ClampText(Read("facts"), MaxFieldChars), ClampText(Read("description"), 4096),
                kind == "album" ? Link("artistId") : "", ClampText(Read("artistName"), MaxFieldChars),
                Node("albumsNode"), Node("videosNode"), Node("similarNode")) };
        }
        var tracks = MapOnDemandItems(dto?.Tracks, tracksOnly: true);
        return new OnDemandCollectionResult(meta, tracks, dto?.NextCursor);
    }

    public async Task<OnDemandItem?> GetTrackAsync(CatalogSession session, string trackId, CancellationToken token)
    {
        var pluginSession = RequirePluginSession(session);
        var envelope = CreateBaseEnvelope(pluginSession.ConnectionContext, pluginSession.SessionData);
        envelope.TrackId = trackId;
        var dto = await runtimePool.InvokeAsync(payload, "getTrack", envelope, pluginSession.ConnectionContext,
            SourcePluginJsonContext.Default.PluginOnDemandItemDto, token,
            maxStatements: InteractiveMaxStatements, maxCpuTime: InteractiveCpuTimeout,
            maxAllocatedBytes: InteractiveMaxAllocatedBytes, lane: PluginExecutionLane.Interactive).ConfigureAwait(false);
        if (dto is not null && (!IsValidItem(dto) || dto.Kind != "track" || dto.Id != trackId))
            throw new WebDavException("PluginInvalid");
        if (dto is null) return null;
        var item = MapOnDemandItem(dto);
        if (dto.ArtistLinks.ValueKind != JsonValueKind.Array || dto.ArtistLinks.GetArrayLength() > 32 ||
            !runtimePool.HasExport(payload, "getCollection")) return item;

        var links = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var link in dto.ArtistLinks.EnumerateArray())
        {
            if (link.ValueKind != JsonValueKind.Object ||
                !link.TryGetProperty("name", out var name) || name.ValueKind != JsonValueKind.String ||
                !link.TryGetProperty("id", out var id) || id.ValueKind != JsonValueKind.String) continue;
            string label = name.GetString()!.Trim();
            string value = id.GetString()!;
            if (label.Length == 0 || label.Length > MaxFieldChars || !ValidId(value)) continue;
            // Ambiguous credits must use the source's artist search instead of guessing.
            if (!links.TryAdd(label, value) && links[label] != value) links[label] = "";
        }
        return item with { ArtistLinks = links };
    }

    public Task<ResolvedMediaStream> ResolveStreamAsync(
        CatalogSession session,
        string trackId,
        string? preferredQuality,
        string? extraMetaJson,
        string reason,
        CancellationToken token)
    {
        var pluginSession = RequirePluginSession(session);
        return ResolveStreamInternalAsync(pluginSession, trackId, reason, token, preferredQuality, extraMetaJson, PluginExecutionLane.Interactive);
    }

    public async Task<ResolvedMediaStream?> ResolveByMetadataAsync(
        CatalogSession session,
        OnlineStreamMetadataQuery query,
        CancellationToken token)
    {
        var pluginSession = RequirePluginSession(session);
        var envelope = CreateBaseEnvelope(pluginSession.ConnectionContext, pluginSession.SessionData);
        envelope.PreferredQuality = query.PreferredQuality;
        envelope.ResolverQuery = new PluginResolverQueryDto
        {
            Title = query.Title,
            Artist = query.Artist,
            Album = string.IsNullOrWhiteSpace(query.Album) ? null : query.Album,
            DurationMs = query.DurationMs,
            PreferredQuality = string.IsNullOrWhiteSpace(query.PreferredQuality) ? null : query.PreferredQuality,
            PlatformHint = string.IsNullOrWhiteSpace(query.PlatformHint) ? null : query.PlatformHint,
            ExternalIdHint = string.IsNullOrWhiteSpace(query.ExternalIdHint) ? null : query.ExternalIdHint,
            IsrcHint = string.IsNullOrWhiteSpace(query.IsrcHint) ? null : query.IsrcHint
        };

        var dto = await runtimePool.InvokeAsync(payload, "resolveByMetadata", envelope, pluginSession.ConnectionContext,
            SourcePluginJsonContext.Default.PluginMediaStreamDto, token,
            maxStatements: InteractiveMaxStatements, maxCpuTime: TimeSpan.FromSeconds(10),
            maxAllocatedBytes: InteractiveMaxAllocatedBytes, lane: PluginExecutionLane.Interactive).ConfigureAwait(false);

        if (dto is null || string.IsNullOrWhiteSpace(dto.Url))
            return null;

        return MapMediaStream(dto, pluginSession.ConnectionContext.Source.BaseUri);
    }

    public Task<WebDavResponse> OpenResolvedMediaAsync(
        CatalogSession session,
        ResolvedMediaStream media,
        long? start,
        long? end,
        bool foreground,
        CancellationToken token)
    {
        var pluginSession = RequirePluginSession(session);
        return OpenCurrentMediaAsync(pluginSession, media, start, end, foreground, token);
    }

    // Only allow the exact media resolved for this session to enter the download path.
    // Abandoned resolutions must not retain a session or its signed URLs.
    private readonly ConditionalWeakTable<ResolvedMediaStream, PluginCatalogSession> _downloads = new();

    private PluginCatalogSession RequireDownloadSession(CatalogSession session)
    {
        var plugin = RequirePluginSession(session);
        if (!Descriptor.Capabilities.Download || Descriptor.CatalogMode == SourceCatalogMode.Resolver)
            throw new WebDavException("SourceUnavailable");
        return plugin;
    }

    private static PluginInvocationEnvelope DownloadEnvelope(PluginCatalogSession session, string trackId)
    {
        if (string.IsNullOrWhiteSpace(trackId) || trackId.Contains('\0'))
            throw new WebDavException("ResourceMissing");
        var envelope = CreateBaseEnvelope(session.ConnectionContext, session.SessionData);
        envelope.TrackId = trackId;
        envelope.Path = trackId;
        envelope.Reason = "download";
        return envelope;
    }

    private static bool ValidDownloadQuality(string? value)
    {
        if (value is not { Length: <= 24 } || !ValidId(value)) return false;
        foreach (char c in value)
            if (char.IsControl(c)) return false;
        return true;
    }

    public async Task<IReadOnlyList<string>> GetDownloadOptionsAsync(
        CatalogSession session, string trackId, CancellationToken token)
    {
        var plugin = RequireDownloadSession(session);
        var options = await runtimePool.InvokeAsync(payload, "getDownloadOptions", DownloadEnvelope(plugin, trackId),
            plugin.ConnectionContext, SourcePluginJsonContext.Default.ListString, token).ConfigureAwait(false);
        if (options is null || options.Count > SourcePluginManifestValidator.MaxQualities)
            throw new WebDavException("InvalidDirectoryResponse");
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var quality in options)
            if (!ValidDownloadQuality(quality) || !seen.Add(quality))
                throw new WebDavException("InvalidDirectoryResponse");
        return options;
    }

    public async Task<ResolvedMediaStream?> ResolveDownloadAsync(
        CatalogSession session, string trackId, string quality, CancellationToken token)
    {
        var plugin = RequireDownloadSession(session);
        if (!ValidDownloadQuality(quality)) throw new WebDavException("InvalidDirectoryResponse");
        var envelope = DownloadEnvelope(plugin, trackId);
        envelope.PreferredQuality = quality;
        var dto = await runtimePool.InvokeAsync(payload, "resolveDownload", envelope, plugin.ConnectionContext,
            SourcePluginJsonContext.Default.PluginDownloadDto, token).ConfigureAwait(false);
        if (dto is null) return null;
        if (dto.Id != trackId || dto.Quality != quality || string.IsNullOrWhiteSpace(dto.Extension) ||
            dto.IsLiveStream || dto.IsHls)
            throw new WebDavException("InvalidDirectoryResponse");

        var media = MapMediaStream(dto, plugin.ConnectionContext.Source.BaseUri);
        if (dto.Tags is not null)
        {
            var mappedTags = MapDownloadTags(dto.Tags);
            if (!mappedTags.IsEmpty) media = media with { DownloadTags = mappedTags };
        }
        if (media.Method != "GET" || media.Extension is "" or "m3u" or "m3u8" ||
            !dto.Extension.AsSpan(dto.Extension.StartsWith('.') ? 1 : 0).Equals(media.Extension, StringComparison.OrdinalIgnoreCase) ||
            media.Extension.AsSpan().ContainsAnyExcept("abcdefghijklmnopqrstuvwxyz0123456789") ||
            Uri.UnescapeDataString(media.Url.AbsolutePath).EndsWith(".m3u8", StringComparison.OrdinalIgnoreCase))
            throw new WebDavException("InvalidDirectoryResponse");
        _downloads.Add(media, plugin);
        return media;
    }

    public Task<WebDavResponse> OpenDownloadAsync(CatalogSession session, ResolvedMediaStream media, CancellationToken token)
    {
        var plugin = RequireDownloadSession(session);
        if (!_downloads.TryGetValue(media, out var owner) || !ReferenceEquals(owner, plugin) || !_downloads.Remove(media))
            throw new WebDavException("SourceUnavailable");
        return OpenCurrentMediaAsync(plugin, media, start: null, end: null, foreground: false, token);
    }

    private async Task<ResolvedMediaStream> ResolveStreamInternalAsync(
        PluginCatalogSession session,
        string trackId,
        string reason,
        CancellationToken token,
        string? preferredQuality = null,
        string? extraMetaJson = null,
        PluginExecutionLane lane = PluginExecutionLane.Background)
    {
        var envelope = CreateBaseEnvelope(session.ConnectionContext, session.SessionData);
        envelope.TrackId = trackId;
        envelope.Path = trackId;
        envelope.Reason = reason;
        if (!string.IsNullOrWhiteSpace(preferredQuality)) envelope.PreferredQuality = preferredQuality.Trim();
        if (!string.IsNullOrWhiteSpace(extraMetaJson))
            envelope.ExtraMeta = extraMetaJson.Length <= MaxExtraMetaChars ? extraMetaJson : extraMetaJson[..MaxExtraMetaChars];

        var dto = await runtimePool.InvokeAsync(
            payload,
            "resolveStream",
            envelope,
            session.ConnectionContext,
            SourcePluginJsonContext.Default.PluginMediaStreamDto,
            token,
            maxStatements: lane == PluginExecutionLane.Interactive ? InteractiveMaxStatements : 500_000,
            maxCpuTime: lane == PluginExecutionLane.Interactive ? TimeSpan.FromSeconds(10) : null,
            maxAllocatedBytes: lane == PluginExecutionLane.Interactive ? InteractiveMaxAllocatedBytes : 32L * 1024 * 1024,
            lane: lane).ConfigureAwait(false) ?? throw new WebDavException("ResourceMissing");

        return MapMediaStream(dto, session.ConnectionContext.Source.BaseUri);
    }

    private static PluginInvocationEnvelope CreateBaseEnvelope(SourceConnectionContext context, PluginSessionDto? session) =>
        new()
        {
            Session = session,
            Config = new Dictionary<string, string>(context.Config, StringComparer.Ordinal),
            BaseUri = context.Source.BaseUri,
            DeviceId = context.DeviceId,
            Locale = context.Locale,
            SecretKeys = [.. context.Secrets.Keys]
        };

    private PluginCatalogSession RequirePluginSession(CatalogSession session)
    {
        payload.ThrowIfRetired();
        if (session is not PluginCatalogSession plugin || !ReferenceEquals(plugin.Owner, payload))
            throw new WebDavException("SourceUnavailable");
        plugin.ConnectionContext.Retirement.ThrowIfCancellationRequested();
        return plugin;
    }

    private async Task<WebDavResponse> OpenCurrentMediaAsync(PluginCatalogSession session, ResolvedMediaStream media,
        long? start, long? end, bool foreground, CancellationToken token)
    {
        var context = RequirePluginSession(session).ConnectionContext;
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, payload.Retirement, context.Retirement);
        var response = await httpProxy.OpenMediaAsync(media, Descriptor.Permissions, context,
            Descriptor.Capabilities.CertificatePinning, start, end, foreground, linked.Token).ConfigureAwait(false);
        if (!linked.IsCancellationRequested) return response;

        await response.DisposeAsync().ConfigureAwait(false);
        throw new OperationCanceledException(linked.Token);
    }

    private static Uri TryParseRoot(string? baseUri)
    {
        if (string.IsNullOrWhiteSpace(baseUri)) return PlaceholderRoot;
        try { return WebDavTransport.NormalizeRoot(baseUri); }
        catch { return PlaceholderRoot; }
    }

    private static string NormalizeEntryPath(string parentPath, string? rawPath, string name, bool isDirectory)
    {
        string path;
        if (!string.IsNullOrWhiteSpace(rawPath))
        {
            path = rawPath.Trim().Replace('\\', '/');
            if (!path.StartsWith('/')) path = (parentPath == "/" ? "/" : parentPath + "/") + path;
        }
        else
        {
            path = (parentPath == "/" ? "/" : parentPath + "/") + name;
        }
        return isDirectory ? (path == "/" ? "/" : path.TrimEnd('/') + "/") : path.TrimEnd('/');
    }

    private static ResolvedMediaStream MapMediaStream(PluginMediaStreamDto dto, string? baseUri)
    {
        if (string.IsNullOrWhiteSpace(dto.Url))
            throw new WebDavException("ResourceMissing");
        Uri? root = string.IsNullOrWhiteSpace(baseUri) ? null : TryParseRoot(baseUri);
        Uri resolvedUri = HostHttpProxy.ResolveRequestUri(root, dto.Url.Trim());

        DateTimeOffset? expiresAt = TryParseTimestamp(dto.ExpiresAt);
        if (expiresAt is null && dto.ExpiresInSeconds is > 0 and <= 86400 * 7)
            expiresAt = DateTimeOffset.UtcNow.AddSeconds(dto.ExpiresInSeconds.Value);

        var headers = dto.Headers is { Count: > 0 }
            ? new Dictionary<string, string>(dto.Headers, StringComparer.OrdinalIgnoreCase)
            : new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        var media = new ResolvedMediaStream(
            Url: resolvedUri,
            Method: string.IsNullOrWhiteSpace(dto.Method) ? "GET" : dto.Method.Trim().ToUpperInvariant(),
            Headers: headers,
            CanSeek: !dto.IsLiveStream && (dto.CanSeek ?? true),
            Length: dto.IsLiveStream ? -1 : (dto.Length ?? -1),
            ETag: dto.IsLiveStream ? string.Empty : (dto.ETag ?? string.Empty),
            Modified: dto.IsLiveStream ? null : TryParseTimestamp(dto.Modified),
            Extension: CatalogJson.Extension(dto.Extension ?? Path.GetExtension(resolvedUri.AbsolutePath)),
            ExpiresAtUtc: expiresAt,
            FollowRedirects: dto.FollowRedirects ?? true,
            IsLiveStream: dto.IsLiveStream,
            Quality: (dto.Quality ?? string.Empty).Trim(),
            IsHls: dto.IsHls || ResolvedMediaStream.IsHlsMime(dto.MimeType) || ResolvedMediaStream.IsHlsMime(dto.ContentType));
        if (dto is PluginDownloadDto && media.IsHls) throw new WebDavException("InvalidDirectoryResponse");
        if (dto is not PluginDownloadDto) media.ValidatePlayback();
        return media;
    }

    private static CatalogTrack MapCatalogTrack(PluginCatalogTrackDto dto) => new(
        Id: dto.Id!.Trim(),
        Title: dto.Title ?? string.Empty,
        Artist: dto.Artist ?? string.Empty,
        Album: dto.Album ?? string.Empty,
        AlbumId: dto.AlbumId ?? string.Empty,
        AlbumArtist: dto.AlbumArtist ?? string.Empty,
        Genre: dto.Genre ?? string.Empty,
        TrackNumber: Math.Max(0, dto.TrackNumber),
        DiscNumber: Math.Max(0, dto.DiscNumber),
        Year: Math.Max(0, dto.Year),
        Duration: dto.DurationMs > 0 && double.IsFinite(dto.DurationMs) ? TimeSpan.FromMilliseconds(dto.DurationMs) : TimeSpan.Zero,
        Extension: CatalogJson.Extension(dto.Extension ?? string.Empty),
        Length: Math.Max(0, dto.Length),
        CoverId: dto.CoverId ?? string.Empty,
        CoverVersion: dto.CoverVersion ?? string.Empty,
        BitRate: Math.Max(0, dto.BitRate),
        SampleRate: Math.Max(0, dto.SampleRate),
        Channels: Math.Max(0, dto.Channels),
        BitDepth: Math.Max(0, dto.BitDepth),
        CodecId: dto.CodecId ?? string.Empty,
        ETag: dto.ETag ?? string.Empty,
        ModifiedUtc: dto.ModifiedUtc ?? string.Empty);

    // An identifier is opaque. Never project a shortened ID or turn a disabled
    // track / non-playable entity into something the host can play or save.
    private static bool ValidId(string? id) => !string.IsNullOrWhiteSpace(id) &&
        id.Length <= MaxFieldChars && id == id.Trim() && !id.Contains('\0');

    private bool IsValidItem(PluginOnDemandItemDto item)
    {
        if (!ValidId(item.Id) || item.IsLiveStream && item.Kind != "radio") return false;
        return item.Kind switch
        {
            "track" => item.IsPlayable != false,
            "video" => item.IsPlayable == false && Descriptor.Capabilities.EffectiveOnDemand.Browse,
            "radio" => item.IsPlayable != false && Descriptor.Capabilities.EffectiveOnDemand.LiveStreams,
            "artist" or "album" or "playlist" => item.IsPlayable != true && runtimePool.HasExport(payload, "getCollection"),
            "node" or "category" => item.IsPlayable != true && Descriptor.Capabilities.EffectiveOnDemand.Browse,
            _ => false
        };
    }

    private OnDemandPage MapOnDemandPage(PluginOnDemandPageDto? dto)
    {
        if (dto is null)
            return new OnDemandPage([]);
        var items = MapOnDemandItems(dto.Items);
        List<OnDemandBrowseSection>? sections = null;
        if (dto.Sections is { Count: > 0 })
        {
            int cap = Math.Min(dto.Sections.Count, MaxSectionsPerPage);
            sections = new List<OnDemandBrowseSection>(cap);
            int idx = 0;
            foreach (var section in dto.Sections)
            {
                if (sections.Count >= MaxSectionsPerPage) break;
                if (section is null || section.Id is not null && !ValidId(section.Id)) continue;
                var secItems = MapOnDemandItems(section.Items);
                if (secItems.Count == 0) continue;
                sections.Add(new OnDemandBrowseSection(
                    Id: string.IsNullOrWhiteSpace(section.Id) ? $"section-{idx}" : ClampText(section.Id, MaxFieldChars),
                    Title: ClampText(section.Title, MaxFieldChars),
                    Style: string.IsNullOrWhiteSpace(section.Style) ? "shelf" : ClampText(section.Style, 32).ToLowerInvariant(),
                    Items: secItems,
                    MoreNodeId: ValidId(section.MoreNodeId) ? section.MoreNodeId : null));
                idx++;
            }
        }
        return new OnDemandPage(items, dto.NextCursor, ClampText(dto.Title, MaxFieldChars), sections, dto.TotalHint);
    }

    private List<OnDemandItem> MapOnDemandItems(List<PluginOnDemandItemDto>? raw, bool tracksOnly = false)
    {
        if (raw is not { Count: > 0 }) return [];
        int cap = Math.Min(raw.Count, MaxItemsPerCollection);
        var items = new List<OnDemandItem>(cap);
        int invalid = 0;
        foreach (var item in raw)
        {
            if (items.Count >= MaxItemsPerCollection) break;
            if (item is null || !IsValidItem(item) || tracksOnly && item.Kind != "track")
            {
                invalid++;
                continue;
            }
            items.Add(MapOnDemandItem(item));
        }
        if (invalid > 0) runtimePool.ReportInvalidItems(Descriptor.Id, invalid);
        return items;
    }

    private OnDemandItem MapOnDemandItem(PluginOnDemandItemDto item)
    {
        string id = item.Id!;
        string kind = item.Kind!;
        string artist = ClampText(item.Artist, MaxFieldChars);
        if (artist.Length == 0 && item.Artists is { Count: > 0 })
            artist = ClampText(string.Join(" / ", item.Artists.FindAll(static a => !string.IsNullOrWhiteSpace(a))), MaxFieldChars);
        string subtitle = ClampText(item.Subtitle, MaxFieldChars);
        if (subtitle.Length == 0)
            subtitle = artist.Length > 0 ? artist : ClampText(item.Album, MaxFieldChars);
        string coverId = ClampText(!string.IsNullOrWhiteSpace(item.CoverId) ? item.CoverId : item.CoverUrl, MaxUrlChars);
        string extraMeta = (item.ExtraMeta ?? string.Empty).Trim();
        if (extraMeta.Length > MaxExtraMetaChars) extraMeta = extraMeta[..MaxExtraMetaChars];
        string homepageUrl = SanitizeHttpUrl(item.HomepageUrl);

        bool isLive = item.IsLiveStream || kind == "radio";
        bool playable = item.IsPlayable == true || kind is "track" or "radio";

        return new OnDemandItem(
            Id: id,
            Kind: kind,
            Title: ClampText(item.Title, MaxFieldChars),
            Subtitle: subtitle,
            CoverId: coverId,
            IsPlayable: playable,
            IsLiveStream: isLive,
            Artist: artist,
            Album: ClampText(item.Album, MaxFieldChars),
            AlbumId: ValidId(item.AlbumId) && runtimePool.HasExport(payload, "getCollection") ? item.AlbumId! : "",
            DurationMs: item.DurationMs > 0 && double.IsFinite(item.DurationMs) &&
                item.DurationMs < TimeSpan.MaxValue.TotalMilliseconds ? item.DurationMs : 0,
            Qualities: CleanStringList(item.Qualities, 16, 24),
            Badges: CleanStringList(item.Badges, 8, 24),
            Tags: CleanStringList(item.Tags, 12, 48),
            BitRate: Math.Max(0, item.BitRate),
            Codec: ClampText(item.Codec, 32),
            HomepageUrl: homepageUrl,
            ExtraMetaJson: extraMeta,
            TrackCount: Math.Max(0, item.TrackCount))
        {
            Isrc = item.Isrc is { Length: <= 32 } ? item.Isrc : null,
            AlbumArtist = ClampSingleLine(item.AlbumArtist, MaxFieldChars),
            Genre = ClampSingleLine(item.Genre, MaxFieldChars),
            TrackNumber = ClampPositive(item.TrackNumber, 9999),
            DiscNumber = ClampPositive(item.DiscNumber, 999),
            Year = ClampYear(item.Year)
        };
    }

    private static DownloadTrackTags MapDownloadTags(PluginDownloadTagsDto dto)
    {
        string lyrics = (dto.Lyrics ?? string.Empty).Trim();
        if (lyrics.Length > 512 * 1024) lyrics = string.Empty;
        return new(
            Title: ClampSingleLine(dto.Title, MaxFieldChars),
            Artist: ClampSingleLine(dto.Artist, MaxFieldChars),
            Album: ClampSingleLine(dto.Album, MaxFieldChars),
            AlbumArtist: ClampSingleLine(dto.AlbumArtist, MaxFieldChars),
            Genre: ClampSingleLine(dto.Genre, MaxFieldChars),
            TrackNumber: ClampPositive(dto.TrackNumber, 9999),
            DiscNumber: ClampPositive(dto.DiscNumber, 999),
            Year: ClampYear(dto.Year),
            CoverId: ClampSingleLine(dto.CoverId, MaxUrlChars),
            Lyrics: lyrics);
    }

    private static string ClampSingleLine(string? value, int maxLength)
    {
        string text = ClampText(value, maxLength);
        if (text.Length == 0) return string.Empty;
        foreach (char c in text)
        {
            if (char.IsControl(c))
            {
                var buffer = new char[text.Length];
                int n = 0;
                foreach (char ch in text)
                    if (!char.IsControl(ch)) buffer[n++] = ch;
                return new string(buffer, 0, n).Trim();
            }
        }
        return text;
    }

    private static int ClampPositive(int value, int max) => value > 0 && value <= max ? value : 0;
    private static int ClampYear(int value) => value is >= 1000 and <= 9999 ? value : 0;

    private static string ClampText(string? value, int maxLength)
    {
        if (string.IsNullOrWhiteSpace(value)) return string.Empty;
        string trimmed = value.Trim();
        return trimmed.Length <= maxLength ? trimmed : trimmed[..maxLength];
    }

    private static string SanitizeHttpUrl(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return string.Empty;
        string trimmed = raw.Trim();
        if (trimmed.Length > MaxUrlChars) return string.Empty;
        return Uri.TryCreate(trimmed, UriKind.Absolute, out var uri) && uri.Scheme is ("http" or "https")
            ? uri.AbsoluteUri
            : string.Empty;
    }

    private static IReadOnlyList<string>? CleanStringList(List<string>? values, int maxCount, int maxLength)
    {
        if (values is not { Count: > 0 }) return null;
        var list = new List<string>(Math.Min(values.Count, maxCount));
        foreach (string? v in values)
        {
            if (string.IsNullOrWhiteSpace(v)) continue;
            string s = v.Trim();
            if (s.Length > maxLength) s = s[..maxLength];
            list.Add(s);
            if (list.Count >= maxCount) break;
        }
        return list.Count == 0 ? null : list;
    }

    private static DateTimeOffset? TryParseTimestamp(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        return DateTimeOffset.TryParse(text.Trim(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var dt)
            ? dt.ToUniversalTime()
            : null;
    }
}
