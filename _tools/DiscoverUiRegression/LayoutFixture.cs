using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.Services.RemoteSources;
using WinUIMusicPlayer.Services.SourcePlugins;

internal sealed partial class TestApp
{
    // Both installations share the executable, UI file and cover IDs. Neither has a vault entry.
    private static async Task InstallLayoutFixtureAsync()
    {
        const string provider = "fixture.gallery";
        string root = Path.Combine(LibraryRoot, IsRestart ? Scenario! : "layout-catalog");
        if (Reopening)
        {
            var sources = await Store.QueryAsync<WebDavSource>("SELECT * FROM WebDavSource ORDER BY Id");
            Check(sources.Count == 2, "R02 reopened both installations");
            foreach (var instance in new[] { SourceA, SourceB })
            {
                var saved = sources.Single(s => s.Name == instance.Name);
                instance.Id = saved.Id;
                instance.ProviderId = saved.ProviderId;
                instance.CredentialKey = saved.CredentialKey;
                instance.UserName = saved.UserName;
                instance.ApprovedPermissionsHash = saved.ApprovedPermissionsHash;
                instance.ConfigurationRevision = saved.ConfigurationRevision;
            }
            if (Scenario == "matrix-restore-removed") return;
        }
        string folder = Directory.CreateDirectory(Path.Combine(root, provider)).FullName;
        const string manifest = """
            {
              "schemaVersion": 3, "minHostVersion": "1.5.0", "id": "fixture.gallery",
              "name": {"default": "Gallery"}, "ui": {"version": 1, "entry": "ui.json"},
              "version": "1.0.0", "entry": "source.js", "catalogMode": "ondemand",
              "permissions": {"usesUserBaseUri": false, "allowPrivateNetwork": false, "hosts": ["offline.invalid"]},
              "capabilities": {"covers": true, "onDemand": {
                "searchTracks": true, "searchArtists": true, "searchAlbums": true, "searchPlaylists": true,
                "suggest": true, "browse": true
              }}
            }
            """;
        if (IsMatrix) await WriteMatrixPackageAsync(folder, manifest);
        else
        {
            await File.WriteAllTextAsync(Path.Combine(folder, "manifest.json"), manifest);
            await File.WriteAllTextAsync(Path.Combine(folder, "ui.json"), PreviewUi);
            await File.WriteAllTextAsync(Path.Combine(folder, "source.js"), GalleryScript);
        }
        var registry = MusicSourceProviderRegistry.Default;
        _plugins = new MusicSourcePluginService(registry, Calls, root, new Version(1, 5, 0, 0));
        await _plugins.StartAsync();
        await _plugins.WaitForInitialScanAsync().WaitAsync(TimeSpan.FromSeconds(15));
        var descriptor = registry.TryGetDescriptor(provider);
        if (descriptor?.Status != MusicSourceProviderStatus.Ready)
            throw new InvalidOperationException($"D03 missing/invalid {provider}: {descriptor?.ErrorMessage}");
        if (Reopening) return;
        foreach (var source in new[] { SourceA, SourceB })
        {
            source.ProviderId = provider;
            // Layout preferences require a nonempty installation ID. Fresh synthetic keys
            // identify only this private fixture, never existing accounts. No credentials are saved.
            source.CredentialKey = IsMatrix ? "discover-regression-" + Guid.NewGuid().ToString("N") : "";
            source.UserName = ReferenceEquals(source, SourceA) ? "one" : "two";
            source.ApprovedPermissionsHash = descriptor.PermissionsHash;
            await Store.InsertAsync(source);
        }
        await SeedCoverCacheAsync();
    }

