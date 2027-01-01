#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using WinUIMusicPlayer.Services.RemoteSources;
using WinUIMusicPlayer.Services.WebDav;
using static WinUIMusicPlayer.Services.SourcePlugins.SourceAccountProfile;

namespace WinUIMusicPlayer.Services.SourcePlugins;

internal sealed partial class SourceAccountProfile
{
    private long _earliestStart;
    internal static bool ValidCookie(string? value) => value is { Length: > 0 and <= 4096 } &&
        value.All(c => c is >= '!' and <= '~' and not ('"' or ',' or ';' or '\\'));

    private static string? Cookie(HttpResponseMessage response, string name)
    {
        if (response.Headers.TryGetValues("Set-Cookie", out var headers))
            foreach (string raw in headers)
            {
                string pair = raw.Split(';', 2)[0].Trim();
                if (pair.StartsWith(name + "=", StringComparison.Ordinal) && ValidCookie(pair[(name.Length + 1)..]))
                    return pair[(name.Length + 1)..];
            }
        return null;
    }

    internal int Code(JsonElement root)
    {
        if (!TryPropertyUnique(root, Spec.Code, out var code, out _) ||
            code.ValueKind != JsonValueKind.Number || !code.TryGetInt32(out int value))
            throw new WebDavException("InvalidDirectoryResponse");
        if (Spec.Blocked.Contains(value)) throw new WebDavException("PluginHostBlocked");
        return value;
    }

    internal static void CheckStatus(HttpResponseMessage response)
    {
        if (response.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.TooManyRequests)
            throw new WebDavException("PluginHostBlocked");
        if (response.StatusCode == HttpStatusCode.Unauthorized) throw new WebDavException("AuthenticationFailed");
        if (!response.IsSuccessStatusCode) throw new WebDavException("ConnectionFailed");
    }

    public async Task<SourceAccountGrant> SignInAsync(string expectedIdentity, Action<string?, bool> display,
        CancellationToken cancellation)
    {
        long now = Environment.TickCount64;
        long previous = Interlocked.Read(ref _earliestStart);
        if (now < previous || Interlocked.CompareExchange(ref _earliestStart, now + 10000, previous) != previous)
            throw new WebDavException("PluginHostBlocked");
        using var http = new HttpClient(HostHttpProxy.CreatePinnedHandler(Site, null, false))
            { Timeout = TimeSpan.FromSeconds(12), MaxResponseContentBufferSize = 128 * 1024 };
        try
        {
            return await AuthorizeAsync(http, expectedIdentity, display, TimeProvider.System, cancellation);
        }
        catch (WebDavException ex) when (ex.Code == "PluginHostBlocked")
        {
            Interlocked.Exchange(ref _earliestStart, Environment.TickCount64 + Spec.CooldownSeconds * 1000);
            throw;
        }
        catch (WebDavException) { throw; }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { throw; }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Challenges and authorization URLs must never reach the app log.
            throw new WebDavException("ConnectionFailed");
        }
    }

    internal async Task<SourceAccountGrant> AuthorizeAsync(HttpClient http, string expectedIdentity,
        Action<string?, bool> display, TimeProvider clock, CancellationToken token)
    {
        var qr = Spec.Qr;
        async Task<HttpResponseMessage> GetAsync(string path, string? cookie)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(Site, path));
            request.Headers.Referrer = Site;
            if (cookie != null) request.Headers.Add("Cookie", cookie);
            return await http.SendAsync(request, token).ConfigureAwait(false);
        }

        string key;
        string? device = null;
        using (var start = await GetAsync(qr.Start, null))
        {
            CheckStatus(start);
            using var body = JsonDocument.Parse(await start.Content.ReadAsByteArrayAsync(token));
            if (Code(body.RootElement) != Spec.Success ||
                At(body.RootElement, qr.Key).GetString() is not { Length: > 0 and <= 256 } value)
                throw new WebDavException("InvalidDirectoryResponse");
            key = Uri.EscapeDataString(value);
            if (qr.DeviceCookie is { } name && Cookie(start, name) is { } cookie)
                device = name + "=" + cookie;
        }
        token.ThrowIfCancellationRequested();
        long started = clock.GetTimestamp();
        display(Origin + qr.Link.Replace("{key}", key), false);
        string poll = qr.Poll.Replace("{key}", key);
        bool confirming = false;
        while (clock.GetElapsedTime(started) < TimeSpan.FromMinutes(2))
        {
            await Task.Delay(TimeSpan.FromSeconds(2), clock, token);
            if (clock.GetElapsedTime(started) >= TimeSpan.FromMinutes(2)) break;
            using var reply = await GetAsync(poll, device);
            CheckStatus(reply);
            using var json = JsonDocument.Parse(await reply.Content.ReadAsByteArrayAsync(token));
            int code = Code(json.RootElement);
            if (code == qr.Waiting) continue;
            if (code == qr.Confirm)
            {
                if (!confirming) display(null, true);
                confirming = true;
                continue;
            }
            if (code == qr.Expired) break;
            if (code != qr.Accepted || Cookie(reply, Spec.Cookie) is not { } credential)
                throw new WebDavException("AuthenticationFailed");

            using var account = await GetAsync(Spec.IdentityPath, Spec.Cookie + "=" + credential);
            CheckStatus(account);
            using var doc = JsonDocument.Parse(await account.Content.ReadAsByteArrayAsync(token));
            string id = ReadId(doc.RootElement, Spec.IdentityKeys, requireFirst: true);
            if (Code(doc.RootElement) != Spec.Success || id.Length == 0) throw new WebDavException("AuthenticationFailed");
            if (expectedIdentity.Length != 0 && expectedIdentity != id) throw new WebDavException("OnlineAccountChanged");
            token.ThrowIfCancellationRequested();
            if (clock.GetElapsedTime(started) >= TimeSpan.FromMinutes(2)) break;
            return new SourceAccountGrant(id, credential);
        }
        throw new WebDavException("AccountQrExpired");
    }
}

