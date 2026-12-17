using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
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
    private bool _isCurrent;
    private bool _ownsActivation;
    private bool _resetScrollOnEntry;
    private bool _isSinglePane;
    private bool _showingSongsInSinglePane;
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

    private void OnBrowserColumnsSizeChanged(object sender, SizeChangedEventArgs e)
    {
        bool single = _isSinglePane ? e.NewSize.Width < 610 : e.NewSize.Width < 580;
        if (single == _isSinglePane)
            return;

        _isSinglePane = single;
        if (single)
            _showingSongsInSinglePane = ViewModel.SelectedNode is not null || ViewModel.HasSongs;
        ApplyPaneLayout();
    }

    private void ApplyPaneLayout()
    {
        if (!_isSinglePane)
        {
            FolderColumnDef.MinWidth = 170;
            SplitterColumnDef.Width = new GridLength(12);
            SongsColumnDef.MinWidth = 280;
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

        FolderColumnDef.MinWidth = 0;
        SplitterColumnDef.Width = new GridLength(0);
        SongsColumnDef.MinWidth = 0;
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
