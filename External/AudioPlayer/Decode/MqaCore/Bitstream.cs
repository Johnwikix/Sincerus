// Adapted from audioburro/mqa (MIT), see LICENSE.txt.
namespace MqaVerification.Core;

internal sealed partial class Unfold
{
    // Items can affect lookahead before a packet ends. Count completed packets only
    // after checking their checksum. The caller discards all output on a failed check.
    internal sealed class BsItem
    {
        internal uint type;
        internal uint size;
        internal BsItemUData u = new();
    }

    internal sealed class BsItemUData
    {
        internal BsItemUDataBaseData basis = new();
        internal BsItemUDataLowData low = new();
        internal BsItemUDataCipherData cipher = new();
    }

    internal sealed class BsItemUDataBaseData
    {
        internal uint stage2_dither;
        internal uint gain_index;
        internal uint level;
        internal uint lag;
        internal uint start_pos;
    }

    internal sealed class BsItemUDataLowData
    {
        internal uint scale_index;
        internal uint carrier_class;
        internal uint variant;
        internal uint salt_select;
        internal uint sync_mode;
        internal uint consumed_lo;
        internal int offset;
    }

    internal sealed class BsItemUDataCipherData
    {
        internal ulong iv;
        internal uint start_pos;
    }

    internal sealed class BsDatasync
    {
        internal uint stream_pos_flag;
        internal uint orig_rate;
        internal uint src_rate;
        internal uint render_filter;
        internal uint unknown_1;
        internal uint render_bitdepth;
        internal uint unknown_2;
        internal uint auth_info;
        internal uint auth_level;
        internal uint stream_position;
        internal uint item_count;
        internal uint items_at;
        internal Window<BsItem> item = Objects<BsItem>(MQA_BS_MAX_ITEMS);
    }

    internal sealed class BsMetadata
    {
        internal uint metadata_type;
        internal uint is_last;
        internal uint fragment_number;
        internal uint size;
        internal Window<byte> data = new byte[MQA_BS_METADATA_MAX];
    }

    internal sealed class BsPacket
    {
        internal int type;
        internal ulong offset;
        internal uint bits;
        internal uint checksum;
        internal uint checksum_ok;
        internal uint checksum_seed;
        internal Window<uint> raw = new uint[MQA_BS_RAW_WORDS];
        internal BsPacketUData u = new();
    }

    internal sealed class BsPacketUData
    {
        internal BsDatasync datasync = new();
        internal BsPacketUDataTerminateData terminate = new();
        internal BsPacketUDataSizedData sized = new();
        internal BsPacketUDataAuthData auth = new();
        internal BsMetadata metadata = new();
    }

    internal sealed class BsPacketUDataTerminateData
    {
        internal uint bits_to_end;
    }

    internal sealed class BsPacketUDataSizedData
    {
        internal uint size;
        internal uint unknown;
    }

    internal sealed class BsPacketUDataAuthData
    {
        internal uint auth_level;
        internal Window<byte> data = new byte[384];
    }

    internal sealed class Bitstream
    {
        internal int xbit;
        internal uint word_shift;
        internal Window<ulong> sync = new ulong[8];
        internal ulong frames;
        internal ulong sync_frame;
        internal Window<byte> buf;
        internal uint cap;
        internal ulong wpos;
        internal ulong rpos;
        internal ulong basis;
        internal ulong abspos;
        internal int seeded;
        internal int lost;
        internal ulong header_at;
        internal ulong span_at;
        internal ulong item_at;
        internal uint item_index;
        internal Intake user = null!;
        internal ulong packets;
        internal ulong dataSyncPackets;
        internal ulong datasyncOffset;
        internal ulong errors;
    }

    internal sealed class CursorState
    {
        internal Bitstream bs = null!;
        internal ulong pos;
        internal uint csum;
        internal int short_;
    }

    private int BitstreamInit(Bitstream bs, int xbit, Intake user)
    {
        bs.xbit = xbit;
        bs.word_shift = MQA_BS_WORD_SHIFT;
        bs.user = user;
        bs.cap = BUF_GROW;
        bs.buf = new byte[bs.cap / 8 + 1];
        return 0;
    }

    private void BitstreamReset(Bitstream bs)
    {
        bs.xbit = -1;
        bs.lost = 0;
        bs.seeded = 0;
        bs.rpos = bs.wpos = 0;
        bs.basis = 0;
        bs.header_at = 0;
        bs.datasyncOffset = 0;
        bs.span_at = 0;
        bs.item_at = 0;
        Clear(bs.sync, bs.sync.Length);
    }

