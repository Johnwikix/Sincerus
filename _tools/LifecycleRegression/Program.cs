using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using WinUIMusicPlayer.Services;
using WinUIMusicPlayer.ViewModel;

static void Check(bool value, string message) { if (!value) throw new Exception(message); }
foreach (bool ready in new[] { false, true })
{
    var lifecycle = new AppLifecycle();
    lifecycle.TransitionTo(AppPhase.WaitingForAgreement);
    if (ready) { lifecycle.TransitionTo(AppPhase.Initializing); lifecycle.TransitionTo(AppPhase.Ready); }
    var order = new List<string>();
    var shutdown = new ShutdownCoordinator(lifecycle, NullLogger<ShutdownCoordinator>.Instance);
    shutdown.RegisterLibraryClose(drained =>
    {
        order.Add(drained ? "released" : "retained");
        return Task.CompletedTask;
    });
    shutdown.RegisterCleanup(() => order.Add("window"));
    shutdown.RegisterCleanup(() => { order.Add("audio"); throw new IOException("cleanup failure"); });
    shutdown.RegisterSave(() => { order.Add("save"); return Task.CompletedTask; });
    var hold = new TaskCompletionSource();
    if (ready) shutdown.HostStarted(async () => { order.Add("host"); await hold.Task; });
    Task<bool> exiting = shutdown.ShutdownAsync();
    Check(!await shutdown.ShutdownAsync(), "Repeated shutdown must not repeat work");
    hold.SetResult();
    Check(await exiting, "First caller owns shutdown");
    Check(lifecycle.StoppingToken.IsCancellationRequested, "Exit must cancel in-flight startup waits");
    Check(string.Join(',', order) == (ready ? "save,host,audio,window,retained" : "audio,window,retained"), "Shutdown ordering or early persistence is wrong");
    try { lifecycle.TransitionTo(AppPhase.Ready); throw new Exception("Shutdown resurrected"); }
    catch (OperationCanceledException) { }
    bool lateDisposed = false;
    shutdown.RegisterCleanup(() => lateDisposed = true);
    Check(lateDisposed, "Late-created resource leaked after shutdown drained");
}
Console.WriteLine("PASS: early exit skips persistence/host; ready exit saves once; failure does not skip cleanup; stopping cannot become ready.");

foreach (bool ready in new[] { false, true })
{
    var lifecycle = new AppLifecycle();
    lifecycle.TransitionTo(AppPhase.Initializing);
    if (ready) lifecycle.TransitionTo(AppPhase.Ready);
    var shutdown = new ShutdownCoordinator(lifecycle, NullLogger<ShutdownCoordinator>.Instance);
    var drained = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var order = new List<string>();
    shutdown.RegisterLibraryClose(clean =>
    {
        order.Add(clean ? "release" : "retain");
        return Task.CompletedTask;
    });
    shutdown.RegisterStop(() => { order.Add("stop"); return Task.CompletedTask; });
    shutdown.RegisterSave(() => { order.Add("save"); return Task.CompletedTask; });
    if (ready) shutdown.HostStarted(() => { order.Add("host"); return Task.CompletedTask; });
    shutdown.RegisterCleanup(async () =>
    {
        await drained.Task;
        order.Add("drained");
    });
    var exit = shutdown.ShutdownAsync();
    Check(!exit.IsCompleted && !order.Contains("release"), "Library released while cleanup was in flight");
    drained.SetResult();
    Check(await exit, "Library shutdown did not complete");
    Check(!await shutdown.ShutdownAsync(), "Library closed twice");
    Check(string.Join(',', order) == (ready ? "stop,save,host,drained,release" : "stop,drained,release"),
        "Library must close after all producers, final saves and cleanup");
}
Console.WriteLine("PASS: normal and early exit release the library once after cleanup drains.");

