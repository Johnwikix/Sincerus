#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Runtime.CompilerServices;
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
    public override string ToString() => "Plugin music source connection";
}

/// <summary>
/// 将 Jint JS 音乐来源插件适配为统一宿主能力接口：
/// ICatalogSourceProvider / ITreeSourceProvider / IRemoteCoverProvider / IRemoteLyricsProvider / IOnDemandSourceProvider（二期预留）。
/// </summary>
internal sealed class JintMusicSourceProvider(
    CompiledSourcePluginPayload payload,
    JintPluginRuntimePool runtimePool,
    HostHttpProxy httpProxy)
    : ICatalogSourceProvider, ITreeSourceProvider, IOnDemandSourceProvider, IRemoteCoverProvider, IRemoteLyricsProvider
{
    private const int MaxPagesPerEnumeration = 10_000;
    private static readonly Uri PlaceholderRoot = new("https://plugin.local/");

    public MusicSourceProviderDescriptor Descriptor => payload.Descriptor;

    public async Task<CatalogSession> AuthenticateAsync(SourceConnectionContext context, CancellationToken token)
    {
        var envelope = CreateBaseEnvelope(context, session: null);
        var dto = await runtimePool.InvokeAsync(
            payload,
            "authenticate",
            envelope,
            context,
            SourcePluginJsonContext.Default.PluginSessionDto,
            token).ConfigureAwait(false) ?? new PluginSessionDto();

        DateTimeOffset? expiresAt = TryParseTimestamp(dto.ExpiresAt);
        Uri root = TryParseRoot(context.Source.BaseUri);
        return new PluginCatalogSession(root, context.Source.UserName, string.Empty, context, dto, expiresAt);
    }

    public async Task ProbeAsync(CatalogSession session, CancellationToken token)
    {
        var pluginSession = RequirePluginSession(session);
        var envelope = CreateBaseEnvelope(pluginSession.ConnectionContext, pluginSession.SessionData);
        await runtimePool.InvokeRawJsonAsync(payload, "probe", envelope, pluginSession.ConnectionContext, token).ConfigureAwait(false);
    }

    public Func<long?, long?, bool, CancellationToken, Task<WebDavResponse>> CreateAudioOpener(
        Func<CancellationToken, Task<CatalogSession>> getSession,
        Action invalidateSession,
        string trackId)
    {
        PluginCatalogSession? latestSession = null;
        var expiring = new ExpiringStreamOpener(
            resolveStream: async (reason, token) =>
            {
                var session = RequirePluginSession(await getSession(token).ConfigureAwait(false));
                latestSession = session;
                return await ResolveStreamInternalAsync(session, trackId, reason, token).ConfigureAwait(false);
            },
            openResolved: (media, start, end, foreground, token) =>
            {
                var session = latestSession ?? throw new WebDavException("SourceUnavailable");
                return httpProxy.OpenMediaAsync(
                    media,
                    Descriptor.Permissions,
                    session.ConnectionContext,
                    Descriptor.Capabilities.CertificatePinning,
                    start,
                    end,
                    foreground,
                    token);
            },
            onAuthenticationFailed: invalidateSession);

        return expiring.OpenAsync;
    }

    public async Task<WebDavResponse> OpenAudioAsync(CatalogSession session, string trackId, long? start, long? end, bool foreground, CancellationToken token)
    {
        var pluginSession = RequirePluginSession(session);
        var media = await ResolveStreamInternalAsync(pluginSession, trackId, "play", token).ConfigureAwait(false);
        return await httpProxy.OpenMediaAsync(
            media,
            Descriptor.Permissions,
            pluginSession.ConnectionContext,
            Descriptor.Capabilities.CertificatePinning,
            start,
            end,
            foreground,
            token).ConfigureAwait(false);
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

            if (pageDto?.Tracks is { Count: > 0 } tracks)
            {
                foreach (var dto in tracks)
                {
                    if (string.IsNullOrWhiteSpace(dto.Id) || dto.Id.Length > 1024)
                        throw new WebDavException("InvalidDirectoryResponse");
                    yield return MapCatalogTrack(dto);
                }
            }

            if (string.IsNullOrEmpty(pageDto?.NextCursor)) break;
            if (!seenCursors.Add(pageDto.NextCursor))
                throw new WebDavException("InvalidDirectoryResponse");
            cursor = pageDto.NextCursor;
        }
    }

    public async IAsyncEnumerable<RemoteTreeEntry> ListDirectoryAsync(CatalogSession session, string path, [EnumeratorCancellation] CancellationToken token)
    {
        var pluginSession = RequirePluginSession(session);
        string normalizedPath = NormalizeRootPath(path);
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

            if (pageDto?.Entries is { Count: > 0 } entries)
            {
                foreach (var dto in entries)
                {
                    string name = (dto.Name ?? string.Empty).Trim();
                    string entryPath = NormalizeEntryPath(normalizedPath, dto.Path, name, dto.IsDirectory);
                    if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(entryPath))
                        continue;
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
            }

            if (string.IsNullOrEmpty(pageDto?.NextCursor)) break;
            if (!seenCursors.Add(pageDto.NextCursor))
                throw new WebDavException("InvalidDirectoryResponse");
            cursor = pageDto.NextCursor;
        }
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
        return await httpProxy.OpenMediaAsync(
            media,
            Descriptor.Permissions,
            pluginSession.ConnectionContext,
            Descriptor.Capabilities.CertificatePinning,
            start,
            end,
            foreground,
            token).ConfigureAwait(false);
    }

    public string NormalizeRootPath(string path)
    {
        string trimmed = (path ?? string.Empty).Trim().Replace('\\', '/');
        if (trimmed.Length == 0 || trimmed == "/") return "/";
        if (!trimmed.StartsWith('/')) trimmed = "/" + trimmed;
        return trimmed.TrimEnd('/');
    }

    public async Task<WebDavResponse> OpenCoverAsync(CatalogSession session, string coverId, string? trackId, CancellationToken token)
    {
        var pluginSession = RequirePluginSession(session);
        var envelope = CreateBaseEnvelope(pluginSession.ConnectionContext, pluginSession.SessionData);
        envelope.CoverId = coverId;
        envelope.TrackId = trackId;

        var dto = await runtimePool.InvokeAsync(
            payload,
            "resolveCover",
            envelope,
            pluginSession.ConnectionContext,
            SourcePluginJsonContext.Default.PluginMediaStreamDto,
            token).ConfigureAwait(false);

        if (dto is null || string.IsNullOrWhiteSpace(dto.Url))
            throw new WebDavException("ResourceMissing");

        var media = MapMediaStream(dto, pluginSession.ConnectionContext.Source.BaseUri);
        return await httpProxy.OpenMediaAsync(
            media,
            Descriptor.Permissions,
            pluginSession.ConnectionContext,
            Descriptor.Capabilities.CertificatePinning,
            start: null,
            end: null,
            foreground: false,
            token).ConfigureAwait(false);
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

    // --- Phase 2 reserved OnDemand interface hooks ---

    public async Task<OnDemandPage> SearchAsync(CatalogSession session, string query, string kind, string? cursor, int pageSize, CancellationToken token)
    {
        var pluginSession = RequirePluginSession(session);
        var envelope = CreateBaseEnvelope(pluginSession.ConnectionContext, pluginSession.SessionData);
        envelope.Query = query;
        envelope.Kind = kind;
        envelope.Cursor = cursor;
        envelope.PageSize = pageSize;
        var dto = await runtimePool.InvokeAsync(payload, "search", envelope, pluginSession.ConnectionContext,
            SourcePluginJsonContext.Default.PluginOnDemandPageDto, token).ConfigureAwait(false);
        return MapOnDemandPage(dto);
    }

    public async Task<OnDemandPage> BrowseAsync(CatalogSession session, string? nodeId, string? cursor, int pageSize, CancellationToken token)
    {
        var pluginSession = RequirePluginSession(session);
        var envelope = CreateBaseEnvelope(pluginSession.ConnectionContext, pluginSession.SessionData);
        envelope.NodeId = nodeId;
        envelope.Cursor = cursor;
        envelope.PageSize = pageSize;
        var dto = await runtimePool.InvokeAsync(payload, "browse", envelope, pluginSession.ConnectionContext,
            SourcePluginJsonContext.Default.PluginOnDemandPageDto, token).ConfigureAwait(false);
        return MapOnDemandPage(dto);
    }

    public Task<(OnDemandItem Meta, IReadOnlyList<CatalogTrack> Tracks, string? NextCursor)> GetCollectionAsync(
        CatalogSession session, string kind, string collectionId, string? cursor, int pageSize, CancellationToken token) =>
        throw new WebDavException("PluginFeatureDeferred");

    public Task<CatalogTrack?> GetTrackAsync(CatalogSession session, string trackId, CancellationToken token) =>
        throw new WebDavException("PluginFeatureDeferred");

    private async Task<ResolvedMediaStream> ResolveStreamInternalAsync(PluginCatalogSession session, string trackId, string reason, CancellationToken token)
    {
        var envelope = CreateBaseEnvelope(session.ConnectionContext, session.SessionData);
        envelope.TrackId = trackId;
        envelope.Path = trackId;
        envelope.Reason = reason;

        var dto = await runtimePool.InvokeAsync(
            payload,
            "resolveStream",
            envelope,
            session.ConnectionContext,
            SourcePluginJsonContext.Default.PluginMediaStreamDto,
            token).ConfigureAwait(false) ?? throw new WebDavException("ResourceMissing");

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

    private static PluginCatalogSession RequirePluginSession(CatalogSession session) =>
        session as PluginCatalogSession ?? throw new WebDavException("SourceUnavailable");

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

        return new ResolvedMediaStream(
            Url: resolvedUri,
            Method: string.IsNullOrWhiteSpace(dto.Method) ? "GET" : dto.Method.Trim().ToUpperInvariant(),
            Headers: headers,
            CanSeek: dto.CanSeek ?? true,
            Length: dto.Length ?? -1,
            ETag: dto.ETag ?? string.Empty,
            Modified: TryParseTimestamp(dto.Modified),
            Extension: CatalogJson.Extension(dto.Extension ?? Path.GetExtension(resolvedUri.AbsolutePath)),
            ExpiresAtUtc: expiresAt,
            FollowRedirects: dto.FollowRedirects ?? true,
            IsLiveStream: dto.IsLiveStream);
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

    private static OnDemandPage MapOnDemandPage(PluginOnDemandPageDto? dto)
    {
        if (dto?.Items is not { Count: > 0 })
            return new OnDemandPage([], dto?.NextCursor, dto?.Title);
        var items = new List<OnDemandItem>(dto.Items.Count);
        foreach (var item in dto.Items)
        {
            if (string.IsNullOrWhiteSpace(item.Id)) continue;
            items.Add(new OnDemandItem(
                item.Id.Trim(),
                item.Kind ?? "track",
                item.Title ?? string.Empty,
                item.Subtitle ?? string.Empty,
                item.CoverId ?? string.Empty,
                item.IsPlayable,
                item.IsLiveStream));
        }
        return new OnDemandPage(items, dto.NextCursor, dto.Title);
    }

    private static DateTimeOffset? TryParseTimestamp(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        return DateTimeOffset.TryParse(text.Trim(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var dt)
            ? dt.ToUniversalTime()
            : null;
    }
}
