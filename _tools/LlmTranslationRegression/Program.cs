using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using SQLite;
using WinUIMusicPlayer;
using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.Services;
using WinUIMusicPlayer.Services.Llm;
using WinUIMusicPlayer.Services.Lyrics;
using WinUIMusicPlayer.State;

if (args.Length > 0 && args[0] == "--live-probe")
{
    await RunLiveProbeFromEnvAsync();
    return;
}

int passed = 0;
void Check(bool condition, string message)
{
    if (!condition) throw new InvalidOperationException("FAIL: " + message);
    Console.WriteLine("PASS: " + message);
    passed++;
}

string tempRoot = Path.Combine(Path.GetTempPath(), "llm-translation-regression-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(tempRoot);
try
{
    await RunProtocolAndUrlChecksAsync(tempRoot, Check);
    await RunPipelineAndAlignmentChecksAsync(tempRoot, Check);
    await RunCircuitBreakerAndQuotaChecksAsync(tempRoot, Check);
    await RunCoordinatorStateMachineChecksAsync(tempRoot, Check);
    await RunCacheAndSidecarChecksAsync(tempRoot, Check);
    Console.WriteLine($"\nALL {passed} CHECKS PASSED.");
}
finally
{
    try { if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, true); }
    catch { }
}

static async Task RunProtocolAndUrlChecksAsync(string root, Action<bool, string> check)
{
    // 1. URL 归一化 & 安全校验
    CheckUrl(new LlmProviderProfile { Protocol = LlmApiProtocol.OpenAi, BaseUrl = "https://api.openai.com" },
        "https://api.openai.com/v1/chat/completions", "https://api.openai.com/v1/models", "OpenAI bare host");
    CheckUrl(new LlmProviderProfile { Protocol = LlmApiProtocol.OpenAi, BaseUrl = "https://api.deepseek.com/v1/" },
        "https://api.deepseek.com/v1/chat/completions", "https://api.deepseek.com/v1/models", "OpenAI /v1/ trailing slash");
    CheckUrl(new LlmProviderProfile { Protocol = LlmApiProtocol.OpenAi, BaseUrl = "https://proxy.example/custom/chat/completions" },
        "https://proxy.example/custom/chat/completions", "https://proxy.example/custom/models", "OpenAI full endpoint");
    CheckUrl(new LlmProviderProfile { Protocol = LlmApiProtocol.OpenAi, BaseUrl = "https://custom.example/raw/endpoint#" },
        "https://custom.example/raw/endpoint", null, "Verbatim # suffix skips path completion");
    CheckUrl(new LlmProviderProfile { Protocol = LlmApiProtocol.OpenAiResponses, BaseUrl = "https://api.openai.com/v1" },
        "https://api.openai.com/v1/responses", "https://api.openai.com/v1/models", "OpenAI Responses /v1");
    CheckUrl(new LlmProviderProfile { Protocol = LlmApiProtocol.Anthropic, BaseUrl = "https://proxy.example/anthropic" },
        "https://proxy.example/anthropic/v1/messages", "https://proxy.example/anthropic/v1/models", "Anthropic proxy without /v1");
    CheckUrl(new LlmProviderProfile { Protocol = LlmApiProtocol.Anthropic, BaseUrl = "https://api.anthropic.com/v1" },
        "https://api.anthropic.com/v1/messages", "https://api.anthropic.com/v1/models", "Anthropic official /v1");
    CheckUrl(new LlmProviderProfile { Protocol = LlmApiProtocol.GoogleGemini, BaseUrl = "https://generativelanguage.googleapis.com", Model = "models/gemini-2.5-flash" },
        "https://generativelanguage.googleapis.com/v1beta/models/gemini-2.5-flash:generateContent",
        "https://generativelanguage.googleapis.com/v1beta/models", "Gemini normalizes models/ prefix");
    CheckUrl(new LlmProviderProfile { Protocol = LlmApiProtocol.AzureOpenAi, BaseUrl = "https://myres.openai.azure.com", Model = "gpt-4o", ApiVersion = "2024-10-21" },
        "https://myres.openai.azure.com/openai/deployments/gpt-4o/chat/completions?api-version=2024-10-21",
        "https://myres.openai.azure.com/openai/models?api-version=2024-10-21", "Azure deployment URL");
    CheckUrl(new LlmProviderProfile { Protocol = LlmApiProtocol.AzureOpenAi, BaseUrl = "https://myres.openai.azure.com/openai/v1", Model = "gpt-4o" },
        "https://myres.openai.azure.com/openai/v1/chat/completions",
        "https://myres.openai.azure.com/openai/v1/models", "Azure /openai/v1 URL");

    LlmProviderPreset miniMaxPreset = LlmProviderPresets.All.Single(x => x.Id == "minimax-cn-token-plan");
    CheckUrl(new LlmProviderProfile { Protocol = miniMaxPreset.Protocol, BaseUrl = miniMaxPreset.BaseUrl, Model = miniMaxPreset.DefaultModel },
        "https://api.minimaxi.com/v1/chat/completions",
        "https://api.minimaxi.com/v1/models",
        "MiniMax CN Token Plan preset");

    LlmProviderPreset kimiPreset = LlmProviderPresets.All.Single(x => x.Id == "kimi-token-plan");
    CheckUrl(new LlmProviderProfile { Protocol = kimiPreset.Protocol, BaseUrl = kimiPreset.BaseUrl, Model = kimiPreset.DefaultModel, AnthropicUseBearerAuth = kimiPreset.AnthropicUseBearerAuth },
        "https://api.kimi.com/coding/v1/messages",
        "https://api.kimi.com/coding/v1/models",
        "Kimi Token Plan preset");

    LlmProviderPreset glmPreset = LlmProviderPresets.All.Single(x => x.Id == "glm-token-plan");
    CheckUrl(new LlmProviderProfile { Protocol = glmPreset.Protocol, BaseUrl = glmPreset.BaseUrl, Model = glmPreset.DefaultModel },
        "https://open.bigmodel.cn/api/coding/paas/v4/chat/completions",
        "https://open.bigmodel.cn/api/coding/paas/v4/models",
        "GLM Token Plan preset");

    check(kimiPreset.AnthropicUseBearerAuth, "Kimi Token Plan preset enables Anthropic Bearer auth");
    CheckUrl(new LlmProviderProfile { Protocol = LlmApiProtocol.OpenAi, BaseUrl = "https://api.kimi.com/coding" },
        "https://api.kimi.com/coding/v1/chat/completions",
        "https://api.kimi.com/coding/v1/models",
        "OpenAI Chat non-versioned subpath /coding");
    CheckUrl(new LlmProviderProfile { Protocol = LlmApiProtocol.OpenAiResponses, BaseUrl = "https://api.kimi.com/coding" },
        "https://api.kimi.com/coding/v1/responses",
        "https://api.kimi.com/coding/v1/models",
        "OpenAI Responses non-versioned subpath /coding");
    CheckUrl(new LlmProviderProfile { Protocol = LlmApiProtocol.OpenAi, BaseUrl = "https://proxy.example/subpath" },
        "https://proxy.example/subpath/v1/chat/completions",
        "https://proxy.example/subpath/v1/models",
        "OpenAI generic subpath /subpath");
    CheckUrl(new LlmProviderProfile { Protocol = LlmApiProtocol.OpenAi, BaseUrl = "https://generativelanguage.googleapis.com/v1beta/openai" },
        "https://generativelanguage.googleapis.com/v1beta/openai/chat/completions",
        "https://generativelanguage.googleapis.com/v1beta/openai/models",
        "OpenAI mid-path /v1beta/openai no double v1");
    check(LlmUrlHelper.BuildModelsUri(new LlmProviderProfile { Protocol = LlmApiProtocol.OpenAi, BaseUrl = "https://api.openai.com/v1/models" }).ToString()
        == "https://api.openai.com/v1/models", "OpenAI already-/models does not duplicate /models");
    check(LlmUrlHelper.BuildModelsUri(new LlmProviderProfile { Protocol = LlmApiProtocol.Anthropic, BaseUrl = "https://api.anthropic.com/v1/models" }).ToString()
        == "https://api.anthropic.com/v1/models", "Anthropic already-/models does not duplicate /models");
    CheckUrl(new LlmProviderProfile { Protocol = LlmApiProtocol.GoogleGemini, BaseUrl = "https://generativelanguage.googleapis.com/v1beta/models", Model = "gemini-2.5-flash" },
        "https://generativelanguage.googleapis.com/v1beta/models/gemini-2.5-flash:generateContent",
        "https://generativelanguage.googleapis.com/v1beta/models",
        "Gemini already-/models");
    check(LlmUrlHelper.BuildModelsUri(new LlmProviderProfile { Protocol = LlmApiProtocol.AzureOpenAi, BaseUrl = "https://myres.openai.azure.com/openai/models?api-version=2025-01-01-preview", Model = "gpt-4o" }).ToString()
        == "https://myres.openai.azure.com/openai/models?api-version=2025-01-01-preview",
        "Azure already-/models preserves api-version without duplicating /models");
    check(LlmUrlHelper.BuildModelsUri(new LlmProviderProfile { Protocol = LlmApiProtocol.AzureOpenAi, BaseUrl = "https://myres.openai.azure.com/openai/v1/models", Model = "gpt-4o" }).ToString()
        == "https://myres.openai.azure.com/openai/v1/models",
        "Azure /openai/v1 already-/models does not duplicate /models");
    CheckUrl(new LlmProviderProfile { Protocol = LlmApiProtocol.AzureOpenAi, BaseUrl = "https://myres.openai.azure.com/openai/deployments/dep1/chat/completions?api-version=2025-01-01-preview", ApiVersion = "2024-10-21" },
        "https://myres.openai.azure.com/openai/deployments/dep1/chat/completions?api-version=2025-01-01-preview",
        "https://myres.openai.azure.com/openai/models?api-version=2025-01-01-preview",
        "Azure deployment full URL preserves custom api-version without duplicate");
    CheckUrl(new LlmProviderProfile { Protocol = LlmApiProtocol.Anthropic, BaseUrl = "https://proxy.example/custom/messages" },
        "https://proxy.example/custom/messages",
        "https://proxy.example/custom/models",
        "Anthropic explicit /custom/messages");

    bool rejectedInsecure = false;
    try
    {
        LlmUrlHelper.BuildChatUri(new LlmProviderProfile { Protocol = LlmApiProtocol.OpenAi, BaseUrl = "http://remote.example/v1", AllowInsecureHttp = false });
    }
    catch (LlmTranslationException ex) when (ex.Kind == LlmFailureKind.ConfigurationFatal) { rejectedInsecure = true; }
    check(rejectedInsecure, "Non-local http:// endpoint rejected by default");
    CheckUrl(new LlmProviderProfile { Protocol = LlmApiProtocol.OpenAi, BaseUrl = "http://127.0.0.1:11434/v1" },
        "http://127.0.0.1:11434/v1/chat/completions", null, "Loopback http:// allowed without flag");

    // 2. 5 套协议报文 + 鉴权头 + thinking 剥离 + 400 降级 + 503 瞬态重试 + ListModels + 脱敏
    var handler = new RecordingHttpHandler();
    using var client = new LlmProtocolClient(handler, TimeSpan.Zero);

    // OpenAI Chat (含 loopback 空 Key 与 temperature 400 自动降级记忆)
    int chatAttempts = 0;
    handler.Responder = req =>
    {
        chatAttempts++;
        string body = req.Body;
        if (chatAttempts == 1)
        {
            check(body.Contains("\"temperature\":0.2") && body.Contains("\"max_tokens\":32768"), "First OpenAI attempt includes temperature and max_tokens=32768");
            return JsonResponse(HttpStatusCode.BadRequest, """{"error":{"message":"Unsupported parameter: temperature is not supported by this model"}}""");
        }
        check(!body.Contains("\"temperature\"") && body.Contains("\"max_tokens\":32768"), "Second attempt strips temperature while keeping max_tokens=32768 after 400 UnsupportedParameter");
        return JsonResponse(HttpStatusCode.OK, """{"choices":[{"finish_reason":"stop","message":{"reasoning_content":"hidden","content":"1|你好"}}]}""");
    };
    var loopbackProfile = new LlmProviderProfile { Protocol = LlmApiProtocol.OpenAi, BaseUrl = "http://127.0.0.1:11434/v1", Model = "o3-mini" };
    var chatRes = await client.CompleteAsync(loopbackProfile, null, "sys", "1|Hello", default);
    check(chatAttempts == 2 && chatRes.Text == "1|你好", "OpenAI loopback empty key + 400 parameter downgrade works");

    // 下一次同模型请求直接跳过 temperature (只发 1 次请求)
    int beforeThird = chatAttempts;
    var chatRes2 = await client.CompleteAsync(loopbackProfile, null, "sys", "1|World", default);
    check(chatAttempts == beforeThird + 1 && chatRes2.Text == "1|你好", "Downgrade flag is cached per endpoint and model");

    // OpenAI Responses
    handler.Responder = req =>
    {
        check(req.Uri.AbsolutePath == "/v1/responses" && req.Headers.TryGetValue("Authorization", out var auth) && auth == "Bearer rkey",
            "OpenAI Responses path and Bearer auth");
        check(req.Body.Contains("\"instructions\"") && req.Body.Contains("\"input\"") && req.Body.Contains("\"max_output_tokens\":32768"),
            "OpenAI Responses uses instructions + input + default max_output_tokens=32768");
        return JsonResponse(HttpStatusCode.OK, """{"status":"completed","output":[{"type":"reasoning","summary":[]},{"type":"message","content":[{"type":"output_text","text":"1|响应结果"}]}]}""");
    };
    var respRes = await client.CompleteAsync(new LlmProviderProfile { Protocol = LlmApiProtocol.OpenAiResponses, BaseUrl = "https://api.openai.com/v1", Model = "gpt-4o-mini" },
        "rkey", "sys", "1|Hello", default);
    check(respRes.Text == "1|响应结果", "OpenAI Responses parses output_text");

    // Anthropic (x-api-key + thinking block skipped + Bearer toggle + probe ignores ThinkingLevel=high)
    handler.Responder = req =>
    {
        check(req.Headers.TryGetValue("x-api-key", out var xkey) && xkey == "akey", "Anthropic sends x-api-key header");
        check(req.Headers.ContainsKey("anthropic-version"), "Anthropic sends anthropic-version");
        check(req.Body.Contains("\"max_tokens\":32768"), "Anthropic sends default max_tokens=32768");
        return JsonResponse(HttpStatusCode.OK, """{"stop_reason":"end_turn","content":[{"type":"thinking","thinking":"internal"},{"type":"text","text":"1|克劳德"}]}""");
    };
    var anthProfile = new LlmProviderProfile { Protocol = LlmApiProtocol.Anthropic, BaseUrl = "https://api.anthropic.com/v1", Model = "claude-3-5-haiku-latest", ThinkingLevel = "high" };
    var anthRes = await client.CompleteAsync(anthProfile, "akey", "sys", "1|Hi", default);
    check(anthRes.Text == "1|克劳德", "Anthropic skips thinking blocks and returns text");

    // Anthropic TestConnection probe disables thinking so max_tokens=16 never conflicts
    handler.Responder = req =>
    {
        check(!req.Body.Contains("\"thinking\"") && req.Headers.TryGetValue("Authorization", out var b) && b == "Bearer akey",
            "Anthropic probe disables thinking and supports Bearer toggle");
        return JsonResponse(HttpStatusCode.OK, """{"stop_reason":"end_turn","content":[{"type":"text","text":"OK"}]}""");
    };
    var anthBearer = new LlmProviderProfile { Protocol = LlmApiProtocol.Anthropic, BaseUrl = "https://proxy.example/anthropic", Model = "claude", ThinkingLevel = "high", AnthropicUseBearerAuth = true };
    var probeRes = await client.TestConnectionAsync(anthBearer, "akey", default);
    check(probeRes.Success && probeRes.Message == "OK", "Anthropic TestConnection succeeds with ThinkingLevel=high");

    // Google Gemini (header x-goog-api-key, no ?key= in URL, skips thought=true)
    handler.Responder = req =>
    {
        check(!req.Uri.Query.Contains("key=", StringComparison.OrdinalIgnoreCase)
            && req.Headers.TryGetValue("x-goog-api-key", out var gkey) && gkey == "gkey",
            "Gemini sends x-goog-api-key header instead of URL query parameter");
        check(req.Body.Contains("\"maxOutputTokens\":32768"), "Gemini sends default maxOutputTokens=32768");
        return JsonResponse(HttpStatusCode.OK, """{"candidates":[{"finishReason":"STOP","content":{"parts":[{"thought":true,"text":"plan"},{"text":"1|双子星"}]}}]}""");
    };
    var gemProfile = new LlmProviderProfile { Protocol = LlmApiProtocol.GoogleGemini, BaseUrl = "https://generativelanguage.googleapis.com/v1beta", Model = "gemini-2.5-flash" };
    var gemRes = await client.CompleteAsync(gemProfile, "gkey", "sys", "1|Hi", default);
    check(gemRes.Text == "1|双子星", "Gemini skips thought parts");

    // Azure OpenAI + 503 transient retry + secret redaction
    int azureAttempt = 0;
    handler.Responder = req =>
    {
        azureAttempt++;
        check(req.Headers.TryGetValue("api-key", out var azKey) && azKey == "secret-az-999", "Azure sends api-key header");
        check(req.Body.Contains("\"max_tokens\":32768"), "Azure sends default max_tokens=32768");
        if (azureAttempt == 1)
            return JsonResponse(HttpStatusCode.ServiceUnavailable, """{"error":{"message":"upstream busy for Bearer secret-az-999"}}""");
        return JsonResponse(HttpStatusCode.OK, """{"choices":[{"finish_reason":"stop","message":{"content":"1|蔚蓝"}}]}""");
    };
    var azProfile = new LlmProviderProfile { Protocol = LlmApiProtocol.AzureOpenAi, BaseUrl = "https://res.openai.azure.com", Model = "gpt-4o" };
    var azRes = await client.CompleteAsync(azProfile, "secret-az-999", "sys", "1|Hi", default);
    check(azureAttempt == 2 && azRes.Text == "1|蔚蓝", "503 transient failure retries once and succeeds");

    // Error redaction check
    handler.Responder = _ => JsonResponse(HttpStatusCode.Unauthorized, """{"error":{"message":"Invalid key sk-1234567890abcdef and my-secret-val"}}""");
    var failTest = await client.TestConnectionAsync(new LlmProviderProfile { Protocol = LlmApiProtocol.OpenAi, BaseUrl = "https://api.openai.com/v1", Model = "gpt-4o-mini" },
        "my-secret-val", default);
    check(!failTest.Success && failTest.FailureKind == LlmFailureKind.AuthOrAccountFatal &&
        !failTest.Message.Contains("my-secret-val") && !failTest.Message.Contains("sk-1234567890abcdef"),
        "Error sanitizer strips secret tokens and classifies 401 as AuthOrAccountFatal");

    // ListModels Gemini & OpenAI
    handler.Responder = _ => JsonResponse(HttpStatusCode.OK, """{"models":[{"name":"models/gemini-2.5-flash","supportedGenerationMethods":["generateContent"]},{"name":"models/embedding-001","supportedGenerationMethods":["embedContent"]}]}""");
    var gemModels = await client.ListModelsAsync(gemProfile, "gkey", default);
    check(gemModels.Count == 1 && gemModels[0] == "gemini-2.5-flash", "Gemini ListModels filters generateContent and strips prefix");

    handler.Responder = _ => JsonResponse(HttpStatusCode.OK, """{"data":[{"id":"gpt-4o-mini"},{"id":"deepseek-chat"}]}""");
    var openAiModels = await client.ListModelsAsync(new LlmProviderProfile { Protocol = LlmApiProtocol.OpenAi, BaseUrl = "https://api.openai.com/v1", Model = "gpt-4o-mini" }, "k", default);
    check(openAiModels.Count == 2 && openAiModels.Contains("deepseek-chat"), "OpenAI ListModels returns sorted model ids");

    // Kimi Token Plan uses Bearer auth by default
    handler.Responder = req =>
    {
        check(req.Uri.ToString() == "https://api.kimi.com/coding/v1/messages"
            && req.Headers.TryGetValue("Authorization", out var kAuth) && kAuth == "Bearer kimi-key"
            && !req.Headers.ContainsKey("x-api-key"),
            "Kimi Token Plan preset sends Authorization Bearer header");
        return JsonResponse(HttpStatusCode.OK, """{"stop_reason":"end_turn","content":[{"type":"text","text":"1|你好"}]}""");
    };
    var kimiProfile = new LlmProviderProfile
    {
        Protocol = kimiPreset.Protocol,
        BaseUrl = kimiPreset.BaseUrl,
        Model = kimiPreset.DefaultModel,
        AnthropicUseBearerAuth = kimiPreset.AnthropicUseBearerAuth
    };
    var kimiRes = await client.CompleteAsync(kimiProfile, "kimi-key", "sys", "1|Hi", default);
    check(kimiRes.Text == "1|你好", "Kimi Token Plan request succeeds with Bearer auth");

    // Public remote ListModels works without an API key (and omits Authorization)
    handler.Responder = req =>
    {
        check(!req.Headers.ContainsKey("Authorization"), "Keyless ListModels omits Authorization header");
        return JsonResponse(HttpStatusCode.OK, """{"data":[{"id":"public-model-a"}]}""");
    };
    var publicModels = await client.ListModelsAsync(new LlmProviderProfile { Protocol = LlmApiProtocol.OpenAi, BaseUrl = "https://openrouter.ai/api/v1" }, null, default);
    check(publicModels.Count == 1 && publicModels[0] == "public-model-a", "Keyless ListModels succeeds on public remote endpoint");

    // OpenAI max_tokens & temperature multi-step 400 downgrade on TestConnection
    int maxTokensAttempt = 0;
    handler.Responder = req =>
    {
        maxTokensAttempt++;
        if (maxTokensAttempt == 1)
        {
            check(req.Body.Contains("\"max_tokens\":256"), "First TestConnection attempt includes max_tokens=256");
            return JsonResponse(HttpStatusCode.BadRequest, """{"error":{"message":"Unsupported parameter: 'max_tokens' is not supported with this model. Use 'max_completion_tokens' instead."}}""");
        }
        if (maxTokensAttempt == 2)
        {
            check(!req.Body.Contains("\"max_tokens\"") && req.Body.Contains("\"temperature\""),
                "Second TestConnection attempt strips max_tokens while keeping temperature");
            return JsonResponse(HttpStatusCode.BadRequest, """{"error":{"message":"invalid temperature: only 1 is allowed for this model"}}""");
        }
        check(!req.Body.Contains("\"max_tokens\"") && !req.Body.Contains("\"temperature\""),
            "Third TestConnection attempt strips both temperature and max_tokens");
        return JsonResponse(HttpStatusCode.OK, """{"choices":[{"finish_reason":"stop","message":{"content":"OK"}}]}""");
    };
    var reasoningProbe = await client.TestConnectionAsync(new LlmProviderProfile { Protocol = LlmApiProtocol.OpenAi, BaseUrl = "https://api.openai.com/v1", Model = "gpt-5-mini" }, "k", default);
    check(reasoningProbe.Success && maxTokensAttempt == 3, "TestConnection recovers across sequential max_tokens + temperature 400 downgrades");

    // Per-parameter downgrade isolation: temperature 400 keeps reasoning_effort
    int isolationAttempt = 0;
    handler.Responder = req =>
    {
        isolationAttempt++;
        if (isolationAttempt == 1)
        {
            check(req.Body.Contains("\"temperature\"") && req.Body.Contains("\"reasoning_effort\":\"low\""),
                "First OpenAI reasoning request includes both temperature and reasoning_effort=low");
            return JsonResponse(HttpStatusCode.BadRequest, """{"error":{"message":"invalid temperature: only 1 is allowed for this model"}}""");
        }
        check(!req.Body.Contains("\"temperature\"") && req.Body.Contains("\"reasoning_effort\":\"low\""),
            "Temperature downgrade preserves reasoning_effort=low");
        return JsonResponse(HttpStatusCode.OK, """{"choices":[{"finish_reason":"stop","message":{"content":"1|译文"}}]}""");
    };
    var isoProfile = new LlmProviderProfile { Protocol = LlmApiProtocol.OpenAi, BaseUrl = "https://proxy.example/v1", Model = "kimi-k3.1-pro-highspeed", ThinkingLevel = "low" };
    var isoRes = await client.CompleteAsync(isoProfile, "k", "sys", "1|Hi", default);
    check(isolationAttempt == 2 && isoRes.Text == "1|译文", "Per-parameter downgrade isolates temperature from reasoning_effort");

    // Anthropic default max_tokens=32768 with stepped 400 downgrade 32768 -> 16384 -> 8192 (cached)
    int anthMaxAttempt = 0;
    handler.Responder = req =>
    {
        anthMaxAttempt++;
        if (anthMaxAttempt == 1)
        {
            check(req.Body.Contains("\"max_tokens\":32768"), "Anthropic default max_tokens starts at 32768");
            return JsonResponse(HttpStatusCode.BadRequest, """{"error":{"message":"max_tokens: 32768 > 8192 is not supported"}}""");
        }
        if (anthMaxAttempt == 2)
        {
            check(req.Body.Contains("\"max_tokens\":16384"), "Anthropic max_tokens 400 steps down to 16384");
            return JsonResponse(HttpStatusCode.BadRequest, """{"error":{"message":"max_tokens: 16384 > 8192 is not supported"}}""");
        }
        check(req.Body.Contains("\"max_tokens\":8192"), "Anthropic max_tokens 400 steps down to 8192");
        return JsonResponse(HttpStatusCode.OK, """{"stop_reason":"end_turn","content":[{"type":"text","text":"1|克劳德8k"}]}""");
    };
    var anthCapProfile = new LlmProviderProfile { Protocol = LlmApiProtocol.Anthropic, BaseUrl = "https://proxy.example/v1", Model = "claude-capped" };
    var anthCapRes = await client.CompleteAsync(anthCapProfile, "k", "sys", "1|Hi", default);
    check(anthMaxAttempt == 3 && anthCapRes.Text == "1|克劳德8k", "Anthropic max_tokens steps down to 8192 after 400");
    int anthCapBeforeRepeat = anthMaxAttempt;
    var anthCapRepeat = await client.CompleteAsync(anthCapProfile, "k", "sys", "1|Hi", default);
    check(anthMaxAttempt == anthCapBeforeRepeat + 1 && anthCapRepeat.Text == "1|克劳德8k", "Anthropic 8192 cap stays cached on subsequent call");

    // Anthropic 16K-capped model stops at 16384 without dropping all the way to 8192
    int anth16KAttempt = 0;
    handler.Responder = req =>
    {
        anth16KAttempt++;
        if (anth16KAttempt == 1)
        {
            check(req.Body.Contains("\"max_tokens\":32768"), "Anthropic 16K-capped model starts at 32768");
            return JsonResponse(HttpStatusCode.BadRequest, """{"error":{"message":"max_tokens: 32768 > 16384 is not supported"}}""");
        }
        check(req.Body.Contains("\"max_tokens\":16384"), "Anthropic 16K-capped model stops at 16384");
        return JsonResponse(HttpStatusCode.OK, """{"stop_reason":"end_turn","content":[{"type":"text","text":"1|克劳德16k"}]}""");
    };
    var anth16KProfile = new LlmProviderProfile { Protocol = LlmApiProtocol.Anthropic, BaseUrl = "https://proxy.example/v1", Model = "claude-16k" };
    var anth16KRes = await client.CompleteAsync(anth16KProfile, "k", "sys", "1|Hi", default);
    check(anth16KAttempt == 2 && anth16KRes.Text == "1|克劳德16k", "Anthropic 16K-capped model recovers at 16384");

    // Custom MaxOutputTokens values, zero fallback, and min/max clamping
    check(LlmProviderProfile.NormalizeMaxOutputTokens(0) == 32768
        && LlmProviderProfile.NormalizeMaxOutputTokens(-100) == 32768
        && LlmProviderProfile.NormalizeMaxOutputTokens(256) == 1024
        && LlmProviderProfile.NormalizeMaxOutputTokens(500000) == 131072
        && LlmProviderProfile.NormalizeMaxOutputTokens(65536) == 65536,
        "NormalizeMaxOutputTokens defaults <=0 to 32768 and clamps to 1024..131072");

    handler.Responder = req =>
    {
        check(req.Body.Contains("\"max_tokens\":65536"), "Custom MaxOutputTokens=65536 sent on OpenAI request");
        return JsonResponse(HttpStatusCode.OK, """{"choices":[{"finish_reason":"stop","message":{"content":"1|六十四K"}}]}""");
    };
    var custom64K = await client.CompleteAsync(
        new LlmProviderProfile { Protocol = LlmApiProtocol.OpenAi, BaseUrl = "https://api.openai.com/v1", Model = "gpt-custom-64k", MaxOutputTokens = 65536 },
        "k", "sys", "1|Hi", default);
    check(custom64K.Text == "1|六十四K", "Custom MaxOutputTokens=65536 completes cleanly");

    // Google Gemini HTTP 400 on maxOutputTokens strips maxOutputTokens while keeping temperature
    int gemMaxAttempt = 0;
    handler.Responder = req =>
    {
        gemMaxAttempt++;
        if (gemMaxAttempt == 1)
        {
            check(req.Body.Contains("\"maxOutputTokens\":65536") && req.Body.Contains("\"temperature\":0.2"),
                "Gemini custom MaxOutputTokens=65536 sends maxOutputTokens and temperature");
            return JsonResponse(HttpStatusCode.BadRequest, """{"error":{"message":"Invalid value at 'generation_config.max_output_tokens': maxOutputTokens must be <= 8192"}}""");
        }
        check(!req.Body.Contains("maxOutputTokens") && req.Body.Contains("\"temperature\":0.2"),
            "Gemini strips maxOutputTokens after 400 while preserving temperature");
        return JsonResponse(HttpStatusCode.OK, """{"candidates":[{"finishReason":"STOP","content":{"parts":[{"text":"1|双子降级"}]}}]}""");
    };
    var gemCapProfile = new LlmProviderProfile { Protocol = LlmApiProtocol.GoogleGemini, BaseUrl = "https://generativelanguage.googleapis.com/v1beta", Model = "gemini-capped", MaxOutputTokens = 65536 };
    var gemCapRes = await client.CompleteAsync(gemCapProfile, "gkey", "sys", "1|Hi", default);
    check(gemMaxAttempt == 2 && gemCapRes.Text == "1|双子降级", "Gemini maxOutputTokens 400 downgrades cleanly");

    // OpenAI Chat HTTP 400 on max_tokens strips max_tokens while keeping temperature
    int oaMaxAttempt = 0;
    handler.Responder = req =>
    {
        oaMaxAttempt++;
        if (oaMaxAttempt == 1)
        {
            check(req.Body.Contains("\"max_tokens\":32768") && req.Body.Contains("\"temperature\":0.2"),
                "OpenAI Chat sends default max_tokens=32768 and temperature=0.2");
            return JsonResponse(HttpStatusCode.BadRequest, """{"error":{"message":"max_tokens must be <= 8192 for this model"}}""");
        }
        check(!req.Body.Contains("\"max_tokens\"") && req.Body.Contains("\"temperature\":0.2"),
            "OpenAI Chat strips max_tokens after 400 while preserving temperature");
        return JsonResponse(HttpStatusCode.OK, """{"choices":[{"finish_reason":"stop","message":{"content":"1|降级8K"}}]}""");
    };
    var oaCapProfile = new LlmProviderProfile { Protocol = LlmApiProtocol.OpenAi, BaseUrl = "https://api.openai.com/v1", Model = "deepseek-capped" };
    var oaCapRes = await client.CompleteAsync(oaCapProfile, "k", "sys", "1|Hi", default);
    check(oaMaxAttempt == 2 && oaCapRes.Text == "1|降级8K", "OpenAI Chat max_tokens 400 downgrades cleanly");

    // TestConnection reports empty output as ContentOrFormatFailure instead of faking OK
    handler.Responder = _ => JsonResponse(HttpStatusCode.OK, """{"choices":[{"finish_reason":"length","message":{"content":""}}]}""");
    var emptyProbe = await client.TestConnectionAsync(new LlmProviderProfile { Protocol = LlmApiProtocol.OpenAi, BaseUrl = "https://api.openai.com/v1", Model = "thinking-only" }, "k", default);
    check(!emptyProbe.Success && emptyProbe.FailureKind == LlmFailureKind.ContentOrFormatFailure && emptyProbe.Message.Contains("empty text"),
        "TestConnection reports empty output with finish_reason instead of returning OK");

    void CheckUrl(LlmProviderProfile profile, string expectedChat, string? expectedModels, string label)
    {
        string actualChat = LlmUrlHelper.BuildChatUri(profile).ToString();
        check(actualChat == expectedChat, $"{label} chat URI -> {actualChat}");
        if (expectedModels is not null)
        {
            string actualModels = LlmUrlHelper.BuildModelsUri(profile).ToString();
            check(actualModels == expectedModels, $"{label} models URI -> {actualModels}");
        }
    }
}

