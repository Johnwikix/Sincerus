using System.Security.Cryptography;
using AudioPlayer.Decode;
using AudioPlayer.Playback;
using BassPlayerIpc.Shared;
using WinUIMusicPlayer.AudioConverters;

internal static unsafe partial class Program
{
    private static void RunMqaCoreTests(string scratch)
    {
        string Carrier(string name) => Path.Combine(AppContext.BaseDirectory, "MqaFixtures", $"carrier{name}.wav");
        Run("MQA Core: both rates, partial reads, repeated seeks and exact EOF", () =>
        {
            VerifyCoreFile(Carrier("S"), 96000, 16384, "B111D8023112A3BC14151CAAA5544DBB48C13977A5F3CADE61CE2FEA3BAFCA7F");
            VerifyCoreFile(Carrier("L"), 88200, 16384, "48E0FBFA4CF87F56CD25BD9B3AF525530D54781DF72973138E95554D1ABA24DA");
            VerifyCoreFile(Carrier("B"), 96000, 40960, "8C1EC0FF900600F99C0A8011AB635BD817D214F28EB2B4EF924B6612F9759254");
        });
        Run("MQA Core: local fixed and removable drives only", () =>
        {
            Require(!PcmDecoder.IsLocalCorePath("carrier.wav") && !PcmDecoder.IsLocalCorePath(@"\\server\share\carrier.wav")
                && !PcmDecoder.IsLocalCorePath("//server/share/carrier.wav"), "relative or UNC path allowed");
            foreach (DriveInfo drive in DriveInfo.GetDrives())
            {
                bool local = drive.DriveType is DriveType.Fixed or DriveType.Removable;
                Require(PcmDecoder.IsLocalCorePath(Path.Combine(drive.Name, "carrier.wav")) == local,
                    $"wrong Core drive classification {drive.Name}");
            }
        });
        Run("MQA Core: long-kernel tail saturates after CRC on WAV and FLAC", () =>
        {
            byte[] data = File.ReadAllBytes(Carrier("L"));
            string flac = Path.ChangeExtension(scratch, ".flac");
            foreach (byte peak in new byte[] { 0x7F, 0x80 })
            {
                data[^1] = data[^7] = peak;
                File.WriteAllBytes(scratch, data);
                new FFmpegAudioConverter().Convert(scratch, flac, "flac");
                foreach (string path in new[] { scratch, flac })
                {
                    using var decoder = new PcmDecoder();
                    Require(decoder.Open(path, 88200, 0, mqaCore: MqaCoreMode.Auto) && decoder.IsMqaCore,
                        $"overload fixture rejected {path}");
                    double[] samples = ReadAll(decoder);
                    int limit = peak == 0x7F ? 8388607 : -8388608;
                    Require(samples.Length == 16384 * 2 && samples[^5] * 8388608 == limit
                        && samples[^3] * 8388608 == limit, $"tail wrapped at {peak:X2} in {path}");
                }
            }
        });
        Run("MQA Core: interrupted preroll, tiny reads and replacement seeks", () =>
        {
            foreach (int rate in new[] { 96000, 44100 })
                VerifyCoreSeekReplacement(Carrier("B"), rate);
        });
        Run("MQA Core: session rate, rejected carrier and retry", () =>
        {
            var engine = Engine("WasapiExclusiveEvent");
            Set(engine, "_streamLock", new object());
            byte[] data = File.ReadAllBytes(Carrier("S"));
            data[44 + 231 * 6 + 4] ^= 1;
            File.WriteAllBytes(scratch, data);
            using (var damaged = new PcmDecoder())
            {
                Require(damaged.Open(scratch, 88200, 0, mqaCore: MqaCoreMode.Pinned), "bad control did not open");
                foreach (int ms in new[] { 100, 140 })
                {
                    Require(damaged.SeekToMs(ms), "seek into damaged stream failed");
                    try
                    {
                        damaged.Read(new double[62]);
                        throw new InvalidOperationException("damaged preroll accepted");
                    }
                    catch (InvalidDataException) { }
                }
            }
            using (var failed = Session.Open(engine, scratch, RenderKind.Pcm, 88200, 0, 300, mqaCore: MqaCoreMode.Pinned))
            {
                Require(failed != null && SpinWait.SpinUntil(() => failed.DecodeFailure != null, 3000)
                    && failed.DecodeFailure is InvalidDataException && !failed.IsDrained, "bad control accepted");
            }
            using var session = Session.Open(engine, Carrier("S"), RenderKind.Pcm, 88200, 0, 300, mqaCore: MqaCoreMode.Auto)
                ?? throw new InvalidDataException("Core session failed");
            Require(session.IsMqaCore && session.SampleRate == 96000 && session.Channels == 2
                && SpinWait.SpinUntil(() => session.InputEnded, 3000) && session.ReadyFrames == 16384,
                $"retry failed {session.DecodeFailure}");
            session.RequestSeek(100, 42);
            Require(SpinWait.SpinUntil(() => session.CompletedSeekId == 42 && session.InputEnded, 3000)
                && session.ReadyFrames == 6784, $"session seek failed {session.DecodeFailure}");
            WriteMqaWave(scratch, MqaHeader, 16);
            using var wrongDepth = new PcmDecoder();
            Require(wrongDepth.Open(scratch, 88200, 0, mqaCore: MqaCoreMode.Auto) && !wrongDepth.IsMqaCore, "16-bit carrier accepted");
        });
        Run("MQA Core: ordinary prefix replay, tag-only FLAC and unsupported carriers", () =>
        {
            WriteMqaWave(scratch, "", tail: 120000);
            VerifyOrdinaryReplay(scratch);
            using (var cancelled = new PcmDecoder())
                Require(!cancelled.Open(scratch, 88200, 0, cancellationToken: new(true), mqaCore: MqaCoreMode.Auto),
                    "cancelled probe opened");
            string flac = Path.ChangeExtension(scratch, ".flac");
            new FFmpegAudioConverter().Convert(scratch, flac, "flac");
            File.WriteAllBytes(flac, AddMqaTag(File.ReadAllBytes(flac), "MQAENCODER=test"));
            VerifyOrdinaryReplay(flac);
            WriteMqaWave(scratch, MqaHeader, 16);
            VerifyOrdinaryReplay(scratch);
            WriteMqaWave(scratch, MqaHeader, rate: 96000);
            VerifyOrdinaryReplay(scratch);
            using var clip = new PcmDecoder();
            Require(clip.Open(Carrier("S"), 88200, 0, sampleRange: new(0, 3000, 48000), mqaCore: MqaCoreMode.Auto)
                && !clip.IsMqaCore && clip.SampleRate == 48000, "CUE slice entered Core");
        });
        Run("MQA Core: ordinary 24-bit FLAC with recoverable trailing junk", () =>
        {
            WriteMqaWave(scratch, "", rate: 44100, offset: 0, tail: 11025);
            string flac = Path.ChangeExtension(scratch, ".flac");
            new FFmpegAudioConverter().Convert(scratch, flac, "flac");
            using (var stream = new FileStream(flac, FileMode.Append, FileAccess.Write))
                for (byte i = 0; i < 64; i++) stream.WriteByte(i);
            VerifyOrdinaryReplay(flac, 11025);
        });
        if (Environment.GetEnvironmentVariable("AP_TEST_TINY_FLAC") is { } tiny)
            Run("MQA Core: ordinary FLAC past probe frame cap", () => VerifyOrdinaryReplay(tiny));
        Run("MQA Core: mono, control-only negatives and single-bit damage", () =>
        {
            WriteMqaWave(scratch, MqaHeader[..^1] + "0");
            VerifyOrdinaryReplay(scratch);
            WriteMqaWave(scratch, MqaHeader[..^2], tail: 0);
            VerifyOrdinaryReplay(scratch);
            WriteMqaWave(scratch, MqaHeader, offset: 96001);
            VerifyOrdinaryReplay(scratch);
            var mono = File.ReadAllBytes(scratch);
            mono[22] = 1;
            System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(mono.AsSpan(28), 48000 * 3);
            mono[32] = 3;
            File.WriteAllBytes(scratch, mono);
            VerifyOrdinaryReplay(scratch);
        });
        Run("MQA Core: post-decode resampling, shared fallback mix, continuous seek", () =>
        {
            foreach (int channels in new[] { 1, 2, 6 })
            {
                using var decoder = new PcmDecoder();
                Require(decoder.Open(Carrier("B"), 88200, 0, forceRate: 48000, forceChannels: channels,
                    mqaCore: MqaCoreMode.Auto) && decoder.IsMqaCore && decoder.CoreSampleRate == 96000
                    && decoder.SampleRate == 48000 && decoder.Channels == channels, "device mix negotiation");
                double[] full = ReadAll(decoder);
                Require(full.Length == 20480 * channels && full.Any(x => x != 0), "resampled duration or silence");
                Require(decoder.SeekToMs(101), "resampled seek rejected");
                Require(full.AsSpan(4848 * channels).SequenceEqual(ReadAll(decoder)), "resampled seek phase changed");
            }
            using var fixedRate = new PcmDecoder();
            Require(fixedRate.Open(Carrier("L"), 88200, 0, enhancement: SpectralEnhancementMode.LossyAndLowRateLossless,
                resampleMode: PcmResampleMode.Fixed, resampleTargetRate: 176400, mqaCore: MqaCoreMode.Auto)
                && fixedRate.IsMqaCore && !fixedRate.EnhancementActive && fixedRate.SampleRate == 176400
                && ReadAll(fixedRate).Length == 32768 * 2, "Core and enhancement/resampling ordering");
        });
        if (!MqaExperiment.RequiresCore)
        {
            Run("MQA Core: shared route, next-open preference, stale preload and active state", () =>
                VerifyCoreEngine(Carrier("S")));
            Run("MQA Core: prepared occurrence preserves identity across pause, seek, failure and retry", () =>
                VerifyPreparedCore(Carrier("S")));
            Run("MQA Core: existing software gain, DoP, Native DSD and Atmos routes", () =>
                VerifyCoreRouting(Carrier("S")));
        }
        if (MqaExperiment.RequiresCore)
            Run("MQA Core: capture rejects missing endpoints, other files, streams and shared output", () =>
            {
                var engine = Engine("WasapiExclusivePush");
                Set(engine, "_streamLock", new object());
                string path = Carrier("S");
                Require(OpenTestSession(engine, path, false, null) == null, "default endpoint accepted");
                engine.WasapiEndpointId = "wrong-endpoint";
                Require(OpenTestSession(engine, path, false, null) == null, "different endpoint accepted");
                engine.WasapiEndpointId = Environment.GetEnvironmentVariable("AP_MQA_CORE_ENDPOINT");
                Require(OpenTestSession(engine, Carrier("B"), false, null) == null, "other carrier accepted");
                Require(OpenTestSession(engine, path, true, null) == null, "shared fallback accepted");
                Require(!engine.HandleStreamCommand(new() { Method = "capabilities" }).Accepted, "stream entry allowed");
                engine.OutputMode = "WasapiShared";
                Require(OpenTestSession(engine, path, false, null) == null, "shared mode accepted");
                engine.OutputMode = "WasapiExclusiveEvent";
                using var selected = OpenTestSession(engine, path, false, null);
                Require(selected is { IsMqaCore: true, SampleRate: 96000 }, "explicit route rejected");
            });
        if (Environment.GetEnvironmentVariable("AP_TEST_NORTH_COUNTRY") is { } rejected)
            Run("MQA Core: late CRC failure never becomes normal EOF", () =>
            {
                var engine = Engine("WasapiExclusiveEvent");
                Set(engine, "_streamLock", new object());
                using var session = Session.Open(engine, rejected, RenderKind.Pcm, 88200, 0, 300, mqaCore: MqaCoreMode.Auto)
                    ?? throw new InvalidDataException("FLAC session failed");
                var timer = System.Diagnostics.Stopwatch.StartNew();
                double[] buffer = new double[8192];
                long frames = 0;
                while (session.DecodeFailure == null && !session.InputEnded && timer.ElapsedMilliseconds < 30000)
                {
                    int got = session.ReadPcm(buffer, 4096);
                    if (got == 0) Thread.Sleep(1);
                    frames += got;
                }
                Require(frames > 96000 && session.DecodeFailure is InvalidDataException failure
                    && failure.Message.Contains("checksum") && !session.IsDrained
                    && session.ReadPcm(buffer, 4096) == 0 && buffer.AsSpan().IndexOfAnyExcept(0.0) == -1,
                    $"expected a late checksum rejection, got {session.DecodeFailure}");
                VerifyWatchdogFailure(engine, session);
                var failureState = engine.GetDspState().Mqa;
                Require(failureState is { PlaybackId: 61, CoreStatus: MqaCoreStatus.Failed, CoreSampleRate: 0 }
                    && !engine.IsPlaying && engine.GetDspState().Mqa == failureState, "failure did not survive disposal");
                Invoke(engine, "BeginLocalTrack");
                Require(engine.GetDspState().Mqa == default, "failure leaked into new occurrence");
                Console.WriteLine($"[mqa] Rejected after {frames} rendered frames: {session.DecodeFailure!.Message}");
            });
        if (Environment.GetEnvironmentVariable("AP_TEST_ROMANCE") is { } romance)
        {
            Run("MQA Core: Romance disabled preserves every original sample, shared 48 kHz mix", () =>
            {
                using var original = new PcmDecoder();
                Require(original.Open(romance, 88200, 0) && original.SampleRate == 44100 && !original.IsMqaCore,
                    "disabled Core changed FLAC format");
                using var md5 = IncrementalHash.CreateHash(HashAlgorithmName.MD5);
                double[] samples = new double[8192];
                byte[] packed = new byte[3 * samples.Length];
                int read;
                long frames = 0;
                while ((read = original.Read(samples)) > 0)
                {
                    for (int i = 0; i < read * 2; i++)
                    {
                        int value = (int)(samples[i] * 8388608);
                        packed[i * 3] = (byte)value;
                        packed[i * 3 + 1] = (byte)(value >> 8);
                        packed[i * 3 + 2] = (byte)(value >> 16);
                    }
                    md5.AppendData(packed, 0, read * 6);
                    frames += read;
                }
                Require(frames == 4311216 && Convert.ToHexString(md5.GetHashAndReset()) == "2F9D61F47ACF1A7A501ECD7DCFBFD132",
                    "disabled Core changed carrier PCM");
                using var mixed = new PcmDecoder();
                Require(mixed.Open(romance, 88200, 0, forceRate: 48000, forceChannels: 2, mqaCore: MqaCoreMode.Auto)
                    && mixed.IsMqaCore && mixed.SampleRate == 48000 && mixed.CoreSampleRate == 88200,
                    "Core rate lost in forced shared mix");
                Require(mixed.Read(samples) > 0, "missing real FLAC shared output");
            });
            Run("MQA Core: seek interrupted by newer seek and early shutdown", () =>
            {
                var engine = Engine("WasapiExclusiveEvent");
                Set(engine, "_streamLock", new object());
                using var session = Session.Open(engine, romance, RenderKind.Pcm, 88200, 0, 300, mqaCore: MqaCoreMode.Auto)
                    ?? throw new InvalidDataException("FLAC session failed");
                session.RequestSeek(95000, 1);
                Require(SpinWait.SpinUntil(() => session.CompletedSeekId == 1, 3000), "first seek not observed");
                session.RequestSeek(120, 2);
                Require(SpinWait.SpinUntil(() => session.CompletedSeekId == 2 && session.ReadyFrames > 0, 3000),
                    "replacement seek starved");
                session.RequestSeek(97000, 3);
                Require(SpinWait.SpinUntil(() => session.CompletedSeekId == 3, 3000), "last seek not observed");
                session.Dispose();
                Require(session.DecodeCompletion.Wait(3000) && session.DecodeFailure == null, "cancelled decode did not retire");
            });
            Run("MQA Core: Romance whole FLAC and seek slices", () =>
                VerifyCoreFile(romance, 88200, 8622432, "7DEF1C997E3ECBDE7D0BDCDFD8D81FFB5979AE6B7BDDBF24E11149845EB902DF"));
        }
    }

