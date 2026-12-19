using AnimatedWin2dControls.Controls.AnimatedLyricsLineControl;
using AnimatedWin2dControls.Controls.AnimatedLyricsLineControl.Advance;
using AnimatedWin2dControls.Messages;
using Microsoft.Graphics.Canvas;
using Microsoft.Graphics.Canvas.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media.Imaging;
using System.Reflection;
using System.Runtime.InteropServices.WindowsRuntime;
using Windows.Foundation;

internal sealed partial class RegressionApplication
{
    private static async Task CheckTransparentLayoutAsync(string output)
    {
        var control = new AdvanceLyricsCanvasControl { UseTransparentPresentation = true };
        var host = new Grid { Children = { control } };
        var window = new Window { Content = host };
        window.AppWindow.Move(new Windows.Graphics.PointInt32(-30000, -30000));
        window.AppWindow.Resize(new Windows.Graphics.SizeInt32(680, 500));
        Exception? error = null;
        control.RenderError += (_, ex) => error = ex;
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        var coordinator = (LyricsRenderCoordinator)typeof(AdvanceLyricsCanvasControl).GetField("_coordinator", flags)!.GetValue(control)!;
        T Read<T>(string name) => (T)typeof(LyricsRenderCoordinator).GetField(name, flags)!.GetValue(coordinator)!;
        object? Surface() => typeof(AdvanceLyricsCanvasControl).GetField("_transparentSource", flags)!.GetValue(control);
        async Task Wait(Func<bool> ready, string description)
        {
            for (int i = 0; i < 400 && error is null && !ready(); i++) await Task.Delay(20);
            if (error is not null) throw error;
            Check(ready(), description);
        }

        long time = 0;
        // Inject the coordinates normally extracted from routed events. The coordinator
        // owns hit testing and scrolling, and the control forwards the actual seek event.
        var tap = typeof(LyricsRenderCoordinator).GetMethod("TapAt", flags)!.CreateDelegate<Action<Point>>(coordinator);
        var wheel = typeof(LyricsRenderCoordinator).GetMethod("TryScrollAt", flags)!.CreateDelegate<Func<Point, int, bool>>(coordinator);
        var seeks = new List<long>();
        control.LyricLineClicked += (_, seek) =>
        {
            time = (long)seek.TotalMilliseconds;
            seeks.Add(time);
        };
        void CheckBlocked(Point point, string phase)
        {
            int count = seeks.Count;
            tap(point);
            Check(count == seeks.Count && !wheel(point, 120), $"Invisible lyrics accepted input during {phase}");
        }
        try
        {
            window.Activate();
            await Wait(() => Surface() is not null, "Transparent host did not start");
            var original = Surface();
            var device = CanvasDevice.GetSharedDevice();
            TimeProgressBus.SetClock(() => time);
            IsPlayingBus.Publish(false);
            static List<LyricLine> Rows(int count) => Enumerable.Range(0, count).Select(i => new LyricLine
            {
                StartMs = i * 1000,
                EndMs = (i + 1) * 1000,
                Words = [new() { Word = $"第 {i} 句 lyrics 日本語 한국어", StartMs = i * 1000, DurationMs = 1000 }]
            }).ToList();
            var rows = Rows(600);
            UILyricsBus.Publish(rows, animateChange: false);
            int Step()
            {
                coordinator.OnUpdate(device, TimeSpan.FromMilliseconds(16));
                return Read<int>("_layoutCursor");
            }
            int firstBatch = Step();
            CheckBlocked(new Point(60, 100), "first layout");
            Check(firstBatch > 0 && firstBatch < rows.Count && Lines(coordinator)[^1].PrimaryTextLayout is null,
                "Initial non-animated sync shaped all rows in a single frame");
            int passes = 1;
            for (int cursor = firstBatch; cursor != 0; passes++)
            {
                control.SetLyricsLayoutRegion(new Rect(0, 0, 400 + passes * .125, 350));
                int next = Step();
                Check(next == 0 || next > cursor, "Continuous resizing restarted measurement");
                cursor = next;
            }
            Check(ReferenceEquals(original, Surface()) && Read<bool>("_layoutDirty"), "Resize must queue the latest bounds");
            control.SetLyricsLayoutRegion(new Rect(0, 0, 475, 350));
            Check(Step() > 0, "Resize shaped all rows in a single frame");
            await Wait(() => !Read<bool>("_layoutDirty") && Read<bool>("_transparentIdle"), "Paused layout never settled");
            Check(Read<double>("_lastLayoutWidth") == 475 && Lines(coordinator).All(l => l.PrimaryTextLayout is not null),
                "Latest size was not applied to every row");
            int version = Read<int>("_animationVersion");
            await Task.Delay(150);
            Check(version == Read<int>("_animationVersion"), "Stable paused surface kept animating");
            Check(await control.WaitForNavigationFrameAsync(default) && Read<int>("_animationVersion") >= version + 2,
                "Paused surface did not acknowledge two real navigation frames");
            time = 412000;
            await Wait(() => Read<int>("_currentLineIndex") == 412, "Paused seek did not wake the surface");
            OffsetMsBus.Publish(1000);
            await Wait(() => Read<int>("_currentLineIndex") == 411, "Offset change did not wake the surface");
            bool SettledAt(int row) => Read<int>("_currentLineIndex") == row && Read<bool>("_transparentIdle")
                && Read<int>("_cachedVisibleStart") <= row && row <= Read<int>("_cachedVisibleEnd");
            foreach (var mode in new[] { EaseMode.Out, EaseMode.Continuous })
            {
                LyricsSettingsBus.Publish(new("Segoe UI", CanvasHorizontalAlignment.Left, false, 1, 0,
                    0, 0, 0, 500, false, true, .3, .5, 0, EasingType.Sine, mode,
                    .33, 120, false, Microsoft.UI.Colors.White));
                await Wait(() => !Read<bool>("_layoutDirty") && SettledAt(411), $"{mode} did not settle");
                time = 0; // The positive offset puts playback before the first timestamp.
                await Wait(() => SettledAt(0), $"{mode} kept the previous row during the intro");
                time = 412000;
                await Wait(() => SettledAt(411), $"{mode} changed the index but left the active row outside the viewport");
            }

            async Task<long> AlphaAsync()
            {
                var bitmap = new RenderTargetBitmap();
                await bitmap.RenderAsync(control, 320, 240);
                var pixels = (await bitmap.GetPixelsAsync()).ToArray();
                long alpha = 0;
                for (int i = 3; i < pixels.Length; i += 4) alpha += pixels[i];
                return alpha;
            }

            var image = (Image)typeof(AdvanceLyricsCanvasControl).GetField("_transparentCanvas", flags)!.GetValue(control)!;
            double width = image.ActualWidth, height = image.ActualHeight;
            var region = new Rect(0, 0, Math.Min(420, width), Math.Min(320, height));
            control.SetLyricsLayoutRegion(region);
            LyricsFontSizeBus.Publish(18);
            await Wait(() => !Read<bool>("_layoutDirty") && SettledAt(411), "Input fixture did not settle");
            var displayed = Surface();
            var row = Lines(coordinator)[412];
            // Ordinary easing highlights the whole unscaled line. Exercise the right edge
            // inside the hover rectangle but beyond the scaled text.
            double nextX = row.BottomRightPosition.X * (1 + row.ScaleTransition.Value) / 2;
            double nextY = region.Height * .33 + row.CenterPosition.Y - Lines(coordinator)[411].CenterPosition.Y;
            Point NextRow() => new(nextX * image.ActualWidth / width, nextY * image.ActualHeight / height);
            var hover = typeof(LyricsRenderCoordinator).GetMethod("FindHoveredLyricsLine", flags)!
                .CreateDelegate<Func<Point, double, double, double, int>>(coordinator);
            Check(row.ScaleTransition.Value < 1 && nextY < height && await AlphaAsync() > 0
                && hover(NextRow(), Read<double>("_smoothedScrollY"), region.Height, .33) == 412,
                "Expected an ordinary hover hit at the unscaled edge of the visible next row");
            LyricsFontSizeBus.Publish(24);
            Check(Step() > 0, "Expected a partial font change");
            for (int i = 0; i < 3; i++)
            {
                control.Width = width * (.75 - .08 * i);
                control.Height = height * (.68 - .08 * i);
                host.UpdateLayout();
                // The new pane excludes the pointer. Only the retained, stretched image
                // contains the row selected below.
                control.SetLyricsLayoutRegion(new Rect(0, 0, 65, control.Height));
                Check(Step() > 0 && ReferenceEquals(displayed, Surface()), "Expected a retained frame while resizing");
                Check(wheel(NextRow(), -120), "Lost a wheel delta over the stretched lyric");
            }
            Check(image.ActualHeight < height * .6 && Read<double>("_pendingMouseScrollY") == -240,
                "The image did not shrink or wheel deltas did not accumulate");
            tap(NextRow());
            Check(seeks is [413000], "Tap missed the visible next row or applied the offset twice");
            await Wait(() => !Read<bool>("_layoutDirty") && SettledAt(412), "Tap did not seek after resizing");
            var mouse = Read<ValueTransition<double>>("_mouseYScrollTransition");
            Check(mouse.Value == 0 && !mouse.IsTransitioning, "Tap retained a queued wheel delta");

            var inside = new Point(40, control.Height * .33);
            LyricsFontSizeBus.Publish(18);
            Check(Step() > 0 && wheel(inside, -120), "First wheel input during measurement was lost");
            control.SetLyricsLayoutRegion(new Rect(0, 0, control.Width, control.Height));
            Check(Step() > 0 && wheel(inside, -120), "Second wheel input during measurement was lost");
            await Wait(() => !Read<bool>("_layoutDirty") && mouse.Value == -160, "Reflow reset the wheel target");
            int scrolled = Read<int>("_cachedVisibleStart");
            Check(scrolled > 412 && await AlphaAsync() > 0, "Wheel did not move the visible lyrics");
            File.AppendAllText(output, $"Resized to {image.ActualWidth:F0}x{image.ActualHeight:F0} DIP, seek {seeks[0]} ms, wheel -160 DIP, visible from {scrolled}.\n");
            await Wait(() => SettledAt(412), "Wheel cooldown did not restore the playing row");
            control.ClearValue(FrameworkElement.WidthProperty);
            control.ClearValue(FrameworkElement.HeightProperty);
            host.UpdateLayout();
            control.SetLyricsLayoutRegion(region);
            time = 412000;
            await Wait(() => !Read<bool>("_layoutDirty") && SettledAt(411), "Failed to restore the original viewport");

            if (new Windows.UI.ViewManagement.UISettings().AnimationsEnabled)
            {
                long before = await AlphaAsync();
                var next = Rows(3000);
                LyricsFontSizeBus.Publish(34);
                Check(Step() > 0, "Expected an unfinished outgoing layout");
                UILyricsBus.Publish([], animateChange: true);
                UILyricsBus.Publish(next, animateChange: true);
                CheckBlocked(new Point(60, region.Height * .33), "pending switch");
                await Wait(() => Read<bool>("_fadingOut") && image.Opacity < 1, "Retained frame did not fade out");
                CheckBlocked(new Point(60, region.Height * .33), "outgoing fade");
                Check(image.Opacity > 0 && Math.Abs(image.Opacity - Read<float>("_lyricsOpacity")) < .001,
                    "Transparent surface did not track the fade");
                await Wait(() => image.Opacity == 0, "Old image stayed visible after fade-out");
                Check(Read<int>("_layoutCursor") > 0 && Read<int>("_measuredCount") < next.Count && Surface() is not null,
                    "The fade must finish while the old pixels are retained and the replacement is still measuring");
                long hidden = await AlphaAsync();
                await Wait(() => Lines(coordinator).Count == next.Count && image.Opacity == 1 && SettledAt(411),
                    "Incoming paused song failed to restore the visible row and opacity");
                long after = await AlphaAsync();
                File.AppendAllText(output, $"Retained frame alpha: {before} -> {hidden} -> {after}.\n");
                Check(before > 0 && hidden == 0 && after > 0, "Outgoing pixels survived the fade or the new song stayed invisible");
            }

            LyricsFontSizeBus.Publish(32);
            Check(Step() > 0, "Font change bypassed the layout budget");
            UILyricsBus.Publish(Lyrics("replacement"));
            await Wait(() => Lines(coordinator).Count == 1 && Lines(coordinator)[0].PrimaryText == "replacement",
                "Switching tracks failed to retire the partial layout");
            control.IsActive = false;
            Check(Surface() is null, "Deactivation retained the image");
            control.IsActive = true;
            await Wait(() => Surface() is not null, "Reactivation did not recover the image");
            control.PauseRendering();
            Check(Surface() is null && !await control.WaitForNavigationFrameAsync(default), "Paused host acknowledged navigation");
            control.ResumeRendering();
            await Wait(() => Surface() is not null, "Resume did not redraw");
            UILyricsBus.Publish(rows);
            Check(Step() > 0, "Missing unfinished layout at shutdown");
            control.PrepareForShutdown();
            CheckBlocked(new Point(60, 100), "shutdown");
            Check(Lines(coordinator).Count == 0 && Surface() is null, "Shutdown retained the partial layout");
            File.AppendAllText(output, $"600 rows, first batch {firstBatch}, initial pass {passes} frames.\n");
        }
        finally
        {
            TimeProgressBus.SetClock(null);
            control.PrepareForShutdown();
            window.Close();
        }
    }
}
