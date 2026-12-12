using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using System;
using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.ViewModel;

namespace WinUIMusicPlayer.Controls.Equalizer;

public sealed partial class EqualizerControl : UserControl
{
    public EqualizerPointViewModel ViewModel { get; } = new();
    private int _rate = 48000;

    public EqualizerControl()
    {
        InitializeComponent();
        RefreshPoints();
        ViewModel.PreviewChanged += RefreshPoints;
        Response.PointSelected += index => ViewModel.Selected = index;
        Response.PointInserted += ViewModel.InsertPoint;
        Response.PointMoved += ViewModel.MovePoint;
        IsEnabledChanged += (_, _) => ViewModel.CanEdit = IsEnabled;
        SizeChanged += OnSizeChanged;
    }

    internal void SetBands(EqBand[] bands)
    {
        ViewModel.SetBands(bands);
        ViewModel.CanEdit = IsEnabled;
    }

    internal void SetPreviewActive(bool active, HeadphoneCatalog.Comparison? comparison) =>
        Response.SetPreviewActive(active, comparison);

    internal void RefreshPreview() => Response.Refresh();

    internal void SetRate(int rate)
    {
        rate = rate is >= 8000 and <= 768000 ? rate : 48000;
        if (rate == _rate) return;
        _rate = rate;
        RefreshPoints();
    }

    private void RefreshPoints() => Response.SetEqualizer(ViewModel.Bands, ViewModel.Selected, _rate);

    private void OnSizeChanged(object sender, SizeChangedEventArgs args)
    {
        ArrangeFields(ToneFields, args.NewSize.Width < 600 ? 1 : 3);
        ArrangeFields(PointFields, args.NewSize.Width < 340 ? 1 : args.NewSize.Width < 640 ? 2 : 4);
        PointActions.Orientation = args.NewSize.Width < 520 ? Orientation.Vertical : Orientation.Horizontal;
    }

    private static void ArrangeFields(Grid grid, int columns)
    {
        if (grid.ColumnDefinitions.Count == columns) return;
        grid.ColumnDefinitions.Clear();
        grid.RowDefinitions.Clear();
        for (int i = 0; i < columns; i++) grid.ColumnDefinitions.Add(new ColumnDefinition());
        for (int i = 0; i < grid.Children.Count; i++)
        {
            if (i % columns == 0) grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            var child = (FrameworkElement)grid.Children[i];
            Grid.SetColumn(child, i % columns);
            Grid.SetRow(child, i / columns);
        }
    }
}
