using System.Buffers.Binary;
using System.Security.Cryptography;

namespace MqaVerification;

internal static partial class CoreWave
{
    internal sealed record Difference(long ReferenceFrames, long ComparedSamples, long DifferentSamples,
        long OverOneLsb, long? FirstFrame, int? FirstChannel, int MaxErrorLsb, string ReferencePcm24Sha256);

    internal sealed record Comparison(Result Candidate, Difference Core, Difference Jni)
    {
        public string Status => Candidate.OutputCrcFailures != 0 ? "REJECTED"
            : Core.ReferenceFrames == Candidate.OutputFrames && Core.DifferentSamples == 0
                ? "CORE_PCM_MATCH" : "CORE_PCM_DIFFERENT";
    }

    // The candidate is private scratch space. CRC failures remain a rejection, even
    // if every reference sample matches. No diagnostic PCM is exported to the user.
    internal static Comparison CompareFiio(string source, string core, string jni)
    {
        using var input = File.OpenRead(source);
        string path = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());
        using var candidate = new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite,
            FileShare.None, 65536, FileOptions.DeleteOnClose);
        var result = DecodeCore(input, candidate, 4096, compareOnly: true);
        var first = CompareSamples(candidate, core, false);
        var second = CompareSamples(candidate, jni, true);
        return new(result, first, second);
    }

    // Core carries signed int24 in the low bits of int32, JNI in the high bits.
    // All hashes are over interleaved, unshifted s24le. No alignment search or trimming.
    private static Difference CompareSamples(Stream candidate, string path, bool leftAligned)
    {
        using var reference = File.OpenRead(path);
        if (reference.Length == 0 || reference.Length % 8 != 0)
            throw new InvalidDataException("Invalid FiiO capture length");
        candidate.Position = HeaderBytes;
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        const int block = 16384;
        var raw = new byte[block * 4];
        var packed = new byte[block * 3];
        var actual = new byte[block * 3];
        long compared = 0;
        long different = 0;
        long overOne = 0;
        long? first = null;
        int max = 0;
        while (reference.Position < reference.Length)
        {
            int count = (int)Math.Min(block, (reference.Length - reference.Position) / 4);
            int available = (int)Math.Min(count, (candidate.Length - candidate.Position) / 3);
            reference.ReadExactly(raw.AsSpan(0, count * 4));
            candidate.ReadExactly(actual.AsSpan(0, available * 3));
            for (int i = 0; i < count; i++)
            {
                int value = BinaryPrimitives.ReadInt32LittleEndian(raw.AsSpan(i * 4));
                if (leftAligned && (value & 255) != 0)
                    throw new InvalidDataException("JNI sample has nonzero padding");
                if (leftAligned) value >>= 8;
                if (value is < -8388608 or > 8388607)
                    throw new InvalidDataException("Core sample exceeds PCM24");
                int j = 3 * i;
                packed[j] = (byte)value;
                packed[j + 1] = (byte)(value >> 8);
                packed[j + 2] = (byte)(value >> 16);
                if (i >= available) continue;
                int sample = actual[j] | actual[j + 1] << 8 | (sbyte)actual[j + 2] << 16;
                int error = Math.Abs(sample - value);
                if (error == 0) continue;
                first ??= compared + i;
                different++;
                if (error > 1) overOne++;
                max = Math.Max(max, error);
            }
            compared += available;
            hash.AppendData(packed, 0, count * 3);
        }
        return new(reference.Length / 8, compared, different, overOne, first / 2, (int?)(first % 2),
            max, Convert.ToHexString(hash.GetHashAndReset()));
    }
}