    private static void VerifyCoreSeekReplacement(string path, int rate)
    {
        using var decoder = new PcmDecoder();
        Require(decoder.Open(path, 88200, 0, forceRate: rate, mqaCore: MqaCoreMode.Auto) && decoder.IsMqaCore,
            "Core not selected");
        double[] continuous = ReadAll(decoder);
        double[] block = new double[2 * 31];
        var random = new Random(1281);
        foreach (int target in new[] { 210, 0 })
        {
            Require(decoder.SeekToMs(400), "preroll seek failed");
            int checks = 0;
            decoder.InterruptPreroll = () => ++checks >= 12;
            Require(decoder.Read(block) == 0 && checks >= 12, "preroll not interrupted");
            decoder.InterruptPreroll = null;
            int[] targets = [target, 320, 320, 321, 319, 80, 401, 0];
            for (int step = 0; step < targets.Length + 32; step++)
            {
                int ms = step < targets.Length ? targets[step] : random.Next(410);
                Require(decoder.SeekToMs(ms), "replacement seek rejected");
                int pos = (ms * rate + 500) / 1000;
                for (int read = 0; read < 20; read++)
                {
                    int capacity = read == 0 ? 1 : random.Next(1, 32);
                    int frames = decoder.Read(block.AsSpan(0, 2 * capacity));
                    Require(frames > 0 && block.AsSpan(0, 2 * frames).SequenceEqual(continuous.AsSpan(2 * pos, 2 * frames)),
                        $"replacement seek mismatch at {pos}/{rate}");
                    pos += frames;
                }
            }
            Require(decoder.SeekToMs(999) && decoder.Read(block) == 0 && decoder.Read(block) == 0, "past EOF");
        }
        Require(decoder.SeekToMs(207) && ReadAll(decoder).AsSpan().SequenceEqual(continuous.AsSpan(2 * ((207 * rate + 500) / 1000))),
            "replay after EOF diverged");
    }

