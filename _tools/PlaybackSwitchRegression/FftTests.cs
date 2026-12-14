using AnimatedWin2dControls.Controls;
using AnimatedWin2dControls.Renderer;
using AudioPlayer.Playback;
using BassPlayerIpc.Shared;

internal static partial class Program
{
    private static void RunFftTests()
    {
        Run("FFT: prepared seek leaves active timeline intact", CheckPreparedSeekFft);
        Run("FFT: latest complete window survives oversized blocks, congestion and seek", CheckFftWindows);
        Run("FFT: taskbar and playback refresh rates", CheckFftRate);
        Run("FFT: concurrent pipe consumers own their copies", CheckFftPipe);
        Run("FFT: delay history owns its bins across wrap, pause and seek", CheckFftHistory);
        Run("FFT: stereo PCM produces independent L/R spectra", CheckFftStereo);
        Run("FFT: disabled engine releases analyzer and resumes with increasing sequence", CheckFftLifetime);
        Run("FFT: disable waits for an in-flight publisher", CheckFftStopWaitsForPublisher);
    }

    private static void CheckFftStereo()
    {
        var snapshots = new List<FftSnapshot>();
        using var available = new ManualResetEventSlim(false);
        using var analyzer = new FftAnalyzer(snapshot =>
        {
            // Analyzer-side arrays are reused and borrowed by the publish callback.
            var owned = snapshot with
            {
                Left = snapshot.Left[..snapshot.BinCount],
                Right = snapshot.Right[..snapshot.BinCount],
            };
            lock (snapshots) snapshots.Add(owned);
            if (snapshot.IsAvailable) available.Set();
        });

        analyzer.Reset(12, 48000);
        analyzer.SetEnabled(true);
        const int block = 128;
        const int totalFrames = 4096;
        var input = new double[block * 2];
        for (int offset = 0; offset < totalFrames; offset += block)
        {
            for (int i = 0; i < block; i++)
            {
                int frame = offset + i;
                input[i * 2] = Math.Sin(2 * Math.PI * 1500 * frame / 48000);
                input[i * 2 + 1] = Math.Sin(2 * Math.PI * 3000 * frame / 48000);
            }
            analyzer.Capture(input, block, 2, 0, 48000);
        }

        Require(available.Wait(2000), "FFT worker did not publish a frame");
        FftSnapshot snapshot;
        lock (snapshots) snapshot = snapshots.Last(s => s.IsAvailable);
        int leftPeak = IndexOfPeak(snapshot.Left, snapshot.BinCount);
        int rightPeak = IndexOfPeak(snapshot.Right, snapshot.BinCount);
        Require(Math.Abs(leftPeak - 32) <= 1, $"left FFT peak was {leftPeak}, expected 32");
        Require(Math.Abs(rightPeak - 64) <= 1, $"right FFT peak was {rightPeak}, expected 64");
        Require(snapshot.Epoch == 12 && snapshot.SampleRate == 48000, "FFT metadata was not preserved");

        var payload = new byte[FftProtocol.MaxPayloadSize];
        int length = FftProtocol.Write(payload, snapshot);
        var roundTrip = FftProtocol.Read(payload.AsSpan(0, length));
        int mismatch = -1;
        for (int i = 0; i < snapshot.BinCount; i++)
            if (roundTrip.Left[i] != snapshot.Left[i]) { mismatch = i; break; }
        Require(mismatch < 0, $"left FFT IPC payload changed at {mismatch}: {roundTrip.Left[Math.Max(0, mismatch)]} vs {snapshot.Left[Math.Max(0, mismatch)]}");
        Require(roundTrip.Right.SequenceEqual(snapshot.Right[..snapshot.BinCount]), "right FFT IPC payload changed");

        analyzer.SetEnabled(false);
        lock (snapshots) Require(snapshots.Any(s => !s.IsAvailable), "disabling FFT did not publish unavailable state");
    }

    private static int IndexOfPeak(float[] values, int count)
    {
        int peak = 0;
        for (int i = 1; i < count; i++)
            if (values[i] > values[peak]) peak = i;
        return peak;
    }