static async Task RunPipelineAndAlignmentChecksAsync(string root, Action<bool, string> check)
{
    var parser = new LyricsParser();
    // 1. 同语种门控
    check(LyricsLanguagePolicy.IsAlreadyTargetLanguage(["你好世界", "今天天气很好", "我们一起唱"], "简体中文"),
        "Chinese lyrics skipped for target 简体中文");
    check(!LyricsLanguagePolicy.IsAlreadyTargetLanguage(["君の知らない物語", "あの日見た星空"], "简体中文"),
        "Japanese lyrics with kanji+kana NOT skipped for target 简体中文");
    check(!LyricsLanguagePolicy.IsAlreadyTargetLanguage(["君の知らない物語", "All the stars tonight"], "简体中文"),
        "Japanese+English mixed lyrics NOT skipped for target 简体中文");
    check(LyricsLanguagePolicy.IsAlreadyTargetLanguage(["Never gonna give you up", "Never gonna let you down", "You know the rules and so do I"], "English"),
        "English lyrics skipped for target English");
    check(!LyricsLanguagePolicy.IsAlreadyTargetLanguage(["Despacito quiero respirar tu cuello despacito", "Deja que te diga cosas al oído"], "English"),
        "Spanish lyrics NOT skipped for target English");

    // 2. 同时间戳双行合唱对齐与安全边界
    var duetTwo = parser.Parse(parser.Import("[00:01.000]Line A\n[00:01.000]Line B", "[00:01.000]译文A\n[00:01.000]译文B"), 5000);
    check(duetTwo.Length == 2 && duetTwo[0].Translation == "译文A" && duetTwo[1].Translation == "译文B",
        "Duplicate timestamps pair cleanly when translation line count matches");
    var duetOne = parser.Parse(parser.Import("[00:01.000]Line A\n[00:01.000]Line B", "[00:01.000]仅一行"), 5000);
    check(duetOne.All(l => l.Translation == ""),
        "Duplicate timestamps with mismatched translation count still refuse to guess");

    // 3. 去重、符号过滤、分块、<think>/围栏剥离、回填时间戳
    var sb = new StringBuilder();
    for (int i = 1; i <= 75; i++)
    {
        sb.Append($"[{i / 60:00}:{i % 60:00}.000]Line number {i} in English\n");
    }
    // 加 2 条重复副歌和 1 条纯符号
    sb.Append("[01:16.000]♪\n[01:17.000]Line number 1 in English\n[01:18.000]Line number 2 in English\n");
    var doc = parser.Import(sb.ToString());
    var prepared = LyricsTranslationPipeline.Prepare(parser, doc, 90000, "简体中文", skipSameLanguage: true, default);
    check(prepared is not null && !prepared.SkippedSameLanguage && prepared.UniqueLines.Count == 75,
        "Pipeline deduplicates repeated chorus lines and drops music symbol lines");

    var handler = new RecordingHttpHandler();
    int chunkCalls = 0;
    handler.Responder = req =>
    {
        chunkCalls++;
        using var json = JsonDocument.Parse(req.Body);
        string userMsg = json.RootElement.GetProperty("messages")[1].GetProperty("content").GetString()!;
        var outSb = new StringBuilder("<think>thinking...</think>\n```text\n");
        foreach (string line in userMsg.Split('\n'))
        {
            int bar = line.IndexOf('|');
            if (bar > 0 && int.TryParse(line[..bar], out int num))
                outSb.Append(num).Append("|译文").Append(num).Append('\n');
        }
        outSb.Append("```");
        string escaped = JsonEncodedText.Encode(outSb.ToString()).Value;
        string resp = $"{{\"choices\":[{{\"finish_reason\":\"stop\",\"message\":{{\"content\":\"{escaped}\"}}}}]}}";
        return JsonResponse(HttpStatusCode.OK, resp);
    };
    using var client = new LlmProtocolClient(handler, TimeSpan.Zero);
    var profile = new LlmProviderProfile { Protocol = LlmApiProtocol.OpenAi, BaseUrl = "https://api.openai.com/v1", Model = "gpt-4o-mini", TargetLanguage = "简体中文" };
    string translated = await LyricsTranslationPipeline.TranslatePreparedAsync(client, profile, "k", new Music { Title = "Song", Duration = TimeSpan.FromSeconds(90) }, prepared!, default);
    check(chunkCalls == 3, "75 unique lines split into 3 chunks (30 + 30 + 15)");
    var parsedTranslated = parser.Parse(doc with { TranslationLrc = translated }, 90000);
    check(parsedTranslated[0].Translation == "译文1" && parsedTranslated[75].Translation == "" &&
        parsedTranslated[76].Translation == "译文1" && parsedTranslated[77].Translation == "译文2",
        "Chunked translations strip think/code fences and map back to repeated chorus timestamps");

    // 4. 质量门禁：内容拦截 & 低覆盖率拒绝
    handler.Responder = _ => JsonResponse(HttpStatusCode.OK, """{"choices":[{"finish_reason":"content_filter","message":{"content":"1|ok"}}]}""");
    bool blocked = false;
    try { await LyricsTranslationPipeline.TranslatePreparedAsync(client, profile, "k", new Music(), prepared!, default); }
    catch (LlmTranslationException ex) when (ex.Kind == LlmFailureKind.ContentOrFormatFailure) { blocked = true; }
    check(blocked, "content_filter finish_reason rejected as ContentOrFormatFailure");

    handler.Responder = _ => JsonResponse(HttpStatusCode.OK, """{"choices":[{"finish_reason":"stop","message":{"content":"1|仅第一句"}}]}""");
    bool lowCov = false;
    try { await LyricsTranslationPipeline.TranslatePreparedAsync(client, profile, "k", new Music(), prepared!, default); }
    catch (LlmTranslationException ex) when (ex.Kind == LlmFailureKind.ContentOrFormatFailure) { lowCov = true; }
    check(lowCov, "Low coverage output rejected and never cached");

    handler.Responder = _ => JsonResponse(HttpStatusCode.OK, """{"stop_reason":"refusal","content":[{"type":"text","text":"1|Sorry"}]}""");
    bool anthRefusal = false;
    try
    {
        var anthPipe = new LlmProviderProfile { Protocol = LlmApiProtocol.Anthropic, BaseUrl = "https://api.anthropic.com/v1", Model = "claude-3-5-haiku-latest", TargetLanguage = "简体中文" };
        await LyricsTranslationPipeline.TranslatePreparedAsync(client, anthPipe, "k", new Music(), prepared!, default);
    }
    catch (LlmTranslationException ex) when (ex.Kind == LlmFailureKind.ContentOrFormatFailure) { anthRefusal = true; }
    check(anthRefusal, "Anthropic refusal stop_reason rejected as ContentOrFormatFailure");

    // 5. 自适应切分：30 行遇到 thinking 耗尽 (finish_reason=length + empty) 时自动二分成 15+15 并成功
    var sb30 = new StringBuilder();
    for (int i = 1; i <= 30; i++)
        sb30.Append($"[00:{i:00}.000]Unique lyric line {i}\n");
    var doc30 = parser.Import(sb30.ToString());
    var prep30 = LyricsTranslationPipeline.Prepare(parser, doc30, 40000, "简体中文", skipSameLanguage: true, default);
    int splitCalls = 0;
    handler.Responder = req =>
    {
        splitCalls++;
        using var json = JsonDocument.Parse(req.Body);
        string userMsg = json.RootElement.GetProperty("messages")[1].GetProperty("content").GetString()!;
        var outSb = new StringBuilder();
        int lineCount = 0;
        foreach (string line in userMsg.Split('\n'))
        {
            int bar = line.IndexOf('|');
            if (bar > 0 && int.TryParse(line[..bar], out int num))
            {
                lineCount++;
                outSb.Append(num).Append("|二分译文").Append(num).Append('\n');
            }
        }
        if (lineCount > 15)
            return JsonResponse(HttpStatusCode.OK, """{"choices":[{"finish_reason":"length","message":{"content":""}}]}""");
        string escaped = JsonEncodedText.Encode(outSb.ToString()).Value;
        return JsonResponse(HttpStatusCode.OK, $"{{\"choices\":[{{\"finish_reason\":\"stop\",\"message\":{{\"content\":\"{escaped}\"}}}}]}}");
    };
    string splitOut = await LyricsTranslationPipeline.TranslatePreparedAsync(client, profile, "k", new Music { Title = "SplitSong", Duration = TimeSpan.FromSeconds(40) }, prep30!, default);
    var parsedSplit = parser.Parse(doc30 with { TranslationLrc = splitOut }, 40000);
    check(splitCalls == 3 && parsedSplit.Length == 30 && parsedSplit[0].Translation == "二分译文1" && parsedSplit[29].Translation == "二分译文30",
        "Adaptive chunk bisection recovers when 30-line request exhausts tokens on thinking");
}