    private void PutBit(Bitstream bs, uint bit)
    {
        if (bs.wpos >= bs.cap)
        {
            uint byte0 = (uint)(bs.rpos / 8);
            if (IsSet(byte0))
            {
                Copy(bs.buf + byte0, bs.buf, (uint)((bs.wpos + 7) / 8) - byte0);
                bs.basis += 8 * byte0;
                bs.rpos -= 8 * byte0;
                bs.wpos -= 8 * byte0;
            }
            if (bs.wpos >= bs.cap)
                InvalidBuffer();
        }
        if (IsSet(bit))
            bs.buf[bs.wpos / 8] |= (byte)(1u << (int)(bs.wpos % 8));
        else
            bs.buf[bs.wpos / 8] &= (byte)~(1u << (int)(bs.wpos % 8));
        bs.wpos++;
    }

    private ulong Bits(CursorState c, uint n)
    {
        ulong v = 0;
        uint i;
        if (c.pos + n > c.bs.wpos)
        {
            c.short_ = 1;
            c.pos += n;
            return 0;
        }
        for (i = 0; i < n; i++, c.pos++)
        {
            uint bit = ((uint)c.bs.buf[c.pos / 8] >> (int)(c.pos % 8)) & 1;
            uint x = c.csum & 1;
            v |= ((ulong)bit) << (int)i;
            c.csum = (c.csum >> 1) | (((uint)bit) << 31);
            if (IsSet(x))
                c.csum ^= 3;
        }

        return v;
    }

    private int Sbits(CursorState c, uint n)
    {
        ulong v = Bits(c, n);
        return (int)((v ^ (1UL << (int)(n - 1))) - (1UL << (int)(n - 1)));
    }

    private void Skip(CursorState c, uint n)
    {
        while (IsSet(n))
        {
            uint k = (n > 32) ? 32 : n;
            Bits(c, k);
            n -= k;
        }
    }

    private void Bytes(CursorState c, Window<byte> output, uint n)
    {
        uint i;
        for (i = 0; i < n; i++)
            output[i] = (byte)Bits(c, 8);
    }

    private void RawCopy(Bitstream bs, ulong start, ulong end, BsPacket p)
    {
        uint i;
        uint n;
        if (end > bs.wpos)
            end = bs.wpos;
        n = (end > start) ? (uint)(end - start) : 0;
        if (n > 32 * MQA_BS_RAW_WORDS)
            n = 32 * MQA_BS_RAW_WORDS;
        Clear(p.raw, p.raw.Length);
        for (i = 0; i < n; i++)
            if (IsSet((bs.buf[(start + i) / 8] >> (int)((start + i) % 8)) & 1))
                p.raw[i / 32] |= 1u << (int)(i % 32);
    }

    private void ParseDatasync(CursorState c, Bitstream bs, BsPacket p, ulong start)
    {
        BsDatasync d = p.u.datasync;
        uint i;
        Skip(c, 36);
        d.stream_pos_flag = (uint)Bits(c, 1);
        Skip(c, 1);
        d.orig_rate = (uint)Bits(c, 5);
        d.src_rate = (uint)Bits(c, 5);
        d.render_filter = (uint)Bits(c, 5);
        d.unknown_1 = (uint)Bits(c, 2);
        d.render_bitdepth = (uint)Bits(c, 2);
        d.unknown_2 = (uint)Bits(c, 4);
        d.auth_info = (uint)Bits(c, 4);
        d.auth_level = (uint)Bits(c, 4);
        d.item_count = (uint)Bits(c, 7);
        if (d.item_count > MQA_BS_MAX_ITEMS) throw new InvalidDataException("Too many datasync items");
        for (i = 0; i < d.item_count; i++)
        {
            uint size = (uint)Bits(c, 8);
            d.item[i].size = size;
        }

        for (i = 0; i < d.item_count; i++)
        {
            uint type = (uint)Bits(c, 8);
            d.item[i].type = type;
        }

        d.stream_position = IsSet(d.stream_pos_flag) ? (uint)Bits(c, 32) : 0;
        d.items_at = (uint)(c.pos - start);
        for (i = 0; i < d.item_count; i++)
        {
            BsItem it = d.item[i];
            ulong item_start = c.pos;
            switch (it.type)
            {
                case 0:
                    it.u.basis.stage2_dither = (uint)Bits(c, 2);
                    it.u.basis.gain_index = (uint)Bits(c, 4);
                    it.u.basis.level = (uint)Bits(c, 7);
                    it.u.basis.lag = (uint)Bits(c, 7);
                    if (IsSet(d.stream_pos_flag))
                    {
                        it.u.basis.start_pos = (uint)Bits(c, 27);
                        Skip(c, 1);
                    }
                    break;

                case 1:
                    it.u.low.scale_index = (uint)Bits(c, 6);
                    it.u.low.carrier_class = (uint)Bits(c, 2);
                    it.u.low.variant = (uint)Bits(c, 1);
                    it.u.low.salt_select = (uint)Bits(c, 2);
                    if (IsSet(d.stream_pos_flag))
                    {
                        it.u.low.sync_mode = (uint)Bits(c, 8);
                        it.u.low.consumed_lo = (uint)Bits(c, 1);
                        it.u.low.offset = Sbits(c, 12);
                    }
                    break;

                case 2:
                    it.u.low.scale_index = (uint)Bits(c, 6);
                    it.u.low.salt_select = (uint)Bits(c, 2);
                    if (IsSet(d.stream_pos_flag))
                    {
                        it.u.low.sync_mode = (uint)Bits(c, 3);
                        it.u.low.consumed_lo = (uint)Bits(c, 1);
                        it.u.low.offset = Sbits(c, 12);
                    }
                    break;

                case 3:
                    it.u.cipher.iv = Bits(c, 32) | (Bits(c, 32) << 32);
                    it.u.cipher.start_pos = (uint)Bits(c, 32);
                    break;

                default:
                    break;
            }

            if (c.pos - item_start > it.size && !IsSet(c.short_))
                throw new InvalidDataException("Invalid datasync item length");
            if (c.pos - item_start < it.size)
                Skip(c, (uint)(it.size - (c.pos - item_start)));
            if (IsSet(c.short_))
                break;
            if (!(bs.item_at == p.offset + 1 && bs.item_index >= i))
            {
                bs.item_at = p.offset + 1;
                bs.item_index = i;
                p.bits = (uint)(c.pos - start);
                RawCopy(bs, start, c.pos, p);
                OnItem(bs.user, p, i);
            }
        }
    }