foreach (bool failCancellation in new[] { true, false })
{
    var lifecycle = new AppLifecycle();
    lifecycle.TransitionTo(AppPhase.Initializing);
    lifecycle.TransitionTo(AppPhase.Ready);
    bool stoppingNotified = false;
    if (!failCancellation)
        lifecycle.Changed += (_, _) => throw new IOException("Subscriber failed");
    lifecycle.Changed += (_, _) => stoppingNotified = lifecycle.Phase == AppPhase.Stopping;
    using var registration = lifecycle.StoppingToken.Register(() =>
    {
        if (failCancellation) throw new IOException("Cancellation callback failed");
    });
    var shutdown = new ShutdownCoordinator(lifecycle, NullLogger<ShutdownCoordinator>.Instance);
    var order = new List<string>();
    shutdown.RegisterSave(() => { order.Add("save"); return Task.CompletedTask; });
    shutdown.HostStarted(() => { order.Add("host"); return Task.CompletedTask; });
    shutdown.RegisterCleanup(() => order.Add("cleanup"));
    Check(await shutdown.ShutdownAsync(), "Notification failure lost shutdown ownership");
    Check(stoppingNotified, "Cancellation failure skipped stopping notification");
    Check(string.Join(',', order) == "save,host,cleanup", "Notification failure skipped shutdown stages");
    Check(!await shutdown.ShutdownAsync(), "Notification failure allowed repeated cleanup");
}
Console.WriteLine("PASS: throwing cancellation callbacks and lifecycle subscribers cannot strand shutdown.");

// 插件首扫在远端消费者构造前启动；中途失败也要等待底层退出，消费者失败不能跳过提供者。
foreach (bool ready in new[] { false, true })
{
    var lifecycle = new AppLifecycle();
    lifecycle.TransitionTo(AppPhase.Initializing);
    var shutdown = new ShutdownCoordinator(lifecycle, NullLogger<ShutdownCoordinator>.Instance);
    var order = new List<string>();
    var drain = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    shutdown.RegisterProviderStop(async () =>
    {
        order.Add("plugin");
        await drain.Task;
        order.Add("drained");
    });
    if (ready)
    {
        shutdown.RegisterProviderStop(() => { order.Add("discovery"); throw new IOException("stop failure"); });
        shutdown.RegisterStop(() => { order.Add("consumer"); return Task.CompletedTask; });
        lifecycle.TransitionTo(AppPhase.Ready);
    }
    else lifecycle.TransitionTo(AppPhase.Failed);
    shutdown.RegisterSave(() => { order.Add("save"); return Task.CompletedTask; });
    shutdown.RegisterCleanup(() => order.Add("cleanup"));
    var exit = shutdown.ShutdownAsync();
    Check(!exit.IsCompleted && order[^1] == "plugin", "Plugin drain must be awaited even during startup failure");
    drain.SetResult();
    Check(await exit && !await shutdown.ShutdownAsync(), "Provider shutdown must have one owner");
    Check(string.Join(',', order) == (ready ? "consumer,discovery,plugin,drained,save,cleanup" : "plugin,drained,cleanup"),
        "Source providers must outlive consumers, but stop before final save");
}
Console.WriteLine("PASS: startup failure and normal shutdown drain plugin providers once after their consumers.");

var life = new AppLifecycle();
var state = new AppViewModel { CurrentPlayingMusic = new(1), CurrentPlayingList = [new(1), new(2)] };
int created = 0;
using var services = new ServiceCollection().AddSingleton(state)
    .AddSingleton(sp => { created++; return new BassPlayerCommandService(state); })
    .AddSingleton<RemotePlaybackService>().AddSingleton<ShellService>()
    .AddSingleton<WinUIMusicPlayer.View.MainPage>().AddSingleton<MusicBrowseViewModel>().AddSingleton<PlaybackCoordinator>().BuildServiceProvider();
WinUIMusicPlayer.App.Services = services;
using var commands = new PlaybackCommands(life, state, services);
using var tray = new TrayViewModel(life, state, new WinUIMusicPlayer.DesktopLyrics.DesktopLyricsViewModel(), commands,
    services.GetRequiredService<ShellService>());
