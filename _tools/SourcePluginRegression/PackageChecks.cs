using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.Services;
using WinUIMusicPlayer.Services.RemoteSources;
using WinUIMusicPlayer.Services.SourcePlugins;
using WinUIMusicPlayer.Services.WebDav;

namespace SourcePluginRegression;

internal static class PackageChecks
{
    private const string Id = "package.fixture";
    private const string Ui = """{"version":1,"entry":"ui.json"}""";
    private const string Layout = """{"pages":[{"id":"home","data":"none","blocks":[{"id":"q","type":"searchBox"}]}]}""";
    private const string Script = """
        export function probe() {}
        export function resolveStream() {}
        export function search() { return { items:[{ id:"A", title:"A", kind:"track" }] }; }
        """;
    private static readonly Version Host = new(1, 5, 0, 0);

    private static string Manifest(string? ui = Ui, string caps = "\"searchTracks\":true", int schema = 3) =>
        "{\"schemaVersion\":" + schema + ",\"minHostVersion\":\"1.5.0\",\"id\":\"package.fixture\"," +
        "\"entry\":\"source.js\",\"name\":{\"default\":\"Fixture\"},\"catalogMode\":\"ondemand\"," +
        "\"capabilities\":{\"onDemand\":{" + caps + "}}" + (ui == null ? "" : ",\"ui\":" + ui) + "}";

    private sealed class Package(string temp, string key)
    {
        internal readonly string Root = Path.Combine(temp, key);
        internal string Folder => Path.Combine(Root, Id);
        internal string UiPath => Path.Combine(Folder, "ui.json");
        internal string ScriptPath => Path.Combine(Folder, "source.js");
        internal string ManifestPath => Path.Combine(Folder, "manifest.json");
        internal void Write(string? manifest = null, string script = Script, string? layout = Layout)
        {
            Directory.CreateDirectory(Folder);
            File.WriteAllText(ManifestPath, manifest ?? Manifest());
            File.WriteAllText(ScriptPath, script);
            if (layout is null) File.Delete(UiPath);
            else File.WriteAllText(UiPath, layout);
        }
    }

    internal static async Task RunAsync(string temp)
    {
        ScanPackages(new(temp, "packages"));
        Quarantine(new(temp, "quarantine-packages"));
        await AcrossLayoutsAsync(new(temp, "package-versions"));
        await WatchAsync(new(temp, "package-watcher"));
        await WatchBothRootsAsync(Path.Combine(temp, "legacy-watch"));
        await VerifyCacheReuseAsync(Path.Combine(temp, "dual-cache"));
    }

    private static void Check(bool pass, string label)
    {
        if (!pass) throw new InvalidOperationException(label);
        Console.WriteLine("PASS " + label);
    }

