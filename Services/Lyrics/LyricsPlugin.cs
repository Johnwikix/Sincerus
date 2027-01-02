using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.WebService;

namespace WinUIMusicPlayer.Services.Lyrics;

/// <summary>声明式单曲接口。插件不能执行代码、读文件、指定请求头或访问账号凭据。</summary>
internal sealed class LyricsPlugin
{
    private const int MaxFolders = 32;
    private const int MaxManifestBytes = 16 * 1024;
    private readonly Uri _endpoint;
    private readonly Dictionary<string, string> _query = new(StringComparer.Ordinal);
    private readonly string[] _lyricsPath;
    private readonly string[]? _translationPath;
    private readonly LyricsPluginRequest _request;

    internal static void Load(string root, LyricsPluginRequest request, List<LyricsProvider> providers, ILogger logger)
    {
        try
        {
            if (!Directory.Exists(root) || IsLink(root)) return;
            var order = Comparer<string>.Create(static (left, right) =>
            {
                int result = StringComparer.OrdinalIgnoreCase.Compare(left, right);
                return result != 0 ? result : StringComparer.Ordinal.Compare(left, right);
            });
            // Enumeration order is unstable. Keep just the lexically first MaxFolders candidates.
            var folders = new SortedSet<string>(order);
            bool truncated = false;
            foreach (var folder in Directory.EnumerateDirectories(root))
            {
                if (folders.Count == MaxFolders)
                {
                    truncated = true;
                    if (order.Compare(folder, folders.Max) >= 0) continue;
                    folders.Remove(folders.Max!);
                }
                folders.Add(folder);
            }
            if (truncated)
                logger.LogWarning("Too many lyrics plugin folders in {Root}", root);
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (string folder in folders)
            {
                try
                {
                    string path = Path.Combine(folder, "manifest.json");
                    if (IsLink(folder) || IsLink(path)) continue;
                    using var file = File.OpenRead(path);
                    if (file.Length is <= 0 or > MaxManifestBytes) throw new InvalidDataException();
                    byte[] bytes = new byte[file.Length];
                    file.ReadExactly(bytes);
                    ReadOnlyMemory<byte> json = bytes;
                    if (json.Span.StartsWith(Encoding.UTF8.Preamble)) json = json[Encoding.UTF8.Preamble.Length..];
                    using var manifest = JsonDocument.Parse(json,
                        new JsonDocumentOptions { MaxDepth = 8, AllowDuplicateProperties = false });
                    var data = manifest.RootElement;
                    string id = Required(data, "id", 64);
                    if (data.GetProperty("schemaVersion").GetInt32() != 1 ||
                        !char.IsAsciiLetterOrDigit(id[0]) || id.AsSpan().ContainsAnyExcept("abcdefghijklmnopqrstuvwxyz0123456789.-_"))
                        throw new InvalidDataException();
                    string name = Required(data, "name", 80);
                    var plugin = new LyricsPlugin(data, request);
                    string host = plugin._endpoint.IdnHost;
                    if (plugin._endpoint.IsLoopback || host.TrimEnd('.').EndsWith(".localhost", StringComparison.OrdinalIgnoreCase)
                        || !host.TrimEnd('.').Contains('.')) throw new InvalidDataException();
                    if (!seen.Add(id)) throw new InvalidDataException("Duplicate lyrics plugin ID");
                    providers.Add(new("plugin." + id, name, plugin.LookupAsync,
                        ManifestHash: Convert.ToHexString(SHA256.HashData(bytes)), Host: host));
                }
                catch (Exception ex) { logger.LogWarning(ex, "Ignoring invalid lyrics plugin {Folder}", folder); }
            }
        }
        catch (Exception ex) { logger.LogWarning(ex, "Could not enumerate lyrics plugins in {Root}", root); }
    }

