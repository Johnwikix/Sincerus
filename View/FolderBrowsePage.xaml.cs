using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using System;
using System.ComponentModel;
using System.Threading.Tasks;
using System.Windows.Input;
using Windows.System;
using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.Behaviors;
using WinUIMusicPlayer.View.Controls;
using WinUIMusicPlayer.ViewModel;

namespace WinUIMusicPlayer.View;

/// <summary>目录浏览视图；页面管理激活生命周期，目录状态与交互命令由会话 ViewModel 所有。</summary>
public sealed partial class FolderBrowsePage : Page, IBrowsePage
{
    private const double MinFolderPaneWidth = 170d;
    private const double MinSongsPaneWidth = 280d;
    private const double SplitterPaneWidth = 12d;

    private bool _isCurrent;
    private bool _ownsActivation;
    private bool _resetScrollOnEntry;
    private bool _isSinglePane;
    private bool _showingSongsInSinglePane;
    private bool _syncingColumnWidths;
    private FolderTreeMotion? _treeMotion;
    public FolderViewModel ViewModel { get; }
    public FolderBrowsePage()
    {
        ViewModel = App.Services.GetRequiredService<FolderViewModel>();
        // Observe the collection before the generated bindings hand it to ListView.
        var motion = new FolderTreeMotion(ViewModel.VisibleNodes);
        try
        {
            InitializeComponent();
            ApplySplitColumnWidths(BrowserColumns.ActualWidth);
            BrowserColumns.SizeChanged += OnBrowserColumnsSizeChanged;
            motion.Attach(FolderTree, FolderMotionOverlay);
            Loaded += Page_Loaded;
            Unloaded += Page_Unloaded;
            _treeMotion = motion;
        }
        catch
        {
            motion.Dispose();
            throw;
        }
    }
    public bool HasText(string text) => !string.IsNullOrEmpty(text);
    bool IBrowsePage.ReuseOnReturn => true;

    async void IBrowsePage.Enter(BrowseHost host, bool returning)
    {
        _isCurrent = true;
        if (IsLoaded) await ActivateViewAsync();
    }

    private async void Page_Loaded(object sender, RoutedEventArgs args) => await ActivateViewAsync();

    private async Task ActivateViewAsync()
    {
        if (!_isCurrent || _ownsActivation) return;
        if (_treeMotion is null)
        {
            _treeMotion = new FolderTreeMotion(ViewModel.VisibleNodes);
            _treeMotion.Attach(FolderTree, FolderMotionOverlay);
        }
        Bindings.Initialize();
        Bindings.Update();
        if (_resetScrollOnEntry)
        {
            ListViewCentering.ResetScrollPosition(FolderTree);
            DetailView.ResetScrollPosition();
            _resetScrollOnEntry = false;
        }
        _ownsActivation = true;
        ViewModel.PropertyChanged += OnViewModelPropertyChanged;
        UpdatePaneLayout(BrowserColumns.ActualWidth);
        await ViewModel.ActivateAsync();
    }
    // These events are wired once with the tree. A cached visual can receive a late Unloaded
    // without another Loaded, which can leave an attached behavior disconnected.
    private void FolderTree_SelectionChanged(object sender, SelectionChangedEventArgs args)
    {
        if (!_ownsActivation || FolderTree.SelectedItem is not FolderBrowserNode node) return;
        if (ViewModel.SelectFolderCommand.CanExecute(node)) ViewModel.SelectFolderCommand.Execute(node);
        FolderTree.ScrollIntoView(node);
    }

    // SelectionChanged also fires when the binding restores a hidden child.
    // ItemClick represents activation (including keyboard invocation) and can precede selection.
    private void FolderTree_ItemClick(object sender, ItemClickEventArgs args)
    {
        if (args.ClickedItem is FolderBrowserNode node) TryOpenFolder(node);
    }

    private void FolderTree_PreviewKeyDown(object sender, KeyRoutedEventArgs args)
    {
        if (!args.Handled) args.Handled = TryOpenFolderKey(args.Key, args.OriginalSource);
    }

    internal bool TryOpenFolderKey(VirtualKey key, object source) =>
        key is VirtualKey.Enter or VirtualKey.Space
        && source is ListViewItem { Content: FolderBrowserNode node }
        && TryOpenFolder(node);

