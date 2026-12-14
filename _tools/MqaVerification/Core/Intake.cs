// Adapted from audioburro/mqa (MIT), see LICENSE.txt.
namespace MqaVerification.Core;

internal sealed partial class Unfold
{
    // Apply control messages ahead of the current group. Indicators here are stream metadata only.
    internal sealed class Intake
    {
        internal Bitstream bs = new();
        internal int active;
        internal int indicator;
        internal int indicator_enable;
        internal uint stream_pos;
        internal uint end_pos;
        internal uint until_end;
        internal int pending_sync;
        internal uint pending_sync_at;
        internal int xbit;
        internal uint crc;
        internal uint auth_state;
        internal uint auth_pending;
        internal uint auth_byte;
        internal Packet pkt = new();
        internal Window<byte> prefix = new byte[2 * MQA_GROUP];
        internal int just_started;
        internal int aligned;
        internal int synced_once;
        internal int decode_disabled;
        internal int have_params;
        internal int no_decode;
        internal int ds_flag;
        internal uint first_sync;
        internal int rate_changed;
        internal int joined;
        internal uint joined_at;
        internal Window<uint> ds_word = new uint[16];
        internal uint render_bitdepth;
        internal uint render_filter;
        internal uint rate_field;
        internal uint orig_rate;
        internal uint auth_level;
        internal uint auth_info;
        internal Window<uint> level_record = new uint[4];
        internal Conditioner cond = new();
        internal Bitring ring = new();
        internal Window<uint> channel = new uint[MQA_BITRING_BITS / 32];
        internal ulong extracted;
        internal Window<IntakeSpanData> span = Objects<IntakeSpanData>(MQA_INTAKE_SPANS);
        internal uint nspans;
    }

    internal sealed class IntakeSpanData
    {
        internal ulong next;
        internal ulong end;
    }

    private static readonly Window<uint> default_level_record = new uint[] { 0, 0, 20 << 8, 0x1555 };

    private void ApplyItem0(Intake input, BsPacket p, BsItem it)
    {
        BsDatasync d = p.u.datasync;
        uint u5 = it.u.basis.level;
        uint u6 = it.u.basis.lag;
        uint xbit = (uint)input.xbit;
        input.decode_disabled = input.no_decode;
        input.level_record[0] = ~0u;
        input.level_record[2] = u5 << 8;
        if (u6 == 127)
        {
            input.level_record[1] = u5 << 8;
            input.level_record[3] = 0;
        }
        else
        {
            uint v = (ConditionerGainIndex(it.u.basis.gain_index) >> (int)(7 - xbit)) << (int)(8 - xbit);
            int strength = (int)((u6 << 8) + (u5 << 8) - ConditionerLagStrength(v));
            input.level_record[1] = 0u - (u6 << 8);
            input.level_record[3] = (uint)(strength & (~(strength >> 31)));
        }
        input.pkt.alt_mode = 0;
        input.pkt.level = u5 << 8;
        if (!IsSet(d.stream_pos_flag) || IsSet(input.pkt.fresh))
        {
            uint gain2 = ConditionerGainIndex(it.u.basis.gain_index) >> (int)(7 - xbit);
            if (gain2 == 0)
                gain2 = 256u << (int)xbit;
            ConditionerConfigure(input.cond, d.src_rate, it.u.basis.stage2_dither, xbit, (int)gain2, input.level_record);
            if (IsSet(d.stream_pos_flag))
                JoinAt(input, input.stream_pos);
        }
        if (!IsSet(d.stream_pos_flag))
        {
            input.pkt.sync = 0;
            if (!IsSet(input.decode_disabled))
            {
                input.first_sync = 1;
                input.synced_once = 1;
            }
            return;
        }
        {
            uint at = it.u.basis.start_pos * 32;
            uint words = 5;
            uint from = d.items_at + 48;
            if (input.stream_pos >= at || IsSet(input.decode_disabled) || !IsSet(input.indicator))
                return;
            input.pending_sync = (int)at;
            input.pending_sync_at = input.stream_pos;
            if (it.size >= 48)
                words = ((it.size - 48) >> 5) + 1;
            if (from + 32 * words <= 32 * MQA_BS_RAW_WORDS)
            {
                Window<uint> table = new uint[MQA_CONDITIONER_MARKER_WORDS];
                uint i;
                uint nbits = (it.size > 48) ? it.size - 48 : 0;
                for (i = 0; i < words && i < MQA_CONDITIONER_MARKER_WORDS; i++)
                {
                    uint bit = from + 32 * i;
                    ulong w = ((ulong)p.raw[bit / 32]) | (((ulong)((bit / 32 + 1 < MQA_BS_RAW_WORDS) ? p.raw[bit / 32 + 1] : 0)) << 32);
                    uint word = (uint)(w >> (int)(bit % 32));
                    if (32 * i >= nbits)
                        word = 0;
                    else if (nbits - 32 * i < 32)
                        word &= (1u << (int)(nbits - 32 * i)) - 1;
                    table[i] = word;
                }

                ConditionerSetMarker(input.cond, at, table, i);
            }
        }
    }

