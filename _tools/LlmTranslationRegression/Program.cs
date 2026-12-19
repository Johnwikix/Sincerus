using System.Collections.Concurrent;
using System.Globalization;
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
    await CredentialChecks.RunAsync(tempRoot, Check);
    await LlmSettingsChecks.RunAsync(tempRoot, Check);
    await SidecarAndAuthChecks.RunAsync(tempRoot, Check);
    await TranslationGuardChecks.RunAsync(tempRoot, Check);
    await RunProtocolAndUrlChecksAsync(tempRoot, Check);
    await RunPipelineAndAlignmentChecksAsync(tempRoot, Check);
    await RunCircuitBreakerAndQuotaChecksAsync(tempRoot, Check);
    await RunRequestLifetimeChecksAsync(tempRoot, Check);
    await RunCoordinatorStateMachineChecksAsync(tempRoot, Check);
    await RunCacheAndSidecarChecksAsync(tempRoot, Check);
    await RunCodexFixChecksAsync(tempRoot, Check);
    await RunOptionASpeedChecksAsync(tempRoot, Check);
    await RunThinkingAndFeatureToggleChecksAsync(tempRoot, Check);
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

    // vLLM (Local) preset + LAN/HTTPS/Anthropic keyless requests + vLLM context-length 400 downgrade
    LlmProviderPreset vllmPreset = LlmProviderPresets.All.Single(x => x.Id == "vllm");
    check(string.IsNullOrEmpty(vllmPreset.DefaultModel), "vLLM preset leaves DefaultModel blank for /models discovery");
    CheckUrl(new LlmProviderProfile { Protocol = vllmPreset.Protocol, BaseUrl = vllmPreset.BaseUrl, Model = "Qwen/Qwen2.5-7B-Instruct" },
        "http://127.0.0.1:8000/v1/chat/completions",
        "http://127.0.0.1:8000/v1/models",
        "vLLM (Local) preset");

    handler.Responder = req =>
    {
        check(!req.Headers.ContainsKey("Authorization") && !req.Headers.ContainsKey("x-api-key"),
            $"Keyless request to {req.Uri} omits auth headers");
        if (req.Uri.AbsolutePath.EndsWith("/responses", StringComparison.Ordinal))
            return JsonResponse(HttpStatusCode.OK, """{"status":"completed","output_text":"1|远端无密"}""");
        if (req.Uri.AbsolutePath.EndsWith("/messages", StringComparison.Ordinal))
            return JsonResponse(HttpStatusCode.OK, """{"stop_reason":"end_turn","content":[{"type":"text","text":"1|本地Anthropic"}]}""");
        return JsonResponse(HttpStatusCode.OK, """{"choices":[{"finish_reason":"stop","message":{"content":"OK"}}]}""");
    };
    var lanVllm = new LlmProviderProfile { Protocol = LlmApiProtocol.OpenAi, BaseUrl = "http://192.168.1.50:8000/v1", Model = "vllm-qwen", AllowInsecureHttp = true };
    var httpsVllm = new LlmProviderProfile { Protocol = LlmApiProtocol.OpenAiResponses, BaseUrl = "https://vllm.myhome.example/v1", Model = "vllm-resp" };
    var lanProbe = await client.TestConnectionAsync(lanVllm, null, default);
    var httpsVllmRes = await client.CompleteAsync(httpsVllm, null, "sys", "1|Hi", default);
    var localAnthRes = await client.CompleteAsync(new LlmProviderProfile { Protocol = LlmApiProtocol.Anthropic, BaseUrl = "http://127.0.0.1:8000", Model = "local-claude" }, null, "sys", "1|Hi", default);
    check(lanProbe.Success && httpsVllmRes.Text == "1|远端无密" && localAnthRes.Text == "1|本地Anthropic",
        "Keyless LAN HTTP, remote HTTPS Responses, and local Anthropic complete without client key blocking");

    handler.Responder = _ => JsonResponse(HttpStatusCode.Unauthorized, """{"error":{"message":"Authentication required"}}""");
    var unauthRemote = await client.TestConnectionAsync(new LlmProviderProfile { Protocol = LlmApiProtocol.OpenAi, BaseUrl = "https://api.openai.com/v1", Model = "gpt-4o-mini" }, null, default);
    check(!unauthRemote.Success && unauthRemote.FailureKind == LlmFailureKind.AuthOrAccountFatal,
        "Server 401 when API key omitted classifies as AuthOrAccountFatal");

    // vLLM context length error ("in the completion") strips max_tokens while keeping temperature
    int vllmCtxAttempts = 0;
    handler.Responder = req =>
    {
        vllmCtxAttempts++;
        if (vllmCtxAttempts == 1)
        {
            check(req.Body.Contains("\"max_tokens\":32768") && req.Body.Contains("\"temperature\":0.2"),
                "vLLM initial attempt sends max_tokens=32768 and temperature=0.2");
            return JsonResponse(HttpStatusCode.BadRequest,
                """{"error":{"message":"This model's maximum context length is 8192 tokens. However, you requested 33120 tokens (352 in the messages, 32768 in the completion). Please reduce the length of the messages or completion."}}""");
        }
        check(!req.Body.Contains("\"max_tokens\"") && req.Body.Contains("\"temperature\":0.2"),
            "vLLM context-length retry strips max_tokens while preserving temperature");
        return JsonResponse(HttpStatusCode.OK, """{"choices":[{"finish_reason":"stop","message":{"content":"1|截断恢复"}}]}""");
    };
    var vllmCtxProfile = new LlmProviderProfile { Protocol = LlmApiProtocol.OpenAi, BaseUrl = "http://192.168.1.50:8000/v1", Model = "qwen-8k", AllowInsecureHttp = true };
    var vllmCtxRes = await client.CompleteAsync(vllmCtxProfile, null, "sys", "1|Hi", default);
    check(vllmCtxAttempts == 2 && vllmCtxRes.Text == "1|截断恢复",
        "vLLM maximum context length completion error auto-strips max_tokens and recovers");

    // FailureKind localized resource keys have no dotted suffixes
    foreach (LlmFailureKind kind in Enum.GetValues<LlmFailureKind>())
    {
        string key = LlmErrorClassifier.GetFailureKindResourceKey(kind);
        check(!string.IsNullOrWhiteSpace(key) && !key.Contains('.'), $"FailureKind {kind} maps to valid key {key}");
    }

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
    check(chunkCalls == 1, "75 unique lines fit in a single request (<= 90 limit)");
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
        FeatureEnabled = true,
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

    // 预设云服务清空密钥后应在本地拒绝测试，不能回退到保管库中的旧凭据。
    handler.Responder = _ => throw new InvalidOperationException("Unexpected unauthenticated cloud probe.");
    var explicitNullProbe = await svc.TestConnectionAsync(settings.Profiles[0], overrideApiKey: null, token: default, useExplicitApiKey: true);
    check(!explicitNullProbe.Success && explicitNullProbe.ErrorCode == LlmErrorCode.ApiKeyRequired &&
          await creds.GetApiKeyAsync("default") == "key-1",
        "Explicit null key blocks cloud probe while preserving saved credential until Save");
}

