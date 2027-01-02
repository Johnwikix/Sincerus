using Microsoft.Extensions.Logging.Abstractions;
using SQLite;
using WinUIMusicPlayer;
using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.Services;
using WinUIMusicPlayer.Services.Lyrics;
using WinUIMusicPlayer.WebService;

internal static class LyricsPluginChecks
{
    internal static async Task RunAsync(LrcService service)
    {
        string root = Directory.CreateTempSubdirectory("lyrics-plugins-").FullName;
        var db = new SQLiteAsyncConnection(Path.Combine(root, "search.db"));
        var previous = AppSettings.OnlineLyricsProviders;
        string language = AppData.SystemLanguage;
        try
        {
            await db.ExecuteAsync("CREATE TABLE Music(Id INTEGER PRIMARY KEY)");
            await db.ExecuteAsync("INSERT INTO Music(Id) VALUES(1)");
            await db.CreateTableAsync<MusicLyrics>();
            var database = new MusicDatabaseService(db, new());
            await database.Lyrics.InitializeAsync();
            AppData.SystemLanguage = "en";
            var calls = new List<Uri>();
            var song = new Music { Id = 1, Title = "Song + & 春", Path = "sensitive-local-path" };
            void Write(string folder, string id, string endpoint)
            {
                Directory.CreateDirectory(Path.Combine(root, folder));
                File.WriteAllText(Path.Combine(root, folder, "manifest.json"), $$$"""
                    {"schemaVersion":1,"id":"{{{id}}}","name":"{{{id}}}","endpoint":"{{{endpoint}}}",
                     "query":{"name":"title","seconds":"durationSeconds"},"lyrics":"data.lines","translation":"data.trans"}
                    """);
            }
            Write("one", "a", "https://a.example/get");
            string manifest = Path.Combine(root, "one", "manifest.json");
            File.WriteAllText(manifest, File.ReadAllText(manifest).Replace("\"data.trans\"", "null"));
            Write("two", "b", "https://b.example/get");
            Write("zzz", "a", "https://duplicate.example/get");
            Write("invalid", "bad", "http://blocked.example/get");
            Write("invalid2", "bad2", "https://user@blocked.example/get");
            Write("invalid3", "a", "https://localhost/get");
            Write("invalid4", "b", "https://sub.localhost/get");
            Write("invalid5", "bad5", "https://127.0.0.1/get");
            Write("invalid6", "bad6", "https://a.example:444/get");
            var status = 200;
            Action? onFirstResponse = null;
            Task<(int, string)> Request(Uri uri, CancellationToken token)
            {
                token.ThrowIfCancellationRequested();
                calls.Add(uri);
                if (uri.Host == "a.example") onFirstResponse?.Invoke();
                return Task.FromResult(uri.Host == "a.example"
                    ? (status, """{"data":{"lines":"[00:01.00]A"}}""")
                    : (200, """{"data":{"lines":"[00:01.00]B","trans":"[00:01.00]中文译文"}}"""));
            }
            var catalog = new LyricsProviderCatalog(service, root, Request, NullLogger.Instance);
            var defaults = await catalog.GetOrderedAsync();
            Check(defaults.Length == 6 && defaults.Take(4).All(c => c.Enabled) && defaults.Skip(4).All(c => !c.Enabled),
                "legacy order, duplicate and invalid manifests, explicit plugin opt-in");
            OnlineLyricsPreference[] builtins = defaults.Take(4).Select(c => new OnlineLyricsPreference(c.Provider.Id, false)).ToArray();
            var a = new OnlineLyricsPreference("plugin.a", true, defaults[4].Provider.ManifestHash);
            var b = new OnlineLyricsPreference("plugin.b", true, defaults[5].Provider.ManifestHash);
            using var search = new LyricsOnlineSearch(database, catalog, new(), NullLogger<LyricsOnlineSearch>.Instance);
            AppSettings.OnlineLyricsProviders = builtins;
            Check(await search.SearchAsync(song, false, default) is null && calls.Count == 0, "default off");
            AppSettings.OnlineLyricsProviders = [a, b, ..builtins];
            await Match("A");
            Check(calls.Single().AbsoluteUri == "https://a.example/get?name=Song%20%2B%20%26%20%E6%98%A5&seconds=180",
                "only escaped declared metadata");
            AppSettings.OnlineLyricsProviders = [b, a, ..builtins];
            await Match("B");
            Check(calls.Count == 2 && calls[^1].Host == "b.example", "automatic search observes reordering");
            AppSettings.OnlineLyricsProviders = [a, b, ..builtins];
            AppData.SystemLanguage = "zh-CN";
            await Match("B");
            Check(calls.Count == 4, "translated result outranks original-only fallback");
            AppData.SystemLanguage = "en";
            status = 503;
            await Match("B");
            status = 404;
            await Match("B");
            await Match("B");
            Check(calls.Count == 9 && calls.Count(c => c.Host == "a.example") == 4,
                "temporary failure retries, only confirmed no-result skips subsequent lookup");
            // 在途手动搜索保留本轮顺序，仅跳过已撤销授权的来源。
            onFirstResponse = () => AppSettings.OnlineLyricsProviders = [b, a, ..builtins];
            Check(await search.SearchAsync(song, true, default) is not null && calls[^1].Host == "b.example",
                "manual fallback survives reordering while first provider is pending");
            AppSettings.OnlineLyricsProviders = [a, b, ..builtins];
            onFirstResponse = () => AppSettings.OnlineLyricsProviders = [a, b with { Enabled = false }, ..builtins];
            Check(await search.SearchAsync(song, true, default) is null && calls[^1].Host == "a.example",
                "manual search does not visit a provider disabled during the preceding request");
            onFirstResponse = null;
            AppSettings.OnlineLyricsProviders = [a, b, ..builtins];
            Write("one", "a", "https://changed.example/get");
            var replaced = new LyricsProviderCatalog(service, root, Request, NullLogger.Instance);
            var choices = await replaced.GetOrderedAsync();
            Check(!choices[0].Enabled && choices[1].Enabled, "manifest replacement requires fresh approval");
            AppSettings.OnlineLyricsProviders = [a with { ManifestHash = choices[0].Provider.ManifestHash }, ..builtins];
            using var fresh = new LyricsOnlineSearch(database, replaced, new(), NullLogger<LyricsOnlineSearch>.Instance);
            Check(await fresh.SearchAsync(song, false, default) is not null && calls[^1].Host == "changed.example",
                "newly approved manifest bypasses stale no-result for same ID");
            AppSettings.OnlineLyricsProviders = builtins;
            Check(await fresh.SearchAsync(song, true, default) is null, "explicit searches also respect disabled plugins");
            await CheckDocumentedSampleAsync(service, database, builtins);
            for (int i = 33; i >= 0; i--) Write($"00{i:D2}", $"sorted{i}", "https://a.example/get");
            var sorted = new List<LyricsProvider>();
            LyricsPlugin.Load(root, Request, sorted, NullLogger.Instance);
            Check(sorted.Select(p => p.Id).SequenceEqual(Enumerable.Range(0, 32).Select(i => $"plugin.sorted{i}")),
                "deterministic first 32 folders");

            async Task Match(string expected)
            {
                var match = await search.SearchAsync(song, false, default);
                Check(match?.Original.Content.EndsWith(expected) == true, $"expected automatic match {expected}, got {match?.Original.Content}");
            }
        }
        finally
        {
            AppSettings.OnlineLyricsProviders = previous;
            AppData.SystemLanguage = language;
            await db.CloseAsync();
            Directory.Delete(root, recursive: true);
        }
    }

