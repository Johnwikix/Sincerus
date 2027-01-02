using System.Reflection;
using System.Runtime.InteropServices;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;
using WinUIMusicPlayer.View;
using WinUIMusicPlayer.View.Controls;
using WinUIMusicPlayer.ViewModel;

// The offscreen window cannot own the desktop cursor. Route its WinUI hits to the same region handlers as XAML.
internal static class CarouselPointer
{
    public static void Enter(FeaturedCarousel carousel, DependencyObject hit)
    {
        for (DependencyObject? node = hit; node is not null; node = VisualTreeHelper.GetParent(node))
        {
            if (node is not FrameworkElement { Name: "SliderGrid" or "NavigationOverlay" or "ThumbnailGrid" or "Pager" }) continue;
            typeof(FeaturedCarousel).GetMethod("Region_PointerEntered", BindingFlags.NonPublic | BindingFlags.Instance)!
                .Invoke(carousel, [node, null]);
            return;
        }
        throw new InvalidOperationException("Hit outside the carousel regions: " + hit.GetType().Name);
    }

    [DllImport("user32.dll")]
    private static extern bool PostMessageW(nint window, uint message, nuint key, nint data);

    public static void Tab(Window window)
    {
        // WinUI Desktop disallows Next with FindNextElementOptions. Send Tab only to this fixture.
        var handle = WinRT.Interop.WindowNative.GetWindowHandle(window);
        if (!PostMessageW(handle, 0x100, 9, 0x000f0001) ||
            !PostMessageW(handle, 0x101, 9, unchecked((nint)0xc00f0001)))
            throw new InvalidOperationException("Unable to post Tab to the test window");
    }

    public static void Exit(FeaturedCarousel carousel) =>
        typeof(FeaturedCarousel).GetMethod("Carousel_PointerExited", BindingFlags.NonPublic | BindingFlags.Instance)!
            .Invoke(carousel, [carousel.FindName("OverflowRoot"), null]);
}

