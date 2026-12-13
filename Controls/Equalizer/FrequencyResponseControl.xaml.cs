using BassPlayerIpc.Shared;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using System;
using Windows.Foundation;
using WinUIMusicPlayer.Services;
using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.Utils;

namespace WinUIMusicPlayer.Controls.Equalizer;

/// <summary>Interactive EQ response or the shared asynchronous headphone and FIR preview.</summary>
public sealed partial class FrequencyResponseControl : UserControl
{
    public WinUIMusicPlayer.ViewModel.FrequencyResponseViewModel ViewModel { get; } = new();
    private WinUIMusicPlayer.ViewModel.FrequencyResponseViewModel.Preview? _preview => ViewModel.Current;
    private IDisposable? _session;
    private bool _previewActive = true;
    private CurvePoint[] _points = [];
    private PeakCoefficients[]? _peaks;
    private int _selected = -1;
    private uint? _dragPointer;
    private Point? _pressPosition;
    private int _rate = 48000;
    private double _axisLimit = 12;
    private HeadphoneCatalog.Comparison? _comparison;
    public string PlotName => ToolUtils.GetString("ResponsePlotName");
    public event Action<int>? PointSelected;
    public event Func<double, bool>? PointInserted;
    public event Action<int, double, double>? PointMoved;
    public FrequencyResponseControl()
    {
        InitializeComponent();
        Loaded += (_, _) => StartPreview();
        Unloaded += (_, _) => StopPreview();
        ViewModel.Updated += () =>
        {
            if (_peaks == null && _preview != null) _rate = _preview.Rate;
            ChannelPicker.Visibility = _preview?.IsWave == true ? Visibility.Visible : Visibility.Collapsed;
            Draw();
        };
        ActualThemeChanged += (_, _) => Draw();
    }

    // Collapsing the EQ tab keeps the editor loaded. Only the visible graph needs FFT work.
    internal void SetPreviewActive(bool active, HeadphoneCatalog.Comparison? comparison)
    {
        _previewActive = active;
        if (active)
        {
            SetComparison(comparison);
            if (IsLoaded) StartPreview();
        }
        else StopPreview();
    }

    private void StartPreview()
    {
        if (!_previewActive || _session != null) return;
        _session = App.Services.GetRequiredService<EditorSessions>().Attach(ViewModel.StopAsync);
        ViewModel.Load();
    }

    private async void StopPreview()
    {
        if (_session is not { } session) return;
        _session = null;
        try { await ViewModel.StopAsync(); }
        finally { session.Dispose(); }
    }

    internal void SetEqualizer(ReadOnlySpan<EqBand> bands, int selected, int rate)
    {
        if (_peaks == null)
        {
            CombinedLegend.Foreground = EqCombinedLine.Stroke;
            _peaks = [];
        }
        bool resize = _rate != rate;
        _rate = rate;
        if (_peaks.Length != bands.Length) _peaks = new PeakCoefficients[bands.Length];
        var points = _points.Length == bands.Length ? _points : new CurvePoint[bands.Length];
        for (int i = 0; i < bands.Length; i++)
        {
            var band = bands[i];
            points[i] = new(band.FrequencyHz, band.GainDb);
            _peaks[i] = band.ToPoint().Coefficients(rate);
        }
        SetPoints(points, selected);
        if (resize) Draw();
    }

    internal void SetComparison(HeadphoneCatalog.Comparison? comparison)
    {
        _comparison = comparison;
        Measured.Visibility = Target.Visibility = comparison == null ? Visibility.Collapsed : Visibility.Visible;
        Draw();
    }

    public void SetPoints(CurvePoint[] points, int selected)
    {
        if (_dragPointer != null && (_points.Length != points.Length || _selected != selected))
        {
            _dragPointer = null;
            Plot.ReleasePointerCaptures();
        }
        _points = points;
        ShowCombined.Visibility = Actual.Visibility = _points.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        _selected = selected;
        if (_dragPointer == null && UpdateRange()) Draw();
        else DrawEditor();
    }
    public void Refresh() => ViewModel.Refresh();