    private void ApplyItem1(Intake input, BsDatasync d, BsItem it)
    {
        if (IsSet(input.decode_disabled))
            return;
        input.pkt.cls = (byte)it.u.low.carrier_class;
        input.pkt.scale_index = (byte)it.u.low.scale_index;
        input.pkt.alt_mode = 0;
        input.have_params = 1;
        input.pkt.decoding = 1;
        input.pkt.variant = (byte)it.u.low.variant;
        input.pkt.salt_select = it.u.low.salt_select;
        if (!IsSet(d.stream_pos_flag))
            return;
        input.pkt.sync_mode = (byte)it.u.low.sync_mode;
        if (input.pending_sync == -1)
            return;
        input.pkt.consumed_hi = (uint)(input.pending_sync + it.u.low.offset);
        input.pkt.has_consumed = 1;
        input.pkt.consumed_lo = (byte)it.u.low.consumed_lo;
    }

    private void ApplyItem2(Intake input, BsDatasync d, BsItem it)
    {
        if (IsSet(input.decode_disabled))
            return;
        input.pkt.scale_index = (byte)it.u.low.scale_index;
        input.pkt.salt_select = it.u.low.salt_select;
        input.have_params = 1;
        input.pkt.decoding = 1;
        if (!IsSet(d.stream_pos_flag) || input.pending_sync == -1)
            return;
        input.pkt.consumed_hi = (uint)(input.pending_sync + it.u.low.offset);
        input.pkt.has_consumed = 1;
        input.pkt.consumed_lo = (byte)it.u.low.consumed_lo;
    }

    private void ApplyDatasyncHeader(Intake input, BsDatasync d)
    {
        if (d.src_rate != input.rate_field)
        {
            input.rate_changed = 1;
            return;
        }
        input.orig_rate = d.orig_rate;
        input.render_filter = d.render_filter;
        input.render_bitdepth = d.render_bitdepth;
        input.auth_level = d.auth_level;
        input.auth_info = d.auth_info;
        if (IsSet(input.pkt.fresh))
        {
            input.auth_byte = (d.auth_info | (d.auth_level << 4)) & 0xff;
            if (IsSet(d.stream_pos_flag))
            {
                input.stream_pos = d.stream_position;
                input.joined = 1;
            }
        }
        input.pkt.format_field = d.orig_rate;
        input.pkt.descriptor = (ushort)((d.render_filter | (d.unknown_1 << 5) | (d.render_bitdepth << 7)) & 0x3ff);
        input.ds_flag = (int)(d.unknown_2 & 1);
    }

