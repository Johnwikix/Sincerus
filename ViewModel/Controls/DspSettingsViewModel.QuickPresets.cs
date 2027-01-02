using System;
using System.Threading.Tasks;
using BassPlayerIpc.Shared;
using CommunityToolkit.Mvvm.Input;
using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.Services;
using WinUIMusicPlayer.Utils;

namespace WinUIMusicPlayer.ViewModel.Controls;

public partial class DspSettingsViewModel
{
    private AudioPluginCatalog _audio = AudioPluginCatalog.BuiltIns;
    private Task _quickLoadTask = Task.CompletedTask;
    private (int Count, int Selected, bool Editable, bool Stereo, bool MonoOrStereo) _lastOptions;
    internal event Action? QuickPresetOptionsChanged;

    internal int QuickPresetCount => _audio.QuickPresets.Count + 1;

    internal string QuickPresetName(int index)
    {
        if (index == _audio.QuickPresets.Count) return ToolUtils.GetString("DspQuickPresetCustom");
        var definition = _audio.QuickPresets[index];
        return definition.ResourceKey is { } key ? ToolUtils.GetString(key) : definition.Name;
    }

    internal bool CanApplyQuickPreset(int index)
    {
        if (!QuickPresetEditable || (uint)index >= _audio.QuickPresets.Count) return false;
        var preset = _audio.QuickPresets[index].Settings;
        return (!preset.RequiresStereoImage || StereoImagePresetEditable)
            && (!preset.RequiresMonoOrStereo || MonoOrStereoPresetEditable);
    }

    private async Task LoadQuickPresetsAsync()
    {
        var catalog = await AudioPluginCatalog.GetAsync();
        if (!_loaded || ReferenceEquals(_audio, catalog)) return;
        _audio = catalog;
        RefreshQuickPresets();
    }

    private void RefreshQuickPresets()
    {
        var options = (QuickPresetCount, QuickPresetIndex, QuickPresetEditable, StereoImagePresetEditable, MonoOrStereoPresetEditable);
        if (_lastOptions == options) return;
        _lastOptions = options;
        // Rebuilding ComboBox containers may push a transient selection through the two-way binding.
        bool syncing = _syncing;
        _syncing = true;
        try
        {
            QuickPresetOptionsChanged?.Invoke();
            OnPropertyChanged(nameof(QuickPresetIndex));
        }
        finally { _syncing = syncing; }
    }

    public bool QuickPresetEditable => CrossfeedEditable && WidthEditable;
    private bool StereoImagePresetEditable => QuickPresetEditable && StereoSupported && !Mono;
    private bool MonoOrStereoPresetEditable => QuickPresetEditable && _lastState is { Channels: <= 2 };
    public bool HasSceneEqualizer => AppSettings.SceneEqualizer != SceneEqualizer.Personal;
    public string SceneEqualizerMessage => HasSceneEqualizer
        ? string.Format(ToolUtils.GetString("DspSceneEqualizerMessage"), ToolUtils.GetString(AppSettings.SceneEqualizer switch
        {
            SceneEqualizer.ConcertHall => "DspQuickPresetConcertHall",
            SceneEqualizer.ClearVocals => "DspQuickPresetClearVocals",
            SceneEqualizer.WarmBass => "DspQuickPresetWarmBass",
            SceneEqualizer.Radio => "DspQuickPresetRadio",
            SceneEqualizer.Club => "DspQuickPresetClub",
            SceneEqualizer.Bright => "DspQuickPresetBright",
            _ => "DspQuickPresetCustom"
        }))
        : "";

    public int QuickPresetIndex
    {
        get => _audio.GetQuickPresetIndex(AppSettings.Dsp, AppSettings.SceneEqualizer);
        set
        {
            if (_syncing || !_loaded || !CanApplyQuickPreset(value) || value == QuickPresetIndex) return;

            var preset = _audio.QuickPresets[value].Settings;
            AppSettings.Dsp = preset.Apply(AppSettings.Dsp);
            AppSettings.SceneEqualizer = preset.Equalizer;
            // Each playback bar and the settings page owns a separate editor. Reload them together
            // so an unrelated slider edit cannot write back compressor/width values from before this change.
            AppSettings.NotifyExternalDspSettingsChanged();
            _dirty = true;
            _commitTimer?.Stop();
            _ = CommitAsync();
        }
    }

    private void OnSceneEqualizerChanged(object? sender, EventArgs args) => RefreshQuickPresets();

    [RelayCommand]
    private async Task UsePersonalEqualizerAsync()
    {
        if (!HasSceneEqualizer && !_dirty) return;
        AppSettings.SceneEqualizer = SceneEqualizer.Personal;
        OnPropertyChanged(nameof(HasSceneEqualizer));
        OnPropertyChanged(nameof(SceneEqualizerMessage));
        _dirty = true;
        await CommitAsync();
    }

    internal void RefreshSceneEqualizer()
    {
        OnPropertyChanged(nameof(HasSceneEqualizer));
        OnPropertyChanged(nameof(SceneEqualizerMessage));
    }
}
