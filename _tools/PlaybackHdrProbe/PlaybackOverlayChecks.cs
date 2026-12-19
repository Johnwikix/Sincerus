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
using WinUIMusicPlayer.Services.NavigationService;
using WinUIMusicPlayer.View;
using WinUIMusicPlayer.ViewModel;

namespace PlaybackHdrProbe;

public sealed partial class ProbeApp
{
    private static async Task CheckPlaybackOverlayAsync(Window window)
    {
        var model = new AppViewModel { DisplayedPlaybackMusic = new object(), IsFluidBackgroundEnabled = true, BackgroundShaderIndex = 2 };
        WinUIMusicPlayer.App.MainWindow = window;
        var host = new ContentControl
        {
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            VerticalContentAlignment = VerticalAlignment.Stretch,
            Visibility = Visibility.Collapsed
        };
        var cover = new Grid
        {
            Width = 80, Height = 80, HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Bottom, Margin = new Thickness(15, 0, 0, 10)
        };
        var browser = new Grid { Children = { cover } };
        cover.Children.Add(new Image
        {
            Source = new Microsoft.UI.Xaml.Media.Imaging.BitmapImage(new Uri("ms-appx:///Assets/default_cover_white.png")),
            Stretch = Microsoft.UI.Xaml.Media.Stretch.UniformToFill
        });
        model.LyricPageBackgroundHash = Path.Combine(AppContext.BaseDirectory, "Assets", "default_cover_white.png");
        window.Content = new Grid { Children = { browser, host } };
        window.AppWindow.MoveAndResize(new(-10000, -10000, 1100, 780));
        window.AppWindow.Show(false);
        await WaitUntilAsync(() => window.Content.ActualSize.X > 0, "initial arrangement");

        bool moved = false;
        int anchored = 0;
        long request = 0, started = 0, finished = 0, hidden = 0;
        int created = 0, completed = 0, revealed = 0;
        using var overlay = new PlaybackOverlay(host, Create, NullLogger<PlaybackOverlay>.Instance, browser, cover);
        PlayingDetailControl Create()
        {
            created++;
            return new PlayingDetailControl(model);
        }

        void Open(int duration)
        {
            request = Stopwatch.GetTimestamp();
            moved = false;
            model.IsPlayingDetailVisible = true;
            overlay.Show(duration, () => completed++, () =>
            {
                finished = Stopwatch.GetTimestamp();
                revealed++;
            }, () =>
            {
                started = Stopwatch.GetTimestamp();
                moved = overlay.IsMoving;
                var clip = ElementCompositionPreview.GetElementVisual(host).Clip;
                if (clip is CompositionGeometricClip) anchored++;
                Console.WriteLine($"Entry {created}: wait={Stopwatch.GetElapsedTime(request, started).TotalMilliseconds:F1}ms clip={clip?.GetType().Name ?? "none"}");
            });
        }

        async Task CloseAsync(int duration)
        {
            model.IsPlayingDetailVisible = false;
            bool closed = false;
            overlay.Dismiss(duration, () =>
            {
                hidden = Stopwatch.GetTimestamp();
                closed = true;
            });
            await WaitUntilAsync(() => closed && !overlay.IsMoving && host.Visibility == Visibility.Collapsed,
                "overlay returned to rest");
        }

        Open(400);
        await WaitUntilAsync(() => completed == 1 && host.Content is PlayingDetailControl { IsLoaded: true },
            "cold overlay");
        if (browser.IsHitTestVisible) throw new InvalidOperationException("Browser received input through playback.");
        var view = (PlayingDetailControl)host.Content;
        var canvas = FindChild<CanvasAnimatedControl>(view.BackgroundCanvas!, "PART_Canvas")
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
                CheckRest();
            }

            if (anchored == 0) throw new InvalidOperationException("No cover-anchored entrance.");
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
        await Task.Delay(60);
        await CloseAsync(280);
        if (completed != 7 || revealed != 6) throw new InvalidOperationException("Interrupted entrance callbacks.");
        CheckRest();

        void CheckRest()
        {
            if (!host.IsHitTestVisible || !browser.IsHitTestVisible || host.Opacity != 1)
                throw new InvalidOperationException("Unexpected input or opacity after dismissal.");
            foreach (var element in new FrameworkElement[] { host, browser, cover })
            {
                var visual = ElementCompositionPreview.GetElementVisual(element);
                if (visual.Clip != null || visual.Scale != Vector3.One || visual.CenterPoint != Vector3.Zero || visual.Opacity != 1)
                    throw new InvalidOperationException("Residual playback transform.");
            }
        }

        await WaitUntilAsync(() => host.Content is null, "expired control");
        Open(400);
        await WaitUntilAsync(() => completed == 8 && revealed == 7, "cold entrance after expiry");
        double previousWidth = host.ActualWidth;
        window.AppWindow.Resize(new(1250, 830));
        await WaitUntilAsync(() => host.ActualWidth != previousWidth && host.ActualWidth == browser.ActualWidth, "resized layout");
        await CloseAsync(280);
        CheckRest();
        Open(400);
        await CloseAsync(0);
        if (created != 2 || completed != 9 || revealed != 7 || overlay.IsPreparingShow)
            throw new InvalidOperationException("Entry cancellation failed.");
        Open(0);
        await WaitUntilAsync(() => completed == 10 && revealed == 8, "motion-free return after cancellation");
        if (moved) throw new InvalidOperationException("Unexpected animation with zero duration.");
        await CloseAsync(0);
        model.IsFluidBackgroundEnabled = false;
        Open(400);
        await WaitUntilAsync(() => completed == 11, "standalone lyrics entrance");
        if (!moved || !((PlayingDetailControl)host.Content).ViewModel.IsLyricsActive)
            throw new InvalidOperationException("Standalone lyrics did not animate.");
        await CloseAsync(280);
        CheckRest();
        overlay.Dispose();
        if (host.Content is not null) throw new InvalidOperationException("Shutdown retained content.");
        Console.WriteLine("PASS cold, warm, paused, expired, cancelled, disabled motion, shutdown");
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
