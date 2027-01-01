using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging.Abstractions;
using WinUIMusicPlayer.Model;
using Jint;
using WinUIMusicPlayer.Services.RemoteSources;
using WinUIMusicPlayer.Services.SourcePlugins;

namespace SourcePluginRegression;

internal static class SampleChecks
{
    private static readonly Version Host = new(1, 5, 0, 0);
    private const string LxId = "sincerus.lx.kuwo";

    internal static void Run(string repoRoot, string scratch)
    {
        string root = Path.Combine(repoRoot, "docs", "SourcePluginSamples");
        var scan = new SourcePluginScanner(Host).Scan(root);
        Check(scan.Payloads.Count == 2 && scan.Descriptors.All(x => x.Status == MusicSourceProviderStatus.Ready),
            "OpenList and LX are the only samples");
        var openlist = scan.Payloads["openlist"];
        Check(openlist.Descriptor is { SchemaVersion: 3, CatalogMode: SourceCatalogMode.Tree, Layout: null }, "OpenList uses native UI");
        CheckSymbols(openlist, ["authenticate", "probe", "listDirectory", "resolveStream", "resolveCover", "getDownloadOptions", "resolveDownload"], null);
        var current = scan.Payloads[LxId];
        CheckGuide(repoRoot, current);
        Check(current.Descriptor is { SchemaVersion: 3, CatalogMode: SourceCatalogMode.OnDemand,
            Layout: DiscoverLayout { IsValid: true } }, "LX v3 package");
        var layout = (DiscoverLayout)current.Descriptor.Layout!;
        Check(layout.Diagnostics.IsEmpty && layout.Pages.Keys.ToHashSet().SetEquals(
            ["home", "search", "node", "artist", "album", "playlist"]), "all six LX routes compile");
        var sections = layout.Pages["home"].Blocks.OfType<DiscoverLayoutItems>().Single();
        Check(sections.Overrides.Select(x => x.SectionId).SequenceEqual(["mixes", "fresh", "voices", "charts", "cinema", "quiet"]) &&
            layout.Pages["search"].SearchOrder.SequenceEqual(["track", "playlist", "album", "artist"]),
            "home sections and inherited search order");
        CheckSymbols(current, ["probe", "browse", "suggest", "search", "getCollection", "getTrack", "resolveStream", "getDownloadOptions", "resolveDownload"], Kuwo);
        VerifySchema(root, scratch);
    }

    // Explicit opt-in. Exercise the actual provider, transport and DTOs without opening media.
    internal static async Task CheckOnlineAsync(string repoRoot)
    {
        var scan = new SourcePluginScanner(Host).Scan(Path.Combine(repoRoot, "docs", "SourcePluginSamples"));
        using var proxy = new HostHttpProxy();
        using var pool = new JintPluginRuntimePool(proxy, NullLogger.Instance);
        var provider = new JintMusicSourceProvider(scan.Payloads[LxId], pool, proxy);
        var source = new WebDavSource
        {
            Id = 1, Kind = RemoteSourceKind.Plugin, ProviderId = LxId, Enabled = true,
            ApprovedPermissionsHash = provider.Descriptor.PermissionsHash
        };
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var token = timeout.Token;
        var session = await provider.AuthenticateAsync(new SourceConnectionContext(source,
            new Dictionary<string, string>(), new Dictionary<string, string>(), "test", "zh-CN"), token);
        await provider.ProbeAsync(session, token);
        var home = await provider.BrowseAsync(session, null, null, 20, token);
        Check(home.Sections?.Count == 6, "live home has six sections");
        foreach (var section in home.Sections!)
        {
            if (section.Id == "charts")
            {
                var chart = await provider.BrowseAsync(session, section.Items[0].Id, null, 20, token);
                Check(chart.Items.Count > 0 && chart.Items[0].Kind == "track", "live chart tracks");
                continue;
            }
            var page = await provider.BrowseAsync(session, section.MoreNodeId, null, 20, token);
            Check(page.Items.Count > 0 && page.NextCursor != null, "live directory " + section.Id);
            var more = await provider.BrowseAsync(session, section.MoreNodeId, page.NextCursor, 10, token);
            Check(more.Items.Count > 0 && page.Items[0].Id != more.Items[0].Id, "live pagination " + section.Id);
        }
        foreach (var (kind, query) in new[] { ("track", "白噪音"), ("album", "电影原声"), ("playlist", "钢琴"), ("artist", "陈奕迅") })
        {
            var terms = await provider.SuggestAsync(session, query, kind, 5, token);
            var hits = await provider.SearchAsync(session, query, kind, null, 20, token);
            Check(terms.Count > 0 && hits.Items.Count > 0 && hits.Items[0].Kind == kind, "live search and suggestions " + kind);
            var first = hits.Items[0];
            if (kind == "track")
            {
                var item = await provider.GetTrackAsync(session, first.Id, token);
                Check(item?.Id == first.Id, "live track identity");
                continue;
            }
            var detail = await provider.GetCollectionAsync(session, kind, first.Id, null, 20, token);
            Check(detail.Meta.Id == first.Id && detail.Tracks.Count > 0, "live collection " + kind);
            if (kind == "artist")
            {
                var info = detail.Meta.Details;
                Check(info is { AlbumsNode.Length: > 0, Facts.Length: > 0 }, "live artist summary and releases link");
                var releases = await provider.BrowseAsync(session, info!.AlbumsNode, null, 20, token);
                Check(releases.Items.Count > 0 && releases.Items.All(item => item.Kind == "album") &&
                    releases.Items.Any(item => item.CoverId.StartsWith("https://")), "live releases include album artwork");
                var album = await provider.GetCollectionAsync(session, "album", releases.Items[0].Id, null, 20, token);
                Check(album.Meta.Details is { ArtistId.Length: > 0, ArtistName.Length: > 0, Facts.Length: > 0 },
                    "live release includes artist navigation and metadata");
            }
        }
    }

