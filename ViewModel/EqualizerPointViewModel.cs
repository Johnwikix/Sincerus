using BassPlayerIpc.Shared;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using System;
using System.Collections.ObjectModel;
using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.Utils;

namespace WinUIMusicPlayer.ViewModel;

/// <summary>The graph, inspector and quick controls edit the same ordered parametric EQ points.</summary>
public sealed partial class EqualizerPointViewModel : ObservableObject
{
    private EqBand[] _bands = [];
    private bool _updating;
    private int _selected;
    public ObservableCollection<string> Nodes { get; } = [];
    public event Action? PreviewChanged;
    public event Action? Edited;

    internal ReadOnlySpan<EqBand> Bands => _bands;
    public bool CanEdit
    {
        get => field;
        internal set { if (SetProperty(ref field, value)) NotifyActions(); }
    }

    public int Selected
    {
        get => _selected;
        set
        {
            if (_updating || (uint)value >= (uint)_bands.Length || value == _selected) return;
            _selected = value;
            Refresh(false);
        }
    }
    private EqBand? Current => _bands.Length == 0 ? null : _bands[_selected];
    public double Frequency { get => Current?.FrequencyHz ?? 1000; set => MovePoint(Selected, value, Gain); }
    public double Gain { get => Current?.GainDb ?? 0; set => MovePoint(Selected, Frequency, value); }
    public double Quality
    {
        get => Current?.Q ?? EqPreset.DefaultQ;
        set
        {
            if (_updating || !CanEdit || Current is not { } point || !double.IsFinite(value)) return;
            double q = EqualizerHelper.ClampQ(value);
            if (point.Q == q) return;
            point.Q = q;
            Refresh(true);
        }
    }

    public double Bass { get => Level(80); set => SetTone(80, value); }
    public double Midrange { get => Level(1000); set => SetTone(1000, value); }
    public double Treble { get => Level(8000); set => SetTone(8000, value); }
    public bool CanAdjustBass => CanAdd || CanEdit && Find(80) >= 0;
    public bool CanAdjustMidrange => CanAdd || CanEdit && Find(1000) >= 0;
    public bool CanAdjustTreble => CanAdd || CanEdit && Find(8000) >= 0;
    private bool CanAdd => CanEdit && _bands.Length < EqParameters.MaxPoints;
    private bool CanRemove => CanEdit && _bands.Length > 1;

    internal void SetBands(EqBand[] bands)
    {
        _bands = bands;
        _selected = Math.Max(0, Math.Min(_selected, bands.Length - 1));
        Refresh(false, rebuildNodes: true);
    }

    private int Find(double hz)
    {
        for (int i = 0; i < _bands.Length; i++)
            if (EqualizerHelper.SameFrequency(_bands[i].FrequencyHz, hz)) return i;
        return -1;
    }

    private double Level(double hz)
    {
        int index = Find(hz);
        return index < 0 ? 0 : _bands[index].GainDb;
    }

    private void SetTone(double hz, double value)
    {
        if (_updating || !CanEdit || !double.IsFinite(value)) return;
        int index = Find(hz);
        if (index < 0)
        {
            if (value != 0) Insert(hz, EqualizerHelper.ClampGain(value), 0.65);
            return;
        }
        MovePoint(index, _bands[index].FrequencyHz, value);
    }

    public void MovePoint(int index, double frequency, double gain)
    {
        if (_updating || !CanEdit || (uint)index >= (uint)_bands.Length || !double.IsFinite(frequency) || !double.IsFinite(gain)) return;
        double min = index == 0 ? 20 : _bands[index - 1].FrequencyHz + EqualizerHelper.PointSpacingHz;
        double max = index == _bands.Length - 1 ? 20000 : _bands[index + 1].FrequencyHz - EqualizerHelper.PointSpacingHz;
        var point = _bands[index];
        double hz = min >= max ? point.FrequencyHz : Math.Clamp(Math.Round(frequency, 2), min, max);
        double db = Math.Round(EqualizerHelper.ClampGain(gain), 2);
        if (point.FrequencyHz == hz && point.GainDb == db)
        {
            if (frequency != hz) OnPropertyChanged(nameof(Frequency));
            return;
        }
        bool moved = point.FrequencyHz != hz;
        point.FrequencyHz = hz;
        point.GainDb = db;
        _selected = index;
        Refresh(true, movedIndex: moved ? index : -1);
    }

