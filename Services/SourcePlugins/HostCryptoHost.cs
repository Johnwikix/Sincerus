#nullable enable
using System;
using System.Collections.Generic;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace WinUIMusicPlayer.Services.SourcePlugins;

/// <summary>向 JS 来源插件提供的受控加密与编码宿主原语（支持在宿主侧展开 {{secret:key}} / {{secretJson:key}} / {{secretUri:key}} 占位符）。</summary>
internal static partial class HostCryptoHost
{
    private const int MaxInputChars = 1024 * 1024;
    private const int MaxRandomBytes = 128;

    [GeneratedRegex(@"\{\{secret(Json|Uri)?:([A-Za-z_][A-Za-z0-9_]{0,39})\}\}", RegexOptions.CultureInvariant)]
    internal static partial Regex SecretPlaceholderRegex();

    public static bool ContainsSecretPlaceholder(string? input) =>
        !string.IsNullOrEmpty(input) && input.Contains("{{secret", StringComparison.Ordinal) && SecretPlaceholderRegex().IsMatch(input);

    public static string ExpandSecretPlaceholders(string input, IReadOnlyDictionary<string, string>? secrets)
    {
        if (string.IsNullOrEmpty(input) || !input.Contains("{{secret", StringComparison.Ordinal))
            return input;
        if (secrets is null || secrets.Count == 0)
            return SecretPlaceholderRegex().Replace(input, string.Empty);

        return SecretPlaceholderRegex().Replace(input, match =>
        {
            string mode = match.Groups[1].Value;
            string key = match.Groups[2].Value;
            string raw = secrets.TryGetValue(key, out var val) ? val ?? string.Empty : string.Empty;
            if (raw.Length == 0) return string.Empty;
            return mode switch
            {
                "Json" => JsonEncodedText.Encode(raw).ToString(),
                "Uri" => Uri.EscapeDataString(raw),
                _ => raw
            };
        });
    }

    public static string Md5Hex(string text, IReadOnlyDictionary<string, string>? secrets = null)
    {
        string expanded = EnsureBounded(secrets is null ? text : ExpandSecretPlaceholders(text, secrets));
        return Convert.ToHexStringLower(MD5.HashData(Encoding.UTF8.GetBytes(expanded)));
    }

    public static string Sha256Hex(string text, IReadOnlyDictionary<string, string>? secrets = null)
    {
        string expanded = EnsureBounded(secrets is null ? text : ExpandSecretPlaceholders(text, secrets));
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(expanded)));
    }

    public static string HmacSha256Hex(string keyText, string messageText, IReadOnlyDictionary<string, string>? secrets = null)
    {
        string key = EnsureBounded(secrets is null ? keyText : ExpandSecretPlaceholders(keyText, secrets));
        string message = EnsureBounded(secrets is null ? messageText : ExpandSecretPlaceholders(messageText, secrets));
        return Convert.ToHexStringLower(HMACSHA256.HashData(Encoding.UTF8.GetBytes(key), Encoding.UTF8.GetBytes(message)));
    }

    public static string RandomHex(int byteCount)
    {
        int clamped = Math.Clamp(byteCount, 1, MaxRandomBytes);
        Span<byte> buffer = stackalloc byte[clamped];
        RandomNumberGenerator.Fill(buffer);
        return Convert.ToHexStringLower(buffer);
    }

    public static string Base64Encode(string text, IReadOnlyDictionary<string, string>? secrets = null)
    {
        string expanded = EnsureBounded(secrets is null ? text : ExpandSecretPlaceholders(text, secrets));
        return Convert.ToBase64String(Encoding.UTF8.GetBytes(expanded));
    }

    public static string Base64Decode(string base64)
    {
        string bounded = EnsureBounded(base64);
        return Encoding.UTF8.GetString(Convert.FromBase64String(bounded));
    }

    private static string EnsureBounded(string value)
    {
        if (value.Length > MaxInputChars)
            throw new ArgumentException("Crypto input exceeds size limit.");
        return value;
    }
}
