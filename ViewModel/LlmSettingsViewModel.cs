using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using WinUIMusicPlayer.Helper;
using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.Services;
using WinUIMusicPlayer.Services.Llm;
using WinUIMusicPlayer.Utils;

namespace WinUIMusicPlayer.ViewModel;

public sealed partial class LlmSettingsViewModel : ObservableObject, IDisposable
{
    private static readonly string[] ThinkingValues = ["off", "auto", "low", "medium", "high"];

    private enum PendingApiKeyAction
    {
        Replace,
        Clear
    }

    private sealed record PendingApiKeyChange(PendingApiKeyAction Action, string? Value, string? BoundOrigin);

    private readonly LlmTranslationService _service;
    private readonly CancellationTokenSource _lifetimeCts = new();
    private readonly Dictionary<string, PendingApiKeyChange> _pendingApiKeys = new(StringComparer.Ordinal);
    private readonly HashSet<string> _deletedProfileIds = new(StringComparer.Ordinal);
    private LlmSettingsFile _settings = new();
    private bool _syncingFields;
    private bool _loaded;
    private bool _disposed;
    private CancellationTokenSource? _keyStatusRead;
    private LlmCredentialState _savedKeyState;
    private int _providerEditGeneration;
    private int _statsGeneration;

    public ObservableCollection<string> ProfileNames { get; } = [];
    public ObservableCollection<string> PresetNames { get; } = [];
    public ObservableCollection<string> ProtocolNames { get; } =
    [
        ToolUtils.GetString("LlmProtocolOpenAiChat"),
        ToolUtils.GetString("LlmProtocolAnthropic"),
        ToolUtils.GetString("LlmProtocolOpenAiResponses"),
        ToolUtils.GetString("LlmProtocolGoogleGemini"),
        ToolUtils.GetString("LlmProtocolAzureOpenAi")
    ];
    public ObservableCollection<string> ThinkingNames { get; } =
    [
        ToolUtils.GetString("LlmThinkingOff"),
        ToolUtils.GetString("LlmThinkingAuto"),
        ToolUtils.GetString("LlmThinkingLow"),
        ToolUtils.GetString("LlmThinkingMedium"),
        ToolUtils.GetString("LlmThinkingHigh")
    ];
    public ObservableCollection<string> AvailableModels { get; } = [];
    public IReadOnlyList<string> TargetLanguagePresets { get; } = (string[])
    [
        "简体中文",
        "繁體中文",
        "English",
        "日本語",
        "한국어",
        "Español",
        "Deutsch",
        "Русский",
        "Türkçe"
    ];

    public IAsyncRelayCommand TestConnectionCommand { get; }
    public IAsyncRelayCommand FetchModelsCommand { get; }
    public IAsyncRelayCommand ClearApiKeyCommand { get; }
    public IRelayCommand AddProfileCommand { get; }
    public IRelayCommand DeleteProfileCommand { get; }
    public IAsyncRelayCommand ClearCacheCommand { get; }
    public IRelayCommand ResetBreakerCommand { get; }

    public LlmSettingsViewModel(LlmTranslationService service)
    {
        _service = service;
        foreach (var preset in LlmProviderPresets.All)
            PresetNames.Add(preset.DisplayName);

        TestConnectionCommand = new AsyncRelayCommand(TestConnectionAsync, () => CanInteract);
        FetchModelsCommand = new AsyncRelayCommand(FetchModelsAsync, () => CanInteract);
        ClearApiKeyCommand = new AsyncRelayCommand(ClearApiKeyAsync, () => CanInteract);
        AddProfileCommand = new RelayCommand(AddProfile, () => CanInteract);
        DeleteProfileCommand = new RelayCommand(DeleteCurrentProfile, () => CanDeleteProfile);
        ClearCacheCommand = new AsyncRelayCommand(ClearCacheAsync, () => CanInteract);
        ResetBreakerCommand = new RelayCommand(ResetBreaker, () => CanInteract);
    }

    public bool IsBusy
    {
        get => field;
        private set
        {
            if (!SetProperty(ref field, value)) return;
            OnPropertyChanged(nameof(CanInteract));
            OnPropertyChanged(nameof(CanDeleteProfile));
            OnPropertyChanged(nameof(CanConfigureAutoTranslateOptions));
            TestConnectionCommand.NotifyCanExecuteChanged();
            FetchModelsCommand.NotifyCanExecuteChanged();
            ClearApiKeyCommand.NotifyCanExecuteChanged();
            AddProfileCommand.NotifyCanExecuteChanged();
            DeleteProfileCommand.NotifyCanExecuteChanged();
            ClearCacheCommand.NotifyCanExecuteChanged();
            ResetBreakerCommand.NotifyCanExecuteChanged();
        }
    }

    public bool CanInteract => _loaded && !IsBusy && !_disposed;
    public bool CanDeleteProfile => CanInteract && _settings.Profiles.Count > 1;
    public Visibility FeatureDisabledHintVisibility => _loaded && !_service.CurrentActiveSnapshot.FeatureEnabled ? Visibility.Visible : Visibility.Collapsed;
    public bool CanConfigureAutoTranslateOptions => CanInteract && AutoTranslateEnabled;

    public int SelectedProfileIndex
    {
        get => field;
        set
        {
            int previous = field;
            if (!SetProperty(ref field, value) || _syncingFields) return;
            _providerEditGeneration++;
            if ((uint)value < _settings.Profiles.Count)
            {
                if ((uint)previous < _settings.Profiles.Count)
                {
                    CommitFieldsToProfile(_settings.Profiles[previous]);
                    RefreshProfileDisplayNameAt(previous);
                }
                _settings.ActiveProfileId = _settings.Profiles[value].Id;
                _ = LoadProfileFieldsAsync(_settings.Profiles[value]);
            }
        }
    } = -1;

