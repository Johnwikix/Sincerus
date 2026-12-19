using System;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.RegularExpressions;
using WinUIMusicPlayer.Model;

namespace WinUIMusicPlayer.Services.Llm;

public enum LlmErrorCode
{
    None = 0,
    ModelRequired = 1,
    InvalidBaseUrl = 2,
    InsecureHttpNotAllowed = 3,
    UnsupportedProtocol = 4,
    NoTranslatableLyrics = 5,
    LyricsTooLong = 6,
    DailyAutoLimitReached = 7,
    DuplicateProfileId = 8,
    SettingsTooLarge = 9,
    RedirectBlocked = 10,
    RequestTimedOut = 11,
    ModelListTimedOut = 12,
    ResponseTooLarge = 13,
    VaultAccessFailed = 14,
    FeatureDisabled = 15,
    ApiKeyRequired = 16,
    SettingsChanged = 17,
    TranslationTooLong = 18
}

public enum LlmFailureKind
{
    None = 0,
    ConfigurationFatal = 1,
    AuthOrAccountFatal = 2,
    RateLimited = 3,
    UnsupportedParameter = 4,
    Transient = 5,
    ContentOrFormatFailure = 6
}

[Flags]
internal enum LlmDowngradeFlags
{
    None = 0,
    StripTemperature = 1 << 0,
    StripMaxTokens = 1 << 1,
    StripReasoning = 1 << 2,
    CapAnthropicMaxTokens = 1 << 3,
    CapAnthropicMaxTokens16K = 1 << 4,
    CapAnthropicMaxTokens8K = 1 << 5,
    StripAll = StripTemperature | StripMaxTokens | StripReasoning
}

public sealed class LlmTranslationException : Exception
{
    public LlmFailureKind Kind { get; }
    public HttpStatusCode? StatusCode { get; }
    public TimeSpan? RetryAfter { get; }
    public LlmErrorCode ErrorCode { get; init; }
    public string[] ErrorArgs { get; init; } = [];
    internal LlmDowngradeFlags DowngradeHint { get; init; }

    public LlmTranslationException(
        LlmFailureKind kind,
        string message,
        HttpStatusCode? statusCode = null,
        TimeSpan? retryAfter = null,
        Exception? innerException = null)
        : base(message, innerException)
    {
        Kind = kind;
        StatusCode = statusCode;
        RetryAfter = retryAfter;
    }
}

internal static partial class LlmErrorClassifier
{
    private static readonly Regex BearerTokenRegex = CreateBearerTokenRegex();
    private static readonly Regex SkTokenRegex = CreateSkTokenRegex();

