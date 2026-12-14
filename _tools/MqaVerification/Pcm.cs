using System.Buffers.Binary;
using System.Security.Cryptography;

namespace MqaVerification;

internal static class Pcm
{
    // The trusted baseline always contains signed packed 24-bit little-endian L/R frames.
    // Only lossless changes of representation are allowed. No gain, rounding or delay search.
    public static string Compare(Stream reference, Stream candidate, long frames, string format, string expectedHash)
    {
        int width = format switch
        {
            "s16le" => 2,
            "s24le" => 3,
            "s24in32le" or "f32le" => 4,
            "f64le" => 8,
            _ => throw new InvalidDataException("Unsupported PCM format")
        };
        if (frames <= 0 || reference.Length != checked(frames * 6) || candidate.Length != checked(frames * 2 * width))
            throw new InvalidDataException("Frame count, channel layout or byte length mismatch");

        const int blockFrames = 4096;
        byte[] gold = new byte[blockFrames * 6];
        byte[] test = new byte[blockFrames * 2 * width];
        using var goldHash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        using var testHash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        long errors = 0;
        long first = -1;
        int maxError = 0;
        for (long start = 0; start < frames; start += blockFrames)
        {
            int samples = (int)Math.Min(blockFrames, frames - start) * 2;
            reference.ReadExactly(gold.AsSpan(0, samples * 3));
            candidate.ReadExactly(test.AsSpan(0, samples * width));
            goldHash.AppendData(gold, 0, samples * 3);
            testHash.AppendData(test, 0, samples * width);
            for (int i = 0; i < samples; i++)
            {
                int a = Signed24(gold.AsSpan(i * 3));
                ReadOnlySpan<byte> bytes = test.AsSpan(i * width);
                int b = format switch
                {
                    "s16le" => BinaryPrimitives.ReadInt16LittleEndian(bytes) << 8,
                    "s24le" => Signed24(bytes),
                    "s24in32le" when bytes[0] == 0 => Signed24(bytes[1..]),
                    "f32le" => Exact(BinaryPrimitives.ReadSingleLittleEndian(bytes)),
                    "f64le" => Exact(BinaryPrimitives.ReadDoubleLittleEndian(bytes)),
                    _ => throw new InvalidDataException($"Nonzero 24-in-32 padding at frame {start + i / 2}")
                };
                if (a == b) continue;
                if (first < 0) first = start * 2 + i;
                errors++;
                maxError = Math.Max(maxError, Math.Abs(a - b));
            }
        }

        Program.EqualHash(Convert.ToHexString(goldHash.GetHashAndReset()), expectedHash, "reference.pcm");
        if (errors != 0)
            throw new InvalidDataException($"DifferentSamples={errors} FirstFrame={first / 2} Channel={first % 2} MaxErrorLSB={maxError}");
        return Convert.ToHexString(testHash.GetHashAndReset());
    }

    private static int Signed24(ReadOnlySpan<byte> b) => b[0] | (b[1] << 8) | (unchecked((sbyte)b[2]) << 16);

    private static int Exact(double sample)
    {
        double scaled = sample * 8388608;
        if (!double.IsFinite(scaled) || scaled < -8388608 || scaled > 8388607 || scaled != Math.Truncate(scaled))
            throw new InvalidDataException("Float outside the exact signed 24-bit grid");
        return (int)scaled;
    }
}