    private static void VerifyCoreRouting(string path)
    {
        var engine = Engine("DirectSound");
        Set(engine, "_streamLock", new object());
        Set(engine, "_dspSettings", new DspSettings { IsEnabled = false });
        engine.UpdateSettings(new() { OutputMode = "DirectSound", BassOutputDeviceId = -1,
            Latency = 300, DsdPcmFreq = 88200, IsDopEnabled = true, Volume = 0.25f, MqaCoreEnabled = true });
        Invoke(engine, "BeginLocalTrack");
        using var active = OpenTestSession(engine, path, false, null)
            ?? throw new InvalidDataException("Core volume session failed");
        using var raw = new PcmDecoder();
        Require(active.IsMqaCore && SpinWait.SpinUntil(() => active.InputEnded, 3000)
            && raw.Open(path, 88200, 0, mqaCore: MqaCoreMode.Auto), "missing Core gain baseline");
        var expected = ReadAll(raw);
        var output = new double[expected.Length];
        active.FillPcm(output, expected.Length / 2);
        Require(active.SubmittedFrames == expected.Length / 2, "gain dropped frames");
        for (int i = 0; i < output.Length; i++)
            Require(output[i] == expected[i] * 0.25, "normal software gain bypassed");

        WriteDsfFixture();
        string dsd = Path.Combine(AppContext.BaseDirectory, "switch-test.dsf");
        engine.OutputMode = "WasapiExclusiveEvent";
        using var dop = OpenTestSession(engine, dsd, false, null);
        engine.OutputMode = "ASIO";
        using var native = OpenTestSession(engine, dsd, false, null);
        Require(dop?.Kind == RenderKind.Dop && native?.Kind == RenderKind.NativeDsd, "Core intercepted DSD");
        engine.ExperimentalAtmosPassthrough = true;
        engine.AtmosEndpointId = "mock-hdmi";
        using var atmos = OpenTestSession(engine, Path.Combine(AppContext.BaseDirectory, "Fixtures", "eac3-5.1.m4a"), false, null);
        Require(atmos?.Kind == RenderKind.Eac3, "Core intercepted Atmos");
    }

