using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using System;
using System.ComponentModel;
using System.Globalization;
using System.Threading.Tasks;
using WinUIMusicPlayer.Helper;
using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.Services;
using WinUIMusicPlayer.Services.Llm;
using WinUIMusicPlayer.Utils;
using WinUIMusicPlayer.ViewModel;

namespace WinUIMusicPlayer.View.SubView.Settings
{
    public sealed partial class LyricsSettingsControl : UserControl, INotifyPropertyChanged
    {
        public SettingsViewModel ViewModel { get; }
        private readonly LlmTranslationService _llm;
        private bool _isLlmFeatureEnabled;
        private string _llmStatusText = ToolUtils.GetString("LlmCardDescription");
        private bool _hasConfiguredModel;
        private bool _syncingLlmState;
        private bool _dialogOpen;
        private long _viewSession;
        private ContentDialog? _activeDialog;

        public event PropertyChangedEventHandler? PropertyChanged;

        public bool IsLlmFeatureEnabled
        {
            get => _isLlmFeatureEnabled;
            set
            {
                if (_isLlmFeatureEnabled == value) return;
                _isLlmFeatureEnabled = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsLlmFeatureEnabled)));
                if (_syncingLlmState) return;
                if (value && !_hasConfiguredModel)
                {
                    _syncingLlmState = true;
                    _isLlmFeatureEnabled = false;
                    PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsLlmFeatureEnabled)));
                    _syncingLlmState = false;
                    _ = OpenLlmSettingsDialogAsync();
                    return;
                }
                _ = ToggleLlmFeatureAsync(value);
            }
        }

        public string LlmStatusText
        {
            get => _llmStatusText;
            private set
            {
                if (_llmStatusText == value) return;
                _llmStatusText = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(LlmStatusText)));
            }
        }

        public LyricsSettingsControl()
        {
            InitializeComponent();
            ViewModel = App.Services.GetRequiredService<SettingsViewModel>();
            _llm = App.Services.GetRequiredService<LlmTranslationService>();
            DataContext = this;
            Loaded += OnLoaded;
            Unloaded += OnUnloaded;
        }

        private void OnLoaded(object sender, RoutedEventArgs e)
        {
            _llm.SettingsChanged -= OnLlmSettingsChanged;
            _llm.SettingsChanged += OnLlmSettingsChanged;
            _ = RefreshLlmCardAsync(_viewSession);
        }

        private void OnUnloaded(object sender, RoutedEventArgs e)
        {
            _viewSession++;
            _llm.SettingsChanged -= OnLlmSettingsChanged;
            _activeDialog?.Hide();
        }

        private void OnLlmSettingsChanged(object? sender, EventArgs e)
        {
            long session = _viewSession;
            DispatcherQueue?.TryEnqueue(() =>
            {
                if (IsLoaded && session == _viewSession)
                    _ = RefreshLlmCardAsync(session);
            });
        }

        private async Task RefreshLlmCardAsync(long session)
        {
            try
            {
                LlmSettingsFile settings = await _llm.GetSettingsAsync();
                if (!IsLoaded || session != _viewSession) return;
                LlmProviderProfile? active = LlmTranslationService.GetActiveProfile(settings);
                _hasConfiguredModel = active is not null && !string.IsNullOrWhiteSpace(active.Model);

                _syncingLlmState = true;
                try
                {
                    _isLlmFeatureEnabled = settings.FeatureEnabled && _hasConfiguredModel;
                    PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsLlmFeatureEnabled)));
                }
                finally { _syncingLlmState = false; }

                if (!_hasConfiguredModel || active is null)
                {
                    LlmStatusText = ToolUtils.GetString("LlmStatusNotConfigured");
                    return;
                }

                if (!settings.FeatureEnabled)
                {
                    LlmStatusText = string.Format(
                        CultureInfo.CurrentCulture,
                        ToolUtils.GetString("LlmStatusDisabled"),
                        active.Model);
                    return;
                }

                LlmCircuitStatus breaker = await Task.Run(() => _llm.GetCircuitStatus(active.DailyAutoLimit));
                if (!IsLoaded || session != _viewSession) return;
                if (active.Enabled && breaker.IsBlocked)
                {
                    LlmStatusText = string.Format(
                        CultureInfo.CurrentCulture,
                        ToolUtils.GetString("LlmStatusBlocked"),
                        ToolUtils.GetString(LlmErrorClassifier.GetFailureKindResourceKey(breaker.Kind)),
                        LlmLocalizedErrors.FormatBreakerReason(breaker));
                }
                else if (active.Enabled)
                {
                    LlmStatusText = string.Format(
                        CultureInfo.CurrentCulture,
                        ToolUtils.GetString("LlmStatusEnabled"),
                        active.Model,
                        active.TargetLanguage);
                }
                else
                {
                    LlmStatusText = string.Format(
                        CultureInfo.CurrentCulture,
                        ToolUtils.GetString("LlmStatusManualOnly"),
                        active.Model,
                        active.TargetLanguage);
                }
            }
            catch
            {
                LlmStatusText = ToolUtils.GetString("LlmCardDescription");
            }
        }

        private async Task ToggleLlmFeatureAsync(bool enabled)
        {
            try
            {
                await _llm.SetFeatureEnabledQuickAsync(enabled);
                await RefreshLlmCardAsync(_viewSession);
            }
            catch
            {
                await RefreshLlmCardAsync(_viewSession);
            }
        }

        private async void ConfigureLlm_Click(object sender, RoutedEventArgs e)
            => await OpenLlmSettingsDialogAsync();

        private async Task OpenLlmSettingsDialogAsync()
        {
            if (_dialogOpen || !IsLoaded || XamlRoot is not { } root) return;
            _dialogOpen = true;
            long session = _viewSession;
            try
            {
                using var vm = new LlmSettingsViewModel(_llm);
                var dialog = new LlmSettingsDialog(vm);
                dialog.UpdateResponsiveBounds(root);
                _activeDialog = dialog;
                await dialog.ShowThemedAsync(root);
            }
            finally
            {
                _activeDialog = null;
                _dialogOpen = false;
                if (IsLoaded && session == _viewSession)
                    await RefreshLlmCardAsync(session);
            }
        }

        private void OnPriorityDropDownOpened(object sender, object args)
        {
            var comboBox = (ComboBox)sender;
            // WinUI clears the displayed selection before laying out the open dropdown.
            comboBox.Width = comboBox.ActualWidth;
        }

        private void OnPriorityDropDownClosed(object sender, object args)
        {
            ((ComboBox)sender).ClearValue(WidthProperty);
        }
    }
}