static async Task RunRequestLifetimeChecksAsync(string root, Action<bool, string> check)
{
    string dir = Path.Combine(root, "request-lifetime");
    var credentials = new MemoryCredentialStore();
    var parser = new LyricsParser();
    var handler = new RecordingHttpHandler();
    var cache = new LlmTranslationCache(() => Path.Combine(dir, "cache"));
    using var client = new LlmProtocolClient(handler, TimeSpan.Zero);
    using var service = new LlmTranslationService(NullLogger<LlmTranslationService>.Instance, parser,
        cache, client, credentials, () => Path.Combine(dir, "settings.json"));
    var music = new Music { Title = "Lifetime", Duration = TimeSpan.FromMinutes(2) };
    const string target = "简体中文";
    foreach (string change in new[] { "endpoint", "credential", "feature", "automatic", "name" })
    {
        await credentials.SetApiKeyAsync("p", "fake");
        var config = new LlmSettingsFile
        {
            FeatureEnabled = true,
            ActiveProfileId = "p",
            Profiles = [new LlmProviderProfile
            {
                Id = "p", BaseUrl = "https://api.openai.com/v1", Model = "m", Enabled = true, TargetLanguage = target
            }]
        };
        await service.SaveAsync(config);
        var sourceAuto = parser.Import("[00:01]Automatic translation " + change);
        var sourceManual = parser.Import("[00:01]Manual translation " + change);
        var before = service.CurrentActiveSnapshot;
        int quota = service.GetCircuitStatus(100).DailyAutoUsed;
        var startedAuto = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        var startedManual = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        handler.AsyncResponder = async (request, ct) =>
        {
            var started = request.Body.Contains("Automatic translation", StringComparison.Ordinal) ? startedAuto : startedManual;
            started.TrySetResult(ct);
            await release.Task;
            return JsonResponse(HttpStatusCode.OK, """{"choices":[{"finish_reason":"stop","message":{"content":"1|请求已返回"}}]}""");
        };
        var automatic = service.TranslateAsync(music, sourceAuto);
        var manual = service.TranslateForBatchAsync(music, sourceManual, default, before.Generation);
        var autoToken = await startedAuto.Task.WaitAsync(TimeSpan.FromSeconds(3));
        var manualToken = await startedManual.Task.WaitAsync(TimeSpan.FromSeconds(3));
        switch (change)
        {
            case "endpoint":
                config.Profiles[0].BaseUrl = "https://api.openai.com/other/v1";
                await service.SaveAsync(config);
                break;
            case "credential":
                await service.SetApiKeyAsync("p", null);
                break;
            case "feature":
                await service.SetFeatureEnabledQuickAsync(false);
                break;
            case "automatic":
                config.Profiles[0].Enabled = false;
                await service.SaveAsync(config);
                break;
            case "name":
                config.Profiles[0].Name = "Another display name";
                await service.SaveAsync(config);
                break;
        }
        bool cancelAuto = change != "name";
        bool cancelManual = cancelAuto && change != "automatic";
        release.SetResult();
        var autoResult = await automatic;
        var manualResult = await manual;
        check(autoToken.IsCancellationRequested == cancelAuto && manualToken.IsCancellationRequested == cancelManual,
            $"Changing {change} cancels only the affected HTTP requests");
        check((autoResult is null) == cancelAuto && (manualResult.Translation is null) == cancelManual &&
              !manualResult.CacheWriteFailed && (!cancelManual || service.LastManualErrorResourceKey == "LlmErrSettingsChanged"),
            $"Changing {change} rejects stale results with actionable manual error");
        check(((await service.TryGetCachedTranslationEntryAsync(music, sourceAuto)).TranslationLrc is null) == cancelAuto &&
              (await service.TryGetCachedTranslationEntryAsync(music, sourceManual)).IsManualOverride == !cancelManual &&
              service.GetCircuitStatus(100).DailyAutoUsed == quota + (cancelAuto ? 0 : 1),
            $"Changing {change} allows only valid cache and quota commits");
        if (cancelManual)
        {
            int calls = handler.Calls;
            var stale = await service.TranslateForBatchAsync(music, sourceManual, default, before.Generation);
            check(stale.Translation is null && handler.Calls == calls,
                $"Stale batch cannot submit another request after changing {change}");
        }
    }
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
        FeatureEnabled = true,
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

    var mixedTrack = MakeTrack(0, "mixed", "[00:01]Hello world\n[00:01]你好世界\n[00:03]再见朋友\n[00:03]See you again");
    state.Playback.IsPlaying = true;
    await SwitchToAsync(mixedTrack);
    await scheduler.AdvanceAsync(TimeSpan.FromSeconds(10));
    check(handler.Calls == 0 && state.Presentation.UILyrics is [{ TransLateText: "你好世界" }, { TransLateText: "再见朋友" }],
        "visible mixed lyrics suppress automatic translation even after the dwell period");
    scheduler.Post(() =>
    {
        AppSettings.AutoSeparateLyricTranslation = false;
        loader.Load(mixedTrack);
    });
    await scheduler.WaitUntilAsync(() => state.Presentation.UILyrics.Count == 4);
    check(state.Presentation.UILyrics.All(line => line.TransLateText.Length == 0),
        "reloading the displayed track after disabling separation restores all source rows");
    scheduler.Post(() =>
    {
        AppSettings.AutoSeparateLyricTranslation = true;
        loader.Load(mixedTrack);
    });
    await SwitchToAsync(trackA);
    check(state.Presentation.UILyrics.Count == 1 &&
        string.Concat(state.Presentation.UILyrics[0].Words.Select(word => word.Word)) == "こんにちは",
        "a track switch supersedes a pending reload of the mixed lyrics");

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
    // 切换语言会重新查库。先等真实解析完成，再推进虚拟静置计时。
    await scheduler.WaitUntilAsync(() => state.Presentation.UILyrics is [{ TransLateText.Length: 0 }]);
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

    static HttpResponseMessage Translated(string text) => JsonResponse(HttpStatusCode.OK,
        $$$"""{"choices":[{"finish_reason":"stop","message":{"content":"1|{{{text}}}"}}]}""");

    // 真实静置、切歌和宽限时序。服务端无视取消并最终返回 HTTP 200。
    var bDoc = parser.Import("[00:01.000]Hello world B\n");
    string bHash = LyricsTranslationPipeline.ComputeOriginalHash(parser.Parse(bDoc, 120000));
    var queued = LyricsTranslationPipeline.Prepare(parser, bDoc, 120000, "简体中文", true, default)!;
    int callsBeforeCommit = handler.Calls;
    long versionBeforeCommit = TranslationCommitGate.Version(trackB.Id);
    using (await TranslationCommitGate.EnterAsync(default)) TranslationCommitGate.Advance([trackB.Id]);
    var stale = await llm.TranslateAutoPreparedAsync(trackB, queued, updated.Profiles[0], default,
        llm.CurrentActiveSnapshot.AutoGeneration, versionBeforeCommit);
    check(stale == null && handler.Calls == callsBeforeCommit && llm.TryGetCacheEntry(bHash, "简体中文") == null,
        "A queued translation resolved before a batch commit cannot issue a request or write a cache entry");
    int baselineQuota = llm.GetCircuitStatus(100).DailyAutoUsed;
    state.Playback.IsPlaying = true;
    await scheduler.PumpAsync();
    foreach (bool disableFeature in new[] { true, false })
    {
        var started = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        handler.AsyncResponder = (_, ct) =>
        {
            started.TrySetResult(ct);
            return release.Task;
        };
        await SwitchToAsync(trackB);
        await scheduler.AdvanceAsync(TimeSpan.FromSeconds(3.1));
        var httpToken = await started.Task.WaitAsync(TimeSpan.FromSeconds(2));
        await scheduler.AdvanceAsync(TimeSpan.FromSeconds(2));
        await SwitchToAsync(trackC);
        check(!httpToken.IsCancellationRequested, "Previous song remains active in grace before disabling translation");
        if (disableFeature)
            await llm.SetFeatureEnabledQuickAsync(false);
        else
        {
            updated.Profiles[0].Enabled = false;
            await llm.SaveAsync(updated);
        }
        await scheduler.PumpAsync();
        string toggle = disableFeature ? "global" : "automatic";
        var persisted = JsonSerializer.Deserialize(File.ReadAllText(settingsPath), LlmSettingsJsonContext.Default.LlmSettingsFile)!;
        check(httpToken.IsCancellationRequested &&
              (disableFeature ? !persisted.FeatureEnabled : !persisted.Profiles[0].Enabled),
            $"Disabling {toggle} translation persists settings and cancels a grace job without collection errors");
        int callsBefore = handler.Calls;
        release.SetResult(Translated("已过期"));
        await scheduler.AdvanceAsync(TimeSpan.FromSeconds(6));
        check(handler.Calls == callsBefore && cache.TryGet(bHash, "简体中文") is null &&
              llm.GetCircuitStatus(100).DailyAutoUsed == baselineQuota &&
              state.Presentation.UILyrics.All(line => line.TransLateText.Length == 0),
            $"Late success after disabling {toggle} translation has no cache, quota, UI or subsequent request");
        updated.Profiles[0].Enabled = true;
        await llm.SaveAsync(updated);
        await scheduler.PumpAsync();
    }

    // 自动翻译先发、手动翻译先完成，刷新仍应显示手动结果。
    updated.Profiles[0].SaveTranslationFile = true;
    await llm.SaveAsync(updated);
    await scheduler.PumpAsync();
    var autoStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var autoRelease = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
    handler.AsyncResponder = (_, _) =>
    {
        autoStarted.TrySetResult();
        return autoRelease.Task;
    };
    await SwitchToAsync(trackB);
    await scheduler.AdvanceAsync(TimeSpan.FromSeconds(3.1));
    await autoStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
    handler.AsyncResponder = (_, _) => Task.FromResult(Translated("手动优先"));
    var (winner, _) = await llm.TranslateForBatchAsync(trackB, bDoc, default, llm.CurrentActiveSnapshot.Generation);
    check(winner is not null && cache.TryGet(bHash, "简体中文") is { IsManualOverride: true, OverrideSourceHash: "" },
        "Manual override with no existing translation records an empty source distinct from legacy entries");
    autoRelease.SetResult(Translated("自动迟到"));
    await scheduler.PumpAsync();
    scheduler.Post(() => loader.Load(trackB));
    await scheduler.WaitUntilAsync(() => state.Presentation.UILyrics is [{ TransLateText: "手动优先" }]);
    check(cache.TryGet(bHash, "简体中文")?.TranslationLrc == winner &&
          !File.Exists(Path.Combine(tracksDir, "B_Translated.lrc")) &&
          llm.GetCircuitStatus(100).DailyAutoUsed == baselineQuota,
        "Late automatic response cannot overwrite a manual result, save a sidecar, charge quota or publish stale lyrics");
    cache.Remove(bHash, "简体中文");
    await SwitchToAsync(trackD);

    // 已有独立或分离译轨时，右键覆盖不应阻止目标语言变更恢复原译轨。
    var authoritativeTrack = MakeTrack(0, "authoritative", "[00:01]Independent source");
    await File.WriteAllTextAsync(Path.Combine(tracksDir, "authoritative_Translated.lrc"), "[00:01]原有译文");
    foreach (var song in new[] { authoritativeTrack, mixedTrack })
    {
        var resolved = await refresh.ResolveSourceDocumentAsync(song, default);
        var source = resolved.Document!;
        string hash = LyricsTranslationPipeline.ComputeOriginalHash(parser.Parse(source, 120000));
        string overlay = song == authoritativeTrack ? "[00:01]覆盖" :
            "[00:01]覆盖\n[00:01]第二行\n[00:03]第三行\n[00:03]第四行";
        cache.Save(hash, "简体中文", "m", overlay, isManualOverride: true, sourceTranslation: source.TranslationLrc ?? "");
        int before = handler.Calls;
        await SwitchToAsync(song);
        check(state.Presentation.UILyrics[0].TransLateText == "覆盖",
            $"Manual override applies above {song.Title} translation");
        updated.Profiles[0].Name = "Renamed " + song.Title;
        await llm.SaveAsync(updated);
        await scheduler.PumpAsync();
        check(state.Presentation.UILyrics[0].TransLateText == "覆盖", "Unrelated changes keep the manual override");
        updated.Profiles[0].TargetLanguage = "English";
        await llm.SaveAsync(updated);
        string expected = song == authoritativeTrack ? "原有译文" : "你好世界";
        await scheduler.WaitUntilAsync(() => state.Presentation.UILyrics.FirstOrDefault()?.TransLateText == expected);
        await scheduler.AdvanceAsync(TimeSpan.FromSeconds(4));
        check(handler.Calls == before && (song != mixedTrack || state.Presentation.UILyrics.Count == 2),
            $"Changing target restores {song.Title} translation without requesting an automatic translation");
        updated.Profiles[0].TargetLanguage = "简体中文";
        await llm.SaveAsync(updated);
        await scheduler.PumpAsync();
    }

    await SwitchToAsync(authoritativeTrack);
    updated.Profiles[0].TargetLanguage = "English";
    await llm.SaveAsync(updated);
    await scheduler.PumpAsync();
    await SwitchToAsync(trackD);
    check(state.Presentation.UILyrics is [{ TransLateText.Length: 0 }] && state.Playback.DisplayedPlaybackMusic == trackD,
        "Switching tracks supersedes target-language restoration");
    updated.Profiles[0].TargetLanguage = "简体中文";
    await llm.SaveAsync(updated);
    await scheduler.PumpAsync();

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

static async Task RunCodexFixChecksAsync(string root, Action<bool, string> check)
{
    string dir = Path.Combine(root, "codex-fixes");
    Directory.CreateDirectory(dir);
    string settingsPath = Path.Combine(dir, "Llm.json");
    string cacheDir = Path.Combine(dir, "cache");
    var handler = new RecordingHttpHandler();
    using var client = new LlmProtocolClient(handler, transientRetryDelay: TimeSpan.Zero);
    var store = new SpyCredentialStore();
    DateTimeOffset clockNow = new(2026, 12, 18, 10, 0, 0, TimeSpan.Zero);
    using var llm = new LlmTranslationService(
        NullLogger<LlmTranslationService>.Instance,
        new LyricsParser(),
        new LlmTranslationCache(() => cacheDir),
        client,
        store,
        () => settingsPath,
        () => clockNow);

    // H1: Changing BaseUrl/preset does not send saved key bound to previous origin
    var openAiProfile = new LlmProviderProfile
    {
        Id = "p-origin",
        Protocol = LlmApiProtocol.OpenAi,
        BaseUrl = "https://api.openai.com/v1",
        Model = "gpt-4o-mini",
        ApiKeyBoundOrigin = "https://api.openai.com:443",
        Enabled = true,
        DwellSeconds = 3
    };
    await llm.SaveWithCredentialsAsync(
        new LlmSettingsFile { ActiveProfileId = "p-origin", Profiles = [openAiProfile] },
        new Dictionary<string, string?> { ["p-origin"] = "sk-openai-bound-secret" },
        []);
    var loadedH1 = await llm.GetSettingsAsync();
    check(loadedH1.Profiles[0].ApiKeyBoundOrigin == "https://api.openai.com:443",
        "Saved profile retains normalized ApiKeyBoundOrigin");

    handler.Captured.Clear();
    handler.Responder = _ => JsonResponse(HttpStatusCode.OK, """{"choices":[{"finish_reason":"stop","message":{"content":"OK"}}]}""");
    var switchedToVllm = new LlmProviderProfile
    {
        Id = "p-origin",
        Protocol = LlmApiProtocol.OpenAi,
        BaseUrl = "http://192.168.1.50:8000/v1",
        Model = "Qwen/Qwen2.5-7B-Instruct",
        AllowInsecureHttp = true,
        ApiKeyBoundOrigin = loadedH1.Profiles[0].ApiKeyBoundOrigin
    };
    var switchedTest = await llm.TestConnectionAsync(switchedToVllm);
    check(switchedTest.Success && !handler.Captured.Last().Headers.ContainsKey("Authorization"),
        "Origin mismatch omits saved key from TestConnection to new server");

    handler.Captured.Clear();
    handler.Responder = _ => JsonResponse(HttpStatusCode.OK, """{"data":[{"id":"qwen-local"}]}""");
    var switchedModels = await llm.ListModelsAsync(switchedToVllm);
    check(switchedModels.Count == 1 && !handler.Captured.Last().Headers.ContainsKey("Authorization"),
        "Origin mismatch omits saved key from ListModels to new server");

    // H2: Malformed URL preserved on load and rejected BEFORE credential lookup or HTTP call
    await File.WriteAllTextAsync(settingsPath, """
        {
          "SchemaVersion": 2,
          "ActiveProfileId": "bad-url",
          "Profiles": [
            { "Id": "bad-url", "Protocol": 0, "BaseUrl": "192.168.1.50:8000/v1", "Model": "test-m" }
          ]
        }
        """);
    var h2Store = new SpyCredentialStore();
    await h2Store.SetApiKeyAsync("bad-url", "sk-should-never-read");
    var h2Handler = new RecordingHttpHandler();
    using var h2Client = new LlmProtocolClient(h2Handler, transientRetryDelay: TimeSpan.Zero);
    using var h2Svc = new LlmTranslationService(
        NullLogger<LlmTranslationService>.Instance,
        new LyricsParser(),
        new LlmTranslationCache(() => Path.Combine(dir, "h2-cache")),
        h2Client,
        h2Store,
        () => settingsPath);
    var h2Loaded = await h2Svc.GetSettingsAsync();
    check(h2Loaded.Profiles[0].BaseUrl == "192.168.1.50:8000/v1",
        "Malformed persisted BaseUrl is preserved instead of silently becoming OpenAI");
    int callsBefore = h2Handler.Calls;
    int vaultReadsBefore = h2Store.GetCalls;
    var h2Test = await h2Svc.TestConnectionAsync(h2Loaded.Profiles[0]);
    check(!h2Test.Success && h2Test.ErrorCode == LlmErrorCode.InvalidBaseUrl &&
          h2Handler.Calls == callsBefore && h2Store.GetCalls == vaultReadsBefore,
        "Malformed BaseUrl fails TestConnection before credential lookup or network request");
    bool listThrewInvalid = false;
    try { await h2Svc.ListModelsAsync(h2Loaded.Profiles[0]); }
    catch (LlmTranslationException ex) when (ex.ErrorCode == LlmErrorCode.InvalidBaseUrl) { listThrewInvalid = true; }
    check(listThrewInvalid && h2Handler.Calls == callsBefore && h2Store.GetCalls == vaultReadsBefore,
        "Malformed BaseUrl fails ListModels before credential lookup or network request");

    // H3: Default SocketsHttpHandler blocks HTTP redirects & ClassifyHttpFailure reports RedirectBlocked
    var redirectEx = LlmErrorClassifier.ClassifyHttpFailure(
        LlmApiProtocol.Anthropic, HttpStatusCode.Found, "Found", null, "", "sk-secret");
    check(redirectEx.Kind == LlmFailureKind.ConfigurationFatal &&
          redirectEx.ErrorCode == LlmErrorCode.RedirectBlocked &&
          redirectEx.ErrorArgs.SequenceEqual(["302"]),
        "3xx HTTP redirect classifies as ConfigurationFatal RedirectBlocked");

    // Loopback test against real TcpListener verifying LlmProtocolClient() default handler does not follow 302 redirect
    using (var listener = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0))
    {
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        int targetHits = 0;
        Task acceptTask = Task.Run(async () =>
        {
            using var s1 = await listener.AcceptTcpClientAsync();
            await using var stream1 = s1.GetStream();
            byte[] buf = new byte[4096];
            _ = await stream1.ReadAsync(buf);
            byte[] resp = Encoding.ASCII.GetBytes(
                $"HTTP/1.1 307 Temporary Redirect\r\nLocation: http://127.0.0.1:{port}/leaked\r\nContent-Length: 0\r\nConnection: close\r\n\r\n");
            await stream1.WriteAsync(resp);
            await stream1.FlushAsync();

            using var cts = new CancellationTokenSource(200);
            try
            {
                using var s2 = await listener.AcceptTcpClientAsync(cts.Token);
                Interlocked.Increment(ref targetHits);
            }
            catch { }
        });
        using var realClient = new LlmProtocolClient();
        var anthropicLoopback = new LlmProviderProfile
        {
            Protocol = LlmApiProtocol.Anthropic,
            BaseUrl = $"http://127.0.0.1:{port}/v1",
            Model = "claude-test"
        };
        var redirRes = await realClient.TestConnectionAsync(anthropicLoopback, "sk-ant-topsecret", CancellationToken.None);
        await acceptTask;
        check(!redirRes.Success && redirRes.ErrorCode == LlmErrorCode.RedirectBlocked && targetHits == 0,
            "Default SocketsHttpHandler refuses 307 redirect without forwarding auth headers");
    }

    // H4 & H5: SaveWithCredentialsAsync rolls back vault mutations on vault write or disk failure
    string h4Path = Path.Combine(dir, "h4-Llm.json");
    var h4Store = new SpyCredentialStore();
    await h4Store.SetApiKeyAsync("p1", "old-key-1");
    await h4Store.SetApiKeyAsync("p2", "old-key-2");
    using var h4Svc = new LlmTranslationService(
        NullLogger<LlmTranslationService>.Instance,
        new LyricsParser(),
        new LlmTranslationCache(() => Path.Combine(dir, "h4-cache")),
        new LlmProtocolClient(new RecordingHttpHandler()),
        h4Store,
        () => h4Path);
    var h4Settings = new LlmSettingsFile
    {
        ActiveProfileId = "p1",
        Profiles =
        [
            new LlmProviderProfile { Id = "p1", BaseUrl = "https://api.openai.com/v1", Model = "m1" },
            new LlmProviderProfile { Id = "p2", BaseUrl = "https://api.openai.com/v1", Model = "m2" }
        ]
    };
    await h4Svc.SaveAsync(h4Settings);
    h4Store.ThrowOnceOnSetProfileId = "p2";
    bool h4Threw = false;
    try
    {
        await h4Svc.SaveWithCredentialsAsync(
            h4Settings,
            new Dictionary<string, string?> { ["p1"] = "new-key-1", ["p2"] = "new-key-2" },
            []);
    }
    catch (LlmTranslationException ex) when (ex.ErrorCode == LlmErrorCode.VaultAccessFailed)
    {
        h4Threw = true;
    }
    h4Store.ThrowOnceOnSetProfileId = null;
    check(h4Threw &&
          await h4Store.GetApiKeyAsync("p1") == "old-key-1" &&
          await h4Store.GetApiKeyAsync("p2") == "old-key-2",
        "Partial credential write failure rolls back earlier vault mutations");

    h4Store.ThrowOnSetProfileId = "p2";
    bool rollbackContinuesOnDoubleFault = false;
    try
    {
        await h4Svc.SaveWithCredentialsAsync(
            h4Settings,
            new Dictionary<string, string?> { ["p1"] = "new-key-1", ["p2"] = "new-key-2" },
            []);
    }
    catch (AggregateException)
    {
        rollbackContinuesOnDoubleFault = true;
    }
    h4Store.ThrowOnSetProfileId = null;
    check(rollbackContinuesOnDoubleFault && await h4Store.GetApiKeyAsync("p1") == "old-key-1",
        "Rollback continues restoring earlier profiles even if one rollback fails");

    // Blocking settings directory creation via file must also roll back all credential mutations
    string fileBlocker = Path.Combine(dir, "blocked-dir-file");
    await File.WriteAllTextAsync(fileBlocker, "not-a-directory");
    using var diskFailSvc = new LlmTranslationService(
        NullLogger<LlmTranslationService>.Instance,
        new LyricsParser(),
        new LlmTranslationCache(() => Path.Combine(dir, "h4-disk-cache")),
        new LlmProtocolClient(new RecordingHttpHandler()),
        h4Store,
        () => Path.Combine(fileBlocker, "Llm.json"));
    bool diskThrew = false;
    try
    {
        await diskFailSvc.SaveWithCredentialsAsync(
            h4Settings,
            new Dictionary<string, string?> { ["p1"] = null },
            []);
    }
    catch (Exception) { diskThrew = true; }
    check(diskThrew && await h4Store.GetApiKeyAsync("p1") == "old-key-1",
        "Failed settings write preserves previous saved API key instead of losing clear");

    // M6: Duplicate profile IDs rejected in strict mode & deduplicated cleanly on load
    bool dupRejected = false;
    try
    {
        await h4Svc.SaveAsync(new LlmSettingsFile
        {
            ActiveProfileId = "dup",
            Profiles =
            [
                new LlmProviderProfile { Id = "dup", BaseUrl = "https://api.openai.com/v1" },
                new LlmProviderProfile { Id = "dup", BaseUrl = "https://api.anthropic.com/v1" }
            ]
        });
    }
    catch (LlmTranslationException ex) when (ex.ErrorCode == LlmErrorCode.DuplicateProfileId)
    {
        dupRejected = true;
    }
    check(dupRejected, "Strict SaveAsync rejects duplicate profile IDs");

    string dupLoadPath = Path.Combine(dir, "dup-load.json");
    await File.WriteAllTextAsync(dupLoadPath, """
        {
          "SchemaVersion": 2,
          "ActiveProfileId": "same",
          "Profiles": [
            { "Id": "same", "BaseUrl": "https://api.openai.com/v1", "Model": "m1" },
            { "Id": "same", "BaseUrl": "http://127.0.0.1:8000/v1", "AllowInsecureHttp": true, "Model": "m2" }
          ]
        }
        """);
    using var dupSvc = new LlmTranslationService(
        NullLogger<LlmTranslationService>.Instance,
        new LyricsParser(),
        new LlmTranslationCache(() => Path.Combine(dir, "dup-cache")),
        new LlmProtocolClient(new RecordingHttpHandler()),
        new SpyCredentialStore(),
        () => dupLoadPath);
    var dupLoaded = await dupSvc.GetSettingsAsync();
    check(dupLoaded.Profiles.Count == 2 &&
          dupLoaded.Profiles[0].Id != dupLoaded.Profiles[1].Id &&
          dupLoaded.Profiles[1].ApiKeyBoundOrigin == string.Empty,
        "Non-strict load deduplicates IDs without sharing credentials");

    // M10: Daily quota persists across service restart on same day and resets next day
    string quotaDir = Path.Combine(dir, "quota-persist");
    Directory.CreateDirectory(quotaDir);
    string quotaSettingsPath = Path.Combine(quotaDir, "Llm.json");
    DateTimeOffset dayNow = new(2026, 12, 18, 14, 0, 0, TimeSpan.Zero);
    var qHandler = new RecordingHttpHandler
    {
        Responder = _ => JsonResponse(HttpStatusCode.OK, """{"choices":[{"finish_reason":"stop","message":{"content":"1|译1"}}]}""")
    };
    using (var qClient = new LlmProtocolClient(qHandler, transientRetryDelay: TimeSpan.Zero))
    using (var qSvc1 = new LlmTranslationService(
        NullLogger<LlmTranslationService>.Instance,
        new LyricsParser(),
        new LlmTranslationCache(() => Path.Combine(quotaDir, "cache")),
        qClient,
        new MemoryCredentialStore(),
        () => quotaSettingsPath,
        () => dayNow))
    {
        var qProfile = new LlmProviderProfile
        {
            Id = "default",
            BaseUrl = "https://gateway.example/v1",
            Model = "gpt-4o-mini",
            TargetLanguage = "简体中文",
            Enabled = true,
            DailyAutoLimit = 1
        };
        await qSvc1.SaveAsync(new LlmSettingsFile { FeatureEnabled = true, ActiveProfileId = "default", Profiles = [qProfile] });
        var qDoc = new LyricsDocument(new("[00:01.000]Hello world\n", LyricsFormat.Lrc), null);
        string? res = await qSvc1.TranslateAsync(new Music { Id = 1, Title = "Q1" }, qDoc);
        check(res is not null, "First track uses 1/1 daily quota");
    }
    using (var qClient2 = new LlmProtocolClient(qHandler, transientRetryDelay: TimeSpan.Zero))
    using (var qSvc2 = new LlmTranslationService(
        NullLogger<LlmTranslationService>.Instance,
        new LyricsParser(),
        new LlmTranslationCache(() => Path.Combine(quotaDir, "cache")),
        qClient2,
        new MemoryCredentialStore(),
        () => quotaSettingsPath,
        () => dayNow))
    {
        _ = await qSvc2.GetSettingsAsync();
        bool allowedSameDay = qSvc2.CanAutoTranslate("OTHER_HASH", "简体中文", 1, out _);
        dayNow = dayNow.AddDays(1);
        bool allowedNextDay = qSvc2.CanAutoTranslate("OTHER_HASH", "简体中文", 1, out _);
        check(!allowedSameDay && allowedNextDay,
            "Daily quota survives service restart on same date and resets on next date");
    }

    // M11: >400 lines (420 lines) translates completely without truncation; >1000 lines fails explicitly
    var parser = new LyricsParser();
    var sb420 = new StringBuilder();
    for (int i = 0; i < 420; i++)
        sb420.Append(CultureInfo.InvariantCulture, $"[{i / 60:00}:{i % 60:00}.000]Line number {i + 1}\n");
    var doc420 = new LyricsDocument(new(sb420.ToString(), LyricsFormat.Lrc), null);
    var prep420 = LyricsTranslationPipeline.Prepare(parser, doc420, 450_000, "简体中文", skipSameLanguage: false, CancellationToken.None);
    check(prep420 is not null && prep420.UniqueLines.Count == 420 && !prep420.ExceedsLineLimit,
        "420 unique lines are prepared in full without silent 400-line truncation");

    var sb1050 = new StringBuilder();
    for (int i = 0; i < 1050; i++)
        sb1050.Append(CultureInfo.InvariantCulture, $"[{i / 60:00}:{i % 60:00}.000]Unique line {i + 1}\n");
    var prep1050 = LyricsTranslationPipeline.Prepare(
        parser, new LyricsDocument(new(sb1050.ToString(), LyricsFormat.Lrc), null), 1_100_000, "简体中文", false, CancellationToken.None);
    check(prep1050 is not null && prep1050.ExceedsLineLimit, "Song >1000 unique lines sets ExceedsLineLimit");
    bool overLimitThrew = false;
    var overHandler = new RecordingHttpHandler();
    using (var overClient = new LlmProtocolClient(overHandler, transientRetryDelay: TimeSpan.Zero))
    {
        try
        {
            await LyricsTranslationPipeline.TranslatePreparedAsync(
                overClient,
                new LlmProviderProfile { BaseUrl = "https://gateway.example/v1", Model = "m1", TargetLanguage = "简体中文" },
                "k",
                new Music { Id = 2, Title = "TooLong" },
                prep1050!,
                CancellationToken.None);
        }
        catch (LlmTranslationException ex) when (ex.ErrorCode == LlmErrorCode.LyricsTooLong) { overLimitThrew = true; }
    }
    check(overLimitThrew && overHandler.Calls == 0, "Exceeding 1000 lines throws LyricsTooLong with 0 HTTP calls");

    // M12: Clean 1..50 local numbering on chunk 2 (100 unique lines -> 50 + 50) remaps cleanly without "1|" prefix; garbled numbering rejected
    var sb100 = new StringBuilder();
    for (int i = 0; i < 100; i++)
        sb100.Append(CultureInfo.InvariantCulture, $"[{i / 60:00}:{i % 60:00}.000]English verse {i + 1}\n");
    var prep100 = LyricsTranslationPipeline.Prepare(
        parser, new LyricsDocument(new(sb100.ToString(), LyricsFormat.Lrc), null), 120_000, "简体中文", false, CancellationToken.None)!;
    var remapHandler = new RecordingHttpHandler
    {
        Responder = req =>
        {
            using var json = JsonDocument.Parse(req.Body);
            string userMsg = json.RootElement.GetProperty("messages")[1].GetProperty("content").GetString()!;
            int firstNum = ExtractPromptNumbers(userMsg).First();
            var bodySb = new StringBuilder();
            for (int n = 1; n <= 50; n++)
                bodySb.Append(firstNum == 1 ? $"{n}|第一组第{n}行\n" : $"{n}|第二组第{n}行\n");
            string escaped = bodySb.ToString().Replace("\n", "\\n");
            return JsonResponse(HttpStatusCode.OK, "{\"choices\":[{\"finish_reason\":\"stop\",\"message\":{\"content\":\"" + escaped + "\"}}]}");
        }
    };
    using (var remapClient = new LlmProtocolClient(remapHandler, transientRetryDelay: TimeSpan.Zero))
    {
        string remapped = await LyricsTranslationPipeline.TranslatePreparedAsync(
            remapClient,
            new LlmProviderProfile { BaseUrl = "https://gateway.example/v1", Model = "m1", TargetLanguage = "简体中文" },
            null,
            new Music { Id = 3, Title = "Remap" },
            prep100,
            CancellationToken.None);
        check(remapped.Contains("第一组第1行") && remapped.Contains("第二组第1行") && !remapped.Contains("1|"),
            "1-based restarted chunk numbering remaps cleanly without 1| prefix");
    }

    var badNumHandler = new RecordingHttpHandler
    {
        Responder = _ =>
        {
            var sb = new StringBuilder();
            for (int n = 1; n <= 50; n++)
                sb.Append($"{n + 140}|错误编号{n}\n");
            string escaped = sb.ToString().Replace("\n", "\\n");
            return JsonResponse(HttpStatusCode.OK, "{\"choices\":[{\"finish_reason\":\"stop\",\"message\":{\"content\":\"" + escaped + "\"}}]}");
        }
    };
    using (var badNumClient = new LlmProtocolClient(badNumHandler, transientRetryDelay: TimeSpan.Zero))
    {
        bool badNumRejected = false;
        try
        {
            await LyricsTranslationPipeline.TranslatePreparedAsync(
                badNumClient,
                new LlmProviderProfile { BaseUrl = "https://gateway.example/v1", Model = "m1", TargetLanguage = "简体中文" },
                null,
                new Music { Id = 4, Title = "BadNum" },
                prep100,
                CancellationToken.None);
        }
        catch (LlmTranslationException ex) when (ex.Kind == LlmFailureKind.ContentOrFormatFailure) { badNumRejected = true; }
        check(badNumRejected, "Non-1-based unexpected numbering is rejected as ContentOrFormatFailure");
    }

    // M13: >256 KiB settings save fails & oversized persisted settings sets LoadWarningCode
    var hugeSettings = new LlmSettingsFile { ActiveProfileId = "big-0", Profiles = [] };
    for (int i = 0; i < 600; i++)
    {
        hugeSettings.Profiles.Add(new LlmProviderProfile
        {
            Id = $"big-{i}",
            Name = new string('x', 500),
            BaseUrl = "https://api.openai.com/v1",
            Model = "gpt-4o-mini"
        });
    }
    bool tooLargeSaveRejected = false;
    try { await h4Svc.SaveAsync(hugeSettings); }
    catch (LlmTranslationException ex) when (ex.ErrorCode == LlmErrorCode.SettingsTooLarge) { tooLargeSaveRejected = true; }
    check(tooLargeSaveRejected, "Settings exceeding 256 KiB rejected before saving");

    string oversizedFile = Path.Combine(dir, "oversized-Llm.json");
    await File.WriteAllTextAsync(oversizedFile, new string(' ', LlmTranslationService.MaxSettingsBytes + 64));
    using var oversizedSvc = new LlmTranslationService(
        NullLogger<LlmTranslationService>.Instance,
        new LyricsParser(),
        new LlmTranslationCache(() => Path.Combine(dir, "oversized-cache")),
        new LlmProtocolClient(new RecordingHttpHandler()),
        new MemoryCredentialStore(),
        () => oversizedFile);
    _ = await oversizedSvc.GetSettingsAsync();
    check(oversizedSvc.LoadWarningCode == LlmErrorCode.SettingsTooLarge,
        "Loading >256 KiB settings sets SettingsTooLarge LoadWarningCode");

    // M14: Cache directory blocked by file still succeeds in TranslateAutoPreparedAsync
    string cacheBlocker = Path.Combine(dir, "cache-blocker-file");
    await File.WriteAllTextAsync(cacheBlocker, "blocker");
    var m14Handler = new RecordingHttpHandler
    {
        Responder = _ => JsonResponse(HttpStatusCode.OK, """{"choices":[{"finish_reason":"stop","message":{"content":"1|成功译文"}}]}""")
    };
    using var m14Client = new LlmProtocolClient(m14Handler, transientRetryDelay: TimeSpan.Zero);
    using var m14Svc = new LlmTranslationService(
        NullLogger<LlmTranslationService>.Instance,
        parser,
        new LlmTranslationCache(() => cacheBlocker),
        m14Client,
        new MemoryCredentialStore(),
        () => Path.Combine(dir, "m14-Llm.json"));
    var m14Prof = new LlmProviderProfile { Id = "default", BaseUrl = "https://gateway.example/v1", Model = "m1", Enabled = true, TargetLanguage = "简体中文" };
    await m14Svc.SaveAsync(new LlmSettingsFile { FeatureEnabled = true, ActiveProfileId = "default", Profiles = [m14Prof] });
    var m14Prep = LyricsTranslationPipeline.Prepare(parser, new LyricsDocument(new("[00:01.000]Hello\n", LyricsFormat.Lrc), null), 30_000, "简体中文", true, CancellationToken.None)!;
    string? m14Result = await m14Svc.TranslateAutoPreparedAsync(new Music { Id = 5, Title = "CacheFail" }, m14Prep, m14Prof, CancellationToken.None);
    check(m14Result is not null && !m14Svc.GetCircuitStatus(10).IsBlocked,
        "Cache directory blocked by file preserves successful translation without tripping breaker");

    // L1: Gemini & Anthropic model list pagination
    int gemPage = 0;
    var pageHandler = new RecordingHttpHandler
    {
        Responder = req =>
        {
            gemPage++;
            return gemPage == 1
                ? JsonResponse(HttpStatusCode.OK, """{"models":[{"name":"models/gem-a","supportedGenerationMethods":["generateContent"]}],"nextPageToken":"tok2"}""")
                : JsonResponse(HttpStatusCode.OK, """{"models":[{"name":"models/gem-b","supportedGenerationMethods":["generateContent"]}]}""");
        }
    };
    using (var pageClient = new LlmProtocolClient(pageHandler, transientRetryDelay: TimeSpan.Zero))
    {
        var gemModels = await pageClient.ListModelsAsync(new LlmProviderProfile
        {
            Protocol = LlmApiProtocol.GoogleGemini,
            BaseUrl = "https://generativelanguage.googleapis.com/v1beta"
        }, "k", CancellationToken.None);
        check(gemModels.Count == 2 && gemModels.Contains("gem-a") && gemModels.Contains("gem-b"),
            "Gemini model discovery aggregates multi-page nextPageToken responses");
    }

    int antPage = 0;
    var antHandler = new RecordingHttpHandler
    {
        Responder = _ =>
        {
            antPage++;
            return antPage == 1
                ? JsonResponse(HttpStatusCode.OK, """{"data":[{"id":"claude-1"}],"has_more":true,"last_id":"claude-1"}""")
                : JsonResponse(HttpStatusCode.OK, """{"data":[{"id":"claude-2"}],"has_more":false}""");
        }
    };
    using (var antClient = new LlmProtocolClient(antHandler, transientRetryDelay: TimeSpan.Zero))
    {
        var antModels = await antClient.ListModelsAsync(new LlmProviderProfile
        {
            Protocol = LlmApiProtocol.Anthropic,
            BaseUrl = "https://api.anthropic.com/v1"
        }, "k", CancellationToken.None);
        check(antModels.Count == 2 && antModels.Contains("claude-1") && antModels.Contains("claude-2"),
            "Anthropic model discovery aggregates has_more/last_id pages");
    }

    // L2: Streaming CJK UTF-8 > 4 MiB bytes (< 4M chars) without Content-Length is rejected
    string hugeCjk = new('あ', 1_500_000); // 1.5M chars, 4.5M UTF-8 bytes
    byte[] hugeBytes = Encoding.UTF8.GetBytes("{\"choices\":[{\"message\":{\"content\":\"" + hugeCjk + "\"}}]}");
    var l2Handler = new RecordingHttpHandler
    {
        Responder = _ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StreamContent(new MemoryStream(hugeBytes))
        }
    };
    using (var l2Client = new LlmProtocolClient(l2Handler, transientRetryDelay: TimeSpan.Zero))
    {
        var l2Res = await l2Client.TestConnectionAsync(
            new LlmProviderProfile { BaseUrl = "https://api.openai.com/v1", Model = "m1" }, "k", CancellationToken.None);
        check(!l2Res.Success && l2Res.ErrorCode == LlmErrorCode.ResponseTooLarge,
            "Chunked multibyte UTF-8 response exceeding 4 MiB bytes rejects with ResponseTooLarge");
    }

    // L3: Every non-None LlmErrorCode has a resource key & TranslateManuallyAsync populates LastManualErrorResourceKey
    bool allCodesMapped = Enum.GetValues<LlmErrorCode>()
        .Where(c => c != LlmErrorCode.None)
        .All(c => !string.IsNullOrWhiteSpace(LlmErrorClassifier.GetErrorCodeResourceKey(c)));
    await m14Svc.SaveAsync(new LlmSettingsFile
    {
        FeatureEnabled = true,
        ActiveProfileId = "default",
        Profiles = [new LlmProviderProfile { Id = "default", BaseUrl = "https://api.openai.com/v1", Model = "" }]
    });
    _ = await m14Svc.TranslateManuallyAsync(new Music { Id = 6, Title = "NoModel" }, new LyricsDocument(new("[00:01.000]Hello\n", LyricsFormat.Lrc), null));
    check(allCodesMapped && m14Svc.LastManualErrorResourceKey == "LlmErrModelRequired",
        "All LlmErrorCode values map to resource keys and manual errors populate resource key");

    // H6, H7, M1, M2, M3, M9 Coordinator behavior tests
    string coordDir = Path.Combine(dir, "coord");
    string coordTracks = Path.Combine(coordDir, "tracks");
    Directory.CreateDirectory(coordTracks);
    await File.WriteAllTextAsync(Path.Combine(coordTracks, "A.lrc"), "[00:01.000]English line one\n");
    await File.WriteAllTextAsync(Path.Combine(coordTracks, "A_Translated.lrc"), "[00:01.000]你好旧译文\n");
    await File.WriteAllTextAsync(Path.Combine(coordTracks, "B.lrc"), "[00:01.000]English line two\n");
    await File.WriteAllTextAsync(Path.Combine(coordTracks, "C.lrc"), "[00:01.000]English line three\n");
    await File.WriteAllTextAsync(Path.Combine(coordTracks, "D.lrc"), "[00:01.000]English line four\n");

    string coordDbPath = Path.Combine(coordDir, "lib.db");
    var cDb = new SQLiteAsyncConnection(coordDbPath);
    await cDb.ExecuteAsync("CREATE TABLE Music(Id INTEGER PRIMARY KEY)");
    await cDb.ExecuteAsync("INSERT INTO Music(Id) VALUES(1),(2),(3),(4),(5),(6)");
    await cDb.CreateTableAsync<MusicLyrics>();
    var cDbService = new MusicDatabaseService(cDb, parser);
    await cDbService.Lyrics.InitializeAsync();
    var tA = new Music { Id = 1, Title = "A", Path = Path.Combine(coordTracks, "A.mp3"), Duration = TimeSpan.FromMinutes(3) };
    var tB = new Music { Id = 2, Title = "B", Path = Path.Combine(coordTracks, "B.mp3"), Duration = TimeSpan.FromMinutes(3) };
    var tC = new Music { Id = 3, Title = "C", Path = Path.Combine(coordTracks, "C.mp3"), Duration = TimeSpan.FromMinutes(3) };
    var tD = new Music { Id = 4, Title = "D", Path = Path.Combine(coordTracks, "D.mp3"), Duration = TimeSpan.FromMinutes(3) };

    var cLifecycle = new AppLifecycle();
    var cState = new AppState(cLifecycle);
    var cScheduler = new VirtualUiScheduler();
    App.MainWindow = new TestWindow(new Microsoft.UI.Dispatching.DispatcherQueue(cScheduler));
    cState.DesktopLyrics.IsMainWindowShown = true;
    cState.DesktopLyrics.IsMainWindowMinimized = false;
    cState.DesktopLyrics.IsPlayingDetailVisible = true;
    cState.DesktopLyrics.IsEnabled = false;
    cState.Preferences.IsLyricsTranslationEnabled = true;
    cState.Playback.IsPlaying = true;

    var cTasks = new ApplicationTasks(cLifecycle);
    var cHandler = new RecordingHttpHandler();
    using var cClient = new LlmProtocolClient(cHandler, transientRetryDelay: TimeSpan.Zero);
    using var cLlm = new LlmTranslationService(
        NullLogger<LlmTranslationService>.Instance,
        parser,
        new LlmTranslationCache(() => Path.Combine(coordDir, "cache")),
        cClient,
        new MemoryCredentialStore(),
        () => Path.Combine(coordDir, "Llm.json"),
        () => cScheduler.Now);
    await cLlm.SaveAsync(new LlmSettingsFile
    {
        FeatureEnabled = true,
        ActiveProfileId = "default",
        Profiles =
        [
            new LlmProviderProfile
            {
                Id = "default",
                BaseUrl = "https://gateway.example/v1",
                Model = "gpt-4o-mini",
                TargetLanguage = "简体中文",
                Enabled = true,
                DwellSeconds = 3,
                SaveTranslationFile = true
            }
        ]
    });

    var cRefresh = new LyricsRefreshService(cDbService, parser, new LyricsOnlineSearch(), new WebDavLibraryService(), cLlm, new LyricsRomanizer(), NullLogger<LyricsRefreshService>.Instance);
    var cCoord = new AutoLyricsTranslationCoordinator(cState, cLlm, cRefresh, parser, cTasks, NullLogger<AutoLyricsTranslationCoordinator>.Instance, cScheduler, () => cScheduler.Now);
    var cLoader = new LyricsLoader(cState, cRefresh, cTasks, NullLogger<LyricsLoader>.Instance, cCoord);
    cScheduler.Post(() => cCoord.Start(cScheduler));
    await cScheduler.PumpAsync();

    async Task LoadCoordTrackAsync(Music track)
    {
        cScheduler.Post(() =>
        {
            cState.Playback.CurrentPlayingMusic = track;
            cLoader.ShowTransitionTrack(track);
        });
        await cScheduler.WaitUntilAsync(() => cState.Presentation.UILyrics.Count > 0);
        await cScheduler.PumpAsync();
    }

    // M3: Minimized window closes auto-translate visibility gate (0 HTTP calls)
    cState.DesktopLyrics.IsMainWindowMinimized = true;
    await LoadCoordTrackAsync(tB);
    await cScheduler.AdvanceAsync(TimeSpan.FromSeconds(4.0));
    check(cHandler.Calls == 0, "Minimized main window with desktop lyrics off makes 0 LLM HTTP calls");

    cHandler.Responder = _ => JsonResponse(HttpStatusCode.OK, """{"choices":[{"finish_reason":"stop","message":{"content":"1|译文B"}}]}""");
    cState.DesktopLyrics.IsMainWindowMinimized = false;
    await cScheduler.PumpAsync();
    await cScheduler.AdvanceAsync(TimeSpan.FromSeconds(3.1));
    await cScheduler.WaitUntilAsync(() => cHandler.Calls == 1 && File.Exists(Path.Combine(coordTracks, "B_Translated.lrc")));
    check(cHandler.Calls == 1, "Restoring window reopens visibility gate and completes translation");

    // H7: Existing/newly-created user _Translated.lrc during in-flight translation is preserved
    var cStartedTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var cReleaseTcs = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
    cHandler.AsyncResponder = async (_, ct) =>
    {
        cStartedTcs.TrySetResult();
        using var reg = ct.Register(() => cReleaseTcs.TrySetCanceled(ct));
        return await cReleaseTcs.Task;
    };
    await LoadCoordTrackAsync(tC);
    await cScheduler.AdvanceAsync(TimeSpan.FromSeconds(3.1));
    await cStartedTcs.Task.WaitAsync(TimeSpan.FromSeconds(2));
    string cSidecar = Path.Combine(coordTracks, "C_Translated.lrc");
    await File.WriteAllTextAsync(cSidecar, "[00:01.000]User edited translation\n");
    cReleaseTcs.TrySetResult(JsonResponse(HttpStatusCode.OK, """{"choices":[{"finish_reason":"stop","message":{"content":"1|Automatic overwrite"}}]}"""));
    await cScheduler.WaitUntilAsync(() => cState.Presentation.UILyrics.Count > 0 && cState.Presentation.UILyrics[0].TransLateText == "Automatic overwrite");
    await Task.Delay(50);
    check(File.ReadAllText(cSidecar).Contains("User edited translation"),
        "Auto translation does not overwrite newly created user _Translated.lrc");

    // H6: Disabling Enabled=false after >=1.5s cancels request immediately instead of entering grace
    var h6Started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    CancellationToken h6Token = default;
    cHandler.AsyncResponder = async (_, ct) =>
    {
        h6Token = ct;
        h6Started.TrySetResult();
        await Task.Delay(Timeout.Infinite, ct);
        return JsonResponse(HttpStatusCode.OK, "{}");
    };
    await LoadCoordTrackAsync(tD);
    await cScheduler.AdvanceAsync(TimeSpan.FromSeconds(3.1));
    await h6Started.Task.WaitAsync(TimeSpan.FromSeconds(2));
    await cScheduler.AdvanceAsync(TimeSpan.FromSeconds(2.0)); // >= 1.5s
    var disabledSettings = await cLlm.GetSettingsAsync();
    disabledSettings.Profiles[0].Enabled = false;
    await cLlm.SaveAsync(disabledSettings);
    await cScheduler.PumpAsync();
    check(h6Token.IsCancellationRequested,
        "Disabling auto-translation immediately cancels >=1.5s active request instead of grace continuation");

    // M9: Track with cached translation overlay clears it when switching TargetLanguage to same language
    var enabledSettings = await cLlm.GetSettingsAsync();
    enabledSettings.Profiles[0].Enabled = true;
    enabledSettings.Profiles[0].TargetLanguage = "简体中文";
    enabledSettings.Profiles[0].SaveTranslationFile = false;
    await cLlm.SaveAsync(enabledSettings);
    cLlm.SaveCacheEntry(LyricsTranslationPipeline.ComputeOriginalHash(parser.Parse(new LyricsDocument(new("[00:01.000]English lyric line\n", LyricsFormat.Lrc), null), 180_000, CancellationToken.None)), "简体中文", "gpt-4o-mini", "[00:01.000]英文歌词");
    await File.WriteAllTextAsync(Path.Combine(coordTracks, "A.lrc"), "[00:01.000]English lyric line\n");
    File.Delete(Path.Combine(coordTracks, "A_Translated.lrc"));
    int callsBeforeM9 = cHandler.Calls;
    await LoadCoordTrackAsync(tA);
    await cScheduler.WaitUntilAsync(() => cState.Presentation.UILyrics.Count > 0 && cState.Presentation.UILyrics[0].TransLateText == "英文歌词");
    enabledSettings.Profiles[0].TargetLanguage = "English";
    await cLlm.SaveAsync(enabledSettings);
    await cScheduler.WaitUntilAsync(() => cState.Presentation.UILyrics.Count > 0 && string.IsNullOrEmpty(cState.Presentation.UILyrics[0].TransLateText));
    check(string.IsNullOrEmpty(cState.Presentation.UILyrics[0].TransLateText) && cHandler.Calls == callsBeforeM9,
        "Switching TargetLanguage to English clears stale cached translation overlay cleanly");

    // M1: Cancelled <1.5s unwinding job is NOT promoted on fast pause/resume; launches replacement
    enabledSettings.Profiles[0].TargetLanguage = "简体中文";
    await cLlm.SaveAsync(enabledSettings);
    await File.WriteAllTextAsync(Path.Combine(coordTracks, "E_m1.lrc"), "[00:01.000]English unwind check\n");
    var tE = new Music { Id = 5, Title = "E", Path = Path.Combine(coordTracks, "E_m1.mp3"), Duration = TimeSpan.FromMinutes(3) };
    var m1Started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var m1Gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    int m1Calls = 0;
    cHandler.AsyncResponder = async (_, ct) =>
    {
        int n = Interlocked.Increment(ref m1Calls);
        if (n == 1)
        {
            m1Started.TrySetResult();
            await m1Gate.Task;
            ct.ThrowIfCancellationRequested();
        }
        return JsonResponse(HttpStatusCode.OK, """{"choices":[{"finish_reason":"stop","message":{"content":"1|恢复译文E"}}]}""");
    };
    await LoadCoordTrackAsync(tE);
    await cScheduler.AdvanceAsync(TimeSpan.FromSeconds(3.1));
    await m1Started.Task.WaitAsync(TimeSpan.FromSeconds(2));
    await cScheduler.AdvanceAsync(TimeSpan.FromSeconds(0.5)); // < 1.5s quick cancel window
    cState.Playback.IsPlaying = false;
    await cScheduler.PumpAsync();
    cState.Playback.IsPlaying = true; // resume BEFORE m1Gate releases
    await cScheduler.PumpAsync();
    m1Gate.TrySetResult();
    await cScheduler.AdvanceAsync(TimeSpan.FromSeconds(3.1));
    await cScheduler.WaitUntilAsync(() => m1Calls >= 2 && cState.Presentation.UILyrics.Count > 0 && cState.Presentation.UILyrics[0].TransLateText == "恢复译文E");
    check(m1Calls == 2, "Paused-and-resumed quick-cancelled job schedules fresh replacement instead of reusing cancelled job");

    // M2: Promoting grace job and demoting again starts fresh grace epoch (cannot be killed at old timer remainder)
    await File.WriteAllTextAsync(Path.Combine(coordTracks, "F_m2.lrc"), "[00:01.000]English grace epoch check\n");
    var tF = new Music { Id = 6, Title = "F", Path = Path.Combine(coordTracks, "F_m2.mp3"), Duration = TimeSpan.FromMinutes(3) };
    var m2Started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    CancellationToken m2Token = default;
    cHandler.AsyncResponder = async (_, ct) =>
    {
        m2Token = ct;
        m2Started.TrySetResult();
        await Task.Delay(Timeout.Infinite, ct);
        return JsonResponse(HttpStatusCode.OK, "{}");
    };
    await LoadCoordTrackAsync(tF);
    await cScheduler.AdvanceAsync(TimeSpan.FromSeconds(3.1));
    await m2Started.Task.WaitAsync(TimeSpan.FromSeconds(2));
    await cScheduler.AdvanceAsync(TimeSpan.FromSeconds(2.0)); // >= 1.5s
    await LoadCoordTrackAsync(tB); // B already cached, F enters grace epoch 1
    await cScheduler.AdvanceAsync(TimeSpan.FromSeconds(4.5)); // 4.5s into grace epoch 1
    await LoadCoordTrackAsync(tF); // promote back to foreground
    await cScheduler.AdvanceAsync(TimeSpan.FromSeconds(0.1));
    await LoadCoordTrackAsync(tB); // demote again -> fresh grace epoch with new 5s budget
    await cScheduler.AdvanceAsync(TimeSpan.FromSeconds(2.0)); // would be 6.6s since first demotion, only 2s into second
    check(!m2Token.IsCancellationRequested, "Promoted and re-demoted job receives fresh grace window without premature cancellation");
    await cScheduler.AdvanceAsync(TimeSpan.FromSeconds(3.5)); // >5s in grace epoch 2
    check(m2Token.IsCancellationRequested, "New grace epoch cancels cleanly after full 5s timeout");

    cLifecycle.TryBeginExit(out _);
    cLoader.Dispose();
    Task cStop = cCoord.StopAsync();
    while (!cStop.IsCompleted)
    {
        await cScheduler.PumpAsync();
        if (!cStop.IsCompleted) await Task.Delay(5);
    }
    await cStop;
    await cTasks.DrainAsync();
    await cDb.CloseAsync();
}

