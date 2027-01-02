using System;
using System.Collections.Generic;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.WebService;

namespace WinUIMusicPlayer.Services.Lyrics;

/// <summary>Automatic and explicit searches share cancellation, provider state and validated results.</summary>
public sealed class LyricsOnlineSearch(MusicDatabaseService database, LyricsProviderCatalog providers, LyricsParser parser, ILogger<LyricsOnlineSearch> logger) : IDisposable
{
    private readonly object _automaticLock = new();
    private CancellationTokenSource _automatic = new();
    private bool _disposed;
    public void CancelAutomaticSearch()
    {
        lock (_automaticLock)
        {
            if (_disposed) return;
            _automatic.Cancel();
            _automatic.Dispose();
            _automatic = new();
        }
    }
    public void Dispose()
    {
        lock (_automaticLock)
        {
            if (_disposed) return;
            _disposed = true;
            _automatic.Cancel();
            _automatic.Dispose();
        }
        _gate.Dispose(); // Host disposal follows ApplicationTasks.DrainAsync.
    }

    private static readonly TimeSpan ProviderTimeout = TimeSpan.FromSeconds(6);

    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Dictionary<string, LyricsSearchStateRecord> _external = new(StringComparer.OrdinalIgnoreCase);

    public async Task<LyricsDocument?> SearchAsync(Music music, bool force, CancellationToken token)
    {
        // 保留临时在线曲目的提供方身份。网络提供方只接收用于检索的元数据。
        string? externalKey = music.Id > 0 ? null : music.LocalTrackKey;
        music = new Music { Id = music.Id, Title = music.Title ?? "", Author = music.Author ?? "",
            Album = music.Album ?? "", Duration = music.Duration };
        string language = AppData.SystemLanguage;
        bool preferChineseTranslation = language.Equals("zh", StringComparison.OrdinalIgnoreCase)
            || language.StartsWith("zh-", StringComparison.OrdinalIgnoreCase);
        CancellationToken callerToken = token;
        CancellationTokenSource linked;
        lock (_automaticLock)
        {
            if (_disposed || (!force && !AppSettings.IsAutoLyricsEnabled)) return null;
            linked = CancellationTokenSource.CreateLinkedTokenSource(token, force ? CancellationToken.None : _automatic.Token);
        }
        using var searchLifetime = linked;
        token = linked.Token;
        bool acquired = false;
        try
        {
            await _gate.WaitAsync(token).ConfigureAwait(false);
            acquired = true;
            string metadataHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"v2:{music.Title.Length}:{music.Title}{music.Author.Length}:{music.Author}{music.Album.Length}:{music.Album}:{music.Duration.Ticks}")));
            LyricsDocument? fallback = null;
            var ordered = await providers.GetOrderedAsync().ConfigureAwait(false);
            foreach (var (provider, enabled) in ordered)
            {
                token.ThrowIfCancellationRequested();
                // 本地限流跳过没有实际请求，不能计作连续网络故障。
                if (!enabled || providers.IsThrottled(provider)) continue;
                string channel = provider.Id;
                // LRCLIB 只提供原文，调整顺序后它后面还可能有带中文译文的提供方。
                if (channel == "lrclib-line" && fallback is not null) continue;
                string hash = provider.ManifestHash is null ? metadataHash : metadataHash + ":" + provider.ManifestHash;
                string key = externalKey is null ? "" : externalKey + "|" + channel;
                int generation = 0;
                if (!force)
                {
                    var search = music.Id > 0 ? await database.Lyrics.GetSearchAsync(music.Id, channel).ConfigureAwait(false)
                        : _external.GetValueOrDefault(key);
                    token.ThrowIfCancellationRequested();
                    if (search?.QueryHash == hash && search.Status == "NoResult") continue;
                    if (!provider.Circuit.TryBegin(Environment.TickCount64, out generation)) continue;
                }
                LyricsSearchStatus? outcome = null;
                try
                {
                    using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
                    deadline.CancelAfter(ProviderTimeout);
                    var providerToken = deadline.Token;
                    // 手动搜索不会随设置变更取消，但不得再访问已撤销授权的插件。
                    if (force && !await providers.IsEnabledAsync(provider, ordered).ConfigureAwait(false)) continue;
                    var response = await provider.Lookup(music, providerToken).ConfigureAwait(false);
                    providerToken.ThrowIfCancellationRequested();
                    outcome = response.Status;
                    if (response.Status == LyricsSearchStatus.Found)
                    {
                        LyricsDocument document;
                        try { document = parser.Import(response.Lyrics, response.Trans, providerToken, preferredLanguage: language); }
                        catch (FormatException ex)
                        {
                            logger.LogWarning(ex, "Invalid provider translation: {Channel}", channel);
                            document = parser.Import(response.Lyrics, token: providerToken, preferredLanguage: language, extractEmbeddedTranslation: false);
                        }
                        if (!parser.HasLyrics(document, providerToken))
                        {
                            outcome = LyricsSearchStatus.NetworkError;
                            continue;
                        }
                        // 逐字请求也可能返回普通 LRC，不能让它抢占后续提供方的逐字候选。
                        if (provider.RequiredFormat is { } required && document.Original.Format != required)
                            outcome = LyricsSearchStatus.NoResult;
                        else
                        {
                            providerToken.ThrowIfCancellationRequested();
                            await RecordAsync(music.Id, key, channel, hash, "Found").ConfigureAwait(false);
                            token.ThrowIfCancellationRequested();
                            if (!preferChineseTranslation ||
                                LyricsLanguagePolicy.DetectLines(parser.GetAlignedTranslationLines(document, providerToken)) == LyricsLanguage.Mandarin)
                                return document;

                            // 按配置顺序寻找译文，首个可用结果用于回退。
                            fallback ??= document;
                        }
                    }
                    if (outcome == LyricsSearchStatus.NoResult)
                    {
                        providerToken.ThrowIfCancellationRequested();
                        await RecordAsync(music.Id, key, channel, hash, "NoResult").ConfigureAwait(false);
                    }
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
                catch (Exception ex)
                {
                    outcome = LyricsSearchStatus.NetworkError;
                    logger.LogWarning(ex, "Lyrics provider failed: {Channel}", channel);
                }
                finally { if (!force) provider.Circuit.Complete(generation, outcome, Environment.TickCount64); }
            }
            token.ThrowIfCancellationRequested();
            return fallback;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested && !callerToken.IsCancellationRequested) { return null; }
        finally { if (acquired) _gate.Release(); }
    }

    private Task RecordAsync(int id, string key, string channel, string hash, string status)
    {
        if (id > 0) return database.Lyrics.SetSearchAsync(id, channel, hash, status);
        if (_external.Count >= 900) _external.Clear();
        _external[key] = new() { Channel = channel, QueryHash = hash, Status = status };
        return Task.CompletedTask;
    }
}
