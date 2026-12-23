using System;
using System.Buffers;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using WinUIMusicPlayer.Model;

namespace WinUIMusicPlayer.Services.Llm;

internal sealed record LlmCompletionResult(string Text, string? FinishReason);

internal sealed record LlmConnectionTestResult(
    bool Success,
    LlmFailureKind FailureKind,
    string Message,
    long ElapsedMs,
    LlmErrorCode ErrorCode = LlmErrorCode.None,
    string[]? ErrorArgs = null);

internal sealed class LlmProtocolClient : IDisposable
{
    private const int MaxResponseBytes = 4 * 1024 * 1024;
    private const int MaxModelListPages = 10;
    private const string AnthropicVersion = "2023-06-01";
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(90);
    private static readonly TimeSpan ProbeTimeout = TimeSpan.FromSeconds(30);

    private readonly HttpClient _http;
    private readonly bool _ownsHttp;
    private readonly TimeSpan _transientRetryDelay;
    private readonly ConcurrentDictionary<string, LlmDowngradeFlags> _downgradeFlags = new(StringComparer.OrdinalIgnoreCase);

    internal LlmProtocolClient(HttpMessageHandler? handler = null, TimeSpan? transientRetryDelay = null)
    {
        _transientRetryDelay = transientRetryDelay ?? TimeSpan.FromMilliseconds(1000);
        if (handler is null)
        {
            var sockets = new SocketsHttpHandler
            {
                AllowAutoRedirect = false,
                PooledConnectionLifetime = TimeSpan.FromMinutes(5),
                AutomaticDecompression = DecompressionMethods.All
            };
            _http = new HttpClient(sockets, disposeHandler: true) { Timeout = Timeout.InfiniteTimeSpan };
            _ownsHttp = true;
        }
        else
        {
            _http = new HttpClient(handler, disposeHandler: false) { Timeout = Timeout.InfiniteTimeSpan };
            _ownsHttp = true;
        }
    }

    internal void ClearDowngradeCache() => _downgradeFlags.Clear();

    internal TimeSpan ParallelFallbackDelay => _transientRetryDelay > TimeSpan.Zero ? TimeSpan.FromMilliseconds(500) : TimeSpan.Zero;

