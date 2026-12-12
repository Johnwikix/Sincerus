using BassPlayerIpc.Shared;
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;

namespace WinUIMusicPlayer.ViewModel;

public sealed partial class ConvolutionCurveViewModel
{
    private static ReadOnlySpan<double> ToneFrequencies => [80, 1000, 8000];
    private readonly double[] _levels = new double[3];
    private CurvePoint[]? _toneOrigin;
    private bool _adjustingTone;
    private bool _hasRoom;
    public bool ToneNeedsRoom => !_hasRoom;

    public bool CanAdjustTone => _open && CanEdit && _hasRoom;
    public double Bass { get => _levels[0]; set => AdjustTone(0, value); }
    public double Midrange { get => _levels[1]; set => AdjustTone(1, value); }
    public double Treble { get => _levels[2]; set => AdjustTone(2, value); }
    public static string FormatPoint(double frequency, double gain) => $"{frequency:0.##} Hz   {FormatLevel(gain)}";
    public static string FormatLevel(double value) => $"{value:+0.0;-0.0;0.0} dB";

    // The sliders read the curve itself. No extra EQ state needs to travel with presets or bindings.
    private void SyncTone()
    {
        if (_adjustingTone) return;
        _toneOrigin = null;
        int count = _points.Count;
        for (int i = 0; i < ToneFrequencies.Length; i++)
        {
            double hz = ToneFrequencies[i];
            _levels[i] = CorrectionCurve.Evaluate(CollectionsMarshal.AsSpan(_points), hz);
            if (FindAnchor(_points, hz) < 0) count++;
        }
        _hasRoom = count <= CorrectionCurve.MaxPoints;
        OnPropertyChanged(nameof(CanAdjustTone));
        OnPropertyChanged(nameof(ToneNeedsRoom));
        NotifyLevels();
    }

    private void NotifyLevels()
    {
        OnPropertyChanged(nameof(Bass));
        OnPropertyChanged(nameof(Midrange));
        OnPropertyChanged(nameof(Treble));
    }

    private static int FindAnchor(List<CurvePoint> points, double hz)
    {
        for (int i = 0; i < points.Count; i++)
            if (Math.Abs(points[i].Frequency - hz) < 0.05) return i;
        return -1;
    }

    private void AdjustTone(int band, double value)
    {
        if (_syncing || _adjustingTone || !CanAdjustTone || !double.IsFinite(value)) return;
        value = Math.Clamp(value, -12, 12);
        if (Math.Abs(_levels[band] - value) < 0.00001) return;
        _levels[band] = value;
        _toneOrigin ??= Points;
        // Recompute from the unmodified points on every tick. Reversing a slider must undo
        // even a boost that temporarily hit the +/-12 dB point limit.
        Span<CurvePoint> offsets = stackalloc CurvePoint[3];
        bool unchanged = true;
        for (int i = 0; i < offsets.Length; i++)
        {
            double hz = ToneFrequencies[i];
            double delta = _levels[i] - CorrectionCurve.Evaluate(_toneOrigin, hz);
            offsets[i] = new(hz, delta);
            unchanged &= Math.Abs(delta) < 0.00001;
        }
        _points.Clear();
        _points.AddRange(_toneOrigin);
        if (!unchanged)
        {
            for (int i = 0; i < _points.Count; i++)
            {
                var point = _points[i];
                double db = point.GainDb + CorrectionCurve.Evaluate(offsets, point.Frequency);
                _points[i] = new(point.Frequency, Math.Clamp(db, -12, 12));
            }
            for (int i = 0; i < offsets.Length; i++)
            {
                double hz = offsets[i].Frequency;
                int index = FindAnchor(_points, hz);
                if (index >= 0) _points[index] = new(_points[index].Frequency, _levels[i]);
                else _points.Add(new(hz, _levels[i]));
            }
            _points.Sort(static (a, b) => a.Frequency.CompareTo(b.Frequency));
        }
        _adjustingTone = true;
        try
        {
            SyncNodes(Math.Max(0, FindAnchor(_points, ToneFrequencies[band])));
            NotifyLevels();
            Changed();
        }
        finally { _adjustingTone = false; }
    }
}
