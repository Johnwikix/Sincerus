#nullable enable
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.Services.WebDav;

namespace WinUIMusicPlayer.Services.RemoteSources;

/// <summary>
/// 在线点播与已入库点播共用的音质解析回退循环：仅在单曲该档位明确不可用（TrackUnavailable）时尝试下一档。
/// 单档可重新认证一次，持续认证失败、网络、限流、主机策略或取消错误立即中止，避免掩盖真实故障。
/// </summary>
internal static class OnlineQualityFallback
{
    internal static async Task<(ResolvedMediaStream Stream, string? ResolvedQuality)> ResolveStreamAsync(
        IReadOnlyList<string>? supportedQualities,
        string? requestedQuality,
        bool isLiveStream,
        Func<string?, CancellationToken, Task<ResolvedMediaStream>> resolveOne,
        CancellationToken token,
        Func<CancellationToken, Task>? reauthenticate = null)
    {
        async Task<ResolvedMediaStream> ResolveCandidateAsync(string? candidate)
        {
            try { return await resolveOne(candidate, token).ConfigureAwait(false); }
            catch (WebDavException ex) when (ex.Code == "AuthenticationFailed" && reauthenticate != null)
            {
                token.ThrowIfCancellationRequested();
                await reauthenticate(token).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                return await resolveOne(candidate, token).ConfigureAwait(false);
            }
        }

        token.ThrowIfCancellationRequested();
        if (isLiveStream)
        {
            string? liveQuality = string.IsNullOrWhiteSpace(requestedQuality) ||
                string.Equals(requestedQuality, OnlineAudioQuality.Auto, StringComparison.OrdinalIgnoreCase)
                ? null : requestedQuality.Trim().ToLowerInvariant();
            var live = await ResolveCandidateAsync(liveQuality).ConfigureAwait(false);
            return (live, string.IsNullOrWhiteSpace(live.Quality) ? liveQuality : live.Quality);
        }

        var candidates = OnlineAudioQuality.BuildPlaybackCandidates(requestedQuality, supportedQualities);
        WebDavException? lastUnavailable = null;
        for (int i = 0; i < candidates.Count; i++)
        {
            token.ThrowIfCancellationRequested();
            string? candidate = candidates[i];
            try
            {
                var stream = await ResolveCandidateAsync(candidate).ConfigureAwait(false);
                string? resolved = !string.IsNullOrWhiteSpace(stream.Quality) ? stream.Quality : candidate;
                // Carry the successful candidate even when the plugin omitted its actual tier.
                if (string.IsNullOrWhiteSpace(stream.Quality) && resolved is not null)
                    stream = stream with { Quality = resolved };
                return (stream, resolved);
            }
            catch (WebDavException ex) when (ex.Code == "TrackUnavailable")
            {
                lastUnavailable = ex;
            }
        }
        throw lastUnavailable ?? new WebDavException("TrackUnavailable");
    }
}