    private static void VerifyPreparedCore(string path)
    {
        var engine = Engine("WasapiShared");
        Set(engine, "_streamLock", new object());
        using var service = new AudioPlayer.PlayerIpcService();
        Set(service, "_engine", engine);
        Set(engine, "_ipc", service);
        var settings = new IpcSetting { OutputMode = "WasapiShared", BassOutputDeviceId = -1,
            Latency = 300, DsdPcmFreq = 88200, IsDopEnabled = true, MqaCoreEnabled = true };
        engine.UpdateSettings(settings);
        byte[] packet = new byte[IpcConstants.MaxRequestSize];
        Require(service.HandleCommand(CommandId.SetAudioOccurrence, packet.AsSpan(0, 4)).Type == MessageTypeId.Failed,
            "truncated occurrence accepted");

        foreach (var invalid in new[] { "", "bad\0path" })
        {
            int length = BinarySerializer.WritePlayOccurrence(packet, 70, invalid);
            Require(service.HandleCommand(CommandId.SetAudioOccurrence, packet.AsSpan(0, length)).Type == MessageTypeId.Failed,
                "bad path accepted");
        }

        Session Prepare(long id)
        {
            int size = BinarySerializer.WritePlayOccurrence(packet, id, path);
            Require(service.HandleCommand(CommandId.SetAudioOccurrence, packet.AsSpan(0, size)).Type == MessageTypeId.Success
                && !engine.IsPlaying, "SetAudioOccurrence started playback");
            engine.ChangingSetting();
            var current = (Session?)typeof(PlaybackEngine).GetField("_session", Private)!.GetValue(engine);
            Require(current != null && !engine.IsPlaying && SpinWait.SpinUntil(() => engine.TryCaptureProgress(out var state)
                && state.PlaybackId == id && !state.Playing, 3000), $"prepared identity lost for {id}");
            Require(!(bool)typeof(PlaybackEngine).GetField("_hasPendingInput", Private)!.GetValue(engine)!,
                "prepared input still pending");
            return current!;
        }

        var active = Prepare(71);
        Require(SpinWait.SpinUntil(() => active.InputEnded, 3000) && active.IsMqaCore, "Core not prepared");
        // Only resume an already prepared session through a simulated output, never open a device.
        Set(engine, "_output", new CorrectionOutput("no-device"));
        engine.PlayButton();
        Require(engine.IsPlaying && engine.GetDspState().Mqa is { PlaybackId: 71, CoreSampleRate: 96000 },
            "first resume lost occurrence");
        engine.PlayButton();
        engine.ChangeWaveChannelTime(68, 19);
        Require(!engine.IsPlaying && SpinWait.SpinUntil(() => active.CompletedSeekId == 19, 3000),
            "paused seek did not complete");
        engine.PlayButton();
        Require(SpinWait.SpinUntil(() => engine.TryCaptureProgress(out var progress) && progress.Playing
            && progress.CurrentMs == 68 && progress.PlaybackId == 71, 3000), "paused seek lost progress");
        Set(active, "_decodeFailure", new InvalidDataException("test checksum"));
        Invoke(engine, "WatchdogTick");
        Require(!engine.IsPlaying && engine.GetDspState().Mqa is { PlaybackId: 71, CoreStatus: MqaCoreStatus.Failed },
            "watchdog did not retire failed Core");
        var retry = Prepare(72);
        Require(retry.IsMqaCore && retry.DecodeFailure == null, "retry lost Core");
        Set(retry, "_decodeFailure", new InvalidDataException("test checksum"));
        Invoke(engine, "WatchdogTick");
        settings.MqaCoreEnabled = false;
        engine.UpdateSettings(settings);
        Require(engine.GetDspState().Mqa is { PlaybackId: 72, CoreStatus: MqaCoreStatus.Failed },
            "preference erased failure");
        Require(!Prepare(73).IsMqaCore && engine.GetDspState().Mqa.CoreStatus == MqaCoreStatus.None,
            "retry restored stale Core despite opt out");
    }

