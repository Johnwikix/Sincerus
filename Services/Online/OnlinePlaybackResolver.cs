#nullable enable
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.Services.RemoteSources;
using WinUIMusicPlayer.Services.WebDav;
using WinUIMusicPlayer.State;

namespace WinUIMusicPlayer.Services.Online;

/// <summary>
/// 统一解析临时在线点播曲目、直播电台流与延迟元数据发现曲目：
/// 负责直链续签、首选音质透传与完整音质回退，以及主源失败或延迟发现时的多 IStreamResolverProvider 优先级回退。
/// </summary>
public sealed class OnlinePlaybackResolver : IDisposable
{
    public static readonly IReadOnlyList<string> QualityOptions = OnlineAudioQuality.Options;

    private readonly MusicDatabaseService _database;
    private readonly WebDavLibraryService _library;
    private readonly ILogger<OnlinePlaybackResolver> _logger;
    private readonly PreferencesState? _preferences;
    private string _preferredQuality = OnlineAudioQuality.Auto;

    public string PreferredQuality
    {
        get => Volatile.Read(ref _preferredQuality);
        set
        {
            string normalized = OnlineAudioQuality.NormalizePreference(value);
            Volatile.Write(ref _preferredQuality, normalized);
        }
    }

    public OnlinePlaybackResolver(
        MusicDatabaseService database,
        WebDavLibraryService library,
        RemotePlaybackService remotePlayback,
        ILogger<OnlinePlaybackResolver> logger,
        AppState? state = null)
    {
        _database = database;
        _library = library;
        _logger = logger;
        _preferences = state?.Preferences;
        if (_preferences is not null)
        {
            _preferredQuality = OnlineAudioQuality.NormalizePreference(_preferences.OnlinePlaybackQuality);
            _preferences.PropertyChanged += OnPreferencesChanged;
        }
        remotePlayback.OpenEphemeralTargetAsync = OpenEphemeralAsync;
        library.GetPreferredOnlineQuality = () => PreferredQuality;
    }

