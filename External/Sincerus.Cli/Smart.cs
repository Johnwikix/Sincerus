using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using WinUIMusicPlayer.Services.Automation;

namespace Sincerus.Cli;

internal static partial class Commands
{
    private static (Query, string) ParseSmart(string[] args)
    {
        static InvalidDataException Invalid() => new("invalid_arguments");
        static int Number(string value) => int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out int n)
            ? n : throw Invalid();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        string mode = "auto";
        string? request = null;
        var smart = new SmartCommand(args[0] + " " + args[1]);
        int i = 2;
        if (!smart.Generate) smart = smart with { PlaylistId = i < args.Length ? Number(args[i++]) : throw Invalid() };
        for (; i < args.Length; i++)
        {
            string option = args[i];
            if (!seen.Add(option)) throw Invalid();
            string Next() => ++i < args.Length ? args[i] : throw Invalid();
            switch (option)
            {
                case "--json": continue;
                case "--mode": mode = Next(); continue;
                case "--request-id": request = Next(); continue;
            }
            smart = option switch
            {
                "--name" => smart with { Name = Next() },
                "--input" => smart with { Input = Path.GetFullPath(Next()) },
                "--genre" => smart with { Genre = Next() },
                "--min-bit-depth" => smart with { MinBitDepth = Number(Next()) },
                "--not-played-days" => smart with { NotPlayedDays = Number(Next()) },
                "--source-id" => smart with { SourceId = Number(Next()) },
                "--favorite" => smart with { Favorite = Next() switch { "true" => true, "false" => false, _ => throw Invalid() } },
                "--limit" => smart with { Limit = Number(Next()) },
                "--dynamic" => smart with { Dynamic = true },
                "--schedule" => smart with { Schedule = Next() },
                "--apply" => smart with { Apply = true },
                "--plan-hash" => smart with { PlanHash = Next() },
                "--plan-token" => smart with { PlanToken = Next() },
                _ => throw Invalid()
            };
        }
        if (mode is not ("offline" or "online" or "auto")) throw Invalid();
        var query = new Query("smart", Smart: smart, RequestId: request);
        AutomationCommands.Describe(query);
        return (query, mode);
    }
}

internal sealed partial class McpTools
{
    private const string SmartApply = "apply planHash planToken requestId";
    private static Tool[] SmartTools =>
    [
        new("playlists_generate", "Preview ordered matching versions. Choose shortcut filters or an absolute local JSON input. With write access, create a playlist. Set dynamic=true to retain the rule. Automatic schedules run only in the player." + PlanHelp,
            "name", "input genre minBitDepth notPlayedDays sourceId favorite limit dynamic schedule " + SmartApply),
        new("playlists_rule_get", "Inspect a dynamic playlist rule, last materialization and pause reason.", "playlistId"),
        new("playlists_rule_set", "Change an existing dynamic rule from a local JSON file. Keeps its schedule unless specified." + PlanHelp,
            "playlistId input", "schedule " + SmartApply),
        new("playlists_refresh", "Recompute matching versions, keeping retained entry IDs. Stops on manual edits or remote binding." + PlanHelp,
            "playlistId", SmartApply),
        new("playlists_rule_detach", "Remove the saved rule while keeping the playlist and its entries." + PlanHelp,
            "playlistId", SmartApply)
    ];

    private JsonObject SmartSchema(string key, string name) => key switch
    {
        "playlistId" => Integer(1, int.MaxValue),
        "name" => Text(256),
        "genre" => Text(128),
        "input" => Text(32767),
        "minBitDepth" => Integer(1, 64),
        "notPlayedDays" => Integer(0, 36500),
        "sourceId" => Integer(0, int.MaxValue),
        "limit" => Integer(1, 500),
        "schedule" => new() { ["type"] = "string", ["enum"] = Strings("manual", "on-library-change", "daily") },
        "dynamic" or "favorite" or "apply" => new() { ["type"] = "boolean" },
        "requestId" => Identifier(),
        "planHash" => Hash(),
        "planToken" => Text(2048),
        _ => throw Invalid()
    };

    private Query BindSmart(string name, JsonElement args)
    {
        JsonElement Field(string key) => args.TryGetProperty(key, out var value) ? value : default;
        string? TextValue(string key) => Field(key) switch
        {
            { ValueKind: JsonValueKind.Undefined } => null,
            { ValueKind: JsonValueKind.String } v => v.GetString(),
            _ => throw Invalid()
        };
        int? Number(string key) => Field(key) switch
        {
            { ValueKind: JsonValueKind.Undefined } => null,
            { ValueKind: JsonValueKind.Number } v when v.TryGetInt32(out int n) => n,
            _ => throw Invalid()
        };
        bool? Flag(string key) => Field(key).ValueKind switch
        {
            JsonValueKind.Undefined => null,
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            _ => throw Invalid()
        };
        var command = new SmartCommand(AutomationCommands.ForTool(name).Command, Number("playlistId"), TextValue("name"),
            TextValue("input"), TextValue("genre"), Number("minBitDepth"), Number("notPlayedDays"), Number("limit"),
            Number("sourceId"), Flag("favorite"), Flag("dynamic") == true, TextValue("schedule"), Flag("apply") == true,
            TextValue("planHash"), TextValue("planToken"));
        return new Query("smart", Smart: command, RequestId: TextValue("requestId"));
    }
}

internal static partial class Program
{
    private const string SmartHelp = """
  sincerus-cli.exe playlists generate --name N [--input F | --genre G --min-bit-depth B --not-played-days D --source-id S --favorite true|false] [--limit 1..500] [--dynamic [--schedule manual|on-library-change|daily]]
  sincerus-cli.exe playlists rule-get P
  sincerus-cli.exe playlists rule-set P --input F [--schedule manual|on-library-change|daily]
  sincerus-cli.exe playlists refresh P
  sincerus-cli.exe playlists rule-detach P
  Tier 1 can preview generate and read saved rules. Tier 2 plans preview first. Repeat arguments with
  --apply --plan-hash H --plan-token T --request-id R. JSON rules are local UTF-8 .json files up to 64 KiB.
  Shortcut filters are optional and combine with AND. Dynamic playlists default to manual refresh.
  Automatic schedules require a running player and write access. Manual edits pause refresh. Detach keeps entries.
""";
}
