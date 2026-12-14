using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text.Json;

namespace MqaVerification;

internal static class SelfTest
{
    public static void Run()
    {
        int rejected = 0;
        void Reject(Action action, string reason)
        {
            try { action(); }
            catch (InvalidDataException ex) when (ex.Message.Contains(reason, StringComparison.Ordinal))
            {
                rejected++;
                return;
            }
            throw new InvalidOperationException($"Expected rejection containing {reason}");
        }

        // Opposite extremes, asymmetric L/R and one extra frame crossing the verifier's block boundary.
        const int frames = 4097;
        int[] pattern = [-8388608, 8388607, -1, 1, 0, 256, -256, 257];
        byte[] raw = new byte[frames * 6];
        byte[] padded = new byte[frames * 8];
        byte[] f32 = new byte[frames * 8];
        byte[] f64 = new byte[frames * 16];
        for (int i = 0; i < frames * 2; i++)
        {
            int n = pattern[i % pattern.Length];
            BinaryPrimitives.WriteInt32LittleEndian(padded.AsSpan(4 * i), n << 8);
            padded.AsSpan(4 * i + 1, 3).CopyTo(raw.AsSpan(3 * i));
            BinaryPrimitives.WriteSingleLittleEndian(f32.AsSpan(4 * i), n / 8388608f);
            BinaryPrimitives.WriteDoubleLittleEndian(f64.AsSpan(8 * i), n / 8388608d);
        }

        string pin = Hash(raw);
        void Test(byte[] bytes, string format)
        {
            using var gold = new MemoryStream(raw);
            using var sample = new MemoryStream(bytes);
            Program.EqualHash(Pcm.Compare(gold, sample, frames, format, pin), Hash(bytes), format);
        }
        Test(raw, "s24le");
        Test(padded, "s24in32le");
        Test(f32, "f32le");
        Test(f64, "f64le");
        byte[] small = [0, 0, 128, 0, 255, 127];
        using (var gold = new MemoryStream(small))
        using (var pcm16 = new MemoryStream([0, 128, 255, 127]))
            Pcm.Compare(gold, pcm16, 1, "s16le", Hash(small));

        byte[] changed = raw.ToArray();
        changed[^3] ^= 1;
        Reject(() => Test(changed, "s24le"), "DifferentSamples=1 FirstFrame=4096 Channel=1 MaxErrorLSB=1");
        Reject(() => Test(raw[..^1], "s24le"), "Frame count");
        Reject(() => Test(raw[..^6], "s24le"), "Frame count");
        Reject(() => Test([.. raw, .. raw[..6]], "s24le"), "Frame count");
        Reject(() => Test([.. raw[3..6], .. raw[..3], .. raw[6..]], "s24le"), "DifferentSamples=2 ");
        padded[0] = 1;
        Reject(() => Test(padded, "s24in32le"), "padding");
        BinaryPrimitives.WriteSingleLittleEndian(f32, float.NaN);
        Reject(() => Test(f32, "f32le"), "Float outside");
        BinaryPrimitives.WriteDoubleLittleEndian(f64, 0.5 / 8388608);
        Reject(() => Test(f64, "f64le"), "Float outside");
        Reject(() => Test(raw, "s32le"), "Unsupported");

        // Only disposable dummy files. No media, device API or candidate player is used.
        string dir = Directory.CreateTempSubdirectory("MqaVerification-").FullName;
        var owned = new HashSet<string>();
        string Put(string name, byte[] data)
        {
            string path = Path.Combine(dir, name);
            owned.Add(path);
            File.WriteAllBytes(path, data);
            return Hash(data);
        }
        try
        {
            string source = Put("source.bin", [1]);
            string player = Put("player.exe", [2]);
            var baseline = new Program.Baseline("synthetic", "RendererFeed", 48000, 24, 96000, frames,
                "synthetic", source, Put("reference.pcm", raw), Put("first.log", [3]), Put("repeat.log", [4]));
            Put("repeat.pcm", raw);
            string anchor = Put("reference.json", JsonSerializer.SerializeToUtf8Bytes(baseline));
            var capture = new Program.Capture("synthetic", "RendererFeed", 96000, 2, "s24le", source, player,
                Put("candidate.log", [5]), "Endpoint", "ASIO");
            Put("candidate.pcm", raw);
            string captureHash = Put("capture.json", JsonSerializer.SerializeToUtf8Bytes(capture));
            var evidence = Program.Compare(dir, anchor);
            Reject(() => Program.Compare(dir, pin), "reference.json");
            Put("capture.json", JsonSerializer.SerializeToUtf8Bytes(capture with { OutputHz = 48000 }));
            Reject(() => Program.Compare(dir, anchor), "sample rate");
            Put("capture.json", JsonSerializer.SerializeToUtf8Bytes(capture with { Channels = 1 }));
            Reject(() => Program.Compare(dir, anchor), "channel count");
            Put("capture.json", JsonSerializer.SerializeToUtf8Bytes(capture with { Format = "s16le" }));
            Reject(() => Program.Compare(dir, anchor), "precision");
            Put("capture.json", JsonSerializer.SerializeToUtf8Bytes(capture));
            Put("repeat.pcm", changed);
            Reject(() => Program.Compare(dir, anchor), "repeat.pcm");
            Put("repeat.pcm", raw);
            Put("player.exe", [9]);
            Reject(() => Program.Compare(dir, anchor), "player.exe");
            Put("player.exe", [2]);
            var longer = new byte[960000 * 6];
            raw.CopyTo(longer, 0);
            baseline = baseline with { Frames = 960000, PcmSha256 = Put("reference.pcm", longer) };
            Put("repeat.pcm", longer);
            Put("candidate.pcm", longer);
            anchor = Put("reference.json", JsonSerializer.SerializeToUtf8Bytes(baseline));
            evidence = Program.Compare(dir, anchor);
            const string trials = """
                RunId,Trial,StartMs,EndMs,OutputHz,Indication,LockMs,Dropouts
                fake,N0,0,12000,96000,PCM,0,0
                fake,A1,13000,26000,96000,Renderer,1000,0
                fake,B1,27000,40000,96000,Renderer,1200,0
                fake,N1,41000,54000,96000,PCM,0,0
                fake,B2,55000,68000,96000,Renderer,1000,0
                fake,A2,69000,82000,96000,Renderer,1100,0
                fake,N2,83000,96000,96000,PCM,0,0
                """;
            var bench = new Program.Bench("synthetic", "fake", "fake", "fake", "fake", "fake", "fake", "fake",
                captureHash, baseline.PcmSha256, Put("negative.bin", [6]), Put("continuous.mp4", [7]),
                Put("trials.csv", System.Text.Encoding.UTF8.GetBytes(trials)));
            Put("bench.json", JsonSerializer.SerializeToUtf8Bytes(bench));
            using var checkedReport = JsonDocument.Parse(JsonSerializer.Serialize(Program.CheckBench(dir, evidence)));
            if (checkedReport.RootElement.GetProperty("Status").GetString() != "AWAITING_REVIEW")
                throw new InvalidOperationException("Bench may never award a hardware pass");
            Reject(() => Program.CheckBench(dir, evidence with { Candidate = capture with { Tap = "PreDsp" } }), "route");
            Reject(() => Program.CheckBench(dir, evidence with { Candidate = capture with { OutputMode = "WasapiShared" } }), "route");
            void RejectTrial(string from, string to)
            {
                var tampered = bench with { TrialsSha256 = Put("trials.csv",
                    System.Text.Encoding.UTF8.GetBytes(trials.Replace(from, to, StringComparison.Ordinal))) };
                Reject(() => Trials.Check(dir, tampered, baseline), "Trial");
            }
            RejectTrial("B1", "A1");
            RejectTrial("PCM", "Renderer");
            RejectTrial("1200,0", "1200,1");
            RejectTrial("1200,0", "5100,0");
            RejectTrial("96000,Renderer", "48000,Renderer");
            RejectTrial("27000", "24000");
            RejectTrial("Renderer,1200", "MQA,1200");
            Put("continuous.mp4", [8]);
            Reject(() => Program.CheckBench(dir, evidence), "continuous.mp4");
        }
        finally
        {
            foreach (string path in owned) File.Delete(path);
            Directory.Delete(dir);
        }

        int coreRuns = CoreSelfTest.Run(Reject);
        Console.WriteLine(JsonSerializer.Serialize(new { Status = "SELFTEST_ONLY", Formats = 5, CoreRuns = coreRuns, Rejected = rejected }));
    }

    private static string Hash(byte[] data) => Convert.ToHexString(SHA256.HashData(data));
}