    private void OnItem(Intake user, BsPacket p, uint index)
    {
        Intake input = user;
        BsDatasync d = p.u.datasync;
        if (index == 0)
        {
            if (IsSet(input.pkt.fresh))
            {
                uint xbit = (uint)input.xbit;
                ConditionerConfigure(input.cond, d.src_rate, 0, xbit, (int)(256u << (int)xbit), default_level_record);
            }
            ApplyDatasyncHeader(input, d);
        }
        if (IsSet(input.rate_changed) || index >= MQA_BS_MAX_ITEMS)
            return;
        switch (d.item[index].type)
        {
            case 0:
                ApplyItem0(input, p, d.item[index]);
                break;

            case 1:
                ApplyItem1(input, d, d.item[index]);
                break;

            case 2:
                ApplyItem2(input, d, d.item[index]);
                break;

            default:
                break;
        }
    }

    private void OnPacket(Intake user, BsPacket p)
    {
        Intake input = user;
        switch (p.type)
        {
            case MQA_BS_DATASYNC:
                break;

            case MQA_BS_TERMINATE:
                input.end_pos = (uint)(input.bs.abspos + p.u.terminate.bits_to_end);
                break;

            default:
                break;
        }
    }

    private void OnHeader(Intake user, int type, ulong offset)
    {
        Intake input = user;

        if (type == MQA_BS_RECONSTRUCTION)
            input.aligned = 1;
    }

    private void OnSpan(Intake user, ulong first, ulong end)
    {
        Intake input = user;
        if (input.nspans >= MQA_INTAKE_SPANS) throw new InvalidDataException("Too many reconstruction spans");
        input.span[input.nspans].next = first;
        input.span[input.nspans].end = end;
        input.nspans++;
    }

    private void Extract(Intake input, Window<int> a, Window<int> b, uint n)
    {
        uint i;
        for (i = 0; i < n; i++)
        {
            uint bit = (((uint)(a[i] ^ b[i])) >> (int)(8 + input.xbit)) & 1u;
            uint at = (uint)(input.extracted + i) % MQA_BITRING_BITS;
            if (IsSet(bit))
                input.channel[at / 32] |= 1u << (int)(at % 32);
            else
                input.channel[at / 32] &= ~(1u << (int)(at % 32));
        }

        input.extracted += n;
        BitstreamFeed(input.bs, a, b, n);
        while (IsSet(input.nspans))
        {
            ulong lim = (input.span[0].end < input.extracted) ? input.span[0].end : input.extracted;
            while (input.span[0].next < lim)
            {
                uint at = (uint)input.span[0].next % MQA_BITRING_BITS;
                BitringAppend(input.ring, (input.channel[at / 32] >> (int)(at % 32)) & 1u);
                input.span[0].next++;
            }

            if (input.span[0].next < input.span[0].end)
                break;
            SkipSpan(input);
            input.nspans--;
        }
    }

    private void CaptureSamples(Intake input, Window<int> a, Window<int> b, uint count)
    {
        uint i;
        for (i = 0; i < count; i++)
        {
            input.prefix[2 * i] = (byte)a[i];
            a[i] &= ~0xff;
            input.prefix[2 * i + 1] = (byte)b[i];
            b[i] &= ~0xff;
        }

        ConditionerRun(input.cond, a, b, count, input.ring);
        for (i = 0; i < count; i++)
        {
            input.crc = Crc32Word(input.crc, (uint)a[i]);
            input.crc = Crc32Word(input.crc, (uint)b[i]);
        }
    }

    private uint AuthIndicator(Intake input, uint at, int claim)
    {
        uint block = ((at + MQA_INTAKE_AUTH_BLOCK - 1) & (~(MQA_INTAKE_AUTH_BLOCK - 1))) + MQA_INTAKE_AUTH_BLOCK;
        uint blocks = ((block - (input.stream_pos & (~(MQA_INTAKE_AUTH_BLOCK - 1)))) >> 16) - 1;
        if (IsSet(claim) || blocks < input.auth_pending)
            input.auth_pending = blocks;
        if (input.until_end < block - input.stream_pos)
            return 0;
        if (input.auth_byte > 143)
            return 3;
        return (input.auth_byte <= 15) ? 5u : 2u;
    }