static async Task RunLiveProbeFromEnvAsync()
{
    string baseUrl = Environment.GetEnvironmentVariable("LLM_LIVE_URL") ?? "https://api.kimi.com/coding";
    string protocolText = Environment.GetEnvironmentVariable("LLM_LIVE_PROTOCOL") ?? "Anthropic";
    string model = Environment.GetEnvironmentVariable("LLM_LIVE_MODEL") ?? "kimi-k3.1-pro-highspeed";
    string apiKey = Environment.GetEnvironmentVariable("LLM_LIVE_API_KEY") ?? "";
    bool bearer = string.Equals(Environment.GetEnvironmentVariable("LLM_LIVE_BEARER"), "true", StringComparison.OrdinalIgnoreCase);
    string thinking = Environment.GetEnvironmentVariable("LLM_LIVE_THINKING") ?? "off";
    if (string.IsNullOrWhiteSpace(apiKey))
        throw new InvalidOperationException("LLM_LIVE_API_KEY environment variable is required.");

    LlmApiProtocol protocol = Enum.Parse<LlmApiProtocol>(protocolText, ignoreCase: true);
    var profile = new LlmProviderProfile
    {
        Protocol = protocol,
        BaseUrl = baseUrl,
        Model = model,
        TargetLanguage = "简体中文",
        ThinkingLevel = thinking,
        AnthropicUseBearerAuth = bearer
    };

    using var client = new LlmProtocolClient();
    LlmConnectionTestResult probe = await client.TestConnectionAsync(profile, apiKey, default);
    Console.WriteLine($"LIVE_TEST_CONNECTION: success={probe.Success} kind={probe.FailureKind} elapsedMs={probe.ElapsedMs} msg={probe.Message}");
    if (!probe.Success) throw new InvalidOperationException("Live TestConnection failed: " + probe.Message);

    var sb = new StringBuilder();
    string[] motifs = ["あの日見た夢の続きを探してる", "まだ見ぬ明日へ駆け出そう", "未完成のストライドで風を切る", "迷いながらも前を向いて歩く", "新しい季節がすぐそこで待っている"];
    for (int i = 1; i <= 50; i++)
        sb.Append($"[{i / 60:00}:{i % 60:00}.000]{motifs[(i - 1) % motifs.Length]} 第{i}小節の空\n");

    var parser = new LyricsParser();
    var doc = parser.Import(sb.ToString());
    var prepared = LyricsTranslationPipeline.Prepare(parser, doc, 60000, "简体中文", skipSameLanguage: true, default)!;
    string lrc = await LyricsTranslationPipeline.TranslatePreparedAsync(
        client,
        profile,
        apiKey,
        new Music { Title = "未完成ストライド", Author = "こだまさおり", Duration = TimeSpan.FromSeconds(60) },
        prepared,
        default);
    var parsed = parser.Parse(doc with { TranslationLrc = lrc }, 60000);
    int nonEmpty = parsed.Count(l => !string.IsNullOrWhiteSpace(l.Translation));
    Console.WriteLine($"LIVE_TRANSLATE: uniqueLines={prepared.UniqueLines.Count} translatedLines={nonEmpty}/{parsed.Length}");
    Console.WriteLine("SAMPLE_LINE_1: " + parsed[0].Text + " => " + parsed[0].Translation);
    Console.WriteLine("SAMPLE_LINE_50: " + parsed[^1].Text + " => " + parsed[^1].Translation);
    if (nonEmpty < 45) throw new InvalidOperationException($"Too few translated lines: {nonEmpty}/{parsed.Length}");
}