    private void OnPreferencesChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(PreferencesState.OnlinePlaybackQuality) && _preferences is not null)
            PreferredQuality = _preferences.OnlinePlaybackQuality;
    }

    public void Dispose()
    {
        if (_preferences is not null)
            _preferences.PropertyChanged -= OnPreferencesChanged;
    }

    internal async Task<(WebDavSource Source, RemotePlaybackTarget Target, WebDavEntry Entry,
        Func<long?, long?, bool, CancellationToken, Task<WebDavResponse>> Opener)> OpenEphemeralAsync(
        Music music,
        bool speculative,
        CancellationToken token)
    {
        var online = music.OnlineTrack ?? throw new WebDavException("SourceUnavailable");
        string? quality = ResolveRequestedQuality(online.PreferredQuality);

        if (online.RequiresMetadataResolution)
        {
            return await ResolveByMetadataChainAsync(music, quality, token).ConfigureAwait(false);
        }

        var source = await _database.GetRemoteSourceAsync(online.SourceId).ConfigureAwait(false)
            ?? throw new WebDavException("SourceUnavailable");
        // Reject before invoking the source or falling back to another resolver with stale metadata.
        if (!OnlineTrackAuthorization.Matches(music, source, _library.GetProviderDescriptor(source)))
            throw new WebDavException("SourceUnavailable");

        var provider = _library.TryGetOnDemandProvider(source)
            ?? throw new WebDavException("SourceUnavailable");

        try
        {
            return await OpenFromOnDemandProviderAsync(source, provider, music, online.ExternalId, online.ExtraMetaJson,
                online.IsLiveStream, quality, token).ConfigureAwait(false);
        }
        catch (WebDavException ex) when (!online.IsLiveStream && !speculative &&
            ex.Code is "ResourceMissing" or "RequestFailed" or "ConnectionFailed" or "SourceUnavailable")
        {
            _logger.LogInformation("主在线源 {SourceId} 解析失败（{Code}），尝试已启用的解析器回退。", source.Id, ex.Code);
            return await ResolveByMetadataChainAsync(music, quality, token, excludeSourceId: source.Id).ConfigureAwait(false);
        }
    }

    private async Task<(WebDavSource Source, RemotePlaybackTarget Target, WebDavEntry Entry,
        Func<long?, long?, bool, CancellationToken, Task<WebDavResponse>> Opener)> OpenFromOnDemandProviderAsync(
        WebDavSource source,
        IOnDemandSourceProvider provider,
        Music music,
        string externalId,
        string extraMetaJson,
        bool isLiveHint,
        string? quality,
        CancellationToken token)
    {
        var supportedQualities = provider.Descriptor.Capabilities.EffectiveOnDemand.EffectiveQualities;
        var initialSession = await _library.ConnectPluginSessionAsync(source, provider, token).ConfigureAwait(false);
        var (initialMedia, resolvedQuality) = await OnlineQualityFallback.ResolveStreamAsync(
            supportedQualities,
            quality,
            isLiveStream: isLiveHint,
            (candidate, ct) => provider.ResolveStreamAsync(initialSession, externalId, candidate, extraMetaJson, "play", ct),
            token,
            async ct =>
            {
                _library.ForgetPluginSession(source);
                initialSession = await _library.ConnectPluginSessionAsync(source, provider, ct).ConfigureAwait(false);
            }).ConfigureAwait(false);

        initialMedia.ValidatePlayback();
        bool isLive = isLiveHint || initialMedia.IsLiveStream;
        string extension = ResolveExtension(initialMedia.Extension, music.Extension);
        CatalogSession? latestSession = initialSession;

        var expiring = new ExpiringStreamOpener(
            resolveStream: async (reason, ct) =>
            {
                var session = await _library.ConnectPluginSessionAsync(source, provider, ct).ConfigureAwait(false);
                Volatile.Write(ref latestSession, session);
                return await provider.ResolveStreamAsync(session, externalId, resolvedQuality, extraMetaJson, reason, ct)
                    .ConfigureAwait(false);
            },
            openResolved: (media, start, end, foreground, ct) =>
            {
                var session = Volatile.Read(ref latestSession) ?? throw new WebDavException("SourceUnavailable");
                return provider.OpenResolvedMediaAsync(session, media, start, end, foreground, ct);
            },
            onAuthenticationFailed: () => _library.ForgetPluginSession(source),
            initialStream: initialMedia);

        string qualityKey = !string.IsNullOrWhiteSpace(initialMedia.Quality)
            ? initialMedia.Quality
            : string.IsNullOrWhiteSpace(resolvedQuality) ? OnlineAudioQuality.Auto : resolvedQuality;
        string resourceId = $"online:{source.Id}:{source.EffectiveProviderId}:{externalId}:{qualityKey}";
        var target = new RemotePlaybackTarget(
            SourceId: source.Id,
            ProviderId: source.EffectiveProviderId,
            TrackHref: externalId,
            ResourceIdentity: resourceId,
            Extension: extension,
            Length: isLive ? -1 : initialMedia.Length,
            ETag: "",
            Modified: isLive ? null : initialMedia.Modified,
            IsEphemeral: true,
            IsLiveStream: isLive,
            PreferredQuality: resolvedQuality ?? quality ?? "",
            ExtraMetaJson: extraMetaJson,
            Title: music.Title,
            Artist: music.Author,
            Album: music.Album,
            DurationMs: music.Duration.TotalMilliseconds,
            CanSeek: !isLive && initialMedia.CanSeek);

        var entry = new WebDavEntry(
            Href: externalId,
            Name: music.Title,
            IsDirectory: false,
            Length: isLive ? -1 : initialMedia.Length,
            ETag: "",
            Modified: isLive ? null : initialMedia.Modified);

        return (source, target, entry, expiring.OpenAsync);
    }

    // Only forward explicitly shared LX identifiers. A generic provider's track ID,
    // homepage, or private metadata must not be sent to unrelated resolvers.
    private static (string? Platform, string? Id) ReadLxHints(string? extraMeta)
    {
        if (string.IsNullOrEmpty(extraMeta) || extraMeta.Length > 4096) return default;
        try
        {
            using var document = JsonDocument.Parse(extraMeta);
            if (document.RootElement.ValueKind != JsonValueKind.Object ||
                !document.RootElement.TryGetProperty("lx", out var lx) || lx.ValueKind != JsonValueKind.Object ||
                !lx.TryGetProperty("source", out var platform) || platform.ValueKind != JsonValueKind.String ||
                !lx.TryGetProperty("id", out var id) || id.ValueKind != JsonValueKind.String)
                return default;
            string? source = platform.GetString();
            string? value = id.GetString();
            if (source is not ("kw" or "kg" or "tx" or "wy" or "mg") || value is not { Length: > 0 and <= 128 })
                return default;
            foreach (char ch in value)
                if (!char.IsAsciiLetterOrDigit(ch) && ch is not ('-' or '_')) return default;
            return (source, value);
        }
        catch (JsonException) { return default; }
    }

    private async Task<(WebDavSource Source, RemotePlaybackTarget Target, WebDavEntry Entry,
        Func<long?, long?, bool, CancellationToken, Task<WebDavResponse>> Opener)> ResolveByMetadataChainAsync(
        Music music,
        string? quality,
        CancellationToken token,
        int excludeSourceId = 0)
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(token);
        budget.CancelAfter(TimeSpan.FromSeconds(20));

        var hints = ReadLxHints(music.OnlineTrack?.ExtraMetaJson);
        var query = new OnlineStreamMetadataQuery(
            Title: music.Title,
            Artist: music.Author,
            Album: music.Album,
            DurationMs: music.Duration.TotalMilliseconds,
            PreferredQuality: quality,
            PlatformHint: hints.Platform,
            ExternalIdHint: hints.Id);

        // 1. 优先遍历所有已启用的 IStreamResolverProvider（按 ResolverPriority 升序）。
        var resolverSources = await _library.GetEnabledSourcesByModeAsync(SourceCatalogMode.Resolver, budget.Token).ConfigureAwait(false);
        resolverSources.Sort(static (a, b) =>
        {
            int cmp = a.ResolverPriority.CompareTo(b.ResolverPriority);
            return cmp != 0 ? cmp : a.Id.CompareTo(b.Id);
        });

        foreach (var source in resolverSources)
        {
            budget.Token.ThrowIfCancellationRequested();
            if (source.Id == excludeSourceId) continue;
            var resolver = _library.TryGetStreamResolverProvider(source);
            if (resolver is null) continue;

            try
            {
                using var perSource = CancellationTokenSource.CreateLinkedTokenSource(budget.Token);
                perSource.CancelAfter(TimeSpan.FromSeconds(8));
                var session = await _library.ConnectPluginSessionAsync(source, resolver, perSource.Token).ConfigureAwait(false);
                var (resolved, tier) = await OnlineQualityFallback.ResolveStreamAsync(
                    resolver.Descriptor.Capabilities.EffectiveOnDemand.EffectiveQualities, quality, false,
                    async (candidate, ct) =>
                    {
                        var candidateQuery = query with { PreferredQuality = candidate };
                        return await resolver.ResolveByMetadataAsync(session, candidateQuery, ct).ConfigureAwait(false)
                            ?? throw new WebDavException("ResourceMissing");
                    }, perSource.Token,
                    async ct =>
                    {
                        _library.ForgetPluginSession(source);
                        session = await _library.ConnectPluginSessionAsync(source, resolver, ct).ConfigureAwait(false);
                    }).ConfigureAwait(false);
                return BuildResolverPlaybackSession(source, resolver, session, resolved, music, query with { PreferredQuality = tier });
            }
            catch (OperationCanceledException) { throw; }
            catch (WebDavException ex) when (ex.Code is "PlaybackRequestFailed" or "PluginFeatureDeferred") { throw; }
            catch (Exception ex)
            {
                _logger.LogDebug("解析器来源 {SourceId} 未匹配曲目: {Type}", source.Id, ex.GetType().Name);
            }
        }

        // 2. 若无解析器命中，回退到支持搜歌的 IOnDemandSourceProvider 做精确元数据匹配并试听。
        var onDemandSources = await _library.GetEnabledSourcesByModeAsync(SourceCatalogMode.OnDemand, budget.Token).ConfigureAwait(false);
        string searchText = string.IsNullOrWhiteSpace(music.Author)
            ? music.Title
            : $"{music.Author} {music.Title}".Trim();

        foreach (var source in onDemandSources)
        {
            budget.Token.ThrowIfCancellationRequested();
            if (source.Id == excludeSourceId || !source.IncludeInGlobalSearch) continue;
            var descriptor = _library.GetProviderDescriptor(source);
            if (descriptor?.Capabilities.EffectiveOnDemand.SearchTracks != true) continue;
            var provider = _library.TryGetOnDemandProvider(source);
            if (provider is null) continue;

            try
            {
                using var perSource = CancellationTokenSource.CreateLinkedTokenSource(budget.Token);
                perSource.CancelAfter(TimeSpan.FromSeconds(8));
                var session = await _library.ConnectPluginSessionAsync(source, provider, perSource.Token).ConfigureAwait(false);
                OnDemandPage page;
                try
                {
                    page = await provider.SearchAsync(session, searchText, "track", cursor: null, pageSize: 8, perSource.Token).ConfigureAwait(false);
                }
                catch (WebDavException ex) when (ex.Code == "AuthenticationFailed")
                {
                    _library.ForgetPluginSession(source);
                    session = await _library.ConnectPluginSessionAsync(source, provider, perSource.Token).ConfigureAwait(false);
                    page = await provider.SearchAsync(session, searchText, "track", cursor: null, pageSize: 8, perSource.Token).ConfigureAwait(false);
                }
                var best = SelectBestMetadataMatch(page.Items, music.Title, music.Author);
                if (best is null) continue;

                return await OpenFromOnDemandProviderAsync(source, provider, music, best.Id, best.ExtraMetaJson,
                    best.IsLiveStream, quality, budget.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { throw; }
            catch (WebDavException ex) when (ex.Code is "PlaybackRequestFailed" or "PluginFeatureDeferred") { throw; }
            catch (Exception ex)
            {
                _logger.LogDebug("在线源 {SourceId} 搜索匹配失败: {Type}", source.Id, ex.GetType().Name);
            }
        }

        throw new WebDavException("ResourceMissing");
    }

    private (WebDavSource Source, RemotePlaybackTarget Target, WebDavEntry Entry,
        Func<long?, long?, bool, CancellationToken, Task<WebDavResponse>> Opener) BuildResolverPlaybackSession(
        WebDavSource source,
        IStreamResolverProvider resolver,
        CatalogSession initialSession,
        ResolvedMediaStream initialMedia,
        Music music,
        OnlineStreamMetadataQuery query)
    {
        initialMedia.ValidatePlayback();
        bool isLive = initialMedia.IsLiveStream;
        string extension = ResolveExtension(initialMedia.Extension, music.Extension);
        CatalogSession? latestSession = initialSession;

        var expiring = new ExpiringStreamOpener(
            resolveStream: async (reason, ct) =>
            {
                var session = await _library.ConnectPluginSessionAsync(source, resolver, ct).ConfigureAwait(false);
                Volatile.Write(ref latestSession, session);
                var resolved = await resolver.ResolveByMetadataAsync(session, query, ct).ConfigureAwait(false)
                    ?? throw new WebDavException("ResourceMissing");
                resolved.ValidatePlayback();
                return resolved;
            },
            openResolved: (media, start, end, foreground, ct) =>
            {
                var session = Volatile.Read(ref latestSession) ?? throw new WebDavException("SourceUnavailable");
                return resolver.OpenResolvedMediaAsync(session, media, start, end, foreground, ct);
            },
            onAuthenticationFailed: () => _library.ForgetPluginSession(source),
            initialStream: initialMedia);

        string qualityKey = string.IsNullOrWhiteSpace(query.PreferredQuality) ? "auto" : query.PreferredQuality;
        string resourceId = $"resolver:{source.Id}:{source.EffectiveProviderId}:{music.Author}:{music.Title}:{qualityKey}";
        var target = new RemotePlaybackTarget(
            SourceId: source.Id,
            ProviderId: source.EffectiveProviderId,
            TrackHref: resourceId,
            ResourceIdentity: resourceId,
            Extension: extension,
            Length: isLive ? -1 : initialMedia.Length,
            ETag: "",
            Modified: isLive ? null : initialMedia.Modified,
            IsEphemeral: true,
            IsLiveStream: isLive,
            PreferredQuality: query.PreferredQuality ?? "",
            Title: music.Title,
            Artist: music.Author,
            Album: music.Album,
            DurationMs: music.Duration.TotalMilliseconds,
            CanSeek: !isLive && initialMedia.CanSeek);

        var entry = new WebDavEntry(
            Href: resourceId,
            Name: music.Title,
            IsDirectory: false,
            Length: isLive ? -1 : initialMedia.Length,
            ETag: "",
            Modified: isLive ? null : initialMedia.Modified);

        return (source, target, entry, expiring.OpenAsync);
    }

    internal static OnDemandItem? SelectBestMetadataMatch(IReadOnlyList<OnDemandItem> candidates, string title, string artist)
    {
        if (candidates.Count == 0) return null;
        string targetTitle = NormalizeMatchText(title);
        string targetArtist = NormalizeMatchText(artist);
        if (targetTitle.Length == 0) return null;

        OnDemandItem? best = null;
        int bestScore = 0;

        foreach (var item in candidates)
        {
            if (!item.IsPlayable || item.IsLiveStream) continue;
            string itemTitle = NormalizeMatchText(item.Title);
            string itemArtist = NormalizeMatchText(string.IsNullOrEmpty(item.Artist) ? item.Subtitle : item.Artist);
            if (itemTitle.Length == 0) continue;

            int score = 0;
            if (itemTitle == targetTitle) score += 60;
            else if (itemTitle.Contains(targetTitle, StringComparison.Ordinal) || targetTitle.Contains(itemTitle, StringComparison.Ordinal)) score += 35;
            else continue;

            if (targetArtist.Length > 0 && itemArtist.Length > 0)
            {
                if (itemArtist == targetArtist) score += 40;
                else if (itemArtist.Contains(targetArtist, StringComparison.Ordinal) || targetArtist.Contains(itemArtist, StringComparison.Ordinal)) score += 25;
            }

            if (score > bestScore)
            {
                bestScore = score;
                best = item;
            }
        }

        return bestScore >= 60 ? best : null;
    }

    private static string NormalizeMatchText(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return string.Empty;
        Span<char> buffer = stackalloc char[Math.Min(value.Length, 160)];
        int written = 0;
        foreach (char c in value)
        {
            if (written >= buffer.Length) break;
            if (char.IsLetterOrDigit(c))
                buffer[written++] = char.ToLowerInvariant(c);
        }
        return new string(buffer[..written]);
    }

    private string? ResolveRequestedQuality(string? itemOverride)
    {
        string chosen = !string.IsNullOrWhiteSpace(itemOverride) ? itemOverride.Trim().ToLowerInvariant() : PreferredQuality;
        return chosen is "" or "auto" ? null : chosen;
    }

    private static string ResolveExtension(string? streamExt, string? trackExt)
    {
        string ext = !string.IsNullOrWhiteSpace(streamExt) ? streamExt.Trim() : (trackExt ?? string.Empty).Trim();
        if (ext.Length == 0) return ".mp3";
        return ext.StartsWith('.') ? ext : "." + ext;
    }
}
