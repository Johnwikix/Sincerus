#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using AnimatedWin2dControls.Background;
using AnimatedWin2dControls.Background.Hlsl;
using Microsoft.Extensions.Logging;
using Windows.Storage;
using Windows.System;

namespace WinUIMusicPlayer.Services.Shaders;

/// <summary>
/// 管理社区 HLSL 背景着色器插件目录：启动首扫、FileSystemWatcher 防抖热重载、
/// 半成品解压退避重试、崩溃/TDR 探针熔断及一键打开目录。
/// </summary>
public sealed class BackgroundShaderPluginService : IDisposable
{
    private static readonly int[] RetryDelaysMs = [200, 500, 1000];
    private const int DebounceMs = 300;

    private readonly BackgroundShaderRegistry _registry;
    private readonly ILogger<BackgroundShaderPluginService> _logger;
    private readonly string _rootDirectory;
    private readonly string _cacheDirectory;
    private readonly Version _hostVersion;
    private readonly ShaderQuarantineStore _quarantineStore;
    private readonly ShaderDirectoryScanner _scanner;

    private readonly Channel<bool> _reconcileSignals = Channel.CreateBounded<bool>(
        new BoundedChannelOptions(1) { SingleReader = true, FullMode = BoundedChannelFullMode.DropWrite });
    private readonly SemaphoreSlim _scanGate = new(1, 1);
    private readonly object _watcherLock = new();

    private CancellationTokenSource? _lifetimeCts;
    private Task? _workerTask;
    private FileSystemWatcher? _watcher;
    private IReadOnlyDictionary<string, ScannedShaderEntry>? _lastSnapshot;
    private bool _started;
    private bool _disposed;
    private int _retryAttempt;

    public string RootDirectory => _rootDirectory;
    public bool InitialScanCompleted { get; private set; }
    public event Action<string, string>? PluginQuarantined;
    public event Action? InitialScanFinished;

    public BackgroundShaderPluginService(
        BackgroundShaderRegistry registry,
        ILogger<BackgroundShaderPluginService> logger)
        : this(
            registry,
            logger,
            GetDefaultRootDirectory(),
            GetDefaultCacheDirectory(),
            GetCurrentHostVersion())
    {
    }

    public BackgroundShaderPluginService(
        BackgroundShaderRegistry registry,
        ILogger<BackgroundShaderPluginService> logger,
        string rootDirectory,
        string cacheDirectory,
        Version hostVersion)
    {
        _registry = registry;
        _logger = logger;
        _rootDirectory = rootDirectory;
        _cacheDirectory = cacheDirectory;
        _hostVersion = hostVersion;
        _quarantineStore = new ShaderQuarantineStore(Path.Combine(_rootDirectory, ".state"));
        _scanner = new ShaderDirectoryScanner(
            _hostVersion,
            string.IsNullOrWhiteSpace(_cacheDirectory) ? null : new ShaderBytecodeCache(_cacheDirectory),
            _quarantineStore);
    }

