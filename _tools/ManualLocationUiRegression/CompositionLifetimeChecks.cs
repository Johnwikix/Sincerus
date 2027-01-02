#if LIBRARY_COVER_CHECK
using System.Reflection;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Markup;
using Microsoft.UI.Xaml.Media;
using WinUIMusicPlayer.Helper;
using WinUIMusicPlayer.Model;

internal sealed partial class TestWindow
{
    private async Task CheckAnimationReentry()
    {
        var source = new Border { Width = 20, Height = 20, Background = new SolidColorBrush(Colors.Blue) };
        var target = new Border { Width = 20, Height = 20, Background = new SolidColorBrush(Colors.Red) };
        var owner = new StackPanel { Children = { source, target } };
        _root.Children.Add(owner);
        using var scope = new ConnectedAnimationScope(owner, "CoverReentry");
        try
        {
            await Wait(() => source.IsLoaded && source.ActualWidth > 0 && target.ActualWidth > 0);
            var destination = typeof(ConnectedAnimationScope).GetField("_target",
                BindingFlags.Instance | BindingFlags.NonPublic)!;
            bool changed = false;
            bool resolved = false;
            void CancelDuringLayout(object sender, SizeChangedEventArgs args)
            {
                source.SizeChanged -= CancelDuringLayout;
                changed = true;
                scope.Cancel();
            }

            Check(scope.Prepare(source), "prepare a real cover animation before layout");
            source.SizeChanged += CancelDuringLayout;
            source.Width += 4;
            scope.StartDeferred(() =>
            {
                resolved = true;
                return target;
            });
            await Wait(() => changed);
            await Task.Yield();
            Check(!resolved && destination.GetValue(scope) is null,
                "canceling during layout skips target lookup and leaves no stale target");

            Check(scope.Prepare(source), "prepare a new cover animation after layout cancellation");
            bool replaced = false;
            scope.StartDeferred(() =>
            {
                replaced = scope.Prepare(source);
                return target;
            });
            await Wait(() => replaced);
            Check(destination.GetValue(scope) is null, "replacing an animation during target lookup does not reattach the old target");
            int completions = 0;
            scope.StartNow(target, () => completions++);
            owner.Children.Remove(target);
            await Wait(() => completions != 0);
            await ElementCompositionPreview.GetElementVisual(source).Compositor.RequestCommitAsync();
            Check(completions == 1 && destination.GetValue(scope) is null, "the replacement releases the departing target and completes once");
        }
        finally
        {
            _root.Children.Remove(owner);
        }
    }

    private async Task<WeakReference> CheckRenderWaitReentry()
    {
        var page = (Page)XamlReader.Load("""
            <Page xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation"
                  xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml">
                <Grid>
                    <ContentControl x:Name="MusicDetailsSource" />
                    <ContentControl x:Name="MusicDetailsOverlay" Visibility="Collapsed" />
                </Grid>
            </Page>
            """);
        var frame = new ContentControl { Content = page, Width = 180, Height = 180 };
        _root.Children.Add(frame);
        using var presenter = new MusicDetailsPresenter(frame);
        try
        {
            await Wait(() => page.IsLoaded && frame.ActualWidth > 0);
            bool replaced = false;
            void Replace(object sender, SizeChangedEventArgs args)
            {
                frame.SizeChanged -= Replace;
                replaced = presenter.Show(new MusicDetailsRequest(_all[1], null));
            }
            frame.SizeChanged += Replace;
            frame.Width += 10;
            Check(presenter.Show(new MusicDetailsRequest(_all[0], null)) && replaced,
                "layout opens a replacement details view synchronously");
            var overlay = (ContentControl)page.FindName("MusicDetailsOverlay");
            await Wait(() => overlay.IsHitTestVisible);
            var details = presenter.CurrentDetails!;
            Check(ReferenceEquals(details.Music, _all[1]), "replacement details reached the interactive frame");
            int frames = 0;
            void OnRendering(object? sender, object args) => frames++;
            CompositionTarget.Rendering += OnRendering;
            try
            {
                await Wait(() => frames >= 4);
                Check(details.HeaderFocusRequests == 1,
                    $"replacement details focus exactly once across subsequent frames (actual count {details.HeaderFocusRequests})");
                int closed = 0;
                Check(presenter.Back(() => closed++), "return from replacement details");
                await Wait(() => closed == 1);
                Check(!presenter.IsOpen && overlay.Content is null, "ordinary return releases the overlay");
                Check(presenter.Show(new MusicDetailsRequest(_all[0], null)), "open details before cancellation");
                var canceled = presenter.CurrentDetails!;
                presenter.Dismiss();
                int start = frames;
                await Wait(() => frames >= start + 3);
                Check(closed == 1 && canceled.HeaderFocusRequests == 0 && overlay.Content is null,
                    "canceling a pending render cannot reopen or focus dismissed details");
            }
            finally
            {
                CompositionTarget.Rendering -= OnRendering;
            }
            return new WeakReference(presenter);
        }
        finally
        {
            _root.Children.Remove(frame);
        }
    }

    private async Task CheckCompositionLifetime()
    {
        var released = await CheckRenderWaitReentry();
        for (int round = 0; round < 6 && released.IsAlive; round++)
        {
            await ElementCompositionPreview.GetElementVisual(_root).Compositor.RequestCommitAsync();
            await Task.Delay(40);
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
        }
        Check(!released.IsAlive, "a replaced render wait must not keep the disposed details presenter alive");
        await CheckAnimationReentry();
    }
}
#endif