static List<int> ExtractPromptNumbers(string userMsg)
{
    var nums = new List<int>();
    bool inLines = false;
    foreach (string line in userMsg.Split('\n'))
    {
        if (!inLines)
        {
            if (line.Trim() == "Lines:") inLines = true;
            continue;
        }
        int bar = line.IndexOf('|');
        if (bar > 0 && int.TryParse(line[..bar], NumberStyles.None, CultureInfo.InvariantCulture, out int num))
            nums.Add(num);
    }
    return nums;
}

static PreparedLyricTranslation PrepareEnglishLines(LyricsParser parser, int count)
{
    var sb = new StringBuilder(count * 32);
    for (int i = 0; i < count; i++)
        sb.Append(CultureInfo.InvariantCulture, $"[{i / 60:00}:{i % 60:00}.000]English lyric line {i + 1}\n");
    return LyricsTranslationPipeline.Prepare(
        parser,
        new LyricsDocument(new(sb.ToString(), LyricsFormat.Lrc), null),
        (count + 10) * 1000d,
        "简体中文",
        skipSameLanguage: false,
        CancellationToken.None)!;
}

static async Task RunOptionASpeedChecksAsync(string root, Action<bool, string> check)
{
    var parser = new LyricsParser();
    var cloudProfile = new LlmProviderProfile
    {
        Protocol = LlmApiProtocol.OpenAi,
        BaseUrl = "https://api.openai.com/v1",
        Model = "gpt-4o-mini",
        TargetLanguage = "简体中文",
        ThinkingLevel = "off"
    };

    // 1. Balanced parallel chunking: 130 lines -> 3 chunks (44 + 43 + 43), concurrency 2..3
    var prep130 = PrepareEnglishLines(parser, 130);
    var chunkSizes = new ConcurrentBag<int>();
    int inFlight = 0;
    int peakConcurrent = 0;
    var parallelGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    int entered = 0;
    var parallelHandler = new RecordingHttpHandler
    {
        AsyncResponder = async (req, ct) =>
        {
            int cur = Interlocked.Increment(ref inFlight);
            while (true)
            {
                int prev = Volatile.Read(ref peakConcurrent);
                if (cur <= prev || Interlocked.CompareExchange(ref peakConcurrent, cur, prev) == prev)
                    break;
            }
            if (Interlocked.Increment(ref entered) >= 2)
                parallelGate.TrySetResult();
            try
            {
                await parallelGate.Task.WaitAsync(TimeSpan.FromSeconds(2), ct);
                using var json = JsonDocument.Parse(req.Body);
                string userMsg = json.RootElement.GetProperty("messages")[1].GetProperty("content").GetString()!;
                var nums = ExtractPromptNumbers(userMsg);
                chunkSizes.Add(nums.Count);
                var sb = new StringBuilder();
                foreach (int n in nums) sb.Append(n).Append("|并行译文").Append(n).Append('\n');
                string escaped = JsonEncodedText.Encode(sb.ToString()).Value;
                return JsonResponse(HttpStatusCode.OK, $"{{\"choices\":[{{\"finish_reason\":\"stop\",\"message\":{{\"content\":\"{escaped}\"}}}}]}}");
            }
            finally
            {
                Interlocked.Decrement(ref inFlight);
            }
        }
    };
    using (var parallelClient = new LlmProtocolClient(parallelHandler, TimeSpan.Zero))
    {
        string out130 = await LyricsTranslationPipeline.TranslatePreparedAsync(
            parallelClient, cloudProfile, "k", new Music { Title = "Parallel130" }, prep130, CancellationToken.None);
        var sortedSizes = chunkSizes.OrderByDescending(x => x).ToArray();
        var parsed130 = parser.Parse(new LyricsDocument(prep130.ParsedLines[0].Text is not null ? new(string.Join('\n', Enumerable.Range(0, 130).Select(i => $"[{i / 60:00}:{i % 60:00}.000]English lyric line {i + 1}")), LyricsFormat.Lrc) : new("", LyricsFormat.Lrc), out130), 150_000);
        check(sortedSizes.SequenceEqual([44, 43, 43]) && peakConcurrent is >= 2 and <= 3 && parsed130.Length == 130 && parsed130.All(l => l.Translation.StartsWith("并行译文")),
            "130 unique lines split into balanced 44+43+43 chunks and run with bounded concurrency 2..3");
    }

    // 2. 429 during parallel batch falls back to serial only for unfinished chunks
    var prep120 = PrepareEnglishLines(parser, 120);
    int c1Calls = 0, c2Calls = 0, c3Calls = 0;
    var c1Done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var fallbackHandler = new RecordingHttpHandler
    {
        AsyncResponder = async (req, ct) =>
        {
            using var json = JsonDocument.Parse(req.Body);
            string userMsg = json.RootElement.GetProperty("messages")[1].GetProperty("content").GetString()!;
            var nums = ExtractPromptNumbers(userMsg);
            int first = nums[0];
            if (first == 1)
            {
                Interlocked.Increment(ref c1Calls);
                var sb = new StringBuilder();
                foreach (int n in nums) sb.Append(n).Append("|完成").Append(n).Append('\n');
                string escaped = JsonEncodedText.Encode(sb.ToString()).Value;
                c1Done.TrySetResult();
                return JsonResponse(HttpStatusCode.OK, $"{{\"choices\":[{{\"finish_reason\":\"stop\",\"message\":{{\"content\":\"{escaped}\"}}}}]}}");
            }
            if (first == 41)
            {
                if (Interlocked.Increment(ref c2Calls) == 1)
                {
                    await c1Done.Task.WaitAsync(TimeSpan.FromSeconds(2), ct);
                    await Task.Delay(30, ct);
                    return JsonResponse(HttpStatusCode.TooManyRequests, """{"error":{"message":"rate limit"}}""");
                }
            }
            else if (first == 81)
            {
                if (Interlocked.Increment(ref c3Calls) == 1)
                {
                    await c1Done.Task.WaitAsync(TimeSpan.FromSeconds(2), ct);
                    await Task.Delay(30, ct);
                    return JsonResponse(HttpStatusCode.TooManyRequests, """{"error":{"message":"rate limit"}}""");
                }
            }
            var outSb = new StringBuilder();
            foreach (int n in nums) outSb.Append(n).Append("|完成").Append(n).Append('\n');
            string okEscaped = JsonEncodedText.Encode(outSb.ToString()).Value;
            return JsonResponse(HttpStatusCode.OK, $"{{\"choices\":[{{\"finish_reason\":\"stop\",\"message\":{{\"content\":\"{okEscaped}\"}}}}]}}");
        }
    };
    using (var fallbackClient = new LlmProtocolClient(fallbackHandler, TimeSpan.Zero))
    {
        string out120 = await LyricsTranslationPipeline.TranslatePreparedAsync(
            fallbackClient, cloudProfile, "k", new Music { Title = "Fallback429" }, prep120, CancellationToken.None);
        int lineCount = out120.Split('\n', StringSplitOptions.RemoveEmptyEntries).Length;
        check(lineCount == 120 && c1Calls == 1 && c2Calls == 2 && c3Calls == 2,
            "Short 429 during parallel batch falls back serially without re-translating finished chunk 1");
    }

    // 3. 429 with long Retry-After (>2s) does NOT retry serially
    int longRetryCalls = 0;
    var longRetryHandler = new RecordingHttpHandler
    {
        Responder = _ =>
        {
            Interlocked.Increment(ref longRetryCalls);
            var msg = JsonResponse(HttpStatusCode.TooManyRequests, """{"error":{"message":"slow down"}}""");
            msg.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.FromSeconds(5));
            return msg;
        }
    };
    using (var longRetryClient = new LlmProtocolClient(longRetryHandler, TimeSpan.Zero))
    {
        bool stayedRateLimited = false;
        try
        {
            await LyricsTranslationPipeline.TranslatePreparedAsync(
                longRetryClient, cloudProfile, "k", new Music { Title = "LongRetryAfter" }, prep120, CancellationToken.None);
        }
        catch (LlmTranslationException ex) when (ex.Kind == LlmFailureKind.RateLimited && ex.RetryAfter == TimeSpan.FromSeconds(5))
        {
            stayedRateLimited = true;
        }
        check(stayedRateLimited && longRetryCalls <= 3,
            "429 with Retry-After > 2s propagates immediately without serial retry");
    }

    // 4. Fatal error cancels sibling parallel chunks
    var siblingCancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var fatalStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var fatalHandler = new RecordingHttpHandler
    {
        AsyncResponder = async (req, ct) =>
        {
            using var json = JsonDocument.Parse(req.Body);
            int first = ExtractPromptNumbers(json.RootElement.GetProperty("messages")[1].GetProperty("content").GetString()!)[0];
            if (first == 1)
            {
                await fatalStarted.Task.WaitAsync(TimeSpan.FromSeconds(2), ct);
                return JsonResponse(HttpStatusCode.Unauthorized, """{"error":{"message":"bad key"}}""");
            }
            fatalStarted.TrySetResult();
            try
            {
                await Task.Delay(Timeout.Infinite, ct);
                return JsonResponse(HttpStatusCode.OK, "{}");
            }
            catch (OperationCanceledException)
            {
                siblingCancelled.TrySetResult();
                throw;
            }
        }
    };
    using (var fatalClient = new LlmProtocolClient(fatalHandler, TimeSpan.Zero))
    {
        bool authFailed = false;
        try
        {
            await LyricsTranslationPipeline.TranslatePreparedAsync(
                fatalClient, cloudProfile, "k", new Music { Title = "FatalParallel" }, prep120, CancellationToken.None);
        }
        catch (LlmTranslationException ex) when (ex.Kind == LlmFailureKind.AuthOrAccountFatal)
        {
            authFailed = true;
        }
        check(authFailed && siblingCancelled.Task.IsCompletedSuccessfully,
            "Fatal 401 in parallel batch cancels sibling in-flight chunks immediately");
    }

    // 5. 90-line bisection recovery down to <=23 lines (MaxBisectionDepth=3)
    var prep90 = PrepareEnglishLines(parser, 90);
    int bisectCalls = 0;
    var bisectHandler = new RecordingHttpHandler
    {
        Responder = req =>
        {
            bisectCalls++;
            using var json = JsonDocument.Parse(req.Body);
            var nums = ExtractPromptNumbers(json.RootElement.GetProperty("messages")[1].GetProperty("content").GetString()!);
            if (nums.Count > 23)
                return JsonResponse(HttpStatusCode.OK, """{"choices":[{"finish_reason":"length","message":{"content":""}}]}""");
            var sb = new StringBuilder();
            foreach (int n in nums) sb.Append(n).Append("|二分").Append(n).Append('\n');
            string escaped = JsonEncodedText.Encode(sb.ToString()).Value;
            return JsonResponse(HttpStatusCode.OK, $"{{\"choices\":[{{\"finish_reason\":\"stop\",\"message\":{{\"content\":\"{escaped}\"}}}}]}}");
        }
    };
    using (var bisectClient = new LlmProtocolClient(bisectHandler, TimeSpan.Zero))
    {
        string out90 = await LyricsTranslationPipeline.TranslatePreparedAsync(
            bisectClient, cloudProfile, "k", new Music { Title = "Bisect90" }, prep90, CancellationToken.None);
        int count90 = out90.Split('\n', StringSplitOptions.RemoveEmptyEntries).Length;
        check(count90 == 90 && bisectCalls == 7,
            "90-line single request bisects down to <=23 lines and recovers all 90 lines");
    }

    // 6. Explicit disable-thinking parameters & HTTP 400 downgrade cache
    int vllmKwargsAttempts = 0;
    var thinkingHandler = new RecordingHttpHandler();
    using var thinkingClient = new LlmProtocolClient(thinkingHandler, TimeSpan.Zero);

    thinkingHandler.Responder = req =>
    {
        vllmKwargsAttempts++;
        if (vllmKwargsAttempts == 1)
        {
            check(req.Body.Contains("\"chat_template_kwargs\":{\"enable_thinking\":false}"),
                "Local vLLM with ThinkingLevel=off sends chat_template_kwargs.enable_thinking=false");
            return JsonResponse(HttpStatusCode.BadRequest, """{"error":{"message":"extra_forbidden: chat_template_kwargs is not permitted"}}""");
        }
        check(!req.Body.Contains("chat_template_kwargs"),
            "HTTP 400 on chat_template_kwargs strips reasoning parameter on retry");
        return JsonResponse(HttpStatusCode.OK, """{"choices":[{"finish_reason":"stop","message":{"content":"1|本地译文"}}]}""");
    };
    var localVllmProfile = new LlmProviderProfile { Protocol = LlmApiProtocol.OpenAi, BaseUrl = "http://127.0.0.1:8000/v1", Model = "qwen3-8b", ThinkingLevel = "off" };
    var vllmRes1 = await thinkingClient.CompleteAsync(localVllmProfile, null, "sys", "1|Hi", CancellationToken.None);
    int afterFirst = vllmKwargsAttempts;
    var vllmRes2 = await thinkingClient.CompleteAsync(localVllmProfile, null, "sys", "1|Bye", CancellationToken.None);
    check(vllmRes1.Text == "1|本地译文" && vllmRes2.Text == "1|本地译文" && afterFirst == 2 && vllmKwargsAttempts == 3,
        "Local vLLM caches StripReasoning downgrade after chat_template_kwargs 400");

    // LAN IPv4 vLLM sends chat_template_kwargs
    thinkingHandler.Responder = req =>
    {
        check(req.Body.Contains("\"chat_template_kwargs\":{\"enable_thinking\":false}"),
            "Private LAN IPv4 vLLM with ThinkingLevel=off sends chat_template_kwargs.enable_thinking=false");
        return JsonResponse(HttpStatusCode.OK, """{"choices":[{"finish_reason":"stop","message":{"content":"OK"}}]}""");
    };
    _ = await thinkingClient.CompleteAsync(new LlmProviderProfile
    {
        Protocol = LlmApiProtocol.OpenAi,
        BaseUrl = "http://192.168.1.50:8000/v1",
        Model = "qwen3-lan",
        AllowInsecureHttp = true,
        ThinkingLevel = "off"
    }, null, "sys", "1|Hi", CancellationToken.None);

    // Non-private domain does NOT send chat_template_kwargs
    thinkingHandler.Responder = req =>
    {
        check(!req.Body.Contains("chat_template_kwargs") && !req.Body.Contains("reasoning_effort"),
            "Cloud OpenAI gpt-4o-mini with ThinkingLevel=off omits chat_template_kwargs and reasoning_effort");
        return JsonResponse(HttpStatusCode.OK, """{"choices":[{"finish_reason":"stop","message":{"content":"OK"}}]}""");
    };
    _ = await thinkingClient.CompleteAsync(cloudProfile, "k", "sys", "1|Hi", CancellationToken.None);

    thinkingHandler.Responder = req =>
    {
        check(!req.Body.Contains("chat_template_kwargs"),
            "Remote HTTPS domain vLLM omits chat_template_kwargs");
        return JsonResponse(HttpStatusCode.OK, """{"choices":[{"finish_reason":"stop","message":{"content":"OK"}}]}""");
    };
    _ = await thinkingClient.CompleteAsync(new LlmProviderProfile
    {
        Protocol = LlmApiProtocol.OpenAi,
        BaseUrl = "https://vllm.example.com/v1",
        Model = "qwen3-remote",
        ThinkingLevel = "off"
    }, "k", "sys", "1|Hi", CancellationToken.None);

    // gpt-5-mini sends reasoning_effort=minimal (Chat + Azure) and reasoning.effort=minimal (Responses)
    thinkingHandler.Responder = req =>
    {
        check(req.Body.Contains("\"reasoning_effort\":\"minimal\"") && !req.Body.Contains("chat_template_kwargs"),
            "Cloud OpenAI gpt-5-mini Chat with ThinkingLevel=off sends reasoning_effort=minimal");
        return JsonResponse(HttpStatusCode.OK, """{"choices":[{"finish_reason":"stop","message":{"content":"OK"}}]}""");
    };
    _ = await thinkingClient.CompleteAsync(new LlmProviderProfile
    {
        Protocol = LlmApiProtocol.OpenAi,
        BaseUrl = "https://api.openai.com/v1",
        Model = "openai/gpt-5-mini",
        ThinkingLevel = "off"
    }, "k", "sys", "1|Hi", CancellationToken.None);

    thinkingHandler.Responder = req =>
    {
        check(req.Body.Contains("\"reasoning\":{\"effort\":\"minimal\"}"),
            "OpenAI Responses gpt-5-mini with ThinkingLevel=off sends reasoning.effort=minimal");
        return JsonResponse(HttpStatusCode.OK, """{"status":"completed","output_text":"OK"}""");
    };
    _ = await thinkingClient.CompleteAsync(new LlmProviderProfile
    {
        Protocol = LlmApiProtocol.OpenAiResponses,
        BaseUrl = "https://api.openai.com/v1",
        Model = "gpt-5-mini",
        ThinkingLevel = "off"
    }, "k", "sys", "1|Hi", CancellationToken.None);

    thinkingHandler.Responder = req =>
    {
        check(req.Body.Contains("\"reasoning_effort\":\"minimal\"") && !req.Body.Contains("chat_template_kwargs"),
            "Azure OpenAI gpt-5-mini with ThinkingLevel=off sends reasoning_effort=minimal");
        return JsonResponse(HttpStatusCode.OK, """{"choices":[{"finish_reason":"stop","message":{"content":"OK"}}]}""");
    };
    _ = await thinkingClient.CompleteAsync(new LlmProviderProfile
    {
        Protocol = LlmApiProtocol.AzureOpenAi,
        BaseUrl = "https://myres.openai.azure.com",
        Model = "gpt-5-mini",
        ThinkingLevel = "off"
    }, "k", "sys", "1|Hi", CancellationToken.None);
}

