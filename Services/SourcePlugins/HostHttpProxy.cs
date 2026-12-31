#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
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
        "Host", "Content-Length", "Transfer-Encoding", "Connection", "Keep-Alive", "Upgrade", "TE", "Trailer", "Proxy-Connection"
    };

    private readonly SemaphoreSlim _all = new(8, 8);
    private readonly SemaphoreSlim _background = new(6, 6);
    private readonly WebDavHttpClients _pinnedClients = new();
    private readonly HttpClient _publicOnlyClient;
    private readonly HttpClient _privateAllowedClient;

    public HostHttpProxy() : this(HttpClient.DefaultProxy) { }

    internal HostHttpProxy(IWebProxy systemProxy)
    {
        _publicOnlyClient = CreateClient(systemProxy, allowPrivateNetwork: false);
        _privateAllowedClient = CreateClient(systemProxy, allowPrivateNetwork: true);
    }

    private static HttpClient CreateClient(IWebProxy systemProxy, bool allowPrivateNetwork)
    {
        var handler = new SocketsHttpHandler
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
        return new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
    }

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
                message.Headers.AcceptEncoding.ParseAdd("identity");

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

                if (redirect == 0 && requestDto.Body is not null && currentMethod != HttpMethod.Get && currentMethod != HttpMethod.Head)
                {
                    string bodyText = HostCryptoHost.ExpandSecretPlaceholders(requestDto.Body, connectionContext.Secrets);
                    string mediaType = string.IsNullOrWhiteSpace(requestDto.ContentType) ? "application/json" : requestDto.ContentType.Trim();
                    message.Content = new StringContent(bodyText, Encoding.UTF8, mediaType);
                }

                HttpClient client = AcquireClient(currentTarget, baseUri, connectionContext.Source, permissions, supportsCertificatePinning, out pinnedLease);
                HttpResponseMessage response;
                try
                {
                    response = await client.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, deadline.Token).ConfigureAwait(false);
                }
                catch (HttpRequestException ex) when (ex.HttpRequestError == HttpRequestError.SecureConnectionError)
                {
                    if (message.Options.TryGetValue(WebDavHttpClients.RejectedCertificate, out var certificate))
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

                    foreach (string encoding in response.Content.Headers.ContentEncoding)
                        if (!encoding.Equals("identity", StringComparison.OrdinalIgnoreCase))
                            throw new WebDavException("UnexpectedContentEncoding");

                    await using var bodyStream = await response.Content.ReadAsStreamAsync(deadline.Token).ConfigureAwait(false);
                    string text = await ReadBoundedTextAsync(bodyStream, response.Content.Headers.ContentLength, MaxJsonResponseBytes, deadline.Token).ConfigureAwait(false);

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
                catch (HttpRequestException ex) when (ex.HttpRequestError == HttpRequestError.SecureConnectionError)
                {
                    if (request.Options.TryGetValue(WebDavHttpClients.RejectedCertificate, out var certificate))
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
            pinnedLease = _pinnedClients.Acquire(connection, target);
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

    private static async Task<string> ReadBoundedTextAsync(Stream stream, long? contentLength, int limit, CancellationToken token)
    {
        if (contentLength.HasValue && contentLength.Value > limit)
            throw new WebDavException("InvalidDirectoryResponse");

        using var ms = new MemoryStream(contentLength is > 0 and <= MaxJsonResponseBytes ? (int)contentLength.Value : 4096);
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
            return Encoding.UTF8.GetString(ms.GetBuffer(), 0, (int)ms.Length);
        }
        finally
        {
            System.Buffers.ArrayPool<byte>.Shared.Return(buffer, clearArray: true);
        }
    }

    public void Dispose()
    {
        _pinnedClients.Dispose();
        _publicOnlyClient.Dispose();
        _privateAllowedClient.Dispose();
        _all.Dispose();
        _background.Dispose();
    }
}
