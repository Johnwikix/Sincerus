// Adapted from audioburro/mqa (MIT), see LICENSE.txt.
namespace MqaVerification.Core;

internal sealed partial class Unfold
{
    internal sealed class Packet
    {
        internal uint count;
        internal byte present;
        internal byte flag5;
        internal uint format;
        internal uint format_field;
        internal ushort descriptor;
        internal byte variant;
        internal uint salt_select;
        internal uint length;
        internal byte decoding;
        internal byte alt_mode;
        internal byte cls;
        internal uint shift;
        internal uint level;
        internal byte scale_index;
        internal byte fresh;
        internal int sync;
        internal byte sync_mode;
        internal byte has_consumed;
        internal uint consumed_hi;
        internal byte consumed_lo;
        internal Window<byte> prefix;
    }

    internal sealed class Decoder
    {
        internal Window<int> ring_a = new int[MQA_RING_WORDS + MQA_RING_TAIL];
        internal Window<int> ring_b = new int[MQA_RING_WORDS + MQA_RING_TAIL];
        internal uint pos;
        internal uint fill;
        internal uint stream_pos;
        internal Descrambler descrambler = new();
        internal uint descramble_pos;
        internal StreamParser parser = new();
        internal ByteRing sym_ring = new();
        internal ByteRing aux_ring = new();
        internal Window<byte> sym_data = new byte[2048];
        internal Window<byte> aux_data = new byte[1024];
        internal DecoderParamsData parameters = new();
        internal Refine refine = new();
        internal ResidualStage residual = new();
        internal OutputStage output = new();
        internal int mode;
        internal int primed;
        internal int resync_mode;
        internal uint flush_pos;
        internal int notify_enable;
        internal int ended;
        internal uint checkFailures;
        internal uint input_end;
        internal uint passthrough_pending;
        internal byte flags;
        internal int unsupported;
        internal string? unsupported_why;
        internal uint output_ring_pos;
        internal Window<int> out_l;
        internal Window<int> out_r;
        internal uint out_count;
        internal ulong passed;
    }

    internal sealed class DecoderParamsData
    {
        internal uint kernel_param;
        internal uint format_field;
        internal ushort descriptor;
        internal byte variant;
        internal uint salt_select;
        internal uint cls;
        internal uint scale_index;
        internal uint shift;
    }

    private void OnRecord(Decoder user, StreamRecord rec)
    {
        Decoder d = user;
        d.sym_ring.wpos = d.sym_ring.cursor = 0;
        d.aux_ring.wpos = d.aux_ring.cursor = 0;
        d.refine.step_request = mqa_residual_scale_table[(rec.id >> 6) & 63];
        d.refine.counter = 0;
        d.refine.seek = 0;
        d.refine.pending = 1;
        ResidualStageConfigure(d.residual, (rec.id >> 12) & 63, (rec.id >> 18) & 63, -1, rec.a, rec.a_len);
        {
            OutputRestart r = new();
            uint idx = d.parameters.scale_index & 63;
            uint rep = (idx << 6) | (idx << 12) | (idx << 18);
            int match = (!IsSet((rec.id ^ rep) & 0xfc0) && !IsSet((rec.id ^ rep) & 0x3f000) && !IsSet(((rec.id >> 16) ^ (rep >> 16)) & 0xfc)) ? 1 : 0;

            r.flavour = 0;
            r.valid = 1;
            r.descriptor = d.parameters.descriptor;
            r.variant = d.parameters.variant;
            r.salt_select = d.parameters.salt_select;
            r.scale = IsSet(match) ? (int)mqa_residual_scale_table[d.parameters.scale_index & 63] : 3;
            r.kernel_param = d.parameters.kernel_param;
            r.format_field = d.parameters.format_field;
            Copy(rec.b, r.part_b, r.part_b.Length);
            if (OutputStageRestart(d.output, r) < 0)
            {
                d.unsupported = 1;
                d.unsupported_why = "record restart form";
            }
        }
    }

    private void OnSync(Decoder user, StreamSync s)
    {
        Decoder d = user;
        if (s.kind == 2)
        {
            d.refine.step_request = mqa_residual_scale_table[(s.id >> 6) & 63];
            d.refine.counter = s.pos;
            d.refine.seek = (int)d.aux_ring.wpos;
            d.refine.pending = 1;
        }
        else if (s.kind == 5)
        {
            ResidualStageConfigure(d.residual, (s.id >> 12) & 63, (s.id >> 18) & 63, (int)d.sym_ring.wpos, default, 0);
        }
        if (IsSet(s.flag))
        {
            d.output.crc_armed = 1;
            d.output.crc_expect = s.word;
        }
    }

