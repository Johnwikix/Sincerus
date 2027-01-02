using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Net.Http.Headers;
using System.Threading;
using System.Threading.Tasks;
using WinUIMusicPlayer.Services.RemoteSources;
using WinUIMusicPlayer.Services.SourcePlugins;

namespace WinUIMusicPlayer.Services.Lyrics;

/// <summary>复用音乐来源网络边界。请求仅允许到用户确认的公开 HTTPS 域名，不跟随重定向。</summary>
internal sealed class LyricsPluginTransport : IDisposable
{
    private readonly Lazy<HostHttpProxy> _proxy = new(static () => new HostHttpProxy());
    // 自动搜索和手动查询可并发访问同一域名的限流状态。
    private readonly ConcurrentDictionary<string, long> _retryAt = new(StringComparer.OrdinalIgnoreCase);
    private static readonly Dictionary<string, string> Headers = new()
    {
        ["User-Agent"] = $"Sincerus/{typeof(LyricsPluginTransport).Assembly.GetName().Version} (https://github.com/Johnwikix/Sincerus)",
    };
    private static readonly SourceConnectionContext Anonymous = new(new(),
        new Dictionary<string, string>(), new Dictionary<string, string>(), "", "");

    internal bool IsThrottled(string host) =>
        _retryAt.TryGetValue(host, out long retryAt) && retryAt > Environment.TickCount64;

    internal async Task<(int Status, string Body)> GetAsync(Uri uri, CancellationToken token)
    {
        var response = await _proxy.Value.SendPluginApiRequestAsync(
            new PluginHttpRequestDto { Url = uri.AbsoluteUri, FollowRedirects = false, Method = "GET", Headers = Headers },
            new MusicSourcePermissions(false, false, [uri.IdnHost], false, []),
            Anonymous, supportsCertificatePinning: false, token).ConfigureAwait(false);
        if (response.Status is 429 or 503 &&
            response.Headers.TryGetValue("Retry-After", out string? value) &&
            RetryConditionHeaderValue.TryParse(value, out var retry))
        {
            var delay = retry.Delta ?? (retry.Date.GetValueOrDefault() - DateTimeOffset.UtcNow);
            long until = Environment.TickCount64 + Math.Max(0, (long)delay.TotalMilliseconds)
                + Random.Shared.Next(100, 500);
            ExtendThrottle(uri.IdnHost, until);
        }
        return (response.Status, response.Text);
    }

    // A later reply to an overlapping request must not shorten an active Retry-After window.
    internal void ExtendThrottle(string host, long until) =>
        _retryAt.AddOrUpdate(host, static (_, deadline) => deadline,
            static (_, current, deadline) => Math.Max(current, deadline), until);

    public void Dispose()
    {
        if (_proxy.IsValueCreated) _proxy.Value.Dispose();
    }
}
