using BassPlayerIpc.Shared;
using Microsoft.Extensions.DependencyInjection;
using WinUIMusicPlayer;
using WinUIMusicPlayer.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Documents;
using WinUIMusicPlayer.Utils;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Composition;
using System.Reflection;
using WinUIMusicPlayer.Controls;
using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.View.Controls;

internal sealed partial class RegressionApplication
{
    private async Task CheckLocalControlsAsync(Window window, Music song)
    {
        song.Title = "A long shipping row title that must overflow its constrained column and keep its existing hover behavior";
        song.Author = "A long shipping row artist name with multiple words";
        song.Album = "A long shipping row album name with multiple words";
        song.Extension = "FLAC";
        song.SampleRate = 44100;
        song.BitDepth = 16;
        song.Channel = 2;
        var row = new MusicListRowControl { Music = song, Width = 700 };
        var panel = new Grid { Children = { row } };
        window.Content = panel;
        await Wait(() => row.IsLoaded);
        var scrolls = Descendants<AutoScrollView>(row).ToArray();
        Check(scrolls.Length == 3 && scrolls.All(scroll => !scroll.IsPlaying), "shipping row creates three local controls with scrolling initially stopped");
        Check(ReferenceEquals(row.TitleElement, scrolls[0].Child) && ((TextBlock)scrolls[0].Child!).Text == song.Title,
            "shipping row compiled bindings populate the local title control");
        var badges = Descendants<TrackBadges>(row).Single();
        var qualityBadge = (Border)badges.Content;
        var qualityText = (TextBlock)qualityBadge.Child;
        Check(qualityBadge.Visibility == Visibility.Visible && qualityText.Text == "CD",
            "shipping row shows the quality badge without an appearance setting");
        song.FileMqa = true;
        await Wait(() => qualityText.Text == "MQA");
        Check(qualityBadge.Visibility == Visibility.Visible && ToolTipService.GetToolTip(qualityBadge) is null
            && Microsoft.UI.Xaml.Automation.AutomationProperties.GetName(qualityText) == "MQA",
            "verified MQA replaces CD in the same accessible badge without a tooltip");
        song.PlaybackMqa = true;
        song.FileMqa = false;
        Check(qualityText.Text == "MQA" && ToolTipService.GetToolTip(qualityBadge) is null,
            "playback evidence alone keeps the same short badge without processing details");
        song.FileMqa = true;
        song.PlaybackMqa = false;
        Check(qualityText.Text == "MQA" && song.IsMqa, "ending playback retains independent file evidence");
        song.FileMqa = false;
        await Wait(() => qualityText.Text == "CD");
        Check(ToolTipService.GetToolTip(qualityBadge) is string { Length: > 0 },
            "clearing MQA restores the standard quality label and tooltip");
        var entered = typeof(MusicListRowControl).GetMethod("AutoScrollHover_PointerEntered", BindingFlags.NonPublic | BindingFlags.Instance)!;
        var exited = typeof(MusicListRowControl).GetMethod("AutoScrollHover_PointerExited", BindingFlags.NonPublic | BindingFlags.Instance)!;
        var canceled = typeof(MusicListRowControl).GetMethod("AutoScrollHover_PointerCanceled", BindingFlags.NonPublic | BindingFlags.Instance)!;
        var sourceField = typeof(RedirectVisualView).GetField("childVisualSurface", BindingFlags.NonPublic | BindingFlags.Instance)!;
        CompositionVisualSurface? Source(AutoScrollView scroll) => (CompositionVisualSurface?)sourceField.GetValue(scroll);
        Check(scrolls.All(scroll => Source(scroll) is null), "shipping row does not create any redirected surface before hover");
        entered.Invoke(row, [scrolls[0], null]);
        await Wait(() => Source(scrolls[0])?.SourceVisual is not null);
        Check(scrolls[0].IsPlaying, "shipping hover handler starts the local composition surface");
        Check(scrolls.Skip(1).All(scroll => Source(scroll) is null), "hover creates only the surface for the selected column");
        canceled.Invoke(row, [scrolls[0], null]);
        await Wait(() => Source(scrolls[0])?.SourceVisual is null);
        Check(!scrolls[0].IsPlaying, "shipping pointer cancellation stops scrolling");
        entered.Invoke(row, [scrolls[0], null]);
        await Wait(() => Source(scrolls[0])?.SourceVisual is not null);
        exited.Invoke(row, [scrolls[0], null]);
        Check(!scrolls[0].IsPlaying && Source(scrolls[0])?.SourceVisual is null, "shipping pointer exit restores the original XAML visual");
        entered.Invoke(row, [scrolls[0], null]);
        await Wait(() => Source(scrolls[0])?.SourceVisual is not null);
        var reentryEvents = new List<string>();
        void ReenterHoverOnLoaded(object sender, RoutedEventArgs args)
        {
            entered.Invoke(row, [scrolls[0], null]);
            reentryEvents.Add($"Loaded[IsLoaded={row.IsLoaded}, IsPlaying={scrolls[0].IsPlaying}]");
        }
        void RecordUnloaded(object sender, RoutedEventArgs args) => reentryEvents.Add($"Unloaded[IsLoaded={row.IsLoaded}, IsPlaying={scrolls[0].IsPlaying}]");
        row.Loaded += ReenterHoverOnLoaded;
        row.Unloaded += RecordUnloaded;
        panel.Children.Remove(row);
        panel.Children.Add(row);
        await Wait(() => row.IsLoaded && reentryEvents.Count >= 2);
        await Task.Delay(100);
        Check(scrolls[0].IsPlaying && Source(scrolls[0])?.SourceVisual is not null,
            "shipping row can hover-scroll after same-turn reattachment: " + string.Join(", ", reentryEvents));
        row.Loaded -= ReenterHoverOnLoaded;
        row.Unloaded -= RecordUnloaded;
        foreach (var scroll in scrolls) entered.Invoke(row, [scroll, null]);
        row.Music = new Music { Id = 10001, Title = "replacement", Author = "artist", Album = "album" };
        Check(scrolls.All(scroll => !scroll.IsPlaying), "shipping recycled-row binding stops every scrolling control");
        await Wait(() => ((TextBlock)scrolls[0].Child!).Text == "replacement");
        Check(qualityBadge.Visibility == Visibility.Collapsed && qualityText.Text.Length == 0,
            "shipping recycled row hides the badge when the replacement has no quality classification");
        foreach (var scroll in scrolls) entered.Invoke(row, [scroll, null]);
        var unloaded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        row.Unloaded += (_, _) => unloaded.TrySetResult();
        panel.Children.Remove(row);
        await unloaded.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Check(scrolls.All(scroll => !scroll.IsPlaying && Source(scroll)?.SourceVisual is null), "shipping row unload clears hover state and composition sources");
        panel.Children.Add(row);
        await Wait(() => row.IsLoaded);
        Check(((TextBlock)scrolls[0].Child!).Text == "replacement" && scrolls.All(scroll => !scroll.IsPlaying),
            "shipping row reload keeps compiled bindings and stopped hover state");
        await CheckFileBadgesAsync(window);
        await CheckOutputPathAsync(window);
    }

