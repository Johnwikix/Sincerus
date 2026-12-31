using System.Text.Json.Nodes;

internal sealed partial class TestApp
{
    private static bool IsMatrix => Scenario?.StartsWith("matrix-", StringComparison.Ordinal) == true;
    private static bool MatrixAggregate => Scenario == "matrix-aggregate";
    private static bool MatrixCustom => Scenario is "matrix-active" or "matrix-flat";

    private static async Task WriteMatrixPackageAsync(string directory, string manifest)
    {
        // Same action data for every case. Only schema, presentation and flat-root behavior differ.
        var package = JsonNode.Parse(manifest)!.AsObject();
        var capabilities = package["capabilities"]!["onDemand"]!;
        capabilities["liveStreams"] = true;
        if (Scenario is "matrix-active" or "matrix-restore-recovery")
        {
            package["capabilities"]!["lyrics"] = true;
            package["configFields"] = JsonNode.Parse("""
                [
                  {"key":"accountId","type":"text","label":{"default":"Account"}},
                  {"key":"language","type":"text","label":{"default":"Language"}},
                  {"key":"access","type":"secret","label":{"default":"Credential"}}
                ]
                """);
        }
        if (Scenario is "matrix-legacy" or "matrix-restore-v2")
        {
            package["schemaVersion"] = 2;
            package.Remove("minHostVersion");
        }
        if (Scenario is "matrix-legacy" or "matrix-no-ui" or "matrix-restore-v2")
        {
            package.Remove("ui");
        }
        else
        {
            var layout = JsonNode.Parse(PreviewUi)!;
            var pages = layout["pages"]!.AsArray();
            pages.Add(JsonNode.Parse("""
                { "id":"node", "data":"browse", "blocks":[
                  { "id":"rows", "type":"items", "bind":"items", "view":"list",
                    "onItem":"primary", "actions":["favorite","addToPlaylist","queueNext"] }
                ] }
                """));
            var search = pages.Single(p => (string?)p!["id"] == "search")!["blocks"]!.AsArray();
            search[1]!["actions"] = new JsonArray("favorite", "addToPlaylist", "queueNext");
            if (Scenario == "matrix-active")
            {
                var home = pages.Single(p => (string?)p!["id"] == "home")!["blocks"]!.AsArray();
                home[0]!["variant"] = "inline";
                home.Insert(0, JsonNode.Parse("""{"id":"before","type":"heading","text":{"default":"Gallery"}}"""));
            }
            if (Scenario == "matrix-bad") search[1]!["bind"] = "unavailable";
            if (Scenario == "matrix-search-only")
            {
                capabilities["browse"] = false;
                var home = pages.Single(p => (string?)p!["id"] == "home")!;
                home["data"] = "none";
                home["blocks"] = JsonNode.Parse("""[{"id":"find","type":"searchBox","variant":"centered"}]""");
                pages.Remove(pages.Single(p => (string?)p!["id"] == "node"));
            }
            await File.WriteAllTextAsync(Path.Combine(directory, "ui.json"), layout.ToJsonString());
        }
        string script = MatrixScript.Replace("@flat@", Scenario == "matrix-flat" ? "true" : "false");
        if (Scenario == "matrix-active")
            script += """

                export function openPlaylistPicker(ctx, input) {
                  mark(ctx, "picker", input.trackId, input);
                  return {ok:true};
                }
                """;
        await File.WriteAllTextAsync(Path.Combine(directory, "manifest.json"), package.ToJsonString());
        await File.WriteAllTextAsync(Path.Combine(directory, "source.js"), script);
    }

