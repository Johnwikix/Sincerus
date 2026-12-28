using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using WinUIMusicPlayer.ViewModel.Pages;

namespace WinUIMusicPlayer.View;

public sealed partial class DiscoverPage : Page, IBrowsePage
{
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

    private void DiscoverSearchBox_QuerySubmitted(AutoSuggestBox sender, AutoSuggestBoxQuerySubmittedEventArgs args)
    {
        ViewModel.SearchQuery = args.QueryText ?? string.Empty;
        _ = ViewModel.SearchCommand.ExecuteAsync(null);
    }
}
