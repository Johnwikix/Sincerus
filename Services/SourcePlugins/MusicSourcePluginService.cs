#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Windows.System;
using WinUIMusicPlayer.Services.RemoteSources;

namespace WinUIMusicPlayer.Services.SourcePlugins;

/// <summary>
/// 管理社区 JS 音乐来源插件目录（Documents\OriginalSoundPlayer\SourcePlugins\）：
/// 启动首扫、FileSystemWatcher 防抖热重载、半成品解压退避重试、异常熔断隔离及一键打开目录。
/// </summary>
public sealed class MusicSourcePluginService : IDisposable
{
    private static readonly int[] RetryDelaysMs = [200, 500, 1000];
    private const int DebounceMs = 300;
    private static long _nextActivation;

    private readonly MusicSourceProviderRegistry _registry;
    private readonly ILogger<MusicSourcePluginService> _logger;
    private readonly string _rootDirectory;
    private readonly Version _hostVersion;
    private readonly SourcePluginQuarantineStore _quarantineStore;
    private readonly SourcePluginScanner _scanner;
    private readonly HostHttpProxy _httpProxy;
    private readonly JintPluginRuntimePool _runtimePool;

    private readonly Channel<bool> _reconcileSignals = Channel.CreateBounded<bool>(
        new BoundedChannelOptions(1) { SingleReader = true, FullMode = BoundedChannelFullMode.DropWrite });
    private readonly Channel<Action> _stateOps = Channel.CreateUnbounded<Action>(
        new UnboundedChannelOptions { SingleReader = true });
    private readonly SemaphoreSlim _scanGate = new(1, 1);
    private readonly object _watcherLock = new();
    private readonly object _dirtyLock = new();
    private readonly HashSet<string> _dirty = new(StringComparer.OrdinalIgnoreCase);
    private bool _rescanAll;
    private long _changeSequence;
    private readonly Dictionary<string, CompiledSourcePluginPayload> _published = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _refreshLock = new();
    private readonly object _stateLock = new();
    private readonly List<Task> _activeRefreshes = [];
    private readonly TaskCompletionSource _initialScanTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);

    private CancellationTokenSource? _lifetimeCts;
    private Task? _workerTask;
    private Task? _stateWorkerTask;
    private FileSystemWatcher? _watcher;
    private IReadOnlyDictionary<string, ScannedSourcePluginEntry>? _lastSnapshot;
    private bool _started;
    private bool _stateCompleted;
    private bool _shutdownCompleted;
    private volatile bool _disposed;
    private int _retryAttempt;

    public string RootDirectory => _rootDirectory;
    public bool InitialScanCompleted { get; private set; }
    public SourcePluginQuarantineEntry? StartupQuarantinedEntry { get; private set; }
    public event Action<string, string>? PluginQuarantined;
    public event Action? InitialScanFinished;

    public Task WaitForInitialScanAsync(CancellationToken token = default) =>
        _initialScanTcs.Task.WaitAsync(token);

    public MusicSourcePluginService(
        MusicSourceProviderRegistry registry,
        ILogger<MusicSourcePluginService> logger)
        : this(registry, logger, GetDefaultRootDirectory(), GetCurrentHostVersion())
    {
    }

    public MusicSourcePluginService(
        MusicSourceProviderRegistry registry,
        ILogger<MusicSourcePluginService> logger,
        string rootDirectory,
        Version hostVersion)
        : this(registry, logger, rootDirectory, hostVersion, Directory.GetDirectories)
    {
    }

    internal MusicSourcePluginService(MusicSourceProviderRegistry registry, ILogger<MusicSourcePluginService> logger,
        string rootDirectory, Version hostVersion, Func<string, string[]> enumerateRoot)
    {
        _registry = registry;
        _logger = logger;
        _rootDirectory = rootDirectory;
        _hostVersion = hostVersion;
        _quarantineStore = new SourcePluginQuarantineStore(Path.Combine(_rootDirectory, ".state"));
        _scanner = new SourcePluginScanner(_hostVersion, _quarantineStore, enumerateRoot);
        _httpProxy = new HostHttpProxy();
        _runtimePool = new JintPluginRuntimePool(
            _httpProxy,
            _logger,
            beginProbe: (id, hash) => EnqueueStateOp(() => _quarantineStore.BeginProbe(id, hash)),
            markProbeHealthy: (id, hash) => EnqueueStateOp(() => _quarantineStore.MarkProbeHealthy(id, hash)),
            onFatalFailure: ReportPluginFatalFailure);
    }

    public static string GetDefaultRootDirectory() =>
        Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
            "OriginalSoundPlayer",
            "SourcePlugins");

    private static Version GetCurrentHostVersion()
    {
        try
        {
            var pkg = Windows.ApplicationModel.Package.Current.Id.Version;
            return new Version(pkg.Major, pkg.Minor, pkg.Build, pkg.Revision);
        }
        catch { }
        try
        {
            var v = Assembly.GetEntryAssembly()?.GetName().Version;
            if (v is not null) return SourcePluginManifestValidator.NormalizeVersion(v);
        }
        catch { }
        return new Version(1, 0, 0, 0);
    }

    public Task StartAsync()
    {
        if (_disposed || _started) return Task.CompletedTask;
        _started = true;
        _lifetimeCts = new CancellationTokenSource();
        var token = _lifetimeCts.Token;

        EnsureRootDirectoryExists();

        var crashed = _quarantineStore.CheckPreviousCrashOnStartup();
        if (crashed is not null)
        {
            StartupQuarantinedEntry = crashed;
            _logger.LogWarning("检测到上次会话异常退出，已隔离音乐来源插件 {PluginId} ({Hash})", crashed.PluginId, crashed.ContentHash);
            PluginQuarantined?.Invoke(crashed.PluginId, crashed.Reason);
        }

        EnsureStateWorkerStarted();
        _workerTask = Task.Run(() => RunWorkerLoopAsync(token), CancellationToken.None);
        return Task.CompletedTask;
    }

    public async Task RefreshAsync()
    {
        Task refreshTask;
        lock (_refreshLock)
        {
            if (_disposed) return;
            CancellationToken token = _lifetimeCts?.Token ?? CancellationToken.None;
            refreshTask = Task.Run(async () =>
            {
                if (_disposed || token.IsCancellationRequested) return;
                EnsureRootDirectoryExists();
                EnsureWatcherActive();
                Interlocked.Exchange(ref _retryAttempt, 0);
                try
                {
                    bool retryNeeded = await RunScanCoreAsync(token, forcePublish: true, bypassCache: true).ConfigureAwait(false);
                    if (retryNeeded && !_disposed && !token.IsCancellationRequested)
                    {
                        Interlocked.Exchange(ref _retryAttempt, 1);
                        _reconcileSignals.Writer.TryWrite(true);
                    }
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested || _disposed) { }
                catch (ObjectDisposedException) when (_disposed) { }
            }, CancellationToken.None);
            _activeRefreshes.Add(refreshTask);
        }
        try { await refreshTask.ConfigureAwait(false); }
        finally { lock (_refreshLock) _activeRefreshes.Remove(refreshTask); }
    }

    public async Task OpenPluginsFolderAsync()
    {
        EnsureRootDirectoryExists();
        await OpenFolderAsync(_rootDirectory).ConfigureAwait(false);
    }

    public async Task OpenFolderAsync(string? directoryPath)
    {
        if (string.IsNullOrWhiteSpace(directoryPath)) return;
        try
        {
            Directory.CreateDirectory(directoryPath);
            await Launcher.LaunchFolderPathAsync(directoryPath).AsTask().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "打开音乐来源插件目录失败: {Path}", directoryPath);
        }
    }

    private void ReportPluginFatalFailure(string pluginId, string contentHash, string reason)
    {
        if (_disposed || string.IsNullOrWhiteSpace(pluginId)) return;
        EnqueueStateOp(() =>
        {
            _logger.LogWarning("社区音乐来源插件 {PluginId} 触发熔断隔离: {Reason}", pluginId, reason);
            _runtimePool.InvalidatePlugin(pluginId);
            _quarantineStore.Quarantine(pluginId, contentHash, reason);
            try { PluginQuarantined?.Invoke(pluginId, reason); }
            catch (Exception ex) { _logger.LogWarning(ex, "处理来源插件隔离回调失败: {PluginId}", pluginId); }
            _reconcileSignals.Writer.TryWrite(true);
        });
    }

    private void EnqueueStateOp(Action op)
    {
        lock (_stateLock)
        {
            if (_stateCompleted) return;
            EnsureStateWorkerStartedLocked();
            _stateOps.Writer.TryWrite(op);
        }
    }

    private void EnsureStateWorkerStarted()
    {
        lock (_stateLock)
        {
            if (_stateCompleted) return;
            EnsureStateWorkerStartedLocked();
        }
    }

    private void EnsureStateWorkerStartedLocked()
    {
        if (_stateWorkerTask is not null) return;
        _stateWorkerTask = Task.Run(RunStateOpsLoopAsync, CancellationToken.None);
    }

    private async Task RunStateOpsLoopAsync()
    {
        try
        {
            while (await _stateOps.Reader.WaitToReadAsync().ConfigureAwait(false))
            {
                while (_stateOps.Reader.TryRead(out var op))
                {
                    try { op(); }
                    catch (Exception ex) { _logger.LogWarning(ex, "执行来源插件状态后台任务失败"); }
                }
            }
        }
        catch (Exception ex) { _logger.LogWarning(ex, "来源插件状态后台队列异常退出"); }
    }

    private async Task RunWorkerLoopAsync(CancellationToken token)
    {
        try
        {
            EnsureWatcherActive();
            // Startup consumers must not observe an uninitialized registry after an overlapping copy.
            for (int retry = 0; ; retry++)
            {
                if (!await RunScanCoreAsync(token, forcePublish: true).ConfigureAwait(false)) break;
                if (retry == RetryDelaysMs.Length) break;
                await Task.Delay(RetryDelaysMs[retry], token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { return; }
        catch (Exception ex) { _logger.LogError(ex, "首次扫描社区音乐来源插件目录失败"); }
        finally
        {
            InitialScanCompleted = true;
            _initialScanTcs.TrySetResult();
            try { InitialScanFinished?.Invoke(); }
            catch { }
        }

        while (!token.IsCancellationRequested)
        {
            try
            {
                bool hasSignal = await _reconcileSignals.Reader.WaitToReadAsync(token).ConfigureAwait(false);
                if (!hasSignal) break;
                while (_reconcileSignals.Reader.TryRead(out _)) { }

                int attempt = Volatile.Read(ref _retryAttempt);
                int delayMs = attempt > 0 && attempt <= RetryDelaysMs.Length
                    ? RetryDelaysMs[attempt - 1]
                    : DebounceMs;
                await Task.Delay(delayMs, token).ConfigureAwait(false);
                while (_reconcileSignals.Reader.TryRead(out _)) { }

                EnsureWatcherActive();
                bool retryNeeded = await RunScanCoreAsync(token, forcePublish: false, bypassCache: false).ConfigureAwait(false);
                if (retryNeeded)
                {
                    int next = Interlocked.Increment(ref _retryAttempt);
                    if (next <= RetryDelaysMs.Length) _reconcileSignals.Writer.TryWrite(true);
                    else Interlocked.Exchange(ref _retryAttempt, 0);
                }
                else
                {
                    Interlocked.Exchange(ref _retryAttempt, 0);
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { break; }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "热重载扫描社区音乐来源插件失败");
                Interlocked.Exchange(ref _retryAttempt, 0);
            }
        }
    }

    private async Task<bool> RunScanCoreAsync(CancellationToken token, bool forcePublish, bool bypassCache = false)
    {
        await _scanGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var previous = _lastSnapshot;
            HashSet<string>? dirty;
            long sequence;
            lock (_dirtyLock)
            {
                dirty = bypassCache || _rescanAll || previous is null ? null : new(_dirty, StringComparer.OrdinalIgnoreCase);
                _dirty.Clear();
                _rescanAll = false;
                sequence = _changeSequence;
            }
            var result = _scanner.Scan(_rootDirectory, previous, bypassCache, token, dirty);
            lock (_dirtyLock)
            {
                if (sequence != _changeSequence || result.HasRetryableIoErrors) _rescanAll = true;
                if (sequence != _changeSequence) return true; // Never publish a mixture from overlapping writes.
            }
            if (token.IsCancellationRequested || _disposed) return false;
            _lastSnapshot = result.SnapshotByFolder;

            bool catalogChanged = forcePublish
                || previous is null
                || result.ChangedOrReloadedIds.Count > 0
                || previous.Count != result.SnapshotByFolder.Count;

            if (catalogChanged)
            {
                foreach (string changedId in result.ChangedOrReloadedIds)
                {
                    if (_published.Remove(changedId, out var retired)) retired.Retire();
                    _runtimePool.InvalidatePlugin(changedId);
                }

                var providers = new Dictionary<string, IMusicSourceProvider>(result.Payloads.Count, StringComparer.OrdinalIgnoreCase);
                foreach (var (id, scanned) in result.Payloads)
                {
                    if (_published.ContainsKey(id) && _registry.TryGetPluginProvider(id) is { } current)
                    {
                        providers.Add(id, current);
                        continue;
                    }
                    // Activation and scan lifetimes differ: a duplicate loser can later be promoted again.
                    var descriptor = scanned.Descriptor;
                    if (descriptor.SchemaVersion >= 3)
                        descriptor = descriptor with { ActivationGeneration = Interlocked.Increment(ref _nextActivation) };
                    var activation = new CompiledSourcePluginPayload(descriptor, scanned.EntryModuleKey,
                        scanned.ModuleSources, scanned.PreparedModules, scanned.EffectiveExportedNames);
                    _published[id] = activation;
                    providers.Add(id, new JintMusicSourceProvider(activation, _runtimePool, _httpProxy));
                }

                // Unchanged sources keep the exact same descriptor and provider, even on a forced rescan.
                var catalog = new List<MusicSourceProviderDescriptor>(result.Descriptors.Count);
                foreach (var descriptor in result.Descriptors)
                    catalog.Add(descriptor.Status == MusicSourceProviderStatus.Ready &&
                        providers.TryGetValue(descriptor.Id, out var provider) ? provider.Descriptor : descriptor);
                _registry.ReplacePlugins(catalog, providers, result.ChangedOrReloadedIds);
            }
            return result.HasRetryableIoErrors;
        }
        finally { _scanGate.Release(); }
    }

    private void EnsureRootDirectoryExists()
    {
        try
        {
            if (!Directory.Exists(_rootDirectory))
                Directory.CreateDirectory(_rootDirectory);
        }
        catch (Exception ex) { _logger.LogDebug(ex, "创建音乐来源插件目录失败: {Path}", _rootDirectory); }
    }

    private void EnsureWatcherActive()
    {
        lock (_watcherLock)
        {
            if (_disposed || _watcher is not null || !Directory.Exists(_rootDirectory)) return;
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
            catch (Exception ex) { _logger.LogWarning(ex, "启动音乐来源插件目录监听失败: {Path}", _rootDirectory); }
        }
    }

    private void MarkDirty(string? path)
    {
        lock (_dirtyLock)
        {
            _changeSequence++;
            if (_rescanAll) return;
            if (path is not null && _dirty.Count < SourcePluginScanner.MaxPluginFolders)
            {
                string relative = Path.GetRelativePath(_rootDirectory, path);
                int slash = relative.AsSpan().IndexOfAny(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                if (slash > 0 && !Path.IsPathRooted(relative) && !relative.StartsWith("..", StringComparison.Ordinal))
                {
                    _dirty.Add(Path.Combine(_rootDirectory, relative[..slash]));
                    return;
                }
            }
            _rescanAll = true;
        }
    }

    private void OnWatcherEvent(object sender, FileSystemEventArgs e)
    {
        if (IsStatePath(e.FullPath)) return;
        MarkDirty(e.FullPath);
        Interlocked.Exchange(ref _retryAttempt, 0);
        _reconcileSignals.Writer.TryWrite(true);
    }

    private void OnWatcherRenamed(object sender, RenamedEventArgs e)
    {
        if (IsStatePath(e.FullPath) && IsStatePath(e.OldFullPath)) return;
        MarkDirty(e.OldFullPath);
        MarkDirty(e.FullPath);
        Interlocked.Exchange(ref _retryAttempt, 0);
        _reconcileSignals.Writer.TryWrite(true);
    }

    private void OnWatcherError(object sender, ErrorEventArgs e)
    {
        _logger.LogWarning(e.GetException(), "音乐来源插件目录监听出现错误，将重建监听器");
        DisposeWatcher();
        MarkDirty(null);
        Interlocked.Exchange(ref _retryAttempt, 1);
        _reconcileSignals.Writer.TryWrite(true);
    }

    private bool IsStatePath(string path)
    {
        string stateDir = Path.Combine(_rootDirectory, ".state");
        string statePrefix = stateDir.EndsWith(Path.DirectorySeparatorChar) ? stateDir : stateDir + Path.DirectorySeparatorChar;
        return string.Equals(path, stateDir, StringComparison.OrdinalIgnoreCase) ||
               path.StartsWith(statePrefix, StringComparison.OrdinalIgnoreCase);
    }

    private void DisposeWatcher()
    {
        FileSystemWatcher? watcher;
        lock (_watcherLock) { watcher = _watcher; _watcher = null; }
        if (watcher is null) return;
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
        Task[] pendingRefreshes;
        lock (_refreshLock)
        {
            if (_shutdownCompleted) return;
            _shutdownCompleted = true;
            _disposed = true;
            pendingRefreshes = [.. _activeRefreshes];
            _activeRefreshes.Clear();
        }
        DisposeWatcher();
        _reconcileSignals.Writer.TryComplete();
        var cts = _lifetimeCts;
        _lifetimeCts = null;
        if (cts is not null) { try { cts.Cancel(); } catch { } }
        if (_workerTask is { } worker) { try { await worker.ConfigureAwait(false); } catch { } }
        if (pendingRefreshes.Length > 0) { try { await Task.WhenAll(pendingRefreshes).ConfigureAwait(false); } catch { } }

        Task? stateWorker;
        lock (_stateLock)
        {
            _stateCompleted = true;
            _stateOps.Writer.TryComplete();
            stateWorker = _stateWorkerTask;
        }
        if (stateWorker is not null) { try { await stateWorker.ConfigureAwait(false); } catch { } }

        foreach (var payload in _published.Values) payload.Retire();
        _published.Clear();
        _runtimePool.Dispose();
        _httpProxy.Dispose();
        _quarantineStore.ClearProbe();
        _initialScanTcs.TrySetResult();
        cts?.Dispose();
        _scanGate.Dispose();
    }

    public void Dispose()
    {
        lock (_refreshLock)
        {
            if (_disposed) return;
            _disposed = true;
        }
        DisposeWatcher();
        _reconcileSignals.Writer.TryComplete();
        lock (_stateLock)
        {
            _stateCompleted = true;
            _stateOps.Writer.TryComplete();
        }
        try { _lifetimeCts?.Cancel(); } catch { }
        _runtimePool.Dispose();
        _httpProxy.Dispose();
        _quarantineStore.ClearProbe();
    }
}