    private bool TryOpenFolder(FolderBrowserNode node)
    {
        if (!_ownsActivation || !_isSinglePane || _showingSongsInSinglePane) return false;
        if (!ViewModel.SelectFolderCommand.CanExecute(node)) return false;
        ViewModel.SelectFolderCommand.Execute(node);
        if (!ReferenceEquals(ViewModel.SelectedNode, node)) return false;
        _showingSongsInSinglePane = true;
        ApplyPaneLayout();
        return true;
    }

    private void ShowFoldersButton_Click(object sender, RoutedEventArgs e)
    {
        _showingSongsInSinglePane = false;
        ApplyPaneLayout();
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (!_syncingColumnWidths && !_isSinglePane
            && e.PropertyName is nameof(FolderViewModel.FolderColumnWidth) or nameof(FolderViewModel.SongsColumnWidth))
        {
            ApplySplitColumnWidths(BrowserColumns.ActualWidth);
        }
    }

    private void PaneSplitter_ColumnsResized(object? sender, EventArgs e)
    {
        if (_isSinglePane)
            return;

        _syncingColumnWidths = true;
        try
        {
            ViewModel.FolderColumnWidth = FolderColumnDef.Width;
            ViewModel.SongsColumnWidth = SongsColumnDef.Width;
        }
        finally
        {
            _syncingColumnWidths = false;
        }
    }

    private void OnBrowserColumnsSizeChanged(object sender, SizeChangedEventArgs e)
        => UpdatePaneLayout(e.NewSize.Width);

    private void UpdatePaneLayout(double availableWidth)
    {
        if (!double.IsFinite(availableWidth) || availableWidth <= 0)
            return;

        bool single = _isSinglePane ? availableWidth < 610 : availableWidth < 580;
        if (single != _isSinglePane)
        {
            _isSinglePane = single;
            if (single)
                _showingSongsInSinglePane = ViewModel.SelectedNode is not null || ViewModel.HasSongs;
            ApplyPaneLayout(availableWidth);
            return;
        }

        if (!_isSinglePane)
            ApplySplitColumnWidths(availableWidth);
    }

    private void ApplyPaneLayout(double? availableWidth = null)
    {
        if (!_isSinglePane)
        {
            SplitterColumnDef.Width = new GridLength(SplitterPaneWidth);
            ApplySplitColumnWidths(availableWidth ?? BrowserColumns.ActualWidth);
            TreePane.Visibility = Visibility.Visible;
            PaneSplitter.Visibility = Visibility.Visible;
            SongsPane.Visibility = Visibility.Visible;
            ShowFoldersButton.Visibility = Visibility.Collapsed;
            Grid.SetColumn(TreePane, 0);
            Grid.SetColumnSpan(TreePane, 1);
            TreePane.Padding = new Thickness(0, 0, 8, 0);
            Grid.SetColumn(SongsPane, 2);
            Grid.SetColumnSpan(SongsPane, 1);
            SongsPane.Margin = new Thickness(12, 0, 0, 0);
            return;
        }

        SplitterColumnDef.Width = new GridLength(0);
        PaneSplitter.Visibility = Visibility.Collapsed;
        ShowFoldersButton.Visibility = Visibility.Visible;

        if (_showingSongsInSinglePane)
        {
            TreePane.Visibility = Visibility.Collapsed;
            SongsPane.Visibility = Visibility.Visible;
            Grid.SetColumn(SongsPane, 0);
            Grid.SetColumnSpan(SongsPane, 3);
            SongsPane.Margin = new Thickness(0);
        }
        else
        {
            SongsPane.Visibility = Visibility.Collapsed;
            TreePane.Visibility = Visibility.Visible;
            Grid.SetColumn(TreePane, 0);
            Grid.SetColumnSpan(TreePane, 3);
            TreePane.Padding = new Thickness(0, 0, 16, 0);
        }
    }

    private void ApplySplitColumnWidths(double availableWidth)
    {
        var (folder, songs) = ResolveSplitColumnWidths(availableWidth, ViewModel.FolderColumnWidth, ViewModel.SongsColumnWidth);
        if (!GridLengthsClose(FolderColumnDef.Width, folder))
            FolderColumnDef.Width = folder;
        if (!GridLengthsClose(SongsColumnDef.Width, songs))
            SongsColumnDef.Width = songs;
    }

