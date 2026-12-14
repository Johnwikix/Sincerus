using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace MqaVerification;

internal static class ResearchVectors
{
    // SHA-256 over the upstream Git blobs including LF. No vectors or vendor binaries are distributed.
    private const string Revision = "4b00b659d25b5679d334e3dce21f4c693636a8ee";
    private static readonly Dictionary<string, string> Digests = new()
    {
        ["lcg"] = "02301AAD462692B61F889C30DA8B9E1C235AE4A79D586A0469D83099C16894A3",
        ["descrambler"] = "DCB1EE5890C5240211B79AD2BA406C4C9B2A68BE36AD4E0E1C228055B4817283",
        ["entropy"] = "92D82422165BB33FCD84A1AC610005E0DBEC51867E9344331AD12640318E9D0D",
        ["predictor"] = "F8A43CA1B8E45C28FB9603A3B7D7EF9B0D53E1FA0573F08FDD6BE312D1523109",
        ["reconstruct"] = "888FC3871A21B752DE179CCBEBE667127473CFA96C5E11CA6B622D9E5F0ED1C2",
        ["recon2"] = "DDCB1ABC586E92B4B8BA4053AC05F6B3AD92F67BA2AB3561365102A50D3CE8FA",
        ["signalling"] = "CE91A652896DC0A70978A161354BF3C958B4B230A8F91FB6721828D72D3D1C50",
        ["render"] = "3B1F2884A2EB7E07710E7E6FA74E4CBD9E3ABCD8AF45269BB08EC86B23D375D8",
    };

    public static void Check(string dir)
    {
        foreach ((string name, string expected) in Digests)
        {
            using var file = File.OpenRead(Path.Combine(dir, name + ".txt"));
            if (file.Length > 65536) throw new InvalidDataException($"Oversized {name}");
            byte[] data = new byte[file.Length];
            file.ReadExactly(data);
            Program.EqualHash(Convert.ToHexString(SHA256.HashData(data)), expected, name);
            if (name is "signalling" or "render") continue;
            var vectors = Parse(data);
            new Core.Unfold().CheckStage(name, vectors);
            if (name == "lcg") CheckGenerators(vectors);
            if (name == "descrambler") CheckDescrambler(vectors);
        }
        Console.WriteLine(JsonSerializer.Serialize(new
        {
            Status = "RESEARCH_VECTORS_ONLY", Revision, VerifiedFiles = Digests.Count,
            Computed = new[] { "lcg", "descrambler", "entropy", "predictor", "reconstruct", "recon2" }
        }));
    }

    private static Dictionary<string, uint[]> Parse(byte[] data) =>
        Encoding.ASCII.GetString(data).Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Where(line => !line.StartsWith('#')).Select(line => line.Split(':'))
            .ToDictionary(p => p[0], p => p[1].Split(' ', StringSplitOptions.RemoveEmptyEntries)
                .Select(s => s.StartsWith("0x", StringComparison.Ordinal)
                    ? uint.Parse(s.AsSpan(2), NumberStyles.HexNumber, CultureInfo.InvariantCulture)
                    : unchecked((uint)long.Parse(s, CultureInfo.InvariantCulture))).ToArray());

    private static uint Next(uint state) => unchecked(state * 1664525u + 1013904223u);

    // Each channel consumes alternate NR outputs. Slow scalar stepping is intentional for the oracle.
    private static uint Step(uint state, int count)
    {
        for (int i = 0; i < count; i++) state = Next(Next(state));
        return state;
    }

    private static void Match(uint actual, uint expected, string label)
    {
        if (actual != expected) throw new InvalidDataException($"Vector mismatch at {label}");
    }

    private static void CheckGenerators(Dictionary<string, uint[]> v)
    {
        const uint seed = 0x12345678;
        uint a = seed;
        uint b = seed;
        for (int i = 0; i < 8; i++)
        {
            a = Next(a);
            b = Step(b, 1);
            Match(a, v["nr_from_0x12345678"][i], "nr");
            Match(b, v["scrambler_from_0x12345678"][i], "scrambler");
        }
        Match(Step(seed, 1000), v["jump_1000_from_0x12345678"][0], "jump");
    }

    private static void CheckDescrambler(Dictionary<string, uint[]> v)
    {
        static uint Init(uint block)
        {
            uint seed = 0x2082352c + block;
            return Next(unchecked(seed * seed));
        }

        uint a = Init(0);
        uint b = Next(a);
        var bytes = v["bytes_from_fresh_state"];
        int frames = v["carrier_a"].Length;
        for (int i = 0; i < frames; i++)
        {
            Match((v["carrier_a"][i] ^ (a >> 24)) & 255, bytes[2 * i], "left");
            Match((v["carrier_b"][i] ^ (b >> 24)) & 255, bytes[2 * i + 1], "right");
            a = Step(a, 1);
            b = Step(b, 1);
        }
        Match((uint)frames, v["ring_position_after"][0], "position");
        Match(a, v["lcg_a_after"][0], "left state");
        Match(b, v["lcg_b_after"][0], "right state");

        const int offset = 0x12340;
        const int consumed = offset % 4096 / 2;
        uint resumed = Step(Init(offset / 4096), consumed);
        Match(resumed, v["start_0x12340_lcg_a"][0], "resume left");
        Match(Next(resumed), v["start_0x12340_lcg_b"][0], "resume right");
        Match(2048 - consumed, v["start_0x12340_budget"][0], "resume budget");
        Match(offset / 4096 + 1, v["start_0x12340_reseeds"][0], "resume count");
    }
}
