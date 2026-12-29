using System.Reflection;
using CommunityToolkit.Mvvm.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Automation.Provider;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using WinUIMusicPlayer.View.Controls;

internal sealed partial class TestApp
{
    private static void InvokeNativeButton(Button button)
    {
        var peer = FrameworkElementAutomationPeer.CreatePeerForElement(button) ?? new ButtonAutomationPeer(button);
        ((IInvokeProvider)peer.GetPattern(PatternInterface.Invoke)).Invoke();
    }

    // Recycled templates can remain loaded outside the viewport after a layout switch.
    private DiscoverShelf TrackShelf() =>
        Visible(Page).OfType<DiscoverShelf>().Single(s =>
            s.Rows?.ItemsSourceView?.Count == 8 && s.TransformToVisual(Page).TransformPoint(default).X >= 0 &&
            s.TransformToVisual(Page).TransformPoint(default).Y >= 0);

    private async Task CheckShelfPagingAsync()
    {
        await DrainAsync();
        var shelf = TrackShelf();
        var scroll = (ScrollView)shelf.FindName("ShelfScroll");
        var previous = (Button)shelf.FindName("PreviousButton");
        var next = (Button)shelf.FindName("NextButton");
        Log($"Shelf viewport={scroll.ViewportWidth}, max={scroll.ScrollableWidth}, offset={scroll.HorizontalOffset}, prev={previous.IsEnabled}, next={next.IsEnabled}, width={next.ActualWidth}");
        Check(scroll.HorizontalScrollBarVisibility == ScrollingScrollBarVisibility.Hidden &&
            scroll.IgnoredInputKinds.HasFlag(ScrollingInputKinds.MouseWheel) &&
            scroll.HorizontalScrollMode == ScrollingScrollMode.Disabled &&
            scroll.ScrollableWidth > 0 && !previous.IsEnabled && next.IsEnabled && next.ActualWidth > 0,
            "D05 overflowing shelf starts with next only, ignores the mouse wheel and hides its bar");
        InvokeNativeButton(next);
        await UntilAsync(() => previous.IsEnabled && !next.IsEnabled, "D05 last shelf page");
        Check(Math.Abs(scroll.HorizontalOffset - scroll.ScrollableWidth) < 1, "D05 next reaches shelf end");
        InvokeNativeButton(previous);
        await UntilAsync(() => !previous.IsEnabled && next.IsEnabled, "D05 return to first shelf page");
        Check(scroll.HorizontalOffset < 1, "D05 previous reaches shelf start");
    }

    private async Task CheckDiscoverRowsAsync()
    {
        var first = Model.DetailTracks[0];
        var second = Model.DetailTracks[1];
        var primary = BoundButton(Model.PrimaryItemActionCommand, first);
        var surface = (Panel)primary.Parent;
        Check(DiscoverItemInput.GetIsSurface(surface) && surface.IsDoubleTapEnabled &&
            surface.IsTapEnabled, "D05 live row has both gesture handlers enabled");
        var title = Visible(surface).OfType<TextBlock>().First(t => t.Text == first.Title);
        var time = Visible(surface).OfType<TextBlock>().Single(t => t.Text == first.DurationText);
        var other = BoundButton(Model.PrimaryItemActionCommand, second);
        var otherTime = Visible(other.Parent).OfType<TextBlock>().Single(t => t.Text == second.DurationText);
        var heart = BoundButton(Model.ToggleFavoriteOrPinCommand, first);
        var otherHeart = BoundButton(Model.ToggleFavoriteOrPinCommand, second);
        double X(FrameworkElement element) => element.TransformToVisual(Page).TransformPoint(default).X;
        Check(!first.CanOpenAlbum && second.CanOpenAlbum && Math.Abs(X(heart) - X(otherHeart)) < 1 &&
            Math.Abs(X(time) + time.ActualWidth - X(otherTime) - otherTime.ActualWidth) < 1,
            "D05 action columns and duration edges align across missing album and hour-long rows");
        Check(heart.Content is FontIcon { Foreground: SolidColorBrush brush } && brush.Color == Microsoft.UI.Colors.Red,
            "D05 favorite uses library red");
        Check(primary.ActualWidth == 44 && X(title) > X(primary) + primary.ActualWidth,
            "D05 primary button covers artwork only");
        // Check the released gesture dispatcher on realized elements without starting a device.
        var route = typeof(DiscoverItemInput).GetMethod("Invoke", BindingFlags.NonPublic | BindingFlags.Static)!;
        bool Gesture(object source, bool twice) => (bool)route.Invoke(null, [surface, source, twice])!;
        var command = primary.Command;
        int plays = 0;
        primary.Command = new RelayCommand<object>(item =>
        {
            Check(ReferenceEquals(item, first), "D05 exact track occurrence");
            plays++;
        });
        try
        {
            Check(!Gesture(title, false) && plays == 0, "D05 single tap on title does not play");
            Check(Gesture(title, true) && plays == 1, "D05 double tap on title plays once");
            Check(!Gesture(primary.Content, true) && plays == 1, "D05 artwork event cannot trigger row playback");
            InvokeNativeButton(primary);
            await UntilAsync(() => plays == 2, "D05 single native cover invocation plays once");
        }
        finally { primary.Command = command; }
    }
}
