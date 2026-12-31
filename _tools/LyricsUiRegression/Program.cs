using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Markup;
using WinUIMusicPlayer.Services;
using WinUIMusicPlayer.Services.Lyrics;
using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.ViewModel;
using LyricsUiRegression;
using SQLite;
internal static class Program
{
    [STAThread] static void Main()
    {
        WinRT.ComWrappersSupport.InitializeComWrappers();
        Application.Start(initialization =>
        {
            SynchronizationContext.SetSynchronizationContext(new DispatcherQueueSynchronizationContext(DispatcherQueue.GetForCurrentThread()));
            _ = new TestApplication();
        });
    }
}
internal sealed partial class TestApplication : Application, IXamlMetadataProvider
{
    private readonly IXamlMetadataProvider[] _metadata =
    [new Microsoft.UI.Xaml.XamlTypeInfo.XamlControlsXamlMetaDataProvider(),
     new CommunityToolkit.WinUI.Controls.SettingsControlsRns.CommunityToolkit_WinUI_Controls_SettingsControls_XamlTypeInfo.XamlMetaDataProvider(),
     CreateGeneratedProvider()];
    private static IXamlMetadataProvider CreateGeneratedProvider()
    {
        // The programmatic test app has no App.xaml to register this second-pass type.
        var type = typeof(TestPanel).Assembly.GetType("LyricsUiRegression.LyricsUiRegression_XamlTypeInfo.XamlMetaDataProvider", throwOnError: true)!;
        return (IXamlMetadataProvider)Activator.CreateInstance(type)!;
    }
    public IXamlType GetXamlType(Type type) => _metadata.Select(provider => provider.GetXamlType(type)).FirstOrDefault(value => value is not null)!;
    public IXamlType GetXamlType(string name) => _metadata.Select(provider => provider.GetXamlType(name)).FirstOrDefault(value => value is not null)!;
    public XmlnsDefinition[] GetXmlnsDefinitions() => [];
    public TestApplication()
    {
        UnhandledException += (_, e) => File.WriteAllText(Path.Combine(AppContext.BaseDirectory, "result.txt"), "FAIL: " + e.Exception);
    }
    protected override async void OnLaunched(LaunchActivatedEventArgs args)
    {
        Resources.MergedDictionaries.Add(new XamlControlsResources());
        var window = new Window { Title = "Lyrics isolated regression" };
        var lifecycle = new AppLifecycle();
        var tasks = new ApplicationTasks(lifecycle);
        string file = Path.Combine(AppContext.BaseDirectory, "result.txt");
        try
        {
            var db = new SQLiteAsyncConnection(Path.Combine(Path.GetTempPath(), "lyrics-ui-" + Guid.NewGuid().ToString("N") + ".db"));
            await db.CreateTableAsync<Music>(); await db.CreateTableAsync<MusicLyrics>();
            var music = new Music { Id = 1, Path = Path.Combine(Path.GetTempPath(), "lyrics-ui.flac") };
            await db.InsertAsync(music);
            var parser = new LyricsParser(); var database = new MusicDatabaseService(db, parser);
            await database.Lyrics.InitializeAsync();
            if (Environment.GetCommandLineArgs().Contains("--editor-recovery"))
            {
                try
                {
                    await EditorRecoveryChecks.RunAsync(db, database, parser, tasks);
                    File.WriteAllText(file, "PASS: standalone editor recovery checks");
                }
                finally
                {
                    lifecycle.TryBeginExit(out _);
                    await tasks.DrainAsync();
                    await db.CloseAsync();
                }
                Exit();
                return;
            }
            var old = await database.Lyrics.GetAsync(1);
            await database.Lyrics.SaveAsync(1, parser.Import("[00:01.000]Original", "[00:01.000]翻译"), old.Revision, "User");
            var online = new LyricsOnlineSearch();
            var editor = new LyricsEditorViewModel(music, database, parser, online, tasks);
            var settings = new SettingsViewModel(new(), new());
            var panel = new TestPanel(editor, settings);
            window.Content = panel;
            window.AppWindow.Resize(new Windows.Graphics.SizeInt32(900, 650));
            window.AppWindow.Move(new Windows.Graphics.PointInt32(-30000, -30000));
            window.Activate();
            await editor.LoadAsync();
            await Task.Delay(200);
            var pivot = Descendants(panel).OfType<Pivot>().Single();
            var formatCombos = new[] { "FirstLyricsFormat", "SecondLyricsFormat", "ThirdLyricsFormat", "FourthLyricsFormat" }
                .Select(name => (ComboBox)panel.FindName(name)).ToArray();
            var sourceCombos = new[] { "FirstLyricsSource", "SecondLyricsSource", "ThirdLyricsSource", "FourthLyricsSource" }
                .Select(name => (ComboBox)panel.FindName(name)).ToArray();
            Check(pivot.Items.Count == 3, "three editor tabs");
            settings.State.Preferences.LocalLyricsFormatOrder = "ttml,lrc,krc,qrc";
            await Task.Delay(100);
            Check(formatCombos.Select(combo => combo.SelectedIndex).SequenceEqual(new[] { 3, 2, 0, 1 }), "late settings restoration updates all four selections");
            string[] formats = ["krc", "qrc", "lrc", "ttml"];
            int permutations = 0;
            foreach (int first in Enumerable.Range(0, 4))
            foreach (int secondFormat in Enumerable.Range(0, 4))
            foreach (int third in Enumerable.Range(0, 4))
            foreach (int fourth in Enumerable.Range(0, 4))
            {
                int[] order = [first, secondFormat, third, fourth];
                if (order.Distinct().Count() != 4) continue;
                settings.State.Preferences.LocalLyricsFormatOrder = string.Join(',', order.Select(index => formats[index]));
                Check(formatCombos.Select(combo => combo.SelectedIndex).SequenceEqual(order), "format permutation binding");
                permutations++;
            }
            Check(permutations == 24, "all 24 permutations restore without duplicate selections");
            for (int priority = 0; priority < 4; priority++)
            for (int selected = 0; selected < 4; selected++)
            {
                settings.State.Preferences.LocalLyricsFormatOrder = "krc,qrc,lrc,ttml";
                string[] expected = (string[])formats.Clone();
                (expected[priority], expected[selected]) = (expected[selected], expected[priority]);
                formatCombos[priority].SelectedIndex = selected;
                Check(settings.State.Preferences.LocalLyricsFormatOrder == string.Join(',', expected), "user selection swaps occupied format");
                Check(formatCombos.Select(combo => formats[combo.SelectedIndex]).SequenceEqual(expected), "compiled two-way binding updates swapped peer");
            }
            settings.FirstLyricsFormatIndex = -1;
            settings.SecondLyricsFormatIndex = 4;
            Check(formatCombos.All(combo => combo.SelectedIndex >= 0), "transient invalid selections do not change stored order");
            Check(sourceCombos[2].SelectedItem as string == "在线匹配" && sourceCombos[3].SelectedItem as string == "飞牛音乐",
                "source options display localized online matching and FeiNiu labels in their default positions");
            settings.State.Preferences.LyricsSourceOrder = LyricsSourcePriority.LegacyDatabaseFirstOrder;
            Check(sourceCombos.Select(combo => combo.SelectedIndex).SequenceEqual(new[] { 1, 0, 2, 3 }), "late source restoration updates all selections");
            for (int priority = 0; priority < LyricsSourcePriority.Count; priority++)
            for (int selected = 0; selected < LyricsSourcePriority.Count; selected++)
            {
                settings.State.Preferences.LyricsSourceOrder = LyricsSourcePriority.DefaultOrder;
                var expected = new[] { 0, 1, 2, 3 };
                (expected[priority], expected[selected]) = (expected[selected], expected[priority]);
                sourceCombos[priority].SelectedIndex = selected;
                Check(sourceCombos.Select(combo => combo.SelectedIndex).SequenceEqual(expected), "source selection swaps peer combos through x:Bind");
                Check(Enumerable.Range(0, LyricsSourcePriority.Count).Select(index =>
                    (int)LyricsSourcePriority.GetSource(settings.State.Preferences.LyricsSourceOrder, index)).SequenceEqual(expected),
                    "swapped source selections commit the preference");
            }
            string validSourceOrder = settings.State.Preferences.LyricsSourceOrder;
            settings.FirstLyricsSourceIndex = -1;
            settings.SecondLyricsSourceIndex = LyricsSourcePriority.Count;
            Check(settings.State.Preferences.LyricsSourceOrder == validSourceOrder, "invalid source indices are ignored");
            await CheckProviderOrderAsync(panel, settings);
            await CheckPriorityLayoutAsync(window, panel, formatCombos, sourceCombos);
            File.WriteAllText(Path.Combine(AppContext.BaseDirectory, "priorities.txt"),
                "PASS: real WinUI provider activation, visual reordering and persisted state, source and format priorities.");
            var pending = new TaskCompletionSource<LyricsDocument?>(TaskCreationOptions.RunContinuationsAsynchronously);
            online.Handler = (_, _, _) => pending.Task;
            var refresh = editor.RefreshCommand.ExecuteAsync(null);
            await Task.Delay(50);
            editor.OriginalText = "[00:01.000]Edited during download";
            pending.SetResult(parser.Import("[00:01.000]Downloaded"));
            await refresh;
            Check(editor.OriginalText.Contains("Edited") && editor.Error.Contains("Conflict"), "late search preserves dirty draft");
            var second = new LyricsEditorViewModel(music, database, parser, online, tasks);
            await second.LoadAsync();
            Check(await editor.SaveAsync(), "first editor commits");
            second.OriginalText = "[00:01.000]Second editor draft";
            Check(!await second.SaveAsync() && second.OriginalText.Contains("Second editor"), "conflicting editor keeps draft");
            second.Dispose();
            var saving = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var continueSave = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            database.BeforeSave = () => { saving.TrySetResult(); return continueSave.Task; };
            var save = editor.SaveAsync(metadataDraft: music);
            try
            {
                await saving.Task.WaitAsync(TimeSpan.FromSeconds(5));
                editor.OriginalText = "[00:01.000]Typed while SQLite commit was pending";
                continueSave.SetResult();
                Check(!await save && editor.OriginalText.Contains("Typed while"), "edits during save remain open as an unsaved draft");
            }
            finally
            {
                continueSave.TrySetResult();
                database.BeforeSave = null;
            }
            Check(await editor.SaveAsync(), "retained draft saves against updated revision");
            await EditorRecoveryChecks.RunAsync(db, database, parser, tasks);
            File.WriteAllText(file, "PASS: real WinUI compiled binding, 3 tabs, online provider enable/reorder, 4 format/4 source dropdowns, 24 format permutations, 16 format swaps, 16 source swaps, invalid selection guards, late restoration, stale network draft, SQLite edit conflict and edits during save; unknown-lyrics metadata save, raw legacy recovery, external clear/manual refresh and late-download clear persistence; manual LLM draft save and late-result conflict protection.\nREADY for UI Automation");
            if (Environment.GetCommandLineArgs().Contains("--uia")) await Task.Delay(TimeSpan.FromSeconds(90));
            editor.Dispose();
            lifecycle.TryBeginExit(out _);
            await tasks.DrainAsync();
            await db.CloseAsync();
        }
        catch (Exception ex) { File.WriteAllText(file, "FAIL: " + ex); }
        window.Close(); Exit();
    }

