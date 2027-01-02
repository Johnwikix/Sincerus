using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using AppearanceUiRegression;
using WinUIMusicPlayer.ViewModel.Controls;
using WinUIMusicPlayer.Controls;
using WinUIMusicPlayer.Model;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Markup;

internal static class Program
{
    [STAThread]
    private static void Main()
    {
        WinRT.ComWrappersSupport.InitializeComWrappers();
        Application.Start(initialization =>
        {
            SynchronizationContext.SetSynchronizationContext(new DispatcherQueueSynchronizationContext(DispatcherQueue.GetForCurrentThread()));
            _ = new RegressionApplication();
        });
    }
}

internal sealed partial class RegressionApplication : Application, IXamlMetadataProvider
{
    private const string TransitionResult = "PASS: shipping transition compiled bindings; saved selection and duration, four modes, and independent manual fades";

    private readonly IXamlMetadataProvider[] _metadata =
    [
        new Microsoft.UI.Xaml.XamlTypeInfo.XamlControlsXamlMetaDataProvider(),
        new CommunityToolkit.WinUI.Controls.SettingsControlsRns.CommunityToolkit_WinUI_Controls_SettingsControls_XamlTypeInfo.XamlMetaDataProvider()
    ];
    private WrapPanelXamlType? _wrapPanelType;

