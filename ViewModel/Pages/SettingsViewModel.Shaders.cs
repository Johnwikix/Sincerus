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
    private DispatcherQueue? _shaderUiQueue = DispatcherQueue.GetForCurrentThread();
    private bool _shaderOptionsInitialized;
    private bool _updatingShaderSelection;
    private BackgroundShaderOptionItem? _selectedBackgroundShaderOption;
    private string? _activeParametersKey;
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
        get => _selectedBackgroundShaderOption;
        set
        {
            // Guard against transient null and re-entrant ComboBox TwoWay echoes during ItemsSource rebuild.
            if (_updatingShaderSelection || value is null ||
                (ReferenceEquals(value, _selectedBackgroundShaderOption) &&
                 string.Equals(State.Preferences.BackgroundShaderId, value.Id, StringComparison.OrdinalIgnoreCase)))
                return;

            _updatingShaderSelection = true;
            try
            {
                _selectedBackgroundShaderOption = value;
                if (!string.Equals(State.Preferences.BackgroundShaderId, value.Id, StringComparison.OrdinalIgnoreCase))
                    State.Preferences.BackgroundShaderId = value.Id;
                // Raise inside _updatingShaderSelection guard so both SettingsPage and SettingsDialog stay in sync without synchronous recursion.
                OnPropertyChanged(nameof(SelectedBackgroundShaderOption));
            }
            finally
            {
                _updatingShaderSelection = false;
            }
            RebuildActiveShaderState(forceParametersRebuild: true);
        }
    }

    [RelayCommand]
    private Task OpenShaderPluginsFolderAsync()
        => App.Services.GetRequiredService<BackgroundShaderPluginService>().OpenPluginsFolderAsync();

    [RelayCommand]
    private Task RefreshShaderPluginsAsync()
        => App.Services.GetRequiredService<BackgroundShaderPluginService>().RefreshAsync();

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
            if (e.PropertyName == nameof(State.Preferences.BackgroundShaderParamsVersion))
            {
                EnqueueShaderUiRefresh(SyncActiveShaderParameterValues);
                return;
            }
            if (e.PropertyName != nameof(State.Preferences.BackgroundShaderId) || _updatingShaderSelection)
                return;

            EnqueueShaderUiRefresh(SyncSelectedShaderOptionFromPreference);
        };
        RebuildBackgroundShaderOptions();
    }

    private void OnShaderCatalogChanged() => EnqueueShaderUiRefresh(RebuildBackgroundShaderOptions);

    private DispatcherQueue? TryGetShaderUiQueue()
        => _shaderUiQueue ??= App.MainWindow?.DispatcherQueue ?? DispatcherQueue.GetForCurrentThread();

    private void EnqueueShaderUiRefresh(Action action)
    {
        var queue = TryGetShaderUiQueue();
        if (queue is null)
            return;
        if (!queue.HasThreadAccess)
            queue.TryEnqueue(() => action());
        else
            action();
    }

    private BackgroundShaderOptionItem? ResolveSelectedOption(string currentId)
    {
        var match = BackgroundShaderOptions.FirstOrDefault(
            o => string.Equals(o.Id, currentId, StringComparison.OrdinalIgnoreCase));
        if (match is not null)
            return match;
        // Leave missing community plugins unselected so users can click Fluid directly to clear the warning.
        return BackgroundShaderId.IsBuiltIn(currentId) ? BackgroundShaderOptions.FirstOrDefault() : null;
    }

    private void SyncSelectedShaderOptionFromPreference()
    {
        var match = ResolveSelectedOption(State.Preferences.BackgroundShaderId);

        _updatingShaderSelection = true;
        try
        {
            if (!ReferenceEquals(_selectedBackgroundShaderOption, match))
            {
                _selectedBackgroundShaderOption = match;
                OnPropertyChanged(nameof(SelectedBackgroundShaderOption));
            }
        }
        finally
        {
            _updatingShaderSelection = false;
        }
        RebuildActiveShaderState();
    }

    private void SyncActiveShaderParameterValues()
    {
        if (ActiveShaderParameters.Count == 0)
            return;
        string currentId = State.Preferences.BackgroundShaderId;
        var appearance = State.Preferences.Appearance;
        foreach (var item in ActiveShaderParameters)
        {
            double val = appearance.GetShaderParam(currentId, item.Key, item.DefaultValue);
            item.SyncValue(val);
        }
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
                BackgroundShaderOptions.Add(BackgroundShaderOptionFactory.CreateOptionItem(desc, culture));
            }

            _selectedBackgroundShaderOption = ResolveSelectedOption(State.Preferences.BackgroundShaderId);

            // Raise inside _updatingShaderSelection guard so synchronous WinUI ComboBox TwoWay echoes cannot recurse.
            OnPropertyChanged(nameof(SelectedBackgroundShaderOption));
        }
        finally
        {
            _updatingShaderSelection = false;
        }
        RebuildActiveShaderState();
    }

    private void RebuildActiveShaderState(bool forceParametersRebuild = false)
    {
        string currentId = State.Preferences.BackgroundShaderId;
        var descriptor = BackgroundShaderRegistry.Default.TryGetDescriptor(currentId);
        string culture = CultureInfo.CurrentUICulture.Name;

        string nextParametersKey = descriptor is { IsBuiltIn: false, Status: BackgroundShaderStatus.Ready, Parameters.Count: > 0 }
            ? $"{descriptor.Id}|{descriptor.ContentHash}|{descriptor.Parameters.Count}"
            : string.Empty;

        if (forceParametersRebuild || !string.Equals(_activeParametersKey, nextParametersKey, StringComparison.Ordinal))
        {
            _activeParametersKey = nextParametersKey;
            ActiveShaderParameters.Clear();
            if (nextParametersKey.Length > 0 && descriptor is not null)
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
        }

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
}