    private static async Task CheckProviderOrderAsync(TestPanel panel, SettingsViewModel settings)
    {
        var expander = (CommunityToolkit.WinUI.Controls.SettingsExpander)panel.FindName("OnlineLyricsPriorityExpander");
        settings.AddLyricsProvider(new("qq-word", true), "QQ Music", null);
        settings.AddLyricsProvider(new("plugin.test", false, "hash"), "Test provider", "lyrics.example.org");
        expander.IsExpanded = true;
        expander.Width = 390;
        await Task.Delay(450);
        var switches = Descendants(expander).OfType<ToggleSwitch>().ToArray();
        Check(switches.Length == 2 && switches[0].IsOn && !switches[1].IsOn, "provider defaults bind in saved order");
        switches[1].IsOn = true;
        var item = settings.OnlineLyricsProviders[1];
        Check(item.Enabled, "toggle enables plugin through two-way binding");
        var button = Descendants(expander).OfType<Button>().Single(b => b.Command == item.MoveUpCommand);
        Check(button.IsEnabled && !item.MoveDownCommand.CanExecute(null), "last provider can move only up");
        button.Command.Execute(null);
        await Task.Delay(250);
        var first = settings.State.Preferences.Lyrics.OnlineLyricsProviders[0];
        Check(first == new OnlineLyricsPreference("plugin.test", true, "hash") && !item.MoveUpCommand.CanExecute(null),
            "move saves identity and approval, then disables up at first position");
        var visualOrder = Descendants(expander).OfType<ToggleSwitch>()
            .OrderBy(control => control.TransformToVisual(expander).TransformPoint(default).Y).ToArray();
        Check(visualOrder.Length == 2 && visualOrder[0].IsOn && AutomationProperties.GetName(visualOrder[0]) == "Test provider",
            "compiled template follows reordered items " + string.Join(", ", visualOrder.Select(control =>
                $"{AutomationProperties.GetName(control)} at {control.TransformToVisual(expander).TransformPoint(default).Y}")));
        expander.IsExpanded = false;
    }

