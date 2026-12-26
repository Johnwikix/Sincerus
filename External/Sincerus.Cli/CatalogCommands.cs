using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using WinUIMusicPlayer.Services.Automation;

namespace Sincerus.Cli;

internal static partial class Program
{
    private const string CatalogHelp = """
  sincerus-cli.exe tracks get --music-id M [--include-path]  (paths tier 2/export)
  sincerus-cli.exe albums list [--search S] [--artist-key K]
  sincerus-cli.exe albums get K
  sincerus-cli.exe albums tracks K [--all-versions]
  sincerus-cli.exe artists list [--search S]
  sincerus-cli.exe artists get K
  sincerus-cli.exe artists albums K
  sincerus-cli.exe artists tracks K
  sincerus-cli.exe folders list [--parent K]
  sincerus-cli.exe folders tracks K [--recursive]
    Use --name N instead of K for an exact name. Browse all sources or use --source-id S (0 local).
  sincerus-cli.exe duplicates list [--method tags|bytes] [--include-grouped]  (bytes reads local files)
  sincerus-cli.exe tracks missing-files [--verify-local]  (probe local files only with --verify-local)
  sincerus-cli.exe playlists broken [--playlist-id P]
  sincerus-cli.exe library doctor [--scope quick|full] [--checks C,...] [--as-job --request-id R]  (persistent job tier 2/write)
    Checks: version,pending,orphans,preferred,metadata,playlists,expired. Full adds integrity,files,cache.
    Lists and reports accept --limit 1..200 (default 50) and --cursor C. Continue while catalog.cursor exists.
""";
}

internal static partial class Commands
{
    private static (Query, string) ParseCatalog(string[] args)
    {
        static InvalidDataException Invalid() => new("invalid_arguments");
        string name = (args[0] + "_" + args[1]).Replace('-', '_');
        var properties = new JsonObject();
        int i = 2;
        if (args.Length > i && !args[i].StartsWith("--", StringComparison.Ordinal))
        {
            string selector = name switch
            {
                "albums_tracks" or "albums_get" => "albumKey",
                "artists_get" or "artists_albums" or "artists_tracks" => "artistKey",
                "folders_tracks" => "folderKey",
                _ => throw Invalid()
            };
            properties[selector] = args[i++];
        }
        bool json = false;
        while (i < args.Length)
        {
            string option = args[i++];
            if (option == "--json" && !json)
            {
                json = true;
                continue;
            }
            if (!option.StartsWith("--", StringComparison.Ordinal)) throw Invalid();
            string key = option[2..] switch
                {
                    "source-id" => "sourceId", "music-id" => "musicId", "playlist-id" => "playlistId",
                    "artist-key" => "artistKey", "include-grouped" => "includeGrouped", "include-path" => "includePath",
                    "verify-local" => "verifyLocal", "as-job" => "asJob", "request-id" => "requestId",
                    "all-versions" => "allVersions",
                    "recursive" or "name" or "parent" or "scope" or "checks" or "method" or "search" or
                    "limit" or "cursor" or "mode" => option[2..],
                    _ => throw Invalid()
                };
            if (properties.ContainsKey(key)) throw Invalid();
            if (key is "includeGrouped" or "includePath" or "verifyLocal" or "asJob" or "allVersions" or "recursive")
            {
                properties[key] = true;
                continue;
            }
            if (i >= args.Length || args[i].StartsWith("--", StringComparison.Ordinal)) throw Invalid();
            string value = args[i++];
            if (key is "sourceId" or "musicId" or "playlistId" or "limit")
                properties[key] = int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out int n) ? n : throw Invalid();
            else if (key == "checks")
            {
                var checks = new JsonArray();
                foreach (string check in value.Split(',')) checks.Add((JsonNode)check);
                properties[key] = checks;
            }
            else properties[key] = value;
        }

        using var document = JsonDocument.Parse(properties.ToJsonString());
        return new McpTools(3).Bind(name, document.RootElement);
    }
}

