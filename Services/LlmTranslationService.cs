using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Windows.Security.Credentials;
using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.Services.Llm;

namespace WinUIMusicPlayer.Services;

public interface ILlmCredentialStore
{
    Task<string?> GetApiKeyAsync(string profileId, CancellationToken token = default);
    Task SetApiKeyAsync(string profileId, string? apiKey, CancellationToken token = default);
}

internal sealed class WindowsVaultLlmCredentialStore : ILlmCredentialStore
{
    private const string VaultResource = "OriginalSoundPlayer.Llm";

    public Task<string?> GetApiKeyAsync(string profileId, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(profileId)) return Task.FromResult<string?>(null);
        try
        {
            var credential = new PasswordVault().Retrieve(VaultResource, profileId);
            credential.RetrievePassword();
            return Task.FromResult(string.IsNullOrWhiteSpace(credential.Password) ? null : credential.Password);
        }
        catch (Exception ex) when (ex is COMException or UnauthorizedAccessException || ex.HResult == unchecked((int)0x80070490))
        {
            return Task.FromResult<string?>(null);
        }
    }

    public Task SetApiKeyAsync(string profileId, string? apiKey, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(profileId)) throw new ArgumentException("Profile id is required.", nameof(profileId));
        var vault = new PasswordVault();
        try
        {
            var old = vault.Retrieve(VaultResource, profileId);
            vault.Remove(old);
        }
        catch (Exception ex) when (ex is COMException or UnauthorizedAccessException || ex.HResult == unchecked((int)0x80070490)) { }

        if (!string.IsNullOrWhiteSpace(apiKey))
            vault.Add(new PasswordCredential(VaultResource, profileId, apiKey.Trim()));
        return Task.CompletedTask;
    }
}

/// <summary>
/// 大模型配置与歌词翻译门面。配置文件只保存端点和偏好，API 密钥由 Windows PasswordVault 保存；
/// 译文默认写入独立可重建缓存，支持 5 套主流协议、分级熔断与外部协调器异步调度。
/// </summary>
public sealed class LlmTranslationService : ILlmTranslationService, IDisposable
{
    private readonly ILogger<LlmTranslationService> _logger;
    private readonly Lyrics.LyricsParser _parser;
    private readonly LlmTranslationCache _cache;
    private readonly LlmProtocolClient _client;
    private readonly ILlmCredentialStore _credentials;
    private readonly LlmCircuitBreaker _breaker;
    private readonly Func<string> _settingsPathProvider;
    private readonly SemaphoreSlim _configGate = new(1, 1);
    private readonly SemaphoreSlim _legacyAutoGate = new(1, 1);

    private LlmSettingsFile? _settings;
    private string? _settingsPath;
    private bool _disposed;

    public event EventHandler? SettingsChanged;

    public bool HandlesBackgroundScheduling => true;
    public string? LastManualError { get; private set; }
    internal string? CurrentTargetLanguage => Volatile.Read(ref _currentTargetLanguage);
    private string? _currentTargetLanguage;

    [ActivatorUtilitiesConstructor]
    public LlmTranslationService(
        ILogger<LlmTranslationService> logger,
        Lyrics.LyricsParser parser,
        LlmTranslationCache cache)
        : this(logger, parser, cache, client: null, credentialStore: null, settingsPathProvider: null, clock: null) { }

    internal LlmTranslationService(
        ILogger<LlmTranslationService> logger,
        Lyrics.LyricsParser parser,
        LlmTranslationCache cache,
        LlmProtocolClient? client = null,
        ILlmCredentialStore? credentialStore = null,
        Func<string>? settingsPathProvider = null,
        Func<DateTimeOffset>? clock = null)
    {
        _logger = logger;
        _parser = parser;
        _cache = cache;
        _client = client ?? new LlmProtocolClient();
        _credentials = credentialStore ?? new WindowsVaultLlmCredentialStore();
        _breaker = new LlmCircuitBreaker(clock);
        _settingsPathProvider = settingsPathProvider ?? GetDefaultSettingsPath;
    }

