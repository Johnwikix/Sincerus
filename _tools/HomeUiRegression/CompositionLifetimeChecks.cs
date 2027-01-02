using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Graphics.Canvas.UI.Xaml;
using Microsoft.UI.Composition;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using System.ComponentModel;
using Windows.UI.ViewManagement;
using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.Services;
using WinUIMusicPlayer.View;
using WinUIMusicPlayer.View.Controls;
using WinUIMusicPlayer.ViewModel;

internal sealed partial class RegressionApplication
{
    private async Task CheckCompositionLifetimeAsync(Window window, HomeViewModel home, MusicDatabaseService data, AppViewModel app)
    {
        var root = new Grid();
        window.Content = root;
        PolishNative.ShowWithoutActivation(window);
        await Wait(() => root.IsLoaded);
        var compositor = ElementCompositionPreview.GetElementVisual(root).Compositor;
        var references = new Dictionary<string, WeakReference>();
        app.State.Lifecycle.TransitionTo(AppPhase.Initializing);
        app.State.Lifecycle.TransitionTo(AppPhase.Ready);
        app.IsPlaybackEngineReady = true;
        await CheckHomeReentryAsync(root, home, references);
        await CheckCarouselReentryAsync(root, references);
        await CheckCancelledBatchesAsync(root, references);
        await CheckSpectrumReentryAsync(root, data, app, references);
        var rowMusic = new Music
        {
            Id = 7724, Title = "After", Duration = TimeSpan.FromSeconds(92),
            Extension = ".flac", SampleRate = 44100, BitDepth = 24, Channel = 2
        };
        await CheckRowReentryAsync(root, rowMusic, references);

        // Keep the window and the singleton VM alive while detached instances and COM projections drain.
        for (int i = 0; i < 6; i++)
        {
            await CollectAndCommitAsync(compositor);
            await Task.Delay(100);
        }
        string retained = string.Join(", ", references.Where(pair => pair.Value.IsAlive).Select(pair => pair.Key));
        GC.KeepAlive(rowMusic);
        Check(retained.Length == 0, $"{references.Count} detached objects released after GC and compositor commits. Retained [{retained}]");
    }

    private async Task CheckRowReentryAsync(Grid root, Music music, Dictionary<string, WeakReference> weak)
    {
        var row = new MusicListRowControl { Music = new Music { Title = "Before" }, ShowTrackNumbers = true };
        var title = (TextBlock)row.TitleElement;
        var duration = (TextBlock)row.FindName("DurationText");
        root.Children.Add(row);
        await Wait(() => row.IsLoaded && title.Text == "Before");
        int unloaded = 0;
        row.Unloaded += (_, _) => unloaded++;
        root.Children.Remove(row);
        await Wait(() => !row.IsLoaded && unloaded > 0);
        row.Music = music;
        root.Children.Add(row);
        await Wait(() => row.IsLoaded && title.Text == music.Title);
        Check(duration.Text == WinUIMusicPlayer.Utils.BindUtils.TimeSpanToTextConverter(music.Duration),
            "reloading a recycled row reads the replacement song");

        // UpdateLayout can put the previous Unloaded between the new Loading and Loaded.
        for (int i = 0; i < 4; i++)
        {
            await ReattachAsync(root, row, i);
            music.Title = $"Updated {i}";
            music.SampleRate = i % 2 == 0 ? 96000 : 44100;
            string expected = i % 2 == 0 ? "HR" : "SQ";
            var current = (TrackBadges)row.FindName("RowTrackBadges");
            string actual = ((TextBlock)current.FindName("QualityText")).Text;
            Check(title.Text == music.Title, $"row reentry {i} title expected {music.Title}, got {title.Text}");
            Check(actual == expected, $"row reentry {i} quality expected {expected}, got {actual}");
        }

        // Each x:Load cycle retires a badge even though the row and its Music remain live.
        var badge = (TrackBadges)row.FindName("RowTrackBadges");
        for (int i = 0; i < 3; i++)
        {
            weak[$"retired quality {i}"] = new(badge.FindName("QualityText"));
            row.ColumnTier = TrackListColumnTier.Narrow;
            await Wait(() => !badge.IsLoaded);
            row.ColumnTier = TrackListColumnTier.Full;
            await Wait(() => row.FindName("RowTrackBadges") is TrackBadges { IsLoaded: true });
            badge = (TrackBadges)row.FindName("RowTrackBadges");
        }

        // The tracker can retain the child TextBlocks after their parent wrapper is gone.
        weak["row"] = new(row);
        weak["row duration"] = new(duration);
        weak["row track number"] = new(row.FindName("TrackNumberText"));
        var quality = (TextBlock)badge.FindName("QualityText");
        Check(quality.Text == "SQ", "the recreated badge reads the current song");
        weak["row quality"] = new(quality);
        root.Children.Remove(row);
        await Wait(() => !row.IsLoaded && !badge.IsLoaded);
    }

