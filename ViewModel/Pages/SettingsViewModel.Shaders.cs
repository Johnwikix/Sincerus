#nullable enable
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using AnimatedWin2dControls.Background;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Dispatching;
using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.Services.Shaders;
using WinUIMusicPlayer.Utils;

namespace WinUIMusicPlayer.ViewModel;

public partial class SettingsViewModel
{
    private readonly DispatcherQueue? _shaderUiQueue = DispatcherQueue.GetForCurrentThread();
    private bool _shaderOptionsInitialized;
    private bool _updatingShaderSelection;
    private string? _activeDiagnosticDirectory;
    private string _activeDiagnosticMessage = string.Empty;

    public ObservableCollection<BackgroundShaderOptionItem> BackgroundShaderOptions { get; } = [];
    public ObservableCollection<ShaderParameterItemViewModel> ActiveShaderParameters { get; } = [];

    public bool HasActiveShaderDiagnostic => !string.IsNullOrWhiteSpace(_activeDiagnosticMessage);
    public bool HasActiveShaderParameters => ActiveShaderParameters.Count > 0;
    public string ActiveShaderDiagnosticMessage
    {
        get => _activeDiagnosticMessage;
        private set
        {
            if (SetProperty(ref _activeDiagnosticMessage, value))
                OnPropertyChanged(nameof(HasActiveShaderDiagnostic));
        }
    }

    public string? ActiveShaderDiagnosticDirectory
    {
        get => _activeDiagnosticDirectory;
        private set => SetProperty(ref _activeDiagnosticDirectory, value);
    }

    public BackgroundShaderOptionItem? SelectedBackgroundShaderOption
    {
        get
        {
            EnsureShaderOptionsInitialized();
            string currentId = State.Preferences.BackgroundShaderId;
            return BackgroundShaderOptions.FirstOrDefault(o => string.Equals(o.Id, currentId, StringComparison.OrdinalIgnoreCase))
                   ?? BackgroundShaderOptions.FirstOrDefault();
        }
        set
        {
            // ComboBox 更换/刷新 ItemsSource 时可能产生临时 null，不能清空有效偏好。
            if (_updatingShaderSelection || value is null)
                return;
            if (!string.Equals(State.Preferences.BackgroundShaderId, value.Id, StringComparison.OrdinalIgnoreCase))
                State.Preferences.BackgroundShaderId = value.Id;
            RebuildActiveShaderState();
            OnPropertyChanged();
        }
    }

    [RelayCommand]
    private Task OpenShaderPluginsFolderAsync()
        => App.Services.GetRequiredService<BackgroundShaderPluginService>().OpenPluginsFolderAsync();

    [RelayCommand]
    private async Task RefreshShaderPluginsAsync()
    {
        await App.Services.GetRequiredService<BackgroundShaderPluginService>().RefreshAsync();
        EnqueueShaderUiRefresh(RebuildBackgroundShaderOptions);
    }

    [RelayCommand]
    private Task OpenActiveShaderFolderAsync()
    {
        var service = App.Services.GetRequiredService<BackgroundShaderPluginService>();
        return string.IsNullOrWhiteSpace(ActiveShaderDiagnosticDirectory)
            ? service.OpenPluginsFolderAsync()
            : service.OpenFolderAsync(ActiveShaderDiagnosticDirectory);
    }

