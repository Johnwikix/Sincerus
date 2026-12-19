using System;
using System.Globalization;
using System.Linq;
using WinUIMusicPlayer.Services.Llm;

namespace WinUIMusicPlayer.Utils;

internal static class LlmLocalizedErrors
{
    internal static string Format(LlmErrorCode code, string[]? args, string? fallback)
    {
        if (code != LlmErrorCode.None &&
            LlmErrorClassifier.GetErrorCodeResourceKey(code) is { } key)
        {
            string pattern = ToolUtils.GetString(key);
            if (!string.IsNullOrWhiteSpace(pattern) && !string.Equals(pattern, key, StringComparison.Ordinal))
            {
                if (args is { Length: > 0 })
                {
                    try { return string.Format(CultureInfo.CurrentCulture, pattern, args); }
                    catch (FormatException) { }
                }
                return pattern;
            }
        }
        return fallback ?? string.Empty;
    }

    internal static string Format(Exception ex)
    {
        if (ex is LlmTranslationException lte)
            return Format(lte.ErrorCode, lte.ErrorArgs, lte.Message);
        if (ex is AggregateException agg &&
            agg.Flatten().InnerExceptions.FirstOrDefault(e => e is LlmTranslationException) is LlmTranslationException innerLte)
        {
            return Format(innerLte.ErrorCode, innerLte.ErrorArgs, innerLte.Message);
        }
        return ex.Message;
    }

    internal static string FormatTestResult(LlmConnectionTestResult result)
        => Format(result.ErrorCode, result.ErrorArgs, result.Message);

    internal static string FormatBreakerReason(LlmCircuitStatus status)
        => Format(status.ReasonCode, status.ReasonArgs, status.Reason);

    internal static string FormatManualError(Services.ILlmTranslationService llm)
    {
        if (llm.LastManualErrorResourceKey is { } resKey)
        {
            string pattern = ToolUtils.GetString(resKey);
            if (!string.IsNullOrWhiteSpace(pattern) && !string.Equals(pattern, resKey, StringComparison.Ordinal))
            {
                if (llm.LastManualErrorArgs is { Length: > 0 } errArgs)
                {
                    try { return string.Format(CultureInfo.CurrentCulture, pattern, errArgs); }
                    catch (FormatException) { }
                }
                return pattern;
            }
        }
        return !string.IsNullOrWhiteSpace(llm.LastManualError)
            ? llm.LastManualError
            : ToolUtils.GetString("LlmManualTranslationFailed");
    }
}
