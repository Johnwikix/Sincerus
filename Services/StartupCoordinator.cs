using Microsoft.Extensions.DependencyInjection;
using CommunityToolkit.WinUI;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using System;
using System.Diagnostics;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Windows.Storage;
using WinUIEx;
using WinUIMusicPlayer.DesktopLyrics;
using WinUIMusicPlayer.Helper;
using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.State;
using WinUIMusicPlayer.Utils;
using WinUIMusicPlayer.ViewModel;

namespace WinUIMusicPlayer.Services
{
    public partial class StartupCoordinator
    {
        private readonly AppViewModel AppViewModel;
        private readonly MusicDatabaseService MusicDatabaseService;
        private LibraryAccessViewModel? _libraryAccess;
        private Task? _libraryScan;
        private Task? _engineInitialization;
        private volatile bool _engineInitialized;
        public StartupCoordinator(AppViewModel appViewModel, MusicDatabaseService musicDatabaseService)
        {
            AppViewModel = appViewModel;
            MusicDatabaseService = musicDatabaseService;
        }
        // 应用启动时执行初始化
        public async Task StartAsync(CancellationToken hostCancellationToken)
        {
            var lifecycle = App.Services.GetRequiredService<AppLifecycle>();
            using var startupCancellation = CancellationTokenSource.CreateLinkedTokenSource(
                hostCancellationToken, lifecycle.StoppingToken);
            var cancellationToken = startupCancellation.Token;
            var startup = Stopwatch.StartNew();
            var logger = App.GetLogger<StartupCoordinator>();
            // 音频进程与解码库预热先于用户协议启动，IPC 在解码依赖就绪后完成握手。
            // 连接等待与数据库初始化、协议阅读并行；进度由标题栏指示。
            var shutdown = App.Services.GetRequiredService<ShutdownCoordinator>();
            shutdown.RegisterLibraryClose(MusicDatabaseService.CloseLibraryAsync);
            shutdown.RegisterStop(() => _libraryAccess?.StopAsync() ?? Task.CompletedTask);
            var artistImages = App.Services.GetRequiredService<ArtistImageService>();
            VisibleCoverLoader.ArtistImages = artistImages;
            shutdown.RegisterStop(() =>
            {
                VisibleCoverLoader.ArtistImages = null;
                return artistImages.StopAsync();
            });
            shutdown.RegisterStop(CoverLoadQueue.ShutdownAsync);
            shutdown.RegisterStop(UiLayoutDiagnostics.StopAsync);
            // 先停止 USB 发现/扫描，再等待导出任务排空，避免台账提交被长扫描阻塞。
            var usb = AppViewModel.UsbDeviceService;
            shutdown.RegisterStop(usb.StopAsync);
            shutdown.RegisterCleanup(usb.StopWatching);
            var settings = App.Services.GetRequiredService<SettingsCoordinator>();
            MusicDatabaseService.AttachSettingsCapture(App.Services.GetRequiredService<SettingsSnapshotFactory>());
            settings.Start();
            var libraryBrowse = App.Services.GetRequiredService<LibraryBrowseCoordinator>();
            libraryBrowse.Start();
            shutdown.RegisterStop(() => { libraryBrowse.Dispose(); return Task.CompletedTask; });
            shutdown.RegisterStop(App.Services.GetRequiredService<LibraryProjectionService>().StopAsync);
            shutdown.RegisterStop(App.Services.GetRequiredService<EditorSessions>().StopAsync);
            var devices = App.Services.GetRequiredService<OutputDeviceService>();
            devices.Start();
            shutdown.RegisterStop(devices.StopAsync);
            var covers = App.Services.GetRequiredService<CoverPresentationService>();
            covers.Start();
            shutdown.RegisterStop(() => { covers.Dispose(); return Task.CompletedTask; });
            var shaderPlugins = App.Services.GetRequiredService<Shaders.BackgroundShaderPluginService>();
            shutdown.RegisterStop(shaderPlugins.ShutdownAsync);
            shaderPlugins.PluginQuarantined += (pluginId, reason) =>
            {
                App.MainWindow?.DispatcherQueue.TryEnqueue(() =>
                {
                    if (string.Equals(AppViewModel.BackgroundShaderId, pluginId, StringComparison.OrdinalIgnoreCase))
                        AppViewModel.BackgroundShaderId = AnimatedWin2dControls.Background.BackgroundShaderId.Fluid;
                });
            };
            _ = shaderPlugins.StartAsync();
            var sourcePlugins = App.Services.GetRequiredService<SourcePlugins.MusicSourcePluginService>();
            shutdown.RegisterProviderStop(sourcePlugins.ShutdownAsync);
            await sourcePlugins.StartAsync();
            var lyricsPresentation = App.Services.GetRequiredService<LyricsPresentationService>();
            lyricsPresentation.Start();
            shutdown.RegisterStop(() => { lyricsPresentation.Dispose(); return Task.CompletedTask; });
            var hotKeys = App.Services.GetRequiredService<HotKeyService>();
            hotKeys.Start();
            shutdown.RegisterStop(() => { hotKeys.Dispose(); return Task.CompletedTask; });
            var shell = App.Services.GetRequiredService<ShellService>();
            shell.Start();
            shutdown.RegisterStop(() => { shell.Dispose(); return Task.CompletedTask; });
            shutdown.RegisterCleanup(settings.Dispose);
            shutdown.RegisterStop(() => { settings.Dispose(); return Task.CompletedTask; });
            var ipcService = App.Services.GetRequiredService<IpcService>();
            await App.Services.GetRequiredService<AudioProcessService>().StartAsync().WaitAsync(cancellationToken);
            shutdown.RegisterCleanup(ipcService.Dispose);
            ObserveAudioConnection(ipcService, lifecycle, shutdown);
            AppViewModel.Progress.Begin(ProgressCenter.Keys.IpcConnecting, ToolUtils.GetString("ProgressConnecting"));
            _ = ipcService.InitializingAsync();
            var preparedSettings = MusicDatabaseService.PrepareStartupSettingsAsync(cancellationToken);
            shutdown.RegisterCleanup(() => preparedSettings);
            var agreementInitialization = Task.Run(async () =>
            {
                var acceptance = AgreementAcceptanceStore.ForCurrentUser();
                bool accepted = await acceptance.HasAcceptedAsync(AgreementAcceptanceStore.CurrentVersion);
                return (acceptance, accepted);
            }, cancellationToken);
            shutdown.RegisterCleanup(() => agreementInitialization);
            var databaseInitialization = MusicDatabaseService.Initialize(cancellationToken);
            MainWindow mainWindow;
            try
            {
                // WinUI 先构造隐藏主窗，曲库继续在后台打开。状态恢复前不提供激活入口。
                mainWindow = App.Services.GetRequiredService<MainWindow>();
                shutdown.RegisterCleanup(mainWindow.Dispose);
            }
            finally { await databaseInitialization; }
            cancellationToken.ThrowIfCancellationRequested();
            var startupPlaylists = MusicDatabaseService.ReadStartupPlaylistsAsync();
            shutdown.RegisterCleanup(() => startupPlaylists);
            var appViewModel = App.Services.GetRequiredService<AppViewModel>();
            await Task.WhenAll(
                MusicDatabaseService.GetEqualizerSettingsAsync(),
                MusicDatabaseService.GetSettingsAsync(preparedSettings, cancellationToken));
            if (shaderPlugins.StartupQuarantinedEntry is { } crashedShader &&
                string.Equals(AppViewModel.BackgroundShaderId, crashedShader.PluginId, StringComparison.OrdinalIgnoreCase))
            {
                AppViewModel.BackgroundShaderId = AnimatedWin2dControls.Background.BackgroundShaderId.Fluid;
            }
            cancellationToken.ThrowIfCancellationRequested();
            await MusicDatabaseService.LoadWindowAndBrowseStateAsync(cancellationToken);
            mainWindow.RestoreStartupState();
            App.MainWindow = mainWindow;
            App.Services.GetRequiredService<PlaybackProgressService>().Attach(ipcService, App.MainWindow.DispatcherQueue);
            devices.Attach(ipcService, App.MainWindow.DispatcherQueue);
            shutdown.RegisterCleanup(appViewModel.StopAsync);
            var remoteLibrary = App.Services.GetRequiredService<WebDavLibraryService>();
            remoteLibrary.OnlineCoversInvalidated += CoverLoadQueue.ClearOnlineMemoryCache;
            remoteLibrary.SourcesChanged += CoverLoadQueue.ClearOnlineMemoryCache;
            shutdown.RegisterStop(() =>
            {
                remoteLibrary.OnlineCoversInvalidated -= CoverLoadQueue.ClearOnlineMemoryCache;
                remoteLibrary.SourcesChanged -= CoverLoadQueue.ClearOnlineMemoryCache;
                return Task.CompletedTask;
            });
            var remotePlayback = App.Services.GetRequiredService<RemotePlaybackService>();
            var onlinePlayback = App.Services.GetRequiredService<Online.OnlinePlaybackResolver>();
            shutdown.RegisterCleanup(onlinePlayback.Dispose);
            var onlineDiscovery = App.Services.GetRequiredService<Online.OnlineDiscoveryService>();
            Action onSourcePluginsInitialScanFinished = () => _ = onlineDiscovery.RefreshSourceAvailabilityAsync(lifecycle.StoppingToken);
            shutdown.RegisterProviderStop(() =>
            {
                sourcePlugins.InitialScanFinished -= onSourcePluginsInitialScanFinished;
                onlineDiscovery.Dispose();
                return Task.CompletedTask;
            });
            sourcePlugins.InitialScanFinished += onSourcePluginsInitialScanFinished;
            var discoverVm = App.Services.GetRequiredService<ViewModel.Pages.DiscoverViewModel>();
            // 每个消费者在解析后独立登记，部分启动失败或单项停止异常不影响其他清理。
            shutdown.RegisterStop(() => { discoverVm.Stop(); return Task.CompletedTask; });
            var mainVm = App.Services.GetRequiredService<ViewModel.Pages.MainViewModel>();
            shutdown.RegisterStop(() => { mainVm.Dispose(); return Task.CompletedTask; });
            _ = onlineDiscovery.RefreshSourceAvailabilityAsync(lifecycle.StoppingToken);
            ipcService.AttachRemoteProgress(remotePlayback.GetProgress);
            var lastFm = App.Services.GetRequiredService<LastFm.LastFmService>();
            var lastFmPlayback = App.Services.GetRequiredService<LastFm.LastFmPlaybackBridge>();
            var lastFmSettings = App.Services.GetRequiredService<WinUIMusicPlayer.ViewModel.Pages.LastFmSettingsViewModel>();
            var applicationTasks = App.Services.GetRequiredService<ApplicationTasks>();
            lastFmPlayback.Start(App.MainWindow.DispatcherQueue);
            lastFmSettings.Start(App.MainWindow.DispatcherQueue);
            shutdown.RegisterStop(lastFmPlayback.StopAsync);
            // 在 Last.fm 读取状态前登记退出步骤，初始化失败时同样清理。
            shutdown.RegisterStop(async () =>
            {
                try { await applicationTasks.DrainCommittedAsync(); }
                finally { await lastFm.StopAsync(); }
            });
            shutdown.RegisterStop(lastFmSettings.StopAsync);
            var remoteSync = App.Services.GetRequiredService<RemoteSyncService>();
            var remoteSyncPlayback = App.Services.GetRequiredService<RemoteSync.RemotePlaybackBridge>();
            shutdown.RegisterStop(remoteSyncPlayback.StopAsync);
            shutdown.RegisterStop(remoteSync.StopAsync);
            var checkpoints = App.Services.GetRequiredService<PlaybackCheckpointCoordinator>();
            shutdown.RegisterStop(checkpoints.StopAsync);
            shutdown.RegisterStop(App.Services.GetRequiredService<PlaybackCoordinator>().StopGaplessForShutdownAsync);
            shutdown.RegisterStop(remotePlayback.StopForShutdownAsync);
            var remoteSources = App.Services.GetRequiredService<WebDavSourcesViewModel>();
            var diskCache = new DiskCacheMaintenance(App.Services.GetRequiredService<WebDav.RemoteAudioCache>(),
                error => logger.LogWarning(error, "整理磁盘缓存失败"));
            diskCache.Trimmed += () => App.MainWindow.DispatcherQueue.TryEnqueue(() => _ = remoteSources.RefreshCacheSizeAsync());
            shutdown.RegisterStop(diskCache.StopAsync);
            shutdown.RegisterStop(remoteSources.StopAsync);
            shutdown.RegisterStop(remoteLibrary.StopAsync);
            shutdown.RegisterStop(appViewModel.StopAsync);
            var llmService = App.Services.GetRequiredService<LlmTranslationService>();
            shutdown.RegisterCleanup(llmService.Dispose);
            var lastFmInitialization = StartLastFmAsync(lastFm, logger, cancellationToken);
            var remoteSourcesInitialization = StartRemoteSourcesAsync();
            // 与其他初始化并行，但凭据库延迟不阻塞首窗或交互。清理按逆序等待预热结束后再释放服务。
            var llmInitialization = StartLlmSettingsAsync(llmService, logger, lifecycle.StoppingToken);
            shutdown.RegisterCleanup(() => llmInitialization);
            await Task.WhenAll(lastFmInitialization, remoteSourcesInitialization);
            cancellationToken.ThrowIfCancellationRequested();

            async Task StartRemoteSourcesAsync()
            {
                await remoteLibrary.StartAsync(appViewModel);
                cancellationToken.ThrowIfCancellationRequested();
                // 来源选择器需要列表和缓存设置。磁盘用量统计在窗口布局完成后再开始。
                await remoteSources.LoadAsync(refreshCacheSize: false);
            }

            var autoTranslation = App.Services.GetRequiredService<Llm.AutoLyricsTranslationCoordinator>();
            autoTranslation.Start(App.MainWindow.DispatcherQueue);
            var lyricsLoader = App.Services.GetRequiredService<LyricsLoader>();
            shutdown.RegisterStop(() => { lyricsLoader.Dispose(); return Task.CompletedTask; });
            shutdown.RegisterStop(autoTranslation.StopAsync);
            shutdown.RegisterStop(applicationTasks.DrainAsync);
            _ = applicationTasks.RunAsync(async token =>
            {
                try { await MusicDatabaseService.Lyrics.MigrateRemainingAsync(token); }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { }
                catch (Exception ex) { logger.LogError(ex, "歌词后台迁移中断，下次启动继续"); }
            });
            var folders = App.Services.GetRequiredService<AddFolderViewModel>();
            folders.Start();
            shutdown.RegisterStop(folders.StopAsync);
            shutdown.RegisterStop(App.Services.GetRequiredService<FolderViewModel>().StopAsync);
            var home = App.Services.GetRequiredService<HomeViewModel>();
            home.Start(App.MainWindow.DispatcherQueue);
            shutdown.RegisterStop(home.StopAsync);
            App.MainWindow.InitializeTray();
            shutdown.RegisterCleanup(App.Services.GetRequiredService<PlaybackCommands>().Dispose);
            shutdown.RegisterCleanup(App.Services.GetRequiredService<OneShotPlaybackService>().Dispose);
            if (Program.BackgroundStartup)
                App.MainWindow.InitializeHiddenBindings();
            else
                App.MainWindow.Activate();
            shell.CompleteWindowCreation();
            if (!Program.BackgroundStartup || App.MainWindow.Visible)
                await WaitForContentLoadedAsync((FrameworkElement)App.MainWindow.Content, cancellationToken);
            logger.LogInformation("启动窗口就绪：{ElapsedMs} ms", startup.ElapsedMilliseconds);
            var (acceptance, accepted) = await agreementInitialization;
            var playlists = await startupPlaylists;
            cancellationToken.ThrowIfCancellationRequested();
            UserAgreementViewModel? agreement = null;
            if (!accepted)
            {
                Program.Session?.RequireInteraction();
                lifecycle.TransitionTo(AppPhase.WaitingForAgreement);
                agreement = await UserAgreementViewModel.LoadAsync(acceptance);
                cancellationToken.ThrowIfCancellationRequested();
            }
            else
            {
                // 先发布已有歌单，随后页面才可新增、改名或拖动排序。
                MusicDatabaseService.PublishStartupPlaylists(playlists);
            }

            // 主界面使用已保存的启动页。首装协议弹窗覆盖在主界面上。
            App.MainWindow.ShowMainPage();
            _ = remoteSources.RefreshCacheSizeAsync();
            if (agreement is not null)
            {
                if (Program.BackgroundStartup && !App.MainWindow.Visible)
                    await WaitForContentLoadedAsync((FrameworkElement)App.MainWindow.Content, cancellationToken);
                var result = await new View.SubView.UserAgreementDialog(agreement)
                    .ShowThemedAsync(App.MainWindow.Content.XamlRoot);
                if (result != ContentDialogResult.Primary)
                {
                    App.ExitDuringStartup();
                    return;
                }
                cancellationToken.ThrowIfCancellationRequested();
                MusicDatabaseService.PublishStartupPlaylists(playlists);
            }
            // User reading time is not startup processing time.
            lifecycle.TransitionTo(AppPhase.Initializing);
            startup.Restart();
            cancellationToken.ThrowIfCancellationRequested();
            var musicBrowseViewModel = App.Services.GetRequiredService<MusicBrowseViewModel>();
            shutdown.RegisterCleanup(musicBrowseViewModel.Dispose);
            settings.ThemeChanged += musicBrowseViewModel.ThemeChangedUpdateCover;
            shutdown.RegisterCleanup(() => settings.ThemeChanged -= musicBrowseViewModel.ThemeChangedUpdateCover);
            var commands = App.Services.GetRequiredService<PlaybackCommands>();
            var media = App.Services.GetRequiredService<SystemMediaControlsService>();
            shutdown.RegisterStop(media.StopAsync);
            shutdown.RegisterCleanup(media.Dispose);
            media.Initialize(commands);
            var settingsSync = App.Services.GetRequiredService<AudioSettingsSynchronizer>();
            shutdown.RegisterCleanup(settingsSync.Dispose);
            settingsSync.Start();
            shutdown.RegisterCleanup(App.Services.GetRequiredService<LicenseService>().Dispose);
            var statistics = App.Services.GetRequiredService<PlaybackStatsService>();
            var player = App.Services.GetRequiredService<BassPlayerCommandService>();
            shutdown.RegisterCleanup(player.Dispose);
            shutdown.RegisterSave(checkpoints.SaveAsync);
            shutdown.RegisterSave(MusicDatabaseService.FlushSettingsAsync);
            shutdown.RegisterSave(statistics.FlushSessionAsync);
            shutdown.RegisterSave(() => { player.MusicEnd(); App.MainWindow.Hide(); return Task.CompletedTask; });
            var licenseInitialization = App.Services.GetRequiredService<LicenseService>().InitializeAsync();
            AppViewModel.Progress.Begin(ProgressCenter.Keys.LibraryLoading, ToolUtils.GetString("ProgressLoadingLibrary"));
            var initialSourceScan = sourcePlugins.WaitForInitialScanAsync(cancellationToken);
            var playbackRestoration = Task.Run(
                () => LoadCachedLibraryAsync(MusicDatabaseService, initialSourceScan, cancellationToken), cancellationToken);
            var libraryInitialization = Task.Run(async () =>
            {
                await playbackRestoration.ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
                diskCache.Start();
            }, cancellationToken);
            shutdown.RegisterCleanup(() => libraryInitialization);
            // 输出准备与许可和播放状态恢复并行，首曲和设置仍使用恢复后的状态。
            _engineInitialization = Task.Run(() => InitializePlaybackEngineAsync(
                ipcService, licenseInitialization, playbackRestoration, hostCancellationToken, lifecycle.StoppingToken));
            shutdown.RegisterCleanup(() => _engineInitialization ?? Task.CompletedTask);
            await Task.WhenAll(licenseInitialization, libraryInitialization).WaitAsync(cancellationToken);
            AppViewModel.Progress.Complete(ProgressCenter.Keys.LibraryLoading);
            // 入库点播沿用 Music + RemoteTrack 的持久化封面键，首次读取仍需要已注册的插件。
            if (AppViewModel.CurrentPlayingMusic is { Id: > 0, IsRemote: true } current &&
                current.Path?.StartsWith("online://", StringComparison.OrdinalIgnoreCase) == true)
                await initialSourceScan;
            await musicBrowseViewModel.LoadPlayStateToMusicBrowsePage();
            // 缓存和播放状态恢复完成后才允许监视器发布音乐库变化。
            var watcher = App.Services.GetRequiredService<LibraryWatcherService>();
            shutdown.RegisterStop(watcher.StopAsync);
            shutdown.RegisterCleanup(watcher.StopAsync);
            await watcher.StartAsync();
            cancellationToken.ThrowIfCancellationRequested();
            var analysis = App.Services.GetRequiredService<AudioAnalysis.AudioAnalysisService>();
            var analysisSettings = App.Services.GetRequiredService<WinUIMusicPlayer.ViewModel.Pages.AnalysisSettingsViewModel>();
            analysisSettings.Start(App.MainWindow.DispatcherQueue);
            shutdown.RegisterStop(analysisSettings.StopAsync);
            shutdown.RegisterStop(analysis.StopAsync);
            await analysis.StartAsync();
            cancellationToken.ThrowIfCancellationRequested();
            var enrichment = App.Services.GetRequiredService<LastFm.LastFmRecommendationService>();
            shutdown.RegisterStop(enrichment.StopAsync);
            enrichment.Start();
            remoteSyncPlayback.Start(App.MainWindow.DispatcherQueue);
            await remoteSync.StartAsync();
            await initialSourceScan;
            await remoteLibrary.StartConfiguredScansAsync();
            cancellationToken.ThrowIfCancellationRequested();
            logger.LogInformation("协议确认后核心启动完成：{ElapsedMs} ms", startup.ElapsedMilliseconds);
        }

