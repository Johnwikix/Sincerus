using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using System.ComponentModel;
using WinUIMusicPlayer.ViewModel.Pages;

namespace WinUIMusicPlayer.View;

public sealed partial class DiscoverPage : Page, IBrowsePage
{
    private readonly SearchTextComposition _searchComposition = new();
    private bool _isCurrent = true;
    private bool _active;

    public DiscoverViewModel ViewModel { get; }

    public DiscoverPage()
    {
        ViewModel = App.Services.GetRequiredService<DiscoverViewModel>();
        InitializeComponent();
        WinUIMusicPlayer.Services.UiLayoutDiagnostics.Track(this);
        Loaded += Page_Loaded;
        Unloaded += Page_Unloaded;
    }

    void IBrowsePage.Enter(BrowseHost host, bool returning)
    {
        _isCurrent = true;
        if (IsLoaded) ActivateView();
    }

    void IBrowsePage.Leave()
    {
        _isCurrent = false;
        DeactivateView();
    }

    void IBrowsePage.Release()
    {
        DeactivateView();
        Bindings.StopTracking();
        Loaded -= Page_Loaded;
        Unloaded -= Page_Unloaded;
    }

    private void Page_Loaded(object sender, RoutedEventArgs args) => ActivateView();

    private void Page_Unloaded(object sender, RoutedEventArgs args)
    {
        if (!IsLoaded) DeactivateView();
    }

    private void ActivateView()
    {
        if (!_isCurrent || _active) return;
        _active = true;
        Bindings.Initialize();
        Bindings.Update();
        ViewModel.PropertyChanged += OnViewModelChanged;
        UpdateScopeTabs();
        ViewModel.Activate(DispatcherQueue);
    }

    private void DeactivateView()
    {
        if (!_active) return;
        _active = false;
        ViewModel.PropertyChanged -= OnViewModelChanged;
        _searchComposition.Detach();
        Bindings.StopTracking();
        ViewModel.Deactivate();
    }

    public static double WorkspaceWidth(bool start) => start ? 720 : double.PositiveInfinity;
    public static VerticalAlignment WorkspaceAlignment(bool start) => start ? VerticalAlignment.Center : VerticalAlignment.Stretch;
    public static HorizontalAlignment ScopeAlignment(bool start) => start ? HorizontalAlignment.Center : HorizontalAlignment.Left;

    private void OnViewModelChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName == nameof(ViewModel.ScopeOptions)) UpdateScopeTabs();
        if (args.PropertyName == nameof(ViewModel.IsInDetailMode) && ViewModel.IsInDetailMode)
            DetailScroll.ChangeView(null, 0, null, true);
        if (args.PropertyName == nameof(ViewModel.IsLoading) && ViewModel.IsLoading && !ViewModel.IsInDetailMode)
            DiscoverResults.ChangeView(null, 0, null, true);
    }

    // SelectorBar 只有 Items，按来源实际支持的类别更新，避免隐藏项仍可被键盘选中。
    private void UpdateScopeTabs()
    {
        ScopeTabs.SelectionChanged -= ScopeTabs_SelectionChanged;
        try
        {
            ScopeTabs.Items.Clear();
            foreach (var option in ViewModel.ScopeOptions)
            {
                var tab = new SelectorBarItem
                {
                    Tag = option.Kind,
                    Text = option.DisplayName,
                    FontSize = 16,
                    Padding = new Thickness(12, 4, 12, 4)
                };
                ScopeTabs.Items.Add(tab);
                if (option == ViewModel.SelectedScope) ScopeTabs.SelectedItem = tab;
            }
        }
        finally { ScopeTabs.SelectionChanged += ScopeTabs_SelectionChanged; }
        if (ViewModel.HasMultipleScopes) DispatcherQueue.TryEnqueue(ShowSelectedScope);
    }

    private void ScopeScroller_SizeChanged(object sender, SizeChangedEventArgs args) => ShowSelectedScope();

    private void ShowSelectedScope()
    {
        if (_active && ScopeTabs.SelectedItem is { } selected) ShowScope(selected);
    }

    private void ScopeTabs_GotFocus(object sender, RoutedEventArgs args)
    {
        if (args.OriginalSource is SelectorBarItem item) ShowScope(item);
    }

    // 原生 SelectorBar 的内部内容按整行测量。缩窄窗口、换来源或键盘移焦后保持目标可见。
    private void ShowScope(SelectorBarItem item)
    {
        if (item.IsLoaded && ScopeTabs.ActualWidth > ScopeScroller.ActualWidth)
            item.StartBringIntoView(new BringIntoViewOptions { AnimationDesired = false });
    }

    private void ScopeTabs_SelectionChanged(SelectorBar sender, SelectorBarSelectionChangedEventArgs args)
    {
        if (!_active || sender.SelectedItem?.Tag is not string kind || kind == ViewModel.SelectedScope?.Kind) return;
        foreach (var option in ViewModel.ScopeOptions)
        {
            if (option.Kind != kind) continue;
            ViewModel.SelectedScope = option;
            ShowSelectedScope();
            break;
        }
    }

    private void DiscoverSearchBox_GotFocus(object sender, RoutedEventArgs args) =>
        _searchComposition.Attach((AutoSuggestBox)sender, OnSearchInput);

    private void OnSearchInput(string text) => ViewModel.UpdateSearchSuggestions(text);

    private void DiscoverSearchBox_TextChanged(AutoSuggestBox sender, AutoSuggestBoxTextChangedEventArgs args)
    {
        if (args.Reason == AutoSuggestionBoxTextChangeReason.UserInput && !_searchComposition.IsComposing && args.CheckCurrent())
            OnSearchInput(sender.Text);
    }

    private void DiscoverSearchBox_LostFocus(object sender, RoutedEventArgs args)
    {
        _searchComposition.Detach();
        ViewModel.CancelPendingSuggestions(ViewModel.SearchSuggestions);
    }

    private void DiscoverSearchBox_SuggestionChosen(AutoSuggestBox sender, AutoSuggestBoxSuggestionChosenEventArgs args)
    {
        if (args.SelectedItem is GlobalSearchSuggestionItem suggestion)
            sender.Text = suggestion.QueryText;
    }

    private void DiscoverSearchBox_QuerySubmitted(AutoSuggestBox sender, AutoSuggestBoxQuerySubmittedEventArgs args)
    {
        if (_searchComposition.IsComposing) return;
        ViewModel.SearchQuery = (args.ChosenSuggestion as GlobalSearchSuggestionItem)?.QueryText ?? args.QueryText ?? string.Empty;
        _ = ViewModel.SearchCommand.ExecuteAsync(null);
    }
}
