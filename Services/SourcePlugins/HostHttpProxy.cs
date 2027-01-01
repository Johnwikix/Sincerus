#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Security.Cryptography.X509Certificates;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.Services.RemoteSources;
using WinUIMusicPlayer.Services.WebDav;

namespace WinUIMusicPlayer.Services.SourcePlugins;

/// <summary>
/// 社区来源插件唯一网络出口：统一执行域名白名单、私网/云元数据 SSRF 阻断（含 DNS 绑定校验）、
/// 跨源重定向凭据剥离、{{secret:key}} 占位符受控替换、TLS 证书固定与并发/响应体限额。
/// </summary>
internal sealed class HostHttpProxy : IDisposable
{
    public const int MaxJsonResponseBytes = 8 * 1024 * 1024;
    public const int MaxRedirects = 5;
    public const int MaxSubRequestsPerCall = 10;

    private static readonly HashSet<string> SensitiveAuthHeaders = new(StringComparer.OrdinalIgnoreCase)
    {
        "Authorization", "Cookie", "Proxy-Authorization", "X-Api-Key", "X-Emby-Token", "X-MediaBrowser-Token"
    };

    private static readonly HashSet<string> BlockedPluginHeaders = new(StringComparer.OrdinalIgnoreCase)
    {
        "Host", "Accept-Encoding", "Content-Length", "Transfer-Encoding", "Connection", "Keep-Alive", "Upgrade", "TE", "Trailer", "Proxy-Connection"
    };

    private readonly SemaphoreSlim _all = new(8, 8);
    private readonly SemaphoreSlim _background = new(6, 6);
    private readonly WebDavHttpClients _publicPinned;
    private readonly WebDavHttpClients _privatePinned;
    private readonly HttpClient _publicOnlyClient;
    internal HttpClient AccountClient { get; }
    private readonly HttpClient _privateAllowedClient;

    public HostHttpProxy() : this(HttpClient.DefaultProxy) { }

    internal HostHttpProxy(IWebProxy systemProxy, HttpClient? accountClient = null)
    {
        _publicPinned = new((origin, trust) => CreatePinnedHandler(origin, trust, false));
        _privatePinned = new((origin, trust) => CreatePinnedHandler(origin, trust, true));
        _publicOnlyClient = CreateClient(systemProxy, allowPrivateNetwork: false);
        AccountClient = accountClient ?? _publicOnlyClient;
        _privateAllowedClient = CreateClient(systemProxy, allowPrivateNetwork: true);
    }

    private static HttpClient CreateClient(IWebProxy systemProxy, bool allowPrivateNetwork) =>
        new(CreateHandler(systemProxy, allowPrivateNetwork)) { Timeout = Timeout.InfiniteTimeSpan };

    internal static SocketsHttpHandler CreatePinnedHandler(Uri origin, WebDavCertificateTrust? trust, bool allowPrivateNetwork)
    {
        // Connect directly: a proxy performing DNS for CONNECT would hide the final IP.
        var handler = CreateHandler(new WebProxy(), allowPrivateNetwork);
        handler.UseProxy = false;
        handler.SslOptions.RemoteCertificateValidationCallback = (_, certificate, _, errors) =>
        {
            if (certificate is not X509Certificate2 leaf) return false;
            var rejected = WebDavHttpClients.CheckCertificate(origin, leaf, errors, trust);
            if (rejected is null) return true;
            // SocketsHttpHandler has no request argument here. Carry the rejection on this
            // handshake's exception, never in a mutable field shared by concurrent requests.
            throw new WebDavCertificateException(rejected, trust is not null);
        };
        return handler;
    }

    private static SocketsHttpHandler CreateHandler(IWebProxy systemProxy, bool allowPrivateNetwork) =>
        new()
        {
            Proxy = systemProxy,
            AllowAutoRedirect = false,
            UseCookies = false,
            AutomaticDecompression = DecompressionMethods.None,
            MaxResponseDrainSize = 0,
            ConnectTimeout = TimeSpan.FromSeconds(8),
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            ConnectCallback = (context, token) => ConnectValidatedAsync(context, systemProxy, allowPrivateNetwork, token)
        };