    private void JoinAt(Intake input, uint position)
    {
        ConditionerSeek(input.cond, position);
        input.joined_at = position;
    }

    private void StreamStart(Intake input)
    {
        Packet p = input.pkt;
        p.descriptor = (ushort)((p.descriptor & 0x3ff & (~0x80)) | 0x100);
        p.descriptor &= 0xff80;
        input.pending_sync = -1;
        p.format_field = input.rate_field;
        input.active = 1;
        input.indicator_enable = 0;
        input.auth_pending = 0;
        input.auth_state = 0;
        input.indicator = 1;
        input.auth_byte = 0;
        input.synced_once = 0;
        input.stream_pos = 0;
        input.end_pos = ~0u;
        p.decoding = 0;
        p.has_consumed = 0;
        p.level = 0;
        p.fresh = 1;
        input.just_started = 1;
        input.aligned = 0;
        input.no_decode = 0;
        input.decode_disabled = 1;
        input.have_params = 0;
        input.joined = 0;
        p.salt_select = 1;
        p.variant = 0;
        input.crc = 0;
        BitringReset(input.ring);
        input.extracted = 0;
        input.nspans = 0;
        ConditionerConfigure(input.cond, 0, 0, 0, 256, default_level_record);
    }

    private static readonly Window<uint> baseRates = new uint[] { 44100, 48000, 64000 };

    private uint IntakeRateCode(uint hz)
    {
        uint i;
        uint k;
        for (i = 0; i < 3; i++)
            for (k = 0; k < 8; k++)
                if (baseRates[i] << (int)k == hz)
                    return (i << 3) | k;


        return 31;
    }

    private void IntakeInit(Intake input, uint rate_hz)
    {
        BitstreamInit(input.bs, -1, input);
        input.bs.word_shift = 0;
        input.rate_field = IntakeRateCode(rate_hz);
        input.end_pos = ~0u;
        input.until_end = MQA_INTAKE_AUTH_WINDOW;
        input.pending_sync = -1;
        input.pkt.sync = -1;
        input.pkt.length = ~0u;
    }

    private void SyncRecord(Intake input)
    {
        input.pkt.flag5 = (byte)input.synced_once;
        input.pkt.format = (uint)input.indicator;
        input.pkt.shift = (uint)input.xbit;
    }