    private static async Task CollectAndCommitAsync(Compositor compositor)
    {
        GC.Collect();
        GC.WaitForPendingFinalizers();
        await compositor.RequestCommitAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
    }

    private sealed partial class FailingPage : Page, IBrowsePage
    {
        void IBrowsePage.Enter(BrowseHost host, bool returning) => throw new InvalidOperationException("fixture");
        void IBrowsePage.Release() { }
    }

    // Forward the actual Music notifications while observing x:Bind interface subscriptions.
    private sealed partial class ObservedMusic : Music, INotifyPropertyChanged
    {
        internal int Listeners { get; private set; }

        event PropertyChangedEventHandler? INotifyPropertyChanged.PropertyChanged
        {
            add
            {
                PropertyChanged += value;
                Listeners++;
            }
            remove
            {
                PropertyChanged -= value;
                Listeners--;
            }
        }
    }

    private async Task CheckHomeReentryAsync(Grid root, HomeViewModel home, Dictionary<string, WeakReference> weak)
    {
        var music = new ObservedMusic { Id = 7722 };
        var song = new HomeSong(music, "", new[] { music }, home.PlaySongCommand);
        var reusable = new HomeCarouselTile { Song = song };
        root.Children.Add(reusable);
        await Wait(() => reusable.IsLoaded);
        for (int i = 0; i < 2; i++)
        {
            await ReattachAsync(root, reusable, i);
            music.Title = $"Reattached {i}";
            Check(((TextBlock)reusable.FindName("TitleText")).Text == music.Title,
                $"thumbnail still follows title changes after reattachment {i}");
        }
        root.Children.Remove(reusable);
        await Wait(() => !reusable.IsLoaded && music.Listeners == 0);

        var host = new BrowseHost
        {
            CreatePage = static type => type == typeof(HomePage) ? new HomePage()
                : type == typeof(FailingPage) ? new FailingPage() : new Page()
        };
        root.Children.Add(host);
        host.Navigate(typeof(HomePage));
        await Wait(() => ((HomePage)host.Content).IsLoaded);
        var first = host.Content;
        try { host.Navigate(typeof(FailingPage)); }
        catch (InvalidOperationException e) when (e.Message == "fixture") { }
        await Task.Delay(100);
        Check(ReferenceEquals(first, host.Content) && home.PlaySongCommand.CanExecute(song),
            "a failed destination restores the previous Home visit");

        var page = (HomePage)first;
        ((ScrollViewer)page.FindName("ContentScroll")).Visibility = Visibility.Visible;
        var shelf = (RecommendationShelf)page.FindName("SongsShelf");
        shelf.Visibility = Visibility.Visible;
        shelf.ItemsSource = [song];
        var featured = (FeaturedCarousel)page.FindName("Featured");
        featured.Visibility = Visibility.Visible;
        featured.ThumbnailItemsSource = new[] { song, song, song };
        await Wait(() => Descendants<HomeCarouselTile>(featured).Count(t => t.IsLoaded) == 3
            && Descendants<HomeSongItem>(shelf).Any(t => t.IsLoaded));
        var tile = Descendants<HomeCarouselTile>(featured).First();
        var shelfItem = Descendants<HomeSongItem>(shelf).First();
        music.Title = "Changed after navigation rollback";
        Check(music.Listeners > 0 && ((TextBlock)tile.FindName("TitleText")).Text == music.Title
            && ((TextBlock)shelfItem.FindName("ShelfTitle")).Text == music.Title,
            "both thumbnail and shelf follow a live song after rollback");

        int inactive = 0;
        for (int i = 0; i < 10; i++)
        {
            weak[$"Home {i}"] = new(host.Content);
            host.Navigate(typeof(Page));
            host.Navigate(typeof(HomePage));
            if (i % 2 == 0) root.UpdateLayout();
            await Wait(() => ((HomePage)host.Content).IsLoaded);
            await Task.Delay(40);
            if (i == 0)
                Check(music.Listeners == 0, $"retired Home templates and tiles released song listeners, remaining {music.Listeners}");
            if (!home.PlaySongCommand.CanExecute(song)) inactive++;
        }
        host.Shutdown();
        root.Children.Remove(host);
        Check(inactive == 0 && !home.PlaySongCommand.CanExecute(song),
            $"10 rapid Home returns keep playback available until shutdown. Inactive visits {inactive}");
    }

