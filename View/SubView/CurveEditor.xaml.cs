using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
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
        ViewModel.PreviewChanged += RefreshPoints;
        ViewModel.ComparisonChanged += RefreshComparison;
        Response.PointSelected += index => ViewModel.SelectedNode = index;
        Response.PointInserted += ViewModel.InsertPoint;
        Response.PointMoved += ViewModel.MovePoint;
        ViewModel.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName != nameof(ViewModel.CanEdit)) return;
            RefreshPoints();
            RefreshComparison();
        };
        Loaded += async (_, _) => await ViewModel.LoadHeadphonesAsync();
        SizeChanged += OnSizeChanged;
    }

    private void OnSizeChanged(object sender, SizeChangedEventArgs args)
    {
        bool narrow = args.NewSize.Width < 540;
        var orientation = narrow ? Orientation.Vertical : Orientation.Horizontal;
        PresetActions.Orientation = orientation;
        PointActions.Orientation = orientation;
        PointSummary.Orientation = orientation;
        PointSummary.Spacing = narrow ? 0 : 12;
        ArrangeFields(PointFields, narrow);
        ArrangeFields(ProfileFields, narrow, autoLast: true);
        ArrangeFields(ToneFields, args.NewSize.Width < 600);
    }

    private static void ArrangeFields(Grid grid, bool narrow, bool autoLast = false)
    {
        int count = grid.Children.Count;
        int columns = narrow ? 1 : count;
        if (grid.ColumnDefinitions.Count == columns) return;
        grid.ColumnDefinitions.Clear();
        grid.RowDefinitions.Clear();
        for (int i = 0; i < columns; i++) grid.ColumnDefinitions.Add(new ColumnDefinition());
        if (autoLast && !narrow) grid.ColumnDefinitions[columns - 1].Width = GridLength.Auto;
        for (int i = 0; i < (narrow ? count : 1); i++) grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        for (int i = 0; i < count; i++)
        {
            Grid.SetColumn((FrameworkElement)grid.Children[i], narrow ? 0 : i);
            Grid.SetRow((FrameworkElement)grid.Children[i], narrow ? i : 0);
        }
    }

    internal void RefreshResponse() => Response.Refresh();

    private void RefreshComparison() => Response.SetComparison(ViewModel.CanEdit ? ViewModel.Comparison : null);

    private void RefreshPoints() =>
        Response.SetPoints(ViewModel.CanEdit ? ViewModel.Points : [], ViewModel.SelectedNode);

    private async void HeadphoneSearch_GotFocus(object sender, RoutedEventArgs args)
    {
        await ViewModel.LoadHeadphonesAsync();
        if (HeadphoneSearch.FocusState != FocusState.Unfocused)
            HeadphoneSearch.IsSuggestionListOpen = ViewModel.Suggestions.Length > 0;
    }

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
