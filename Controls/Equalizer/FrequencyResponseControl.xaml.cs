using BassPlayerIpc.Shared;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using System;
using System.Linq;
using Windows.Foundation;
using WinUIMusicPlayer.Services;
using WinUIMusicPlayer.Utils;

namespace WinUIMusicPlayer.Controls.Equalizer;

/// <summary>Shared EQ + FIR preview. All DSP work is off the UI thread; stale work cannot redraw a newer edit.</summary>
public sealed partial class FrequencyResponseControl : UserControl
{
    public WinUIMusicPlayer.ViewModel.FrequencyResponseViewModel ViewModel { get; } = new();
    private WinUIMusicPlayer.ViewModel.FrequencyResponseViewModel.Preview? _preview => ViewModel.Current;
    private IDisposable? _session;
    private CurvePoint[] _points = [];
    private int _selected = -1;
    private uint? _dragPointer;
    private Point? _pressPosition;
    private int _rate = 48000;
    private double _axisLimit = 24;
    public string PlotName => ToolUtils.GetString("ResponsePlotName");
    public event Action<int>? PointSelected;
    public event Func<double, bool>? PointInserted;
    public event Action<int, double, double>? PointMoved;
    public FrequencyResponseControl()
    {
        InitializeComponent();
        Loaded += (_, _) =>
        {
            _session ??= App.Services.GetRequiredService<EditorSessions>().Attach(ViewModel.StopAsync);
            ViewModel.Load();
        };
        Unloaded += async (_, _) =>
        {
            var session = _session;
            _session = null;
            try { await ViewModel.StopAsync(); }
            finally { session?.Dispose(); }
        };
        ViewModel.Updated += () =>
        {
            if (_preview != null)
            {
                _rate = _preview.Rate;
                _axisLimit = Math.Max(24, Math.Ceiling(_preview.Combined.Concat(_preview.Fir).Append(_preview.Eq).SelectMany(x => x).Max(Math.Abs) / 12) * 12);
            }
            Draw();
        };
        ActualThemeChanged += (_, _) => Draw();
    }
    public void SetPoints(CurvePoint[] points, int selected)
    {
        if (_dragPointer != null && (_points.Length != points.Length || _selected != selected))
        {
            _dragPointer = null;
            Plot.ReleasePointerCaptures();
        }
        _points = points;
        _selected = selected;
        DrawEditor();
    }
    public void Refresh() => ViewModel.Refresh();

    private Brush Brush(string key) => key switch
    {
        "TextFillColorPrimaryBrush" => (Brush)Resources["ResponseInk"],
        "TextFillColorSecondaryBrush" => (Brush)Resources["ResponseSecondary"],
        "ControlStrongStrokeColorDefaultBrush" => (Brush)Resources["ResponseGrid"],
        "ControlFillColorDefaultBrush" => (Brush)Resources["ResponseNode"],
        // Reuse the theme-bound control brush; AccentTextFillColorPrimary is not a Color resource.
        _ => ShowCombined.Foreground
    };
    private double MaxFrequency => Math.Min(20000, _rate * 0.499);
    private double X(double hz) => 42 + Math.Log(hz / 20) / Math.Log(MaxFrequency / 20) * Math.Max(1, Plot.ActualWidth - 56);
    private double AxisLimit => _axisLimit;
    private double Y(double db) => 18 + (AxisLimit - Math.Clamp(db, -AxisLimit, AxisLimit)) / (AxisLimit * 2) * 180;
    private void Draw()
    {
        if (NodeLayer == null || Plot.ActualWidth < 100) return;
        ResponseLayer.Children.Clear();
        foreach (double db in new[] { -AxisLimit, -AxisLimit / 2, 0, AxisLimit / 2, AxisLimit })
        {
            ResponseLayer.Children.Add(new Line { X1 = 42, X2 = Plot.ActualWidth - 14, Y1 = Y(db), Y2 = Y(db),
                Stroke = Brush("ControlStrongStrokeColorDefaultBrush"), StrokeThickness = db == 0 ? 1 : 0.5 });
            Label(db.ToString("+0;-0;0"), 3, Y(db) - 8);
        }
        foreach (double hz in new[] { 20.0, 100, 1000, 10000, 20000 })
        {
            if (hz > MaxFrequency) continue;
            ResponseLayer.Children.Add(new Line { X1 = X(hz), X2 = X(hz), Y1 = 18, Y2 = 198,
                Stroke = Brush("ControlStrongStrokeColorDefaultBrush"), StrokeThickness = 0.5 });
            Label(hz >= 1000 ? hz / 1000 + "k" : hz.ToString(), X(hz) - 10, 205);
        }
        if (_preview != null)
        {
            int ch = Math.Max(0, ChannelPicker.SelectedIndex);
            if (ShowEq.IsChecked == true) Curve(_preview.Eq, "TextFillColorPrimaryBrush", 1.3, [5, 3]);
            if (ShowFir.IsChecked == true) Curve(_preview.Fir[ch], "TextFillColorSecondaryBrush", 1.5, [1, 3]);
            if (ShowCombined.IsChecked == true) Curve(_preview.Combined[ch], "SystemControlForegroundAccentBrush", 2.5, null);
        }
        DrawEditor();
    }