Check(!tray.OpenSettingsCommand.CanExecute(null) && !tray.ToggleDesktopLyricsCommand.CanExecute(null) && !tray.ToggleFavoriteCommand.CanExecute(null), "Tray bypassed startup availability");
tray.OpenSettingsCommand.Execute(null); tray.ToggleDesktopLyricsCommand.Execute(null); tray.ToggleFavoriteCommand.Execute(null);
Check(!tray.DesktopLyrics.IsEnabled && !state.CurrentPlayingMusic!.IsFavorite, "Disabled tray action mutated state");
tray.ShowWindowCommand.Execute(null); await tray.ExitCommand.ExecuteAsync(null);
Check(WinUIMusicPlayer.App.MainWindow.Visible && WinUIMusicPlayer.App.Exits == 1, "Show/exit must be usable before readiness");
Check(created == 0, "Constructing command surface must not resolve playback backend");
await commands.ToggleCommand.ExecuteAsync(null); commands.NextCommand.Execute(null); commands.SeekCommand.Execute(50L);
Check(created == 0 && !commands.ToggleCommand.CanExecute(null), "Commands bypassed startup guard");
life.TransitionTo(AppPhase.Initializing); life.TransitionTo(AppPhase.Ready);
// 引擎轨完成（IPC 连接 + 首曲推送）：模拟 StartupCoordinator.UpdatePlaybackEngineReady 置位。
state.IsPlaybackEngineReady = true;
Check(tray.IsReady && tray.OpenSettingsCommand.CanExecute(null) && tray.ToggleFavoriteCommand.CanExecute(null), "Ready transition did not enable tray");
int favChanges = 0, favCanExecChanges = 0;
tray.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(TrayViewModel.IsCurrentFavorite)) favChanges++; };
tray.ToggleFavoriteCommand.CanExecuteChanged += (_, _) => favCanExecChanges++;
tray.ToggleFavoriteCommand.Execute(null);
Check(state.CurrentPlayingMusic.IsFavorite && tray.IsCurrentFavorite && favChanges > 0, "Tray favorite did not toggle current track on");
tray.ToggleFavoriteCommand.Execute(null);
Check(!state.CurrentPlayingMusic.IsFavorite && !tray.IsCurrentFavorite, "Tray favorite did not toggle current track off");
var prevTrack = state.CurrentPlayingMusic;
var previewTrack = new WinUIMusicPlayer.Model.Music(99) { IsFavorite = true };
state.TransitionMusic = previewTrack;
Check(tray.IsCurrentFavorite && tray.ToggleFavoriteCommand.CanExecute(null), "Tray did not reflect preview track favorite state");
var missingUnsaved = new WinUIMusicPlayer.Model.Music(0) { IsMissing = true };
state.TransitionMusic = missingUnsaved;
Check(!tray.IsCurrentFavorite && !tray.ToggleFavoriteCommand.CanExecute(null) && favCanExecChanges > 0, "Tray allowed favoriting missing unpersisted track");
missingUnsaved.IsMissing = false;
Check(tray.ToggleFavoriteCommand.CanExecute(null), "Tray did not refresh favorite availability on IsMissing change");
state.TransitionMusic = null;
Check(!tray.IsCurrentFavorite && ReferenceEquals(state.DisplayedPlaybackMusic, prevTrack), "Tray did not restore track after clearing preview");
state.CurrentPlayingMusic = null;
Check(!tray.IsCurrentFavorite && !tray.ToggleFavoriteCommand.CanExecute(null), "Tray favorite stayed enabled/favorited when track became null");
state.CurrentPlayingMusic = prevTrack;
Check(tray.ToggleFavoriteCommand.CanExecute(null), "Tray favorite did not re-enable after restoring track");
tray.OpenSettingsCommand.Execute(null);
Check(services.GetRequiredService<WinUIMusicPlayer.View.MainPage>().SettingsOpened == 1, "Tray settings executed before ready or failed afterwards");
await commands.PlayCommand.ExecuteAsync(null);
var player = services.GetRequiredService<BassPlayerCommandService>();
await commands.PlayCommand.ExecuteAsync(null);
Check(player.Toggles == 1, "Explicit Play toggled an already playing track");
await commands.PauseCommand.ExecuteAsync(null); await commands.PauseCommand.ExecuteAsync(null);
Check(player.Toggles == 2, "Explicit Pause toggled a paused track");
player.Pending = new TaskCompletionSource();
var playing = commands.PlayCommand.ExecuteAsync(null);
await commands.ToggleCommand.ExecuteAsync(null);
Check(player.Toggles == 3, "Multiple input surfaces sent concurrent toggles");
player.Pending.SetResult(); await playing; player.Pending = null;
await commands.PreviousCommand.ExecuteAsync(null);
Check(services.GetRequiredService<MusicBrowseViewModel>().LastPlayed?.Id == 2, "Previous track wrap changed");
commands.SeekCommand.Execute(-10L); Check(player.Position == 0, "Seek guard/clamp failed");
state.CanSeekDisplayedPlayback = false;
Check(!commands.SeekCommand.CanExecute(500L), "Seek remained available while the new track was only a preview");
commands.SeekCommand.Execute(500L);
Check(player.Position == 0, "Seek reached the outgoing track while the displayed track was a preview");
state.CanSeekDisplayedPlayback = true;
Check(commands.SeekCommand.CanExecute(500L), "Seek did not become available after clearing the preview");
int availabilityChanges = 0;
commands.NextCommand.CanExecuteChanged += (_, _) => availabilityChanges++;
state.CurrentPlayingList.Clear();
Check(!commands.NextCommand.CanExecute(null) && availabilityChanges > 0, "Collection edits did not update command availability");
state.CurrentPlayingList.Add(new(1));
life.TryBeginExit(out _); commands.NextCommand.Execute(null); await commands.ToggleCommand.ExecuteAsync(null);
Check(!tray.IsReady && !tray.OpenSettingsCommand.CanExecute(null) && !tray.ToggleFavoriteCommand.CanExecute(null), "Tray did not disable during exit");
bool favBeforeExit = state.CurrentPlayingMusic!.IsFavorite;
tray.ToggleFavoriteCommand.Execute(null);
Check(state.CurrentPlayingMusic.IsFavorite == favBeforeExit, "Tray favorite mutated state during exit");
int favChangesBeforeDispose = favChanges;
tray.Dispose();
tray.Dispose();
state.CurrentPlayingMusic.IsFavorite = !favBeforeExit;
state.TransitionMusic = new WinUIMusicPlayer.Model.Music(100) { IsFavorite = true };
state.TransitionMusic = null;
state.CurrentPlayingMusic.IsFavorite = favBeforeExit;
Check(favChanges == favChangesBeforeDispose, "Disposed TrayViewModel still raised IsCurrentFavorite notifications");
Check(player.NextCalls == 0 && player.Toggles == 3, "Commands reached backend after shutdown");
Console.WriteLine("PASS: lazy backend, shared startup/shutdown gate, explicit Play/Pause, concurrent inputs and previous-track wrap.");

