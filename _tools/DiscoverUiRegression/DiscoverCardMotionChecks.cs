using System.Numerics;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Windows.UI.ViewManagement;
using WinUIMusicPlayer.Helper.Animations;
using WinUIMusicPlayer.View.Controls;

internal sealed partial class TestApp
{
    private async Task CheckCardMotionAsync()
    {
        // Use the published tracker without moving the user's pointer.
        var motion = Page.GetType().GetField("_cardMotion", InstanceMembers)!.GetValue(Page)!;
        bool animations = new UISettings().AnimationsEnabled;
        var item = Model.IsInSearchMode ? GroupA.Items[0] : Model.BrowseSections[0].Items[0];
        var primary = BoundButton(Model.PrimaryItemActionCommand, item);
        var card = (StackPanel)primary.Parent;
        var rows = (ItemsRepeater)card.Parent;
        var visual = ElementCompositionPreview.GetElementVisual(card);
        var button = ElementCompositionPreview.GetElementVisual(primary);
        bool Scaling() => visual.TryGetAnimationController("Scale") != null;
        bool Resting() => visual.Scale == Vector3.One && !Scaling();

        Check(DiscoverItemInput.GetIsSurface(card) && !item.IsPlayable && primary.IsEnabled &&
            !FluentAnimation.GetUsePointerOver(primary), "D05 enabled collection card owns hover without a second lift");
        Invoke(motion, "Leave");
        await UntilAsync(Resting, "D05 initial card rest");
        try
        {
            primary.IsEnabled = false;
            Invoke(motion, "Enter", card);
            Check(Resting(), "D05 disabled cover does not advertise an action");
        }
        finally { primary.IsEnabled = true; }

        Invoke(motion, "Enter", card);
        Check(Scaling() == animations && button.TryGetAnimationController("Scale") == null,
            $"D05 collection scale follows motion setting {animations} on {rows.Layout.GetType().Name}");
        if (animations)
            await UntilAsync(() => Math.Abs(visual.Scale.X - 1.042f) < .001f && visual.Scale.X == visual.Scale.Y,
                "D05 cover and title reach the local grid scale");
        Invoke(motion, "Leave");
        // A completed animation can keep its controller until StopAnimation during recycling.
        await UntilAsync(() => visual.Scale == Vector3.One, "D05 whole card settles");
        Check(visual.Scale == Vector3.One, $"D05 whole card settles at 1 (controller retained: {Scaling()})");
        Invoke(motion, "Enter", card);
        Invoke(motion, "Leave");
        Invoke(motion, "Enter", card);
        int index = rows.GetElementIndex(card);
        Invoke(Page, "RecycleItem", card);
        Check(index >= 0 && Resting(), "D05 recycle stops in-flight scale after rapid re-entry");
        Invoke(Page, "TrackRow", rows, card, index);
        if (Model.IsInSearchMode) return;

        var track = (StackPanel)TrackShelf().Rows!.TryGetElement(0);
        var play = (Button)track.Children[0];
        var surface = ElementCompositionPreview.GetElementVisual(track);
        Invoke(motion, "Enter", track);
        Check((surface.TryGetAnimationController("Scale") != null) == animations &&
              !FluentAnimation.GetUsePointerOver(play), "D05 track shelf scales once with no button offset");
        if (animations)
            await UntilAsync(() => surface.Scale.X > 1.01f, "D05 track card grows");
        Invoke(motion, "Leave");
        await UntilAsync(() => surface.Scale == Vector3.One,
            "D05 track card settles after exit");
    }
}
