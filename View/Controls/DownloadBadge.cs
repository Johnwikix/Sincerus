#nullable enable
using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.Services;
using WinUIMusicPlayer.Services.RemoteSources;
using WinUIMusicPlayer.Utils;
using WinUIMusicPlayer.ViewModel;

namespace WinUIMusicPlayer.View.Controls;

public sealed partial class DownloadBadge : UserControl
{
    public static readonly DependencyProperty MusicProperty = DependencyProperty.Register(
        nameof(Music), typeof(Music), typeof(DownloadBadge),
        new PropertyMetadata(null, static (o, _) => ((DownloadBadge)o).BindTrack()));

    public Music? Music { get => (Music?)GetValue(MusicProperty); set => SetValue(MusicProperty, value); }

    private WebDavLibraryService? _library;
    private WebDavSourcesViewModel? _sources;
    private PluginDownloadStore? _store;
    private Window? _window;
    private int _revision;

    public DownloadBadge()
    {
        Visibility = Visibility.Collapsed;
        VerticalAlignment = VerticalAlignment.Center;
        IsTabStop = false;
        Loaded += (_, _) => BindTrack();
        Unloaded += (_, _) => { if (!IsLoaded) Detach(); };
    }

    private void Detach()
    {
        _revision++;
        if (_library != null)
        {
            if (_sources != null) _sources.SourcesReloaded -= BindTrack;
            _sources = null;
            _library.DownloadSaved -= OnSaved;
            _library = null;
        }
        _store = null;
        SetDownloaded(false);
    }

    private void BindTrack()
    {
        Detach();
        if (!IsLoaded || Music is not { SourceId: > 0, IsLiveStream: false, IsCueTrack: false, IsCueContainer: false } music ||
            music.OnlineTrack?.RequiresMetadataResolution == true ||
            App.Services?.GetService<WebDavLibraryService>() is not { } library) return;
        _library = library;
        _sources = App.Services.GetService<WebDavSourcesViewModel>();
        if (_sources != null) _sources.SourcesReloaded += BindTrack;
        if (!MusicDownloadService.IsCandidate(music)) return;
        library.DownloadSaved += OnSaved;
        _ = RefreshAsync(library, music, _revision);
    }

    private void OnSaved(string resourceId)
    {
        if (_library != null && Music is { } music && (_store == null || _store.ResourceId == resourceId))
            _ = RefreshAsync(_library, music, ++_revision);
    }

    private void Activated(object sender, WindowActivatedEventArgs args)
    {
        if (args.WindowActivationState != WindowActivationState.Deactivated && _library != null && Music is { } music)
            _ = RefreshAsync(_library, music, ++_revision);
    }

    private async Task RefreshAsync(WebDavLibraryService library, Music music, int revision)
    {
        try
        {
            var token = library.StoppingToken;
            // Repeater recycling can rebind the control before either asynchronous check completes.
            var store = _store ?? await library.FindDownloadAsync(music, token);
            if (revision != _revision || store == null) return;
            _store = store;
            bool exists = await Task.Run(() =>
            {
                using var file = store.TryOpen();
                return file != null;
            }, token);
            if (revision != _revision || token.IsCancellationRequested) return;
            if (exists && Visibility != Visibility.Visible && store.Origin != null)
                App.Services?.GetService<DownloadLinkService>()?.Observe(store);
            SetDownloaded(exists);
        }
        catch (Exception ex)
        {
            if (revision != _revision) return;
            SetDownloaded(false);
            if (ex is not OperationCanceledException)
                System.Diagnostics.Trace.TraceWarning("Download status unavailable ({0}).", ex.GetType().Name);
        }
    }

    private void SetDownloaded(bool downloaded)
    {
        if (!downloaded)
        {
            if (_window != null) _window.Activated -= Activated;
            _window = null;
            Visibility = Visibility.Collapsed;
            return;
        }
        if (Content == null)
        {
            string label = ToolUtils.GetString("MusicDownloaded");
            AutomationProperties.SetName(this, label);
            ToolTipService.SetToolTip(this, label);
            Content = new FontIcon { Glyph = "\uE930", FontSize = 14, IsTextScaleFactorEnabled = false };
        }
        if (_window == null && App.MainWindow is { } window)
        {
            _window = window;
            window.Activated += Activated;
        }
        Visibility = Visibility.Visible;
    }
}
