using System.Globalization;
using System.Linq;
using System.IO;
using WinUIMusicPlayer.Helper;
using Microsoft.Extensions.Logging;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.Reader;
using WinUIMusicPlayer.Services.RemoteSources;
using WinUIMusicPlayer.Services.WebDav;

namespace WinUIMusicPlayer.Services;

public sealed partial class WebDavLibraryService
{
    private const int MaxPluginTreeDirectories = 10_000;
    private readonly CatalogProviders _catalog = new();

    public static string GetResourceIdentity(RemoteTrack track) => RemoteTrackResource.Identity(track);

    internal async Task<bool> TryBindPluginAudioVersionAsync(WebDavSource source, WebDavEntry entry,
        string version, CancellationToken token)
    {
        if (source.Kind != RemoteSourceKind.Plugin || GetProviderDescriptor(source)?.CatalogMode != SourceCatalogMode.Tree)
            return false;
        try
        {
            return await database.TryBindPluginAudioVersionAsync(source, entry, version, token).ConfigureAwait(false);
        }
        catch (SQLite.SQLiteException ex)
        {
            // 缓存版本提交失败不应阻止在线播放。
            logger.LogWarning("Plugin source {SourceId} cache version could not be saved: {Result}", source.Id, ex.Result);
            return false;
        }
    }

    public SourcePluginHealthState GetSourceHealth(WebDavSource source) => _registry.GetSourceHealth(source);

    public MusicSourceProviderDescriptor? GetProviderDescriptor(WebDavSource source) =>
        _registry.TryGetDescriptor(source.EffectiveProviderId);

    public MusicSourceProviderDescriptor? GetProviderDescriptor(string? providerId) =>
        _registry.TryGetDescriptor(providerId);

    internal async Task<List<WebDavSource>> GetEnabledSourcesByModeAsync(SourceCatalogMode mode, CancellationToken token = default)
    {
        var all = await database.GetRemoteSourcesAsync().ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        var matched = new List<WebDavSource>();
        foreach (var source in all)
        {
            if (!source.Enabled || source.Kind != RemoteSourceKind.Plugin) continue;
            if (GetSourceHealth(source) != SourcePluginHealthState.Ready) continue;
            var descriptor = GetProviderDescriptor(source);
            if (descriptor is null) continue;
            if (descriptor.CatalogMode == mode ||
                (mode == SourceCatalogMode.Resolver && descriptor.CatalogMode == SourceCatalogMode.OnDemand && descriptor.Capabilities.EffectiveOnDemand.UrlResolver))
                matched.Add(source);
        }
        return matched;
    }

    internal IOnDemandSourceProvider? TryGetOnDemandProvider(WebDavSource source)
    {
        if (source.Kind != RemoteSourceKind.Plugin || !source.Enabled) return null;
        if (GetSourceHealth(source) != SourcePluginHealthState.Ready) return null;
        return _registry.TryGetPluginProvider(source.EffectiveProviderId) as IOnDemandSourceProvider;
    }

    internal IStreamResolverProvider? TryGetStreamResolverProvider(WebDavSource source)
    {
        if (source.Kind != RemoteSourceKind.Plugin || !source.Enabled) return null;
        if (GetSourceHealth(source) != SourcePluginHealthState.Ready) return null;
        var descriptor = GetProviderDescriptor(source);
        if (descriptor is null) return null;
        if (descriptor.CatalogMode != SourceCatalogMode.Resolver && !descriptor.Capabilities.EffectiveOnDemand.UrlResolver)
            return null;
        return _registry.TryGetPluginProvider(source.EffectiveProviderId) as IStreamResolverProvider;
    }

    internal Task<CatalogSession> ConnectPluginSessionAsync(WebDavSource source, IMusicSourceProvider provider, CancellationToken token) =>
        ConnectPluginAsync(source, provider, token);

    internal void ForgetPluginSession(WebDavSource source) => _catalog.Forget(source);

    internal async Task<byte[]> ReadOnDemandCoverBytesAsync(WebDavSource source, string coverId, string? trackId, CancellationToken token) =>
        (await ReadOnDemandCoverAsync(source, coverId, trackId, decodeSize: 0, token).ConfigureAwait(false)).Bytes;

