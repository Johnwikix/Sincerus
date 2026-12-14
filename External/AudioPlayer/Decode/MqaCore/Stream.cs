// Adapted from audioburro/mqa (MIT), see LICENSE.txt.
namespace MqaVerification.Core;

internal sealed partial class Unfold
{
    // The residual message parser is independent of the outer control bitstream.
    internal sealed class StreamRecord
    {
        internal uint id;
        internal Window<byte> a = new byte[MQA_STREAM_RECORD_A];
        internal uint a_len;
        internal Window<byte> b = new byte[MQA_STREAM_RECORD_B];
        internal uint b_len;
    }

    internal sealed class StreamSync
    {
        internal uint pos;
        internal uint id;
        internal uint kind;
        internal int flag;
        internal uint word;
    }

    internal sealed class StreamParser
    {
        internal Window<byte> fifo = new byte[MQA_STREAM_FIFO];
        internal uint avail;
        internal uint consumed;
        internal int type;
        internal uint remaining;
        internal uint rec_len_a;
        internal uint nibble;
        internal uint check;
        internal uint items;
        internal int started;
        internal int rings_enabled;
        internal int check_pending;
        internal uint check_expect;
        internal uint stream_id;
        internal ByteRing ring_sym = null!;
        internal ByteRing ring_aux = null!;
        internal Decoder user = null!;
    }

    private static readonly Window<byte> header_extra = new byte[] { 0, 1, 1, 1, 5 };

    private Window<byte> crc2 = new byte[256];

    private int crc2_ready;

    private void Crc2Init()
    {
        uint i;
        uint bit;
        for (i = 0; i < 256; i++)
        {
            uint r = i;
            for (bit = 0; bit < 8; bit++)
                r = IsSet(r & 1) ? (r >> 1) ^ 0x03 : r >> 1;

            crc2[i] = (byte)r;
        }

        crc2_ready = 1;
    }

    private uint StreamCheckUpdate(uint reg, byte octet)
    {
        if (!IsSet(crc2_ready))
            Crc2Init();
        return ((((uint)octet) << 24) | (reg >> 8)) ^ crc2[reg & 0xff];
    }

    private void StreamInit(StreamParser p, ByteRing ring_sym, ByteRing ring_aux)
    {
        p.type = -1;
        p.ring_sym = ring_sym;
        p.ring_aux = ring_aux;
        Crc2Init();
    }

    private uint MinStream(uint a, uint b)
    {
        return (a < b) ? a : b;
    }

    private void Consume(StreamParser p, uint n)
    {
        p.avail -= n;
        p.consumed += n;
        if (IsSet(p.avail))
            Copy(p.fifo + n, p.fifo, p.avail);
    }

    private void RingPut(ByteRing r, byte b)
    {
        r.data[r.wpos] = b;
        r.wpos = (r.wpos + 1 >= r.size) ? 0 : r.wpos + 1;
    }

    private uint Read24(Window<byte> b)
    {
        return ((uint)b[0]) | (((uint)b[1]) << 8) | (((uint)b[2]) << 16);
    }

    private int ParseHeader(StreamParser p, uint pos, int sync_enabled)
    {
        byte b0 = p.fifo[0];
        uint type = (uint)b0 & 0xf;
        uint extra;
        uint hlen;
        uint i;
        p.nibble = (uint)b0 >> 4;
        p.type = (int)type;
        if (p.consumed == 0)
        {
            if (type != 4)
            {
                p.started = 0;
                return 0;
            }
            extra = 5;
        }
        else if (type > 4)
        {
            extra = 1;
        }
        else
        {
            extra = header_extra[type];
            if (type == 3 && p.avail > 1)
            {
                byte b1 = p.fifo[1];
                extra = IsSet(b1 & 1) ? 7u : 5u;
                if (!IsSet(b1 & 2))
                    extra = IsSet(b1 & 1) ? 3u : 1u;
            }
        }
        hlen = extra + 1;
        if (hlen > p.avail)
        {
            p.type = -1;
            return 0;
        }
        p.remaining = 0;
        if (type == 3)
        {
            byte b1 = p.fifo[1];
            uint kind = ((uint)b1 >> 2) & 0xf;
            if (IsSet(sync_enabled) && (kind == 2 || kind == 5))
            {
                StreamSync s = new();
                uint w0 = 2;
                uint w1 = 3;
                uint w2 = 4;
                uint w3 = 5;
                if (IsSet(b1 & 1))
                {
                    uint id = (Read24(p.fifo + 1) | b1) & (~0x3fu);
                    if (IsSet(p.rings_enabled))
                    {
                        uint cur = p.stream_id;
                        if (IsSet(((cur & 0xffff) ^ id) & 0xfc0) || IsSet((cur ^ id) & 0x3f000) || IsSet((((cur >> 16) & 0xff) ^ (id >> 16)) & 0xfc))
                        {
                            OnSyncMismatch(p.user);
                            return 0;
                        }
                    }
                    p.stream_id = id;
                    p.rings_enabled = 1;
                    w0 = 4;
                    w1 = 5;
                    w2 = 6;
                    w3 = 7;
                }

                s.pos = pos;
                s.id = p.stream_id;
                s.kind = kind;

                s.flag = (b1 >> 1) & 1;
                if (IsSet(s.flag))
                    s.word = ((uint)p.fifo[w0]) | (((uint)p.fifo[w1]) << 8) | (((uint)p.fifo[w2]) << 16) | (((uint)p.fifo[w3]) << 24);
                OnSync(p.user, s);
            }
        }
        else if (type == 4)
        {
            p.stream_id = Read24(p.fifo + 1);
            p.rec_len_a = p.fifo[4];
            p.remaining = (uint)p.fifo[4] + p.fifo[5];
            if (p.consumed != 0 || p.avail < p.remaining + 6)
            {
                p.started = 0;
                return 0;
            }
            p.rings_enabled = 1;
        }
        else if (type != 0)
        {
            p.remaining = p.fifo[1];
        }
        p.check = p.consumed;
        p.check_expect = 0;
        p.check_pending = 0;
        for (i = 1; i <= extra; i++)
            p.check = StreamCheckUpdate(p.check, p.fifo[i]);

        Consume(p, hlen);
        return 1;
    }

