using System.Diagnostics;
using System.Numerics;
using System.Runtime.CompilerServices;
using AnimatedWin2dControls.Controls;
using AnimatedWin2dControls.Interop;
using Microsoft.UI.Composition;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Graphics.Canvas.UI.Xaml;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.Xaml.Interactivity;
using WinUIMusicPlayer.Behaviors;
using WinUIMusicPlayer.Controls;
using WinUIMusicPlayer.Services.NavigationService;
using WinUIMusicPlayer.Utils;
using WinUIMusicPlayer.View;
using WinUIMusicPlayer.ViewModel;

namespace PlaybackHdrProbe;

public sealed partial class ProbeApp
{
    private static async Task CheckPlaybackOverlayAsync(Window window)
    {
        var model = new AppViewModel { DisplayedPlaybackMusic = new object(), IsFluidBackgroundEnabled = true, BackgroundShaderIndex = 2 };
        WinUIMusicPlayer.App.MainWindow = window;
        var content = new ContentControl
        {
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            VerticalContentAlignment = VerticalAlignment.Stretch
        };
        var slot = new Border { IsHitTestVisible = false };
        var host = new Grid { Visibility = Visibility.Collapsed, Children = { slot, content } };
        var browser = new PlaybackBrowseSurface();
        var cover = browser.Cover;
        model.LyricPageBackgroundHash = Path.Combine(AppContext.BaseDirectory, "Assets", "Album.png");
        var pixels = browser.Pixels;
        var fade = new FadeImageBehavior { ImageHash = model.LyricPageBackgroundHash, Duration = TimeSpan.FromSeconds(1) };
        Interaction.GetBehaviors(pixels).Add(fade);
        window.Content = new Grid { Children = { browser, host } };
        window.AppWindow.MoveAndResize(new(-10000, -10000, 1100, 780));
        window.AppWindow.Show(false);
        await WaitUntilAsync(() => window.Content.ActualSize.X > 0, "initial arrangement");

        await WaitUntilAsync(() => fade.CanPreview(model.LyricPageBackgroundHash), "playback bar artwork");
        var sourceBitmap = pixels.Source as SoftwareBitmapSource
            ?? throw new InvalidOperationException("Missing playback bar cover.");
        bool moved = false;
        bool anchored = false;
        long request = 0, started = 0, finished = 0, hidden = 0;
        int created = 0, completed = 0, revealed = 0;
        using var overlay = new PlaybackOverlay(content, Create, NullLogger<PlaybackOverlay>.Instance, browser, cover,
            () => fade.CanPreview(model.LyricPageBackgroundHash) ? pixels : null, host);
        PlayingDetailControl Create()
        {
            created++;
            return new PlayingDetailControl(model, slot);
        }

        void Open(int duration)
        {
            request = Stopwatch.GetTimestamp();
            moved = false;
            anchored = false;
            model.IsPlayingDetailVisible = true;
            overlay.Show(duration, () => completed++, () =>
            {
                finished = Stopwatch.GetTimestamp();
                browser.SetNavigation(Visibility.Collapsed);
                revealed++;
            }, () =>
            {
                started = Stopwatch.GetTimestamp();
                moved = overlay.IsMoving;
                var clip = ElementCompositionPreview.GetElementVisual(host).Clip;
                anchored = clip is CompositionGeometricClip;
                Console.WriteLine($"Entry {created}: wait={Stopwatch.GetElapsedTime(request, started).TotalMilliseconds:F1}ms clip={clip?.GetType().Name ?? "none"}");
            });
        }

        // MainPage restores the NavigationView immediately before Dismiss. Its
        // bound footer can still have the old layout during that same call.
        async Task CloseAsync(int duration, bool resize = false)
        {
            browser.SetNavigation(Visibility.Visible);
            model.IsPlayingDetailVisible = false;
            bool closed = false;
            overlay.Dismiss(duration, () =>
            {
                hidden = Stopwatch.GetTimestamp();
                closed = true;
            });
            if (duration > 0)
            {
                await WaitUntilAsync(() => overlay.IsMoving || closed, "dismissal start");
                if (resize) await ResizeAsync(1350, 980);
                await CheckAnchorsAsync("exit");
            }
            await WaitUntilAsync(() => closed && !overlay.IsMoving && host.Visibility == Visibility.Collapsed,
                "overlay returned to rest");
            CheckRest();
        }

        async Task ResizeAsync(int width, int height)
        {
            var before = browser.ActualSize;
            window.AppWindow.Resize(new(width, height));
            await WaitUntilAsync(() => browser.ActualSize != before && browser.ActualSize == host.ActualSize,
                "new viewport arranged");
        }

        bool ShowsThumbnail(PlayingDetailControl page) =>
            page.Cover.Content is Grid panel && panel.Children.OfType<ShadowImage>()
                .Any(image => ReferenceEquals(image.Source, sourceBitmap));

        async Task CheckAnchorsAsync(string operation)
        {
            var page = (PlayingDetailControl)content.Content;
            var scene = ElementCompositionPreview.GetElementVisual(host);
            var underlay = ElementCompositionPreview.GetElementVisual(browser);
            var thumbnail = ElementCompositionPreview.GetElementVisual(cover);
            await WaitUntilAsync(() => !overlay.IsMoving || Aligned(), operation);
            if (!overlay.IsMoving || !Aligned())
                throw new InvalidOperationException($"Missing or stale playback anchors during {operation} at {browser.ActualSize}.");

            bool Aligned()
            {
                if (browser.BarVisibility != Visibility.Visible || scene.Clip is not CompositionGeometricClip || thumbnail.Opacity != 0)
                    return false;
                var source = cover.TransformToVisual(browser).TransformPoint(new(cover.ActualWidth / 2, cover.ActualHeight / 2));
                var target = page.GetNavigationArtworkBounds(out bool presented);
                if (!presented && !ShowsThumbnail(page))
                    return false;
                return target.Width > 0 && target.Height > 0 &&
                    Vector2.Distance(new((float)source.X, (float)source.Y), new(underlay.CenterPoint.X, underlay.CenterPoint.Y)) < 1 &&
                    Vector2.Distance(new((float)(target.X + target.Width / 2), (float)(target.Y + target.Height / 2)),
                        new(scene.CenterPoint.X, scene.CenterPoint.Y)) < 1;
            }
        }

        async Task ReopenAsync(int width, int height, bool resizeDuringMotion = false, bool slowCover = false)
        {
            int before = completed;
            var release = slowCover ? new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously) : null;
            ToolUtils.RawCoverGate = release?.Task;
            try
            {
                window.AppWindow.Resize(new(width, height));
                Open(400);
                await WaitUntilAsync(() => overlay.IsMoving || completed > before, "reopen after resize");
                if (resizeDuringMotion) await ResizeAsync(1500, 850);
                await CheckAnchorsAsync("reopen after resize");
                await WaitUntilAsync(() => completed == before + 1, "resized playback revealed");
                if (slowCover && !ShowsThumbnail((PlayingDetailControl)content.Content))
                    throw new InvalidOperationException("Hiding the playback bar also hid its borrowed cover.");
            }
            finally
            {
                ToolUtils.RawCoverGate = null;
                release?.TrySetResult();
            }
            var page = (PlayingDetailControl)content.Content;
            if (slowCover)
                await WaitUntilAsync(() => page.Cover.IsCoverSettled(model.LyricPageBackgroundHash!) && !ShowsThumbnail(page),
                    "full cover replaced the borrowed thumbnail");
            Console.WriteLine($"Reopened at {host.ActualSize} shader={model.IsFluidBackgroundEnabled} lyrics={page.ViewModel.IsLyricsActive}");
            if (browser.BarVisibility != Visibility.Collapsed || page.ViewModel.IsLyricsActive !=
                (!model.IsFluidBackgroundEnabled && model.WindowBackgroundImagePath is null))
                throw new InvalidOperationException("Stale playback mode or footer visibility.");
            if (page.ViewModel.IsLyricsActive && page.StandaloneLyrics is not { IsActive: true, UseTransparentPresentation: true })
                throw new InvalidOperationException("Lyrics-only playback did not activate its transparent surface.");
            if (page.ViewModel.IsLyricsActive && (FindChild<CanvasAnimatedControl>(page.StandaloneLyrics!, "PART_Canvas") is not null
                || slot.Child is CanvasAnimatedControl { Paused: false } or CanvasAnimatedControl { Opacity: > 0 }))
                throw new InvalidOperationException("Lyrics-only playback kept an animated background.");
            await CloseAsync(280, resizeDuringMotion);
        }