    // Inserting a unity peak on the total response leaves every existing filter untouched.
    public bool InsertPoint(double hz) => Insert(hz, 0, EqPreset.DefaultQ);

    private bool Insert(double hz, double gain, double q)
    {
        if (_updating || !CanAdd || !double.IsFinite(hz) || hz is < 20 or > 20000) return false;
        hz = Math.Round(hz, 2);
        if (Find(hz) >= 0) return false;
        int index = 0;
        while (index < _bands.Length && _bands[index].FrequencyHz < hz) index++;
        var next = new EqBand[_bands.Length + 1];
        Array.Copy(_bands, next, index);
        next[index] = new() { FrequencyHz = hz, GainDb = gain, Q = q };
        Array.Copy(_bands, index, next, index + 1, _bands.Length - index);
        _bands = next;
        _selected = index;
        Refresh(true);
        return true;
    }

    [RelayCommand(CanExecute = nameof(CanAdd))]
    private void AddPoint()
    {
        double left = 20, largest = 0, frequency = 0;
        for (int i = 0; i <= _bands.Length; i++)
        {
            double right = i == _bands.Length ? 20000 : _bands[i].FrequencyHz;
            if (right / left > largest)
            {
                largest = right / left;
                frequency = Math.Sqrt(left * right);
            }
            left = right;
        }
        InsertPoint(frequency);
    }

    [RelayCommand(CanExecute = nameof(CanRemove))]
    private void RemovePoint()
    {
        if (!CanRemove) return;
        var next = new EqBand[_bands.Length - 1];
        Array.Copy(_bands, next, _selected);
        Array.Copy(_bands, _selected + 1, next, _selected, next.Length - _selected);
        _bands = next;
        _selected = Math.Min(_selected, next.Length - 1);
        Refresh(true);
    }

    [RelayCommand(CanExecute = nameof(CanEdit))]
    private void ResetFlat()
    {
        if (!CanEdit) return;
        _bands = EqualizerHelper.CreateFlatPoints();
        _selected = 0;
        Refresh(true, rebuildNodes: true);
    }

    private string NodeLabel(int index) => $"{index + 1} · {_bands[index].FrequencyHz:0.##} Hz";

    private void Refresh(bool edited, bool rebuildNodes = false, int movedIndex = -1)
    {
        _updating = true;
        try
        {
            if (edited) AppSettings.EqualizerBands = _bands;
            // Changing gain or Q leaves the point picker and command availability intact.
            if (rebuildNodes || Nodes.Count != _bands.Length)
            {
                while (Nodes.Count > _bands.Length) Nodes.RemoveAt(Nodes.Count - 1);
                for (int i = 0; i < _bands.Length; i++)
                {
                    string label = NodeLabel(i);
                    if (i == Nodes.Count) Nodes.Add(label);
                    else if (Nodes[i] != label) Nodes[i] = label;
                }
                NotifyActions();
            }
            else if (movedIndex >= 0)
            {
                Nodes[movedIndex] = NodeLabel(movedIndex);
                if (_bands.Length == EqParameters.MaxPoints) NotifyActions();
            }
            OnPropertyChanged(nameof(Selected));
            OnPropertyChanged(nameof(Frequency));
            OnPropertyChanged(nameof(Gain));
            OnPropertyChanged(nameof(Quality));
            OnPropertyChanged(nameof(Bass));
            OnPropertyChanged(nameof(Midrange));
            OnPropertyChanged(nameof(Treble));
        }
        finally { _updating = false; }
        PreviewChanged?.Invoke();
        if (edited) Edited?.Invoke();
    }

    private void NotifyActions()
    {
        OnPropertyChanged(nameof(CanAdjustBass));
        OnPropertyChanged(nameof(CanAdjustMidrange));
        OnPropertyChanged(nameof(CanAdjustTreble));
        AddPointCommand.NotifyCanExecuteChanged();
        RemovePointCommand.NotifyCanExecuteChanged();
        ResetFlatCommand.NotifyCanExecuteChanged();
    }
}
