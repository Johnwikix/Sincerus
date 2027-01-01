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
                export function resolveStream(ctx, input) {
                  const media = { url: "/media", extension: "mp3" };
                  if (input.trackId === "method") media.method = "POST";
                  if (input.trackId === "mime") media.mimeType = "application/vnd.apple.mpegurl";
                  if (input.trackId === "flag") media.isHls = true;
                  if (input.trackId === "path") media.url = "/audio.m3u8?t=1";
                  return media;
                }
                """ + exports);
        }

        Fixture("mock.catalog", "catalog", options + resolve);
        Fixture("mock.online", "ondemand", options + resolve);
        Fixture("mock.disabled", "catalog", options + resolve, false);
        Fixture("mock.resolver", "resolver", options + resolve);
        Fixture("mock.missingoptions", "catalog", resolve);
        Fixture("mock.missingresolve", "catalog", options);
        var wrapper = Directory.CreateDirectory(Path.Combine(root, "wrapper")).FullName;
        Directory.Move(Path.Combine(root, "mock.catalog"), Path.Combine(wrapper, "mock.catalog"));
        var plugins = scanner.Scan(root).Payloads;
        if (plugins.Count != 3 || !plugins["mock.online"].Descriptor.Capabilities.Download ||
            plugins["mock.disabled"].Descriptor.Capabilities.Download)
            throw new Exception("Unexpected download plugin acceptance.");
        var disabled = new JintMusicSourceProvider(plugins["mock.disabled"], pool, proxy);
        var old = await disabled.AuthenticateAsync(Context(disabled, "http://127.0.0.1/"), default);
        await RejectAsync(() => disabled.GetDownloadOptionsAsync(old, "test", default), "SourceUnavailable");
        var mock = new JintMusicSourceProvider(plugins["mock.catalog"], pool, proxy);
        var nestedSource = Context(mock, "http://127.0.0.1/").Source;
        var store = PluginDownloadStore.For(nestedSource, mock.Descriptor, "track")!;
        await store.SaveFolderAsync(root);
        string file = Path.Combine(tempRoot, "download.bin");
        File.WriteAllBytes(file, new byte[16]);
        store.Remember(file);
        if (!File.Exists(Path.Combine(root, ".state", "downloads", "plugin-mock.catalog-v1", "folder.txt")) ||
            Directory.Exists(Path.Combine(wrapper, ".state"))) throw new Exception("Nested state is inside the package");
        Directory.Move(Path.Combine(wrapper, "mock.catalog"), Path.Combine(root, "mock.catalog"));
        var flat = scanner.Scan(root).Payloads["mock.catalog"].Descriptor;
        var restored = PluginDownloadStore.For(nestedSource, flat, "track")!;
        using (var reopened = restored.TryOpen())
            if (reopened?.Length != 16 || await restored.GetFolderAsync(default) != root)
                throw new Exception("Moving a nested package lost its download history.");
        var session = await mock.AuthenticateAsync(Context(mock, "http://127.0.0.1/"), default);
        foreach (string hls in new[] { "path", "mime", "flag" })
            await RejectAsync(() => mock.OpenAudioAsync(session, hls, null, null, true, default), "PluginFeatureDeferred");
        await RejectAsync(() => mock.OpenAudioAsync(session, "method", null, null, true, default));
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
                """{"code":200,"data":{"is_dir":false,"name":"声音.flac","size":4,"raw_url":"/file","header":{"Referer":"https://fixture.example/","Authorization":"blocked"}}}""", "application/json");
        });
        app.MapGet("/file", (HttpContext http) => http.Request.Headers.ContainsKey("Authorization") ||
            http.Request.Headers.ContainsKey("Range") || http.Request.Headers.Referer != "https://fixture.example/" ? Results.BadRequest() : Results.Bytes("test"u8.ToArray()));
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
        await CheckQualityFallbackAndDefaultsAsync();
    }

    private static async Task CheckQualityFallbackAndDefaultsAsync()
    {
        if (OnlineAudioQuality.NormalizePreference(null) != "auto" ||
            OnlineAudioQuality.NormalizePreference("FLAC24BIT") != "flac24bit" ||
            OnlineAudioQuality.NormalizePreference("unknown") != "auto")
            throw new Exception("Unexpected quality normalization.");

        string[] lx = ["128k", "320k"];
        string[] netease = ["128k", "320k", "flac", "flac24bit"];
        if (!OnlineAudioQuality.BuildPlaybackCandidates("auto", ["ultra", "320k", "128k"]).SequenceEqual(["ultra", "320k", "128k"]) ||
            !OnlineAudioQuality.BuildPlaybackCandidates("auto", ["jymaster", "flac24bit", "flac", "320k"]).SequenceEqual(["jymaster", "flac24bit", "flac", "320k"]) ||
            !OnlineAudioQuality.BuildPlaybackCandidates("320k", ["ultra", "320k", "128k"]).SequenceEqual(["320k", "128k", "ultra"]) ||
            !OnlineAudioQuality.BuildPlaybackCandidates("auto", lx).SequenceEqual(["320k", "128k"]) ||
            !OnlineAudioQuality.BuildPlaybackCandidates("flac24bit", lx).SequenceEqual(["320k", "128k"]) ||
            !OnlineAudioQuality.BuildPlaybackCandidates("128k", lx).SequenceEqual(["128k", "320k"]) ||
            !OnlineAudioQuality.BuildPlaybackCandidates("auto", netease).SequenceEqual(["flac24bit", "flac", "320k", "128k"]) ||
            !OnlineAudioQuality.BuildPlaybackCandidates("flac", netease).SequenceEqual(["flac", "320k", "128k", "flac24bit"]) ||
            !OnlineAudioQuality.BuildPlaybackCandidates("320k", netease).SequenceEqual(["320k", "128k", "flac24bit", "flac"]) ||
            !OnlineAudioQuality.BuildPlaybackCandidates("128k", netease).SequenceEqual(["128k", "flac24bit", "flac", "320k"]) ||
            !OnlineAudioQuality.BuildPlaybackCandidates("auto", []).SequenceEqual(new string?[] { null }) ||
            !OnlineAudioQuality.BuildPlaybackCandidates("320k", []).SequenceEqual(["320k", null]))
            throw new Exception("Unexpected playback quality fallback order.");

        var calls = new List<string?>();
        var (stream, resolved) = await OnlineQualityFallback.ResolveStreamAsync(netease, "flac", false, (q, _) =>
        {
            calls.Add(q);
            if (q is "flac" or "320k") throw new WebDavException("TrackUnavailable");
            return Task.FromResult(new ResolvedMediaStream(new Uri("https://example.invalid/a.mp3"), "GET",
                new Dictionary<string, string>(), true, 128, "", null, "mp3", null, false, Quality: q ?? ""));
        }, default);
        if (resolved != "128k" || stream.Quality != "128k" || !calls.SequenceEqual(["flac", "320k", "128k"]))
            throw new Exception("Unexpected fallback resolution.");

        calls.Clear();
        int logins = 0;
        var (_, recovered) = await OnlineQualityFallback.ResolveStreamAsync(["flac", "320k"], "flac", false,
            (quality, _) =>
            {
                calls.Add(quality);
                if (logins == 0) throw new WebDavException("AuthenticationFailed");
                if (quality == "flac") throw new WebDavException("TrackUnavailable");
                return Task.FromResult(stream with { Quality = "" });
            }, default, _ => { logins++; return Task.CompletedTask; });
        if (recovered != "320k" || logins != 1 || !calls.SequenceEqual(["flac", "flac", "320k"]))
            throw new Exception("Reauthentication must retry the same candidate before falling back.");
        await RejectAsync(() => OnlineQualityFallback.ResolveStreamAsync(netease, "flac", false,
            (_, _) => throw new WebDavException("PlaybackRequestFailed"), default), "PlaybackRequestFailed");

        string preference = "flac";
        calls.Clear();
        var stored = ExpiringStreamOpener.ForStoredTrack(new() { Id = 8 },
            new() { SourceId = 8, Href = "stored" }, () => preference,
            (_, quality, _, reason, _) =>
            {
                calls.Add(quality);
                if (reason == "expired") throw new WebDavException("TrackUnavailable");
                return Task.FromResult(stream);
            },
            (_, _, _, _, _) =>
            {
                preference = "320k";
                throw new WebDavException("RequestFailed", System.Net.HttpStatusCode.Gone);
            });
        await RejectAsync(() => stored.OpenAsync(8, 20, true, default), "TrackUnavailable");
        if (!calls.SequenceEqual(["flac", "128k"]))
            throw new Exception("Renewal used a changed preference instead of the actual playing tier.");

        // Once started, 410 can only renew this representation. A changed file never receives the old offset.
        foreach (var changed in new[] { stream with { Quality = "320k" }, stream with { Length = 999 } })
        {
            int reads = 0;
            var opener = new ExpiringStreamOpener((reason, _) => reason == "expired"
                ? Task.FromResult(changed) : throw new Exception("Wrong renewal reason"),
                (_, _, _, _, _) =>
                {
                    reads++;
                    throw new WebDavException("RequestFailed", System.Net.HttpStatusCode.Gone);
                }, initialStream: stream);
            await RejectAsync(() => opener.OpenAsync(8, 20, true, default), "ResourceChanged");
            if (reads != 1) throw new Exception("Reused an offset after a tier or length change.");
        }

        // Non-TrackUnavailable errors must abort immediately without trying lower tiers.
        calls.Clear();
        await RejectAsync(() => OnlineQualityFallback.ResolveStreamAsync(netease, "flac24bit", false, (q, _) =>
        {
            calls.Add(q);
            throw new WebDavException("PlaybackRequestFailed");
        }, default), "PlaybackRequestFailed");
        if (calls.Count != 1) throw new Exception("PlaybackRequestFailed must not fall back to other qualities.");

        // Upgrade fallback when preferred and all lower tiers are unavailable.
        calls.Clear();
        var (_, upgraded) = await OnlineQualityFallback.ResolveStreamAsync(netease, "128k", false, (q, _) =>
        {
            calls.Add(q);
            if (q != "flac") throw new WebDavException("TrackUnavailable");
            return Task.FromResult(new ResolvedMediaStream(new Uri("https://example.invalid/a.flac"), "GET",
                new Dictionary<string, string>(), true, 128, "", null, "flac", null, false, Quality: "flac"));
        }, default);
        if (upgraded != "flac" || !calls.SequenceEqual(["128k", "flac24bit", "flac"]))
            throw new Exception("Fallback did not reach best available higher quality when lower tiers failed.");

        // Default download index matches online playback quality with best-available fallback.
        string[] dlNetease = ["flac24bit", "flac", "320k", "192k", "128k"];
        string[] dlLx = ["320k", "128k"];
        if (OnlineAudioQuality.SelectDefaultDownloadIndex(dlNetease, "auto") != 0 ||
            OnlineAudioQuality.SelectDefaultDownloadIndex(dlNetease, "flac24bit") != 0 ||
            OnlineAudioQuality.SelectDefaultDownloadIndex(dlNetease, "flac") != 1 ||
            OnlineAudioQuality.SelectDefaultDownloadIndex(dlNetease, "320k") != 2 ||
            OnlineAudioQuality.SelectDefaultDownloadIndex(dlNetease, "128k") != 4 ||
            OnlineAudioQuality.SelectDefaultDownloadIndex(dlLx, "flac24bit") != 0 ||
            OnlineAudioQuality.SelectDefaultDownloadIndex(dlLx, "flac") != 0 ||
            OnlineAudioQuality.SelectDefaultDownloadIndex(dlLx, "320k") != 0 ||
            OnlineAudioQuality.SelectDefaultDownloadIndex(dlLx, "128k") != 1 ||
            OnlineAudioQuality.SelectDefaultDownloadIndex(["original"], "320k") != 0)
            throw new Exception("Unexpected default download quality index.");

        Console.WriteLine("PASS global online playback quality fallback order, sticky refresh, error isolation and download default matching");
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
