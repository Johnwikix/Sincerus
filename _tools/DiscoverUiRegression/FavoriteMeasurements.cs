using System.ComponentModel;
using System.Diagnostics;
using CommunityToolkit.Mvvm.Input;
using Microsoft.UI.Xaml.Controls;
using WinUIMusicPlayer.Services;
using WinUIMusicPlayer.Utils;
using WinUIMusicPlayer.ViewModel;
using WinUIMusicPlayer.ViewModel.Pages;

internal sealed partial class TestApp
{
    // RemoteSyncDataChanged is raised after durable relation commit, before the UI publication.
    // The observed event is a production boundary, not the timestamp of SQLite COMMIT itself.
    private async Task MeasureFavoriteAsync(Button left, Button right, TrayViewModel tray, int id)
    {
        var first = (DiscoverItemViewModel)left.CommandParameter;
        var second = (DiscoverItemViewModel)right.CommandParameter;
        var toggle = (IAsyncRelayCommand)left.Command;
        string saving = ToolUtils.GetString("MusicActionSaving");
        long pending = 0;
        long committed = 0;
        int commits = 0;
        int publications = 0;
        void Prompt(object? sender, PropertyChangedEventArgs args)
        {
            if (args.PropertyName == nameof(Actions.IsOpen) && Actions.IsOpen && Actions.Message == saving)
                pending = Stopwatch.GetTimestamp();
        }
        void Published() => publications++;
        Action onCommit = () =>
        {
            Interlocked.Exchange(ref committed, Stopwatch.GetTimestamp());
            Interlocked.Increment(ref commits);
        };
        var signal = typeof(MusicDatabaseService).GetEvent("RemoteSyncDataChanged", InstanceMembers)!;
        signal.GetAddMethod(true)!.Invoke(Database, [onCommit]);
        Actions.PropertyChanged += Prompt;
        MainModel.SharedFavoriteChanged += Published;
        try
        {
            const int warmup = 5, count = 30;
            var latencies = new (double Pending, double Published, double EndToEnd)[count];
            using var csv = new StreamWriter(Path.Combine(Program.Evidence, "favorite-samples.csv"));
            csv.WriteLine("trial,startTicks,pendingTicks,committedEventTicks,consistentTicks,pendingMs,publicationMs,totalMs,uiBytes");
            for (int i = 0; i < warmup + count; i++)
            {
                bool desired = i % 2 != 0;
                Actions.IsOpen = false;
                pending = 0;
                Interlocked.Exchange(ref committed, 0);
                long allocated = GC.GetAllocatedBytesForCurrentThread();
                long start = Stopwatch.GetTimestamp();
                await toggle.ExecuteAsync(first);
                Root.UpdateLayout();
                while (tray.IsCurrentFavorite != desired ||
                    first.PreviewMusic.IsFavorite != desired || second.PreviewMusic.IsFavorite != desired ||
                    ((FontIcon)left.Content).Glyph != first.FavoriteGlyph(desired) ||
                    ((FontIcon)right.Content).Glyph != second.FavoriteGlyph(desired) ||
                    MainModel.FavoriteSongs.Any(row => row.Id == id) != desired)
                {
                    if (Stopwatch.GetElapsedTime(start).TotalSeconds > 2)
                        throw new InvalidOperationException($"M07 hot action {i + 1}, expected={desired}, tray={tray.IsCurrentFavorite} " +
                            $"first={first.PreviewMusic.IsFavorite} second={second.PreviewMusic.IsFavorite} " +
                            $"left={((FontIcon)left.Content).Glyph == first.FavoriteGlyph(desired)} " +
                            $"right={((FontIcon)right.Content).Glyph == second.FavoriteGlyph(desired)} " +
                            $"id={id} library={MainModel.FavoriteSongs.Any(row => row.Id == id)} commits={commits} pubs={publications}");
                    await Task.Delay(3);
                    Root.UpdateLayout();
                }
                long end = Stopwatch.GetTimestamp();
                long bytes = GC.GetAllocatedBytesForCurrentThread() - allocated;
                long commit = Interlocked.Read(ref committed);
                if (pending < start || commit < pending || end < commit || commits != i + 1 || publications != i + 1)
                    throw new InvalidOperationException($"M07 unexpected publication order or event count on hot action {i + 1}.");
                if (i < warmup) continue;

                double feedback = Stopwatch.GetElapsedTime(start, pending).TotalMilliseconds;
                double update = Stopwatch.GetElapsedTime(commit, end).TotalMilliseconds;
                double total = Stopwatch.GetElapsedTime(start, end).TotalMilliseconds;
                latencies[i - warmup] = (feedback, update, total);
                csv.WriteLine(FormattableString.Invariant($"{i - warmup + 1},{start},{pending},{commit},{end},{feedback:F6},{update:F6},{total:F6},{bytes}"));
            }
            double feedbackP95 = P95(latencies.Select(t => t.Pending));
            double updateP95 = P95(latencies.Select(t => t.Published));
            Log($"RESULT M07 pendingP95Ms={feedbackP95:F3} commitEventToHeartsP95Ms={updateP95:F3} " +
                $"totalP95Ms={P95(latencies.Select(t => t.EndToEnd)):F3} commits={commits} notifications={publications}");
            Check(feedbackP95 <= 100 && updateP95 <= 100, "M07 pending and post-commit projection P95 within 100 ms each");
        }
        finally
        {
            MainModel.SharedFavoriteChanged -= Published;
            Actions.PropertyChanged -= Prompt;
            signal.GetRemoveMethod(true)!.Invoke(Database, [onCommit]);
        }
        // The odd number of toggles left the song unselected. Restore it before reopening the library.
        await toggle.ExecuteAsync(first);
        Check(first.PreviewMusic.IsFavorite && second.PreviewMusic.IsFavorite,
            "M07 restored both cards after repeated toggles");
    }
}
