using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using System;
using System.Threading;
using System.Threading.Tasks;
using Windows.Graphics.Imaging;
using WinUIMusicPlayer.Services;
using WinUIMusicPlayer.Utils;
using WinUIMusicPlayer.ViewModel;

namespace WinUIMusicPlayer.View;

public sealed partial class ListeningReportPreviewDialog : ContentDialog
{
    private bool _closing;

    public ListeningReportViewModel ViewModel { get; }
    public string ImageDimensions { get; } = $"{ListeningReportImages.Width} × {ListeningReportImages.Height}";

    internal ListeningReportPreviewDialog(ListeningReportViewModel viewModel)
    {
        ViewModel = viewModel;
        InitializeComponent();
        CloseButtonText = ToolUtils.GetString("DialogClose");
    }

    internal void AttachRoot(XamlRoot root)
    {
        XamlRoot = root;
        root.Changed += Root_Changed;
        SizePreview(root);
    }

    private void Root_Changed(XamlRoot sender, XamlRootChangedEventArgs args) => SizePreview(sender);

    private void SizePreview(XamlRoot root)
    {
        // Keep the controls independent of the Viewbox shrinking with the available height.
        double width = Math.Clamp(root.Size.Width - 96, 1, 540);
        PreviewContent.Width = width;
        bool narrow = width < 500;
        if (narrow == (Grid.GetRow(ExportModePicker) == 1)) return;
        Grid.SetColumnSpan(ShaderPicker, narrow ? 2 : 1);
        Grid.SetRow(ExportModePicker, narrow ? 1 : 0);
        Grid.SetColumn(ExportModePicker, narrow ? 0 : 1);
        Grid.SetColumnSpan(ExportModePicker, narrow ? 3 : 1);
        ExportModePicker.Margin = narrow ? new Thickness(0, 8, 0, 0) : default;
    }

    private void Save_Click(ContentDialog sender, ContentDialogButtonClickEventArgs args)
    {
        args.Cancel = true;
        RequestSave();
    }

    internal void RequestSave()
    {
        // Execute alone can replace the running command's cancellation token and ExecutionTask.
        if (!_closing && IsLoaded && ViewModel.SaveCommand.CanExecute(null))
            ViewModel.SaveCommand.Execute(null);
    }

    private void Dialog_Closing(ContentDialog sender, ContentDialogClosingEventArgs args)
    {
        args.Cancel = ViewModel.IsSaving;
        _closing = !args.Cancel;
    }

    internal void ReleasePreview(XamlRoot root)
    {
        _closing = true;
        root.Changed -= Root_Changed;
        Bindings.StopTracking();
        ShaderPicker.ItemsSource = null;
        PosterPreview.Content = null;
    }

    internal async Task<SoftwareBitmap> CaptureAsync(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (VisualTreeHelper.GetChildrenCount(PosterPreview) == 0 ||
            VisualTreeHelper.GetChild(PosterPreview, 0) is not Grid { ActualWidth: > 0, ActualHeight: > 0 } poster)
            throw new InvalidOperationException("Report poster must be measured before export.");

        var scene = ListeningReportPoster.Read(poster);
        var images = ViewModel.CopyPosterImages();
        using var cover = images.Cover;
        using var background = images.Background;
        return await Task.Run(() => scene.RenderAsync(cover, background, token), token);
    }
}