    [GeneratedRegex(@"Bearer\s+[A-Za-z0-9._\-]+", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex CreateBearerTokenRegex();

    [GeneratedRegex(@"\bsk-[A-Za-z0-9_\-]{8,}", RegexOptions.CultureInvariant)]
    private static partial Regex CreateSkTokenRegex();

    internal static string SanitizeMessage(string? message, string? secretToMask = null)
    {
        if (string.IsNullOrWhiteSpace(message)) return string.Empty;
        string cleaned = message.Replace('\r', ' ').Replace('\n', ' ').Trim();
        if (!string.IsNullOrWhiteSpace(secretToMask))
            cleaned = cleaned.Replace(secretToMask.Trim(), "[REDACTED]", StringComparison.Ordinal);
        cleaned = BearerTokenRegex.Replace(cleaned, "Bearer [REDACTED]");
        cleaned = SkTokenRegex.Replace(cleaned, "sk-[REDACTED]");
        return cleaned.Length > 240 ? cleaned[..240] + "…" : cleaned;
    }

    internal static LlmTranslationException ClassifyHttpFailure(
        LlmApiProtocol protocol,
        HttpStatusCode statusCode,
        string? reasonPhrase,
        HttpResponseHeaders? headers,
        string body,
        string? secretToMask)
    {
        string? detail = ExtractErrorDetail(body);
        string sanitizedDetail = SanitizeMessage(detail, secretToMask);
        string summary = string.IsNullOrEmpty(sanitizedDetail)
            ? $"HTTP {(int)statusCode} ({reasonPhrase})"
            : $"HTTP {(int)statusCode}: {sanitizedDetail}";

        TimeSpan? retryAfter = ParseRetryAfter(headers);
        int code = (int)statusCode;
        LlmFailureKind kind;
        LlmDowngradeFlags downgradeHint = LlmDowngradeFlags.None;
        LlmErrorCode errorCode = LlmErrorCode.None;
        string[] errorArgs = [];
        if (code is 401 or 402 or 403)
        {
            kind = LlmFailureKind.AuthOrAccountFatal;
        }
        else if (code == 404)
        {
            kind = LlmFailureKind.ConfigurationFatal;
        }
        else if (code == 429)
        {
            kind = LlmFailureKind.RateLimited;
        }
        else if (code is 400 or 422)
        {
            downgradeHint = DetectDowngradeFlags(protocol, detail ?? body);
            kind = downgradeHint != LlmDowngradeFlags.None
                ? LlmFailureKind.UnsupportedParameter
                : LlmFailureKind.ConfigurationFatal;
        }
        else if (code is >= 300 and < 400)
        {
            kind = LlmFailureKind.ConfigurationFatal;
            errorCode = LlmErrorCode.RedirectBlocked;
            errorArgs = [code.ToString(CultureInfo.InvariantCulture)];
            summary = $"HTTP {code} ({reasonPhrase}): Redirect blocked for security.";
        }
        else if (code == 408 || code >= 500)
        {
            kind = LlmFailureKind.Transient;
        }
        else if (code is >= 400 and < 500)
        {
            kind = LlmFailureKind.ConfigurationFatal;
        }
        else
        {
            kind = LlmFailureKind.Transient;
        }

        return new LlmTranslationException(kind, summary, statusCode, retryAfter)
        {
            DowngradeHint = downgradeHint,
            ErrorCode = errorCode,
            ErrorArgs = errorArgs
        };
    }

    internal static string? GetErrorCodeResourceKey(LlmErrorCode code) => code switch
    {
        LlmErrorCode.ModelRequired => "LlmErrModelRequired",
        LlmErrorCode.InvalidBaseUrl => "LlmErrInvalidBaseUrl",
        LlmErrorCode.InsecureHttpNotAllowed => "LlmErrInsecureHttp",
        LlmErrorCode.UnsupportedProtocol => "LlmErrUnsupportedProtocol",
        LlmErrorCode.NoTranslatableLyrics => "LlmErrNoTranslatableLyrics",
        LlmErrorCode.LyricsTooLong => "LlmErrLyricsTooLong",
        LlmErrorCode.TranslationTooLong => "LlmErrTranslationTooLong",
        LlmErrorCode.DailyAutoLimitReached => "LlmErrDailyLimitFormat",
        LlmErrorCode.DuplicateProfileId => "LlmErrDuplicateProfileId",
        LlmErrorCode.SettingsTooLarge => "LlmErrSettingsTooLarge",
        LlmErrorCode.RedirectBlocked => "LlmErrRedirectBlocked",
        LlmErrorCode.RequestTimedOut => "LlmErrRequestTimedOut",
        LlmErrorCode.ModelListTimedOut => "LlmErrModelListTimedOut",
        LlmErrorCode.ResponseTooLarge => "LlmErrResponseTooLarge",
        LlmErrorCode.VaultAccessFailed => "LlmErrVaultAccessFailed",
        LlmErrorCode.FeatureDisabled => "LlmErrFeatureDisabled",
        LlmErrorCode.ApiKeyRequired => "LlmErrApiKeyRequired",
        LlmErrorCode.SettingsChanged => "LlmErrSettingsChanged",
        _ => null
    };

    internal static string GetFailureKindResourceKey(LlmFailureKind kind) => kind switch
    {
        LlmFailureKind.AuthOrAccountFatal => "LlmFailureAuth",
        LlmFailureKind.ConfigurationFatal => "LlmFailureConfig",
        LlmFailureKind.RateLimited => "LlmFailureRateLimit",
        LlmFailureKind.UnsupportedParameter => "LlmFailureUnsupportedParam",
        LlmFailureKind.Transient => "LlmFailureTransient",
        LlmFailureKind.ContentOrFormatFailure => "LlmFailureContent",
        _ => "LlmFailureTransient"
    };

    private static bool IsMaxTokensLimitMessage(string text)
    {
        return text.Contains("max_tokens", StringComparison.OrdinalIgnoreCase)
            || text.Contains("max_completion_tokens", StringComparison.OrdinalIgnoreCase)
            || text.Contains("max_output_tokens", StringComparison.OrdinalIgnoreCase)
            || text.Contains("maxOutputTokens", StringComparison.OrdinalIgnoreCase)
            || (text.Contains("in the completion", StringComparison.OrdinalIgnoreCase)
                && text.Contains("context length", StringComparison.OrdinalIgnoreCase))
            || (text.Contains("completion tokens", StringComparison.OrdinalIgnoreCase)
                && (text.Contains("too large", StringComparison.OrdinalIgnoreCase)
                    || text.Contains("at most", StringComparison.OrdinalIgnoreCase)
                    || text.Contains("exceeds", StringComparison.OrdinalIgnoreCase)));
    }

    private static bool IsUnsupportedParameterMessage(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;
        return text.Contains("temperature", StringComparison.OrdinalIgnoreCase)
            || IsMaxTokensLimitMessage(text)
            || IsReasoningParameterMessage(text)
            || text.Contains("unsupported parameter", StringComparison.OrdinalIgnoreCase)
            || text.Contains("unknown parameter", StringComparison.OrdinalIgnoreCase)
            || text.Contains("unrecognized request argument", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsReasoningParameterMessage(string text)
    {
        bool hasUnsupportedValue = text.Contains("unsupported value", StringComparison.OrdinalIgnoreCase)
            || text.Contains("invalid value", StringComparison.OrdinalIgnoreCase);
        bool mentionsEffortOrBudget = text.Contains("minimal", StringComparison.OrdinalIgnoreCase)
            || text.Contains("effort", StringComparison.OrdinalIgnoreCase)
            || text.Contains("budget", StringComparison.OrdinalIgnoreCase);

        return text.Contains("reasoning_effort", StringComparison.OrdinalIgnoreCase)
            || text.Contains("reasoning", StringComparison.OrdinalIgnoreCase)
            || text.Contains("thinking", StringComparison.OrdinalIgnoreCase)
            || text.Contains("budget_tokens", StringComparison.OrdinalIgnoreCase)
            || text.Contains("thinking_budget", StringComparison.OrdinalIgnoreCase)
            || text.Contains("thinking_level", StringComparison.OrdinalIgnoreCase)
            || text.Contains("thinkingConfig", StringComparison.OrdinalIgnoreCase)
            || text.Contains("thinkingBudget", StringComparison.OrdinalIgnoreCase)
            || text.Contains("budget 0", StringComparison.OrdinalIgnoreCase)
            || text.Contains("cannot be disabled", StringComparison.OrdinalIgnoreCase)
            || text.Contains("disable thinking", StringComparison.OrdinalIgnoreCase)
            || text.Contains("chat_template_kwargs", StringComparison.OrdinalIgnoreCase)
            || text.Contains("enable_thinking", StringComparison.OrdinalIgnoreCase)
            || text.Contains("extra_forbidden", StringComparison.OrdinalIgnoreCase)
            || text.Contains("unknown field", StringComparison.OrdinalIgnoreCase)
            || (hasUnsupportedValue && mentionsEffortOrBudget);
    }

    internal static bool IsModelOrEndpointNotFoundMessage(string? text)
    {
        if (string.IsNullOrWhiteSpace(text) || !text.Contains("model", StringComparison.OrdinalIgnoreCase))
            return false;
        return text.Contains("not found", StringComparison.OrdinalIgnoreCase)
            || text.Contains("does not exist", StringComparison.OrdinalIgnoreCase)
            || text.Contains("invalid model", StringComparison.OrdinalIgnoreCase)
            || text.Contains("unknown model", StringComparison.OrdinalIgnoreCase)
            || text.Contains("not available", StringComparison.OrdinalIgnoreCase);
    }

    internal static LlmDowngradeFlags DetectDowngradeFlags(LlmApiProtocol protocol, string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return LlmDowngradeFlags.None;

        var flags = LlmDowngradeFlags.None;
        if (text.Contains("temperature", StringComparison.OrdinalIgnoreCase))
            flags |= LlmDowngradeFlags.StripTemperature;

        if (IsMaxTokensLimitMessage(text))
        {
            flags |= protocol == LlmApiProtocol.Anthropic
                ? LlmDowngradeFlags.CapAnthropicMaxTokens
                : LlmDowngradeFlags.StripMaxTokens;
        }

        if (IsReasoningParameterMessage(text))
            flags |= LlmDowngradeFlags.StripReasoning;

        if (flags == LlmDowngradeFlags.None && IsUnsupportedParameterMessage(text))
            flags = LlmDowngradeFlags.StripAll;

        return flags;
    }

    private static TimeSpan? ParseRetryAfter(HttpResponseHeaders? headers)
    {
        if (headers?.RetryAfter is not { } retry) return null;
        if (retry.Delta is { } delta) return delta;
        if (retry.Date is { } date)
        {
            TimeSpan span = date - DateTimeOffset.UtcNow;
            return span > TimeSpan.Zero ? span : TimeSpan.Zero;
        }
        return null;
    }

    private static string? ExtractErrorDetail(string body)
    {
        if (string.IsNullOrWhiteSpace(body)) return null;
        try
        {
            using JsonDocument json = JsonDocument.Parse(body);
            JsonElement root = json.RootElement;
            if (root.ValueKind == JsonValueKind.Object)
            {
                if (root.TryGetProperty("error", out JsonElement error))
                {
                    if (error.ValueKind == JsonValueKind.Object &&
                        error.TryGetProperty("message", out JsonElement nested) &&
                        nested.ValueKind == JsonValueKind.String)
                        return nested.GetString();
                    if (error.ValueKind == JsonValueKind.String)
                        return error.GetString();
                }
                if (root.TryGetProperty("message", out JsonElement msg) && msg.ValueKind == JsonValueKind.String)
                    return msg.GetString();
            }
            else if (root.ValueKind == JsonValueKind.Array && root.GetArrayLength() > 0)
            {
                JsonElement first = root[0];
                if (first.ValueKind == JsonValueKind.Object &&
                    first.TryGetProperty("error", out JsonElement error) &&
                    error.ValueKind == JsonValueKind.Object &&
                    error.TryGetProperty("message", out JsonElement nested) &&
                    nested.ValueKind == JsonValueKind.String)
                    return nested.GetString();
            }
        }
        catch (JsonException) { }
        return null;
    }
}
