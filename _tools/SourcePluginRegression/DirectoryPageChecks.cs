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

internal static class DirectoryPageChecks
{
    internal static async Task RunAsync(string tempRoot, string repoRoot)
    {
        using var proxy = new HostHttpProxy();
        using var pool = new JintPluginRuntimePool(proxy, NullLogger.Instance);
        var scanner = new SourcePluginScanner(new Version(2, 0, 0, 0));
        string root = Path.Combine(tempRoot, "pagechecks");
        var fixture = Directory.CreateDirectory(Path.Combine(root, "mock.pages"));
        File.WriteAllText(Path.Combine(fixture.FullName, "manifest.json"), """
            {"schemaVersion":3,"minHostVersion":"1.5.0","id":"mock.pages","version":"1.0.0","name":{"default":"Mock pages"},
             "entry":"source.js","catalogMode":"catalog","permissions":{"usesUserBaseUri":true},
             "capabilities":{"covers":false}}
            """);
        File.WriteAllText(Path.Combine(fixture.FullName, "source.js"), """
            export function authenticate() { return {}; }
            export function probe() { return { ok: true }; }
            export function resolveStream() { return null; }
            export function enumerateCatalog(ctx, input) {
              if (input.cursor) return JSON.parse(ctx.config.last);
              return { tracks: [{ id: 'one' }], nextCursor: 'two' };
            }
            export function listDirectory(ctx, input) {
              if (input.cursor) return JSON.parse(ctx.config.last);
              return { entries: [{ name: 'one.wav', isDirectory: false }], nextCursor: 'two' };
            }
            """);
        var mock = new JintMusicSourceProvider(scanner.Scan(root).Payloads["mock.pages"], pool, proxy);
        var source = new WebDavSource { Id = 21, Kind = RemoteSourceKind.Plugin, ProviderId = "mock.pages", BaseUri = "http://127.0.0.1/",
            ApprovedPermissionsHash = mock.Descriptor.PermissionsHash };
        foreach (string last in new[] { "null", "{}", """{"entries":[null],"tracks":[null]}""",
            """{"entries":[{"name":" "}],"tracks":[{"id":""}]}""", """{"entries":[],"tracks":[],"nextCursor":"two"}""" })
        {
            var session = await mock.AuthenticateAsync(Context(source, last), default);
            await ExpectInvalidAsync(mock.EnumerateAsync(session, default), last);
            await ExpectInvalidAsync(mock.ListDirectoryAsync(session, "/", default), last);
        }

        var missingType = await mock.AuthenticateAsync(Context(source, """{"entries":[{"name":"folder"}]}"""), default);
        await ExpectInvalidAsync(mock.ListDirectoryAsync(missingType, "/", default), "missing isDirectory");

        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        await using var app = builder.Build();
        string first = string.Join(",", Enumerable.Range(1, 200).Select(i => $$"""{"name":"{{i}}.wav","is_dir":false}"""));
        string response = "";
        app.MapPost("/api/fs/list", async (HttpContext http) =>
        {
            using var body = await JsonDocument.ParseAsync(http.Request.Body);
            int page = body.RootElement.GetProperty("page").GetInt32();
            string path = body.RootElement.GetProperty("path").GetString()!;
            string payload = path == "/paged" && page == 1
                ? $$$"""{"code":200,"data":{"total":201,"content":[{{{first}}}]}}"""
                : response;
            return Results.Content(payload, "application/json");
        });
        await app.StartAsync();
        try
        {
            var payload = scanner.Scan(Path.Combine(repoRoot, "docs", "SourcePluginSamples")).Payloads["openlist"];
            var openList = new JintMusicSourceProvider(payload, pool, proxy);
            source = new WebDavSource { Id = 22, Kind = RemoteSourceKind.Plugin, ProviderId = "openlist", BaseUri = app.Urls.First() + "/",
                ApprovedPermissionsHash = openList.Descriptor.PermissionsHash };
            var session = await openList.AuthenticateAsync(Context(source), default);
            foreach (var invalid in new[] { "{}", """{"code":200}""", """{"code":200,"data":{"total":1,"content":null}}""",
                """{"code":200,"data":{"total":2,"content":[{"name":"a.wav","is_dir":false}]}}""",
                """{"code":200,"data":{"total":1,"content":[{}]}}""" })
            {
                response = invalid;
                await ExpectInvalidAsync(openList.ListDirectoryAsync(session, "/", default), invalid);
            }
            foreach (var empty in new[] { "[]", "null" })
            {
                response = $$$"""{"code":200,"data":{"total":0,"content":{{{empty}}}}}""";
                await foreach (var entry in openList.ListDirectoryAsync(session, "/", default))
                    throw new Exception($"Expected empty directory, got {entry.Name}.");
            }
            foreach (var invalid in new[] { """{"code":200,"data":{"total":200,"content":[]}}""",
                """{"code":200,"data":{"total":201,"content":[]}}""",
                """{"code":200,"data":{"total":201,"content":[{"name":"2.wav","is_dir":false}]}}""" })
            {
                response = invalid;
                await ExpectInvalidAsync(openList.ListDirectoryAsync(session, "/paged", default), invalid);
            }
            response = """{"code":200,"data":{"total":201,"content":[{"name":"201.wav","is_dir":false,"etag":"\"media\""}]}}""";
            var entries = new List<RemoteTreeEntry>();
            await foreach (var entry in openList.ListDirectoryAsync(session, "/paged", default)) entries.Add(entry);
            if (entries.Count != 201 || entries[^1].ETag != "\"media\"" || entries[0].ETag.Length != 0)
                throw new Exception("OpenList skipped the final page or changed the validator.");
            using var cancel = new CancellationTokenSource();
            await using var reader = openList.ListDirectoryAsync(session, "/paged", cancel.Token).GetAsyncEnumerator();
            if (!await reader.MoveNextAsync()) throw new Exception("Empty first page.");
            cancel.Cancel();
            try
            {
                await reader.MoveNextAsync();
                throw new Exception("Cancelled enumeration returned successfully.");
            }
            catch (OperationCanceledException) when (cancel.IsCancellationRequested) { }
        }
        finally { await app.StopAsync(); }
        Console.WriteLine("PASS malformed and repeated pages, OpenList total, tail, cancellation and empty mounts");
    }

    private static SourceConnectionContext Context(WebDavSource source, string last = "") =>
        new(source, new Dictionary<string, string> { ["last"] = last, ["authMode"] = "guest" },
            new Dictionary<string, string>(), "test", "en");

    private static async Task ExpectInvalidAsync<T>(IAsyncEnumerable<T> items, string scenario)
    {
        try
        {
            await foreach (var item in items) { }
            throw new Exception("Invalid page completed successfully: " + scenario);
        }
        catch (WebDavException ex) when (ex.Code == "InvalidDirectoryResponse") { }
    }
}