        Open(400);
        await WaitUntilAsync(() => completed == 1 && content.Content is PlayingDetailControl { IsLoaded: true },
            "cold overlay");
        if (browser.IsHitTestVisible) throw new InvalidOperationException("Browser received input through playback.");
        var view = (PlayingDetailControl)content.Content;
        var canvas = slot.Child as CanvasAnimatedControl
            ?? throw new InvalidOperationException("Missing SDR renderer.");
        await WaitUntilAsync(() => view.SceneCoverPixelWidth > 0, "real scene artwork");
        var scene = new SceneFrames(view.BackgroundCanvas!);
        using (FrameEventSubscription.SubscribeUpdate(canvas, scene.Update))
        using (FrameEventSubscription.SubscribeDraw(canvas, scene.Draw))
        {
            await CloseAsync(280);
            for (int pass = 0; pass < 4; pass++)
            {
                await WaitUntilAsync(() => canvas.Paused, "hidden canvas paused");
                scene.Arm(pass == 3 ? 150 : 0);
                Open(400);
                await WaitUntilAsync(() => completed == pass + 2 && !canvas.Paused, "warm entrance");
                scene.Check($"warm {pass}", request, started, finished, pass == 3);

                long exit = Stopwatch.GetTimestamp();
                await CloseAsync(280);
                scene.Check("exit", exit, exit, hidden, false);
                if (!anchored) throw new InvalidOperationException("Missing warm entrance animation.");
            }

            await WaitUntilAsync(() => canvas.Paused, "paused before timeout");
            scene.Arm(450);
            long timeoutStart = Stopwatch.GetTimestamp();
            Open(400);
            await WaitUntilAsync(() => completed == 6, "frame timeout fallback");
            Console.WriteLine($"Timeout fallback after {Stopwatch.GetElapsedTime(timeoutStart, started).TotalMilliseconds:F1}ms");
            if (scene.DelayEnded || moved || started < timeoutStart || Stopwatch.GetElapsedTime(timeoutStart, started).TotalMilliseconds < 200)
                throw new InvalidOperationException("Animated a stalled frame.");
            int stalledCount = scene.Count;
            await WaitUntilAsync(() => scene.DelayEnded && scene.Count >= stalledCount + 2, "active frames after timeout");
            await CloseAsync(0);
        }

