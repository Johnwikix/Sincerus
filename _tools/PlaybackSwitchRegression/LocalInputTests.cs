using AudioPlayer.Decode;
using AudioPlayer.Playback;
using System.Diagnostics;

internal static unsafe partial class Program
{
    private static void RunLocalInputTests(string? realDsf)
    {
        Run("Local input: byte cap, contention and release", CheckReadAheadBudget);
        Run("Local input: delayed refill, seeks and EOF", CheckReadAheadStall);
        Run("Local input: cancellation retains an in-flight destination", CheckReadAheadCancel);
        Run("Local input: a failed read is not EOF and seek retries it", CheckReadAheadFailure);
        Run("Local input: recovery waits for data but releases a short tail", CheckLocalUnderrun);
        string path = Path.Combine(AppContext.BaseDirectory, "local-input.dsf");
        try
        {
            foreach (var (valid, legacy) in new[] { (1184, true), (1185, false), (4096, false) })
            {
                int bytes = CreateLocalDsf(path, valid, legacy);
                Run($"DSF {valid}: PCM samples and restart", () => CheckPcmTail(path, bytes));
                Run($"DSF {valid}: native planar boundaries", () => CheckRawTail(path, bytes));
                Run($"DSF {valid}: DoP words and odd-byte silence", () => CheckLocalDop(path, bytes));
            }
            if (realDsf != null)
            {
                Run("DSF64: Valentine Live end-to-end", () => CheckPcmTail(realDsf, 105854112));
                Run("DSF64: bounded input across latency settings, fast seeks and switches",
                    () => CheckLocalSessions(realDsf));
            }
        }
        finally { File.Delete(path); }
    }

    private static void CheckLocalSessions(string path)
    {
        var engine = Engine("DirectSound");
        int baseline = LocalReadAhead.ReservedBytes;
        var buffer = new double[3528];
        for (int i = 0; i < 12; i++)
        {
            int latency = i % 2 == 0 ? 100 : 900;
            long before = GC.GetTotalAllocatedBytes(true);
            var timer = Stopwatch.StartNew();
            using (var session = Session.Open(engine, path, RenderKind.Pcm, 176400, 6, latency)
                ?? throw new Exception("local session failed"))
            {
                Require(LocalReadAhead.ReservedBytes - baseline == 17 * LocalReadAhead.BlockBytes,
                    "DSD64 file buffer changed with output latency");
                Require(SpinWait.SpinUntil(() => session.ReadyFrames >= session.InitialBufferFrames, 3000), "not ready");
                long firstMs = timer.ElapsedMilliseconds;
                long initial = GC.GetTotalAllocatedBytes(true) - before;
                for (int seek = 1; seek <= 8; seek++) session.RequestSeek(seek % 2 == 0 ? 98765 : 258000, seek);
                Require(SpinWait.SpinUntil(() => Volatile.Read(ref session.CompletedSeekId) == 8
                    && session.ReadyFrames >= session.InitialBufferFrames, 3000), "last seek did not complete");
                long render = GC.GetAllocatedBytesForCurrentThread();
                for (int j = 0; j < 20; j++)
                    Require(session.ReadPcm(buffer, 1764) == 1764, "PCM underflow after seeks");
                render = GC.GetAllocatedBytesForCurrentThread() - render;
                Require(session.DecodeFailure == null, "local I/O failed");
                Console.WriteLine($"Session {i}: device={latency}ms, ready={firstMs}ms, input={LocalReadAhead.ReservedBytes - baseline}, managed until ready={initial}, ReadPcm allocated={render}");
            }
            Require(LocalReadAhead.ReservedBytes == baseline, "input survived switch");
        }
    }

    private static void CheckReadAheadBudget()
    {
        static ValueTask<int> NeverRead(Memory<byte> data, long offset, CancellationToken token) => throw new Exception();
        int before = LocalReadAhead.ReservedBytes;
        using (var first = LocalReadAhead.TryCreate(long.MaxValue, 0, long.MaxValue, NeverRead))
        using (var second = LocalReadAhead.TryCreate(long.MaxValue, 0, long.MaxValue, NeverRead))
        using (var third = LocalReadAhead.TryCreate(long.MaxValue, 0, 5644800, NeverRead))
        {
            Require(first?.Capacity == LocalReadAhead.FileLimit && second?.Capacity == LocalReadAhead.FileLimit
                && third == null && LocalReadAhead.ReservedBytes == LocalReadAhead.ProcessLimit, "input budget exceeded");
        }
        Require(LocalReadAhead.ReservedBytes == before, "native budget leaked");
    }