    private static void CheckGuide(string repoRoot, CompiledSourcePluginPayload sample)
    {
        string docs = Path.Combine(repoRoot, "docs");
        var blocks = File.ReadAllText(Path.Combine(docs, "MusicSourcePluginGuide.md")).ReplaceLineEndings("\n")
            .Split("\u0060\u0060\u0060json\n").Skip(1).Select(block => block.Split("\n\u0060\u0060\u0060")[0]).ToArray();
        var examples = blocks.Where(json => json.Contains("\"schemaVersion\"") && json.Contains("\"id\"")).ToArray();
        Check(examples.Length == 2, "guide includes public and self-hosted manifests");
        foreach (string json in examples)
        {
            var manifest = JsonSerializer.Deserialize(json, SourcePluginJsonContext.Default.SourcePluginManifest)!;
            Check(SourcePluginManifestValidator.TryValidate(manifest, Host, out _, out var error,
                out _, out _, out _, out _, out _), $"guide manifest {manifest.Id}: {error}");
        }
        using var fragment = JsonDocument.Parse(blocks.Single(json => json.Contains("\"schemaVersion\"") && json.Contains("\"ui\"")));
        string template = blocks.Single(json => json.Contains("\"pages\""));
        using var actual = JsonDocument.Parse(File.ReadAllText(Path.Combine(docs, "SourcePluginSamples", "lx-online", "manifest.json")));
        Check(fragment.RootElement.EnumerateObject().Count() == 4 &&
            fragment.RootElement.EnumerateObject().All(field =>
                JsonElement.DeepEquals(field.Value, actual.RootElement.GetProperty(field.Name))),
            "LX manifest matches guide");
        var layout = DiscoverLayoutCompiler.Compile(Encoding.UTF8.GetBytes(template),
            sample.Descriptor.Capabilities.EffectiveOnDemand, sample.EffectiveExportedNames);
        Check(layout.Pages.Count == 3 && layout.Diagnostics.IsEmpty &&
            layout.Pages["home"].Data == "none" && layout.Pages["search"].Data == "search" &&
            layout.Pages["album"].Data == "collection", "guide compiles three pages with the LX v3 capabilities");
    }

