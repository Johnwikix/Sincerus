// Adapted from audioburro/mqa (MIT), see LICENSE.txt.
namespace MqaVerification.Core;

internal sealed partial class Unfold
{
    // A decoder and its scratch buffers belong to one stream. Feed and Run count stereo frames.
    // Samples at this boundary are signed 24-bit integers left-aligned in 32-bit words.
    internal sealed class StreamDecoder
    {
        internal Decoder dec = new();
        internal Intake input = new();
        internal int finishing;
        internal ulong declined;
        internal Window<int> out_l = new int[MQA_STREAM_DECODER_GROUP_MAX];
        internal Window<int> out_r = new int[MQA_STREAM_DECODER_GROUP_MAX];
    }

    // Link rings and parser callbacks only after the whole state graph exists.
    // This factory is the single entry point for creating a new stream.
    internal StreamDecoder Initialize(uint rate_hz)
    {
        var sd = new StreamDecoder();
        DecoderInit(sd.dec, mqa_carrier_classes[0]);
        IntakeInit(sd.input, rate_hz);
        DecoderSetInputRate(sd.dec, IntakeRateCode(rate_hz));
        return sd;
    }

    private uint StreamDecoderSpace(StreamDecoder sd)
    {
        Decoder d = sd.dec;
        uint room = (d.output_ring_pos + RING - d.fill) % RING;
        uint contiguous = RING + TAIL - d.fill;
        return (room < contiguous) ? room : contiguous;
    }

    internal uint Feed(StreamDecoder sd, Window<int> lr, uint n)
    {
        Decoder d = sd.dec;
        uint space = StreamDecoderSpace(sd);
        uint k = (n < space) ? (uint)n : space;
        uint i;
        uint fill = d.fill;
        for (i = 0; i < k; i++)
        {
            d.ring_a[fill + i] = lr[2 * i] >> 8;
            d.ring_b[fill + i] = lr[2 * i + 1] >> 8;
        }

        for (i = fill; i < fill + k && i < TAIL; i++)
        {
            d.ring_a[RING + i] = d.ring_a[i];
            d.ring_b[RING + i] = d.ring_b[i];
        }

        fill += k;
        if (fill >= RING)
        {
            fill -= RING;
            for (i = 0; i < fill; i++)
            {
                d.ring_a[i] = d.ring_a[RING + i];
                d.ring_b[i] = d.ring_b[RING + i];
            }
        }
        d.fill = fill;
        return k;
    }

    internal void Finish(StreamDecoder sd)
    {
        sd.finishing = 1;
        sd.dec.input_end = sd.dec.fill;
    }

    private void StreamDecoderAfterGroup(StreamDecoder sd)
    {
        Decoder d = sd.dec;
        if (d.pos >= RING)
        {
            uint n;
            uint k;
            d.pos -= RING;
            n = d.pos + (IsSet(d.primed) ? (uint)MQA_GROUP : 0);
            for (k = 0; k < n && k < TAIL; k++)
            {
                d.ring_a[k] = d.ring_a[RING + k];
                d.ring_b[k] = d.ring_b[RING + k];
            }
        }
    }

    private uint HeldFrom(Decoder d, uint from)
    {
        return (d.fill >= from) ? d.fill - from : d.fill + RING - from;
    }

    internal uint Run(StreamDecoder sd, Window<int> output, uint capacity)
    {
        Decoder d = sd.dec;
        uint written = 0;
        for (int steps = 0; ; steps++)
        {
            if (steps > 2 * RING) throw new InvalidDataException("Group decoder stalled");
            uint slot;
            uint group_slot;
            uint avail;
            StreamDecoderAfterGroup(sd);
            group_slot = d.pos + (IsSet(d.primed) ? (uint)MQA_GROUP : 0);
            slot = group_slot % RING;
            var la = _inputLeft;
            var lb = _inputRight;
            Window<int> a = default;
            Window<int> b = default;
            uint produced;
            int rc;
            int step = 0;
            avail = HeldFrom(d, slot);
            if (!IsSet(sd.finishing) && avail < MQA_GROUP + MQA_INTAKE_LOOKAHEAD + MQA_GROUP)
                break;
            if (written + MQA_STREAM_DECODER_GROUP_MAX > capacity)
                break;
            if (avail > 0)
            {
                if (group_slot + MQA_GROUP + MQA_INTAKE_LOOKAHEAD + MQA_GROUP <= RING + TAIL)
                {
                    a = d.ring_a + group_slot;
                    b = d.ring_b + group_slot;
                }
                else
                {
                    CopyLookahead(d.ring_a.Span, (int)slot, la.Span);
                    CopyLookahead(d.ring_b.Span, (int)slot, lb.Span);
                    a = la;
                    b = lb;
                }
                if (avail > MQA_GROUP + MQA_INTAKE_LOOKAHEAD + MQA_GROUP)
                    avail = MQA_GROUP + MQA_INTAKE_LOOKAHEAD + MQA_GROUP;
                step = IntakeGroup(sd.input, a, b, avail);
                if (IsSet(step) && a == la)
                {
                    // Write back to the contiguous group, including the mirrored tail.
                    Copy(la, d.ring_a + group_slot, MQA_GROUP);
                    Copy(lb, d.ring_b + group_slot, MQA_GROUP);
                }
            }
            if (!IsSet(step))
            {
                if (!IsSet(sd.finishing))
                    break;
                if (d.flush_pos == ~0u)
                {
                    if (d.pos == d.fill)
                        break;
                    d.flush_pos = d.fill;
                }
            }
            d.stream_pos = sd.input.stream_pos;
            d.notify_enable = sd.input.active;
            d.out_l = sd.out_l;
            d.out_r = sd.out_r;
            rc = DecoderGroup(d, sd.input.pkt);
            if (!IsSet(d.notify_enable))
                sd.input.active = 0;
            if (rc == MQA_DECODER_UNSUPPORTED)
            {
                sd.declined++;
                break;
            }
            produced = (uint)(d.out_l - sd.out_l);
            if (produced != d.out_r - sd.out_r || produced > capacity - written)
                throw new InvalidDataException("Invalid reconstruction block size");
            for (uint n = 0; n < produced; n++)
            {
                output[2 * (written + n)] = sd.out_l[n] << 8;
                output[2 * (written + n) + 1] = sd.out_r[n] << 8;
            }
            written += produced;
            if (IsSet(step) && sd.input.pkt.count == 0 && rc == 0)
                break;
            if (rc == 0 && !IsSet(sd.finishing))
                break;
        }

        return written;
    }

    private static void CopyLookahead(ReadOnlySpan<int> ring, int slot, Span<int> destination)
    {
        int first = Math.Min(RING - slot, destination.Length);
        ring.Slice(slot, first).CopyTo(destination);
        ring[..(destination.Length - first)].CopyTo(destination[first..]);
    }

    private readonly Window<int> _inputLeft = new int[MQA_GROUP + MQA_INTAKE_LOOKAHEAD + MQA_GROUP];
    private readonly Window<int> _inputRight = new int[MQA_GROUP + MQA_INTAKE_LOOKAHEAD + MQA_GROUP];
}
