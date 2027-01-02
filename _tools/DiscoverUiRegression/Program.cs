using System.Reflection;
using System.Runtime.Loader;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Markup;
using Microsoft.UI.Xaml.Media;
using Windows.Graphics;
using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.Services.RemoteSources;
using WinUIMusicPlayer.View;
using WinUIMusicPlayer.ViewModel.Pages;
using Product = WinUIMusicPlayer.App;

internal static class Program
{
    internal static readonly string Evidence = Environment.GetEnvironmentVariable("DISCOVER_UI_EVIDENCE")
        ?? throw new InvalidOperationException("Run from the Publish gate with -DiscoverUiEvidence.");

    internal static void Log(string message) =>
        File.AppendAllText(Path.Combine(Evidence, "run.log"), message + Environment.NewLine);

    [STAThread]
    public static int Main()
    {
        try
        {
            AssemblyLoadContext.Default.Resolving += (context, name) =>
            {
                string file = Path.Combine(AppContext.BaseDirectory, name.Name + ".dll");
                return File.Exists(file) ? context.LoadFromAssemblyPath(file) : null;
            };
            AppDomain.CurrentDomain.UnhandledException += (_, e) => Log("Fatal " + e.ExceptionObject);
            WinRT.ComWrappersSupport.InitializeComWrappers();
            Application.Start(_ =>
            {
                SynchronizationContext.SetSynchronizationContext(
                    new DispatcherQueueSynchronizationContext(DispatcherQueue.GetForCurrentThread()));
                try
                {
                    new TestApp();
                }
                catch (Exception ex)
                {
                    Log("Startup failed " + ex);
                    Environment.Exit(1);
                }
            });
            return Environment.ExitCode;
        }
        catch (Exception ex)
        {
            Log("Startup failed " + ex);
            return 1;
        }
    }
}

internal sealed partial class TestApp : Application, IXamlMetadataProvider
{
    // Delegate component loading to the generated metadata in the trimmed product assembly.
    private IXamlMetadataProvider? _provider;
    private IXamlMetadataProvider Provider => _provider ??= (IXamlMetadataProvider)Activator.CreateInstance(
        typeof(Product).Assembly.GetType("WinUIMusicPlayer.WinUIMusicPlayer_XamlTypeInfo.XamlMetaDataProvider", true)!, true)!;

    public IXamlType GetXamlType(Type type) => Provider.GetXamlType(type);
    public IXamlType GetXamlType(string name) => Provider.GetXamlType(name);
    public XmlnsDefinition[] GetXmlnsDefinitions() => Provider.GetXmlnsDefinitions();

    private static string? Scenario => Environment.GetEnvironmentVariable("DISCOVER_UI_SCENARIO");
    private Window? _window;
    private DiscoverPage Page { get; set; } = null!;
    private DiscoverViewModel Model { get; set; } = null!;
    private Grid Root { get; } = new();