static async Task RunCircuitBreakerAndQuotaChecksAsync(string root, Action<bool, string> check)
{
    var handler = new RecordingHttpHandler();
    using var client = new LlmProtocolClient(handler, TimeSpan.Zero);
    var cache = new LlmTranslationCache(() => Path.Combine(root, "breaker-cache"));
    var creds = new MemoryCredentialStore();
    await creds.SetApiKeyAsync("default", "key-1");
    string settingsPath = Path.Combine(root, "breaker-llm.json");
    var now = new DateTimeOffset(2026, 12, 18, 10, 0, 0, TimeSpan.Zero);

    using var svc = new LlmTranslationService(
        NullLogger<LlmTranslationService>.Instance,
        new LyricsParser(),
        cache,
        client,
        creds,
        () => settingsPath,
        () => now);

    var settings = new LlmSettingsFile
    {
        ActiveProfileId = "default",
        Profiles =
        [
            new LlmProviderProfile
            {
                Id = "default",
                Protocol = LlmApiProtocol.OpenAi,
                BaseUrl = "https://api.openai.com/v1",
                Model = "gpt-4o-mini",
                TargetLanguage = "简体中文",
                Enabled = true,
                DailyAutoLimit = 1
            }
        ]
    };
    await svc.SaveAsync(settings);

    var parser = new LyricsParser();
    var doc1 = parser.Import("[00:01.000]Hello one");
    var doc2 = parser.Import("[00:01.000]Hello two");
    var doc3 = parser.Import("[00:01.000]Hello three");

    // 1. 401 打开全局熔断，后续自动翻译 0 HTTP 请求
    handler.Responder = _ => JsonResponse(HttpStatusCode.Unauthorized, """{"error":{"message":"bad key"}}""");
    var r1 = await svc.TranslateAsync(new Music { Title = "S1" }, doc1);
    int callsAfter401 = handler.Calls;
    var r2 = await svc.TranslateAsync(new Music { Title = "S2" }, doc2);
    check(r1 is null && r2 is null && handler.Calls == callsAfter401 && svc.GetCircuitStatus(1).Kind == LlmFailureKind.AuthOrAccountFatal,
        "401 triggers global fatal circuit breaker with zero subsequent HTTP requests");

    // 2. TestConnection 成功后自动解除全局熔断
    handler.Responder = _ => JsonResponse(HttpStatusCode.OK, """{"choices":[{"finish_reason":"stop","message":{"content":"OK"}}]}""");
    var testOk = await svc.TestConnectionAsync(settings.Profiles[0]);
    check(testOk.Success && !svc.GetCircuitStatus(1).IsBlocked, "Successful TestConnection resets global circuit breaker");

    // 3. 每日自动限额 DailyAutoLimit = 1 生效，且手动翻译不受每日限额限制
    handler.Responder = _ => JsonResponse(HttpStatusCode.OK, """{"choices":[{"finish_reason":"stop","message":{"content":"1|你好一"}}]}""");
    var auto1 = await svc.TranslateAsync(new Music { Title = "S1" }, doc1);
    int callsAtLimit = handler.Calls;
    var auto2 = await svc.TranslateAsync(new Music { Title = "S2" }, doc2);
    check(auto1 == "[00:01.000]你好一\n" && auto2 is null && handler.Calls == callsAtLimit,
        "DailyAutoLimit blocks second automatic translation without extra HTTP call");

    handler.Responder = _ => JsonResponse(HttpStatusCode.OK, """{"choices":[{"finish_reason":"stop","message":{"content":"1|你好三"}}]}""");
    var manual3 = await svc.TranslateManuallyAsync(new Music { Title = "S3" }, doc3);
    check(manual3 == "[00:01.000]你好三\n", "Manual translation bypasses daily auto quota");

    // 4. 429 Retry-After 尊重退避并在时间经过后恢复
    settings.Profiles[0].DailyAutoLimit = 100;
    await svc.SaveAsync(settings);
    handler.Responder = _ =>
    {
        var resp = JsonResponse(HttpStatusCode.TooManyRequests, """{"error":{"message":"rate limit"}}""");
        resp.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.FromSeconds(12));
        return resp;
    };
    var doc4 = parser.Import("[00:01.000]Hello four");
    var r4 = await svc.TranslateAsync(new Music { Title = "S4" }, doc4);
    int calls429 = handler.Calls;
    var r4Blocked = await svc.TranslateAsync(new Music { Title = "S4" }, doc4);
    check(r4 is null && r4Blocked is null && handler.Calls == calls429, "429 Retry-After blocks retries during backoff");
    now = now.AddSeconds(13);
    handler.Responder = _ => JsonResponse(HttpStatusCode.OK, """{"choices":[{"finish_reason":"stop","message":{"content":"1|你好四"}}]}""");
    var r4Recovered = await svc.TranslateAsync(new Music { Title = "S4" }, doc4);
    check(r4Recovered == "[00:01.000]你好四\n", "Auto translation resumes after Retry-After window expires");

    // 5. SaveAsync clears cached protocol downgrade flags so updated MaxOutputTokens takes effect, and legacy JSON defaults MaxOutputTokens to 32768
    int saveResetStep = 0;
    handler.Responder = req =>
    {
        saveResetStep++;
        if (saveResetStep == 1)
        {
            check(req.Body.Contains("\"max_tokens\":32768"), "Service initial request uses 32768 max_tokens");
            return JsonResponse(HttpStatusCode.BadRequest, """{"error":{"message":"max_tokens too large"}}""");
        }
        if (saveResetStep <= 3)
        {
            check(!req.Body.Contains("\"max_tokens\""), "Cached downgrade strips max_tokens before settings change");
            return JsonResponse(HttpStatusCode.OK, """{"choices":[{"finish_reason":"stop","message":{"content":"1|已降级"}}]}""");
        }
        check(req.Body.Contains("\"max_tokens\":16384"), "SaveAsync clears downgrade cache so new MaxOutputTokens=16384 is sent");
        return JsonResponse(HttpStatusCode.OK, """{"choices":[{"finish_reason":"stop","message":{"content":"1|已刷新"}}]}""");
    };
    var doc5 = parser.Import("[00:01.000]Hello five");
    var doc6 = parser.Import("[00:01.000]Hello six");
    var r5 = await svc.TranslateManuallyAsync(new Music { Title = "S5" }, doc5);
    var r5Again = await svc.TranslateManuallyAsync(new Music { Title = "S5" }, doc5);
    check(r5 == "[00:01.000]已降级\n" && r5Again == "[00:01.000]已降级\n" && saveResetStep == 3,
        "Cached max_tokens downgrade avoids repeated 400 before SaveAsync");
    settings.Profiles[0].MaxOutputTokens = 16384;
    await svc.SaveAsync(settings);
    var r6 = await svc.TranslateManuallyAsync(new Music { Title = "S6" }, doc6);
    check(r6 == "[00:01.000]已刷新\n" && saveResetStep == 4,
        "SaveAsync clears downgrade cache and persists new MaxOutputTokens=16384");

    string legacySettingsPath = Path.Combine(root, "legacy-llm.json");
    await File.WriteAllTextAsync(legacySettingsPath,
        """{"SchemaVersion":2,"ActiveProfileId":"legacy","Profiles":[{"Id":"legacy","BaseUrl":"https://api.openai.com/v1","Model":"gpt-4o-mini"},{"Id":"zero","BaseUrl":"https://api.openai.com/v1","Model":"gpt-4o","MaxOutputTokens":0}]}""");
    using var legacySvc = new LlmTranslationService(
        NullLogger<LlmTranslationService>.Instance,
        parser,
        cache,
        client,
        creds,
        () => legacySettingsPath);
    var legacyLoaded = await legacySvc.GetSettingsAsync();
    check(legacyLoaded.Profiles.Count == 2
        && legacyLoaded.Profiles[0].MaxOutputTokens == 32768
        && legacyLoaded.Profiles[1].MaxOutputTokens == 32768,
        "Legacy settings missing MaxOutputTokens or with 0 normalize to 32768");
}