    private static void VerifyWatchdogFailure(PlaybackEngine engine, Session session)
    {
        using var service = new AudioPlayer.PlayerIpcService();
        var server = (PipeStateServer)typeof(AudioPlayer.PlayerIpcService).GetField("_stateServer", Private)!.GetValue(service)!;
        using var stop = new CancellationTokenSource(10000);
        string name = "CoreFailure-" + Guid.NewGuid().ToString("N");
        Task run = server.RunAsync(name, Guid.NewGuid(), stop.Token);
        using var client = PipeStateClient.ConnectAsync(name, stop.Token).GetAwaiter().GetResult();
        try
        {
            int ended = 0, stopped = 0;
            client.NotificationReceived += (type, payload) =>
            {
                if (type == MessageTypeId.PlayEnded) Interlocked.Increment(ref ended);
                if (type == MessageTypeId.PlayState && payload.Span[0] == 0) Interlocked.Increment(ref stopped);
            };
            client.Start();
            Set(engine, "_activePlaybackId", 61L);
            Set(engine, "_ipc", service);
            Set(engine, "_output", new CorrectionOutput("no-device"));
            Invoke(engine, "SetSession", session);
            engine.IsPlaying = true;
            Invoke(engine, "WatchdogTick");
            Invoke(engine, "WatchdogTick");
            Require(SpinWait.SpinUntil(() => client.CurrentDspState?.State.Mqa is
                { PlaybackId: 61, CoreStatus: MqaCoreStatus.Failed, CoreSampleRate: 0 }
                && Volatile.Read(ref stopped) == 1, 3000), "failure or stop missing on state pipe");
            Require(Volatile.Read(ref ended) == 0 && !engine.IsPlaying, "Core failure advanced playback");
        }
        finally
        {
            Set(engine, "_ipc", null);
            stop.Cancel();
            try { run.GetAwaiter().GetResult(); }
            catch (OperationCanceledException) { }
        }
    }

