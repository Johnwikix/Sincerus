using System.Reflection;
using AnimatedWin2dControls.Controls.AnimatedLyricsLineControl;
using AnimatedWin2dControls.Controls.AnimatedLyricsLineControl.Advance;
using AnimatedWin2dControls.Interop;
using AnimatedWin2dControls.Messages;
using Microsoft.Graphics.Canvas;
using Microsoft.Graphics.Canvas.Text;
using Microsoft.UI;
using Windows.Foundation;

internal sealed partial class ProbeApplication
{
    private readonly record struct InkSample(int Ms, double Plain, double Residual, double Final, double Halo, double HaloLight, bool Retiring);

    private object MeasureHdrGlowExit(CanvasDevice device)
    {
        const int width = 400, height = 360;
        using var target = CreateFloatTarget(device, width, height);
        var region = _lyrics.LyricsRegion;
        _lyrics.LyricsRegion = new Rect(0, 0, width, height);
        LyricsFontSizeBus.Publish(36);
        long position = 0;
        TimeProgressBus.SetClock(() => position);
        var linesField = typeof(LyricsRenderCoordinator).GetField("_renderLines", BindingFlags.Instance | BindingFlags.NonPublic)!;
        try
        {
            var frames = Run(Hdr);
            var defaults = Run(PlaybackHdrColor.FromNits(300, 600), distanceFade: true);
            var capped = Run(PlaybackHdrColor.FromNits(240, 1800), distanceFade: true);
            var shortLine = Run(Hdr, nextDuration: 300);
            var noGain = Run(PaperWhite);
            var standard = Run(Hdr, flowWave: false);
            var zero = Run(Hdr, opacity: 0);
            var extreme = Run(PlaybackHdrColor.FromNits(80, 4000), amount: 10);
            var low = Run(Hdr, amount: .5);
            var partial = Run(Hdr, initialOpacity: .7);
            var fractional = Run(Hdr, threeCellDuration: 1537);
            var unfinished = Run(Hdr, threeCellDuration: 1577);
            var dark = Run(Hdr, color: Windows.UI.Color.FromArgb(255, 64, 64, 64));
            var cap100 = capped.Single(f => f.Ms == 100);
            if (Math.Abs(defaults[1].Final - 450) > 3 || defaults.Single(f => f.Ms == 1000).Retiring
                || Math.Abs(capped[1].Final - 1020) > 4 || Math.Abs(cap100.Final - 900) > 4
                || Math.Abs((capped[1].Residual - cap100.Residual) - (capped[1].Final - cap100.Final)) > 4
                || !capped.Single(f => f.Ms == 1137).Retiring || capped[^1].Retiring)
                throw new InvalidOperationException($"Unexpected default or capped HDR exit: {defaults[1]}, {capped[1]}, {cap100}, {capped[^1]}.");
            var start = At(0);
            var after = At(100);
            double plainDrop = start.Plain - after.Plain;
            if (Math.Abs(start.Plain - 200) > 2 || Math.Abs(start.Residual - 280) > 2
                || Math.Abs(start.Final - 400) > 2 || Math.Abs(start.Final - At(-1).Final) > 3
                || Math.Abs(At(1).Final - start.Final) > 3 || Math.Abs(plainDrop - 31) > 4
                || Math.Abs(start.Residual - after.Residual - plainDrop) > 4
                || Math.Abs(start.Final - after.Final - plainDrop) > 4)
                throw new InvalidOperationException($"Uneven HDR drop: {At(-1)}, {start}, {At(1)}, {after}.");

            // A single time scale would force all three copies to settle at 500 ms.
            if (At(500).Residual < At(500).Plain + 15 || At(500).Final < 230
                || Math.Abs(At(760).Plain - At(760).Residual) > 5 || At(760).Final < At(760).Plain + 60
                || !At(1136).Retiring || At(1137).Retiring || Math.Abs(At(1137).Final - At(1137).Plain) > 5)
                throw new InvalidOperationException($"HDR tail ended at the wrong instant: {At(500)}, {At(760)}, {At(1136)}, {At(1137)}.");

            if (start.Halo <= 0 || after.Halo <= 0 || after.Halo >= start.Halo
                || Math.Abs(start.HaloLight - start.Final) > 3 || Math.Abs(after.HaloLight - after.Final) > 3)
                throw new InvalidOperationException($"Outer HDR halo lost the core luminance curve: {start}, {after}.");

            var short100 = shortLine.Single(f => f.Ms == 100);
            var short300 = shortLine.Single(f => f.Ms == 300);
            if (Math.Abs(short100.Final - after.Final) > 3 || Math.Abs(short100.Residual - after.Residual) > 3
                || Math.Abs(short300.Final - At(300).Final) > 3 || !shortLine.Single(f => f.Ms == 600).Retiring
                || shortLine[^1].Retiring || Math.Abs(shortLine[^1].Final - shortLine[^1].Plain) > 5)
                throw new InvalidOperationException($"A following cue changed the previous HDR exit: {short100}, {short300}, {shortLine[^1]}.");

            if (fractional[1].Final < 395 || fractional[2].Final < 395 || unfinished.Single(f => f.Ms == 100).Final > 250)
                throw new InvalidOperationException($"A split word lost its endpoint or lit unfinished ink: {fractional[1]}, {fractional[2]}, {unfinished[4]}.");

            if (noGain.Max(f => f.Final) > 201 || standard.Any(f => f.Retiring || f.Final > 201)
                || zero.Single(f => f.Ms == 500) is not { Plain: < 1, Final: > 40 } || zero[^1].Final > 1
                || extreme.Max(f => f.Final) > 4001 || extreme[^1].Retiring
                || low.Single(f => f.Ms == 600).Retiring || Math.Abs(low[1].Final - 220) > 2
                || Math.Abs(partial[0].Final - partial[1].Final) > 3 || Math.Abs(partial[1].Plain - 140) > 2 || partial[1].Final is < 275 or > 340
                || dark.Max(f => f.Final) > 12 || dark.Single(f => f.Ms == 600).Retiring)
                throw new InvalidOperationException($"Unexpected HDR exit: {noGain[1]}, {zero[8]}, {extreme[^1]}, {partial[0]}, {partial[1]}, {dark[1]}.");
            return new { frames, defaults, capped, shortLine, noGain, standard, zero, extreme, low, partial, dark, fractional, unfinished };

            InkSample At(int ms) => frames.Single(f => f.Ms == ms);
        }
        finally
        {
            TimeProgressBus.SetClock(null);
            _lyrics.LyricsRegion = region;
        }

