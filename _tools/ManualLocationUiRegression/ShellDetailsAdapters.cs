using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using WinUIMusicPlayer.Helper;
using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.View.Controls;
using WinUIMusicPlayer.ViewModel;

namespace WinUIMusicPlayer.View;

// Only shell chrome, the playing overlay and the editor body are substituted. All Show/Close/Navigate
// methods are linked from MainPage.LibraryNavigation.cs; the presenter, service, browser and tab presenters are real.
public sealed partial class MainPage : Page
{
    private readonly BrowseHost MainFrame = new()
    {
        CreatePage = type => type == typeof(MusicBrowsePage) ? new MusicBrowsePage() :
            type == typeof(FolderBrowsePage) ? new FolderBrowsePage() :
            type == typeof(HomePage) ? new HomePage() :
            type == typeof(Page) ? new Page() : throw new ArgumentOutOfRangeException(nameof(type))
    };
    private readonly ContentControl PlaybackHost = new() { Visibility = Visibility.Collapsed };
    private readonly NavigationView NavigationViewControl = new();
    private readonly TeachingTip CurrentPlayListTeachingTip = new();
    private sealed class FixturePlaybackNavigation
    {
        public bool IsPreparingShow { get; set; }
    }

    private readonly FixturePlaybackNavigation _playingNavigation = new();
    public bool IsPreparingPlayback => _playingNavigation.IsPreparingShow;
    private bool _isPageTransitioning;
    private FixtureShellViewModel? _viewModel;
    public FixtureShellViewModel ViewModel => _viewModel ??= new(App.Services.GetRequiredService<AppViewModel>());
    internal bool NavigateHomeForFixture() => NavigateTo(typeof(HomePage));
    public BrowseHost ShellFrame => MainFrame;
    public NavigationView ShellNavigation => NavigationViewControl;
    public MusicBrowsePage? CurrentLibraryPage => MainFrame.Content as MusicBrowsePage;
    public bool HasMusicDetails => _detailsPresenter.IsOpen;
    public int ReturnedToPlaying { get; private set; }
    public MainPage()
    {
        _detailsPresenter = new MusicDetailsPresenter(MainFrame);
        MainFrame.Navigating += _detailsPresenter.Dismiss;
        NavigationViewControl.MenuItems.Add(new NavigationViewItem { Tag = "MusicBrowse", Content = "Library" });
        Content = MainFrame;
    }
    internal void NavigateToMusicSourcesPage() => throw new NotSupportedException();
    public void NavigateToPlayingDetailPage() => ReturnedToPlaying++;
    public void NavigatebackToMusicBrowsePage()
    {
        PlaybackHost.Visibility = Visibility.Collapsed;
        FinishPlayingTransitionForFixture();
    }
    private void CloseQueue() => CurrentPlayListTeachingTip.IsOpen = false;
    public void CancelDetailsForFixture() => _detailsPresenter.Dismiss();
    public void FinishPlayingTransitionForFixture()
    {
        _playingNavigation.IsPreparingShow = false;
        _isPageTransitioning = false;
        OpenPendingDetails();
    }
    public void BeginPlayingTransitionForFixture(bool preparingHdr = false)
    {
        _playingNavigation.IsPreparingShow = preparingHdr;
        _isPageTransitioning = true;
    }
}
public sealed class FixtureShellViewModel(AppViewModel app) { public AppViewModel AppViewModel { get; } = app; }
public sealed class DiscoverPage : Page
{
    public FixtureDiscoverState ViewModel { get; } = new();
}
public sealed class FixtureDiscoverState
{
    public bool CanGoBack { get; set; }
    public void SubmitExternalEntity(int sourceId, WinUIMusicPlayer.Services.SourceStamp stamp, string kind, string id, string name) =>
        throw new NotSupportedException();
    public void SubmitExternalSearch(string query) => throw new NotSupportedException();
}
public sealed class HomePage : Page { public void SetExternalDetailsVisible(bool value) { } }
public sealed class PlayListPage : Page { public FixturePlaylistState ViewModel { get; } = new(); }
public sealed class FixturePlaylistState { public bool IsInDetailMode { get; set; } }

public sealed class MusicDetailsPanel : UserControl
{
    private readonly Border _cover = new() { Width = 100, Height = 100, Background = new Microsoft.UI.Xaml.Media.SolidColorBrush(Microsoft.UI.Colors.CornflowerBlue) };
    private readonly TextBlock _title = new() { Text = "Details", FontSize = 20 };
    public Music? Music { get; private set; }
    public FrameworkElement CoverElement => _cover;
    public FrameworkElement TitleElement => _title;
    public bool Open(MusicDetailsRequest request)
    {
        Music = request.Music;
        var layout = new StackPanel { Margin = new Thickness(24) };
        layout.Children.Add(_cover); layout.Children.Add(_title);
        Content = layout;
        return true;
    }
    public void UpdatePlaybackContext(MusicDetailsRequest request) { }
    public int HeaderFocusRequests { get; private set; }
    public void FocusHeader()
    {
        HeaderFocusRequests++;
        Focus(FocusState.Programmatic);
    }
    public void BeginClose() { }
    public void Release() { Music = null; Content = null; }
}
