using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using WinUIMusicPlayer.Services.Automation;

namespace Sincerus.Cli;

internal static partial class Program
{
    private const string ControlHelp = """
  sincerus-cli.exe app status
  sincerus-cli.exe app start [--background] [--wait-ms 1..60000] (starts this package, default 15000 ms)
  sincerus-cli.exe app quit [--wait-ms 1..60000] (normal shutdown, waits for release, never kills the player)
  sincerus-cli.exe playback play [--launch]
  sincerus-cli.exe playback start <target> [--launch]
    --launch permits a background start in auto mode only. Waits for the engine before sending one request.
  sincerus-cli.exe output devices [--backend wasapi|asio]
  sincerus-cli.exe output current
  sincerus-cli.exe output diagnostics
  sincerus-cli.exe output select --device-id K [--output-mode shared|exclusive-event|exclusive-push|asio] [--dry-run]
    Selecting a device may reopen the audio stream. Re-enumerate if its short-lived key expires.
  sincerus-cli.exe dsp presets
  sincerus-cli.exe dsp preset-apply (--id K | --name N) [--dry-run]
  sincerus-cli.exe dsp correction-list [--device-id K]
  sincerus-cli.exe dsp correction-apply (--id K | --name N) [--device-id K] [--dry-run]
  sincerus-cli.exe dsp bypass --enabled true|false [--dry-run]
    enabled=true bypasses DSP. An unconfirmed change may already be saved. Check current state before retrying.
""";
}

internal static partial class Commands
{
    private static (Query, string) ParseControl(string[] args)
    {
        static InvalidDataException Invalid() => new("invalid_arguments");
        var control = new ControlCommand(args[0] + " " + args[1]);
        string mode = "auto";
        HashSet<string> seen = [];
        for (int i = 2; i < args.Length; i++)
        {
            string option = args[i];
            if (!seen.Add(option)) throw Invalid();
            string Next() => ++i < args.Length ? args[i] : throw Invalid();
            if (option == "--json") continue;
            if (option == "--mode") { mode = Next(); continue; }
            control = option switch
            {
                "--background" => control with { Background = true },
                "--wait-ms" when int.TryParse(Next(), NumberStyles.None, CultureInfo.InvariantCulture, out int ms)
                    => control with { WaitMs = ms },
                "--dry-run" => control with { DryRun = true },
                "--backend" => control with { Backend = Next() },
                "--device-id" => control with { DeviceId = Next() },
                "--output-mode" => control with { OutputMode = Next() },
                "--id" => control with { Id = Next() },
                "--name" => control with { Name = Next() },
                "--enabled" => control with { Enabled = Next() switch { "true" => true, "false" => false, _ => throw Invalid() } },
                _ => throw Invalid()
            };
        }
        var query = new Query("control", Control: control);
        AutomationCommands.Describe(query);
        return (query, mode);
    }
}

internal sealed partial class McpTools
{
    private static Tool[] ControlTools =>
    [
        new("app_status", "Check this session's player, automation readiness and engine readiness without starting it."),
        new("app_start", "Start this package's player. Background mode suppresses initial activation. Existing windows are unchanged.", Optional: "background waitMs"),
        new("app_quit", "Request normal shutdown, refusing active edits. Wait for resource release. Never kills the process.", Optional: "waitMs"),
        new("output_devices", "Enumerate active output endpoints with temporary selection keys and generation.", Optional: "backend"),
        new("output_current", "Compare requested settings with the confirmed client stream and shared mix."),
        new("output_diagnostics", "Read observed audio path formats, changes and unknown stages for the current playback."),
        new("output_select", "Select a freshly verified endpoint. May reopen the stream. Preview with dryRun.", "deviceId", "outputMode dryRun"),
        new("dsp_presets", "List quick effects and scene equalizers. Offline selection reflects saved preferences."),
        new("dsp_preset_apply", "Apply a quick preset by id or unique name. Preview all affected controls with dryRun.", Optional: "id name dryRun"),
        new("dsp_correction_list", "List named curves, managed IR availability and device bindings without file paths.", Optional: "deviceId"),
        new("dsp_correction_apply", "Apply by id or unique name to the current output, or update only one device binding.", Optional: "id name deviceId dryRun"),
        new("dsp_bypass", "Set enabled=true to bypass DSP, preserving module settings. Bitstreams can force bypass.", "enabled", "dryRun")
    ];

    private static JsonObject ControlSchema(string key, string name) => key switch
    {
        "id" or "name" or "deviceId" => Text(128),
        "waitMs" => Integer(1, 60000),
        "backend" => new() { ["type"] = "string", ["enum"] = Strings("wasapi", "asio") },
        "outputMode" => new() { ["type"] = "string", ["enum"] = Strings("shared", "exclusive-event", "exclusive-push", "asio") },
        "dryRun" or "enabled" or "background" => new() { ["type"] = "boolean" },
        _ => throw Invalid()
    };

    private static Query BindControl(string name, JsonElement args)
    {
        JsonElement Field(string key) => args.ValueKind == JsonValueKind.Object && args.TryGetProperty(key, out var v) ? v : default;
        string? Value(string key) => Field(key) switch
        {
            { ValueKind: JsonValueKind.Undefined } => null,
            { ValueKind: JsonValueKind.String } v => v.GetString(),
            _ => throw Invalid()
        };
        bool? Flag(string key) => Field(key).ValueKind switch
        {
            JsonValueKind.Undefined => null,
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            _ => throw Invalid()
        };
        int? wait = Field("waitMs") switch
        {
            { ValueKind: JsonValueKind.Undefined } => null,
            { ValueKind: JsonValueKind.Number } v when v.TryGetInt32(out var ms) => ms,
            _ => throw Invalid()
        };
        return new("control", Control: new(AutomationCommands.ForTool(name).Command, Flag("background"), wait,
            Value("backend"), Value("deviceId"), Value("outputMode"), Value("id"), Value("name"),
            Flag("enabled"), Flag("dryRun")));
    }
}
