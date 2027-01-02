using System.Reflection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.Utils;
using WinUIMusicPlayer.View;
using WinUIMusicPlayer.View.Controls;
using WinUIMusicPlayer.ViewModel;

internal sealed partial class RegressionApplication
{
    private async Task CheckPreviewLayoutAsync(Window window, HomePage page, HomeViewModel home)
    {
        var carousel = (FeaturedCarousel)page.FindName("Featured");
        carousel.AutoShuffle = false;
        var scroll = (ScrollViewer)page.FindName("ContentScroll");
        var preview = (HomeSongPreview)page.FindName("SongPreview");
        var scale = page.XamlRoot.RasterizationScale;
        window.AppWindow.Resize(new Windows.Graphics.SizeInt32((int)(1160 * scale), (int)(740 * scale)));
        scroll.Width = 1105;
        scroll.Height = 420;
        await Wait(() => scroll.ViewportHeight == 420 && Math.Abs(scroll.ViewportWidth - 1105) < 1);
        var source = Descendants<HomeSongItem>((RecommendationShelf)page.FindName("FamiliarShelf")).First();
        double top = source.TransformToVisual(scroll).TransformPoint(default).Y + scroll.VerticalOffset;
        scroll.ChangeView(null, top - 50, null, true);
        await Task.Delay(180);
        var cover = (MusicCoverControl)source.FindName("ShelfCover");
        var origin = cover.TransformToVisual(null).TransformPoint(default);
        int left = (int)Math.Round(origin.X * scale);
        int upper = (int)Math.Round(origin.Y * scale);
        int size = (int)Math.Round(cover.ActualWidth * scale);
        await Wait(() => ((Image)cover.FindName("CoverImage")).Source is WriteableBitmap);
        await Task.Delay(320); // Let the thumbnail finish fading in before sampling its edges.
        var originalEdges = PreviewFrames.CoverEdges(WindowCapture.ReadFrame(window), left, upper, size);
        Check(originalEdges == (left, upper, left + size, upper + size), $"source cover edges {originalEdges}");
        void Call(string name, params object[] args) => typeof(HomePage)
            .GetMethod(name, BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(page, args);

        var title = (TextBlock)preview.FindName("PreviewTitle");
        var details = (StackPanel)preview.FindName("Details");
        title.Foreground = new SolidColorBrush(Microsoft.UI.Colors.Lime);
        foreach (var line in details.Children.OfType<TextBlock>().Skip(1))
            line.Foreground = new SolidColorBrush(Microsoft.UI.Colors.Blue);

        async Task InspectFrames(string direction, params float[] progress)
        {
            await CaptureFrames(direction, progress);

            // Force the projection to release its references between Resume and the next UI commit.
            // Closing a borrowed controller here used to leave a dead entry in dcompi's rebuild list.
            GC.Collect();
            GC.WaitForPendingFinalizers();
            var compositor = ElementCompositionPreview.GetElementVisual(preview).Compositor;
            await compositor.RequestCommitAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        }

        async Task CaptureFrames(string direction, float[] progress)
        {
            var controllers = PreviewFrames.Controllers(preview);
            try
            {
                Check(controllers[0] is not null && controllers[1] is not null,
                    $"{direction} has active scale and translation controllers");
                foreach (var controller in controllers) controller?.Pause();
                foreach (float position in progress)
                {
                    foreach (var controller in controllers)
                        if (controller is not null) controller.Progress = position;
                    await Task.Delay(100);
                    // Read compositor output. XAML layout coordinates do not include animated translations or clips.
                    var frame = WindowCapture.ReadFrame(window);
                    if (direction == "expand" ? position == 0 : position >= .999f)
                    {
                        var edges = PreviewFrames.CoverEdges(frame, left, upper, size);
                        Check(edges == originalEdges, $"{direction} cover edges {edges} match {originalEdges}");
                    }
                    int titleEnd = -1, firstLine = frame.Height;
                    for (int p = 0; p < frame.Pixels.Length; p += 4)
                    {
                        if (frame.Pixels[p + 2] > 100) continue;
                        if (frame.Pixels[p + 1] > 215 && frame.Pixels[p] < 100)
                            titleEnd = p / 4 / frame.Width;
                        if (frame.Pixels[p] > 220 && frame.Pixels[p + 1] < 100)
                            firstLine = Math.Min(firstLine, p / 4 / frame.Width);
                    }
                    Check(titleEnd >= 0 && titleEnd < firstLine && (direction != "expand" || position < .9f || firstLine < frame.Height),
                        $"{direction} {position:P0} title ends at y={titleEnd}, first visible body line starts at y={firstLine}");
                }
            }
            finally
            {
                // TryGetAnimationController borrows controllers still attached to the animations.
                // Resume them even if a frame check failed, and let the animations release them.
                foreach (var controller in controllers) controller?.Resume();
            }
        }

        Call("SchedulePreview", source);
        Call("OpenPreview");
        Check(home.PreviewSong is not null && source.ActualWidth == 160,
            $"real shelf preview at {scroll.ViewportWidth:F1} x {scroll.ViewportHeight:F1} DIP, scale {scale:P0}");
        bool animated = new Windows.UI.ViewManagement.UISettings().AnimationsEnabled;
        if (animated) await InspectFrames("expand", 0, .15f, .32f, .65f, .95f);
        await Task.Delay(300);
        Call("HandleScroll");
        if (animated) await InspectFrames("collapse", .12f, .45f, .8f, .999f);
        await Wait(() => home.PreviewSong is null);
        Check(source.Opacity == 1 && source.IsHitTestVisible, "scroll restores the original shelf item");

        Call("SchedulePreview", source);
        Call("HandleScroll");
        await Task.Delay(500);
        Check(home.PreviewSong is null && Field<FrameworkElement?>(page, "_hoverTarget") is null,
            "scroll cancels the pending preview");
        var visual = ElementCompositionPreview.GetElementVisual(preview);
        visual.Opacity = .5f;
        Call("HandleScroll");
        Check(visual.Opacity == .5f, "idle scrolling leaves the hidden visual untouched");
        visual.Opacity = 0;

        scroll.ChangeView(null, 0, null, true);
        await Task.Delay(250);
        var card = Descendants<HomeSongItem>(carousel).First(item => item.Content is HomeCarouselTile { IsPrimary: false });
        var small = Descendants<MusicCoverControl>(card).First();
        var large = (MusicCoverControl)preview.FindName("Artwork");
        var image = (Image)large.FindName("CoverImage");
        var thumbnail = (Image)small.FindName("CoverImage");
        await Wait(() => thumbnail.Source is WriteableBitmap { PixelWidth: 400 });
        var original = thumbnail.Source;
        // Scroll from a lower shelf to the carousel. Capture the first layout before any subsequent
        // Canvas movement can hide an offscreen measurement from this test.
        Check(Canvas.GetTop(preview) > scroll.ViewportHeight, "the previous preview position is now offscreen");
        double? initialTop = null;
        void OnLayout(object? sender, object args)
        {
            if (preview.Visibility == Visibility.Visible && large.ActualHeight > 0)
                initialTop ??= large.TransformToVisual(scroll).TransformPoint(default).Y;
        }
        preview.LayoutUpdated += OnLayout;
        try
        {
            Call("SchedulePreview", card);
            await Wait(() => initialTop.HasValue);
            Check(initialTop >= 0 && initialTop < scroll.ViewportHeight,
                $"the reused tile cover starts inside the viewport at y={initialTop:F2}");
        }
        finally { preview.LayoutUpdated -= OnLayout; }
        var loader = Field<VisibleCoverLoader>(large, "_coverLoader");
        var music = small.Music!;
        int RequestedSize() => CoverLoadQueue.GetPhysicalSize(large.ActualWidth, large.ActualHeight, scale, large.DecodePixelSize);
        // The shelf and tile share a preview. Wait for the tile's layout and the matching request together.
        await Wait(() => ReferenceEquals(home.PreviewSong, card.Tag) && ReferenceEquals(large.Music, music) &&
            large.ActualWidth > 0 && large.ActualHeight > 0 && Field<int>(loader, "_attemptedSize") == RequestedSize() &&
            Field<CoverRequest?>(loader, "_attempted") == CoverRequest.Capture(music) && Field<object?>(loader, "_load") is null);
        int requested = RequestedSize();
        Check(ReferenceEquals(original, image.Source) && large.ArtworkColor == small.ArtworkColor,
            $"tile {small.ActualWidth:F2} x {small.ActualHeight:F2} DIP reuses its 400px bitmap for {large.ActualWidth:F2} DIP preview");
        music.ImageHash += "-replacement";
        await Wait(() => image.Source is WriteableBitmap { PixelWidth: 400 } && !ReferenceEquals(original, image.Source));
        Check(true, "a new cover version replaces the borrowed bitmap even at the same size");

        ToolUtils.PrepareArtwork(music.Id, 1024, 1024);
        music.ImageHash += "-larger";
        await Wait(() => image.Source is WriteableBitmap bitmap && bitmap.PixelWidth == requested &&
            Field<CoverRequest?>(large, "_displayedVersion") == CoverRequest.Capture(music));
        large.DecodePixelSize = 1024;
        await Wait(() => image.Source is WriteableBitmap { PixelWidth: 1024 });
        Check(true, "a larger decode request still upgrades an open tile preview");
        home.DismissPreview();

        // A 400px tile is smaller than the requested preview on high-DPI displays. Also exercise
        // the exact match path with an empty cache so a redundant read cannot hide behind a hit.
        small.DecodePixelSize = 1024;
        await Wait(() => thumbnail.Source is WriteableBitmap { PixelWidth: 1024 });
        var cache = AppSettings.MusicCoverCache;
        int reads = 0;
        try
        {
            AppSettings.MusicCoverCache = Path.Combine(cache, Guid.NewGuid().ToString("N"));
            ToolUtils.EditorCoverTarget = music;
            ToolUtils.EditorCoverRead = _ =>
            {
                Interlocked.Increment(ref reads);
                return Task.FromResult<byte[]?>(null);
            };
            Call("SchedulePreview", card);
            await Wait(() => home.PreviewSong is not null && Field<CoverRequest?>(loader, "_attempted") == CoverRequest.Capture(music)
                && Field<int>(loader, "_attemptedSize") == 1024 && Field<object?>(loader, "_load") is null);
            Check(Volatile.Read(ref reads) == 0 && ReferenceEquals(thumbnail.Source, image.Source),
                "a matching thumbnail opens without another read or bitmap transition");
            // The cache hit can finish in the first frame. Keep the window alive through the native close batch.
            Call("HandleScroll");
            await Wait(() => home.PreviewSong is null && preview.Visibility == Visibility.Collapsed);
        }
        finally
        {
            home.DismissPreview();
            ToolUtils.EditorCoverTarget = null;
            ToolUtils.EditorCoverRead = null;
            AppSettings.MusicCoverCache = cache;
        }
    }
}