    public int SelectedPresetIndex
    {
        get => field;
        set
        {
            if (!SetProperty(ref field, value) || _syncingFields) return;
            if ((uint)value < LlmProviderPresets.All.Count)
            {
                LlmProviderPreset preset = LlmProviderPresets.All[value];
                if (preset.Id != "custom")
                {
                    _syncingFields = true;
                    try
                    {
                        ProtocolIndex = (int)preset.Protocol;
                        BaseUrl = preset.BaseUrl;
                        Model = preset.DefaultModel;
                        ApiVersion = preset.ApiVersion;
                        AnthropicUseBearerAuth = preset.AnthropicUseBearerAuth;
                        AllowInsecureHttp = preset.Id is "ollama" or "vllm";
                    }
                    finally { _syncingFields = false; }
                    _providerEditGeneration++;
                    OnPropertyChanged(nameof(IsAzureProtocol));
                    OnPropertyChanged(nameof(IsAnthropicProtocol));
                    OnPropertyChanged(nameof(AzureVisibility));
                    OnPropertyChanged(nameof(AnthropicVisibility));
                    if (_loaded && _settings.Profiles.Count > 0)
                        UpdateApiKeyStatus();
                }
            }
        }
    } = -1;

    public int ProtocolIndex
    {
        get => field;
        set
        {
            if (!SetProperty(ref field, value)) return;
            if (!_syncingFields) _providerEditGeneration++;
            OnPropertyChanged(nameof(IsAzureProtocol));
            OnPropertyChanged(nameof(IsAnthropicProtocol));
            OnPropertyChanged(nameof(AzureVisibility));
            OnPropertyChanged(nameof(AnthropicVisibility));
        }
    }

    public bool IsAzureProtocol => ProtocolIndex == (int)LlmApiProtocol.AzureOpenAi;
    public bool IsAnthropicProtocol => ProtocolIndex == (int)LlmApiProtocol.Anthropic;
    public Visibility AzureVisibility => IsAzureProtocol ? Visibility.Visible : Visibility.Collapsed;
    public Visibility AnthropicVisibility => IsAnthropicProtocol ? Visibility.Visible : Visibility.Collapsed;

    public string BaseUrl
    {
        get => field;
        set
        {
            if (!SetProperty(ref field, value) || _syncingFields) return;
            _providerEditGeneration++;
            if (_loaded && _settings.Profiles.Count > 0)
                UpdateApiKeyStatus();
        }
    } = "";
    public string ApiVersion { get => field; set => SetProperty(ref field, value); } = "2024-10-21";
    public bool AllowInsecureHttp { get => field; set => SetProperty(ref field, value); }
    public bool AnthropicUseBearerAuth { get => field; set => SetProperty(ref field, value); }
    public string ApiKeyInput
    {
        get => field;
        set
        {
            if (!SetProperty(ref field, value) || _syncingFields || _settings.Profiles.Count == 0) return;
            string id = CurrentProfile().Id;
            if (!string.IsNullOrWhiteSpace(value))
            {
                if (!_pendingApiKeys.TryGetValue(id, out var previous) || previous.Action != PendingApiKeyAction.Replace)
                {
                    CancelKeyStatusRead();
                    StatusMessage = "";
                    ApiKeyStatusText = ToolUtils.GetString("LlmApiKeyPendingReplace");
                }
                string? origin = LlmUrlHelper.TryGetNormalizedOrigin(BaseUrl, out string parsed) ? parsed : null;
                _pendingApiKeys[id] = new(PendingApiKeyAction.Replace, value.Trim(), origin);
            }
            else if (_pendingApiKeys.TryGetValue(id, out PendingApiKeyChange? existing) &&
                     existing.Action == PendingApiKeyAction.Replace)
            {
                _pendingApiKeys.Remove(id);
                UpdateApiKeyStatus();
            }
        }
    } = "";
    public string ApiKeyStatusText { get => field; private set => SetProperty(ref field, value); } = "";
    public string Model { get => field; set => SetProperty(ref field, value); } = "";

    public int SelectedFetchedModelIndex
    {
        get => field;
        set
        {
            if (!SetProperty(ref field, value) || _syncingFields) return;
            if ((uint)value < AvailableModels.Count)
                Model = AvailableModels[value];
        }
    } = -1;

    public bool HasAvailableModels => AvailableModels.Count > 0;
    public Visibility AvailableModelsVisibility => HasAvailableModels ? Visibility.Visible : Visibility.Collapsed;

    public string TargetLanguage { get => field; set => SetProperty(ref field, value); } = "简体中文";
    public int ThinkingIndex { get => field; set => SetProperty(ref field, value); }

    public double MaxOutputTokens
    {
        get => field;
        set => SetProperty(
            ref field,
            double.IsFinite(value)
                ? Math.Clamp(Math.Round(value), LlmProviderProfile.MinMaxOutputTokens, LlmProviderProfile.MaxMaxOutputTokens)
                : LlmProviderProfile.DefaultMaxOutputTokens);
    } = LlmProviderProfile.DefaultMaxOutputTokens;

    public bool AutoTranslateEnabled
    {
        get => field;
        set
        {
            if (!SetProperty(ref field, value)) return;
            OnPropertyChanged(nameof(CanConfigureAutoTranslateOptions));
            OnPropertyChanged(nameof(HasBreakerAlert));
        }
    }

    public double DwellSeconds
    {
        get => field;
        set => SetProperty(ref field, double.IsFinite(value) ? Math.Clamp(Math.Round(value), 1, 15) : 3);
    } = 3;

