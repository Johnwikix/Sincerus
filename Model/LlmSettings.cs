using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace WinUIMusicPlayer.Model;

/// <summary>主流在线与本地 LLM 接入协议族。</summary>
public enum LlmApiProtocol
{
    OpenAi = 0,
    Anthropic = 1,
    OpenAiResponses = 2,
    GoogleGemini = 3,
    AzureOpenAi = 4
}

public static class LlmProtocolDetection
{
    public static LlmApiProtocol Detect(string? baseUrl, LlmApiProtocol fallback = LlmApiProtocol.OpenAi)
    {
        if (string.IsNullOrWhiteSpace(baseUrl)) return fallback;
        string trimmed = baseUrl.Trim();
        if (trimmed.EndsWith('#')) trimmed = trimmed[..^1];
        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out Uri? uri)) return fallback;

        string host = uri.Host;
        string path = uri.AbsolutePath.TrimEnd('/');
        if (host.Contains("generativelanguage.googleapis.com", StringComparison.OrdinalIgnoreCase) ||
            path.Contains("/v1beta/models", StringComparison.OrdinalIgnoreCase) ||
            path.EndsWith(":generateContent", StringComparison.OrdinalIgnoreCase))
            return LlmApiProtocol.GoogleGemini;

        if (host.EndsWith(".openai.azure.com", StringComparison.OrdinalIgnoreCase) ||
            host.EndsWith(".cognitiveservices.azure.com", StringComparison.OrdinalIgnoreCase) ||
            path.Contains("/openai/deployments/", StringComparison.OrdinalIgnoreCase))
            return LlmApiProtocol.AzureOpenAi;

        if (host.Contains("anthropic", StringComparison.OrdinalIgnoreCase) ||
            path.Contains("/anthropic", StringComparison.OrdinalIgnoreCase) ||
            path.EndsWith("/v1/messages", StringComparison.OrdinalIgnoreCase))
            return LlmApiProtocol.Anthropic;

        if (path.EndsWith("/responses", StringComparison.OrdinalIgnoreCase))
            return LlmApiProtocol.OpenAiResponses;

        return fallback;
    }
}

public sealed record LlmProviderPreset(
    string Id,
    string DisplayName,
    LlmApiProtocol Protocol,
    string BaseUrl,
    string DefaultModel,
    string ApiVersion = "2024-10-21",
    bool AnthropicUseBearerAuth = false,
    string[]? SuggestedModels = null);

public static class LlmProviderPresets
{
    public static IReadOnlyList<LlmProviderPreset> All { get; } = (LlmProviderPreset[])
    [
        new("openai", "OpenAI (Chat Completions)", LlmApiProtocol.OpenAi, "https://api.openai.com/v1", "gpt-4o-mini",
            SuggestedModels: ["gpt-4o-mini", "gpt-4.1-mini", "gpt-4.1-nano", "gpt-4o"]),
        new("openai-responses", "OpenAI (Responses API)", LlmApiProtocol.OpenAiResponses, "https://api.openai.com/v1", "gpt-4o-mini",
            SuggestedModels: ["gpt-4o-mini", "gpt-4.1-mini", "gpt-4.1-nano", "gpt-5-mini"]),
        new("deepseek", "DeepSeek", LlmApiProtocol.OpenAi, "https://api.deepseek.com/v1", "deepseek-chat",
            SuggestedModels: ["deepseek-chat", "deepseek-reasoner"]),
        new("gemini", "Google Gemini", LlmApiProtocol.GoogleGemini, "https://generativelanguage.googleapis.com/v1beta", "gemini-2.5-flash",
            SuggestedModels: ["gemini-2.5-flash", "gemini-2.5-flash-lite", "gemini-2.5-pro"]),
        new("anthropic", "Anthropic Claude", LlmApiProtocol.Anthropic, "https://api.anthropic.com/v1", "claude-3-5-haiku-latest",
            SuggestedModels: ["claude-3-5-haiku-latest", "claude-haiku-4-5", "claude-sonnet-4-5"]),
        new("openrouter", "OpenRouter", LlmApiProtocol.OpenAi, "https://openrouter.ai/api/v1", "openai/gpt-4o-mini",
            SuggestedModels: ["openai/gpt-4o-mini", "google/gemini-2.5-flash", "deepseek/deepseek-chat"]),
        new("siliconflow", "SiliconFlow (硅基流动)", LlmApiProtocol.OpenAi, "https://api.siliconflow.cn/v1", "Qwen/Qwen2.5-7B-Instruct",
            SuggestedModels: ["Qwen/Qwen2.5-7B-Instruct", "deepseek-ai/DeepSeek-V3"]),
        new("minimax-cn-token-plan", "MiniMax CN (Token Plan)", LlmApiProtocol.OpenAi, "https://api.minimaxi.com/v1", "MiniMax-M4",
            SuggestedModels: ["MiniMax-M4", "MiniMax-M4-Highspeed", "MiniMax-M3.1-Flash", "MiniMax-M3", "MiniMax-M2.7"]),
        new("kimi-token-plan", "Kimi (Token Plan)", LlmApiProtocol.Anthropic, "https://api.kimi.com/coding", "kimi-for-coding",
            AnthropicUseBearerAuth: true,
            SuggestedModels: ["kimi-for-coding", "kimi-k3.1-pro-highspeed", "k3.1-pro"]),
        new("glm-token-plan", "GLM (Token Plan)", LlmApiProtocol.OpenAi, "https://open.bigmodel.cn/api/coding/paas/v4", "glm-4.7",
            SuggestedModels: ["glm-4.7", "glm-5", "glm-5.3", "glm-5.4", "glm-4.6"]),
        new("azure", "Azure OpenAI", LlmApiProtocol.AzureOpenAi, "https://your-resource.openai.azure.com", "gpt-4o-mini", "2024-10-21",
            SuggestedModels: ["gpt-4o-mini", "gpt-4o", "gpt-4.1-mini"]),
        new("ollama", "Ollama (Local)", LlmApiProtocol.OpenAi, "http://127.0.0.1:11434/v1", "qwen2.5:7b",
            SuggestedModels: ["qwen2.5:7b", "qwen3:8b", "gemma3:4b"]),
        new("vllm", "vLLM (Local)", LlmApiProtocol.OpenAi, "http://127.0.0.1:8000/v1", ""),
        new("custom", "Custom", LlmApiProtocol.OpenAi, "", "")
    ];
}