    private static void ScanPackages(Package p)
    {
        var scanner = new SourcePluginScanner(Host);
        MusicSourceProviderDescriptor Scan(string? manifest = null, string script = Script, string? layout = Layout)
        {
            p.Write(manifest, script, layout);
            var result = scanner.Scan(p.Root);
            var descriptor = result.Descriptors.Single();
            if (result.Payloads.Count != (descriptor.Status == MusicSourceProviderStatus.Ready ? 1 : 0))
                throw new InvalidOperationException("invalid package admission");
            return descriptor;
        }
        void Reject(string label, string manifest, string script = Script) =>
            Check(Scan(manifest, script).Status == MusicSourceProviderStatus.ManifestInvalid, "D02 rejects " + label);

        foreach (int schema in new[] { 1, 2 })
        {
            var text = Manifest(schema: schema);
            var legacy = Scan(text, "export function probe() {}");
            string expected = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(
                text + "/source.js\nexport function probe() {}")));
            Check(legacy.Status == MusicSourceProviderStatus.Ready && legacy.Layout == null &&
                legacy.ExecutionHash == null && legacy.ContentHash == expected, $"D02 v{schema} original hash and optional exports");
        }

        var descriptor = Scan();
        Check(descriptor is { SchemaVersion: 3, Layout: DiscoverLayout { IsValid: true },
            Status: MusicSourceProviderStatus.Ready } && descriptor.ExecutionHash!.StartsWith("v3:"),
            "D02 valid v3 layout and separate execution key");
        Check(new SourcePluginScanner(new Version(1, 4, 99)).Scan(p.Root).Descriptors.Single().Status ==
            MusicSourceProviderStatus.UnsupportedHostVersion, "D02 low host distinguished from malformed manifest");
        Check(Scan(Manifest(null)) is { Layout: null, Status: MusicSourceProviderStatus.Ready }, "D02 v3 without layout");
        Reject("unknown schema", Manifest(schema: 4));
        Reject("missing minimum", Manifest().Replace("\"minHostVersion\"", "\"absent\""));
        Reject("premature minimum", Manifest().Replace("1.5.0", "1.4.9"));
        Reject("case-colliding manifest fields", Manifest().Replace("{\"schemaVersion\"", "{\"ID\":\"other\",\"schemaVersion\""));
        Reject("duplicate schema downgrade", Manifest().Replace("Version\":3", "Version\":3,\"SchemaVersion\":2"));
        Reject("non-demand schema", Manifest().Replace("ondemand", "catalog"));
        Reject("resolver-only", Manifest(caps: "\"urlResolver\":true"));
        Reject("missing probe", Manifest(), Script.Replace("probe", "noProbe"));
        Reject("missing search", Manifest(), Script.Replace("search", "noSearch"));
        Reject("missing resolver", Manifest(), Script.Replace("resolveStream", "noResolve"));
        Reject("missing collection", Manifest(caps: "\"searchAlbums\":true"));
        Reject("missing browse", Manifest(caps: "\"browse\":true"));
        Reject("missing suggest", Manifest(caps: "\"searchTracks\":true,\"suggest\":true"));
        Reject("live without browse or search", Manifest(caps: "\"liveStreams\":true"), Script.Replace("search", "browse"));
        Check(Scan(Manifest(null, "\"browse\":true,\"liveStreams\":true"), Script.Replace("search", "browse"))
            is { Status: MusicSourceProviderStatus.Ready, Capabilities.EffectiveOnDemand.SearchRadio: false },
            "D02 browse-only radio has no search scope");
        Reject("bad script", Manifest(), "export function broken(");
        Reject("broken module graph", Manifest(), "import './missing.mjs'; " + Script);
        Reject("path outside package in static import", Manifest(), "import '../outside.mjs'; " + Script);
        Check(Scan(script: "\uFEFF" + Script.ReplaceLineEndings("\r\n"), layout: "\uFEFF" + Layout).ContentHash ==
            descriptor.ContentHash, "D02 BOM and normalized newlines do not create new package identity");
        Reject("script path traversal", Manifest().Replace("source.js", "../source.js"));
        Reject("layout path traversal", Manifest(Ui.Replace("ui.json", "../ui.json")));
        Reject("remote layout", Manifest(Ui.Replace("ui.json", "https://test.invalid/ui.json")));
        foreach ((string name, string declaration, string? layout) in new (string, string, string?)[]
        {
            ("declaration type", "false", Layout), ("UI version", Ui.Replace(":1", ":2"), Layout),
            ("UI declaration duplicate", Ui.Replace(":1", ":1,\"version\":1"), Layout),
            ("strict extra field", Ui.Replace(":1", ":1,\"other\":2"), Layout),
            ("missing", Ui, null), ("syntax", Ui, "{"), ("size", Ui, new string(' ', 65537))
        })
        {
            var fallback = Scan(Manifest(declaration), layout: layout);
            Check(fallback is { Status: MusicSourceProviderStatus.Ready, Layout: DiscoverLayout { IsValid: false } } &&
                fallback.ExecutionHash == descriptor.ExecutionHash && fallback.ContentHash != descriptor.ContentHash,
                "D02 only layout falls back on " + name);
        }

        var partial = Scan(layout: Layout.Replace("[{\"id\":\"home\"", "[{\"id\":\"album\",\"blocks\":42},{\"id\":\"home\""));
        Check(partial.Layout is DiscoverLayout { Pages.Count: 1, Diagnostics.Length: > 0 }, "D02 route failure preserves sibling home");
        var neverExecute = Scan(script: "throw new Error('do not run');\n" + Script);
        Check(neverExecute.Status == MusicSourceProviderStatus.Ready, "D02 scan parses without JS evaluation");
        var changedName = Scan(Manifest().Replace("Fixture", "Renamed"));
        Check(changedName.ContentHash != descriptor.ContentHash && changedName.ExecutionHash == descriptor.ExecutionHash &&
            changedName.PermissionsHash == descriptor.PermissionsHash, "D02 labels are not execution or permission identity");

        p.Write();
        var baseline = scanner.Scan(p.Root);
        var changed = Layout.Replace("\"q\"", "\"x\"");
        ReplaceAtSameTime(p.UiPath, changed);
        var next = scanner.Scan(p.Root, baseline.SnapshotByFolder);
        var edited = next.Payloads[Id].Descriptor;
        Check(next.ChangedOrReloadedIds.Contains(Id) && edited.ContentHash != descriptor.ContentHash &&
            edited.ExecutionHash == descriptor.ExecutionHash && edited.PermissionsHash == descriptor.PermissionsHash &&
            ((DiscoverLayout)edited.Layout!).Pages["home"].Blocks[0].Id == "x" &&
            ((DiscoverLayout)baseline.Payloads[Id].Descriptor.Layout!).Pages["home"].Blocks[0].Id == "q",
            "D02 same-time same-size UI replacement preserves immutable old snapshot");
        ReplaceAtSameTime(p.ScriptPath, Script.Replace("\"A\"", "\"B\""));
        var code = scanner.Scan(p.Root, next.SnapshotByFolder).Payloads[Id].Descriptor;
        Check(code.ExecutionHash != descriptor.ExecutionHash && edited.ContentHash != code.ContentHash,
            "D02 same-time same-size script replacement invalidates both identities");
        File.WriteAllText(Path.Combine(p.Folder, "extra.mjs"), "export const x=1;");
        var supplemental = scanner.Scan(p.Root).Payloads[Id].Descriptor;
        Check(supplemental.ExecutionHash != code.ExecutionHash, "D02 unused modules included in execution identity");
        File.WriteAllText(Path.Combine(p.Folder, "extra.mjs"), new string('a', SourcePluginScanner.MaxScriptBytes + 1));
        Check(scanner.Scan(p.Root).Payloads.Count == 0, "D02 individual script budget rejects package");
        File.WriteAllBytes(Path.Combine(p.Folder, "extra.mjs"), []);
        File.WriteAllBytes(Path.Combine(p.Folder, "extra.bin"), new byte[SourcePluginScanner.MaxTotalBytesPerPlugin]);
        Check(scanner.Scan(p.Root).Payloads.Count == 0, "D02 package budget applies even to unrelated files");
    }

    private static void ReplaceAtSameTime(string path, string value)
    {
        long size = new FileInfo(path).Length;
        DateTime stamp = File.GetLastWriteTimeUtc(path);
        File.WriteAllText(path, value);
        File.SetLastWriteTimeUtc(path, stamp);
        if (new FileInfo(path).Length != size || File.GetLastWriteTimeUtc(path) != stamp)
            throw new InvalidOperationException("Invalid same-size/time fixture");
    }

    private static void Quarantine(Package p)
    {
        p.Write();
        string stateDir = Path.Combine(p.Root, ".state");
        var state = new SourcePluginQuarantineStore(stateDir);
        var scanner = new SourcePluginScanner(Host, state);
        var start = scanner.Scan(p.Root);
        var hash = start.Payloads[Id].Descriptor.ExecutionHash!;
        state.BeginProbe(Id, hash);
        state.BeginProbe("other", "v3:other");
        state.MarkProbeHealthy("other", "v3:other");
        Check(new SourcePluginQuarantineStore(stateDir).CheckPreviousCrashOnStartup()?.ContentHash == hash &&
            state.IsQuarantined(Id, hash, out _) && !File.Exists(Path.Combine(stateDir, "quarantine.json")),
            "D03 v3 independent crash marker survives other probes without legacy writes");
        ReplaceAtSameTime(p.UiPath, Layout.Replace("\"q\"", "\"x\""));
        var blocked = scanner.Scan(p.Root, start.SnapshotByFolder);
        Check(blocked.Descriptors.Single().Status == MusicSourceProviderStatus.Quarantined &&
            blocked.Payloads.Count == 0, "D03 edited UI cannot reactivate quarantined code");
        p.Write(script: Script + "\nexport const fixed=1;");
        Check(scanner.Scan(p.Root).Payloads.Count == 1, "D03 new execution hash permits fixed script");
        p.Write(Manifest(schema: 2));
        string legacy = scanner.Scan(p.Root).Payloads[Id].Descriptor.ContentHash!;
        Check(state.IsQuarantined(Id, hash, out _), "D03 downgrade does not erase v3 quarantine");
        state.Quarantine(Id, legacy, "legacy crash");
        p.Write(script: Script + "\nexport const fixed=2;");
        Check(scanner.Scan(p.Root).Descriptors.Single().Status == MusicSourceProviderStatus.Quarantined,
            "D03 unresolved legacy quarantine blocks blind upgrade");
        p.Write(Manifest(schema: 2));
        Check(scanner.Scan(p.Root).Descriptors.Single().Status == MusicSourceProviderStatus.Quarantined,
            "D03 matching old package remains blocked and identifies its original script");
        p.Write(script: Script + "\nexport const fixed=2;");
        Check(scanner.Scan(p.Root).Payloads.Count == 1 && state.IsQuarantined(Id, legacy, out _),
            "D03 verified migration only releases different code and retains legacy record");
    }

    private static async Task AcrossLayoutsAsync(Package p)
    {
        var store = new SourcePluginQuarantineStore(Path.Combine(p.Root, ".state"));
        var scanner = new SourcePluginScanner(Host, store);
        using var http = new HostHttpProxy();
        int probes = 0, failures = 0;
        using var pool = new JintPluginRuntimePool(http, NullLogger.Instance,
            (id, key) => { probes++; store.BeginProbe(id, key); },
            store.MarkProbeHealthy,
            (id, key, reason) => { failures++; store.Quarantine(id, key, reason); });
        string? execution = null;
        var versions = new HashSet<string>();
        const string script = "let i=0; while (i<1024) i++;\n" + Script;
        for (int i = 0; i < JintPluginRuntimePool.FatalFailuresBeforeQuarantine; i++)
        {
            p.Write(script: script, layout: Layout.Replace("\"q\"", $"\"q{i}\""));
            var payload = scanner.Scan(p.Root).Payloads[Id];
            var descriptor = payload.Descriptor;
            execution ??= descriptor.ExecutionHash;
            var source = new WebDavSource { Id = 31, Kind = RemoteSourceKind.Plugin, ProviderId = Id,
                ApprovedPermissionsHash = descriptor.PermissionsHash };
            var context = new SourceConnectionContext(source, new Dictionary<string, string>(),
                new Dictionary<string, string>(), "local", "en");
            if (descriptor.ExecutionHash != execution || !versions.Add(descriptor.ContentHash!))
                throw new InvalidOperationException("D03 version identity mismatch");
            try
            {
                await pool.InvokeRawJsonAsync(payload, "probe", new(), context, default, maxStatements: 128);
                throw new InvalidOperationException("D03 expected execution budget limit");
            }
            catch (WebDavException ex) when (ex.Code == "PluginTimeout") { }
            payload.Retire();
            pool.InvalidatePlugin(Id);
        }
        Check(probes == 1 && failures == 1 && store.IsQuarantined(Id, execution!, out _),
            "D03 real Jint failures across three layouts count toward one execution quarantine and one probe");
        p.Write(script: script);
        var registry = new MusicSourceProviderRegistry();
        using var startup = new MusicSourcePluginService(registry, NullLogger<MusicSourcePluginService>.Instance, p.Root, Host);
        await startup.StartAsync();
        try
        {
            await startup.WaitForInitialScanAsync().WaitAsync(TimeSpan.FromSeconds(6));
            Check(registry.TryGetPluginProvider(Id) is null &&
                registry.TryGetDescriptor(Id)?.Status == MusicSourceProviderStatus.Quarantined,
                "D03 cold startup still blocks the same code under a fourth layout");
        }
        finally { await startup.ShutdownAsync(); }
    }

    private static async Task UntilAsync(Func<bool> condition)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(7));
        while (!condition()) await Task.Delay(25, limit.Token);
    }

    private static async Task VerifyCacheReuseAsync(string temp)
    {
        var old = new Package(temp, "SourcePlugins");
        var current = new Package(temp, Path.Combine("Plugins", "Sources"));
        old.Write();
        current.Write(Manifest().Replace(Id, "package.current"));
        var scanner = new SourcePluginScanner(Host) { LegacyRootDirectory = old.Root };
        var baseline = scanner.Scan(current.Root);
        int changes = 0;
        using var watchers = new PluginDirectoryWatchers(new(current.Root, old.Root), NullLogger.Instance,
            SourcePluginScanner.MaxPluginFolders, _ => Interlocked.Increment(ref changes));
        watchers.EnsureActive();
        for (int i = 0; i < 24; i++)
            ReplaceAtSameTime(old.UiPath, Layout.Replace("\"q\"", i % 2 == 0 ? "\"a\"" : "\"b\""));
        await UntilAsync(() => Volatile.Read(ref changes) > 0);
        await Task.Delay(300);
        var dirty = watchers.TakeChanges(false, out _);
        Check(dirty is not null && dirty.SetEquals([old.Folder]), "D03 24 writes coalesced into one dirty package across two roots");
        var scan = scanner.Scan(current.Root, baseline.SnapshotByFolder, dirtyFolders: dirty);
        Check(ReferenceEquals(baseline.Payloads["package.current"], scan.Payloads["package.current"]) &&
            !ReferenceEquals(baseline.Payloads[Id], scan.Payloads[Id]), "D03 only the changed package was re-parsed");
        watchers.Dispose();
        int stopped = Volatile.Read(ref changes);
        File.AppendAllText(current.ScriptPath, "\n");
        File.AppendAllText(old.ScriptPath, "\n");
        Directory.Move(old.Root, Path.Combine(temp, "moved"));
        await Task.Delay(350);
        Check(Volatile.Read(ref changes) == stopped, "D03 both roots and parents detach after shutdown");
    }

    private static async Task WatchBothRootsAsync(string temp)
    {
        var legacy = new Package(temp, "SourcePlugins");
        var current = new Package(temp, Path.Combine("Plugins", "Sources"));
        var registry = new MusicSourceProviderRegistry();
        var logger = NullLogger<MusicSourcePluginService>.Instance;
        using var service = new MusicSourcePluginService(registry, logger, current.Root, Host, Directory.GetDirectories, legacy.Root);
        await service.StartAsync();
        try
        {
            await service.WaitForInitialScanAsync().WaitAsync(TimeSpan.FromSeconds(5));
            Check(Directory.Exists(current.Root) && !Directory.Exists(legacy.Root),
                "D03 startup creates only the current source directory");
            legacy.Write();
            await UntilAsync(() => registry.TryGetPluginProvider(Id) is not null);
            var before = registry.TryGetDescriptor(Id)!;
            ReplaceAtSameTime(legacy.UiPath, Layout.Replace("\"q\"", "\"a\""));
            await UntilAsync(() => registry.TryGetDescriptor(Id)?.ContentHash != before.ContentHash);
            var updated = registry.TryGetDescriptor(Id)!;
            Check(updated.PluginDirectory == legacy.Folder && updated.ExecutionHash == before.ExecutionHash,
                "D03 late legacy install and same-time edit reach the correct watcher");

            string hidden = Path.Combine(temp, "old-hidden");
            Directory.Move(legacy.Root, hidden);
            await UntilAsync(() => registry.TryGetPluginProvider(Id) is null);
            Directory.Move(hidden, legacy.Root);
            await UntilAsync(() => registry.TryGetDescriptor(Id)?.PluginDirectory == legacy.Folder);
            Check(registry.TryGetDescriptor(Id)?.ContentHash == updated.ContentHash, "D03 root rename detaches and reattaches the legacy watcher");

            var staged = new Package(temp, "staged");
            staged.Write(Manifest().Replace("Fixture", "Z current"));
            string renamed = Path.Combine(current.Root, "wrapper");
            Directory.Move(staged.Folder, renamed);
            await UntilAsync(() => registry.TryGetDescriptor(Id)?.PluginDirectory == renamed);
            Check(registry.GetPluginDescriptors().Single(d => d.PluginDirectory == legacy.Folder).Status ==
                MusicSourceProviderStatus.DuplicateId, "D03 current root wins over an exact legacy folder name");
            string broken = Path.Combine(renamed, "source.js");
            File.WriteAllText(broken, "export function broken(");
            await UntilAsync(() => registry.TryGetDescriptor(Id)?.PluginDirectory == legacy.Folder);
            Check(registry.TryGetPluginProvider(Id) is not null, "D03 an incomplete copy cannot hide the working legacy package");
            File.WriteAllText(broken, Script);
            await UntilAsync(() => registry.TryGetDescriptor(Id)?.PluginDirectory == renamed);
            Directory.Move(renamed, staged.Folder);
            await UntilAsync(() => registry.TryGetDescriptor(Id)?.PluginDirectory == legacy.Folder);
            Check(registry.TryGetDescriptor(Id)?.ContentHash == updated.ContentHash,
                "D03 removal promotes the intact legacy copy");
        }
        finally { await service.ShutdownAsync(); }

        string oldState = Path.Combine(legacy.Root, ".state");
        var execution = new SourcePluginScanner(Host).Scan(legacy.Root).Payloads[Id].Descriptor.ExecutionHash!;
        new SourcePluginQuarantineStore(oldState).Quarantine(Id, execution, "legacy crash");
        current.Write(Manifest().Replace("Fixture", "Z current"));
        using var restart = new MusicSourcePluginService(registry, logger, current.Root, Host, Directory.GetDirectories, legacy.Root);
        await restart.StartAsync();
        try
        {
            await restart.WaitForInitialScanAsync().WaitAsync(TimeSpan.FromSeconds(5));
            Check(registry.TryGetDescriptor(Id) is { Status: MusicSourceProviderStatus.Quarantined } blocked &&
                blocked.PluginDirectory == current.Folder && registry.TryGetPluginProvider(Id) is null,
                "D03 a current copy of quarantined code retains legacy isolation");
        }
        finally { await restart.ShutdownAsync(); }

        current.Write(script: Script + "\n// different execution");
        string currentState = Path.Combine(current.Root, ".state");
        string changed = new SourcePluginScanner(Host).Scan(current.Root).Payloads[Id].Descriptor.ExecutionHash!;
        new SourcePluginQuarantineStore(currentState).BeginProbe(Id, changed);
        using var both = new MusicSourcePluginService(registry, logger, current.Root, Host, Directory.GetDirectories, legacy.Root);
        await both.StartAsync();
        try
        {
            await both.WaitForInitialScanAsync().WaitAsync(TimeSpan.FromSeconds(5));
            Check(both.StartupQuarantinedEntry?.ContentHash == changed && registry.TryGetPluginProvider(Id) is null,
                "D03 a legacy state folder does not mask a current crash probe");
            Directory.Move(current.Folder, Path.Combine(temp, "removed"));
            await UntilAsync(() => registry.TryGetDescriptor(Id)?.PluginDirectory == legacy.Folder);
            Check(registry.TryGetDescriptor(Id)?.Status == MusicSourceProviderStatus.Quarantined,
                "D03 removing current package does not bypass legacy quarantine");
        }
        finally { await both.ShutdownAsync(); }
    }

    private static async Task WatchAsync(Package p)
    {
        const string deferred = """
            export function probe() {}
            export function resolveStream() {}
            export async function search(ctx,input) {
                if (input.query === "hold") await ctx.delay(5000);
                return { items:[{ id:"A", title:"A", kind:"track" }] };
            }
            """;
        p.Write(script: deferred);
        var registry = new MusicSourceProviderRegistry();
        using var logging = LoggerFactory.Create(builder => builder.AddConsole());
        bool denyList = false;
        using var service = new MusicSourcePluginService(registry, logging.CreateLogger<MusicSourcePluginService>(), p.Root, Host,
            path => Volatile.Read(ref denyList) ? throw new UnauthorizedAccessException() : Directory.GetDirectories(path));
        var changed = new List<string>();
        registry.PluginsReloaded += ids => { lock (changed) changed.AddRange(ids); };
        await service.StartAsync();
        try
        {
            await service.WaitForInitialScanAsync().WaitAsync(TimeSpan.FromSeconds(5));
            Check(registry.Generation > 0, "D03 startup completion follows first publication");
            var provider = registry.TryGetPluginProvider(Id) as JintMusicSourceProvider ??
                throw new InvalidOperationException("Missing provider after scan: " + registry.TryGetDescriptor(Id)?.Status);
            var installed = provider.Descriptor;
            var source = new WebDavSource { Id = 23, ProviderId = Id, Kind = RemoteSourceKind.Plugin, Enabled = true };
            var context = new SourceConnectionContext(source, new Dictionary<string, string>(), new Dictionary<string, string>(), "local", "en");
            Check(registry.GetSourceHealth(source) == SourcePluginHealthState.PendingPermissionReview,
                "D03 v3 empty approved digest requires review");
            await ExpectFailureAsync(provider.AuthenticateAsync(context, default), "PluginPermissionChanged");
            source.ApprovedPermissionsHash = installed.PermissionsHash;
            var session = await provider.AuthenticateAsync(context, default);
            var page = await provider.SearchAsync(session, "fixture", "track", null, 10, default);
            Check(page.Items.Single().Id == "A" && registry.GetSourceHealth(source) == SourcePluginHealthState.Ready,
                "D03 approved package executes local Jint export");
            var pending = provider.SearchAsync(session, "hold", "track", null, 10, default);
            Check(!pending.IsCompleted, "D03 real Jint request is active before layout update");
            long initial = registry.Generation;
            ReplaceAtSameTime(p.UiPath, Layout.Replace("\"q\"", "\"t\""));
            ReplaceAtSameTime(p.UiPath, Layout.Replace("\"q\"", "\"u\""));
            await UntilAsync(() => registry.Generation > initial);
            var moved = registry.TryGetDescriptor(Id)!;
            var current = (JintMusicSourceProvider)registry.TryGetPluginProvider(Id)!;
            Check(moved.ActivationGeneration > installed.ActivationGeneration && installed.ActivationGeneration > 0 &&
                moved.ExecutionHash == installed.ExecutionHash && moved.ContentHash != installed.ContentHash &&
                ReferenceEquals(moved, current.Descriptor) && !ReferenceEquals(current, provider) &&
                ((DiscoverLayout)moved.Layout!).Pages["home"].Blocks[0].Id == "u",
                "D03 real watcher replaces descriptor, layout and provider together");
            try
            {
                await pending.WaitAsync(TimeSpan.FromSeconds(2));
                throw new InvalidOperationException("Retired query returned data.");
            }
            catch (OperationCanceledException) { }
            catch (WebDavException ex) when (ex.Code == "ResourceChanged") { }
            Check(pending.IsCompleted && !pending.IsCompletedSuccessfully,
                "D03 watcher retires in-flight query before its old data can be published");
            await ExpectFailureAsync(provider.SearchAsync(session, "old", "track", null, 10, default), "ResourceChanged");
            Check(registry.GetSourceHealth(source) == SourcePluginHealthState.Ready,
                "D03 UI-only reload retains approved permissions and retires old provider");

            long beforeLock = registry.Generation;
            using (var writer = new FileStream(p.ScriptPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                byte[] bytes = Encoding.UTF8.GetBytes(deferred.Replace("\"A\"", "\"B\""));
                writer.Write(bytes);
                writer.Flush(true);
                await service.RefreshAsync();
                Check(ReferenceEquals(current, registry.TryGetPluginProvider(Id)) &&
                      ReferenceEquals(moved, registry.TryGetDescriptor(Id)),
                    "D03 sharing violation retains only the intact previous activation");
                beforeLock = registry.Generation;
            }
            await UntilAsync(() => registry.Generation > beforeLock && registry.TryGetDescriptor(Id)?.ExecutionHash != moved.ExecutionHash);
            var changedCode = (JintMusicSourceProvider)registry.TryGetPluginProvider(Id)!;
            var after = await changedCode.AuthenticateAsync(context, default);
            Check((await changedCode.SearchAsync(after, "x", "track", null, 10, default)).Items[0].Id == "B",
                "D03 interrupted update recovers on bounded retry and executes only replacement code");
            File.WriteAllText(p.ManifestPath, Manifest().Replace("\"entry\":\"source.js\"",
                "\"permissions\":{\"allowPrivateNetwork\":true},\"entry\":\"source.js\""));
            await UntilAsync(() => registry.GetSourceHealth(source) == SourcePluginHealthState.PendingPermissionReview);
            var unapproved = (JintMusicSourceProvider)registry.TryGetPluginProvider(Id)!;
            await ExpectFailureAsync(unapproved.AuthenticateAsync(context, default), "PluginPermissionChanged");
            Check(changed.Count > 1, "D03 permission expansion blocks execution before session creation");
            p.Write(Manifest(schema: 2));
            await UntilAsync(() => registry.TryGetDescriptor(Id)?.SchemaVersion == 2);
            source.ApprovedPermissionsHash = "";
            Check(registry.GetSourceHealth(source) == SourcePluginHealthState.Ready &&
                registry.TryGetDescriptor(Id)!.Layout is null, "D03 v2 reinstall restores old approval rules without custom UI");
            p.Write(script: deferred);
            await UntilAsync(() => registry.TryGetDescriptor(Id)?.ContentHash == installed.ContentHash);
            var restored = registry.TryGetDescriptor(Id)!;
            Check(restored.ActivationGeneration > moved.ActivationGeneration &&
                registry.GetSourceHealth(source) == SourcePluginHealthState.PendingPermissionReview,
                "D03 reinstall of identical package gets new activation and v3 approval gate");
            await service.RefreshAsync();
            Check(ReferenceEquals(restored, registry.TryGetDescriptor(Id)),
                "D03 unchanged manual rescan preserves provider generation");
            var active = (JintMusicSourceProvider)registry.TryGetPluginProvider(Id)!;
            source.ApprovedPermissionsHash = restored.PermissionsHash;
            var restoredSession = await active.AuthenticateAsync(context, default);
            var inFlight = active.SearchAsync(restoredSession, "hold", "track", null, 10, default);
            lock (changed) changed.Clear();
            Volatile.Write(ref denyList, true);
            await service.RefreshAsync();
            try
            {
                await inFlight.WaitAsync(TimeSpan.FromSeconds(2));
                throw new InvalidOperationException("A revoked package returned data after losing directory access.");
            }
            catch (OperationCanceledException) { }
            catch (WebDavException ex) when (ex.Code == "ResourceChanged") { }
            lock (changed) Check(changed.Contains(Id) && registry.TryGetPluginProvider(Id) is null,
                "D03 directory enumeration denial revokes sessions and cancels a real in-flight Jint export");
            await ExpectFailureAsync(active.SearchAsync(restoredSession, "old", "track", null, 10, default), "ResourceChanged");
            Volatile.Write(ref denyList, false);
            await service.RefreshAsync();
            Check(registry.TryGetDescriptor(Id)?.ActivationGeneration > restored.ActivationGeneration,
                "D03 restored directory access publishes a fresh activation");
            Directory.Move(p.Folder, Path.Combine(p.Root, ".removed"));
            await UntilAsync(() => registry.TryGetPluginProvider(Id) == null);
            Check(registry.GetSourceHealth(source) == SourcePluginHealthState.PluginMissing, "D03 uninstall retires provider");
        }
        finally { await service.ShutdownAsync(); }

        static async Task ExpectFailureAsync(Task task, string code)
        {
            try { await task; }
            catch (WebDavException ex) when (ex.Code == code) { return; }
            throw new InvalidOperationException("Expected provider rejection " + code);
        }
    }
}
