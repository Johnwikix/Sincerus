using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using System;
using System.Collections.Generic;
using System.ComponentModel;
using WinUIMusicPlayer.Utils;
using System.Threading.Tasks;
using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.Services;
using WinUIMusicPlayer.View.SubView;
using WinUIMusicPlayer.ViewModel.Controls;

namespace WinUIMusicPlayer.Controls;

public sealed partial class PlaybackMoreButton : UserControl
{
    private readonly string _outputDeviceGroup = Guid.NewGuid().ToString("N");
    private readonly List<MenuFlyoutItemBase> _overflowMenuItems = new();
    private readonly SolidColorBrush _favouriteIconBrush = new(Colors.Red);
    private IDisposable? _session;
    private MenuFlyoutItem? _favouriteItem;
    private Music? _favouriteMusic;
    private bool _menuOpen;
    private bool _editingEqualizer;

    public DspSettingsViewModel ViewModel { get; } = App.Services.GetRequiredService<DspSettingsViewModel>();
    public FavoriteM3u8TransferViewModel FavoriteTransfer { get; } = App.Services.GetRequiredService<FavoriteM3u8TransferViewModel>();

    public PlaybackBarOverflow OverflowMask { get; set; }
    public Action<PlaybackBarOverflow, IList<MenuFlyoutItemBase>>? PopulateOverflowItems { get; set; }
    public Button AnchorButton => MoreButton;

    public PlaybackMoreButton()
    {
        InitializeComponent();

        // WinUI tracks radio groups per UI thread, including menus from other playback bars.
        AssignRadioGroup(UpsamplingOptions);
        AssignRadioGroup(PlaybackRateOptions);
    }

    internal void StopTrackingBindings() => Bindings.StopTracking();

    private static void AssignRadioGroup(MenuFlyoutSubItem submenu)
    {
        string group = Guid.NewGuid().ToString("N");
        foreach (RadioMenuFlyoutItem item in submenu.Items)
            item.GroupName = group;
    }

    public static Visibility DownloadVisibility(Music? music) =>
        BindUtils.BoolToVisibilityConverter(MusicDownloadService.IsCandidate(music));

    public static bool IsOptionSelected(int currentIndex, int itemIndex) => currentIndex == itemIndex;

    private async void OnMenuOpening(object sender, object args)
    {
        _menuOpen = true;
        UpdateOverflowMenuItems();
        _session ??= App.Services.GetRequiredService<EditorSessions>().Attach(ViewModel.StopAsync);
        ViewModel.QuickPresetOptionsChanged -= UpdateQuickPresets;
        ViewModel.QuickPresetOptionsChanged += UpdateQuickPresets;
        _ = ViewModel.OnViewLoadedAsync(trackCorrectionDevices: false);
        UpdateQuickPresets();
        await Task.WhenAll(RefreshOutputDeviceMenuAsync(), FavoriteTransfer.RefreshMenuAsync());
    }

    private void UpdateOverflowMenuItems()
    {
        StopTrackingFavourite();
        foreach (var existing in _overflowMenuItems)
            MoreMenuFlyout.Items.Remove(existing);
        _overflowMenuItems.Clear();

        if (OverflowMask == PlaybackBarOverflow.None) return;

        // Keep this item and its focus while playback changes under the open menu.
        if ((OverflowMask & PlaybackBarOverflow.Favourite) != 0)
        {
            _favouriteItem = new MenuFlyoutItem { Icon = new FontIcon { Foreground = _favouriteIconBrush } };
            _overflowMenuItems.Add(_favouriteItem);
            ViewModel.AppViewModel.PropertyChanged += OnPlaybackChanged;
            TrackFavourite();
        }

        PopulateOverflowItems?.Invoke(OverflowMask, _overflowMenuItems);
        if (_overflowMenuItems.Count == 0)
            return;

        _overflowMenuItems.Add(new MenuFlyoutSeparator());
        for (int i = 0; i < _overflowMenuItems.Count; i++)
            MoreMenuFlyout.Items.Insert(i, _overflowMenuItems[i]);
    }