    private Brush Brush(string key) => key switch
    {
        "TextFillColorPrimaryBrush" => (Brush)Resources["ResponseInk"],
        "TextFillColorSecondaryBrush" => (Brush)Resources["ResponseSecondary"],
        "ControlStrongStrokeColorDefaultBrush" => (Brush)Resources["ResponseGrid"],
        "ControlFillColorDefaultBrush" => (Brush)Resources["ResponseNode"],
        _ => EditorLine.Stroke
    };
    private double MaxFrequency => Math.Min(20000, _rate * 0.499);
    private double X(double hz) => 42 + Math.Log(hz / 20) / Math.Log(MaxFrequency / 20) * Math.Max(1, Plot.ActualWidth - 56);
    private double AxisLimit => _axisLimit;
    private double Y(double db) => 18 + (AxisLimit - Math.Clamp(db, -AxisLimit, AxisLimit)) / (AxisLimit * 2) * 180;
    private double MeasuredDb(double hz) =>
        _comparison == null ? 0 : CorrectionCurve.Evaluate(_comparison.Measurement.Samples, hz);

    // Preset and measurement are read-only offsets. The inverse transform on drag edits
    // only the correction, so applying it again on playback cannot double either response.
    private double Baseline(double hz)
    {
        if (!ViewModel.ShowCombined) return 0;
        double level = MeasuredDb(hz);
        if (_preview == null) return level;
        double bin = Math.Clamp(Math.Log(hz / 20) / Math.Log(MaxFrequency / 20), 0, 1) * (_preview.Eq.Length - 1);
        int index = (int)bin;
        double a = _preview.Eq[index];
        double b = _preview.Eq[Math.Min(index + 1, _preview.Eq.Length - 1)];
        return level + a + (b - a) * (bin - index);
    }

    private double EqualizerDb(double hz, int exclude = -1)
    {
        double db = 0;
        for (int i = 0; i < _peaks!.Length; i++)
            if (i != exclude) db += _peaks[i].ResponseDb(hz, _rate);
        return db;
    }

    private double EditedDb(double hz) => _peaks != null
        ? EqualizerDb(hz) : Baseline(hz) + CorrectionCurve.Evaluate(_points, hz);

    private int Channel => Math.Max(0, ChannelPicker.SelectedIndex);
    private bool ShowOutput => _points.Length == 0 || ViewModel.ShowOutput;
    private bool ShowEqCombined => _peaks != null && ViewModel.ShowCombined && _preview?.Rate == _rate;

    private bool UpdateRange()
    {
        if (_dragPointer != null) return false;
        double max = 12;
        if (_comparison != null)
        {
            foreach (var point in _comparison.Measurement.Samples) max = Math.Max(max, Math.Abs(point.GainDb));
            foreach (var point in _comparison.Target.Samples) max = Math.Max(max, Math.Abs(point.GainDb));
        }
        foreach (var point in _points) max = Math.Max(max, Math.Abs(EditedDb(point.Frequency)));
        if (_preview != null && _preview.Rate == _rate)
        {
            int channel = Channel;
            bool combined = ShowEqCombined, output = ShowOutput;
            for (int i = 0; i < _preview.Frequencies.Length; i++)
            {
                double hz = _preview.Frequencies[i];
                double edited = _points.Length > 0 ? EditedDb(hz) : 0;
                max = Math.Max(max, Math.Abs(edited));
                double measurement = MeasuredDb(hz);
                if (combined) max = Math.Max(max, Math.Abs(measurement + _preview.BeforePreamp(channel, i, edited)));
                if (output) max = Math.Max(max, Math.Abs(measurement + _preview.Combined[channel][i]));
            }
        }
        double next = Math.Ceiling(max / 6) * 6;
        if (_axisLimit == next) return false;
        _axisLimit = next;
        return true;
    }