    internal async Task<LlmCompletionResult> CompleteAsync(
        LlmProviderProfile profile,
        string? apiKey,
        string systemPrompt,
        string userPrompt,
        CancellationToken token,
        int? maxOutputTokens = null,
        TimeSpan? timeoutOverride = null,
        bool allowTransientRetry = true,
        bool disableThinking = false)
    {
        token.ThrowIfCancellationRequested();
        Uri endpoint = LlmUrlHelper.BuildChatUri(profile);
        LlmAuthentication.EnsureAuthorized(endpoint, apiKey);

        string tuningKey = $"{profile.Protocol}|{endpoint.GetLeftPart(UriPartial.Path)}|{profile.Model}";
        TimeSpan timeout = timeoutOverride ?? RequestTimeout;
        int maxAttempts = allowTransientRetry ? 2 : 1;

        for (int attempt = 0; ; attempt++)
        {
            try
            {
                LlmDowngradeFlags flags = _downgradeFlags.TryGetValue(tuningKey, out var cachedFlags)
                    ? cachedFlags
                    : LlmDowngradeFlags.None;
                bool pendingHeuristicStrip = false;
                for (int downgradeStep = 0; ; downgradeStep++)
                {
                    bool sentReasoningParam = false;
                    try
                    {
                        if (string.IsNullOrWhiteSpace(profile.Model))
                        {
                            throw new LlmTranslationException(LlmFailureKind.ConfigurationFatal, "Model name is required.")
                            {
                                ErrorCode = LlmErrorCode.ModelRequired
                            };
                        }
                        var (payloadJson, sentReasoning) = SerializeRequest(
                            profile, endpoint, systemPrompt, userPrompt, flags, maxOutputTokens, disableThinking);
                        sentReasoningParam = sentReasoning;
                        LlmCompletionResult result = await SendCompleteAttemptAsync(
                            profile, endpoint, apiKey, payloadJson, timeout, token).ConfigureAwait(false);
                        if (pendingHeuristicStrip)
                            _downgradeFlags.AddOrUpdate(tuningKey, LlmDowngradeFlags.StripReasoning, (_, prev) => prev | LlmDowngradeFlags.StripReasoning);
                        return result;
                    }
                    catch (LlmTranslationException ex) when (ex.Kind == LlmFailureKind.UnsupportedParameter && downgradeStep < 4)
                    {
                        LlmDowngradeFlags detected = ex.DowngradeHint != LlmDowngradeFlags.None
                            ? ex.DowngradeHint
                            : LlmErrorClassifier.DetectDowngradeFlags(profile.Protocol, ex.Message);
                        if (profile.Protocol == LlmApiProtocol.Anthropic && detected.HasFlag(LlmDowngradeFlags.CapAnthropicMaxTokens))
                        {
                            detected &= ~LlmDowngradeFlags.CapAnthropicMaxTokens;
                            int currentMax = ResolveAnthropicMaxTokens(profile, flags, maxOutputTokens, disableThinking);
                            if (currentMax > 16384 && !flags.HasFlag(LlmDowngradeFlags.CapAnthropicMaxTokens16K))
                                detected |= LlmDowngradeFlags.CapAnthropicMaxTokens16K;
                            else if (currentMax > 8192 && !flags.HasFlag(LlmDowngradeFlags.CapAnthropicMaxTokens8K))
                                detected |= LlmDowngradeFlags.CapAnthropicMaxTokens8K;
                        }
                        LlmDowngradeFlags nextFlags = flags | detected;
                        if (nextFlags == flags && (flags & LlmDowngradeFlags.StripAll) != LlmDowngradeFlags.StripAll)
                            nextFlags = flags | LlmDowngradeFlags.StripAll;
                        if (nextFlags == flags)
                            throw;
                        LlmDowngradeFlags flagsToCache = pendingHeuristicStrip
                            ? (nextFlags & ~LlmDowngradeFlags.StripReasoning)
                            : nextFlags;
                        flags = nextFlags;
                        if (flagsToCache != LlmDowngradeFlags.None)
                            _downgradeFlags.AddOrUpdate(tuningKey, flagsToCache, (_, prev) => prev | flagsToCache);
                    }
                    catch (LlmTranslationException ex) when (
                        ex.Kind == LlmFailureKind.ConfigurationFatal &&
                        ex.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.UnprocessableEntity &&
                        sentReasoningParam &&
                        !flags.HasFlag(LlmDowngradeFlags.StripReasoning) &&
                        !LlmErrorClassifier.IsModelOrEndpointNotFoundMessage(ex.Message) &&
                        downgradeStep < 4)
                    {
                        // Only commit heuristic StripReasoning to _downgradeFlags once the retry actually succeeds.
                        flags |= LlmDowngradeFlags.StripReasoning;
                        pendingHeuristicStrip = true;
                    }
                }
            }
            catch (LlmTranslationException ex) when (ex.Kind == LlmFailureKind.Transient && attempt + 1 < maxAttempts && !token.IsCancellationRequested)
            {
                if (_transientRetryDelay > TimeSpan.Zero)
                    await Task.Delay(_transientRetryDelay, token).ConfigureAwait(false);
            }
        }
    }