static async Task RunCoordinatorStateMachineChecksAsync(string root, Action<bool, string> check)
{
    var scheduler = new VirtualUiScheduler();
    App.MainWindow = new TestWindow(new Microsoft.UI.Dispatching.DispatcherQueue(scheduler));

    string dbPath = Path.Combine(root, "coord.db");
    var db = new SQLiteAsyncConnection(dbPath);
    await db.ExecuteAsync("CREATE TABLE Music(Id INTEGER PRIMARY KEY)");
    await db.ExecuteAsync("INSERT INTO Music(Id) VALUES(1),(2),(3),(4),(5),(6)");
    await db.CreateTableAsync<MusicLyrics>();
    var parser = new LyricsParser();
    var dbService = new MusicDatabaseService(db, parser);
    await dbService.Lyrics.InitializeAsync();

    var lifecycle = new AppLifecycle();
    var state = new AppState(lifecycle);
    var tasks = new ApplicationTasks(lifecycle);
    var handler = new RecordingHttpHandler();
    using var client = new LlmProtocolClient(handler, TimeSpan.Zero);
    var cache = new LlmTranslationCache(() => Path.Combine(root, "coord-cache"));
    var creds = new MemoryCredentialStore();
    await creds.SetApiKeyAsync("default", "key-coord");
    string settingsPath = Path.Combine(root, "coord-llm.json");

    using var llm = new LlmTranslationService(
        NullLogger<LlmTranslationService>.Instance,
        parser,
        cache,
        client,
        creds,
        () => settingsPath,
        () => scheduler.Now);

    await llm.SaveAsync(new LlmSettingsFile
    {
        ActiveProfileId = "default",
        Profiles =
        [
            new LlmProviderProfile
            {
                Id = "default",
                Protocol = LlmApiProtocol.OpenAi,
                BaseUrl = "https://api.openai.com/v1",
                Model = "gpt-4o-mini",
                TargetLanguage = "简体中文",
                Enabled = true,
                DwellSeconds = 3,
                SaveTranslationFile = false
            }
        ]
    });

    var refresh = new LyricsRefreshService(dbService, parser, new LyricsOnlineSearch(), new WebDavLibraryService(),
        llm, new LyricsRomanizer(), new ConsoleLogger<LyricsRefreshService>());
    var coordinator = new AutoLyricsTranslationCoordinator(state, llm, refresh, parser, tasks,
        new ConsoleLogger<AutoLyricsTranslationCoordinator>(), scheduler, () => scheduler.Now);
    var loader = new LyricsLoader(state, refresh, tasks, new ConsoleLogger<LyricsLoader>(), coordinator);

    scheduler.Post(() => coordinator.Start(scheduler));
    await scheduler.PumpAsync();

    // 准备带真实本地歌词文件的曲目（确保不会把 _Translated.lrc 写入磁盘）
    string tracksDir = Path.Combine(root, "tracks");
    Directory.CreateDirectory(tracksDir);
    Music MakeTrack(int id, string name, string lrc)
    {
        string audio = Path.Combine(tracksDir, $"{name}.flac");
        File.WriteAllText(Path.ChangeExtension(audio, ".lrc"), lrc);
        return new Music { Id = id, Path = audio, Title = name, Author = "Singer", Duration = TimeSpan.FromSeconds(120) };
    }

    var trackA = MakeTrack(1, "A", "[00:01.000]こんにちは\n");
    var trackB = MakeTrack(2, "B", "[00:01.000]Hello world B\n");
    var trackC = MakeTrack(3, "C", "[00:01.000]Hello world C\n");
    var trackD = MakeTrack(4, "D", "[00:01.000]Hello world D\n");
    var trackE = MakeTrack(5, "E", "[00:01.000]Hello world E\n");
    var trackF = MakeTrack(6, "F", "[00:01.000]Hello world F\n");

    async Task SwitchToAsync(Music m)
    {
        scheduler.Post(() =>
        {
            state.Playback.CurrentPlayingMusic = m;
            loader.ShowTransitionTrack(m);
        });
        await scheduler.WaitUntilAsync(() => state.Presentation.UILyrics.Count > 0);
        await scheduler.PumpAsync();
    }

    // 1. 严格可见性门控：暂停态、最小化/非播放详情、关闭译文显示、桌面歌词自动隐藏 -> 0 HTTP 请求
    state.DesktopLyrics.IsMainWindowShown = true;
    state.DesktopLyrics.IsPlayingDetailVisible = true;
    state.Preferences.IsLyricsTranslationEnabled = true;
    state.Playback.IsPlaying = false; // 暂停态
    await SwitchToAsync(trackA);
    await scheduler.AdvanceAsync(TimeSpan.FromSeconds(10));
    check(handler.Calls == 0, "Paused startup/playback makes 0 LLM HTTP calls");

    state.Playback.IsPlaying = true;
    state.DesktopLyrics.IsPlayingDetailVisible = false; // 不在详情页
    state.DesktopLyrics.IsEnabled = false;
    await scheduler.PumpAsync();
    await scheduler.AdvanceAsync(TimeSpan.FromSeconds(10));
    check(handler.Calls == 0, "Non-visible lyrics page with desktop lyrics off makes 0 LLM HTTP calls");

    state.DesktopLyrics.IsMainWindowShown = false; // 最小化到托盘，桌面歌词仍关
    state.DesktopLyrics.IsPlayingDetailVisible = true;
    await scheduler.PumpAsync();
    await scheduler.AdvanceAsync(TimeSpan.FromSeconds(10));
    check(handler.Calls == 0, "Minimized main window without desktop lyrics makes 0 LLM HTTP calls");

    state.DesktopLyrics.IsMainWindowShown = true;
    state.Preferences.IsLyricsTranslationEnabled = false;
    state.DesktopLyrics.IsEnabled = true;
    state.DesktopLyrics.AutoHideFloatingOnPlayingDetail = true; // 桌面歌词在详情页自动隐藏且详情页译文关
    await scheduler.PumpAsync();
    await scheduler.AdvanceAsync(TimeSpan.FromSeconds(10));
    check(handler.Calls == 0, "Auto-hidden desktop lyrics with main translation toggle off makes 0 LLM HTTP calls");

    // 2. 开启详情页译文后即时唤醒并等待 3s 静置期才发请求；同时验证快速连切 A->B->C->D 0 请求
    state.Preferences.IsLyricsTranslationEnabled = true;
    state.DesktopLyrics.IsEnabled = false;
    await scheduler.PumpAsync();
    await scheduler.AdvanceAsync(TimeSpan.FromSeconds(2)); // 仅等 2s < 3s
    check(handler.Calls == 0, "During 3s dwell window, 0 HTTP calls yet");

    // 快速连切 B -> C -> D，每次停留 < 3s
    await SwitchToAsync(trackB);
    await scheduler.AdvanceAsync(TimeSpan.FromSeconds(2));
    await SwitchToAsync(trackC);
    await scheduler.AdvanceAsync(TimeSpan.FromSeconds(2));
    await SwitchToAsync(trackD);
    await scheduler.AdvanceAsync(TimeSpan.FromSeconds(2));
    check(handler.Calls == 0, "Rapid skipping A->B->C->D within 3s dwell emits 0 LLM requests");

    // 3. D 在途 < 1.5s 时切歌 -> 立即取消
    var dStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var dRelease = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
    CancellationToken dHttpToken = default;
    handler.AsyncResponder = async (req, ct) =>
    {
        dHttpToken = ct;
        dStarted.TrySetResult();
        using var reg = ct.Register(() => dRelease.TrySetCanceled(ct));
        return await dRelease.Task;
    };
    await scheduler.AdvanceAsync(TimeSpan.FromSeconds(1.1)); // 超过 3s
    await dStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
    check(handler.Calls == 1, "Settling on D past 3s starts HTTP request");

    await scheduler.AdvanceAsync(TimeSpan.FromSeconds(0.8)); // < 1.5s
    await SwitchToAsync(trackE);
    check(dHttpToken.IsCancellationRequested, "Skipping away before 1.5s immediately cancels in-flight HTTP request");

    // 4. E 在途 >= 1.5s 切走 -> 进入宽限期完成并写缓存，绝不污染 F UI，且切回 E 0ms 命中缓存
    var eStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var eRelease = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
    CancellationToken eHttpToken = default;
    handler.AsyncResponder = async (req, ct) =>
    {
        eHttpToken = ct;
        eStarted.TrySetResult();
        using var reg = ct.Register(() => eRelease.TrySetCanceled(ct));
        return await eRelease.Task;
    };
    await scheduler.AdvanceAsync(TimeSpan.FromSeconds(3.1));
    await eStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
    int callsAfterE = handler.Calls;
    await scheduler.AdvanceAsync(TimeSpan.FromSeconds(2.0)); // >= 1.5s

    await SwitchToAsync(trackF);
    check(!eHttpToken.IsCancellationRequested, "Skipping away after >= 1.5s keeps E in bounded grace window");

    // E 在宽限期内完成（此时屏幕显示 F）
    eRelease.SetResult(JsonResponse(HttpStatusCode.OK, """{"choices":[{"finish_reason":"stop","message":{"content":"1|你好世界E"}}]}"""));
    await scheduler.WaitUntilAsync(() => cache.TryGet(
        LyricsTranslationPipeline.ComputeOriginalHash(parser.Parse(parser.Import("[00:01.000]Hello world E\n"), 120000)),
        "简体中文") is not null);
    await scheduler.PumpAsync();
    check(state.Presentation.UILyrics.Count == 1 && state.Presentation.UILyrics[0].Words[0].Word == "Hello" &&
        string.IsNullOrEmpty(state.Presentation.UILyrics[0].TransLateText),
        "Grace completion caches E without polluting current track F UI");

    // 切回 E：0ms 从独立缓存直接出译文，0 次新增 HTTP
    await SwitchToAsync(trackE);
    check(handler.Calls == callsAfterE && state.Presentation.UILyrics[0].TransLateText == "你好世界E",
        "Switching back to E hits cache in 0ms with 0 extra HTTP requests");

    // 5. A 在途 >= 1.5s -> 切 F -> 宽限期内切回 A 复接同一任务 + 保留日语发音轨 + 不写 _Translated.lrc
    var aStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var aRelease = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
    handler.AsyncResponder = async (req, ct) =>
    {
        aStarted.TrySetResult();
        using var reg = ct.Register(() => aRelease.TrySetCanceled(ct));
        return await aRelease.Task;
    };
    await SwitchToAsync(trackA);
    await scheduler.AdvanceAsync(TimeSpan.FromSeconds(3.1));
    await aStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
    int callsAfterA = handler.Calls;
    await scheduler.AdvanceAsync(TimeSpan.FromSeconds(2.0)); // >= 1.5s

    await SwitchToAsync(trackF);
    await scheduler.AdvanceAsync(TimeSpan.FromSeconds(1.0)); // 仍在宽限期与 F 的 3s 静置期内
    await SwitchToAsync(trackA); // 切回 A！
    check(handler.Calls == callsAfterA, "Returning to A during grace window reattaches to existing in-flight job");

    aRelease.SetResult(JsonResponse(HttpStatusCode.OK, """{"choices":[{"finish_reason":"stop","message":{"content":"1|你好呀"}}]}"""));
    await scheduler.WaitUntilAsync(() => state.Presentation.UILyrics.Count > 0 && state.Presentation.UILyrics[0].TransLateText == "你好呀");
    check(state.Presentation.UILyrics[0].PronunciationText.Contains("konn", StringComparison.OrdinalIgnoreCase),
        "Async translation overlay preserves generated Japanese pronunciation track");
    check(!File.Exists(Path.Combine(tracksDir, "A_Translated.lrc")),
        "SaveTranslationFile=false does not write _Translated.lrc sidecar file");

    // 6. 播放中途切换 TargetLanguage 触发重译（且开启 SaveTranslationFile=true 验证写侧车）
    handler.AsyncResponder = (req, _) => Task.FromResult(
        JsonResponse(HttpStatusCode.OK, """{"choices":[{"finish_reason":"stop","message":{"content":"1|Hello there"}}]}"""));
    var updated = await llm.GetSettingsAsync();
    updated.Profiles[0].TargetLanguage = "English";
    updated.Profiles[0].SaveTranslationFile = true;
    await llm.SaveAsync(updated);
    await scheduler.PumpAsync();
    await scheduler.AdvanceAsync(TimeSpan.FromSeconds(3.1));
    await scheduler.WaitUntilAsync(() => state.Presentation.UILyrics.Count > 0 && state.Presentation.UILyrics[0].TransLateText == "Hello there");
    check(state.Presentation.UILyrics[0].TransLateText == "Hello there",
        "Changing TargetLanguage mid-playback re-translates cache-backed track into new target language");
    await scheduler.WaitUntilAsync(() => File.Exists(Path.Combine(tracksDir, "A_Translated.lrc")));
    check(File.ReadAllText(Path.Combine(tracksDir, "A_Translated.lrc")).Contains("Hello there"),
        "SaveTranslationFile=true writes _Translated.lrc sidecar file");

    // 7. 宽限超时（>5s 未返回且未切回）自动取消旧请求
    updated.Profiles[0].TargetLanguage = "简体中文";
    updated.Profiles[0].SaveTranslationFile = false;
    await llm.SaveAsync(updated);
    await scheduler.PumpAsync();

    var graceHangStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    CancellationToken graceHangToken = default;
    handler.AsyncResponder = async (req, ct) =>
    {
        graceHangToken = ct;
        graceHangStarted.TrySetResult();
        await Task.Delay(Timeout.Infinite, ct);
        return JsonResponse(HttpStatusCode.OK, "{}");
    };
    await SwitchToAsync(trackC);
    await scheduler.AdvanceAsync(TimeSpan.FromSeconds(3.1));
    await graceHangStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
    CancellationToken trackCToken = graceHangToken;
    await scheduler.AdvanceAsync(TimeSpan.FromSeconds(2.0)); // >= 1.5s 进入宽限
    await SwitchToAsync(trackD);
    state.Playback.IsPlaying = false; // 暂停新歌以免 3s 后新歌主动取消宽限槽，从而纯测 5s 宽限超时
    await scheduler.PumpAsync();
    check(!trackCToken.IsCancellationRequested, "Track C enters 5s grace window after >= 1.5s");
    await scheduler.AdvanceAsync(TimeSpan.FromSeconds(4.0));
    check(!trackCToken.IsCancellationRequested, "Grace job stays alive before 5s timeout");
    await scheduler.AdvanceAsync(TimeSpan.FromSeconds(1.2));
    check(trackCToken.IsCancellationRequested, "Grace job cancels cleanly after 5s timeout");

    // 8. StopAsync 优雅停机取消挂起请求且无异常
    state.Playback.IsPlaying = true;
    await scheduler.PumpAsync();
    var hangStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    CancellationToken hangToken = default;
    handler.AsyncResponder = async (req, ct) =>
    {
        hangToken = ct;
        hangStarted.TrySetResult();
        await Task.Delay(Timeout.Infinite, ct);
        return JsonResponse(HttpStatusCode.OK, "{}");
    };
    await SwitchToAsync(trackB);
    await scheduler.AdvanceAsync(TimeSpan.FromSeconds(3.1));
    await hangStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
    lifecycle.TryBeginExit(out _);
    loader.Dispose();
    Task stopTask = coordinator.StopAsync();
    while (!stopTask.IsCompleted)
    {
        await scheduler.PumpAsync();
        if (!stopTask.IsCompleted) await Task.Delay(5);
    }
    await stopTask;
    await tasks.DrainAsync();
    check(hangToken.IsCancellationRequested, "Shutdown cancels active translation requests and drains cleanly");

    await db.CloseAsync();
}

