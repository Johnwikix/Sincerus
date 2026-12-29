using System.Text;
using System.Text.Json;
using Jint;
using WinUIMusicPlayer.Services.RemoteSources;
using WinUIMusicPlayer.Services.SourcePlugins;

namespace SourcePluginRegression;

internal static class SampleChecks
{
    private static readonly Version Host = new(1, 5, 0, 0);
    private static readonly Dictionary<string, string[]> Exports = new()
    {
        ["openlist"] = ["authenticate", "probe", "listDirectory", "resolveStream", "resolveCover"],
        ["official.radiobrowser"] = ["authenticate", "probe", "browse", "search", "getTrack", "resolveStream"],
        ["sample.stream-resolver"] = ["authenticate", "probe", "resolveByMetadata"],
        ["sincerus.lx.kuwo"] = ["probe", "suggest", "search", "getCollection", "getTrack", "resolveStream"],
        ["sincerus.archive.audio"] = ["probe", "suggest", "search", "getCollection", "getTrack", "resolveStream"],
        ["official.jamendo"] = ["authenticate", "probe", "browse", "search", "getCollection", "getTrack", "resolveStream"]
    };

    internal static void Run(string repoRoot, string scratch)
    {
        string root = Path.Combine(repoRoot, "docs", "SourcePluginSamples");
        var scan = new SourcePluginScanner(Host).Scan(root);
        Check(scan.Payloads.Count == Exports.Count + 2 && scan.Descriptors.All(x => x.Status == MusicSourceProviderStatus.Ready),
            "all independent sample packages scan without collision");
        foreach (var (id, names) in Exports) CheckSymbols(scan.Payloads[id], names, null);
        CheckGuide(repoRoot, scan.Payloads["sincerus.archive.audio.v3"]);
        foreach (bool archive in new[] { false, true })
        {
            string folder = archive ? "archive-audio" : "jamendo";
            string id = archive ? "sincerus.archive.audio" : "official.jamendo";
            var current = scan.Payloads[id + ".v3"];
            var legacy = scan.Payloads[id];
            Check(File.ReadAllBytes(Path.Combine(root, folder, "source.js")).AsSpan().SequenceEqual(
                File.ReadAllBytes(Path.Combine(root, folder + "-v3", "source.js"))) &&
                legacy.Descriptor is { SchemaVersion: 2, Layout: null } &&
                current.Descriptor is { SchemaVersion: 3, Layout: DiscoverLayout { IsValid: true } } &&
                legacy.Descriptor.PermissionsHash == current.Descriptor.PermissionsHash,
                folder + " v3 uses the unchanged script and permission set");
            var layout = (DiscoverLayout)current.Descriptor.Layout!;
            string[] routes = archive ? ["home", "search", "album", "artist"] :
                ["home", "search", "node", "artist", "album", "playlist"];
            Check(layout.Diagnostics.IsEmpty && routes.ToHashSet().SetEquals(layout.Pages.Keys) &&
                layout.Pages["home"].Data == (archive ? "none" : "browse"),
                folder + " v3 compiled " + routes.Length + " routes on 1.5.0");
            CheckSymbols(current, Exports[id], archive ? Archive : Jamendo);
            VerifyUpgrade(root, scratch, folder, id, legacy.Descriptor);
        }
    }

