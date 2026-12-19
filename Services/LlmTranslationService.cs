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

internal sealed record LlmActiveSettingsSnapshot(
    long Generation,
    bool FeatureEnabled,
    bool Enabled,
    bool SaveTranslationFile,
    string? TargetLanguage,
    string? ProfileId,
    string? Model);

internal sealed class WindowsVaultLlmCredentialStore : ILlmCredentialStore
{
    private const string VaultResource = "OriginalSoundPlayer.Llm";
    private const int HResultElementNotFound = unchecked((int)0x80070490);

    public Task<string?> GetApiKeyAsync(string profileId, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(profileId)) return Task.FromResult<string?>(null);
        return Task.Run<string?>(() =>
        {
            token.ThrowIfCancellationRequested();
            try
            {
                var credential = new PasswordVault().Retrieve(VaultResource, profileId);
                credential.RetrievePassword();
                return string.IsNullOrWhiteSpace(credential.Password) ? null : credential.Password;
            }
            catch (Exception ex) when (ex.HResult == HResultElementNotFound)
            {
                return null;
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                throw new LlmTranslationException(
                    LlmFailureKind.ConfigurationFatal,
                    $"Failed to access Windows Credential Manager: {ex.Message}",
                    innerException: ex)
                {
                    ErrorCode = LlmErrorCode.VaultAccessFailed
                };
            }
        }, token);
    }

    public Task SetApiKeyAsync(string profileId, string? apiKey, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(profileId)) throw new ArgumentException("Profile id is required.", nameof(profileId));
        return Task.Run(() =>
        {
            token.ThrowIfCancellationRequested();
            try
            {
                var vault = new PasswordVault();
                try
                {
                    var old = vault.Retrieve(VaultResource, profileId);
                    vault.Remove(old);
                }
                catch (Exception ex) when (ex.HResult == HResultElementNotFound) { }

                if (!string.IsNullOrWhiteSpace(apiKey))
                    vault.Add(new PasswordCredential(VaultResource, profileId, apiKey.Trim()));
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                throw new LlmTranslationException(
                    LlmFailureKind.ConfigurationFatal,
                    $"Failed to update Windows Credential Manager: {ex.Message}",
                    innerException: ex)
                {
                    ErrorCode = LlmErrorCode.VaultAccessFailed
                };
            }
        }, token);
    }
}

/// <summary>
/// 大模型配置与歌词翻译门面。配置文件只保存端点和偏好，API 密钥由 Windows PasswordVault 保存；
/// 译文默认写入独立可重建缓存，支持 5 套主流协议、分级熔断与外部协调器异步调度。
/// </summary>
public sealed class LlmTranslationService : ILlmTranslationService, IDisposable
{
    internal const int MaxSettingsBytes = 256 * 1024;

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
    private long _settingsGeneration;
    private LlmActiveSettingsSnapshot _activeSnapshot = new(0, false, false, false, null, null, null);

    public event EventHandler? SettingsChanged;