    private void EnsureShaderOptionsInitialized()
    {
        if (_shaderOptionsInitialized)
            return;
        _shaderOptionsInitialized = true;

        BackgroundShaderRegistry.Default.CatalogChanged += OnShaderCatalogChanged;
        if (App.Services.GetService<BackgroundShaderPluginService>() is { } pluginService)
            pluginService.InitialScanFinished += OnShaderCatalogChanged;
        State.Preferences.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(State.Preferences.BackgroundShaderId))
            {
                EnqueueShaderUiRefresh(() =>
                {
                    OnPropertyChanged(nameof(SelectedBackgroundShaderOption));
                    RebuildActiveShaderState();
                });
            }
        };
        RebuildBackgroundShaderOptions();
    }

    private void OnShaderCatalogChanged() => EnqueueShaderUiRefresh(RebuildBackgroundShaderOptions);

    private void EnqueueShaderUiRefresh(Action action)
    {
        if (_shaderUiQueue is { } q && !q.HasThreadAccess)
            q.TryEnqueue(() => action());
        else
            action();
    }

    private void RebuildBackgroundShaderOptions()
    {
        _updatingShaderSelection = true;
        try
        {
            string culture = CultureInfo.CurrentUICulture.Name;
            BackgroundShaderOptions.Clear();
            foreach (var desc in BackgroundShaderRegistry.Default.GetDescriptors())
            {
                BackgroundShaderOptions.Add(CreateOptionItem(desc, culture));
            }
        }
        finally
        {
            _updatingShaderSelection = false;
        }
        OnPropertyChanged(nameof(SelectedBackgroundShaderOption));
        RebuildActiveShaderState();
    }

    private void RebuildActiveShaderState()
    {
        string currentId = State.Preferences.BackgroundShaderId;
        var descriptor = BackgroundShaderRegistry.Default.TryGetDescriptor(currentId);
        string culture = CultureInfo.CurrentUICulture.Name;

        ActiveShaderParameters.Clear();
        if (descriptor is { IsBuiltIn: false, Status: BackgroundShaderStatus.Ready, Parameters.Count: > 0 })
        {
            foreach (var def in descriptor.Parameters)
            {
                double val = State.Preferences.Appearance.GetShaderParam(descriptor.Id, def.Key, def.DefaultValue);
                string shaderId = descriptor.Id;
                ActiveShaderParameters.Add(new ShaderParameterItemViewModel(
                    def,
                    val,
                    culture,
                    (key, newValue) => State.Preferences.Appearance.SetShaderParam(shaderId, key, newValue)));
            }
        }
        OnPropertyChanged(nameof(HasActiveShaderParameters));

        if (descriptor is not null && descriptor.Status != BackgroundShaderStatus.Ready)
        {
            ActiveShaderDiagnosticDirectory = descriptor.PluginDirectory;
            ActiveShaderDiagnosticMessage = descriptor.Status switch
            {
                BackgroundShaderStatus.Quarantined =>
                    $"{ToolUtils.GetString("ShaderPluginQuarantinedMessage")} {descriptor.ErrorMessage}".Trim(),
                _ => descriptor.ErrorMessage ?? ToolUtils.GetString("ShaderPluginStatusError")
            };
        }
        else if (descriptor is null && !BackgroundShaderId.IsBuiltIn(currentId))
        {
            var service = App.Services.GetService<BackgroundShaderPluginService>();
            if (service?.InitialScanCompleted == true)
            {
                ActiveShaderDiagnosticDirectory = service.RootDirectory;
                ActiveShaderDiagnosticMessage = ToolUtils.GetString("ShaderPluginFallbackNotice");
            }
            else
            {
                ActiveShaderDiagnosticDirectory = null;
                ActiveShaderDiagnosticMessage = string.Empty;
            }
        }
        else
        {
            ActiveShaderDiagnosticDirectory = null;
            ActiveShaderDiagnosticMessage = string.Empty;
        }
    }

    public static BackgroundShaderOptionItem CreateOptionItem(BackgroundShaderDescriptor desc, string cultureName)
    {
        string name = desc.IsBuiltIn
            ? ResolveBuiltInDisplayName(desc.Id)
            : desc.ResolveLocalizedName(cultureName);

        string? badge = desc.Status switch
        {
            BackgroundShaderStatus.Quarantined => ToolUtils.GetString("ShaderPluginStatusQuarantined"),
            BackgroundShaderStatus.DuplicateId => ToolUtils.GetString("ShaderPluginStatusDuplicate"),
            BackgroundShaderStatus.UnsupportedHostVersion => ToolUtils.GetString("ShaderPluginStatusUnsupported"),
            BackgroundShaderStatus.ManifestInvalid or BackgroundShaderStatus.CompileFailed => ToolUtils.GetString("ShaderPluginStatusError"),
            _ => null
        };

        return new BackgroundShaderOptionItem
        {
            Id = desc.Id,
            DisplayName = name,
            IsPlugin = !desc.IsBuiltIn,
            Status = desc.Status,
            BadgeText = badge,
            PluginDirectory = desc.PluginDirectory,
            ErrorMessage = desc.ErrorMessage
        };
    }

    private static string ResolveBuiltInDisplayName(string id) => id.ToLowerInvariant() switch
    {
        BackgroundShaderId.Fluid => ToolUtils.GetString("BackgroundShaderName_Fluid"),
        BackgroundShaderId.PS3XMB => ToolUtils.GetString("BackgroundShaderName_PS3XMB"),
        BackgroundShaderId.RotatingMesh => ToolUtils.GetString("BackgroundShaderName_RotatingMesh"),
        BackgroundShaderId.LiquidFlow => ToolUtils.GetString("BackgroundShaderName_LiquidFlow"),
        BackgroundShaderId.GradientFlow => ToolUtils.GetString("BackgroundShaderName_GradientFlow"),
        BackgroundShaderId.WavyBackground => ToolUtils.GetString("BackgroundShaderName_WavyBackground"),
        BackgroundShaderId.ChromaticResonance => ToolUtils.GetString("BackgroundShaderName_ChromaticResonance"),
        _ => id
    };
}