    private static async Task CheckPriorityLayoutAsync(Window window, TestPanel panel, ComboBox[] formatCombos, ComboBox[] sourceCombos)
    {
        var fileExpander = (CommunityToolkit.WinUI.Controls.SettingsExpander)panel.FindName("LyricsFilePriorityExpander");
        var sourceExpander = (CommunityToolkit.WinUI.Controls.SettingsExpander)panel.FindName("LyricsSourcePriorityExpander");
        foreach (var expander in new[] { fileExpander, sourceExpander })
        {
            Check(expander.Items.Count == 4 && expander.Items.All(item =>
                    item is CommunityToolkit.WinUI.Controls.SettingsCard { Header: string h, Content: ComboBox c }
                    && !string.IsNullOrWhiteSpace(h)
                    && !string.IsNullOrWhiteSpace(AutomationProperties.GetName(c))),
                "priority expander exposes four labeled SettingsCard items");
        }
        Check(sourceExpander.Description is null, "source priority expander keeps clean header without description");

        fileExpander.IsExpanded = true;
        sourceExpander.IsExpanded = true;
        fileExpander.Width = 448;
        sourceExpander.Width = 448;
        await Task.Delay(450);

        var fileHeader = Descendants(fileExpander).OfType<TextBlock>().First(tb => tb.Text == "歌词文件优先级");
        var fileDesc = Descendants(fileExpander).OfType<TextBlock>().First(tb => tb.Text.Contains("_Translated.lrc"));
        var sourceHeader = Descendants(sourceExpander).OfType<TextBlock>().First(tb => tb.Text == "歌词来源优先级");
        Check(fileHeader.ActualWidth >= 80 && fileHeader.ActualHeight <= 24
            && fileDesc.ActualWidth >= 300 && fileDesc.ActualHeight <= 48
            && sourceHeader.ActualWidth >= 80 && sourceHeader.ActualHeight <= 24,
            $"narrow expanders keep full header/description width (file={fileHeader.ActualWidth:F1}x{fileHeader.ActualHeight:F1}, desc={fileDesc.ActualWidth:F1}x{fileDesc.ActualHeight:F1}, source={sourceHeader.ActualWidth:F1}x{sourceHeader.ActualHeight:F1})");

        var formatPositions = Positions(fileExpander, formatCombos);
        var sourcePositions = Positions(sourceExpander, sourceCombos);
        Check(formatPositions.Zip(formatPositions.Skip(1)).All(pair => pair.First.Y < pair.Second.Y)
            && sourcePositions.Zip(sourcePositions.Skip(1)).All(pair => pair.First.Y < pair.Second.Y),
            "expanded priority items stack vertically one row per priority");
        for (int index = 0; index < formatCombos.Length; index++)
        {
            Check(formatPositions[index].X >= 0 && formatPositions[index].X + formatCombos[index].ActualWidth <= fileExpander.ActualWidth + 1,
                "narrow format combo fits within expander");
            Check(sourcePositions[index].X >= 0 && sourcePositions[index].X + sourceCombos[index].ActualWidth <= sourceExpander.ActualWidth + 1,
                "narrow source combo fits within expander");
        }

        var rtbFile = new Microsoft.UI.Xaml.Media.Imaging.RenderTargetBitmap();
        await rtbFile.RenderAsync(fileExpander);
        await SavePngAsync(rtbFile, Path.Combine(AppContext.BaseDirectory, "narrow-file-expander.png"));
        var rtbSource = new Microsoft.UI.Xaml.Media.Imaging.RenderTargetBitmap();
        await rtbSource.RenderAsync(sourceExpander);
        await SavePngAsync(rtbSource, Path.Combine(AppContext.BaseDirectory, "narrow-source-expander.png"));

        double scale = panel.XamlRoot.RasterizationScale;
        window.AppWindow.Resize(new Windows.Graphics.SizeInt32((int)Math.Round(940 * scale), (int)Math.Round(760 * scale)));
        fileExpander.Width = 860;
        await Task.Delay(150);
        var wideCard = (CommunityToolkit.WinUI.Controls.SettingsCard)fileExpander.Items[0];
        var wideFormatPos = Positions(wideCard, [formatCombos[0]])[0];
        Check(wideFormatPos.X > wideCard.ActualWidth * 0.5,
            $"restoring wide width places priority combo back on the right ({wideFormatPos.X:F1}/{wideCard.ActualWidth:F1})");
        var rtbWideFile = new Microsoft.UI.Xaml.Media.Imaging.RenderTargetBitmap();
        await rtbWideFile.RenderAsync(fileExpander);
        await SavePngAsync(rtbWideFile, Path.Combine(AppContext.BaseDirectory, "wide-file-expander.png"));

        string[] longerLabels = ["Archivos de letras", "Base de datos", "Çevrimiçi eşleştirme", "FeiNiu Music"];
        for (int index = 0; index < sourceCombos.Length; index++)
        {
            sourceCombos[index].ItemsSource = longerLabels;
            sourceCombos[index].SelectedIndex = index;
        }
        sourceExpander.Width = 340;
        await Task.Delay(100);
        var narrowLong = Positions(sourceExpander, sourceCombos);
        for (int index = 0; index < sourceCombos.Length; index++)
        {
            var combo = sourceCombos[index];
            var text = new TextBlock { Text = longerLabels[index], FontFamily = combo.FontFamily, FontSize = combo.FontSize };
            text.Measure(new Windows.Foundation.Size(double.PositiveInfinity, double.PositiveInfinity));
            Check(combo.ActualWidth >= text.DesiredSize.Width + 20 && narrowLong[index].X >= 0 && narrowLong[index].X + combo.ActualWidth <= sourceExpander.ActualWidth + 1,
                "long localized source labels fit within compact expander item");
        }

        fileExpander.ClearValue(FrameworkElement.WidthProperty);
        sourceExpander.ClearValue(FrameworkElement.WidthProperty);

        Windows.Foundation.Point[] Positions(FrameworkElement host, ComboBox[] items) => items.Select(combo =>
            combo.TransformToVisual(host).TransformPoint(new Windows.Foundation.Point())).ToArray();

        static async Task SavePngAsync(Microsoft.UI.Xaml.Media.Imaging.RenderTargetBitmap bitmap, string path)
        {
            var pixels = await bitmap.GetPixelsAsync();
            using var stream = File.Open(path, FileMode.Create);
            var encoder = await Windows.Graphics.Imaging.BitmapEncoder.CreateAsync(
                Windows.Graphics.Imaging.BitmapEncoder.PngEncoderId,
                stream.AsRandomAccessStream());
            encoder.SetPixelData(
                Windows.Graphics.Imaging.BitmapPixelFormat.Bgra8,
                Windows.Graphics.Imaging.BitmapAlphaMode.Premultiplied,
                (uint)bitmap.PixelWidth,
                (uint)bitmap.PixelHeight,
                96,
                96,
                System.Runtime.InteropServices.WindowsRuntime.WindowsRuntimeBufferExtensions.ToArray(pixels));
            await encoder.FlushAsync();
        }
    }

    private static void Check(bool condition, string message) { if (!condition) throw new Exception(message); }
    private static IEnumerable<DependencyObject> Descendants(DependencyObject root)
    {
        for (int i=0; i<Microsoft.UI.Xaml.Media.VisualTreeHelper.GetChildrenCount(root);i++)
        {
            var child = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetChild(root, i); yield return child;
            foreach (var descendant in Descendants(child)) yield return descendant;
        }
    }
}