    private int ParsePacket(Bitstream bs, BsPacket p)
    {
        CursorState c = _cursor;
        c.bs = bs;
        c.pos = bs.rpos;
        c.csum = (uint)(bs.abspos & 15);
        c.short_ = 0;
        ulong start = c.pos;
        uint pad;
        uint size;
        p.type = default;
        p.offset = default;
        p.bits = default;
        p.checksum = default;
        p.checksum_ok = default;
        p.checksum_seed = default;
        p.raw.Span.Clear();

        p.offset = bs.basis + start;
        p.checksum_seed = (uint)(bs.abspos & 15);
        p.type = (int)Bits(c, 4);
        if (IsSet(c.short_))
            return 0;
        if (bs.header_at != p.offset + 1)
        {
            bs.header_at = p.offset + 1;
            OnHeader(bs.user, p.type, p.offset);
        }
        switch (p.type)
        {
            case MQA_BS_HOLE:
                size = (uint)Bits(c, 4);
                if (size == 15)
                    size = (uint)Bits(c, 12);
                p.u.sized.size = size;
                Skip(c, size);
                break;

            case MQA_BS_RECONSTRUCTION:

            case MQA_BS_PACKET_6:
                p.u.sized.size = size = (uint)Bits(c, 12);
                if (p.type == MQA_BS_RECONSTRUCTION && !IsSet(c.short_) && bs.span_at != p.offset + 1)
                {
                    bs.span_at = p.offset + 1;
                    OnSpan(bs.user, p.offset + 16, p.offset + 16 + size);
                }
                Skip(c, size);
                break;

            case MQA_BS_DATA:
                p.u.sized.unknown = (uint)Bits(c, 8);
                p.u.sized.size = size = (uint)Bits(c, 12);
                Skip(c, size);
                break;

            case MQA_BS_TERMINATE:
                p.u.terminate.bits_to_end = (uint)Bits(c, 17);
                break;

            case MQA_BS_AUTHENTICATION:
                p.u.auth.auth_level = (uint)Bits(c, 4);
                Bytes(c, p.u.auth.data, 384);
                break;

            case MQA_BS_DATASYNC:
                // Input may end mid-packet. Retain only this packet's partially parsed fields.
                if (bs.datasyncOffset != p.offset + 1)
                {
                    bs.datasyncOffset = p.offset + 1;
                    p.u.datasync = new();
                }
                ParseDatasync(c, bs, p, start);
                break;

            case MQA_BS_METADATA:
                {
                    BsMetadata m = p.u.metadata;
                    m.metadata_type = (uint)Bits(c, 7);
                    m.is_last = (uint)Bits(c, 1);
                    m.fragment_number = (uint)Bits(c, 12);
                    m.size = (uint)Bits(c, 8) + 1;
                    Bytes(c, m.data, m.size);
                    break;
                }

            case MQA_BS_KEY:
                p.u.sized.size = size = (uint)Bits(c, 12);
                p.u.sized.unknown = (uint)Bits(c, 32);
                Skip(c, (size >= 32) ? size - 32 : 0);
                break;

            default:
                return -1;
        }

        if (IsSet(c.short_))
            return 0;
        RawCopy(bs, start, c.pos, p);
        pad = (uint)((start - c.pos) & 31);
        {
            uint i;
            uint expect;
            for (i = 0; i < pad; i++)
            {
                uint x = c.csum & 1;
                c.csum >>= 1;
                if (IsSet(x))
                    c.csum ^= 3;
            }

            expect = c.csum & 15;
            p.checksum_ok = 0;
            p.checksum = (uint)Bits(c, 4);
            if (IsSet(c.short_))
                return 0;
            p.checksum_ok = expect == p.checksum ? 1u : 0u;
        }
        p.bits = (uint)(c.pos - start);
        if (!IsSet(p.checksum_ok))
            return -1;
        bs.rpos = c.pos;
        if (p.type == MQA_BS_DATASYNC && IsSet(p.u.datasync.stream_pos_flag))
            bs.abspos = p.u.datasync.stream_position;
        bs.abspos += p.bits;
        return 1;
    }