internal sealed partial class RegressionApplication
{
    private async Task CheckCarouselPointerAsync(Window window, HomePage page, HomeViewModel home)
    {
        var carousel = (FeaturedCarousel)page.FindName("Featured");
        var slider = (Grid)carousel.FindName("SliderGrid");
        var thumbnails = (Grid)carousel.FindName("ThumbnailGrid");
        var previous = (Button)carousel.FindName("PreviousButton");
        var next = (Button)carousel.FindName("NextButton");
        var refresh = (Button)page.FindName("RefreshButton");
        var play = (Button)((HomeHeroCard)page.FindName("HomeHero")).FindName("PlayButton");
        var preview = (HomeSongPreview)page.FindName("SongPreview");
        var timer = Field<DispatcherQueueTimer>(carousel, "_shuffleTimer");
        bool animations = new Windows.UI.ViewManagement.UISettings().AnimationsEnabled;
        void MoveTo(FrameworkElement target, double? x = null)
        {
            var position = new Point(x ?? target.ActualWidth / 2, target.ActualHeight / 2);
            var point = target.TransformToVisual(null).TransformPoint(position);
            var hit = VisualTreeHelper.FindElementsInHostCoordinates(point, page).First();
            DependencyObject? ancestor = hit;
            while (ancestor is not null && !ReferenceEquals(ancestor, target)) ancestor = VisualTreeHelper.GetParent(ancestor);
            Check(ancestor is not null, $"top hit belongs to {target.Name} {target.GetType().Name} at {point}");
            CarouselPointer.Enter(carousel, hit);
            typeof(HomePage).GetMethod("UpdatePreviewPointer", BindingFlags.NonPublic | BindingFlags.Instance)!
                .Invoke(page, [hit, false]);
        }

        foreach (int width in new[] { 500, 1080 })
        {
            double scale = page.XamlRoot.RasterizationScale;
            window.AppWindow.ResizeClient(new Windows.Graphics.SizeInt32(
                (int)Math.Round(width * scale), (int)Math.Round(760 * scale)));
            await Wait(() => Math.Abs(page.ActualWidth - width) < 2 && Grid.GetRow(thumbnails) == (width == 500 ? 2 : 0));
            page.UpdateLayout();
            await Task.Delay(150);
            var cards = Descendants<HomeSongItem>(thumbnails).ToArray();
            Check(cards.Length == 3, $"all three carousel tiles are realized at {width} DIP");
            Check(play.Focus(FocusState.Keyboard), "hero play action accepts keyboard focus");
            await Wait(() => carousel.NavigationActive);
            foreach (var arrow in new[] { previous, next })
            {
                CarouselPointer.Tab(window);
                await Task.Delay(120);
                Check(ReferenceEquals(FocusManager.GetFocusedElement(page.XamlRoot), arrow),
                    $"Tab reaches {arrow.Name} before leaving the hero at {width} DIP");
            }
            Check(cards[0].Focus(FocusState.Keyboard), "keyboard focus can leave navigation for a thumbnail");
            await Wait(() => !carousel.NavigationActive);
            Check(!timer.IsRunning && !next.IsTabStop, "keyboard focus on a thumbnail pauses only autoplay");
            refresh.Focus(FocusState.Keyboard);
            await Wait(() => timer.IsRunning);

            foreach (var card in cards)
            {
                MoveTo(slider);
                Check(carousel.NavigationActive && next.IsHitTestVisible && previous.IsHitTestVisible,
                    $"hero hover enables both arrows at {width} DIP");
                MoveTo(previous, 3);
                MoveTo(next, 29);
                Check(carousel.NavigationActive, "both protruding arrow edges retain navigation");
                int selection = carousel.SelectedIndex;
                MoveTo(card);
                Check(!carousel.NavigationActive && !next.IsHitTestVisible && !previous.IsHitTestVisible &&
                    !next.IsTabStop && !previous.IsTabStop && !timer.IsRunning,
                    $"tile {card.Tag} hides navigation and pauses autoplay at {width} DIP");
                await Wait(() => ReferenceEquals(home.PreviewSong, card.Tag));
                CarouselPointer.Exit(carousel);
                var visual = ElementCompositionPreview.GetElementVisual(preview);
                Check(preview.Visibility == Visibility.Visible && !card.IsHitTestVisible && !timer.IsRunning &&
                    !carousel.NavigationActive && carousel.SelectedIndex == selection &&
                    (!animations || visual.TryGetAnimationController("Scale") is not null),
                    $"the tile opens its animated preview and keeps autoplay paused after hit handoff at {width} DIP");
                await Task.Delay(300);
                typeof(HomePage).GetMethod("LeavePreview", BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(page, null);
                await Wait(() => home.PreviewSong is null);
                Check(timer.IsRunning && card.IsHitTestVisible && card.Opacity == 1,
                    "dismissing a tile preview restores its hit target and resumes autoplay");
            }
        }
    }

    private async Task CheckHoverPointerAsync(HomePage page, HomeViewModel home)
    {
        var scroll = (ScrollViewer)page.FindName("ContentScroll");
        var preview = (HomeSongPreview)page.FindName("SongPreview");
        var shelf = (RecommendationShelf)page.FindName("SongsShelf");
        ((FeaturedCarousel)page.FindName("Featured")).AutoShuffle = false;
        page.UpdateLayout();
        var cards = Descendants<HomeSongItem>(shelf).Take(2).ToArray();
        var source = cards[0];
        double top = source.TransformToVisual(scroll).TransformPoint(default).Y;
        scroll.ChangeView(null, Math.Max(0, top - 100), null, true);
        await Task.Delay(200);
        void Call(string name, params object?[] args) => typeof(HomePage).GetMethod(name,
            BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(page, args);
        void Move(FrameworkElement element, bool generated = false)
        {
            var point = element.TransformToVisual(null).TransformPoint(new Point(12, 12));
            var hit = VisualTreeHelper.FindElementsInHostCoordinates(point, page).First();
            Call("UpdatePreviewPointer", hit, generated);
        }
        var header = (Grid)page.FindName("HomeHeader");
        Move(source, generated: true);
        await Task.Delay(500);
        Check(home.PreviewSong is null, "layout-induced movement over a card cannot start a preview");
        Move(source);
        Move(header);
        await Task.Delay(500);
        Check(home.PreviewSong is null, "moving away during the delay cancels opening without a source exit event");

        Move(source);
        await Wait(() => home.PreviewSong is not null);
        var title = (TextBlock)preview.FindName("PreviewTitle");
        var visual = ElementCompositionPreview.GetElementVisual(title);
        bool animations = new Windows.UI.ViewManagement.UISettings().AnimationsEnabled;
        // These controllers belong to the running title animations.
        bool TitleAnimating() => visual.TryGetAnimationController("Translation") is not null &&
            visual.TryGetAnimationController("Scale") is not null;
        if (animations) Check(TitleAnimating(), "the title animates from the shelf label during expansion");
        await Task.Delay(300);
        Move(title);
        Move(header);
        await Task.Delay(550);
        Check(home.PreviewSong is null && source.Opacity == 1 && source.IsHitTestVisible,
            "leaving the preview restores its source even when the source exit was missed");

        Move(source);
        await Wait(() => home.PreviewSong is not null);
        await Task.Delay(300);
        Call("HandleScroll");
        if (animations) Check(TitleAnimating(), "the title returns to the original label during collapse");
        Call("UpdatePreviewPointer", title, true);
        await Task.Delay(280);
        Move(source, generated: true);
        await Task.Delay(500);
        Check(home.PreviewSong is null && source.Opacity == 1,
            "scrolling and generated re-entry during and after collapse cannot restore a preview");

        Move(source);
        await Wait(() => home.PreviewSong is not null);
        await Task.Delay(300);
        if (animations)
        {
            // 第二张卡片左边仍在展开层下，移到右半边才能真正命中它。
            var adjacent = cards[1].TransformToVisual(null).TransformPoint(new Point(145, 60));
            Call("UpdatePreviewPointer", VisualTreeHelper.FindElementsInHostCoordinates(adjacent, page).First(), false);
            await Task.Delay(50);
            Check(!preview.IsHitTestVisible && TitleAnimating(), "moving to an adjacent card starts the return animation");
            Move(source);
            Check(preview.IsHitTestVisible && !source.IsHitTestVisible && TitleAnimating(),
                "returning during a handoff reverses the title animation on the active panel");
            await Task.Delay(300);
            Check(ReferenceEquals(home.PreviewSong, source.Tag), "a reversed animation ignores the old close completion");
        }
        Call("UpdatePreviewPointer", cards[1], false);
        Move(header);
        await Task.Delay(750);
        Check(home.PreviewSong is null && cards.All(card => card.Opacity == 1 && card.IsHitTestVisible),
            "leaving a queued adjacent card cancels the handoff before the old animation finishes");

        Move(source);
        await Wait(() => home.PreviewSong is not null);
        preview.FocusActions();
        Check(ReferenceEquals(FocusManager.GetFocusedElement(page.XamlRoot), preview.FindName("PlayButton")),
            "a preview action has keyboard focus before Escape");
        Call("ClosePreviewFromKeyboard");
        await Wait(() => home.PreviewSong is null);
        var focused = FocusManager.GetFocusedElement(page.XamlRoot);
        Check(ReferenceEquals(focused, source) && source.FocusState == FocusState.Keyboard &&
            source.Opacity == 1 && source.IsHitTestVisible,
            $"Escape restores keyboard focus to the original card (focused: {focused?.GetType().Name})");

        Move(source);
        await Wait(() => home.PreviewSong is not null);
        preview.FocusActions();
        Call("ClosePreviewFromKeyboard");
        var refresh = (Button)page.FindName("RefreshButton");
        Check(refresh.Focus(FocusState.Keyboard), "keyboard focus moves during dismissal");
        await Wait(() => home.PreviewSong is null);
        Check(ReferenceEquals(FocusManager.GetFocusedElement(page.XamlRoot), refresh),
            "a pending close cannot steal keyboard focus from another control");

        Move(source);
        // Simulate the open timer firing while a viewport resize is awaiting layout.
        Check(ReferenceEquals(Field<FrameworkElement?>(page, "_hoverTarget"), source), "the card is pending before resize");
        scroll.Height = scroll.ActualHeight - 8;
        Call("OpenPreview");
        page.UpdateLayout();
        Check(home.PreviewSong is null && source.Opacity == 1 && source.IsHitTestVisible &&
            preview.Visibility == Visibility.Collapsed,
            "a synchronous resize during preview layout leaves the original card visible and clickable");
        scroll.ClearValue(FrameworkElement.HeightProperty);
        page.UpdateLayout();

        Move(source);
        var original = source.Tag;
        source.Tag = cards[1].Tag;
        await Task.Delay(500);
        Check(home.PreviewSong is null, "a recycled item cannot open a different song under a stationary pointer");
        source.Tag = original;
        Move(source);
        await Wait(() => home.PreviewSong is not null);
        Call("LeavePreview");
        await Task.Delay(550);
        Check(home.PreviewSong is null && source.IsHitTestVisible, "leaving the page releases the preview without another move");
    }
}
