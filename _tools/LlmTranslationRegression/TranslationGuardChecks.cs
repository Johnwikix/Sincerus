using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using SQLite;
using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.Services;
using WinUIMusicPlayer.Services.Llm;
using WinUIMusicPlayer.Services.Lyrics;
using WinUIMusicPlayer.State;

internal static class TranslationGuardChecks
{
    private const string LocalEndpoint = "http://127.0.0.1:8000/v1";
    private const string OtherEndpoint = "https://other.example/v1";
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);

    internal static async Task RunAsync(string root, Action<bool, string> check)
    {
        var dir = Directory.CreateDirectory(Path.Combine(root, "translation-guards")).FullName;
        var settings = new LlmSettingsFile
        {
            FeatureEnabled = true,
            Profiles = [new() { Enabled = true, BaseUrl = LocalEndpoint }]
        };
        string config = Path.Combine(dir, "settings.json");
        File.WriteAllText(config, JsonSerializer.Serialize(settings, LlmSettingsJsonContext.Default.LlmSettingsFile));
        var parser = new LyricsParser();
        var cache = new LlmTranslationCache(() => Path.Combine(dir, "cache"));
        var handler = new RecordingHttpHandler { Responder = _ => Translation() };
        using var client = new LlmProtocolClient(handler, TimeSpan.Zero);
        using var service = new LlmTranslationService(NullLogger<LlmTranslationService>.Instance, parser,
            cache, client, new MemoryCredentialStore(), () => config);
        var lifecycle = new AppLifecycle();
        lifecycle.TransitionTo(AppPhase.Initializing);
        lifecycle.TransitionTo(AppPhase.Ready);
        var state = new AppState(lifecycle);
        var tasks = new ApplicationTasks(lifecycle);
        var db = new SQLiteAsyncConnection(Path.Combine(dir, "tracks.db"));
        var database = new MusicDatabaseService(db, parser);
        var search = new LyricsOnlineSearch { Handler = (_, _, _) => throw new InvalidOperationException("Unexpected network lookup.") };
        using var romanizer = new LyricsRomanizer();
        var library = new WebDavLibraryService();
        var refresh = new LyricsRefreshService(database, parser, search, library, service, romanizer, NullLogger<LyricsRefreshService>.Instance);
        using var loader = new LyricsLoader(state, refresh, tasks, NullLogger<LyricsLoader>.Instance);
        var actions = new LibraryTrackActions(state, database, tasks, NullLogger<LibraryTrackActions>.Instance,
            search, refresh, loader, service, parser);
        bool pronunciation = AppSettings.IsLyricsPronunciationEnabled;
        try
        {
            AppSettings.IsLyricsPronunciationEnabled = false;
            await actions.TranslateLyricsAsync([Track(dir, "cold")]);
            check(handler.Captured.Count == 1 && handler.Captured.Single().Uri.IsLoopback,
                "a cold manual batch uses the persisted configuration on first load");
            await CheckSidecarsAsync(dir, service, handler, actions, refresh, check);
            await CheckExpansionAsync(dir, service, handler, actions, refresh, parser, cache, check);
            await CheckPartialRetryAsync(parser, check);
            await CheckInvalidLrcAsync(dir, service, handler, actions, refresh, parser, cache, check);
            await CheckCacheBytesAsync(dir, service, handler, actions, parser, cache, check);
            await service.SetFeatureEnabledQuickAsync(false);
            await CheckLookupAsync(parser, cache, service, check);
            await CheckOnlineLyricsAsync(state, database, library, search, loader, check);
            await CheckQueueAsync(dir, service, handler, actions, state, check);
        }
        finally
        {
            AppSettings.IsLyricsPronunciationEnabled = pronunciation;
            lifecycle.TryBeginExit(out _);
            await tasks.DrainAsync().WaitAsync(Timeout);
            await db.CloseAsync();
        }
    }

    private static async Task CheckOnlineLyricsAsync(AppState state, MusicDatabaseService database,
        WebDavLibraryService library, LyricsOnlineSearch search, LyricsLoader loader, Action<bool, string> check)
    {
        var oldOrder = AppSettings.LyricsSourceOrder;
        var oldSearch = search.Handler;
        int reads = 0, searches = 0;
        string? key = null;
        database.RemoteSources[91] = new() { Id = 91, Kind = RemoteSourceKind.Plugin };
        library.ReadPluginLyrics = music =>
        {
            reads++;
            key = music.LocalTrackKey;
            return null;
        };
        search.Handler = (_, _, _) => { searches++; return Task.FromResult<LyricsDocument?>(null); };
        try
        {
            AppSettings.LyricsSourceOrder = "feiniu,online,file,database";
            foreach (bool live in new[] { false, true })
            {
                var music = new Music { SourceId = 91, OnlineTrack = new(live ? "radio" : "song", live) };
                state.Playback.CurrentPlayingMusic = music;
                var published = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                void Published(object? sender, System.ComponentModel.PropertyChangedEventArgs args)
                {
                    if (args.PropertyName == nameof(state.Presentation.UILyrics)) published.TrySetResult();
                }
                state.Presentation.PropertyChanged += Published;
                try
                {
                    loader.Load(music);
                    await published.Task.WaitAsync(Timeout);
                }
                finally { state.Presentation.PropertyChanged -= Published; }
                check(reads == 1 && key == "song" && searches == 1, live
                    ? "live radio skips plugin and online lyrics" : "temporary track retains readLyrics identity and online fallback");
            }
        }
        finally
        {
            state.Playback.CurrentPlayingMusic = null;
            AppSettings.LyricsSourceOrder = oldOrder;
            search.Handler = oldSearch;
            database.RemoteSources.Remove(91);
            library.ReadPluginLyrics = null;
        }
    }

    private static async Task CheckQueueAsync(string dir, LlmTranslationService service, RecordingHttpHandler handler,
        LibraryTrackActions actions, AppState state, Action<bool, string> check)
    {
        var settings = await service.GetSettingsAsync();
        settings.Profiles[0].SaveTranslationFile = false;
        await service.SaveAsync(settings);
        var scheduler = new VirtualUiScheduler();
        Task SubmitAndDefer(string name)
        {
            // ApplicationTasks.RunAsync yields exactly once before entering its delegate.
            // Hold that continuation while changing settings or explicitly pump it into the gate.
            var previous = SynchronizationContext.Current;
            SynchronizationContext.SetSynchronizationContext(scheduler);
            try { return actions.TranslateLyricsAsync(null, Track(dir, name)); }
            finally { SynchronizationContext.SetSynchronizationContext(previous); }
        }

        int before = handler.Calls;
        Task deferred = SubmitAndDefer("deferred");
        settings.Profiles[0].BaseUrl = OtherEndpoint;
        await service.SaveAsync(settings);
        await scheduler.WaitUntilAsync(() => deferred.IsCompleted);
        await deferred;
        check(handler.Calls == before, "a settings switch before the first continuation cannot redirect a submitted batch");

        foreach (string mode in new[] { "same", "switch", "shutdown" })
        {
            settings.Profiles[0].BaseUrl = LocalEndpoint;
            await service.SaveAsync(settings);
            before = handler.Calls;
            int progress = state.Operations.Begun;
            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            handler.AsyncResponder = async (_, _) =>
            {
                entered.TrySetResult();
                await release.Task.WaitAsync(Timeout);
                return Translation();
            };
            Task running = actions.TranslateLyricsAsync([Track(dir, "active")]);
            await entered.Task.WaitAsync(Timeout);
            Task queued = SubmitAndDefer("queued");
            await scheduler.PumpAsync();
            check(!queued.IsCompleted && handler.Calls == before + 1,
                "a second entry point waits for the active batch");
            try
            {
                if (mode != "same")
                {
                    if (mode == "switch")
                    {
                        settings.Profiles[0].BaseUrl = OtherEndpoint;
                        await service.SaveAsync(settings);
                    }
                    else state.Lifecycle.TryBeginExit(out _);
                    await scheduler.WaitUntilAsync(() => queued.IsCompleted);
                    check(!running.IsCompleted && state.Operations.Active == 1,
                        $"a queued batch is cancelled before a noncooperative HTTP handler returns ({mode})");
                }
            }
            finally { release.TrySetResult(); }
            await scheduler.WaitUntilAsync(() => queued.IsCompleted);
            await Task.WhenAll(queued, running).WaitAsync(Timeout);
            int expected = mode == "same" ? 2 : 1;
            check(handler.Captured.All(request => request.Uri.IsLoopback) && handler.Calls == before + expected &&
                  state.Operations.Begun == progress + expected && state.Operations.Active == 0,
                $"manual queue starts progress only for accepted requests, never redirects and drains ({mode})");
            handler.AsyncResponder = null;
        }
    }

    private static async Task CheckSidecarsAsync(string dir, LlmTranslationService service, RecordingHttpHandler handler,
        LibraryTrackActions actions, LyricsRefreshService refresh, Action<bool, string> check)
    {
        var settings = await service.GetSettingsAsync();
        settings.Profiles[0].BaseUrl = LocalEndpoint;
        settings.Profiles[0].SaveTranslationFile = true;
        await service.SaveAsync(settings);
        var automatic = Track(dir, "automatic");
        await refresh.SetLyrics(automatic, default);
        refresh.TryConsumeResolution(automatic, out var snapshot);
        File.WriteAllText(Path.ChangeExtension(automatic.Path, ".lrc"), "[00:01]Updated");
        var status = await refresh.TrySaveLocalTranslationAsync(automatic, snapshot!.LocalSource, "[00:01]old", default, static () => true);
        check(snapshot.LocalSource is not null && status == TranslationFileStatus.Skipped &&
              !File.Exists(Path.Combine(dir, "automatic_Translated.lrc")),
            "the automatic playback snapshot retains its source identity for late sidecar commits");
        foreach (string mode in new[] { "replace", "delete", "busy", "higher-priority", "unchanged", "embedded", "edited-embedded" })
        {
            var music = Track(dir, mode);
            string original = Path.ChangeExtension(music.Path, ".lrc");
            string target = Path.Combine(dir, mode + "_Translated.lrc");
            if (mode.EndsWith("embedded", StringComparison.Ordinal))
            {
                music.EmbeddedLyrics = File.ReadAllText(original);
                File.Delete(original);
                File.WriteAllText(music.Path, "placeholder audio");
            }
            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            handler.AsyncResponder = async (_, _) =>
            {
                entered.TrySetResult();
                await release.Task.WaitAsync(Timeout);
                return Translation();
            };
            Task batch = actions.TranslateLyricsAsync([music]);
            await entered.Task.WaitAsync(Timeout);
            using var busy = mode == "busy" ? File.Open(original, FileMode.Open, FileAccess.ReadWrite, FileShare.None) : null;
            switch (mode)
            {
                case "replace":
                    DateTime timestamp = File.GetLastWriteTimeUtc(original);
                    File.WriteAllText(original, "[00:01]Replaced replace");
                    File.SetLastWriteTimeUtc(original, timestamp);
                    break;
                case "delete": File.Delete(original); break;
                case "higher-priority": File.Copy(original, Path.ChangeExtension(music.Path, ".krc")); break;
                case "edited-embedded": music.EmbeddedLyrics = "[00:01]New embedded text"; break;
            }
            release.TrySetResult();
            await batch.WaitAsync(Timeout);
            handler.AsyncResponder = null;
            check(File.Exists(target) == (mode is "unchanged" or "embedded") && !Directory.EnumerateFiles(dir, "*.tmp").Any(),
                $"a staged local translation follows the original source at commit ({mode})");
            if (mode == "replace")
            {
                var latest = await refresh.ResolveAndProjectAsync(music, default);
                check(!latest.HasAuthoritativeTranslation && latest.Lines.Single().TransLateText.Length == 0 &&
                      latest.Document!.Original.Content.Contains("Replaced") && await service.TranslateAsync(music, latest.Document) is not null,
                    "a changed original receives neither the previous manual cache nor a stale authoritative file and can auto-translate");
            }
        }
    }

    private static string Repeated(int count) => string.Concat(Enumerable.Range(0, count)
        .Select(i => $"[{i / 60:00}:{i % 60:00}]")) + "English repeated line";

    private static async Task CheckExpansionAsync(string dir, LlmTranslationService service, RecordingHttpHandler handler,
        LibraryTrackActions actions, LyricsRefreshService refresh, LyricsParser parser, LlmTranslationCache cache, Action<bool, string> check)
    {
        cache.Clear();
        string language = service.CurrentTargetLanguage!;
        var tooLarge = Track(dir, "expanded", Repeated(1200));
        var source = parser.Import(Repeated(1200));
        string hash = LyricsTranslationPipeline.ComputeOriginalHash(parser.Parse(source, 0));
        int before = handler.Calls;
        handler.Responder = _ => Translation(new string('x', 450));
        check(await service.TranslateManuallyAsync(tooLarge, source) is null &&
              service.LastManualErrorResourceKey == "LlmErrTranslationTooLong" &&
              await service.TranslateAsync(tooLarge, source) is null && handler.Calls == before + 2 && cache.GetStats().EntryCount == 0,
            "1,200 timestamps sharing a 450-character response are rejected by both manual and automatic translation");
        await actions.TranslateLyricsAsync([tooLarge, Track(dir, "next")]);
        check(!File.Exists(Path.Combine(dir, "expanded_Translated.lrc")) && File.Exists(Path.Combine(dir, "next_Translated.lrc")) &&
              cache.TryGet(hash, language) is null && handler.Calls == before + 4,
            "one oversized song creates neither cache nor sidecar and does not interrupt the rest of the batch");

        handler.Responder = _ => Translation(new string('x', 500));
        var exact = parser.Import(Repeated(1024));
        string exactHash = LyricsTranslationPipeline.ComputeOriginalHash(parser.Parse(exact, 0));
        var exactLrc = await service.TranslateAsync(tooLarge, exact);
        check(exactLrc?.Length == LyricsParser.MaxContentLength && cache.TryGet(exactHash, language)?.TranslationLrc == exactLrc &&
              parser.Parse(exact with { TranslationLrc = exactLrc }, 0).All(line => line.Translation.Length == 500),
            "an expanded LRC exactly at the parser limit round-trips and aligns all repeated rows");
        var extra = parser.Import(Repeated(1024).Replace("[00:00]", "[100:00]"));
        check(await service.TranslateManuallyAsync(tooLarge, extra) is null &&
              service.LastManualErrorResourceKey == "LlmErrTranslationTooLong",
            "one extra minute digit over the size limit rejects the entire result");

        string overflow = exactLrc + "x";
        check(!cache.Save(exactHash, language, "test", overflow, true) &&
              cache.TryGet(exactHash, language)?.TranslationLrc == exactLrc,
            "a direct oversize save preserves the previous readable entry");
        string multiByte = new('译', LyricsParser.MaxContentLength / 2);
        check(await LyricsExporter.TryCreateTranslationFileIfAbsentAsync(Path.Combine(dir, "bytes.mp3"), multiByte, null, default) is null,
            "multibyte sidecars also respect the file reader's byte limit");

        cache.Clear();
        cache.Save(hash, language, "model", "[00:01]placeholder");
        string cacheFile = Directory.EnumerateFiles(Path.Combine(dir, "cache"), "*.json").Single();
        foreach (bool manual in new[] { false, true })
        {
            var polluted = new LlmTranslationCacheEntry
            {
                OriginalHash = hash, TargetLanguage = language, TranslationLrc = overflow, IsManualOverride = manual
            };
            File.WriteAllText(cacheFile, JsonSerializer.Serialize(polluted, LlmCacheJsonContext.Default.LlmTranslationCacheEntry));
            var result = await refresh.ResolveAndProjectAsync(tooLarge, default);
            check(result.Lines.Count == 1200 && result.Lines.All(line => line.TransLateText.Length == 0)
                  && result.DisplayedCacheTargetLanguage is null && cache.TryGet(hash, language) is null,
                $"an oversized legacy cache cannot suppress the original lyrics (manual={manual})");
        }
        handler.Responder = _ => Translation();
    }

    private static async Task CheckPartialRetryAsync(LyricsParser parser, Action<bool, string> check)
    {
        // The first two distinct lines each expand to 1,000 timestamps. On retry the long translation
        // moves from line two to line one. Retaining the old line two would exceed the song limit.
        string original = Repeated(1000) + " one\n" + Repeated(1000) + " two\n" +
            string.Join('\n', Enumerable.Range(3, 98).Select(i => $"[20:{i % 60:00}]Line {i}"));
        var prepared = LyricsTranslationPipeline.Prepare(parser, parser.Import(original), 0, "Deutsch", false, default)!;
        int attempts = 0;
        using var handler = new RecordingHttpHandler
        {
            Responder = request =>
            {
                using var body = JsonDocument.Parse(request.Body);
                string prompt = body.RootElement.GetProperty("messages")[1].GetProperty("content").GetString()!;
                var numbers = prompt.Split("Lines:\n")[1].Split('\n', StringSplitOptions.RemoveEmptyEntries)
                    .Select(line => int.Parse(line.Split('|')[0])).ToArray();
                if (numbers[0] == 26)
                    return new HttpResponseMessage(HttpStatusCode.TooManyRequests)
                        { Content = new StringContent("""{"error":{"message":"rate limit"}}""") };
                bool split = numbers[0] == 1 && numbers.Length == 50 && Interlocked.Increment(ref attempts) == 1;
                int Length(int n) => (numbers.Length, n) switch { (25, 2) => 490, (50, 1) => 100, _ => 1 };
                string text = split ? "1|x" : string.Join('\n', numbers.Select(n => $"{n}|{new string('x', Length(n))}"));
                string reason = split ? "length" : "stop";
                string payload = JsonEncodedText.Encode(text).Value;
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent($$$"""{"choices":[{"finish_reason":"{{{reason}}}","message":{"content":"{{{payload}}}"}}]}""")
                };
            }
        };
        using var client = new LlmProtocolClient(handler, TimeSpan.Zero);
        var lrc = await LyricsTranslationPipeline.TranslatePreparedAsync(client, new() { BaseUrl = LocalEndpoint },
            null, new Music(), prepared, default).WaitAsync(Timeout);
        check(attempts == 2 && lrc.Length == 126274 && lrc.Count(c => c == '\n') == 2098,
            "a 429 after a successful half-chunk discards its stale expansion before the serial retry");
    }

    private static async Task CheckInvalidLrcAsync(string dir, LlmTranslationService service, RecordingHttpHandler handler,
        LibraryTrackActions actions, LyricsRefreshService refresh, LyricsParser parser, LlmTranslationCache cache, Action<bool, string> check)
    {
        cache.Clear();
        var music = Track(dir, "invalid-timestamp");
        var document = parser.Import("[00:01]Original invalid-timestamp");
        string hash = LyricsTranslationPipeline.ComputeOriginalHash(parser.Parse(document, 0));
        string language = service.CurrentTargetLanguage!;
        handler.Responder = _ => Translation("词[00:61]尾");
        check(await service.TranslateManuallyAsync(music, document) is null &&
              service.LastManualErrorKind == LlmFailureKind.ContentOrFormatFailure &&
              await service.TranslateAsync(music, document) is null && cache.GetStats().EntryCount == 0,
            "invalid embedded timestamps are rejected before editor display or automatic caching");
        await actions.TranslateLyricsAsync([music]);
        check(!File.Exists(Path.Combine(dir, "invalid-timestamp_Translated.lrc")) && cache.GetStats().EntryCount == 0,
            "invalid output creates neither a manual override nor a sidecar");

        handler.Responder = _ => Translation("词[00:01.500]尾 [Chorus]");
        check(await service.TranslateManuallyAsync(music, document) == "[00:01.000]词[00:01.500]尾 [Chorus]\n",
            "valid word timestamps and ordinary bracketed lyrics remain usable");
        cache.Save(hash, language, "model", "[00:01]placeholder");
        string file = Directory.EnumerateFiles(Path.Combine(dir, "cache"), "*.json").Single();
        void WriteLegacy(string lrc, bool manual)
        {
            var entry = new LlmTranslationCacheEntry
            {
                OriginalHash = hash, TargetLanguage = language, TranslationLrc = lrc, IsManualOverride = manual
            };
            File.WriteAllText(file, JsonSerializer.Serialize(entry, LlmCacheJsonContext.Default.LlmTranslationCacheEntry));
        }
        foreach (bool manual in new[] { false, true })
        {
            if (manual) File.WriteAllText(Path.Combine(dir, "invalid-timestamp_Translated.lrc"), "[00:01]用户译文");
            foreach (string bad in new[] { "[00:01.000]词[00:61]尾", "[offset:999999999]\n[00:01]词", "no timed translation" })
            {
                WriteLegacy(bad, manual);
                var result = await refresh.ResolveAndProjectAsync(music, default);
                check(result.Lines.Single().TransLateText == (manual ? "用户译文" : "") &&
                      result.DisplayedCacheTargetLanguage is null && service.TryGetCacheEntry(hash, language) is null,
                    $"corrupt legacy cache leaves the original and any user translation intact (manual={manual})");
            }
        }
        WriteLegacy("[offset:0]\n[00:01]旧版译文", true);
        var legacy = await refresh.ResolveAndProjectAsync(music, default);
        check(legacy.Lines.Single().TransLateText == "旧版译文", "escaped legacy JSON with valid LRC metadata stays readable");
        handler.Responder = _ => Translation();
    }

    private static async Task CheckCacheBytesAsync(string dir, LlmTranslationService service, RecordingHttpHandler handler,
        LibraryTrackActions actions, LyricsParser parser, LlmTranslationCache cache, Action<bool, string> check)
    {
        cache.Clear();
        var document = parser.Import(Repeated(1000));
        var music = Track(dir, "multibyte", document.Original.Content);
        string language = service.CurrentTargetLanguage!;
        string hash = LyricsTranslationPipeline.ComputeOriginalHash(parser.Parse(document, 0));
        handler.Responder = _ => Translation(new string('译', 400));
        string? lrc = await service.TranslateAsync(music, document);
        check(lrc?.Length == 412000 && cache.TryGet(hash, language)?.TranslationLrc == lrc &&
              cache.GetStats().TotalBytes is > 1200000 and < 1300000,
            "400 Han characters at 1,000 timestamps round-trip as UTF-8 within the two MiB cache budget");

        cache.Clear();
        string escaped = string.Concat(Enumerable.Repeat("😀", 190));
        handler.Responder = _ => Translation(escaped);
        int used = service.GetCircuitStatus(100).DailyAutoUsed;
        int requests = handler.Calls;
        var temporary = await service.TranslateAsync(music, document);
        check(temporary?.Length == 392000 && cache.GetStats().EntryCount == 0 &&
              service.GetCircuitStatus(100).DailyAutoUsed == used + 1 && !service.GetCircuitStatus(100).IsBlocked &&
              await service.TranslateAsync(music, document) is null && handler.Calls == requests + 1,
            "JSON over two MiB permits temporary display, charges once and cools down just this track");
        await actions.TranslateLyricsAsync([music, Track(dir, "after-byte-limit")]);
        check(!File.Exists(Path.Combine(dir, "multibyte_Translated.lrc")) && cache.TryGet(hash, language) is null &&
              File.Exists(Path.Combine(dir, "after-byte-limit_Translated.lrc")),
            "a manual result exceeding both byte limits does not interrupt the next song");
        handler.Responder = _ => Translation();
    }

    private static Music Track(string dir, string name, string? original = null)
    {
        File.WriteAllText(Path.Combine(dir, name + ".lrc"), original ?? $"[00:01]Original {name}");
        return new Music { Path = Path.Combine(dir, name + ".flac"), Title = name };
    }

    private static HttpResponseMessage Translation(string text = "译文") => new(HttpStatusCode.OK)
    {
        Content = new StringContent($$$"""{"choices":[{"finish_reason":"stop","message":{"content":"1|{{{text}}}"}}]}""",
            Encoding.UTF8, "application/json")
    };

    private static async Task CheckLookupAsync(LyricsParser parser, LlmTranslationCache cache, LlmTranslationService service, Action<bool, string> check)
    {
        string longText = new string('a', 4089) + "😀" + new string('你', 2000);
        var unsorted = parser.Import($"[00:03]Later\n[00:01]  {longText}  \n[00:01]Second\n[00:00]Earlier");
        var oldBytes = Encoding.UTF8.GetBytes($"0|Earlier\n1000|{longText}\n1000|Second\n3000|Later\n");
        string oldHash = Convert.ToHexString(SHA256.HashData(oldBytes));
        check(LyricsTranslationPipeline.ComputeOriginalHash(parser.Parse(unsorted, 3000)) == oldHash &&
              LyricsTranslationPipeline.ComputeCacheLookupHash(parser, unsorted, default) == oldHash,
            "legacy hash bytes match for unsorted duplicates, trimmed text and multibyte UTF-8 across buffer boundaries");

        cache.Clear();
        var music = new Music();
        string Lines(string prefix) => string.Concat(Enumerable.Range(0, 300)
            .Select(i => $"[{i / 60:00}:{i % 60:00}.000]{prefix} {i}\n"));
        var document = parser.Import(Lines("English lyric line"), Lines("独立中文译文"));
        string hash = LyricsTranslationPipeline.ComputeOriginalHash(parser.Parse(document, 300000));
        string target = service.CurrentTargetLanguage!;
        long Measure()
        {
            for (int i = 0; i < 10; i++) Lookup();
            long before = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < 50; i++) Lookup();
            return (GC.GetAllocatedBytesForCurrentThread() - before) / 50;

            void Lookup()
            {
                var result = service.TryGetCachedTranslationEntryAsync(music, document);
                if (!result.IsCompletedSuccessfully || result.Result.TranslationLrc is not null)
                    throw new InvalidOperationException("Expected synchronous miss for authoritative lyrics.");
            }
        }

        long empty = Measure();
        string overlay = Lines("模型译文");
        check(cache.Save(hash, target, "model", overlay) && cache.TryGet(hash, target)?.TranslationLrc == overlay &&
              (await service.TryGetCachedTranslationEntryAsync(music, document with { TranslationLrc = null })).TranslationLrc == overlay,
            "automatic entry used for the allocation measurement is readable when the local translation is absent");
        long automatic = Measure();
        Console.WriteLine($"CACHE ALLOCATION 300 lines, feature off, B/lookup: empty={empty}, automatic={automatic}");
        cache.Save(hash, target, "model", overlay, isManualOverride: true, sourceTranslation: document.TranslationLrc);
        var result = await service.TryGetCachedTranslationEntryAsync(music, document);
        check(result.IsManualOverride && result.TranslationLrc == overlay && !service.CurrentActiveSnapshot.FeatureEnabled,
            "feature-off cache lookup still honors an explicit manual override bound to the source translation");
        cache.Remove(hash, target);
        cache.Save(hash, target, "model", overlay);
        await service.SetFeatureEnabledQuickAsync(true);
        check((await service.TryGetCachedTranslationEntryAsync(music, document)).TranslationLrc is null,
            "enabling the feature does not let automatic cache entries override existing local translations");
    }
}
