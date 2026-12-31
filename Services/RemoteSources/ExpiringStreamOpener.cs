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
        return new((reason, token) => resolve(track.Href, getQuality?.Invoke(), metadata, reason, token), open, forget);
    }

    public async Task<WebDavResponse> OpenAsync(long? start, long? end, bool foreground, CancellationToken token)
    {
        var descriptor = await GetOrRefreshAsync(previous: null, reason: "play", token).ConfigureAwait(false);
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
