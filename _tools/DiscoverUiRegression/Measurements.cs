using System.Diagnostics;
using Microsoft.UI.Xaml.Controls;
using WinUIMusicPlayer.Services;
using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.Services.RemoteSources;
using WinUIMusicPlayer.ViewModel.Pages;

internal sealed partial class TestApp
{
    private delegate List<DiscoverItemViewModel> Mapper(WebDavSource source, IReadOnlyList<OnDemandItem> items);

    private readonly record struct Sample(long Submit, long MapEnd, long FirstLayout, long MapBytes, long LayoutBytes)
    {
        public double MapMs => Stopwatch.GetElapsedTime(Submit, MapEnd).TotalMilliseconds;
        public double FirstLayoutMs => Stopwatch.GetElapsedTime(Submit, FirstLayout).TotalMilliseconds;
    }

    private static OnDemandItem Track(int i) => CreateTrack(i, $"雨后森林 · {i:D3}");

    private static OnDemandItem CreateTrack(int i, string title) => new($"local{i}", "track", title, "林野录音室",
        "", true, false, "林野录音室", "初夏的声音", "", 110000 + 150 * i, null, null, null, 320, "mp3");

    private async Task MeasureResultsAsync(WebDavSource source, DiscoverSourceOption option)
    {
        const int warmup = 5;
        const int repeats = 30;
        var map = typeof(DiscoverViewModel).GetMethod("MapItems", InstanceMembers)!.CreateDelegate<Mapper>(Model);
        var notify = typeof(DiscoverViewModel).GetMethod("NotifyContentState", InstanceMembers)!.CreateDelegate<Action>(Model);
        SelectOffline(option);
        Model.SearchQuery = "雨后森林";
        Set(Model, nameof(Model.IsInSearchMode), true);
        await ShotAsync("no-matches", 1060, false);
        using var csv = new StreamWriter(Path.Combine(Program.Evidence, "samples.csv"));
        csv.WriteLine("rows,trial,submitTicks,mapEndTicks,firstLayoutTicks,mapMs,firstLayoutMs,mapBytes,layoutBytes");
        Log($"In-memory results on UI thread, {Stopwatch.Frequency} ticks/s, warmup={warmup}, repeats={repeats}");
        foreach (int size in new[] { 20, 200 })
        {
            var items = Enumerable.Range(1, size).Select(Track).ToArray();
            var samples = new Sample[repeats];
            Snapshot($"before-{size}");
            for (int trial = -warmup; trial < repeats; trial++)
            {
                Model.SearchGroups.Clear();
                notify();
                Root.UpdateLayout();
                await Task.Delay(35);
                // Distinct first-row text prevents a recycled visual from satisfying the next trial.
                items[0] = CreateTrack(1, $"雨后森林 · 001 · {trial + warmup:D2}");
                var current = PublishAndMeasure(source, items, map, notify);
                while (!FirstRowIsVisible(items[0].Title))
                {
                    if (Stopwatch.GetElapsedTime(current.Submit).TotalSeconds > 2)
                        throw new InvalidOperationException($"First row not laid out, size={size} trial={trial}");
                    await Task.Delay(10);
                    Root.UpdateLayout();
                    current = current with { FirstLayout = Stopwatch.GetTimestamp() };
                }
                if (trial >= 0) samples[trial] = current;
                await Task.Delay(35);
            }
            var rows = Model.SearchGroups.Single().Items;
            // Reconciliation and the state read can each take another Dispatcher turn. Inspect
            // the live indices on each pass. WinUI keeps recycled children in the visual tree.
            var group = (Microsoft.UI.Xaml.FrameworkElement)((ItemsRepeater)Page.FindName("SearchGroups")).TryGetElement(0);
            var repeater = (ItemsRepeater)group.FindName("GroupItems");
            int measured = 0;
            bool Hydrated()
            {
                measured = 0;
                for (int i = 0; i < rows.Count; i++)
                {
                    if (repeater.TryGetElement(i) is not { } element) continue;
                    if (repeater.GetElementIndex(element) != i) return false;
                    var row = rows[i];
                    bool favorite = i % 2 == 1;
                    var button = Visible(element).OfType<Button>().SingleOrDefault(b => b.Command == Model.ToggleFavoriteOrPinCommand);
                    if (button is null || !ReferenceEquals(button.CommandParameter, row) ||
                        row.PreviewMusic.IsFavorite != favorite || ((FontIcon)button.Content).Glyph != row.FavoriteGlyph(favorite))
                        return false;
                    measured++;
                }
                return measured > 1 && repeater.TryGetElement(0) is not null &&
                    Subscribers() == measured && RealizedRows() == measured && Owners() == measured;
            }
            await UntilAsync(Hydrated, $"M07 {size} row hydration and subscription bounds");
            Check(measured <= size, $"M07 {size} rows, all {measured} realized hearts reflect SQLite after recycling, subscriptions={Subscribers()}");
            Snapshot($"after-{size}");
            for (int i = 0; i < repeats; i++)
            {
                var s = samples[i];
                csv.WriteLine(FormattableString.Invariant($"{size},{i + 1},{s.Submit},{s.MapEnd},{s.FirstLayout},{s.MapMs:F6},{s.FirstLayoutMs:F6},{s.MapBytes},{s.LayoutBytes}"));
            }
            long baseline = size == 20 ? 700_232 : 930_632; // P0 r5, same mapper and 10,000 favorites.
            long allocated = P95(samples.Select(s => s.MapBytes));
            Check(allocated * 5 <= baseline * 6,
                $"R01 {size} rows mapped P95 {allocated} B vs baseline {baseline} B, ratio={allocated / (double)baseline:F4}");
            Log($"RESULT rows={size} mapP95Ms={P95(samples.Select(s => s.MapMs)):F3} firstLayoutP95Ms={P95(samples.Select(s => s.FirstLayoutMs)):F3} " +
                $"mapP95Bytes={P95(samples.Select(s => s.MapBytes))} layoutP95Bytes={P95(samples.Select(s => s.LayoutBytes))}");
        }
        await ShotAsync("results", 1060, false);
        await ShotAsync("results-narrow", 460, true);
        Model.SearchQuery = "";
        Model.SearchGroups.Clear();
        notify();
    }