static async Task RunCacheAndSidecarChecksAsync(string root, Action<bool, string> check)
{
    string cacheDir = Path.Combine(root, "independent-cache");
    var cache = new LlmTranslationCache(() => cacheDir);
    cache.Save("HASH1", "简体中文", "gpt-4o-mini", "[00:01.000]译文1\n");
    var entry = cache.TryGet("HASH1", "简体中文");
    check(entry is not null && entry.TranslationLrc == "[00:01.000]译文1\n" && entry.Model == "gpt-4o-mini",
        "Independent cache round-trips source-generated JSON");
    check(cache.GetStats().EntryCount == 1 && cache.GetStats().TotalBytes > 0, "Cache stats report count and bytes");

    // 损坏 JSON 自愈
    foreach (string file in Directory.GetFiles(cacheDir, "*.json"))
        await File.WriteAllTextAsync(file, "{corrupt json");
    check(cache.TryGet("HASH1", "简体中文") is null && Directory.GetFiles(cacheDir, "*.json").Length == 0,
        "Corrupt cache entry is safely removed on read");

    cache.Save("HASH2", "English", "gpt-4o-mini", "[00:01.000]Hello\n");
    cache.Clear();
    check(cache.GetStats().EntryCount == 0, "Clear deletes all cached entries");
}