string directory = Path.Combine(Path.GetTempPath(), "music-watcher-test-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(directory);
var database = new MusicDatabaseService { Folders = [new(directory)] };
var watcher = new LibraryWatcherService(database, state, NullLogger<LibraryWatcherService>.Instance);
try
{
    Check(database.Reads == 0, "Watcher constructor performed IO");
    await watcher.StartAsync(); await watcher.StartAsync();
    Check(database.Reads == 1, "Repeated startup created duplicate watchers");
    await File.WriteAllTextAsync(Path.Combine(directory, "cover.txt"), "unrelated");
    await Task.Delay(1200);
    Check(AutoRescanService.Scans == 0, "Unrelated file reached the scan consumer");
    await File.WriteAllTextAsync(Path.Combine(directory, "track.mp3"), "changed");
    for (int i = 0; i < 60 && AutoRescanService.Scans == 0; i++) await Task.Delay(50);
    Check(AutoRescanService.Scans > 0, "Real filesystem change did not reach scan consumer");
    await watcher.StopAsync(); await watcher.StopAsync();
    int scans = AutoRescanService.Scans;
    await File.WriteAllTextAsync(Path.Combine(directory, "track.mp3"), "after shutdown");
    await Task.Delay(1200);
    Check(AutoRescanService.Scans == scans, "Watcher continued scanning after stop");
}
finally { await watcher.StopAsync(); Directory.Delete(directory, true); }
Console.WriteLine("PASS: no constructor IO, idempotent watcher start/stop, real file events, no scanning after stop.");
await ReviewRegression.RunAsync();
