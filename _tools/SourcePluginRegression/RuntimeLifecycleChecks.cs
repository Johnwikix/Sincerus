using System.Net;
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

internal static class RuntimeLifecycleChecks
{
    public static async Task RunAsync(string root)
    {
        var directory = Directory.CreateDirectory(Path.Combine(root, "module-lifecycle", "fixture")).FullName;
        File.WriteAllText(Path.Combine(directory, "manifest.json"), """
            {"schemaVersion":3,"minHostVersion":"1.5.0","id":"fixture.module","name":{"default":"Fixture"},"entry":"source.js","catalogMode":"catalog"}
            """);
        var scanner = new SourcePluginScanner(new Version(2, 0));
        CompiledSourcePluginPayload Prepare(string text)
        {
            File.WriteAllText(Path.Combine(directory, "source.js"), text + Program.CatalogExports);
            return scanner.Scan(Path.GetDirectoryName(directory)!).Payloads["fixture.module"];
        }

        using var http = new HostHttpProxy();
        var state = new SourcePluginQuarantineStore(Path.Combine(root, "module-probes"));
        int quarantines = 0;
        using var pool = new JintPluginRuntimePool(http, NullLogger.Instance, state.BeginProbe, state.MarkProbeHealthy,
            (id, hash, reason) => { state.Quarantine(id, hash, reason); quarantines++; });
        var context = new SourceConnectionContext(new WebDavSource { ProviderId = "fixture.module", Kind = RemoteSourceKind.Plugin },
            new Dictionary<string, string>(), new Dictionary<string, string>(), "test", "en");

        var payload = Prepare("let i = 0; while (i < 1024) i++; export function probe() {}");
        Task<string?> Probe(CancellationToken token = default) =>
            pool.InvokeRawJsonAsync(payload, "probe", new PluginInvocationEnvelope(), context, token, maxStatements: 128);
        for (int i = 1; i <= 3; i++)
        {
            await ExpectAsync(() => Probe(), "PluginTimeout");
            if (state.CheckPreviousCrashOnStartup() is not null || quarantines != (i == 3 ? 1 : 0))
                throw new Exception("Module timeout failed to clean the crash probe or to count consecutive failures.");
        }

        await ExpectAsync(() => Probe(), "PluginQuarantined");
        if (quarantines != 1) throw new Exception("Repeated stale call emitted another quarantine.");

        payload = Prepare("throw new Error('bad config'); export function probe() {}");
        await ExpectAsync(() => Probe(), "PluginInvalid");
        if (state.CheckPreviousCrashOnStartup() is not null)
            throw new Exception("Handled module import error left a crash probe.");
        payload = Prepare("export function probe(ctx) { return ctx.crypto.base64Encode('ok'); }");
        try
        {
            await Probe(new CancellationToken(canceled: true));
            throw new Exception("Pre-canceled import succeeded.");
        }
        catch (OperationCanceledException) { }
        if (await Probe() != "\"b2s=\"" || state.CheckPreviousCrashOnStartup() is not null)
            throw new Exception("Corrected module did not recover.");

        payload = Prepare("export async function probe(ctx) { await ctx.delay(2); return 7; }");
        if (await Probe() != "7") throw new Exception("Delay did not resume inside the promise pump.");
        payload = Prepare("export async function probe(ctx) { await ctx.delay(5000); }");
        using (var cancel = new CancellationTokenSource())
        {
            Task operation = Probe(cancel.Token);
            cancel.Cancel();
            try
            {
                await operation.WaitAsync(TimeSpan.FromSeconds(1));
                throw new Exception("Expected delay cancellation.");
            }
            catch (OperationCanceledException) when (cancel.IsCancellationRequested) { }
        }

        var proxy = new WebProxy("http://127.0.0.1:51831/");
        using var request = new HttpRequestMessage(HttpMethod.Get, "https://example.org/status");
        if (!HostHttpProxy.IsSystemProxyHop(proxy, request, new DnsEndPoint("127.0.0.1", 51831)) ||
            HostHttpProxy.IsSystemProxyHop(proxy, request, new DnsEndPoint("127.0.0.1", 51832)) ||
            HostHttpProxy.IsSystemProxyHop(proxy, request, new DnsEndPoint("localhost", 51831)))
            throw new Exception("The proxy transport must match both the configured host and its port.");
        await ExpectAsync(() => HostHttpProxy.ValidateAddressPolicyAsync(new Uri("http://127.0.0.1:51831/"), false, default), "PluginHostBlocked");
        await TestProxyAsync(context);
        Console.WriteLine("PASS Module initialization, probe cleanup, recovery, and system proxy transport");
    }

    private static async Task TestProxyAsync(SourceConnectionContext context)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        await using var localProxy = builder.Build();
        int requests = 0;
        localProxy.Run(async request =>
        {
            Interlocked.Increment(ref requests);
            await request.Response.WriteAsync("local fixture");
        });
        await localProxy.StartAsync();
        try
        {
            // Use an explicit test proxy and a literal documentation address so
            // the regression requires neither public DNS nor internet access.
            var proxy = new WebProxy(localProxy.Urls.Single());
            using var http = new HostHttpProxy(proxy);
            var permissions = new MusicSourcePermissions(false, false, ["203.0.113.7", "127.0.0.1"], false, []);
            Task<PluginHttpResponseDto> Get(string url) => http.SendPluginApiRequestAsync(
                new PluginHttpRequestDto { Url = url }, permissions, context, false, default);
            var response = await Get("http://203.0.113.7/fixture");
            if (response.Status != 200 || response.Text != "local fixture")
                throw new Exception("An approved public destination could not use the local system proxy.");
            await ExpectAsync(() => Get(localProxy.Urls.Single()), "PluginHostBlocked");
            if (requests != 1) throw new Exception("Private destination should have failed before reaching the proxy.");
        }
        finally { await localProxy.StopAsync(); }
    }

    private static async Task ExpectAsync(Func<Task> action, string code)
    {
        try { await action(); }
        catch (WebDavException ex) when (ex.Code == code) { return; }
        throw new Exception($"Expected {code}.");
    }
}
