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
                    Require(ProbeMqaFile(wav) == new MqaInfo(41, MqaEvidence.ControlPacket, 192000), $"depth={depth} plane={plane}");
                }
            });
            Run("MQA: original rate before resampling, FLAC round trip and real decode thread", () =>
            {
                WriteMqaWave(wav, MqaHeader44100, rate: 44100);
                Require(ProbeMqaFile(wav) == new MqaInfo(41, MqaEvidence.ControlPacket, 352800), "44.1 kHz rate family");
                WriteMqaWave(wav, MqaHeader);
                new FFmpegAudioConverter().Convert(wav, flac, "flac");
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
                Require(ProbeMqaFile(flac) == default, "ordinary audio marked MQA");
                File.WriteAllBytes(flac, AddMqaTag(original, "MQAENCODER=MQAEncode v1.1"));
                Require(ProbeMqaFile(flac) == new MqaInfo(41, MqaEvidence.Tag, 0), "tag was lost or presented as confirmed");
                File.WriteAllBytes(flac, AddMqaTag(original, "MQAENCODERVERSION=false"));
                Require(ProbeMqaFile(flac) == default, "disabled tag was recognized");
            });
            Run("MQA: v10 fallback, invalid evidence and real named pipe state replacement", TestMqaPipe);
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

    private static void TestMqaPipe()
    {
        var state = new DspState(0, false, 2, LoudnessStatus.Off, 0, 0) { Mqa = new(92, MqaEvidence.ControlPacket, 192000) };
        byte[] bytes = new byte[DspProtocol.StateSize];
        DspProtocol.WriteState(bytes, state);
        bytes[3] = 10;
        Require(DspProtocol.ReadState(bytes.AsSpan(0, 858)).Mqa == default, "v10 leaked MQA");
        bytes[3] = 11;
        bytes[858] = 255;
        try
        {
            DspProtocol.ReadState(bytes);
            throw new InvalidOperationException("invalid evidence was accepted");
        }
        catch (ArgumentException) { }

        string name = "MqaTest-" + Guid.NewGuid().ToString("N");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var server = new PipeStateServer();
        var running = server.RunAsync(name, Guid.NewGuid(), timeout.Token);
        PipeStateClient? client = null;
        try
        {
            client = PipeStateClient.ConnectAsync(name, timeout.Token).GetAwaiter().GetResult();
            client.Start();
            server.PublishDsp(state);
            Require(SpinWait.SpinUntil(() => client.CurrentDspState?.State.Mqa == state.Mqa, 3000), "pipe lost MQA");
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