    public bool IsFeatureReady => CurrentActiveSnapshot is { FeatureEnabled: true } s && !string.IsNullOrWhiteSpace(s.Model);
    public bool HandlesBackgroundScheduling => true;
    public LlmFailureKind LastManualErrorKind { get; private set; }
    public string? LastManualError { get; private set; }
    public string? LastManualErrorResourceKey { get; private set; }
    public string[] LastManualErrorArgs { get; private set; } = [];
    internal LlmErrorCode LoadWarningCode { get; private set; }
    internal LlmActiveSettingsSnapshot CurrentActiveSnapshot => Volatile.Read(ref _activeSnapshot);
    internal string? CurrentTargetLanguage => CurrentActiveSnapshot.TargetLanguage;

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
        _settingsPathProvider = settingsPathProvider ?? GetDefaultSettingsPath;
        _breaker = new LlmCircuitBreaker(clock, GetQuotaStatePath);
    }

    public async Task<LlmSettingsFile> GetSettingsAsync(CancellationToken token = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        await _configGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (_settings is not null) return Clone(_settings);
            string path = _settingsPath ??= _settingsPathProvider();
            var (loaded, loadWarning) = await Task.Run(() => ReadSettingsFromDisk(path), token).ConfigureAwait(false);
            LoadWarningCode = loadWarning;
            _settings = Normalize(loaded ?? new(), strictValidation: false);
            UpdateActiveSnapshot(_settings, bumpGeneration: false);
            return Clone(_settings);
        }
        finally
        {
            _configGate.Release();
        }
    }

    private (LlmSettingsFile? Loaded, LlmErrorCode Warning) ReadSettingsFromDisk(string path)
    {
        _breaker.EnsureQuotaLoaded();
        if (!File.Exists(path))
            return (null, LlmErrorCode.None);

        try
        {
            long length = new FileInfo(path).Length;
            if (length > MaxSettingsBytes)
            {
                _logger.LogWarning("大模型配置文件大小 {Bytes} 字节超过 {Limit} 字节上限，已跳过读取并回退默认配置。", length, MaxSettingsBytes);
                return (null, LlmErrorCode.SettingsTooLarge);
            }
            string text = File.ReadAllText(path, Encoding.UTF8);
            var parsed = JsonSerializer.Deserialize(text, LlmSettingsJsonContext.Default.LlmSettingsFile);
            return (parsed, LlmErrorCode.None);
        }
        catch (JsonException ex)
        {
            PreserveCorrupt(path);
            _logger.LogWarning(ex, "读取大模型配置失败，将使用默认配置");
            return (null, LlmErrorCode.None);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            _logger.LogWarning(ex, "读取大模型配置失败，将使用默认配置");
            return (null, LlmErrorCode.None);
        }
    }

    public Task SaveAsync(LlmSettingsFile settings, CancellationToken token = default)
        => SaveWithCredentialsAsync(settings, credentialUpdates: null, deletedProfileIds: null, token);

    internal async Task SaveWithCredentialsAsync(
        LlmSettingsFile settings,
        IReadOnlyDictionary<string, string?>? credentialUpdates,
        IReadOnlyCollection<string>? deletedProfileIds,
        CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ObjectDisposedException.ThrowIf(_disposed, this);
        LlmSettingsFile normalized = Normalize(Clone(settings), strictValidation: true);
        string json = JsonSerializer.Serialize(normalized, LlmSettingsJsonContext.Default.LlmSettingsFile);
        if (Encoding.UTF8.GetByteCount(json) > MaxSettingsBytes)
        {
            throw new LlmTranslationException(
                LlmFailureKind.ConfigurationFatal,
                "LLM settings file exceeds the 256 KiB size limit.")
            {
                ErrorCode = LlmErrorCode.SettingsTooLarge
            };
        }

        var mutations = new Dictionary<string, string?>(StringComparer.Ordinal);
        if (credentialUpdates is not null)
        {
            foreach (var pair in credentialUpdates)
            {
                if (!string.IsNullOrWhiteSpace(pair.Key) && normalized.Profiles.Any(x => x.Id == pair.Key))
                    mutations[pair.Key] = string.IsNullOrWhiteSpace(pair.Value) ? null : pair.Value.Trim();
            }
        }
        if (deletedProfileIds is not null)
        {
            foreach (string deletedId in deletedProfileIds)
            {
                if (!string.IsNullOrWhiteSpace(deletedId) && normalized.Profiles.All(x => x.Id != deletedId))
                    mutations[deletedId] = null;
            }
        }

        string path = _settingsPath ??= _settingsPathProvider();
        await _configGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            string? directory = Path.GetDirectoryName(path);
            if (!string.IsNullOrWhiteSpace(directory))
                Directory.CreateDirectory(directory);
            string temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                await File.WriteAllTextAsync(temporary, json, new UTF8Encoding(false), token).ConfigureAwait(false);

                if (mutations.Count > 0)
                {
                    var previousKeys = new Dictionary<string, string?>(mutations.Count, StringComparer.Ordinal);
                    foreach (string profileId in mutations.Keys)
                    {
                        previousKeys[profileId] = await _credentials.GetApiKeyAsync(profileId, token).ConfigureAwait(false);
                    }

                    var appliedIds = new List<string>(mutations.Count);
                    try
                    {
                        foreach (var pair in mutations)
                        {
                            if (pair.Value is null && previousKeys[pair.Key] is null)
                                continue;
                            appliedIds.Add(pair.Key);
                            await _credentials.SetApiKeyAsync(pair.Key, pair.Value, token).ConfigureAwait(false);
                        }
                        token.ThrowIfCancellationRequested();
                        File.Move(temporary, path, overwrite: true);
                    }
                    catch (Exception failure)
                    {
                        List<Exception>? rollbackErrors = null;
                        for (int i = appliedIds.Count - 1; i >= 0; i--)
                        {
                            string id = appliedIds[i];
                            try
                            {
                                await _credentials.SetApiKeyAsync(id, previousKeys[id], CancellationToken.None).ConfigureAwait(false);
                            }
                            catch (Exception rollbackEx) when (rollbackEx is not OutOfMemoryException)
                            {
                                rollbackErrors ??= [failure];
                                rollbackErrors.Add(rollbackEx);
                            }
                        }
                        if (rollbackErrors is not null)
                            throw new AggregateException("Failed to roll back LLM credential changes after save failure.", rollbackErrors);
                        throw;
                    }
                }
                else
                {
                    token.ThrowIfCancellationRequested();
                    File.Move(temporary, path, overwrite: true);
                }

                _settings = normalized;
                LoadWarningCode = LlmErrorCode.None;
                UpdateActiveSnapshot(normalized, bumpGeneration: true);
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

    public Task SetApiKeyAsync(string profileId, string? apiKey, CancellationToken token = default)
        => SetApiKeyCoreAsync(profileId, apiKey, notify: true, token);

    internal async Task SetApiKeyCoreAsync(string profileId, string? apiKey, bool notify, CancellationToken token = default)
    {
        await _credentials.SetApiKeyAsync(profileId, apiKey, token).ConfigureAwait(false);
        _breaker.ResetGlobal();
        _client.ClearDowngradeCache();
        if (notify)
            SettingsChanged?.Invoke(this, EventArgs.Empty);
    }

    public async Task<string?> TryGetCachedTranslationAsync(Music music, LyricsDocument document, CancellationToken token = default)
        => (await TryGetCachedTranslationWithLanguageAsync(music, document, token).ConfigureAwait(false)).TranslationLrc;

    public async Task<(string? TranslationLrc, string? TargetLanguage)> TryGetCachedTranslationWithLanguageAsync(
        Music music, LyricsDocument document, CancellationToken token = default)
    {
        if (!string.IsNullOrWhiteSpace(document.TranslationLrc))
            return (null, null);
        var (lrc, lang, _) = await TryGetCachedTranslationEntryAsync(music, document, token).ConfigureAwait(false);
        return (lrc, lang);
    }

    public async Task<(string? TranslationLrc, string? TargetLanguage, bool IsManualOverride)> TryGetCachedTranslationEntryAsync(
        Music music, LyricsDocument document, CancellationToken token = default)
    {
        if (_disposed || string.IsNullOrWhiteSpace(document.Original.Content))
            return (null, null, false);
        LlmSettingsFile settings = await GetSettingsAsync(token).ConfigureAwait(false);
        LlmProviderProfile? profile = GetActiveProfile(settings);
        if (profile is null || string.IsNullOrWhiteSpace(profile.TargetLanguage)) return (null, null, false);

        try
        {
            var prepared = LyricsTranslationPipeline.Prepare(_parser, document, music.Duration.TotalMilliseconds,
                profile.TargetLanguage, skipSameLanguage: false, token);
            if (prepared is null) return (null, null, false);
            LlmTranslationCacheEntry? entry = _cache.TryGet(prepared.OriginalHash, profile.TargetLanguage);
            if (entry is null) return (null, null, false);
            if (!string.IsNullOrWhiteSpace(document.TranslationLrc) && !entry.IsManualOverride)
                return (null, null, false);
            return (entry.TranslationLrc, profile.TargetLanguage, entry.IsManualOverride);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "读取 LLM 缓存译文失败: {Title}", music.Title);
            return (null, null, false);
        }
    }

    public async Task<string?> TranslateAsync(Music music, LyricsDocument document, CancellationToken token = default)
    {
        if (_disposed || string.IsNullOrWhiteSpace(document.Original.Content) || !string.IsNullOrWhiteSpace(document.TranslationLrc))
            return null;
        LlmSettingsFile settings = await GetSettingsAsync(token).ConfigureAwait(false);
        LlmProviderProfile? profile = GetActiveProfile(settings);
        if (!settings.FeatureEnabled || profile is null || !profile.Enabled || string.IsNullOrWhiteSpace(profile.Model))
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
        if (_disposed || !CurrentActiveSnapshot.FeatureEnabled || !profile.Enabled || string.IsNullOrWhiteSpace(profile.Model))
            return null;
        string trackKey = BuildTrackKey(prepared.OriginalHash, profile.TargetLanguage);
        if (!_breaker.CanAutoTranslate(trackKey, profile.DailyAutoLimit, out _))
            return null;

        string? apiKey = null;
        try
        {
            LlmUrlHelper.ValidateBaseUri(profile);
            if (IsSavedKeyAllowedForOrigin(profile))
                apiKey = await _credentials.GetApiKeyAsync(profile.Id, token).ConfigureAwait(false);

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
    public Task<string?> TranslateManuallyAsync(Music music, LyricsDocument document, CancellationToken token = default)
        => TranslateManuallyAsync(music, document, markAsManualOverride: false, token);

    internal async Task<string?> TranslateManuallyAsync(
        Music music,
        LyricsDocument document,
        bool markAsManualOverride,
        CancellationToken token = default)
    {
        ClearManualError();
        if (_disposed || string.IsNullOrWhiteSpace(document.Original.Content)) return null;
        LlmSettingsFile settings = await GetSettingsAsync(token).ConfigureAwait(false);
        if (!settings.FeatureEnabled)
        {
            SetManualError(LlmFailureKind.ConfigurationFatal, LlmErrorCode.FeatureDisabled, "AI lyrics translation is disabled.");
            return null;
        }
        LlmProviderProfile? profile = GetActiveProfile(settings);
        if (profile is null || string.IsNullOrWhiteSpace(profile.Model))
        {
            SetManualError(LlmFailureKind.ConfigurationFatal, LlmErrorCode.ModelRequired, "No LLM model configured.");
            return null;
        }

        string? apiKey = null;
        string trackKey = string.Empty;
        try
        {
            LlmUrlHelper.ValidateBaseUri(profile);
            if (IsSavedKeyAllowedForOrigin(profile))
                apiKey = await _credentials.GetApiKeyAsync(profile.Id, token).ConfigureAwait(false);

            PreparedLyricTranslation? prepared = LyricsTranslationPipeline.Prepare(
                _parser, document, music.Duration.TotalMilliseconds, profile.TargetLanguage, skipSameLanguage: false, token);
            if (prepared is null || prepared.UniqueLines.Count == 0)
            {
                SetManualError(LlmFailureKind.ContentOrFormatFailure, LlmErrorCode.NoTranslatableLyrics, "No translatable lyric lines.");
                return null;
            }
            trackKey = BuildTrackKey(prepared.OriginalHash, profile.TargetLanguage);
            string lrc = await LyricsTranslationPipeline.TranslatePreparedAsync(
                _client, profile, apiKey, music, prepared, token).ConfigureAwait(false);
            _cache.Save(prepared.OriginalHash, profile.TargetLanguage, profile.Model, lrc, isManualOverride: markAsManualOverride);
            _breaker.RecordSuccess(trackKey, countTowardDailyQuota: false);
            return lrc;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            throw;
        }
        catch (LlmTranslationException ex)
        {
            SetManualError(ex.Kind, ex.ErrorCode, ex.Message, ex.ErrorArgs);
            _breaker.RecordFailure(trackKey, ex, isAuto: false);
            _logger.LogWarning("手动歌词翻译失败 [{Kind}] ({Title}): {Message}", ex.Kind, music.Title, ex.Message);
            return null;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            SetManualError(LlmFailureKind.Transient, LlmErrorCode.None, LlmErrorClassifier.SanitizeMessage(ex.Message, apiKey));
            _logger.LogWarning(ex, "手动歌词翻译失败: {Title}", music.Title);
            return null;
        }
    }

    internal async Task<LlmConnectionTestResult> TestConnectionAsync(
        LlmProviderProfile profile,
        string? overrideApiKey = null,
        CancellationToken token = default,
        bool useExplicitApiKey = false)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        LlmProviderProfile copy = CloneProfile(profile);
        try
        {
            NormalizeProfile(copy, strictValidation: true);
        }
        catch (LlmTranslationException ex)
        {
            return new(false, ex.Kind, ex.Message, 0, ex.ErrorCode, ex.ErrorArgs);
        }

        string? apiKey = useExplicitApiKey
            ? (string.IsNullOrWhiteSpace(overrideApiKey) ? null : overrideApiKey.Trim())
            : (!string.IsNullOrWhiteSpace(overrideApiKey)
                ? overrideApiKey.Trim()
                : (IsSavedKeyAllowedForOrigin(copy)
                    ? await _credentials.GetApiKeyAsync(copy.Id, token).ConfigureAwait(false)
                    : null));
        LlmConnectionTestResult result = await _client.TestConnectionAsync(copy, apiKey, token).ConfigureAwait(false);
        if (result.Success)
        {
            _breaker.ResetGlobal();
            SettingsChanged?.Invoke(this, EventArgs.Empty);
        }
        return result;
    }

    internal async Task<IReadOnlyList<string>> ListModelsAsync(
        LlmProviderProfile profile,
        string? overrideApiKey = null,
        CancellationToken token = default,
        bool useExplicitApiKey = false)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        LlmProviderProfile copy = CloneProfile(profile);
        NormalizeProfile(copy, strictValidation: true);
        string? apiKey = useExplicitApiKey
            ? (string.IsNullOrWhiteSpace(overrideApiKey) ? null : overrideApiKey.Trim())
            : (!string.IsNullOrWhiteSpace(overrideApiKey)
                ? overrideApiKey.Trim()
                : (IsSavedKeyAllowedForOrigin(copy)
                    ? await _credentials.GetApiKeyAsync(copy.Id, token).ConfigureAwait(false)
                    : null));
        return await _client.ListModelsAsync(copy, apiKey, token).ConfigureAwait(false);
    }

    internal async Task SetFeatureEnabledQuickAsync(bool enabled, CancellationToken token = default)
    {
        LlmSettingsFile settings = await GetSettingsAsync(token).ConfigureAwait(false);
        if (settings.FeatureEnabled == enabled) return;
        settings.FeatureEnabled = enabled;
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

    internal static bool IsSavedKeyAllowedForOrigin(LlmProviderProfile profile)
    {
        if (!LlmUrlHelper.TryGetNormalizedOrigin(profile.BaseUrl, out string currentOrigin))
            return false;
        if (string.IsNullOrWhiteSpace(profile.ApiKeyBoundOrigin))
            return true;
        return string.Equals(profile.ApiKeyBoundOrigin, currentOrigin, StringComparison.OrdinalIgnoreCase);
    }

    private void UpdateActiveSnapshot(LlmSettingsFile settings, bool bumpGeneration)
    {
        long gen = bumpGeneration
            ? Interlocked.Increment(ref _settingsGeneration)
            : Volatile.Read(ref _settingsGeneration);
        LlmProviderProfile? active = GetActiveProfile(settings);
        Volatile.Write(ref _activeSnapshot, new LlmActiveSettingsSnapshot(
            gen,
            settings.FeatureEnabled,
            settings.FeatureEnabled && active?.Enabled == true,
            active?.SaveTranslationFile == true,
            active?.TargetLanguage,
            active?.Id,
            active?.Model));
    }

    private void ClearManualError()
    {
        LastManualErrorKind = LlmFailureKind.None;
        LastManualError = null;
        LastManualErrorResourceKey = null;
        LastManualErrorArgs = [];
    }

    private void SetManualError(LlmFailureKind kind, LlmErrorCode code, string fallback, string[]? args = null)
    {
        LastManualErrorKind = kind;
        LastManualError = fallback;
        LastManualErrorResourceKey = LlmErrorClassifier.GetErrorCodeResourceKey(code);
        LastManualErrorArgs = args ?? [];
    }

    private string GetQuotaStatePath()
    {
        string settingsPath = _settingsPath ?? _settingsPathProvider();
        string? directory = Path.GetDirectoryName(settingsPath);
        return Path.Combine(string.IsNullOrWhiteSpace(directory) ? AppContext.BaseDirectory : directory, "LlmQuota.json");
    }

    private static string BuildTrackKey(string originalHash, string targetLanguage)
        => $"{originalHash}|{LlmTranslationCache.NormalizeTargetLanguageKey(targetLanguage)}";

    private static LlmSettingsFile Normalize(LlmSettingsFile value, bool strictValidation)
    {
        bool migratingFromV1 = value.SchemaVersion < 2;
        bool migratingFromV2 = value.SchemaVersion < 3;
        value.Profiles ??= [];
        if (value.Profiles.Count == 0) value.Profiles.Add(new());
        var seenIds = new HashSet<string>(StringComparer.Ordinal);
        for (int index = 0; index < value.Profiles.Count; index++)
        {
            value.Profiles[index] ??= new();
            LlmProviderProfile profile = value.Profiles[index];
            if (migratingFromV1 && !profile.Enabled)
                profile.SaveTranslationFile = false;
            NormalizeProfile(profile, strictValidation);
            if (!seenIds.Add(profile.Id))
            {
                if (strictValidation)
                {
                    throw new LlmTranslationException(
                        LlmFailureKind.ConfigurationFatal,
                        $"Duplicate LLM profile id '{profile.Id}'.")
                    {
                        ErrorCode = LlmErrorCode.DuplicateProfileId
                    };
                }
                string uniqueId;
                do { uniqueId = Guid.NewGuid().ToString("N")[..12]; }
                while (!seenIds.Add(uniqueId));
                profile.Id = uniqueId;
                profile.ApiKeyBoundOrigin = string.Empty;
            }
        }
        if (value.Profiles.All(x => x.Id != value.ActiveProfileId))
            value.ActiveProfileId = value.Profiles[0].Id;
        if (migratingFromV2 && GetActiveProfile(value)?.Enabled == true)
            value.FeatureEnabled = true;
        value.SchemaVersion = 3;
        return value;
    }

    private static void NormalizeProfile(LlmProviderProfile profile, bool strictValidation)
    {
        profile.Id = string.IsNullOrWhiteSpace(profile.Id) ? Guid.NewGuid().ToString("N")[..12] : profile.Id.Trim();
        profile.Name = string.IsNullOrWhiteSpace(profile.Name) ? profile.Id : profile.Name.Trim();
        if (!Enum.IsDefined(profile.Protocol)) profile.Protocol = LlmApiProtocol.OpenAi;

        profile.BaseUrl = profile.BaseUrl?.Trim() ?? string.Empty;
        profile.ApiKeyBoundOrigin = profile.ApiKeyBoundOrigin?.Trim() ?? string.Empty;

        if (strictValidation)
        {
            LlmUrlHelper.ValidateBaseUri(profile);
        }
        else if (string.IsNullOrWhiteSpace(profile.ApiKeyBoundOrigin) &&
                 LlmUrlHelper.TryGetNormalizedOrigin(profile.BaseUrl, out string loadedOrigin))
        {
            profile.ApiKeyBoundOrigin = loadedOrigin;
        }

        profile.Model = profile.Model?.Trim() ?? string.Empty;
        profile.TargetLanguage = string.IsNullOrWhiteSpace(profile.TargetLanguage) ? "简体中文" : profile.TargetLanguage.Trim();
        profile.ThinkingLevel = profile.ThinkingLevel is "off" or "auto" or "low" or "medium" or "high"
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

    internal static LlmSettingsFile Clone(LlmSettingsFile source) => JsonSerializer.Deserialize(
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
