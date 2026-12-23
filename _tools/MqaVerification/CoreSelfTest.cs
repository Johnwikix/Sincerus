using System.Buffers.Binary;
using System.Security.Cryptography;

namespace MqaVerification;

internal static class CoreSelfTest
{
    // Synthetic C reference clips. The additional 16 frames of L use a separate regression hash.
    private sealed record Case(string Id, string Kernel, uint Hz, int Frames, string InputHash, string OutputHash);

    private static readonly Case[] Cases =
    [
        new("S", "short", 96000, 16384, "9ce1b4783055724f9b096f11b83a9220f8aef34393e6458f624083cfd150048d",
            "b111d8023112a3bc14151caaa5544dbb48c13977a5f3cade61ce2fea3bafca7f"),
        new("L", "long", 88200, 16384, "731453f1c4a7b190c7a949239336019a01a0de5961d96051ae10c6fa292b5b15",
            "48e0fbfa4cf87f56cd25bd9b3af525530d54781df72973138e95554d1aba24da"),
        new("B", "short", 96000, 40960, "ad63a877875551d67110a17d3c5aec44820c90ba1dde6ccd8291280a26ed7b00",
            "8c1ec0ff900600f99c0a8011ab635bd817d214f28eb2b4ef924b6612f9759254")
    ];

    internal static int Run(Action<Action, string> reject)
    {
        int count = 0;
        foreach (var test in Cases)
        {
            using var resource = typeof(CoreSelfTest).Assembly.GetManifestResourceStream($"MqaVerification.Fixtures.carrier{test.Id}.wav")
                ?? throw new InvalidDataException($"Missing fixture {test.Id}");
            var wav = new byte[resource.Length];
            resource.ReadExactly(wav);
            Program.EqualHash(Convert.ToHexString(SHA256.HashData(wav)), test.InputHash, test.Id);

            // Straddle the group, lookahead and ring boundaries. Every split must give the same PCM.
            foreach (int block in new[] { 1, 31, 32, 33, 479, 480, 481, 831, 832, 833, 4096 })
            {
                using var input = new MemoryStream(wav, writable: false);
                using var output = new MemoryStream();
                var result = CoreWave.Decode(input, output, block);
                var file = output.GetBuffer().AsSpan(0, (int)output.Length);
                if (result.OutputFrames != test.Frames || result.Kernel != test.Kernel || result.OutputHz != test.Hz
                    || file.Length != 44 + 6 * test.Frames || BinaryPrimitives.ReadUInt32LittleEndian(file[24..]) != test.Hz
                    || BinaryPrimitives.ReadUInt32LittleEndian(file[4..]) != file.Length - 8
                    || BinaryPrimitives.ReadUInt32LittleEndian(file[40..]) != file.Length - 44)
                    throw new InvalidDataException($"WAV mismatch for {test.Id} at block size {block}");
                Program.EqualHash(result.Pcm24Sha256, test.OutputHash, test.Id);
                Program.EqualHash(Convert.ToHexString(SHA256.HashData(file[44..])), test.OutputHash, $"{test.Id}/{block}");
                if (test.Id == "L")
                    Program.EqualHash(Convert.ToHexString(SHA256.HashData(file[44..^96])),
                        "94261aeab2daffaf3e8a8e54553db22bf06b217aec5ec730f842eb6e58952825", "C reference before drain");
                count++;
            }

            if (test.Id != "S") continue;
            var samples = new int[(wav.Length - 44) / 3];
            for (int i = 0; i < samples.Length; i++)
            {
                int pos = 44 + 3 * i;
                samples[i] = wav[pos] << 8 | wav[pos + 1] << 16 | wav[pos + 2] << 24;
            }
            Core.MqaCoreStream.TestPull(samples, test.OutputHash, reject);
            static CoreWave.Result Decode(byte[] data)
            {
                using var input = new MemoryStream(data, writable: false);
                using var output = new MemoryStream();
                return CoreWave.Decode(input, output);
            }
            // WAVEFORMATEXTENSIBLE plus an odd-length metadata chunk and its padding byte.
            byte[] extended = [.. wav[..36], 22, 0, 24, 0, 3, 0, 0, 0,
                .. new Guid("00000001-0000-0010-8000-00aa00389b71").ToByteArray(),
                .. "JUNK"u8, 1, 0, 0, 0, 42, 0, .. wav[36..]];
            BinaryPrimitives.WriteUInt32LittleEndian(extended.AsSpan(4), (uint)extended.Length - 8);
            BinaryPrimitives.WriteUInt32LittleEndian(extended.AsSpan(16), 40);
            BinaryPrimitives.WriteUInt16LittleEndian(extended.AsSpan(20), 0xFFFE);
            Program.EqualHash(Decode(extended).Pcm24Sha256, test.OutputHash, "extensible WAVE");
            extended[38] = 16;
            reject(() => Decode(extended), "24 valid bits");
            reject(() => Decode(wav[..^1]), "RIFF");
            byte[] bad = wav.ToArray();
            bad[34] = 16;
            reject(() => Decode(bad), "PCM24");
            bad = wav[..^192];
            BinaryPrimitives.WriteUInt32LittleEndian(bad.AsSpan(4), (uint)bad.Length - 8);
            BinaryPrimitives.WriteUInt32LittleEndian(bad.AsSpan(40), (uint)bad.Length - 44);
            reject(() => Decode(bad), "passthrough");
            bad = wav.ToArray();
            bad[44 + 6 * 231 + 4] ^= 1;
            reject(() => Decode(bad), "checksum");
            bad.AsSpan(44).Clear();
            reject(() => Decode(bad), "passthrough");
        }
        return count;
    }
}
