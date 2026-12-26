using SQLite;
using WinUIMusicPlayer.Services;

internal static class PlayerSessionChecks
{
    internal static async Task RunAsync(string root, Action<bool, string> check)
    {
        string preferred = Path.Combine(root, "session", "文档");
        string local = Path.Combine(root, "session", "LocalState");
        var location = new LibraryLocation(preferred, local);
        check(location.FindActive(requireUnique: true) is null && !Directory.Exists(preferred) && !Directory.Exists(local),
            "path probing does not create a database or directories");

        string gatePath = Path.Combine(local, "LibraryAutomation", "player.gate");
        Directory.CreateDirectory(Path.GetDirectoryName(gatePath)!);
        using (File.Open(gatePath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.ReadWrite))
            check(!LibraryOwnership.IsPlayerWaiting(location), "another offline probe is not a player handoff");

        var session = new PlayerLibrarySession();
        using var stopping = new CancellationTokenSource();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var opening = session.OpenAsync(location, async (db, _) =>
        {
            await db.ExecuteAsync("CREATE TABLE Example(Id INTEGER PRIMARY KEY)");
            entered.SetResult();
            await finish.Task;
            await db.ExecuteAsync("INSERT INTO Example VALUES(1)");
        }, FailBackup, Fail, Fail, stopping.Token);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        check(LibraryOwnership.IsPlayerWaiting(location), "player signals offline workers before opening");
        stopping.Cancel();
        var closing = session.CloseAsync(drained: true);
        try
        {
            check(!closing.IsCompleted && ReferenceEquals(closing, session.CloseAsync(true)),
                "close waits for actual initialization and is idempotent");
            using var busy = LibraryOwnership.TryAcquireOffline(location);
            check(busy is null, "offline owner blocked while startup is draining");
        }
        finally { finish.TrySetResult(); }
        await opening;
        await closing.WaitAsync(TimeSpan.FromSeconds(10));
        using (var offline = LibraryOwnership.TryAcquireOffline(location)!)
        {
            using var db = new SQLiteConnection(offline.ActivePath, SQLiteOpenFlags.ReadOnly);
            check(db.ExecuteScalar<int>("SELECT count(*) FROM Example") == 1, "committed data visible after handoff");
            var waiting = new PlayerLibrarySession();
            using var cancel = new CancellationTokenSource();
            var pending = waiting.OpenAsync(location, (_, _) => Task.CompletedTask, FailBackup, Fail, Fail, cancel.Token);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(4));
            while (!GateHeld(local)) await Task.Delay(10, timeout.Token);
            cancel.Cancel();
            try { await pending; throw new InvalidOperationException("Expected cancellation"); }
            catch (OperationCanceledException) { }
            await waiting.CloseAsync(true);
            check(!GateHeld(local), "cancelling an owner wait releases player priority");
        }

        var failed = new PlayerLibrarySession();
        try
        {
            await failed.OpenAsync(location, (_, _) => throw new InvalidOperationException("injected"),
                FailBackup, Fail, Fail, CancellationToken.None);
            throw new InvalidOperationException("Expected failed initialization");
        }
        catch (InvalidOperationException ex) when (ex.Message == "injected") { }
        await failed.CloseAsync(true);
        using var afterFailure = LibraryOwnership.TryAcquireOffline(location);
        check(afterFailure is not null, "failed initialization closes and releases ownership");

        static void FailBackup(string path) => throw new InvalidOperationException(path);
        static void Fail(Exception ex) => throw ex;
        static bool GateHeld(string directory)
        {
            try
            {
                using var gate = File.Open(Path.Combine(directory, "LibraryAutomation", "player.gate"),
                    FileMode.Open, FileAccess.ReadWrite, FileShare.None);
                return false;
            }
            catch (IOException ex) when ((ex.HResult & 0xffff) == 32) { return true; }
        }
    }
}
