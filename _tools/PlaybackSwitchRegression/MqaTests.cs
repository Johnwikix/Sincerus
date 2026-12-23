using System.Buffers.Binary;
using System.Text;
using AudioPlayer.Decode;
using AudioPlayer.Playback;
using BassPlayerIpc.Shared;
using WinUIMusicPlayer.AudioConverters;

internal static unsafe partial class Program
{
    // Reconstructed from the §4.4 field table in audioburro/mqa (4b00b659), not the truncated
    // bit string in that example. 48 kHz carrier, original 192 kHz, 143 payload bits, checksum 14.
    private const string MqaHeader =
        "1010101111100000010010011000110010001000010101000010000100001000" +
        "0000010010100000001010001101000000000000100000000100001111000111" +
        "1111100110001100111";

    private const string MqaHeader44100 =
        "1010101111100000010010011000110010001000011100000000000100001000" +
        "0000010010100000001010001101000000000000100000000100001111000111" +
        "1111100110001101111";

    private static void RunMqaTests()
    {
        FFmpeg.AutoGen.ffmpeg.RootPath = AppContext.BaseDirectory;
        var dir = Directory.CreateTempSubdirectory("MqaRegression-");
        string wav = Path.Combine(dir.FullName, "carrier.wav");
        string flac = Path.Combine(dir.FullName, "carrier.flac");
        try
        {
            Run("MQA: real FFmpeg WAV probe across packets, all control planes, exact PCM", () =>
            {
                foreach (int depth in new[] { 16, 24 })
                for (int plane = 0; plane < 8; plane++)
                {
                    WriteMqaWave(wav, MqaHeader, depth, plane);
                    Require(MqaFileProbe.Detect(wav, default) == true, $"file probe depth={depth} plane={plane}");
                    Require(ProbeMqaFile(wav) == new MqaInfo(41, MqaEvidence.ControlPacket, 192000), $"depth={depth} plane={plane}");
                }
            });
            Run("MQA: original rate before resampling, FLAC round trip and real decode thread", () =>
            {
                WriteMqaWave(wav, MqaHeader44100, rate: 44100);
                Require(ProbeMqaFile(wav) == new MqaInfo(41, MqaEvidence.ControlPacket, 352800), "44.1 kHz rate family");
                WriteMqaWave(wav, MqaHeader);
                new FFmpegAudioConverter().Convert(wav, flac, "flac");
                Require(MqaFileProbe.Detect(flac, default) == true, "untagged FLAC");
                var expected = new MqaInfo(41, MqaEvidence.ControlPacket, 192000);
                Require(ProbeMqaFile(flac, forceRate: 96000) == expected, "FLAC carrier not detected");
                var engine = Engine("WasapiShared");
                Set(engine, "_streamLock", new object());
                using var session = Session.Open(engine, flac, RenderKind.Pcm, 88200, 0, 300)
                    ?? throw new InvalidOperationException("PCM session not opened");
                Set(engine, "_session", session);
                Set(engine, "_activePlaybackId", 41L);
                Require(SpinWait.SpinUntil(() => engine.GetDspState().Mqa == expected, 3000), "engine missed active detection");
                Set(engine, "_outputEnded", true);
                Require(engine.GetDspState().Mqa == default, "ended output retained MQA");
            });
            Run("MQA: invalid checksum, truncated or wrong-rate control, bounded scanning, CUE crop", () =>
            {
                WriteMqaWave(wav, MqaHeader[..^1] + "0");
                Require(MqaFileProbe.Detect(wav, default) == false, "bad checksum marked as MQA");
                Require(ProbeMqaFile(wav) == default, "bad checksum accepted");
                WriteMqaWave(wav, MqaHeader[..^2], tail: 0);
                Require(ProbeMqaFile(wav) == default, "truncated packet accepted");
                WriteMqaWave(wav, MqaHeader, rate: 44100);
                Require(ProbeMqaFile(wav) == default, "wrong carrier accepted");
                WriteMqaWave(wav, MqaHeader, offset: 96001);
                Require(ProbeMqaFile(wav) == default, "probe exceeded 2 s");
                WriteMqaWave(wav, MqaHeader, offset: 0);
                Require(ProbeMqaFile(wav, range: new(201, 2048, 48000)) == default, "CUE inherited preroll");
            });
            Run("MQA: FLAC encoder tag is only a hint and false-like values are ignored", () =>
            {
                WriteMqaWave(wav, "");
                new FFmpegAudioConverter().Convert(wav, flac, "flac");
                var original = File.ReadAllBytes(flac);
                Require(MqaFileProbe.Detect(flac, default) == false, "ordinary file marked MQA");
                Require(ProbeMqaFile(flac) == default, "ordinary audio marked MQA");
                File.WriteAllBytes(flac, AddMqaTag(original, "MQAENCODER=MQAEncode v1.1"));
                Require(MqaFileProbe.Detect(flac, default) == false, "forged tag");
                Require(ProbeMqaFile(flac) == new MqaInfo(41, MqaEvidence.Tag, 0), "tag was lost or presented as confirmed");
                File.WriteAllBytes(flac, AddMqaTag(original, "MQAENCODERVERSION=false"));
                Require(ProbeMqaFile(flac) == default, "disabled tag was recognized");
            });
            Run("MQA: local prefix budgets, cancellation, retry and short files", () =>
            {
                Require(MqaFileProbe.Detect("https://example.invalid/song.mqa.flac", default) == false, "remote input");
                Require(MqaFileProbe.Detect(wav + ".flac", default) == null, "missing file");
                File.WriteAllBytes(wav, "RIFF"u8.ToArray());
                Require(MqaFileProbe.Detect(wav, default) == null, "damaged file");
                WriteMqaWave(wav, "", offset: 0, tail: 500);
                using (var broken = File.OpenWrite(wav)) broken.SetLength(44 + 100 * 6);
                Require(MqaFileProbe.Detect(wav, default) == null, "truncated PCM cached as negative");
                WriteMqaWave(wav, MqaHeader, offset: 0, tail: 0);
                try
                {
                    MqaFileProbe.Detect(wav, new CancellationToken(true));
                    throw new InvalidOperationException("ignored cancellation");
                }
                catch (OperationCanceledException) { }
                Require(MqaFileProbe.Detect(wav, default) == true, "short final frame or retry");
                WriteMqaWave(wav, MqaHeader[..^1], offset: 0, tail: 0);
                Require(MqaFileProbe.Detect(wav, default) == false, "truncated control packet");
                WriteMqaWave(wav, MqaHeader, offset: 96001);
                Require(MqaFileProbe.Detect(wav, default) == false, "late packet");
                foreach (string name in new[] { "AP_TEST_ROMANCE", "AP_TEST_NORTH_COUNTRY" })
                {
                    if (Environment.GetEnvironmentVariable(name) is { Length: > 0 } path)
                        Require(MqaFileProbe.Detect(path, default) == true, name);
                }
            });
            RunMqaCoreTests(wav);
            Run("MQA: legacy settings, Core switch and cache path extension", TestMqaSettings);
            Run("MQA: DSP v10/v11/v12 and real named pipe state replacement", TestMqaPipe);
        }
        finally
        {
            File.Delete(flac);
            File.Delete(wav);
            dir.Delete();
        }
    }