static HttpResponseMessage JsonResponse(HttpStatusCode status, string json)
    => new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

internal sealed class MemoryCredentialStore : ILlmCredentialStore
{
    private readonly ConcurrentDictionary<string, string?> _keys = new(StringComparer.Ordinal);
    public Task<string?> GetApiKeyAsync(string profileId, CancellationToken token = default)
        => Task.FromResult(_keys.TryGetValue(profileId, out string? v) ? v : null);
    public Task SetApiKeyAsync(string profileId, string? apiKey, CancellationToken token = default)
    {
        if (string.IsNullOrWhiteSpace(apiKey)) _keys.TryRemove(profileId, out _);
        else _keys[profileId] = apiKey.Trim();
        return Task.CompletedTask;
    }
}

internal sealed class RecordingHttpHandler : HttpMessageHandler
{
    internal sealed record CapturedRequest(Uri Uri, Dictionary<string, string> Headers, string Body);
    private int _calls;
    public int Calls => Volatile.Read(ref _calls);
    public Func<CapturedRequest, HttpResponseMessage>? Responder { get; set; }
    public Func<CapturedRequest, CancellationToken, Task<HttpResponseMessage>>? AsyncResponder { get; set; }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref _calls);
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var h in request.Headers) headers[h.Key] = string.Join(", ", h.Value);
        string body = request.Content is not null ? await request.Content.ReadAsStringAsync(cancellationToken) : "";
        var captured = new CapturedRequest(request.RequestUri!, headers, body);
        if (AsyncResponder is not null) return await AsyncResponder(captured, cancellationToken);
        if (Responder is not null) return Responder(captured);
        return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{}", Encoding.UTF8, "application/json") };
    }
}