    protected override async void OnLaunched(LaunchActivatedEventArgs args)
    {
        UnhandledException += (_, e) =>
        {
            e.Handled = true;
            Log("XAML failed " + e.Exception);
            Environment.Exit(2);
        };

        try
        {
            using var transport = new RequestCounter();
            var assembly = typeof(DiscoverPage).Assembly;
            Log($"Product {assembly.GetName().Version} {assembly.Location}");
            Log($"Runtime {Environment.Version} {Environment.OSVersion} CPU={Environment.ProcessorCount} UI={System.Globalization.CultureInfo.CurrentUICulture}");
            LoadResources();
            await InitializeLibraryAsync();
            var main = new WinUIMusicPlayer.MainWindow();
            Product.MainWindow = main;
            _window = main;
            ((ContentControl)typeof(WinUIMusicPlayer.MainWindow).GetField("ShellFrame", InstanceMembers)!.GetValue(main)!).Content = Root;
            Model = CreateModel<DiscoverViewModel>();
            if (Scenario == "routes")
            {
                Check(Model.SourceOptions.Count == 0, "D01 source list is still loading");
                SubmitEntity(SourceA, "album", "superseded", "Superseded");
                Model.SubmitExternalSearch("orchard");
            }
            StartBrowseHost();
            _window.AppWindow.Move(new PointInt32(-10000, -10000));
            _window.AppWindow.ResizeClient(new SizeInt32(1280, 850));
            _window.Activate();
            await Task.Delay(250);
            if (Scenario == "routes")
            {
                await CheckDiscoveryRoutesAsync();
                Check(transport.Requests == 0, "D01 no HTTP on the offline plugin path");
                Log("PASS DiscoverUiRegression");
                return;
            }
            if (IsMatrix)
            {
                await CheckMatrixAsync();
                Check(transport.Requests == 0, "D06 no process HTTP in " + Scenario);
                Log("PASS DiscoverUiRegression");
                return;
            }
            if (Scenario == "layout")
            {
                await CheckLayoutAsync();
                Check(transport.Requests == 0, "D03 no HTTP during preview, permission changes or cache reads");
                Log("PASS DiscoverUiRegression");
                return;
            }
            if (Scenario == "shell")
            {
                await CheckMainWindowAsync();
                Check(transport.Requests == 0, "M10 no process HTTP requests during playback bar regression");
                Log("PASS DiscoverUiRegression");
                return;
            }
            await CheckEmptyPlaylistPickerAsync();
            await PopulateLibraryAsync();
            await ShotAsync("empty", 1060, false);
            Check(Model.IsEmptyNoSources && Visible(Page).Any(f => f.Name == "ManageSourcesButton"), "empty source action");

            var source = SourceA;
            await (Task)Invoke(Model, "ReloadSourcesAndPinsAsync")!;
            var option = Model.SourceOptions.Single(s => s.SourceId == source.Id);
            Check(Model.SourceOptions.Count == 3, "M07 live discovery catalog of two isolated source instances");
            SelectOffline(option);
            await ShotAsync("start", 1060, false);
            await ShotAsync("start-narrow", 397, true);
            await CheckBehaviorAsync(source);
            Root.UpdateLayout();
            await Task.Delay(250);
            await UntilAsync(() => Subscribers() == 0, "M07 grouped card release");
            Check(RealizedRows() == 0 && Owners() == 0 && Subscribers() == 0,
                $"M07 hidden groups release cards before leaving, realized={RealizedRows()} owners={Owners()} subscriptions={Subscribers()}");
            ReplacePage();
            await Task.Delay(250);
            await CheckRestoredAndOfflineAsync();
            option = Model.SourceOptions.Single(s => s.SourceId == source.Id);
            await MeasureResultsAsync(source, option);
            await CheckSourceChangesAsync(option);
            await CheckPlaylistPickerAsync();
            await CheckLifetimeAsync(option);
            Check(transport.Requests == 0, "M10 no process HTTP requests during isolated regression");
            Log("PASS DiscoverUiRegression");
        }
        catch (Exception ex)
        {
            Log("FAIL " + ex);
            Environment.ExitCode = 2;
        }
        finally
        {
            if (Scenario is "routes" or "layout" || IsMatrix)
                foreach (string call in Calls.Snapshot()) Log("TRACE " + call);
            await CloseLibraryAsync();
            _window?.Close();
            Exit();
        }
    }

    private sealed class RequestCounter : System.Diagnostics.Tracing.EventListener
    {
        private int _requests;
        public int Requests => Volatile.Read(ref _requests);

        protected override void OnEventSourceCreated(System.Diagnostics.Tracing.EventSource source)
        {
            if (source.Name == "System.Net.Http")
                EnableEvents(source, System.Diagnostics.Tracing.EventLevel.Informational);
        }

        protected override void OnEventWritten(System.Diagnostics.Tracing.EventWrittenEventArgs args)
        {
            if (args.EventName == "RequestStart") Interlocked.Increment(ref _requests);
        }
    }

    private void LoadResources()
    {
        Resources.MergedDictionaries.Add(new XamlControlsResources());
        string[] styles =
        [
            "CustomFontStyle", "NavigationViewStyle", "ConverterDictionary", "BtnStyle", "FloatingCommandStyle",
            "GroupStyleHeader", "SilderDictionary", "ComboBoxNMenuFlyoutStyle", "ColorStyle", "TitleBarButtonStyle", "SettingsStyle"
        ];
        foreach (string style in styles)
        {
            Resources.MergedDictionaries.Add(style == nameof(WinUIMusicPlayer.ComboBoxNMenuFlyoutStyle)
                ? new WinUIMusicPlayer.ComboBoxNMenuFlyoutStyle()
                : new ResourceDictionary { Source = new Uri($"ms-appx:///Style/{style}.xaml") });
        }
        Resources["UntamedFontFamily"] = new FontFamily("ms-appx:///Assets/Fonts/UntamedFluentIcons.ttf#Untamed Fluent Icons");
        Resources["PlayModeFontFamily"] = new FontFamily("ms-appx:///Assets/Fonts/PlayModeIcons.ttf#PlayMode Icons");
        Resources.MergedDictionaries.Add(new ResourceDictionary { Source = new Uri("ms-appx:///Themes/Generic.xaml") });
    }
}
