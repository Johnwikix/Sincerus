using System.Collections;
using System.Reflection;
using Microsoft.Extensions.Logging.Abstractions;
using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.Services.RemoteSources;
using WinUIMusicPlayer.Services.SourcePlugins;
using WinUIMusicPlayer.Services.WebDav;

namespace SourcePluginRegression;

internal static class PluginIsolationChecks
{
    public static async Task RunAsync()
    {
        string root = Directory.CreateTempSubdirectory("d03-").FullName;
        try
        {
            string dir = Directory.CreateDirectory(Path.Combine(root, "fixture")).FullName;
            File.WriteAllText(Path.Combine(dir, "manifest.json"), """
                {"schemaVersion":3,"minHostVersion":"1.5.0","id":"fixture.slot","name":{"default":"Fixture"},"entry":"source.js","catalogMode":"catalog"}
                """);
            File.WriteAllText(Path.Combine(dir, "source.js"), """
                let calls = 0;
                export function authenticate() {}
                export function resolveStream() {}
                export function enumerateCatalog() { return { tracks: [] }; }
                export function probe() { return ++calls; }
                export async function hold(ctx) { await ctx.delay(5000); return ++calls; }
                """);
            var payload = new SourcePluginScanner(new Version(2, 0)).Scan(root).Payloads["fixture.slot"];
            var descriptor = payload.Descriptor;
            SourceConnectionContext Account(int id, string user = "fixture") => new(
                new WebDavSource
                {
                    Id = id, UserName = user, Kind = RemoteSourceKind.Plugin, ProviderId = descriptor.Id,
                    ConfigurationRevision = 1, ApprovedPermissionsHash = descriptor.PermissionsHash
                }, new Dictionary<string, string>(), new Dictionary<string, string>(), "device", "en");

            using var http = new HostHttpProxy();
            string? identity = null;
            using var pool = new JintPluginRuntimePool(http, NullLogger.Instance, (_, hash) => identity = hash);
            Task<string?> Run(SourceConnectionContext context, string export = "probe") =>
                pool.InvokeRawJsonAsync(payload, export, new(), context, default);

            using var first = new CancellationTokenSource();
            using var second = new CancellationTokenSource();
            var a = Account(1) with { Retirement = first.Token };
            var b = Account(2) with { Retirement = second.Token };
            Assert(await Run(a) == "1" && await Run(b) == "1" && await Run(a) == "2" && await Run(b) == "2",
                "each instance keeps its own module globals");
            Assert(identity == descriptor.ExecutionHash, "crash probes use the execution identity");
            Assert(Occupancy(pool) is (1, 2), "two accounts retain at most two engines in the lane");
            first.Cancel();
            Assert(Occupancy(pool) is (1, 1), "account retirement immediately drops its idle engine");
            await CanceledAsync(Run(a));
            Assert(await Run(b) == "3", "unaffected instance keeps its session");
            var changed = Account(2, "replacement");
            Assert(await Run(changed) == "1" && await Run(changed) == "2" &&
                   await Run(changed with { }) == "1", "account replacement and reauthentication reset module globals");
            changed.Source.ConfigurationRevision++;
            Assert(await Run(changed) == "1", "changed revision cannot reuse old state");
            pool.InvalidatePlugin(descriptor.Id);
            for (int i = 0; i < 32; i++)
            {
                var draft = Account(i % 2 == 0 ? 0 : 1) with { IsDraft = i % 2 != 0 };
                if (await Run(draft) != "1" || await Run(draft) != "1")
                    throw new Exception("D03 draft retained module state");
            }
            Assert(Occupancy(pool) is (0, 0), "32 probes of unsaved and edited sources leave no slots or buckets");

            var blocked = Account(3);
            blocked.Source.ApprovedPermissionsHash = "";
            var provider = new JintMusicSourceProvider(payload, pool, http);
            try
            {
                await provider.AuthenticateAsync(blocked, default);
                throw new Exception("D03 empty authorization unexpectedly executed");
            }
            catch (WebDavException ex) when (ex.Code == "PluginPermissionChanged") { }
            Assert(Occupancy(pool) is (0, 0), "empty v3 permission hash rejected before authentication");

            var cover = OnlineCoverIdentity.Capture(b.Source, descriptor, "same");
            Assert(cover.Length != 0 && cover != OnlineCoverIdentity.Capture(a.Source, descriptor, "same") &&
                cover != OnlineCoverIdentity.Capture(changed.Source, descriptor, "same") &&
                cover != OnlineCoverIdentity.Capture(b.Source, descriptor with { ExecutionHash = "v3:replacement" }, "same") &&
                OnlineCoverIdentity.Capture(blocked.Source, descriptor, "same") == "",
                "cover identity separates instance, account and execution, blocks unapproved reads");

            // Two real asynchronous calls occupy both permits. A third account has to wait.
            var left = Run(Account(3), "hold");
            var right = Run(Account(4), "hold");
            var waiter = Run(Account(5));
            Assert(!left.IsCompleted && !right.IsCompleted && !waiter.IsCompleted,
                "a third account cannot increase the per-lane concurrency limit");
            payload.Retire();
            pool.InvalidatePlugin(descriptor.Id);
            await Task.WhenAll(CanceledAsync(left), CanceledAsync(right), CanceledAsync(waiter));
            Assert(Occupancy(pool) is (0, 0), "retired package releases both borrowers and the queued call");
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    private static async Task CanceledAsync(Task task)
    {
        try
        {
            await task.WaitAsync(TimeSpan.FromSeconds(2));
            throw new Exception("D03 retired session returned a result");
        }
        catch (OperationCanceledException) { }
        catch (WebDavException ex) when (ex.Code == "ResourceChanged") { }
    }

    // Read only after the controlled invocation/cancellation has settled.
    internal static (int Buckets, int Slots) Occupancy(JintPluginRuntimePool pool)
    {
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        var buckets = (IDictionary)typeof(JintPluginRuntimePool).GetField("_buckets", flags)!.GetValue(pool)!;
        int retained = 0;
        foreach (object bucket in buckets.Values)
            retained += ((ICollection)bucket.GetType().GetField("_idle", flags)!.GetValue(bucket)!).Count;
        return (buckets.Count, retained);
    }

    private static void Assert(bool condition, string name)
    {
        if (!condition) throw new Exception("D03 " + name);
        Console.WriteLine("PASS D03 " + name);
    }
}