    private static void CheckReadAheadStall()
    {
        const int block = LocalReadAhead.BlockBytes;
        using var blocked = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        ValueTask<int> Read(Memory<byte> output, long position, CancellationToken token)
        {
            if (position == 17 * block)
            {
                blocked.Set();
                if (!release.Wait(5000, token)) throw new TimeoutException();
            }
            output.Span.Fill((byte)(position / block));
            return new(output.Length);
        }
        using var input = LocalReadAhead.TryCreate(40 * block, 0, 5644800, Read)!;
        input.Start();
        Require(SpinWait.SpinUntil(() => input.BufferedBytes == input.Capacity, 3000), "not prefetched");
        var scratch = new byte[block];
        Require(input.Read(scratch) == block && blocked.Wait(3000), "refill did not start");
        try
        {
            // Keep the disk stalled while reading over 800 ms of DSD64 from the independent input buffer.
            for (int i = 1; i <= 3; i++)
                Require(input.Read(scratch) == block && !scratch.AsSpan().ContainsAnyExcept((byte)i), "buffered data changed");
            input.Seek(32 * block);
        }
        finally { release.Set(); }
        Require(input.Read(scratch) == block && scratch[0] == 32, "stale read survived seek");
        input.Seek(40 * block);
        Require(input.Read(scratch) == 0, "expected EOF");
        input.Seek(block);
        Require(input.Read(scratch) == block && scratch[0] == 1, "restart failed");
    }

    private static void CheckReadAheadCancel()
    {
        using var entered = new ManualResetEventSlim();
        var delayed = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var input = LocalReadAhead.TryCreate(1024 * 1024, 0, 1000000, (_, _, _) =>
        {
            entered.Set();
            return new(delayed.Task);
        })!;
        try
        {
            var reader = Task.Run(() =>
            {
                try { input.Read(new byte[32]); return false; }
                catch (OperationCanceledException) { return true; }
            });
            Require(entered.Wait(3000) && input.NeedsData, "producer did not start");
            input.Cancel();
            Require(reader.Wait(3000) && reader.Result && !input.NeedsData, "blocked consumer remained alive");
            var close = Task.Run(input.Dispose);
            Require(!close.Wait(60) && LocalReadAhead.ReservedBytes >= input.Capacity, "released a pending destination");
            delayed.SetResult(32);
            Require(close.Wait(3000), "dispose did not join I/O");
        }
        finally { delayed.TrySetResult(32); }
    }

    private static void CheckReadAheadFailure()
    {
        int attempts = 0;
        using var input = LocalReadAhead.TryCreate(1024 * 1024, 0, 1000000, (data, _, _) =>
        {
            if (++attempts == 1) return new(0);
            data.Span.Fill(42);
            return new(data.Length);
        })!;
        Span<byte> scratch = stackalloc byte[16];
        try { input.Read(scratch); throw new Exception("short read treated as EOF"); }
        catch (IOException) { }
        input.Seek(0);
        Require(input.Read(scratch) == 16 && scratch[0] == 42, "retry failed");
    }

    private static void CheckLocalUnderrun()
    {
        using var ring = new PcmRing(1, 8, 4, 1, 4);
        double[] samples = [1, 2, 3, 4];
        var output = new double[6];
        ring.Push(samples, 4, static () => false);
        Require(ring.Render(output, 6) == 4 && ring.IsBuffering, "did not enter recovery");
        Thread.Sleep(10);
        ring.Push(samples, 2, static () => false);
        Require(ring.Render(output, 6) == 0 && ring.ReadyFrames == 2, "startup timeout released fragments");
        ring.MarkInputEnded();
        Require(ring.Render(output, 6) == 2 && ring.IsDrained, "short EOF never released");
    }

