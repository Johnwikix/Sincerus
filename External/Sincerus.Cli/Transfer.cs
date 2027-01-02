using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using WinUIMusicPlayer.Services.Automation;

namespace Sincerus.Cli;

internal static partial class Commands
{
    private static (Query, string) ParseTransfer(string[] args)
    {
        static InvalidDataException Invalid() => new("invalid_arguments");
        static int Number(string value) => int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out int n)
            ? n : throw Invalid();
        static string Full(string path) => string.IsNullOrWhiteSpace(path) || path.Split('/', '\\').Contains("..")
            ? throw Invalid() : Path.GetFullPath(path);

        bool convert = args[0] == "convert";
        if (!convert && args.Length < 2) throw Invalid();
        var command = new TransferCommand(convert ? "convert" : $"devices {args[1]}");
        var options = new HashSet<string>(StringComparer.Ordinal);
        string mode = "auto";
        string? request = null;
        for (int i = convert ? 1 : 2; i < args.Length; i++)
        {
            string option = args[i];
            if (!options.Add(option)) throw Invalid();
            string Next() => ++i < args.Length && !args[i].StartsWith("--", StringComparison.Ordinal) ? args[i] : throw Invalid();
            switch (option)
            {
                case "--mode": mode = Next(); continue;
                case "--request-id": request = Next(); continue;
                case "--json": continue;
            }
            command = option switch
            {
                "--music-id" => command with { MusicId = Number(Next()) },
                "--music-ids" => command with { MusicIds = Next().Split(',').Select(Number).ToArray() },
                "--playlist-id" => command with { PlaylistId = Number(Next()) },
                "--device-id" => command with { DeviceId = Next() },
                "--format" => command with { Format = Next() },
                "--bitrate" => command with { Bitrate = Number(Next()) },
                "--metadata" => command with { Metadata = Next() },
                "--on-conflict" => command with { OnConflict = Next() },
                "--lyrics" => command with { Lyrics = Next() },
                "--fallback" => command with { Fallback = Next() },
                "--output" => command with { Output = Full(Next()) },
                "--output-dir" => command with { OutputDir = Full(Next()) },
                "--apply" => command with { Apply = true },
                "--plan-hash" => command with { PlanHash = Next() },
                "--plan-token" => command with { PlanToken = Next() },
                _ => throw Invalid()
            };
        }
        if (mode is not ("auto" or "offline" or "online")) throw Invalid();
        var query = new Query("transfer", RequestId: request, Transfer: command);
        AutomationCommands.Describe(query);
        return (query, mode);
    }
}

internal sealed partial class McpTools
{
    private const string SyncOptions = "playlistId musicIds format bitrate lyrics fallback";
    private static Tool[] TransferTools =>
    [
        new("convert", "Preview local conversion. Choose musicId with output or musicIds/playlistId with outputDir (up to 500). AAC/ALAC use .m4a. Lossy bitrate in kbps, default 320. Tier 3 apply creates external files without overwriting. Follow jobs_get." + PlanHelp,
            "format", "musicId musicIds playlistId output outputDir bitrate metadata onConflict apply planHash planToken requestId"),
        new("devices_list", "List connected removable volumes and available storage areas. MTP requires the player. These IDs cannot select audio outputs."),
        new("devices_scan", "Read MUSIC only, update the app index as a job. Never modifies device files. MTP requires the player.", "deviceId requestId"),
        new("devices_sync_preview", "Preview one-way sends from playlistId or musicIds (up to 500). Defaults to original, no sidecars and no fallback. MTP requires the player.", "deviceId", SyncOptions),
        new("devices_sync", "Tier 3. Apply devices_sync_preview with identical parameters. Writes new files only, never deletes or overwrites. MTP requires the player. Follow jobs_get.", "deviceId apply planHash planToken requestId", SyncOptions)
    ];