static async Task RunThinkingAndFeatureToggleChecksAsync(string root, Action<bool, string> check)
{
    var parser = new LyricsParser();
    string dir = Path.Combine(root, "thinking-feature");
    Directory.CreateDirectory(dir);

    // 1. V2 -> V3 migration
    string v2OnPath = Path.Combine(dir, "v2-on.json");
    await File.WriteAllTextAsync(v2OnPath,
        """{"SchemaVersion":2,"ActiveProfileId":"a","Profiles":[{"Id":"a","BaseUrl":"https://gateway.example/v1","Model":"gpt-4o-mini","Enabled":true}]}""");
    using (var v2OnSvc = new LlmTranslationService(
        NullLogger<LlmTranslationService>.Instance,
        parser,
        new LlmTranslationCache(() => Path.Combine(dir, "c1")),
        new LlmProtocolClient(new RecordingHttpHandler(), TimeSpan.Zero),
        new MemoryCredentialStore(),
        () => v2OnPath))
    {
        var loaded = await v2OnSvc.GetSettingsAsync();
        check(loaded.SchemaVersion == 3 && loaded.FeatureEnabled && v2OnSvc.IsFeatureReady,
            "V2->V3 migration enables FeatureEnabled when active profile had Enabled=true");
    }

    string v2OffPath = Path.Combine(dir, "v2-off.json");
    await File.WriteAllTextAsync(v2OffPath,
        """{"SchemaVersion":2,"ActiveProfileId":"a","Profiles":[{"Id":"a","BaseUrl":"https://api.openai.com/v1","Model":"gpt-4o-mini","Enabled":false},{"Id":"b","BaseUrl":"https://api.openai.com/v1","Model":"gpt-4o","Enabled":true}]}""");
    using (var v2OffSvc = new LlmTranslationService(
        NullLogger<LlmTranslationService>.Instance,
        parser,
        new LlmTranslationCache(() => Path.Combine(dir, "c2")),
        new LlmProtocolClient(new RecordingHttpHandler(), TimeSpan.Zero),
        new MemoryCredentialStore(),
        () => v2OffPath))
    {
        var loaded = await v2OffSvc.GetSettingsAsync();
        check(loaded.SchemaVersion == 3 && !loaded.FeatureEnabled && !v2OffSvc.IsFeatureReady,
            "V2->V3 migration keeps FeatureEnabled=false when active profile had Enabled=false");
    }

    // 2. Two-tier toggle gating (FeatureEnabled vs profile.Enabled)
    var gateHandler = new RecordingHttpHandler
    {
        Responder = _ => JsonResponse(HttpStatusCode.OK, """{"choices":[{"finish_reason":"stop","message":{"content":"1|你好"}}]}""")
    };
    using var gateClient = new LlmProtocolClient(gateHandler, TimeSpan.Zero);
    var gateCache = new LlmTranslationCache(() => Path.Combine(dir, "gate-cache"));
    string gateSettingsPath = Path.Combine(dir, "gate.json");
    using var gateSvc = new LlmTranslationService(
        NullLogger<LlmTranslationService>.Instance,
        parser,
        gateCache,
        gateClient,
        new MemoryCredentialStore(),
        () => gateSettingsPath);

    var gateSettings = new LlmSettingsFile
    {
        FeatureEnabled = false,
        ActiveProfileId = "p",
        Profiles =
        [
            new LlmProviderProfile
            {
                Id = "p",
                Protocol = LlmApiProtocol.OpenAi,
                BaseUrl = "https://gateway.example/v1",
                Model = "gpt-4o-mini",
                TargetLanguage = "简体中文",
                Enabled = true
            }
        ]
    };
    await gateSvc.SaveAsync(gateSettings);
    var gateDoc = new LyricsDocument(new("[00:01.000]Hello gate\n", LyricsFormat.Lrc), null);
    int callsBeforeOff = gateHandler.Calls;
    string? autoOff = await gateSvc.TranslateAsync(new Music { Id = 1, Title = "G1" }, gateDoc);
    string? manualOff = await gateSvc.TranslateManuallyAsync(new Music { Id = 1, Title = "G1" }, gateDoc);
    check(!gateSvc.IsFeatureReady
        && autoOff is null
        && manualOff is null
        && gateSvc.LastManualErrorResourceKey == "LlmErrFeatureDisabled"
        && gateHandler.Calls == callsBeforeOff,
        "FeatureEnabled=false blocks auto and manual translation with LlmErrFeatureDisabled and 0 HTTP calls");

    gateSettings.FeatureEnabled = true;
    gateSettings.Profiles[0].Enabled = false;
    await gateSvc.SaveAsync(gateSettings);
    string? autoManualOnly = await gateSvc.TranslateAsync(new Music { Id = 2, Title = "G2" }, gateDoc);
    string? manualOnlyOk = await gateSvc.TranslateManuallyAsync(new Music { Id = 2, Title = "G2" }, gateDoc);
    check(gateSvc.IsFeatureReady
        && autoManualOnly is null
        && manualOnlyOk == "[00:01.000]你好\n"
        && gateHandler.Calls == callsBeforeOff + 1,
        "FeatureEnabled=true with profile.Enabled=false allows manual translation while blocking auto");

    // Verify SetFeatureEnabledQuickAsync(false) cancels active coordinator job immediately
    var cScheduler = new VirtualUiScheduler();
    string cDbPath = Path.Combine(dir, "feature-cancel.db");
    var cDb = new SQLiteAsyncConnection(cDbPath);
    await cDb.ExecuteAsync("CREATE TABLE Music(Id INTEGER PRIMARY KEY)");
    await cDb.ExecuteAsync("INSERT INTO Music(Id) VALUES(1)");
    var cDbSvc = new MusicDatabaseService(cDb, parser);
    await cDbSvc.Lyrics.InitializeAsync();
    var cLifecycle = new AppLifecycle();
    var cState = new AppState(cLifecycle);
    cState.Playback.IsPlaying = true;
    cState.DesktopLyrics.IsMainWindowShown = true;
    cState.DesktopLyrics.IsMainWindowMinimized = false;
    cState.DesktopLyrics.IsPlayingDetailVisible = true;
    cState.Preferences.IsLyricsTranslationEnabled = true;
    var cTasks = new ApplicationTasks(cLifecycle);
    var cCancelStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var cCancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var cHandler = new RecordingHttpHandler
    {
        AsyncResponder = async (_, tok) =>
        {
            cCancelStarted.TrySetResult();
            try { await Task.Delay(Timeout.Infinite, tok); }
            catch (OperationCanceledException) { cCancelled.TrySetResult(); throw; }
            return JsonResponse(HttpStatusCode.OK, "{}");
        }
    };
    using var cClient = new LlmProtocolClient(cHandler, TimeSpan.Zero);
    using var cSvc = new LlmTranslationService(
        NullLogger<LlmTranslationService>.Instance,
        parser,
        new LlmTranslationCache(() => Path.Combine(dir, "c-cancel-cache")),
        cClient,
        new MemoryCredentialStore(),
        () => Path.Combine(dir, "c-cancel.json"),
        () => cScheduler.Now);
    await cSvc.SaveAsync(new LlmSettingsFile
    {
        FeatureEnabled = true,
        ActiveProfileId = "default",
        Profiles =
        [
            new LlmProviderProfile
            {
                Id = "default",
                BaseUrl = "https://gateway.example/v1",
                Model = "gpt-4o-mini",
                TargetLanguage = "简体中文",
                Enabled = true,
                DwellSeconds = 2
            }
        ]
    });
    var cRefresh = new LyricsRefreshService(cDbSvc, parser, new LyricsOnlineSearch(), new WebDavLibraryService(), cSvc, new LyricsRomanizer(), NullLogger<LyricsRefreshService>.Instance);
    var cCoord = new AutoLyricsTranslationCoordinator(cState, cSvc, cRefresh, parser, cTasks, NullLogger<AutoLyricsTranslationCoordinator>.Instance, cScheduler, () => cScheduler.Now);
    cScheduler.Post(() => cCoord.Start(cScheduler));
    await cScheduler.PumpAsync();
    var cTrack = new Music { Id = 1, Title = "CancelMe", Duration = TimeSpan.FromSeconds(120) };
    var cDoc = new LyricsDocument(new("[00:01.000]Hello cancel world\n", LyricsFormat.Lrc), null);
    cState.Playback.CurrentPlayingMusic = cTrack;
    cCoord.NotifyTrackLyricsResolved(new ResolvedLyricsContext(1, cTrack, cDoc, null, LyricsSource.Database, false, null));
    await cScheduler.PumpAsync();
    await cScheduler.AdvanceAsync(TimeSpan.FromSeconds(2));
    await cCancelStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
    await cSvc.SetFeatureEnabledQuickAsync(false);
    await cScheduler.PumpAsync();
    await cCancelled.Task.WaitAsync(TimeSpan.FromSeconds(5));
    cLifecycle.TryBeginExit(out _);
    Task cStop = cCoord.StopAsync();
    while (!cStop.IsCompleted)
    {
        await cScheduler.PumpAsync();
        await Task.Delay(5);
    }
    await cStop;
    await cTasks.DrainAsync();
    await cDb.CloseAsync();
    check(!cSvc.IsFeatureReady, "SetFeatureEnabledQuickAsync(false) immediately cancels active auto-translation job");

    // 3. Manual override cache (IsManualOverride) vs authoritative translation
    string moFolder = Path.Combine(dir, "manual-override");
    Directory.CreateDirectory(moFolder);
    string moSongPath = Path.Combine(moFolder, "track.flac");
    await File.WriteAllTextAsync(Path.ChangeExtension(moSongPath, ".lrc"), "[00:01.000]Original line\n");
    await File.WriteAllTextAsync(Path.Combine(moFolder, "track_Translated.lrc"), "[00:01.000]权威译文\n");
    var moCache = new LlmTranslationCache(() => Path.Combine(dir, "mo-cache"));
    using var moSvc = new LlmTranslationService(
        NullLogger<LlmTranslationService>.Instance,
        parser,
        moCache,
        gateClient,
        new MemoryCredentialStore(),
        () => Path.Combine(dir, "mo.json"));
    await moSvc.SaveAsync(new LlmSettingsFile
    {
        FeatureEnabled = true,
        ActiveProfileId = "p",
        Profiles = [new LlmProviderProfile { Id = "p", BaseUrl = "https://gateway.example/v1", Model = "gpt-4o-mini", TargetLanguage = "简体中文" }]
    });
    string prevOrder = AppSettings.LyricsSourceOrder;
    AppSettings.LyricsSourceOrder = LyricsSourcePriority.DefaultOrder;
    try
    {
        var moDb = new SQLiteAsyncConnection(Path.Combine(dir, "mo.db"));
        var moDbSvc = new MusicDatabaseService(moDb, parser);
        await moDbSvc.Lyrics.InitializeAsync();
        var moRefresh = new LyricsRefreshService(moDbSvc, parser, new LyricsOnlineSearch(), new WebDavLibraryService(), moSvc, new LyricsRomanizer(), NullLogger<LyricsRefreshService>.Instance);
        var moMusic = new Music { Id = 0, Path = moSongPath, Title = "MO", Duration = TimeSpan.FromSeconds(60) };
        var moAuthDoc = parser.Import("[00:01.000]Original line\n", "[00:01.000]权威译文\n");
        var moPrep = LyricsTranslationPipeline.Prepare(parser, moAuthDoc, 60000, "简体中文", skipSameLanguage: false, CancellationToken.None)!;

        moCache.Save(moPrep.OriginalHash, "简体中文", "gpt-4o-mini", "[00:01.000]自动缓存译文\n", isManualOverride: false);
        var normalRes = await moRefresh.ResolveAndProjectAsync(moMusic, CancellationToken.None);
        check(normalRes.HasAuthoritativeTranslation && normalRes.Lines.Count == 1 && normalRes.Lines[0].TransLateText == "权威译文",
            "Authoritative translation wins over non-override cache entry");

        moCache.Save(moPrep.OriginalHash, "简体中文", "gpt-4o-mini", "[00:01.000]手动覆盖译文\n", isManualOverride: true);
        var overrideRes = await moRefresh.ResolveAndProjectAsync(moMusic, CancellationToken.None);
        check(overrideRes.HasAuthoritativeTranslation && overrideRes.Lines.Count == 1 && overrideRes.Lines[0].TransLateText == "手动覆盖译文",
            "Manual override cache entry overrides display translation while preserving HasAuthoritativeTranslation");

        check((await moSvc.TranslateManuallyAsync(moMusic, moAuthDoc))?.Contains("你好") == true &&
              moCache.TryGet(moPrep.OriginalHash, "简体中文")?.TranslationLrc == "[00:01.000]手动覆盖译文\n",
            "Generating editor draft leaves the legacy manual override intact");
        var changed = moAuthDoc with { TranslationLrc = "[00:01.000]用户保存\n" };
        await moSvc.OnTranslationSavedAsync(changed);
        check(moCache.TryGet(moPrep.OriginalHash, "简体中文") is null,
            "Explicit editor save invalidates only an old unbound manual override");
        var (savedOverride, failedWrite) = await moSvc.TranslateForBatchAsync(moMusic, moAuthDoc, default, moSvc.CurrentActiveSnapshot.Generation);
        check(!failedWrite && savedOverride is not null &&
              (await moRefresh.ResolveAndProjectAsync(moMusic, default)).Lines[0].TransLateText == "你好",
            "Right-click translation may override an existing independent translation");
        await moSvc.OnTranslationSavedAsync(changed);
        await File.WriteAllTextAsync(Path.Combine(moFolder, "track_Translated.lrc"), changed.TranslationLrc);
        check((await moRefresh.ResolveAndProjectAsync(moMusic, default)).Lines[0].TransLateText == "用户保存" &&
              (await moSvc.TryGetCachedTranslationEntryAsync(moMusic, moAuthDoc)).TranslationLrc == savedOverride,
            "Changing the independent track restores the saved lyrics and retains a source-bound override for its original input");
        var removed = moAuthDoc with { TranslationLrc = null };
        check((await moSvc.TryGetCachedTranslationEntryAsync(moMusic, removed)).TranslationLrc is null &&
              moCache.Save(moPrep.OriginalHash, "简体中文", "m", "[00:01]新自动译文") &&
              (await moSvc.TryGetCachedTranslationEntryAsync(moMusic, removed)).TranslationLrc == "[00:01]新自动译文",
            "Removing a previously overridden translation allows an automatic translation for the now-empty source");
        var draftOnly = parser.Import("[00:01]New draft only");
        await moSvc.TranslateManuallyAsync(moMusic, draftOnly);
        check((await moSvc.TryGetCachedTranslationEntryAsync(moMusic, draftOnly)).TranslationLrc is null,
            "Discarding a translation draft for a new song cannot create a cache entry");
        var keyless = await moSvc.GetSettingsAsync();
        keyless.Profiles[0].BaseUrl = "https://api.openai.com/v1";
        await moSvc.SaveAsync(keyless);
        check(!moSvc.IsFeatureReady && (await moSvc.TryGetCachedTranslationEntryAsync(moMusic, removed)).TranslationLrc == "[00:01]新自动译文",
            "An existing translation cache remains usable when the current provider lacks a key");

        const string mixed = "[00:01]Hello world\n[00:01]你好世界\n[00:02]再见朋友\n[00:02]See you again";
        const string overrides = "[00:01]第一行\n[00:01]第二行\n[00:02]第三行\n[00:02]第四行";
        moMusic.Path = Path.Combine(moFolder, "mixed.flac");
        await File.WriteAllTextAsync(Path.ChangeExtension(moMusic.Path, ".lrc"), mixed);
        var rawDocument = parser.Import(mixed);
        var prepared = LyricsTranslationPipeline.Prepare(parser, rawDocument, 60000, "简体中文",
            skipSameLanguage: false, CancellationToken.None)!;
        moCache.Save(prepared.OriginalHash, "简体中文", "gpt-4o-mini", overrides, isManualOverride: false);
        var inferred = await moRefresh.ResolveAndProjectAsync(moMusic, CancellationToken.None);
        check(inferred.HasAuthoritativeTranslation && inferred.Document == rawDocument &&
            inferred.Lines.Select(line => line.TransLateText).SequenceEqual(["你好世界", "再见朋友"]),
            "separated translation wins over automatic cache and suppresses new automatic translation");
        moCache.Save(prepared.OriginalHash, "简体中文", "gpt-4o-mini", overrides, isManualOverride: true);
        var manual = await moRefresh.ResolveAndProjectAsync(moMusic, CancellationToken.None);
        check(manual.HasAuthoritativeTranslation && manual.Document == rawDocument &&
            manual.Lines.Select(line => line.TransLateText).SequenceEqual(["第一行", "第二行", "第三行", "第四行"]),
            "manual override keyed by the unsplit source keeps all duplicate timestamp rows aligned");
        await moDb.CloseAsync();
    }
    finally
    {
        AppSettings.LyricsSourceOrder = prevOrder;
    }

    // 4. Models that do not support disabling thinking mode
    var autoHandler = new RecordingHttpHandler();
    using var autoClient = new LlmProtocolClient(autoHandler, TimeSpan.Zero);

    // 4a. ThinkingLevel="auto" omits all reasoning/thinking params across protocols
    autoHandler.Responder = req =>
    {
        check(!req.Body.Contains("thinkingConfig")
            && !req.Body.Contains("reasoning_effort")
            && !req.Body.Contains("\"reasoning\"")
            && !req.Body.Contains("\"thinking\"")
            && !req.Body.Contains("chat_template_kwargs"),
            $"ThinkingLevel=auto omits disable-thinking params for {req.Uri}");
        if (req.Uri.AbsolutePath.Contains("generateContent", StringComparison.Ordinal))
            return JsonResponse(HttpStatusCode.OK, """{"candidates":[{"finishReason":"STOP","content":{"parts":[{"text":"1|自动"}]}}]}""");
        if (req.Uri.AbsolutePath.EndsWith("/responses", StringComparison.Ordinal))
            return JsonResponse(HttpStatusCode.OK, """{"status":"completed","output_text":"1|自动"}""");
        if (req.Uri.AbsolutePath.EndsWith("/messages", StringComparison.Ordinal))
            return JsonResponse(HttpStatusCode.OK, """{"stop_reason":"end_turn","content":[{"type":"text","text":"1|自动"}]}""");
        return JsonResponse(HttpStatusCode.OK, """{"choices":[{"finish_reason":"stop","message":{"content":"1|自动"}}]}""");
    };
    _ = await autoClient.CompleteAsync(new LlmProviderProfile { Protocol = LlmApiProtocol.GoogleGemini, BaseUrl = "https://generativelanguage.googleapis.com/v1beta", Model = "gemini-2.5-pro", ThinkingLevel = "auto" }, "k", "sys", "1|Hi", CancellationToken.None);
    _ = await autoClient.CompleteAsync(new LlmProviderProfile { Protocol = LlmApiProtocol.OpenAi, BaseUrl = "https://api.openai.com/v1", Model = "gpt-5-mini", ThinkingLevel = "auto" }, "k", "sys", "1|Hi", CancellationToken.None);
    _ = await autoClient.CompleteAsync(new LlmProviderProfile { Protocol = LlmApiProtocol.OpenAiResponses, BaseUrl = "https://api.openai.com/v1", Model = "gpt-5-mini", ThinkingLevel = "auto" }, "k", "sys", "1|Hi", CancellationToken.None);
    _ = await autoClient.CompleteAsync(new LlmProviderProfile { Protocol = LlmApiProtocol.Anthropic, BaseUrl = "https://api.anthropic.com/v1", Model = "claude-sonnet-4-5", ThinkingLevel = "auto" }, "k", "sys", "1|Hi", CancellationToken.None);
    _ = await autoClient.CompleteAsync(new LlmProviderProfile { Protocol = LlmApiProtocol.OpenAi, BaseUrl = "http://127.0.0.1:8000/v1", Model = "qwen3-8b", ThinkingLevel = "auto" }, null, "sys", "1|Hi", CancellationToken.None);

    // 4b. Heuristic HTTP 400 fallback & success-gated cache (Gemini terse "Budget 0 is invalid", OpenAI "Unsupported value: 'minimal'")
    int gemAttempt = 0;
    autoHandler.Responder = req =>
    {
        gemAttempt++;
        if (gemAttempt == 1)
        {
            check(req.Body.Contains("\"thinkingBudget\":0"), "Gemini 2.5 Pro initially sends thinkingBudget=0 when ThinkingLevel=off");
            return JsonResponse(HttpStatusCode.BadRequest, """{"error":{"message":"Budget 0 is invalid"}}""");
        }
        check(!req.Body.Contains("thinkingConfig"), "Gemini 2.5 Pro strips thinkingConfig on retry and caches StripReasoning");
        return JsonResponse(HttpStatusCode.OK, """{"candidates":[{"finishReason":"STOP","content":{"parts":[{"text":"1|宝玉"}]}}]}""");
    };
    var gemPro = new LlmProviderProfile { Protocol = LlmApiProtocol.GoogleGemini, BaseUrl = "https://generativelanguage.googleapis.com/v1beta", Model = "gemini-2.5-pro", ThinkingLevel = "off" };
    var gemRes1 = await autoClient.CompleteAsync(gemPro, "k", "sys", "1|Hi", CancellationToken.None);
    var gemRes2 = await autoClient.CompleteAsync(gemPro, "k", "sys", "1|Bye", CancellationToken.None);
    check(gemAttempt == 3 && gemRes1.Text == "1|宝玉" && gemRes2.Text == "1|宝玉",
        "Gemini 'Budget 0 is invalid' downgrades and caches StripReasoning");

    int gpt5Attempt = 0;
    autoHandler.Responder = req =>
    {
        gpt5Attempt++;
        if (gpt5Attempt == 1)
        {
            check(req.Body.Contains("\"reasoning_effort\":\"minimal\""), "GPT-5 Pro initially sends reasoning_effort=minimal");
            return JsonResponse(HttpStatusCode.BadRequest, """{"error":{"message":"Unsupported value: 'minimal'"}}""");
        }
        check(!req.Body.Contains("reasoning_effort"), "GPT-5 Pro strips reasoning_effort on retry and caches StripReasoning");
        return JsonResponse(HttpStatusCode.OK, """{"choices":[{"finish_reason":"stop","message":{"content":"1|专业版"}}]}""");
    };
    var gpt5Pro = new LlmProviderProfile { Protocol = LlmApiProtocol.OpenAi, BaseUrl = "https://api.openai.com/v1", Model = "gpt-5-pro", ThinkingLevel = "off" };
    var gpt5Res1 = await autoClient.CompleteAsync(gpt5Pro, "k", "sys", "1|Hi", CancellationToken.None);
    var gpt5Res2 = await autoClient.CompleteAsync(gpt5Pro, "k", "sys", "1|Bye", CancellationToken.None);
    check(gpt5Attempt == 3 && gpt5Res1.Text == "1|专业版" && gpt5Res2.Text == "1|专业版",
        "GPT-5 'Unsupported value: minimal' downgrades and caches StripReasoning");

    // 4c. Invalid model error MUST NOT trigger heuristic downgrade retry
    int badModelCalls = 0;
    autoHandler.Responder = _ =>
    {
        badModelCalls++;
        return JsonResponse(HttpStatusCode.BadRequest, """{"error":{"message":"model 'gpt-5-bad' does not exist"}}""");
    };
    bool threwBadModel = false;
    try
    {
        _ = await autoClient.CompleteAsync(new LlmProviderProfile { Protocol = LlmApiProtocol.OpenAi, BaseUrl = "https://api.openai.com/v1", Model = "gpt-5-bad", ThinkingLevel = "off" }, "k", "sys", "1|Hi", CancellationToken.None);
    }
    catch (LlmTranslationException ex) when (ex.Kind == LlmFailureKind.ConfigurationFatal)
    {
        threwBadModel = true;
    }
    check(threwBadModel && badModelCalls == 1, "Invalid model HTTP 400 does not trigger heuristic reasoning downgrade retry");

    // 4d. Heuristic fallback with failing retry does NOT pollute downgrade cache
    int opaqueAttempt = 0;
    autoHandler.Responder = _ =>
    {
        opaqueAttempt++;
        return JsonResponse(HttpStatusCode.BadRequest, """{"error":{"message":"bad request payload"}}""");
    };
    var opaqueProfile = new LlmProviderProfile { Protocol = LlmApiProtocol.OpenAi, BaseUrl = "https://api.openai.com/v1", Model = "gpt-5-opaque", ThinkingLevel = "off" };
    try { _ = await autoClient.CompleteAsync(opaqueProfile, "k", "sys", "1|Hi", CancellationToken.None); }
    catch (LlmTranslationException) { }
    int callsAfterFirstOpaque = opaqueAttempt;
    int secondOpaqueSentReasoning = 0;
    autoHandler.Responder = req =>
    {
        if (req.Body.Contains("\"reasoning_effort\":\"minimal\"")) secondOpaqueSentReasoning++;
        return JsonResponse(HttpStatusCode.OK, """{"choices":[{"finish_reason":"stop","message":{"content":"1|恢复"}}]}""");
    };
    var opaqueRecovered = await autoClient.CompleteAsync(opaqueProfile, "k", "sys", "1|Hi", CancellationToken.None);
    check(callsAfterFirstOpaque == 2 && secondOpaqueSentReasoning == 1 && opaqueRecovered.Text == "1|恢复",
        "Failed heuristic StripReasoning retry does not pollute downgrade cache");

    // 4e. TestConnectionAsync retries with 2048-4096 budget when 256 tokens exhaust on mandatory thinking
    int probeAttempt = 0;
    autoHandler.Responder = req =>
    {
        probeAttempt++;
        if (probeAttempt == 1)
        {
            check(req.Body.Contains("\"max_tokens\":256") && req.Body.Contains("chat_template_kwargs"),
                "TestConnection initial probe uses max_tokens=256 and disables thinking when ThinkingLevel!=auto");
            return JsonResponse(HttpStatusCode.OK, """{"choices":[{"finish_reason":"length","message":{"content":""}}]}""");
        }
        check(req.Body.Contains("\"max_tokens\":4096") && !req.Body.Contains("chat_template_kwargs") && req.Body.Contains("\"reasoning_effort\":\"low\""),
            "TestConnection mandatory-thinking retry expands budget to 4096 and stops forcing disableThinking");
        return JsonResponse(HttpStatusCode.OK, """{"choices":[{"finish_reason":"stop","message":{"content":"OK"}}]}""");
    };
    var probeOk = await autoClient.TestConnectionAsync(
        new LlmProviderProfile { Protocol = LlmApiProtocol.OpenAi, BaseUrl = "http://127.0.0.1:8000/v1", Model = "thinking-only-vllm", ThinkingLevel = "low", MaxOutputTokens = 32768 },
        null,
        CancellationToken.None);
    check(probeOk.Success && probeAttempt == 2, "TestConnection retries with expanded token budget and succeeds on mandatory-thinking model");
}

