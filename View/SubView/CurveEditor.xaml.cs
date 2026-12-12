using BassPlayerIpc.Shared;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using System;
using WinUIMusicPlayer.View.SubView.Settings;
using WinUIMusicPlayer.ViewModel;
using WinUIMusicPlayer.ViewModel.Controls;

namespace WinUIMusicPlayer.View.SubView;

public sealed partial class CurveEditor : UserControl
{
    public ConvolutionCurveViewModel ViewModel { get; }

    internal CurveEditor(ConvolutionCurveViewModel viewModel, DspSettingsViewModel bindings)
    {
        ViewModel = viewModel;
        InitializeComponent();
        DeviceBindingsHost.Content = new DspDeviceBindingsControl(bindings);
        ViewModel.PresetSaved += () => SaveFlyout.Hide();
        ViewModel.PresetDeleted += () => DeleteFlyout.Hide();
        ViewModel.ComparisonChanged += DrawComparison;
        SizeChanged += OnSizeChanged;
    }

    private void OnSizeChanged(object sender, SizeChangedEventArgs args)
    {
        bool narrow = args.NewSize.Width < 540;
        var orientation = narrow ? Orientation.Vertical : Orientation.Horizontal;
        PresetActions.Orientation = orientation;
        PointActions.Orientation = orientation;
        ArrangeFields(PointFields, narrow);
        ArrangeFields(ProfileFields, narrow);
    }

    private static void ArrangeFields(Grid grid, bool narrow)
    {
        int count = grid.Children.Count;
        int columns = narrow ? 1 : count;
        if (grid.ColumnDefinitions.Count == columns) return;
        grid.ColumnDefinitions.Clear();
        grid.RowDefinitions.Clear();
        for (int i = 0; i < columns; i++) grid.ColumnDefinitions.Add(new ColumnDefinition());
        for (int i = 0; i < (narrow ? count : 1); i++) grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        for (int i = 0; i < count; i++)
        {
            Grid.SetColumn((FrameworkElement)grid.Children[i], narrow ? 0 : i);
            Grid.SetRow((FrameworkElement)grid.Children[i], narrow ? i : 0);
        }
    }

    private void ComparisonPlot_SizeChanged(object sender, SizeChangedEventArgs args) => DrawComparison();

    private void DrawComparison()
    {
        var comparison = ViewModel.Comparison;
        ComparisonPanel.Visibility = comparison == null ? Visibility.Collapsed : Visibility.Visible;
        if (comparison == null || ComparisonPlot.ActualWidth < 100) return;

        var measured = comparison.Measurement.Samples;
        var target = comparison.Target.Samples;
        double limit = 12;
        for (int i = 0; i < measured.Length; i++)
            limit = Math.Max(limit, Math.Max(Math.Abs(measured[i].GainDb), Math.Abs(target[i].GainDb)));
        limit = Math.Ceiling(limit / 6) * 6;
        double width = ComparisonPlot.ActualWidth - 40;
        double X(double hz) => 32 + Math.Log10(hz / 20) / 3 * width;
        double Y(double db) => 64 - 56 * db / limit;
        UpperLimit.Text = $"+{limit}";
        LowerLimit.Text = $"−{limit}";
        ZeroLine.X1 = X(20);
        ZeroLine.X2 = X(20000);
        ZeroLine.Y1 = ZeroLine.Y2 = Y(0);
        Canvas.SetLeft(ReferenceLabel, X(1000) - 12);
        Canvas.SetLeft(EndLabel, X(20000) - 34);
        MeasuredLine.Points.Clear();
        TargetLine.Points.Clear();
        CorrectionLine.Points.Clear();
        for (int i = 0; i < measured.Length; i++)
        {
            double x = X(measured[i].Frequency);
            MeasuredLine.Points.Add(new(x, Y(measured[i].GainDb)));
            TargetLine.Points.Add(new(x, Y(target[i].GainDb)));
        }
        for (int i = 0; i <= 180; i++)
        {
            double hz = 20 * Math.Pow(1000, i / 180.0);
            CorrectionLine.Points.Add(new(X(hz), Y(CorrectionCurve.Evaluate(comparison.Correction, hz))));
        }
    }

    private async void Headphones_Expanding(Expander sender, ExpanderExpandingEventArgs args) =>
        await ViewModel.LoadHeadphonesAsync();

    private void HeadphoneSearch_GotFocus(object sender, RoutedEventArgs args) =>
        HeadphoneSearch.IsSuggestionListOpen = ViewModel.Suggestions.Length > 0;

    private void HeadphoneSearch_TextChanged(AutoSuggestBox sender, AutoSuggestBoxTextChangedEventArgs args)
    {
        if (args.Reason == AutoSuggestionBoxTextChangeReason.UserInput)
            ViewModel.SearchHeadphones(sender.Text);
    }

    private void HeadphoneSearch_SuggestionChosen(AutoSuggestBox sender, AutoSuggestBoxSuggestionChosenEventArgs args) =>
        ViewModel.SelectHeadphone((string)args.SelectedItem);

    private void HeadphoneSearch_QuerySubmitted(AutoSuggestBox sender, AutoSuggestBoxQuerySubmittedEventArgs args) =>
        ViewModel.SelectHeadphone(args.ChosenSuggestion as string ?? args.QueryText);
}
