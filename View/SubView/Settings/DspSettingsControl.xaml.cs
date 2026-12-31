using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using System;
using System.Threading.Tasks;
using WinUIMusicPlayer.Helper;
using WinUIMusicPlayer.Services;
using WinUIMusicPlayer.ViewModel.Controls;

namespace WinUIMusicPlayer.View.SubView.Settings;

/// <summary>音效设置宿主：控件状态全部由 DspSettingsViewModel 绑定驱动，这里只处理视图生命周期和均衡器弹窗。</summary>
public sealed partial class DspSettingsControl : UserControl
{
    public DspSettingsViewModel ViewModel { get; }
    private IDisposable? _session;

    public DspSettingsControl()
    {
        InitializeComponent();
        ViewModel = App.Services.GetRequiredService<DspSettingsViewModel>();
        UpdateQuickPresets();
        DataContext = this;
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
    }

    private async void OnLoaded(object sender, RoutedEventArgs args)
    {
        _session ??= App.Services.GetRequiredService<EditorSessions>().Attach(ViewModel.StopAsync);
        ViewModel.QuickPresetOptionsChanged += UpdateQuickPresets;
        await ViewModel.OnViewLoadedAsync();
    }

    private async void OnUnloaded(object sender, RoutedEventArgs args)
    {
        ViewModel.QuickPresetOptionsChanged -= UpdateQuickPresets;
        var session = _session;
        _session = null;
        try { await ViewModel.OnViewUnloadedAsync(); }
        finally { session?.Dispose(); }
    }

    private void UpdateQuickPresets()
    {
        if (QuickPresets.Items.Count != ViewModel.QuickPresetCount)
        {
            QuickPresets.Items.Clear();
            for (int i = 0; i < ViewModel.QuickPresetCount; i++)
                QuickPresets.Items.Add(new ComboBoxItem { Content = ViewModel.QuickPresetName(i) });
        }
        for (int i = 0; i < QuickPresets.Items.Count; i++)
            ((ComboBoxItem)QuickPresets.Items[i]).IsEnabled = ViewModel.CanApplyQuickPreset(i);
    }

    private async void ManageDeviceBindings_Click(object sender, RoutedEventArgs args)
    {
        if (!ViewModel.CanEditCorrection) return;
        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot, RequestedTheme = ActualTheme,
            Title = Utils.ToolUtils.GetString("DspDeviceTarget"),
            CloseButtonText = Utils.ToolUtils.GetString("CloseButton"),
            Content = new DspDeviceBindingsControl(ViewModel)
        };
        await dialog.ShowWithLayoutAsync();
    }

    private async void ImportImpulse_Click(object sender, RoutedEventArgs args)
    {
        try
        {
            var picker = new Microsoft.Windows.Storage.Pickers.FileOpenPicker(XamlRoot.ContentIslandEnvironment.AppWindowId);
            picker.FileTypeFilter.Add(".wav");
            var result = await picker.PickSingleFileAsync();
            if (result != null) await ViewModel.ImportImpulseAsync(result.Path);
        }
        catch (Exception) { ViewModel.ShowImportError(); }
    }

    private async void ClearImpulse_Click(object sender, RoutedEventArgs args) => await ViewModel.ClearImpulseAsync();

    private async void Reset_Click(object sender, RoutedEventArgs args) => await ViewModel.ResetAsync();

    private async void OpenEqualizer_Click(object sender, RoutedEventArgs args) =>
        await EqualizerDialog.ShowEditorAsync(ViewModel, this);
}
