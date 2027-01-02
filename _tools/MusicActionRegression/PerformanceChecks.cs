using System.Diagnostics;
using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.Services;

internal sealed partial class Fixture
{
    private async Task MeasureAsync()
    {
        int existing = await db.Table<PlayList>().CountAsync();
        var targets = new List<int>();
        for (int i = existing; i < 100; i++) targets.Add(await PlaylistAsync($"List-{i}"));
        var batch = new List<Music>(100);
        await db.RunInTransactionAsync(tx =>
        {
            int favorites = tx.ExecuteScalar<int>("SELECT COUNT(*) FROM Song WHERE IsFavorite=1 AND MergedIntoSongId IS NULL");
            for (int i = favorites; i < 10_000; i++)
            {
                var row = Local($"Favorite-{i}");
                row.IsFavorite = true;
                row.Order = i + 100;
                tx.Insert(row);
                MusicMetadataStorage.AttachSong(tx, row);
                if (batch.Count < 200) batch.Add(row);
            }
        });
        await library.Versions.ApplyAutomaticLinksAsync(library.Lyrics);
        Check(await db.Table<PlayList>().CountAsync() == 100 && await db.ExecuteScalarAsync<int>(
            "SELECT COUNT(*) FROM Song WHERE IsFavorite=1 AND MergedIntoSongId IS NULL") == 10_000,
            "R01 seeded 10,000 favorites and 100 playlists");
        await SampleAsync("startup playlist list", async _ =>
        {
            var playlists = await library.ReadStartupPlaylistsAsync();
            if (playlists.Count != 100) throw new InvalidOperationException("Incomplete playlist list");
        });
        var hot = Target(a, "hot", "Hot");
        var selection = batch.Take(100).Select(x => new MusicActionTarget(x.Id)).ToArray();
        await new OnlineTrackMaterializer(library).EnsureAsync(hot);
        await MeasureReadsAsync(hot);
        await SampleAsync("hot toggle", i => RequireAppliedAsync(actions.SetFavoriteAsync(hot, i % 2 == 0)));
        await SampleAsync("first favorite", i =>
            RequireAppliedAsync(actions.SetFavoriteAsync(Target(a, $"cold-{i}", $"Cold-{i}"), true)));
        await SampleAsync("single playlist add", i =>
            RequireAppliedAsync(actions.AddToPlaylistAsync([hot], new(targets[i + 36]))));
        await SampleAsync("batch of 100", i => RequireAppliedAsync(actions.AddToPlaylistAsync(selection, new(targets[i]))));
        Check((await MembersAsync(targets[35])).Count == 100, "R01 measured actual writes");
        await SelectionBoundaryAsync(targets[^1], batch);
    }

    private async Task MeasureReadsAsync(MusicActionTarget materialized)
    {
        var resolver = new MusicIdentityResolver(library);
        foreach (int count in new[] { 20, 200 })
        {
            var rows = Enumerable.Range(0, count).Select(i =>
                i == 0 ? materialized : Target(a, "unmapped-" + i, "Discovery " + i)).ToArray();
            await SampleAsync($"identity first {count}", async _ =>
            {
                var resolved = await resolver.ResolveManyAsync(rows);
                if (resolved.Count != count || resolved[0].MusicId <= 0 ||
                    resolved.Skip(1).Any(item => item.MusicId != 0 || item.Status != MusicActionStatus.Unchanged))
                    throw new InvalidOperationException("Identity benchmark did not read the intended fixture");
            }, expectedReads: 3);

            var identities = await resolver.ResolveManyAsync(rows);
            var index = new MusicStateIndex();
            var subscriptions = identities.Select(identity => index.Observe(identity, static _ => { })).ToArray();
            try
            {
                await SampleAsync($"identity observed {count}", _ =>
                {
                    foreach (var target in rows)
                        if (!index.TryGet(target, out var current) || current?.Target != target)
                            throw new InvalidOperationException("Active projection miss");
                    return Task.CompletedTask;
                }, expectedReads: 0);
            }
            finally { foreach (var subscription in subscriptions) subscription.Dispose(); }
            Check(index.Count == 0, $"R01 {count} observed rows released");
        }
    }

    private async Task SelectionBoundaryAsync(int list, IReadOnlyList<Music> batch)
    {
        var allowed = batch.Select(x => new MusicActionTarget(x.Id)).ToArray();
        int writes = publication.Publications;
        int revision = await RevisionAsync();
        var rejected = await actions.AddToPlaylistAsync([.. allowed, allowed[0]], new(list));
        Check(allowed.Length == 200 && rejected.Rejection == "SelectionSize" && publication.Publications == writes &&
            await RevisionAsync() == revision && (await MembersAsync(list)).Count == 0,
            "R01 201-item selection rejected before writing or silently truncating");
        var receipt = await actions.AddToPlaylistAsync(allowed, new(list));
        var members = await MembersAsync(list);
        Check(receipt.Items.Count == 200 && receipt.Items.All(item => item.Status == MusicActionStatus.Applied) &&
            members.Select(x => x.MusicId).SequenceEqual(batch.Select(x => x.Id)) && publication.Publications == writes + 1,
            "R01 200-item boundary retained order and published once");
    }

    private static async Task RequireAppliedAsync(Task<MusicActionResult> operation)
    {
        var result = await operation;
        if (result.Items.Count == 0 || result.Items.Any(x => x.Status != MusicActionStatus.Applied))
            throw new InvalidOperationException("Measured operation failed: " + result.Rejection);
    }

    // Measure storage and dispatch boundaries only. Run SQL tracing separately to avoid measuring trace strings.
    private async Task SampleAsync(string name, Func<int, Task> operation, int? expectedReads = null)
    {
        const int warmups = 5;
        const int samples = 30;
        var durations = new double[samples];
        var allocations = new long[samples];
        for (int i = 0; i < warmups; i++) await operation(i);
        for (int i = 0; i < samples; i++)
        {
            long bytes = GC.GetTotalAllocatedBytes(precise: true);
            long start = Stopwatch.GetTimestamp();
            await operation(i + warmups);
            durations[i] = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            allocations[i] = GC.GetTotalAllocatedBytes(precise: true) - bytes;
        }
        int statements = 0;
        int reads = 0;
        db.Tracer = sql =>
        {
            Interlocked.Increment(ref statements);
            if (sql.Contains("select ", StringComparison.OrdinalIgnoreCase)) Interlocked.Increment(ref reads);
        };
        db.Trace = true;
        try { await operation(samples + warmups); }
        finally
        {
            db.Trace = false;
            db.Tracer = null;
        }
        Check(expectedReads is null ? reads > 0 : reads == expectedReads && (reads != 0 || statements == 0),
            $"R01 {name} trace {reads} SELECTs");
        Array.Sort(durations);
        Array.Sort(allocations);
        int index = (int)Math.Ceiling(samples * .95) - 1;
        Console.WriteLine($"R01 {name}: P95 {durations[index]:F2} ms, {allocations[index]} managed bytes, trace {statements} messages ({reads} with SELECT)");
    }
}