    public static string GetDefaultRootDirectory()
        => Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
            "OriginalSoundPlayer",
            "ShaderBackgrounds");

    private static string GetDefaultCacheDirectory()
    {
        try
        {
            return Path.Combine(ApplicationData.Current.LocalCacheFolder.Path, "ShaderCache");
        }
        catch
        {
            return Path.Combine(Path.GetTempPath(), "Sincerus", "ShaderCache");
        }
    }

    private static Version GetCurrentHostVersion()
    {
        try
        {
            var v = Assembly.GetEntryAssembly()?.GetName().Version;
            if (v is not null)
                return new Version(Math.Max(0, v.Major), Math.Max(0, v.Minor), Math.Max(0, v.Build));
        }
        catch
        {
        }
        return new Version(1, 0, 0);
    }

    public Task StartAsync()
    {
        if (_disposed || _started)
            return Task.CompletedTask;

        _started = true;
        _lifetimeCts = new CancellationTokenSource();
        var token = _lifetimeCts.Token;

        EnsureRootDirectoryExists();

        var crashed = _quarantineStore.CheckPreviousCrashOnStartup();
        if (crashed is not null)
        {
            _logger.LogWarning("检测到上次会话异常退出，已隔离着色器插件 {PluginId} ({Hash})", crashed.PluginId, crashed.ContentHash);
            PluginQuarantined?.Invoke(crashed.PluginId, crashed.Reason);
        }

        _workerTask = Task.Run(() => RunWorkerLoopAsync(token), CancellationToken.None);
        return Task.CompletedTask;
    }

    public async Task RefreshAsync()
    {
        if (_disposed)
            return;

        EnsureRootDirectoryExists();
        EnsureWatcherActive();
        _retryAttempt = 0;
        await Task.Run(() => RunScanCoreAsync(CancellationToken.None, forcePublish: true)).ConfigureAwait(false);
    }

    public void BeginActivationProbe(string? shaderId)
    {
        if (_disposed || string.IsNullOrWhiteSpace(shaderId) || BackgroundShaderId.IsBuiltIn(shaderId))
            return;

        var desc = _registry.TryGetDescriptor(shaderId);
        if (desc is { Status: BackgroundShaderStatus.Ready })
            _quarantineStore.BeginProbe(desc.Id, desc.ContentHash ?? string.Empty);
    }

    public void ClearActivationProbe()
    {
        if (_disposed)
            return;
        _quarantineStore.ClearProbe();
    }

    public void ReportRenderHealthy(string shaderId, string contentHash)
    {
        if (_disposed || string.IsNullOrWhiteSpace(shaderId))
            return;
        _quarantineStore.MarkProbeHealthy(shaderId, contentHash);
    }

    public void ReportRenderFailure(string shaderId, string contentHash, Exception exception)
    {
        if (_disposed || string.IsNullOrWhiteSpace(shaderId) || BackgroundShaderId.IsBuiltIn(shaderId))
            return;

        string reason = $"Rendering error: {exception.Message}";
        _logger.LogError(exception, "社区着色器插件渲染失败，执行自动熔断: {PluginId}", shaderId);
        _quarantineStore.Quarantine(shaderId, contentHash, reason);
        PluginQuarantined?.Invoke(shaderId, reason);
        _reconcileSignals.Writer.TryWrite(true);
    }

    public async Task OpenPluginsFolderAsync()
    {
        EnsureRootDirectoryExists();
        await OpenFolderAsync(_rootDirectory).ConfigureAwait(false);
    }

    public async Task OpenFolderAsync(string? directoryPath)
    {
        if (string.IsNullOrWhiteSpace(directoryPath))
            return;

        try
        {
            Directory.CreateDirectory(directoryPath);
            await Launcher.LaunchFolderPathAsync(directoryPath).AsTask().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "打开着色器插件目录失败: {Path}", directoryPath);
        }
    }

    private async Task RunWorkerLoopAsync(CancellationToken token)
    {
        try
        {
            EnsureWatcherActive();
            await RunScanCoreAsync(token, forcePublish: true).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            return;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "首次扫描社区着色器插件目录失败");
        }
        finally
        {
            InitialScanCompleted = true;
            try { InitialScanFinished?.Invoke(); }
            catch { }
        }

        while (!token.IsCancellationRequested)
        {
            try
            {
                bool hasSignal = await _reconcileSignals.Reader.WaitToReadAsync(token).ConfigureAwait(false);
                if (!hasSignal)
                    break;
                while (_reconcileSignals.Reader.TryRead(out _)) { }

                int delayMs = _retryAttempt > 0 && _retryAttempt <= RetryDelaysMs.Length
                    ? RetryDelaysMs[_retryAttempt - 1]
                    : DebounceMs;
                await Task.Delay(delayMs, token).ConfigureAwait(false);
                while (_reconcileSignals.Reader.TryRead(out _)) { }

                EnsureWatcherActive();
                bool retryNeeded = await RunScanCoreAsync(token, forcePublish: false).ConfigureAwait(false);
                if (retryNeeded && _retryAttempt < RetryDelaysMs.Length)
                {
                    _retryAttempt++;
                    _reconcileSignals.Writer.TryWrite(true);
                }
                else
                {
                    _retryAttempt = 0;
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "热重载扫描社区着色器插件失败");
                _retryAttempt = 0;
            }
        }
    }

    private async Task<bool> RunScanCoreAsync(CancellationToken token, bool forcePublish)
    {
        await _scanGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var previous = _lastSnapshot;
            var result = _scanner.Scan(_rootDirectory, previous);
            _lastSnapshot = result.SnapshotByFolder;

            bool catalogChanged = forcePublish
                || previous is null
                || result.ChangedOrReloadedIds.Count > 0
                || previous.Count != result.SnapshotByFolder.Count;

            if (catalogChanged)
                _registry.ReplacePlugins(result.Descriptors, result.CompiledPayloads, result.ChangedOrReloadedIds);

            return result.HasRetryableIoErrors;
        }
        finally
        {
            _scanGate.Release();
        }
    }

    private void EnsureRootDirectoryExists()
    {
        try
        {
            if (!Directory.Exists(_rootDirectory))
                Directory.CreateDirectory(_rootDirectory);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "创建着色器插件目录失败: {Path}", _rootDirectory);
        }
    }

    private void EnsureWatcherActive()
    {
        lock (_watcherLock)
        {
            if (_disposed || _watcher is not null)
                return;
            if (!Directory.Exists(_rootDirectory))
                return;

            try
            {
                var watcher = new FileSystemWatcher(_rootDirectory)
                {
                    IncludeSubdirectories = true,
                    InternalBufferSize = 65536,
                    NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite | NotifyFilters.Size
                };
                watcher.Changed += OnWatcherEvent;
                watcher.Created += OnWatcherEvent;
                watcher.Deleted += OnWatcherEvent;
                watcher.Renamed += OnWatcherRenamed;
                watcher.Error += OnWatcherError;
                watcher.EnableRaisingEvents = true;
                _watcher = watcher;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "启动着色器插件目录监听失败: {Path}", _rootDirectory);
            }
        }
    }

    private void OnWatcherEvent(object sender, FileSystemEventArgs e)
    {
        if (IsStatePath(e.FullPath))
            return;
        _retryAttempt = 0;
        _reconcileSignals.Writer.TryWrite(true);
    }

    private void OnWatcherRenamed(object sender, RenamedEventArgs e)
    {
        if (IsStatePath(e.FullPath) && IsStatePath(e.OldFullPath))
            return;
        _retryAttempt = 0;
        _reconcileSignals.Writer.TryWrite(true);
    }

    private void OnWatcherError(object sender, ErrorEventArgs e)
    {
        _logger.LogWarning(e.GetException(), "着色器插件目录监听出现错误，将重建监听器");
        DisposeWatcher();
        _retryAttempt = 1;
        _reconcileSignals.Writer.TryWrite(true);
    }

    private bool IsStatePath(string path)
    {
        string stateDir = Path.Combine(_rootDirectory, ".state");
        return path.StartsWith(stateDir, StringComparison.OrdinalIgnoreCase);
    }

    private void DisposeWatcher()
    {
        FileSystemWatcher? watcher;
        lock (_watcherLock)
        {
            watcher = _watcher;
            _watcher = null;
        }
        if (watcher is null)
            return;

        watcher.EnableRaisingEvents = false;
        watcher.Changed -= OnWatcherEvent;
        watcher.Created -= OnWatcherEvent;
        watcher.Deleted -= OnWatcherEvent;
        watcher.Renamed -= OnWatcherRenamed;
        watcher.Error -= OnWatcherError;
        watcher.Dispose();
    }

    public async Task ShutdownAsync()
    {
        if (_disposed)
            return;
        _disposed = true;
        DisposeWatcher();
        _reconcileSignals.Writer.TryComplete();
        var cts = _lifetimeCts;
        _lifetimeCts = null;
        if (cts is not null)
        {
            try { cts.Cancel(); }
            catch { }
        }
        if (_workerTask is { } worker)
        {
            try { await worker.ConfigureAwait(false); }
            catch { }
        }
        cts?.Dispose();
        _scanGate.Dispose();
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        DisposeWatcher();
        _reconcileSignals.Writer.TryComplete();
        try { _lifetimeCts?.Cancel(); }
        catch { }
        _lifetimeCts?.Dispose();
        _lifetimeCts = null;
    }
}
