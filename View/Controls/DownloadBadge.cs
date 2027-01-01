#nullable enable
using System;
using System.ComponentModel;
using System.IO;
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
    private Music? _observed;
    private bool _hasReceipt;
    private int _revision;
    private int _checkingReceipt = -1;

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
        if (_observed != null) _observed.PropertyChanged -= OnTrackChanged;
        _observed = null;
        _hasReceipt = false;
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
        if (MusicDownloadService.IsCandidate(music)) library.DownloadSaved += OnSaved;
        else if (!music.IsEphemeralOnline) return;
        if (music.IsEphemeralOnline)
        {
            _observed = music;
            music.PropertyChanged += OnTrackChanged;
        }
        _ = RefreshAsync(library, music, _revision);
    }

    private void OnTrackChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName != nameof(Music.IsFavoriteUnknown) || _library == null ||
            sender is not Music music || music != _observed || _hasReceipt || _checkingReceipt == _revision) return;
        if (music.IsFavoriteUnknown)
        {
            ++_revision;
            SetDownloaded(false);
        }
        else _ = RefreshAsync(_library, music, ++_revision);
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
            _checkingReceipt = revision;
            var store = _store;
            if (store == null && MusicDownloadService.IsCandidate(music))
                store = await library.FindDownloadAsync(music, token);
            if (revision != _revision || token.IsCancellationRequested) return;
            _store = store;
            bool exists = store != null && await Task.Run(() =>
            {
                using var file = store.TryOpen();
                return file != null;
            }, token);
            if (revision != _revision || token.IsCancellationRequested) return;
            if (exists && !_hasReceipt && store?.Origin != null)
                App.Services?.GetService<DownloadLinkService>()?.Observe(store);
            _hasReceipt = exists;
            _checkingReceipt = -1;
            if (exists || !music.IsEphemeralOnline || App.Services?.GetService<ILocalRecordingResolver>() is not { } resolver)
            {
                SetDownloaded(exists);
                return;
            }

            var versions = await resolver.FindAsync(music, forPlayback: false, token);
            if (revision != _revision || token.IsCancellationRequested) return;
            if (versions != null)
            {
                foreach (var local in versions)
                {
                    string path = local.Path;
                    bool available = await Task.Run(() => File.Exists(path), token);
                    if (revision != _revision || token.IsCancellationRequested) return;
                    if (!available || !local.IsPlayable || local.Path != path) continue;
                    SetDownloaded(true, local);
                    return;
                }
            }
            SetDownloaded(false);
        }
        catch (Exception ex)
        {
            if (revision != _revision) return;
            _checkingReceipt = -1;
            _hasReceipt = false;
            SetDownloaded(false);
            if (ex is not OperationCanceledException)
                System.Diagnostics.Trace.TraceWarning("Download status unavailable ({0}).", ex.GetType().Name);
        }
    }

    private void SetDownloaded(bool downloaded, Music? local = null)
    {
        if (!downloaded)
        {
            if (_window != null) _window.Activated -= Activated;
            _window = null;
            Visibility = Visibility.Collapsed;
            return;
        }
        string label = ToolUtils.GetString("MusicDownloaded");
        if (local != null)
        {
            var version = new MusicVersionItem(local);
            label = $"{label} · {ToolUtils.GetString("MusicLocalLibraryCopy")}\n{version.Title} · {version.TechnicalInfo}";
        }
        AutomationProperties.SetName(this, label);
        ToolTipService.SetToolTip(this, label);
        if (Content == null)
        {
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
