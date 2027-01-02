using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using WinUIMusicPlayer.Services.RemoteSources;
using WinUIMusicPlayer.Services.SourcePlugins;
using Jint;

namespace SourcePluginRegression;

internal static class SampleChecks
{
    private static readonly Version Host = new(1, 5, 0, 0);

    internal static void Run(string repoRoot, string scratch)
    {
        string root = Path.Combine(repoRoot, "docs", "SourcePluginSamples");
        var scan = new SourcePluginScanner(Host).Scan(root);
        Check(scan.Payloads.Count == 1 && scan.Descriptors.All(x => x.Status == MusicSourceProviderStatus.Ready),
            "OpenList is the sole built-in sample");
        var openlist = scan.Payloads["openlist"];
        Check(openlist.Descriptor is { SchemaVersion: 3, CatalogMode: SourceCatalogMode.Tree, Layout: null }, "OpenList uses native UI");
        CheckSymbols(openlist, ["authenticate", "probe", "listDirectory", "resolveStream", "resolveCover", "getDownloadOptions", "resolveDownload"]);
        CheckGuide(repoRoot);
        VerifySchema(scratch);
    }

    private static void CheckGuide(string repoRoot)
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
        Check(fragment.RootElement.GetProperty("schemaVersion").GetInt32() == 3 &&
            fragment.RootElement.GetProperty("minHostVersion").GetString() == "1.5.0" &&
            fragment.RootElement.GetProperty("catalogMode").GetString() == "ondemand" &&
            fragment.RootElement.GetProperty("ui").GetProperty("version").GetInt32() == 1 &&
            fragment.RootElement.GetProperty("ui").GetProperty("entry").GetString() == "ui.json",
            "guide UI v1 manifest fragment");

        string template = blocks.Single(json => json.Contains("\"pages\""));
        var capabilities = new OnDemandCapabilities(
            SearchTracks: true, SearchAlbums: true, SearchArtists: false, SearchPlaylists: false, Browse: true);
        var exports = new HashSet<string>(["probe", "browse", "search", "getCollection", "resolveStream"], StringComparer.Ordinal);
        var layout = DiscoverLayoutCompiler.Compile(Encoding.UTF8.GetBytes(template), capabilities, exports);
        Check(layout.Pages.Count == 3 && layout.Diagnostics.IsEmpty &&
            layout.Pages["home"].Data == "none" && layout.Pages["search"].Data == "search" &&
            layout.Pages["album"].Data == "collection", "guide compiles three pages with v3 ondemand capabilities");
    }

    // No CLR, sockets, credentials or external script imports.
    private static void CheckSymbols(CompiledSourcePluginPayload payload, string[] names)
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
        }
        finally { constraint.EndInvocation(); }
    }

    private static void VerifySchema(string scratch)
    {
        const string folder = "ondemand-v3-fixture";
        const string id = "fixture.ondemand.v3";
        string root = Path.Combine(scratch, "swap-" + folder);
        string package = Directory.CreateDirectory(Path.Combine(root, folder)).FullName;
        var scanner = new SourcePluginScanner(Host);
        const string modern = """
            {
              "schemaVersion": 3,
              "minHostVersion": "1.5.0",
              "ui": { "version": 1, "entry": "ui.json" },
              "id": "fixture.ondemand.v3",
              "version": "1.0.0",
              "name": { "default": "Fixture OnDemand" },
              "entry": "source.js",
              "catalogMode": "ondemand",
              "permissions": { "usesUserBaseUri": false, "allowPrivateNetwork": false, "hosts": ["api.example.com"] },
              "capabilities": { "onDemand": { "searchTracks": true, "searchAlbums": true } }
            }
            """;
        const string ui = """
            {
              "pages": [
                {
                  "id": "home", "data": "none",
                  "blocks": [
                    { "id": "find", "type": "searchBox", "variant": "centered", "order": ["album", "track"] }
                  ]
                }
              ]
            }
            """;
        string file = Path.Combine(package, "manifest.json");
        File.WriteAllText(file, modern);
        File.WriteAllText(Path.Combine(package, "ui.json"), ui);
        File.WriteAllText(Path.Combine(package, "source.js"),
            "export function probe() { return { ok: true }; } export function search() { return { items: [] }; } " +
            "export function getCollection() { return { tracks: [] }; } export function resolveStream() { return null; }");

        var v3 = scanner.Scan(root);
        var descriptor = v3.Payloads[id].Descriptor;
        Check(descriptor.Layout is DiscoverLayout { IsValid: true } && !descriptor.AcceptsApproval("") &&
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
}
