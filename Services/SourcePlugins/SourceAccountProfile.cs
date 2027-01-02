#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net.Http;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using WinUIMusicPlayer.Services.RemoteSources;
using WinUIMusicPlayer.Services.WebDav;

namespace WinUIMusicPlayer.Services.SourcePlugins;

// Only data crosses the manifest boundary. Login, identity verification and mutations
// are host operations and cannot be dispatched by a script through ctx.http.
internal sealed record AccountSpec(string Origin, string IdentityField, string Cookie,
    string Code, int Success, int[] Expired, int[] Blocked, string IdentityPath,
    string[] IdentityKeys, AccountQr Qr, AccountRead[] Reads, AccountPlaylist? Playlist = null,
    int SpacingMs = 500, int CooldownSeconds = 60);

internal sealed record AccountQr(string Start, string Key, string Link, string Poll,
    int Waiting, int Confirm, int Accepted, int Expired, string? DeviceCookie = null);

internal sealed record AccountRead(string Path, Dictionary<string, string>[]? Queries = null,
    int CacheSeconds = 0, string[]? Fields = null, string? Flatten = null)
{
    internal AccountProjection? Projection { get; } = Fields == null || Fields.Any(f => f == null)
        ? null : AccountProjection.Create(Fields, Flatten);
}

internal sealed record AccountPlaylist(string Track, string Tracks, string Artists, string List,
    string Items, string More, string[] Owners, string Subscribed, string[] Ids, string Name,
    string Add, Dictionary<string, string> Form, int Duplicate, string[] Receipts, string SuccessFlag,
    int PageSize = 30);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow, AllowDuplicateProperties = false,
    RespectNullableAnnotations = true, RespectRequiredConstructorParameters = true)]
[JsonSerializable(typeof(AccountSpec))]
internal partial class AccountJson : JsonSerializerContext;

internal sealed partial class SourceAccountProfile : ISourceAccount
{
    internal readonly AccountSpec Spec;
    internal readonly Uri Site;
    private readonly Dictionary<string, AccountRead> _reads;
    private readonly ConditionalWeakTable<SourceAccountGrant, AccountApi> _clients = new();
    public string IdentityField => Spec.IdentityField;
    public string Origin => Spec.Origin;
    public string Approval { get; }
    public string Slot { get; }
    public bool CanAddToPlaylist => Spec.Playlist is not null;