    public async Task<LlmSettingsFile> GetSettingsAsync(CancellationToken token = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        await _configGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (_settings is not null) return Clone(_settings);
            _settingsPath ??= _settingsPathProvider();
            LlmSettingsFile? loaded = null;
            if (File.Exists(_settingsPath))
            {
                try
                {
                    if (new FileInfo(_settingsPath).Length <= 256 * 1024)
                    {
                        string text = await File.ReadAllTextAsync(_settingsPath, token).ConfigureAwait(false);
                        loaded = JsonSerializer.Deserialize(text, LlmSettingsJsonContext.Default.LlmSettingsFile);
                    }
                }
                catch (JsonException ex)
                {
                    PreserveCorrupt(_settingsPath);
                    _logger.LogWarning(ex, "读取大模型配置失败，将使用默认配置");
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    _logger.LogWarning(ex, "读取大模型配置失败，将使用默认配置");
                }
            }
            _settings = Normalize(loaded ?? new(), strictValidation: false);
            UpdateCurrentTargetLanguage(_settings);
            return Clone(_settings);
        }
        finally
        {
            _configGate.Release();
        }
    }

    public async Task SaveAsync(LlmSettingsFile settings, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ObjectDisposedException.ThrowIf(_disposed, this);
        LlmSettingsFile normalized = Normalize(Clone(settings), strictValidation: true);
        string path = _settingsPath ??= _settingsPathProvider();
        await _configGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            string temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                string json = JsonSerializer.Serialize(normalized, LlmSettingsJsonContext.Default.LlmSettingsFile);
                await File.WriteAllTextAsync(temporary, json, new UTF8Encoding(false), token).ConfigureAwait(false);
                File.Move(temporary, path, overwrite: true);
                _settings = normalized;
                UpdateCurrentTargetLanguage(normalized);
            }
            finally
            {
                if (File.Exists(temporary))
                {
                    try { File.Delete(temporary); } catch (IOException) { }
                }
            }
        }
        finally
        {
            _configGate.Release();
        }
        _breaker.ResetGlobal();
        _client.ClearDowngradeCache();
        SettingsChanged?.Invoke(this, EventArgs.Empty);
    }

    public Task<string?> GetApiKeyAsync(string profileId, CancellationToken token = default)
        => _credentials.GetApiKeyAsync(profileId, token);

    public async Task SetApiKeyAsync(string profileId, string? apiKey, CancellationToken token = default)
    {
        await _credentials.SetApiKeyAsync(profileId, apiKey, token).ConfigureAwait(false);
        _breaker.ResetGlobal();
        SettingsChanged?.Invoke(this, EventArgs.Empty);
    }

    public async Task<string?> TryGetCachedTranslationAsync(Music music, LyricsDocument document, CancellationToken token = default)
        => (await TryGetCachedTranslationWithLanguageAsync(music, document, token).ConfigureAwait(false)).TranslationLrc;

    public async Task<(string? TranslationLrc, string? TargetLanguage)> TryGetCachedTranslationWithLanguageAsync(
        Music music, LyricsDocument document, CancellationToken token = default)
    {
        if (_disposed || string.IsNullOrWhiteSpace(document.Original.Content) || !string.IsNullOrWhiteSpace(document.TranslationLrc))
            return (null, null);
        LlmSettingsFile settings = await GetSettingsAsync(token).ConfigureAwait(false);
        LlmProviderProfile? profile = GetActiveProfile(settings);
        if (profile is null || string.IsNullOrWhiteSpace(profile.TargetLanguage)) return (null, null);

        try
        {
            var prepared = LyricsTranslationPipeline.Prepare(_parser, document, music.Duration.TotalMilliseconds,
                profile.TargetLanguage, skipSameLanguage: false, token);
            if (prepared is null) return (null, null);
            string? lrc = _cache.TryGet(prepared.OriginalHash, profile.TargetLanguage)?.TranslationLrc;
            return lrc is null ? (null, null) : (lrc, profile.TargetLanguage);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "读取 LLM 缓存译文失败: {Title}", music.Title);
            return (null, null);
        }
    }

    public async Task<string?> TranslateAsync(Music music, LyricsDocument document, CancellationToken token = default)
    {
        if (_disposed || string.IsNullOrWhiteSpace(document.Original.Content) || !string.IsNullOrWhiteSpace(document.TranslationLrc))
            return null;
        LlmSettingsFile settings = await GetSettingsAsync(token).ConfigureAwait(false);
        LlmProviderProfile? profile = GetActiveProfile(settings);
        if (profile is null || !profile.Enabled || string.IsNullOrWhiteSpace(profile.Model))
            return null;

        PreparedLyricTranslation? prepared = LyricsTranslationPipeline.Prepare(
            _parser, document, music.Duration.TotalMilliseconds, profile.TargetLanguage, skipSameLanguage: true, token);
        if (prepared is null || prepared.SkippedSameLanguage || prepared.UniqueLines.Count == 0)
            return null;

        if (_cache.TryGet(prepared.OriginalHash, profile.TargetLanguage) is { } cached)
            return cached.TranslationLrc;

        await _legacyAutoGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            return await TranslateAutoPreparedAsync(music, prepared, profile, token).ConfigureAwait(false);
        }
        finally
        {
            _legacyAutoGate.Release();
        }
    }

    internal async Task<string?> TranslateAutoPreparedAsync(
        Music music,
        PreparedLyricTranslation prepared,
        LlmProviderProfile profile,
        CancellationToken token)
    {
        if (_disposed || !profile.Enabled || string.IsNullOrWhiteSpace(profile.Model))
            return null;
        string trackKey = BuildTrackKey(prepared.OriginalHash, profile.TargetLanguage);
        if (!_breaker.CanAutoTranslate(trackKey, profile.DailyAutoLimit, out _))
            return null;

        string? apiKey = await _credentials.GetApiKeyAsync(profile.Id, token).ConfigureAwait(false);
        try
        {
            string lrc = await LyricsTranslationPipeline.TranslatePreparedAsync(
                _client, profile, apiKey, music, prepared, token).ConfigureAwait(false);
            _cache.Save(prepared.OriginalHash, profile.TargetLanguage, profile.Model, lrc);
            _breaker.RecordSuccess(trackKey, countTowardDailyQuota: true);
            return lrc;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            throw;
        }
        catch (LlmTranslationException ex)
        {
            _breaker.RecordFailure(trackKey, ex, isAuto: true);
            _logger.LogWarning("自动歌词翻译失败 [{Kind}] ({Title}): {Message}", ex.Kind, music.Title, ex.Message);
            if (ex.Kind is LlmFailureKind.AuthOrAccountFatal or LlmFailureKind.ConfigurationFatal or LlmFailureKind.RateLimited)
                SettingsChanged?.Invoke(this, EventArgs.Empty);
            return null;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            var wrapped = new LlmTranslationException(LlmFailureKind.Transient, LlmErrorClassifier.SanitizeMessage(ex.Message, apiKey), innerException: ex);
            _breaker.RecordFailure(trackKey, wrapped, isAuto: true);
            _logger.LogWarning(ex, "自动歌词翻译出现未预期错误: {Title}", music.Title);
            return null;
        }
    }

    /// <summary>手动翻译允许覆盖现有译文，跳过同语种屏蔽与每日限额。</summary>
    public async Task<string?> TranslateManuallyAsync(Music music, LyricsDocument document, CancellationToken token = default)
    {
        LastManualError = null;
        if (_disposed || string.IsNullOrWhiteSpace(document.Original.Content)) return null;
        LlmSettingsFile settings = await GetSettingsAsync(token).ConfigureAwait(false);
        LlmProviderProfile? profile = GetActiveProfile(settings);
        if (profile is null || string.IsNullOrWhiteSpace(profile.Model))
        {
            LastManualError = "No LLM model configured.";
            return null;
        }

        string? apiKey = await _credentials.GetApiKeyAsync(profile.Id, token).ConfigureAwait(false);
        string trackKey = string.Empty;
        try
        {
            PreparedLyricTranslation? prepared = LyricsTranslationPipeline.Prepare(
                _parser, document, music.Duration.TotalMilliseconds, profile.TargetLanguage, skipSameLanguage: false, token);
            if (prepared is null || prepared.UniqueLines.Count == 0)
            {
                LastManualError = "No translatable lyric lines.";
                return null;
            }
            trackKey = BuildTrackKey(prepared.OriginalHash, profile.TargetLanguage);
            string lrc = await LyricsTranslationPipeline.TranslatePreparedAsync(
                _client, profile, apiKey, music, prepared, token).ConfigureAwait(false);
            _cache.Save(prepared.OriginalHash, profile.TargetLanguage, profile.Model, lrc);
            _breaker.RecordSuccess(trackKey, countTowardDailyQuota: false);
            return lrc;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            throw;
        }
        catch (LlmTranslationException ex)
        {
            LastManualError = ex.Message;
            _breaker.RecordFailure(trackKey, ex, isAuto: false);
            _logger.LogWarning("手动歌词翻译失败 [{Kind}] ({Title}): {Message}", ex.Kind, music.Title, ex.Message);
            return null;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            LastManualError = LlmErrorClassifier.SanitizeMessage(ex.Message, apiKey);
            _logger.LogWarning(ex, "手动歌词翻译失败: {Title}", music.Title);
            return null;
        }
    }

    internal async Task<LlmConnectionTestResult> TestConnectionAsync(LlmProviderProfile profile, string? overrideApiKey = null, CancellationToken token = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        LlmProviderProfile copy = CloneProfile(profile);
        NormalizeProfile(copy, strictValidation: false);
        string? apiKey = !string.IsNullOrWhiteSpace(overrideApiKey)
            ? overrideApiKey
            : await _credentials.GetApiKeyAsync(copy.Id, token).ConfigureAwait(false);
        LlmConnectionTestResult result = await _client.TestConnectionAsync(copy, apiKey, token).ConfigureAwait(false);
        if (result.Success)
        {
            _breaker.ResetGlobal();
            SettingsChanged?.Invoke(this, EventArgs.Empty);
        }
        return result;
    }

    internal async Task<IReadOnlyList<string>> ListModelsAsync(LlmProviderProfile profile, string? overrideApiKey = null, CancellationToken token = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        LlmProviderProfile copy = CloneProfile(profile);
        NormalizeProfile(copy, strictValidation: false);
        string? apiKey = !string.IsNullOrWhiteSpace(overrideApiKey)
            ? overrideApiKey
            : await _credentials.GetApiKeyAsync(copy.Id, token).ConfigureAwait(false);
        return await _client.ListModelsAsync(copy, apiKey, token).ConfigureAwait(false);
    }

    internal async Task SetAutoEnabledQuickAsync(bool enabled, CancellationToken token = default)
    {
        LlmSettingsFile settings = await GetSettingsAsync(token).ConfigureAwait(false);
        LlmProviderProfile? active = GetActiveProfile(settings);
        if (active is null || active.Enabled == enabled) return;
        active.Enabled = enabled;
        await SaveAsync(settings, token).ConfigureAwait(false);
    }

    internal LlmCircuitStatus GetCircuitStatus(int dailyLimit) => _breaker.GetStatus(dailyLimit);
    internal bool CanAutoTranslate(string originalHash, string targetLanguage, int dailyLimit, out string? blockedReason)
        => _breaker.CanAutoTranslate(BuildTrackKey(originalHash, targetLanguage), dailyLimit, out blockedReason);
    internal LlmTranslationCacheEntry? TryGetCacheEntry(string originalHash, string targetLanguage)
        => _cache.TryGet(originalHash, targetLanguage);
    internal void SaveCacheEntry(string originalHash, string targetLanguage, string model, string translationLrc)
        => _cache.Save(originalHash, targetLanguage, model, translationLrc);
    internal LlmCacheStats GetCacheStats() => _cache.GetStats();
    internal void ClearCache()
    {
        _cache.Clear();
        _breaker.ClearTrackCooldowns();
        SettingsChanged?.Invoke(this, EventArgs.Empty);
    }
    internal void ResetCircuitBreaker()
    {
        _breaker.ResetGlobal();
        _client.ClearDowngradeCache();
        SettingsChanged?.Invoke(this, EventArgs.Empty);
    }

    internal static LlmProviderProfile? GetActiveProfile(LlmSettingsFile settings)
        => settings.Profiles.FirstOrDefault(x => x is not null && x.Id == settings.ActiveProfileId)
           ?? settings.Profiles.FirstOrDefault(x => x is not null);

    private void UpdateCurrentTargetLanguage(LlmSettingsFile settings)
        => Volatile.Write(ref _currentTargetLanguage, GetActiveProfile(settings)?.TargetLanguage);

    private static string BuildTrackKey(string originalHash, string targetLanguage)
        => $"{originalHash}|{LlmTranslationCache.NormalizeTargetLanguageKey(targetLanguage)}";

    private static LlmSettingsFile Normalize(LlmSettingsFile value, bool strictValidation)
    {
        bool migratingFromV1 = value.SchemaVersion < 2;
        value.Profiles ??= [];
        if (value.Profiles.Count == 0) value.Profiles.Add(new());
        for (int index = 0; index < value.Profiles.Count; index++)
        {
            value.Profiles[index] ??= new();
            LlmProviderProfile profile = value.Profiles[index];
            if (migratingFromV1 && !profile.Enabled)
                profile.SaveTranslationFile = false;
            NormalizeProfile(profile, strictValidation);
        }
        if (value.Profiles.All(x => x.Id != value.ActiveProfileId))
            value.ActiveProfileId = value.Profiles[0].Id;
        value.SchemaVersion = 2;
        return value;
    }

    private static void NormalizeProfile(LlmProviderProfile profile, bool strictValidation)
    {
        profile.Id = string.IsNullOrWhiteSpace(profile.Id) ? Guid.NewGuid().ToString("N") : profile.Id.Trim();
        profile.Name = string.IsNullOrWhiteSpace(profile.Name) ? profile.Id : profile.Name.Trim();
        if (!Enum.IsDefined(profile.Protocol)) profile.Protocol = LlmApiProtocol.OpenAi;

        if (string.IsNullOrWhiteSpace(profile.BaseUrl))
        {
            profile.BaseUrl = profile.Protocol switch
            {
                LlmApiProtocol.Anthropic => "https://api.anthropic.com/v1",
                LlmApiProtocol.GoogleGemini => "https://generativelanguage.googleapis.com/v1beta",
                LlmApiProtocol.AzureOpenAi => "https://your-resource.openai.azure.com",
                _ => "https://api.openai.com/v1"
            };
        }
        else
        {
            profile.BaseUrl = profile.BaseUrl.Trim();
        }

        if (strictValidation)
        {
            LlmUrlHelper.ValidateBaseUri(profile);
        }
        else
        {
            string probe = profile.BaseUrl.EndsWith('#') ? profile.BaseUrl[..^1].TrimEnd() : profile.BaseUrl;
            if (!Uri.TryCreate(probe, UriKind.Absolute, out Uri? uri) || uri.Scheme is not ("http" or "https"))
                profile.BaseUrl = "https://api.openai.com/v1";
        }

        profile.Model = profile.Model?.Trim() ?? string.Empty;
        profile.TargetLanguage = string.IsNullOrWhiteSpace(profile.TargetLanguage) ? "简体中文" : profile.TargetLanguage.Trim();
        profile.ThinkingLevel = profile.ThinkingLevel is "off" or "low" or "medium" or "high"
            ? profile.ThinkingLevel
            : "off";
        profile.ApiVersion = string.IsNullOrWhiteSpace(profile.ApiVersion) ? "2024-10-21" : profile.ApiVersion.Trim();
        profile.DwellSeconds = Math.Clamp(profile.DwellSeconds, 1, 15);
        profile.DailyAutoLimit = Math.Clamp(profile.DailyAutoLimit, 0, 10000);
        profile.MaxOutputTokens = LlmProviderProfile.NormalizeMaxOutputTokens(profile.MaxOutputTokens);
    }

    private static string GetDefaultSettingsPath()
    {
        try
        {
            string docs = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
            if (!string.IsNullOrWhiteSpace(docs))
                return Path.Combine(docs, "OriginalSoundPlayer", "Settings", "Llm.json");
        }
        catch { }
        return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "OriginalSoundPlayer", "Settings", "Llm.json");
    }

    private static void PreserveCorrupt(string path)
    {
        try { if (File.Exists(path)) File.Move(path, $"{path}.corrupt-{Guid.NewGuid():N}"); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private static LlmSettingsFile Clone(LlmSettingsFile source) => JsonSerializer.Deserialize(
        JsonSerializer.Serialize(source, LlmSettingsJsonContext.Default.LlmSettingsFile),
        LlmSettingsJsonContext.Default.LlmSettingsFile)!;

    private static LlmProviderProfile CloneProfile(LlmProviderProfile source) => JsonSerializer.Deserialize(
        JsonSerializer.Serialize(source, LlmSettingsJsonContext.Default.LlmProviderProfile),
        LlmSettingsJsonContext.Default.LlmProviderProfile)!;

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _client.Dispose();
        _configGate.Dispose();
        _legacyAutoGate.Dispose();
    }
}
