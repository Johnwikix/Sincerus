#nullable enable
using System;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.Services.WebDav;

namespace WinUIMusicPlayer.Services.RemoteSources;

/// <summary>
/// 缓存单曲的 ResolvedMediaStream，并在临近过期（&lt;30s）或上游返回 401/403/410 时
/// 以单飞门闩自动回调插件刷新临时直链后透明重试一次。
/// </summary>
internal sealed class ExpiringStreamOpener(
    Func<string, CancellationToken, Task<ResolvedMediaStream>> resolveStream,
    Func<ResolvedMediaStream, long?, long?, bool, CancellationToken, Task<WebDavResponse>> openResolved,
    Action? onAuthenticationFailed = null,
    TimeProvider? clock = null,
    ResolvedMediaStream? initialStream = null)
{
    private static readonly TimeSpan RefreshLeadTime = TimeSpan.FromSeconds(30);
    private readonly SemaphoreSlim _refreshGate = new(1, 1);
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private volatile ResolvedMediaStream? _current = initialStream;

    // Stored versions keep the provider's opaque id and resolver metadata, never a resolved URL.
    internal static ExpiringStreamOpener ForStoredTrack(WebDavSource source, RemoteTrack track,
        Func<string?>? getQuality,
        Func<string, string?, string, string, CancellationToken, Task<ResolvedMediaStream>> resolve,
        Func<ResolvedMediaStream, long?, long?, bool, CancellationToken, Task<WebDavResponse>> open,
        Action? forget = null)
    {
        if (source.Id <= 0 || track.SourceId != source.Id || string.IsNullOrEmpty(track.Href))
            throw new WebDavException("SourceUnavailable");
        string metadata = track.SeenRun == "ondemand" ? track.ParentHref ?? "" : "";
        if (metadata.Length == 0 && track.ResourcePath?.StartsWith('{') == true)
            metadata = track.ResourcePath;
        string? preference = getQuality?.Invoke();
        // GetOrRefreshAsync serializes calls. Only the successful initial resolution selects a tier.
        string? lockedQuality = null;
        return new(async (reason, token) =>
        {
            if (reason == "expired")
                return await resolve(track.Href, lockedQuality, metadata, reason, token).ConfigureAwait(false);
            var media = await resolve(track.Href, preference, metadata, reason, token).ConfigureAwait(false);
            // A successful concrete candidate is stamped by OnlineQualityFallback. An empty
            // tier means the plugin's default won, even if an explicit preference failed first.
            lockedQuality = media.Quality.Length > 0 ? media.Quality : preference == "auto" ? "auto" : null;
            return media;
        }, open, forget);
    }

    public async Task<WebDavResponse> OpenAsync(long? start, long? end, bool foreground, CancellationToken token)
    {
        var descriptor = await GetOrRefreshAsync(previous: null, reason: "play", token).ConfigureAwait(false);
        descriptor.ValidatePlayback();
        try
        {
            return await openResolved(descriptor, start, end, foreground, token).ConfigureAwait(false);
        }
        catch (WebDavException ex) when (IsLikelyExpired(ex))
        {
            // A rejected anonymous CDN URL needs refreshing, but does not invalidate the account.
            if (ex.Code == "AuthenticationFailed")
                onAuthenticationFailed?.Invoke();

            var refreshed = await GetOrRefreshAsync(previous: descriptor, reason: "expired", token).ConfigureAwait(false);
            try
            {
                return await openResolved(refreshed, start, end, foreground, token).ConfigureAwait(false);
            }
            catch (WebDavException retryEx) when (retryEx.Code == "AuthenticationFailed")
            {
                onAuthenticationFailed?.Invoke();
                throw;
            }
        }
    }

    private async Task<ResolvedMediaStream> GetOrRefreshAsync(ResolvedMediaStream? previous, string reason, CancellationToken token)
    {
        var existing = _current;
        if (previous is null && existing is not null && !IsNearExpiry(existing))
            return existing;

        await _refreshGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            existing = _current;
            if (previous is null && existing is not null && !IsNearExpiry(existing))
                return existing;
            if (previous is not null && existing is not null && !ReferenceEquals(existing, previous) && !IsNearExpiry(existing))
                return existing;

            // A proactive renewal has the same byte-offset constraints as a rejected URL.
            if (existing is not null) reason = "expired";
            ResolvedMediaStream next;
            try
            {
                next = await resolveStream(reason, token).ConfigureAwait(false);
            }
            catch (WebDavException ex) when (ex.Code == "AuthenticationFailed")
            {
                onAuthenticationFailed?.Invoke();
                next = await resolveStream(reason, token).ConfigureAwait(false);
            }
            next.ValidatePlayback();
            if (existing is not null &&
                (existing.Length > 0 && next.Length > 0 && existing.Length != next.Length ||
                 existing.Quality.Length != 0 && next.Quality.Length != 0 &&
                    !existing.Quality.Equals(next.Quality, StringComparison.OrdinalIgnoreCase) ||
                 existing.CanSeek && !next.CanSeek))
                throw new WebDavException("ResourceChanged");
            if (existing is not null && (next.Length <= 0 || next.Quality.Length == 0))
                next = next with
                {
                    Length = next.Length > 0 ? next.Length : existing.Length,
                    Quality = next.Quality.Length != 0 ? next.Quality : existing.Quality
                };
            _current = next;
            return next;
        }
        finally
        {
            _refreshGate.Release();
        }
    }

    private bool IsNearExpiry(ResolvedMediaStream stream) =>
        stream.ExpiresAtUtc is { } expires && _clock.GetUtcNow() + RefreshLeadTime >= expires;

    private static bool IsLikelyExpired(WebDavException ex) =>
        ex.Code == "AuthenticationFailed" ||
        ex.Status is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden or HttpStatusCode.Gone;
}

internal static class PlaybackMediaValidation
{
    internal static void ValidatePlayback(this ResolvedMediaStream media)
    {
        if (!string.IsNullOrWhiteSpace(media.Method) && !media.Method.Trim().Equals("GET", StringComparison.OrdinalIgnoreCase))
            throw new WebDavException("InvalidDirectoryResponse");
        if (media.IsHls || media.Extension.TrimStart('.').Equals("m3u8", StringComparison.OrdinalIgnoreCase) ||
            Uri.UnescapeDataString(media.Url.AbsolutePath).EndsWith(".m3u8", StringComparison.OrdinalIgnoreCase))
            throw new WebDavException("PluginFeatureDeferred");
    }
}