    private const string MatrixScript = """
        const names = ["雨落松林", "月光海岸", "溪流回声", "风过旷野", "夏夜虫鸣", "石桥听雨", "山间晨雾", "暮色归舟"];
        let deepTailReads = 0;
        const kinds = ["album","artist","playlist","album","artist"];
        const authors = ["山林电台", "海风工作室", "沿岸录音社", "旷野电台"];
        function mark(ctx, action, key, input) {
          ctx.log.info("route|" + action + "|" + key + "|" + (input.cursor || "-") + "|" + input.pageSize);
          const forbidden = ["favorite", "playlistId", "isFavorite", "memberships", "targetId", "songId", "musicId"];
          if (forbidden.some(key => input[key] != null)) ctx.log.info("route|personal");
        }
        function row(i, kind = "track", id = kind + i) {
          return { id, kind, title:names[i%8] + (i >= 8 ? " · " + (i+1) : ""),
                   artist:authors[i%4], subtitle:authors[i%4], coverId:"image" + (i%8),
                   durationMs:102000, isPlayable:kind==="track" || kind==="radio",
                   badges:kind==="track" && i===4 ? ["VIP"] : [], isLiveStream:kind==="radio" };
        }
        export function probe(ctx) { ctx.log.info("route|account.probe"); return true; }
        export function resolveStream(ctx) { ctx.log.info("route|media"); ctx.fail("ResourceMissing"); }
        export function readLyrics(ctx) { ctx.log.info("route|lyric"); return { candidates:[] }; }
        export function resolveCover(ctx) { ctx.log.info("route|uncached"); ctx.fail("ResourceMissing"); }
        export function suggest(ctx, input) {
          mark(ctx, "suggest", input.query, input);
          return { items:[input.query + " 雨声",input.query + " 海岸"] };
        }
        export function browse(ctx, input) {
          mark(ctx, "browse", input.nodeId || "empty", input);
          if (@flat@) {
            if (input.nodeId || input.pageSize !== 20) ctx.fail("InvalidDirectoryResponse");
            if (input.cursor === "flat-second") return { items:[row(1)] };
            return { items:[row(0)], nextCursor:"flat-second" };
          }
          if (input.nodeId === "field") return { items:[row(2),row(4)] };
          if (input.nodeId === "artist:releases") return {items:[row(3,"album")]};
          if (input.nodeId === "artist:videos") return {items:[row(5,"video")]};
          return { sections:[
            {id:"featured-albums",title:"本周精选",items:kinds.map((kind,i) => row(i,kind))},
            {id:"popular-tracks",title:"自然声景",items:Array.from({length:8},(_,i) => row(i+4)),moreNodeId:"field"}
          ] };
        }
        export function search(ctx, input) {
          mark(ctx, "search", input.query, input);
          if (input.query === "empty") return {items:[]};
          if (input.query === "broken") ctx.fail("ConnectionFailed");
          if (input.query === "cache20" || input.query === "cache200") {
            const count = input.query === "cache20" ? 20 : 200;
            const start = Number(input.cursor || 0);
            const end = Math.min(start + 25, count);
            return {items:Array.from({length:end-start},(_,i) => start+i === 0 ?
                        row(0,"artist","cached-artist") : row(start+i,"track","local"+(start+i+1))),
                    nextCursor:end < count ? String(end) : null};
          }
          if (input.query === "grid") {
            const start = Number(input.cursor || 0);
            return {items:Array.from({length:30},(_,i) => row(start+i,"album")),
                    nextCursor:start < 210 ? String(start+30) : null};
          }
          if (input.query === "delayed") {
            if (input.cursor) return {items:[row(30)]};
            return {items:Array.from({length:30},(_,i) => row(i)),nextCursor:"late"};
          }
          if (input.query === "deep") {
            const start = Number(input.cursor || 0);
            if (start === 990 && ++deepTailReads === 3) ctx.fail("ConnectionFailed");
            return { items:Array.from({length:30},(_,i) =>
                       ({...row(start+i),albumId:"deep-album",coverId:""})),
                     nextCursor:start < 1050 ? String(start+30) : null };
          }
          if (input.query === "长列表") {
            let start = Number(input.cursor || 0);
            return { items:Array.from({length:25},(_,i) => row(start+i)),
                     nextCursor:start < 175 ? String(start+25) : null };
          }
          if (input.query === "声景") {
            const song = row(0,"track","same");
            return {items:[song,row(1,"radio","station"),row(2,"artist"),song]};
          }
          if (input.query === "长标题")
            return {items:[{...row(0), title:"Wanderungen am Meer · 海风吹过沙洲 · ".repeat(6)}]};
          return {items:[row(3,"track",input.query)]};
        }
        export function getCollection(ctx,input) {
          mark(ctx, "collection", input.collectionId, input);
          if (input.collectionId === "deep-album") {
            const start = Number(input.cursor || 0);
            return {meta:row(0,"album","deep-album"),
                    tracks:Array.from({length:50},(_,i) => row(start+i)),
                    nextCursor:start < 200 ? String(start+50) : null};
          }
          const n = kinds.indexOf(input.kind);
          const meta = row(n,input.kind,input.collectionId);
          if (input.kind === "artist") {
            meta.subtitle = "59 首作品";
            meta.details = { facts:"22 张专辑 · 6 部 MV", description:"来自海边的独立乐队。",
              albumsNode:"artist:releases",videosNode:"artist:videos",similarNode:"artist:similar" };
          }
          if (input.kind === "album") meta.details = { facts:"2025-09-12 · EP · 林间唱片 · 3 首",
            artistId:"artist1",artistName:meta.subtitle };
          return { meta,tracks:[row(0),{...row(1),albumId:"album0",durationMs:3800000},row(0)] };
        }
        """;
}