    internal async Task<LlmConnectionTestResult> TestConnectionAsync(
        LlmProviderProfile profile,
        string? apiKey,
        CancellationToken token)
    {
        long started = Stopwatch.GetTimestamp();
        try
        {
            bool disableThinking = !string.Equals(NormalizeThinking(profile.ThinkingLevel), "auto", StringComparison.Ordinal);
            LlmCompletionResult result = await CompleteAsync(
                profile,
                apiKey,
                "Reply with OK only.",
                "OK",
                token,
                maxOutputTokens: 256,
                timeoutOverride: ProbeTimeout,
                allowTransientRetry: false,
                disableThinking: disableThinking).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(result.Text) &&
                LyricsTranslationPipeline.IsLengthFinishReason(result.FinishReason))
            {
                int retryBudget = Math.Clamp(LlmProviderProfile.NormalizeMaxOutputTokens(profile.MaxOutputTokens), 2048, 4096);
                result = await CompleteAsync(
                    profile,
                    apiKey,
                    "Reply with OK only.",
                    "OK",
                    token,
                    maxOutputTokens: retryBudget,
                    timeoutOverride: ProbeTimeout,
                    allowTransientRetry: false,
                    disableThinking: false).ConfigureAwait(false);
            }
            long elapsedMs = (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds;
            if (string.IsNullOrWhiteSpace(result.Text))
            {
                string reason = string.IsNullOrWhiteSpace(result.FinishReason) ? "unknown" : result.FinishReason;
                return new(
                    false,
                    LlmFailureKind.ContentOrFormatFailure,
                    $"Model returned empty text (finish_reason={reason}; output tokens may have been spent on thinking).",
                    elapsedMs);
            }
            string preview = result.Text.Trim();
            if (preview.Length > 48) preview = preview[..48] + "…";
            return new(true, LlmFailureKind.None, preview, elapsedMs);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            throw;
        }
        catch (LlmTranslationException ex)
        {
            long elapsedMs = (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds;
            return new(false, ex.Kind, ex.Message, elapsedMs, ex.ErrorCode, ex.ErrorArgs);
        }
        catch (Exception ex)
        {
            long elapsedMs = (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds;
            return new(false, LlmFailureKind.Transient, LlmErrorClassifier.SanitizeMessage(ex.Message, apiKey), elapsedMs);
        }
    }

    internal async Task<IReadOnlyList<string>> ListModelsAsync(
        LlmProviderProfile profile,
        string? apiKey,
        CancellationToken token)
    {
        Uri endpoint = LlmUrlHelper.BuildModelsUri(profile);

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeoutCts.CancelAfter(ProbeTimeout);
        CancellationToken linkedToken = timeoutCts.Token;

        try
        {
            var ids = new HashSet<string>(StringComparer.Ordinal);
            var seenCursors = new HashSet<string>(StringComparer.Ordinal);
            Uri currentUri = endpoint;

            for (int page = 0; page < MaxModelListPages; page++)
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, currentUri);
                ApplyAuthHeaders(request, profile, apiKey);

                using HttpResponseMessage response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, linkedToken)
                    .ConfigureAwait(false);
                string body = await ReadBoundedAsync(response, apiKey, linkedToken).ConfigureAwait(false);
                if (!response.IsSuccessStatusCode)
                    throw LlmErrorClassifier.ClassifyHttpFailure(profile.Protocol, response.StatusCode, response.ReasonPhrase, response.Headers, body, apiKey);

                string? nextCursor = ParseModelsPage(profile.Protocol, body, ids);
                if (string.IsNullOrWhiteSpace(nextCursor) || !seenCursors.Add(nextCursor))
                    break;

                currentUri = profile.Protocol switch
                {
                    LlmApiProtocol.GoogleGemini => WithQueryParameter(endpoint, "pageToken", nextCursor),
                    LlmApiProtocol.Anthropic => WithQueryParameter(endpoint, "after_id", nextCursor),
                    _ => currentUri
                };
                if (profile.Protocol is not (LlmApiProtocol.GoogleGemini or LlmApiProtocol.Anthropic))
                    break;
            }

            var sorted = new List<string>(ids);
            sorted.Sort(StringComparer.OrdinalIgnoreCase);
            return sorted;
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw new LlmTranslationException(LlmFailureKind.Transient, "Model list request timed out.")
            {
                ErrorCode = LlmErrorCode.ModelListTimedOut
            };
        }
        catch (HttpRequestException ex)
        {
            throw new LlmTranslationException(LlmFailureKind.Transient,
                LlmErrorClassifier.SanitizeMessage(ex.Message, apiKey), ex.StatusCode, innerException: ex);
        }
    }

    private async Task<LlmCompletionResult> SendCompleteAttemptAsync(
        LlmProviderProfile profile,
        Uri endpoint,
        string? apiKey,
        string payloadJson,
        TimeSpan timeout,
        CancellationToken token)
    {
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeoutCts.CancelAfter(timeout);
        CancellationToken linkedToken = timeoutCts.Token;

        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, endpoint)
            {
                Content = new StringContent(payloadJson, Encoding.UTF8, "application/json")
            };
            ApplyAuthHeaders(request, profile, apiKey);

            using HttpResponseMessage response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, linkedToken)
                .ConfigureAwait(false);
            string body = await ReadBoundedAsync(response, apiKey, linkedToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
                throw LlmErrorClassifier.ClassifyHttpFailure(profile.Protocol, response.StatusCode, response.ReasonPhrase, response.Headers, body, apiKey);

            return ParseCompletionResponse(profile.Protocol, body, apiKey);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw new LlmTranslationException(LlmFailureKind.Transient, "LLM request timed out.")
            {
                ErrorCode = LlmErrorCode.RequestTimedOut
            };
        }
        catch (HttpRequestException ex)
        {
            throw new LlmTranslationException(LlmFailureKind.Transient,
                LlmErrorClassifier.SanitizeMessage(ex.Message, apiKey), ex.StatusCode, innerException: ex);
        }
        catch (IOException ex)
        {
            throw new LlmTranslationException(LlmFailureKind.Transient,
                LlmErrorClassifier.SanitizeMessage(ex.Message, apiKey), innerException: ex);
        }
    }

    private static void ApplyAuthHeaders(HttpRequestMessage request, LlmProviderProfile profile, string? apiKey)
    {
        string? trimmedKey = string.IsNullOrWhiteSpace(apiKey) ? null : apiKey.Trim();
        switch (profile.Protocol)
        {
            case LlmApiProtocol.Anthropic:
                request.Headers.TryAddWithoutValidation("anthropic-version", AnthropicVersion);
                if (trimmedKey is not null)
                {
                    if (profile.AnthropicUseBearerAuth)
                        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", trimmedKey);
                    else
                        request.Headers.TryAddWithoutValidation("x-api-key", trimmedKey);
                }
                break;

            case LlmApiProtocol.GoogleGemini:
                if (trimmedKey is not null)
                    request.Headers.TryAddWithoutValidation("x-goog-api-key", trimmedKey);
                break;

            case LlmApiProtocol.AzureOpenAi:
                if (trimmedKey is not null)
                    request.Headers.TryAddWithoutValidation("api-key", trimmedKey);
                break;

            default:
                if (trimmedKey is not null)
                    request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", trimmedKey);
                break;
        }
    }

    private static (string Json, bool SentReasoningParam) SerializeRequest(
        LlmProviderProfile profile,
        Uri endpoint,
        string systemPrompt,
        string userPrompt,
        LlmDowngradeFlags flags,
        int? maxOutputTokens,
        bool disableThinking)
    {
        string thinking = disableThinking ? "off" : NormalizeThinking(profile.ThinkingLevel);
        bool stripTemp = flags.HasFlag(LlmDowngradeFlags.StripTemperature);
        bool stripMax = flags.HasFlag(LlmDowngradeFlags.StripMaxTokens);
        bool stripReasoning = flags.HasFlag(LlmDowngradeFlags.StripReasoning);
        int effectiveMax = maxOutputTokens ?? LlmProviderProfile.NormalizeMaxOutputTokens(profile.MaxOutputTokens);

        switch (profile.Protocol)
        {
            case LlmApiProtocol.OpenAi:
            case LlmApiProtocol.AzureOpenAi:
            {
                string? reasoningEffort = null;
                LlmChatTemplateKwargs? chatTemplateKwargs = null;
                if (!stripReasoning && thinking != "auto")
                {
                    if (thinking != "off")
                    {
                        reasoningEffort = thinking;
                    }
                    else if (IsGpt5FamilyModel(profile.Model))
                    {
                        reasoningEffort = "minimal";
                    }
                    else if (profile.Protocol == LlmApiProtocol.OpenAi && LlmUrlHelper.IsLoopbackOrPrivateNetwork(endpoint))
                    {
                        chatTemplateKwargs = new LlmChatTemplateKwargs { EnableThinking = false };
                    }
                }
                var body = new LlmOpenAiRequest
                {
                    Model = profile.Model.Trim(),
                    Messages =
                    [
                        new LlmChatMessage { Role = "system", Content = systemPrompt },
                        new LlmChatMessage { Role = "user", Content = userPrompt }
                    ],
                    Temperature = stripTemp ? null : 0.2,
                    MaxTokens = stripMax ? null : effectiveMax,
                    ReasoningEffort = reasoningEffort,
                    ChatTemplateKwargs = chatTemplateKwargs
                };
                return (JsonSerializer.Serialize(body, LlmRequestJsonContext.Default.LlmOpenAiRequest),
                    reasoningEffort is not null || chatTemplateKwargs is not null);
            }

            case LlmApiProtocol.OpenAiResponses:
            {
                LlmOpenAiResponsesReasoning? reasoning = null;
                if (!stripReasoning && thinking != "auto")
                {
                    if (thinking != "off")
                        reasoning = new LlmOpenAiResponsesReasoning { Effort = thinking };
                    else if (IsGpt5FamilyModel(profile.Model))
                        reasoning = new LlmOpenAiResponsesReasoning { Effort = "minimal" };
                }
                var body = new LlmOpenAiResponsesRequest
                {
                    Model = profile.Model.Trim(),
                    Instructions = systemPrompt,
                    Input = userPrompt,
                    Temperature = stripTemp ? null : 0.2,
                    MaxOutputTokens = stripMax ? null : effectiveMax,
                    Reasoning = reasoning
                };
                return (JsonSerializer.Serialize(body, LlmRequestJsonContext.Default.LlmOpenAiResponsesRequest),
                    reasoning is not null);
            }

            case LlmApiProtocol.Anthropic:
            {
                bool enableThinking = !stripReasoning && thinking is not ("off" or "auto");
                int budgetTokens = thinking switch { "high" => 4096, "medium" => 2048, _ => 1024 };
                int maxTokens = ResolveAnthropicMaxTokens(profile, flags, maxOutputTokens, disableThinking);
                var body = new LlmAnthropicRequest
                {
                    Model = profile.Model.Trim(),
                    MaxTokens = maxTokens,
                    System = systemPrompt,
                    Temperature = stripTemp || enableThinking ? null : 0.2,
                    Messages = [new LlmChatMessage { Role = "user", Content = userPrompt }],
                    Thinking = enableThinking
                        ? new LlmAnthropicThinking
                        {
                            Type = "enabled",
                            BudgetTokens = budgetTokens
                        }
                        : null
                };
                return (JsonSerializer.Serialize(body, LlmRequestJsonContext.Default.LlmAnthropicRequest),
                    enableThinking);
            }

            case LlmApiProtocol.GoogleGemini:
            {
                LlmGeminiThinkingConfig? thinkingConfig = null;
                if (!stripReasoning && thinking != "auto")
                {
                    thinkingConfig = thinking switch
                    {
                        "off" => new LlmGeminiThinkingConfig { ThinkingBudget = 0 },
                        "low" => new LlmGeminiThinkingConfig { ThinkingBudget = 1024 },
                        "medium" => new LlmGeminiThinkingConfig { ThinkingBudget = 2048 },
                        "high" => new LlmGeminiThinkingConfig { ThinkingBudget = 4096 },
                        _ => null
                    };
                }
                double? gemTemp = stripTemp ? null : 0.2;
                int? gemMax = stripMax ? null : effectiveMax;
                var body = new LlmGeminiRequest
                {
                    SystemInstruction = new LlmGeminiContent
                    {
                        Parts = [new LlmGeminiPart { Text = systemPrompt }]
                    },
                    Contents =
                    [
                        new LlmGeminiContent
                        {
                            Role = "user",
                            Parts = [new LlmGeminiPart { Text = userPrompt }]
                        }
                    ],
                    GenerationConfig = gemTemp is null && gemMax is null && thinkingConfig is null
                        ? null
                        : new LlmGeminiGenerationConfig
                        {
                            Temperature = gemTemp,
                            MaxOutputTokens = gemMax,
                            ThinkingConfig = thinkingConfig
                        }
                };
                return (JsonSerializer.Serialize(body, LlmRequestJsonContext.Default.LlmGeminiRequest),
                    thinkingConfig is not null);
            }

            default:
                throw new LlmTranslationException(LlmFailureKind.ConfigurationFatal, "Unsupported LLM protocol.")
                {
                    ErrorCode = LlmErrorCode.UnsupportedProtocol
                };
        }
    }

    private static LlmCompletionResult ParseCompletionResponse(LlmApiProtocol protocol, string body, string? secretToMask)
    {
        try
        {
            using JsonDocument json = JsonDocument.Parse(body);
            JsonElement root = json.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                throw new LlmTranslationException(LlmFailureKind.ContentOrFormatFailure, "Invalid JSON response from LLM.");

            switch (protocol)
            {
                case LlmApiProtocol.OpenAi:
                case LlmApiProtocol.AzureOpenAi:
                {
                    if (!root.TryGetProperty("choices", out JsonElement choices) || choices.ValueKind != JsonValueKind.Array || choices.GetArrayLength() == 0)
                        throw new LlmTranslationException(LlmFailureKind.ContentOrFormatFailure, "LLM response contains no choices.");

                    JsonElement first = choices[0];
                    string? finishReason = first.TryGetProperty("finish_reason", out JsonElement fr) && fr.ValueKind == JsonValueKind.String
                        ? fr.GetString()
                        : null;
                    string text = string.Empty;
                    if (first.TryGetProperty("message", out JsonElement msg) && msg.TryGetProperty("content", out JsonElement content))
                        text = ExtractOpenAiContent(content);
                    return new(text, finishReason);
                }

                case LlmApiProtocol.OpenAiResponses:
                {
                    string? finishReason = null;
                    if (root.TryGetProperty("status", out JsonElement statusEl) && statusEl.ValueKind == JsonValueKind.String &&
                        string.Equals(statusEl.GetString(), "incomplete", StringComparison.OrdinalIgnoreCase) &&
                        root.TryGetProperty("incomplete_details", out JsonElement incomplete) &&
                        incomplete.TryGetProperty("reason", out JsonElement reasonEl) &&
                        reasonEl.ValueKind == JsonValueKind.String)
                    {
                        finishReason = reasonEl.GetString();
                    }

                    if (root.TryGetProperty("output_text", out JsonElement outputText) && outputText.ValueKind == JsonValueKind.String)
                        return new(outputText.GetString() ?? string.Empty, finishReason);

                    var sb = new StringBuilder();
                    if (root.TryGetProperty("output", out JsonElement output) && output.ValueKind == JsonValueKind.Array)
                    {
                        foreach (JsonElement item in output.EnumerateArray())
                        {
                            if (item.TryGetProperty("type", out JsonElement typeEl) &&
                                typeEl.ValueKind == JsonValueKind.String &&
                                !string.Equals(typeEl.GetString(), "message", StringComparison.OrdinalIgnoreCase))
                                continue;
                            if (!item.TryGetProperty("content", out JsonElement content) || content.ValueKind != JsonValueKind.Array)
                                continue;
                            foreach (JsonElement part in content.EnumerateArray())
                            {
                                string? partType = part.TryGetProperty("type", out JsonElement pt) && pt.ValueKind == JsonValueKind.String
                                    ? pt.GetString()
                                    : null;
                                if (partType is not null && partType is not ("output_text" or "text"))
                                    continue;
                                if (part.TryGetProperty("text", out JsonElement textEl) && textEl.ValueKind == JsonValueKind.String)
                                    sb.Append(textEl.GetString());
                            }
                        }
                    }
                    return new(sb.ToString(), finishReason);
                }

                case LlmApiProtocol.Anthropic:
                {
                    string? stopReason = root.TryGetProperty("stop_reason", out JsonElement sr) && sr.ValueKind == JsonValueKind.String
                        ? sr.GetString()
                        : null;
                    if (string.Equals(stopReason, "max_tokens", StringComparison.OrdinalIgnoreCase))
                        stopReason = "length";

                    var sb = new StringBuilder();
                    if (root.TryGetProperty("content", out JsonElement blocks) && blocks.ValueKind == JsonValueKind.Array)
                    {
                        foreach (JsonElement block in blocks.EnumerateArray())
                        {
                            string? blockType = block.TryGetProperty("type", out JsonElement bt) && bt.ValueKind == JsonValueKind.String
                                ? bt.GetString()
                                : null;
                            if (blockType is not null && !string.Equals(blockType, "text", StringComparison.OrdinalIgnoreCase))
                                continue;
                            if (block.TryGetProperty("text", out JsonElement value) && value.ValueKind == JsonValueKind.String)
                                sb.Append(value.GetString());
                        }
                    }
                    return new(sb.ToString(), stopReason);
                }

                case LlmApiProtocol.GoogleGemini:
                {
                    if (root.TryGetProperty("promptFeedback", out JsonElement feedback) &&
                        feedback.TryGetProperty("blockReason", out JsonElement blockReason) &&
                        blockReason.ValueKind == JsonValueKind.String)
                    {
                        throw new LlmTranslationException(LlmFailureKind.ContentOrFormatFailure,
                            $"Gemini blocked the prompt: {blockReason.GetString()}");
                    }
                    if (!root.TryGetProperty("candidates", out JsonElement candidates) || candidates.ValueKind != JsonValueKind.Array || candidates.GetArrayLength() == 0)
                        throw new LlmTranslationException(LlmFailureKind.ContentOrFormatFailure, "Gemini response contains no candidates.");

                    JsonElement first = candidates[0];
                    string? finishReason = first.TryGetProperty("finishReason", out JsonElement fr) && fr.ValueKind == JsonValueKind.String
                        ? fr.GetString()
                        : null;

                    var sb = new StringBuilder();
                    if (first.TryGetProperty("content", out JsonElement content) &&
                        content.TryGetProperty("parts", out JsonElement parts) &&
                        parts.ValueKind == JsonValueKind.Array)
                    {
                        foreach (JsonElement part in parts.EnumerateArray())
                        {
                            if (part.TryGetProperty("thought", out JsonElement thought) && thought.ValueKind == JsonValueKind.True)
                                continue;
                            if (part.TryGetProperty("text", out JsonElement textEl) && textEl.ValueKind == JsonValueKind.String)
                                sb.Append(textEl.GetString());
                        }
                    }
                    return new(sb.ToString(), finishReason);
                }

                default:
                    throw new LlmTranslationException(LlmFailureKind.ConfigurationFatal, "Unsupported LLM protocol.")
                    {
                        ErrorCode = LlmErrorCode.UnsupportedProtocol
                    };
            }
        }
        catch (JsonException ex)
        {
            throw new LlmTranslationException(LlmFailureKind.ContentOrFormatFailure,
                $"Malformed JSON from LLM: {LlmErrorClassifier.SanitizeMessage(ex.Message, secretToMask)}", innerException: ex);
        }
    }

    private static string ExtractOpenAiContent(JsonElement content)
    {
        if (content.ValueKind == JsonValueKind.String)
            return content.GetString() ?? string.Empty;
        if (content.ValueKind != JsonValueKind.Array)
            return string.Empty;
        var sb = new StringBuilder();
        foreach (JsonElement part in content.EnumerateArray())
        {
            if (part.ValueKind == JsonValueKind.Object &&
                part.TryGetProperty("text", out JsonElement textEl) &&
                textEl.ValueKind == JsonValueKind.String)
            {
                sb.Append(textEl.GetString());
            }
        }
        return sb.ToString();
    }

    private static string? ParseModelsPage(LlmApiProtocol protocol, string body, HashSet<string> ids)
    {
        try
        {
            using JsonDocument json = JsonDocument.Parse(body);
            JsonElement root = json.RootElement;
            string? nextCursor = null;

            if (protocol == LlmApiProtocol.GoogleGemini)
            {
                if (root.TryGetProperty("models", out JsonElement models) && models.ValueKind == JsonValueKind.Array)
                {
                    foreach (JsonElement item in models.EnumerateArray())
                    {
                        if (!item.TryGetProperty("name", out JsonElement nameEl) || nameEl.ValueKind != JsonValueKind.String)
                            continue;
                        if (item.TryGetProperty("supportedGenerationMethods", out JsonElement methods) && methods.ValueKind == JsonValueKind.Array)
                        {
                            bool supportsGenerate = false;
                            foreach (JsonElement m in methods.EnumerateArray())
                            {
                                if (m.ValueKind == JsonValueKind.String &&
                                    string.Equals(m.GetString(), "generateContent", StringComparison.OrdinalIgnoreCase))
                                {
                                    supportsGenerate = true;
                                    break;
                                }
                            }
                            if (!supportsGenerate) continue;
                        }
                        string name = LlmUrlHelper.NormalizeGeminiModelName(nameEl.GetString());
                        if (!string.IsNullOrWhiteSpace(name)) ids.Add(name);
                    }
                }
                if (root.TryGetProperty("nextPageToken", out JsonElement tokenEl) && tokenEl.ValueKind == JsonValueKind.String)
                {
                    string? next = tokenEl.GetString();
                    if (!string.IsNullOrWhiteSpace(next)) nextCursor = next.Trim();
                }
            }
            else if (root.ValueKind == JsonValueKind.Object)
            {
                if (root.TryGetProperty("data", out JsonElement data) && data.ValueKind == JsonValueKind.Array)
                    CollectIdStrings(data, ids);
                else if (root.TryGetProperty("value", out JsonElement values) && values.ValueKind == JsonValueKind.Array)
                    CollectIdStrings(values, ids);

                if (protocol == LlmApiProtocol.Anthropic &&
                    root.TryGetProperty("has_more", out JsonElement hasMoreEl) &&
                    hasMoreEl.ValueKind == JsonValueKind.True &&
                    root.TryGetProperty("last_id", out JsonElement lastIdEl) &&
                    lastIdEl.ValueKind == JsonValueKind.String)
                {
                    string? lastId = lastIdEl.GetString();
                    if (!string.IsNullOrWhiteSpace(lastId)) nextCursor = lastId.Trim();
                }
            }
            else if (root.ValueKind == JsonValueKind.Array)
            {
                CollectIdStrings(root, ids);
            }

            return nextCursor;
        }
        catch (JsonException ex)
        {
            throw new LlmTranslationException(LlmFailureKind.ContentOrFormatFailure, $"Malformed models response: {ex.Message}", innerException: ex);
        }
    }

    private static Uri WithQueryParameter(Uri baseUri, string paramName, string paramValue)
    {
        string pathPart = baseUri.GetLeftPart(UriPartial.Path);
        string rawQuery = baseUri.Query;
        var parts = new List<string>();
        if (!string.IsNullOrEmpty(rawQuery) && rawQuery.Length > 1)
        {
            foreach (string segment in rawQuery[1..].Split('&', StringSplitOptions.RemoveEmptyEntries))
            {
                int eq = segment.IndexOf('=');
                string key = eq >= 0
                    ? Uri.UnescapeDataString(segment[..eq].Replace('+', ' '))
                    : Uri.UnescapeDataString(segment.Replace('+', ' '));
                if (!string.Equals(key, paramName, StringComparison.OrdinalIgnoreCase))
                    parts.Add(segment);
            }
        }
        parts.Add($"{Uri.EscapeDataString(paramName)}={Uri.EscapeDataString(paramValue)}");
        return new Uri($"{pathPart}?{string.Join('&', parts)}", UriKind.Absolute);
    }

    private static void CollectIdStrings(JsonElement array, HashSet<string> ids)
    {
        foreach (JsonElement item in array.EnumerateArray())
        {
            if (item.ValueKind == JsonValueKind.String)
            {
                string? id = item.GetString();
                if (!string.IsNullOrWhiteSpace(id)) ids.Add(id.Trim());
            }
            else if (item.ValueKind == JsonValueKind.Object)
            {
                if (item.TryGetProperty("id", out JsonElement idEl) && idEl.ValueKind == JsonValueKind.String)
                {
                    string? id = idEl.GetString();
                    if (!string.IsNullOrWhiteSpace(id)) ids.Add(id.Trim());
                }
                else if (item.TryGetProperty("name", out JsonElement nameEl) && nameEl.ValueKind == JsonValueKind.String)
                {
                    string? id = nameEl.GetString();
                    if (!string.IsNullOrWhiteSpace(id)) ids.Add(id.Trim());
                }
            }
        }
    }

    private static async Task<string> ReadBoundedAsync(HttpResponseMessage response, string? secretToMask, CancellationToken token)
    {
        if (response.Content.Headers.ContentLength > MaxResponseBytes)
        {
            throw new LlmTranslationException(LlmFailureKind.ContentOrFormatFailure, "LLM response is too large.")
            {
                ErrorCode = LlmErrorCode.ResponseTooLarge
            };
        }
        await using Stream stream = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
        byte[] buffer = ArrayPool<byte>.Shared.Rent(16 * 1024);
        using var memory = new MemoryStream();
        try
        {
            int totalBytes = 0;
            int read;
            while ((read = await stream.ReadAsync(buffer.AsMemory(), token).ConfigureAwait(false)) > 0)
            {
                totalBytes += read;
                if (totalBytes > MaxResponseBytes)
                {
                    throw new LlmTranslationException(LlmFailureKind.ContentOrFormatFailure, "LLM response is too large.")
                    {
                        ErrorCode = LlmErrorCode.ResponseTooLarge
                    };
                }
                memory.Write(buffer, 0, read);
            }
            memory.Position = 0;
            using var reader = new StreamReader(memory, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
            return reader.ReadToEnd();
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static int ResolveAnthropicMaxTokens(
        LlmProviderProfile profile,
        LlmDowngradeFlags flags,
        int? maxOutputTokens,
        bool disableThinking)
    {
        string thinking = disableThinking ? "off" : NormalizeThinking(profile.ThinkingLevel);
        bool stripReasoning = flags.HasFlag(LlmDowngradeFlags.StripReasoning);
        bool enableThinking = !stripReasoning && thinking is not ("off" or "auto");
        int budgetTokens = thinking switch { "high" => 4096, "medium" => 2048, _ => 1024 };

        int maxTokens = maxOutputTokens ?? LlmProviderProfile.NormalizeMaxOutputTokens(profile.MaxOutputTokens);
        if (enableThinking)
            maxTokens = Math.Max(maxTokens, budgetTokens + 2048);
        if (flags.HasFlag(LlmDowngradeFlags.CapAnthropicMaxTokens8K))
            maxTokens = Math.Min(maxTokens, 8192);
        else if (flags.HasFlag(LlmDowngradeFlags.CapAnthropicMaxTokens16K))
            maxTokens = Math.Min(maxTokens, 16384);
        return maxTokens;
    }

    private static bool IsGpt5FamilyModel(string? model)
    {
        if (string.IsNullOrWhiteSpace(model)) return false;
        string name = model.Trim();
        int slash = name.LastIndexOf('/');
        if (slash >= 0 && slash + 1 < name.Length)
            name = name[(slash + 1)..];
        return name.StartsWith("gpt-5", StringComparison.OrdinalIgnoreCase);
    }

    private static string NormalizeThinking(string? level) => (level ?? string.Empty).Trim().ToLowerInvariant() switch
    {
        "auto" => "auto",
        "low" => "low",
        "medium" => "medium",
        "high" => "high",
        _ => "off"
    };

    public void Dispose()
    {
        if (_ownsHttp) _http.Dispose();
    }
}