    private void StreamReset(Decoder d)
    {
        d.primed = 0;
        d.mode = 0;
        d.resync_mode = 0;
    }

    private void AnnounceEnd(Decoder d)
    {
        if (!IsSet(d.notify_enable))
            return;
        d.notify_enable = 0;

        d.ended = 1;
    }

    private void OnSyncMismatch(Decoder user)
    {
        Decoder d = user;
        AnnounceEnd(d);
        StreamReset(d);
        d.checkFailures++;
        d.flush_pos = d.fill;
    }

    private void OnCheckFail(Decoder user)
    {
        Decoder d = user;
        d.checkFailures++;
        d.refine.step = 0;
        d.refine.pending = 0;
    }

    private void DecoderInit(Decoder d, CarrierClass cls)
    {
        uint i;

        d.sym_ring.data = d.sym_data;
        d.sym_ring.size = d.sym_data.Length;
        d.aux_ring.data = d.aux_data;
        d.aux_ring.size = d.aux_data.Length;
        DescramblerInit(d.descrambler);
        StreamInit(d.parser, d.sym_ring, d.aux_ring);
        d.parser.user = d;
        d.refine.ring = d.aux_ring;
        d.refine.ch[0].coef = d.refine.ch[1].coef = mqa_refine_coef_sets[1].coef;
        ResidualStageInit(d.residual, d.sym_ring, cls);
        OutputStageInit(d.output);
        d.input_end = ~0u;
        d.flush_pos = ~0u;
        d.output_ring_pos = MQA_RING_WORDS - 1;
        d.refine.lcg[0] = NrLcgStep(0);
        d.refine.lcg[1] = NrLcgStep(d.refine.lcg[0]);
        for (i = 0; i < 2; i++)
        {
            d.residual.ch[i].predictor.noise[0].state = d.refine.lcg[0];
            d.residual.ch[i].predictor.noise[1].state = d.refine.lcg[1];
        }

        OutputStageOpen(d.output, 31);
    }

    private void DecoderSetInputRate(Decoder d, uint rate_code)
    {
        d.flags = (byte)((rate_code & 0x1f) << 1);
        OutputStageOpen(d.output, rate_code);
    }

    private void DescrambleTo(Decoder d, uint target, uint parse_pos, int sync_by_items)
    {
        if (target >= MQA_RING_WORDS) throw new InvalidDataException("Invalid descrambler target");
        while (d.descramble_pos != target)
        {
            uint dist = (target >= d.descramble_pos) ? target - d.descramble_pos : target + MQA_RING_WORDS - d.descramble_pos;
            uint room = (MQA_STREAM_FIFO - d.parser.avail) / 2;
            uint n = (dist < room) ? dist : room;
            int sync = IsSet(sync_by_items) ? (d.parser.items > 3 ? 1 : 0) : 0;
            if (!IsSet(d.parser.started))
                return;
            uint consumed_before = d.parser.consumed;
            d.descramble_pos = DescramblerFill(d.descrambler, d.parser.fifo + d.parser.avail, d.ring_a, d.ring_b, d.descramble_pos, n);
            d.parser.avail += 2 * n;
            StreamParse(d.parser, parse_pos, sync);
            if (!IsSet(d.parser.started))
                return;
            if (n == 0 && d.parser.consumed == consumed_before)
            {
                d.unsupported = 1;
                d.unsupported_why = "descrambler stall";
                return;
            }
        }
    }

    private int Reconstruct(Decoder d, uint at, uint count, Window<byte> digits, uint format, int check_crc, int pass)
    {
        var p = _residualLeft;
        var q = _residualRight;
        int n;
        RefineGroup(d.refine, d.ring_a + at, d.ring_b + at, count);
        if (ResidualStageGroup(d.residual, count, digits, p, q) == MQA_RESIDUAL_UNSUPPORTED)
        {
            d.unsupported_why = "the residual stage over a carrier-digit FIFO";
            return MQA_DECODER_UNSUPPORTED;
        }
        n = OutputStageGroup(d.output, d.ring_a + at, d.ring_b + at, count, p, q, d.out_l, d.out_r, format, check_crc, pass, d.ring_a + at + count, d.ring_b + at + count, ref d.output_ring_pos);
        if (n < 0)
        {
            d.unsupported_why = IsSet(d.output.kernel) ? "the alternative reconstruction kernel" : "the output stage";
            return MQA_DECODER_UNSUPPORTED;
        }
        d.out_l += n;
        d.out_r += n;
        d.out_count += (uint)n;
        return 0;
    }