    // The socket endpoint may be the user's system proxy. Only the exact proxy
    // chosen by the host for this destination can be a private transport hop.
    // ValidateAddressPolicyAsync still checks the destination on every redirect.
    internal static bool IsSystemProxyHop(IWebProxy systemProxy, HttpRequestMessage request, DnsEndPoint endpoint)
    {
        Uri? destination = request.RequestUri;
        if (request.Method == HttpMethod.Connect &&
            request.Headers.Host is { Length: > 0 } authority &&
            Uri.TryCreate("https://" + authority, UriKind.Absolute, out var tunnel))
            destination = tunnel;
        if (destination is null || systemProxy.IsBypassed(destination))
            return false;
        Uri? selected = systemProxy.GetProxy(destination);
        return selected is not null && !WebDavTransport.SameOrigin(selected, destination)
            && selected.Port == endpoint.Port
            && string.Equals(selected.IdnHost, endpoint.Host, StringComparison.OrdinalIgnoreCase);
    }

    private static async ValueTask<Stream> ConnectValidatedAsync(
        SocketsHttpConnectionContext context,
        IWebProxy systemProxy,
        bool allowPrivateNetwork,
        CancellationToken token)
    {
        string host = context.DnsEndPoint.Host;
        if (IsCloudMetadataHost(host))
            throw new WebDavException("PluginHostBlocked");

        IPAddress[] addresses;
        if (IPAddress.TryParse(host, out var literal))
            addresses = [literal];
        else
            addresses = await Dns.GetHostAddressesAsync(host, token).ConfigureAwait(false);

        if (addresses.Length == 0)
            throw new WebDavException("ConnectionFailed");

        foreach (var ip in addresses)
        {
            if (!IsBlockedIpAddress(ip, allowPrivateNetwork)) continue;
            if (IsBlockedIpAddress(ip, allowPrivateNetwork: true) ||
                !IsSystemProxyHop(systemProxy, context.InitialRequestMessage, context.DnsEndPoint))
                throw new WebDavException("PluginHostBlocked");
        }

        Exception? lastError = null;
        foreach (var ip in addresses)
        {
            var socket = new Socket(ip.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
            try
            {
                await socket.ConnectAsync(new IPEndPoint(ip, context.DnsEndPoint.Port), token).ConfigureAwait(false);
                return new NetworkStream(socket, ownsSocket: true);
            }
            catch (Exception ex)
            {
                socket.Dispose();
                if (ex is OperationCanceledException && token.IsCancellationRequested) throw;
                lastError = ex;
            }
        }
        throw lastError ?? new WebDavException("ConnectionFailed");
    }

    public async Task<PluginHttpResponseDto> SendPluginApiRequestAsync(
        PluginHttpRequestDto requestDto,
        MusicSourcePermissions permissions,
        SourceConnectionContext connectionContext,
        bool supportsCertificatePinning,
        CancellationToken token)
    {
        string methodText = string.IsNullOrWhiteSpace(requestDto.Method) ? "GET" : requestDto.Method.Trim().ToUpperInvariant();
        if (methodText is not ("GET" or "POST" or "PUT" or "DELETE" or "HEAD" or "PATCH"))
            throw new WebDavException("InvalidAddress");

        Uri? baseUri = TryParseUserBaseUri(connectionContext.Source.BaseUri);
        string rawUrl = (requestDto.Url ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(rawUrl))
            throw new WebDavException("InvalidAddress");

        // Pre-validate URL before expanding any {{secret:...}} placeholders so secrets never leave authorized hosts.
        string probeUrlText = HostCryptoHost.SecretPlaceholderRegex().Replace(rawUrl, "placeholder");
        Uri probeTarget = ResolveRequestUri(baseUri, probeUrlText);
        if (!IsAuthorizedHost(probeTarget, baseUri, permissions))
            throw new WebDavException("PluginHostBlocked");

        string expandedUrl = HostCryptoHost.ExpandSecretPlaceholders(rawUrl, connectionContext.Secrets);
        Uri target = ResolveRequestUri(baseUri, expandedUrl);
        if (!IsAuthorizedHost(target, baseUri, permissions))
            throw new WebDavException("PluginHostBlocked");

        int timeoutMs = Math.Clamp(requestDto.TimeoutMs ?? 20_000, 1_000, 30_000);
        bool followRedirects = requestDto.FollowRedirects ?? true;

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(timeoutMs);

        bool backgroundHeld = false, allHeld = false;
        WebDavHttpClients.Lease? pinnedLease = null;
        try
        {
            await _background.WaitAsync(deadline.Token).ConfigureAwait(false);
            backgroundHeld = true;
            await _all.WaitAsync(deadline.Token).ConfigureAwait(false);
            allHeld = true;

            var origin = target;
            var currentTarget = target;
            var currentMethod = new HttpMethod(methodText);
            bool sendAuthHeaders = true;

            for (int redirect = 0; redirect <= MaxRedirects; redirect++)
            {
                await ValidateAddressPolicyAsync(currentTarget, permissions.AllowPrivateNetwork, deadline.Token).ConfigureAwait(false);

                using var message = new HttpRequestMessage(currentMethod, currentTarget);
                message.Headers.AcceptEncoding.ParseAdd("gzip, deflate");

                if (requestDto.Headers is { Count: > 0 })
                {
                    foreach (var pair in requestDto.Headers)
                    {
                        string key = (pair.Key ?? string.Empty).Trim();
                        if (key.Length == 0 || BlockedPluginHeaders.Contains(key)) continue;
                        if (!sendAuthHeaders && SensitiveAuthHeaders.Contains(key)) continue;
                        string rawVal = pair.Value ?? string.Empty;
                        string val = sendAuthHeaders
                            ? HostCryptoHost.ExpandSecretPlaceholders(rawVal, connectionContext.Secrets)
                            : rawVal;
                        if (!sendAuthHeaders && HostCryptoHost.ContainsSecretPlaceholder(rawVal)) continue;
                        if (string.Equals(key, "Content-Type", StringComparison.OrdinalIgnoreCase)) continue;
                        message.Headers.TryAddWithoutValidation(key, val);
                    }
                }

                if (requestDto.Body is not null && currentMethod != HttpMethod.Get && currentMethod != HttpMethod.Head)
                {
                    if (!sendAuthHeaders && HostCryptoHost.ContainsSecretPlaceholder(requestDto.Body))
                        throw new WebDavException("InvalidRedirect");
                    string bodyText = HostCryptoHost.ExpandSecretPlaceholders(requestDto.Body, connectionContext.Secrets);
                    message.Content = new StringContent(bodyText, Encoding.UTF8, RequestContentType(requestDto));
                }

                HttpClient client = AcquireClient(currentTarget, baseUri, connectionContext.Source, permissions, supportsCertificatePinning, out pinnedLease);
                HttpResponseMessage response;
                try
                {
                    response = await client.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, deadline.Token).ConfigureAwait(false);
                }
                catch (HttpRequestException ex) when (ex.HttpRequestError == HttpRequestError.SecureConnectionError || ex.GetBaseException() is WebDavCertificateException)
                {
                    if (TryGetRejection(message, ex, out var certificate))
                        throw new WebDavCertificateException(certificate,
                            !string.IsNullOrEmpty(connectionContext.Source.TrustedCertificateSha256) &&
                            string.Equals(connectionContext.Source.TrustedCertificateOrigin, certificate.Origin, StringComparison.Ordinal) &&
                            !string.Equals(connectionContext.Source.TrustedCertificateSha256, certificate.Sha256, StringComparison.OrdinalIgnoreCase));
                    throw new WebDavException("TlsConnectionFailed");
                }
                catch (HttpRequestException ex)
                {
                    throw new WebDavException("ConnectionFailed", ex.StatusCode);
                }

                using (response)
                {
                    int code = (int)response.StatusCode;
                    if (followRedirects && code is 301 or 302 or 303 or 307 or 308)
                    {
                        if (redirect == MaxRedirects || response.Headers.Location is not { } location ||
                            !Uri.TryCreate(currentTarget, location, out var next) ||
                            next.Scheme is not ("http" or "https") ||
                            next.UserInfo.Length != 0 ||
                            (currentTarget.Scheme == "https" && next.Scheme != "https"))
                            throw new WebDavException("InvalidRedirect", response.StatusCode);

                        if (!IsAuthorizedHost(next, baseUri, permissions))
                            throw new WebDavException("PluginHostBlocked", response.StatusCode);

                        sendAuthHeaders &= WebDavTransport.SameOrigin(origin, next);
                        if (code is 301 or 302 or 303) currentMethod = HttpMethod.Get;
                        currentTarget = next;
                        pinnedLease?.Dispose();
                        pinnedLease = null;
                        continue;
                    }

                    string text = await ReadApiTextAsync(response.Content, deadline.Token).ConfigureAwait(false);

                    var responseHeaders = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                    foreach (var header in response.Headers)
                        responseHeaders[header.Key] = string.Join(", ", header.Value);
                    foreach (var header in response.Content.Headers)
                        responseHeaders[header.Key] = string.Join(", ", header.Value);

                    return new PluginHttpResponseDto
                    {
                        Status = code,
                        Ok = response.IsSuccessStatusCode,
                        Url = currentTarget.AbsoluteUri,
                        Headers = responseHeaders,
                        Text = text
                    };
                }
            }
            throw new WebDavException("InvalidRedirect");
        }
        finally
        {
            pinnedLease?.Dispose();
            if (allHeld) _all.Release();
            if (backgroundHeld) _background.Release();
        }
    }