    // No CLR, sockets, credentials or external script imports. Host replies exist only as local JS data.
    private static void CheckSymbols(CompiledSourcePluginPayload payload, string[] names, string? exercise)
    {
        var constraint = new PluginExecutionConstraint(250_000, TimeSpan.FromSeconds(8), 24 * 1024 * 1024);
        using var engine = new Engine(options =>
        {
            options.Strict(true);
            options.DisableStringCompilation(true);
            options.LimitRecursion(64);
            options.Constraints.RegexTimeout = TimeSpan.FromMilliseconds(250);
            options.Constraints.MaxArraySize = 1_000_000;
            options.Constraint(constraint);
            options.EnableModules(new InMemoryPluginModuleLoader(payload.PreparedModules));
        });
        constraint.BeginInvocation(default);
        constraint.BeginJsSlice();
        try
        {
            var exports = engine.Modules.Import(payload.EntryModuleKey);
            engine.SetValue("plugin", exports);
            foreach (string name in names)
                if (!payload.EffectiveExportedNames.Contains(name) || !engine.Evaluate($"typeof plugin.{name} === 'function'").AsBoolean())
                    throw new InvalidOperationException($"{payload.Descriptor.Id} missing {name}");
            engine.Advanced.ProcessTasks();
            Check(true, payload.Descriptor.Id + " Jint exports " + names.Length);
            if (exercise is null) return;
            engine.Execute("let outcome = null; (async () => {" + exercise + "})().then(v=>outcome=v, e=>outcome=String(e));");
            engine.Advanced.ProcessTasks();
            var outcome = engine.Evaluate("outcome");
            if (!outcome.IsBoolean()) throw new InvalidOperationException($"Sample fixture failed: {outcome}");
            Check(outcome.AsBoolean(), payload.Descriptor.Id + " offline route data, collections and playback identity");
        }
        finally { constraint.EndInvocation(); }
    }

    private static void VerifySchema(string samples, string scratch)
    {
        const string folder = "lx-online";
        const string id = LxId;
        string root = Path.Combine(scratch, "swap-" + folder);
        string package = Directory.CreateDirectory(Path.Combine(root, folder)).FullName;
        var scanner = new SourcePluginScanner(Host);
        foreach (var script in Directory.GetFiles(Path.Combine(samples, folder), "*.js"))
            File.Copy(script, Path.Combine(package, Path.GetFileName(script)));
        string file = Path.Combine(package, "manifest.json");
        var modern = File.ReadAllText(Path.Combine(samples, folder, "manifest.json"));
        File.WriteAllText(file, modern);
        File.Copy(Path.Combine(samples, folder, "ui.json"), Path.Combine(package, "ui.json"));
        var v3 = scanner.Scan(root);
        var descriptor = v3.Payloads[id].Descriptor;
        Check(!descriptor.AcceptsApproval("") &&
            new SourcePluginScanner(new Version(1, 4, 99)).Scan(root).Descriptors.Single().Status ==
                MusicSourceProviderStatus.UnsupportedHostVersion, folder + " requires approval and current host");
        foreach (int schema in new[] { 1, 2 })
        {
            var obsolete = JsonNode.Parse(modern)!.AsObject();
            obsolete["schemaVersion"] = schema;
            File.WriteAllText(file, obsolete.ToJsonString());
            var rejected = scanner.Scan(root, v3.SnapshotByFolder);
            Check(rejected.Payloads.Count == 0 && rejected.Descriptors.Single().Status == MusicSourceProviderStatus.ManifestInvalid,
                $"{folder} refuses schema {schema} with a cached v3 snapshot");
        }
        File.WriteAllText(file, modern);
        File.WriteAllText(Path.Combine(package, "ui.json"), "{");
        var damaged = scanner.Scan(root, v3.SnapshotByFolder);
        var invalid = damaged.Payloads[id].Descriptor;
        Check(invalid.Layout is DiscoverLayout { IsValid: false } && invalid.ExecutionHash == descriptor.ExecutionHash &&
            invalid.Status == MusicSourceProviderStatus.Ready, folder + " invalid layout leaves native mode available");
    }

    private static void Check(bool value, string message)
    {
        if (!value) throw new InvalidOperationException("R02 " + message);
        Console.WriteLine("PASS R02 " + message);
    }