        /// <summary>确认输出准备、许可和播放状态恢复后推送首曲及设置，在 UI 线程发布结果。</summary>
        private async Task InitializePlaybackEngineAsync(
            IpcService ipcService, Task licenseInitialization, Task playbackRestoration,
            CancellationToken hostCancellationToken, CancellationToken stoppingToken)
        {
            // Host.StartAsync 可能先完成。引擎任务自行保持退出订阅至首推结束。
            using var initializationCancellation = CancellationTokenSource.CreateLinkedTokenSource(hostCancellationToken, stoppingToken);
            var cancellationToken = initializationCancellation.Token;
            try
            {
                await Task.WhenAll(
                    ipcService.PrepareInitialOutputAsync(cancellationToken),
                    licenseInitialization.WaitAsync(cancellationToken),
                    playbackRestoration.WaitAsync(cancellationToken)).ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
                // 一次性外部文件已解析完成时（固定盘文件已入库为库内行），首推直接加载它，
                // 省去先加载恢复曲再切换的一次开销；解析未完成则照常推恢复曲，
                // 外部文件在引擎就绪后接替播放（OneShotPlaybackService 事件驱动派发）。
                var initialMusic = AppViewModel.CurrentPlayingMusic;
                if (App.Services.GetRequiredService<OneShotPlaybackService>().TryGetResolvedMusic() is { } oneShotMusic)
                    initialMusic = oneShotMusic;
                await ipcService.InitializeMusic(initialMusic);
                _engineInitialized = true;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { return; }
            catch (Exception ex)
            {
                // 连接失败时 InitializingAsync 已触发退出；此处仅记录，播放入口保持置灰。
                App.GetLogger<StartupCoordinator>().LogError(ex, "播放引擎初始化失败，播放入口保持不可用");
            }
            if (cancellationToken.IsCancellationRequested) return;
            await App.MainWindow.DispatcherQueue.EnqueueAsync(() =>
            {
                if (cancellationToken.IsCancellationRequested) return;
                // 连接阶段结束即移除进度层任务条目；入口可用性由 UpdatePlaybackEngineReady 汇总判定。
                AppViewModel.Progress.Complete(ProgressCenter.Keys.IpcConnecting);
                UpdatePlaybackEngineReady();
            });
            // 校正同步在首推中失败时才需要重试；此时 IPC 已连接，重试可达。
            if (_engineInitialized && ipcService.CorrectionSyncFailed)
                _ = ipcService.RetryStartupCorrectionsAsync();
        }

        /// <summary>播放引擎就绪 = 生命周期 Ready 且 IPC 已连接且首曲推送完成；主界面启用与引擎轨完成两处刷新。</summary>
        private void UpdatePlaybackEngineReady()
        {
            bool ready =
                _engineInitialized && App.Services.GetRequiredService<IpcService>().IsConnected &&
                App.Services.GetRequiredService<AppLifecycle>().IsReady;
            bool startTransitions = ready && !AppViewModel.IsPlaybackEngineReady;
            AppViewModel.IsPlaybackEngineReady = ready;
            if (startTransitions) App.Services.GetRequiredService<PlaybackCoordinator>().StartGapless();
        }

        // 由 App.OnLaunched 在 Host.StartAsync 完成后同步调用，无 await 的交互启用阶段。
        internal void EnableInteraction()
        {
            var appViewModel = App.Services.GetRequiredService<AppViewModel>();
            // 主界面已在启动早期注入（StartAsync 内），此处只迁移生命周期状态。
            App.Services.GetRequiredService<PlaybackCheckpointCoordinator>().Start(App.MainWindow);
            App.Services.GetRequiredService<AppLifecycle>().TransitionTo(AppPhase.Ready);
            _libraryAccess = App.Services.GetRequiredService<LibraryAccessViewModel>();
            _libraryAccess.Start(App.Services.GetRequiredService<AppLifecycle>().StoppingToken);
            // Ready 不再隐含 IPC 已连接：引擎初始化未完成时播放入口保持置灰，完成时由引擎轨再次刷新。
            UpdatePlaybackEngineReady();
            // 协议确认或曲库初始化期间已经断线时，等恢复曲目确定后再准备新连接。
            BeginAudioRecovery(App.Services.GetRequiredService<IpcService>(), App.Services.GetRequiredService<AppLifecycle>());
            App.Services.GetRequiredService<DesktopLyricsViewModel>().IsMainWindowShown =
                App.MainWindow.Visible;
            App.Services.GetRequiredService<AppState>().DesktopLyrics.IsMainWindowMinimized =
                App.MainWindow.AppWindow?.Presenter is Microsoft.UI.Windowing.OverlappedPresenter mainPresenter
                && mainPresenter.State == Microsoft.UI.Windowing.OverlappedPresenterState.Minimized;
            App.MainWindow.InitializeTaskbarHelper();
            var usb = App.Services.GetRequiredService<UsbDeviceService>();
            usb.StartWatching();
            App.Services.GetRequiredService<SystemMediaControlsService>().EnableControls();
            App.Services.GetRequiredService<ShutdownCoordinator>().RegisterCleanup(DesktopLyricsManager.Shutdown);
            DesktopLyricsManager.RestoreFromSettings();
            appViewModel.InitHotKeys();
            StartLibraryScan();
            // 更新日志改为后台弹出：不阻塞交互启用，关闭后才记录已读版本。
            if (!Program.BackgroundStartup) _ = CheckVersionUpdateAsync();
            App.GetLogger<StartupCoordinator>().LogInformation("启动完成，主界面与系统交互已启用");
        }

        private static async Task StartLastFmAsync(LastFm.LastFmService lastFm, ILogger logger, CancellationToken token)
        {
            try { await lastFm.StartAsync(); }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
            catch (Exception ex) { logger.LogWarning("Last.fm initialization failed: {Type}", ex.GetType().Name); }
        }

        private static async Task StartLlmSettingsAsync(LlmTranslationService llm, ILogger logger, CancellationToken token)
        {
            try { await llm.InitializeAsync(token); }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            catch (Exception ex) { logger.LogWarning("LLM settings warmup failed: {Type}", ex.GetType().Name); }
        }

        private static async Task WaitForContentLoadedAsync(FrameworkElement content, CancellationToken token)
        {
            if (content.IsLoaded) return;
            var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            void Loaded(object sender, RoutedEventArgs args) => completion.TrySetResult();
            content.Loaded += Loaded;
            try { await completion.Task.WaitAsync(token); }
            finally { content.Loaded -= Loaded; }
        }

        private async Task CheckVersionUpdateAsync()
        {
            try
            {
                string recordedVersion = await MusicDatabaseService.GetRecordedVersionAsync();
                string? currentVersion = AppViewModel.Version;
                if (!string.IsNullOrEmpty(currentVersion) && currentVersion != recordedVersion)
                {
                    string? notes = await ReadUpdateNotesAsync();
                    if (notes is not null)
                    {
                        var dialog = new View.SubView.UpdateHistoryDialog(
                            currentVersion, notes, "https://github.com/Johnwikix/Sincerus");
                        await dialog.ShowThemedAsync(App.MainWindow.Content.XamlRoot);
                    }
                    await MusicDatabaseService.SaveCurrentVersionAsync(currentVersion);
                }
            }
            catch (Exception ex)
            {
                var logger = App.GetLogger<StartupCoordinator>();
                logger.LogError(ex, $"CheckVersionUpdateAsync 检查版本更新时出错: {ex.Message}");
            }
        }

        private static async Task<string?> ReadUpdateNotesAsync()
        {
            try
            {
                StorageFile file = await StorageFile.GetFileFromApplicationUriAsync(
                    new Uri("ms-appx:///UpdateNotes.json"));
                string json = await FileIO.ReadTextAsync(file);
                var notes = JsonSerializer.Deserialize(json, UpdateNotesJsonContext.Default.UpdateNotes);
                if (notes is null) return null;
                return AppData.SystemLanguage == "zh" ? notes.ZhCN : notes.En;
            }
            catch
            {
                return null;
            }
        }

        private void StartLibraryScan()
        {
            if (_libraryScan is not null) return;
            var token = App.Services.GetRequiredService<AppLifecycle>().StoppingToken;
            // 退出先取消生命周期 token，再等待真实扫描结束，之后才释放视图和音频依赖。
            App.Services.GetRequiredService<ShutdownCoordinator>().RegisterCleanup(
                () => _libraryScan ?? Task.CompletedTask);
            AppViewModel.Progress.Begin(ProgressCenter.Keys.LibraryScanning, ToolUtils.GetString("ProgressScanning"));
            var progress = new Progress<int>(percent =>
            {
                if (!token.IsCancellationRequested)
                    AppViewModel.Progress.Report(ProgressCenter.Keys.LibraryScanning, percent);
            });
            _libraryScan = Task.Run(() => ScanLibraryAsync(token, progress));
        }

        private async Task ScanLibraryAsync(CancellationToken token, IProgress<int> progress)
        {
            var logger = App.GetLogger<StartupCoordinator>();
            try
            {
                using var lease = await LibraryOperationGate.EnterAsync(token);
                bool changed = false;
                try
                {
                    changed = await InitialFileScan.InitialScan(token, progress);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    // 中途失败无法排除已提交的批次，按有变更处理保守刷新。
                    changed = true;
                    throw;
                }
                finally
                {
                    // 无变更不刷新：避免启动时列表在数据未变的情况下被 Reset 二次重置（闪两次）。
                    // 失败也可能已提交部分批次；只刷新库，不重放启动状态或重建用户的播放队列。
                    if (!token.IsCancellationRequested && changed)
                        await MusicDatabaseService.PublishLibraryChangesAsync(token);
                }
                logger.LogInformation("启动后台音乐扫描完成，{Result}", changed ? "数据库有变更" : "数据库无变更");
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            catch (Exception ex)
            {
                logger.LogError(ex, "启动后台音乐扫描失败，保留已加载的音乐库");
            }
            finally
            {
                // ProgressCenter 自带 UI 线程转派，后台线程可直接收尾。
                AppViewModel.Progress.Complete(ProgressCenter.Keys.LibraryScanning);
            }
        }

        private static async Task LoadCachedLibraryAsync(MusicDatabaseService db, Task initialSourceScan, CancellationToken ct)
        {
            // 在占用曲库门之前等首扫，按当前插件版本恢复临时点播封面，避免先发布过期键。
            if (!initialSourceScan.IsCompletedSuccessfully && db.CurrentPlayState?.QueueOnlineItems is { } items &&
                Array.Exists(items, static item => !item.RequiresMetadataResolution && !string.IsNullOrWhiteSpace(item.CoverId)))
                await initialSourceScan;
            using var lease = await LibraryOperationGate.EnterAsync(ct);
            await db.LoadStartupLibraryAsync(ct);
        }
    }
}