    private static double[] ReadAll(PcmDecoder decoder)
    {
        var samples = new List<double>();
        double[] block = new double[127 * decoder.Channels];
        int frames;
        while ((frames = decoder.Read(block)) > 0)
            samples.AddRange(block.AsSpan(0, frames * decoder.Channels));
        return samples.ToArray();
    }

    private static void VerifyOrdinaryReplay(string path, int expectedFrames = 0)
    {
        using var original = new PcmDecoder();
        using var probed = new PcmDecoder();
        Require(original.Open(path, 88200, 0) && probed.Open(path, 88200, 0, mqaCore: MqaCoreMode.Auto)
            && !probed.IsMqaCore && probed.SampleRate == original.SampleRate, "ordinary PCM route changed");
        var first = ReadAll(original);
        Require(ReadAll(probed).AsSpan().SequenceEqual(first), "probe dropped or repeated PCM");
        if (expectedFrames > 0)
        {
            Require(first.Length == 2 * expectedFrames && probed.Mqa != null, "short FLAC lost valid samples");
            Require(probed.SeekToMs(0) && ReadAll(probed).AsSpan().SequenceEqual(first), "short FLAC replay mismatch");
        }
    }

    private static void VerifyCoreEngine(string path)
    {
        var engine = Engine("WasapiShared");
        Set(engine, "_streamLock", new object());
        var settings = new IpcSetting { OutputMode = "WasapiShared", BassOutputDeviceId = -1, Latency = 300,
            DsdPcmFreq = 88200, IsDopEnabled = true, Volume = 0.25f, MqaCoreEnabled = true };
        engine.UpdateSettings(settings);
        Invoke(engine, "BeginLocalTrack");
        using var active = OpenTestSession(engine, path, false, null) ?? throw new InvalidDataException("shared open");
        Require(active.IsMqaCore && !active.IsPinnedCore && active.SampleRate == 96000, "shared Core not selected");
        Set(engine, "_activePlaybackId", 17L);
        Invoke(engine, "SetSession", active);
        Require(SpinWait.SpinUntil(() => engine.GetDspState().Mqa is { PlaybackId: 17, CoreStatus: MqaCoreStatus.Active,
            CoreSampleRate: 96000, Evidence: MqaEvidence.ControlPacket }, 3000), "missing active state");
        settings.MqaCoreEnabled = false;
        engine.UpdateSettings(settings);
        using var reopened = OpenTestSession(engine, path, false, null);
        Require(reopened?.IsMqaCore == true && engine.GetDspState().Mqa.CoreSampleRate == 96000,
            "preference changed current session during reopen");
        using var preload = Session.Open(engine, path, RenderKind.Pcm, 88200, 0, 300, requiredPcmFormat: active,
            mqaCore: MqaCoreMode.Auto);
        Require(preload == null, "Core was preloaded for crossfade");
        Invoke(engine, "BeginLocalTrack");
        using var next = OpenTestSession(engine, path, false, null);
        Require(next is { IsMqaCore: false, SampleRate: 48000 }, "preference did not apply at next open");
        Invoke(engine, "SetSession", next);
        Require(engine.GetDspState().Mqa.CoreStatus == MqaCoreStatus.None, "previous Core status retained");
    }