        List<InkSample> Run(PlaybackHdrColor hdr, int nextDuration = 2000, bool flowWave = true,
            double opacity = .5, double amount = 5, double initialOpacity = 1, Windows.UI.Color? color = null, int threeCellDuration = 0, bool distanceFade = false)
        {
            position = 0;
            bool threeCells = threeCellDuration > 0;
            int cut = threeCells ? 3487 : 2000;
            LyricsSettingsBus.Publish(new("Yu Gothic UI", CanvasHorizontalAlignment.Left, true,
                1, 6, amount, 0, 0, 500, distanceFade, distanceFade, opacity, .7, 0,
                flowWave ? EasingType.FlowWave : EasingType.Sine, flowWave ? EaseMode.FlowWave : EaseMode.Out,
                .5, 120, color.HasValue, color ?? Colors.White));
            string gap = new('\u3000', 2);
            string indent = new('\u3000', 9);
            UILyricsBus.Publish([
                new() { EndMs = cut, Words = [
                    new() { Word = "に" + gap, DurationMs = 100 },
                    new() { Word = threeCells ? "に" : "に" + gap, StartMs = 100, DurationMs = 100 },
                    new() { Word = threeCells ? gap + "に" : "に", StartMs = threeCells ? 1950 : 1000,
                        DurationMs = threeCells ? threeCellDuration : 1000 }] },
                new() { StartMs = cut, EndMs = cut + nextDuration,
                    Words = [new() { Word = indent + "次", StartMs = cut, DurationMs = 100 }] },
                new() { StartMs = cut + nextDuration, EndMs = cut + nextDuration + 2000,
                    Words = [new() { Word = indent + "行", StartMs = cut + nextDuration, DurationMs = 100 }] }
            ], animateChange: false);
            _lyrics.OnUpdate(target, TimeSpan.Zero, hdr);
            DrawLyricsProbe(target, hdr);
            var line = ((List<RenderLyricsLine>)linesField.GetValue(_lyrics)!)[0];
            var middle = line.PrimaryRenderChars[3];
            var final = line.PrimaryRenderChars[^1];
            if (threeCells && final.EndMs != 1950 + threeCellDuration)
                throw new InvalidOperationException($"Fractional character division changed word end to {final.EndMs:R}.");
            Advance(cut - 1);
            // In the very same frame compare a settled glyph, 40% residual light and the actual held final word.
            if (flowWave) middle.GlowTransition.JumpTo(.4 * Math.Min(1, amount));
            if (initialOpacity < 1) line.PlayedPrimaryOpacityTransition.JumpTo(initialOpacity);
            int outside = -1;
            var samples = new List<InkSample> { Sample(-1) };
            position = cut;
            _lyrics.OnUpdate(target, TimeSpan.Zero, hdr);
            foreach (int ms in new[] { 0, 1, 50, 100, 200, 300, 400, 500, 600, 650, 760, 800, 1000, 1100, 1136, 1137, 1151 })
            {
                Advance(cut + ms);
                if (nextDuration == 300 && ms == 300 && !((List<RenderLyricsLine>)linesField.GetValue(_lyrics)!)[2].IsPlayingLastFrame)
                    throw new InvalidOperationException("The short-line fixture must actually advance to the next row.");
                samples.Add(Sample(ms));
            }
            return samples;

            InkSample Sample(int ms)
            {
                DrawLyricsProbe(target, hdr);
                byte[] pixels = target.GetPixelBytes();
                // Anchor the outer halo to the actual rightmost opaque ink pixel, including
                // viewport margins and DirectWrite side bearings. Other rows start beyond x=300.
                if (ms == 0)
                {
                    for (int i = 0; i < pixels.Length; i += 8)
                    {
                        int x = (i / 8) % width;
                        if (x < 300 && ReadHalf(pixels, i + 6) > .99f) outside = Math.Max(outside, x + 4);
                    }
                }
                // Premultiplied FP16 peaks include the actual defocus and opacity at each glyph.
                double first = 0, second = 0, last = 0, halo = 0, haloLight = 0;
                for (int i = 0; i < pixels.Length; i += 8)
                {
                    int x = (i / 8) % width;
                    double nits = 80 * Luminance(pixels, i);
                    if (x < middle.LayoutRect.X - 10) first = Math.Max(first, nits);
                    else if (x < final.LayoutRect.X - 10) second = Math.Max(second, nits);
                    else if (x < 300)
                    {
                        last = Math.Max(last, nits);
                        if (x == outside && nits > halo && ReadHalf(pixels, i + 6) > .0001f)
                        {
                            halo = nits;
                            haloLight = nits / ReadHalf(pixels, i + 6);
                        }
                    }
                }
                return new(ms, Math.Round(first, 2), Math.Round(second, 2), Math.Round(last, 2),
                    Math.Round(halo, 2), Math.Round(haloLight, 2), line.IsWordEffectsRetiring);
            }

            void Advance(long time)
            {
                while (position < time)
                {
                    long step = Math.Min(20, time - position);
                    position += step;
                    _lyrics.OnUpdate(target, TimeSpan.FromMilliseconds(step), hdr);
                }
            }
        }
    }
}