    private static JsonObject TransferSchema(string key, string name)
    {
        static JsonObject Choice(params string[] values) => new() { ["type"] = "string", ["enum"] = Strings(values) };
        return key switch
        {
            "deviceId" => Text(69),
            "format" => name == "convert" ? Choice("wav", "mp3", "flac", "alac", "aac", "ogg", "opus")
                : Choice("original", "wav", "mp3", "flac", "alac", "aac", "ogg", "opus"),
            "output" or "outputDir" => Text(32767),
            "bitrate" => Integer(6, 512),
            "metadata" => Choice("preserve", "basic", "none"),
            "lyrics" => Choice("none", "original", "all"),
            "fallback" => Choice("fail", "original"),
            "onConflict" => Choice("fail", "skip"),
            "musicId" or "playlistId" => Integer(1, int.MaxValue),
            "musicIds" => ArraySchema(Integer(1, int.MaxValue), TransferCommand.Maximum),
            "apply" => new() { ["type"] = "boolean" },
            "planHash" => Hash(),
            "planToken" => Text(2048),
            "requestId" => Identifier(),
            _ => throw Invalid()
        };
    }

    private static Query BindTransfer(string name, JsonElement args)
    {
        JsonElement Field(string key) => args.ValueKind == JsonValueKind.Object && args.TryGetProperty(key, out var v) ? v : default;
        string? TextValue(string key) => Field(key) switch
        {
            { ValueKind: JsonValueKind.Undefined } => null,
            { ValueKind: JsonValueKind.String } v => v.GetString(),
            _ => throw Invalid()
        };
        static int Positive(JsonElement value) => value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out int n)
            && n > 0 ? n : throw Invalid();
        int? Number(string key) => Field(key).ValueKind == JsonValueKind.Undefined ? null : Positive(Field(key));
        int[]? ids = Field("musicIds") switch
        {
            { ValueKind: JsonValueKind.Undefined } => null,
            { ValueKind: JsonValueKind.Array } v when v.GetArrayLength() <= TransferCommand.Maximum =>
                v.EnumerateArray().Select(Positive).ToArray(),
            _ => throw Invalid()
        };
        bool apply = Field("apply").ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False or JsonValueKind.Undefined => false,
            _ => throw Invalid()
        };
        var command = new TransferCommand(AutomationCommands.ForTool(name).Command, Number("musicId"), ids,
            Number("playlistId"), TextValue("output"), TextValue("outputDir"), TextValue("format"), Number("bitrate"),
            TextValue("metadata"), TextValue("onConflict"), TextValue("deviceId"), TextValue("lyrics"), TextValue("fallback"),
            apply, TextValue("planHash"), TextValue("planToken"));
        return new Query("transfer", RequestId: TextValue("requestId"), Transfer: command);
    }
}

internal static partial class Program
{
    private const string TransferHelp = """
  sincerus-cli.exe convert (--music-id M --output F | (--music-ids A,B | --playlist-id P) --output-dir D)
      --format wav|flac|alac|mp3|aac|ogg|opus [--bitrate KBPS] [--metadata preserve|basic|none] [--on-conflict fail|skip]
  sincerus-cli.exe devices list
  sincerus-cli.exe devices scan --device-id D --request-id R
  sincerus-cli.exe devices sync-preview --device-id D (--music-ids A,B | --playlist-id P) [OPTIONS]
  sincerus-cli.exe devices sync --device-id D (--music-ids A,B | --playlist-id P) [OPTIONS] --apply --plan-hash H --plan-token T --request-id R
  OPTIONS: --format original|wav|flac|alac|mp3|aac|ogg|opus --bitrate KBPS --lyrics none|original|all --fallback fail|original
  Dual mode. MTP online only. Tier 1 lists devices. Tier 2 previews and scans. Tier 3 applies external writes.
  Repeat convert or sync-preview (as sync) with --apply --plan-hash H --plan-token T --request-id R. Check jobs get.
  Local media only, up to 500. No overwrite or device deletions. Use .m4a for AAC/ALAC. Lossy default 320 kbps.
  OGG kbps 96/128/160/192/224/256/320 map to quality 2/4/5/7/8/8/9. USB defaults original, no lyrics, fail on encode error.
""";
}