    private static async Task CheckDocumentedSampleAsync(LrcService service, MusicDatabaseService database, OnlineLyricsPreference[] builtins)
    {
        var calls = new List<Uri>();
        bool throttled = false;
        int status = 429;
        string body = "\uFEFF" + """{"syncedLyrics":"[00:01.00]Sample"}""";
        var catalog = new LyricsProviderCatalog(service, Path.Combine(AppContext.BaseDirectory, "LyricsPluginSamples"),
            (uri, token) =>
            {
                token.ThrowIfCancellationRequested();
                calls.Add(uri);
                return Task.FromResult((status, body));
            }, NullLogger.Instance, host => host == "lrclib.net" && throttled);
        var choice = (await catalog.GetOrderedAsync()).Single(c => !c.Provider.IsBuiltIn);
        Check(choice.Provider.Id == "plugin.lrclib-get" && choice.Provider.Host == "lrclib.net" && !choice.Enabled,
            "documented sample loads disabled with the public LRCLIB host");
        AppSettings.OnlineLyricsProviders = [new(choice.Provider.Id, true, choice.Provider.ManifestHash), ..builtins];
        using var search = new LyricsOnlineSearch(database, catalog, new(), NullLogger<LyricsOnlineSearch>.Instance);
        var song = new Music { OnlineIdentity = "version-1", Duration = TimeSpan.FromSeconds(180.5) };
        Check(await search.SearchAsync(song, false, default) is null && calls.Single().AbsoluteUri ==
            "https://lrclib.net/api/get?track_name=Test%20Song&artist_name=Test%20Artist&album_name=Test%20Album&duration=181",
            "documented sample sends the required query and rounds half seconds up");
        throttled = true;
        for (int i = 0; i < 3; i++)
            Check(await search.SearchAsync(song, false, default) is null, "skip locally throttled requests");
        Check(calls.Count == 1, "no traffic during Retry-After");
        throttled = false;
        status = 200;
        Check((await search.SearchAsync(song, false, default))?.Original.Content.EndsWith("Sample") == true,
            "local skips do not open a network error circuit and the sample accepts UTF-8 BOM");
        body = """{"syncedLyrics":null}""";
        Check(await search.SearchAsync(song, false, default) is null, "null LRCLIB synced lyrics is a confirmed miss");
        body = """{"syncedLyrics":"[00:01.00]Another version"}""";
        Check(await search.SearchAsync(song, false, default) is null && calls.Count == 3, "same online identity reuses the miss");
        song.OnlineIdentity = "version-2";
        Check(await search.SearchAsync(song, false, default) is not null && calls.Count == 4,
            "equal metadata on different online tracks does not share a miss");
    }

    private static void Check(bool pass, string message)
    {
        if (!pass) throw new InvalidOperationException(message);
    }
}