internal sealed partial class McpTools
{
    private const string CatalogPage = "limit cursor";
    private static Tool[] CatalogTools =>
    [
        new("tracks_get", "Inspect one indexed version, CUE bounds and saved tag, lyric and cover status. Optional validated local path requires tier 2/export.", "musicId", "sourceId includePath"),
        new("albums_list", "Browse exact album names across sources. Optional artistKey restricts results to participating albums.", Optional: "sourceId search artistKey " + CatalogPage),
        new("albums_get", "Inspect discs, tag conflicts and observed numbering gaps. Supply albumKey or an exact name.", Optional: "sourceId albumKey name"),
        new("albums_tracks", "List representative tracks in disc order. Supply albumKey or an exact name.", Optional: "sourceId albumKey name allVersions " + CatalogPage),
        new("artists_list", "Browse credits using saved artist separators. Source 0 is local. Omit sourceId for all.", Optional: "sourceId search " + CatalogPage),
        new("artists_get", "Inspect song and album counts, release years and portrait status. Supply artistKey or an exact name.", Optional: "sourceId artistKey name"),
        new("artists_albums", "List albums and matched song counts for artistKey or an exact name.", Optional: "sourceId artistKey name " + CatalogPage),
        new("artists_tracks", "List only songs credited to artistKey or an exact name.", Optional: "sourceId artistKey name " + CatalogPage),
        new("folders_list", "List indexed roots or direct subfolders by parent key. Does not scan files.", Optional: "sourceId parent " + CatalogPage),
        new("folders_tracks", "List indexed tracks by folderKey or exact name. Ambiguous names return candidate keys.", Optional: "sourceId folderKey name recursive " + CatalogPage),
        new("duplicates_list", "Report possible duplicates by tags or streamed local bytes. Does not merge or delete. Continue while cursor exists.", Optional: "method includeGrouped " + CatalogPage),
        new("tracks_missing_files", "Report indexed missing files or explicitly verify local files. Continue even on empty pages.", Optional: "verifyLocal " + CatalogPage),
        new("playlists_broken", "Report unavailable occurrences without changing pinned versions.", Optional: "playlistId " + CatalogPage),
        new("library_doctor", "Inspect library health without repairs. Full adds integrity and local file/cache samples. Check each page's health. Persistent jobs require tier 2/write and requestId.", Optional: "scope checks asJob requestId " + CatalogPage)
    ];

    private JsonObject CatalogSchema(string key, string name) => key switch
    {
        "sourceId" => Integer(0, int.MaxValue),
        "musicId" or "playlistId" => Integer(1, int.MaxValue),
        "limit" => Integer(1, 200),
        "cursor" => Text(4096),
        "requestId" => Identifier(),
        "search" => Text(128),
        "name" => Text(512),
        "parent" or "albumKey" or "artistKey" or "folderKey" => Text(96),
        "method" => new() { ["type"] = "string", ["enum"] = Strings("tags", "bytes") },
        "scope" => new() { ["type"] = "string", ["enum"] = Strings("quick", "full") },
        "checks" => ArraySchema(new() { ["type"] = "string", ["enum"] = Strings(CatalogCommand.FullChecks) }, 10),
        "includeGrouped" or "includePath" or "verifyLocal" or "asJob" or "allVersions" or "recursive" => new() { ["type"] = "boolean" },
        _ => throw Invalid()
    };

    private Query BindCatalog(string name, JsonElement args)
    {
        var tool = Catalog.SingleOrDefault(t => t.Name == name) ?? throw Invalid();
        if (args.ValueKind == JsonValueKind.Undefined) args = JsonElement.Parse("{}");
        string TextValue(JsonElement value) => value.ValueKind == JsonValueKind.String ? value.GetString()! : throw Invalid();
        string? Str(string key) => args.TryGetProperty(key, out var v) ? TextValue(v) : null;
        int? Num(string key) => !args.TryGetProperty(key, out var v) ? null :
            v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out int number) ? number : throw Invalid();
        bool Flag(string key) => args.TryGetProperty(key, out var v) &&
            (v.ValueKind is JsonValueKind.True or JsonValueKind.False ? v.GetBoolean() : throw Invalid());
        string[]? checks = args.TryGetProperty("checks", out var node)
            ? node.ValueKind == JsonValueKind.Array && node.GetArrayLength() <= 10
                ? node.EnumerateArray().Select(TextValue).ToArray() : throw Invalid()
            : null;
        string action = tool.Definition.Command;
        var command = new CatalogCommand(action, Num("sourceId"), Num("limit"), Str("cursor"), Num("musicId"),
            Flag("includePath"), Str("search"), Str("name"), Str("albumKey"), Str("artistKey"), Str("parent"),
            Str("folderKey"), Flag("allVersions"), Flag("recursive"), Str("method"), Flag("includeGrouped"),
            Flag("verifyLocal"), Num("playlistId"), Str("scope"), checks, Flag("asJob"));
        return new("catalog", Catalog: command, RequestId: Str("requestId"));
    }
}