    private int PacketStart(Decoder d, Packet pkt, int with_digits, Window<byte> digits)
    {
        OutputRestart r = new();
        uint set = (d.parameters.kernel_param & 7) * 3 + (d.parameters.kernel_param >> 3);
        int level = (int)(0x30000 - pkt.level);
        d.parameters.format_field = pkt.format_field;
        d.parameters.descriptor = pkt.descriptor;
        d.parameters.kernel_param = ((uint)d.flags >> 1) & 0x1f;
        d.parameters.variant = pkt.variant;
        d.parameters.salt_select = pkt.salt_select;
        d.parameters.scale_index = pkt.scale_index;
        d.parameters.cls = pkt.cls;
        d.parameters.shift = pkt.shift;
        set = (d.parameters.kernel_param & 7) * 3 + (d.parameters.kernel_param >> 3);
        if (set > 3)
            set = 3;
        d.aux_ring.cursor = 0;
        d.sym_ring.wpos = d.sym_ring.cursor = 0;
        d.aux_ring.wpos = 0;

        r.flavour = 1;
        r.valid = pkt.decoding;
        r.descriptor = pkt.descriptor;
        r.variant = pkt.variant;
        r.salt_select = pkt.salt_select;
        r.scale = mqa_residual_scale_table[pkt.scale_index & 63];
        r.kernel_param = d.parameters.kernel_param;
        r.format_field = pkt.format_field;
        r.position = d.stream_pos - pkt.count;
        if (IsSet(with_digits) || IsSet(pkt.decoding))
        {
            int gain = RefineGainFromLevel(level + (IsSet(pkt.variant) ? -65536 : -38318));
            RefineSetup(d.refine, -gain, (int)(mqa_carrier_classes[pkt.cls].levels << (int)pkt.shift), set, SALT_MAIN);
            if (ResidualStageSetup(d.residual, mqa_carrier_classes[pkt.cls], pkt.scale_index, d.parameters.kernel_param, pkt.shift) < 0)
            {
                d.unsupported_why = "a carrier class with more than one digit level";
                return MQA_DECODER_UNSUPPORTED;
            }
            if (IsSet(with_digits))
                ResidualStageStart(d.residual, 1, digits);
            else
                ResidualStagePosition(d.residual, 0, 0xffffffffu, 0, 1, digits);
        }
        else if (IsSet(pkt.alt_mode))
        {
            int gain = RefineGainFromLevel(level);
            uint salt = (pkt.salt_select == 0) ? 0 : (pkt.salt_select == 1) ? SALT_ALT : SALT_MAIN;
            RefineSetup(d.refine, -gain, (int)(1u << (int)pkt.shift), set, salt);
        }
        if (OutputStageRestart(d.output, r) < 0)
        {
            d.unsupported_why = "the alternative reconstruction kernel";
            return MQA_DECODER_UNSUPPORTED;
        }
        return 0;
    }

    private int Realign(Decoder d, Packet pkt, uint parse_pos, Window<byte> digits)
    {
        uint set = (d.parameters.kernel_param & 7) * 3 + (d.parameters.kernel_param >> 3);
        int level = (int)(0x30000 - pkt.level);
        int gain = RefineGainFromLevel(level + (IsSet(d.parameters.variant) ? -65536 : -38318));
        CarrierClass cls = mqa_carrier_classes[d.parameters.cls & 3];
        if (set > 3)
            set = 3;
        RefineSetup(d.refine, -gain, (int)(cls.levels << (int)d.parameters.shift), set, SALT_MAIN);
        if (ResidualStageSetup(d.residual, cls, d.parameters.scale_index, d.parameters.kernel_param, d.parameters.shift) < 0)
            return -1;
        ResidualStagePosition(d.residual, parse_pos, (uint)pkt.sync, pkt.sync_mode, 1, digits);
        return 0;
    }

    private uint Available(Decoder d, uint count)
    {
        uint end = d.input_end;
        if (d.pos >= end)
        {
            if (end > 63)
                return count;
            end += MQA_RING_WORDS;
        }
        return (count < end - d.pos) ? count : end - d.pos;
    }