    private static MqaInfo ProbeMqaFile(string file, int? forceRate = null, AudioSampleRange? range = null)
    {
        using var normal = new PcmDecoder();
        using var inspected = new PcmDecoder();
        Require(normal.Open(file, 88200, 0, forceRate, sampleRange: range)
            && inspected.Open(file, 88200, 0, forceRate, sampleRange: range), "fixture open failed");
        inspected.EnableMqaDetection();
        Require(normal.Mqa == null && inspected.Mqa != null, "probe was not opt-in or fixture unsupported");
        double[] first = new double[1006], second = new double[1006];
        int total = 0;
        while (true)
        {
            int frames = inspected.Read(first);
            Require(frames == normal.Read(second) && first.AsSpan(0, frames * 2).SequenceEqual(second.AsSpan(0, frames * 2)),
                "MQA inspection changed samples or length");
            if (frames == 0) break;
            total += frames;
        }
        Require(total > 0, "no decoded audio");
        var result = inspected.Mqa!.Snapshot(41);
        Require(inspected.Mqa.Snapshot(0) == default, "missing occurrence accepted");
        Require(inspected.SeekToMs(0) && inspected.Mqa.Snapshot(41) == result, "seek lost confirmed source");
        return result;
    }

    private static void WriteMqaWave(string path, string bits, int depth = 24, int plane = 2, int rate = 48000,
        int offset = 4090, int tail = 4096)
    {
        int frames = offset + bits.Length + tail;
        int stride = depth / 4;
        using var writer = new BinaryWriter(File.Create(path));
        writer.Write("RIFF"u8);
        writer.Write(36 + frames * stride);
        writer.Write("WAVEfmt "u8);
        writer.Write(16);
        writer.Write((short)1);
        writer.Write((short)2);
        writer.Write(rate);
        writer.Write(rate * stride);
        writer.Write((short)stride);
        writer.Write((short)depth);
        writer.Write("data"u8);
        writer.Write(frames * stride);
        for (int i = 0; i < frames; i++)
        {
            int delta = i >= offset && i < offset + bits.Length && bits[i - offset] == '1' ? 1 << plane : 0;
            short left = (short)(i * 31 - 12000);
            if (depth == 24) writer.Write((byte)i);
            writer.Write(left);
            if (depth == 24) writer.Write((byte)(i >> 7));
            writer.Write((short)(left ^ delta));
        }
    }

