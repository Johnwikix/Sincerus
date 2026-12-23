using System.Net;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.Services;
using WinUIMusicPlayer.Services.Llm;
using WinUIMusicPlayer.Services.Lyrics;
using WinUIMusicPlayer.ViewModel;

internal static class CredentialChecks
{
    internal static async Task RunAsync(string root, Action<bool, string> check)
    {
        var directory = Directory.CreateDirectory(Path.Combine(root, "credentials"));
        string path = Path.Combine(directory.FullName, "Llm.json");
        string quota = Path.Combine(directory.FullName, "LlmQuota.json");
        var now = new DateTimeOffset(2026, 12, 19, 12, 0, 0, TimeSpan.Zero);
        var vault = new TestVault();
        using var http = new RecordingHttpHandler
        {
            Responder = _ => new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"choices":[{"finish_reason":"stop","message":{"content":"OK"}}]}""")
            }
        };
        LlmTranslationService Service(Func<string>? settingsPath = null) =>
            new(NullLogger<LlmTranslationService>.Instance, new LyricsParser(),
                new LlmTranslationCache(() => Path.Combine(directory.FullName, "cache")),
                new LlmProtocolClient(http, TimeSpan.Zero), vault, settingsPath ?? (() => path), () => now);
        Task WriteSettings(LlmSettingsFile settings) =>
            File.WriteAllTextAsync(path, JsonSerializer.Serialize(settings, LlmSettingsJsonContext.Default.LlmSettingsFile));

        using (var empty = Service())
        {
            await empty.InitializeAsync(default);
            check(vault.Reads == 0 && !empty.IsFeatureReady, "First launch skips credential access");
        }
        var settings = new LlmSettingsFile
        {
            Profiles = [new() { Enabled = true, TargetLanguage = "Deutsch" }, new() { Id = "other" }]
        };
        await WriteSettings(settings);
        using (var disabled = Service())
        {
            await disabled.InitializeAsync(default);
            check(vault.Reads == 0 && disabled.CurrentTargetLanguage == "Deutsch",
                "Disabled startup retains cache language without probing the vault");
            var state = new LlmDailyQuotaState { LocalDate = now.LocalDateTime.ToString("yyyy-MM-dd"), AutoUsed = 7 };
            await File.WriteAllTextAsync(quota, JsonSerializer.Serialize(state, LlmSettingsJsonContext.Default.LlmDailyQuotaState));
            await disabled.SetFeatureEnabledQuickAsync(true);
            check(vault.Reads == 1 && disabled.IsFeatureReady && disabled.GetCircuitStatus(5).DailyAutoUsed == 7,
                "First enable loads credentials and quota written after disabled startup");
        }

        using (var service = Service())
        {
            vault.FailNext = true;
            await service.InitializeAsync(default);
            var card = new LlmTranslationCardViewModel(service);
            card.Activate();
            check(service.CurrentActiveSnapshot.CredentialReadFailed && !service.IsFeatureReady &&
                card.StatusText == "LlmApiKeyReadFailed", "Transient vault failure is distinct from missing credentials");
            int notifications = 0;
            service.SettingsChanged += (_, _) =>
            {
                if (!service.GetSettingsAsync().IsCompletedSuccessfully)
                    throw new InvalidOperationException("Settings notification ran inside the configuration lock");
                notifications++;
            };
            using var editor = new LlmSettingsViewModel(service);
            await editor.LoadAsync();
            check(service.IsFeatureReady && service.CurrentActiveSnapshot.Enabled && notifications == 1 &&
                editor.ApiKeyStatusText == "LlmApiKeyConfigured" && editor.ApiKeyInput == "",
                "Reopening settings recovers readiness and notifies observers without resaving or revealing the key");
            int reads = vault.Reads;
            foreach (char ch in "https://example.test/v1") editor.BaseUrl += ch;
            editor.BaseUrl = "https://other.example/v1";
            check(vault.Reads == reads && editor.ApiKeyStatusText == "LlmApiKeyOriginChanged",
                "Editing an address never queues credential reads and immediately reflects a new origin");
            editor.BaseUrl = "https://API.OPENAI.COM:443/v2";
            check(vault.Reads == reads && editor.ApiKeyStatusText == "LlmApiKeyConfigured",
                "Equivalent origins reuse only the saved key status");
            card.Deactivate();
        }

        using (var service = Service())
        {
            vault.FailNext = true;
            var loaded = await service.GetSettingsAsync();
            vault.FailNext = true;
            using var editor = new LlmSettingsViewModel(service);
            await editor.LoadAsync();
            check(editor.ApiKeyStatusText == "LlmApiKeyReadFailed", "A second transient failure keeps the retryable status");
            await editor.TestConnectionCommand.ExecuteAsync(null);
            check(editor.ApiKeyStatusText == "LlmApiKeyConfigured" && service.IsFeatureReady &&
                service.CurrentActiveSnapshot.Enabled && http.Calls == 1,
                "Testing with a recovered saved credential updates the editor and re-enables translation");

            var pending = vault.BlockNext();
            Task<string?> stale = service.GetApiKeyAsync("default");
            await pending.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            loaded.ActiveProfileId = "other";
            await service.SaveAsync(loaded).WaitAsync(TimeSpan.FromSeconds(5));
            pending.Result.SetResult("stale");
            check(await Canceled(stale) && !service.IsFeatureReady &&
                service.CurrentActiveSnapshot.ProfileId == "other", "Late credential read cannot override a newly selected profile");
        }

        settings.FeatureEnabled = true;
        await WriteSettings(settings);
        var pathStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var releasePath = new ManualResetEventSlim();
        int pathReads = 0;
        string BlockedPath()
        {
            Interlocked.Increment(ref pathReads);
            pathStarted.TrySetResult();
            if (!releasePath.Wait(TimeSpan.FromSeconds(10))) throw new TimeoutException("Fixture did not release settings");
            return path;
        }
        using (var service = Service(BlockedPath))
        using (var stopping = new CancellationTokenSource())
        {
            var pending = vault.BlockNext();
            int changes = 0;
            service.SettingsChanged += (_, _) => changes++;
            var submissionToken = service.CurrentActiveSnapshot.RequestToken;
            var parser = new LyricsParser();
            var document = parser.Import("[00:01]A sample lyric", "[00:01]Independent translation");
            var prepared = LyricsTranslationPipeline.Prepare(parser, document, 30000, "Deutsch", false, default)!;
            var cache = new LlmTranslationCache(() => Path.Combine(directory.FullName, "cache"));
            cache.Save(prepared.OriginalHash, "Deutsch", "model", "[00:01]Ein Lied",
                isManualOverride: true, sourceTranslation: document.TranslationLrc);
            int reads = vault.Reads;
            var startup = service.InitializeAsync(stopping.Token);
            try
            {
                await pathStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
                var early = service.TryGetCachedTranslationEntryAsync(new Music(), document);
                using var skip = new CancellationTokenSource();
                var skipped = service.TryGetCachedTranslationEntryAsync(new Music(), document, skip.Token);
                skip.Cancel();
                check(await Canceled(skipped) && !early.IsCompleted && !startup.IsCompleted,
                    "Skipping one song cancels only its wait for the initial cache language");
                releasePath.Set();
                await pending.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
                var late = service.TryGetCachedTranslationEntryAsync(new Music(), document);
                var cached = await Task.WhenAll(early, late).WaitAsync(TimeSpan.FromSeconds(3));
                check(cached.All(entry => entry == ("[00:01]Ein Lied", "Deutsch", true)) &&
                    !service.IsFeatureReady && !startup.IsCompleted && pathReads == 1 && vault.Reads == reads + 1 &&
                    submissionToken.CanBeCanceled && submissionToken == service.CurrentActiveSnapshot.RequestToken,
                    "Lookups before and after reading settings share one load and return manual overrides before the vault");
                stopping.Cancel();
                check(!startup.IsCompleted, "Stopping keeps ownership of a non-cancellable vault call");
            }
            finally
            {
                releasePath.Set();
                stopping.Cancel();
                pending.Result.TrySetResult("late");
                await Canceled(startup);
            }
            check(startup.IsCanceled && changes == 0 && !service.IsFeatureReady && service.CurrentTargetLanguage is null,
                "Canceled startup cannot publish a late ready snapshot");
            settings.Profiles[0].TargetLanguage = "English";
            await WriteSettings(settings);
            await service.InitializeAsync(default);
            check(changes == 1 && service.IsFeatureReady && service.CurrentTargetLanguage == "English" &&
                (await service.TryGetCachedTranslationEntryAsync(new Music(), document)).TranslationLrc is null,
                "Restarting after cancellation loads the new language without reusing the previous startup task");
            settings.Profiles[0].TargetLanguage = "Deutsch";
            await WriteSettings(settings);
        }

        using (var service = Service())
        {
            var pending = vault.BlockNext();
            int notified = 0;
            service.SettingsChanged += (_, _) => notified++;
            var startup = service.InitializeAsync(default);
            await pending.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            pending.Result.SetResult("isolated");
            await startup;
            check(notified == 1 && service.IsFeatureReady && service.CurrentActiveSnapshot.Generation == 0,
                "Completing delayed startup announces readiness without invalidating cold submissions");

            var closing = vault.BlockNext();
            var key = service.GetApiKeyAsync("default");
            await closing.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            service.Dispose();
            closing.Result.SetResult(null);
            check(await Canceled(key) && notified == 1,
                "A non-cancellable credential read cannot publish after disposal");
        }

        using (var service = Service())
        {
            var ui = new VirtualUiScheduler();
            using var editor = new LlmSettingsViewModel(service);
            bool wrongThread = false;
            editor.PropertyChanged += (_, _) => wrongThread |= !ui.HasThreadAccess;
            Task? load = null;
            ui.Post(() => load = editor.LoadAsync());
            await ui.WaitUntilAsync(() => load?.IsCompleted == true);
            await load!;
            var pending = vault.BlockNext();
            int reads = vault.Reads;
            ui.Post(() =>
            {
                editor.SelectedProfileIndex = 1;
                editor.BaseUrl = "";
                foreach (char ch in "https://example.test/v1") editor.BaseUrl += ch;
            });
            await ui.WaitUntilAsync(() => pending.Started.Task.IsCompleted);
            check(vault.Reads == reads + 1, "Blocked profile read stays single during a 23-character edit");
            ui.Post(() => editor.SelectedProfileIndex = 0);
            await ui.WaitUntilAsync(() => editor.ApiKeyStatusText == "LlmApiKeyConfigured");
            check(pending.Token.IsCancellationRequested, "Profile switch cancels the old status lookup");
            pending.Result.SetResult(null);
            await ui.PumpAsync();
            check(!wrongThread && editor.ApiKeyStatusText == "LlmApiKeyConfigured",
                "Profile changes publish on the UI thread and ignore late responses");

            var closing = vault.BlockNext();
            ui.Post(() => editor.SelectedProfileIndex = 1);
            await ui.WaitUntilAsync(() => closing.Started.Task.IsCompleted);
            ui.Post(editor.Dispose);
            await ui.PumpAsync();
            closing.Result.SetResult("late");
            await ui.PumpAsync();
            check(closing.Token.IsCancellationRequested && !wrongThread && editor.ApiKeyStatusText == "",
                "Closing cancels the status query and suppresses late UI updates");
        }

        const string invalid = "https://test\u200d.example/v1";
        settings.Profiles[0].BaseUrl = invalid;
        await WriteSettings(settings);
        using (var service = Service())
        using (var editor = new LlmSettingsViewModel(service))
        {
            int reads = vault.Reads;
            int calls = http.Calls;
            await editor.LoadAsync();
            check(!LlmUrlHelper.TryGetNormalizedOrigin(invalid, out _) && editor.BaseUrl == invalid &&
                editor.CanInteract && !service.IsFeatureReady, "Invalid stored IDN remains editable");
            await editor.TestConnectionCommand.ExecuteAsync(null);
            await editor.FetchModelsCommand.ExecuteAsync(null);
            check(!await editor.SaveChangesAsync() && editor.CanInteract && editor.HasStatus &&
                vault.Reads == reads && http.Calls == calls, "Invalid IDN rejects test, fetch and save without leaking busy state or doing I/O");
            editor.BaseUrl = "https://other.example/v1";
            await editor.TestConnectionCommand.ExecuteAsync(null);
            check(http.Calls == calls + 1 && !http.Captured.Last().Headers.ContainsKey("Authorization"),
                "Repairing an invalid legacy address never forwards its unbound credential");
            editor.ApiKeyInput = "replacement";
            check(await editor.SaveChangesAsync() && service.IsFeatureReady,
                "The repaired profile can be saved with a newly bound key");
        }
    }

    private static async Task<bool> Canceled(Task task)
    {
        try { await task; return false; }
        catch (OperationCanceledException) { return true; }
    }

    private sealed class PendingRead
    {
        public CancellationToken Token;
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<string?> Result { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private sealed class TestVault : ILlmCredentialStore
    {
        private PendingRead? _pending;
        private string? _key = "isolated";
        public int Reads;
        public bool FailNext;

        public PendingRead BlockNext() => _pending = new();

        public Task<string?> GetApiKeyAsync(string profileId, CancellationToken token = default)
        {
            Interlocked.Increment(ref Reads);
            if (Interlocked.Exchange(ref _pending, null) is { } pending)
            {
                pending.Token = token;
                pending.Started.SetResult();
                return pending.Result.Task;
            }
            if (FailNext)
            {
                FailNext = false;
                throw new LlmTranslationException(LlmFailureKind.ConfigurationFatal, "test vault")
                    { ErrorCode = LlmErrorCode.VaultAccessFailed };
            }
            return Task.FromResult(profileId == "default" ? _key : null);
        }

        public Task SetApiKeyAsync(string profileId, string? apiKey, CancellationToken token = default)
        {
            if (profileId == "default") _key = apiKey;
            return Task.CompletedTask;
        }
    }
}
