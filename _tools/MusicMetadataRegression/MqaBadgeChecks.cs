using System.Collections.Concurrent;
using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.Services;

internal sealed class MqaBadgeChecks : SynchronizationContext
{
    private readonly BlockingCollection<(SendOrPostCallback Action, object? State)> _queue = [];
    public override void Post(SendOrPostCallback d, object? state) => _queue.Add((d, state));

    private void Wait(Task task)
    {
        while (!task.IsCompleted)
        {
            if (!_queue.TryTake(out var next, 5000)) throw new TimeoutException("Pending MQA badge");
            next.Action(next.State);
        }
        task.GetAwaiter().GetResult();
    }

    public static void Run(string root, Action<bool, string> check)
    {
        var previous = Current;
        var pump = new MqaBadgeChecks();
        SetSynchronizationContext(pump);
        try { pump.Execute(root, check); }
        finally
        {
            SetSynchronizationContext(previous);
            pump._queue.Dispose();
        }
    }

    private void CheckDisk(string root, Action<bool, string> check)
    {
        int calls = 0;
        string hit = Path.Combine(root, "hit.flac"), miss = Path.Combine(root, "miss.wav");
        string cache = Path.Combine(root, "MqaBadges.bin");
        File.WriteAllText(hit, "positive");
        File.WriteAllText(miss, "negative");

        bool Run(bool fail = false, string? directory = null)
        {
            var service = new MqaBadgeService((file, _) =>
            {
                calls++;
                return fail ? null : File.ReadAllText(file) == "positive";
            }, () => directory ?? root);
            var a = new Music { Path = hit };
            var b = new Music { Path = miss };
            using var first = service.Track(a);
            using var second = service.Track(b);
            Wait(service.WhenIdle);
            Wait(service.StopAsync());
            return a.IsMqa && !b.IsMqa;
        }

        check(Run() && Run() && calls == 2, "restart reuses positive and negative results without decoding");
        byte[] bytes = File.ReadAllBytes(cache);
        check(bytes.AsSpan().IndexOf(System.Text.Encoding.UTF8.GetBytes(hit)) < 0
            && bytes.AsSpan().IndexOf(System.Text.Encoding.Unicode.GetBytes(hit)) < 0, "disk entries omit raw paths");
        bytes[0]++;
        System.Security.Cryptography.SHA256.HashData(bytes.AsSpan(0, bytes.Length - 32), bytes.AsSpan(bytes.Length - 32));
        File.WriteAllBytes(cache, bytes);
        check(Run() && calls == 4, "algorithm version invalidates even a checksummed cache");
        File.WriteAllBytes(cache, [1, 2, 3]);
        check(Run() && calls == 6, "truncated cache is rebuilt");
        File.WriteAllText(hit, "replacement");
        check(!Run() && calls == 7, "new instance invalidates just the replaced path");
        File.WriteAllText(hit, "positive");
        check(!Run(fail: true) && Run() && calls == 9, "failed results are not persisted");
        check(Run(directory: hit) && calls == 11, "unwritable cache still publishes results");

        var stopping = new MqaBadgeService((_, _) => true, () => root);
        var row = new Music { Path = miss };
        File.AppendAllText(miss, "changed");
        var published = new TaskCompletionSource();
        row.PropertyChanged += (_, _) => published.TrySetResult();
        using var watching = stopping.Track(row);
        Wait(published.Task);
        Wait(stopping.StopAsync());
        var restarted = new MqaBadgeService((_, _) => { calls++; return false; }, () => root);
        var copy = new Music { Path = miss };
        using var restored = restarted.Track(copy);
        Wait(restarted.WhenIdle);
        Wait(restarted.StopAsync());
        check(copy.IsMqa && calls == 11, "shutdown commits dirty results before idle delay");

        var bounded = new MqaBadgeCache(() => root);
        var stamp = new MqaBadgeCache.Stamp(1, 2, 3);
        bounded.Find(Guid.Empty, stamp);
        for (int i = 0; i <= 4096; i++)
            bounded.Store(MqaBadgeCache.Key(i.ToString()), stamp, true);
        bounded.Flush();
        var reread = new MqaBadgeCache(() => root);
        check(new FileInfo(cache).Length == 36 + 4096 * 41
            && reread.Find(MqaBadgeCache.Key("0"), stamp) == null
            && reread.Find(MqaBadgeCache.Key("4096"), stamp) == true, "disk capacity and oldest entry eviction");
        bytes = File.ReadAllBytes(cache);
        bytes[8] ^= 1;
        File.WriteAllBytes(cache, bytes);
        check(new MqaBadgeCache(() => root).Find(MqaBadgeCache.Key("4096"), stamp) == null,
            "checksum rejects modified records even at maximum size");
    }

