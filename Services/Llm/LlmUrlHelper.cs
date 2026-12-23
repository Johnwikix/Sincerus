using System;
using System.Net;
using System.Text.RegularExpressions;
using WinUIMusicPlayer.Model;

namespace WinUIMusicPlayer.Services.Llm;

internal static partial class LlmUrlHelper
{
    private static readonly Regex VersionSegmentRegex = CreateVersionSegmentRegex();

    [GeneratedRegex(@"(?:^|/)v\d+(?:alpha|beta)?(?:/|$)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex CreateVersionSegmentRegex();

    internal static bool IsLoopback(Uri uri)
    {
        if (uri.IsLoopback) return true;
        return IPAddress.TryParse(uri.Host.Trim('[', ']'), out IPAddress? ip) && IPAddress.IsLoopback(ip);
    }

    internal static bool IsLoopbackOrPrivateNetwork(Uri uri)
    {
        if (IsLoopback(uri)) return true;
        if (!IPAddress.TryParse(uri.Host.Trim('[', ']'), out IPAddress? ip))
            return false;
        if (ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6)
        {
            if (ip.IsIPv4MappedToIPv6)
                ip = ip.MapToIPv4();
            else
                return ip.IsIPv6LinkLocal || (ip.GetAddressBytes()[0] & 0xFE) == 0xFC;
        }
        if (ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork)
        {
            byte[] b = ip.GetAddressBytes();
            return b[0] == 10
                || (b[0] == 172 && b[1] >= 16 && b[1] <= 31)
                || (b[0] == 192 && b[1] == 168)
                || (b[0] == 169 && b[1] == 254)
                || (b[0] == 100 && b[1] >= 64 && b[1] <= 127);
        }
        return false;
    }

    internal static bool TryGetNormalizedOrigin(string? baseUrl, out string origin)
    {
        origin = string.Empty;
        if (string.IsNullOrWhiteSpace(baseUrl)) return false;
        string raw = baseUrl.Trim();
        if (raw.EndsWith('#')) raw = raw[..^1].TrimEnd();
        if (!Uri.TryCreate(raw, UriKind.Absolute, out Uri? uri) || uri.Scheme is not ("http" or "https"))
            return false;
        if (!TryGetHost(uri, out string host)) return false;
        if (host.Contains(':') && !host.StartsWith('['))
            host = $"[{host}]";
        origin = $"{uri.Scheme.ToLowerInvariant()}://{host.ToLowerInvariant()}:{uri.Port}";
        return true;
    }

    // Uri.TryCreate 延迟执行 IDN 校验，例如含孤立零宽连接符的主机名会在访问 IdnHost 时抛出。
    private static bool TryGetHost(Uri uri, out string host)
    {
        try
        {
            host = uri.IdnHost;
            return !string.IsNullOrWhiteSpace(host);
        }
        catch (UriFormatException)
        {
            host = string.Empty;
            return false;
        }
    }

    internal static (Uri Uri, bool Verbatim) ValidateBaseUri(LlmProviderProfile profile)
    {
        string raw = (profile.BaseUrl ?? string.Empty).Trim();
        bool verbatim = raw.EndsWith('#');
        if (verbatim) raw = raw[..^1].TrimEnd();

        if (!Uri.TryCreate(raw, UriKind.Absolute, out Uri? uri) || uri.Scheme is not ("http" or "https") || !TryGetHost(uri, out _))
            throw new LlmTranslationException(LlmFailureKind.ConfigurationFatal, "API URL must be a valid http:// or https:// URL.")
            {
                ErrorCode = LlmErrorCode.InvalidBaseUrl
            };

        if (uri.Scheme.Equals("http", StringComparison.OrdinalIgnoreCase) && !IsLoopback(uri) && !profile.AllowInsecureHttp)
            throw new LlmTranslationException(LlmFailureKind.ConfigurationFatal,
                "Non-local endpoints require HTTPS unless insecure HTTP is enabled.")
            {
                ErrorCode = LlmErrorCode.InsecureHttpNotAllowed
            };

        return (uri, verbatim);
    }

    internal static Uri BuildChatUri(LlmProviderProfile profile)
    {
        var (uri, verbatim) = ValidateBaseUri(profile);
        if (verbatim) return uri;

        string basePath = uri.GetLeftPart(UriPartial.Path).TrimEnd('/');
        string path = uri.AbsolutePath.TrimEnd('/');
        string query = uri.Query;

        switch (profile.Protocol)
        {
            case LlmApiProtocol.OpenAi:
                if (path.EndsWith("/chat/completions", StringComparison.OrdinalIgnoreCase))
                    return uri;
                return new Uri(AppendVersionedSegment(basePath, path, "v1", "chat/completions") + query, UriKind.Absolute);

            case LlmApiProtocol.OpenAiResponses:
                if (path.EndsWith("/responses", StringComparison.OrdinalIgnoreCase))
                    return uri;
                return new Uri(AppendVersionedSegment(basePath, path, "v1", "responses") + query, UriKind.Absolute);

            case LlmApiProtocol.Anthropic:
                if (path.EndsWith("/messages", StringComparison.OrdinalIgnoreCase))
                    return uri;
                return new Uri(AppendVersionedSegment(basePath, path, "v1", "messages") + query, UriKind.Absolute);

            case LlmApiProtocol.GoogleGemini:
            {
                string model = NormalizeGeminiModelName(profile.Model);
                if (string.IsNullOrWhiteSpace(model))
                    throw new LlmTranslationException(LlmFailureKind.ConfigurationFatal, "Model name is required.")
                    {
                        ErrorCode = LlmErrorCode.ModelRequired
                    };
                if (path.Contains(":generateContent", StringComparison.OrdinalIgnoreCase) ||
                    path.Contains(":streamGenerateContent", StringComparison.OrdinalIgnoreCase))
                    return uri;
                string escapedModel = Uri.EscapeDataString(model);
                string geminiTarget;
                if (path.EndsWith("/models", StringComparison.OrdinalIgnoreCase))
                    geminiTarget = $"{basePath}/{escapedModel}:generateContent";
                else if (VersionSegmentRegex.IsMatch(path))
                    geminiTarget = $"{basePath}/models/{escapedModel}:generateContent";
                else
                    geminiTarget = $"{basePath}/v1beta/models/{escapedModel}:generateContent";
                return new Uri(geminiTarget + query, UriKind.Absolute);
            }

            case LlmApiProtocol.AzureOpenAi:
            {
                string apiVersion = string.IsNullOrWhiteSpace(profile.ApiVersion) ? "2024-10-21" : profile.ApiVersion.Trim();
                if (path.Contains("/openai/v1", StringComparison.OrdinalIgnoreCase))
                {
                    if (path.EndsWith("/chat/completions", StringComparison.OrdinalIgnoreCase))
                        return uri;
                    return new Uri($"{basePath}/chat/completions{query}", UriKind.Absolute);
                }
                if (path.EndsWith("/chat/completions", StringComparison.OrdinalIgnoreCase))
                    return new Uri(AppendQueryParamIfMissing(basePath, query, "api-version", apiVersion), UriKind.Absolute);

                string azureTarget;
                if (path.Contains("/openai/deployments/", StringComparison.OrdinalIgnoreCase))
                {
                    azureTarget = $"{basePath}/chat/completions";
                }
                else
                {
                    if (string.IsNullOrWhiteSpace(profile.Model))
                        throw new LlmTranslationException(LlmFailureKind.ConfigurationFatal, "Azure deployment or model name is required.")
                        {
                            ErrorCode = LlmErrorCode.ModelRequired
                        };
                    string deployment = Uri.EscapeDataString(profile.Model.Trim());
                    azureTarget = path.EndsWith("/openai", StringComparison.OrdinalIgnoreCase)
                        ? $"{basePath}/deployments/{deployment}/chat/completions"
                        : $"{basePath}/openai/deployments/{deployment}/chat/completions";
                }
                return new Uri(AppendQueryParamIfMissing(azureTarget, query, "api-version", apiVersion), UriKind.Absolute);
            }

            default:
                throw new LlmTranslationException(LlmFailureKind.ConfigurationFatal, "Unsupported LLM protocol.")
                {
                    ErrorCode = LlmErrorCode.UnsupportedProtocol
                };
        }
    }

    internal static Uri BuildModelsUri(LlmProviderProfile profile)
    {
        var (uri, verbatim) = ValidateBaseUri(profile);
        string basePath = uri.GetLeftPart(UriPartial.Path).TrimEnd('/');
        string path = uri.AbsolutePath.TrimEnd('/');
        string query = uri.Query;

        switch (profile.Protocol)
        {
            case LlmApiProtocol.OpenAi:
            case LlmApiProtocol.OpenAiResponses:
            {
                if (path.EndsWith("/models", StringComparison.OrdinalIgnoreCase))
                    return uri;
                bool stripped = TryStripSuffix(basePath, "/chat/completions", out string strippedOpenAi) ||
                                TryStripSuffix(basePath, "/responses", out strippedOpenAi);
                if (stripped)
                {
                    basePath = strippedOpenAi;
                    path = new Uri(basePath, UriKind.Absolute).AbsolutePath.TrimEnd('/');
                }
                string openAiModels = stripped || verbatim || VersionSegmentRegex.IsMatch(path)
                    ? $"{basePath}/models"
                    : $"{basePath}/v1/models";
                return new Uri(openAiModels + query, UriKind.Absolute);
            }

            case LlmApiProtocol.Anthropic:
            {
                if (path.EndsWith("/models", StringComparison.OrdinalIgnoreCase))
                    return uri;
                bool stripped = TryStripSuffix(basePath, "/messages", out string strippedAnthropic);
                if (stripped)
                {
                    basePath = strippedAnthropic;
                    path = new Uri(basePath, UriKind.Absolute).AbsolutePath.TrimEnd('/');
                }
                string anthropicModels = stripped || verbatim || VersionSegmentRegex.IsMatch(path)
                    ? $"{basePath}/models"
                    : $"{basePath}/v1/models";
                return new Uri(anthropicModels + query, UriKind.Absolute);
            }

            case LlmApiProtocol.GoogleGemini:
            {
                int modelsIndex = basePath.IndexOf("/models/", StringComparison.OrdinalIgnoreCase);
                if (modelsIndex >= 0)
                {
                    basePath = basePath[..modelsIndex];
                    path = new Uri(basePath, UriKind.Absolute).AbsolutePath.TrimEnd('/');
                }
                string geminiModels;
                if (path.EndsWith("/models", StringComparison.OrdinalIgnoreCase))
                    geminiModels = basePath;
                else if (verbatim || VersionSegmentRegex.IsMatch(path))
                    geminiModels = $"{basePath}/models";
                else
                    geminiModels = $"{basePath}/v1beta/models";
                return new Uri(geminiModels + query, UriKind.Absolute);
            }

            case LlmApiProtocol.AzureOpenAi:
            {
                string apiVersion = string.IsNullOrWhiteSpace(profile.ApiVersion) ? "2024-10-21" : profile.ApiVersion.Trim();
                if (path.Contains("/openai/v1", StringComparison.OrdinalIgnoreCase))
                {
                    if (path.EndsWith("/models", StringComparison.OrdinalIgnoreCase))
                        return uri;
                    if (TryStripSuffix(basePath, "/chat/completions", out string v1Base) ||
                        TryStripSuffix(basePath, "/responses", out v1Base))
                        basePath = v1Base;
                    return new Uri($"{basePath}/models{query}", UriKind.Absolute);
                }
                if (path.EndsWith("/models", StringComparison.OrdinalIgnoreCase))
                    return new Uri(AppendQueryParamIfMissing(basePath, query, "api-version", apiVersion), UriKind.Absolute);
                string authority = uri.GetLeftPart(UriPartial.Authority);
                return new Uri(AppendQueryParamIfMissing($"{authority}/openai/models", query, "api-version", apiVersion), UriKind.Absolute);
            }

            default:
                throw new LlmTranslationException(LlmFailureKind.ConfigurationFatal, "Unsupported LLM protocol.")
                {
                    ErrorCode = LlmErrorCode.UnsupportedProtocol
                };
        }
    }

    internal static string NormalizeGeminiModelName(string? model)
    {
        string value = (model ?? string.Empty).Trim();
        if (value.StartsWith("models/", StringComparison.OrdinalIgnoreCase))
            value = value["models/".Length..];
        return value;
    }

    private static string AppendVersionedSegment(string basePath, string path, string versionSegment, string endpointSegment)
    {
        return VersionSegmentRegex.IsMatch(path)
            ? $"{basePath}/{endpointSegment}"
            : $"{basePath}/{versionSegment}/{endpointSegment}";
    }

    private static string AppendQueryParamIfMissing(string urlBase, string existingQuery, string paramName, string paramValue)
    {
        if (string.IsNullOrEmpty(existingQuery) || existingQuery == "?")
            return $"{urlBase}?{paramName}={Uri.EscapeDataString(paramValue)}";

        if (existingQuery.Contains($"?{paramName}=", StringComparison.OrdinalIgnoreCase) ||
            existingQuery.Contains($"&{paramName}=", StringComparison.OrdinalIgnoreCase))
            return urlBase + existingQuery;

        return $"{urlBase}{existingQuery}&{paramName}={Uri.EscapeDataString(paramValue)}";
    }

    private static bool TryStripSuffix(string value, string suffix, out string stripped)
    {
        if (value.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
        {
            stripped = value[..^suffix.Length].TrimEnd('/');
            return true;
        }
        stripped = value;
        return false;
    }
}
