using System.Net;
using System.Text;
using Microsoft.Extensions.Logging.Abstractions;
using SQLite;
using WinUIMusicPlayer;
using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.Services;
using WinUIMusicPlayer.Services.Llm;
using WinUIMusicPlayer.Services.Lyrics;
using WinUIMusicPlayer.State;

internal static class SidecarAndAuthChecks
{
    public static async Task RunAsync(string tempRoot, Action<bool, string> check)
    {
        string dir = Directory.CreateDirectory(Path.Combine(tempRoot, "manual-sidecar")).FullName;
        var parser = new LyricsParser();
        var handler = new RecordingHttpHandler { Responder = _ => Translation() };
        using var client = new LlmProtocolClient(handler, TimeSpan.Zero);
        string cachePath = Path.Combine(dir, "cache");
        using var service = new LlmTranslationService(NullLogger<LlmTranslationService>.Instance, parser,
            new LlmTranslationCache(() => cachePath), client,
            new MemoryCredentialStore(), () => Path.Combine(dir, "Llm.json"));

        await CheckCredentialsAsync(service, parser, handler, check);
        await CheckFileCommitAsync(dir, check);
        await CheckBatchAsync(dir, parser, service, handler, check, () =>
        {
            cachePath = Path.Combine(dir, "blocked-cache");
            File.WriteAllText(cachePath, "not a directory");
        });
    }

    private static HttpResponseMessage Translation() => new(HttpStatusCode.OK)
    {
        Content = new StringContent("""{"choices":[{"finish_reason":"stop","message":{"content":"1|合成译文"}}]}""",
            Encoding.UTF8, "application/json")
    };

    private static async Task CheckCredentialsAsync(LlmTranslationService service, LyricsParser parser,
        RecordingHttpHandler handler, Action<bool, string> check)
    {
        foreach (var preset in LlmProviderPresets.All)
        {
            if (preset.Id is "custom" or "ollama" or "vllm") continue;
            var cloud = new LlmProviderProfile
            {
                BaseUrl = preset.BaseUrl,
                Protocol = preset.Protocol,
                Model = preset.DefaultModel
            };
            var test = await service.TestConnectionAsync(cloud, " ", useExplicitApiKey: true);
            check(test.ErrorCode == LlmErrorCode.ApiKeyRequired && handler.Calls == 0,
                $"{preset.Id} requires a key before sending a test request");
        }
        check(LlmAuthentication.RequiresApiKey(new() { BaseUrl = "https://API.OPENAI.COM.:443/v1#" })
            && LlmAuthentication.RequiresApiKey(new() { BaseUrl = "https://foo.cognitiveservices.azure.com" })
            && !LlmAuthentication.RequiresApiKey(new() { BaseUrl = "https://api.openai.com.private.example/v1" })
            && !LlmAuthentication.RequiresApiKey(new() { BaseUrl = "https://notopenai.azure.com" })
            && !LlmAuthentication.RequiresApiKey(new() { BaseUrl = "http://[::1]:11434/v1" }),
            "known provider hosts honor DNS case and trailing dots without matching proxy names or loopback");

        var settings = await service.GetSettingsAsync();
        var cloudProfile = settings.Profiles.Single();
        check(!settings.FeatureEnabled && !cloudProfile.Enabled && !cloudProfile.SaveTranslationFile,
            "new settings require explicit opt-in for the feature, automatic translation and sidecars");
        settings.FeatureEnabled = cloudProfile.Enabled = true;
        await service.SaveAsync(settings);
        var music = new Music { Title = "offline fixture" };
        var document = parser.Import("[00:01]Synthetic lyric marker");
        check(!service.IsFeatureReady && !service.CurrentActiveSnapshot.Enabled
            && await service.TranslateAsync(music, document) is null
            && await service.TranslateManuallyAsync(music, document) is null
            && service.LastManualErrorResourceKey == "LlmErrApiKeyRequired" && handler.Calls == 0,
            "a default model name alone permits neither automatic nor manual lyric requests");
        await service.SetApiKeyAsync(cloudProfile.Id, "fake-test-key");
        check(service.IsFeatureReady && service.CurrentActiveSnapshot.Enabled
            && (await service.TranslateManuallyAsync(music, document))?.Contains("合成译文") == true
            && handler.Captured.Single().Headers["Authorization"] == "Bearer fake-test-key",
            "a stored matching credential enables cloud translation");
        var blankDraft = await service.TestConnectionAsync(cloudProfile, "", useExplicitApiKey: true);
        check(blankDraft.ErrorCode == LlmErrorCode.ApiKeyRequired && handler.Calls == 1,
            "a cleared test draft does not silently reuse the saved key");

        settings.Profiles.Add(new() { Id = "second", BaseUrl = "https://api.deepseek.com/v1" });
        settings.ActiveProfileId = "second";
        await service.SaveAsync(settings);
        check(!service.IsFeatureReady && await service.TranslateManuallyAsync(music, document) is null && handler.Calls == 1,
            "switching to another cloud profile never borrows the first profile's key");
        settings.ActiveProfileId = cloudProfile.Id;
        await service.SaveAsync(settings);
        check(service.IsFeatureReady, "switching back restores the original credential state");
        await service.SetApiKeyAsync(cloudProfile.Id, null);
        check(!service.IsFeatureReady && await service.TranslateManuallyAsync(music, document) is null && handler.Calls == 1,
            "deleting the key revokes readiness and blocks further lyrics HTTP");

        foreach (string url in new[] { "https://api.openai.com.proxy.example/v1", "http://127.0.0.1:8000/v1" })
        {
            cloudProfile.BaseUrl = url;
            cloudProfile.Enabled = false;
            await service.SaveAsync(settings);
            check(service.IsFeatureReady && (await service.TranslateManuallyAsync(music, document))?.Contains("合成译文") == true
                && !handler.Captured.Last().Headers.ContainsKey("Authorization"),
                $"a keyless compatible endpoint remains usable: {url}");
        }
    }