    // Append a Vorbis comment without re-encoding any FLAC frame.
    private static byte[] AddMqaTag(byte[] file, string comment)
    {
        for (int at = 4; at + 4 < file.Length;)
        {
            int length = BinaryPrimitives.ReadInt32BigEndian(file.AsSpan(at)) & 0xffffff;
            int end = at + 4 + length;
            if ((file[at] & 0x7f) == 4)
            {
                byte[] addition = Encoding.UTF8.GetBytes(comment);
                byte[] bytes = new byte[file.Length + addition.Length + 4];
                file.AsSpan(0, end).CopyTo(bytes);
                file.AsSpan(end).CopyTo(bytes.AsSpan(end + addition.Length + 4));
                BinaryPrimitives.WriteInt32BigEndian(bytes.AsSpan(at), file[at] << 24 | (length + addition.Length + 4));
                int countOffset = at + 8 + BinaryPrimitives.ReadInt32LittleEndian(file.AsSpan(at + 4));
                int count = BinaryPrimitives.ReadInt32LittleEndian(file.AsSpan(countOffset));
                BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(countOffset), count + 1);
                BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(end), addition.Length);
                addition.CopyTo(bytes.AsSpan(end + 4));
                return bytes;
            }
            if ((file[at] & 128) != 0) break;
            at = end;
        }
        throw new InvalidDataException("No FLAC comment block");
    }

    private static void TestMqaSettings()
    {
        var bytes = new byte[2048];
        foreach (string? root in new[] { null, "", @"C:\音频缓存" })
        foreach (bool enabled in new[] { false, true })
        {
            var expected = new IpcSetting { CacheRoot = root, MqaCoreEnabled = enabled };
            int length = BinarySerializer.WriteIpcSetting(bytes, expected);
            var actual = BinarySerializer.ReadIpcSetting(bytes.AsSpan(0, length));
            Require(actual.CacheRoot == root && actual.MqaCoreEnabled == enabled, "cache or Core switch mismatch");
            if (!enabled) continue;
            bytes[length - 1] = 2;
            try
            {
                BinarySerializer.ReadIpcSetting(bytes.AsSpan(0, length));
                throw new InvalidDataException("malformed Core flag accepted");
            }
            catch (ArgumentException) { }
        }
    }

    private static void TestMqaPipe()
    {
        var state = new DspState(0, false, 2, LoudnessStatus.Off, 0, 0) { Mqa = new(92, MqaEvidence.ControlPacket, 192000) };
        byte[] bytes = new byte[DspProtocol.StateSize];
        DspProtocol.WriteState(bytes, state);
        bytes[3] = 10;
        Require(DspProtocol.ReadState(bytes.AsSpan(0, 858)).Mqa == default, "v10 leaked MQA");
        bytes[3] = 11;
        Require(DspProtocol.ReadState(bytes.AsSpan(0, 871)).Mqa == state.Mqa, "v11 detection lost");
        DspProtocol.WriteState(bytes, state);
        bytes[858] = 255;
        try
        {
            DspProtocol.ReadState(bytes);
            throw new InvalidOperationException("invalid evidence was accepted");
        }
        catch (ArgumentException) { }

        foreach (var bad in new MqaInfo[]
        {
            new(0, MqaEvidence.None, 0, MqaCoreStatus.Active, 96000),
            new(92, MqaEvidence.None, 0, MqaCoreStatus.Active, 44100),
            new(92, MqaEvidence.None, 0, MqaCoreStatus.Failed, 96000),
            new(92, MqaEvidence.Tag, 0, (MqaCoreStatus)42),
            new(92, MqaEvidence.None, 96000, MqaCoreStatus.Failed)
        })
        {
            DspProtocol.WriteState(bytes, state with { Mqa = bad });
            try
            {
                DspProtocol.ReadState(bytes);
                throw new InvalidDataException("invalid Core state accepted");
            }
            catch (ArgumentException) { }
        }

        string name = "MqaTest-" + Guid.NewGuid().ToString("N");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var server = new PipeStateServer();
        var running = server.RunAsync(name, Guid.NewGuid(), timeout.Token);
        PipeStateClient? client = null;
        try
        {
            client = PipeStateClient.ConnectAsync(name, timeout.Token).GetAwaiter().GetResult();
            client.Start();
            foreach (var message in new MqaInfo[]
            {
                state.Mqa, state.Mqa with { CoreStatus = MqaCoreStatus.Active, CoreSampleRate = 96000 },
                new(92, MqaEvidence.None, 0, MqaCoreStatus.Active, 88200),
                new(92, MqaEvidence.None, 0, MqaCoreStatus.Failed)
            })
            {
                server.PublishDsp(state with { Mqa = message });
                Require(SpinWait.SpinUntil(() => client.CurrentDspState?.State.Mqa == message, 3000), "pipe lost MQA");
            }
            server.PublishDsp(state with { Mqa = default });
            Require(SpinWait.SpinUntil(() => client.CurrentDspState?.State.Mqa == default(MqaInfo), 3000), "stale MQA after switch");
        }
        finally
        {
            timeout.Cancel();
            try { running.GetAwaiter().GetResult(); }
            catch (OperationCanceledException) { }
            finally { client?.Dispose(); }
        }
    }
}