    private static void CheckFftLifetime()
    {
        using var ipc = new AudioPlayer.PlayerIpcService();
        using var engine = new PlaybackEngine(ipc);
        var analyzerField = typeof(PlaybackEngine).GetField("_fftAnalyzer", Private)!;
        var analyzer = (FftAnalyzer)analyzerField.GetValue(engine)!;
        var queueField = typeof(FftAnalyzer).GetField("_leftQueue", Private)!;
        var wakeField = typeof(FftAnalyzer).GetField("_wake", Private)!;
        Require(queueField.GetValue(analyzer) is null, "disabled engine eagerly owns FFT buffers");
        Require(wakeField.GetValue(analyzer) is null, "disabled engine eagerly owns FFT wake handle");
        long sequence = 0;
        for (int i = 0; i < 5; i++)
        {
            var weak = EnableAndReleaseFft(engine, analyzer, queueField, ref sequence);
            Require(queueField.GetValue(analyzer) is null, "disabled engine retains FFT buffers");
            Require(wakeField.GetValue(analyzer) is null, "disabled engine retains FFT wake handle");
            // Test-only collection proves reachability; shipping code must not force a GC.
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            Require(!weak.IsAlive, "FFT worker or publisher retains disabled analyzer");
        }
        GC.KeepAlive(engine);
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private static WeakReference EnableAndReleaseFft(PlaybackEngine engine, FftAnalyzer analyzer, System.Reflection.FieldInfo queueField, ref long sequence)
    {
        engine.SetFftEnabled(true);
        var queue = (Array)queueField.GetValue(analyzer)!;
        var weak = new WeakReference(queue);
        var sequenceField = typeof(FftAnalyzer).GetField("_sequence", Private)!;
        long current = (long)sequenceField.GetValue(analyzer)!;
        Require(current > sequence, "FFT sequence restarted after enabling again");
        engine.SetFftEnabled(false);
        sequence = (long)sequenceField.GetValue(analyzer)!;
        return weak;
    }

    private static void CheckFftStopWaitsForPublisher()
    {
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        using var analyzer = new FftAnalyzer(snapshot =>
        {
            if (!snapshot.IsAvailable) return;
            entered.Set();
            release.Wait();
        });
        analyzer.Reset(1, 48000);
        analyzer.SetEnabled(true);
        analyzer.Capture(new double[2048], 1024, 2, 0, 48000);
        Require(entered.Wait(2000), "publisher did not enter");
        var stopping = Task.Run(() => analyzer.SetEnabled(false));
        try
        {
            Require(!stopping.Wait(1200), "disable returned while FFT publisher still used buffers");
        }
        finally
        {
            release.Set();
            Require(stopping.Wait(2000), "FFT worker did not stop after publisher returned");
        }
    }


    private static void CheckPreparedSeekFft()
    {
        var engine = Engine("WasapiShared");
        using var current = BufferedSource(engine, new double[6144]);
        using var prepared = Source(engine, RenderKind.Pcm, 48000);
        using var arrived = new AutoResetEvent(false);
        long published = 0;
        using var analyzer = new FftAnalyzer(snapshot =>
        {
            if (!snapshot.IsAvailable) return;
            published = snapshot.Epoch;
            arrived.Set();
        });
        Set(engine, "_fftAnalyzer", analyzer);
        Invoke(engine, "SetSession", current);
        analyzer.SetEnabled(true);
        double[] samples = new double[2048];
        current.FillPcm(samples, 1024);
        Require(arrived.WaitOne(2000) && published == current.TimelineEpoch, "missing active output");
        prepared.RequestSeek(10);
        current.FillPcm(samples, 1024);
        Require(arrived.WaitOne(2000) && published == current.TimelineEpoch, "prepared seek stole active FFT");
        long previous = current.TimelineEpoch;
        current.ReadPcm(samples, 1024);
        current.RequestSeek(10);
        current.ProcessPcm(samples, 1024, previous);
        Require(!arrived.WaitOne(50), "late PCM was published after seek");
        current.ProcessPcm(samples, 1024, current.TimelineEpoch);
        Require(arrived.WaitOne(2000) && published == current.TimelineEpoch, "active seek failed to reset FFT");
    }

    private static void CheckFftWindows()
    {
        using var arrived = new AutoResetEvent(false);
        using var release = new ManualResetEventSlim();
        int count = 0;
        float dc = 0, nyquist = 0;
        long epoch = 0;
        using var analyzer = new FftAnalyzer(snapshot =>
        {
            if (!snapshot.IsAvailable) return;
            dc = snapshot.Left[0];
            nyquist = snapshot.Right[^1];
            epoch = snapshot.Epoch;
            int current = Interlocked.Increment(ref count);
            arrived.Set();
            if (current == 1) release.Wait(5000);
        });
        analyzer.Reset(1, 96000);
        analyzer.SetEnabled(true);
        var samples = new double[2 * 35000];
        analyzer.Capture(samples, 1024, 2, 0, 96000, 1);
        Require(arrived.WaitOne(2000), "first FFT frame missing");
        try
        {
            for (int i = 0; i < 30; i++) analyzer.Capture(samples, 8192, 2, 0, 96000, 1);
            FillTail(12345);
            analyzer.Capture(samples, 12345, 2, 0, 96000, 1);
        }
        finally { release.Set(); }
        CheckTail(1);
        Require(count == 2 && analyzer.DroppedSamples > 0, "congestion replayed stale windows");
        foreach (int rate in new[] { 96000, 384000 })
        {
            analyzer.Reset(rate, rate);
            foreach (int frames in new[] { 7800, 8192, 8400, 12345, 33600, 7801 })
            {
                FillTail(frames);
                analyzer.Capture(samples, frames, 2, 0, rate, rate);
                CheckTail(rate);
            }
        }

        analyzer.Reset(5, 48000);
        analyzer.Capture(samples, 900, 2, 0, 48000, 5);
        analyzer.Reset(6, 48000);
        analyzer.Capture(samples, 8192, 2, 0, 48000, 5);
        FillTail(1024);
        for (int frame = 0; frame < 1023; frame++)
            analyzer.Capture(samples.AsSpan(2 * frame), 1, 2, 0, 48000, 6);
        Require(!arrived.WaitOne(50), "seek stitched samples from the old epoch");
        analyzer.Capture(samples.AsSpan(2046), 1, 2, 0, 48000, 6);
        CheckTail(6);

        void FillTail(int frames)
        {
            Array.Clear(samples);
            for (int i = frames - 1024; i < frames; i++)
            {
                samples[2 * i] = 1;
                samples[2 * i + 1] = (i & 1) == 0 ? 0.5 : -0.5;
            }
        }

        void CheckTail(long expected)
        {
            Require(arrived.WaitOne(2000), "latest frame stalled");
            Require(epoch == expected && Math.Abs(dc - 0.499512f) < 0.00001f &&
                Math.Abs(nyquist - 0.249756f) < 0.00001f, "wrong epoch, DC or Nyquist in latest window");
        }
    }

    private static void CheckFftRate()
    {
        Span<byte> payload = stackalloc byte[BinarySerializer.FftEnabledSize];
        BinarySerializer.WriteFftEnabled(payload, true, taskbarOnly: true);
        Require(payload[0] == 2 && BinarySerializer.ReadFftEnabled(payload), "taskbar command");
        BinarySerializer.WriteFftEnabled(payload, true);
        Require(payload[0] == 1 && BinarySerializer.ReadFftEnabled(payload), "legacy enable command");
        BinarySerializer.WriteFftEnabled(payload, false);
        Require(!BinarySerializer.ReadFftEnabled(payload), "legacy disable command");
        using var arrived = new AutoResetEvent(false);
        using var analyzer = new FftAnalyzer(snapshot => { if (snapshot.IsAvailable) arrived.Set(); });
        var samples = new double[6400];
        foreach (bool taskbar in new[] { true, false })
        {
            analyzer.Reset(1, 96000);
            analyzer.SetEnabled(true, taskbar);
            analyzer.Capture(samples, 1024, 2, 0, 96000);
            Require(arrived.WaitOne(2000), "missing first frame");
            analyzer.Capture(samples, taskbar ? 3199 : 799, 2, 0, 96000);
            Require(!arrived.WaitOne(50), "published before next period");
            analyzer.Capture(samples, 1, 2, 0, 96000);
            Require(arrived.WaitOne(2000), "missed non-divisible hop");
        }
    }

    private static void CheckFftHistory()
    {
        var signal = new PlaybackSpectrumSignal();
        var options = new PlaybackSpectrumOptions { DelayMs = 2000, Count = 2 };
        var bins = new float[513];
        var selected = typeof(PlaybackSpectrumSignal).GetField("_selected", Private)!;
        var history = typeof(PlaybackSpectrumSignal).GetField("_history", Private)!;
        for (int i = 1; i <= 512; i++)
        {
            Array.Fill(bins, (float)i);
            signal.Update(new(i, 1, 16 * i, 48000, 1024, bins, bins), 16 * i, TimeSpan.FromMilliseconds(16), options);
            if (i <= 125) continue;
            var current = (PlaybackSpectrumFrame)selected.GetValue(signal)!;
            Require(current.Sequence == i - 125 && current.Left.Span[1] == i - 125 &&
                current.Right.Span[^1] == i - 125, "delayed frame overwritten");
        }
        Require(((Array)history.GetValue(signal)!).Length <= 128, "history exceeds bounded delay");
        signal.Update(default, 11000, TimeSpan.FromMilliseconds(16), options);
        Require(history.GetValue(signal) is null, "paused visualizer retains expired history");
        // 120 Hz 画布仍按既有 16 ms 采样，2 秒延迟必须始终覆盖完整的 240 次刷新。
        for (int i = 0; i <= 720; i++)
        {
            long now = 12000 + i * 1000 / 120;
            Array.Fill(bins, (float)i);
            signal.Update(new(513 + i, 2, now, 48000, 1024, bins, bins), now, TimeSpan.FromSeconds(1d / 120), options);
            var current = (PlaybackSpectrumFrame)selected.GetValue(signal)!;
            if (i < 240)
                Require(!current.IsAvailable, "120 Hz history shortened the configured delay");
            else
                Require(current.Left.Span[0] == i - 240 - i % 2 && now - current.ReceivedAtMs is >= 2000 and < 2016,
                    "120 Hz history lost or overwrote the scheduled frame");
        }
        signal.Update(new(1234, 3, 18016, 48000, 1024, bins, bins), 18016, default, options);
        Require(!((PlaybackSpectrumFrame)selected.GetValue(signal)!).IsAvailable, "old epoch still selected");
    }

    private static void CheckFftPipe()
    {
        string name = "fft-regression-" + Guid.NewGuid().ToString("N");
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        using var server = new PipeStateServer();
        var serving = server.RunAsync(name, Guid.NewGuid(), stop.Token);
        using var client = PipeStateClient.ConnectAsync(name, stop.Token).GetAwaiter().GetResult();
        try
        {
            client.Start();
            var left = new float[513];
            var right = new float[513];
            Publish(1);
            Require(SpinWait.SpinUntil(() => client.CurrentFftSnapshot != null, 3000), "FFT pipe offline");
            var first = client.CurrentFftSnapshot!;
            using var ready = new CountdownEvent(2);
            var a = Task.Run(Read);
            var b = Task.Run(Read);
            Require(ready.Wait(3000), "pipe consumers did not start");
            for (int i = 2; i <= 300; i++) Publish(i);
            Task.WaitAll(a, b);
            Require(first.Left[0] == 1 && first.Right[^1] == 2, "public snapshot mutated after publication");
            client.ClearFftSnapshot();
            Require(client.CurrentFftSnapshot == null, "clearing retained the snapshot");

            void Publish(int i)
            {
                Array.Fill(left, (float)i);
                Array.Fill(right, (float)(i + 1));
                server.PublishFft(new(i, i, 48000, 1024, 512, FftFrameFlags.Available, left, right));
            }

            void Read()
            {
                float[] l = [], r = [];
                Require(client.TryCopyFft(ref l, ref r, out var current), "initial copy");
                float[] ownLeft = l, ownRight = r;
                ready.Signal();
                do
                {
                    stop.Token.ThrowIfCancellationRequested();
                    Require(client.TryCopyFft(ref l, ref r, out current), "copy disappeared");
                    Thread.Yield();
                    Require(l == ownLeft && r == ownRight && current.Epoch == current.Sequence &&
                        !l.AsSpan().ContainsAnyExcept((float)current.Sequence) &&
                        !r.AsSpan().ContainsAnyExcept((float)(current.Sequence + 1)), "torn frame or replaced buffers");
                } while (current.Sequence < 300);
            }
        }
        finally
        {
            stop.Cancel();
            try { serving.GetAwaiter().GetResult(); }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        }
    }
}