    private async Task CheckCarouselReentryAsync(Grid root, Dictionary<string, WeakReference> weak)
    {
        var hero = new HomeHeroCard();
        var carousel = new FeaturedCarousel { MainContent = hero, ItemsSource = new List<string> { "A", "B" } };
        var lighting = Field<CarouselLighting>(carousel, "_lighting");
        var shadows = Field<CarouselArtworkShadow[]>(carousel, "_thumbnailShadows");
        var shadow = Field<CarouselArtworkShadow>(hero, "_shadow");
        var timer = Field<DispatcherQueueTimer>(carousel, "_shuffleTimer");
        bool effects = new UISettings().AdvancedEffectsEnabled;
        root.Children.Add(carousel);
        await Wait(() => carousel.IsLoaded && hero.IsLoaded);
        weak["spotlight"] = new(Field<SpotLight>(lighting, "_light"));
        weak["hero"] = new(hero);
        weak["carousel"] = new(carousel);
        int stopped = 0;
        for (int i = 0; i < 16; i++)
        {
            lighting.ShowHover(new(50, 50), true);
            if (i % 2 == 0) lighting.Pulse(new(20, 20));
            await ReattachAsync(root, carousel, i);
            if (!lighting.IsAttached || !timer.IsRunning || effects && (!shadow.IsAttached || shadows.Any(s => !s.IsAttached)))
                stopped++;
        }
        root.Children.Remove(carousel);
        await Wait(() => !carousel.IsLoaded && !lighting.IsAttached && !timer.IsRunning);
        Check(stopped == 0 && !shadow.IsAttached && shadows.All(s => !s.IsAttached),
            $"16 rapid carousel reattachments keep lights, shadows and timer until removal. Lost effects {stopped}");
    }

    private static async Task ReattachAsync(Grid root, FrameworkElement element, int iteration)
    {
        // WinUI can deliver Loaded first and then Unloaded with IsLoaded still true.
        int events = 0;
        void Observed(object sender, RoutedEventArgs args) => events++;
        element.Loaded += Observed;
        element.Unloaded += Observed;
        try
        {
            root.Children.Remove(element);
            root.Children.Add(element);
            if (iteration % 2 == 0) root.UpdateLayout();
            await Wait(() => element.IsLoaded && events >= 2);
            await Task.Delay(40);
        }
        finally
        {
            element.Loaded -= Observed;
            element.Unloaded -= Observed;
        }
    }

