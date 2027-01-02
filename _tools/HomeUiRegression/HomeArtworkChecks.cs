using System.Reflection;
using System.Runtime.InteropServices.WindowsRuntime;
using AnimatedWin2dControls.Impressionist;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Foundation;
using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.Utils;
using WinUIMusicPlayer.View;
using WinUIMusicPlayer.View.Controls;

internal sealed partial class HomePolishWindow
{
    private readonly List<WeakReference<MusicCoverControl>> _retiredCovers = [];
    private async Task CheckCoverCancellation()
    {
        string oldCache = AppSettings.MusicCoverCache;
        string cache = Path.Combine(_output, "cancel-cache");
        Directory.CreateDirectory(cache);
        var music = new Music { Id = 992231, Title = "cancelled decode", ImageHash = "cancelled-native" };
        ToolUtils.PrepareArtwork(music.Id);
        using var cancel = new CancellationTokenSource();
        cancel.Cancel();
        AppSettings.MusicCoverCache = cache;
        // Only this fixture's dedicated cache file is reset, allowing repeat runs with the same output name.
        string isolatedFile = CoverLoadQueue.GetThumbCachePath(music.ImageHash, 150);
        if (File.Exists(isolatedFile)) File.Delete(isolatedFile);
        bool cancelled = false;
        try
        {
            try { await CoverLoadQueue.EnqueueAsync(music, cancel.Token); }
            catch (OperationCanceledException) { cancelled = true; }
            string file = CoverLoadQueue.GetThumbCachePath(music.ImageHash, 150);
            long length = File.Exists(file) ? new FileInfo(file).Length : 0;
            Assert(cancelled && !File.Exists(file), $"cancelled decode remains cancelled and cannot publish a partial thumbnail (cancelled={cancelled}, bytes={length})");
            Assert(await CoverLoadQueue.EnqueueAsync(music, CancellationToken.None) is WriteableBitmap,
                "native decode created the initial thumbnail");
            byte[] original = await File.ReadAllBytesAsync(file);
            Assert(original.Length == 54 + 150 * 150 * 4, "native decode publishes a complete thumbnail");
            var pixels = await CoverThumbnail.TryReadAsync(file, 150, CancellationToken.None)
                ?? throw new InvalidOperationException("Cannot read the intact thumbnail.");
            using (var locked = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                try { await CoverThumbnail.WriteAsync(file, pixels, (source, target) => File.Move(source, target, true), CancellationToken.None); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
            byte[] afterFailure = await File.ReadAllBytesAsync(file);
            Assert(original.SequenceEqual(afterFailure)
                && Directory.GetFiles(Path.GetDirectoryName(file)!, "*.tmp").Length == 0,
                "a failed publish preserves the old readable cache and removes its temporary file");
            using var interrupted = new CancellationTokenSource();
            var fresh = new Music { Id = music.Id, ImageHash = "cancelled-in-flight", Path = "not-present.flac" };
            var inFlight = CoverLoadQueue.EnqueueAsync(fresh, interrupted.Token);
            interrupted.Cancel();
            bool inFlightCancelled = false;
            try { await inFlight; }
            catch (OperationCanceledException) { inFlightCancelled = true; }
            byte[] afterCancel = await File.ReadAllBytesAsync(file);
            Assert(inFlightCancelled && original.SequenceEqual(afterCancel) &&
                !File.Exists(CoverLoadQueue.GetThumbCachePath(fresh.ImageHash, 150))
                && Directory.GetFiles(Path.GetDirectoryName(file)!, "*.tmp").Length == 0,
                "cancellation after a decode starts preserves an existing thumbnail without leftover temporary files");
        }
        finally { AppSettings.MusicCoverCache = oldCache; }
    }
    private async Task PrepareHoverCheck()
    {
        _page!.CollapseDetail();
        await Wait(() => !_home.HasDetails);
        var scroll = (ScrollViewer)_page.FindName("ContentScroll");
        _page.UpdateLayout();
        var shelf = (RecommendationShelf)_page.FindName("SongsShelf");
        var source = Descendants<HomeSongItem>(shelf).First();
        double sourceTop = source.TransformToVisual(scroll).TransformPoint(new Point()).Y + scroll.VerticalOffset;
        scroll.ChangeView(null, Math.Max(0, sourceTop - 80), null, true);
        await Task.Delay(100);
        typeof(HomePage).GetMethod("SchedulePreview", BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(_page, [source]);
        await Wait(() => _home.PreviewSong is not null);
        await Task.Delay(260);
    }
    private async Task CheckHoverExit()
    {
        await PrepareHoverCheck();
        var preview = (HomeSongPreview)_page!.FindName("SongPreview");
        typeof(HomePage).GetMethod("BeginPreviewClose", BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(_page, null);
        await Wait(() => _home.PreviewSong is null);
        var visual = ElementCompositionPreview.GetElementVisual(preview);
        Assert(preview.Visibility == Visibility.Collapsed && visual.Opacity == 0,
            $"closed preview stays transparent instead of resetting to full-size visible content (opacity={visual.Opacity})");
    }
    private async Task CheckHoverWheel()
    {
        await PrepareHoverCheck();
        var preview = (HomeSongPreview)_page!.FindName("SongPreview");
        var scroll = (ScrollViewer)_page.FindName("ContentScroll");
        typeof(HomePage).GetMethod("Content_ViewChanging", BindingFlags.NonPublic | BindingFlags.Instance)!
            .Invoke(_page, [scroll, null]);
        Assert(_home.PreviewSong is not null && preview.Visibility == Visibility.Visible,
            "scroll callback retains the preview image while its real composition exit runs");
        await Wait(() => _home.PreviewSong is null);
    }
    private async Task CheckCoverCycles()
    {
        var cover = new MusicCoverControl { Width = 160, Height = 160, Music = _songs[0] };
        _retiredCovers.Add(new(cover));
        var host = new ContentControl { Content = cover, HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top };
        Grid.SetRow(host, 1);
        var events = new List<object>();
        void Record(string action) => events.Add(new { Action = action, cover.IsLoaded,
            ChildLoaded = ((Grid)cover.FindName("CoverPresentation")).IsLoaded,
            Source = ((Image)cover.FindName("CoverImage")).Source?.GetType().Name,
            Clip = ElementCompositionPreview.GetElementVisual((Grid)cover.FindName("CoverPresentation")).Clip?.GetType().Name,
            Load = typeof(VisibleCoverLoader).GetField("_load", BindingFlags.NonPublic | BindingFlags.Instance)!
                .GetValue(typeof(MusicCoverControl).GetField("_coverLoader", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(cover)) is not null });
        cover.Loaded += (_, _) => Record("loaded");
        cover.Unloaded += (_, _) => Record("unloaded");
        _root.Children.Add(host);
        try
        {
            for (int i = 0; i < 25; i++)
            {
                await Wait(() => cover.IsLoaded && ((Image)cover.FindName("CoverImage")).Source is not null);
                var visual = ElementCompositionPreview.GetElementVisual((FrameworkElement)cover.FindName("CoverPresentation"));
                Assert(visual.Clip is not null, "loaded cover retains rounding after actual reload " + i);
                host.Content = null;
                await Wait(() => !cover.IsLoaded);
                host.Content = cover;
            }
        }
        finally
        {
            Record("final");
            File.WriteAllText(Path.Combine(_output, "cover-cycle-events.json"), System.Text.Json.JsonSerializer.Serialize(events));
            host.Content = null;
            _root.Children.Remove(host);
        }
    }
}


internal sealed partial class RegressionApplication
{
    private async Task CheckRefreshArtworkAsync(Window window, HomePage page, WinUIMusicPlayer.ViewModel.HomeViewModel home, FeaturedCarousel carousel)
    {
        var hero = (MusicCoverControl)((HomeHeroCard)page.FindName("HomeHero")).FindName("Artwork");
        var shelf = (RecommendationShelf)page.FindName("SongsShelf");
        var items = (ItemsRepeater)shelf.FindName("Items");
        var viewport = (ScrollView)shelf.FindName("ShelfScroll");
        IEnumerable<MusicCoverControl> Tiles() => Descendants<HomeCarouselTile>(carousel)
            .Where(tile => tile.IsLoaded && tile.ActualWidth > 0 && tile.ActualHeight > 0)
            .Select(tile => (MusicCoverControl)tile.FindName("Artwork"));
        IEnumerable<HomeSongItem> RealizedCards()
        {
            for (int index = 0; index < items.ItemsSourceView.Count; index++)
                if (items.TryGetElement(index) is HomeSongItem item) yield return item;
        }
        IEnumerable<MusicCoverControl> VisibleCovers()
        {
            foreach (var card in RealizedCards())
            {
                double left = card.TransformToVisual(viewport).TransformPoint(default).X;
                if (card.ActualWidth > 0 && left < viewport.ViewportWidth && left + card.ActualWidth > 0)
                    yield return (MusicCoverControl)card.FindName("ShelfCover");
            }
        }
        static Image Current(MusicCoverControl cover) => (Image)cover.FindName("CoverImage");
        static bool Ready(MusicCoverControl cover) => Current(cover).Source is not null;
        static Image? Outgoing(MusicCoverControl cover) => ((Grid)cover.FindName("CurrentLayer")).Children
            .OfType<Image>().SingleOrDefault(image => image != Current(cover));
        static bool Settled(MusicCoverControl cover) => Outgoing(cover)?.Source is null &&
            ((Image)cover.FindName("PreviousImage")).Source is null;
        static bool Cleared(MusicCoverControl cover) => !Ready(cover) && Settled(cover);
        bool HeroSliding() => ((Grid)hero.FindName("PreviousLayer")).Opacity > 0;

        carousel.Move(-1);
        await Wait(() => Ready(hero) && Tiles().Any() && VisibleCovers().Any() && Tiles().Concat(VisibleCovers()).All(Ready));
        await Wait(() => !HeroSliding() && Tiles().Concat(VisibleCovers()).All(Settled));
        var originals = Tiles().Concat(VisibleCovers()).Distinct().ToDictionary(
            cover => cover, cover => (cover.Music, Current(cover).Source));
        Check(originals.Keys.All(cover => cover.EnableFadeTransition) && hero.EnableCarouselTransition,
            "The visible side and shelf artwork fade while the hero keeps its slide");
        bool WasRebound(MusicCoverControl cover) => originals.TryGetValue(cover, out var previous)
            && cover.Music is not null && !ReferenceEquals(cover.Music, previous.Music);
        var refresh = (Button)page.FindName("RefreshButton");
        bool sawHero = false;
        var faded = new HashSet<MusicCoverControl>();
        var animationsEnabled = new Windows.UI.ViewManagement.UISettings().AnimationsEnabled;
        var heroLayer = (Grid)hero.FindName("PreviousLayer");
        var heroToken = heroLayer.RegisterPropertyChangedCallback(UIElement.OpacityProperty, (_, _) => sawHero |= HeroSliding());
        var subscriptions = new List<(Image Image, long Token)>();
        try
        {
            foreach (var cover in originals.Keys)
            {
                var image = Current(cover);
                long token = image.RegisterPropertyChangedCallback(Image.SourceProperty, (_, _) =>
                {
                    var previous = originals[cover].Source;
                    if (image.Source is not null && ReferenceEquals(Outgoing(cover)?.Source, previous) &&
                        !ReferenceEquals(image.Source, previous))
                        faded.Add(cover);
                });
                subscriptions.Add((image, token));
            }
            var firstBatch = home.Songs;
            var firstHero = hero.Music;
            refresh.Command.Execute(refresh.CommandParameter);
            await Wait(() => !ReferenceEquals(firstBatch, home.Songs));
            await Wait(() => VisibleCovers().Any(WasRebound) && Tiles().Any(WasRebound));
            var changedCards = VisibleCovers().Where(WasRebound).ToArray();
            var changedTiles = Tiles().Where(WasRebound).ToArray();
            if (animationsEnabled)
            {
                // The new batch can select the same hero. Navigate to a different one to exercise its slide.
                if (ReferenceEquals(firstHero, hero.Music)) carousel.Move(1);
                await Wait(() => sawHero && changedCards.All(faded.Contains) && changedTiles.All(faded.Contains));
                Check(true, $"Hero slides and all {changedCards.Length} changed visible shelf covers and {changedTiles.Length} side covers fade from their own image");
            }
            else Check(!sawHero && faded.Count == 0, "A change of batch respects disabled system animations");
        }
        finally
        {
            heroLayer.UnregisterPropertyChangedCallback(UIElement.OpacityProperty, heroToken);
            foreach (var (image, token) in subscriptions) image.UnregisterPropertyChangedCallback(Image.SourceProperty, token);
        }
        var intermediateBatch = home.Songs;
        refresh.Command.Execute(refresh.CommandParameter);
        refresh.Command.Execute(refresh.CommandParameter);
        await Field<Task>(home, "_refreshTask");
        Check(!ReferenceEquals(home.Songs, intermediateBatch), "Repeated refresh publishes the latest batch");
        await Wait(() => Ready(hero) && Tiles().Any(Ready) && VisibleCovers().Any(Ready)
            && !HeroSliding() && Tiles().Concat(VisibleCovers()).All(Settled));
        Check(Settled(hero) && Tiles().Concat(VisibleCovers()).All(Settled),
            "Refreshed covers release outgoing images after settling");
        for (int i = 0; i < home.Songs.Count; i++)
            if (items.TryGetElement(i) is HomeSongItem item)
                Check(ReferenceEquals(item.Tag, home.Songs[i]) &&
                    ReferenceEquals(((MusicCoverControl)item.FindName("ShelfCover")).Music, home.Songs[i].Music) &&
                    Descendants<TextBlock>(item).Any(text => text.Text == home.Songs[i].Music.Title),
                    $"Shelf position {i} displays and opens the new song");

        var recycled = RealizedCards().Select(item => (MusicCoverControl)item.FindName("ShelfCover")).ToArray();
        shelf.ItemsSource = Array.Empty<WinUIMusicPlayer.ViewModel.HomeSong>();
        await Wait(() => recycled.All(Cleared));
        Check(true, $"Recycling releases both images for {recycled.Length} covers, including {recycled.Count(cover => cover.IsLoaded)} still loaded");

        shelf.ItemsSource = home.Songs;
        await Wait(() => VisibleCovers().Any() && VisibleCovers().All(Ready));
        Check(ReferenceEquals(((MusicCoverControl)((HomeSongItem)items.TryGetElement(0)).FindName("ShelfCover")).Music, home.Songs[0].Music),
            "Re-preparing the shelf uses the newest cover binding");

        var detaching = VisibleCovers().First();
        detaching.Music = home.Songs.First(song => !ReferenceEquals(song.Music, detaching.Music)).Music;
        window.Content = new Grid();
        await Wait(() => !detaching.IsLoaded && Cleared(detaching));
        Check(true, "Unloading with a pending request releases both images");

        await CheckFirstLoadFadeInAsync(window, home.Songs[0].Music, animationsEnabled);
    }

    private async Task CheckFirstLoadFadeInAsync(Window window, Music song, bool animationsEnabled)
    {
        var cover = new MusicCoverControl
        {
            Width = 160,
            Height = 160,
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Top,
            EnableFadeTransition = true
        };
        var image = (Image)cover.FindName("CoverImage");
        var placeholder = (FontIcon)cover.FindName("CoverPlaceholder");
        var host = new Grid();
        var originalContent = window.Content;
        var cache = AppSettings.MusicCoverCache;
        var gate = new TaskCompletionSource<byte[]?>(TaskCreationOptions.RunContinuationsAsynchronously);
        bool sawFadeAnimation = false;
        long token = image.RegisterPropertyChangedCallback(Image.SourceProperty, (_, _) =>
        {
            if (image.Source is null) return;
            // FadingCoverPresenter starts the composition batch immediately after assigning image.Source.
            cover.DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.High, () =>
            {
                var fade = typeof(MusicCoverControl).GetField("_fade", BindingFlags.NonPublic | BindingFlags.Instance)?.GetValue(cover);
                var motion = fade?.GetType().GetField("_motion", BindingFlags.NonPublic | BindingFlags.Instance)?.GetValue(fade);
                var batch = motion?.GetType().GetField("_batch", BindingFlags.NonPublic | BindingFlags.Instance)?.GetValue(motion);
                if (batch is not null && placeholder.Visibility == Visibility.Visible)
                    sawFadeAnimation = true;
            });
        });
        try
        {
            var raw = await ToolUtils.GetRawImage(song);
            AppSettings.MusicCoverCache = Path.Combine(cache, "first-fade-" + Guid.NewGuid().ToString("N"));
            ToolUtils.EditorCoverTarget = song;
            ToolUtils.EditorCoverRead = ct => gate.Task.WaitAsync(ct);
            host.Children.Add(cover);
            window.Content = host;
            await Wait(() => cover.IsLoaded && cover.ActualWidth >= 159 && cover.ActualHeight >= 159);
            Check(image.Source is null && placeholder.Visibility == Visibility.Visible,
                "Empty MusicCoverControl shows placeholder with non-zero parent bounds before first image load");
            cover.Music = song;
            await Task.Delay(50);
            gate.SetResult(raw);
            await Wait(() => image.Source is WriteableBitmap);
            if (animationsEnabled)
            {
                Check(sawFadeAnimation, "First cover load starts a composition fade-in from placeholder");
                await Wait(() => placeholder.Visibility == Visibility.Collapsed);
            }
            else
            {
                Check(!sawFadeAnimation && placeholder.Visibility == Visibility.Collapsed,
                    "First cover load respects disabled system animations");
            }
        }
        finally
        {
            gate.TrySetCanceled();
            image.UnregisterPropertyChangedCallback(Image.SourceProperty, token);
            ToolUtils.EditorCoverTarget = null;
            ToolUtils.EditorCoverRead = null;
            AppSettings.MusicCoverCache = cache;
            window.Content = originalContent;
        }
    }

    private async Task CheckPreviewArtworkAsync(HomeSongPreview preview, HomeSongItem source,
        Action<HomeSongItem> schedule, Action dismiss)
    {
        var small = (MusicCoverControl)source.FindName("ShelfCover");
        var large = (MusicCoverControl)preview.FindName("Artwork");
        var thumbnail = (Image)small.FindName("CoverImage");
        var image = (Image)large.FindName("CoverImage");
        var placeholder = (FontIcon)large.FindName("CoverPlaceholder");
        await Wait(() => thumbnail.Source is WriteableBitmap);
        var original = thumbnail.Source;
        var raw = await ToolUtils.GetRawImage(small.Music!);
        var cache = AppSettings.MusicCoverCache;
        var pending = new TaskCompletionSource<byte[]?>(TaskCreationOptions.RunContinuationsAsynchronously);
        int reads = 0;
        bool ShowingThumbnail() => ReferenceEquals(image.Source, original) && placeholder.Visibility == Visibility.Collapsed;
        try
        {
            // Isolate the new decode from disk and memory caches without removing the visible thumbnail.
            AppSettings.MusicCoverCache = Path.Combine(cache, Guid.NewGuid().ToString("N"));
            ToolUtils.EditorCoverTarget = small.Music;
            ToolUtils.EditorCoverRead = token =>
            {
                Interlocked.Increment(ref reads);
                return pending.Task.WaitAsync(token);
            };
            schedule(source);
            await Wait(() => preview.Visibility == Visibility.Visible && Volatile.Read(ref reads) > 0);
            Check(ShowingThumbnail(), "the opening frame uses the current thumbnail while the larger decode is pending");
            pending.SetResult(null);
            var loader = Field<VisibleCoverLoader>(large, "_coverLoader");
            await Wait(() => Field<object?>(loader, "_load") is null);
            Check(reads == 2 && ShowingThumbnail(), "a persistent miss retries once and leaves the thumbnail visible");
            dismiss();
            Check(image.Source is null && ReferenceEquals(thumbnail.Source, original) && source.Opacity == 1,
                "dismissing releases the borrowed image and restores the original card");

            reads = 0;
            schedule(source);
            await Wait(() => Volatile.Read(ref reads) == 1);
            dismiss();
            await Task.Delay(400);
            Check(reads == 1 && image.Source is null && source.Opacity == 1,
                "dismissing during a miss cancels the pending upgrade and cannot restart a hidden preview");

            var recovered = new TaskCompletionSource<byte[]?>(TaskCreationOptions.RunContinuationsAsynchronously);
            reads = 0;
            ToolUtils.EditorCoverRead = token => Interlocked.Increment(ref reads) == 1
                ? Task.FromResult<byte[]?>(null) : recovered.Task.WaitAsync(token);
            schedule(source);
            await Wait(() => Volatile.Read(ref reads) == 2);
            Check(ShowingThumbnail(), "a transient miss keeps the same artwork until recovery");
            recovered.SetResult(raw);
            await Wait(() => image.Source is WriteableBitmap && !ReferenceEquals(image.Source, original));
            Check(placeholder.Visibility == Visibility.Collapsed && source.Opacity == 0 && reads == 2,
                "the retry upgrades the same preview without another pointer entry");
        }
        finally
        {
            dismiss();
            pending.TrySetCanceled();
            ToolUtils.EditorCoverTarget = null;
            ToolUtils.EditorCoverRead = null;
            AppSettings.MusicCoverCache = cache;
        }
    }

    private async Task CheckHoverHandoffAsync(HomePage page, WinUIMusicPlayer.ViewModel.HomeViewModel home)
    {
        ((FeaturedCarousel)page.FindName("Featured")).AutoShuffle = false;
        var scroll = (ScrollViewer)page.FindName("ContentScroll");
        var shelf = (RecommendationShelf)page.FindName("SongsShelf");
        page.UpdateLayout();
        var sources = Descendants<HomeSongItem>(shelf).Take(2).ToArray();
        double top = sources[0].TransformToVisual(scroll).TransformPoint(new Point()).Y + scroll.VerticalOffset;
        scroll.ChangeView(null, Math.Max(0, top - 100), null, true);
        await Task.Delay(100);
        var preview = (HomeSongPreview)page.FindName("SongPreview");
        var first = (WinUIMusicPlayer.ViewModel.HomeSong)sources[0].Tag;
        var second = (WinUIMusicPlayer.ViewModel.HomeSong)sources[1].Tag;
        void Call(string name, params object?[] arguments) => typeof(HomePage)
            .GetMethod(name, BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(page, arguments);
        void Schedule(HomeSongItem card) => Call("SchedulePreview", card);
        async Task WaitOpen(WinUIMusicPlayer.ViewModel.HomeSong song)
        {
            await Wait(() => ReferenceEquals(home.PreviewSong, song) && preview.Visibility == Visibility.Visible);
            await Task.Delay(260);
        }

        await CheckPreviewArtworkAsync(preview, sources[0], Schedule, home.DismissPreview);

        // 重复移动应继续第一次悬停的倒计时，而不是不断把 400ms 推迟。
        Schedule(sources[0]);
        await Task.Delay(300);
        Schedule(sources[0]);
        await Task.Delay(250);
        Check(ReferenceEquals(home.PreviewSong, first), "moving within a card does not restart its hover delay");
        await WaitOpen(first);
        Check(preview.ActualWidth == 280 && ((TextBlock)preview.FindName("RecommendationReason")).Text == first.Reason,
            "small shelf preview uses 280px and retains the fourth recommendation reason row");
        Check(preview.TransformToVisual(scroll).TransformPoint(default).X >= 19,
            "the leftmost shelf preview reserves space for the side shadow");

        if (!new Windows.UI.ViewManagement.UISettings().AnimationsEnabled)
        {
            Schedule(sources[1]);
            await WaitOpen(second);
            Check(preview.IsHitTestVisible, "disabled animations still switch to an interactive target preview; animation-only checks skipped");
            home.DismissPreview();
            return;
        }

        // 原面板真实收起动画期间，重放旧面板进入与新卡片被短暂遮住的离开事件。
        Schedule(sources[1]);
        Check(!preview.IsHitTestVisible, "outgoing preview stops intercepting the target card's pointer input");
        Call("UpdatePreviewPointer", preview, true);
        Call("UpdatePreviewPointer", shelf, true);
        Check(Field<bool>(page, "_collapsingPreview")
            && ReferenceEquals(Field<FrameworkElement>(page, "_hoverTarget"), sources[1]),
            "animation-induced pointer transitions preserve the pending target instead of restoring the old preview");
        await WaitOpen(second);
        Check(preview.IsHitTestVisible && ReferenceEquals(preview.Song, second)
            && sources[0].Opacity == 1 && sources[1].Opacity == 0,
            "native close completion restores the old card and hides only the new source");

        // 真正离开目标必须取消请求，不能在已离开后弹出过期面板。
        Schedule(sources[0]);
        Call("UpdatePreviewPointer", shelf, false);
        await Wait(() => home.PreviewSong is null);
        await Task.Delay(450);
        Check(preview.Visibility == Visibility.Collapsed && sources[0].Opacity == 1 && sources[1].Opacity == 1,
            "leaving the pending card cancels its delayed preview");

        // 收起时返回原卡片应取消切换；旧 batch 的迟到完成不得清掉恢复后的面板。
        Schedule(sources[0]);
        await WaitOpen(first);
        Schedule(sources[1]);
        Schedule(sources[0]);
        await Task.Delay(250);
        Check(ReferenceEquals(home.PreviewSong, first) && preview.IsHitTestVisible && sources[0].Opacity == 0
            && !Field<bool>(page, "_collapsingPreview"),
            "returning to the original card restores it and rejects stale close completion");
        home.DismissPreview();

        scroll.ChangeView(null, 0, null, true);
        await Task.Delay(150);
        var familiar = (RecommendationShelf)page.FindName("FamiliarShelf");
        var edge = Descendants<HomeSongItem>(familiar)
            .Last(card => card.TransformToVisual(scroll).TransformPoint(default).X < scroll.ViewportWidth - 24);
        double y = edge.TransformToVisual(scroll).TransformPoint(default).Y;
        var layer = (Canvas)page.FindName("PreviewLayer");
        // 统一底色，直接比较视口最后两行的投影与远处背景，避免被下层封面颜色干扰。
        layer.Background = new Microsoft.UI.Xaml.Media.SolidColorBrush(Microsoft.UI.Colors.White);
        Schedule(edge);
        await WaitOpen((WinUIMusicPlayer.ViewModel.HomeSong)edge.Tag);
        double bottom = Canvas.GetTop(preview) + preview.ActualHeight;
        Check(y < scroll.ViewportHeight && y + edge.ActualHeight > bottom && edge.Opacity == 0,
            "a partially visible card below a bottom-clamped preview is fully hidden");
        var position = preview.TransformToVisual(scroll).TransformPoint(default);
        Check(scroll.ViewportHeight - position.Y - preview.ActualHeight >= 31
            && scroll.ViewportWidth - position.X - preview.ActualWidth >= 19,
            "the bottom-right preview reserves both the side and the longer downward shadow");
        var frame = WindowCapture.ReadFrame(WinUIMusicPlayer.App.MainWindow);
        var origin = scroll.TransformToVisual(null).TransformPoint(default);
        double scale = page.XamlRoot.RasterizationScale;
        int x = (int)Math.Round((origin.X + position.X + preview.ActualWidth / 2) * scale);
        int reference = (int)Math.Round((origin.X + 40) * scale);
        int row = (int)Math.Round((origin.Y + scroll.ViewportHeight) * scale) - 2;
        int Pixel(int column) => frame.Pixels[4 * (row * frame.Width + column)];
        Check(Pixel(reference) > 240 && Math.Abs(Pixel(x) - Pixel(reference)) <= 1,
            "the shadow fades back to the background before the scroll viewport clips it");
        Call("BeginPreviewClose");
        await Wait(() => home.PreviewSong is null);
        Check(edge.Opacity == 1, "closing at the viewport edge restores the full source card");
        layer.Background = null;

        Schedule(edge);
        await WaitOpen((WinUIMusicPlayer.ViewModel.HomeSong)edge.Tag);
        scroll.Height = 420;
        await Wait(() => home.PreviewSong is null);
        Check(edge.Opacity == 1 && edge.IsHitTestVisible, "a height-only viewport resize releases the old preview");
        scroll.Width = 220;
        await Task.Delay(250);
        var narrowSource = Descendants<HomeSongItem>(shelf).First();
        double narrowTop = narrowSource.TransformToVisual(scroll).TransformPoint(default).Y + scroll.VerticalOffset;
        scroll.ChangeView(null, Math.Max(0, narrowTop - 80), null, true);
        await Task.Delay(200);
        Schedule(narrowSource);
        await WaitOpen((WinUIMusicPlayer.ViewModel.HomeSong)narrowSource.Tag);
        var actions = (StackPanel)preview.FindName("Actions");
        var start = actions.TransformToVisual(preview).TransformPoint(default);
        var narrow = preview.TransformToVisual(scroll).TransformPoint(default);
        Check(narrow.X >= 11 && narrow.Y >= 11 && narrow.Y + preview.ActualHeight <= scroll.ViewportHeight - 31
            && start.X >= 0 && start.X + actions.ActualWidth <= preview.ActualWidth + 1
            && ((Border)preview.FindName("PanelRoot")).Translation.Z == 24,
            "the smallest hover viewport keeps the full action row inside a lower-elevation card");
        home.DismissPreview();
    }
}
