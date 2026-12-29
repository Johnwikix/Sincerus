using System.Net;
using System.Net.Http.Headers;
using SQLite;
using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.Services;
using WinUIMusicPlayer.Services.WebDav;

internal static class PluginAudioCacheChecks
{
    public static async Task RunAsync(CancellationToken token)
    {
        var root = Directory.CreateTempSubdirectory("plugin-cache-");
        try
        {
            var db = await LibraryDatabaseMigration.OpenAsync(null, root.FullName, async (connection, upgrading) =>
            {
                await connection.CreateTableAsync<Music>();
                await connection.CreateTableAsync<SongRecord>();
                await MusicDatabaseService.EnsureRemoteCatalogSchemaAsync(connection, upgrading);
            }, _ => throw new CheckException("unexpected backup of fresh fixture"));
            try { await VerifyAsync(db, root.FullName, token); }
            finally { await db.CloseAsync(); }
        }
        finally { root.Delete(recursive: true); }
        Console.WriteLine("PASS plugin media version, offline replay, rescan, stale write and range checks");
    }

    private static async Task VerifyAsync(SQLiteAsyncConnection db, string root, CancellationToken token)
    {
        var store = new MusicDatabaseService(db);
        var source = new WebDavSource { Kind = RemoteSourceKind.Plugin, ProviderId = "openlist",
            Name = "Cloud", BaseUri = "http://fixture/", Roots = "/音符🎵/" };
        await db.InsertAsync(source);
        const string path = "/音符🎵/sample.wav";
        var data = new byte[8192];
        Random.Shared.NextBytes(data);
        var listed = new WebDavEntry(path, "sample.wav", false, data.Length, "", DateTimeOffset.UtcNow) { IsPluginFile = true };
        var inserted = await store.CommitRemoteEntriesAsync(source, source.Roots, "first", [listed], token: token);
        int id = inserted.Single().Id;
        var cache = new RemoteAudioCache();
        cache.Configure(true, root, null);
        using var slots = new SemaphoreSlim(3, 3);
        WebDavResponse Response(long start, long end, string tag = "\"a\"", string url = "http://fixture/audio",
            DateTimeOffset? modified = null, bool redirected = false)
        {
            Program.Check(slots.Wait(0), "response not disposed");
            var segment = new MemoryStream(data, (int)start, (int)(end - start + 1), false);
            var message = new HttpResponseMessage(HttpStatusCode.PartialContent)
            {
                RequestMessage = new HttpRequestMessage(HttpMethod.Get, url), Content = new StreamContent(segment)
            };
            if (tag != "") message.Headers.ETag = EntityTagHeaderValue.Parse(tag);
            message.Content.Headers.ContentRange = new ContentRangeHeaderValue(start, end, data.Length);
            message.Content.Headers.LastModified = modified;
            return new WebDavResponse(message, segment, slots, null, isRedirected: redirected);
        }

        Task<WebDavResponse> Open(long? start, long? end, bool foreground, CancellationToken ct) =>
            Task.FromResult(Response(start!.Value, end!.Value));
        Task<bool> Bind(string version, CancellationToken ct) => store.TryBindPluginAudioVersionAsync(source, listed, version, ct);
        await using (var play = await RemoteReadSession.CreateAsync(Open, listed, cache, path, true, token, bindMediaVersion: Bind))
        {
            var bytes = new byte[data.Length];
            int count = await play.ReadAsync(bytes, 0, token);
            Program.Check(count == bytes.Length && bytes.SequenceEqual(data), "first network read");
        }
        var track = await store.GetRemoteTrackAsync(id) ?? throw new CheckException("track missing");
        var entry = listed with { ETag = track.ETag };
        Program.Check(entry.HasMediaVersion && cache.HasCompleteFile(path, entry), "verified cache not committed on disposal");
        var repeat = await store.CommitRemoteEntriesAsync(source, source.Roots, "again", [listed], token: token);
        Program.Check(repeat.Count == 0 && (await store.GetRemoteTrackAsync(id))?.ETag == track.ETag, "rescan dropped version");
        await using (var offline = await RemoteReadSession.CreateAsync((_, _, _, _) => throw new CheckException("offline network"),
            entry, cache, path, true, token, cacheOnly: true))
        {
            var bytes = new byte[99];
            int count = await offline.ReadAsync(bytes, 123, token);
            Program.Check(offline.NetworkBytes == 0 && count == bytes.Length && data.AsSpan(123, count).SequenceEqual(bytes), "offline replay");
        }

        foreach (var invalid in new[] { Response(0, 0, ""), Response(0, 0, "W/\"a\""), Response(0, 0, redirected: true) })
        {
            await using (invalid)
                Program.Check(RemoteResourceVersion.ProbeMediaVersion(listed, invalid, 0) == null, "accepted weak or redirected probe");
        }
        await using (var mismatch = Response(0, 0, modified: listed.Modified!.Value.AddSeconds(5)))
            Program.Check(RemoteResourceVersion.ProbeMediaVersion(listed, mismatch, 0) == null, "wrong Last-Modified");
        foreach (var stale in new[] { Response(0, 1, "\"b\""), Response(0, 1, url: "http://fixture/replaced") })
        {
            await using (stale)
            {
                try { new RemoteResourceVersion(entry).Validate(stale); throw new CheckException("mixed versions"); }
                catch (WebDavException ex) when (ex.Code == "ResourceChanged") { }
            }
        }

        var changed = listed with { Modified = listed.Modified.Value.AddSeconds(1) };
        await store.CommitRemoteEntriesAsync(source, source.Roots, "changed", [changed], token: token);
        Program.Check((await store.GetRemoteTrackAsync(id))?.ETag == "" && !await Bind(entry.ETag, token), "stale probe won race");
        Program.Check(await store.TryBindPluginAudioVersionAsync(source, changed, entry.ETag, token), "fresh probe rejected");
        var obsolete = await store.GetRemoteSourceAsync(source.Id);
        source.ConfigurationRevision++;
        source.BaseUri = "http://changed/";
        await store.SaveWebDavSourceAsync(source);
        Program.Check((await store.GetRemoteTrackAsync(id))?.ETag == "" &&
            !await store.TryBindPluginAudioVersionAsync(obsolete!, changed, entry.ETag, token), "settings edit reused old version");
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        try { await Bind(entry.ETag, cancelled.Token); throw new CheckException("cancelled probe committed"); }
        catch (OperationCanceledException) { }
        Program.Check(slots.CurrentCount == 3, "response lease leaked");
    }
}