    public double DailyAutoLimit
    {
        get => field;
        set => SetProperty(ref field, double.IsFinite(value) ? Math.Clamp(Math.Round(value), 0, 10000) : 100);
    } = 100;

    public bool SaveTranslationFile { get => field; set => SetProperty(ref field, value); }

    public string StatusMessage
    {
        get => field;
        private set
        {
            if (SetProperty(ref field, value))
                OnPropertyChanged(nameof(HasStatus));
        }
    } = "";

    public InfoBarSeverity StatusSeverity { get => field; private set => SetProperty(ref field, value); } = InfoBarSeverity.Informational;
    public bool HasStatus => !string.IsNullOrWhiteSpace(StatusMessage);

    public string BreakerMessage
    {
        get => field;
        private set
        {
            if (SetProperty(ref field, value))
                OnPropertyChanged(nameof(HasBreakerAlert));
        }
    } = "";
    public bool HasBreakerAlert => _service.CurrentActiveSnapshot.IsFeatureReady && AutoTranslateEnabled && !string.IsNullOrWhiteSpace(BreakerMessage);

    public string CacheStatsText { get => field; private set => SetProperty(ref field, value); } = "";

    public async Task LoadAsync()
    {
        if (_disposed) return;
        IsBusy = true;
        try
        {
            _settings = await _service.GetSettingsAsync(_lifetimeCts.Token);
            if (_disposed) return;

            _syncingFields = true;
            try
            {
                RebuildProfileList();
                int activeIndex = _settings.Profiles.FindIndex(x => x.Id == _settings.ActiveProfileId);
                if (activeIndex < 0) activeIndex = 0;
                SelectedProfileIndex = activeIndex;
            }
            finally { _syncingFields = false; }

            _loaded = true;
            OnPropertyChanged(nameof(FeatureDisabledHintVisibility));
            OnPropertyChanged(nameof(CanInteract));
            OnPropertyChanged(nameof(CanDeleteProfile));
            OnPropertyChanged(nameof(CanConfigureAutoTranslateOptions));
            await LoadProfileFieldsAsync(_settings.Profiles[Math.Max(0, SelectedProfileIndex)]);
            await RefreshCacheAndBreakerAsync();
            if (!_disposed && _service.LoadWarningCode == LlmErrorCode.SettingsTooLarge)
                SetStatus(ToolUtils.GetString("LlmSettingsOversizedWarning"), InfoBarSeverity.Warning);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            SetStatus(LlmLocalizedErrors.Format(ex), InfoBarSeverity.Error);
        }
        finally
        {
            IsBusy = false;
        }
    }

    public async Task<bool> SaveChangesAsync()
    {
        if (!CanInteract) return false;
        IsBusy = true;
        StatusMessage = "";
        try
        {
            LlmSettingsFile draftSettings = LlmTranslationService.Clone(_settings);
            int activeIndex = Math.Clamp(SelectedProfileIndex, 0, draftSettings.Profiles.Count - 1);
            CommitFieldsToProfile(draftSettings.Profiles[activeIndex]);
            LlmProviderProfile activeDraft = draftSettings.Profiles[activeIndex];
            draftSettings.ActiveProfileId = activeDraft.Id;

            var credentialUpdates = new Dictionary<string, string?>(StringComparer.Ordinal);
            foreach (LlmProviderProfile profile in draftSettings.Profiles)
            {
                LlmUrlHelper.ValidateBaseUri(profile);
                string newOrigin = LlmUrlHelper.TryGetNormalizedOrigin(profile.BaseUrl, out string parsedOrigin)
                    ? parsedOrigin
                    : string.Empty;

                if (_pendingApiKeys.TryGetValue(profile.Id, out PendingApiKeyChange? pending))
                {
                    if (pending.Action == PendingApiKeyAction.Clear)
                    {
                        credentialUpdates[profile.Id] = null;
                        profile.ApiKeyBoundOrigin = string.Empty;
                    }
                    else if (!string.IsNullOrWhiteSpace(pending.Value))
                    {
                        if (!string.Equals(pending.BoundOrigin, newOrigin, StringComparison.OrdinalIgnoreCase))
                        {
                            SetStatus(ToolUtils.GetString("LlmApiKeyDraftOriginChanged"), InfoBarSeverity.Warning);
                            return false;
                        }
                        credentialUpdates[profile.Id] = pending.Value.Trim();
                        profile.ApiKeyBoundOrigin = newOrigin;
                    }
                }
                else if (!string.IsNullOrWhiteSpace(profile.ApiKeyBoundOrigin) &&
                         !string.Equals(profile.ApiKeyBoundOrigin, newOrigin, StringComparison.OrdinalIgnoreCase))
                {
                    credentialUpdates[profile.Id] = null;
                    profile.ApiKeyBoundOrigin = string.Empty;
                }
            }

            CancelKeyStatusRead();
            await _service.SaveWithCredentialsAsync(
                draftSettings,
                credentialUpdates,
                _deletedProfileIds.ToArray(),
                _lifetimeCts.Token,
                preserveFeatureEnabled: true);
            if (_disposed) return false;

            _settings = draftSettings;
            OnPropertyChanged(nameof(FeatureDisabledHintVisibility));
            OnPropertyChanged(nameof(HasBreakerAlert));
            _pendingApiKeys.Clear();
            _deletedProfileIds.Clear();

            _syncingFields = true;
            try { ApiKeyInput = ""; }
            finally { _syncingFields = false; }
            await LoadApiKeyStatusAsync(activeDraft);
            if (_disposed) return false;
            RebuildProfileListKeepingSelection();
            await RefreshCacheAndBreakerAsync();
            if (_disposed) return false;
            SetStatus(ToolUtils.GetString("LlmSaved"), InfoBarSeverity.Success);
            return true;
        }
        catch (OperationCanceledException) { return false; }
        catch (Exception ex)
        {
            SetStatus(LlmLocalizedErrors.Format(ex), InfoBarSeverity.Error);
            return false;
        }
        finally
        {
            IsBusy = false;
        }
    }