static HttpResponseMessage JsonResponse(HttpStatusCode status, string json)
    => new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

sealed class SpyCredentialStore : ILlmCredentialStore
{
    private readonly ConcurrentDictionary<string, string?> _keys = new(StringComparer.Ordinal);
    private int _getCalls;
    public int GetCalls => Volatile.Read(ref _getCalls);
    public string? ThrowOnceOnSetProfileId { get; set; }
    public string? ThrowOnSetProfileId { get; set; }

    public Task<string?> GetApiKeyAsync(string profileId, CancellationToken token = default)
    {
        Interlocked.Increment(ref _getCalls);
        return Task.FromResult(_keys.TryGetValue(profileId, out string? v) ? v : null);
    }

    public Task SetApiKeyAsync(string profileId, string? apiKey, CancellationToken token = default)
    {
        if (ThrowOnceOnSetProfileId is not null && string.Equals(ThrowOnceOnSetProfileId, profileId, StringComparison.Ordinal))
        {
            ThrowOnceOnSetProfileId = null;
            throw new LlmTranslationException(LlmFailureKind.ConfigurationFatal, "Simulated vault error")
            {
                ErrorCode = LlmErrorCode.VaultAccessFailed
            };
        }
        if (ThrowOnSetProfileId is not null && string.Equals(ThrowOnSetProfileId, profileId, StringComparison.Ordinal))
        {
            throw new LlmTranslationException(LlmFailureKind.ConfigurationFatal, "Simulated vault error")
            {
                ErrorCode = LlmErrorCode.VaultAccessFailed
            };
        }
        if (string.IsNullOrWhiteSpace(apiKey)) _keys.TryRemove(profileId, out _);
        else _keys[profileId] = apiKey.Trim();
        return Task.CompletedTask;
    }
}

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
    public ConcurrentQueue<CapturedRequest> Captured { get; } = new();
    public Func<CapturedRequest, HttpResponseMessage>? Responder { get; set; }
    public Func<CapturedRequest, CancellationToken, Task<HttpResponseMessage>>? AsyncResponder { get; set; }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref _calls);
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var h in request.Headers) headers[h.Key] = string.Join(", ", h.Value);
        string body = request.Content is not null ? await request.Content.ReadAsStringAsync(cancellationToken) : "";
        var captured = new CapturedRequest(request.RequestUri!, headers, body);
        Captured.Enqueue(captured);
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
