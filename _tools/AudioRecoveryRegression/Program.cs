using System.Collections.Concurrent;
using BassPlayerIpc.Shared;
using Microsoft.Extensions.DependencyInjection;
using WinUIMusicPlayer.Services;

Environment.SetEnvironmentVariable("ORIGINALSOUND_IPC_SCOPE", "recovery-" + Guid.NewGuid().ToString("N"));
using var ui = new UiContext();
SynchronizationContext.SetSynchronizationContext(ui);
var suite = RunAsync();
ui.Pump(suite);
suite.GetAwaiter().GetResult();

static async Task RunAsync()
{
    var clock = new PlaybackPresentationClock();
    clock.SetPaused(true);
    var outgoing = new ProgressSnapshot(72000, 1, 61_000, 90_000, 5000, true, PlaybackId: 7);
    clock.Apply(outgoing);
    Check(clock.GetInterruptedPosition(7) == 61_000 && clock.GetInterruptedPosition(8) == 0);
    clock.Confirmed.MarkPlaybackEnded(90_000);
    Check(clock.GetInterruptedPosition(7) == 0);
    clock.ResetConnection();
    clock.RememberRestoredPosition(8, 61_000);
    Check(clock.GetInterruptedPosition(8) == 61_000 && clock.GetInterruptedPosition(7) == 0);
    clock.Apply(outgoing with { Revision = 1, CurrentMs = 250 });
    Check(clock.GetInterruptedPosition(7) == 250 && clock.GetInterruptedPosition(8) == 0);
    Check(clock.ReadAt(5000) == (250, 90_000));
    Console.WriteLine("PASS fresh revision and reused epoch after ended track");

    foreach (string scenario in new[] { "state EOF", "command EOF", "shutdown", "exit during reconnect",
        "mismatched replacement", "before ready", "ready callback EOF", "stopped", "stop during restart", "stop during preparation" })
    {
        var lifecycle = new AppLifecycle();
        lifecycle.TransitionTo(AppPhase.Initializing);
        if (scenario != "before ready") lifecycle.TransitionTo(AppPhase.Ready);
        var shutdown = new ShutdownCoordinator(lifecycle, App.GetLogger<ShutdownCoordinator>());
        var startup = new StartupCoordinator();
        var ipc = new IpcService(lifecycle);
        await using var first = new Peer();
        Peer? replacement = null;
        var playback = new PlaybackCoordinator();
        if (scenario == "stopped") playback.StopPendingSelection();
        if (scenario == "stop during preparation") ipc.DuringPreparation = playback.StopPendingSelection;
        var process = new AudioProcessService(async token =>
        {
            await first.DisposeAsync();
            if (scenario == "stop during restart") playback.StopPendingSelection();
            if (scenario != "exit during reconnect")
                replacement = new Peer(scenario == "mismatched replacement");
        });
        using var services = new ServiceCollection().AddSingleton(process).AddSingleton(playback)
            .AddSingleton<RemotePlaybackService>().AddSingleton<PlaybackProgressService>().BuildServiceProvider();
        App.Services = services;
        startup.Start(ipc, lifecycle, shutdown);
        if (scenario == "ready callback EOF")
            startup.OnReady = () =>
            {
                // Force EOF before the UI callback returns and before Recovery.IsCompleted.
                replacement!.BreakStateAsync().GetAwaiter().GetResult();
                Check(SpinWait.SpinUntil(() => ipc.HasDisconnected, TimeSpan.FromSeconds(3)));
            };
        try
        {
            await ipc.InitializingAsync();
            await Until(() => ipc.HasProgress);
            if (scenario == "shutdown") await shutdown.ShutdownAsync();
            if (scenario == "command EOF")
            {
                await first.BreakCommandAsync();
                Check(await ipc.ToggleAsync() == MessageTypeId.Failed);
            }
            else await first.BreakStateAsync();
            if (scenario == "before ready")
            {
                await Until(() => ipc.HasDisconnected);
                await Task.Yield();
                Check(process.Restarts == 0);
                startup.Ready(ipc, lifecycle);
            }
            if (scenario == "shutdown")
            {
                await Until(() => !ipc.IsConnected);
                Check(process.Restarts == 0);
            }
            else
            {
                await Until(() => process.Restarts == 1);
                if (scenario == "exit during reconnect") await shutdown.ShutdownAsync();
                await startup.Recovery.WaitAsync(TimeSpan.FromSeconds(5));
                var view = startup.AppViewModel;
                if (scenario == "exit during reconnect")
                    Check(!ipc.IsConnected && !view.InfoBarIsOpen);
                else if (scenario is "mismatched replacement" or "ready callback EOF")
                {
                    await Until(() => view.InfoBarIsOpen);
                    Check(!ipc.IsConnected && !view.IsPlaybackEngineReady && process.Stops == 1 && process.Restarts == 1);
                }
                else
                {
                    await Until(() => ipc.HasProgress);
                    bool stopped = scenario is "stopped" or "stop during restart" or "stop during preparation";
                    Check(view.IsPlaybackEngineReady && !view.IsPlaying);
                    Check(ipc.PreparedPausedSession == (!stopped || scenario == "stop during preparation"));
                    Check(playback.RestoredId == (stopped ? null : 42L));
                    Check(playback.IsStopped == stopped);
                    Check(services.GetRequiredService<PlaybackProgressService>().Remembered == (stopped ? 0 : 1200));
                    Check(replacement!.Toggles == 0);
                    // A request on the same command pipe drains the recovery seek, even if no progress frame arrives.
                    Check(await ipc.ToggleAsync() == MessageTypeId.Success);
                    Check(replacement.Seeks == (stopped ? 0 : 1));
                    Check(replacement.LastSeek.SeekId == 0 && replacement.LastSeek.PositionMs == (stopped ? 0 : 1200));
                    Check(await ipc.ToggleAsync() == MessageTypeId.Success && replacement.Toggles == 2);
                    await replacement.BreakStateAsync();
                    await Until(() => view.InfoBarIsOpen);
                    Check(!ipc.IsConnected && !view.IsPlaybackEngineReady && process.Restarts == 1 && process.Stops == 1);
                }
            }
            Check(!ipc.ShutdownRequested);
            Console.WriteLine("PASS " + scenario);
        }
        finally
        {
            await shutdown.ShutdownAsync();
            await ipc.StopAsync();
            if (replacement is not null) await replacement.DisposeAsync();
        }
    }
}

