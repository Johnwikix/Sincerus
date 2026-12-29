using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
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
        DataContext = ViewModel;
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
        ViewModel.Activate(DispatcherQueue);
    }

    private void DeactivateView()
    {
        if (!_active) return;
        _active = false;
        Bindings.StopTracking();
        ViewModel.Deactivate();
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