    public void ApplyTargetLanguagePreset(string language)
    {
        if (!string.IsNullOrWhiteSpace(language))
            TargetLanguage = language;
    }

    private LlmProviderProfile CurrentProfile()
    {
        int index = SelectedProfileIndex;
        if ((uint)index >= _settings.Profiles.Count) index = 0;
        return _settings.Profiles[index];
    }

    private void CommitFieldsToCurrentProfile()
    {
        if (_settings.Profiles.Count == 0) return;
        CommitFieldsToProfile(CurrentProfile());
    }

    private void CommitFieldsToProfile(LlmProviderProfile profile)
    {
        profile.Protocol = Enum.IsDefined((LlmApiProtocol)ProtocolIndex) ? (LlmApiProtocol)ProtocolIndex : LlmApiProtocol.OpenAi;
        profile.BaseUrl = BaseUrl?.Trim() ?? "";
        profile.ApiVersion = string.IsNullOrWhiteSpace(ApiVersion) ? "2024-10-21" : ApiVersion.Trim();
        profile.AllowInsecureHttp = AllowInsecureHttp;
        profile.AnthropicUseBearerAuth = AnthropicUseBearerAuth;
        profile.Model = Model?.Trim() ?? "";
        profile.TargetLanguage = string.IsNullOrWhiteSpace(TargetLanguage) ? "简体中文" : TargetLanguage.Trim();
        profile.ThinkingLevel = (uint)ThinkingIndex < ThinkingValues.Length ? ThinkingValues[ThinkingIndex] : "off";
        profile.MaxOutputTokens = LlmProviderProfile.NormalizeMaxOutputTokens(
            double.IsFinite(MaxOutputTokens) ? (int)Math.Round(MaxOutputTokens) : LlmProviderProfile.DefaultMaxOutputTokens);
        profile.Enabled = AutoTranslateEnabled;
        profile.DwellSeconds = (int)Math.Clamp(Math.Round(DwellSeconds), 1, 15);
        profile.DailyAutoLimit = (int)Math.Clamp(Math.Round(DailyAutoLimit), 0, 10000);
        profile.SaveTranslationFile = SaveTranslationFile;
        profile.Name = DeriveProfileName(profile);
    }

    private static bool IsSavedOriginMismatched(LlmProviderProfile profile, string currentBaseUrl)
    {
        if (string.IsNullOrWhiteSpace(profile.ApiKeyBoundOrigin))
            return false;
        if (!LlmUrlHelper.TryGetNormalizedOrigin(currentBaseUrl, out string currentOrigin))
            return true;
        return !string.Equals(profile.ApiKeyBoundOrigin, currentOrigin, StringComparison.OrdinalIgnoreCase);
    }

    private (string? ApiKey, bool UseExplicit) GetEffectiveApiKeyOverride(LlmProviderProfile draft)
    {
        if (_pendingApiKeys.TryGetValue(draft.Id, out PendingApiKeyChange? staged))
        {
            if (staged.Action == PendingApiKeyAction.Replace
                && LlmUrlHelper.TryGetNormalizedOrigin(draft.BaseUrl, out string origin)
                && string.Equals(staged.BoundOrigin, origin, StringComparison.OrdinalIgnoreCase))
                return (staged.Value, true);
            return (null, true);
        }

        if (IsSavedOriginMismatched(draft, draft.BaseUrl))
            return (null, true);

        return (null, false);
    }

    private LlmProviderProfile BuildDraftProfileSnapshot()
    {
        LlmProviderProfile? current = _settings.Profiles.Count > 0 ? CurrentProfile() : null;
        var draft = new LlmProviderProfile
        {
            Id = current?.Id ?? "default",
            Protocol = Enum.IsDefined((LlmApiProtocol)ProtocolIndex) ? (LlmApiProtocol)ProtocolIndex : LlmApiProtocol.OpenAi,
            BaseUrl = BaseUrl?.Trim() ?? "",
            ApiVersion = string.IsNullOrWhiteSpace(ApiVersion) ? "2024-10-21" : ApiVersion.Trim(),
            ApiKeyBoundOrigin = current?.ApiKeyBoundOrigin ?? "",
            AllowInsecureHttp = AllowInsecureHttp,
            AnthropicUseBearerAuth = AnthropicUseBearerAuth,
            Model = Model?.Trim() ?? "",
            TargetLanguage = string.IsNullOrWhiteSpace(TargetLanguage) ? "简体中文" : TargetLanguage.Trim(),
            ThinkingLevel = (uint)ThinkingIndex < ThinkingValues.Length ? ThinkingValues[ThinkingIndex] : "off",
            MaxOutputTokens = LlmProviderProfile.NormalizeMaxOutputTokens(
                double.IsFinite(MaxOutputTokens) ? (int)Math.Round(MaxOutputTokens) : LlmProviderProfile.DefaultMaxOutputTokens),
            Enabled = AutoTranslateEnabled,
            DwellSeconds = (int)Math.Clamp(Math.Round(DwellSeconds), 1, 15),
            DailyAutoLimit = (int)Math.Clamp(Math.Round(DailyAutoLimit), 0, 10000),
            SaveTranslationFile = SaveTranslationFile
        };
        draft.Name = DeriveProfileName(draft);
        return draft;
    }

