using System;
using System.Net;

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
