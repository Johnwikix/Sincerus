using AnimatedWin2dControls.Interop;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Media;
using WinUIMusicPlayer.DesktopLyrics;
using WinUIMusicPlayer.Helper.Animations;

internal sealed partial class RegressionApplication
{
    private static async Task CheckSwitchLifetimeAsync(string output)
    {
        Application.Current.Resources.MergedDictionaries.Add(new ResourceDictionary { Source = new Uri("ms-appx:///Themes/Generic.xaml") });
        var host = new Grid();
        var window = new Window { Content = host };
        window.AppWindow.Resize(new Windows.Graphics.SizeInt32(640, 320));
        window.AppWindow.Move(new Windows.Graphics.PointInt32(-30000, -30000));
        window.AppWindow.Show(false);
        try
        {
            var label = new TextBlock { Text = "start", Opacity = .75 };
            host.Children.Add(label);
            await WaitAsync(() => label.IsLoaded);
            var animator = new TextBlockSwitchAnimator(label);
            var visual = ElementCompositionPreview.GetElementVisual(label);
            int stale = 0;
            foreach (bool enabled in new[] { true, false })
            {
                animator.IsEnabled = true;
                animator.Switch(() => stale++);
                animator.IsEnabled = enabled;
                animator.Switch(() => label.Text = "latest", fadeOutFirst: false);
                Check(label.Text == "latest", "The direct switch must publish text synchronously");
                await CommitAfterCollectionAsync();
                await Task.Delay(600);
                Check(stale == 0 && Math.Abs(visual.Opacity - label.Opacity) < .001,
                    $"Fast replacement enabled={enabled}: {stale} stale callbacks, opacity={visual.Opacity}");
                label.Text = "reset";
            }

            animator.IsEnabled = true;
            animator.Switch(() => label.Text = "reattached");
            host.Children.Clear();
            await WaitAsync(() => !label.IsLoaded);
            await CommitAfterCollectionAsync();
            await Task.Delay(300);
            host.Children.Add(label);
            await WaitAsync(() => label.IsLoaded);
            Check(label.Text == "reattached" && Math.Abs(visual.Opacity - label.Opacity) < .001,
                $"Reattach: {label.Text}, opacity={visual.Opacity}");

            int uiThread = Environment.CurrentManagedThreadId;
            int appliedOn = 0;
            await Task.Run(() => animator.Switch(() => appliedOn = Environment.CurrentManagedThreadId));
            await WaitAsync(() => appliedOn != 0);
            Check(appliedOn == uiThread, "The switch callback ran off the XAML thread");
            host.Children.Clear();
            File.AppendAllText(output, "Immediate, disabled, unload/reload and background requests passed.\n");

            foreach (bool taskbar in new[] { true, false })
            {
                await CheckEmptySnapshotsAsync(host, taskbar);
                File.AppendAllText(output, $"Taskbar={taskbar}, empty snapshots, intro and fallback passed.\n");
                var owner = await DisposeRendererAsync(host, taskbar);
                await CommitAfterCollectionAsync();
                await Task.Delay(550);
                Check(ContainsText(host, "suspended"), "A retired switch updated text after disposal");
                // Keep the native visual tree alive, just as a closing ContentControl may.
                // Neither its SizeChanged events nor a cancelled batch can retain the renderer.
                for (int i = 0; i < 6 && owner.IsAlive; ++i)
                    await CommitAfterCollectionAsync();
                Check(!owner.IsAlive, $"Disposed renderer retained by content, taskbar={taskbar}");
                host.Children.Clear();
                await CommitAfterCollectionAsync();
                File.AppendAllText(output, $"Taskbar={taskbar}, suspended switch, 32 rapid replacements, duplicate dispose and weak reference passed.\n");
            }
        }
        finally { window.Close(); }

        static async Task CommitAfterCollectionAsync()
        {
            GC.Collect();
            await Task.Run(GC.WaitForPendingFinalizers);
            GC.Collect();
            int frames = 0;
            var submitted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var clock = FrameEventSubscription.SubscribeRendering(() =>
            {
                if (++frames == 3) submitted.TrySetResult();
            });
            await submitted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        }

        static async Task WaitAsync(Func<bool> ready)
        {
            for (int i = 0; i < 100 && !ready(); ++i) await Task.Delay(30);
            Check(ready(), "WinUI load, unload or animation completion timed out");
        }

        static async Task CheckEmptySnapshotsAsync(Grid host, bool taskbar)
        {
            using var renderer = new TextBlockLyricsRenderer(taskbar);
            var root = (Grid)renderer.Content;
            host.Children.Add(root);
            try
            {
                renderer.SetLyrics([]);
                await WaitAsync(() => root.IsLoaded && TextBlocks(root).Count() == 3);
                var blocks = TextBlocks(root).ToArray();
                void CheckEmpty(string stage)
                {
                    Check(blocks.All(b => string.IsNullOrEmpty(b.Text)),
                        $"Taskbar={taskbar}, {stage}: [{string.Join(", ", blocks.Select(b => b.Text))}]");
                }
                CheckEmpty("initial empty snapshot");

                var original = Lyrics("original");
                original[0].TransLateText = "translation";
                original[0].PronunciationText = "pronunciation";
                renderer.SetLyrics(original);
                await CommitAfterCollectionAsync();
                Check(ContainsText(root, "original"), "Original line was never displayed");

                // Playback clears the last track before the next asynchronous parse can finish.
                renderer.SetLyrics(Lyrics("pending"));
                renderer.SetLyrics([]);
                await CommitAfterCollectionAsync();
                await Task.Delay(300);
                CheckEmpty("empty snapshot during fade-out");

                renderer.SetLyrics(original);
                renderer.SetLyrics(Lyrics("pending when hidden"));
                renderer.SetLyrics(null);
                renderer.SetSuspended(true);
                CheckEmpty("suspending after clear");
                renderer.SetLyrics([]);
                renderer.SetSuspended(false);
                await CommitAfterCollectionAsync();
                CheckEmpty("empty resync on resume");

                renderer.SetLyrics(original);
                var intro = Lyrics("after intro");
                intro[0].StartMs = intro[0].Words[0].StartMs = 2000;
                renderer.SetLyrics(intro);
                renderer.SetPlaybackTime(1999);
                await CommitAfterCollectionAsync();
                await Task.Delay(300);
                CheckEmpty("before new track's first timestamp");
                renderer.SetPlaybackTime(2000);
                Check(ContainsText(root, "after intro"), "The new first line did not appear on time");

                renderer.SetLyrics([]);
                var fallback = Lyrics("lyrics unavailable");
                fallback[0].Words[0].DurationMs = 0;
                renderer.SetLyrics(fallback);
                await CommitAfterCollectionAsync();
                await Task.Delay(300);
                Check(ContainsText(root, "lyrics unavailable"), "Late clear replaced the no-lyrics fallback");
            }
            finally { host.Children.Clear(); }
        }

        static IEnumerable<TextBlock> TextBlocks(DependencyObject element)
        {
            if (element is TextBlock label) yield return label;
            for (int i = 0; i < VisualTreeHelper.GetChildrenCount(element); i++)
                foreach (var child in TextBlocks(VisualTreeHelper.GetChild(element, i))) yield return child;
        }

        static bool ContainsText(DependencyObject element, string expected) =>
            TextBlocks(element).Any(label => label.Text == expected);

        static async Task<WeakReference> DisposeRendererAsync(Grid host, bool taskbar)
        {
            using var renderer = new TextBlockLyricsRenderer(taskbar);
            var root = (Grid)renderer.Content;
            renderer.SetLyrics(Lyrics("start"));
            host.Children.Add(root);
            await WaitAsync(() => root.IsLoaded && ContainsText(root, "start"));
            await CommitAfterCollectionAsync();
            renderer.SetLyrics(Lyrics("suspended"));
            renderer.SetSuspended(true);
            Check(ContainsText(root, "suspended"), "Suspension did not settle the pending text");
            renderer.SetSuspended(false);
            for (int i = 0; i < 32; ++i)
                renderer.SetLyrics(Lyrics("rapid " + i));
            renderer.Dispose();
            return new WeakReference(renderer);
        }
    }
}
