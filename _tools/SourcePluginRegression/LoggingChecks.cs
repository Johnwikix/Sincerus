using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.Services;
using WinUIMusicPlayer.Services.RemoteSources;
using WinUIMusicPlayer.Services.SourcePlugins;

namespace SourcePluginRegression;

internal static class LoggingChecks
{
    private const string Analysis = "WinUIMusicPlayer.Services.AudioAnalysis.AudioAnalysisFailureLog";
    private const string Playback = "WinUIMusicPlayer.Services.PlaybackCoordinator";
    private const string Online = "WinUIMusicPlayer.Services.Online.OnlinePlaybackResolver";

    internal static async Task RunAsync(string root)
    {
        var dir = Directory.CreateDirectory(Path.Combine(root, "logging")).FullName;
        using (var fileLogger = ApplicationLogging.CreateFileLogger(dir, Analysis))
        using (var host = Host.CreateDefaultBuilder()
            .ConfigureAppConfiguration((_, config) =>
            {
                config.Sources.Clear();
                config.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["Logging:LogLevel:WinUIMusicPlayer.Services.Online"] = "Trace",
                    ["Logging:LogLevel:WinUIMusicPlayer.Services.SourcePlugins"] = "Debug",
                    ["Logging:LogLevel:WinUIMusicPlayer.Services.Disabled"] = "None"
                });
            })
            .ConfigureLogging((_, logging) => ApplicationLogging.Configure(logging, fileLogger))
            .Build())
        {
            fileLogger.Warning("legacy component");
            var factory = host.Services.GetRequiredService<ILoggerFactory>();
            var playback = factory.CreateLogger(Playback);
            playback.LogDebug("filtered playback");
            playback.LogInformation("playing");
            playback.LogCritical(new InvalidOperationException("test exception"), "shutdown");
            var online = factory.CreateLogger(Online);
            online.LogTrace("lookup");
            online.LogDebug("fallback");
            factory.CreateLogger("Microsoft.Test").LogInformation("filtered framework");
            factory.CreateLogger("System.Test").LogWarning("framework warning");
            factory.CreateLogger("WinUIMusicPlayer.Services.Disabled").LogCritical("filtered category");
            factory.CreateLogger(Analysis).LogWarning("analysis only");
            await ExercisePluginAsync(root, factory.CreateLogger<MusicSourcePluginService>());
        }

        string[] lines = Directory.GetFiles(dir, "WinUIMusicPlayer-*.log").SelectMany(File.ReadAllLines).ToArray();
        string main = string.Join("\n", lines);
        string analysis = string.Join("\n", Directory.GetFiles(dir, "AudioAnalysisFailures-*.log").SelectMany(File.ReadAllLines));
        Check(main.Contains($"[INF] [{Playback}] playing") && main.Contains($"[FTL] [{Playback}] shutdown") &&
            main.Contains("test exception") && main.Contains("[WRN] [System.Test] framework warning") &&
            main.Contains("[WRN] [Serilog] legacy component") && !main.Contains("filtered"),
            "default thresholds, legacy component and exception output");
        Check(main.Contains($"[VRB] [{Online}] lookup") && main.Contains($"[DBG] [{Online}] fallback"),
            "category override survives both logging stages");
        Check(analysis.Contains("analysis only") && !analysis.Contains("playing") && !main.Contains("analysis only"),
            "analysis failures remain isolated");
        string prefix = $"[{typeof(MusicSourcePluginService).FullName}] SourcePlugin[fixture.logs]: ";
        Check(lines.Count(line => line.Contains(prefix)) == 16 &&
            main.Contains("[DBG] " + prefix + "details") && main.Contains("[INF] " + prefix + "route|browse") &&
            main.Contains("[WRN] " + prefix + "one line") && main.Contains("[ERR] " + prefix + "failed"),
            "plugin log levels, compatible messages and shared limit");
        Check(!main.Contains("private") && !main.Contains("abc") && !main.Contains("hidden") &&
            lines.Where(line => line.Contains(prefix)).All(line => line.Split(prefix)[1].Length <= 256),
            "single-line bounded logs redact secrets before truncation and omit URLs and credentials");
    }

    private static async Task ExercisePluginAsync(string root, ILogger logger)
    {
        string parent = Path.Combine(root, "logging-plugins");
        string dir = Directory.CreateDirectory(Path.Combine(parent, "fixture.logs")).FullName;
        File.WriteAllText(Path.Combine(dir, "manifest.json"), """
            {"schemaVersion":3,"minHostVersion":"1.5.0","id":"fixture.logs","version":"1.0.0","entry":"source.js",
             "name":{"default":"Logs"},"catalogMode":"catalog","permissions":{"usesUserBaseUri":true}}
            """);
        File.WriteAllText(Path.Combine(dir, "source.js"), """
            export function authenticate() {}
            export function resolveStream() {}
            export function enumerateCatalog() { return { tracks: [] }; }
            export function probe(ctx) {
              ctx.log.debug("details");
              ctx.log.info("route|browse");
              ctx.log.warn("one\r\nline");
              ctx.log.error("failed");
              ctx.log.info("X".repeat(248) + "private-key");
              ctx.log.info("abc");
              ctx.log.info("https://example.invalid/hidden");
              ctx.log.warn("Authorization: Bearer hidden");
              for (let i = 0; i < 20; i++) ctx.log.info("Y".repeat(400));
              return true;
            }
            """);
        var payload = new SourcePluginScanner(new(2, 0, 0, 0)).Scan(parent).Payloads["fixture.logs"];
        var context = new SourceConnectionContext(
            new WebDavSource { Id = 1, Kind = RemoteSourceKind.Plugin, ProviderId = payload.Descriptor.Id },
            new Dictionary<string, string>(), new Dictionary<string, string> { ["key"] = "private-key", ["pin"] = "abc" },
            "test", "en");
        using var http = new HostHttpProxy();
        using var pool = new JintPluginRuntimePool(http, logger);
        await pool.InvokeRawJsonAsync(payload, "probe", new PluginInvocationEnvelope(), context, default);
    }

    private static void Check(bool ok, string description)
    {
        if (!ok) throw new InvalidOperationException(description);
        Console.WriteLine($"PASS logging {description}");
    }
}