    private const string GalleryScript = """
        const names = ["雨落松林", "月光海岸", "溪流回声", "风过旷野", "夏夜虫鸣", "石桥听雨", "山间晨雾", "暮色归舟"];
        const authors = ["山林电台", "海风工作室", "沿岸录音社", "旷野电台"];
        function item(i, kind) {
          const title = names[i % names.length] + (i < names.length ? "" : " · " + (i + 1));
          return { id:kind + i, kind, title, artist:authors[i % 4], subtitle:authors[i % 4],
                   coverId:"image" + (i % names.length), albumId:"album0", durationMs:102000,
                   isPlayable:kind === "track" };
        }
        function rows(start, n, kind) { return Array.from({length:n}, (_, i) => item(start + i, kind)); }
        export function probe() { return true; }
        export function resolveStream(ctx) { ctx.fail("ResourceMissing"); }
        export function resolveCover(ctx) { ctx.log.info("route|miss"); ctx.fail("ResourceMissing"); }
        export function suggest() { return { items:names }; }
        export function browse(ctx) {
          ctx.log.info("route|gallery");
          return { sections:[
            {id:"featured-albums", title:"本周精选", items:rows(0,5,"album")},
            {id:"popular-tracks", title:"自然声景", items:rows(4,8,"track"), moreNodeId:"field"}
          ] };
        }
        export function search(ctx, input) {
          ctx.log.info("route|gallery|" + input.query + "|" + (input.cursor || "-"));
          if (input.query === "自然声景" && !input.cursor) ctx.log.info("route|gallery|late|initial");
          if (input.query === "broken") ctx.fail("ConnectionFailed");
          if (input.query === "empty") return { items:[] };
          let start = Number(input.cursor || 0);
          return { items:rows(start,start === 200 ? 1 : 25,input.kind), nextCursor:start < 200 ? String(start+25) : null };
        }
        export function getCollection(ctx, input) {
          ctx.log.info("route|album");
          return { meta:item(0,"album"), tracks:rows(0,8,"track") };
        }
        """;

    private const string PreviewUi = """
        {
          "pages": [
            {
              "id": "home", "data": "browse",
              "blocks": [
                { "id": "find", "type": "searchBox", "variant": "compact",
                  "order": ["track", "artist", "album", "playlist"] },
                { "id": "lead", "type": "heading",
                  "text": { "default": "Explore", "zh-CN": "浏览音乐" } },
                { "id": "picks", "type": "sections", "bind": "sections",
                  "view": "shelf", "size": "medium", "onItem": "primary",
                  "overrides": [
                    { "sectionId": "featured-albums", "view": "grid", "size": "small" },
                    { "sectionId": "popular-tracks", "view": "shelf" }
                  ],
                  "actions": ["queueNext", "favorite", "addToPlaylist"], "onMore": "openNode" }
              ]
            },
            {
              "id": "search", "data": "search",
              "blocks": [
                { "id": "find", "type": "searchBox", "variant": "compact" },
                { "id": "matches", "type": "items", "bind": "items", "view": "list",
                  "viewByKind": { "artist": "grid", "album": "grid", "playlist": "grid" },
                  "onItem": "primary", "actions": ["queueNext", "favorite", "addToPlaylist"] }
              ]
            },
            {
              "id": "artist", "data": "collection",
              "blocks": [
                { "id": "profile", "type": "entityHeader", "bind": "meta", "shape": "circle" },
                { "id": "commands", "type": "actionBar", "actions": ["playAll", "queueAllNext"] },
                { "id": "songs", "type": "items", "bind": "tracks", "view": "list",
                  "onItem": "primary", "actions": ["openAlbum", "queueNext", "favorite", "addToPlaylist"] }
              ]
            },
            {
              "id": "album", "data": "collection",
              "blocks": [
                { "id": "cover", "type": "entityHeader", "bind": "meta", "shape": "square" },
                { "id": "commands", "type": "actionBar", "actions": ["playAll", "queueAllNext"] },
                { "id": "tracks", "type": "items", "bind": "tracks", "view": "list", "onItem": "primary",
                  "actions": ["favorite", "addToPlaylist"] }
              ]
            },
            {
              "id": "playlist", "data": "collection",
              "blocks": [
                { "id": "cover", "type": "entityHeader", "bind": "meta" },
                { "id": "tracks", "type": "items", "bind": "tracks", "view": "list", "onItem": "primary",
                  "actions": ["queueNext", "favorite", "addToPlaylist"] }
              ]
            }
          ]
        }
        """;
}