    private SourceAccountProfile(string id, AccountSpec spec)
    {
        Spec = spec;
        Site = new Uri(spec.Origin);
        _reads = spec.Reads.ToDictionary(r => r.Path, StringComparer.Ordinal);
        Approval = Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(spec, AccountJson.Default.AccountSpec)));
        // Outside the grammar of script-visible config fields. A grant can never
        // move to a different provider, server or cookie via a manifest update.
        Slot = "@account:" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(
            string.Join('|', id, Origin, spec.Cookie, spec.IdentityField))));
    }

    internal static bool TryCompile(string id, JsonElement declaration, MusicSourcePermissions permissions,
        List<SourceConfigFieldDefinition> fields, out SourceAccountProfile result)
    {
        result = null!;
        AccountSpec? spec;
        try { spec = declaration.Deserialize(AccountJson.Default.AccountSpec); }
        catch (JsonException) { return false; }
        if (spec is null || permissions.UsesUserBaseUri || permissions.AllowPrivateNetwork ||
            !Uri.TryCreate(spec.Origin, UriKind.Absolute, out var uri) || uri.Scheme != "https" ||
            uri.HostNameType != UriHostNameType.Dns || !uri.IsDefaultPort || uri.IsLoopback ||
            spec.Origin != "https://" + uri.IdnHost || !permissions.Hosts.Contains(uri.IdnHost, StringComparer.OrdinalIgnoreCase) ||
            !fields.Any(f => f.Key == spec.IdentityField && f.Type == SourceConfigFieldType.Text && !f.Required) ||
            !Name(spec.Cookie) || !Name(spec.Code) || !Path(spec.IdentityPath) ||
            !Paths(spec.IdentityKeys) || spec.Expired.Length is < 1 or > 12 || spec.Blocked.Length > 24 ||
            spec.SpacingMs is < 100 or > 5000 || spec.CooldownSeconds is < 1 or > 600) return false;
        var qr = spec.Qr;
        if (!Route(qr.Start) || !Field(qr.Key) || !Route(qr.Link, "{key}") || !Route(qr.Poll, "{key}") ||
            (qr.DeviceCookie != null && (!Name(qr.DeviceCookie) || qr.DeviceCookie == spec.Cookie)) ||
            new HashSet<int> { qr.Waiting, qr.Confirm, qr.Accepted, qr.Expired }.Count != 4) return false;

        if (spec.Reads.Length is < 1 or > 48) return false;
        var paths = new HashSet<string>(StringComparer.Ordinal);
        foreach (var read in spec.Reads)
        {
            if (read is null || !Path(read.Path) || !paths.Add(read.Path) || read.CacheSeconds is < 0 or > 600 ||
                (read.CacheSeconds > 0 && read.Queries != null) ||
                (read.Fields != null && !Paths(read.Fields)) || (read.Flatten != null && (!Field(read.Flatten) || read.Fields is null)) ||
                (read.Queries != null && (read.Queries.Length is 0 or > 8 ||
                    read.Queries.Any(q => q is null || q.Count is 0 or > 16 ||
                        q.Any(pair => !Name(pair.Key) || !Rule(pair.Value)))))) return false;
        }
        if (spec.Playlist is { } p &&
            (!Route(p.Track, "{track}") || !Route(p.List, "{user}", "{limit}", "{offset}") ||
             !Path(p.Add) || paths.Contains(p.Add) || !Paths(p.Ids) || !Paths(p.Owners) ||
             !Field(p.Tracks) || !Field(p.Artists) || !Field(p.Items) || !Field(p.More) ||
             !Field(p.Subscribed) || !Name(p.Name) || !Name(p.SuccessFlag) ||
             p.Receipts.Length > 8 || !p.Receipts.All(Name) || p.PageSize is < 1 or > 100 ||
             p.Form.Count is < 2 or > 16 || p.Form.Any(k => !Name(k.Key) || k.Value is not { Length: > 0 and <= 256 }) ||
             !p.Form.Values.Any(v => v.Contains("{track}")) || !p.Form.Values.Any(v => v.Contains("{playlist}"))))
            return false;

        result = new(id, spec);
        return true;
    }

    private static bool Name(string? s) => s is { Length: > 0 and <= 64 } && s.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-');
    private static bool Field(string? s) => s is { Length: > 0 and <= 128 } && s.Split('.').All(Name);
    private static bool Paths(string[] values) => values.Length is > 0 and <= 96 && values.All(Field);
    private static bool Path(string? path) => path is { Length: > 1 and <= 256 } && path[0] == '/' &&
        !path.Contains("//") && path.All(c => char.IsAsciiLetterOrDigit(c) || c is '/' or '_' or '-');
    private static bool Route(string route, params string[] required) =>
        route.Length <= 1024 && Path(route.Split('?')[0]) && required.All(s => route.Contains(s, StringComparison.Ordinal)) &&
        !route.Any(c => c is '#' or '\\' || char.IsControl(c));

    private static bool Rule(string? rule) => rule is "id" or "identity" or "idArray" ||
        (rule is { Length: > 0 and <= 128 } &&
            ((rule.StartsWith("objects:", StringComparison.Ordinal) && Name(rule[8..])) ||
             (rule.StartsWith("one:", StringComparison.Ordinal) && rule[4..].Split(',').All(Name)) ||
             (rule.Split(':') is ["range", var a, var b] && int.TryParse(a, CultureInfo.InvariantCulture, out int lo) && int.TryParse(b, CultureInfo.InvariantCulture, out int hi) && lo <= hi)));

    internal static bool IsId(string? id) => id is { Length: > 0 and <= 64 } &&
        id.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-');
    private static bool Matches(string rule, string value, string identity)
    {
        if (rule == "identity") return value == identity;
        if (rule == "id") return IsId(value);
        if (rule.StartsWith("one:", StringComparison.Ordinal))
            return rule[4..].Split(',').Contains(value, StringComparer.Ordinal);
        if (rule.Split(':') is ["range", var lo, var hi])
            return int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out int number) &&
                number >= int.Parse(lo, CultureInfo.InvariantCulture) && number <= int.Parse(hi, CultureInfo.InvariantCulture);
        if (value.Length > 2048) return false;
        try
        {
            using var json = JsonDocument.Parse(value);
            var root = json.RootElement;
            if (root.ValueKind != JsonValueKind.Array || root.GetArrayLength() is 0 or > 30) return false;
            if (rule == "idArray") return root.GetArrayLength() == 1 && IsId(Id(root[0]));
            foreach (var row in root.EnumerateArray())
                if (row.ValueKind != JsonValueKind.Object || row.EnumerateObject().Count() != 1 ||
                    !row.TryGetProperty(rule[8..], out var id) || !IsId(Id(id))) return false;
            return true;
        }
        catch (JsonException) { return false; }
    }

    internal static bool TryPropertyUnique(JsonElement obj, string name, out JsonElement value, out bool duplicated)
    {
        value = default;
        duplicated = false;
        if (obj.ValueKind != JsonValueKind.Object) return false;
        bool found = false;
        foreach (var property in obj.EnumerateObject())
        {
            if (!property.NameEquals(name)) continue;
            if (found)
            {
                value = default;
                duplicated = true;
                return false;
            }
            value = property.Value;
            found = true;
        }
        return found;
    }

    internal static bool TryAtUnique(JsonElement value, string path, out JsonElement result, out bool duplicated)
    {
        result = value;
        duplicated = false;
        foreach (string part in path.Split('.'))
        {
            if (!TryPropertyUnique(result, part, out result, out duplicated))
            {
                result = default;
                return false;
            }
        }
        return true;
    }

    internal static JsonElement At(JsonElement value, string path) =>
        TryAtUnique(value, path, out var result, out _) ? result : default;

    internal static string? Id(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.String => value.GetString(),
        JsonValueKind.Number when value.TryGetInt64(out var n) && n > 0 => n.ToString(CultureInfo.InvariantCulture),
        _ => null
    };

    internal static string ReadId(JsonElement row, string[] keys, bool requireFirst = false)
    {
        string? result = null;
        foreach (string path in keys)
        {
            bool found = TryAtUnique(row, path, out var value, out bool duplicated);
            if (duplicated) return "";
            if (!found && (!requireFirst || path != keys[0])) continue;
            string? id = Id(value);
            if (!IsId(id) || (result != null && result != id)) return "";
            result = id;
        }
        return result ?? "";
    }

    internal AccountApi Client(HttpClient http, SourceConnectionContext context)
    {
        if (context.AccountGrant is not { } grant || context.Config.ContainsKey("@signedOut") ||
            !context.Config.TryGetValue(IdentityField, out var uid) || grant.Identity != uid ||
            !IsId(uid) || !ValidCookie(grant.Value)) throw new WebDavException("AuthenticationFailed");
        return _clients.GetValue(grant, key => new AccountApi(this, key, http));
    }

    internal async Task<PluginHttpResponseDto> RequestAsync(HttpClient http, SourceConnectionContext context,
        PluginHttpRequestDto request, CancellationToken token)
    {
        if (request.Method != "GET" || request.FollowRedirects != false || request.Body != null ||
            request.Headers is { Count: > 0 } || request.Url is not { Length: <= 4096 } raw ||
            !Uri.TryCreate(raw, UriKind.Absolute, out var url) ||
            raw != Origin + url.PathAndQuery || !_reads.TryGetValue(url.AbsolutePath, out var rule))
            throw new WebDavException("PluginHostBlocked");
        if (context.AccountGrant is not { } grant) throw new WebDavException("AuthenticationFailed");
        context.Retirement.ThrowIfCancellationRequested();
        var query = new Dictionary<string, string>(StringComparer.Ordinal);
        if (url.Query.Length > 1)
            foreach (string part in url.Query[1..].Split('&'))
            {
                int eq = part.IndexOf('=');
                if (eq <= 0 || !query.TryAdd(part[..eq], Uri.UnescapeDataString(part[(eq + 1)..])))
                    throw new WebDavException("PluginHostBlocked");
            }
        if (rule.Queries == null ? query.Count != 0 :
            !rule.Queries.Any(q => q.Count == query.Count && q.All(pair => query.TryGetValue(pair.Key, out var value) &&
                Matches(pair.Value, value, grant.Identity)))) throw new WebDavException("PluginHostBlocked");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token, context.Retirement);
        timeout.CancelAfter(Math.Clamp(request.TimeoutMs ?? 9500, 250, 15000));
        try
        {
            string target = rule.Path;
            if (query.Count != 0)
                target += "?" + string.Join('&', query.Select(p => p.Key + "=" + Uri.EscapeDataString(p.Value)));
            string body = await Client(http, context).ReadAsync(rule, target, timeout.Token).ConfigureAwait(false);
            return new PluginHttpResponseDto { Ok = true, Status = 200, Text = body, Url = raw };
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested && !context.Retirement.IsCancellationRequested)
        {
            throw new WebDavException("ConnectionFailed");
        }
    }
}
