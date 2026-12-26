using Microsoft.Win32.SafeHandles;
using System.Runtime.InteropServices;
using System.Text.Json;
using WinUIMusicPlayer.Services;
using WinUIMusicPlayer.Services.Automation;

namespace Sincerus.Cli;

internal static partial class Commands
{
    private static async Task<Reply> ExecuteAppAsync(Query query, string mode, CancellationToken caller)
    {
        var options = query.Control;
        bool status = options?.Command == "app status";
        bool quit = options?.Command == "app quit";
        bool launch = query.Playback?.Launch == true;
        if (mode == "offline" && !status) return new(launch ? "invalid_arguments" : "online_required");
        var description = AutomationCommands.Describe(query);
        string local = AutomationIdentity.Local;
        var grant = AutomationIdentity.Load(local);
        if (grant == null || grant.PackageFamily != AutomationIdentity.Family) return new("access_denied");
        AutomationCommands.Authorize(description, grant);
        var location = LibraryLocation.ForUser(local);
        bool started = false, accepted = false;
        int? pid = null;
        long? instance = null;
        int waitMs = options?.WaitMs ?? 15000;
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(caller);
        budget.CancelAfter(waitMs);
        var token = budget.Token;
        var last = new AppControlResult("unknown");
        var check = new Query("control", Control: new("app status"));
        var probe = JsonSerializer.SerializeToUtf8Bytes(check, AutomationJson.Default.Query);
        FileStream? startupLock = null;
        SafeProcessHandle? child = null;

        Reply Result(string code, string route = "online") =>
            new(code, Route: route, App: status ? last : quit ? last with { Accepted = accepted, Exited = last.State == "stopped" }
                : last with { Started = started, AlreadyRunning = !started && pid.HasValue, Ready = last.AutomationReady });
        void VerifyGrant()
        {
            token.ThrowIfCancellationRequested();
            if (grant != AutomationIdentity.Load(local)) throw new UnauthorizedAccessException();
            AutomationCommands.Authorize(description, grant);
        }

        try
        {
            while (true)
            {
                VerifyGrant();
                var marker = ControlSession.Read();
                if (marker is { } running)
                {
                    if (running.Pid == 0) return Result(status ? "ok" : "not_ready", "offline");
                    if (instance.HasValue && (running.Pid != pid || running.Start != instance))
                        return Result("state_conflict");
                    pid = running.Pid;
                    instance = running.Start;
                    last = new(running.State, RequiresInteraction: running.Interaction);
                    startupLock?.Dispose();
                    startupLock = null;
                }

                if (marker is { State: "ready" } && mode != "offline")
                {
                    var ready = await RequestAsync(false, probe, token);
                    if (ready is { Code: not "ok" }) return ready with { Route = "online" };
                    if (ready?.App is { } current)
                    {
                        last = current;
                        if (status) return Result("ok");
                        if (quit)
                        {
                            VerifyGrant();
                            var close = query with { Control = options! with { ExpectedStart = instance } };
                            var result = await RequestAsync(true, JsonSerializer.SerializeToUtf8Bytes(close, AutomationJson.Default.Query), token);
                            if (result?.App?.Accepted != true) return (result ?? new Reply("not_ready")) with { Route = "online" };
                            accepted = true;
                            last = result.App;
                        }
                        else if (current.AutomationReady && (!launch || current.EngineReady))
                        {
                            VerifyGrant();
                            if (!launch) return Result("ok");
                            // There is no queued launch task in the player. Only this call sends a playback frame.
                            var action = query with { Playback = query.Playback! with { ExpectedStart = instance } };
                            var payload = JsonSerializer.SerializeToUtf8Bytes(action, AutomationJson.Default.Query);
                            token.ThrowIfCancellationRequested();
                            var playback = await RequestAsync(true, payload, token);
                            return (playback ?? new Reply("not_ready")) with { Route = "online" };
                        }
                    }
                }

                if (accepted || quit && marker is { State: "stopping" })
                {
                    while (ControlSession.Read() is { } closing)
                    {
                        if (closing.Start != instance || closing.Pid != pid) return Result("state_conflict");
                        await Task.Delay(60, token);
                    }
                    // The old process is gone. Confirm it relinquished its library as well.
                    while (true)
                    {
                        token.ThrowIfCancellationRequested();
                        using var released = LibraryOwnership.TryAcquireOffline(location);
                        if (released != null) break;
                        await Task.Delay(60, token);
                    }
                    last = new("stopped");
                    return Result("ok");
                }

                if (mode == "online") return Result("not_ready");
                if (marker != null)
                {
                    if (status) return Result("ok", "offline");
                    if (last.RequiresInteraction || last.State == "stopping") return Result("not_ready");
                }
                else if (started || instance.HasValue)
                {
                    if (instance.HasValue || child != null && WaitForSingleObject(child, 0) == 0)
                    {
                        last = new("unknown", RequiresInteraction: true);
                        return Result("not_ready");
                    }
                }
                else
                {
                    if (!status && !quit && startupLock == null)
                    {
                        string path = Path.Combine(local, "LibraryAutomation", "launch.lock");
                        LibraryLocation.IsLocalFile(path, local);
                        try { startupLock = new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
                        catch (IOException ex) when ((ex.HResult & 0xffff) == 32) { await Task.Delay(60, token); }
                        continue;
                    }
                    using (var lease = LibraryOwnership.TryAcquireOffline(location))
                    {
                        if (lease == null) return Result(status ? "ok" : "owner_busy", "offline");
                        _ = Provider.Value;
                        LibraryProbe.WithDatabase(lease.ActivePath, (db, _) =>
                        {
                            new LibraryReader(new Query("status"), grant).CheckAccess(db);
                            return true;
                        }, expected: grant);
                    }
                    VerifyGrant();
                    if (ControlSession.Read() != null) continue;
                    last = new("stopped");
                    if (status || quit) return Result("ok", "offline");
                    child = StartPlayer(launch || options?.Background == true);
                    if (child == null) return Result("not_ready");
                    started = true;
                    last = new("starting");
                }
                await Task.Delay(75, token);
            }
        }
        catch (OperationCanceledException) when (!caller.IsCancellationRequested) { return Result("timeout"); }
        catch (InvalidDataException error) when (error.Message is "recovery_required" or "upgrade_required" or "migration_incomplete")
        {
            last = new("unknown", RequiresInteraction: true);
            return Result(error.Message, "offline");
        }
        finally
        {
            startupLock?.Dispose();
            child?.Dispose();
        }
    }

    // Process.Start on Windows can pass inheritable CLI/MCP pipes through to the player.
    // These pipes must reach EOF on CLI exit, even if the player runs for hours.
    private static unsafe SafeProcessHandle? StartPlayer(bool background)
    {
        const uint CreateNoWindow = 0x08000000;
        const uint UseStdHandles = 0x100;
        var startup = new StartupInfo { Size = (uint)sizeof(StartupInfo), Flags = UseStdHandles };
        string exe = Path.Combine(AppContext.BaseDirectory, "Sincerus.exe");
        string option = background ? ControlSession.Background : ControlSession.Foreground;
        var command = $"\"{exe}\" {option}\0".ToCharArray();
        fixed (char* buffer = command)
        {
            if (!CreateProcessW(exe, buffer, 0, 0, 0, CreateNoWindow, 0, AppContext.BaseDirectory,
                    ref startup, out var process)) return null;
            CloseHandle(process.Thread);
            return new SafeProcessHandle(process.Process, ownsHandle: true);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct StartupInfo
    {
        public uint Size;
        public nint Reserved, Desktop, Title;
        public uint X, Y, Width, Height, ConsoleWidth, ConsoleHeight, Fill, Flags;
        public ushort Show, ReservedSize;
        public nint ReservedBytes, Input, Output, Error;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessInfo
    {
        public nint Process, Thread;
        public uint Pid, Tid;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern unsafe bool CreateProcessW(string application, char* command, nint processAttributes,
        nint threadAttributes, int inheritHandles, uint flags, nint environment, string directory,
        ref StartupInfo startup, out ProcessInfo process);

    [DllImport("kernel32.dll")]
    private static extern bool CloseHandle(nint handle);

    [DllImport("kernel32.dll")]
    private static extern uint WaitForSingleObject(SafeProcessHandle handle, uint milliseconds);
}
