using System.Security.Cryptography;

namespace MqaVerification.Core;

// Tool-only partial. The synthetic carrier has no expected output CRC, so exercise
// the real final comparison by arming a deliberately wrong expectation before EOF.
internal sealed partial class MqaCoreStream
{
    internal static void TestPull(int[] samples, string expectedHash, Action<Action, string> reject)
    {
        static void ExpectClosed(Action action)
        {
            try { action(); }
            catch (InvalidOperationException) { return; }
            throw new InvalidDataException("Accepted input after closure");
        }

        var invalid = new MqaCoreStream(48000);
        reject(() => invalid.Step([1, 0], 0, 1, out _), "left-aligned");
        ExpectClosed(() => invalid.Drain());
        ExpectClosed(() => invalid.Step(samples, 0, 1, out _));
        reject(() => new MqaCoreStream(48000).Drain(), "Incomplete");

        var normal = new MqaCoreStream(48000);
        var strict = new MqaCoreStream(48000);
        var diagnostic = new MqaCoreStream(48000, compareOnly: true);
        using var pcm = new MemoryStream();
        void Append(ReadOnlySpan<int> block)
        {
            foreach (int sample in block)
            {
                if ((byte)sample != 0) throw new InvalidDataException("Non-PCM24 output");
                pcm.WriteByte((byte)(sample >> 8));
                pcm.WriteByte((byte)(sample >> 16));
                pcm.WriteByte((byte)(sample >> 24));
            }
        }

        int frames = samples.Length / 2;
        for (int offset = 0; offset < frames;)
        {
            int count = frames - offset;
            var block = normal.Step(samples, offset, count, out int taken);
            if (offset == 0 && taken == count)
                throw new InvalidDataException("Partial consumption was not exercised");
            foreach (var other in new[] { strict, diagnostic })
            {
                if (!other.Step(samples, offset, count, out int otherTaken).SequenceEqual(block) || otherTaken != taken)
                    throw new InvalidDataException("Interleaved streams diverged");
            }
            Append(block);
            offset += taken;
        }

        static void DrainAll(MqaCoreStream stream)
        {
            while (!stream.Drain().IsEmpty) { }
        }

        while (true)
        {
            var tail = normal.Drain();
            if (tail.IsEmpty) break;
            Append(tail);
        }
        if (!normal.Drain().IsEmpty || normal.OutputFrames != frames * 2 || normal.OutputCrcChecks != 0)
            throw new InvalidDataException("Unexpected final stream state");
        Program.EqualHash(Convert.ToHexString(SHA256.HashData(pcm.ToArray())), expectedHash, "interleaved streams");
        ExpectClosed(() => normal.Step(samples, 0, 1, out _));

        foreach (var stream in new[] { strict, diagnostic })
        {
            stream.state.dec.output.crc_armed = 1;
            stream.state.dec.output.crc_expect = 0xDEADBEEF;
        }
        reject(() => DrainAll(strict), "checksum");
        ExpectClosed(() => strict.Drain());
        DrainAll(diagnostic);
        if (diagnostic.OutputCrcFailures != 1 || diagnostic.OutputCrcChecks != 1 || strict.OutputCrcFailures != 1)
            throw new InvalidDataException("Final CRC failure not reported");
    }
}
