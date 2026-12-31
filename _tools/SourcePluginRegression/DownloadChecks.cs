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

internal static class DownloadChecks
{
    internal static async Task RunAsync(string tempRoot, string repoRoot)
    {
        using var proxy = new HostHttpProxy();
        using var pool = new JintPluginRuntimePool(proxy, NullLogger.Instance);
        var scanner = new SourcePluginScanner(new Version(2, 0, 0, 0));
        string root = Path.Combine(tempRoot, "downloads");
        const string options = """
            export function getDownloadOptions(ctx, input) {
              if (input.reason !== "download") ctx.fail("PluginInvalid");
              if (input.trackId === "none") return [];
              if (input.trackId === "duplicate") return ["hq", "HQ"];
              return ["hq", "standard"];
            }
            """;
        const string resolve = """
            export async function resolveDownload(ctx, input) {
              const id = input.trackId, quality = input.preferredQuality;
              if (id === "missing") return null;
              if (id === "undefined") return;
              if (id === "serialized") return { toJSON() { return null; } };
              if (id === "denied") ctx.fail("AuthenticationFailed");
              const result = { id, quality, extension: "mp3", url: "/file" };
              if (id === "mismatch") result.id = "other";
              if (id === "downgraded") result.quality = "standard";
              if (id === "noextension") delete result.extension;
              if (id === "radio") result.isLiveStream = true;
              if (id === "hls") result.isHls = true;
              if (id === "playlist") result.url = "/index.m3u8?token=mock";
              return result;
            }
            """;
        void Fixture(string id, string mode, string exports, bool enabled = true)
        {
            var dir = Directory.CreateDirectory(Path.Combine(root, id));
            string caps = enabled ? "\"download\":true" : "";
            if (mode == "ondemand") caps += ",\"onDemand\":{\"browse\":true}";
            File.WriteAllText(Path.Combine(dir.FullName, "manifest.json"), $$$"""
                {"schemaVersion":3,"minHostVersion":"1.5.0","id":"{{{id}}}","version":"1.0.0","name":{"default":"Test"},
                 "entry":"source.js","catalogMode":"{{{mode}}}","permissions":{"usesUserBaseUri":true},
                 "capabilities":{ {{{caps}}} }}
                """);
            File.WriteAllText(Path.Combine(dir.FullName, "source.js"), """
                export function probe() {}
                export function authenticate() { return {}; }
                export function enumerateCatalog() {}
                export function browse() {}
                export function resolveByMetadata() {}
                export function resolveStream(ctx) { ctx.fail("PluginInvalid"); }
                """ + exports);
        }

        Fixture("mock.catalog", "catalog", options + resolve);
        Fixture("mock.online", "ondemand", options + resolve);
        Fixture("mock.disabled", "catalog", options + resolve, false);
        Fixture("mock.resolver", "resolver", options + resolve);
        Fixture("mock.missingoptions", "catalog", resolve);
        Fixture("mock.missingresolve", "catalog", options);
        var plugins = scanner.Scan(root).Payloads;
        if (plugins.Count != 3 || !plugins["mock.online"].Descriptor.Capabilities.Download ||
            plugins["mock.disabled"].Descriptor.Capabilities.Download)
            throw new Exception("Unexpected download plugin acceptance.");
        var disabled = new JintMusicSourceProvider(plugins["mock.disabled"], pool, proxy);
        var old = await disabled.AuthenticateAsync(Context(disabled, "http://127.0.0.1/"), default);
        await RejectAsync(() => disabled.GetDownloadOptionsAsync(old, "test", default), "SourceUnavailable");
        var mock = new JintMusicSourceProvider(plugins["mock.catalog"], pool, proxy);
        var session = await mock.AuthenticateAsync(Context(mock, "http://127.0.0.1/"), default);
        if (await mock.GetDownloadOptionsAsync(session, "ok", default) is not ["hq", "standard"] ||
            await mock.GetDownloadOptionsAsync(session, "none", default) is not [] ||
            await mock.ResolveDownloadAsync(session, "missing", "hq", default) is not null ||
            await mock.ResolveDownloadAsync(session, "ok", "standard", default) is not { Quality: "standard" })
            throw new Exception("Unexpected download options or resolution.");
        await RejectAsync(() => mock.GetDownloadOptionsAsync(session, "duplicate", default));
        await RejectAsync(() => mock.ResolveDownloadAsync(session, "denied", "hq", default), "AuthenticationFailed");
        foreach (string id in new[] { "undefined", "serialized", "mismatch", "downgraded", "noextension", "radio", "hls", "playlist" })
            await RejectAsync(() => mock.ResolveDownloadAsync(session, id, "hq", default));

        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        await using var app = builder.Build();
        int requests = 0;
        app.MapPost("/api/fs/get", async (HttpContext http) =>
        {
            using var body = await JsonDocument.ParseAsync(http.Request.Body);
            if (body.RootElement.GetProperty("path").GetString() != "/目录/声音.flac" ||
                body.RootElement.GetProperty("password").GetString() != "test" ||
                http.Request.Headers.Authorization.ToString() != "fixture")
                return Results.StatusCode(403);
            return Results.Content(++requests == 2 ? """{"code":403}""" :
                """{"code":200,"data":{"is_dir":false,"name":"声音.flac","size":4,"raw_url":"/file"}}""", "application/json");
        });
        app.MapGet("/file", (HttpContext http) => http.Request.Headers.ContainsKey("Authorization") ||
            http.Request.Headers.ContainsKey("Range") ? Results.BadRequest() : Results.Bytes("test"u8.ToArray()));
        await app.StartAsync();
        try
        {
            var sample = scanner.Scan(Path.Combine(repoRoot, "docs", "SourcePluginSamples")).Payloads["openlist"];
            var open = new JintMusicSourceProvider(sample, pool, proxy);
            var context = Context(open, app.Urls.First() + "/");
            var user = await open.AuthenticateAsync(context, default);
            const string path = "/目录/声音.flac";
            if (await open.GetDownloadOptionsAsync(user, path, default) is not ["original"])
                throw new Exception("OpenList did not offer original.");
            await RejectAsync(() => open.ResolveDownloadAsync(user, path, "original", default), "AuthenticationFailed");
            var media = await open.ResolveDownloadAsync(user, path, "original", default);
            if (media is not { Extension: "flac", Quality: "original", Length: 4 } || requests != 3)
                throw new Exception("OpenList did not refresh the original file.");
            var other = await open.AuthenticateAsync(context, default);
            await RejectAsync(() => open.OpenDownloadAsync(other, media, default), "SourceUnavailable");
            await RejectAsync(() => open.OpenDownloadAsync(user, media with { }, default), "SourceUnavailable");
            await using var response = await open.OpenDownloadAsync(user, media, default);
            var bytes = new byte[4];
            await response.Stream.ReadExactlyAsync(bytes);
            if (!bytes.AsSpan().SequenceEqual("test"u8)) throw new Exception("Unexpected content.");
            await RejectAsync(() => open.OpenDownloadAsync(user, media, default), "SourceUnavailable");
        }
        finally { await app.StopAsync(); }
        Console.WriteLine("PASS download exports, authorization, quality, identity and OpenList original file");
    }

    private static SourceConnectionContext Context(IMusicSourceProvider provider, string url) =>
        new(new WebDavSource { Id = 25, Kind = RemoteSourceKind.Plugin, ProviderId = provider.Descriptor.Id,
                BaseUri = url, ApprovedPermissionsHash = provider.Descriptor.PermissionsHash },
            new Dictionary<string, string> { ["authMode"] = "token" },
            new Dictionary<string, string> { ["token"] = "fixture", ["folderPassword"] = "test" }, "test", "en");

    private static async Task RejectAsync(Func<Task> action, string code = "InvalidDirectoryResponse")
    {
        try { await action(); }
        catch (WebDavException ex) when (ex.Code == code) { return; }
        throw new Exception("Expected " + code);
    }
}
