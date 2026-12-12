using System.Diagnostics;
using System.Reflection;
using System.Text;
using AnimatedWin2dControls.Controls.AnimatedLyricsLineControl;
using AnimatedWin2dControls.Controls.AnimatedLyricsLineControl.Advance;
using AnimatedWin2dControls.Interop;
using AnimatedWin2dControls.Messages;
using Windows.Graphics.DirectX;
using Microsoft.Graphics.Canvas;
using Microsoft.Graphics.Canvas.Text;
using Microsoft.Graphics.Canvas.UI.Xaml;
using Windows.Foundation;

internal static class DenseCreditsChecks
{
    // A zero duration does not by itself permit collapsing a later word into the current one.
    private static void VerifyInstantWords(CanvasAnimatedControl canvas, int secondStart)
    {
        var line = new RenderLyricsLine();
        try
        {
            line.LoadFromLyricLine(new LyricLine
            {
                EndMs = 100,
                HasRealWordTiming = true,
                Words = [new() { Word = "A" }, new() { Word = "B", StartMs = secondStart }]
            }, 100);
            line.RecreateTextLayout(canvas, 48, 0, "Segoe UI", 200, 120, CanvasHorizontalAlignment.Left);
            line.RecreateRenderChars(1);
            line.EnsureCaches(canvas, 1);
            line.PlayedPrimaryOpacityTransition.JumpTo(1);
            line.UnplayedPrimaryOpacityTransition.JumpTo(1);
            var renderer = new LyricsLineRenderer
            {
                Line = line, IsPlaying = true, IsStrokeEnabled = true, IsFloatEnabled = true,
                CurrentProgressMs = 25, PlayedFillColor = Microsoft.UI.Colors.White,
                UnplayedFillColor = Microsoft.UI.Colors.Black
            };
            using var target = new CanvasRenderTarget(canvas.Device, 200, 120, 96);
            using (var drawing = target.CreateDrawingSession())
            {
                drawing.Clear(Microsoft.UI.Colors.Transparent);
                renderer.Draw(canvas, drawing);
            }
            var pixels = target.GetPixelColors();
            int lit = pixels.Count(p => p.R > 180 && p.A > 180);
            if (lit < 100 || (line.PrimaryGlyphClusters.Count > 0) != (secondStart > 0))
                throw new InvalidOperationException($"Unexpected zero-duration ink or masks at {secondStart} ms.");
            if (secondStart == 0 && pixels.Count(p => p.R < 50 && p.A > 100) < 10)
                throw new InvalidOperationException("Instant lyrics lost their stroke.");
        }
        finally
        {
            line.DisposeCaches();
            line.DisposeTextGeometry();
            line.DisposeTextLayout();
        }
    }

