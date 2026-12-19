using AnimatedWin2dControls.Controls.AnimatedLyricsLineControl;
using AnimatedWin2dControls.Messages;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using System.Runtime.InteropServices.WindowsRuntime;
using Windows.Graphics.Imaging;
using WinUIMusicPlayer.DesktopLyrics;

internal static class TaskbarLayoutChecks
{
    private const string Sample = "青春でなにが悪い";
    private static readonly DesktopLyricsStyle Style = new(36, "Segoe UI", Microsoft.UI.Colors.White, 400,
        true, true, false, false, false, 0, 0, 0, 0, true, 50);

    private static LyricLine Line(int start, string text, string translation = "", string pronunciation = "") => new()
    {
        StartMs = start,
        EndMs = start + 10000,
        Words = [new() { Word = text, StartMs = start, DurationMs = 10000 }],
        TransLateText = translation,
        PronunciationText = pronunciation
    };

    public static async Task RunAsync(string output)
    {
        int checks = 0;
        void Check(bool condition, string message)
        {
            if (!condition) throw new InvalidOperationException(message);
            checks++;
        }

        Application.Current.Resources.MergedDictionaries.Add(new ResourceDictionary { Source = new Uri("ms-appx:///Themes/Generic.xaml") });
        var host = new ContentPresenter
        {
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            VerticalContentAlignment = VerticalAlignment.Stretch
        };
        var region = new Grid
        {
            Width = 442, Height = 70 / 1.5,
            Background = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 11, 33, 51)),
            Children = { host }
        };
        var window = new Window { Content = new Grid { Children = { region } } };
        window.AppWindow.Resize(new Windows.Graphics.SizeInt32(1300, 500));
        window.AppWindow.Move(new Windows.Graphics.PointInt32(-30000, -30000));
        try
        {
            using var renderer = new TextBlockLyricsRenderer(taskbar: true);
            host.Content = renderer.Content;
            renderer.SetStyle(Style);
            const string longText = "从清晨到日落 across the river 去看不一样的天空 一起找回青春的约定 La lumière étoilée 한국어 日本語";
            var untimed = Line(90000, longText);
            untimed.EndMs = untimed.StartMs;
            renderer.SetLyrics([
                Line(0, Sample),
                Line(10000, Sample, "青春有什么错"),
                Line(20000, Sample, "青春有什么错", "seishun de nani ga warui"),
                Line(30000, Sample, "   ", "seishun"),
                Line(40000, Sample, "  ", "  "),
                Line(50000, "青春的约定 La lumière étoilée 한국어 日本語"),
                Line(60000, Sample, longText, longText),
                Line(70000, longText + longText + longText, "译文", "pinyin"),
                Line(80000, "再见"),
                untimed
            ]);
            window.Activate();
            // The production composition transition uses a 110 ms fade-out and 260 ms fade-in.
            await Task.Delay(500);
            File.AppendAllText(output, $"XamlRoot scale={region.XamlRoot.RasterizationScale}, DIP={region.ActualWidth}x{region.ActualHeight}\n");
            var blocks = TextBlocks(renderer.Content).ToArray();
            Check(blocks.Length == 3, "Expected all three TextBlocks in the production template");
            var (pron, main, trans) = (blocks[0], blocks[1], blocks[2]);

            async Task Capture(string label, int width = 663, int height = 70)
            {
                region.UpdateLayout();
                await Task.Delay(80);
                var bitmap = new RenderTargetBitmap();
                await bitmap.RenderAsync(region, width, height);
                var pixels = (await bitmap.GetPixelsAsync()).ToArray();
                int w = bitmap.PixelWidth, h = bitmap.PixelHeight;
                int left = w, top = h, right = -1, bottom = -1;
                for (int y = 0; y < h; y++)
                for (int x = 0; x < w; x++)
                {
                    if (pixels[4 * (y * w + x) + 2] < 80) continue;
                    left = Math.Min(left, x);
                    top = Math.Min(top, y);
                    right = Math.Max(right, x);
                    bottom = Math.Max(bottom, y);
                }
                File.AppendAllText(output, $"{label} {w}x{h} font={main.FontSize:F2} layout={main.ActualWidth:F1}x{main.ActualHeight:F1} ink={right-left+1}x{bottom-top+1} margins={left},{top},{w-1-right},{h-1-bottom}\n");
                Check(right >= left && left > 0 && top > 0 && right < w - 1 && bottom < h - 1, $"{label}: blank or clipped frame");
                using var stream = File.Create(Path.Combine(AppContext.BaseDirectory, label + ".png")).AsRandomAccessStream();
                var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, stream);
                encoder.SetPixelData(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Ignore, (uint)w, (uint)h, 96, 96, pixels);
                await encoder.FlushAsync();
            }

            void Rows(bool pronunciation, bool translation)
            {
                region.UpdateLayout();
                Check(main.Visibility == Visibility.Visible && main.ActualHeight > 0 &&
                    (pron.Visibility == Visibility.Visible) == pronunciation &&
                    (trans.Visibility == Visibility.Visible) == translation,
                    $"Unexpected tracks at {region.ActualWidth}×{region.ActualHeight}: {pron.Visibility}/{main.Visibility}/{trans.Visibility}");
                double bottom = 0;
                foreach (var row in blocks.Where(b => b.Visibility == Visibility.Visible))
                {
                    var origin = row.TransformToVisual(region).TransformPoint(default);
                    Check(origin.Y >= bottom - 1 && origin.Y + row.ActualHeight <= region.ActualHeight + 1,
                        $"Overlapping or clipped row: {row.Text} at {origin.Y} height {row.ActualHeight}");
                    bottom = origin.Y + row.ActualHeight;
                }
            }

            void Resize(double width, double height)
            {
                region.Width = width;
                region.Height = height;
                region.UpdateLayout();
            }

            async Task Seek(long time)
            {
                renderer.SetPlaybackTime(time);
                await Task.Delay(500);
                region.UpdateLayout();
            }

            Rows(false, false);
            double single = main.FontSize;
            Check(single > 18 && single <= Style.FontSize, "Empty tracks must not cap single-line size");
            await Capture("single");
            await Seek(10000);
            Rows(false, true);
            double two = main.FontSize;
            Check(two < single, "A translation needs its own space");
            await Capture("double");
            await Seek(20000);
            Rows(true, true);
            Check(main.FontSize < two, "Expected three distinct track budgets");
            await Capture("triple");

            renderer.SetStyle(Style with { FontSize = 8 });
            Rows(true, true);
            Check(blocks.All(b => b.FontSize <= 8), "Small user-selected limits must also apply to the auxiliary lines");
            renderer.SetStyle(Style);
            Resize(442, 36);
            Rows(false, true);
            Resize(442, 23);
            Rows(false, false);
            Resize(442, 7);
            Check(blocks.All(b => b.Visibility == Visibility.Collapsed), "Extreme height must not leave glyph fragments");
            foreach (double width in new[] { 0, 1 })
            {
                Resize(width, 46);
                Check(blocks.All(b => b.Visibility == Visibility.Collapsed), "No ink should remain at zero or one DIP");
            }
            Resize(442, 47);
            Rows(true, true);
            renderer.SetStyle(Style with { ShowPronunciation = false, ShowTranslation = false });
            await Task.Delay(500);
            Rows(false, false);
            Check(main.FontSize == single, "Explicitly hidden tracks must give the space back");
            renderer.SetStyle(Style);
            await Seek(30000);
            Rows(true, false);
            await Seek(40000);
            Rows(false, false);
            Check(main.FontSize == single, "Whitespace-only tracks must have no layout cost");

            // Exercise different DIP budgets for the same output rectangle without changing the machine's DPI.
            foreach (double scale in new[] { 1, 1.25, 1.5, 2 })
            {
                Resize(663 / scale, 70 / scale);
                Rows(false, false);
                await Capture($"scale-{scale * 100}");
            }
            Check(main.FontSize < single, "Shrinking the DIP budget must trigger a new fit");
            Resize(442, 47);
            renderer.SetStyle(Style with { FontFamily = "Microsoft YaHei UI", FontWeight = 700, FontSize = 16 });
            Rows(false, false);
            Check(main.FontSize == 16 && main.FontWeight.Weight == 700, "Changed font limit/weight not applied");
            renderer.SetStyle(Style);
            Rows(false, false);
            Check(main.FontSize == single, "Restoring the font must remeasure the current text");

            Resize(185, 64);
            await Seek(50000);
            Rows(false, false);
            Check(main.ActualHeight > main.FontSize * 2 && !main.IsTextTrimmed, "The main text should wrap before scrolling");
            await Capture("wrapped", 370, 128);
            await Seek(60000);
            Rows(true, true);
            Check(trans.IsTextTrimmed && pron.IsTextTrimmed && !main.IsTextTrimmed, "Only long auxiliaries should be trimmed");
            await Capture("auxiliary", 370, 128);
            Resize(442, 180);
            Rows(true, true);
            Check(trans.ActualHeight > 2 * trans.FontSize, $"Spare height should allow a second translation line: {trans.ActualHeight:F1} DIP at {trans.FontSize}");

            Resize(442, 47);
            await Seek(70000);
            Check(main.ActualWidth > region.ActualWidth && trans.Visibility == Visibility.Visible,
                "A scrolling main line must reclaim any spare height for translation");
            Resize(150, 32);
            Rows(false, true);
            Resize(150, 26);
            Rows(false, false);
            double X() => main.TransformToVisual(region).TransformPoint(default).X;
            double first = X();
            await Capture("start", 300, 52);
            renderer.SetPlaybackTime(75000);
            await Capture("middle", 300, 52);
            double middle = X();
            renderer.SetPlaybackTime(79999);
            await Capture("end", 300, 52);
            double last = X();
            Check(first >= 0 && middle < first && last < middle && last + main.ActualWidth <= region.ActualWidth + 1,
                $"Unexpected pan: {first}, {middle}, {last}, width {main.ActualWidth}");
            renderer.SetPlaybackTime(75000);
            await Task.Delay(80);
            Check(X() == middle, "Reverse seek must restore mid-line position");
            renderer.SetOffset(5000);
            await Task.Delay(80);
            Check(X() == first, "Adjusting the lyric offset must reset progress");
            renderer.SetOffset(0);
            long clock = 70000;
            TimeProgressBus.SetClock(() => clock);
            try
            {
                renderer.SetIsPlaying(true);
                await Task.Delay(150);
                Check(X() == first, "The live clock must drive the visible scrolling line");
                renderer.SetSuspended(true);
                clock = 75000;
                await Task.Delay(100);
                Check(X() == first, "A suspended line should stop tracking");
                renderer.SetSuspended(false);
                await Task.Delay(150);
                Check(X() == middle, "Resuming must catch up to the live clock");
                renderer.SetIsPlaying(false);
                clock = 79999;
                await Task.Delay(100);
                Check(X() == middle, "Paused lyrics must not pan");
            }
            finally { TimeProgressBus.SetClock(null); }
            renderer.SetPlaybackTime(74999);
            await Task.Delay(100);
            Check(X() > last, "Before the track duration is available, the line still has time to pan");
            renderer.SetTrackDuration(75000);
            await Task.Delay(100);
            Check(X() == last, "The track duration should clamp progress at the end of the song");
            renderer.SetTrackDuration(0);
            await Seek(80000);
            Rows(false, false);
            Check(X() >= 0 && main.Text == "再见", "The next short line inherited a pan");
            await Seek(90000);
            Check(main.IsTextTrimmed && X() >= 0, "No valid timing should use static ellipsis");
            renderer.SetLyrics(null);
            await Task.Delay(500);
            region.UpdateLayout();
            Check(string.IsNullOrEmpty(main.Text) && renderer.LastTextBounds is null, "Removed lyrics must not leave stale text");

            const string ttml = """
                <tt xmlns="http://www.w3.org/ns/ttml"><body><div>
                <p begin="0s" end="10s">首句不要丢失&#13;&#10;第二句也要保留&#10;最后一句文字</p>
                <p begin="10s" end="15s">下一句</p>
                </div></body></tt>
                """;
            var projected = await PlaybackTimingChecks.LoadAsync(ttml);
            var multiline = string.Concat(projected.First(l => l.StartMs == 0).Words.Select(w => w.Word));
            Check(multiline.Contains('\n') && multiline.EndsWith("最后一句文字", StringComparison.Ordinal),
                "The TTML fixture should deliver explicit breaks to the renderer");
            // Isolate hard line breaks from any pronunciation generated during projection.
            renderer.SetStyle(Style with { ShowPronunciation = false });
            renderer.SetPlaybackTime(0);
            renderer.SetLyrics(projected);
            await Seek(0);
            Rows(false, false);
            await Capture("ttml-start", 300, 52);
            Check(X() >= 0 && main.ActualWidth > region.ActualWidth && !main.Text.Contains('\n') && !main.Text.Contains('\r') &&
                main.Text.EndsWith("最后一句文字", StringComparison.Ordinal) && !main.IsTextTrimmed,
                "A one-line taskbar must pan all TTML segments, not just the first");
            renderer.SetPlaybackTime(9999);
            await Capture("ttml-end", 300, 52);
            Check(X() < 0 && Math.Abs(X() + main.ActualWidth - (region.ActualWidth - 4)) <= 1,
                "The final TTML characters must reach the viewport");
            Resize(442, 180);
            Rows(false, false);
            Check(main.Text == multiline && main.ActualHeight > 3 * main.FontSize && !main.IsTextTrimmed,
                "A taller taskbar should restore the original explicit line breaks");
            Resize(150, 26);
            await Seek(10000);
            Check(main.Text == "下一句" && X() >= 0, "A normal TTML line inherited the previous offset");

            const string plain = "[00:10.00]first\n[01:10.00]" + longText;
            var live = await PlaybackTimingChecks.LoadAsync(plain, 0);
            var replay = await PlaybackTimingChecks.LoadAsync(plain, 75);
            Check(!live[0].UsesTrackEnd && live[^1].UsesTrackEnd && live[^1].EndMs == 72000 &&
                replay[^1].UsesTrackEnd && replay[^1].EndMs == 77000, "Only the implicit final line follows track duration");
            renderer.SetLyrics(live);
            await Seek(70000);
            double leftEdge = X();
            await Seek(71800);
            double travel = leftEdge - X();
            Check(travel > 30, "Unknown duration should use the original two-second fallback");
            async Task CheckPan(double expected, string stage)
            {
                await Task.Delay(80);
                double actual = (leftEdge - X()) / travel;
                Check(Math.Abs(actual - expected) * travel < 2, $"{stage}: expected {expected:P2}, got {actual:P2}");
            }

            renderer.SetTrackDuration(75000);
            await CheckPan(.325, "First stream duration arrived");
            renderer.SetLyrics(replay, 75000);
            await CheckPan(.325, "Replay with known duration");
            renderer.SetTrackDuration(78000);
            await CheckPan(.15625, "Duration corrected");
            renderer.SetOffset(-2000);
            await CheckPan(.35, "Negative lyric offset");
            renderer.SetOffset(1000);
            await CheckPan((800.0 / 7000 - .1) / .8, "Positive lyric offset");
            renderer.SetOffset(0);
            renderer.SetLyrics(live);
            await CheckPan(1, "Next unknown track must not inherit the old duration");
            var explicitEnd = await PlaybackTimingChecks.LoadAsync(
                $"<tt xmlns=\"http://www.w3.org/ns/ttml\"><body><div><p begin=\"70s\" end=\"72s\">{longText}</p></div></body></tt>", 0);
            renderer.SetLyrics(explicitEnd, 75000);
            Check(!explicitEnd[^1].UsesTrackEnd, "An explicit TTML end must survive projection");
            await CheckPan(1, "Explicit TTML end must not expand");
            renderer.SetTrackDuration(71000);
            renderer.SetPlaybackTime(70500);
            await CheckPan(.5, "Explicit TTML end clamped to a shorter track");
            var early = await PlaybackTimingChecks.LoadAsync("[00:01.00]" + longText, 0);
            Check(early[^1].EndMs == 10500, "Early final lyric uses the 10.5s placeholder");
            renderer.SetLyrics(early);
            await Seek(10500);
            renderer.SetTrackDuration(20000);
            await CheckPan(.5, "Late duration supersedes the 10.5s placeholder");

            using var floating = new TextBlockLyricsRenderer();
            floating.SetStyle(Style);
            floating.SetLyrics([Line(0, multiline, "translation", "pronunciation")]);
            host.Content = floating.Content;
            Resize(210, 40);
            var rows = TextBlocks(floating.Content).ToArray();
            Check(rows.Length == 3 && rows[1].Text == multiline && rows[1].FontSize == 36 && Math.Abs(rows[0].FontSize - 36 * .6) < .01 && rows[2].FontSize == 27 &&
                rows.All(b => b.TextWrapping == TextWrapping.Wrap && b.Visibility == Visibility.Visible),
                "Floating lyrics must preserve the configured font and wrapping");
            File.AppendAllText(output, $"{checks} assertions passed\n");
        }
        finally { window.Close(); }
    }

    private static IEnumerable<TextBlock> TextBlocks(DependencyObject element)
    {
        if (element is TextBlock text) yield return text;
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(element); i++)
            foreach (var block in TextBlocks(VisualTreeHelper.GetChild(element, i))) yield return block;
    }
}
