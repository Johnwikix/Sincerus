#nullable enable
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.Windows.Storage.Pickers;
using System;
using System.Threading;
using System.Threading.Tasks;
using WinUIMusicPlayer.Helper;
using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.Services;
using WinUIMusicPlayer.Utils;
using WinUIMusicPlayer.ViewModel;

namespace WinUIMusicPlayer.View.SubView;

public sealed partial class MusicDownloadDialog : ContentDialog
{
    public MusicDownloadViewModel ViewModel { get; }

    internal MusicDownloadDialog(MusicDownloadBackend backend, Music music)
    {
        ViewModel = new(backend, music);
        InitializeComponent();
    }

    internal async Task RunAsync(XamlRoot root, CancellationToken token)
    {
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(token);
        void OnClosing(ContentDialog sender, ContentDialogClosingEventArgs args) => lifetime.Cancel();

        Closing += OnClosing;
        try
        {
            var dispatcher = DispatcherQueue;
            var operation = this.ShowThemedAsync(root);
            using var registration = token.Register(() => dispatcher.TryEnqueue(Hide));
            ViewModel.Start(lifetime.Token);
            await operation;
        }
        finally
        {
            Closing -= OnClosing;
            lifetime.Cancel();
            await ViewModel.Pending;
        }
    }

    private void Confirm_Click(ContentDialog sender, ContentDialogButtonClickEventArgs args)
    {
        args.Cancel = true;
        ViewModel.Confirm();
    }

    private void PickFolder_Click(object sender, RoutedEventArgs args) => ViewModel.PickFolder(PickFolderAsync);

    private async Task<string?> PickFolderAsync(CancellationToken token)
    {
        var picker = new FolderPicker(XamlRoot.ContentIslandEnvironment.AppWindowId)
        {
            Title = ToolUtils.GetString("DownloadChooseFolder")
        };
        return (await picker.PickSingleFolderAsync().AsTask(token))?.Path;
    }
}
