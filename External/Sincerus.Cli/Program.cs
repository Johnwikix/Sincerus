using System.Text.Json;
using System.Text.Json.Serialization;
using SQLitePCL;
using WinUIMusicPlayer.Services;
using WinUIMusicPlayer.Services.Automation;

namespace Sincerus.Cli;

internal sealed record ProbeResult(string Code, int? Schema = null, int? SongSchema = null, string? Source = null);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(ProbeResult))]
internal partial class ProbeJson : JsonSerializerContext;

internal static partial class Program
{
    private static int Main(string[] args)
    {
#if !LIBRARY_PROBE_HARNESS
        if (args is [] or ["--help"] or ["-h"] or ["help"] or ["-?"] or ["/?"])
        {
            PrintUsage();
            return 0;
        }
        if (args is ["--run-library-job", var id]) return Commands.WorkAsync(id).GetAwaiter().GetResult();
        if (args is ["mcp", ..]) return McpServer.RunAsync(args).GetAwaiter().GetResult();
        if (args is not ["library", "probe"]) return Commands.RunAsync(args).GetAwaiter().GetResult();
#endif
        ProbeResult result;
        try { result = Run(args); }
        catch (InvalidDataException ex) { result = new(ex.Message); }
        catch (UnauthorizedAccessException) { result = new("access_denied"); }
        catch (IOException ex) when ((ex.HResult & 0xffff) == 32) { result = new("owner_busy"); }
        catch (IOException) { result = new("storage_error"); }
        catch (DllNotFoundException) { result = new("sqlite_unavailable"); }
        catch (JsonException) { result = new("access_denied"); }

        // 在两个文件句柄与 SQLite 都关闭后才允许 stdout 阻塞。
        Console.WriteLine(JsonSerializer.Serialize(result, ProbeJson.Default.ProbeResult));
        return result.Code switch
        {
            "ok" => 0,
            "invalid_arguments" => 2,
            "access_denied" or "package_required" => 3,
            "owner_busy" => 4,
            "storage_error" or "sqlite_unavailable" => 8,
            _ => 6
        };
    }

#if !LIBRARY_PROBE_HARNESS
    private static void PrintUsage()
    {
        Console.OutputEncoding = System.Text.Encoding.UTF8;
        const string usage = """
            Sincerus Library CLI (sincerus-cli.exe)
            Query, inspect, and organize your local Sincerus library.
            Use --mode auto|online|offline. Auto connects first. Only app start or explicit --launch can start the player.
            Dual actions also work after exit. Live control requires a running player or explicit launch.
            Local playlist, favorite and preferred-version edits accept --dry-run, --if-revision <hash>
            and --request-id <id>. Read with request status. No batch undo. Use the M3U8 preview
            revision for file operations. Favorites import previews until --apply.
            Offline playlist import can scan new files, expand CUE sheets and check complete caches.
            It never downloads playlist URLs. Offline remote scans and live provider requests need --network allow.
            Use jobs get after scans, analysis retries, conversion or device transfers. MTP requires a running player.
            Snapshots use saved data only. A missing grant leaves availability unknown.

            Usage:
              sincerus-cli.exe capabilities [--command "playlists get"] [--available]
              sincerus-cli.exe library status [--mode auto|online|offline]
              sincerus-cli.exe library compact [--dry-run] [--archive-expired] [--prune-orphans] [--vacuum] [--mode auto|online|offline]
              sincerus-cli.exe library probe [offline diagnostic, tier 1+, read]
              sincerus-cli.exe tracks list [--search <text>] [--missing <fields>] [--include-remote] [--genre <t>] [--artist <t>] [--album <t>] [--year-min <y>] [--year-max <y>] [--favorite true|false] [--source-id <0|id>] [--format <ext>] [--min-sample-rate <hz>] [--min-bit-depth <bits>] [--limit <1-100>] [--cursor <token>]
              sincerus-cli.exe lyrics missing [--target <lang>] [--limit <1-100>] [--cursor <token>]
              sincerus-cli.exe lyrics export --music-id <id> [--target <lang>]
              sincerus-cli.exe lyrics original-missing [--limit <1-100>] [--cursor <token>]
              sincerus-cli.exe lyrics audio-export --music-id <id> [--target <language>] [--prepare auto|always|none]
              sincerus-cli.exe batch preview [--target <lang>] --input <file|->
              sincerus-cli.exe batch stage --batch-id <id> --request-id <req> --frame <n> [--target <lang>] --input <file|->
              sincerus-cli.exe batch seal <batchId> --frames <n> --plan-hash <hash> [--chunk-size <1-16>] [--commit-mode chunked|atomic] [--on-conflict pause|skip-conflicts] [--request-id <req>]
              sincerus-cli.exe batch list [--offset <n>] [--limit <1-100>]
              sincerus-cli.exe batch show <batchId> [--offset <n>] [--limit <1-100>]
              sincerus-cli.exe batch status <batchId>
              sincerus-cli.exe batch apply <batchId> --plan-hash <hash> [--request-id <req>]
              sincerus-cli.exe batch resume <batchId> --version <v> --plan-hash <hash> [--request-id <req>]
              sincerus-cli.exe batch pause <batchId> --version <v> [--request-id <req>]
              sincerus-cli.exe batch cancel <batchId> --version <v> [--request-id <req>]
              sincerus-cli.exe batch undo-plan <batchId> [--offset <n>] [--only-music-id <id>] [--only-fields <fields>] [--chunk-size <1-16>] [--commit-mode chunked|atomic] [--on-conflict pause|skip-conflicts]
              sincerus-cli.exe batch undo <batchId> --plan-hash <undoHash> [--only-music-id <id>] [--only-fields <fields>] [--chunk-size <1-16>] [--commit-mode chunked|atomic] [--on-conflict pause|skip-conflicts] [--request-id <req>]
              sincerus-cli.exe request status <requestId>
              Offline writes are limited to general.defaultEntry and general.defaultPlayList.
              Saved settings and static shader checks do not report runtime or GPU state.
              Offline set/reset accepts only general.defaultEntry and general.defaultPlayList, effective at next start.
              sincerus-cli.exe settings list [--category <general|appearance|lyrics|desktopLyrics|audio|dsp>]
              sincerus-cli.exe settings get <key> | --keys <k1,k2,...> [--view live|saved]
              sincerus-cli.exe settings set <key> <value> | --input <file|-> [--dry-run]
              sincerus-cli.exe settings reset <key> | --keys <k1,k2,...> | --category <cat> [--dry-run]
              sincerus-cli.exe playlists list [--search <text>] [--offset <n>] [--limit <1-500>]
              sincerus-cli.exe playlists get <playlistId> [--offset <n>] [--limit <1-500>]
                musicId is the original ID. For exact playback use playback start --music-id <resolvedMusicId> (omitted if unavailable).
              sincerus-cli.exe playlists create --name <name> [--music-ids <id1,id2,...>] [--pin-cue-tracks]
              sincerus-cli.exe playlists rename <playlistId> --name <name>
              sincerus-cli.exe playlists delete <playlistId>
              sincerus-cli.exe playlists reorder --playlist-ids <id1,id2,...>
              sincerus-cli.exe playlists add-tracks <playlistId> --music-ids <id1,id2,...> [--position <n>] [--pin-cue-tracks]
              sincerus-cli.exe playlists remove-tracks <playlistId> [--entry-ids <id1,id2,...>] [--music-ids <id1,id2,...>]
              sincerus-cli.exe playlists reorder-tracks <playlistId> --entry-ids <id1,id2,...>
              sincerus-cli.exe playlists export-m3u8 <playlistId> [--output <path.m3u8>] [--overwrite]
              sincerus-cli.exe playlists import-m3u8 --path <file.m3u8> [--on-conflict skip|replace]
              sincerus-cli.exe playlists import-m3u8 --name <name> --input <file|-> [--base-dir <dir>]
              sincerus-cli.exe playlists remote-list [--source-id <id>] [--network allow]
              sincerus-cli.exe playlists remote-pull --source-id <id> --remote-guids <g1,g2,...> [--account-key <key>] [--network allow]
              sincerus-cli.exe playlists remote-publish <playlistId> --source-id <id> [--network allow]
              sincerus-cli.exe playlists remote-bind <playlistId> --source-id <id> --remote-guid <guid> [--chosen-name <name>] [--network allow]
              sincerus-cli.exe playlists remote-detach <playlistId> --source-id <id> [--remote-guid <guid>] [--account-key <key>] [--network allow]
              sincerus-cli.exe playlists remote-delete <playlistId> --source-id <id> --remote-guid <guid> [--account-key <key>] [--network allow]
                Offline delete requires --snapshot-token T and --account-key K, then --apply --plan-hash H --plan-token T --request-id R.
              sincerus-cli.exe playlists remote-sync --source-id <id> [--push] [--network allow]
              sincerus-cli.exe playback status
              sincerus-cli.exe playback queue-list [--offset <n>] [--limit <1-500>]
              sincerus-cli.exe playback play|pause|toggle|next|previous|queue-clear
                queue_cleared_pause_unconfirmed (exit 5) means the queue was cleared. Check playback status before retrying pause.
              sincerus-cli.exe playback seek <positionMs>
              sincerus-cli.exe playback volume <0-100>
              sincerus-cli.exe playback mode <single|list|random|repeat-off|no-repeat>
              sincerus-cli.exe playback start (--music-id <id> | --playlist-id <id> [--start-entry-id <id>] | --album <name> | --artist <name>)
              sincerus-cli.exe playback queue-add --music-ids <id1,id2,...> [--insert-mode next|end | --position <n>]
              sincerus-cli.exe playback queue-remove --queue-entry-ids <e1,e2,...>
              sincerus-cli.exe playback queue-reorder --queue-entry-ids <e1,e2,...>
              sincerus-cli.exe stats summary [--range 7d|30d|90d|365d|all | --from <YYYY-MM-DD> --to <YYYY-MM-DD>] [--top-n <1-50>]
              sincerus-cli.exe stats report --year <YYYY> [--month <1-12>]
              sincerus-cli.exe stats history [--from <YYYY-MM-DD>] [--to <YYYY-MM-DD>] [--music-id <id>] [--offset <n>] [--limit <1-200>]
              sincerus-cli.exe stats unplayed [--older-than-days <n>] [--genre <text>] [--year-min <YYYY>] [--year-max <YYYY>] [--include-remote] [--offset <n>] [--limit <1-200>]
              sincerus-cli.exe stats audio-profile [--include-remote]
              sincerus-cli.exe favorites list [--search <text>] [--include-remote] [--offset <n>] [--limit <1-500>]
              sincerus-cli.exe favorites add --music-ids <id1,id2,...>
              sincerus-cli.exe favorites remove --music-ids <id1,id2,...>
              sincerus-cli.exe favorites reorder --music-ids <id1,id2,...>
              sincerus-cli.exe favorites export-m3u8 [--output <path.m3u8>] [--overwrite]
              sincerus-cli.exe favorites import-m3u8 --path <file.m3u8> [--apply]
              sincerus-cli.exe versions list [--min-versions <n>] [--search <text>] [--offset <n>] [--limit <1-200>]
              sincerus-cli.exe versions get (<songId> | --music-id <id>)
              sincerus-cli.exe versions set-preferred (<songId> | --music-id <id>) (--preferred-music-id <id> | --clear)
              sincerus-cli.exe shaders list
              sincerus-cli.exe shaders diagnostics [--static]
              sincerus-cli.exe shaders reload
              sincerus-cli.exe shaders get (<shaderId> | --shader-id <id>)
              sincerus-cli.exe shaders select (<shaderId> | --shader-id <id>)
              sincerus-cli.exe shaders set-params (<shaderId> | --shader-id <id>) (--param <key=val>... | --input <file|->)
              sincerus-cli.exe shaders reset-params [<shaderId> | --shader-id <id>] [--keys <k1,k2,...>]
              sincerus-cli.exe maintenance sources
              sincerus-cli.exe maintenance scan-status|analysis-status
              sincerus-cli.exe maintenance cache-stats
              sincerus-cli.exe maintenance scan-trigger [--scope local|remote|all | --folder-id <id> | --source-id <id>] [--request-id R] [--network allow]
                Remote scans offline or with --request-id require --network allow.
              sincerus-cli.exe maintenance sync-status [--source-id <id>] [--view live|saved]
              sincerus-cli.exe maintenance sync-issues [--source-id <id>] [--limit N] [--cursor C]
              sincerus-cli.exe maintenance sync-resolve --source-id <id> --issue-id <id> --resolution <keep-local|use-remote|retry> [--if-revision H]
              sincerus-cli.exe maintenance cache-trim [--scope audio|cli-audio|all] [--dry-run] (offline and preview require cli-audio)
              sincerus-cli.exe mcp [--access read|export|write]

            All commands return UTF-8 JSON (except --help).
            Lyrics proposals accept: lyrics (required LRC), translation (optional LRC),
            pronunciation (optional timestamp-aligned LRC romanization/pinyin/romaji/jyutping).
            Only provide pronunciation when lyrics audio-export reports pronunciationEnabled=true
            and the song language is in pronunciationLanguages; rejected otherwise with
            pronunciation_not_needed or pronunciation_misaligned. With writeFile=true (tier 3),
            exports <stem>_Pronunciation.lrc alongside <stem>.lrc.
            Install the bundled Agent Skill and copy MCP config in:
              Sincerus -> Settings -> General -> Command-line and MCP access
            """;
        const string prefix = "  sincerus-cli.exe ";
        foreach (string line in string.Join('\n', usage, CatalogHelp, ArtHelp, JobsHelp, DiscoveryHelp, SmartHelp, LyricHelp, ControlHelp, TransferHelp).Split('\n'))
        {
            string text = line.TrimEnd();
            if (text.StartsWith(prefix, StringComparison.Ordinal))
            {
                string[] parts = text[prefix.Length..].Split(' ', 3);
                string name = parts[0] is "capabilities" or "convert" ? parts[0] : parts[0] + " " + parts[1].Split('|')[0];
                if (AutomationCommands.IsKnown(name))
                    text += " " + AutomationCommands.Catalog.First(item => item.Command == name).Help;
            }
            Console.WriteLine(text);
        }
    }
#endif