    private static bool IsLink(string path) => (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;

    private static string Required(JsonElement data, string key, int limit)
    {
        string? value = data.GetProperty(key).GetString();
        if (string.IsNullOrWhiteSpace(value) || value.Length > limit) throw new InvalidDataException();
        foreach (char c in value)
            if (char.IsControl(c) || CharUnicodeInfo.GetUnicodeCategory(c) == UnicodeCategory.Format)
                throw new InvalidDataException();
        return value;
    }

    private LyricsPlugin(JsonElement data, LyricsPluginRequest request)
    {
        _request = request;
        _endpoint = new Uri(Required(data, "endpoint", 1024), UriKind.Absolute);
        if (_endpoint.Scheme != Uri.UriSchemeHttps || !_endpoint.IsDefaultPort ||
            _endpoint.HostNameType != UriHostNameType.Dns || _endpoint.UserInfo.Length != 0 ||
            _endpoint.Query.Length != 0 || _endpoint.Fragment.Length != 0)
            throw new InvalidDataException();
        foreach (var property in data.GetProperty("query").EnumerateObject())
        {
            string? field = property.Value.GetString();
            if (property.Name.Length is < 1 or > 64 || field is not ("title" or "artist" or "album" or "durationSeconds")
                || _query.Count >= 8) throw new InvalidDataException();
            _query.Add(property.Name, field);
        }
        if (!_query.ContainsValue("title")) throw new InvalidDataException();
        _lyricsPath = ReadPath(data, "lyrics");
        if (data.TryGetProperty("translation", out var translation) && translation.ValueKind != JsonValueKind.Null)
            _translationPath = ReadPath(data, "translation");
    }

    private static string[] ReadPath(JsonElement data, string key)
    {
        string[] path = Required(data, key, 160).Split('.');
        if (path.Length > 8 || Array.Exists(path, string.IsNullOrWhiteSpace)) throw new InvalidDataException();
        return path;
    }

    private static string? ReadText(JsonElement element, string[] path, bool required)
    {
        foreach (string field in path)
        {
            if (element.ValueKind != JsonValueKind.Object || !element.TryGetProperty(field, out element))
            {
                if (required) throw new InvalidDataException("Missing lyrics field");
                return null;
            }
        }
        string? text = element.GetString();
        if (text?.Length > LyricsParser.MaxContentLength) throw new InvalidDataException();
        return text;
    }

    private async Task<(string Lyrics, string Trans, LyricsSearchStatus Status)> LookupAsync(Music music, CancellationToken token)
    {
        var url = new StringBuilder(_endpoint.AbsoluteUri);
        foreach (var (key, field) in _query)
        {
            string value = field switch
            {
                "title" => music.Title,
                "artist" => music.Author,
                "album" => music.Album,
                "durationSeconds" => Math.Round(music.Duration.TotalSeconds, MidpointRounding.AwayFromZero)
                    .ToString(CultureInfo.InvariantCulture),
                _ => throw new InvalidDataException(),
            };
            if (value.Length > 1024) throw new InvalidDataException();
            url.Append(url.Length == _endpoint.AbsoluteUri.Length ? '?' : '&')
                .Append(Uri.EscapeDataString(key)).Append('=').Append(Uri.EscapeDataString(value));
        }
        var (status, body) = await _request(new Uri(url.ToString()), token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        if (status is 404 or 204) return ("", "", LyricsSearchStatus.NoResult);
        if (status != 200) return ("", "", LyricsSearchStatus.NetworkError);
        var json = body.AsMemory(body.StartsWith('\uFEFF') ? 1 : 0);
        using var response = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 32, AllowDuplicateProperties = false });
        string? lyrics = ReadText(response.RootElement, _lyricsPath, required: true);
        if (string.IsNullOrWhiteSpace(lyrics)) return ("", "", LyricsSearchStatus.NoResult);
        string? translation = _translationPath is null ? null : ReadText(response.RootElement, _translationPath, required: false);
        return (lyrics, translation ?? "", LyricsSearchStatus.Found);
    }
}