    private Sample PublishAndMeasure(WebDavSource source, OnDemandItem[] items, Mapper map, Action notify)
    {
        // The input is already in memory. No SQL, JS, network, screenshot or tree traversal is timed.
        long allocated = GC.GetAllocatedBytesForCurrentThread();
        long submit = Stopwatch.GetTimestamp();
        var mapped = map(source, items);
        long mapEnd = Stopwatch.GetTimestamp();
        long mapAllocated = GC.GetAllocatedBytesForCurrentThread();
        Model.SearchGroups.Add(new DiscoverSearchGroupViewModel(source, mapped, null, null, false, Model.ViewAllFromSourceCommand));
        notify();
        Root.UpdateLayout();
        long firstLayout = Stopwatch.GetTimestamp();
        return new Sample(submit, mapEnd, firstLayout, mapAllocated - allocated, GC.GetAllocatedBytesForCurrentThread() - mapAllocated);
    }

    // Nearest rank P95 for 30 samples is the 29th sorted value.
    private static T P95<T>(IEnumerable<T> samples)
    {
        var ordered = samples.Order().ToArray();
        return ordered[(int)Math.Ceiling(ordered.Length * 0.95) - 1];
    }

    private static void Snapshot(string stage)
    {
        using var process = Process.GetCurrentProcess();
        Log($"MEM {stage} workingSet={process.WorkingSet64} private={process.PrivateMemorySize64} handles={process.HandleCount} " +
            $"heap={GC.GetTotalMemory(false)} allocated={GC.GetTotalAllocatedBytes(true)} " +
            $"collections={GC.CollectionCount(0)}/{GC.CollectionCount(1)}/{GC.CollectionCount(2)}");
    }
}