    private int StartedGroup(Intake input, Window<int> a, Window<int> b, uint available)
    {
        Packet p = input.pkt;
        uint count;
        int seen;
        int end_reached;
        p.has_consumed = IsSet(p.has_consumed) ? (byte)input.just_started : (byte)0;
        p.present = 1;
        p.fresh = (byte)input.just_started;
        input.first_sync = IsSet(input.just_started) && input.stream_pos <= 1 ? 1u : 0u;
        count = (available < FRAMES_PER_GROUP) ? available : FRAMES_PER_GROUP;
        if (input.end_pos <= input.stream_pos + count)
            count = input.end_pos - input.stream_pos;
        if (IsSet(p.fresh) && IsSet(input.stream_pos & 31))
        {
            uint align = 32 - (input.stream_pos & 31);
            p.count = (available < align) ? available : align;
            if (available < p.count + MQA_INTAKE_LOOKAHEAD)
            {
                p.count = 0;
                return 0;
            }
            Extract(input, a + MQA_INTAKE_LOOKAHEAD, b + MQA_INTAKE_LOOKAHEAD, p.count);
            p.present = 0;
            p.sync = 0;
            p.length = 0;
            input.stream_pos += p.count;
            JoinAt(input, input.stream_pos);
            return 1;
        }
        p.sync = -1;
        if (input.end_pos > input.stream_pos + count)
            count &= ~31u;
        p.count = count;
        seen = input.just_started;
        if (input.end_pos > input.stream_pos + MQA_INTAKE_LOOKAHEAD)
        {
            uint frames = input.end_pos - MQA_INTAKE_LOOKAHEAD - input.stream_pos;
            if (frames > FRAMES_PER_GROUP)
                frames = FRAMES_PER_GROUP;
            if (available < frames + MQA_INTAKE_LOOKAHEAD)
            {
                p.count = 0;
                return 0;
            }
            Extract(input, a + MQA_INTAKE_LOOKAHEAD, b + MQA_INTAKE_LOOKAHEAD, frames);
            if (IsSet(input.rate_changed))
            {
                p.present = 0;
                return 1;
            }
            seen = input.just_started;
        }
        if (IsSet(seen) && !IsSet(input.aligned))
        {
            p.present = 0;
            return 1;
        }
        if (IsSet(p.fresh))
        {
            uint at = IsSet(input.synced_once) ? 0 : IsSet(input.stream_pos) ? input.stream_pos + 1000 : 0;
            input.indicator = (int)AuthIndicator(input, at, 1);
        }
        if ((int)input.stream_pos == input.pending_sync)
        {
            p.sync = input.pending_sync;
            input.first_sync = !IsSet(input.synced_once) ? 1u : 0u;
            input.synced_once = 1;
            input.pending_sync = -1;
        }
        end_reached = input.stream_pos + count >= input.end_pos ? 1 : 0;
        if (!IsSet(input.decode_disabled))
            CaptureSamples(input, a, b, count);
        input.until_end = (input.until_end > count) ? input.until_end - count : 0;
        input.stream_pos += count;
        if ((input.stream_pos & (MQA_INTAKE_AUTH_BLOCK - 1)) == 0 && input.end_pos - input.stream_pos >= MQA_INTAKE_AUTH_BLOCK)
        {
            input.crc = 0;
            if (!IsSet(input.joined) || input.stream_pos - input.joined_at >= MQA_INTAKE_AUTH_BLOCK)
                input.until_end = MQA_INTAKE_AUTH_WINDOW;
            else if (IsSet(input.auth_pending))
                input.auth_pending--;
        }
        input.just_started = 0;
        p.length = input.end_pos;
        if (IsSet(end_reached))
        {
            input.crc = 0;
            input.until_end = MQA_INTAKE_AUTH_WINDOW;
            input.active = 0;
            input.have_params = 0;
        }
        return 1;
    }

    private int IntakeGroup(Intake input, Window<int> a, Window<int> b, uint available)
    {
        Packet p = input.pkt;
        int rc;
        p.prefix = input.prefix;
        if (IsSet(input.active))
        {
            rc = StartedGroup(input, a, b, available);
            SyncRecord(input);
            return rc;
        }
        {
            uint frames = (available < FRAMES_PER_GROUP) ? available : FRAMES_PER_GROUP;
            uint window = (available < frames + FRAMES_PER_GROUP) ? available : frames + FRAMES_PER_GROUP;
            int start = -1;
            int bit;
            if (frames == 0)
                return 0;
            p.present = 0;
            for (bit = 0; bit < 8 && start < 0; bit++)
            {
                uint reg = 0;
                uint i;
                for (i = 0; i < window; i++)
                {
                    reg = (reg >> 1) | (((((uint)(a[i] ^ b[i])) >> (int)(bit + 8)) & 1u) << 31);
                    if (i >= 31 && reg == unchecked((uint)MQA_BS_MAGIC))
                    {
                        start = (int)i - 31;
                        input.xbit = bit;
                        break;
                    }
                }
            }

            if (start < 0)
            {
                p.count = frames;
                SyncRecord(input);
                return 1;
            }
            if (start > 0)
            {
                p.count = ((uint)start < frames) ? (uint)start : frames;
                SyncRecord(input);
                return 1;
            }
            if (available < 512)
            {
                p.count = frames;
                SyncRecord(input);
                return 1;
            }
            StreamStart(input);
            BitstreamReset(input.bs);
            input.bs.xbit = input.xbit + MQA_BS_MIN_BIT;
            Extract(input, a, b, MQA_INTAKE_LOOKAHEAD);
            p.count = FRAMES_PER_GROUP;
            rc = StartedGroup(input, a, b, available);
            SyncRecord(input);
            return rc;
        }
    }
}