public sealed class LlmProviderProfile
{
    public const int DefaultMaxOutputTokens = 32768;
    public const int MinMaxOutputTokens = 1024;
    public const int MaxMaxOutputTokens = 131072;

    public static int NormalizeMaxOutputTokens(int value)
        => value <= 0 ? DefaultMaxOutputTokens : Math.Clamp(value, MinMaxOutputTokens, MaxMaxOutputTokens);

    public string Id { get; set; } = "default";
    public string Name { get; set; } = "OpenAI compatible";
    public LlmApiProtocol Protocol { get; set; } = LlmApiProtocol.OpenAi;
    public string BaseUrl { get; set; } = "https://api.openai.com/v1";
    public string Model { get; set; } = "gpt-4o-mini";
    public string TargetLanguage { get; set; } = "简体中文";
    public string ThinkingLevel { get; set; } = "off";
    public int MaxOutputTokens { get; set; } = DefaultMaxOutputTokens;
    public bool Enabled { get; set; }
    public bool SaveTranslationFile { get; set; }
    public string ApiVersion { get; set; } = "2024-10-21";
    public string ApiKeyBoundOrigin { get; set; } = "";
    public bool AllowInsecureHttp { get; set; }
    public bool AnthropicUseBearerAuth { get; set; }
    public int DwellSeconds { get; set; } = 3;
    public int DailyAutoLimit { get; set; } = 100;
}

public sealed class LlmSettingsFile
{
    public int SchemaVersion { get; set; } = 3;
    public bool FeatureEnabled { get; set; }
    public string ActiveProfileId { get; set; } = "default";
    public List<LlmProviderProfile> Profiles { get; set; } = [new()];
}

/// <summary>源生成的请求 DTO，避免发布配置中使用反射序列化。</summary>
internal sealed class LlmChatMessage
{
    [JsonPropertyName("role")]
    public string Role { get; set; } = "";

    [JsonPropertyName("content")]
    public string Content { get; set; } = "";
}

internal sealed class LlmChatTemplateKwargs
{
    [JsonPropertyName("enable_thinking")]
    public bool EnableThinking { get; set; }
}

internal sealed class LlmOpenAiRequest
{
    [JsonPropertyName("model")]
    public string Model { get; set; } = "";

    [JsonPropertyName("messages")]
    public List<LlmChatMessage> Messages { get; set; } = [];

