using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using System.Windows.Input;
using WinUIMusicPlayer.Behaviors;
using WinUIMusicPlayer.Extensions;
using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.Services;
using WinUIMusicPlayer.Utils;

namespace WinUIMusicPlayer.View.Controls;

public sealed partial class MusicGroupGridCardControl : UserControl, IListTextLayoutOwner
{
    public static readonly DependencyProperty MusicProperty = DependencyProperty.Register(
        nameof(Music), typeof(Music), typeof(MusicGroupGridCardControl),
        new PropertyMetadata(null, static (sender, _) => ((MusicGroupGridCardControl)sender).CloseMenu()));

    public static readonly DependencyProperty IsArtistProperty = DependencyProperty.Register(
        nameof(IsArtist), typeof(bool), typeof(MusicGroupGridCardControl), new PropertyMetadata(false));

    public static readonly DependencyProperty PlayCommandProperty = DependencyProperty.Register(
        nameof(PlayCommand), typeof(ICommand), typeof(MusicGroupGridCardControl), new PropertyMetadata(null));

    private CoverGridMotion? _motion;
    private bool _actionsActive;
    private bool _menuOpen;
    private MusicGroupGridCardActions? _menuTracker;

    public Music? Music
    {
        get => (Music?)GetValue(MusicProperty);
        set => SetValue(MusicProperty, value);
    }

    public bool IsArtist
    {
        get => (bool)GetValue(IsArtistProperty);
        set => SetValue(IsArtistProperty, value);
    }

    public ICommand? PlayCommand
    {
        get => (ICommand?)GetValue(PlayCommandProperty);
        set => SetValue(PlayCommandProperty, value);
    }

    public MusicGroupGridCardControl()
    {
        InitializeComponent();
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
    }

    // 旧 Unloaded 可能晚于重挂时的 Loading，Loaded 再确认一次绑定已启动。
    private void OnLoaded(object sender, RoutedEventArgs args) => Bindings.Initialize();

    private void OnUnloaded(object sender, RoutedEventArgs args)
    {
        if (IsLoaded) DispatcherQueue.TryEnqueue(DetachIfUnloaded);
        else DetachIfUnloaded();
    }

    private void DetachIfUnloaded()
    {
        if (IsLoaded) return;
        Bindings.StopTracking();
        ResetActions();
    }

    void IListTextLayoutOwner.ReleaseTextLayout()
    {
        ListTextLayout.Clear(TitleText);
        ListTextLayout.Clear(ArtistText);
        ListTextLayout.Clear(SongCountText);
    }

    private CornerRadius GetCoverCornerRadius(bool isArtist) => new(isArtist ? 79 : 10);
    private double GetCardHeight(bool isArtist) => isArtist ? 200 : 210;
    private string GetCoverGlyph(bool isArtist) => isArtist ? "\uE77B" : "\uE93C";
    private Music? GetCoverSource(Music? group, Music? artistSource) => artistSource ?? group;
    private string? GetArtistName(string? name, bool isArtist) => isArtist ? name : null;
    private string? GetTitle(string? album, string? artist, bool isArtist) => isArtist ? artist : album;
    private string GetAlbumSongCountText(string? album, bool isArtist) =>
        isArtist || string.IsNullOrEmpty(album)
            ? string.Empty
            : string.Format(ToolUtils.GetString("AlbumCardSongCount"), BindUtils.AlbumSongsConverter(album));

    internal void SetActionsActive(bool active, CoverGridMotion motion)
    {
        if (active) _motion = motion;
        _actionsActive = active;
        UpdateActions();
    }

    internal void ResetActions()
    {
        _actionsActive = false;
        CloseMenu();
        // Flyout.Closed 可能晚于容器复用。现在就解除菜单对操作层的保持。
        ClearMenuState();
        UpdateActions(animate: false);
        _motion?.ResetCard(this);
        _motion = null;
    }

    internal void CloseMenu()
    {
        if (_menuOpen) MoreBtn.Flyout.Hide();
    }

    private void OnMenuOpening(object sender, object args)
    {
        if (sender is not MenuFlyout flyout || Music is not { } group) return;

        // 菜单项捕获这次打开对应的卡片，网格回收后也不会切换目标。
        MenuFlyoutExtensions.RebuildItems(flyout, MusicGroupCommands.CreateMenu(group, IsArtist));
        _menuOpen = true;
        _menuTracker = MusicGroupGridCardActions.TrackOpenMenu(this);
        UpdateActions();
    }

    private void OnMenuClosed(object sender, object args)
    {
        if (sender is MenuFlyout flyout) flyout.Items.Clear();
        ClearMenuState();
        UpdateActions();
    }

    private void ClearMenuState()
    {
        _menuOpen = false;
        _menuTracker?.ClearOpenMenu(this);
        _menuTracker = null;
    }

    private void UpdateActions(bool animate = true)
    {
        bool show = _actionsActive || _menuOpen;
        // Inactive and recycled cards must not create a flyout just to hide it.
        var overlay = ActionOverlay;
        if (overlay is null)
        {
            if (!show) return;
            overlay = (Grid)FindName(nameof(ActionOverlay));
        }
        if (overlay.IsHitTestVisible == show) return;

        overlay.IsHitTestVisible = show;
        if (_motion is { } motion)
            motion.SetActions(this, overlay, DeviceBadge, show, animate);
        else
        {
            overlay.Opacity = show ? 1 : 0;
            DeviceBadge.Opacity = show ? 0 : 1;
        }
        SetButtonActive(PlayBtn, show);
        SetButtonActive(MoreBtn, show);
    }

    private static void SetButtonActive(Button button, bool active)
    {
        button.IsTabStop = active;
        AutomationProperties.SetAccessibilityView(button, active ? AccessibilityView.Control : AccessibilityView.Raw);
    }
}