internal sealed class AccountApi(SourceAccountProfile profile, SourceAccountGrant grant, HttpClient http)
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Dictionary<string, (long Until, string Body)> _cache = new(StringComparer.Ordinal);
    private long _next, _blocked;
    private bool _expired;
    internal string Identity => grant.Identity;
    internal AccountSpec Spec => profile.Spec;

    internal Task<string> ReadAsync(AccountRead rule, string path, CancellationToken token) =>
        ExchangeAsync(path, rule, null, token);

    internal async Task<JsonDocument> NativeAsync(string path, Dictionary<string, string>? form, CancellationToken token)
    {
        string json = await ExchangeAsync(path, null, form, token).ConfigureAwait(false);
        return JsonDocument.Parse(json);
    }

    private async Task<string> ExchangeAsync(string path, AccountRead? rule, Dictionary<string, string>? form, CancellationToken token)
    {
        if (!await _gate.WaitAsync(TimeSpan.FromSeconds(4), token).ConfigureAwait(false))
            throw new WebDavException("PluginHostBlocked");
        try
        {
            if (_expired) throw new WebDavException("AuthenticationFailed");
            long now = Environment.TickCount64;
            if (now < _blocked) throw new WebDavException("PluginHostBlocked");
            if (rule is { CacheSeconds: > 0 } && _cache.TryGetValue(rule.Path, out var entry) && now < entry.Until)
                return entry.Body;
            if (_next > now) await Task.Delay(TimeSpan.FromMilliseconds(_next - now), token).ConfigureAwait(false);
            using var request = new HttpRequestMessage(form == null ? HttpMethod.Get : HttpMethod.Post, new Uri(profile.Site, path));
            request.Headers.Referrer = profile.Site;
            request.Headers.Accept.ParseAdd("application/json");
            request.Headers.AcceptEncoding.ParseAdd("identity");
            request.Headers.Add("Cookie", Spec.Cookie + "=" + grant.Value);
            if (form != null) request.Content = new FormUrlEncodedContent(form);
            token.ThrowIfCancellationRequested();
            _next = Environment.TickCount64 + Spec.SpacingMs;
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
            CheckStatus(response);
            string text = await HostHttpProxy.ReadApiTextAsync(response.Content, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            RejectCredentialEcho(text);
            // Some upstream APIs emit duplicate keys in unused nested objects (e.g. updateFrequency).
            // Enforce uniqueness on status code, identity, receipt and projected fields instead of failing the whole payload.
            using var doc = JsonDocument.Parse(text);
            var root = doc.RootElement;
            int code = profile.Code(root);
            if (Spec.Expired.Contains(code)) throw new WebDavException("AuthenticationFailed");
            if (path == Spec.IdentityPath &&
                (code != Spec.Success || ReadId(root, Spec.IdentityKeys, true) != Identity))
                throw new WebDavException("AuthenticationFailed");
            if (rule == null)
            {
                if (form != null) CheckReceipt(root, 0);
                else if (code != Spec.Success) throw new WebDavException("InvalidDirectoryResponse");
                return text;
            }
            if (rule.Projection != null)
                text = rule.Projection.Select(root);
            if (code == Spec.Success && rule.CacheSeconds > 0 && text.Length <= 256 * 1024 && (_cache.Count < 8 || _cache.ContainsKey(rule.Path)))
                _cache[rule.Path] = (Environment.TickCount64 + rule.CacheSeconds * 1000, text);
            return text;
        }
        catch (WebDavException ex)
        {
            if (ex.Code == "PluginHostBlocked") _blocked = Environment.TickCount64 + Spec.CooldownSeconds * 1000;
            if (ex.Code == "AuthenticationFailed")
            {
                _expired = true;
                _cache.Clear();
            }
            throw;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            throw new WebDavException(ex is JsonException ? "InvalidDirectoryResponse" : "ConnectionFailed");
        }
        finally { _gate.Release(); }
    }

    private void RejectCredentialEcho(string text)
    {
        if (text.Contains(grant.Value, StringComparison.Ordinal)) throw new JsonException();
        if (!text.Contains('\\')) return;
        var reader = new Utf8JsonReader(Encoding.UTF8.GetBytes(text));
        while (reader.Read())
            if (reader.ValueIsEscaped && reader.GetString()!.Contains(grant.Value, StringComparison.Ordinal))
                throw new JsonException();
    }

    private void CheckReceipt(JsonElement root, int depth)
    {
        if (depth > 4 || root.ValueKind != JsonValueKind.Object) throw new JsonException();
        var playlist = Spec.Playlist!;
        int code = profile.Code(root);
        if (code == playlist.Duplicate) throw new WebDavException("PlaylistDuplicate");
        if (Spec.Expired.Contains(code)) throw new WebDavException("AuthenticationFailed");
        if (code != Spec.Success) throw new WebDavException("PlaylistRejected");
        bool hasResult = TryPropertyUnique(root, playlist.SuccessFlag, out var result, out bool resultDup);
        if (resultDup || (hasResult && result.ValueKind != JsonValueKind.True))
            throw new JsonException();
        foreach (var name in playlist.Receipts)
        {
            bool hasChild = TryPropertyUnique(root, name, out var child, out bool childDup);
            if (childDup) throw new JsonException();
            if (hasChild && child.ValueKind != JsonValueKind.Null)
                CheckReceipt(child, depth + 1);
        }
    }
}