    private int Passthrough(Decoder d, uint count, uint format)
    {
        int n = OutputStagePassthrough(d.output, d.ring_a + d.pos, d.ring_b + d.pos, count, d.out_l, d.out_r, format, ref d.output_ring_pos);
        if (n < 0)
            return -1;
        d.pos += count;
        d.out_l += n;
        d.out_r += n;
        d.out_count += (uint)n;
        d.passed += (ulong)n;
        return 0;
    }

    private int Flush(Decoder d)
    {
        uint target = (d.flush_pos >= d.pos) ? d.flush_pos : MQA_RING_WORDS;
        uint count;
        if (target > d.input_end && d.pos < d.input_end)
            target = d.input_end;
        if (target == d.flush_pos)
            d.flush_pos = ~0u;
        count = target - d.pos;
        StreamReset(d);
        d.passthrough_pending = 0;
        return Passthrough(d, count, 0);
    }

    private int NoPacket(Decoder d, Packet pkt)
    {
        uint count;
        if (IsSet(d.primed))
        {
            d.primed = 0;
            d.pos += MQA_GROUP;
            d.passthrough_pending = pkt.count;
            if (Reconstruct(d, d.pos - MQA_GROUP, MQA_GROUP, default, pkt.format, 0, 2) < 0)
                return -1;
            return 1;
        }
        count = IsSet(pkt.present) ? pkt.count : Available(d, pkt.count);
        StreamReset(d);
        return (Passthrough(d, count, pkt.format) < 0) ? -1 : 1;
    }