    public IXamlType GetXamlType(Type type)
    {
        if (type == typeof(CommunityToolkit.WinUI.Controls.WrapPanel))
            return _wrapPanelType ??= new WrapPanelXamlType(this);
        foreach (var provider in _metadata)
            if (provider.GetXamlType(type) is { } result) return result;
        return null!;
    }
    public IXamlType GetXamlType(string fullName)
    {
        if (fullName == typeof(CommunityToolkit.WinUI.Controls.WrapPanel).FullName)
            return _wrapPanelType ??= new WrapPanelXamlType(this);
        foreach (var provider in _metadata)
            if (provider.GetXamlType(fullName) is { } result) return result;
        return null!;
    }
    public XmlnsDefinition[] GetXmlnsDefinitions() => [];
    public RegressionApplication()
    {
        UnhandledException += (_, args) => File.WriteAllText(Path.Combine(AppContext.BaseDirectory, "result.txt"), "FAIL: unhandled " + args.Exception);
    }
    protected override async void OnLaunched(LaunchActivatedEventArgs args)
    {
        var vm = new DspSettingsViewModel();
        var control = new RateControl(vm);
        var host = new Grid();
        var window = new Window { Content = host };
        host.Children.Add(control);
        window.AppWindow.Move(new Windows.Graphics.PointInt32(-30000, -30000));
        window.Activate();
        string result;
        try
        {
            Resources.MergedDictionaries.Add(new XamlControlsResources());
            await Task.Delay(300);
            await TransitionSettingsRegression.RunAsync(host);
            if (Environment.GetCommandLineArgs().Contains("--transitions-only"))
            {
                Complete(window, TransitionResult);
                return;
            }
            await BackgroundSettingsRegression.RunAsync(host);
            await SpectralSettingsRegression.RunAsync(host);
            await PcmSettingsRegression.RunAsync(host);
            var initial = new DspSettingsViewModel();
            if (initial.PlaybackRate != 1 || initial.PlaybackRateIndex != 3)
                throw new Exception($"Before Loaded: rate={initial.PlaybackRate}; index={initial.PlaybackRateIndex}; expected 1× at index 3");
            initial.PlaybackRateIndex = 0;
            if (initial.PlaybackRate != 1) throw new Exception("Initialization wrote the first item back into the saved playback rate.");
            result = $"rate={vm.PlaybackRate}; index={vm.PlaybackRateIndex}; selection={control.Combo.SelectedIndex}";
            if (vm.PlaybackRate != 1 || control.Combo.SelectedIndex != 3) throw new Exception(result);
            double[] rates = [0.25, 0.5, 0.75, 1, 1.5, 2, 3, 4, 5];
            for (int i = 0; i < rates.Length; ++i)
            {
                control.Combo.SelectedIndex = i;
                if (vm.PlaybackRate != rates[i]) throw new Exception($"User selection {i} did not write rate {rates[i]}");
                AppSettings.Dsp = new() { PlaybackRate = rates[i] };
                var savedVm = new DspSettingsViewModel();
                var savedControl = new RateControl(savedVm);
                await AttachAsync(host, savedControl);
                await Task.Delay(50);
                if (savedVm.PlaybackRate != rates[i] || savedControl.Combo.SelectedIndex != i)
                    throw new Exception($"Saved rate {rates[i]} after Loaded: rate={savedVm.PlaybackRate}; vmIndex={savedVm.PlaybackRateIndex}; selection={savedControl.Combo.SelectedIndex}");
                host.Children.Remove(savedControl);
            }
            AppSettings.Dsp = new() { PlaybackRate = 1.25 };
            var customVm = new DspSettingsViewModel();
            var customControl = new RateControl(customVm);
            await AttachAsync(host, customControl);
            await Task.Delay(50);
            if (customVm.PlaybackRate != 1.25 || customControl.Combo.SelectedIndex != -1 || customControl.Combo.PlaceholderText != "1.25×")
                throw new Exception("Legacy custom rate did not survive initialization");
            customControl.Combo.SelectedIndex = 3;
            if (customVm.PlaybackRate != 1) throw new Exception("Choosing 1× from a legacy custom rate failed");
            host.Children.Remove(customControl);

            var background = new WindowBackgroundImage();
            int failures = 0;
            background.LoadFailed += (_, _) => ++failures;
            host.Children.Insert(0, background);
            await WaitUntilAsync(() => background.IsLoaded);
            string fixture = Path.Combine(AppContext.BaseDirectory, "background.png");
            // A real WIC-decodable bitmap; the composition surface and GPU blur are production code.
            await File.WriteAllBytesAsync(fixture, Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+aFKYAAAAASUVORK5CYII="));
            background.SourcePath = fixture;
            await WaitUntilAsync(() => background.HasImage || failures != 0);
            if (!background.HasImage) throw new Exception("Valid background did not load");
            var visual = ElementCompositionPreview.GetElementChildVisual(background);
            background.BlurAmount = 0;
            background.BlurAmount = 100;
            if (!ReferenceEquals(visual, ElementCompositionPreview.GetElementChildVisual(background)))
                throw new Exception("Blur change rebuilt the image resources");
            background.SourcePath = fixture + ".missing";
            background.SourcePath = fixture;
            await WaitUntilAsync(() => background.HasImage);
            if (failures != 0) throw new Exception("Stale image request published an error");
            background.SourcePath = fixture + ".missing";
            await WaitUntilAsync(() => failures == 1);
            if (background.HasImage) throw new Exception("Failed image did not fall back");
            string invalid = Path.Combine(AppContext.BaseDirectory, "invalid.png");
            await File.WriteAllTextAsync(invalid, "not an image");
            background.SourcePath = invalid;
            await WaitUntilAsync(() => failures >= 2);
            background.SourcePath = fixture;
            await WaitUntilAsync(() => background.HasImage);
            background.SourcePath = string.Empty;
            if (background.HasImage || ElementCompositionPreview.GetElementChildVisual(background) is not null)
                throw new Exception("Clearing background retained its visual");
            background.SourcePath = fixture;
            host.Children.Remove(background);
            await Task.Delay(100);
            if (background.HasImage) throw new Exception("Unloaded image published a late result");
            // Clearing multiple layers can deliver the background's Unloaded after its next Loaded.
            var layers = new Grid { Children = { new Border(), new Border(), background } };
            await AttachAsync(host, layers);
            await WaitUntilAsync(() => background.HasImage);
            layers.Children.Clear();
            layers.Children.Add(background);
            await Task.Delay(100);
            await ElementCompositionPreview.GetElementVisual(background).Compositor.RequestCommitAsync();
            await WaitUntilAsync(() => background.IsLoaded && background.HasImage);
            if (ElementCompositionPreview.GetElementChildVisual(background) is null)
                throw new Exception("Same-turn reattachment lost the active background visual");
            background.Dispose();
            background.Dispose();
            if (background.HasImage || ElementCompositionPreview.GetElementChildVisual(background) is not null)
                throw new Exception("Dispose retained the background resources");
            File.Delete(fixture);
            File.Delete(invalid);
            result = "PASS: shipping DSP upsampling card, master enable/disable, three choices and two-way selection persistence\nPASS: " + result;
            result += "\nPASS: all 9 saved/user rates, legacy custom rate, initialization guard\nPASS: real composition load, blur, stale request, missing/corrupt image, clear, unload/reload, same-turn reattachment and idempotent disposal";
            result += "\nPASS: shipping background SettingsExpander expansion, collapse/re-expansion and warning visibility";
            result += "\nPASS: shipping PCM compiled bindings; resample dependency/labels, shared peak ceiling, nonseekable stream, custom crossfeed and multichannel/bypass guards";
            result += "\n" + TransitionResult;
        }
        catch (Exception ex) { result = "FAIL: " + ex; Environment.ExitCode = 1; }
        Complete(window, result);
    }

    private void Complete(Window window, string result)
    {
        File.WriteAllText(Path.Combine(AppContext.BaseDirectory, "result.txt"), result);
        window.Close();
        Exit();
    }

    private static async Task AttachAsync(Panel host, FrameworkElement element)
    {
        var loaded = new TaskCompletionSource();
        RoutedEventHandler handler = (_, _) => loaded.TrySetResult();
        element.Loaded += handler;
        try
        {
            host.Children.Add(element);
            await loaded.Task.WaitAsync(TimeSpan.FromSeconds(5));
        }
        finally { element.Loaded -= handler; }
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        while (!condition()) await Task.Delay(20, timeout.Token);
    }

    private sealed class WrapPanelXamlType(IXamlMetadataProvider provider) : IXamlType
    {
        private readonly IXamlType _baseType = provider.GetXamlType(typeof(Panel));

        public IXamlType BaseType => _baseType;
        public IXamlType BoxedType => null!;
        public IXamlMember ContentProperty => _baseType.ContentProperty;
        public string FullName => typeof(CommunityToolkit.WinUI.Controls.WrapPanel).FullName!;
        public bool IsArray => false;
        public bool IsBindable => false;
        public bool IsCollection => false;
        public bool IsConstructible => true;
        public bool IsDictionary => false;
        public bool IsMarkupExtension => false;
        public IXamlType ItemType => null!;
        public IXamlType KeyType => null!;
        public Type UnderlyingType => typeof(CommunityToolkit.WinUI.Controls.WrapPanel);

        public object ActivateInstance() => new CommunityToolkit.WinUI.Controls.WrapPanel();
        public void AddToMap(object instance, object key, object value) => throw new NotImplementedException();
        public void AddToVector(object instance, object value) => throw new NotImplementedException();
        public object CreateFromString(string value) => throw new NotImplementedException();
        public void RunInitializer() { }

        public IXamlMember GetMember(string name) => name switch
        {
            "HorizontalSpacing" => new WrapPanelMember(
                provider,
                this,
                "HorizontalSpacing",
                typeof(double),
                static instance => ((CommunityToolkit.WinUI.Controls.WrapPanel)instance).HorizontalSpacing,
                static (instance, value) => ((CommunityToolkit.WinUI.Controls.WrapPanel)instance).HorizontalSpacing = Convert.ToDouble(value, System.Globalization.CultureInfo.InvariantCulture)),
            "VerticalSpacing" => new WrapPanelMember(
                provider,
                this,
                "VerticalSpacing",
                typeof(double),
                static instance => ((CommunityToolkit.WinUI.Controls.WrapPanel)instance).VerticalSpacing,
                static (instance, value) => ((CommunityToolkit.WinUI.Controls.WrapPanel)instance).VerticalSpacing = Convert.ToDouble(value, System.Globalization.CultureInfo.InvariantCulture)),
            "Orientation" => new WrapPanelMember(
                provider,
                this,
                "Orientation",
                typeof(Orientation),
                static instance => ((CommunityToolkit.WinUI.Controls.WrapPanel)instance).Orientation,
                static (instance, value) => ((CommunityToolkit.WinUI.Controls.WrapPanel)instance).Orientation = value is Orientation o ? o : Enum.Parse<Orientation>(value.ToString()!)),
            "Padding" => new WrapPanelMember(
                provider,
                this,
                "Padding",
                typeof(Thickness),
                static instance => ((CommunityToolkit.WinUI.Controls.WrapPanel)instance).Padding,
                static (instance, value) => ((CommunityToolkit.WinUI.Controls.WrapPanel)instance).Padding = (Thickness)value),
            _ => _baseType.GetMember(name)
        };
    }

    private sealed class WrapPanelMember(
        IXamlMetadataProvider provider,
        IXamlType targetType,
        string name,
        Type memberType,
        Func<object, object> getter,
        Action<object, object> setter) : IXamlMember
    {
        public bool IsAttachable => false;
        public bool IsDependencyProperty => true;
        public bool IsReadOnly => false;
        public string Name => name;
        public IXamlType TargetType => targetType;
        public IXamlType Type => provider.GetXamlType(memberType);
        public object GetValue(object instance) => getter(instance);
        public void SetValue(object instance, object value) => setter(instance, value);
    }
}
