using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using WinUIMusicPlayer.View.Controls;
using WinUIMusicPlayer.ViewModel.Pages;

internal sealed partial class TestApp
{
    // The offscreen window has no desktop pointer. Feed realized covers to the production
    // pointer handler, then wait for its real dispatcher timer, layout and composition batch.
    private async Task<HomeSongPreview> CheckPreviewAsync(DiscoverItemViewModel item, bool card)
    {
        var button = BoundButton(Model.PrimaryItemActionCommand, item);
        var cover = Visible(button).OfType<MusicCoverControl>().Single();
        var preview = (HomeSongPreview)Page.FindName("SongPreview");
        var layer = (Canvas)Page.FindName("PreviewLayer");
        Log($"D14 card={card} layout={Model.IsLayoutActive} cover={cover.TransformToVisual(Page).TransformPoint(default)} " +
            $"layer={layer.ActualWidth}x{layer.ActualHeight}");
        Invoke(Page, "UpdatePreviewPointer", cover, false);
        Check(preview.Visibility == Visibility.Collapsed, "D14 no immediate preview");
        await UntilAsync(() => preview.Visibility == Visibility.Visible, "D14 hover preview opened");
        var visual = ElementCompositionPreview.GetElementVisual(preview);
        Check(!new Windows.UI.ViewManagement.UISettings().AnimationsEnabled || visual.TryGetAnimationController("Scale") != null,
            "D14 shared home preview expansion follows system motion");
        var source = card ? (FrameworkElement)button.Parent : button;
        var artwork = (MusicCoverControl)preview.FindName("Artwork");
        var title = (TextBlock)preview.FindName("PreviewTitle");
        var actions = Visible(preview).OfType<Button>().ToArray();
        Check(!source.IsHitTestVisible && source.Opacity == 0 && ReferenceEquals(artwork.Music, item.PreviewMusic) &&
            title.Text == item.Title && Canvas.GetTop(preview) >= 0 && Canvas.GetLeft(preview) >= 0 &&
            Canvas.GetTop(preview) + preview.ActualHeight <= layer.ActualHeight &&
            Canvas.GetLeft(preview) + preview.ActualWidth <= layer.ActualWidth,
            "D14 preview uses the original cover and stays within the page");
        Check(actions.All(b => ReferenceEquals(b.CommandParameter, item)) &&
            actions.Any(b => b.Command == item.PrimaryActionCommand) &&
            actions.Any(b => b.Command == item.ToggleFavoriteOrPinCommand) &&
            actions.Any(b => b.Command == item.PlayNextCommand) &&
            actions.Any(b => b.Command == item.AddToPlaylistCommand) == item.CanAddToPlaylist,
            "D14 actions belong to the exact occurrence and respect live station capabilities");
        Invoke(Page, "UpdatePreviewPointer", actions[0], false);
        await Task.Delay(310);
        Check(preview.Visibility == Visibility.Visible, "D14 handoff to preview actions preserves the card");
        return preview;
    }

    private async Task CheckSearchPreviewAsync(IReadOnlyList<DiscoverItemViewModel> rows)
    {
        var artist = BoundButton(Model.PrimaryItemActionCommand, rows[2]);
        var preview = (HomeSongPreview)Page.FindName("SongPreview");
        Invoke(Page, "UpdatePreviewPointer", artist, false);
        Invoke(Page, "UpdatePreviewPointer", BoundButton(Model.PrimaryItemActionCommand, rows[0]), true);
        await Task.Delay(460);
        Check(preview.Visibility == Visibility.Collapsed, "D14 collection and generated moves ignored");
        foreach (var item in new[] { rows[3], rows[1] })
        {
            var primary = BoundButton(Model.PrimaryItemActionCommand, item);
            await CheckPreviewAsync(item, card: false);
            Invoke(Page, "LeavePreview");
            await UntilAsync(() => preview.Visibility == Visibility.Collapsed, "D14 leave contracts preview");
            Check(primary.IsHitTestVisible && primary.Opacity == 1 &&
                ((MusicCoverControl)preview.FindName("Artwork")).Music == null,
                "D14 restored original hit target and released preview music");
        }
    }
}