    internal static void Run(CanvasAnimatedControl canvas, List<LyricLine> lyrics)
    {
        VerifyInstantWords(canvas, 0);
        VerifyInstantWords(canvas, 50);
        var currentField = typeof(LyricsRenderCoordinator).GetField("_currentLineIndex", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var linesField = typeof(LyricsRenderCoordinator).GetField("_renderLines", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var timingField = typeof(LyricsRenderCoordinator).GetField("_lineScrollTiming", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var report = new StringBuilder();
        foreach (var (mode, hdr) in new[] { (EaseMode.FlowWave, false), (EaseMode.Out, false), (EaseMode.FlowWave, true) })
        {
            long position = 0;
            TimeProgressBus.SetClock(() => position);
            var coordinator = new LyricsRenderCoordinator { Canvas = canvas, LyricsRegion = new Rect(0, 0, 600, 400) };
            try
            {
                coordinator.Attach();
                coordinator.OnCreateResources();
                LyricsSettingsBus.Publish(new("Segoe UI", CanvasHorizontalAlignment.Left, false, 1, 5,
                    5, 5, 110, 500, true, true, 0.3, 0.5, 0, EasingType.FlowWave, mode,
                    0.4, 120, false, Microsoft.UI.Colors.White));
                UILyricsBus.Publish(lyrics);
                IsPlayingBus.Publish(true);
                var color = hdr ? PlaybackHdrColor.FromNits(310, 1500) : default;
                using var target = new CanvasRenderTarget(canvas.Device, 600, 400, 96,
                    hdr ? DirectXPixelFormat.R16G16B16A16Float : DirectXPixelFormat.B8G8R8A8UIntNormalized,
                    CanvasAlphaMode.Premultiplied);
                void Draw()
                {
                    using var draw = target.CreateDrawingSession();
                    draw.Clear(Microsoft.UI.Colors.Transparent);
                    if (hdr) draw.EffectBufferPrecision = CanvasBufferPrecision.Precision16Float;
                    using var scope = CanvasDrawingSessionScope.Borrow(draw);
                    coordinator.OnDraw(canvas.Device, scope.Context, color, consumePendingLyrics: !hdr);
                }

                coordinator.OnUpdate(canvas.Device, TimeSpan.Zero);
                Draw();
                var lines = (List<RenderLyricsLine>)linesField.GetValue(coordinator)!;
                var chorus = lines.Single(line => line.StartMs == 1421);
                var firstVerse = lines.Single(line => line.StartMs == 1676);
                int verseIndex = lines.IndexOf(firstVerse);
                if (verseIndex != 25 || lines.Take(verseIndex).Any(line => line.PrimaryRenderSyllables
                    .Any(word => word.StartMs != line.StartMs || word.DurationMs != 0)))
                    throw new InvalidOperationException("Expected 25 rows with simultaneous timing after line-end compensation.");
                var prepared = new RenderLyricsGlyphCluster?[lines.Count];
                int reused = 0;
                report.AppendLine($"mode={mode}; hdr={hdr}; lines={lines.Count}");
                int gc0 = GC.CollectionCount(0), gc1 = GC.CollectionCount(1), gc2 = GC.CollectionCount(2);
                for (position = 8; position <= 2200; position += 8)
                {
                    double before = chorus.ScrollMotion.Value;
                    long tick = Stopwatch.GetTimestamp();
                    coordinator.OnUpdate(canvas.Device, TimeSpan.FromMilliseconds(8));
                    double updateMs = Stopwatch.GetElapsedTime(tick).TotalMilliseconds;
                    tick = Stopwatch.GetTimestamp();
                    Draw();
                    double drawMs = Stopwatch.GetElapsedTime(tick).TotalMilliseconds;
                    int current = (int)currentField.GetValue(coordinator)!;
                    for (int i = 0; i < verseIndex; i++)
                    {
                        if (lines[i].PrimaryGlyphClusters.Count > 0)
                            throw new InvalidOperationException($"Simultaneous row {i} recorded unnecessary glyphs.");
                    }
                    for (int i = current + 1; i < lines.Count; i++)
                    {
                        if (lines[i].PrimaryGlyphClusters.Count == 0) continue;
                        if (i > current + 2 || lines[i].StartMs - position > 250)
                            throw new InvalidOperationException("Glyph preparation escaped the next two imminent rows.");
                        prepared[i] ??= lines[i].PrimaryGlyphClusters[0];
                    }
                    if (prepared[current] is { } ready && lines[current].PrimaryGlyphClusters.Count > 0)
                    {
                        if (!ReferenceEquals(ready, lines[current].PrimaryGlyphClusters[0]))
                            throw new InvalidOperationException($"Prepared glyphs rebuilt at row {current}.");
                        reused++;
                        prepared[current] = null;
                    }
                    if (position <= 1904)
                    {
                        var timing = (LyricScrollTiming)timingField.GetValue(coordinator)!;
                        report.AppendLine($"{position}: move={chorus.ScrollMotion.Value-before:F3}, velocity={chorus.ScrollMotion.Velocity:F1}, delay={timing.GetLineTiming(lines.IndexOf(chorus)).Delay:F3}, update={updateMs:F3}ms, draw={drawMs:F3}ms");
                    }
                }
                if (reused == 0) throw new InvalidOperationException("No dense entrance reused a prepared mask.");
                report.AppendLine($"reused={reused}; GC collections={GC.CollectionCount(0)-gc0}/{GC.CollectionCount(1)-gc1}/{GC.CollectionCount(2)-gc2}");

                // Let a future line finish on slow devices as well, then interrupt before its entrance.
                position = 1600;
                coordinator.InvalidateStyle();
                for (int i = 0; i < 80; i++)
                {
                    coordinator.OnUpdate(canvas.Device, TimeSpan.FromMilliseconds(8));
                    Draw();
                }
                if (firstVerse.PrimaryGlyphClusters.Count == 0)
                    throw new InvalidOperationException("The imminent line was not prepared after relayout.");
                IsPlayingBus.Publish(false);
                coordinator.OnUpdate(canvas.Device, TimeSpan.Zero);
                Draw();
                if (firstVerse.PrimaryGlyphClusters.Count != 0)
                    throw new InvalidOperationException("Paused playback retained speculative glyphs.");
                IsPlayingBus.Publish(true);
                position = 8000;
                coordinator.OnUpdate(canvas.Device, TimeSpan.FromMilliseconds(8));
                Draw();
                if (lines.Any(line => line.StartMs < 2000 && line.PrimaryGlyphClusters.Count > 0))
                    throw new InvalidOperationException("Seeking retained the opening credits' native masks.");
            }
            finally { coordinator.PrepareForShutdown(); TimeProgressBus.SetClock(null); }
        }
        File.WriteAllText(Path.Combine(AppContext.BaseDirectory, "dense-credits.txt"), report.ToString());
    }
}
