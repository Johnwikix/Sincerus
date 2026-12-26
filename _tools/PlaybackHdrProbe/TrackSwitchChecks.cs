using System.Diagnostics;
using System.Runtime.CompilerServices;
using AnimatedWin2dControls.Controls;
using AnimatedWin2dControls.Controls.AnimatedTextBlock;
using AnimatedWin2dControls.Controls.AnimatedLyricsLineControl;
using AnimatedWin2dControls.Controls.AnimatedLyricsLineControl.Advance;
using AnimatedWin2dControls.Messages;
using Microsoft.Graphics.Canvas.Text;
using Microsoft.Graphics.Canvas.UI.Xaml;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using WinUIMusicPlayer.View;
using WinUIMusicPlayer.ViewModel;

namespace PlaybackHdrProbe;

public sealed partial class ProbeApp
{
    // Read the state on the game loop after the production draw, without boxing per frame.
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_coordinator")]
    private static extern ref LyricsRenderCoordinator CoordinatorOf(NowPlayingCanvas canvas);
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_renderLines")]
    private static extern ref List<RenderLyricsLine> TrackLines(LyricsRenderCoordinator coordinator);
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_lyricsOpacity")]
    private static extern ref float TrackOpacity(LyricsRenderCoordinator coordinator);

    private static async Task CheckTrackSwitchAsync(Window window)
    {
        if (Environment.GetCommandLineArgs().Contains("--reopen"))
        {
            await RunTrackSwitchesAsync(window, primeOnly: true);
            window.Content = null;
            await Task.Delay(250);
        }
        await RunTrackSwitchesAsync(window, primeOnly: false);
        await CheckRetiredSurfacesAsync(window);
    }

    private static async Task CheckRetiredSurfacesAsync(Window window)
    {
        using var page = new PlayingDetailControl(new AppViewModel());
        var title = new AnimatedTextBlock
        {
            Width = 338, Height = 68, IsActive = true,
            Document = new AnimatedTextDocument(new AnimatedTextParagraph("First song", 24, Microsoft.UI.Text.FontWeights.Bold, 30))
        };
        var slot = (Grid)page.FindName("AnimatedTextBlock");
        slot.Children.Add(title);
        window.Content = page;
        try
        {
            await WaitUntilAsync(() => page.StandaloneLyrics is { IsLoaded: true, ActualWidth: > 0 } && title.IsLoaded,
                "standalone lyrics and title");
            var lyrics = page.StandaloneLyrics;
            var image = FindLyricImage(lyrics) ?? throw new InvalidOperationException("Missing transparent lyric image.");
            var border = FindChild<Border>(title, "ContentBorder") ?? throw new InvalidOperationException("Missing title border.");
            var canvas = (CanvasControl)border.Child;

            async Task VerifyFrameAsync(bool visible)
            {
                if (!await lyrics.WaitForNavigationFrameAsync(default) || (image.Source is CanvasImageSource) != visible)
                    throw new InvalidOperationException($"Unexpected transparent lyric frame. Expected surface: {visible}.");
            }
            UILyricsBus.Publish([]);
            await VerifyFrameAsync(false);
            using var cancel = new CancellationTokenSource();
            var cancelled = lyrics.WaitForNavigationFrameAsync(cancel.Token);
            cancel.Cancel();
            try { await cancelled; throw new InvalidOperationException("Navigation ignored cancellation."); }
            catch (OperationCanceledException) when (cancel.IsCancellationRequested) { }

            // An unavailable-lyrics placeholder is still one real display line.
            var placeholder = new LyricLine { StartMs = 0, EndMs = 10500 };
            placeholder.Words.Add(new LyricWord { Word = "Lyrics unavailable", StartMs = 0, DurationMs = 0 });
            UILyricsBus.Publish([placeholder]);
            await VerifyFrameAsync(true);
            UILyricsBus.Publish([], animateChange: true);
            await WaitUntilAsync(() => image.Source is null, "finished lyric fade-out");
            await VerifyFrameAsync(false);
            UILyricsBus.Publish(MakeTrack(1, 12), animateChange: true);
            await WaitUntilAsync(() => image.Source is CanvasImageSource, "late lyric snapshot");
            var pending = lyrics.WaitForNavigationFrameAsync(default);
            lyrics.PauseRendering();
            if (await pending || image.Source is not null)
                throw new InvalidOperationException("Paused lyrics kept a surface or acknowledged a stale navigation.");
            lyrics.ResumeRendering();
            await VerifyFrameAsync(true);

            slot.Children.Remove(title);
            await WaitUntilAsync(() => !title.IsLoaded, "temporary title unload");
            slot.Children.Add(title);
            await WaitUntilAsync(() => title.IsLoaded && canvas.IsLoaded && canvas.ReadyToDraw, "reattached title canvas");
            if (!ReferenceEquals(border.Child, canvas)) throw new InvalidOperationException("Reentry replaced the title canvas.");
            window.Content = null;
            title.PrepareForShutdown();
            if (border.Child is not null) throw new InvalidOperationException("Retired title retained its Win2D canvas.");
            Console.WriteLine("PASS standalone lyric transitions, navigation and title teardown");
        }
        finally
        {
            window.Content = null;
            title.PrepareForShutdown();
        }
    }

