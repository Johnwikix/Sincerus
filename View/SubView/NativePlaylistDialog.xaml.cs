using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using System;
using System.Threading;
using System.Threading.Tasks;
using Windows.System;
using WinUIMusicPlayer.Helper;
using WinUIMusicPlayer.Services.SourcePlugins;
using WinUIMusicPlayer.Utils;
using WinUIMusicPlayer.ViewModel;

namespace WinUIMusicPlayer.View.SubView;

public sealed partial class NativePlaylistDialog : ContentDialog
{
    public NativePlaylistPickerViewModel ViewModel { get; }

    internal NativePlaylistDialog(INativePlaylistPicker picker, string provider, string title)
    {
        ViewModel = new(picker, title);
        InitializeComponent();
        Title = string.Format(ToolUtils.GetString("NativePlaylistTitle"), provider);
        AutomationProperties.SetName(PlaylistList, Title.ToString());
    }

    internal async Task PickAsync(XamlRoot root, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(token);
        void OnClosing(ContentDialog sender, ContentDialogClosingEventArgs args)
        {
            // A user can abandon a read. Once sent, a write must report its result.
            if (!ViewModel.CanClose && !token.IsCancellationRequested) args.Cancel = true;
            else lifetime.Cancel();
        }

        void ResizeBody(XamlRoot sender, XamlRootChangedEventArgs? args)
        {
            // Reserve window margins, dialog padding and the title. Only the list grows with the viewport.
            DialogBody.Width = Math.Clamp(sender.Size.Width - 82, 1, 400);
            DialogBody.Height = Math.Clamp(sender.Size.Height - 160, 220, 400);
        }

        ResizeBody(root, null);
        root.Changed += ResizeBody;
        ViewModel.Added += Hide;
        Closing += OnClosing;
        try
        {
            var dispatcher = DispatcherQueue;
            var operation = this.ShowThemedAsync(root);
            using var cancellation = token.Register(() => dispatcher.TryEnqueue(Hide));
            ViewModel.Start(lifetime.Token);
            await operation;
            token.ThrowIfCancellationRequested();
        }
        finally
        {
            Closing -= OnClosing;
            ViewModel.Added -= Hide;
            root.Changed -= ResizeBody;
            lifetime.Cancel();
            // The caller owns the picker and disposes it as soon as this returns.
            await ViewModel.DrainAsync();
        }
    }

    private void OnPickerKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key is VirtualKey.Escape or VirtualKey.GoBack)
        {
            e.Handled = true;
            if (ViewModel.CanClose) Hide();
        }
    }

    private void CancelButton_Click(object sender, RoutedEventArgs e) => Hide();
}