    private void Draw()
    {
        if (NodeLayer == null || Plot.ActualWidth < 100) return;
        UpdateRange();
        ResponseLayer.Children.Clear();
        foreach (double db in new[] { -AxisLimit, -AxisLimit / 2, 0, AxisLimit / 2, AxisLimit })
        {
            ResponseLayer.Children.Add(new Line { X1 = 42, X2 = Plot.ActualWidth - 14, Y1 = Y(db), Y2 = Y(db),
                Stroke = Brush("ControlStrongStrokeColorDefaultBrush"), StrokeThickness = db == 0 ? 1 : 0.5 });
            Label(db.ToString("+0;-0;0"), 3, Y(db) - 8);
        }
        foreach (double hz in new[] { 20.0, 100, 1000, 10000, 20000 })
        {
            if (hz > MaxFrequency || (hz == 10000 && Plot.ActualWidth < 380)) continue;
            ResponseLayer.Children.Add(new Line { X1 = X(hz), X2 = X(hz), Y1 = 18, Y2 = 198,
                Stroke = Brush("ControlStrongStrokeColorDefaultBrush"), StrokeThickness = 0.5 });
            Label(hz >= 1000 ? hz / 1000 + "k" : hz.ToString(), X(hz) - 10, 205);
        }
        if (_comparison != null)
        {
            if (Measured.IsChecked == true)
                Reference(_comparison.Measurement.Samples, "TextFillColorSecondaryBrush", [1, 2]);
            if (Target.IsChecked == true)
                Reference(_comparison.Target.Samples, "TextFillColorPrimaryBrush", [6, 3]);
        }
        if (_preview != null && _preview.Rate == _rate && ShowOutput)
        {
            var values = _preview.Combined[Channel];
            var line = new Polyline { Stroke = Brush("SystemControlForegroundAccentBrush"), StrokeThickness = 1.5 };
            if (_points.Length > 0) line.StrokeDashArray = [3, 2];
            for (int i = 0; i < values.Length; i++)
            {
                double hz = _preview.Frequencies[i];
                line.Points.Add(new(X(hz), Y(values[i] + MeasuredDb(hz))));
            }
            ResponseLayer.Children.Add(line);
        }
        DrawEditor();
    }

    // A drag changes the draft only. Keep the grid and last computed response until the next DSP preview.
    private void DrawEditor()
    {
        if (Plot.ActualWidth < 100) return;
        EditorLine.Points.Clear();
        EqCombinedLine.Points.Clear();
        if (_points.Length > 0)
        {
            var combined = ShowEqCombined ? _preview : null;
            int samples = combined?.Frequencies.Length ?? 256;
            int channel = Channel;
            int next = 0;
            for (int i = 0; i < samples; i++)
            {
                double hz = combined?.Frequencies[i] ?? 20 * Math.Pow(MaxFrequency / 20, i / 255.0);
                while (next < _points.Length && _points[next].Frequency <= hz)
                {
                    double anchor = _points[next++].Frequency;
                    EditorLine.Points.Add(new(X(anchor), Y(EditedDb(anchor))));
                }
                double x = X(hz);
                double edited = EditedDb(hz);
                EditorLine.Points.Add(new(x, Y(edited)));
                if (combined != null)
                    EqCombinedLine.Points.Add(new(x, Y(MeasuredDb(hz) + combined.BeforePreamp(channel, i, edited))));
            }
        }

        var nodes = NodeLayer.Children;
        while (nodes.Count > _points.Length) nodes.RemoveAt(nodes.Count - 1);
        for (int i = 0; i < _points.Length; i++)
        {
            if (i == nodes.Count)
                nodes.Add(new Ellipse { Width = 12, Height = 12, StrokeThickness = 1.5, Stroke = Brush("TextFillColorPrimaryBrush") });

            var node = (Ellipse)nodes[i];
            node.Visibility = _points[i].Frequency > MaxFrequency ? Visibility.Collapsed : Visibility.Visible;
            node.Fill = Brush(i == _selected ? "SystemControlForegroundAccentBrush" : "ControlFillColorDefaultBrush");
            Canvas.SetLeft(node, X(_points[i].Frequency) - 6);
            Canvas.SetTop(node, Y(EditedDb(_points[i].Frequency)) - 6);
        }
    }

