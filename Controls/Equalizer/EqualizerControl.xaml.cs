using Microsoft.UI.Xaml.Controls;
using System;
using WinUIMusicPlayer.Model;

namespace WinUIMusicPlayer.Controls.Equalizer;

/// <summary>Compact parameter inspector for imported and legacy presets.</summary>
public sealed partial class EqualizerControl : UserControl
{
    private EqBand[] _bands = [];
    private bool _syncing;
    public event EventHandler<int>? BandEdited;

    public EqualizerControl() => InitializeComponent();

    public void SetBands(EqBand[] bands)
    {
        _bands = bands;
        if (Band.Items.Count == 0)
        {
            foreach (var band in bands) Band.Items.Add($"{band.FrequencyHz:0}");
            Band.SelectedIndex = 0;
        }
        RefreshBand();
    }

    private void BandChanged(object sender, SelectionChangedEventArgs args) => RefreshBand();

    private void RefreshBand()
    {
        if ((uint)Band.SelectedIndex >= (uint)_bands.Length) return;
        var band = _bands[Band.SelectedIndex];
        _syncing = true;
        Gain.Value = band.GainDb;
        Quality.Value = band.Q;
        _syncing = false;
    }

    private void ValueChanged(NumberBox sender, NumberBoxValueChangedEventArgs args)
    {
        if (_syncing || !IsEnabled || (uint)Band.SelectedIndex >= (uint)_bands.Length) return;
        if (!double.IsFinite(args.NewValue))
        {
            RefreshBand();
            return;
        }
        var band = _bands[Band.SelectedIndex];
        if (sender == Gain) band.GainDb = args.NewValue;
        else band.Q = args.NewValue;
        BandEdited?.Invoke(this, Band.SelectedIndex);
    }
}