    private const string Kuwo = """
        const assert = (condition, message) => { if (!condition) throw Error(message); };
        const rejects = async (invoke, code) => {
          try { await invoke(); }
          catch (e) {
            assert(e.code === code, "expected " + code + ", got " + e.message);
            return;
          }
          throw Error("expected rejection " + code);
        };
        const logs = [];
        const log = message => logs.push(String(message));
        const song = {musicrid:"MUSIC_42",name:"Rain",artist:"Forest",artistid:3,albumid:7,track:4,releaseDate:"2023-01-01",web_albumpic_short:"120/sky.jpg",
          isListenFee:true,payInfo:{feeType:{vip:"1"}}};
        const artist = {id:3,name:"Forest",musicNum:25,albumNum:11,country:"CN",pic300:"300/forest.jpg",info:"<b>Biography</b>"};
        const album = {albumid:7,name:"Sky",artist:"Forest",artistid:3,pic:"500/sky.jpg",
          albuminfo:"<b>Notes</b>",releaseDate:"2023-01-01",musicList:[song],total:50};
        const mix = {playlistid:9,name:"Rain",pic:"http://img1.kuwo.cn/mix.jpg"};
        const tracks = [
          {...song,isListenFee:undefined,payInfo:{feeType:{vip:"1"},listen_fragment:"1"}},
          {...song,musicrid:"MUSIC_43",isListenFee:false,web_albumpic_short:"https://img.kuwo.cn.invalid/cover.jpg"},
          {...song,musicrid:"MUSIC_44",isListenFee:undefined,web_albumpic_short:"500/../cover.jpg"},
          {...song,musicrid:"MUSIC_45",payInfo:{feeType:{vip:"0"}}},
          {...song,musicrid:"MUSIC_46",payInfo:{feeType:{vip:"1"},limitfree:1}}
        ];
        let failing = "", lastUrl;
        const ctx = {
          locale:"zh-CN",
          log:{debug:log,info:log,warn:log,error:log},
          fail:code => { throw Object.assign(Error(code), {code}); },
          http:{request: async ({url}) => {
            lastUrl = url;
            if (failing && url.includes(failing)) throw Error("offline");
            let data;
            if (url.includes("ft=music")) data = {abslist:tracks,TOTAL:50};
            else if (url.includes("bangMenu?bangId=0")) data = {data:[
              {name:"Top",list:[{sourceid:16,id:489927,name:"Hits",pic:mix.pic}]},
              {name:"Other",list:[{sourceid:16,name:"Duplicate"},{sourceid:17,name:"New"}]}
            ]};
            else if (/musicList\?bangId=1[67]&/.test(url)) data = {data:{musicList:[song],num:50}};
            else if (url.includes("ft=album")) data = {albumlist:[album],total:50};
            else if (url.includes("ft=artist")) data = {abslist:[artist],total:50};
            else if (url.includes("ft=playlist")) data = {abslist:[mix],total:50};
            else if (url.includes("getRcmPlayList")) data = {data:{data:[mix],total:50}};
            else if (url.includes("artistInfo")) data = {data:{artistList:[artist],total:50}};
            else if (url.includes("artist?artistid=3")) data = {data:artist};
            else if (url.includes("artistMusic?artistid=3")) data = {data:{list:[song],total:25}};
            else if (url.includes("artistAlbum?artistid=3")) data = {data:{albumList:[album],total:11}};
            else if (url.includes("albumInfo?albumId=")) data = {data:album};
            else if (url.includes("playListInfo?pid=9")) data = {data:{id:9,name:"Rain",musicList:[song],total:50}};
            else if (url.includes("musicInfo?mid=42")) data = {data:song};
            else throw Error("unexpected " + url);
            return {ok:true,text:JSON.stringify(data)};
          }}
        };
        await plugin.probe(ctx);
        const home = await plugin.browse(ctx,{});
        assert(home.sections.map(s=>s.id).join() === "mixes,fresh,voices,charts,cinema,quiet", "home");
        for (const section of home.sections) {
          if (section.id === "charts") {
            const chart = section.items[0];
            assert(chart.kind === "node" && chart.id === "chart:16" && !chart.isPlayable, "chart identity");
            const menu = await plugin.browse(ctx,{nodeId:"charts",pageSize:1});
            const next = await plugin.browse(ctx,{nodeId:"charts",pageSize:20,cursor:menu.nextCursor});
            assert(menu.totalHint === 2 && next.items[0].id === "chart:17" && !next.nextCursor, "chart pagination");
            const ranking = await plugin.browse(ctx,{nodeId:chart.id,pageSize:10});
            assert(lastUrl.includes("bangId=16&pn=1&rn=10") && ranking.items[0].id === "kw:42", "chart tracks");
            continue;
          }
          const nodeId = section.moreNodeId;
          const page = await plugin.browse(ctx,{nodeId,pageSize:10});
          assert(page.items[0].id === section.items[0].id, nodeId);
          await plugin.browse(ctx,{nodeId,pageSize:20,cursor:page.nextCursor});
          const second = ["mixes","voices","fresh"].includes(section.id) ? 2 : 1;
          assert(lastUrl.includes("pn="+second+"&rn=10"), "cursor "+nodeId);
        }
        assert(home.sections.find(s=>s.id==="voices").items[0].subtitle === "25 首作品", "artist subtitle");
        const details = {};
        for (const kind of ["artist","album","playlist"]) {
          const result = await plugin.search(ctx,{kind,query:"Rain",pageSize:20});
          const hit = result.items[0];
          assert(result.totalHint === 50 && hit.kind === kind, "search " + kind);
          const input = {kind,collectionId:hit.id,pageSize:10};
          const group = await plugin.getCollection(ctx,input);
          assert(group.meta.id === hit.id && group.tracks[0].id === "kw:42", kind);
          if (kind === "album") {
            assert(group.meta.year === 2023 && group.tracks[0].albumArtist === "Forest" &&
              group.tracks[0].trackNumber === 4 && group.tracks[0].year === 2023, "album tag metadata");
          }
          assert(group.tracks[0].badges?.includes("VIP") && group.tracks[0].isPlayable, "collection VIP " + kind);
          details[kind] = group.meta.details;
          await plugin.getCollection(ctx,{...input,pageSize:20,cursor:group.nextCursor});
          assert(lastUrl.includes("pn=2&rn=10"), "collection cursor " + kind);
        }
        assert(details.artist.description === "Biography" && details.artist.facts.includes("11") &&
          details.artist.albumsNode === "releases:3", "artist biography and albums");
        assert(details.album.description === "Notes" && details.album.facts.includes("2023") &&
          details.album.artistId === "3" && details.album.artistName === "Forest", "album notes and artist link");
        const nodeId = details.artist.albumsNode;
        const releases = await plugin.browse(ctx,{nodeId,pageSize:10});
        assert(releases.items[0].kind === "album" && releases.items[0].id === "7", "artist releases");
        const more = await plugin.browse(ctx,{nodeId,pageSize:20,cursor:releases.nextCursor});
        assert(lastUrl.includes("pn=2&rn=10") && !more.nextCursor, "last releases page");
        await rejects(() => plugin.getCollection(ctx,{kind:"album",collectionId:"8",pageSize:10}), "ResourceMissing");
        await rejects(() => plugin.browse(ctx,{nodeId:"unknown"}), "ResourceMissing");
        await rejects(() => plugin.browse(ctx,{nodeId:"top-artists",cursor:"3:0"}), "InvalidAddress");
        await rejects(() => plugin.browse(ctx,{nodeId,cursor:"1:31"}), "InvalidAddress");
        const terms = await plugin.suggest(ctx,{kind:"playlist",query:"Rain",limit:5});
        assert(terms.items[0] === "Rain", "playlist suggestion");
        const found = await plugin.getTrack(ctx,{trackId:"kw:42"});
        assert(found.albumId === "7" && found.trackNumber === 4 && found.year === 2023 &&
          found.artistLinks[0].id === "3" && found.artistLinks[0].name === "Forest", "track links and tags");
        const search = {kind:"track",query:"Rain",pageSize:50};
        const hits = await plugin.search(ctx,search);
        assert(hits.totalHint === 50 && hits.nextCursor === "1:30" && hits.items.length === 5, "track search");
        await plugin.search(ctx,{...search,pageSize:10,cursor:hits.nextCursor});
        assert(lastUrl.includes("pn=1&rn=30"), "search cursor");
        assert(found.badges?.includes("VIP") && found.isPlayable && hits.items[0].badges?.includes("VIP") &&
          hits.items.slice(1).every(item=>!item.badges?.includes("VIP")), "VIP requires listening restrictions");
        assert(found.coverId === "https://img1.kuwo.cn/star/albumcover/500/sky.jpg" &&
          !hits.items[1].coverId && !hits.items[2].coverId, "validated album covers");
        assert(home.sections[0].items[0].coverId === "https://img1.kuwo.cn/mix.jpg" &&
          home.sections[2].items[0].coverId === "https://img1.kuwo.cn/star/starheads/300/forest.jpg", "shelf covers");
        failing = "artistInfo";
        logs.length = 0;
        assert((await plugin.browse(ctx,{})).sections.length === 5 &&
          logs.includes("kuwo.shelf.voices.failed"), "partial home");
        failing = "kuwo.cn";
        try { await plugin.browse(ctx,{}); return false; } catch (e) { if (e.message !== "offline") throw e; }
        failing = "";

        const media = "http://test.kuwo.cn/song.mp3";
        const playback = async (reply, code, event) => {
          const calls = [];
          const http = {request:async ({url}) => {
            calls.push(url);
            if (reply instanceof Error) throw reply;
            return {ok:true, text:JSON.stringify(reply)};
          }};
          logs.length = 0;
          const resolve = () => plugin.resolveStream({...ctx, http}, {trackId:found.id, preferredQuality:"320k"});
          if (code) {
            await rejects(resolve, code);
          } else {
            const stream = await resolve();
            assert(stream.url === "https://test.kuwo.cn/song.mp3" && stream.quality === "320k", "playback identity");
          }
          assert(calls.length === 1 && calls[0].startsWith("https://nmobi.kuwo.cn/mobi.s?") &&
            calls[0].includes("rid=42&br=320kmp3"), "single LX request");
          if (event) assert(logs.some(line => line.startsWith("playback." + event)), "missing log " + event);
          assert(!logs.some(line => /https?:|kuwo\.cn|\.invalid\/|private-marker/i.test(line)), "playback log privacy");
        };
        await playback({code:200,data:{url:media}}, null, "ready");
        await playback({code:200,data:{url:media,format:"unknown"}}, "PlaybackRequestFailed");
        for (const facts of [{br:"128kmp3"}, {bitrate:128000}, {format:"128kmp3"}]) {
          const http = {request:async () => ({ok:true,text:JSON.stringify({code:200,data:{url:media,...facts}})})};
          const result = await plugin.resolveDownload({...ctx,http}, {trackId:found.id,preferredQuality:"320k"});
          assert(result === null, "download must not mislabel explicit lower bitrate");
        }
        await playback({code:200,data:{rid:42,surl:media,isListenFee:1}}, null, "ready");
        await playback({code:200,data:{rid:43,url:media}}, "PlaybackRequestFailed", "request_failed");
        await playback({code:200,data:{url:null,surl:""}}, "TrackUnavailable", "track_unavailable");
        await playback({code:200,data:{url:media,isListenFee:1,isTrial:true}}, "TrackUnavailable", "track_unavailable");
        await playback({code:403,data:{},message:"private-marker"}, "PlaybackRequestFailed", "request_failed");
        await playback({code:200,data:{}}, "PlaybackRequestFailed", "request_failed");
        await playback(Error("private-marker"), "PlaybackRequestFailed", "request_failed");
        await playback({code:200,data:{url:"https://kuwo.cn.invalid/file"}}, "PluginHostBlocked", "rejected_address");
        await playback(Object.assign(Error("Cancelled"), {code:"Cancelled"}), "Cancelled");

        const fallbackCalls = [];
        const fallbackHttp = {request:async ({url}) => {
          fallbackCalls.push(url);
          return url.includes("br=320kmp3")
            ? {ok:true, text:JSON.stringify({code:200,data:{url:null,surl:""}})}
            : {ok:true, text:JSON.stringify({code:200,data:{url:media}})};
        }};
        const autoStream = await plugin.resolveStream({...ctx, http:fallbackHttp}, {trackId:found.id, preferredQuality:"flac24bit"});
        assert(autoStream.quality === "128k" && fallbackCalls.length === 2 &&
          fallbackCalls[0].includes("br=320kmp3") && fallbackCalls[1].includes("br=128kmp3"),
          "unsupported high quality falls back from 320k to 128k");

        assert((await plugin.getDownloadOptions(ctx, {trackId:found.id, reason:"download"})).join() === "320k,128k",
          "LX download options ordered highest to lowest");
        assert((await plugin.getDownloadOptions(ctx, {trackId:"bad", reason:"download"})).length === 0,
          "LX rejects invalid download trackId");
        const dlFallback = await plugin.resolveDownload({...ctx, http:fallbackHttp}, {trackId:found.id, preferredQuality:"320k", reason:"download"});
        assert(dlFallback === null, "LX unavailable 320k download returns null for host downgrade");
        const dlOk = await plugin.resolveDownload({...ctx, http:fallbackHttp}, {trackId:found.id, preferredQuality:"128k", reason:"download"});
        assert(dlOk.id === found.id && dlOk.quality === "128k" && dlOk.extension === "mp3" &&
          dlOk.url === "https://test.kuwo.cn/song.mp3", "LX playback-based download resolves 128k");
        await rejects(() => plugin.resolveDownload({...ctx, http:fallbackHttp}, {trackId:found.id, preferredQuality:"flac", reason:"download"}), "InvalidAddress");
        return true;
        """;
}