        if (created != 1 || revealed != 6) throw new InvalidOperationException("Warm activation count.");
        Open(400);
        await WaitUntilAsync(() => overlay.IsMoving, "interruptible entrance");
        await ResizeAsync(820, 990);
        await CheckAnchorsAsync("resized before reversal");
        await CloseAsync(280);
        if (completed != 7 || revealed != 6) throw new InvalidOperationException("Interrupted entrance callbacks.");

        void CheckRest()
        {
            if (browser.BarVisibility != Visibility.Visible || !host.IsHitTestVisible || !browser.IsHitTestVisible || host.Opacity != 1)
                throw new InvalidOperationException("Unexpected input or opacity after dismissal.");
            if (content.Content is PlayingDetailControl page && ShowsThumbnail(page))
                throw new InvalidOperationException("Thumbnail preview retained after dismissal.");
            foreach (var element in new FrameworkElement[] { host, browser, cover })
            {
                var visual = ElementCompositionPreview.GetElementVisual(element);
                if (visual.Clip != null || visual.Scale != Vector3.One || visual.CenterPoint != Vector3.Zero || visual.Opacity != 1)
                    throw new InvalidOperationException("Residual playback transform.");
            }
        }

        await WaitUntilAsync(() => content.Content is null, "expired control");
        if (!canvas.IsLoaded || !canvas.Paused || canvas.Opacity != 0)
            throw new InvalidOperationException("Expired page did not park its SDR surface.");
        Open(400);
        await WaitUntilAsync(() => completed == 8 && revealed == 7, "cold entrance after expiry");
        if (!ReferenceEquals(slot.Child, canvas) || canvas.Paused || canvas.Opacity != 1)
            throw new InvalidOperationException("Cold entrance replaced or failed to resume the SDR surface.");
        if (!anchored) throw new InvalidOperationException("Missing artwork motion after expiry.");
        await ResizeAsync(1250, 830);
        await CloseAsync(280);
        Open(400);
        await CloseAsync(0);
        if (created != 2 || completed != 9 || revealed != 7 || overlay.IsPreparingShow)
            throw new InvalidOperationException("Entry cancellation failed.");
        Open(0);
        await WaitUntilAsync(() => completed == 10 && revealed == 8, "motion-free return after cancellation");
        if (moved) throw new InvalidOperationException("Unexpected animation with zero duration.");
        await CloseAsync(0);
        // Resize and open in the same turn, before the parked page can remeasure.
        await ReopenAsync(1870, 1180);
        await ReopenAsync(720, 970);
        model.IsFluidBackgroundEnabled = false;
        // A cold lyrics-only page has no NowPlaying canvas yet. Reopening it
        // in shader mode has to wait for the newly loaded Win2D host.
        await WaitUntilAsync(() => content.Content is null, "expire before lyrics-only activation");
        await ReopenAsync(1540, 860, slowCover: true);
        await ReopenAsync(830, 780, resizeDuringMotion: true);
        model.IsFluidBackgroundEnabled = true;
        await ReopenAsync(1250, 830);
        model.IsFluidBackgroundEnabled = false;
        model.WindowBackgroundImagePath = Path.Combine(AppContext.BaseDirectory, "Assets", "default_cover_black.png");
        await ReopenAsync(1000, 800);
        model.WindowBackgroundImagePath = null;
        await ReopenAsync(1280, 900);
        overlay.Dispose();
        if (content.Content is not null) throw new InvalidOperationException("Shutdown retained content.");
        slot.Child = null;
        canvas.RemoveFromVisualTree();
        fade.Enable = false;
        Interaction.GetBehaviors(pixels).Remove(fade);
        Console.WriteLine("PASS cold, warm, paused, expired, cancelled, disabled motion, resize, delayed artwork, all backgrounds, shutdown");
    }

    // Draw events alone include busy or uninitialized scenes. Count only draws
    // reaching DrawBackground after an update, without replacing the real cover.
    private sealed class SceneFrames(NowPlayingCanvas canvas)
    {
        private readonly long[] _times = new long[4096];
        private int _count, _delayFirstUpdate, _updates, _lastDrawn;
        private long _delayEnd;

        public int Count => Volatile.Read(ref _count);
        public bool DelayEnded => Volatile.Read(ref _delayEnd) != 0;

        public void Arm(int delay)
        {
            _delayEnd = 0;
            Volatile.Write(ref _delayFirstUpdate, delay);
        }

        public void Update(TimeSpan elapsed)
        {
            int delay = Interlocked.Exchange(ref _delayFirstUpdate, 0);
            if (delay != 0)
            {
                Thread.Sleep(delay);
                Volatile.Write(ref _delayEnd, Stopwatch.GetTimestamp());
            }
            _updates++;
        }

        [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_frameCounter")]
        private static extern ref long FrameCounter(NowPlayingCanvas canvas);
        private long _previousFrame = FrameCounter(canvas);

        public void Draw(CanvasDrawContext session)
        {
            long current = FrameCounter(canvas);
            if (current == _previousFrame) return;
            _previousFrame = current;
            if (_updates != _lastDrawn && _count < _times.Length)
            {
                _lastDrawn = _updates;
                _times[_count] = Stopwatch.GetTimestamp();
                Volatile.Write(ref _count, _count + 1);
            }
        }

        public void Check(string label, long request, long start, long end, bool slow)
        {
            var frames = _times.Take(Volatile.Read(ref _count)).Where(t => t >= start && t < end).ToArray();
            var ticks = frames.Prepend(start).Append(end).ToArray();
            double maxGap = ticks.Zip(ticks.Skip(1), (a, b) => Stopwatch.GetElapsedTime(a, b).TotalMilliseconds).Max();
            double duration = Stopwatch.GetElapsedTime(start, end).TotalMilliseconds;
            double first = Stopwatch.GetElapsedTime(start, ticks[1]).TotalMilliseconds;
            Console.WriteLine($"{label}: wait={Stopwatch.GetElapsedTime(request, start).TotalMilliseconds:F1}ms motion={duration:F1}ms updated scenes={frames.Length} first={first:F1}ms maxGap={maxGap:F1}ms");
            if (slow && (Volatile.Read(ref _delayEnd) < request || _delayEnd > start))
                throw new InvalidOperationException("Entrance did not wait for delayed first update.");
            if (frames.Length < 3 || maxGap > duration * .5)
                throw new InvalidOperationException($"Playback scene stalled during {label}.");
        }
    }
}
