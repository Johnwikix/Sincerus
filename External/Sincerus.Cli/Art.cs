using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using WinUIMusicPlayer.Services.Automation;

namespace Sincerus.Cli;

internal static partial class Commands
{
    private static (Query, string) ParseArt(string[] args)
    {
        static InvalidDataException Invalid() => new("invalid_arguments");
        var seen = new HashSet<string>(StringComparer.Ordinal);
        string mode = "auto";
        string? requestId = null;
        var art = new ArtCommand(args[0] + " " + args[1]);
        for (int i = 2; i < args.Length; i++)
        {
            string option = args[i];
            if (!seen.Add(option)) throw Invalid();
            string Next() => ++i < args.Length ? args[i] : throw Invalid();
            int Number() => int.TryParse(Next(), NumberStyles.None, CultureInfo.InvariantCulture, out int n) ? n : throw Invalid();
            switch (option)
            {
                case "--json": continue;
                case "--mode": mode = Next(); continue;
                case "--request-id": requestId = Next(); continue;
            }
            art = option switch
            {
                "--music-id" => art with { MusicId = Number() },
                "--artist-key" => art with { ArtistKey = Next() },
                "--artist" => art with { Artist = Next() },
                "--input" => art with { Input = Next() },
                "--source-id" => art with { SourceId = Number() },
                "--min-edge" => art with { MinEdge = Number() },
                "--scope" => art with { Scope = Next() },
                "--limit" => art with { Limit = Number() },
                "--cursor" => art with { Cursor = Next() },
                "--export" => art with { Export = true },
                "--apply" => art with { Apply = true },
                "--plan-hash" => art with { PlanHash = Next() },
                "--plan-token" => art with { PlanToken = Next() },
                _ => throw Invalid()
            };
        }
        if (mode is not ("offline" or "online" or "auto")) throw Invalid();
        var query = new Query("art", Art: art, RequestId: requestId);
        AutomationCommands.Describe(query);
        return (query, mode);
    }
}

internal sealed partial class McpTools
{
    private const string ArtPlanKeys = "apply planHash planToken requestId";
    private const string PlanHelp = " Preview first. To commit repeat the arguments with apply=true, planHash, planToken and requestId.";
    private static Tool[] ArtTools =>
    [
        new("covers_get", "Inspect the effective cached cover. Set export=true for a PNG thumbnail with export permission.", "musicId", "export"),
        new("covers_missing", "Find missing, unchecked or invalid cached covers and optionally short edges below minEdge. Follow cursor even on empty pages.", Optional: "sourceId minEdge limit cursor"),
        new("covers_duplicates", "Find verified identical image bytes across albums or tracks. Up to 24 sample IDs per group. Follow cursor even on empty pages (checkedFiles and readBytes are per page). Reuse alone is not an error.", Optional: "scope limit cursor"),
        new("covers_set", "Set a display-only cover for one version from an absolute local JPEG/PNG path. Leaves audio tags unchanged." + PlanHelp, "musicId input", ArtPlanKeys),
        new("covers_reset", "Remove only this version's custom cover." + PlanHelp, "musicId", ArtPlanKeys),
        new("artists_image_get", "Inspect a cached portrait without network access.", "artistKey"),
        new("artists_image_missing", "Find missing, failed, deferred, disabled or unsupported portraits. Follow cursor even on empty pages.", Optional: "limit cursor"),
        new("artists_image_set", "Set a custom portrait from an absolute local JPEG/PNG path. Supply artistKey or one exact artist." + PlanHelp, "input", "artistKey artist " + ArtPlanKeys),
        new("artists_image_reset", "Remove the custom portrait and keep automatic cache. Supply artistKey or one exact artist." + PlanHelp, Optional: "artistKey artist " + ArtPlanKeys)
    ];

    private JsonObject ArtSchema(string key, string name) => key switch
    {
        "musicId" => Integer(1, int.MaxValue),
        "sourceId" => Integer(0, int.MaxValue),
        "minEdge" => Integer(1, 64000000),
        "limit" => Integer(1, 200),
        "artistKey" => Text(1024),
        "artist" => Text(256),
        "input" => Text(32767),
        "cursor" => Text(4096),
        "scope" => new() { ["type"] = "string", ["enum"] = Strings("albums", "tracks") },
        "export" or "apply" => new() { ["type"] = "boolean" },
        "planHash" => Hash(),
        "planToken" => Text(2048),
        "requestId" => Identifier(),
        _ => throw Invalid()
    };

    private Query BindArt(string name, JsonElement args)
    {
        JsonElement Field(string key) => args.ValueKind == JsonValueKind.Object && args.TryGetProperty(key, out var v) ? v : default;
        string? Str(string key) => Field(key) switch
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
        bool Flag(string key) => Field(key).ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False or JsonValueKind.Undefined => false,
            _ => throw Invalid()
        };
        if (access < 2 && Field("export").ValueKind != JsonValueKind.Undefined) throw Invalid();
        var art = new ArtCommand(AutomationCommands.ForTool(name).Command, Number("musicId"), Str("artistKey"),
            Str("artist"), Str("input"), Number("sourceId"), Number("minEdge"), Str("scope"), Number("limit"),
            Str("cursor"), Flag("export"), Flag("apply"), Str("planHash"), Str("planToken"));
        return new Query("art", Art: art, RequestId: Str("requestId"));
    }
}

internal static partial class Program
{
    private const string ArtHelp = """
  sincerus-cli.exe covers get --music-id M [--export]
  sincerus-cli.exe covers missing [--source-id S] [--min-edge N] [--limit N] [--cursor C]
  sincerus-cli.exe covers duplicates [--scope albums|tracks] [--limit N] [--cursor C]
  sincerus-cli.exe covers set --music-id M --input F
  sincerus-cli.exe covers reset --music-id M
  sincerus-cli.exe artists image-get --artist-key K
  sincerus-cli.exe artists image-missing [--limit N] [--cursor C]
  sincerus-cli.exe artists image-set (--artist-key K | --artist N) --input F
  sincerus-cli.exe artists image-reset (--artist-key K | --artist N)
  --export returns a PNG thumbnail at tier 2+. Set/reset change only managed originals at tier 2+.
  Duplicate checks read at most 32 files or 48 MiB per page and sample up to 24 IDs per group.
  Image input requires an absolute local JPEG/PNG path (16 MiB, 64 MP max). Plans preview by default.
  Repeat with --apply --plan-hash H --plan-token T --request-id R. Keep paging while art.cursor exists.
""";
}
