using System.Diagnostics;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.Services.RemoteSources;
using WinUIMusicPlayer.Services.SourcePlugins;
using WinUIMusicPlayer.Services.WebDav;

namespace SourcePluginRegression;

internal static class LxAdapterChecks
{
    private static SourceConnectionContext Context(MusicSourceProviderDescriptor descriptor, string baseUri = "") =>
        new(new WebDavSource { Id = 1, ProviderId = descriptor.Id, Kind = RemoteSourceKind.Plugin, BaseUri = baseUri,
            ApprovedPermissionsHash = descriptor.PermissionsHash },
            new Dictionary<string, string>(), new Dictionary<string, string>(), "fixture", "en");

    // Explicit developer diagnostic for reviewed packages. No destination, secrets,
    // user configuration or playback request is supplied to the original scripts.
    internal static async Task<int> PreflightAsync(string root)
    {
        var scan = new SourcePluginScanner(new Version(2, 0)).Scan(root);
        int passed = 0;
        foreach (var descriptor in scan.Descriptors)
        {
            if (!descriptor.Id.StartsWith("lx.", StringComparison.Ordinal) ||
                !scan.Payloads.TryGetValue(descriptor.Id, out var payload))
            {
                Console.WriteLine($"{descriptor.Id}: {descriptor.Status}");
                continue;
            }
            using var http = new HostHttpProxy();
            using var pool = new JintPluginRuntimePool(http, NullLogger.Instance);
            var denied = new MusicSourcePermissions(false, false, [], false, []);
            var provider = new JintMusicSourceProvider(payload with { Descriptor = descriptor with { Permissions = denied } }, pool, http);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            try
            {
                var session = await provider.AuthenticateAsync(Context(provider.Descriptor), timeout.Token);
                await provider.ProbeAsync(session, timeout.Token);
                Console.WriteLine($"{descriptor.Id}: offline initialization passed");
                passed++;
            }
            catch (WebDavException ex) { Console.WriteLine($"{descriptor.Id}: {ex.Code}"); }
            catch (OperationCanceledException) { Console.WriteLine($"{descriptor.Id}: timed out"); }
        }
        Console.WriteLine($"Offline LX initialization: {passed}/{scan.Descriptors.Count}");
        return passed > 0 && passed == scan.Descriptors.Count ? 0 : 1;
    }

    internal static async Task RunAsync(string tempRoot, string repoRoot)
    {
        string tool = Path.Combine(repoRoot, "_tools", "LxSource");
        string demo = Path.Combine(tool, "example");
        string directory = Directory.CreateDirectory(Path.Combine(tempRoot, "LX 测试")).FullName;
        string script = Path.Combine(directory, "示例 source.js");
        File.Copy(Path.Combine(demo, "test-source.js"), script);
        foreach (bool catalog in new[] { false, true })
        {
            var start = new ProcessStartInfo("pwsh") { UseShellExecute = false, CreateNoWindow = true };
            foreach (string arg in new[] { "-NoProfile", "-NonInteractive", "-File", Path.Combine(tool, "Import-LxSource.ps1"),
                "-ScriptPath", script, "-OutputRoot", directory, "-Name", catalog ? "catalog" : "lookup", "-UseOwnServer", "-Reviewed" })
                start.ArgumentList.Add(arg);
            if (catalog)
            {
                start.ArgumentList.Add("-Catalog");
                start.ArgumentList.Add(Path.Combine(demo, "tracks.json"));
            }
            using var process = Process.Start(start) ?? throw new Exception("Failed to start LX converter.");
            await process.WaitForExitAsync();
            if (process.ExitCode != 0) throw new Exception("LX conversion failed.");
        }

        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        await using var app = builder.Build();
        byte[] bytes = "RIFF fixture audio response"u8.ToArray();
        int requests = 0;
        app.MapGet("/route.json", () =>
        {
            Interlocked.Increment(ref requests);
            return Results.Text("""{"url":"test_tone.wav"}""", "application/json");
        });
        app.MapGet("/test_tone.wav", () => Results.Bytes(bytes, enableRangeProcessing: true));
        await app.StartAsync();
        try
        {
            string url = app.Urls.Single().TrimEnd('/') + "/";
            var scan = new SourcePluginScanner(new Version(2, 0)).Scan(directory);
            if (scan.Payloads.Count != 2) throw new Exception("Expected two generated plugins.");
            using var http = new HostHttpProxy();
            using var pool = new JintPluginRuntimePool(http, NullLogger.Instance);
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            var ct = deadline.Token;
            foreach (var (id, payload) in scan.Payloads)
            {
                var provider = new JintMusicSourceProvider(payload, pool, http);
                var session = await provider.AuthenticateAsync(Context(provider.Descriptor, url), ct);
                int before = requests;
                await provider.ProbeAsync(session, ct);
                if (requests != before) throw new Exception("LX probe must be offline.");
                ResolvedMediaStream? stream;
                if (payload.Descriptor.CatalogMode == SourceCatalogMode.Resolver)
                {
                    var query = new OnlineStreamMetadataQuery("Local tone", "Fixture");
                    if (await provider.ResolveByMetadataAsync(session, query, ct) is not null || requests != before)
                        throw new Exception("Metadata without an explicit platform ID must not issue requests.");
                    stream = await provider.ResolveByMetadataAsync(session, query with { PlatformHint = "kw", ExternalIdHint = "test001" }, ct);
                }
                else
                {
                    var page = await provider.SearchAsync(session, "Fixture Local tone", "track", null, 10, ct);
                    var item = page.Items.Single();
                    if (item.Id != "kw:test001" || item.Artist != "Fixture")
                        throw new Exception("Unexpected LX search result.");
                    var restored = await provider.GetTrackAsync(session, item.Id, ct);
                    if (restored?.ExtraMetaJson != item.ExtraMetaJson)
                        throw new Exception("Track lookup lost LX identifiers.");
                    using var metadata = JsonDocument.Parse(item.ExtraMetaJson);
                    var hint = metadata.RootElement.GetProperty("lx");
                    if (hint.GetProperty("source").GetString() != "kw" || hint.GetProperty("id").GetString() != "test001")
                        throw new Exception("Missing explicit LX fallback hints.");
                    stream = await provider.ResolveStreamAsync(session, item.Id, "128k", item.ExtraMetaJson, "play", ct);
                }
                if (stream is null || requests != before + 1) throw new Exception("LX callback did not resolve exactly once.");
                await using var response = await provider.OpenResolvedMediaAsync(session, stream, 0, 3, true, ct);
                byte[] header = new byte[4];
                await response.Stream.ReadExactlyAsync(header, ct);
                if (response.Message.StatusCode != System.Net.HttpStatusCode.PartialContent ||
                    !header.AsSpan().SequenceEqual("RIFF"u8)) throw new Exception("LX media Range mismatch.");
            }
        }
        finally { await app.StopAsync(); }
        Console.WriteLine("PASS LX local conversion, offline initialization, catalog search, resolver hints, HTTP and media Range");
    }
}
