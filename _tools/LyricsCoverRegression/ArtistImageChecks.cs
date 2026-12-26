using Lyricify.Lyrics.Providers.Web;
using Microsoft.Extensions.Logging.Abstractions;
using System.Diagnostics;
using System.Net;
using WinUIMusicPlayer.Helper;
using WinUIMusicPlayer.Services;
using WinUIMusicPlayer.Utils;
using WinUIMusicPlayer.WebService;

internal static class ArtistImageChecks
{
    private static void Check(bool value, string message)
    {
        if (!value) throw new InvalidOperationException(message);
    }

    internal static async Task CacheAsync()
    {
        var root = Directory.CreateTempSubdirectory("artist-test-");
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int calls = 0, active = 0;
        bool overLimit = false;
        async Task<ArtistPhoto?> Fetch(string name, string title, string album, CancellationToken token)
        {
            Interlocked.Increment(ref calls);
            if (Interlocked.Increment(ref active) > 2) overLimit = true;
            try
            {
                if (name == "hold")
                {
                    held.TrySetResult();
                    try { await Task.Delay(Timeout.Infinite, token); }
                    finally { cancelled.TrySetResult(); }
                }
                if (name == "temporary") throw new IOException();
                if (name == "empty") return null;
                if (active == 2) started.TrySetResult();
                await release.Task.WaitAsync(token);
                return new("qq", name, System.Text.Encoding.UTF8.GetBytes(name));
            }
            finally { Interlocked.Decrement(ref active); }
        }

        var service = new ArtistImageService(Fetch, NullLogger<ArtistImageService>.Instance);
        IArtistImageSource source = service;
        try
        {
            service.Configure(root.FullName, true);
            Check(!source.CanLoad("Unknown Artist"), "unknown artist should stay local");
            using (var scrolledAway = new CancellationTokenSource())
            {
                var pending = source.RefreshAsync("skipped", "", "", null, scrolledAway.Token);
                scrolledAway.Cancel();
                try { await pending; throw new Exception("off-screen tile was not cancelled"); }
                catch (OperationCanceledException) { }
            }
            using var first = new CancellationTokenSource();
            var grid = source.RefreshAsync("alpha", "duet", "", null, first.Token);
            var detail = source.RefreshAsync("ALPHA", "duet", "", null, default);
            var second = source.RefreshAsync("beta", "duet", "", null, default);
            var next = source.RefreshAsync("gamma", "song", "", null, default);
            await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            first.Cancel();
            try { await grid; throw new Exception("cancelled grid completed"); }
            catch (OperationCanceledException) { }
            Check(calls == 2, "duplicate or unbounded network requests");
            release.SetResult();
            var results = await Task.WhenAll(detail, second, next);
            Check(calls == 3 && !overLimit && results[0]?.Hash != results[1]?.Hash, "wrong duet identity");
            Check(File.ReadAllText(results[0]!.Path!) == "alpha", "bad image");
            var fresh = await source.LookupAsync("alpha", default);
            Check(fresh?.RetryUtc > DateTime.UtcNow.AddDays(29), "wrong fresh TTL");
            long start = Stopwatch.GetTimestamp();
            long baseline = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < 10000; i++)
                Check(ReferenceEquals(fresh, source.LookupAsync("Alpha", default).Result), "metadata index miss");
            long bytes = GC.GetAllocatedBytesForCurrentThread() - baseline;
            Console.WriteLine($"artist index: 10000 hits, {bytes} B, {Stopwatch.GetElapsedTime(start).TotalMilliseconds:F2} ms");

            await source.RefreshAsync("empty", "", "", null, default);
            var retry = await source.RefreshAsync("temporary", "", "", null, default);
            Check(retry?.RetryUtc < DateTime.UtcNow.AddMinutes(3), "no temporary backoff");
            service.Configure(root.FullName, false);
            int disabledCalls = calls;
            Check(!source.AutoEnabled && await source.LookupAsync("alpha", default) is null &&
                await source.RefreshAsync("alpha", "", "", null, default) is null, "disabled requests");
            var png = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII=");
            await service.SetManualAsync("Alpha", png, default);
            var manual = await source.LookupAsync("ALPHA", default);
            Check(manual?.RetryUtc == DateTime.MaxValue && File.ReadAllBytes(manual.Path!).SequenceEqual(png),
                "manual portrait unavailable when auto disabled");
            try { await service.SetManualAsync("alpha", [1, 2], default); throw new Exception("accepted bad image"); }
            catch (InvalidDataException) { }
            service.Configure(root.FullName, true);
            Check(await source.LookupAsync("alpha", default) == manual, "automatic cache beat user portrait");
            using (PlaybackCoverCache.BeginClear())
            {
                service.Configure(root.FullName, true, clear: true);
                Check(await source.LookupAsync("alpha", default) == manual && !source.AutoEnabled,
                    "manual cover must stay visible while clearing the automatic cache");
            }
            await service.SetManualAsync("alpha", null, default);
            Check(!File.Exists(manual!.Path) && calls == disabledCalls, "manual reset or network isolation failed");
            service.Configure(root.FullName, true);
            Check(await source.LookupAsync("alpha", default) == fresh, "offline recovery failed");
            Check((await source.LookupAsync("empty", default))?.RetryUtc > DateTime.UtcNow.AddDays(6), "miss TTL");
            Check(await source.LookupAsync("temporary", default) is null, "network error persisted");
            var expired = fresh! with { RetryUtc = DateTime.UtcNow.AddDays(-1) };
            var originalIndex = Directory.GetFiles(Path.GetDirectoryName(fresh!.Path!)!, "*.json")
                .Single(file => File.ReadAllText(file).Contains("\"Name\":\"alpha\""));
            var meta = System.Text.Json.JsonSerializer.Deserialize(File.ReadAllBytes(originalIndex),
                ArtistImageJson.Default.ArtistImageMetadata)!;
            File.WriteAllBytes(originalIndex, System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(
                meta with { RetryUtc = expired.RetryUtc }, ArtistImageJson.Default.ArtistImageMetadata));
            service.Configure(root.FullName, false);
            service.Configure(root.FullName, true);
            var stale = await source.LookupAsync("alpha", default);
            Check(stale == expired && File.Exists(stale!.Path), "stale photo lost before refresh");
            var refreshed = await source.RefreshAsync("alpha", "", "", stale, default);
            Check(refreshed?.RetryUtc > DateTime.UtcNow.AddDays(29), "stale refresh did not renew TTL");

            foreach (var placeholder in new[] { ArtistPhoto.QqPlaceholderHash, ArtistPhoto.NeteasePlaceholderHash })
            {
                Check(ArtistPhoto.IsPlaceholder(placeholder) && !ArtistPhoto.IsPlaceholder(fresh.Hash!),
                    "provider placeholder detection");
                File.WriteAllBytes(originalIndex, System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(
                    meta with { Hash = placeholder }, ArtistImageJson.Default.ArtistImageMetadata));
                service.Configure(root.FullName, true, clear: true);
                Check(await source.LookupAsync("alpha", default) is null, "old placeholder still visible");
                Check(await source.LookupAsync("alpha", default) is null, "placeholder retained in memory");
            }
            int notifications = 0;
            source.Changed += (name, hash) =>
            {
                if (name == "alpha" && hash == fresh.Hash) notifications++;
            };
            var replacement = await source.RefreshAsync("alpha", "", "", null, default);
            Check(notifications == 1, "completed refresh did not notify the other artist view exactly once");
            Check(replacement?.Hash == fresh.Hash && await source.LookupAsync("alpha", default) == replacement,
                "placeholder blocked the replacement before its original expiry");

            var inFlight = source.RefreshAsync("hold", "", "", null, default);
            await held.Task.WaitAsync(TimeSpan.FromSeconds(5));
            using (PlaybackCoverCache.BeginClear())
            {
                service.Configure(root.FullName, true, clear: true);
                await cancelled.Task.WaitAsync(TimeSpan.FromSeconds(5));
                Check(await inFlight is null && !source.AutoEnabled &&
                    await source.LookupAsync("alpha", default) is null &&
                    await source.RefreshAsync("alpha", "", "", null, default) is null, "late cache publication");
            }
            service.Configure(Path.Combine(root.FullName, "next"), true);
            Check(await source.LookupAsync("alpha", default) is null, "cache root leaked");
        }
        finally
        {
            release.TrySetResult();
            await service.StopAsync();
            root.Delete(true);
        }
    }

    internal static async Task ProviderAsync(LrcService service)
    {
        var previous = BaseApi.HttpClient;
        int count = 0;
        var token = new CancellationTokenSource();
        try
        {
            using var client = new HttpClient(new StubHandler(request =>
            {
                count++;
                var uri = request.RequestUri!;
                if (uri.Host == "music.163.com")
                {
                    Check(uri.Scheme == "https" && uri.Query.Contains("type=100") && !request.Headers.Contains("Cookie"),
                        "public Netease search must not send the legacy client cookie");
                    return new(HttpStatusCode.OK) { Content = new StringContent("""{"code":200,"result":{"artistCount":0}}""") };
                }
                string query = request.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
                string reply = query.Contains("\"search_type\":1")
                    ? """{"code":0,"req_1":{"code":0,"data":{"code":0,"body":{"singer":{"list":[{"singerName":"A","singerMID":"one","singerPic":"http://y.gtimg.cn/music/photo_new/T001R150x150M000one_2.jpg"},{"singerName":"A","singerMID":"two","singerPic":"https://y.gtimg.cn/two.jpg"}]}}}}}"""
                    : """{"code":0,"req_1":{"code":0,"data":{"code":0,"body":{"song":{"list":[{"title":"duet","album":{"title":"album"},"singer":[{"name":"B","mid":"other"},{"name":"A","mid":"two"}]}]}}}}}""";
                return new(HttpStatusCode.OK) { Content = new StringContent(reply) };
            }));
            BaseApi.HttpClient = client;
            var selected = await LrcService.FindQqArtistAsync("A", "duet", "album", default);
            Check(selected?.Id == "two" && count == 2, "failed to disambiguate second singer");
            Check(await service.GetArtistPhotoAsync("A", "wrong", "album", default) is null, "wrong song matched");
            Check(await service.GetArtistPhotoAsync("A.", "", "", default) is null, "near match");
            int qqRequests = 0, neteaseRequests = 0;
            using var failed = new HttpClient(new StubHandler(request =>
            {
                if (request.RequestUri!.Host != "music.163.com")
                {
                    qqRequests++;
                    return new(HttpStatusCode.OK) { Content = new StringContent("""{"code":-1}""") };
                }
                neteaseRequests++;
                return new(HttpStatusCode.OK) { Content = new StringContent("""{"code":200,"result":{"artistCount":0}}""") };
            }));
            BaseApi.HttpClient = failed;
            for (int i = 0; i < 5; i++)
            {
                try { await service.GetArtistPhotoAsync("A", "", "", default); throw new Exception("outage treated as miss"); }
                catch (IOException) { }
            }
            Check(qqRequests == 3 && neteaseRequests == 5, "provider cooldown must leave fallback available");
            token.Cancel();
            try { await service.GetArtistPhotoAsync("A", "", "", token.Token); throw new Exception("cancellation ignored"); }
            catch (OperationCanceledException) { }
        }
        finally
        {
            BaseApi.HttpClient = previous;
            token.Dispose();
        }
    }
}