    [JsonPropertyName("temperature")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public double? Temperature { get; set; }

    [JsonPropertyName("max_tokens")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? MaxTokens { get; set; }

    [JsonPropertyName("reasoning_effort")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ReasoningEffort { get; set; }

    [JsonPropertyName("chat_template_kwargs")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public LlmChatTemplateKwargs? ChatTemplateKwargs { get; set; }
}

internal sealed class LlmOpenAiResponsesReasoning
{
    [JsonPropertyName("effort")]
    public string Effort { get; set; } = "minimal";
}

internal sealed class LlmOpenAiResponsesRequest
{
    [JsonPropertyName("model")]
    public string Model { get; set; } = "";

    [JsonPropertyName("instructions")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Instructions { get; set; }

    [JsonPropertyName("input")]
    public string Input { get; set; } = "";

    [JsonPropertyName("temperature")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public double? Temperature { get; set; }

    [JsonPropertyName("max_output_tokens")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? MaxOutputTokens { get; set; }

    [JsonPropertyName("reasoning")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public LlmOpenAiResponsesReasoning? Reasoning { get; set; }
}

internal sealed class LlmAnthropicThinking
{
    [JsonPropertyName("type")]
    public string Type { get; set; } = "enabled";

    [JsonPropertyName("budget_tokens")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? BudgetTokens { get; set; }
}

internal sealed class LlmAnthropicRequest
{
    [JsonPropertyName("model")]
    public string Model { get; set; } = "";

    [JsonPropertyName("max_tokens")]
    public int MaxTokens { get; set; }

    [JsonPropertyName("system")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? System { get; set; }

    [JsonPropertyName("temperature")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public double? Temperature { get; set; }

    [JsonPropertyName("messages")]
    public List<LlmChatMessage> Messages { get; set; } = [];

    [JsonPropertyName("thinking")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public LlmAnthropicThinking? Thinking { get; set; }
}

internal sealed class LlmGeminiPart
{
    [JsonPropertyName("text")]
    public string Text { get; set; } = "";
}

internal sealed class LlmGeminiContent
{
    [JsonPropertyName("role")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Role { get; set; }

    [JsonPropertyName("parts")]
    public List<LlmGeminiPart> Parts { get; set; } = [];
}

internal sealed class LlmGeminiThinkingConfig
{
    [JsonPropertyName("thinkingBudget")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? ThinkingBudget { get; set; }

    [JsonPropertyName("thinkingLevel")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ThinkingLevel { get; set; }
}

internal sealed class LlmGeminiGenerationConfig
{
    [JsonPropertyName("temperature")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public double? Temperature { get; set; }

    [JsonPropertyName("maxOutputTokens")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? MaxOutputTokens { get; set; }

    [JsonPropertyName("thinkingConfig")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public LlmGeminiThinkingConfig? ThinkingConfig { get; set; }
}

internal sealed class LlmGeminiRequest
{
    [JsonPropertyName("systemInstruction")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public LlmGeminiContent? SystemInstruction { get; set; }

    [JsonPropertyName("contents")]
    public List<LlmGeminiContent> Contents { get; set; } = [];

    [JsonPropertyName("generationConfig")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public LlmGeminiGenerationConfig? GenerationConfig { get; set; }
}

internal sealed class LlmTranslationCacheEntry
{
    public int SchemaVersion { get; set; } = 1;
    public string OriginalHash { get; set; } = "";
    public string TargetLanguage { get; set; } = "";
    public string Model { get; set; } = "";
    public string TranslationLrc { get; set; } = "";
    public bool IsManualOverride { get; set; }
    // null 表示旧版覆盖。新覆盖仅适用于执行右键翻译时的独立译轨。
    public string? OverrideSourceHash { get; set; }
    public DateTime CachedAtUtc { get; set; }
}

internal sealed class LlmDailyQuotaState
{
    public string LocalDate { get; set; } = "";
    public int AutoUsed { get; set; }
}

[JsonSerializable(typeof(LlmSettingsFile))]
[JsonSerializable(typeof(LlmProviderProfile))]
[JsonSerializable(typeof(LlmDailyQuotaState))]
[JsonSourceGenerationOptions(WriteIndented = true)]
internal partial class LlmSettingsJsonContext : JsonSerializerContext { }

[JsonSerializable(typeof(LlmOpenAiRequest))]
[JsonSerializable(typeof(LlmOpenAiResponsesRequest))]
[JsonSerializable(typeof(LlmAnthropicRequest))]
[JsonSerializable(typeof(LlmGeminiRequest))]
[JsonSourceGenerationOptions(WriteIndented = false)]
internal partial class LlmRequestJsonContext : JsonSerializerContext { }

[JsonSerializable(typeof(LlmTranslationCacheEntry))]
[JsonSourceGenerationOptions(WriteIndented = false)]
internal partial class LlmCacheJsonContext : JsonSerializerContext { }
