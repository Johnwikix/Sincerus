namespace MqaVerification.Core;

// One owner per carrier. Only reset after rewinding the carrier to frame zero.
// Both sides use stereo PCM24 left-aligned in int32. Returned spans expire on the next call.
internal sealed partial class MqaCoreStream
{
    internal const int OutputCapacityFrames = 4096;
    private Unfold engine = new();
    private readonly uint rate;
    private Unfold.StreamDecoder state;
    private readonly int[] decoded = new int[2 * OutputCapacityFrames];
    private long inputFrames;
    private bool failed;
    private bool complete;

    // The most recent validated block remains readable until Step, Drain or Reset.
    private int blockSamples;
    internal ReadOnlySpan<int> LastOutput => decoded.AsSpan(0, blockSamples);
    internal long OutputFrames { get; private set; }
    internal ulong DataSyncPackets => state.input.bs.dataSyncPackets;
    internal int OutputCrcChecks => state.dec.output.crcChecks;
    internal int OutputCrcFailures => state.dec.output.crcFailures;
    internal bool LongKernel => state.dec.output.kernel != 0;

    internal MqaCoreStream(int sampleRate)
    {
        if (sampleRate is not (44100 or 48000))
            throw new ArgumentOutOfRangeException(nameof(sampleRate));
        rate = (uint)sampleRate;
        state = engine.Initialize(rate);
    }

    internal void Reset()
    {
        // Reuse the 32 KiB output buffer only. The parser, predictor, checksums
        // and their scratch storage must be independent of the previous pass.
        engine = new();
        state = engine.Initialize(rate);
        inputFrames = 0;
        OutputFrames = 0;
        blockSamples = 0;
        failed = false;
        complete = false;
    }

#if MQA_VERIFICATION
    // Only the offline commercial-reference comparison can inspect a rejected CRC block.
    private readonly bool compareOnly;
    internal MqaCoreStream(int sampleRate, bool compareOnly) : this(sampleRate) => this.compareOnly = compareOnly;
#else
    private const bool compareOnly = false;
#endif

    // Retry the unconsumed suffix even when this step returned no output.
    internal ReadOnlySpan<int> Step(int[] input, int offsetFrames, int countFrames, out int consumedFrames)
    {
        if (failed || state.finishing != 0)
            throw new InvalidOperationException("Cannot feed a failed or draining stream");
        ArgumentNullException.ThrowIfNull(input);
        ArgumentOutOfRangeException.ThrowIfNegative(offsetFrames);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(countFrames);
        if (offsetFrames > input.Length / 2 - countFrames)
            throw new ArgumentOutOfRangeException(nameof(countFrames));

        return Process(input, offsetFrames, countFrames, out consumedFrames);
    }

    // The first empty drain confirms termination and the exact decoded length.
    internal ReadOnlySpan<int> Drain()
    {
        if (failed) throw new InvalidOperationException("Cannot drain a failed stream");
        if (complete) return [];
        return Process(null, 0, 0, out _);
    }

    private ReadOnlySpan<int> Process(int[]? input, int offsetFrames, int countFrames, out int consumedFrames)
    {
        // Any failure invalidates the mutable decoder, including failures during a partial feed.
        failed = true;
        blockSamples = 0;
        consumedFrames = 0;
        try
        {
            if (input != null)
            {
                var samples = new Unfold.Window<int>(input, offsetFrames * 2);
                consumedFrames = (int)engine.Feed(state, samples, (uint)countFrames);
                for (int i = 0; i < consumedFrames * 2; i++)
                    if ((samples[i] & 255) != 0)
                        throw new InvalidDataException("Expected left-aligned PCM24");
                inputFrames += consumedFrames;
                if (inputFrames >= uint.MaxValue)
                    throw new InvalidDataException("Carrier exceeds decoder position range");
            }
            else if (state.finishing == 0)
            {
                engine.Finish(state);
            }

            int count = (int)engine.Run(state, decoded, OutputCapacityFrames);
            var decoder = state.dec;
            if (state.declined != 0 || decoder.unsupported != 0 || state.input.cond.unsupported != 0)
                throw new InvalidDataException($"Unsupported stream ({decoder.unsupported_why})");
            if (state.input.rate_changed != 0 || decoder.output.copied != 0)
                throw new InvalidDataException("Unrecognized carrier, passthrough segment or rate change");
            if (state.input.bs.errors != 0 || decoder.checkFailures != 0 || (!compareOnly && OutputCrcFailures != 0))
                throw new InvalidDataException("Control, message or output checksum failed");
            OutputFrames += count;
            if (OutputFrames > inputFrames * 2)
                throw new InvalidDataException("Unexpected output length");
            if (count == 0 && consumedFrames == 0)
            {
                if (input != null) throw new InvalidDataException("Decoder stalled");
                if (DataSyncPackets == 0 || state.input.end_pos != inputFrames || state.input.stream_pos != inputFrames
                    || state.input.active != 0 || OutputFrames == 0 || OutputFrames != inputFrames * 2)
                    throw new InvalidDataException("Incomplete or unsupported stream, missing termination or unexpected latency");
                complete = true;
            }
            failed = false;
            blockSamples = 2 * count;
            return LastOutput;
        }
        catch (Exception ex) when (ex is IndexOutOfRangeException or ArithmeticException or ArgumentException)
        {
            throw new InvalidDataException("Invalid bitstream or unsupported decoder state", ex);
        }
    }
}