static async Task Until(Func<bool> ready)
{
    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
    while (!ready()) await Task.Delay(5, timeout.Token);
}

static void Check(bool value, [System.Runtime.CompilerServices.CallerArgumentExpression(nameof(value))] string? expression = null)
{
    if (!value) throw new Exception(expression);
}

sealed class UiContext : SynchronizationContext, IDisposable
{
    private readonly BlockingCollection<Action> _queue = new();
    public override void Post(SendOrPostCallback callback, object? state) => _queue.Add(() => callback(state));
    public void Pump(Task suite)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        while (!suite.IsCompleted) _queue.Take(timeout.Token)();
    }
    public void Dispose() => _queue.Dispose();
}

sealed class Peer : IAsyncDisposable
{
    private readonly CancellationTokenSource _stopState = new();
    private readonly CancellationTokenSource _stopCommands = new();
    private readonly PipeStateServer _state = new();
    private readonly Task _commands, _states;
    private bool _disposed;
    public int Toggles;
    public int Seeks;
    public ChangePositionRequest LastSeek;

    public Peer(bool mismatch = false)
    {
        var id = Guid.NewGuid();
        _commands = new PipeCommandServer(IpcConstants.ControlPipeName, id, (command, payload) =>
        {
            if (command == CommandId.ChangePosition)
            {
                LastSeek = BinarySerializer.ReadChangePositionRequest(payload);
                Interlocked.Increment(ref Seeks);
            }
            if (command == CommandId.PlayButton) Interlocked.Increment(ref Toggles);
            return new(MessageTypeId.Success, ReadOnlyMemory<byte>.Empty);
        }).RunAsync(_stopCommands.Token, singleSession: true);
        _states = _state.RunAsync(IpcConstants.StatePipeName, mismatch ? Guid.NewGuid() : id, _stopState.Token);
        _state.PublishProgress(new(0, 1, 1200, 4000, System.Diagnostics.Stopwatch.GetTimestamp(), false, PlaybackId: 42));
    }

    public Task BreakStateAsync() => CloseAsync(_states, _stopState);
    public Task BreakCommandAsync() => CloseAsync(_commands, _stopCommands);
    private static async Task CloseAsync(Task task, CancellationTokenSource stop)
    {
        stop.Cancel();
        try { await task.ConfigureAwait(false); }
        catch (Exception ex) when (ex is OperationCanceledException or IOException or ObjectDisposedException) { }
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        await Task.WhenAll(BreakStateAsync(), BreakCommandAsync());
        _state.Dispose();
        _stopState.Dispose();
        _stopCommands.Dispose();
    }
}