    private async Task LoadProfileFieldsAsync(LlmProviderProfile profile)
    {
        CancelKeyStatusRead();
        _providerEditGeneration++;
        _syncingFields = true;
        try
        {
            ProtocolIndex = (int)profile.Protocol;
            BaseUrl = profile.BaseUrl;
            ApiVersion = profile.ApiVersion;
            AllowInsecureHttp = profile.AllowInsecureHttp;
            AnthropicUseBearerAuth = profile.AnthropicUseBearerAuth;
            Model = profile.Model;
            TargetLanguage = profile.TargetLanguage;
            ThinkingIndex = Math.Max(0, Array.IndexOf(ThinkingValues, profile.ThinkingLevel));
            MaxOutputTokens = LlmProviderProfile.NormalizeMaxOutputTokens(profile.MaxOutputTokens);
            AutoTranslateEnabled = profile.Enabled;
            DwellSeconds = Math.Clamp(profile.DwellSeconds, 1, 15);
            DailyAutoLimit = Math.Clamp(profile.DailyAutoLimit, 0, 10000);
            SaveTranslationFile = profile.SaveTranslationFile;
            ApiKeyInput = _pendingApiKeys.TryGetValue(profile.Id, out PendingApiKeyChange? staged) &&
                          staged.Action == PendingApiKeyAction.Replace
                ? staged.Value ?? ""
                : "";
            AvailableModels.Clear();
            SelectedFetchedModelIndex = -1;
            OnPropertyChanged(nameof(HasAvailableModels));
            OnPropertyChanged(nameof(AvailableModelsVisibility));
            SelectedPresetIndex = MatchPresetIndex(profile);
        }
        finally
        {
            _syncingFields = false;
        }
        await LoadApiKeyStatusAsync(profile);
    }

    private static int MatchPresetIndex(LlmProviderProfile profile)
    {
        for (int i = 0; i < LlmProviderPresets.All.Count; i++)
        {
            var p = LlmProviderPresets.All[i];
            if (p.Id == "custom") continue;
            if (p.Protocol == profile.Protocol &&
                string.Equals(p.BaseUrl.TrimEnd('/'), profile.BaseUrl.TrimEnd('/'), StringComparison.OrdinalIgnoreCase))
                return i;
        }
        return LlmProviderPresets.All.Count - 1;
    }

    private void CancelKeyStatusRead()
    {
        var pending = _keyStatusRead;
        _keyStatusRead = null;
        pending?.Cancel();
    }

    private async Task LoadApiKeyStatusAsync(LlmProviderProfile profile)
    {
        CancelKeyStatusRead();
        _savedKeyState = LlmCredentialState.Unchecked;
        if (_disposed) return;
        if (_pendingApiKeys.ContainsKey(profile.Id) ||
            !LlmUrlHelper.TryGetNormalizedOrigin(BaseUrl, out _))
        {
            UpdateApiKeyStatus();
            return;
        }

        ApiKeyStatusText = "";
        using var read = CancellationTokenSource.CreateLinkedTokenSource(_lifetimeCts.Token);
        _keyStatusRead = read;
        LlmCredentialState state;
        try
        {
            state = await _service.HasSavedApiKeyAsync(profile.Id, read.Token)
                ? LlmCredentialState.Available : LlmCredentialState.Missing;
        }
        catch (OperationCanceledException) { return; }
        catch (Exception)
        {
            state = LlmCredentialState.ReadFailed;
        }
        finally
        {
            if (_keyStatusRead == read) _keyStatusRead = null;
        }

        if (_disposed || read.IsCancellationRequested || !ReferenceEquals(CurrentProfile(), profile)) return;
        _savedKeyState = state;
        UpdateApiKeyStatus();
    }

    // 密钥按方案保存。编辑地址只需对比来源，不在每个字符输入时访问凭据库或缓存明文密钥。
    private void UpdateApiKeyStatus()
    {
        if (_disposed) return;
        var profile = CurrentProfile();
        bool valid = LlmUrlHelper.TryGetNormalizedOrigin(BaseUrl, out string origin);
        if (_pendingApiKeys.TryGetValue(profile.Id, out PendingApiKeyChange? staged))
        {
            if (staged.Action == PendingApiKeyAction.Clear)
            {
                ApiKeyStatusText = ToolUtils.GetString("LlmApiKeyPendingClear");
                return;
            }
            if (!valid || string.Equals(staged.BoundOrigin, origin, StringComparison.OrdinalIgnoreCase))
            {
                ApiKeyStatusText = ToolUtils.GetString("LlmApiKeyPendingReplace");
                return;
            }
            _pendingApiKeys.Remove(profile.Id);
            ApiKeyInput = "";
            SetStatus(ToolUtils.GetString("LlmApiKeyDraftOriginChanged"), InfoBarSeverity.Warning);
        }

        if (!valid)
            ApiKeyStatusText = ToolUtils.GetString("LlmErrInvalidBaseUrl");
        else if (_savedKeyState == LlmCredentialState.ReadFailed)
            ApiKeyStatusText = ToolUtils.GetString("LlmApiKeyReadFailed");
        else if (_savedKeyState == LlmCredentialState.Missing)
            ApiKeyStatusText = ToolUtils.GetString("LlmApiKeyNotConfigured");
        else if (IsSavedOriginMismatched(profile, BaseUrl))
            ApiKeyStatusText = ToolUtils.GetString("LlmApiKeyOriginChanged");
        else if (_savedKeyState == LlmCredentialState.Available)
            ApiKeyStatusText = ToolUtils.GetString("LlmApiKeyConfigured");
        else if (_keyStatusRead is null)
            _ = LoadApiKeyStatusAsync(profile);
    }

