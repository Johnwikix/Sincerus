using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Lyricify.Lyrics.Searchers;
using Microsoft.Extensions.Logging;
using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.WebService;

namespace WinUIMusicPlayer.Services.Lyrics;

internal delegate Task<(string Lyrics, string Trans, LyricsSearchStatus Status)> LyricsLookup(Music music, CancellationToken token);
internal delegate Task<(int Status, string Body)> LyricsPluginRequest(Uri uri, CancellationToken token);

internal sealed record LyricsProvider(string Id, string Name, LyricsLookup Lookup,
    LyricsFormat? RequiredFormat = null, string? ManifestHash = null, string? Host = null)
{
    internal LyricsSearchCircuitBreaker Circuit { get; } = new(3, 600000);
    internal bool IsBuiltIn => ManifestHash is null;
}

internal readonly record struct LyricsProviderChoice(LyricsProvider Provider, bool Enabled);

/// <summary>启动后按需在后台读取一次插件，排序变化仅重建选择快照，不重置各来源的熔断状态。</summary>
public sealed class LyricsProviderCatalog
{
    private readonly Lazy<Task<LyricsProvider[]>> _catalog;
    private readonly Func<string, bool>? _isThrottled;
    private readonly Lock _gate = new();
    private OnlineLyricsPreference[]? _preferences;
    private LyricsProviderChoice[] _ordered = [];

    internal LyricsProviderCatalog(LrcService service, string directory, LyricsPluginRequest request, ILogger logger,
        Func<string, bool>? isThrottled = null)
    {
        _isThrottled = isThrottled;
        _catalog = new(() => Task.Run(() =>
        {
            var providers = new List<LyricsProvider>
            {
                new("qq-word", "QQ Music", service.GetWordLyricsAsync, LyricsFormat.Qrc),
                new("kugou-word", "Kugou", service.GetKugouWordLyricsAsync, LyricsFormat.Krc),
                new("netease-line", "NetEase Cloud Music", (music, token) => service.GetLyricsAsync(music, Searchers.Netease, token)),
                new("lrclib-line", "LRCLIB", service.GetLrcLibLyricsAsync),
            };
            LyricsPlugin.Load(directory, request, providers, logger);
            return providers.ToArray();
        }));
    }

    internal bool IsThrottled(LyricsProvider provider) =>
        provider.Host is { } host && _isThrottled?.Invoke(host) == true;

    internal async ValueTask<bool> IsEnabledAsync(LyricsProvider provider, LyricsProviderChoice[] original)
    {
        var current = await GetOrderedAsync().ConfigureAwait(false);
        if (ReferenceEquals(current, original)) return true;
        foreach (var choice in current)
            if (ReferenceEquals(provider, choice.Provider)) return choice.Enabled;
        return false;
    }

    internal async ValueTask<LyricsProviderChoice[]> GetOrderedAsync()
    {
        var providers = await _catalog.Value.ConfigureAwait(false);
        lock (_gate)
        {
            var preferences = AppSettings.OnlineLyricsProviders;
            if (ReferenceEquals(preferences, _preferences)) return _ordered;
            var remaining = new Dictionary<string, LyricsProvider>(StringComparer.Ordinal);
            foreach (var provider in providers) remaining.Add(provider.Id, provider);
            var choices = new List<LyricsProviderChoice>(providers.Length);
            foreach (var preference in preferences)
            {
                if (preference?.Id is null || !remaining.Remove(preference.Id, out var provider)) continue;
                choices.Add(new(provider, preference.Enabled && preference.ManifestHash == provider.ManifestHash));
            }
            foreach (var provider in providers)
                if (remaining.ContainsKey(provider.Id)) choices.Add(new(provider, provider.IsBuiltIn));
            _ordered = choices.ToArray();
            _preferences = preferences;
            return _ordered;
        }
    }
}