    private async Task CheckFileBadgesAsync(Window window)
    {
        var original = App.Services;
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var detector = new MqaBadgeService((path, token) =>
        {
            if (path.EndsWith("pending.wav"))
            {
                started.TrySetResult();
                if (token.WaitHandle.WaitOne(TimeSpan.FromSeconds(4))) cancelled.TrySetResult();
            }
            return !path.EndsWith("plain.wav");
        });
        using var provider = new ServiceCollection().AddSingleton(detector).BuildServiceProvider();
        Music Fixture(string name)
        {
            var path = Path.Combine(AppContext.BaseDirectory, name + ".wav");
            File.WriteAllBytes(path, [0]);
            return new Music { Path = path, Extension = "WAV", CodecId = "pcm_s16le", Channel = 2, SampleRate = 44100, BitDepth = 16 };
        }
        var marked = Fixture("marked");
        var plain = Fixture("plain");
        var pending = Fixture("pending");
        try
        {
            App.Services = provider;
            var badge = new TrackBadges { Music = marked };
            var text = (TextBlock)((Border)badge.Content).Child;
            var panel = new Grid { Children = { badge } };
            var host = new Grid { Children = { panel } };
            window.Content = host;
            Check(!marked.IsMqa, "unplayed track starts without file evidence");
            await Wait(() => text.Text == "MQA");
            Check(marked.FileMqa && !marked.PlaybackMqa, "loaded badge lights asynchronously without playback");
            badge.Music = plain;
            await Wait(() => text.Text == "CD");
            await detector.WhenIdle;
            Check(!plain.IsMqa && marked.FileMqa, "recycled badge drops previous evidence");
            var events = new List<string>();
            badge.Loaded += (_, _) => events.Add($"Loaded({badge.IsLoaded})");
            badge.Unloaded += (_, _) => events.Add($"Unloaded({badge.IsLoaded})");
            panel.Children.Remove(badge);
            panel.Children.Add(badge);
            await Wait(() => events.Count >= 2 && badge.IsLoaded);
            var plainPath = plain.Path;
            plain.Path = marked.Path;
            await detector.WhenIdle;
            Check(plain.FileMqa && text.Text == "MQA", "file tracking survives same-turn reattachment: " + string.Join(", ", events));
            plain.Path = plainPath;
            await detector.WhenIdle;
            events.Clear();
            host.Children.Remove(panel);
            host.Children.Add(panel);
            await Wait(() => events.Count >= 2 && badge.IsLoaded);
            plain.Path = marked.Path;
            await detector.WhenIdle;
            Check(plain.FileMqa && text.Text == "MQA", "file tracking survives parent reattachment: " + string.Join(", ", events));
            plain.Path = plainPath;
            badge.Music = pending;
            await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            panel.Children.Remove(badge);
            await cancelled.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await detector.WhenIdle;
            Check(!pending.IsMqa, "unload cancels pending file probe and discards its late result");
        }
        finally
        {
            App.Services = original;
            await detector.StopAsync();
            foreach (var music in new[] { marked, plain, pending }) File.Delete(music.Path);
        }

        // Mixed-format MusicListRowControl + real TrackBadges alignment across Full (980) and Medium (780) tiers
        var mixedSongs = new Music[]
        {
            new() { Title = "Track MP3", Author = "Artist Alpha Long Name", Album = "Album One", Extension = "MP3", SampleRate = 44100, BitDepth = 16, Channel = 2, DiskNumber = 1, TrackNumber = 5, Duration = TimeSpan.FromSeconds(317) },
            new() { Title = "Track CD", Author = "Artist Beta", Album = "Album Two", Extension = "FLAC", SampleRate = 44100, BitDepth = 16, Channel = 2, DiskNumber = 0, TrackNumber = 7, Duration = TimeSpan.FromSeconds(155) },
            new() { Title = "Track HR", Author = "Artist Gamma", Album = "Album Three", Extension = "FLAC", SampleRate = 96000, BitDepth = 24, Channel = 2, DiskNumber = 0, TrackNumber = 6, Duration = TimeSpan.FromSeconds(171) },
            new() { Title = "Track DSD", Author = "Artist Delta", Album = "Album Four", Extension = "DSF", SampleRate = 2822400, BitDepth = 1, Channel = 2, DiskNumber = 1, TrackNumber = 10, Duration = TimeSpan.FromSeconds(78) },
            new() { Title = "Track MQA", Author = "Artist Epsilon", Album = "Album Five", Extension = "FLAC", SampleRate = 44100, BitDepth = 24, Channel = 2, FileMqa = true, DiskNumber = 0, TrackNumber = 0, Duration = TimeSpan.FromSeconds(10) }
        };
        var rowsHost = new StackPanel { Width = 980, HorizontalAlignment = HorizontalAlignment.Left };
        var mixedRows = mixedSongs.Select(m => new MusicListRowControl
        {
            Music = m,
            ShowTrackNumbers = true,
            ColumnTier = TrackListColumnTier.Full
        }).ToArray();
        foreach (var r in mixedRows) rowsHost.Children.Add(r);
        window.Content = rowsHost;
        await Wait(() => mixedRows.All(r => r.IsLoaded));
        rowsHost.UpdateLayout();

        void AssertRealRowsAligned(string label)
        {
            double LeftOf(MusicListRowControl r, string name) =>
                ((FrameworkElement)r.FindName(name)).TransformToVisual(rowsHost).TransformPoint(default).X;

            foreach (string colName in new[] { "AuthorButton", "TrackNumberText", "RowTrackBadges", "DurationText" })
            {
                double baseLeft = LeftOf(mixedRows[0], colName);
                for (int i = 1; i < mixedRows.Length; i++)
                {
                    double actualLeft = LeftOf(mixedRows[i], colName);
                    Check(Math.Abs(actualLeft - baseLeft) < 0.5,
                        $"{label}: row {i} {colName} left ({actualLeft:F1}) matches row 0 ({baseLeft:F1})");
                }
            }
        }
        AssertRealRowsAligned("980 DIP real Full tier");

        foreach (var r in mixedRows) r.ColumnTier = TrackListColumnTier.Medium;
        rowsHost.Width = 780;
        await Wait(() => Math.Abs(rowsHost.ActualWidth - 780) < 1);
        rowsHost.UpdateLayout();
        AssertRealRowsAligned("780 DIP real Medium tier");

        var backStyle = (Style)Application.Current.Resources["TitleBarBackButtonStyle"];
        var toggleStyle = (Style)Application.Current.Resources["TitleBarPaneToggleButtonStyle"];
        var navBar = new Grid { Height = 40, VerticalAlignment = VerticalAlignment.Top };
        var navButtons = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Stretch };
        var backBtn = new Button { Style = backStyle, IsEnabled = false };
        backBtn.Resources["TitleBarBackButtonBackgroundDisabled"] = new Microsoft.UI.Xaml.Media.SolidColorBrush(Microsoft.UI.Colors.Transparent);
        var toggleBtn = new Button { Style = toggleStyle };
        navButtons.Children.Add(backBtn);
        navButtons.Children.Add(toggleBtn);
        navBar.Children.Add(navButtons);
        window.Content = navBar;
        await Wait(() => backBtn.IsLoaded && toggleBtn.IsLoaded);
        navBar.UpdateLayout();
        var rootGrid = Descendants<Grid>(backBtn).First(g => g.Name == "RootGrid");
        Check(backBtn.ActualWidth >= 36 && backBtn.ActualHeight >= 32
            && toggleBtn.ActualWidth >= 36 && toggleBtn.ActualHeight >= 32
            && rootGrid.Background is Microsoft.UI.Xaml.Media.SolidColorBrush brush && brush.Color.A == 0,
            $"native TitleBarBackButtonStyle and TitleBarPaneToggleButtonStyle render cleanly ({backBtn.ActualWidth:F1}x{backBtn.ActualHeight:F1}, {toggleBtn.ActualWidth:F1}x{toggleBtn.ActualHeight:F1}, disabledAlpha={((rootGrid.Background as Microsoft.UI.Xaml.Media.SolidColorBrush)?.Color.A ?? 255)})");
    }

    private async Task CheckOutputPathAsync(Window window)
    {
        var picker = new OutputDeviceControl(compact: true) { Width = 320 };
        window.Content = picker;
        await Wait(() => picker.IsLoaded);
        var text = (TextBlock)((StackPanel)picker.Content).Children.OfType<Border>().Single().Child;
        var runs = text.Inlines.OfType<Run>().Where(run => run.FontWeight.Weight == 600 || run.FontSize == 12).ToArray();
        Check(runs.Length == 2, $"output text contains heading and details ({text.Inlines.Count} inlines)");
        var stream = new OutputStreamFormat(88200, 2, 32, 32, OutputSampleEncoding.Float);
        var device = new ConfirmedAudioOutput("FiiO KA13", OutputTransport.Pcm, stream, stream with { SampleRate = 96000 });
        void Show(MqaInfo info) => picker.ViewModel.ActualOutput = OutputDeviceText.Format(ActualOutputMode.Shared, device, device.DeviceName, info);
        Show(new(10, MqaEvidence.ControlPacket, 352800, MqaCoreStatus.Active, 88200));
        await Wait(() => runs[1].Text.Contains("MQA"));
        string path = string.Format(ToolUtils.GetString("OutputMqaCore"), 44.1m, 88.2m);
        string[] rows = runs[1].Text.Split('\n');
        Check(runs[0].Text.Contains("FiiO KA13") && rows.Length == 5 && rows[2] == path
            && rows[3].StartsWith("Submitted ") && rows[3].Contains(88.2m.ToString())
            && rows[4].StartsWith("Mix 96") && picker.ViewModel.ActualOutput.InlineDetails.Contains(path),
            "actual output shows the carrier and Core rate before submitted and mixer formats");
        foreach (var width in new[] { 480, 250, 170 })
        {
            picker.Width = width;
            picker.UpdateLayout();
            Check(text.ActualWidth <= width && !text.IsTextTrimmed && text.ActualHeight >= 5 * text.LineHeight - 5,
                $"output at {width}px wraps without truncation ({text.ActualWidth} × {text.ActualHeight})");
        }
        picker.ViewModel.ActualOutput = OutputDeviceText.Format(ActualOutputMode.Shared,
            device with { Stream = device.SharedMix }, device.DeviceName, new(10, MqaEvidence.ControlPacket, 352800, MqaCoreStatus.Active, 88200));
        await Wait(() => runs[1].Text.Contains("Submitted 96"));
        Check(runs[1].Text.Contains(path) && runs[1].Text.Contains("Mix 96"),
            "a changed submission rate leaves Core and mixer rates independently visible");
        Show(new(11, MqaEvidence.ControlPacket, 352800));
        await Wait(() => runs[1].Text.Contains(ToolUtils.GetString("OutputMqaPlain")));
        Check(!runs[1].Text.Contains(path), "same endpoint updates when playback switches to a non-unfolded carrier");
        Show(new(12, MqaEvidence.Tag, 0));
        await Wait(() => !runs[1].Text.Contains("MQA"));
        Check(runs[1].Text.Split('\n').Length == 4, "unconfirmed tags leave no MQA detail row");
        picker.ViewModel.ActualOutput = OutputDeviceText.Format(ActualOutputMode.Exclusive,
            device with { Stream = stream with { SampleRate = 96000 } }, null, new(13, MqaEvidence.None, 0, MqaCoreStatus.Active, 96000));
        await Wait(() => runs[1].Text.Contains(string.Format(ToolUtils.GetString("OutputMqaCore"), 48, 96)));
        Check(!runs[1].Text.Contains("Mix "), "exclusive 96 kHz Core uses its own carrier without a mixer label");
        picker.ViewModel.ActualOutput = OutputDeviceText.Format(ActualOutputMode.None, null, null, new(14, MqaEvidence.None, 0, MqaCoreStatus.Failed));
        await Wait(() => runs[0].Text.Contains(ToolUtils.GetString("OutputMqaFailed")));
        Check(runs[1].Text.Length == 0, "Core failure replaces stale device details after playback stops");
        picker.ViewModel.ActualOutput = OutputDeviceText.Waiting;
        await Wait(() => !runs[0].Text.Contains("MQA"));
    }
}
