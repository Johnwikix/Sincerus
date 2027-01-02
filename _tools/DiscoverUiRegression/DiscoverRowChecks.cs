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
        CheckCardTextAlignment(shelf);
        var scroll = (ScrollViewer)shelf.FindName("ShelfScroll");
        var previous = (Button)shelf.FindName("PreviousButton");
        var next = (Button)shelf.FindName("NextButton");
        Log($"Shelf viewport={scroll.ViewportWidth}, max={scroll.ScrollableWidth}, offset={scroll.HorizontalOffset}, prev={previous.IsEnabled}, next={next.IsEnabled}, width={next.ActualWidth}");
        Check(scroll.HorizontalScrollBarVisibility == ScrollBarVisibility.Hidden &&
            scroll.VerticalScrollMode == ScrollMode.Disabled && scroll.IsVerticalScrollChainingEnabled &&
            scroll.HorizontalScrollMode == ScrollMode.Disabled &&
            scroll.ScrollableWidth > 0 && !previous.IsEnabled && next.IsEnabled && next.ActualWidth > 0,
            "D05 overflowing shelf starts with next only, leaves vertical scrolling to its parent and hides its bar");
        InvokeNativeButton(next);
        await UntilAsync(() => previous.IsEnabled && !next.IsEnabled, "D05 last shelf page");
        Check(Math.Abs(scroll.HorizontalOffset - scroll.ScrollableWidth) < 1, "D05 next reaches shelf end");
        InvokeNativeButton(previous);
        await UntilAsync(() => !previous.IsEnabled && next.IsEnabled, "D05 return to first shelf page");
        Check(scroll.HorizontalOffset < 1, "D05 previous reaches shelf start");
    }

    private void CheckCardTextAlignment(DiscoverShelf shelf)
    {
        // Recycled children are not necessarily in source order in the visual tree.
        var cards = Enumerable.Range(0, 2).Select(i => shelf.Rows?.TryGetElement(i))
            .OfType<FrameworkElement>().SelectMany(Visible).OfType<StackPanel>()
            .Where(panel => panel.Children.Count == 4 &&
            panel.Children[0] is Button && panel.Children[1] is TextBlock && panel.Children[2] is TextBlock &&
            panel.Children[3] is Grid && panel.ActualWidth > 0).ToArray();
        Check(cards.Length == 2, "D05 two realized track cards");
        var title = (TextBlock)cards[0].Children[1];
        var subtitle = (TextBlock)cards[0].Children[2];
        var shortText = (TextBlock)cards[1].Children[2];
        Check(Visible(cards[0]).OfType<TextBlock>().Count(t => t.Text == "VIP" ||
              t.Text.StartsWith("VIP · ", StringComparison.Ordinal)) == 1 &&
              !Visible(cards[1]).OfType<TextBlock>().Any(t => t.Text.StartsWith("VIP", StringComparison.Ordinal)),
              "D16 single VIP marker on the paid item in " + Scenario);
        string original = title.Text, artist = subtitle.Text, other = shortText.Text;
        try
        {
            title.Text = "A long song title that should be truncated on one line";
            subtitle.Text = "第一位歌手 / 第二位歌手 / 第三位歌手 / A very long artist credit";
            shortText.Text = "Solo";
            Root.UpdateLayout();
            double Top(int index) => cards[index].Children[3].TransformToVisual(shelf).TransformPoint(default).Y;
            Check(title.IsTextTrimmed && subtitle.IsTextTrimmed && Math.Abs(Top(0) - Top(1)) < 1,
                $"D05 one-line card action rows align at {Top(0)} and {Top(1)} DIP");
        }
        finally
        {
            title.Text = original;
            subtitle.Text = artist;
            shortText.Text = other;
            Root.UpdateLayout();
        }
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
        if (Model.IsLayoutActive)
        {
            foreach (var (button, row) in new[] { (heart, first), (otherHeart, second) })
            {
                var more = ((Grid)button.Parent).Children.OfType<Button>().Single(b => b.Flyout is MenuFlyout);
                var menu = (MenuFlyout)more.Flyout;
                menu.ShowAt(more);
                await UntilAsync(() => menu.IsOpen && menu.Items.Count != 0, "D05 open detail row actions");
                var download = menu.Items.OfType<MenuFlyoutItem>().Single(item => item.Command == Model.DownloadCommand);
                Check(download.IsEnabled && ReferenceEquals(download.CommandParameter, row),
                    "D05 custom album row offers download for this track");
                menu.Hide();
                await UntilAsync(() => !menu.IsOpen, "D05 close detail row actions");
                await DrainAsync();
            }
        }
        else
        {
            Check(BoundButton(Model.DownloadCommand, first).IsEnabled && BoundButton(Model.DownloadCommand, second).IsEnabled,
                "D05 standard rows offer download with and without an album link");
        }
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
