using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using System;
using WinUIMusicPlayer.ViewModel;

namespace WinUIMusicPlayer.View.SubView;

public sealed partial class LlmSettingsDialog : ContentDialog
{
    private const double MaxDialogWidth = 540;
    private const double DialogSides = 32;
    private const double DialogContentPadding = 50;
    private const double MaxScrollHeight = 480;
    private const double DialogVerticalChrome = 220;

    public LlmSettingsViewModel ViewModel { get; }
    private XamlRoot? _boundRoot;
    private bool _closed;

    public LlmSettingsDialog(LlmSettingsViewModel viewModel)
    {
        ViewModel = viewModel;
        InitializeComponent();
        Resources["ContentDialogMinWidth"] = 0d;
        Resources["ContentDialogMaxWidth"] = MaxDialogWidth;
        Loaded += OnLoaded;
        Opened += OnOpened;
        Closed += OnClosed;
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        UpdateResponsiveBounds();
        await ViewModel.LoadAsync();
    }

    private void OnOpened(ContentDialog sender, ContentDialogOpenedEventArgs args)
    {
        if (XamlRoot is not { } root) return;
        if (!ReferenceEquals(_boundRoot, root))
        {
            if (_boundRoot is not null) _boundRoot.Changed -= OnXamlRootChanged;
            _boundRoot = root;
            _boundRoot.Changed += OnXamlRootChanged;
        }
        UpdateResponsiveBounds();
    }

    private void OnClosed(ContentDialog sender, ContentDialogClosedEventArgs args)
    {
        _closed = true;
        Loaded -= OnLoaded;
        Opened -= OnOpened;
        Closed -= OnClosed;
        if (_boundRoot is not null)
        {
            _boundRoot.Changed -= OnXamlRootChanged;
            _boundRoot = null;
        }
        ViewModel.Dispose();
    }

    private void OnXamlRootChanged(XamlRoot sender, XamlRootChangedEventArgs args) => UpdateResponsiveBounds();

    internal void UpdateResponsiveBounds(XamlRoot? root = null)
    {
        root ??= XamlRoot;
        if (root is null) return;
        double width = Math.Clamp(root.Size.Width - DialogSides, 1, MaxDialogWidth);
        DialogBody.Width = Math.Max(0, width - DialogContentPadding);
        DialogScrollViewer.MaxHeight = Math.Clamp(root.Size.Height - DialogVerticalChrome, 160, MaxScrollHeight);
    }

    private async void Save_Click(ContentDialog sender, ContentDialogButtonClickEventArgs args)
    {
        var deferral = args.GetDeferral();
        try
        {
            if (_closed) return;
            bool ok = await ViewModel.SaveChangesAsync();
            if (!ok) args.Cancel = true;
        }
        finally
        {
            deferral.Complete();
        }
    }

    private void TargetLanguagePreset_Click(object sender, RoutedEventArgs e)
    {
        if (sender is MenuFlyoutItem { Tag: string language })
            ViewModel.ApplyTargetLanguagePreset(language);
    }
}
