using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using System;
using System.ComponentModel;
using System.Threading.Tasks;
using Windows.UI.ViewManagement;
using WinUIMusicPlayer.Helper;
using WinUIMusicPlayer.Utils;
using WinUIMusicPlayer.ViewModel;

namespace WinUIMusicPlayer.View;

public sealed partial class ListeningReportPage : Page, IBrowsePage
{
    private readonly AppViewModel _shell = App.Services.GetRequiredService<AppViewModel>();
    private readonly UISettings _motionSettings = new();
    private bool _previousBackEnabled;
    private bool _isWideTopRanks;
    private BrowseHost? _host;
    internal ListeningReportPreviewDialog? PreviewDialog { get; private set; }

    public ListeningReportViewModel ViewModel { get; } = App.Services.GetRequiredService<ListeningReportViewModel>();

    private string[] BreadcrumbItems { get; } = [ToolUtils.GetString("StatsTitle"), ToolUtils.GetString("ListeningReportTitle")];

    public ListeningReportPage()
    {
        InitializeComponent();
        ReportScroll.SizeChanged += OnReportScrollSizeChanged;
    }

    private void OnReportScrollSizeChanged(object sender, SizeChangedEventArgs e)
    {
        bool wide = _isWideTopRanks ? e.NewSize.Width >= 740 : e.NewSize.Width >= 760;
        if (wide == _isWideTopRanks)
            return;

        _isWideTopRanks = wide;
        if (wide)
        {
            Grid.SetColumnSpan(SongSection, 1);
            Grid.SetRow(ArtistSection, 0);
            Grid.SetColumn(ArtistSection, 1);
            Grid.SetColumnSpan(ArtistSection, 1);
        }
        else
        {
            Grid.SetColumnSpan(SongSection, 2);
            Grid.SetRow(ArtistSection, 1);
            Grid.SetColumn(ArtistSection, 0);
            Grid.SetColumnSpan(ArtistSection, 2);
        }
    }

    void IBrowsePage.Enter(BrowseHost host, bool returning)
    {
        _previousBackEnabled = _shell.IsBackBtnEnable;
        _host = host;
        Bindings.Initialize();
        ViewModel.PropertyChanged += ReportPropertyChanged;
        ViewModel.Activate();
        UpdateShellBack();
    }

    bool IBrowsePage.CanLeave => PreviewDialog is null;

    void IBrowsePage.Release() => Bindings.StopTracking();

    void IBrowsePage.Leave()
    {
        _host = null;
        Bindings.StopTracking();
        ViewModel.PropertyChanged -= ReportPropertyChanged;
        ViewModel.Deactivate();
        _shell.IsBackBtnEnable = _previousBackEnabled;
    }

    internal bool CanNavigateBack => _host?.CanGoBack == true;

    internal void NavigateBack()
    {
        if (PreviewDialog is { } dialog)
        {
            if (!ViewModel.IsSaving) dialog.Hide();
            return;
        }
        _host?.GoBack();
    }

    private void Breadcrumb_ItemClicked(BreadcrumbBar sender, BreadcrumbBarItemClickedEventArgs args)
    {
        if (args.Index == 0) NavigateBack();
    }

    private void UpdateShellBack() => _shell.IsBackBtnEnable = CanNavigateBack;

    private void ReportPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(ViewModel.IsLoading) || ViewModel.IsLoading || !IsLoaded || !_motionSettings.AnimationsEnabled)
            return;

        var result = ViewModel.Presentation is null ? ReportStatus : ReportCards;
        if (result.Visibility != Visibility.Visible) return;

        try
        {
            var visual = ElementCompositionPreview.GetElementVisual(result);
            using var fade = visual.Compositor.CreateScalarKeyFrameAnimation();
            fade.InsertKeyFrame(0, 0.82f);
            fade.InsertKeyFrame(1, 1);
            fade.Duration = TimeSpan.FromMilliseconds(160);
            visual.StartAnimation(nameof(visual.Opacity), fade);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            App.GetLogger<ListeningReportPage>().LogDebug(ex, "听歌报告内容淡入不可用");
        }
    }

    private async void Export_Click(object sender, RoutedEventArgs e) => await ShowPreviewAsync();

    internal async Task ShowPreviewAsync()
    {
        if (!IsLoaded || XamlRoot is not { } root || !ViewModel.CanPreview || PreviewDialog is not null) return;
        try
        {
            var dialog = new ListeningReportPreviewDialog(ViewModel) { RequestedTheme = ActualTheme };
            PreviewDialog = dialog;
            try
            {
                dialog.AttachRoot(root);
                ViewModel.BeginPreview(dialog.CaptureAsync);
                await dialog.ShowWithLayoutAsync();
            }
            finally
            {
                try { dialog.ReleasePreview(root); }
                finally { ViewModel.EndPreview(); }
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // The XamlRoot may already host a modal dialog when the queued click arrives.
            App.GetLogger<ListeningReportPage>().LogError(ex, "听歌报告预览对话框异常");
        }
        finally
        {
            PreviewDialog = null;
        }
    }
}
