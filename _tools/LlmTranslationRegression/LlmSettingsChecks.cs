using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.UI.Xaml;
using System.ComponentModel;
using WinUIMusicPlayer.Services;
using WinUIMusicPlayer.Services.Llm;
using WinUIMusicPlayer.Services.Lyrics;
using WinUIMusicPlayer.ViewModel;

internal static class LlmSettingsChecks
{
    internal static async Task RunAsync(string root, Action<bool, string> check)
    {
        using var handler = new RecordingHttpHandler();
        using var client = new LlmProtocolClient(handler, TimeSpan.Zero);
        var vault = new MemoryCredentialStore();
        using var service = new LlmTranslationService(NullLogger<LlmTranslationService>.Instance,
            new LyricsParser(), new LlmTranslationCache(() => Path.Combine(root, "settings-vm-cache")),
            client, vault, () => Path.Combine(root, "settings-vm.json"));

        var card = new LlmTranslationCardViewModel(service);
        await WaitForCardAsync(card, card.Activate);
        check(!card.FeatureEnabled && !service.IsFeatureReady, "New AI settings start disabled");
        await WaitForCardAsync(card, () => card.FeatureEnabled = true);
        check(card.FeatureEnabled && (await service.GetSettingsAsync()).FeatureEnabled &&
            !service.IsFeatureReady && card.StatusText == "LlmErrApiKeyRequired",
            "Enabling without credentials persists intent but does not advertise readiness");

        using var draft = new LlmSettingsViewModel(service);
        await draft.LoadAsync();
        check(draft.FeatureDisabledHintVisibility == Visibility.Collapsed, "Enabled feature hides the setup hint");
        draft.AutoTranslateEnabled = true;
        await WaitForCardAsync(card, () => card.FeatureEnabled = false);
        check(await draft.SaveChangesAsync() && !service.CurrentActiveSnapshot.FeatureEnabled,
            "Saving an older profile draft cannot reactivate the feature");

        using var setup = new LlmSettingsViewModel(service);
        await setup.LoadAsync();
        check(setup.FeatureDisabledHintVisibility == Visibility.Visible && setup.CanInteract &&
            setup.AutoTranslateEnabled && setup.CanConfigureAutoTranslateOptions,
            "Profile auto-translation and limits can be configured while disabled");
        setup.AutoTranslateEnabled = false;
        check(!setup.CanConfigureAutoTranslateOptions, "Only the profile switch controls its limits");
        setup.ApiKeyInput = "isolated-test-key";
        check(await setup.SaveChangesAsync() && !service.CurrentActiveSnapshot.FeatureEnabled &&
            service.CurrentActiveSnapshot.HasRequiredCredentials, "Adding credentials does not enable translation");

        await WaitForCardAsync(card, () => card.FeatureEnabled = true);
        check(service.IsFeatureReady && card.StatusText == "LlmStatusManualOnly", "Manual-only mode remains available");
        setup.AutoTranslateEnabled = true;
        check(await setup.SaveChangesAsync() && service.CurrentActiveSnapshot.FeatureEnabled,
            "Saving a draft opened while disabled preserves a later enable");
        await card.RefreshAsync();
        check(card.StatusText == "LlmStatusEnabled" && handler.Calls == 0,
            "Enabling and configuring automatic translation issue no provider requests");
        setup.AddProfileCommand.Execute(null);
        check(!setup.AutoTranslateEnabled && !setup.CanConfigureAutoTranslateOptions,
            "A new profile starts manual-only independently of the active profile");
        setup.SelectedProfileIndex = 0;
        check(setup.AutoTranslateEnabled && setup.CanConfigureAutoTranslateOptions,
            "Switching back restores the first profile's automatic translation settings");

        string settingsPath = Path.Combine(root, "settings-vm.json");
        using (var locked = File.Open(settingsPath, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            await WaitForCardAsync(card, () => card.FeatureEnabled = false);
            check(card.FeatureEnabled && card.StatusText == "LlmSettingsUpdateFailed",
                "Failed settings replacement restores the saved switch and shows an error");
        }
        await WaitForCardAsync(card, () => card.FeatureEnabled = false);
        check(!card.FeatureEnabled && !service.CurrentActiveSnapshot.FeatureEnabled,
            "Retry after a write failure succeeds");
        using (var edit = new LlmSettingsViewModel(service))
        {
            await edit.LoadAsync();
            const string original = "https://api.openai.com/v1";
            edit.ApiKeyInput = "pending-test-key";
            edit.BaseUrl = "https://API.OPENAI.COM:443/v1/";
            check(edit.ApiKeyInput == "pending-test-key", "Changing only URL spelling preserves the draft");
            edit.AddProfileCommand.Execute(null);
            edit.SelectedProfileIndex = 0;
            check(edit.ApiKeyInput == "pending-test-key", "Returning to the same profile restores its staged key");
            edit.BaseUrl = "";
            check(!await edit.SaveChangesAsync() && edit.ApiKeyInput == "pending-test-key" &&
                await vault.GetApiKeyAsync("default") == "isolated-test-key",
                "Invalid address leaves both staged and saved keys intact");
            edit.BaseUrl = original;
            await edit.FetchModelsCommand.ExecuteAsync(null);
            check(handler.Captured.Last().Headers.GetValueOrDefault("Authorization") == "Bearer pending-test-key",
                "An explicit request to the original service uses the pending key");
            edit.SelectedPresetIndex = edit.PresetNames.IndexOf("DeepSeek");
            check(edit.ApiKeyInput == "" && edit.StatusMessage == "LlmApiKeyDraftOriginChanged",
                "Changing the provider clears a pending key and explains why");
            await edit.FetchModelsCommand.ExecuteAsync(null);
            check(handler.Captured.Last().Uri.Host != "api.openai.com" &&
                !handler.Captured.Last().Headers.ContainsKey("Authorization"),
                "A different provider receives neither the saved nor the pending key");
            edit.BaseUrl = original;
            await edit.ClearApiKeyCommand.ExecuteAsync(null);
            check(edit.ApiKeyStatusText == "LlmApiKeyPendingClear", "Clearing a key is staged");
            edit.ApiKeyInput = "replacement-key";
            check(edit.ApiKeyStatusText == "LlmApiKeyPendingReplace",
                "Entering a replacement clears the pending deletion message");
        }
        check(await vault.GetApiKeyAsync("default") == "isolated-test-key",
            "Closing an unsaved profile leaves the saved key untouched");
        using (var clear = new LlmSettingsViewModel(service))
        {
            await clear.LoadAsync();
            await clear.ClearApiKeyCommand.ExecuteAsync(null);
            check(await clear.SaveChangesAsync() && !service.CurrentActiveSnapshot.HasRequiredCredentials &&
                await vault.GetApiKeyAsync("default") is null, "Saving a key deletion revokes readiness");
        }
        card.Deactivate();
        check(!card.CanInteract, "Detached card no longer accepts changes");
    }

    private static async Task WaitForCardAsync(LlmTranslationCardViewModel card, Action change)
    {
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void Changed(object? sender, PropertyChangedEventArgs args)
        {
            if (args.PropertyName == nameof(card.CanInteract) && card.CanInteract)
                ready.TrySetResult();
        }
        card.PropertyChanged += Changed;
        try
        {
            change();
            await ready.Task.WaitAsync(TimeSpan.FromSeconds(10));
        }
        finally
        {
            card.PropertyChanged -= Changed;
        }
    }
}