    private void OnPlaybackChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName is nameof(ViewModel.AppViewModel.DisplayedPlaybackMusic)
            or nameof(ViewModel.AppViewModel.IsInitialized) or null or "")
            TrackFavourite();
    }

    private void TrackFavourite()
    {
        if (_favouriteItem is not { } item) return;
        if (_favouriteMusic is not null) _favouriteMusic.PropertyChanged -= OnFavouriteChanged;
        _favouriteMusic = ViewModel.AppViewModel.DisplayedPlaybackMusic;
        if (_favouriteMusic is not null) _favouriteMusic.PropertyChanged += OnFavouriteChanged;
        item.CommandParameter = _favouriteMusic;
        item.Command = _favouriteMusic?.UpdateFavouriteCommand;
        item.IsEnabled = _favouriteMusic is not null && item.Command?.CanExecute(_favouriteMusic) == true;
        UpdateFavouriteLabel();
    }

    private void OnFavouriteChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName is nameof(Music.IsFavorite) or null or "")
            UpdateFavouriteLabel();
    }

    private void UpdateFavouriteLabel()
    {
        if (_favouriteItem is not { } item) return;
        bool favourite = _favouriteMusic?.IsFavorite == true;
        item.Text = BindUtils.FavoriteActionName(_favouriteMusic, favourite);
        ((FontIcon)item.Icon).Glyph = BindUtils.FavouriteGlyphConverter(favourite);
    }

    private void StopTrackingFavourite()
    {
        if (_favouriteItem is not { } item) return;
        ViewModel.AppViewModel.PropertyChanged -= OnPlaybackChanged;
        if (_favouriteMusic is not null) _favouriteMusic.PropertyChanged -= OnFavouriteChanged;
        _favouriteMusic = null;
        _favouriteItem = null;
        item.Command = null;
        item.CommandParameter = null;
    }

    private async Task RefreshOutputDeviceMenuAsync()
    {
        var refresh = ViewModel.AppViewModel.RefreshOutputDevicesAsync();
        UpdateOutputDeviceMenu();
        if (refresh.IsCompletedSuccessfully) return;

        await refresh;
        if (_menuOpen) UpdateOutputDeviceMenu();
    }

    private void UpdateOutputDeviceMenu()
    {
        var app = ViewModel.AppViewModel;
        var devices = app.BassOutputDevices;
        var items = OutputDeviceOptions.Items;

        // Preserve the submenu's items and focus when enumeration returns the same options.
        bool devicesChanged = items.Count != devices.Count;
        for (int index = 0; !devicesChanged && index < devices.Count; index++)
            devicesChanged = !ReferenceEquals(items[index].Tag, devices[index]);

        if (devicesChanged)
        {
            items.Clear();
            foreach (var device in devices)
            {
                var item = new RadioMenuFlyoutItem
                {
                    GroupName = _outputDeviceGroup,
                    Text = device.Tag,
                    Tag = device,
                    IsEnabled = device.IsAvailable
                };
                item.Click += SelectOutputDevice_Click;
                items.Add(item);
            }
        }

        foreach (RadioMenuFlyoutItem item in items)
        {
            bool isSelected = ReferenceEquals(item.Tag, app.SelectedDevice);
            if (item.IsChecked != isSelected) item.IsChecked = isSelected;
        }
        OutputDeviceOptions.IsEnabled = items.Count > 0;
    }

    private void SelectOutputDevice_Click(object sender, RoutedEventArgs args)
    {
        if (sender is RadioMenuFlyoutItem { Tag: BassOutputDevice device })
            ViewModel.AppViewModel.SelectedDevice = device;
    }

    private void OnMenuClosed(object sender, object args)
    {
        _menuOpen = false;
        ViewModel.QuickPresetOptionsChanged -= UpdateQuickPresets;
        StopTrackingFavourite();
        // Keep the editor active until the menu item finishes dispatching its selection.
        DispatcherQueue.TryEnqueue(async () => await EndSessionIfIdleAsync());
    }

    private async void OnUnloaded(object sender, RoutedEventArgs args)
    {
        _menuOpen = false;
        ViewModel.QuickPresetOptionsChanged -= UpdateQuickPresets;
        StopTrackingFavourite();
        MoreButton.Flyout.Hide();
        await EndSessionIfIdleAsync();
    }

    private async Task EndSessionIfIdleAsync()
    {
        if (_menuOpen || _editingEqualizer || _session is not { } session) return;

        _session = null;
        try { await ViewModel.OnViewUnloadedAsync(); }
        finally { session.Dispose(); }
    }

    private async void ImportFavorites_Click(object sender, RoutedEventArgs args)
    {
        if (XamlRoot is { } root) await FavoriteTransfer.ImportAsync(new FavoriteM3u8Dialogs(root));
    }

    private async void ExportFavorites_Click(object sender, RoutedEventArgs args)
    {
        if (XamlRoot is { } root) await FavoriteTransfer.ExportAsync(new FavoriteM3u8Dialogs(root));
    }

    private void UpdateQuickPresets()
    {
        var items = QuickPresets.Items;
        if (items.Count != ViewModel.QuickPresetCount)
        {
            items.Clear();
            for (int i = 0; i < ViewModel.QuickPresetCount; i++)
            {
                var item = new RadioMenuFlyoutItem { Text = ViewModel.QuickPresetName(i) };
                item.Click += ApplyPreset_Click;
                items.Add(item);
            }
            AssignRadioGroup(QuickPresets);
        }
        int selected = ViewModel.QuickPresetIndex;
        for (int i = 0; i < items.Count; i++)
        {
            var item = (RadioMenuFlyoutItem)items[i];
            item.IsEnabled = ViewModel.CanApplyQuickPreset(i);
            if (item.IsChecked != (selected == i)) item.IsChecked = selected == i;
        }
    }

    private void ApplyPreset_Click(object sender, RoutedEventArgs args) =>
        ViewModel.QuickPresetIndex = QuickPresets.Items.IndexOf((MenuFlyoutItemBase)sender);

    private void SelectUpsampling_Click(object sender, RoutedEventArgs args) =>
        ViewModel.SelectUpsampling(UpsamplingOptions.Items.IndexOf((MenuFlyoutItemBase)sender));

    private void SelectPlaybackRate_Click(object sender, RoutedEventArgs args) =>
        ViewModel.SelectPlaybackRate(PlaybackRateOptions.Items.IndexOf((MenuFlyoutItemBase)sender));

    private async void OpenEqualizer_Click(object sender, RoutedEventArgs args)
    {
        if (_editingEqualizer || XamlRoot is null) return;

        _editingEqualizer = true;
        try
        {
            await EqualizerDialog.ShowEditorAsync(ViewModel, this);
        }
        finally
        {
            _editingEqualizer = false;
            await EndSessionIfIdleAsync();
        }
    }
}