    // A drag changes the draft only. Keep the grid and last computed response until the next DSP preview.
    private void DrawEditor()
    {
        if (Plot.ActualWidth < 100) return;
        EditorLine.Points.Clear();
        if (_points.Length > 0)
        {
            for (int i = 0; i < 256; i++)
            {
                double hz = 20 * Math.Pow(MaxFrequency / 20, i / 255.0);
                EditorLine.Points.Add(new(X(hz), Y(CorrectionCurve.Evaluate(_points, hz))));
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
            Canvas.SetTop(node, Y(_points[i].GainDb) - 6);
        }
    }

    private void Curve(double[] values, string brush, double width, DoubleCollection? dash)
    {
        var line = new Polyline { Stroke = Brush(brush), StrokeThickness = width };
        if (dash != null) line.StrokeDashArray = dash;
        for (int i = 0; i < values.Length; i++) line.Points.Add(new(X(_preview!.Frequencies[i]), Y(values[i])));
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
        if (_points.Length == 0) return false;
        int nearest = -1;
        double distanceSquared = 12 * 12;
        for (int i = 0; i < _points.Length; i++)
        {
            if (_points[i].Frequency > MaxFrequency) break;
            double dx = position.X - X(_points[i].Frequency);
            double dy = position.Y - Y(_points[i].GainDb);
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
        return Math.Abs(position.Y - Y(CorrectionCurve.Evaluate(_points, hz))) <= 9
            && PointInserted?.Invoke(hz) == true;
    }

    private void PlotMoved(object sender, PointerRoutedEventArgs e)
    {
        if (_dragPointer != e.Pointer.PointerId || _selected < 0) return;
        var p = e.GetCurrentPoint(Plot).Position;
        if (_pressPosition is { } start && Math.Abs(p.X - start.X) < 2 && Math.Abs(p.Y - start.Y) < 2) return;
        _pressPosition = null;
        double db = Math.Clamp(AxisLimit - (p.Y - 18) / 180 * (AxisLimit * 2), -12, 12);
        PointMoved?.Invoke(_selected, FrequencyAt(p.X), db);
        e.Handled = true;
    }

    private void PlotReleased(object sender, PointerRoutedEventArgs e)
    {
        if (_dragPointer != e.Pointer.PointerId) return;
        _dragPointer = null;
        Plot.ReleasePointerCapture(e.Pointer);
    }

    private void PlotSizeChanged(object sender, SizeChangedEventArgs e) => Draw();
    private void ChannelChanged(object sender, SelectionChangedEventArgs e) => Draw();
    private void LayerChanged(object sender, RoutedEventArgs e) => Draw();
}
