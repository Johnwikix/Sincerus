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

internal enum LlmCredentialState { Unchecked, Missing, Available, ReadFailed }

internal sealed record LlmActiveSettingsSnapshot(
    long Generation,
    bool FeatureEnabled,
    bool Enabled,
    bool SaveTranslationFile,
    string? TargetLanguage,
    string? ProfileId,
    string? Model,
    LlmCredentialState Credentials = LlmCredentialState.Unchecked,
    long AutoGeneration = 0,
    CancellationToken RequestToken = default,
    CancellationToken AutoToken = default)
{
    public bool HasRequiredCredentials => Credentials == LlmCredentialState.Available;
    public bool CredentialReadFailed => Credentials == LlmCredentialState.ReadFailed;
    public bool IsFeatureReady => FeatureEnabled && HasRequiredCredentials && !string.IsNullOrWhiteSpace(Model);
}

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
    private Task<LlmSettingsFile>? _initialSettingsRead;
    private long _credentialRevision;
    private string? _settingsPath;
    private readonly Lock _lifetimeGate = new();
    private volatile bool _disposed;
    private CancellationTokenSource _requestLifetime = new();
    private CancellationTokenSource _autoLifetime = new();
    private LlmActiveSettingsSnapshot _activeSnapshot;

    public event EventHandler? SettingsChanged;

    public bool IsFeatureReady => CurrentActiveSnapshot.IsFeatureReady;
    public bool HandlesBackgroundScheduling => true;
    (long Version, string? Target) ILlmTranslationService.CaptureTranslationState(int musicId) =>
        (TranslationCommitGate.Version(musicId), CurrentTargetLanguage ?? "简体中文");
    public LlmFailureKind LastManualErrorKind { get; private set; }
    public string? LastManualError { get; private set; }
    public string? LastManualErrorResourceKey { get; private set; }
    public string[] LastManualErrorArgs { get; private set; } = [];
    internal LlmErrorCode LoadWarningCode { get; private set; }
    internal LlmActiveSettingsSnapshot CurrentActiveSnapshot => Volatile.Read(ref _activeSnapshot);
    internal string? CurrentTargetLanguage => CurrentActiveSnapshot.TargetLanguage;
    string ILlmTranslationService.CurrentTargetLanguage => CurrentTargetLanguage ?? "简体中文";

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
        _activeSnapshot = new(0, false, false, false, null, null, null,
            RequestToken: _requestLifetime.Token, AutoToken: _autoLifetime.Token);
    }

    public async Task<LlmSettingsFile> GetSettingsAsync(CancellationToken token = default)
        => (await GetSettingsSnapshotAsync(token).ConfigureAwait(false)).Settings;

    internal async Task<(LlmSettingsFile Settings, LlmActiveSettingsSnapshot Snapshot)> GetSettingsSnapshotAsync(
        CancellationToken token = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        await _configGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            await EnsureLoadedLockedAsync(token).ConfigureAwait(false);
            return (Clone(_settings!), CurrentActiveSnapshot);
        }
        finally { _configGate.Release(); }
    }

    internal async Task InitializeAsync(CancellationToken token)
    {
        await _configGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (_settings is not null) return;
            await EnsureLoadedLockedAsync(token).ConfigureAwait(false);
        }
        finally { _configGate.Release(); }

        // 编辑器可能已在等待凭据时打开。通知回调允许重入读取配置。
        if (!_disposed && !token.IsCancellationRequested && IsFeatureReady)
            SettingsChanged?.Invoke(this, EventArgs.Empty);
    }

    private Task EnsureLoadedLockedAsync(CancellationToken token)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return _settings is null ? LoadInitialSettingsLockedAsync(token) : Task.CompletedTask;
    }

    private async Task LoadInitialSettingsLockedAsync(CancellationToken token)
    {
        var initial = CurrentActiveSnapshot;
        Task<LlmSettingsFile> read;
        lock (_lifetimeGate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            read = Task.Run(() => ReadInitialSettings(token), token);
            _initialSettingsRead = read;
        }
        try
        {
            var settings = await read.ConfigureAwait(false);
            if (!settings.FeatureEnabled) return;
            var active = GetActiveProfile(settings)!;
            var credentials = await ProbeCredentialsAsync(settings, active, token).ConfigureAwait(false);
            // 自动调度会在 UI 线程检查配额，启用前先在后台载入。
            if (active.Enabled)
                await Task.Run(_breaker.EnsureQuotaLoaded, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            PublishSettingsLocked(settings, credentials, false);
        }
        catch
        {
            Volatile.Write(ref _activeSnapshot, initial);
            throw;
        }
        finally
        {
            lock (_lifetimeGate) _initialSettingsRead = null;
        }
    }

    private LlmSettingsFile ReadInitialSettings(CancellationToken token)
    {
        var (loaded, warning) = ReadSettingsFromDisk();
        var settings = Normalize(loaded ?? new(), strictValidation: false);
        token.ThrowIfCancellationRequested();
        LoadWarningCode = warning;
        if (!settings.FeatureEnabled)
        {
            PublishSettingsLocked(settings, LlmCredentialState.Unchecked, false);
            return settings;
        }

        // 首曲缓存只需要语言。凭据和配额仍由配置锁保护，不提前开放翻译或改变请求令牌。
        var language = GetActiveProfile(settings)!.TargetLanguage;
        lock (_lifetimeGate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            Volatile.Write(ref _activeSnapshot, CurrentActiveSnapshot with { TargetLanguage = language });
        }
        return settings;
    }

    private async Task<string?> WaitForCacheLanguageAsync(CancellationToken token)
    {
        // 复用正在进行的读盘任务。切歌只取消本次等待，预热负责观察任务直到结束。
        Task<LlmSettingsFile>? read;
        lock (_lifetimeGate) read = _initialSettingsRead;
        if (read is not null)
        {
            await read.WaitAsync(token).ConfigureAwait(false);
            return _disposed ? null : CurrentTargetLanguage;
        }
        return CurrentTargetLanguage ?? (await GetSettingsSnapshotAsync(token).ConfigureAwait(false)).Snapshot.TargetLanguage;
    }

    private (LlmSettingsFile? Loaded, LlmErrorCode Warning) ReadSettingsFromDisk()
    {
        string path = _settingsPath ??= _settingsPathProvider();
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

    internal Task SaveWithCredentialsAsync(
        LlmSettingsFile settings,
        IReadOnlyDictionary<string, string?>? credentialUpdates,
        IReadOnlyCollection<string>? deletedProfileIds,
        CancellationToken token = default,
        bool preserveFeatureEnabled = false)
    {
        ArgumentNullException.ThrowIfNull(settings);
        return SaveCoreAsync(settings, credentialUpdates, deletedProfileIds, preserveFeatureEnabled, null, token);
    }

    private async Task SaveCoreAsync(LlmSettingsFile? settings, IReadOnlyDictionary<string, string?>? credentialUpdates,
        IReadOnlyCollection<string>? deletedProfileIds, bool preserveFeatureEnabled, bool? quickToggle, CancellationToken token)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        (CancellationTokenSource? Requests, CancellationTokenSource? Automatic) retired = default;
        await _configGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            // 卡片和弹窗仅提交各自拥有的字段，合并与落盘使用同一份最新配置。
            if (quickToggle.HasValue || preserveFeatureEnabled)
                await EnsureLoadedLockedAsync(token).ConfigureAwait(false);
            if (quickToggle == _settings?.FeatureEnabled && quickToggle.HasValue) return;
            var normalized = Normalize(Clone(settings ?? _settings!), strictValidation: !quickToggle.HasValue);
            if (quickToggle is bool enabled) normalized.FeatureEnabled = enabled;
            else if (preserveFeatureEnabled) normalized.FeatureEnabled = _settings!.FeatureEnabled;
            // 凭据读取可能同步完成，目录创建和原子替换都不能占用设置页线程。
            retired = await Task.Run(() => PersistLockedAsync(normalized, credentialUpdates, deletedProfileIds, token),
                token).ConfigureAwait(false);
        }
        finally { _configGate.Release(); }
        NotifySettingsChanged(retired);
    }

    private async Task<(CancellationTokenSource? Requests, CancellationTokenSource? Automatic)> PersistLockedAsync(
        LlmSettingsFile normalized, IReadOnlyDictionary<string, string?>? credentialUpdates,
        IReadOnlyCollection<string>? deletedProfileIds, CancellationToken token)
    {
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
        var active = GetActiveProfile(normalized)!;
        bool changedKey = mutations.TryGetValue(active.Id, out string? newKey);
        var credentials = changedKey
            ? GetCredentialState(active, newKey)
            : await ProbeCredentialsAsync(normalized, active, token).ConfigureAwait(false);
        if (normalized.FeatureEnabled && active.Enabled)
            _breaker.EnsureQuotaLoaded();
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

                _credentialRevision++;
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

            LoadWarningCode = LlmErrorCode.None;
            return PublishSettingsLocked(normalized, credentials, changedKey || _settings is null);
        }
        finally
        {
            if (File.Exists(temporary))
            {
                try { File.Delete(temporary); } catch (IOException) { }
            }
        }
    }

    private void NotifySettingsChanged((CancellationTokenSource? Requests, CancellationTokenSource? Automatic) retired)
    {
        // 取消回调可重入服务，不能占用配置锁。
        Retire(retired.Requests);
        Retire(retired.Automatic);
        if (_disposed) return;
        _breaker.ResetGlobal();
        _client.ClearDowngradeCache();
        SettingsChanged?.Invoke(this, EventArgs.Empty);
    }

    public Task<string?> GetApiKeyAsync(string profileId, CancellationToken token = default)
        => ReadSavedKeyAsync(profileId, null, token);

    internal async Task<bool> HasSavedApiKeyAsync(string profileId, CancellationToken token)
        => !string.IsNullOrWhiteSpace(await GetApiKeyAsync(profileId, token).ConfigureAwait(false));

    private async Task<string?> ResolveDraftKeyAsync(LlmProviderProfile draft, string? key, bool useExplicit, CancellationToken token)
    {
        if (useExplicit || !string.IsNullOrWhiteSpace(key))
            return string.IsNullOrWhiteSpace(key) ? null : key.Trim();
        return IsSavedKeyAllowedForOrigin(draft)
            ? await ReadSavedKeyAsync(draft.Id, draft, token).ConfigureAwait(false) : null;
    }

    // 设置窗口的状态查询可能很慢，不占用配置锁。写入失败后也可能发生过临时凭据替换，需一并作废。
    private async Task<string?> ReadSavedKeyAsync(string profileId, LlmProviderProfile? draft, CancellationToken token)
    {
        long revision;
        LlmSettingsFile? settings;
        LlmActiveSettingsSnapshot snapshot;
        await _configGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (draft is not null && _settings is null)
                await EnsureLoadedLockedAsync(token).ConfigureAwait(false);
            settings = _settings;
            snapshot = CurrentActiveSnapshot;
            revision = _credentialRevision;
            if (draft is not null && _settings is not null)
            {
                var saved = _settings.Profiles.Find(p => p.Id == profileId);
                if (saved is null || !IsSavedKeyAllowedForOrigin(saved) ||
                    !LlmUrlHelper.TryGetNormalizedOrigin(saved.BaseUrl, out string savedOrigin) ||
                    !LlmUrlHelper.TryGetNormalizedOrigin(draft.BaseUrl, out string draftOrigin) ||
                    savedOrigin != draftOrigin)
                    return null;
            }
        }
        finally { _configGate.Release(); }

        string? key = await _credentials.GetApiKeyAsync(profileId, token).ConfigureAwait(false);
        (CancellationTokenSource? Requests, CancellationTokenSource? Automatic)? retired = null;
        await _configGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            token.ThrowIfCancellationRequested();
            if (_disposed || revision != _credentialRevision || !ReferenceEquals(settings, _settings))
                throw new OperationCanceledException(token);
            if (settings is not null && settings.ActiveProfileId == profileId)
            {
                var current = CurrentActiveSnapshot;
                if (!ReferenceEquals(snapshot, current) && current.Credentials != GetCredentialState(GetActiveProfile(settings)!, key))
                    throw new OperationCanceledException(token);
                retired = RefreshCredentialStateLocked(settings, key);
            }
        }
        finally { _configGate.Release(); }
        if (retired is { } changed) NotifySettingsChanged(changed);
        return key;
    }

    private (CancellationTokenSource? Requests, CancellationTokenSource? Automatic)? RefreshCredentialStateLocked(
        LlmSettingsFile settings, string? key)
    {
        var credentials = GetCredentialState(GetActiveProfile(settings)!, key);
        return CurrentActiveSnapshot.Credentials == credentials
            ? null : PublishSettingsLocked(settings, credentials, false);
    }

    public Task SetApiKeyAsync(string profileId, string? apiKey, CancellationToken token = default)
        => SetApiKeyCoreAsync(profileId, apiKey, notify: true, token);

    internal async Task SetApiKeyCoreAsync(string profileId, string? apiKey, bool notify, CancellationToken token = default)
    {
        (CancellationTokenSource? Requests, CancellationTokenSource? Automatic) retired = default;
        await _configGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            await EnsureLoadedLockedAsync(token).ConfigureAwait(false);
            _credentialRevision++;
            await _credentials.SetApiKeyAsync(profileId, apiKey, token).ConfigureAwait(false);
            if (GetActiveProfile(_settings!) is { } active && active.Id == profileId)
            {
                retired = PublishSettingsLocked(_settings!, GetCredentialState(active, apiKey), true);
            }
        }
        finally { _configGate.Release(); }
        Retire(retired.Requests);
        Retire(retired.Automatic);
        if (_disposed) return;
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
        token.ThrowIfCancellationRequested();
        string? target = CurrentTargetLanguage ?? await WaitForCacheLanguageAsync(token).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(target)) return (null, null, false);

        try
        {
            string? originalHash = LyricsTranslationPipeline.ComputeCacheLookupHash(_parser, document, token);
            if (originalHash is null) return (null, null, false);
            bool manualOnly = !string.IsNullOrWhiteSpace(document.TranslationLrc);
            LlmTranslationCacheEntry? entry = _cache.TryGet(originalHash, target, manualOnly);
            token.ThrowIfCancellationRequested();
            if (entry is null || !LlmTranslationCache.MatchesSource(entry, document.TranslationLrc)) return (null, null, false);
            return (entry.TranslationLrc, target, entry.IsManualOverride);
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
        long commitVersion = TranslationCommitGate.Version(music.Id);
        if (_disposed || string.IsNullOrWhiteSpace(document.Original.Content) || !string.IsNullOrWhiteSpace(document.TranslationLrc))
            return null;
        var (settings, snapshot) = await GetSettingsSnapshotAsync(token).ConfigureAwait(false);
        LlmProviderProfile? profile = GetActiveProfile(settings);
        if (!snapshot.Enabled || profile is null || string.IsNullOrWhiteSpace(profile.Model))
            return null;

        PreparedLyricTranslation? prepared = LyricsTranslationPipeline.Prepare(
            _parser, document, music.Duration.TotalMilliseconds, profile.TargetLanguage, skipSameLanguage: true, token);
        if (prepared is null || prepared.SkippedSameLanguage || prepared.UniqueLines.Count == 0)
            return null;

        if (TryGetCacheEntry(prepared.OriginalHash, profile.TargetLanguage) is { } cached)
            return cached.TranslationLrc;

        await _legacyAutoGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            return await TranslateAutoPreparedAsync(music, prepared, profile, token, snapshot.AutoGeneration, commitVersion).ConfigureAwait(false);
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
        CancellationToken token,
        long? expectedGeneration = null,
        long? expectedCommitVersion = null)
    {
        var snapshot = CurrentActiveSnapshot;
        if (_disposed || !snapshot.Enabled || !profile.Enabled || string.IsNullOrWhiteSpace(profile.Model) ||
            expectedGeneration.HasValue && expectedGeneration != snapshot.AutoGeneration)
            return null;
        string trackKey = BuildTrackKey(prepared.OriginalHash, profile.TargetLanguage);
        long commitVersion = expectedCommitVersion ?? TranslationCommitGate.Version(music.Id);
        if (TranslationCommitGate.Version(music.Id) != commitVersion) return null;
        if (!_breaker.CanAutoTranslate(trackKey, profile.DailyAutoLimit, out _))
            return null;

        string? apiKey = null;
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, snapshot.AutoToken);
        try
        {
            apiKey = await ReadRequestKeyAsync(profile, snapshot.Generation, linked.Token).ConfigureAwait(false);
            if (TranslationCommitGate.Version(music.Id) != commitVersion) return null;
            string lrc = await LyricsTranslationPipeline.TranslatePreparedAsync(
                _client, profile, apiKey, music, prepared, linked.Token).ConfigureAwait(false);

            await _configGate.WaitAsync(linked.Token).ConfigureAwait(false);
            try
            {
                if (_disposed || snapshot.AutoGeneration != CurrentActiveSnapshot.AutoGeneration) return null;
                using var lease = await TranslationCommitGate.EnterAsync(linked.Token).ConfigureAwait(false);
                if (TranslationCommitGate.Version(music.Id) != commitVersion) return null;
                var write = _cache.Write(prepared.OriginalHash, profile.TargetLanguage, profile.Model, lrc, token: linked.Token);
                if (write == LlmCacheWriteResult.Rejected) return null;
                _breaker.RecordSuccess(trackKey, countTowardDailyQuota: true);
                if (write == LlmCacheWriteResult.TooLarge)
                {
                    // 译文本身有效，仍计费并供本次展示。文件超限时只冷却本曲，避免反复请求同一内容。
                    _breaker.RecordFailure(trackKey, new LlmTranslationException(LlmFailureKind.ContentOrFormatFailure,
                        "Serialized translation exceeds the cache size limit."), isAuto: true);
                    _logger.LogWarning("自动译文缓存超过文件大小限制，仅临时展示: {Title}", music.Title);
                }
                return lrc;
            }
            finally { _configGate.Release(); }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException && token.IsCancellationRequested)
        {
            throw new OperationCanceledException("Translation cancelled.", ex, token);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException && (_disposed || snapshot.AutoGeneration != CurrentActiveSnapshot.AutoGeneration))
        {
            return null;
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
        => (await TranslateManualCoreAsync(music, document, token, expectedGeneration: null).ConfigureAwait(false)).Translation;

    internal Task<(string? Translation, bool CacheWriteFailed)> TranslateForBatchAsync(
        Music music, LyricsDocument document, CancellationToken token, long expectedGeneration)
        => TranslateManualCoreAsync(music, document, token, expectedGeneration);

    private async Task<(string? Translation, bool CacheWriteFailed)> TranslateManualCoreAsync(
        Music music, LyricsDocument document, CancellationToken token, long? expectedGeneration)
    {
        ClearManualError();
        if (_disposed || string.IsNullOrWhiteSpace(document.Original.Content)) return default;
        var (settings, snapshot) = await GetSettingsSnapshotAsync(token).ConfigureAwait(false);
        if (expectedGeneration.HasValue && expectedGeneration != snapshot.Generation)
            return ReportSettingsChanged();
        if (!settings.FeatureEnabled)
        {
            SetManualError(LlmFailureKind.ConfigurationFatal, LlmErrorCode.FeatureDisabled, "AI lyrics translation is disabled.");
            return default;
        }
        LlmProviderProfile? profile = GetActiveProfile(settings);
        if (profile is null || string.IsNullOrWhiteSpace(profile.Model))
        {
            SetManualError(LlmFailureKind.ConfigurationFatal, LlmErrorCode.ModelRequired, "No LLM model configured.");
            return default;
        }

        string? apiKey = null;
        string trackKey = string.Empty;
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, snapshot.RequestToken);
        try
        {
            apiKey = await ReadRequestKeyAsync(profile, snapshot.Generation, linked.Token).ConfigureAwait(false);

            PreparedLyricTranslation? prepared = LyricsTranslationPipeline.Prepare(
                _parser, document, music.Duration.TotalMilliseconds, profile.TargetLanguage, skipSameLanguage: false, token);
            if (prepared is null || prepared.UniqueLines.Count == 0)
            {
                SetManualError(LlmFailureKind.ContentOrFormatFailure, LlmErrorCode.NoTranslatableLyrics, "No translatable lyric lines.");
                return default;
            }
            trackKey = BuildTrackKey(prepared.OriginalHash, profile.TargetLanguage);
            string lrc = await LyricsTranslationPipeline.TranslatePreparedAsync(
                _client, profile, apiKey, music, prepared, linked.Token).ConfigureAwait(false);
            await _configGate.WaitAsync(linked.Token).ConfigureAwait(false);
            try
            {
                if (_disposed || snapshot.Generation != CurrentActiveSnapshot.Generation) return ReportSettingsChanged();
                // 编辑器只生成草稿，只有右键显式覆盖才写入共享缓存。
                using var lease = await TranslationCommitGate.EnterAsync(linked.Token).ConfigureAwait(false);
                bool cacheWriteFailed = expectedGeneration.HasValue &&
                    !await Task.Run(() => _cache.Save(prepared.OriginalHash, profile.TargetLanguage, profile.Model, lrc,
                        isManualOverride: true, sourceTranslation: document.TranslationLrc ?? "", token: linked.Token),
                        linked.Token).ConfigureAwait(false);
                _breaker.RecordSuccess(trackKey, countTowardDailyQuota: false);
                return (lrc, cacheWriteFailed);
            }
            finally { _configGate.Release(); }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException && token.IsCancellationRequested)
        {
            throw new OperationCanceledException("Translation cancelled.", ex, token);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException && (_disposed || snapshot.Generation != CurrentActiveSnapshot.Generation))
        {
            return ReportSettingsChanged();
        }
        catch (LlmTranslationException ex)
        {
            SetManualError(ex.Kind, ex.ErrorCode, ex.Message, ex.ErrorArgs);
            _breaker.RecordFailure(trackKey, ex, isAuto: false);
            _logger.LogWarning("手动歌词翻译失败 [{Kind}] ({Title}): {Message}", ex.Kind, music.Title, ex.Message);
            return default;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            SetManualError(LlmFailureKind.Transient, LlmErrorCode.None, LlmErrorClassifier.SanitizeMessage(ex.Message, apiKey));
            _logger.LogWarning(ex, "手动歌词翻译失败: {Title}", music.Title);
            return default;
        }
    }

    private (string? Translation, bool CacheWriteFailed) ReportSettingsChanged()
    {
        SetManualError(LlmFailureKind.ConfigurationFatal, LlmErrorCode.SettingsChanged, "Translation settings changed.");
        return default;
    }

    // 取密钥时复核同一方案，避免旧端点取得刚换上的凭据。网络请求始终在锁外执行。
    private async Task<string?> ReadRequestKeyAsync(LlmProviderProfile profile, long generation, CancellationToken token)
    {
        LlmUrlHelper.ValidateBaseUri(profile);
        (CancellationTokenSource? Requests, CancellationTokenSource? Automatic)? retired = null;
        await _configGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var active = CurrentActiveSnapshot;
            if (active.Generation != generation || _settings is null || !SameRequest(GetActiveProfile(_settings)!, profile))
                throw new OperationCanceledException(token);
            string? key = IsSavedKeyAllowedForOrigin(profile)
                ? await _credentials.GetApiKeyAsync(profile.Id, token).ConfigureAwait(false) : null;
            token.ThrowIfCancellationRequested();
            if (_disposed) throw new OperationCanceledException(token);
            if (LlmAuthentication.RequiresApiKey(profile))
                retired = RefreshCredentialStateLocked(_settings, key);
            return key;
        }
        finally
        {
            _configGate.Release();
            if (retired is { } changed) NotifySettingsChanged(changed);
        }
    }

    public async Task OnTranslationSavedAsync(LyricsDocument document)
    {
        // 旧版手动覆盖没有源译轨摘要，显式提交后仅撤销当前语言的旧覆盖。
        if (_disposed || string.IsNullOrWhiteSpace(document.Original.Content)) return;
        try
        {
            string? language = CurrentTargetLanguage ?? await WaitForCacheLanguageAsync(default).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(language)) return;
            await Task.Run(() =>
            {
                var lines = _parser.Parse(document, 0);
                if (!lines.IsDefaultOrEmpty)
                    _cache.RemoveLegacyOverride(LyricsTranslationPipeline.ComputeOriginalHash(lines), language);
            }).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _logger.LogWarning(ex, "无法清理旧版翻译覆盖");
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

        string? apiKey = await ResolveDraftKeyAsync(copy, overrideApiKey, useExplicitApiKey, token).ConfigureAwait(false);
        long generation = CurrentActiveSnapshot.Generation;
        LlmConnectionTestResult result = await _client.TestConnectionAsync(copy, apiKey, token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        if (!_disposed && result.Success && generation == CurrentActiveSnapshot.Generation)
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
        string? apiKey = await ResolveDraftKeyAsync(copy, overrideApiKey, useExplicitApiKey, token).ConfigureAwait(false);
        return await _client.ListModelsAsync(copy, apiKey, token).ConfigureAwait(false);
    }

    internal Task SetFeatureEnabledQuickAsync(bool enabled, CancellationToken token = default)
        => SaveCoreAsync(null, null, null, false, enabled, token);

    internal LlmCircuitStatus GetCircuitStatus(int dailyLimit) => _breaker.GetStatus(dailyLimit);
    internal bool CanAutoTranslate(string originalHash, string targetLanguage, int dailyLimit, out string? blockedReason)
        => _breaker.CanAutoTranslate(BuildTrackKey(originalHash, targetLanguage), dailyLimit, out blockedReason);
    internal long ManualCacheRevision => _cache.ManualRevision;
    internal LlmTranslationCacheEntry? TryGetCacheEntry(string originalHash, string targetLanguage)
    {
        var entry = _cache.TryGet(originalHash, targetLanguage);
        return entry is not null && LlmTranslationCache.MatchesSource(entry, null) ? entry : null;
    }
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

    private static LlmCredentialState GetCredentialState(LlmProviderProfile profile, string? key)
    {
        if (!LlmUrlHelper.TryGetNormalizedOrigin(profile.BaseUrl, out _)) return LlmCredentialState.Missing;
        if (!LlmAuthentication.RequiresApiKey(profile)) return LlmCredentialState.Available;
        return !string.IsNullOrWhiteSpace(key) && IsSavedKeyAllowedForOrigin(profile)
            ? LlmCredentialState.Available : LlmCredentialState.Missing;
    }

    private async Task<LlmCredentialState> ProbeCredentialsAsync(
        LlmSettingsFile settings, LlmProviderProfile profile, CancellationToken token)
    {
        if (!settings.FeatureEnabled) return LlmCredentialState.Unchecked;
        if (!LlmUrlHelper.TryGetNormalizedOrigin(profile.BaseUrl, out _)) return LlmCredentialState.Missing;
        if (!LlmAuthentication.RequiresApiKey(profile)) return LlmCredentialState.Available;
        if (!IsSavedKeyAllowedForOrigin(profile)) return LlmCredentialState.Missing;
        try
        {
            string? key = await _credentials.GetApiKeyAsync(profile.Id, token).ConfigureAwait(false);
            return string.IsNullOrWhiteSpace(key) ? LlmCredentialState.Missing : LlmCredentialState.Available;
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException)
        {
            _logger.LogWarning("无法读取当前翻译方案凭据: {Type}", ex.GetType().Name);
            return LlmCredentialState.ReadFailed;
        }
    }

    // 仅更改请求身份或权限才中断在途任务。修改名称、额度、静置时间或保存侧车不影响已发出的内容。
    private (CancellationTokenSource? Requests, CancellationTokenSource? Automatic) PublishSettingsLocked(
        LlmSettingsFile settings, LlmCredentialState credentials, bool keyChanged)
    {
        using var lifetime = _lifetimeGate.EnterScope();
        ObjectDisposedException.ThrowIf(_disposed, this);
        var active = GetActiveProfile(settings)!;
        var previous = CurrentActiveSnapshot;
        bool credentialsReady = credentials == LlmCredentialState.Available;
        bool enabled = settings.FeatureEnabled && credentialsReady && active.Enabled;
        // 恢复可用性不撤销这次成功读到密钥的手动请求。撤销凭据或提交新密钥仍必须取消旧请求。
        bool changed = keyChanged || _settings is not null && (previous.FeatureEnabled != settings.FeatureEnabled ||
            previous.HasRequiredCredentials && !credentialsReady || !SameRequest(GetActiveProfile(_settings)!, active));
        bool autoChanged = changed || _settings is not null && previous.Enabled != enabled;
        CancellationTokenSource? requests = changed ? _requestLifetime : null;
        CancellationTokenSource? automatic = autoChanged ? _autoLifetime : null;
        if (changed) _requestLifetime = new();
        if (autoChanged) _autoLifetime = new();
        _settings = settings;
        Volatile.Write(ref _activeSnapshot, new LlmActiveSettingsSnapshot(
            previous.Generation + (changed ? 1 : 0), settings.FeatureEnabled, enabled, active.SaveTranslationFile,
            active.TargetLanguage, active.Id, active.Model, credentials,
            previous.AutoGeneration + (autoChanged ? 1 : 0), _requestLifetime.Token, _autoLifetime.Token));
        return (requests, automatic);
    }

    private static bool SameRequest(LlmProviderProfile a, LlmProviderProfile b) =>
        a.Id == b.Id && a.BaseUrl == b.BaseUrl && a.Protocol == b.Protocol && a.Model == b.Model &&
        a.ApiVersion == b.ApiVersion && a.ApiKeyBoundOrigin == b.ApiKeyBoundOrigin &&
        a.AnthropicUseBearerAuth == b.AnthropicUseBearerAuth && a.AllowInsecureHttp == b.AllowInsecureHttp &&
        a.ThinkingLevel == b.ThinkingLevel && a.MaxOutputTokens == b.MaxOutputTokens &&
        a.TargetLanguage == b.TargetLanguage;

    private void Retire(CancellationTokenSource? source)
    {
        if (source is null) return;
        try { source.Cancel(); }
        catch (AggregateException ex) { _logger.LogWarning(ex, "翻译请求取消回调失败"); }
        finally { source.Dispose(); }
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
        else if (string.IsNullOrWhiteSpace(profile.ApiKeyBoundOrigin))
        {
            // 旧配置的原始来源无法验证时，修正地址也不能把旧密钥自动带到新主机。
            profile.ApiKeyBoundOrigin = LlmUrlHelper.TryGetNormalizedOrigin(profile.BaseUrl, out string loadedOrigin)
                ? loadedOrigin : "invalid:";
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
        lock (_lifetimeGate)
        {
            if (_disposed) return;
            _disposed = true;
        }
        Retire(_requestLifetime);
        Retire(_autoLifetime);
        _client.Dispose();
        // 不使用 AvailableWaitHandle。让在途任务释放托管信号量，避免退出时 Release 与 Dispose 竞争。
    }
}