    private static async Task RunTrackSwitchesAsync(Window window, bool primeOnly)
    {
        const int rounds = 16;
        string Cover(string color) => Path.Combine(AppContext.BaseDirectory, "Assets", $"default_cover_{color}.png");
        var covers = new[] { Cover("black"), Cover("white") };
        var model = new AppViewModel
        {
            IsFluidBackgroundEnabled = true, BackgroundShaderIndex = 2, LyricsFontSize = 36,
            LyricPageBackgroundHash = covers[1]
        };
        using var page = new PlayingDetailControl(model);
        window.Content = page;
        window.AppWindow.MoveAndResize(new(-10000, -10000, 1100, 780));
        window.AppWindow.Show(false);
        await WaitUntilAsync(() => page.BackgroundCanvas is { IsLoaded: true, LyricsRegion.Width: > 0 },
            "active playback renderer");
        var scene = page.BackgroundCanvas!;
        var canvas = FindChild<CanvasAnimatedControl>(page, "PART_Canvas")
            ?? throw new InvalidOperationException("Missing SDR renderer");
        Exception? error = null;
        scene.RenderError += (_, ex) => error = ex;
        bool stroke = Environment.GetCommandLineArgs().Contains("--stroke");
        // Match LyricsLoader's quiet period by default. Also exercise overlapping fades.
        int publishDelay = Environment.GetCommandLineArgs().Contains("--fast-handoff") ? 32 : 500;
        LyricsSettingsBus.Publish(new LyricsSettingsBus.Settings("Segoe UI", CanvasHorizontalAlignment.Left,
            true, 1, 5, 4, 5, 110, 1200, true, true, .45, .60, stroke ? 1 : 0, EasingType.FlowWave,
            EaseMode.FlowWave, .35, 60, false, Colors.White));
        LyricsFontSizeBus.Publish(36);
        IsPlayingBus.Publish(true);
        var tracks = Enumerable.Range(0, 4).Select(i => MakeTrack(i, i < 2 ? 80 : 240)).ToArray();
        var coordinator = CoordinatorOf(scene);
        var ticks = new long[8192];
        var pauses = new long[ticks.Length];
        var visible = new string?[ticks.Length];
        var opacity = new float[ticks.Length];
        int frames = 0;
        void Draw(ICanvasAnimatedControl sender, CanvasAnimatedDrawEventArgs args)
        {
            int i = Volatile.Read(ref frames);
            if (i >= ticks.Length) return;
            ticks[i] = Stopwatch.GetTimestamp();
            pauses[i] = GC.GetTotalPauseDuration().Ticks;
            var lines = TrackLines(coordinator);
            opacity[i] = TrackOpacity(coordinator);
            if (lines.Count > 0 && opacity[i] > 0 && lines[0].CachedFill is not null)
                visible[i] = lines[0].PrimaryText;
            Volatile.Write(ref frames, i + 1);
        }
        canvas.Draw += Draw;
        try
        {
            UILyricsBus.Publish(tracks[0]);
            await Task.Delay(800);
            Console.WriteLine($"PID={Environment.ProcessId} stroke={stroke} delay={publishDelay} frame gaps in ms, GC pause deltas in ms");
            for (int round = -2; round < rounds; round++)
            {
                int index = (round + 3) % tracks.Length;
                var track = tracks[index];
                int start = Volatile.Read(ref frames);
                var stamp = Stopwatch.GetTimestamp();
                UILyricsBus.Publish([], animateChange: true);
                TimeProgressBus.Publish(0);
                model.LyricPageBackgroundHash = covers[index % 2];
                await Task.Delay(publishDelay);
                long publish = Stopwatch.GetTimestamp();
                UILyricsBus.Publish(track, animateChange: true);
                double ui = Stopwatch.GetElapsedTime(publish).TotalMilliseconds;
                await Task.Delay(660);
                int end = Volatile.Read(ref frames);
                if (error is not null) throw error;
                string prefix = $"Track {index} ";
                int first = Array.FindIndex(visible, start, end - start,
                    text => text?.StartsWith(prefix, StringComparison.Ordinal) == true);
                if (end - start < 6 || start == 0 || end == ticks.Length ||
                    first < 0 || opacity[end - 1] < .99f ||
                    visible[end - 1]?.StartsWith(prefix, StringComparison.Ordinal) != true)
                    throw new InvalidOperationException($"Track {index} did not settle at round {round} ({end - start} frames)");
                double firstVisible = Stopwatch.GetElapsedTime(stamp, ticks[first]).TotalMilliseconds;
                if (round < 0)
                {
                    // Preserve the first switch for every new renderer, separately from steady-state samples.
                    double maxGap = 0;
                    for (int i = start; i < end; i++)
                        maxGap = Math.Max(maxGap, Stopwatch.GetElapsedTime(ticks[i - 1], ticks[i]).TotalMilliseconds);
                    Console.WriteLine(FormattableString.Invariant($"WARMUP,{primeOnly},{round},{firstVisible:F3},{maxGap:F3}"));
                    if (primeOnly) return;
                    continue;
                }
                Console.WriteLine(FormattableString.Invariant($"TRACK,{round},{track.Count},{ui:F3},{firstVisible:F3}"));
                for (int i = start; i < end; i++)
                {
                    var offset = Stopwatch.GetElapsedTime(stamp, ticks[i]).TotalMilliseconds;
                    var gap = Stopwatch.GetElapsedTime(ticks[i - 1], ticks[i]).TotalMilliseconds;
                    var paused = TimeSpan.FromTicks(pauses[i] - pauses[i - 1]).TotalMilliseconds;
                    Console.WriteLine(FormattableString.Invariant($"FRAME,{round},{offset:F3},{gap:F3},{paused:F3}"));
                }
            }
            await CheckInterruptedSwitchesAsync(canvas, coordinator, tracks);
            if (error is not null) throw error;
            Console.WriteLine($"PASS {rounds} switches, frames={frames}, Gen2={GC.CollectionCount(2)}");
        }
        finally
        {
            canvas.Draw -= Draw;
            IsPlayingBus.Publish(false);
            UILyricsBus.Publish(null);
        }
    }