    private void HandleRecord(StreamParser p, uint n)
    {
        StreamRecord rec = new();
        uint la = MinStream(p.rec_len_a, MQA_STREAM_RECORD_A);
        uint lb = n - p.rec_len_a;
        uint copy;
        if (lb > 31)
            lb = MQA_STREAM_RECORD_B;

        rec.id = p.stream_id;
        rec.a_len = la;
        rec.b_len = lb;
        Copy(p.fifo, rec.a, la);
        copy = (p.rec_len_a < MQA_STREAM_FIFO) ? MinStream(lb, MQA_STREAM_FIFO - p.rec_len_a) : 0;
        Copy(p.fifo + p.rec_len_a, rec.b, copy);
        OnRecord(p.user, rec);
    }

    private void HandlePayload(StreamParser p, uint n)
    {
        ByteRing ring = (p.type == 2) ? p.ring_aux : p.ring_sym;
        uint i;
        if (!IsSet(p.rings_enabled))
            return;
        if (n > 0xfd)
            n = 0xfe;
        for (i = 0; i < n; i++)
            RingPut(ring, p.fifo[i]);
    }

    private int EndMessage(StreamParser p)
    {
        uint c = p.check;
        p.items++;
        p.type = -1;
        if (IsSet(p.check_pending))
        {
            uint expect = p.check_expect;
            p.check_expect = 0;
            p.check_pending = 0;
            c = crc2[c & 0xff] ^ (c >> 8);
            c = crc2[c & 0xff] ^ (c >> 8);
            c = crc2[c & 0xff] ^ (c >> 8);
            c = expect ^ crc2[c & 0xff];
            p.check = c;
        }
        if ((c & 0xf) == p.nibble)
            return 1;
        p.consumed = 0xffffffffu;
        p.started = 0;
        if (IsSet(p.rings_enabled))
        {
            p.rings_enabled = 0;
            OnCheckFail(p.user);
        }
        return 0;
    }

    private void StreamParse(StreamParser p, uint pos, int sync_enabled)
    {
        for (int steps = 0; ; steps++)
        {
            if (steps > 2 * MQA_STREAM_FIFO + 2) throw new InvalidDataException("Message parser stalled");
            int fresh = 0;
            uint n;
            uint i;
            if (p.avail == 0)
                return;
            if (p.type < 0)
            {
                if (!IsSet(ParseHeader(p, pos, sync_enabled)))
                    return;
                fresh = 1;
            }
            if (p.remaining == 0 && !IsSet(fresh))
            {
                if (!IsSet(EndMessage(p)))
                    return;
                continue;
            }
            if (p.avail == 0)
            {
                if (IsSet(p.remaining))
                    return;
                if (!IsSet(EndMessage(p)))
                    return;
                continue;
            }
            n = MinStream(p.avail, p.remaining);
            if (p.type == 4)
                HandleRecord(p, n);
            else if (p.type == 5 || p.type == 2)
                HandlePayload(p, n);
            for (i = 0; i < n; i++)
                p.check = StreamCheckUpdate(p.check, p.fifo[i]);

            Consume(p, n);
            p.remaining -= n;
            if (IsSet(p.remaining))
                return;
            if (!IsSet(EndMessage(p)))
                return;
        }
    }
}
