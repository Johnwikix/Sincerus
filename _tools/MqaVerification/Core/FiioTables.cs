using System.Buffers.Binary;
using System.IO.Compression;
using System.Security.Cryptography;

namespace MqaVerification.Core;

internal sealed partial class Unfold
{
    // Offsets are file offsets for this ARM64 build only. Do not load or execute any APK content.
    internal static object CheckFiioTables(string path)
    {
        const string member = "lib/arm64-v8a/libfiioa-jni.so";
        const string pin = "2E4F88297A5070F69DBEAD3D0CE3D594F31A454DEF9ADA9010F56F22D7F6369A";
        using var zip = ZipFile.OpenRead(path);
        var entry = zip.GetEntry(member);
        if (entry?.Length != 234824) throw new InvalidDataException("Expected FiiO Music 3.3.1 ARM64 library");
        byte[] image = new byte[entry.Length];
        using (var stream = entry.Open()) stream.ReadExactly(image);
        string sha = Convert.ToHexString(SHA256.HashData(image));
        Program.EqualHash(sha, pin, member);

        uint Word(int at) => BinaryPrimitives.ReadUInt32LittleEndian(image.AsSpan(at, 4));
        int words = 0;
        void Match(int offset, uint value)
        {
            if (Word(offset) != value) throw new InvalidDataException($"Table mismatch at 0x{offset:X}");
            words++;
        }
        for (int i = 0; i < 4; i++) Match(0x2BEF8 + 4 * i, mqa_recon_coeff_table[i]);
        for (int i = 0; i < 22; i++) Match(0x2BC40 + 4 * i, mqa_recon_coeff_table[4 + i]);
        for (int i = 0; i < 4; i++)
        {
            for (int j = 0; j < 3; j++) Match(0x2BC98 + 12 * i + 4 * j, (uint)mqa_recon2_shape_table[i][j]);
            var set = mqa_refine_coef_sets[i];
            int start = 0x2DF88 + 88 * i;
            Match(start, set.taps);
            Match(start + 4, (uint)set.shift);
            for (int j = 0; j < 20; j++) Match(start + 8 + 4 * j, (uint)set.coef[j]);
        }

        int reconstructionWords = words;
        void MatchBytes(int start, ReadOnlySpan<byte> bytes)
        {
            for (int i = 0; i < bytes.Length; i += 4)
                Match(start + i, BinaryPrimitives.ReadUInt32LittleEndian(bytes[i..]));
        }
        void MatchPairs(int start, Window<ushort> values)
        {
            for (int i = 0; i < values.Length; i += 2)
                Match(start + 2 * i, values[i] | (uint)values[i + 1] << 16);
        }

        MatchPairs(0x2BD88, conditionerGains);
        for (int i = 0; i < 4; i++)
        {
            for (int j = 0; j < 8; j++) Match(0x2BDA8 + 32 * i + 4 * j, (uint)shaping[i][j]);
            var cls = mqa_carrier_classes[i];
            int at = 0x2BF18 + 12 * i;
            Match(at, (uint)(cls.levels | cls.param[0] << 8 | cls.param[1] << 16 | cls.param[2] << 24));
            Match(at + 4, cls.word);
            Match(at + 8, cls.recip);
        }
        MatchPairs(0x2BF08, mqa_residual_level_table);
        MatchPairs(0x2BF10, mqa_residual_rate_table);
        MatchPairs(0x2BF48, mqa_residual_scale_table);
        MatchPairs(0x2BFE0, decay);
        MatchBytes(0x2DD54, class_by_magnitude.Span);
        MatchBytes(0x2DF74, bin_by_nibble.Span);
        for (int i = 0; i < 32; i++)
        {
            var record = mqa_entropy_records[i];
            int at = 0x2DD74 + 16 * i;
            Match(at, (uint)record.basis);
            Match(at + 4, record.threshold);
            Match(at + 8, record.recip);
            Match(at + 12, (ushort)record.width | (uint)(ushort)record.weight << 16);
        }

        // ARM64 MOVZ Wn, #lo followed by MOVK Wn, #hi, LSL #16.
        void PredictorConstant(int offset, uint register, uint value)
        {
            uint low = Word(offset);
            uint high = Word(offset + 12);
            if ((low & 0xFFE0001F) != (0x52800000 | register) || (high & 0xFFE0001F) != (0x72A00000 | register)
                || ((low >> 5 & 0xFFFF) | (high >> 5 << 16)) != value)
                throw new InvalidDataException($"Predictor instruction mismatch at 0x{offset:X}");
        }
        PredictorConstant(0x26318, 8, K1);
        PredictorConstant(0x2631C, 9, K0);
        PredictorConstant(0x26320, 10, K2);
        return new
        {
            Status = "STATIC_TABLE_MATCH", Member = member, Sha256 = sha,
            ReconstructionAndRefinementWords = reconstructionWords, TotalTableWords = words, PredictorConstants = 3
        };
    }
}