    private static async Task CheckFileCommitAsync(string dir, Action<bool, string> check)
    {
        string target = Path.Combine(dir, "racing_Translated.lrc");
        int attempts = 0;
        var raced = await LyricsExporter.TryCreateTranslationFileIfAbsentAsync(
            Path.Combine(dir, "racing.mp3"), "generated", null, default, () =>
            {
                // The second validation runs after writing the temporary file and just before the atomic move.
                if (++attempts == 2) File.WriteAllText(target, "late edit");
                return true;
            });
        check(raced.Status == TranslationFileStatus.Preserved && File.ReadAllText(target) == "late edit",
            "another writer wins a last-moment sidecar creation race");

        int votes = 0;
        var skipped = await LyricsExporter.TryCreateTranslationFileIfAbsentAsync(
            Path.Combine(dir, "revoked.mp3"), "generated", null, default, () => ++votes == 1);
        check(skipped.Status == TranslationFileStatus.Skipped && !File.Exists(Path.Combine(dir, "revoked_Translated.lrc"))
            && !Directory.EnumerateFiles(dir, "*.tmp").Any(),
            "revoking sidecar permission before commit discards the staged file");
    }

    private static async Task CheckBatchAsync(string dir, LyricsParser parser, LlmTranslationService service,
        RecordingHttpHandler handler, Action<bool, string> check, Action blockCache)
    {
        var lifecycle = new AppLifecycle();
        lifecycle.TransitionTo(AppPhase.Initializing);
        lifecycle.TransitionTo(AppPhase.Ready);
        var state = new AppState(lifecycle);
        var tasks = new ApplicationTasks(lifecycle);
        var db = new SQLiteAsyncConnection(Path.Combine(dir, "actions.db"));
        var database = new MusicDatabaseService(db, parser);
        var search = new LyricsOnlineSearch { Handler = (_, _, _) => throw new InvalidOperationException("Unexpected online lookup.") };
        using var romanizer = new LyricsRomanizer();
        var refresh = new LyricsRefreshService(database, parser, search, new WebDavLibraryService(), service, romanizer,
            NullLogger<LyricsRefreshService>.Instance);
        using var loader = new LyricsLoader(state, refresh, tasks, NullLogger<LyricsLoader>.Instance);
        var actions = new LibraryTrackActions(state, database, tasks, NullLogger<LibraryTrackActions>.Instance,
            search, refresh, loader, service, parser);
        var previousWindow = App.MainWindow;
        string previousOrder = AppSettings.LyricsSourceOrder;
        try
        {
            App.MainWindow = new(new());
            AppSettings.LyricsSourceOrder = LyricsSourcePriority.DefaultOrder;
            var settings = await service.GetSettingsAsync();
            var profile = LlmTranslationService.GetActiveProfile(settings)!;
            profile.SaveTranslationFile = true;
            await service.SaveAsync(settings);

            Music Track(string name)
            {
                File.WriteAllText(Path.Combine(dir, name + ".lrc"), $"[00:01]Original {name}");
                return new() { Path = Path.Combine(dir, name + ".mp3"), Title = name };
            }

            string Sidecar(string name) => Path.Combine(dir, name + "_Translated.lrc");
            var created = Track("created");
            var existing = Track("existing");
            var edited = Track("edited");
            var blocked = Track("blocked");
            const string previousTranslation = "[00:01]用户译文";
            File.WriteAllText(Sidecar("existing"), previousTranslation);
            Directory.CreateDirectory(Sidecar("blocked"));
            handler.Responder = request =>
            {
                if (request.Body.Contains("Original edited"))
                    File.WriteAllText(Sidecar("edited"), previousTranslation);
                return Translation();
            };
            await actions.TranslateLyricsAsync([created, existing, edited, blocked]);
            check(state.Shell.InfoBarMessage.StartsWith("Created=1 Preserved=2 Failed=1", StringComparison.Ordinal)
                && File.ReadAllText(Sidecar("created")).Contains("合成译文")
                && File.ReadAllText(Sidecar("existing")) == previousTranslation
                && File.ReadAllText(Sidecar("edited")) == previousTranslation
                && Directory.Exists(Sidecar("blocked")) && !Directory.EnumerateFiles(dir, "*.tmp").Any(),
                "batch reports created, preserved and failed files separately, including concurrent edits and directory collisions");
            var playback = await refresh.ResolveAndProjectAsync(created, default);
            check(playback.SelectedSource == LyricsSource.File && playback.HasAuthoritativeTranslation
                && playback.Document!.TranslationLrc!.Contains("合成译文") && playback.Lines.Single().TransLateText == "合成译文",
                "a newly created file is loaded through the production file resolver and playback projection");
            var overridden = await refresh.ResolveAndProjectAsync(existing, default);
            check(overridden.Document!.TranslationLrc!.Contains("用户译文")
                && overridden.Lines.Single().TransLateText == "合成译文",
                "right-click display override keeps the original independent translation file intact");

            var revoke = Track("switch");
            handler.AsyncResponder = async (request, token) =>
            {
                if (request.Body.Contains("Original switch"))
                {
                    profile.SaveTranslationFile = false;
                    await service.SaveAsync(settings, token);
                }
                return Translation();
            };
            await actions.TranslateLyricsAsync([Track("before"), revoke]);
            check(state.Shell.InfoBarMessage.StartsWith("Created=1 Preserved=0 Failed=0" + Environment.NewLine + "Skipped=1", StringComparison.Ordinal)
                && File.Exists(Sidecar("before")) && !File.Exists(Sidecar("switch")),
                "disabling sidecars during a manual request prevents the pending write");
            handler.AsyncResponder = null;
            await actions.TranslateLyricsAsync([Track("off")]);
            check(!File.Exists(Sidecar("off")) && state.Shell.InfoBarMessage == "LlmBatchCompletedFormat",
                "manual translation without sidecar opt-in writes no file");

            blockCache();
            await actions.TranslateLyricsAsync([Track("no-result")]);
            check(state.Shell.InfoBarMessage == "Translated=0 Failed=1 Error=CacheFailures=1"
                && !File.Exists(Sidecar("no-result")),
                "manual translation without a writable cache or new file reports failure");

            profile.SaveTranslationFile = true;
            await service.SaveAsync(settings);
            var rescued = Track("rescued");
            await actions.TranslateLyricsAsync([rescued]);
            var saved = await refresh.ResolveAndProjectAsync(rescued, default);
            check(state.Shell.InfoBarMessage.StartsWith("CacheFailures=1" + Environment.NewLine, StringComparison.Ordinal)
                && state.Shell.InfoBarMessage.Contains("Created=1 Preserved=0 Failed=0")
                && saved.Lines.Single().TransLateText == "合成译文",
                "a new sidecar still delivers a translation when the manual cache fails");

            await actions.TranslateLyricsAsync([existing, Track("second-file")]);
            check(state.Shell.InfoBarMessage.Contains("Translated=1 Failed=1 Error=CacheFailures=2")
                && state.Shell.InfoBarMessage.Contains("Created=1 Preserved=1 Failed=0")
                && File.ReadAllText(Sidecar("existing")) == previousTranslation,
                "preserving a user's file does not count as saving a result when the cache fails");
        }
        finally
        {
            App.MainWindow = previousWindow;
            AppSettings.LyricsSourceOrder = previousOrder;
            await tasks.DrainAsync();
            await db.CloseAsync();
        }
    }
}
