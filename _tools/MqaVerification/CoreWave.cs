using System.Buffers.Binary;
using System.Security.Cryptography;
using MqaVerification.Core;

namespace MqaVerification;

internal static partial class CoreWave
{
    private const int FrameBytes = 6;
    private const int HeaderBytes = 44;

    internal sealed record Result(uint CarrierHz, uint OutputHz, long InputFrames, long OutputFrames,
        ulong DataSyncPackets, int OutputCrcChecks, int OutputCrcFailures, string Kernel, string Pcm24Sha256)
    {
        public string Status => OutputCrcFailures == 0 ? "EXPERIMENTAL_CORE_2X" : "REJECTED";
    }

    internal static Result Export(string source, string destination)
    {
        using var input = File.OpenRead(source);
        string target = Path.GetFullPath(destination);
        if (File.Exists(target)) throw new IOException("Output already exists");
        string temp = Path.Combine(Path.GetDirectoryName(target)!, Path.GetRandomFileName());
        var file = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        try
        {
            Result result;
            using (file) result = Decode(input, file);
            File.Move(temp, target, overwrite: false);
            return result;
        }
        catch
        {
            File.Delete(temp);
            throw;
        }
    }

    internal static Result Decode(Stream input, Stream output, int blockFrames = 4096) =>
        DecodeCore(input, output, blockFrames, compareOnly: false);

    private static Result DecodeCore(Stream input, Stream output, int blockFrames, bool compareOnly)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(blockFrames);
        (uint hz, long frames) = ReadHeader(input);
        var stream = new MqaCoreStream((int)hz, compareOnly);
        using var digest = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        output.Position = HeaderBytes;
        byte[] bytes = new byte[checked(FrameBytes * Math.Max(blockFrames, MqaCoreStream.OutputCapacityFrames))];
        int[] samples = new int[2 * blockFrames];

        void WriteSamples(ReadOnlySpan<int> decoded)
        {
            int count = decoded.Length / 2;
            // Internal samples are left-aligned. Preserve all 24 bits including dither.
            for (int i = 0; i < 2 * count; i++)
            {
                bytes[3 * i] = (byte)(decoded[i] >> 8);
                bytes[3 * i + 1] = (byte)(decoded[i] >> 16);
                bytes[3 * i + 2] = (byte)(decoded[i] >> 24);
            }
            int size = (int)count * FrameBytes;
            digest.AppendData(bytes, 0, size);
            output.Write(bytes, 0, size);
        }

        for (long remaining = frames; remaining > 0;)
        {
            int block = (int)Math.Min(remaining, blockFrames);
            input.ReadExactly(bytes.AsSpan(0, block * FrameBytes));
            for (int i = 0; i < 2 * block; i++)
                samples[i] = bytes[3 * i] << 8 | bytes[3 * i + 1] << 16 | bytes[3 * i + 2] << 24;

            // Feed may accept a prefix only. Never discard the rest of the current read.
            int offset = 0;
            while (offset < block)
            {
                WriteSamples(stream.Step(samples, offset, block - offset, out int taken));
                offset += taken;
            }
            remaining -= block;
        }

        while (true)
        {
            ReadOnlySpan<int> tail = stream.Drain();
            if (tail.IsEmpty) break;
            WriteSamples(tail);
        }

        WriteHeader(output, 2 * hz, checked((uint)(FrameBytes * stream.OutputFrames)));
        return new(hz, hz * 2, frames, stream.OutputFrames, stream.DataSyncPackets, stream.OutputCrcChecks,
            stream.OutputCrcFailures, stream.LongKernel ? "long" : "short",
            Convert.ToHexString(digest.GetHashAndReset()));
    }

    private static (uint Hz, long Frames) ReadHeader(Stream input)
    {
        Span<byte> buffer = stackalloc byte[40];
        input.ReadExactly(buffer[..12]);
        if (!buffer[..4].SequenceEqual("RIFF"u8) || !buffer[8..12].SequenceEqual("WAVE"u8)
            || BinaryPrimitives.ReadUInt32LittleEndian(buffer[4..]) + 8L != input.Length)
            throw new InvalidDataException("Expected a complete RIFF WAVE file");
        uint hz = 0;
        long dataStart = -1;
        long frames = 0;
        while (input.Position < input.Length)
        {
            input.ReadExactly(buffer[..8]);
            uint length = BinaryPrimitives.ReadUInt32LittleEndian(buffer[4..]);
            long next = input.Position + length + (length & 1);
            if (next > input.Length) throw new InvalidDataException("Truncated WAV chunk");
            if (buffer[..4].SequenceEqual("fmt "u8))
            {
                if (hz != 0 || length < 16) throw new InvalidDataException("Invalid fmt chunk");
                input.ReadExactly(buffer[..16]);
                ushort format = BinaryPrimitives.ReadUInt16LittleEndian(buffer);
                if (format == 0xFFFE)
                {
                    if (length < 40) throw new InvalidDataException("Truncated WAVEFORMATEXTENSIBLE");
                    input.ReadExactly(buffer[16..]);
                    if (BinaryPrimitives.ReadUInt16LittleEndian(buffer[16..]) != 22
                        || BinaryPrimitives.ReadUInt16LittleEndian(buffer[18..]) != 24
                        || BinaryPrimitives.ReadUInt32LittleEndian(buffer[20..]) is not (0 or 3)
                        || new Guid(buffer[24..]) != new Guid("00000001-0000-0010-8000-00aa00389b71"))
                        throw new InvalidDataException("Expected 24 valid bits, stereo layout and PCM subformat");
                }
                else if (format != 1) throw new InvalidDataException("Expected integer PCM");
                hz = BinaryPrimitives.ReadUInt32LittleEndian(buffer[4..]);
                if (hz is not (44100 or 48000)
                    || BinaryPrimitives.ReadUInt16LittleEndian(buffer[2..]) != 2
                    || BinaryPrimitives.ReadUInt32LittleEndian(buffer[8..]) != hz * FrameBytes
                    || BinaryPrimitives.ReadUInt16LittleEndian(buffer[12..]) != FrameBytes
                    || BinaryPrimitives.ReadUInt16LittleEndian(buffer[14..]) != 24)
                    throw new InvalidDataException("Expected stereo PCM24 WAV at 44100 or 48000 Hz");
            }
            else if (buffer[..4].SequenceEqual("data"u8))
            {
                if (dataStart >= 0 || length == 0 || length % FrameBytes != 0 || 2L * length + 36 > uint.MaxValue)
                    throw new InvalidDataException("Invalid, duplicate or oversized WAV data");
                dataStart = input.Position;
                frames = length / FrameBytes;
            }
            input.Position = next;
        }
        if (dataStart < 0 || hz == 0) throw new InvalidDataException("Missing fmt or data chunk");
        input.Position = dataStart;
        return (hz, frames);
    }

    private static void WriteHeader(Stream output, uint hz, uint bytes)
    {
        output.Position = 0;
        using var writer = new BinaryWriter(output, System.Text.Encoding.ASCII, leaveOpen: true);
        writer.Write("RIFF"u8);
        writer.Write(36u + bytes);
        writer.Write("WAVEfmt "u8);
        writer.Write(16);
        writer.Write((ushort)1);
        writer.Write((ushort)2);
        writer.Write(hz);
        writer.Write(hz * FrameBytes);
        writer.Write((ushort)FrameBytes);
        writer.Write((ushort)24);
        writer.Write("data"u8);
        writer.Write(bytes);
        output.Position = HeaderBytes + (long)bytes;
    }
}