    private static void CheckLocalDop(string path, int bytes)
    {
        using var session = Session.Open(Engine("ASIO"), path, RenderKind.Dop, 176400, 6, 100)
            ?? throw new Exception("DoP session failed");
        var data = new uint[2048];
        long frames = 0;
        while (!session.InputEnded || session.ReadyFrames != 0)
        {
            Require(SpinWait.SpinUntil(() => session.InputEnded || session.ReadyFrames >= session.InitialBufferFrames, 3000),
                "DoP decoder stopped");
            int count = Math.Min(1024, session.ReadyFrames);
            session.FillDop(data, count);
            for (int i = 0; i < count; i++, frames++)
            {
                bool odd = frames * 2 + 1 == bytes;
                if ((data[i * 2] & 65535) != (odd ? 0xd269 : 0xd2d2)
                    || (data[i * 2 + 1] & 65535) != (odd ? 0x9669 : 0x9696))
                    throw new Exception($"wrong DoP at {frames}");
            }
        }
        Require(session.DecodeFailure == null && frames == (bytes + 1) / 2, "DoP frame count mismatch");
    }

    private static int CreateLocalDsf(string path, int lastBytes, bool legacy)
    {
        const int blocks = 160;
        const int payload = blocks * 8192;
        int valid = (blocks - 1) * 4096 + lastBytes;
        using var writer = new BinaryWriter(File.Create(path));
        writer.Write("DSD "u8);
        writer.Write(28L);
        writer.Write(92L + payload);
        writer.Write(0L);
        writer.Write("fmt "u8);
        writer.Write(52L);
        writer.Write(1);
        writer.Write(0);
        writer.Write(2);
        writer.Write(2);
        writer.Write(2822400);
        writer.Write(1);
        writer.Write(8L * valid);
        writer.Write(4096);
        writer.Write(0);
        writer.Write("data"u8);
        // Some writers omit the 12-byte chunk header from the declared size.
        writer.Write(payload + (legacy ? 0L : 12L));
        Span<byte> pair = stackalloc byte[8192];
        pair[..4096].Fill(0x4b);
        pair[4096..].Fill(0x69);
        for (int i = 1; i < blocks; i++) writer.Write(pair);
        pair[lastBytes..4096].Clear();
        pair[(4096 + lastBytes)..].Clear();
        writer.Write(pair);
        return valid;
    }

    private static void CheckPcmTail(string path, int bytes)
    {
        using var decoder = new PcmDecoder();
        Require(decoder.Open(path, 176400, 6, readAhead: true), "PCM open failed");
        decoder.StartReadAhead();
        double[] data = new double[32768];
        int expected = (bytes + 1) / 2;
        for (int pass = 0; pass < 2; pass++)
        {
            int frames = 0;
            double peak = 0;
            int count;
            while ((count = decoder.Read(data)) > 0)
            {
                for (int i = Math.Max(0, (expected - 1200 - frames) * 2); i < count * 2; i++)
                    peak = Math.Max(peak, Math.Abs(data[i]));
                frames += count;
            }
            Console.WriteLine($"DSF PCM frames={frames}, expected={expected}, final peak={peak:F6}");
            Require(peak < 0.01 && frames == expected && decoder.Read(data) == 0, "padded PCM or tail impulse");
            if (pass == 0) Require(decoder.SeekToMs(0), "PCM restart failed");
        }
    }

    private static void CheckRawTail(string path, int bytes)
    {
        using var reader = new DsdRawReader();
        Require(reader.Open(path, readAhead: true), "DSF open failed");
        Span<byte> data = stackalloc byte[8192];
        int frames = 0;
        int n;
        while ((n = reader.ReadInterleaved(data)) > 0)
        {
            for (int j = 0; j < n; j += 2)
                if (data[j] != 0xd2 || data[j + 1] != 0x96) throw new Exception($"wrong channel at {frames + j / 2}");
            frames += n / 2;
        }
        Require(frames == bytes && reader.ReadInterleaved(data) == 0, $"DSF frames {frames} vs {bytes}");
        Require(reader.SeekToMs(0) && reader.ReadInterleaved(data) == 8192, "raw restart failed");
    }
}