    private async Task CheckCancelledBatchesAsync(Grid root, Dictionary<string, WeakReference> weak)
    {
        var preview = new HomeSongPreview { Width = 360, Height = 460 };
        var current = new Border();
        var previous = new Border();
        var host = new Grid { Children = { preview, current, previous } };
        var compositor = ElementCompositionPreview.GetElementVisual(root).Compositor;
        int completions = 0;
        preview.CloseAnimationCompleted += (_, _) => completions++;
        weak["preview"] = new(preview);
        bool animations = new UISettings().AnimationsEnabled;
        for (int i = 0; i < 8; i++)
        {
            root.Children.Add(host);
            await Wait(() => preview.IsLoaded && preview.ActualWidth > 0);
            using (var motion = new StoreCarouselImageMotion(current, previous))
            {
                weak[$"image motion {i}"] = new(motion);
                motion.Completed += () => completions++;
                motion.Attach();
                motion.Start(200);
                preview.Reveal(new Windows.Foundation.Rect(10, 10, 100, 100), default);
                preview.CollapseToCover();
                preview.Restore();
                motion.Start(-200);
                preview.CollapseToCover();
            }
            root.Children.Remove(host);
            await Wait(() => !preview.IsLoaded && Field<Visual?>(preview, "_visual") is null);
            await CollectAndCommitAsync(compositor);
        }
        Check(completions == (animations ? 0 : 16), "interrupted image and preview batches do not deliver stale callbacks");
    }

    private async Task CheckSpectrumReentryAsync(Grid root, MusicDatabaseService data, AppViewModel app, Dictionary<string, WeakReference> weak)
    {
        var music = new Music { Id = 7723, Path = "fixture.wav" };
        app.CurrentPlayingMusic = music;
        app.IsPlaying = true;
        var vm = new SpectrogramViewModel(music, app, new FixtureSpectrogramService(), NullLogger<SpectrogramViewModel>.Instance);
        var factory = new FixtureEditorFactory(data, app);
        var presentation = new MusicDetailsViewModel(factory.Create(music), app, data, factory.Sessions,
            NullLogger<MusicDetailsViewModel>.Instance, new CommunityToolkit.Mvvm.Input.RelayCommand(() => { }), null, vm);
        var details = new MusicDetailControl { ViewModel = presentation };
        var spectrum = (SpectrogramControl)details.FindName("SpectrumView");
        var chart = (Grid)spectrum.FindName("ChartHost");
        var tabs = (Pivot)details.FindName("WorkspaceTabs");
        root.Children.Add(details);
        await Wait(() => details.IsLoaded);
        tabs.SelectedItem = details.FindName("SpectrumTab");
        await Wait(() => spectrum.IsLoaded && vm.Data is not null);
        weak["details"] = new(details);
        weak["spectrum"] = new(spectrum);
        weak["canvas"] = new(Field<CanvasControl>(spectrum, "_canvas"));
        int broken = 0;
        for (int i = 0; i < 12; i++)
        {
            app.CurrentPlayingTime = TimeSpan.FromSeconds(.1 * (i + 1));
            await ReattachAsync(root, details, i);
            if (!vm.RetryCommand.CanExecute(null) || Field<Visual?>(spectrum, "_cursor") is null
                || chart.Children.OfType<CanvasControl>().Count() != 1)
                broken++;
        }
        await Wait(() => Field<Microsoft.Graphics.Canvas.CanvasBitmap?>(spectrum, "_bitmap") is not null);
        root.Children.Remove(details);
        await Wait(() => !details.IsLoaded && !spectrum.IsLoaded && Field<CanvasControl?>(spectrum, "_canvas") is null);
        int remaining = chart.Children.OfType<CanvasControl>().Count();
        await presentation.StopAsync();
        Check(broken == 0 && remaining == 0 && Field<Visual?>(spectrum, "_cursor") is null,
            $"12 rapid spectrum reattachments keep one canvas and cursor. Broken visits {broken}, canvases after removal {remaining}");
    }
}