    private static ProbeResult Run(string[] args)
    {
#if LIBRARY_PROBE_HARNESS
        if (args is not ["library", "probe"] and not ["library", "probe", "--hold"]) return new("invalid_arguments");
        // 仅回归构建使用当前夹具目录。正式构建不接受替代路径。
        var location = new LibraryLocation(Path.GetFullPath("preferred"), Path.GetFullPath("fallback"));
#else
        if (args is not ["library", "probe"]) return new("invalid_arguments");
        LibraryLocation location;
        Registration registration;
        try
        {
            if (!Commands.InPackage())
                return new("package_required");
            location = LibraryLocation.ForUser(AutomationIdentity.Local);
            registration = AutomationIdentity.Load(location.Local) ?? throw new UnauthorizedAccessException();
            if (registration.PackageFamily != AutomationIdentity.Family || registration.Access is < 1 or > 2)
                throw new UnauthorizedAccessException();
        }
        catch (InvalidOperationException) { return new("package_required"); }
        catch (System.Runtime.InteropServices.COMException) { return new("package_required"); }
#endif
#if LIBRARY_PROBE_HARNESS
        using var lease = LibraryOwnership.TryAcquireOffline(location);
#else
        using var lease = LibraryOwnership.TryAcquireOffline(location, path =>
        {
            if (registration.PhysicalKey != AutomationIdentity.Key(path)) throw new UnauthorizedAccessException();
        });
#endif
        if (lease is null) return new("owner_busy");
        raw.SetProvider(new SQLite3Provider_e_sqlite3());
        var result = LibraryProbe.Read(lease.ActivePath);
#if LIBRARY_PROBE_HARNESS
        if (args.Length == 3)
        {
            Console.WriteLine("OFFLINE_HELD");
            Console.ReadLine();
        }
#endif
        return result;
    }
}
