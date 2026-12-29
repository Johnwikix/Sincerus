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
        Check(openlist.Descriptor is { CatalogMode: SourceCatalogMode.Tree, Layout: null }, "OpenList uses native UI");
        CheckSymbols(openlist, ["authenticate", "probe", "listDirectory", "resolveStream", "resolveCover"], null);
        var current = scan.Payloads[LxId];
        CheckGuide(repoRoot, current);
        Check(current.Descriptor is { SchemaVersion: 3, CatalogMode: SourceCatalogMode.OnDemand,
            Layout: DiscoverLayout { IsValid: true } }, "LX v3 package");
        var layout = (DiscoverLayout)current.Descriptor.Layout!;
        Check(layout.Diagnostics.IsEmpty && layout.Pages.Keys.ToHashSet().SetEquals(
            ["home", "search", "node", "artist", "album", "playlist"]), "all six LX routes compile");
        var sections = layout.Pages["home"].Blocks.OfType<DiscoverLayoutItems>().Single();
        Check(sections.Overrides.Select(x => x.SectionId).SequenceEqual(["mixes", "quiet", "cinema", "voices"]) &&
            layout.Pages["search"].SearchOrder.SequenceEqual(["track", "playlist", "album", "artist"]),
            "home sections and inherited search order");
        CheckSymbols(current, ["probe", "browse", "suggest", "search", "getCollection", "getTrack", "resolveStream"], Kuwo);
        VerifyUpgrade(root, scratch);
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
        Check(home.Sections?.Count == 4, "live home has four sections");
        foreach (var section in home.Sections!)
        {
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
        }
    }

    private static void CheckGuide(string repoRoot, CompiledSourcePluginPayload sample)
    {
        string docs = Path.Combine(repoRoot, "docs");
        var blocks = File.ReadAllText(Path.Combine(docs, "MusicSourcePluginGuide.md")).ReplaceLineEndings("\n")
            .Split("\u0060\u0060\u0060json\n").Skip(1).Select(block => block.Split("\n\u0060\u0060\u0060")[0]).ToArray();
        using var fragment = JsonDocument.Parse(blocks.Single(json => json.Contains("\"schemaVersion\"")));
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

    private static void VerifyUpgrade(string samples, string scratch)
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
        var legacy = JsonNode.Parse(modern)!.AsObject();
        legacy["schemaVersion"] = 2;
        legacy.Remove("minHostVersion");
        legacy.Remove("ui");
        var caps = legacy["capabilities"]!["onDemand"]!.AsObject();
        caps.Remove("browse");
        caps.Remove("searchPlaylists");
        string previous = legacy.ToJsonString();
        File.WriteAllText(file, previous);
        var v2 = scanner.Scan(root);
        var expected = v2.Payloads[id].Descriptor;
        File.WriteAllText(file, modern);
        File.Copy(Path.Combine(samples, folder, "ui.json"), Path.Combine(package, "ui.json"));
        var v3 = scanner.Scan(root, v2.SnapshotByFolder);
        var descriptor = v3.Payloads[id].Descriptor;
        Check(expected is { SchemaVersion: 2, Layout: null } &&
            descriptor.Layout is DiscoverLayout { IsValid: true } && descriptor.AcceptsApproval(expected.PermissionsHash) &&
            !descriptor.AcceptsApproval("") && descriptor.ContentHash != expected.ContentHash &&
            new SourcePluginScanner(new Version(1, 4, 99)).Scan(root).Descriptors.Single().Status ==
                MusicSourceProviderStatus.UnsupportedHostVersion,
            folder + " same-ID update honors the host floor and prior approval");
        File.WriteAllText(Path.Combine(package, "ui.json"), "{");
        var damaged = scanner.Scan(root, v3.SnapshotByFolder);
        var invalid = damaged.Payloads[id].Descriptor;
        Check(invalid.Layout is DiscoverLayout { IsValid: false } && invalid.ExecutionHash == descriptor.ExecutionHash &&
            invalid.Status == MusicSourceProviderStatus.Ready, folder + " invalid layout leaves native mode available");
        File.WriteAllText(file, previous);
        File.Delete(Path.Combine(package, "ui.json"));
        var rollback = scanner.Scan(root, damaged.SnapshotByFolder).Payloads[id].Descriptor;
        Check(rollback is { SchemaVersion: 2, Layout: null } && rollback.ContentHash == expected.ContentHash &&
            rollback.PermissionsHash == expected.PermissionsHash, folder + " rollback restores v2 identity and permissions");
    }

    private static void Check(bool value, string message)
    {
        if (!value) throw new InvalidOperationException("R02 " + message);
        Console.WriteLine("PASS R02 " + message);
    }

    private const string Kuwo = """
        const song = {musicrid:"MUSIC_42",name:"Rain",artist:"Forest",albumid:7};
        const artist = {id:3,name:"Forest",musicNum:25};
        const album = {albumid:7,name:"Sky",musicList:[song]};
        const mix = {playlistid:9,name:"Rain",pic:"http://img1.kuwo.cn/mix.jpg"};
        let failing = "", lastUrl;
        const ctx = {locale:"zh-CN",fail:code=>{throw Error(code)},http:{request: async ({url}) => {
          lastUrl = url;
          if (failing && url.includes(failing)) throw Error("offline");
          let data;
          if (url.includes("ft=music")) data = {abslist:[song],TOTAL:50};
          else if (url.includes("ft=album")) data = {albumlist:[album],total:50};
          else if (url.includes("ft=artist")) data = {abslist:[artist]};
          else if (url.includes("ft=playlist")) data = {abslist:[mix]};
          else if (url.includes("getRcmPlayList")) data = {data:{data:[mix],total:50}};
          else if (url.includes("artistInfo")) data = {data:{artistList:[artist],total:50}};
          else if (url.includes("artist?artistid=3")) data = {data:artist};
          else if (url.includes("artistMusic")) data = {data:{list:[song]}};
          else if (url.includes("albumInfo")) data = {data:album};
          else if (url.includes("playListInfo?pid=9")) data = {data:{id:9,name:"Rain",musicList:[song],total:50}};
          else if (url.includes("musicInfo?mid=42")) data = {data:song};
          else if (url.includes("rid=42&br=320kmp3")) data = {code:200,data:{url:"http://test.kuwo.cn/song.mp3"}};
          else throw Error("unexpected " + url);
          return {ok:true,text:JSON.stringify(data)};
        }}};
        await plugin.probe(ctx);
        const home = await plugin.browse(ctx,{});
        if (home.sections.map(s=>s.id).join() !== "mixes,quiet,cinema,voices") throw Error("home");
        for (const section of home.sections) {
          const nodeId = section.moreNodeId;
          const page = await plugin.browse(ctx,{nodeId,pageSize:10});
          if (page.items[0].id !== section.items[0].id) throw Error(nodeId);
          await plugin.browse(ctx,{nodeId,pageSize:20,cursor:page.nextCursor});
          const second = ["mixes","voices"].includes(section.id) ? 2 : 1;
          if (!lastUrl.includes("pn="+second+"&rn=10")) throw Error("cursor "+nodeId);
        }
        for (const kind of ["artist","album","playlist"]) {
          const hit = (await plugin.search(ctx,{kind,query:"Rain",pageSize:20})).items[0];
          const group = await plugin.getCollection(ctx,{kind,collectionId:hit.id,pageSize:10});
          if (group.meta.id !== hit.id || group.tracks[0].id !== "kw:42") throw Error(kind);
        }
        if (home.sections[3].items[0].subtitle !== "25 首作品") throw Error("artist subtitle");
        const invalid = async (input, code) => {
          try { await plugin.browse(ctx,input); } catch (e) { return e.message === code; }
          return false;
        };
        if (!await invalid({nodeId:"unknown"},"ResourceMissing") ||
            !await invalid({nodeId:"top-artists",cursor:"3:0"},"InvalidAddress")) throw Error("invalid node or cursor");
        const terms = await plugin.suggest(ctx,{kind:"playlist",query:"Rain",limit:5});
        const found = await plugin.getTrack(ctx,{trackId:"kw:42"});
        const stream = await plugin.resolveStream(ctx,{trackId:found.id,preferredQuality:"320k"});
        failing = "artistInfo";
        if ((await plugin.browse(ctx,{})).sections.length !== 3) throw Error("partial");
        failing = "kuwo.cn";
        try { await plugin.browse(ctx,{}); return false; } catch (e) { if (e.message !== "offline") throw e; }
        return stream.url === "https://test.kuwo.cn/song.mp3" && terms.items[0] === "Rain";
        """;
}