internal sealed class VirtualUiScheduler : SynchronizationContext, ILlmUiScheduler
{
    private readonly Queue<Action> _queue = new();
    private readonly List<(DateTimeOffset WakeAt, TaskCompletionSource Tcs)> _waiters = [];
    public DateTimeOffset Now { get; private set; } = new(2026, 12, 18, 12, 0, 0, TimeSpan.Zero);

    public bool HasThreadAccess => ReferenceEquals(Current, this);

    public override void Post(SendOrPostCallback d, object? state) => Post(() => d(state));

    public void Post(Action action)
    {
        lock (_queue) _queue.Enqueue(action);
    }

    public bool TryPost(Action action)
    {
        Post(action);
        return true;
    }

    public Task DelayAsync(TimeSpan delay, CancellationToken token)
    {
        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_waiters) _waiters.Add((Now + delay, tcs));
        if (token.CanBeCanceled)
        {
            token.Register(() =>
            {
                lock (_waiters) _waiters.RemoveAll(w => ReferenceEquals(w.Tcs, tcs));
                tcs.TrySetCanceled(token);
            });
        }
        return tcs.Task;
    }

    public async Task PumpAsync()
    {
        for (int round = 0; round < 30; round++)
        {
            bool ran = false;
            while (true)
            {
                Action? next = null;
                lock (_queue)
                {
                    if (_queue.Count > 0) next = _queue.Dequeue();
                }
                if (next is null) break;
                ran = true;
                SynchronizationContext? prev = Current;
                SetSynchronizationContext(this);
                try { next(); }
                finally { SetSynchronizationContext(prev); }
            }
            await Task.Delay(5);
            lock (_queue)
            {
                if (!ran && _queue.Count == 0) break;
            }
        }
    }

    public async Task AdvanceAsync(TimeSpan delta)
    {
        Now += delta;
        List<TaskCompletionSource> ready = [];
        lock (_waiters)
        {
            for (int i = _waiters.Count - 1; i >= 0; i--)
            {
                if (_waiters[i].WakeAt <= Now)
                {
                    ready.Add(_waiters[i].Tcs);
                    _waiters.RemoveAt(i);
                }
            }
        }
        foreach (var tcs in ready) tcs.TrySetResult();
        await PumpAsync();
    }

    public async Task WaitUntilAsync(Func<bool> condition)
    {
        for (int i = 0; i < 200; i++)
        {
            await PumpAsync();
            if (condition()) return;
            await Task.Delay(15);
        }
        throw new TimeoutException("Timed out waiting for async coordinator condition.");
    }
}

internal sealed class ConsoleLogger<T> : ILogger<T>
{
    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
    public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Warning;
    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
    {
        if (!IsEnabled(logLevel)) return;
        Console.WriteLine($"[{typeof(T).Name}:{logLevel}] {formatter(state, exception)} {exception}");
    }
}