    internal async Task<(byte[] Bytes, (int Width, int Height, byte[] Bytes)? Decoded)> ReadOnDemandCoverAsync(
        WebDavSource source, string coverId, string? trackId, int decodeSize, CancellationToken token)
    {
        if (string.IsNullOrWhiteSpace(coverId) || !source.Enabled) return ([], null);
        if (source.Kind != RemoteSourceKind.Plugin || GetSourceHealth(source) != SourcePluginHealthState.Ready) return ([], null);
        var provider = ResolvePluginProvider(source);
        if (provider is not IRemoteCoverProvider coverProvider || !provider.Descriptor.Capabilities.Covers)
            return ([], null);
        var session = await ConnectPluginAsync(source, provider, token).ConfigureAwait(false);
        try
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(TimeSpan.FromSeconds(15));
            await using var response = await coverProvider.OpenCoverAsync(session, coverId.Trim(), trackId, deadline.Token).ConfigureAwait(false);
            const int OnlineCoverLimit = 5 * 1024 * 1024;
            byte[] bytes = await CoverEncodedData.ReadStreamAsync(response.Stream, response.Message.Content.Headers.ContentLength,
                OnlineCoverLimit, deadline.Token).ConfigureAwait(false);
            if (bytes.Length == 0) return ([], null);
            if (decodeSize > 0)
            {
                var decoded = await CoverEncodedData.DecodeAsync(bytes, decodeSize, deadline.Token).ConfigureAwait(false);
                return decoded is null ? ([], null) : (bytes, decoded);
            }
            if (!await CoverEncodedData.IsDecodableAsync(bytes, deadline.Token).ConfigureAwait(false))
                return ([], null);
            return (bytes, null);
        }
        catch (WebDavException ex) when (ex.Code == "AuthenticationFailed")
        {
            _catalog.Forget(source);
            return ([], null);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !token.IsCancellationRequested)
        {
            return ([], null);
        }
    }

    internal bool HasPluginSidecarLyrics(WebDavSource source) =>
        source.Kind == RemoteSourceKind.Plugin &&
        GetSourceHealth(source) == SourcePluginHealthState.Ready &&
        GetProviderDescriptor(source) is { CatalogMode: SourceCatalogMode.Tree, Capabilities.SidecarLyrics: true };

    internal bool HasPluginServerLyrics(WebDavSource source) =>
        source.Kind == RemoteSourceKind.Plugin &&
        GetSourceHealth(source) == SourcePluginHealthState.Ready &&
        GetProviderDescriptor(source) is { Capabilities.Lyrics: true } &&
        _registry.TryGetPluginProvider(source.EffectiveProviderId) is IRemoteLyricsProvider;

    internal static string MapHealthErrorCode(SourcePluginHealthState health) => health switch
    {
        SourcePluginHealthState.PluginMissing => "PluginMissing",
        SourcePluginHealthState.PluginQuarantined => "PluginQuarantined",
        SourcePluginHealthState.PendingPermissionReview => "PluginPermissionChanged",
        SourcePluginHealthState.DeferredFeature => "PluginFeatureDeferred",
        _ => "PluginInvalid"
    };

    internal IMusicDownloadProvider? GetDownloadProvider(WebDavSource source) =>
        source is { Enabled: true, Kind: RemoteSourceKind.Plugin } &&
        ResolvePluginProvider(source) is IMusicDownloadProvider { Descriptor.Capabilities.Download: true } provider
            ? provider : null;

    private IMusicSourceProvider ResolvePluginProvider(WebDavSource source)
    {
        var health = GetSourceHealth(source);
        if (health != SourcePluginHealthState.Ready)
            throw new WebDavException(MapHealthErrorCode(health));
        return _registry.TryGetPluginProvider(source.EffectiveProviderId)
            ?? throw new WebDavException("PluginMissing");
    }

    private SourceConnectionContext BuildPluginContext(WebDavSource source, MusicSourceProviderDescriptor descriptor,
        IReadOnlyDictionary<string, string>? secretsOverride = null)
    {
        var config = SourceConfigJson.ParseStringMap(source.ProviderConfigJson);
        SourceAccountGrant? grant = null;
        if (descriptor.Permissions.Account is { } account && !config.ContainsKey("@signedOut") &&
            config.TryGetValue(account.IdentityField, out string? identity) && !string.IsNullOrEmpty(identity))
        {
            secretsOverride ??= ReadPluginSecrets(source);
            if (secretsOverride.TryGetValue(account.Slot, out string? value) && !string.IsNullOrEmpty(value))
                grant = new SourceAccountGrant(identity, value);
        }
        var secrets = OnlineAccountPolicy.ContextSecrets(descriptor, secretsOverride, () => ReadPluginSecrets(source));
        string deviceId = string.IsNullOrWhiteSpace(source.CredentialKey) ? "default" : source.CredentialKey;
        string locale = AppData.SystemLanguage ?? CultureInfo.CurrentUICulture.Name;
        return new SourceConnectionContext(source, config, secrets, deviceId, locale) { AccountGrant = grant };
    }

    private void OnPluginsReloaded(IReadOnlySet<string> providerIds)
    {
        Interlocked.Increment(ref _pluginReloadVersion);
        _catalog.ForgetByProviders(providerIds);
        OnlineCoversInvalidated?.Invoke();
        if (!_stop.IsCancellationRequested)
        {
            App.MainWindow?.DispatcherQueue.TryEnqueue(() =>
            {
                if (!_stop.IsCancellationRequested) SourcesChanged?.Invoke();
            });
        }
    }

    /// <summary>建立播放器的只读入口。源站凭据与插件提供者解析延迟到实际发起上游请求时执行，保证离线缓存曲目在插件移除后仍可播放。</summary>
    public Func<long?, long?, bool, CancellationToken, Task<WebDavResponse>> CreateAudioOpener(WebDavSource source, RemoteTrack track)
    {
        if (source.Kind == RemoteSourceKind.WebDav)
        {
            var connection = new Lazy<WebDavConnection>(() => Connect(source));
            return (start, end, foreground, token) => transport.OpenAsync(connection.Value, track.Href, start, end, foreground, token);
        }
        if (source.Kind == RemoteSourceKind.Plugin)
        {
            Func<long?, long?, bool, CancellationToken, Task<WebDavResponse>>? cachedOpener = null;
            IMusicSourceProvider? cachedProvider = null;
            var openerGate = new object();
            string? initialPreference = GetPreferredOnlineQuality?.Invoke();
            if (initialPreference == OnlineAudioQuality.Auto) initialPreference = null;
            return (start, end, foreground, token) =>
            {
                var provider = ResolvePluginProvider(source);
                Func<long?, long?, bool, CancellationToken, Task<WebDavResponse>> opener;
                lock (openerGate)
                {
                    if (cachedOpener is not null && !ReferenceEquals(cachedProvider, provider))
                        throw new WebDavException("ResourceChanged");
                    if (cachedOpener is null)
                    {
                        cachedProvider = provider;
                        if (provider is IOnDemandSourceProvider onDemand && provider.Descriptor.CatalogMode == SourceCatalogMode.OnDemand)
                        {
                            CatalogSession? latestSession = null;
                            var supportedQualities = provider.Descriptor.Capabilities.EffectiveOnDemand.EffectiveQualities;
                            var expiring = ExpiringStreamOpener.ForStoredTrack(source, track,
                                () => initialPreference,
                                async (externalId, quality, metadata, reason, ct) =>
                                {
                                    var session = await ConnectPluginAsync(source, provider, ct).ConfigureAwait(false);
                                    Volatile.Write(ref latestSession, session);
                                    if (reason == "expired")
                                        return await onDemand.ResolveStreamAsync(session, externalId, quality, metadata, reason, ct)
                                            .ConfigureAwait(false);
                                    var (resolved, _) = await OnlineQualityFallback.ResolveStreamAsync(
                                        supportedQualities, quality, isLiveStream: false,
                                        (candidate, innerCt) => onDemand.ResolveStreamAsync(session, externalId, candidate, metadata, reason, innerCt),
                                        ct).ConfigureAwait(false);
                                    return resolved;
                                },
                                (media, s, e, fg, ct) =>
                                {
                                    var session = Volatile.Read(ref latestSession) ?? throw new WebDavException("SourceUnavailable");
                                    return onDemand.OpenResolvedMediaAsync(session, media, s, e, fg, ct);
                                },
                                () => _catalog.Forget(source));
                            cachedOpener = expiring.OpenAsync;
                        }
                        else
                        {
                            cachedOpener = provider.CreateAudioOpener(
                                ct => ConnectPluginAsync(source, provider, ct),
                                () => _catalog.Forget(source),
                                track.Href);
                        }
                    }
                    opener = cachedOpener;
                }
                return opener(start, end, foreground, token);
            };
        }
        var builtInProvider = _catalog.Get(source.Kind);
        return async (start, end, foreground, token) =>
        {
            var session = await ConnectCatalogAsync(source, builtInProvider, token).ConfigureAwait(false);
            try
            {
                return await builtInProvider.OpenAudioAsync(session, track.Href, start, end, foreground, token).ConfigureAwait(false);
            }
            catch (WebDavException ex) when (ex.Code == "AuthenticationFailed")
            {
                _catalog.Forget(source);
                throw;
            }
        };
    }

    public Task TestSourceAsync(WebDavSource source, string? password, CancellationToken token) =>
        TestSourceAsync(source, password, secretsOverride: null, token);

    public Task TestSourceAsync(WebDavSource source, string? password, IReadOnlyDictionary<string, string>? secretsOverride, CancellationToken token) =>
        RunSourceOperationAsync(async () =>
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token, token);
            string stage = "NormalizeAddress";
            try
            {
                linked.Token.ThrowIfCancellationRequested();
                if (source.Kind == RemoteSourceKind.Plugin)
                {
                    await TestPluginSourceCoreAsync(source, secretsOverride, linked.Token).ConfigureAwait(false);
                    return;
                }

                var root = WebDavTransport.NormalizeRoot(source.BaseUri);

                stage = "ReadCredentials";
                WebDavSource? previous = source.Id == 0 ? null : await database.GetRemoteSourceAsync(source.Id).ConfigureAwait(false);
                if (source.Id != 0) ValidateReplacement(source, previous, root.AbsoluteUri);
                if (password is null && previous is not null && (previous.BaseUri != root.AbsoluteUri || previous.UserName != source.UserName))
                    throw new WebDavException("AuthenticationRequired");
                string secret = password ?? (previous is null ? "" : ReadSourceSecret(previous));

                if (source.Kind == RemoteSourceKind.WebDav)
                {
                    stage = "ProbeDirectory";
                    var trust = string.IsNullOrEmpty(source.TrustedCertificateSha256) ? null :
                        new WebDavCertificateTrust(source.TrustedCertificateOrigin, source.TrustedCertificateSha256);
                    await transport.ProbeAsync(new(root, source.UserName, secret, trust), linked.Token).ConfigureAwait(false);
                    return;
                }

                stage = "Authenticate";
                if (string.IsNullOrWhiteSpace(source.UserName)) throw new WebDavException("AuthenticationRequired");
                var provider = _catalog.Get(source.Kind);
                var session = await provider.AuthenticateAsync(root, source.UserName, secret, linked.Token,
                    previous?.CredentialKey ?? source.CredentialKey).ConfigureAwait(false);
                stage = "ProbeCatalog";
                await provider.ProbeAsync(session, linked.Token).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !linked.IsCancellationRequested)
            {
                var status = ex switch
                {
                    WebDavException failure => failure.Status,
                    HttpRequestException failure => failure.StatusCode,
                    _ => null
                };
                // 仅记录类型与状态码，避免异常文本包含服务器地址、查询参数或凭据。
                logger.LogWarning("Remote source connection test failed: {Protocol} {Stage}, exception {ExceptionType} ({ExceptionHResult:X8}), inner {InnerExceptionType} ({InnerExceptionHResult:X8}), HTTP {HttpStatus}",
                    source.Kind, stage, ex.GetType().Name, ex.HResult, ex.InnerException?.GetType().Name, ex.InnerException?.HResult, (int?)status);
                throw;
            }
        });

    internal async Task<HashSet<string>> GetSavedPluginSecretKeysAsync(WebDavSource source)
    {
        var keys = new HashSet<string>(StringComparer.Ordinal);
        if (!source.IsPlugin || source.Id == 0) return keys;
        await RunSourceOperationAsync(() =>
        {
            if (TryReadPluginSecrets(source) is { } saved)
                foreach (var pair in saved)
                    if (!string.IsNullOrEmpty(pair.Value)) keys.Add(pair.Key);
            return Task.CompletedTask;
        }).ConfigureAwait(false);
        return keys;
    }

    partial void PreparePluginSaveIdentity(WebDavSource source, bool isNew, PluginSaveState state)
    {
        var provider = ResolvePluginProvider(source);
        var descriptor = provider.Descriptor;
        source.ProviderId = descriptor.Id;
        source.ApprovedPermissionsHash = descriptor.PermissionsHash;
        source.BaseUri = NormalizePluginBaseUri(source.BaseUri, descriptor);
        state.Handled = true;
        state.RefreshScope = !isNew && descriptor.CatalogMode == SourceCatalogMode.Tree;
    }

    partial void ValidateAndPreparePluginSecrets(WebDavSource source, WebDavSource? previous,
        IReadOnlyDictionary<string, string>? pluginSecrets, PluginSaveState state)
    {
        var provider = ResolvePluginProvider(source);
        var descriptor = provider.Descriptor;
        if (previous is not null)
            ValidatePluginReplacement(source, previous, source.BaseUri, descriptor);

        var config = SourceConfigJson.ParseStringMap(source.ProviderConfigJson);
        var merged = MergePluginSecrets(previous, source, source.BaseUri, config, pluginSecrets, descriptor);
        ValidatePluginFields(descriptor, source.BaseUri, config, merged);
        var previousSecrets = previous is null ? null : TryReadPluginSecrets(previous);
        state.UpdateSecret = merged.Count > 0 && !DictionariesEqual(previousSecrets, merged);
        state.RemovePreviousSecret = merged.Count == 0;
        if (previous is not null && descriptor.CatalogMode == SourceCatalogMode.OnDemand)
        {
            if (OnlineAccountPolicy.Changed(previous, source, descriptor))
                state.LinkedAccountError = "OnlineAccountChanged";
            else if ((state.UpdateSecret || (state.RemovePreviousSecret && previousSecrets is { Count: > 0 })) &&
                source.ConfirmedOnlineAccountRevision != previous.ConfigurationRevision)
                state.LinkedAccountError = "OnlineAccountUnconfirmed";
            source.ConfirmedOnlineAccountRevision = null;
        }
        if (state.UpdateSecret)
            state.SerializedSecrets = SourceConfigJson.SerializeStringMap(merged);
    }

    private static string NormalizePluginBaseUri(string? raw, MusicSourceProviderDescriptor descriptor)
    {
        if (!descriptor.Permissions.UsesUserBaseUri)
            return string.IsNullOrWhiteSpace(raw) ? "" : WebDavTransport.NormalizeRoot(raw).AbsoluteUri;
        if (string.IsNullOrWhiteSpace(raw))
            throw new WebDavException("InvalidAddress");
        return WebDavTransport.NormalizeRoot(raw).AbsoluteUri;
    }

    private static void ValidatePluginReplacement(WebDavSource source, WebDavSource? previous, string root,
        MusicSourceProviderDescriptor pluginDescriptor)
    {
        if (previous is null || previous.Kind != RemoteSourceKind.Plugin ||
            !string.Equals(previous.EffectiveProviderId, source.EffectiveProviderId, StringComparison.OrdinalIgnoreCase))
            throw new WebDavException("SourceUnavailable");
        if (pluginDescriptor.Permissions.UsesUserBaseUri && pluginDescriptor.CatalogMode == SourceCatalogMode.Catalog &&
            !string.Equals(previous.BaseUri, root, StringComparison.Ordinal))
            throw new WebDavException("InvalidAddress");
        var oldConfig = SourceConfigJson.ParseStringMap(previous.ProviderConfigJson);
        var newConfig = SourceConfigJson.ParseStringMap(source.ProviderConfigJson);
        foreach (var field in pluginDescriptor.ConfigFields)
        {
            if (!field.ImmutableAfterCreate || field.Type == SourceConfigFieldType.Secret) continue;
            string prevVal = field.Type == SourceConfigFieldType.Url && string.Equals(field.Key, "baseUri", StringComparison.OrdinalIgnoreCase)
                ? previous.BaseUri
                : oldConfig.GetValueOrDefault(field.Key) ?? "";
            string nextVal = field.Type == SourceConfigFieldType.Url && string.Equals(field.Key, "baseUri", StringComparison.OrdinalIgnoreCase)
                ? root
                : newConfig.GetValueOrDefault(field.Key) ?? "";
            if (!string.Equals(prevVal, nextVal, StringComparison.Ordinal))
                throw new WebDavException("InvalidAddress");
        }
    }

    private static Dictionary<string, string> MergePluginSecrets(
        WebDavSource? previous,
        WebDavSource source,
        string normalizedBaseUri,
        IReadOnlyDictionary<string, string> config,
        IReadOnlyDictionary<string, string>? secretsOverride,
        MusicSourceProviderDescriptor descriptor)
    {
        var merged = new Dictionary<string, string>(StringComparer.Ordinal);
        bool allowReusePrevious = previous is not null &&
            string.Equals(previous.BaseUri, normalizedBaseUri, StringComparison.Ordinal) &&
            string.Equals(previous.EffectiveProviderId, descriptor.Id, StringComparison.OrdinalIgnoreCase) &&
            (descriptor.CatalogMode != SourceCatalogMode.OnDemand || !OnlineAccountPolicy.Changed(previous, source, descriptor));

        if (allowReusePrevious && TryReadPluginSecrets(previous!) is { } saved)
        {
            foreach (var pair in saved)
            {
                if (descriptor.Permissions.Account is { } account && pair.Key != account.Slot &&
                    !descriptor.ConfigFields.Any(f => f.Type == SourceConfigFieldType.Secret && f.Key == pair.Key))
                    continue;
                if (!string.IsNullOrEmpty(pair.Value)) merged[pair.Key] = pair.Value;
            }
        }

        if (secretsOverride is not null)
        {
            foreach (var pair in secretsOverride)
            {
                if (string.IsNullOrWhiteSpace(pair.Key)) continue;
                if (string.IsNullOrEmpty(pair.Value))
                {
                    if (!allowReusePrevious || pair.Key == descriptor.Permissions.Account?.Slot) merged.Remove(pair.Key);
                }
                else
                {
                    merged[pair.Key] = pair.Value;
                }
            }
        }
        return merged;
    }

    private static void ValidatePluginFields(
        MusicSourceProviderDescriptor descriptor,
        string normalizedBaseUri,
        IReadOnlyDictionary<string, string> config,
        IReadOnlyDictionary<string, string> secrets)
    {
        var effectiveValues = new Dictionary<string, string>(config, StringComparer.OrdinalIgnoreCase);
        if (!string.IsNullOrEmpty(normalizedBaseUri)) effectiveValues["baseUri"] = normalizedBaseUri;
        foreach (var field in descriptor.ConfigFields)
        {
            if (field.VisibleWhen is not null && !field.VisibleWhen.IsSatisfied(effectiveValues))
                continue;
            if (!field.Required) continue;
            if (field.Type == SourceConfigFieldType.Secret)
            {
                if (!secrets.TryGetValue(field.Key, out var secret) || string.IsNullOrWhiteSpace(secret))
                    throw new WebDavException("AuthenticationRequired");
            }
            else if (field.Type == SourceConfigFieldType.Url)
            {
                string val = string.Equals(field.Key, "baseUri", StringComparison.OrdinalIgnoreCase)
                    ? normalizedBaseUri
                    : config.GetValueOrDefault(field.Key) ?? "";
                if (string.IsNullOrWhiteSpace(val))
                    throw new WebDavException("InvalidAddress");
                WebDavTransport.NormalizeRoot(val);
            }
            else
            {
                if (!config.TryGetValue(field.Key, out var value) || string.IsNullOrWhiteSpace(value))
                    throw new WebDavException("AuthenticationRequired");
            }
        }
    }

    private static bool DictionariesEqual(IReadOnlyDictionary<string, string>? left, IReadOnlyDictionary<string, string>? right)
    {
        int leftCount = left?.Count ?? 0;
        int rightCount = right?.Count ?? 0;
        if (leftCount != rightCount) return false;
        if (leftCount == 0) return true;
        foreach (var pair in left!)
            if (!right!.TryGetValue(pair.Key, out var value) || !string.Equals(pair.Value, value, StringComparison.Ordinal))
                return false;
        return true;
    }

    private static Dictionary<string, string>? TryReadPluginSecrets(WebDavSource source)
    {
        string? raw = TryReadRawPluginSecretPayload(source);
        return raw is null ? null : SourceConfigJson.ParseStringMap(raw);
    }

    private static Dictionary<string, string> ReadPluginSecrets(WebDavSource source) =>
        TryReadPluginSecrets(source) ?? new Dictionary<string, string>(StringComparer.Ordinal);

    private async Task<(IMusicSourceProvider Provider, SourceConnectionContext Context, CatalogSession Session)>
        TestPluginSourceCoreAsync(WebDavSource source, IReadOnlyDictionary<string, string>? secretsOverride, CancellationToken token)
    {
        var provider = ResolvePluginProvider(source);
        var descriptor = provider.Descriptor;
        string normalizedBaseUri = NormalizePluginBaseUri(source.BaseUri, descriptor);
        WebDavSource? previous = source.Id == 0 ? null : await database.GetRemoteSourceAsync(source.Id).ConfigureAwait(false);
        if (source.Id != 0) ValidatePluginReplacement(source, previous, normalizedBaseUri, descriptor);
        if (descriptor.CatalogMode == SourceCatalogMode.OnDemand && previous is not null &&
            OnlineAccountPolicy.Changed(previous, source, descriptor) &&
            await database.HasOnlineItemsAsync(previous.Id).ConfigureAwait(false))
            throw new WebDavException("OnlineAccountChanged");

        var config = SourceConfigJson.ParseStringMap(source.ProviderConfigJson);
        var mergedSecrets = MergePluginSecrets(previous, source, normalizedBaseUri, config, secretsOverride, descriptor);
        ValidatePluginFields(descriptor, normalizedBaseUri, config, mergedSecrets);

        var draft = ClonePluginDraft(source, normalizedBaseUri, previous?.CredentialKey ?? source.CredentialKey, descriptor);
        var context = BuildPluginContext(draft, descriptor, mergedSecrets) with { IsDraft = true };
        var session = await provider.AuthenticateAsync(context, token).ConfigureAwait(false);
        await provider.ProbeAsync(session, token).ConfigureAwait(false);
        return (provider, context, session);
    }

    // 会话随表单销毁，不能放入按来源 ID 索引的全局缓存：多个新建草稿的 ID 都是 0。
    internal async Task<Func<string, CancellationToken, Task<List<RemoteTreeEntry>>>> OpenPluginFolderBrowserAsync(
        WebDavSource source, IReadOnlyDictionary<string, string>? secretsOverride, CancellationToken token)
    {
        Func<string, CancellationToken, Task<List<RemoteTreeEntry>>>? browse = null;
        await RunSourceOperationAsync(async () =>
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token, token);
            var (provider, context, session) = await TestPluginSourceCoreAsync(source, secretsOverride, linked.Token).ConfigureAwait(false);
            if (provider is not ITreeSourceProvider tree) throw new WebDavException("SourceUnavailable");
            var sessions = new CatalogProviders.SessionCache(provider.Descriptor.Id, session);
            browse = (path, ct) => ListPluginFoldersAsync(tree, context, sessions, path, ct);
        }).ConfigureAwait(false);
        return browse!;
    }

    private async Task<List<RemoteTreeEntry>> ListPluginFoldersAsync(ITreeSourceProvider tree,
        SourceConnectionContext context, CatalogProviders.SessionCache sessions, string path, CancellationToken token)
    {
        var folders = new List<RemoteTreeEntry>();
        await RunSourceOperationAsync(async () =>
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token, token);
            var current = ResolvePluginProvider(context.Source);
            if (!ReferenceEquals(current, tree))
                throw new WebDavException("SourceUnavailable");
            var session = await sessions.ConnectPluginAsync(tree, context.Source, () => Task.FromResult(context), linked.Token).ConfigureAwait(false);
            try
            {
                await foreach (var entry in tree.ListDirectoryAsync(session, tree.NormalizeRootPath(path), linked.Token).ConfigureAwait(false))
                {
                    if (!entry.IsDirectory) continue;
                    if (folders.Count == MaxPluginTreeDirectories) throw new WebDavException("InvalidDirectoryResponse");
                    folders.Add(entry);
                }
            }
            catch (WebDavException ex) when (ex.Code == "AuthenticationFailed")
            {
                sessions.Forget(session);
                throw;
            }
        }).ConfigureAwait(false);
        return folders;
    }

    private static WebDavSource ClonePluginDraft(WebDavSource source, string normalizedBaseUri, string credentialKey, MusicSourceProviderDescriptor descriptor) =>
        new()
        {
            Id = source.Id,
            Name = source.Name,
            Kind = RemoteSourceKind.Plugin,
            ProviderId = descriptor.Id,
            BaseUri = normalizedBaseUri,
            UserName = source.UserName,
            CredentialKey = credentialKey,
            Roots = source.Roots,
            Enabled = source.Enabled,
            ScanOnStartup = source.ScanOnStartup,
            ReadMetadata = source.ReadMetadata,
            TrustedCertificateOrigin = source.TrustedCertificateOrigin,
            TrustedCertificateSha256 = source.TrustedCertificateSha256,
            ProviderConfigJson = source.ProviderConfigJson,
            ApprovedPermissionsHash = descriptor.PermissionsHash,
            ConfigurationRevision = source.ConfigurationRevision
        };

    private Task<CatalogSession> ConnectCatalogAsync(WebDavSource source, IRemoteMediaProvider provider, CancellationToken token) =>
        _catalog.ConnectAsync(source, provider, token);

    private Task<CatalogSession> ConnectPluginAsync(WebDavSource source, IMusicSourceProvider provider, CancellationToken token)
    {
        if (!source.Enabled || source.Id <= 0 || !ReferenceEquals(ResolvePluginProvider(source), provider))
            throw new WebDavException("SourceUnavailable");
        return _catalog.ConnectPluginAsync(source, provider, async () =>
        {
            // Never let a stale view recreate a retired account after Forget removed its cache entry.
            var current = await database.GetRemoteSourceAsync(source.Id).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            if (current is not { Enabled: true } || !SamePluginAccount(source, current) ||
                !ReferenceEquals(ResolvePluginProvider(current), provider))
                throw new WebDavException("ResourceChanged");
            return await Task.Run(() => BuildPluginContext(current, provider.Descriptor), token).ConfigureAwait(false);
        }, token);
    }

    private static bool SamePluginAccount(WebDavSource a, WebDavSource b) =>
        a.Id == b.Id && a.ConfigurationRevision == b.ConfigurationRevision &&
        a.Kind == b.Kind && a.EffectiveProviderId == b.EffectiveProviderId &&
        a.CredentialKey == b.CredentialKey && a.UserName == b.UserName && a.ProviderConfigJson == b.ProviderConfigJson &&
        a.BaseUri == b.BaseUri && a.Roots == b.Roots && a.ApprovedPermissionsHash == b.ApprovedPermissionsHash &&
        a.TrustedCertificateSha256 == b.TrustedCertificateSha256;

    private async Task<bool> IsCurrentSourceAsync(WebDavSource source)
    {
        var current = await database.GetRemoteSourceAsync(source.Id).ConfigureAwait(false);
        return current is { Enabled: true } && current.Kind == source.Kind && current.ConfigurationRevision == source.ConfigurationRevision &&
            string.Equals(current.EffectiveProviderId, source.EffectiveProviderId, StringComparison.OrdinalIgnoreCase);
    }

    private void OnSourceConfigurationChanged(WebDavSource previous, bool enabled)
    {
        _availability.Invalidate(previous.Id, offline: !enabled);
        lock (_gate)
            if (_probes.Remove(previous.Id, out var probe) && !probe.Work.IsCompleted) probe.Cancel.Cancel();
        _catalog.Forget(previous);
        OnlineCoversInvalidated?.Invoke();
        if (CanPublishCommittedSource)
        {
            var dispatcher = App.MainWindow?.DispatcherQueue;
            dispatcher?.TryEnqueue(() => PlaybackSourceChanged?.Invoke(previous.Id, enabled));
            PublishAvailability(previous.Id);
        }
    }

    private async Task ProbeCatalogAsync(WebDavSource source, CancellationToken token)
    {
        if (source.Kind == RemoteSourceKind.Plugin)
        {
            var pluginProvider = ResolvePluginProvider(source);
            var pluginSession = await ConnectPluginAsync(source, pluginProvider, token).ConfigureAwait(false);
            try { await pluginProvider.ProbeAvailabilityAsync(pluginSession, token).ConfigureAwait(false); }
            catch (WebDavException ex) when (ex.Code == "AuthenticationFailed")
            {
                _catalog.Forget(source);
                throw;
            }
            return;
        }
        var provider = _catalog.Get(source.Kind);
        var session = await ConnectCatalogAsync(source, provider, token).ConfigureAwait(false);
        try { await provider.ProbeAsync(session, token).ConfigureAwait(false); }
        catch (WebDavException ex) when (ex.Code == "AuthenticationFailed")
        {
            _catalog.Forget(source);
            throw;
        }
    }

    private async Task<ScanResult?> ScanCatalogAsync(WebDavSource source, CancellationToken token)
    {
        if (source.Kind == RemoteSourceKind.Plugin)
        {
            var health = GetSourceHealth(source);
            if (health != SourcePluginHealthState.Ready)
            {
                ReportSourceFailure(source.Id);
                return new(new(source.Id, "Failed", 0, 0, MapHealthErrorCode(health)), false);
            }
            var descriptor = GetProviderDescriptor(source);
            if (descriptor?.CatalogMode == SourceCatalogMode.Tree)
                return await ScanTreePluginAsync(source, token).ConfigureAwait(false);
            if (descriptor?.CatalogMode is SourceCatalogMode.OnDemand or SourceCatalogMode.Resolver)
                return new(new(source.Id, "Completed", 0, 0), false);
            if (descriptor is null)
                return new(new(source.Id, "Failed", 0, 0, "PluginMissing"), false);
        }
        int found = 0;
        bool changed = false;
        Action onCommitted = () => changed = true;
        string phase = "Completed";
        string? error = null;
        try
        {
            if (!await IsCurrentSourceAsync(source).ConfigureAwait(false)) return null;
            IAsyncEnumerable<CatalogTrack> tracks;
            bool usePerTrackCoverKey = source.Kind == RemoteSourceKind.Jellyfin;
            if (source.Kind == RemoteSourceKind.Plugin)
            {
                var pluginProvider = ResolvePluginProvider(source) as ICatalogSourceProvider
                    ?? throw new WebDavException("SourceUnavailable");
                usePerTrackCoverKey = pluginProvider.Descriptor.Capabilities.PerTrackCoverKey;
                var pluginSession = await ConnectPluginAsync(source, pluginProvider, token).ConfigureAwait(false);
                tracks = pluginProvider.EnumerateAsync(pluginSession, token);
            }
            else
            {
                var provider = _catalog.Get(source.Kind);
                var session = await ConnectCatalogAsync(source, provider, token).ConfigureAwait(false);
                tracks = provider.EnumerateAsync(session, token);
            }
            string run = Guid.NewGuid().ToString("N");
            var batch = new List<CatalogTrack>(64);
            Publish(new(source.Id, "Scanning", found, found));
            await foreach (var entry in tracks.ConfigureAwait(false))
            {
                batch.Add(entry);
                found++;
                if (batch.Count == 64) await FlushAsync().ConfigureAwait(false);
            }
            if (batch.Count != 0) await FlushAsync().ConfigureAwait(false);
            await database.CompleteCatalogSyncAsync(source, run, token, onCommitted).ConfigureAwait(false);

            async Task FlushAsync()
            {
                var updated = await database.CommitCatalogTracksAsync(source, run, batch, token, onCommitted, usePerTrackCoverKey).ConfigureAwait(false);
                if (updated.Count != 0) await PublishBatchAsync(updated).ConfigureAwait(false);
                batch.Clear();
                Publish(new(source.Id, "Scanning", found, found));
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            phase = "Cancelled";
        }
        catch (Exception ex)
        {
            error = ex is WebDavException failure ? failure.Code : "ConnectionFailed";
            phase = "Failed";
            if (error == "AuthenticationFailed") _catalog.Forget(source);
            logger.LogWarning("Music source {SourceId} sync failed: {Error}", source.Id, error);
        }
        return new(new(source.Id, phase, found, found, error), changed);
    }

    private async Task<ScanResult?> ScanTreePluginAsync(WebDavSource source, CancellationToken token)
    {
        int found = 0, tagged = 0;
        bool changed = false;
        Action onCommitted = () => changed = true;
        string phase = "Completed";
        string? error = null;
        try
        {
            if (!await IsCurrentSourceAsync(source).ConfigureAwait(false)) return null;
            var provider = ResolvePluginProvider(source) as ITreeSourceProvider
                ?? throw new WebDavException("SourceUnavailable");
            var session = await ConnectPluginAsync(source, provider, token).ConfigureAwait(false);
            string run = Guid.NewGuid().ToString("N");
            var directories = new Queue<string>();
            var visited = new HashSet<string>(StringComparer.Ordinal);
            foreach (string root in source.Roots.Split('\n', StringSplitOptions.RemoveEmptyEntries))
                directories.Enqueue(provider.NormalizeRootPath(root));
            if (directories.Count == 0) directories.Enqueue(provider.NormalizeRootPath("/"));

            Publish(new(source.Id, "Scanning", found, tagged));
            while (directories.TryDequeue(out string? directory))
            {
                token.ThrowIfCancellationRequested();
                if (!visited.Add(directory)) continue;
                if (visited.Count > MaxPluginTreeDirectories)
                    throw new WebDavException("InvalidDirectoryResponse");
                var batch = new List<WebDavEntry>(64);
                await foreach (var entry in provider.ListDirectoryAsync(session, directory, token).ConfigureAwait(false))
                {
                    if (entry.IsDirectory)
                    {
                        directories.Enqueue(provider.NormalizeRootPath(entry.Path));
                        continue;
                    }
                    if (!AudioExtensions.Contains(Path.GetExtension(entry.Name))) continue;
                    batch.Add(new WebDavEntry(entry.Path, entry.Name, false, entry.Length, entry.ETag, entry.Modified));
                    found++;
                    if (batch.Count < 64) continue;
                    await FlushAsync(directory, batch).ConfigureAwait(false);
                }
                if (batch.Count != 0) await FlushAsync(directory, batch).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                Publish(new(source.Id, "Scanning", found, tagged));
            }

            if (source.ReadMetadata && provider.Descriptor.Capabilities.RangeMetadataProbe)
            {
                int after = 0;
                while (true)
                {
                    token.ThrowIfCancellationRequested();
                    var pending = await database.GetPendingRemoteMetadataAsync(source.Id, run, after).ConfigureAwait(false);
                    if (pending.Count == 0) break;
                    var updated = new List<Music>(pending.Count);
                    foreach (var remote in pending)
                    {
                        token.ThrowIfCancellationRequested();
                        after = remote.MusicId;
                        RemoteMetadata? metadata = null;
                        string status = "Complete";
                        await _metadataSlots.WaitAsync(token).ConfigureAwait(false);
                        try
                        {
                            var opener = CreateAudioOpener(source, remote);
                            using var input = new HttpRangeReadStream(opener, ToEntry(remote), token);
                            metadata = RemoteMetadataProbe.ReadMetadata(input, Path.GetExtension(remote.Href), token);
                        }
                        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
                        catch (WebDavException ex) when (ex.Code == "AuthenticationFailed" ||
                            ex.Status is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
                        {
                            _catalog.Forget(source);
                            throw;
                        }
                        catch (Exception ex) when (ex is IOException or OperationCanceledException or ArgumentException)
                        {
                            status = "Deferred";
                        }
                        finally { _metadataSlots.Release(); }
                        var music = await database.CommitRemoteMetadataAsync(remote, metadata, status, onCommitted, source, token).ConfigureAwait(false);
                        if (music is not null) updated.Add(music);
                        tagged++;
                        if (updated.Count >= 16)
                        {
                            await PublishBatchAsync(updated).ConfigureAwait(false);
                            updated.Clear();
                        }
                        Publish(new(source.Id, "Metadata", found, tagged));
                    }
                    if (updated.Count != 0) await PublishBatchAsync(updated).ConfigureAwait(false);
                }
            }

            await database.CompleteCatalogSyncAsync(source, run, token, onCommitted).ConfigureAwait(false);

            async Task FlushAsync(string directory, List<WebDavEntry> batch)
            {
                var committed = await database.CommitRemoteEntriesAsync(source, directory, run, batch, onCommitted, token).ConfigureAwait(false);
                if (committed.Count != 0) await PublishBatchAsync(committed).ConfigureAwait(false);
                batch.Clear();
                Publish(new(source.Id, "Scanning", found, tagged));
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { phase = "Cancelled"; }
        catch (Exception ex)
        {
            error = ex is WebDavException failure ? failure.Code : token.IsCancellationRequested ? "Cancelled" : "ConnectionFailed";
            phase = "Failed";
            if (error == "AuthenticationFailed") _catalog.Forget(source);
            logger.LogWarning("Plugin tree source {SourceId} sync failed: {Error}", source.Id, error);
        }
        return new(new(source.Id, phase, found, tagged, error), changed);
    }

    private async Task<byte[]> ReadPluginTreeCoverAsync(WebDavSource source, RemoteTrack track, string extension, CancellationTokenSource deadline)
    {
        var provider = ResolvePluginProvider(source);
        if (provider.Descriptor.Capabilities.RangeMetadataProbe && track.Length > 0)
        {
            var opener = CreateAudioOpener(source, track);
            byte[] embedded = await Task.Run(() =>
            {
                using var input = new HttpRangeReadStream(opener, ToEntry(track), deadline.Token, 8 * 1024 * 1024, 64, 20);
                return AudioCoverReader.ReadCover(input, extension);
            }, deadline.Token).ConfigureAwait(false);
            if (await CoverEncodedData.IsDecodableAsync(embedded, deadline.Token).ConfigureAwait(false))
                return embedded;
        }
        if (provider is ITreeSourceProvider treeProvider &&
            provider.Descriptor.CatalogMode == SourceCatalogMode.Tree &&
            !string.IsNullOrEmpty(track.ParentHref))
        {
            var session = await ConnectPluginAsync(source, treeProvider, deadline.Token).ConfigureAwait(false);
            await foreach (var entry in treeProvider.ListDirectoryAsync(session, track.ParentHref, deadline.Token).ConfigureAwait(false))
            {
                if (entry.IsDirectory) continue;
                if (!entry.Name.Equals("cover.jpg", StringComparison.OrdinalIgnoreCase) &&
                    !entry.Name.Equals("folder.jpg", StringComparison.OrdinalIgnoreCase) &&
                    !entry.Name.Equals("cover.png", StringComparison.OrdinalIgnoreCase))
                    continue;
                if (entry.Length > CatalogCoverLimit) continue;
                await using var response = await treeProvider.OpenFileAsync(session, entry.Path, null, null, false, deadline.Token).ConfigureAwait(false);
                deadline.CancelAfter(TimeSpan.FromSeconds(15));
                byte[] bytes = await CoverEncodedData.ReadStreamAsync(response.Stream, response.Message.Content.Headers.ContentLength,
                    CatalogCoverLimit, deadline.Token).ConfigureAwait(false);
                if (await CoverEncodedData.IsDecodableAsync(bytes, deadline.Token).ConfigureAwait(false))
                    return bytes;
            }
        }
        if (provider is IRemoteCoverProvider && provider.Descriptor.Capabilities.Covers)
        {
            var (bytes, _) = await ReadCatalogCoverAsync(source, track, deadline.Token).ConfigureAwait(false);
            if (bytes.Length > 0) return bytes;
        }
        return [];
    }

    private async Task<(byte[] Bytes, bool NotFound)> ReadCatalogCoverAsync(WebDavSource source, RemoteTrack track, CancellationToken token)
    {
        if (source.Kind == RemoteSourceKind.Plugin)
        {
            var pluginProvider = ResolvePluginProvider(source);
            if (pluginProvider is not IRemoteCoverProvider coverProvider || !pluginProvider.Descriptor.Capabilities.Covers)
                return ([], true);
            if (string.IsNullOrEmpty(track.CoverId) && string.IsNullOrEmpty(track.Href))
                return ([], true);
            var pluginSession = await ConnectPluginAsync(source, pluginProvider, token).ConfigureAwait(false);
            try
            {
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
                deadline.CancelAfter(TimeSpan.FromSeconds(20));
                await using var response = await coverProvider.OpenCoverAsync(pluginSession, track.CoverId, track.Href, deadline.Token).ConfigureAwait(false);
                byte[] bytes = await CoverEncodedData.ReadStreamAsync(response.Stream, response.Message.Content.Headers.ContentLength,
                    CatalogCoverLimit, deadline.Token).ConfigureAwait(false);
                if (!await CoverEncodedData.IsDecodableAsync(bytes, deadline.Token).ConfigureAwait(false))
                    throw new InvalidDataException("Remote provider did not return a supported cover.");
                return (bytes, false);
            }
            catch (WebDavException ex) when (ex.Status == HttpStatusCode.NotFound || ex.Code == "ResourceMissing") { return ([], true); }
            catch (WebDavException ex) when (ex.Code == "AuthenticationFailed")
            {
                _catalog.Forget(source);
                throw;
            }
        }
        if (string.IsNullOrEmpty(track.CoverId)) return ([], true);
        var provider = _catalog.Get(source.Kind);
        var session = await ConnectCatalogAsync(source, provider, token).ConfigureAwait(false);
        try
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(TimeSpan.FromSeconds(20));
            await using var response = await provider.OpenCoverAsync(session, track.CoverId, deadline.Token).ConfigureAwait(false);
            byte[] bytes = await CoverEncodedData.ReadStreamAsync(response.Stream, response.Message.Content.Headers.ContentLength,
                CatalogCoverLimit, deadline.Token).ConfigureAwait(false);
            if (!await CoverEncodedData.IsDecodableAsync(bytes, deadline.Token).ConfigureAwait(false))
                throw new InvalidDataException("Remote provider did not return a supported cover.");
            return (bytes, false);
        }
        catch (WebDavException ex) when (ex.Status == HttpStatusCode.NotFound || ex.Code == "ResourceMissing") { return ([], true); }
        catch (WebDavException ex) when (ex.Code == "AuthenticationFailed")
        {
            _catalog.Forget(source);
            throw;
        }
    }

    private sealed class CatalogProviders : IDisposable
    {
        private readonly RemoteMediaHttp _http = new();
        private readonly Dictionary<RemoteSourceKind, IRemoteMediaProvider> _providers;
        private readonly ConcurrentDictionary<(int Id, int Revision), SessionCache> _sessions = new();

        public CatalogProviders()
        {
            IRemoteMediaProvider jellyfin = new JellyfinProvider(_http);
            IRemoteMediaProvider navidrome = new NavidromeProvider(_http);
            IRemoteMediaProvider feiNiu = new FeiNiuProvider(_http);
            _providers = new() { [jellyfin.Kind] = jellyfin, [navidrome.Kind] = navidrome, [feiNiu.Kind] = feiNiu };
        }

        public IRemoteMediaProvider Get(RemoteSourceKind kind) => _providers.TryGetValue(kind, out var provider)
            ? provider : throw new WebDavException("SourceUnavailable");

        public Task<CatalogSession> ConnectAsync(WebDavSource source, IRemoteMediaProvider provider, CancellationToken token) =>
            _sessions.GetOrAdd((source.Id, source.ConfigurationRevision), _ => new(source.EffectiveProviderId))
                .ConnectAsync(source, provider, token);

        public async Task<CatalogSession> ConnectPluginAsync(WebDavSource source, IMusicSourceProvider provider,
            Func<Task<SourceConnectionContext>> contextFactory, CancellationToken token)
        {
            var key = (source.Id, source.ConfigurationRevision);
            var entry = _sessions.GetOrAdd(key, _ => new(source.EffectiveProviderId));
            try
            {
                return await entry.ConnectPluginAsync(provider, source, contextFactory, token).ConfigureAwait(false);
            }
            catch (WebDavException ex) when (ex.Code == "ResourceChanged")
            {
                if (_sessions.TryRemove(new(key, entry))) entry.Retire();
                throw;
            }
        }

        public void Forget(WebDavSource source)
        {
            if (_sessions.TryRemove((source.Id, source.ConfigurationRevision), out var entry)) entry.Retire();
        }

        public void ForgetByProviders(IReadOnlySet<string> providerIds)
        {
            if (providerIds.Count == 0) return;
            foreach (var pair in _sessions)
            {
                if (providerIds.Contains(pair.Value.ProviderId) && _sessions.TryRemove(pair)) pair.Value.Retire();
            }
        }

        public void Dispose()
        {
            foreach (var entry in _sessions.Values) entry.Retire();
            _sessions.Clear();
            _http.Dispose();
        }

        public sealed class SessionCache(string providerId, CatalogSession? initial = null)
        {
            private readonly SemaphoreSlim _gate = new(1, 1);
            private readonly bool _draft = initial is not null;
            private CatalogSession? _session = initial;
            public void Forget(CatalogSession expected) => Interlocked.CompareExchange(ref _session, null, expected);
            public string ProviderId { get; } = providerId;

            public async Task<CatalogSession> ConnectAsync(WebDavSource source, IRemoteMediaProvider provider, CancellationToken token)
            {
                var session = Volatile.Read(ref _session);
                if (session is not null) return session;
                await _gate.WaitAsync(token).ConfigureAwait(false);
                try
                {
                    session = _session;
                    if (session is not null) return session;
                    token.ThrowIfCancellationRequested();
                    string secret = ReadSourceSecret(source);
                    session = await provider.AuthenticateAsync(new Uri(source.BaseUri), source.UserName, secret, token,
                        source.CredentialKey).ConfigureAwait(false);
                    Volatile.Write(ref _session, session);
                    return session;
                }
                finally { _gate.Release(); }
            }

            private static readonly TimeSpan SessionRefreshMargin = TimeSpan.FromSeconds(30);

            private static bool IsReusable(CatalogSession? session) =>
                session is not null &&
                (session.ExpiresAtUtc is not { } exp || exp > DateTimeOffset.UtcNow + SessionRefreshMargin);

            private CancellationTokenSource? _retirement;
            private IMusicSourceProvider? _provider;
            private WebDavSource? _account;
            private volatile bool _retired;

            public void Retire()
            {
                _retired = true;
                EndGeneration();
            }

            private void EndGeneration()
            {
                using var retirement = Interlocked.Exchange(ref _retirement, null);
                retirement?.Cancel();
            }

            public async Task<CatalogSession> ConnectPluginAsync(IMusicSourceProvider provider, WebDavSource source,
                Func<Task<SourceConnectionContext>> contextFactory, CancellationToken token)
            {
                await _gate.WaitAsync(token).ConfigureAwait(false);
                try
                {
                    if (_retired) throw new WebDavException("ResourceChanged");
                    var session = _session;
                    if (IsReusable(session) && (_draft ||
                        ReferenceEquals(_provider, provider) && SamePluginAccount(_account!, source)))
                        return session!;

                    // Invalidate idle engines before re-authenticating. Source removal cancels an
                    // in-flight authentication without waiting for this per-account semaphore.
                    EndGeneration();
                    _session = null;
                    var context = await contextFactory().ConfigureAwait(false);
                    var retirement = new CancellationTokenSource();
                    var generation = retirement.Token;
                    _retirement = retirement;
                    try
                    {
                        if (_retired) throw new WebDavException("ResourceChanged");
                        using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, generation);
                        session = await provider.AuthenticateAsync(context with { Retirement = generation }, linked.Token)
                            .ConfigureAwait(false);
                        linked.Token.ThrowIfCancellationRequested();
                        _provider = provider;
                        _account = context.Source;
                        _session = session;
                        return session;
                    }
                    catch
                    {
                        EndGeneration();
                        throw;
                    }
                }
                finally { _gate.Release(); }
            }
        }
    }
}