    private static async Task CheckInterruptedSwitchesAsync(CanvasAnimatedControl canvas,
        LyricsRenderCoordinator coordinator, List<LyricLine>[] tracks)
    {
        // Replace the incoming snapshot during measurement, then change size and seek.
        for (int i = 0; i < 10; i++)
        {
            UILyricsBus.Publish([], animateChange: true);
            UILyricsBus.Publish(tracks[2 + i % 2], animateChange: true);
            await Task.Delay(21);
        }
        LyricsFontSizeBus.Publish(40);
        UILyricsBus.Publish([], animateChange: true);
        UILyricsBus.Publish(tracks[0], animateChange: true);
        TimeProgressBus.Publish(40 * 2400);
        await Task.Delay(800);
        await canvas.RunOnGameLoopThreadAsync(() =>
        {
            var current = TrackLines(coordinator);
            if (current.Count != tracks[0].Count || !current[0].PrimaryText.StartsWith("Track 0 ", StringComparison.Ordinal) ||
                current[40].CachedFill is null || current[^1].PrimaryTextLayout is null || TrackOpacity(coordinator) < .99f)
                throw new InvalidOperationException("The final selection or seek was lost after rapid switching.");
        });
        UILyricsBus.Publish([], animateChange: true);
        await Task.Delay(400);
        await canvas.RunOnGameLoopThreadAsync(() =>
        {
            if (TrackLines(coordinator).Count != 0) throw new InvalidOperationException("Empty track kept the old lyrics.");
        });
    }

    private static List<LyricLine> MakeTrack(int index, int count)
    {
        var result = new List<LyricLine>(count);
        for (int i = 0; i < count; i++)
        {
            int time = i * 2400;
            var line = new LyricLine
            {
                StartMs = time, EndMs = time + 2400, TransLateText = $"Translation for line {i}",
                PronunciationText = $"yin yue shi yan {i}"
            };
            line.Words.Add(new LyricWord { Word = $"Track {index} ", StartMs = time, DurationMs = 800 });
            line.Words.Add(new LyricWord { Word = "音乐试验 ", StartMs = time + 800, DurationMs = 800 });
            line.Words.Add(new LyricWord { Word = i.ToString(), StartMs = time + 1600, DurationMs = 800 });
            result.Add(line);
        }
        return result;
    }
}