    public async Task<WebDavResponse> OpenMediaAsync(
        ResolvedMediaStream media,
        MusicSourcePermissions permissions,
        SourceConnectionContext connectionContext,
        bool supportsCertificatePinning,
        long? start,
        long? end,
        bool foreground,
        CancellationToken token)
    {
        Uri? baseUri = TryParseUserBaseUri(connectionContext.Source.BaseUri);
        media.ValidatePlayback();
        if (!media.CanSeek && start.HasValue)
        {
            if (start != 0) throw new WebDavException("RangeNotSupported");
            start = end = null;
        }
        var origin = media.Url;
        if (origin.Scheme is not ("http" or "https") || origin.UserInfo.Length != 0)
            throw new WebDavException("InvalidAddress");

        bool originAuthorized = IsAuthorizedHost(origin, baseUri, permissions);
        if (!originAuthorized && !permissions.AllowCrossOriginMediaRedirects)
            throw new WebDavException("PluginHostBlocked");

        bool backgroundHeld = false, allHeld = false;
        WebDavHttpClients.Lease? pinnedLease = null;
        HttpResponseMessage? response = null;
        try
        {
            if (!foreground)
            {
                await _background.WaitAsync(token).ConfigureAwait(false);
                backgroundHeld = true;
            }
            await _all.WaitAsync(token).ConfigureAwait(false);
            allHeld = true;

            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(TimeSpan.FromSeconds(20));

            var allowedMediaHeaders = new HashSet<string>(permissions.AllowedMediaHeaders, StringComparer.OrdinalIgnoreCase);
            var target = origin;
            bool sendAuthHeaders = originAuthorized;
            bool sentCredentials;
            int redirects = 0;

            while (true)
            {
                await ValidateAddressPolicyAsync(target, permissions.AllowPrivateNetwork, deadline.Token).ConfigureAwait(false);

                using var request = new HttpRequestMessage(HttpMethod.Get, target);
                request.Headers.AcceptEncoding.ParseAdd("identity");
                if (start.HasValue) request.Headers.Range = new RangeHeaderValue(start, end);

                sentCredentials = false;
                if (media.Headers is { Count: > 0 })
                {
                    foreach (var pair in media.Headers)
                    {
                        string key = (pair.Key ?? string.Empty).Trim();
                        if (key.Length == 0 || BlockedPluginHeaders.Contains(key)) continue;
                        bool isAuth = SensitiveAuthHeaders.Contains(key);
                        if (isAuth && !sendAuthHeaders) continue;
                        if (!isAuth && !allowedMediaHeaders.Contains(key)) continue;
                        string rawVal = pair.Value ?? string.Empty;
                        bool hasSecret = HostCryptoHost.ContainsSecretPlaceholder(rawVal);
                        if (hasSecret && !sendAuthHeaders) continue;
                        string val = sendAuthHeaders
                            ? HostCryptoHost.ExpandSecretPlaceholders(rawVal, connectionContext.Secrets)
                            : rawVal;
                        if (request.Headers.TryAddWithoutValidation(key, val) && (isAuth || hasSecret))
                            sentCredentials = true;
                    }
                }

                HttpClient client = AcquireClient(target, baseUri, connectionContext.Source, permissions, supportsCertificatePinning, out pinnedLease);
                try
                {
                    response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token).ConfigureAwait(false);
                }
                catch (HttpRequestException ex) when (ex.HttpRequestError == HttpRequestError.SecureConnectionError || ex.GetBaseException() is WebDavCertificateException)
                {
                    if (TryGetRejection(request, ex, out var certificate))
                        throw new WebDavCertificateException(certificate,
                            !string.IsNullOrEmpty(connectionContext.Source.TrustedCertificateSha256) &&
                            string.Equals(connectionContext.Source.TrustedCertificateOrigin, certificate.Origin, StringComparison.Ordinal) &&
                            !string.Equals(connectionContext.Source.TrustedCertificateSha256, certificate.Sha256, StringComparison.OrdinalIgnoreCase));
                    throw new WebDavException("TlsConnectionFailed");
                }
                catch (HttpRequestException ex)
                {
                    throw new WebDavException("ConnectionFailed", ex.StatusCode);
                }

                int statusCode = (int)response.StatusCode;
                bool isRedirect = statusCode is 301 or 302 or 303 or 307 or 308;
                if (!isRedirect) break;

                if (!media.FollowRedirects || redirects >= MaxRedirects ||
                    response.Headers.Location is not { } location ||
                    !Uri.TryCreate(target, location, out var next) ||
                    next.Scheme is not ("http" or "https") ||
                    next.UserInfo.Length != 0 ||
                    (target.Scheme == "https" && next.Scheme != "https"))
                {
                    throw new WebDavException("InvalidRedirect", response.StatusCode);
                }

                bool nextAuthorized = IsAuthorizedHost(next, baseUri, permissions);
                if (!nextAuthorized && !permissions.AllowCrossOriginMediaRedirects)
                    throw new WebDavException("PluginHostBlocked", response.StatusCode);

                sendAuthHeaders &= WebDavTransport.SameOrigin(origin, next) && nextAuthorized;
                target = next;
                redirects++;
                response.Dispose();
                response = null;
                pinnedLease?.Dispose();
                pinnedLease = null;
            }

            if (!response.IsSuccessStatusCode)
            {
                var status = response.StatusCode;
                throw new WebDavException(status switch
                {
                    HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden when sentCredentials => "AuthenticationFailed",
                    HttpStatusCode.NotFound => "ResourceMissing",
                    >= HttpStatusCode.MultipleChoices and < HttpStatusCode.BadRequest => "InvalidRedirect",
                    _ => "RequestFailed"
                }, status);
            }

            foreach (string encoding in response.Content.Headers.ContentEncoding)
                if (!encoding.Equals("identity", StringComparison.OrdinalIgnoreCase))
                    throw new WebDavException("UnexpectedContentEncoding");

            if (ResolvedMediaStream.IsHlsMime(response.Content.Headers.ContentType?.MediaType) ||
                Uri.UnescapeDataString(target.AbsolutePath).EndsWith(".m3u8", StringComparison.OrdinalIgnoreCase))
                throw new WebDavException("PluginFeatureDeferred");

            var stream = await response.Content.ReadAsStreamAsync(deadline.Token).ConfigureAwait(false);
            var result = new WebDavResponse(response, stream, _all, backgroundHeld ? _background : null, pinnedLease, isRedirected: redirects != 0);
            response = null;
            pinnedLease = null;
            allHeld = backgroundHeld = false;
            return result;
        }
        finally
        {
            response?.Dispose();
            pinnedLease?.Dispose();
            if (allHeld) _all.Release();
            if (backgroundHeld) _background.Release();
        }
    }

    private HttpClient AcquireClient(
        Uri target,
        Uri? baseUri,
        WebDavSource source,
        MusicSourcePermissions permissions,
        bool supportsCertificatePinning,
        out WebDavHttpClients.Lease? pinnedLease)
    {
        pinnedLease = null;
        if (supportsCertificatePinning &&
            target.Scheme == "https" &&
            baseUri is not null &&
            WebDavTransport.SameOrigin(baseUri, target))
        {
            var trust = string.IsNullOrEmpty(source.TrustedCertificateSha256)
                ? null
                : new WebDavCertificateTrust(source.TrustedCertificateOrigin, source.TrustedCertificateSha256);
            var connection = new WebDavConnection(baseUri, "", "", trust);
            pinnedLease = (permissions.AllowPrivateNetwork ? _privatePinned : _publicPinned).Acquire(connection, target);
            return pinnedLease.Client;
        }
        return permissions.AllowPrivateNetwork ? _privateAllowedClient : _publicOnlyClient;
    }

    private static Uri? TryParseUserBaseUri(string? baseUri)
    {
        if (string.IsNullOrWhiteSpace(baseUri)) return null;
        try { return WebDavTransport.NormalizeRoot(baseUri); }
        catch { return null; }
    }

    internal static Uri ResolveRequestUri(Uri? userBaseUri, string urlText)
    {
        Uri? uri;
        if (Uri.TryCreate(urlText, UriKind.Absolute, out var abs))
        {
            uri = abs;
        }
        else if (userBaseUri is not null && Uri.TryCreate(userBaseUri, urlText, out var rel))
        {
            uri = rel;
        }
        else
        {
            throw new WebDavException("InvalidAddress");
        }

        if (uri.Scheme is not ("http" or "https") || uri.UserInfo.Length != 0)
            throw new WebDavException("InvalidAddress");
        return uri;
    }

    internal static bool IsAuthorizedHost(Uri target, Uri? userBaseUri, MusicSourcePermissions permissions)
    {
        if (target.Scheme is not ("http" or "https") || target.UserInfo.Length != 0)
            return false;
        if (IsCloudMetadataHost(target.IdnHost))
            return false;

        if (permissions.UsesUserBaseUri && userBaseUri is not null && WebDavTransport.SameOrigin(userBaseUri, target))
            return true;

        string host = target.IdnHost.ToLowerInvariant();
        foreach (string pattern in permissions.Hosts)
        {
            if (MatchesHostPattern(host, pattern))
                return true;
        }
        return false;
    }

    internal static bool MatchesHostPattern(string host, string pattern)
    {
        if (string.IsNullOrWhiteSpace(pattern)) return false;
        string p = pattern.Trim().ToLowerInvariant();
        if (!p.StartsWith("*.", StringComparison.Ordinal))
            return string.Equals(host, p, StringComparison.OrdinalIgnoreCase);

        string suffix = p[1..]; // ".example.com"
        if (!host.EndsWith(suffix, StringComparison.OrdinalIgnoreCase)) return false;
        string prefix = host[..^suffix.Length];
        // Single-level wildcard only: prefix must be a single DNS label with no dots.
        return prefix.Length > 0 && !prefix.Contains('.');
    }

    internal static async Task ValidateAddressPolicyAsync(Uri target, bool allowPrivateNetwork, CancellationToken token)
    {
        string host = target.IdnHost;
        if (IsCloudMetadataHost(host))
            throw new WebDavException("PluginHostBlocked");

        if (IPAddress.TryParse(host, out var literal))
        {
            if (IsBlockedIpAddress(literal, allowPrivateNetwork))
                throw new WebDavException("PluginHostBlocked");
            return;
        }

        if (!allowPrivateNetwork)
        {
            if (host.Equals("localhost", StringComparison.OrdinalIgnoreCase) ||
                host.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase))
                throw new WebDavException("PluginHostBlocked");

            IPAddress[] addresses;
            try { addresses = await Dns.GetHostAddressesAsync(host, token).ConfigureAwait(false); }
            catch (SocketException) { throw new WebDavException("ConnectionFailed"); }

            foreach (var ip in addresses)
            {
                if (IsBlockedIpAddress(ip, allowPrivateNetwork: false))
                    throw new WebDavException("PluginHostBlocked");
            }
        }
    }

    internal static bool IsCloudMetadataHost(string host) =>
        host.Equals("metadata.google.internal", StringComparison.OrdinalIgnoreCase) ||
        host.Equals("metadata", StringComparison.OrdinalIgnoreCase) ||
        host.Equals("169.254.169.254", StringComparison.OrdinalIgnoreCase) ||
        host.Equals("100.100.100.200", StringComparison.OrdinalIgnoreCase);

    internal static bool IsBlockedIpAddress(IPAddress address, bool allowPrivateNetwork)
    {
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();

        if (address.AddressFamily == AddressFamily.InterNetwork)
        {
            Span<byte> b = stackalloc byte[4];
            address.TryWriteBytes(b, out _);
            // Cloud metadata & link-local (169.254.0.0/16) and Alibaba metadata (100.100.100.200) are always blocked.
            if (b[0] == 169 && b[1] == 254) return true;
            if (b[0] == 100 && b[1] == 100 && b[2] == 100 && b[3] == 200) return true;
            if (b[0] == 0) return true; // 0.0.0.0/8

            if (!allowPrivateNetwork)
            {
                if (b[0] == 127) return true; // loopback
                if (b[0] == 10) return true; // 10.0.0.0/8
                if (b[0] == 172 && b[1] is >= 16 and <= 31) return true; // 172.16.0.0/12
                if (b[0] == 192 && b[1] == 168) return true; // 192.168.0.0/16
                if (b[0] == 100 && b[1] is >= 64 and <= 127) return true; // CGNAT 100.64.0.0/10
                if (b[0] >= 224) return true; // multicast / reserved
            }
            return false;
        }

        if (address.AddressFamily == AddressFamily.InterNetworkV6)
        {
            Span<byte> b = stackalloc byte[16];
            address.TryWriteBytes(b, out _);
            if (address.Equals(IPAddress.IPv6None)) return true;
            // AWS/GCP IPv6 metadata fd00:ec2::254 & fe80::/10 link-local
            if (address.IsIPv6LinkLocal || address.IsIPv6SiteLocal) return true;
            if (b[0] == 0xfd && b[1] == 0x00 && b[2] == 0x0e && b[3] == 0xc2) return true;

            if (!allowPrivateNetwork)
            {
                if (IPAddress.IsLoopback(address)) return true;
                if ((b[0] & 0xfe) == 0xfc) return true; // ULA fc00::/7
                if (address.IsIPv6Multicast) return true;
            }
            return false;
        }
        return true;
    }

    private static bool TryGetRejection(HttpRequestMessage request, HttpRequestException error, out WebDavCertificate certificate)
    {
        if (error.GetBaseException() is WebDavCertificateException rejected)
            request.Options.Set(WebDavHttpClients.RejectedCertificate, rejected.Certificate);
        return request.Options.TryGetValue(WebDavHttpClients.RejectedCertificate, out certificate!);
    }

    private static MediaTypeHeaderValue RequestContentType(PluginHttpRequestDto dto)
    {
        string? value = dto.ContentType;
        if (string.IsNullOrWhiteSpace(value) && dto.Headers is not null)
        {
            foreach (var header in dto.Headers)
                if (header.Key.Trim().Equals("Content-Type", StringComparison.OrdinalIgnoreCase))
                {
                    value = header.Value;
                    break;
                }
        }
        return MediaTypeHeaderValue.TryParse(value, out var type) ? type : new("application/json");
    }

    internal static async Task<string> ReadApiTextAsync(HttpContent content, CancellationToken token)
    {
        string encoding = "identity";
        foreach (string value in content.Headers.ContentEncoding)
        {
            if (value.Equals("identity", StringComparison.OrdinalIgnoreCase)) continue;
            if (encoding != "identity") throw new WebDavException("UnexpectedContentEncoding");
            encoding = value.ToLowerInvariant();
            if (encoding is not ("gzip" or "deflate")) throw new WebDavException("UnexpectedContentEncoding");
        }
        await using var input = await content.ReadAsStreamAsync(token).ConfigureAwait(false);
        using var wire = new MemoryStream();
        await CopyBoundedAsync(input, wire, content.Headers.ContentLength, MaxJsonResponseBytes, token).ConfigureAwait(false);
        if (encoding == "identity") return Encoding.UTF8.GetString(wire.GetBuffer(), 0, (int)wire.Length);

        wire.Position = 0;
        using var result = new MemoryStream();
        // HTTP deflate uses a zlib wrapper. Some older servers send a raw DEFLATE stream.
        var bytes = wire.GetBuffer();
        bool zlib = wire.Length >= 2 && (bytes[0] & 0x0f) == 8 && bytes[0] <= 0x78 &&
            ((bytes[0] << 8) + bytes[1]) % 31 == 0;
        using Stream decoded = encoding == "gzip" ? new GZipStream(wire, CompressionMode.Decompress)
            : zlib ? new ZLibStream(wire, CompressionMode.Decompress)
            : new DeflateStream(wire, CompressionMode.Decompress);
        try { await CopyBoundedAsync(decoded, result, null, MaxJsonResponseBytes, token).ConfigureAwait(false); }
        catch (InvalidDataException) { throw new WebDavException("InvalidDirectoryResponse"); }
        return Encoding.UTF8.GetString(result.GetBuffer(), 0, (int)result.Length);
    }

    private static async Task CopyBoundedAsync(Stream stream, MemoryStream ms, long? contentLength, int limit, CancellationToken token)
    {
        if (contentLength.HasValue && contentLength.Value > limit)
            throw new WebDavException("InvalidDirectoryResponse");

        if (contentLength is > 0) ms.Capacity = (int)contentLength.Value;
        byte[] buffer = System.Buffers.ArrayPool<byte>.Shared.Rent(16 * 1024);
        try
        {
            while (true)
            {
                int read = await stream.ReadAsync(buffer.AsMemory(), token).ConfigureAwait(false);
                if (read == 0) break;
                if (ms.Length + read > limit)
                    throw new WebDavException("InvalidDirectoryResponse");
                ms.Write(buffer.AsSpan(0, read));
            }
        }
        finally
        {
            System.Buffers.ArrayPool<byte>.Shared.Return(buffer, clearArray: true);
        }
    }

    public void Dispose()
    {
        _publicPinned.Dispose();
        _privatePinned.Dispose();
        _publicOnlyClient.Dispose();
        _privateAllowedClient.Dispose();
        _all.Dispose();
        _background.Dispose();
    }
}
