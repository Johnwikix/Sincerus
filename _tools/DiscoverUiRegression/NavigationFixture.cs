using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;
using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.Services.RemoteSources;
using WinUIMusicPlayer.Services.SourcePlugins;

internal sealed partial class TestApp
{
    private static MusicSourcePluginService? _plugins;
    private static readonly RouteTrace Calls = new();

    // The production scanner, Jint scheduler, session and manifest checks are all in the path.
    // Only the two data sets are synthetic. They have no credential key, routable host or media.
    private static async Task InstallRouteFixturesAsync()
    {
        string root = Path.Combine(LibraryRoot, "fixture-catalog");
        WebDavSource[] sources = [SourceA, SourceB];
        foreach (var source in sources)
        {
            string lane = ReferenceEquals(source, SourceA) ? "a" : "b";
            source.ProviderId = "fixture." + lane;
            source.CredentialKey = string.Empty; // Disable the default generated key and all vault reads.
            string folder = Directory.CreateDirectory(Path.Combine(root, source.ProviderId)).FullName;
            var manifest = $$"""
                {
                  "schemaVersion": 3, "minHostVersion": "1.5.0",
                  "id": "{{source.ProviderId}}",
                  "name": {"default": "Fixture {{lane}}"},
                  "version": "1.0.0", "entry": "source.js", "catalogMode": "ondemand",
                  "permissions": {"usesUserBaseUri": false, "allowPrivateNetwork": false, "hosts": ["offline.invalid"]},
                  "capabilities": {"download": {{(lane == "a" ? "true" : "false")}}, "onDemand": {
                    "searchTracks": true, "searchArtists": true, "searchAlbums": {{(lane == "a" ? "true" : "false")}},
                    "suggest": true, "browse": true
                  } }
                }
                """;
            await File.WriteAllTextAsync(Path.Combine(folder, "manifest.json"), manifest);
            await File.WriteAllTextAsync(Path.Combine(folder, "source.js"), SourceScript.Replace("@lane@", lane));
        }

        var registry = MusicSourceProviderRegistry.Default;
        _plugins = new MusicSourcePluginService(registry, Calls, root, new Version(1, 5, 0, 0));
        await _plugins.StartAsync();
        await _plugins.WaitForInitialScanAsync().WaitAsync(TimeSpan.FromSeconds(15));
        foreach (var source in sources)
        {
            var descriptor = registry.TryGetDescriptor(source.ProviderId);
            if (descriptor?.Status != MusicSourceProviderStatus.Ready)
                throw new InvalidOperationException($"D01 missing/invalid {source.ProviderId}: {descriptor?.ErrorMessage}");
            source.ApprovedPermissionsHash = descriptor.PermissionsHash;
            await Store.InsertAsync(source);
        }
        Check(sources.All(s => s.Id > 0 && !string.IsNullOrWhiteSpace(s.ApprovedPermissionsHash)),
            "D01 two enabled plugin instances scanned in the private catalog");
    }

    private sealed class RouteTrace : ILogger<MusicSourcePluginService>
    {
        private readonly ConcurrentQueue<string> _calls = new();
        private readonly int _uiThreadId = Environment.CurrentManagedThreadId;
        public int Count(string key) => _calls.Count(item => item == key);
        public int Total => _calls.Count;
        public string[] Snapshot() => _calls.ToArray();
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel level) => level >= LogLevel.Information;
        public void Log<TState>(LogLevel level, EventId id, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            string message = formatter(state, exception);
            const string marker = ": route|";
            int offset = message.IndexOf(marker, StringComparison.Ordinal);
            if (offset < 0) return;
            string key = message[(offset + marker.Length)..];
            _calls.Enqueue(key);
            // Stall only requests explicitly marked by the test, before the response is returned.
            // The app must stay responsive to a second intent. Never sleep on the UI thread.
            if (key.Contains("|late|", StringComparison.Ordinal) || key.Contains("|exit|", StringComparison.Ordinal))
            {
                if (Environment.CurrentManagedThreadId == _uiThreadId)
                    throw new InvalidOperationException("D01 fixture invoked on the UI thread");
                Thread.Sleep(360);
            }
        }
    }

    private const string SourceScript = """
        const lane = "@lane@";
        let firstFailure = true;
        let firstRepeat = true;
        let edition = 0;
        function mark(ctx, action, key, cursor) {
          ctx.log.info("route|" + lane + "|" + action + "|" + key + "|" + (cursor || "-"));
        }
        function track(id) {
          return { id, kind: "track", title: lane + "-" + id, artist: "Studio",
                   album: "Night", albumId: "album-1", durationMs: 81000, isPlayable: true };
        }
        export function probe() { return true; }
        export function getTrack(ctx, input) {
          return { ...track(input.trackId), artistLinks: [
            { name: "Studio", id: "artist-1" }, { name: "Guest", id: "artist-2" },
            { name: "Ambiguous", id: "one" }, { name: "Ambiguous", id: "two" }
          ] };
        }
        export function getDownloadOptions(ctx, input) {
          if (lane !== "a" || input.reason !== "download") ctx.fail("PluginInvalid");
          return ["flac", "320k", "128k"];
        }
        export function resolveDownload(ctx, input) {
          mark(ctx, "file", input.trackId);
          return null;
        }
        export function resolveStream(ctx) { ctx.fail("ResourceMissing"); }
        export function suggest(ctx, input) {
          mark(ctx, "suggest:" + input.kind, input.query);
          return { items: [input.query + " sky", input.query + " lake"] };
        }
        export function search(ctx, input) {
          mark(ctx, "search:" + input.kind, input.query, input.cursor);
          if (input.query === "Studio B")
            return { items: [{ id: "artist-b", kind: "artist", title: "Studio B" }] };
          if (input.query === "edition") {
            const rows = Array.from({length: 24}, (_, i) => track(i === 7 || i === 10 ? "dup" : String(i)));
            if (++edition > 1) rows.unshift(track("new"));
            return {items: rows};
          }
          if (input.query === "broken" && firstFailure) {
            firstFailure = false;
            ctx.fail("ConnectionFailed");
          }
          if (input.cursor === "more")
            return { items: [track("tail")], nextCursor: "last" };
          if (input.cursor === "last") {
            const nextCursor = firstRepeat ? "last" : null;
            firstRepeat = false;
            return { items: [track("end")], nextCursor };
          }
          if (input.kind === "artist")
            return { items: [{ id: "artist-1", kind: "artist", title: "Studio" }], nextCursor: "more" };
          if (input.kind === "album")
            return { items: [{ id: "album-1", kind: "album", title: "Night" }], nextCursor: "more" };
          return { items: [track(input.query), track("second"), track(input.query)], nextCursor: "more" };
        }
        export function browse(ctx, input) {
          mark(ctx, "browse", input.nodeId || "empty", input.cursor);
          return { items: [track(input.cursor ? "root-tail" : "root-first")],
                   nextCursor: input.cursor ? null : "browse-more" };
        }
        export function getCollection(ctx, input) {
          mark(ctx, "collection:" + input.kind, input.collectionId, input.cursor);
          return { meta: { id: input.collectionId, kind: input.kind, title: input.collectionId },
                   tracks: [track(input.kind + (input.cursor ? "-2" : "-1"))],
                   nextCursor: input.cursor ? null : "tracks-more" };
        }
        """;
}
