using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using WinUIMusicPlayer.Services.Automation;

namespace Sincerus.Cli;

internal static partial class Program
{
    private const string DiscoveryHelp = """
  sincerus-cli.exe analysis get --music-id M
  sincerus-cli.exe analysis missing [--state missing|stale|failed|unsupported] [--source-id S] [--limit 1..200] [--cursor C]
    Continue while discovery.cursor exists, even on empty pages. No analysis or cache initialization.
  sincerus-cli.exe analysis retry --request-id R  (retry existing failures once, without enabling analysis)
    Online: maintenance analysis-status. Offline: jobs get <jobId>. Only complete remote cache files are used.
  sincerus-cli.exe recommend similar --music-id M [--fallback tags]
  sincerus-cli.exe recommend personal [--batch N]
  sincerus-cli.exe recommend rediscover [--older-than-days N]  (default 90)
  sincerus-cli.exe recommend explain --music-id M [--seed-music-id S] [--context-token T] [--fallback tags] [--batch N]
    Recommendations accept --source-id S, --favorite true|false, --exclude-played-days N and --limit 1..100.
    No network or exposure writes. Supply discovery.contextToken to explain the same inputs.
""";
}

internal static partial class Commands
{
    private static (Query, string) ParseDiscovery(string[] args)
    {
        static InvalidDataException Invalid() => new("invalid_arguments");
        var properties = new JsonObject();
        bool json = false;
        for (int i = 2; i < args.Length; i++)
        {
            if (args[i] == "--json" && !json)
            {
                json = true;
                continue;
            }
            string key = args[i] switch
            {
                "--source-id" => "sourceId", "--music-id" => "musicId", "--seed-music-id" => "seedMusicId",
                "--older-than-days" => "olderThanDays", "--exclude-played-days" => "excludePlayedDays",
                "--context-token" => "contextToken", "--request-id" => "requestId",
                "--cursor" or "--state" or "--limit" or "--batch" or "--mode" or "--favorite" or "--fallback" => args[i][2..],
                _ => throw Invalid()
            };
            if (properties.ContainsKey(key) || ++i >= args.Length || args[i].StartsWith("--", StringComparison.Ordinal))
                throw Invalid();
            string value = args[i];
            if (key is "sourceId" or "musicId" or "seedMusicId" or "limit" or "batch" or "olderThanDays" or "excludePlayedDays")
                properties[key] = int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out int n) ? n : throw Invalid();
            else if (key == "favorite")
                properties[key] = value switch { "true" => true, "false" => false, _ => throw Invalid() };
            else properties[key] = value;
        }
        using var document = JsonDocument.Parse(properties.ToJsonString());
        return new McpTools(3).Bind(args[0] + "_" + args[1], document.RootElement);
    }
}

internal sealed partial class McpTools
{
    private const string DiscoveryFilters = "limit sourceId favorite excludePlayedDays";
    private static Tool[] DiscoveryTools =>
    [
        new("analysis_get", "Check committed features for one version. Reports analysis enablement separately. Never starts analysis.", "musicId"),
        new("analysis_missing", "Check pages of candidate versions. Counts refer to the scanned page. Continue even on empty pages while cursor exists. An unavailable cache is unknown.", Optional: "state sourceId limit cursor"),
        new("analysis_retry", "Retry existing failures once. Requires enabled analysis and requestId. Offline returns jobs.jobId on acceptance. Check jobs_get offline or maintenance_analysis_status online.", "requestId"),
        new("recommend_similar", "Rank distinct songs by calibrated audio similarity. Tags are a fallback only when explicitly selected.", "musicId", "fallback " + DiscoveryFilters),
        new("recommend_personal", "Use saved preferences, recent exposure and available local signals. Batch defaults to zero. No network or exposure writes.", Optional: "batch " + DiscoveryFilters),
        new("recommend_rediscover", "Rank previously heard songs last played at least olderThanDays ago (default 90).", Optional: "olderThanDays " + DiscoveryFilters),
        new("recommend_explain", "Explain selection or exclusion for personal or seeded similarity ranking. A contextToken reuses the filters and time of a previous ranking if inputs still match.", "musicId", "seedMusicId contextToken fallback batch " + DiscoveryFilters)
    ];

    private JsonObject DiscoverySchema(string key, string name) => key switch
    {
        "sourceId" or "batch" => Integer(0, int.MaxValue),
        "musicId" or "seedMusicId" => Integer(1, int.MaxValue),
        "limit" => Integer(1, name == "analysis_missing" ? 200 : 100),
        "excludePlayedDays" or "olderThanDays" => Integer(0, DiscoveryCommand.MaxDays),
        "favorite" => new() { ["type"] = "boolean" },
        "cursor" or "contextToken" => Text(4096),
        "state" => new() { ["type"] = "string", ["enum"] = Strings("missing", "stale", "failed", "unsupported") },
        "fallback" => new() { ["type"] = "string", ["enum"] = Strings("tags") },
        "requestId" => Identifier(),
        _ => throw Invalid()
    };

    private Query BindDiscovery(string name, JsonElement args)
    {
        if (args.ValueKind == JsonValueKind.Undefined) args = JsonElement.Parse("{}");
        string? Str(string key) => !args.TryGetProperty(key, out var v) ? null :
            v.ValueKind == JsonValueKind.String ? v.GetString() : throw Invalid();
        int? Num(string key) => !args.TryGetProperty(key, out var v) ? null :
            v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out int number) ? number : throw Invalid();
        bool? favorite = !args.TryGetProperty("favorite", out var node) ? null :
            node.ValueKind is JsonValueKind.True or JsonValueKind.False ? node.GetBoolean() : throw Invalid();
        var command = new DiscoveryCommand(AutomationCommands.ForTool(name).Command, Num("musicId"), Num("sourceId"),
            Num("limit"), Str("cursor"), Str("state"), favorite, Num("excludePlayedDays"), Str("fallback"),
            Num("batch"), Num("olderThanDays"), Num("seedMusicId"), Str("contextToken"));
        return new("discovery", Discovery: command, RequestId: Str("requestId"));
    }
}