    private void Execute(string root, Action<bool, string> check)
    {
        int ui = Environment.CurrentManagedThreadId, calls = 0, changes = 0;
        bool offUi = true, onUi = true, fail = false;
        string path = Path.Combine(root, "carrier.flac");
        File.WriteAllText(path, "positive");
        Music Row() => new() { Path = path, SampleRate = 44100, BitDepth = 16, Channel = 2 };
        var service = new MqaBadgeService((file, _) =>
        {
            calls++;
            offUi &= Environment.CurrentManagedThreadId != ui;
            return fail ? null : File.ReadAllText(file) == "positive";
        });
        var a = Row();
        var b = Row();
        a.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName != nameof(Music.IsMqa)) return;
            changes++;
            onUi &= Environment.CurrentManagedThreadId == ui;
        };
        using var first = service.Track(a);
        using var second = service.Track(b);
        var recycled = Row();
        service.Track(recycled)?.Dispose();
        Wait(service.WhenIdle);
        check(calls == 1 && a.IsMqa && b.IsMqa && !recycled.IsMqa && offUi && onUi,
            "visible duplicates share a background probe, detached rows ignored, UI publication");
        a.PlaybackMqa = true;
        a.PlaybackMqa = false;
        check(a.IsMqa && changes == 1, "playback reordering keeps confirmed file badge without flicker");
        var cached = Row();
        using var third = service.Track(cached);
        Wait(service.WhenIdle);
        check(calls == 1 && cached.IsMqa, "positive cache survives object replacement");
        File.WriteAllText(path, "ordinary track");
        a.UpdateTime = DateTime.Now;
        check(!a.IsMqa, "file revision clears stale badge immediately");
        Wait(service.WhenIdle);
        var replacement = Row();
        using var fourth = service.Track(replacement);
        Wait(service.WhenIdle);
        check(calls == 2 && !a.IsMqa && !replacement.IsMqa, "same path replacement and negative cache");
        File.WriteAllText(path, "positive");
        fail = true;
        using var failed = service.Track(Row());
        Wait(service.WhenIdle);
        fail = false;
        using var retried = service.Track(replacement);
        Wait(service.WhenIdle);
        check(calls == 4 && replacement.IsMqa, "transient failure does not cache a negative");
        var rows = new List<(Music Row, IDisposable? Sub)>();
        for (int i = 0; i < 270; i++)
        {
            var row = Row();
            row.Path = Path.Combine(root, $"row{i}.wav");
            File.WriteAllText(row.Path, "positive");
            rows.Add((row, service.Track(row)));
        }
        rows[0].Sub?.Dispose();
        rows[^1].Sub?.Dispose();
        Wait(service.WhenIdle);
        check(rows.Skip(1).Take(268).All(x => x.Row.IsMqa) && calls == 272,
            "saturated queue resumes surviving rows, rapid scroll cancels queued and waiting work");
        foreach (var row in rows) row.Sub?.Dispose();
        Wait(service.StopAsync());
        check(service.Track(Row()) == null, "closed service cannot enqueue");

        var changing = new MqaBadgeService((file, _) =>
        {
            File.AppendAllText(file, "changed during probe");
            return true;
        });
        var edited = Row();
        using var editSubscription = changing.Track(edited);
        Wait(changing.WhenIdle);
        Wait(changing.StopAsync());
        check(!edited.IsMqa, "a file changed during probing cannot publish stale evidence");

        CheckDisk(root, check);
        var started = new TaskCompletionSource();
        using var stop = new ManualResetEventSlim();
        var delayed = new MqaBadgeService((_, token) =>
        {
            Post(_ => started.TrySetResult(), null);
            if (token.WaitHandle.WaitOne(3000)) stop.Set();
            return true;
        });
        var switching = Row();
        using var switchingSub = delayed.Track(switching);
        Wait(started.Task);
        switching.Path = "changed.mp3";
        Wait(delayed.WhenIdle);
        check(stop.IsSet && !switching.IsMqa, "rebinding cancels the running probe and rejects late positives");
        started = new TaskCompletionSource();
        stop.Reset();
        var exiting = Row();
        using var last = delayed.Track(exiting);
        Wait(started.Task);
        Wait(delayed.StopAsync());
        check(stop.IsSet && !exiting.IsMqa, "shutdown awaits cancellation and suppresses late publication");
    }
}
