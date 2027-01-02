using BassPlayerIpc.Shared;

namespace WinUIMusicPlayer.Services
{
    internal static class PluginDirectories
    {
        internal static string Audio => Path.Combine(AppContext.BaseDirectory, "isolated-audio");
    }
}

namespace Microsoft.UI.Dispatching
{
    public class DispatcherQueue
    {
        public static DispatcherQueue GetForCurrentThread() => new();
        public bool HasThreadAccess => true;
        public DispatcherQueueTimer CreateTimer() => new();
        public static bool DeferCallbacks { get; set; }
        private static readonly Queue<Action> Pending = new();
        public bool TryEnqueue(Action action)
        {
            if (DeferCallbacks) Pending.Enqueue(action);
            else action();
            return true;
        }
        public static void Drain()
        {
            while (Pending.TryDequeue(out var action)) action();
        }
    }
    public class DispatcherQueueTimer
    {
        public TimeSpan Interval { get; set; }
        public bool IsRepeating { get; set; }
        private static readonly List<DispatcherQueueTimer> Timers = [];
        private bool _pending;
        public DispatcherQueueTimer() => Timers.Add(this);
        public event Action<DispatcherQueueTimer, object>? Tick;
        public void Start() => _pending = true;
        public void Stop() => _pending = false;
        public static void FirePending()
        {
            foreach (var timer in Timers)
                if (timer._pending) { timer._pending = false; timer.Tick?.Invoke(timer, timer); }
        }
    }
}
namespace WinUIMusicPlayer.Model
{
    public static partial class AppSettings
    {
        public static bool IsEqualizerEnabled { get; set; }
        public static EqBand[] EqualizerBands { get; set; } = [new() { FrequencyHz = 1000 }];
        public static bool IsEffectiveEqualizerEnabled => IsEqualizerEnabled;
        public static EqBand[] EffectiveEqualizerBands => EqualizerBands;
        internal static SceneEqualizer SceneEqualizer
        {
            get => field;
            set
            {
                if (field == value) return;
                field = value;
                SceneEqualizerChanged?.Invoke(null, EventArgs.Empty);
            }
        }
        public static event EventHandler? SceneEqualizerChanged;
        public static event EventHandler? EqUpdated;
        public static void OnEqUpdated() => EqUpdated?.Invoke(null, EventArgs.Empty);
    }
}
namespace WinUIMusicPlayer.Utils
{
    public static class ToolUtils { public static string GetString(string key) => key; }
}
namespace WinUIMusicPlayer
{
    public static class App
    {
        public static object Services { get; set; } = null!;
        public static object GetLogger<T>() => new();
    }
}
namespace Microsoft.Extensions.Logging
{
    public static class FixtureLogger
    {
        public static void LogWarning(this object logger, Exception exception, string message, params object?[] args) { }
    }
}
namespace Microsoft.Extensions.DependencyInjection
{
    public static class FixtureServices
    {
        public static T GetRequiredService<T>(this object services) => (T)((Dictionary<Type, object>)services)[typeof(T)];
    }
}
namespace WinUIMusicPlayer.Services
{
    using WinUIMusicPlayer.Model;
    public sealed class LicenseService
    {
        public int? TrialRemainingDays => null;
        public LicenseFeature RestrictedFeatures { get; private set; }
        public bool IsFeatureRestricted(LicenseFeature feature) => LicensePolicy.Contains(RestrictedFeatures, feature);
        public event Action? StateChanged;
        public void SetRestricted(LicenseFeature features) { RestrictedFeatures = features; StateChanged?.Invoke(); }
    }
    // Only persistence and IPC are substituted; tests call the production VM and generated commands.
    public class CurvePresetService
    {
        public string? FilePath { get; set; }
        public TaskCompletionSource<string?>? PickerGate { get; set; }
        public Task<string?> PickImportAsync(CancellationToken token) =>
            PickerGate?.Task.WaitAsync(token) ?? Task.FromResult(FilePath);
        public Task<string?> PickExportAsync(string name, CancellationToken token) => PickImportAsync(token);
        public List<CurvePreset> Saved { get; private set; } = [];
        public bool FailSave { get; set; }
        public TaskCompletionSource? SaveGate { get; set; }
        public TaskCompletionSource? SaveStarted { get; set; }
        public bool FailLoad { get; set; }
        public Task<List<CurvePreset>> LoadAsync() => FailLoad
            ? Task.FromException<List<CurvePreset>>(new IOException("Simulated load failure"))
            : Task.FromResult(Saved.ToList());
        public async Task SaveAsync(List<CurvePreset> presets)
        {
            SaveStarted?.TrySetResult();
            if (SaveGate != null) await SaveGate.Task;
            if (FailSave) throw new IOException("Simulated storage failure");
            Saved = presets.ToList();
        }
    }
    public class MusicDatabaseService
    {
        public bool FailSave { get; set; }
        public TaskCompletionSource? SaveGate { get; set; }
        public DspSettings? SavedDsp { get; private set; }
        public DeviceCorrections? SavedCorrections { get; private set; }
        public async Task SaveSettingAsync(bool throwOnError = false)
        {
            var snapshot = AppSettings.Dsp;
            if (SaveGate != null) await SaveGate.Task;
            if (FailSave) throw new IOException("Simulated settings save failure");
            SavedDsp = snapshot;
        }
        public Task SaveCurrentDeviceCorrectionsAsync()
        {
            if (FailSave) throw new IOException("Simulated correction save failure");
            SavedCorrections = AppSettings.DeviceCorrections;
            return Task.CompletedTask;
        }
        public Task SaveDeviceCorrectionsAsync(DeviceCorrections candidate)
        {
            AppSettings.DeviceCorrections = candidate.Validate();
            return SaveCurrentDeviceCorrectionsAsync();
        }
    }
    public partial class IpcService
    {
        public event Action? DspStateChanged;
        public DspStateSnapshot? CurrentDspState { get; private set; }
        public void ChangeOutput(string id, long? generation = null, int channels = 2)
        {
            var previous = CurrentDspState?.State;
            long next = generation ?? ((CurrentDspState?.State.OutputGeneration ?? 0) + (CurrentDspState?.State.OutputDeviceId == id ? 0 : 1));
            if (CurrentDspState?.State.OutputDeviceId != id || CurrentDspState?.State.OutputGeneration != next) LastPreview = null;
            CurrentDspState = new((CurrentDspState?.Revision ?? 0) + 1,
                new(0, true, channels, default, 0, 0, SampleRate: 48000, OutputDeviceId: id, OutputGeneration: next));
            SynchronizeCorrectionOutput(previous, CurrentDspState.State);
            DspStateChanged?.Invoke();
        }
        public int Restores { get; private set; }
        public void UpdateDsp() { Restores++; LastPreview = null; PublishLiveCorrection(); }
        public bool FailPublish { get; set; }
        public bool CorrectionSyncFailed { get; private set; }
        public event Action? CorrectionSyncChanged;
        public void SetSyncFailed(bool failed) { CorrectionSyncFailed = failed; CorrectionSyncChanged?.Invoke(); }
        public Task<IReadOnlyList<(int id, string name, string endpoint)>> GetOutputDeviceOptionsAsync(bool asio) =>
            Task.FromResult<IReadOnlyList<(int, string, string)>>([]);
        public DeviceCorrections? PublishedCorrections { get; private set; }
        public Task UpdateDeviceCorrectionsAsync()
        {
            if (FailPublish) { SetSyncFailed(true); throw new IOException("Simulated IPC failure"); }
            PublishedCorrections = AppSettings.DeviceCorrections;
            LastPreview = null;
            PublishLiveCorrection();
            SetSyncFailed(false);
            return Task.CompletedTask;
        }
        public DspSettings? LastPreview { get; private set; }
        public void EndDspPreview() => UpdateDsp();
        public string? PreviewDeviceId { get; private set; }
        public long PreviewGeneration { get; private set; }
        public int PreviewCount { get; private set; }
        public void PreviewDsp(DspSettings draft, string deviceId, long generation)
        { PreviewCount++; LastPreview = draft; PreviewDeviceId = deviceId; PreviewGeneration = generation; }
        private readonly object _logger = new();
    }
}
namespace WinUIMusicPlayer.ViewModel
{
    public sealed class AppViewModel
    {
        public CommunityToolkit.Mvvm.Input.IAsyncRelayCommand PurchaseLicenseCommand { get; } =
            new CommunityToolkit.Mvvm.Input.AsyncRelayCommand(() => Task.CompletedTask);
        public int SpectralEnhancement { get; set; }
        public bool CanPurchaseLicense => false;
    }
}

namespace Microsoft.UI.Xaml.Controls
{
    public enum InfoBarSeverity { Informational, Warning }
}

namespace Windows.Storage
{
    public sealed class ApplicationData
    {
        public static ApplicationData Current => throw new NotSupportedException();
        public DirectoryInfoStub LocalFolder => throw new NotSupportedException();
        public sealed record DirectoryInfoStub(string Path);
    }
}