    private static void VerifyCoreFile(string path, int rate, int frames, string hash)
    {
        using var normal = new PcmDecoder();
        using var decoder = new PcmDecoder();
        Require(normal.Open(path, 88200, 0) && !normal.IsMqaCore && normal.SampleRate == rate / 2, "default route changed");
        Require(decoder.Open(path, 88200, 0, mqaCore: MqaCoreMode.Auto) && decoder.IsMqaCore
            && decoder.SampleRate == rate && decoder.TotalMs == normal.TotalMs, $"Core format mismatch {rate}");
        var buffer = new double[2 * 8192];
        var bytes = new byte[frames * 6];
        var random = new Random(42);
        int total = 0;
        int got;
        while ((got = decoder.Read(buffer.AsSpan(0, random.Next(1, 8193) * 2))) != 0)
        {
            int index = total * 6;
            for (int i = 0; i < got * 2; i++)
            {
                int word = (int)(buffer[i] * 8388608);
                bytes[index++] = (byte)word;
                bytes[index++] = (byte)(word >> 8);
                bytes[index++] = (byte)(word >> 16);
            }
            total += got;
        }
        Require(total == frames && decoder.Read(buffer) == 0, $"Core length mismatch: {total}");
        Require(Convert.ToHexString(SHA256.HashData(bytes)) == hash, "Core PCM24 digest mismatch");
        foreach (long ms in new long[] { 1, decoder.TotalMs - 3, 0, 79, 31 })
        {
            Require(decoder.SeekToMs(ms), "Core seek rejected");
            int start = checked((int)((ms * rate + 500) / 1000));
            int take = Math.Min(1001, frames - start);
            for (int offset = 0; offset < take; offset += got)
            {
                got = decoder.Read(buffer.AsSpan(0, 2 * Math.Min(31, take - offset)));
                Require(got > 0, "early Core EOF after seek");
                for (int i = 0; i < got * 2; i++)
                {
                    int index = (start + offset) * 6 + 3 * i;
                    int word = (bytes[index] << 8 | bytes[index + 1] << 16 | bytes[index + 2] << 24) >> 8;
                    Require(buffer[i] * 8388608 == word, $"sample mismatch at {ms} ms");
                }
            }
        }
    }
}