    private void Reference(CurvePoint[] samples, string brush, DoubleCollection dash)
    {
        var line = new Polyline { Stroke = Brush(brush), StrokeThickness = 1.6, StrokeDashArray = dash };
        for (int i = 0; i < 256; i++)
        {
            double hz = 20 * Math.Pow(MaxFrequency / 20, i / 255.0);
            line.Points.Add(new(X(hz), Y(CorrectionCurve.Evaluate(samples, hz))));
        }
        ResponseLayer.Children.Add(line);
    }

    private void Label(string text, double x, double y)
    {
        var label = new TextBlock { Text = text, FontSize = 11, Foreground = Brush("TextFillColorSecondaryBrush") };
        Canvas.SetLeft(label, x); Canvas.SetTop(label, y); ResponseLayer.Children.Add(label);
    }
    private double FrequencyAt(double x) =>
        20 * Math.Pow(MaxFrequency / 20, Math.Clamp((x - 42) / Math.Max(1, Plot.ActualWidth - 56), 0, 1));

    private void PlotPressed(object sender, PointerRoutedEventArgs e)
    {
        var p = e.GetCurrentPoint(Plot);
        if (_dragPointer != null || !p.Properties.IsLeftButtonPressed || !SelectOrInsert(p.Position)) return;
        _pressPosition = p.Position;
        if (Plot.CapturePointer(e.Pointer)) _dragPointer = e.Pointer.PointerId;
        e.Handled = true;
    }

    private bool SelectOrInsert(Point position)
    {
        if (!IsEnabled || _points.Length == 0) return false;
        int nearest = -1;
        double distanceSquared = 12 * 12;
        for (int i = 0; i < _points.Length; i++)
        {
            if (_points[i].Frequency > MaxFrequency) break;
            double dx = position.X - X(_points[i].Frequency);
            double dy = position.Y - Y(EditedDb(_points[i].Frequency));
            double distance = dx * dx + dy * dy;
            if (distance < distanceSquared)
            {
                nearest = i;
                distanceSquared = distance;
            }
        }
        if (nearest >= 0)
        {
            PointSelected?.Invoke(nearest);
            return true;
        }
        if (position.X < 42 || position.X > Plot.ActualWidth - 14) return false;
        double hz = FrequencyAt(position.X);
        return Math.Abs(position.Y - Y(EditedDb(hz))) <= 9
            && PointInserted?.Invoke(hz) == true;
    }

    private void PlotMoved(object sender, PointerRoutedEventArgs e)
    {
        if (!IsEnabled || _dragPointer != e.Pointer.PointerId || _selected < 0) return;
        var p = e.GetCurrentPoint(Plot).Position;
        if (_pressPosition is { } start && Math.Abs(p.X - start.X) < 2 && Math.Abs(p.Y - start.Y) < 2) return;
        _pressPosition = null;
        double hz = FrequencyAt(p.X);
        double min = _selected == 0 ? 20 : _points[_selected - 1].Frequency + 0.05;
        double max = _selected + 1 == _points.Length ? 20000 : _points[_selected + 1].Frequency - 0.05;
        if (min > max) return;
        hz = Math.Clamp(hz, min, max);
        // A parametric point sits on the sum. At its new centre the selected peak
        // contributes precisely its own gain, so subtract the other peaks first.
        double baseline = _peaks == null ? Baseline(hz) : EqualizerDb(hz, _selected);
        double db = AxisLimit - (p.Y - 18) / 180 * (AxisLimit * 2) - baseline;
        PointMoved?.Invoke(_selected, hz, db);
        e.Handled = true;
    }

    private void PlotReleased(object sender, PointerRoutedEventArgs e)
    {
        if (_dragPointer != e.Pointer.PointerId) return;
        _dragPointer = null;
        Plot.ReleasePointerCapture(e.Pointer);
        if (UpdateRange()) Draw();
    }

    private void PlotSizeChanged(object sender, SizeChangedEventArgs e) => Draw();
    private void ChannelChanged(object sender, SelectionChangedEventArgs e) => Draw();
    private void LayerChanged(object sender, RoutedEventArgs e) => Draw();
}