    /// <summary>
    /// 在 WinUI Grid 星形列不设 <c>MinWidth</c> 的前提下按比例夹紧列宽，避免宽屏拖拽后缩窗时触发右侧溢出。
    /// 保留 <see cref="FolderViewModel"/> 中未夹紧的偏好比例，窗口拉宽后自动恢复。
    /// </summary>
    internal static (GridLength Folder, GridLength Songs) ResolveSplitColumnWidths(
        double availableWidth,
        GridLength preferredFolder,
        GridLength preferredSongs)
    {
        double starSpace = availableWidth - SplitterPaneWidth;
        if (preferredFolder.IsStar && preferredSongs.IsStar
            && double.IsFinite(preferredFolder.Value) && preferredFolder.Value > 0
            && double.IsFinite(preferredSongs.Value) && preferredSongs.Value > 0)
        {
            if (!double.IsFinite(starSpace) || starSpace < MinFolderPaneWidth + MinSongsPaneWidth)
                return (preferredFolder, preferredSongs);

            double ratio = preferredFolder.Value / (preferredFolder.Value + preferredSongs.Value);
            double desiredLeft = starSpace * ratio;
            double maxLeft = starSpace - MinSongsPaneWidth;
            if (desiredLeft >= MinFolderPaneWidth && desiredLeft <= maxLeft)
                return (preferredFolder, preferredSongs);

            double clampedLeft = Math.Clamp(desiredLeft, MinFolderPaneWidth, maxLeft);
            return (new GridLength(clampedLeft, GridUnitType.Star), new GridLength(starSpace - clampedLeft, GridUnitType.Star));
        }

        if (double.IsFinite(starSpace) && starSpace >= MinFolderPaneWidth + MinSongsPaneWidth)
        {
            double desired = preferredFolder.IsAbsolute && double.IsFinite(preferredFolder.Value)
                ? preferredFolder.Value
                : starSpace * 0.25d;
            double clampedLeft = Math.Clamp(desired, MinFolderPaneWidth, starSpace - MinSongsPaneWidth);
            return (new GridLength(clampedLeft, GridUnitType.Star), new GridLength(starSpace - clampedLeft, GridUnitType.Star));
        }

        return (new GridLength(1, GridUnitType.Star), new GridLength(3, GridUnitType.Star));
    }

    private static bool GridLengthsClose(GridLength a, GridLength b) =>
        a.GridUnitType == b.GridUnitType && Math.Abs(a.Value - b.Value) < 0.01d;

    private void FolderTree_KeyDown(object sender, KeyRoutedEventArgs args)
    {
        if (!args.Handled) args.Handled = TryNavigateFolderKey(args.Key);
    }

    internal bool TryNavigateFolderKey(VirtualKey key)
    {
        if (!_ownsActivation) return false;
        ICommand? command = key switch
        {
            VirtualKey.Right => ViewModel.NavigateIntoFolderCommand,
            VirtualKey.Left => ViewModel.NavigateOutOfFolderCommand,
            _ => null
        };
        var node = ViewModel.SelectedNode;
        if (command?.CanExecute(node) != true) return false;
        command.Execute(node);
        return true;
    }

    private void Page_Unloaded(object sender, RoutedEventArgs args)
    {
        if (_isCurrent && IsLoaded)
        {
            // A delayed Unloaded from the previous visit may arrive after cached reentry.
            DispatcherQueue.TryEnqueue(CheckUnloaded);
            return;
        }
        ReleaseView();
    }

    private void CheckUnloaded()
    {
        if (!IsLoaded || !_isCurrent) ReleaseView();
    }

    private void ReleaseView()
    {
        var motion = _treeMotion;
        _treeMotion = null;
        try
        {
            DeactivateView();
        }
        finally
        {
            motion?.Dispose();
            Bindings.StopTracking();
        }
    }
    private void DeactivateView()
    {
        if (!_ownsActivation) return;
        _ownsActivation = false;
        ViewModel.PropertyChanged -= OnViewModelPropertyChanged;
        ViewModel.Deactivate();
    }
    void IBrowsePage.Release()
    {
        ReleaseView();
        FolderTree.ItemsSource = null;
        DetailView.ReleaseView();
    }

    void IBrowsePage.Leave()
    {
        _isCurrent = false;
        _resetScrollOnEntry = true;
        ReleaseView();
    }
}
