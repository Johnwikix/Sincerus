using System.Reflection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;
using WinUIMusicPlayer.View;
using WinUIMusicPlayer.View.Controls;
using WinUIMusicPlayer.ViewModel;

internal sealed partial class RegressionApplication
{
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
        bool TitleAnimating()
        {
            using var translation = visual.TryGetAnimationController("Translation");
            using var scale = visual.TryGetAnimationController("Scale");
            return translation is not null && scale is not null;
        }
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