    private int DecoderGroup(Decoder d, Packet pkt)
    {
        var digits = _carrierDigits;
        uint remaining;
        uint parse_pos;
        uint ahead;
        uint target;
        uint group_at;
        int crc_due;
        int two_pass;
        if (d.flush_pos != ~0u)
        {
            if (Flush(d) < 0)
            {
                d.unsupported_why = "passthrough output";
                return MQA_DECODER_UNSUPPORTED;
            }
            return 1;
        }
        if (IsSet(d.passthrough_pending))
        {
            uint count = Available(d, d.passthrough_pending);
            d.passthrough_pending -= count;
            if (Passthrough(d, count, 0) < 0)
            {
                d.unsupported_why = "passthrough output";
                return MQA_DECODER_UNSUPPORTED;
            }
            return 1;
        }
        if (pkt.count == 0)
            return 0;
        if (!IsSet(pkt.present))
        {
            if (NoPacket(d, pkt) < 0)
            {
                d.unsupported_why = "passthrough output";
                return MQA_DECODER_UNSUPPORTED;
            }
            return 1;
        }
        if (IsSet(pkt.fresh))
        {
            int join = (IsSet(pkt.flag5) && pkt.count == d.stream_pos) ? 1 : 0;
            int with_digits;
            d.mode = IsSet(pkt.decoding) ? 2 : pkt.alt_mode;
            if (IsSet(join) && d.mode != 0)
            {
                d.parser.started = 1;
                d.parser.consumed = 0;
                DescramblerStart(d.descrambler, 0);
                DescramblerFillBytes(d.descrambler, d.parser.fifo, pkt.prefix, 0, 64);
                d.parser.avail = 64;
                d.descramble_pos = (d.pos + MQA_GROUP) % MQA_RING_WORDS;
                d.descramble_pos = DescramblerFill(d.descrambler, d.parser.fifo + 64, d.ring_a, d.ring_b, d.descramble_pos, MQA_GROUP);
                d.parser.avail += 64;
                with_digits = pkt.decoding;
            }
            else
            {
                d.parser.started = 0;
                d.parser.consumed = IsSet(pkt.has_consumed) ? 2 * pkt.consumed_hi + pkt.consumed_lo : 0xffffffffu;
                with_digits = (IsSet(pkt.decoding) && IsSet(join)) ? 1 : 0;
            }
            Clear(digits, digits.Length);
            if (IsSet(with_digits) && mqa_carrier_classes[pkt.cls].levels > 1)
                CarrierDigits(d.ring_a + d.pos, d.ring_b + d.pos, MQA_GROUP / 2, pkt.shift, mqa_carrier_classes[pkt.cls], digits);
            d.resync_mode = IsSet(with_digits) ? 1 : 0;
            d.parser.type = -1;
            d.parser.rings_enabled = 0;
            if (PacketStart(d, pkt, with_digits, digits) < 0)
                return MQA_DECODER_UNSUPPORTED;
        }
        if (d.mode == 0)
        {
            if (NoPacket(d, pkt) < 0)
            {
                d.unsupported_why = "passthrough output";
                return MQA_DECODER_UNSUPPORTED;
            }
            return 1;
        }
        if (d.mode != 2)
        {
            d.unsupported_why = "alignment mode";
            return MQA_DECODER_UNSUPPORTED;
        }
        if (!IsSet(d.primed))
        {
            d.primed = 1;
            return 1;
        }
        remaining = d.stream_pos - pkt.count;
        parse_pos = remaining - MQA_GROUP;
        if (pkt.sync != -1)
        {
            if (d.resync_mode == 0)
            {
                var sync_digits = _syncDigits;
                d.resync_mode = 1;
                CarrierDigits(d.ring_a + d.pos, d.ring_b + d.pos, MQA_GROUP / 2, pkt.shift, mqa_carrier_classes[pkt.cls], sync_digits);
                if (Realign(d, pkt, parse_pos, sync_digits) < 0)
                {
                    d.unsupported_why = "realignment form";
                    return MQA_DECODER_UNSUPPORTED;
                }
            }
            else
            {
                ResidualStageSync(d.residual, (uint)pkt.sync, pkt.sync_mode);
            }
        }
        two_pass = (d.stream_pos >= pkt.length) ? 1 : 0;
        crc_due = 0;
        if (!IsSet(d.parser.started))
        {
            uint consumed = d.parser.consumed;
            if (IsSet(pkt.has_consumed))
            {
                consumed = 2 * pkt.consumed_hi + pkt.consumed_lo;
                d.parser.consumed = consumed;
            }
            if (consumed >> 1 < d.stream_pos && remaining <= consumed >> 1)
            {
                uint start = consumed - 2 * remaining;
                d.parser.started = 1;
                d.parser.items = 0;
                d.parser.type = -1;
                DescramblerStart(d.descrambler, consumed);
                DescramblerFillBytes(d.descrambler, d.parser.fifo, pkt.prefix, start, 2 * pkt.count - start);
                d.parser.avail = 2 * pkt.count - start;
                d.descramble_pos = (d.pos + pkt.count + ((d.mode == 2) ? (uint)MQA_GROUP : 0)) % MQA_RING_WORDS;
            }
        }
        if (IsSet(d.parser.started))
        {
            ahead = pkt.length - parse_pos;
            if (ahead > MQA_DESCRAMBLE_AHEAD)
                ahead = MQA_DESCRAMBLE_AHEAD;
            target = (d.pos + ahead) % MQA_RING_WORDS;
            DescrambleTo(d, target, parse_pos, d.resync_mode != 0 ? 1 : 0);
            if (IsSet(d.unsupported))
                return MQA_DECODER_UNSUPPORTED;
            if (IsSet(d.parser.started))
                crc_due = (pkt.length < parse_pos + pkt.count + 0x1000) ? two_pass : (((parse_pos + pkt.count) & 0xfff) == 0 ? 1 : 0);
        }
        CarrierDigits(d.ring_a + d.pos + MQA_GROUP / 2, d.ring_b + d.pos + MQA_GROUP / 2, MQA_GROUP, pkt.shift, mqa_carrier_classes[pkt.cls], digits);
        group_at = d.pos;
        d.pos += MQA_GROUP;
        if (Reconstruct(d, group_at, MQA_GROUP, digits, pkt.format, IsSet(crc_due) && !IsSet(two_pass) ? 1 : 0, 0) < 0)
            return MQA_DECODER_UNSUPPORTED;
        if (IsSet(two_pass))
        {
            uint rest = pkt.count;
            Clear(digits, digits.Length);
            if (rest > MQA_GROUP / 2)
                CarrierDigits(d.ring_a + d.pos + MQA_GROUP / 2, d.ring_b + d.pos + MQA_GROUP / 2, rest - MQA_GROUP / 2, pkt.shift, mqa_carrier_classes[pkt.cls], digits);
            group_at = d.pos;
            d.pos += rest;
            d.primed = 0;
            if (Reconstruct(d, group_at, rest, digits, pkt.format, crc_due, 1) < 0)
                return MQA_DECODER_UNSUPPORTED;
            AnnounceEnd(d);
            StreamReset(d);
        }
        return 1;
    }

    private readonly Window<int> _residualLeft = new int[MQA_RESIDUAL_GROUP];
    private readonly Window<int> _residualRight = new int[MQA_RESIDUAL_GROUP];
    private readonly Window<byte> _carrierDigits = new byte[2 * MQA_GROUP];
    private readonly Window<byte> _syncDigits = new byte[MQA_GROUP];
}
