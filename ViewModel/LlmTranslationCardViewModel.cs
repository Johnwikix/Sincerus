using CommunityToolkit.Mvvm.ComponentModel;
using System;
using System.Globalization;
using System.Threading.Tasks;
using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.Services;
using WinUIMusicPlayer.Services.Llm;
using WinUIMusicPlayer.Utils;

namespace WinUIMusicPlayer.ViewModel;

/// <summary>歌词设置页只编辑全局开关，方案和密钥由配置弹窗管理。</summary>
public sealed class LlmTranslationCardViewModel(LlmTranslationService service) : ObservableObject
{
    private bool _active;
    private bool _saving;
    private bool _featureEnabled;
    private int _revision;

    public bool FeatureEnabled
    {
        get => _featureEnabled;
        set
        {
            if (!CanInteract || _featureEnabled == value) return;
            _ = SaveFeatureAsync(value);
        }
    }

    public bool CanInteract { get; private set => SetProperty(ref field, value); }
    public string StatusText { get; private set => SetProperty(ref field, value); } = ToolUtils.GetString("LlmCardDescription");

    internal void Activate()
    {
        _active = true;
        _ = RefreshAsync();
    }

    internal void Deactivate()
    {
        _active = false;
        _revision++;
        CanInteract = false;
    }

    private async Task SaveFeatureAsync(bool enabled)
    {
        _saving = true;
        _revision++;
        CanInteract = false;
        SetProperty(ref _featureEnabled, enabled, nameof(FeatureEnabled));
        bool failed = false;
        try
        {
            await service.SetFeatureEnabledQuickAsync(enabled);
        }
        catch (Exception)
        {
            failed = true;
        }
        finally
        {
            _saving = false;
        }

        // 写入期间忽略 SettingsChanged，完成后统一读取最新快照，包括失败回滚和页面重载。
        await RefreshAsync(failed);
    }

    internal async Task RefreshAsync(bool saveFailed = false)
    {
        if (!_active || _saving) return;
        int revision = ++_revision;
        try
        {
            var (settings, snapshot) = await service.GetSettingsSnapshotAsync(default);
            if (revision != _revision) return;
            SetProperty(ref _featureEnabled, settings.FeatureEnabled, nameof(FeatureEnabled));
            var profile = LlmTranslationService.GetActiveProfile(settings);
            if (saveFailed)
                StatusText = ToolUtils.GetString("LlmSettingsUpdateFailed");
            else if (profile is null || string.IsNullOrWhiteSpace(profile.Model)
                || !LlmUrlHelper.TryGetNormalizedOrigin(profile.BaseUrl, out _))
                StatusText = ToolUtils.GetString("LlmStatusNotConfigured");
            else if (snapshot.Credentials == LlmCredentialState.Unchecked)
                StatusText = ToolUtils.GetString("LlmCardDescription");
            else if (snapshot.CredentialReadFailed)
                StatusText = ToolUtils.GetString("LlmApiKeyReadFailed");
            else if (!snapshot.HasRequiredCredentials)
                StatusText = ToolUtils.GetString("LlmErrApiKeyRequired");
            else if (!settings.FeatureEnabled)
                StatusText = string.Format(CultureInfo.CurrentCulture, ToolUtils.GetString("LlmStatusDisabled"), profile.Model);
            else if (!profile.Enabled)
                StatusText = FormatProfile(ToolUtils.GetString("LlmStatusManualOnly"), profile);
            else
            {
                var breaker = await Task.Run(() => service.GetCircuitStatus(profile.DailyAutoLimit));
                if (revision != _revision) return;
                StatusText = breaker.IsBlocked
                    ? string.Format(CultureInfo.CurrentCulture, ToolUtils.GetString("LlmStatusBlocked"),
                        ToolUtils.GetString(LlmErrorClassifier.GetFailureKindResourceKey(breaker.Kind)),
                        LlmLocalizedErrors.FormatBreakerReason(breaker))
                    : FormatProfile(ToolUtils.GetString("LlmStatusEnabled"), profile);
            }
        }
        catch (Exception)
        {
            if (revision != _revision) return;
            SetProperty(ref _featureEnabled, service.CurrentActiveSnapshot.FeatureEnabled, nameof(FeatureEnabled));
            StatusText = ToolUtils.GetString("LlmSettingsUpdateFailed");
        }
        if (revision == _revision) CanInteract = true;
    }

    private static string FormatProfile(string format, LlmProviderProfile profile) =>
        string.Format(CultureInfo.CurrentCulture, format, profile.Model, profile.TargetLanguage);
}