    private void ResyncFrom(Bitstream bs, ulong pos)
    {
        bs.rpos = bs.wpos = pos;
        bs.lost = 1;
        Clear(bs.sync, bs.sync.Length);
    }

    private void BitstreamOnSync(Bitstream bs, int bit)
    {
        bs.xbit = bit;
        bs.lost = 0;
        bs.basis = 0;
        bs.rpos = bs.wpos = 0;
        bs.sync_frame = bs.frames + 1 - MQA_BS_MAGIC_BITS;
        bs.seeded = 0;
    }

    private ulong Peek(Bitstream bs, ulong pos, uint n)
    {
        ulong v = 0;
        uint i;
        for (i = 0; i < n; i++, pos++)
            v |= ((ulong)((bs.buf[pos / 8] >> (int)(pos % 8)) & 1)) << (int)i;

        return v;
    }

    private int SeedChecksum(Bitstream bs)
    {
        ulong pos = 0;
        uint items;
        if (bs.wpos < 80)
            return 0;
        if (IsSet(Peek(bs, 40, 1)))
        {
            items = (uint)Peek(bs, 73, 7);
            if (bs.wpos < 80 + 16 * items + 32)
                return 0;
            pos = Peek(bs, 80 + 16 * items, 32);
        }
        bs.abspos = pos;
        bs.seeded = 1;
        return 1;
    }

    private readonly CursorState _cursor = new();
    private readonly BsPacket _packet = new();

    private void Drain(Bitstream bs)
    {
        BsPacket p = _packet;
        int r;
        if (!IsSet(bs.seeded) && !IsSet(SeedChecksum(bs)))
            return;
        while ((r = ParsePacket(bs, p)) != 0)
        {
            if (r < 0)
            {
                bs.errors++;
                ResyncFrom(bs, bs.rpos + 1);
                return;
            }
            bs.packets++;
            if (p.type == MQA_BS_DATASYNC) bs.dataSyncPackets++;
            OnPacket(bs.user, p);
        }
    }

    private int BitstreamFeed(Bitstream bs, Window<int> l, Window<int> r, uint n)
    {
        uint i;
        for (i = 0; i < n; i++, bs.frames++)
        {
            uint x = (uint)(l[i] ^ r[i]);
            if (bs.xbit < 0 || IsSet(bs.lost))
            {
                int b;
                int lo = (bs.xbit < 0) ? MQA_BS_MIN_BIT : bs.xbit;
                int hi = (bs.xbit < 0) ? MQA_BS_MAX_BIT : bs.xbit;
                for (b = lo; b <= hi; b++)
                {
                    bs.sync[b - MQA_BS_MIN_BIT] = (bs.sync[b - MQA_BS_MIN_BIT] >> 1) | (((ulong)((x >> (int)(b + bs.word_shift)) & 1)) << (int)(MQA_BS_MAGIC_BITS - 1));
                    if (bs.sync[b - MQA_BS_MIN_BIT] == MQA_BS_MAGIC)
                    {
                        uint k;
                        BitstreamOnSync(bs, b);
                        for (k = 0; k < MQA_BS_MAGIC_BITS; k++)
                            PutBit(bs, ((uint)(MQA_BS_MAGIC >> (int)k)) & 1);

                        break;
                    }
                }

                continue;
            }
            PutBit(bs, (x >> (int)(bs.xbit + bs.word_shift)) & 1);
            if (bs.wpos - bs.rpos >= 32 * 1024 || (bs.wpos & 1023) == 0)
                Drain(bs);
        }

        if (bs.xbit >= 0 && !IsSet(bs.lost))
            Drain(bs);
        return bs.xbit >= 0 ? 1 : 0;
    }
}