    private void OnSavedCredentialAccepted(LlmProviderProfile draft, bool useExplicit)
    {
        // 模型列表可能无需认证，只有当前方案确认了必需密钥时才更新保存状态。
        var current = _service.CurrentActiveSnapshot;
        if (useExplicit || current.ProfileId != draft.Id || !current.HasRequiredCredentials ||
            !LlmAuthentication.RequiresApiKey(draft)) return;
        CancelKeyStatusRead();
        _savedKeyState = LlmCredentialState.Available;
        UpdateApiKeyStatus();
    }

    private async Task TestConnectionAsync()
    {
        if (!CanInteract) return;
        int requestGeneration = _providerEditGeneration;
        string requestProfileId = CurrentProfile().Id;
        IsBusy = true;
        try
        {
            SetStatus(ToolUtils.GetString("LlmWorking"), InfoBarSeverity.Informational);
            LlmProviderProfile draft = BuildDraftProfileSnapshot();
            var (keyOverride, useExplicit) = GetEffectiveApiKeyOverride(draft);
            LlmConnectionTestResult result = await _service.TestConnectionAsync(draft, keyOverride, _lifetimeCts.Token, useExplicit);
            if (_disposed || requestGeneration != _providerEditGeneration ||
                _settings.Profiles.Count == 0 || CurrentProfile().Id != requestProfileId)
                return;
            await RefreshCacheAndBreakerAsync();
            if (_disposed || requestGeneration != _providerEditGeneration ||
                _settings.Profiles.Count == 0 || CurrentProfile().Id != requestProfileId)
                return;

            string detail = LlmLocalizedErrors.FormatTestResult(result);
            if (result.Success)
            {
                OnSavedCredentialAccepted(draft, useExplicit);
                SetStatus(string.Format(CultureInfo.CurrentCulture, ToolUtils.GetString("LlmTestSuccessFormat"), result.ElapsedMs, detail),
                    InfoBarSeverity.Success);
            }
            else
            {
                SetStatus(string.Format(CultureInfo.CurrentCulture, ToolUtils.GetString("LlmTestFailedFormat"), result.ElapsedMs, detail),
                    InfoBarSeverity.Error);
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            if (_disposed || requestGeneration != _providerEditGeneration ||
                _settings.Profiles.Count == 0 || CurrentProfile().Id != requestProfileId)
                return;
            SetStatus(LlmLocalizedErrors.Format(ex), InfoBarSeverity.Error);
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task FetchModelsAsync()
    {
        if (!CanInteract) return;
        int requestGeneration = _providerEditGeneration;
        string requestProfileId = CurrentProfile().Id;
        LlmProviderProfile? draft = null;
        string? keyOverride = null;
        bool useExplicit = false;
        IsBusy = true;
        try
        {
            SetStatus(ToolUtils.GetString("LlmWorking"), InfoBarSeverity.Informational);
            draft = BuildDraftProfileSnapshot();
            (keyOverride, useExplicit) = GetEffectiveApiKeyOverride(draft);
            IReadOnlyList<string> models = await _service.ListModelsAsync(draft, keyOverride, _lifetimeCts.Token, useExplicit);
            if (_disposed || requestGeneration != _providerEditGeneration ||
                _settings.Profiles.Count == 0 || CurrentProfile().Id != requestProfileId)
                return;

            OnSavedCredentialAccepted(draft, useExplicit);
            PopulateAvailableModels(models);
            SetStatus(string.Format(CultureInfo.CurrentCulture, ToolUtils.GetString("LlmModelsFetchedFormat"), models.Count),
                models.Count > 0 ? InfoBarSeverity.Success : InfoBarSeverity.Warning);
        }
        catch (OperationCanceledException) { }
        catch (LlmTranslationException ex) when (draft is not null)
        {
            if (_disposed || requestGeneration != _providerEditGeneration ||
                _settings.Profiles.Count == 0 || CurrentProfile().Id != requestProfileId)
                return;

            string[]? suggested = GetSuggestedModelsForProfile(draft);
            if (ex.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed)
            {
                if (suggested is { Length: > 0 })
                {
                    PopulateAvailableModels(suggested);
                    SetStatus(string.Format(CultureInfo.CurrentCulture, ToolUtils.GetString("LlmModelsUnsupportedWithPresetsFormat"),
                        (int)ex.StatusCode, suggested.Length), InfoBarSeverity.Informational);
                }
                else
                {
                    SetStatus(string.Format(CultureInfo.CurrentCulture, ToolUtils.GetString("LlmModelsUnsupportedFormat"),
                        (int)ex.StatusCode), InfoBarSeverity.Warning);
                }
            }
            else if (ex.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            {
                bool hasKey;
                try
                {
                    hasKey = useExplicit ? !string.IsNullOrWhiteSpace(keyOverride)
                        : await _service.HasSavedApiKeyAsync(draft.Id, _lifetimeCts.Token);
                }
                catch (OperationCanceledException) { return; }
                catch (Exception vaultEx)
                {
                    if (!_disposed && requestGeneration == _providerEditGeneration &&
                        _settings.Profiles.Count > 0 && CurrentProfile().Id == requestProfileId)
                    {
                        SetStatus(string.Format(CultureInfo.CurrentCulture, ToolUtils.GetString("LlmModelsFetchFailedFormat"),
                            LlmLocalizedErrors.Format(vaultEx)), InfoBarSeverity.Error);
                    }
                    return;
                }
                if (_disposed || requestGeneration != _providerEditGeneration ||
                    _settings.Profiles.Count == 0 || CurrentProfile().Id != requestProfileId)
                    return;

                if (!hasKey)
                {
                    if (suggested is { Length: > 0 })
                    {
                        PopulateAvailableModels(suggested);
                        SetStatus(string.Format(CultureInfo.CurrentCulture, ToolUtils.GetString("LlmModelsAuthRequiredWithPresetsFormat"),
                            (int)ex.StatusCode, suggested.Length), InfoBarSeverity.Warning);
                    }
                    else
                    {
                        SetStatus(string.Format(CultureInfo.CurrentCulture, ToolUtils.GetString("LlmModelsAuthRequiredFormat"),
                            (int)ex.StatusCode), InfoBarSeverity.Warning);
                    }
                }
                else
                {
                    SetStatus(string.Format(CultureInfo.CurrentCulture, ToolUtils.GetString("LlmModelsFetchFailedFormat"),
                        LlmLocalizedErrors.Format(ex)), InfoBarSeverity.Error);
                }
            }
            else
            {
                SetStatus(string.Format(CultureInfo.CurrentCulture, ToolUtils.GetString("LlmModelsFetchFailedFormat"),
                    LlmLocalizedErrors.Format(ex)), InfoBarSeverity.Error);
            }
        }
        catch (Exception ex)
        {
            if (_disposed || requestGeneration != _providerEditGeneration ||
                _settings.Profiles.Count == 0 || CurrentProfile().Id != requestProfileId)
                return;
            SetStatus(string.Format(CultureInfo.CurrentCulture, ToolUtils.GetString("LlmModelsFetchFailedFormat"),
                LlmLocalizedErrors.Format(ex)), InfoBarSeverity.Error);
        }
        finally
        {
            IsBusy = false;
        }
    }

    private static string[]? GetSuggestedModelsForProfile(LlmProviderProfile profile)
    {
        int idx = MatchPresetIndex(profile);
        if (idx < 0 || idx >= LlmProviderPresets.All.Count) return null;
        return LlmProviderPresets.All[idx].SuggestedModels;
    }

    private void PopulateAvailableModels(IReadOnlyList<string> models)
    {
        _syncingFields = true;
        try
        {
            AvailableModels.Clear();
            foreach (string item in models) AvailableModels.Add(item);
            int match = AvailableModels.IndexOf(Model?.Trim() ?? "");
            if (match >= 0)
            {
                SelectedFetchedModelIndex = match;
            }
            else if (AvailableModels.Count > 0 && string.IsNullOrWhiteSpace(Model))
            {
                SelectedFetchedModelIndex = 0;
                Model = AvailableModels[0];
            }
            else
            {
                SelectedFetchedModelIndex = -1;
            }
        }
        finally { _syncingFields = false; }

        OnPropertyChanged(nameof(HasAvailableModels));
        OnPropertyChanged(nameof(AvailableModelsVisibility));
    }

    private Task ClearApiKeyAsync()
    {
        if (_settings.Profiles.Count == 0 || _disposed) return Task.CompletedTask;
        string id = CurrentProfile().Id;
        _pendingApiKeys[id] = new(PendingApiKeyAction.Clear, null, null);
        _syncingFields = true;
        try { ApiKeyInput = ""; }
        finally { _syncingFields = false; }
        CancelKeyStatusRead();
        ApiKeyStatusText = ToolUtils.GetString("LlmApiKeyPendingClear");
        StatusMessage = "";
        return Task.CompletedTask;
    }

    private void AddProfile()
    {
        if (!_loaded || IsBusy || _disposed) return;
        CommitFieldsToCurrentProfile();
        string newId;
        do { newId = Guid.NewGuid().ToString("N")[..12]; }
        while (_settings.Profiles.Any(x => x.Id == newId));
        var profile = new LlmProviderProfile
        {
            Id = newId,
            Protocol = LlmApiProtocol.OpenAi,
            BaseUrl = "https://api.openai.com/v1",
            Model = "gpt-4o-mini",
            TargetLanguage = CurrentProfile().TargetLanguage,
            ThinkingLevel = "off",
            Enabled = false,
            SaveTranslationFile = false
        };
        profile.Name = DeriveProfileName(profile);
        _settings.Profiles.Add(profile);
        _settings.ActiveProfileId = profile.Id;

        _syncingFields = true;
        try
        {
            RebuildProfileList();
            SelectedProfileIndex = _settings.Profiles.Count - 1;
        }
        finally { _syncingFields = false; }

        OnPropertyChanged(nameof(CanDeleteProfile));
        DeleteProfileCommand.NotifyCanExecuteChanged();
        _ = LoadProfileFieldsAsync(profile);
    }

    private void DeleteCurrentProfile()
    {
        if (!CanDeleteProfile) return;
        int idx = SelectedProfileIndex;
        if ((uint)idx >= _settings.Profiles.Count) return;
        string removedId = _settings.Profiles[idx].Id;
        _pendingApiKeys.Remove(removedId);
        _deletedProfileIds.Add(removedId);
        _settings.Profiles.RemoveAt(idx);
        int nextIndex = Math.Clamp(idx, 0, _settings.Profiles.Count - 1);
        _settings.ActiveProfileId = _settings.Profiles[nextIndex].Id;

        _syncingFields = true;
        try
        {
            RebuildProfileList();
            SelectedProfileIndex = nextIndex;
        }
        finally { _syncingFields = false; }

        OnPropertyChanged(nameof(CanDeleteProfile));
        DeleteProfileCommand.NotifyCanExecuteChanged();
        _ = LoadProfileFieldsAsync(_settings.Profiles[nextIndex]);
    }

    private async Task ClearCacheAsync()
    {
        if (_disposed || !_loaded) return;
        IsBusy = true;
        try
        {
            await Task.Run(() => _service.ClearCache(), _lifetimeCts.Token);
            if (_disposed) return;
            await RefreshCacheAndBreakerAsync();
            if (_disposed) return;
            SetStatus(ToolUtils.GetString("LlmCacheCleared"), InfoBarSeverity.Success);
        }
        catch (OperationCanceledException) { }
        finally
        {
            IsBusy = false;
        }
    }

    private void ResetBreaker()
    {
        _service.ResetCircuitBreaker();
        _ = RefreshCacheAndBreakerAsync();
    }

    internal static string DeriveProfileName(LlmProviderProfile profile)
    {
        int presetIdx = MatchPresetIndex(profile);
        string? provider = null;
        if (presetIdx >= 0 && presetIdx < LlmProviderPresets.All.Count && LlmProviderPresets.All[presetIdx].Id != "custom")
        {
            provider = LlmProviderPresets.All[presetIdx].DisplayName;
        }
        else
        {
            string raw = (profile.BaseUrl ?? string.Empty).Trim();
            if (raw.EndsWith('#')) raw = raw[..^1].TrimEnd();
            if (Uri.TryCreate(raw, UriKind.Absolute, out Uri? uri) && !string.IsNullOrWhiteSpace(uri.Host))
                provider = uri.Host;
        }

        provider ??= profile.Protocol switch
        {
            LlmApiProtocol.OpenAi => "OpenAI",
            LlmApiProtocol.Anthropic => "Anthropic",
            LlmApiProtocol.OpenAiResponses => "OpenAI Responses",
            LlmApiProtocol.GoogleGemini => "Gemini",
            LlmApiProtocol.AzureOpenAi => "Azure OpenAI",
            _ => "LLM"
        };

        string model = (profile.Model ?? string.Empty).Trim();
        if (!string.IsNullOrWhiteSpace(provider) && !string.IsNullOrWhiteSpace(model))
            return $"{provider} · {model}";
        if (!string.IsNullOrWhiteSpace(provider))
            return provider;
        if (!string.IsNullOrWhiteSpace(model))
            return model;
        return profile.Id;
    }

    private string[] BuildDerivedProfileLabels()
    {
        string[] labels = new string[_settings.Profiles.Count];
        Dictionary<string, int> counts = new(StringComparer.Ordinal);
        for (int i = 0; i < _settings.Profiles.Count; i++)
        {
            string baseLabel = DeriveProfileName(_settings.Profiles[i]);
            counts.TryGetValue(baseLabel, out int seen);
            seen++;
            counts[baseLabel] = seen;
            labels[i] = seen == 1 ? baseLabel : $"{baseLabel} #{seen}";
        }
        return labels;
    }

    private void RebuildProfileList()
    {
        ProfileNames.Clear();
        foreach (string label in BuildDerivedProfileLabels())
            ProfileNames.Add(label);
    }

    private void RefreshProfileDisplayNameAt(int index)
    {
        if ((uint)index >= ProfileNames.Count || index == SelectedProfileIndex) return;
        string[] labels = BuildDerivedProfileLabels();
        if (!string.Equals(ProfileNames[index], labels[index], StringComparison.Ordinal))
            ProfileNames[index] = labels[index];
    }

    private void RebuildProfileListKeepingSelection()
    {
        int current = SelectedProfileIndex;
        _syncingFields = true;
        try
        {
            RebuildProfileList();
            SelectedProfileIndex = Math.Clamp(current, 0, Math.Max(0, _settings.Profiles.Count - 1));
        }
        finally { _syncingFields = false; }
    }

    private async Task RefreshCacheAndBreakerAsync()
    {
        if (_disposed) return;
        int gen = ++_statsGeneration;
        int limit = (int)Math.Clamp(Math.Round(DailyAutoLimit), 0, 10000);
        try
        {
            var (stats, breaker) = await Task.Run(
                () => (_service.GetCacheStats(), _service.GetCircuitStatus(limit)),
                _lifetimeCts.Token);
            if (_disposed || gen != _statsGeneration) return;
            CacheStatsText = string.Format(
                CultureInfo.CurrentCulture,
                ToolUtils.GetString("LlmCacheStatsFormat"),
                stats.EntryCount,
                CacheSizeCalculator.FormatSize(stats.TotalBytes));
            string kindText = ToolUtils.GetString(LlmErrorClassifier.GetFailureKindResourceKey(breaker.Kind));
            BreakerMessage = breaker.IsBlocked
                ? string.Format(
                    CultureInfo.CurrentCulture,
                    ToolUtils.GetString("LlmStatusBlocked"),
                    kindText,
                    LlmLocalizedErrors.FormatBreakerReason(breaker))
                : "";
        }
        catch (OperationCanceledException) { }
        catch (Exception) { }
    }

    private void SetStatus(string message, InfoBarSeverity severity)
    {
        StatusSeverity = severity;
        StatusMessage = message;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        OnPropertyChanged(nameof(CanInteract));
        OnPropertyChanged(nameof(CanDeleteProfile));
        OnPropertyChanged(nameof(CanConfigureAutoTranslateOptions));
        _syncingFields = true;
        try { ApiKeyInput = ""; }
        finally { _syncingFields = false; }
        CancelKeyStatusRead();
        _pendingApiKeys.Clear();
        _deletedProfileIds.Clear();
        AvailableModels.Clear();
        _lifetimeCts.Cancel();
        _lifetimeCts.Dispose();
    }
}