    private static void CheckGuide(string repoRoot, CompiledSourcePluginPayload sample)
    {
        string docs = Path.Combine(repoRoot, "docs");
        var blocks = File.ReadAllText(Path.Combine(docs, "MusicSourcePluginGuide.md")).ReplaceLineEndings("\n")
            .Split("\u0060\u0060\u0060json\n").Skip(1).Select(block => block.Split("\n\u0060\u0060\u0060")[0]).ToArray();
        using var fragment = JsonDocument.Parse(blocks.Single(json => json.Contains("\"schemaVersion\"")));
        string template = blocks.Single(json => json.Contains("\"pages\""));
        foreach (var folder in new[] { "archive-audio-v3", "jamendo-v3" })
        {
            using var actual = JsonDocument.Parse(File.ReadAllText(Path.Combine(docs, "SourcePluginSamples", folder, "manifest.json")));
            Check(fragment.RootElement.EnumerateObject().Count() == 4 &&
                fragment.RootElement.EnumerateObject().All(field =>
                    JsonElement.DeepEquals(field.Value, actual.RootElement.GetProperty(field.Name))),
                folder + " manifest matches guide");
        }
        var layout = DiscoverLayoutCompiler.Compile(Encoding.UTF8.GetBytes(template),
            sample.Descriptor.Capabilities.EffectiveOnDemand, sample.EffectiveExportedNames);
        Check(layout.Pages.Count == 3 && layout.Diagnostics.IsEmpty &&
            layout.Pages["home"].Data == "none" && layout.Pages["search"].Data == "search" &&
            layout.Pages["album"].Data == "collection", "guide compiles three pages with the Archive v3 capabilities");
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

    // A publisher can keep its existing ID. The two installable example variants intentionally do not share it.
    private static void VerifyUpgrade(string samples, string scratch, string folder, string id, MusicSourceProviderDescriptor expected)
    {
        string root = Path.Combine(scratch, "swap-" + folder);
        string package = Directory.CreateDirectory(Path.Combine(root, folder)).FullName;
        var scanner = new SourcePluginScanner(Host);
        void Write(string file, bool modern)
        {
            var text = File.ReadAllText(Path.Combine(samples, modern ? folder + "-v3" : folder, file));
            if (modern && file == "manifest.json") text = text.Replace(id + ".v3", id);
            File.WriteAllText(Path.Combine(package, file), text);
        }
        Write("source.js", false);
        Write("manifest.json", false);
        var v2 = scanner.Scan(root);
        Write("manifest.json", true);
        Write("ui.json", true);
        var v3 = scanner.Scan(root, v2.SnapshotByFolder);
        var descriptor = v3.Payloads[id].Descriptor;
        Check(v2.Payloads[id].Descriptor.ContentHash == expected.ContentHash &&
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
        Write("manifest.json", false);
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

    private const string Archive = """
        const metadata = {identifier:"field-note",title:"Field",creator:"Park",mediatype:"audio",
                          licenseurl:"https://creativecommons.org/publicdomain/zero/1.0/"};
        const file = {name:"note.mp3",sha1:"b".repeat(40),length:3};
        const ctx = {http:{request: async ({url}) => ({ok:true,text:JSON.stringify(url.includes("/metadata/") ?
          {metadata,files:[file]} : {response:{docs:[metadata], numFound:1}})})}};
        const query = {kind:"track",query:"Field",pageSize:20,limit:8};
        const terms = await plugin.suggest(ctx,query);
        const song = (await plugin.search(ctx,query)).items[0];
        const check = async (kind,query) => {
          const item = (await plugin.search(ctx,{kind,query,pageSize:20})).items[0];
          const group = await plugin.getCollection(ctx,{kind,collectionId:item.id,pageSize:20});
          return group.meta.id === item.id && group.tracks[0].id === song.id;
        };
        const resolved = await plugin.resolveStream(ctx,{trackId:song.id});
        return terms.items[0] === "Field" && await check("album","Field") && await check("artist","Park") &&
          resolved.url.endsWith("/field-note/note.mp3");
        """;

    private const string Jamendo = """
        const song = {id:"track-one",name:"Field",artist_name:"Park",album_id:"album-one",audio:"https://test.invalid/never-opened"};
        const ctx = {http:{request: async ({url}) => {
          const kind = url.split("/v3.0/")[1].split("/")[0];
          const item = kind === "tracks" ? song : {id:kind.slice(0,-1)+"-one",name:"Park",tracks:[song]};
          return {ok:true,text:JSON.stringify({results:[item]})};
        }}};
        const root = await plugin.browse(ctx,{nodeId:null,pageSize:20});
        if (root.sections.map(s => s.id).join() !== "popular-tracks,featured-albums,latest-playlists") return false;
        for (const section of root.sections.filter(s => s.moreNodeId)) {
          const node = await plugin.browse(ctx,{nodeId:section.moreNodeId,pageSize:40});
          if (node.items[0].id !== section.items[0].id) return false;
        }
        for (const kind of ["album","artist","playlist"]) {
          const item = (await plugin.search(ctx,{kind,query:"Park",pageSize:20})).items[0];
          const group = await plugin.getCollection(ctx,{kind,collectionId:item.id,pageSize:50});
          if (group.meta.id !== item.id || group.tracks[0].id !== song.id) return false;
        }
        const found = (await plugin.search(ctx,{kind:"track",query:"Field",pageSize:20})).items[0];
        const resolved = await plugin.resolveStream(ctx,{trackId:found.id,preferredQuality:"320k"});
        return found.id === song.id && resolved.url === song.audio;
        """;
}
