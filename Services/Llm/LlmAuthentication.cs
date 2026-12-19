using System;
using WinUIMusicPlayer.Model;

namespace WinUIMusicPlayer.Services.Llm;

internal static class LlmAuthentication
{
    // 兼容协议不等于官方服务。仅限制已知云服务主机，保留自建网关与本地模型的免密用法。
    internal static bool RequiresApiKey(LlmProviderProfile profile) =>
        Uri.TryCreate(profile.BaseUrl, UriKind.Absolute, out var uri) && RequiresApiKey(uri);

    private static bool RequiresApiKey(Uri endpoint)
    {
        string host = endpoint.IdnHost.TrimEnd('.').ToLowerInvariant();
        return host is "api.openai.com" or "api.deepseek.com" or "generativelanguage.googleapis.com"
            or "api.anthropic.com" or "openrouter.ai" or "api.siliconflow.cn" or "api.minimaxi.com"
            or "api.kimi.com" or "open.bigmodel.cn"
            || host.EndsWith(".openai.azure.com", StringComparison.Ordinal)
            || host.EndsWith(".cognitiveservices.azure.com", StringComparison.Ordinal);
    }

    internal static void EnsureAuthorized(Uri endpoint, string? apiKey)
    {
        if (string.IsNullOrWhiteSpace(apiKey) && RequiresApiKey(endpoint))
            throw new LlmTranslationException(LlmFailureKind.AuthOrAccountFatal, "This provider requires an API key.")
            {
                ErrorCode = LlmErrorCode.ApiKeyRequired
            };
    }
}
