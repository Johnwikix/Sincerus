// Adapted from audioburro/mqa (MIT), see LICENSE.txt.
namespace MqaVerification.Core;

internal sealed partial class Unfold
{
    internal sealed class ByteRing
    {
        internal Window<byte> data;
        internal uint size;
        internal uint cursor;
        internal uint wpos;
    }

    internal sealed class RangeDecoder
    {
        internal uint range;
        internal uint value;
        internal uint basis;
        internal ByteRing src = null!;
    }

    internal sealed class EntropyRecord
    {
        internal int basis;
        internal uint threshold;
        internal uint recip;
        internal short width;
        internal short weight;
    }

    internal sealed class EntropyDecoder
    {
        internal RangeDecoder coder = null!;
        internal RangeDecoder residual = null!;
        internal uint rng;
        internal int level;
        internal int level_min;
        internal int level_max;
        internal int level_rate;
        internal int variance;
        internal GainParams gain = new();
        internal uint scale2;
        internal Window<int> taps = new int[MQA_ENTROPY_TAPS];
        internal Window<int> pred_a = new int[MQA_ENTROPY_TAPS];
        internal Window<int> pred_b = new int[MQA_ENTROPY_TAPS];
        internal Window<short> history = new short[MQA_ENTROPY_HISTORY];
        internal uint head;
        internal Window<short> coef = new short[MQA_ENTROPY_TAPS];
        internal Window<ushort> decay = new ushort[MQA_ENTROPY_TAPS];
        internal uint zero_divides;
    }

    private readonly Magnitude _magnitude = new();

    internal sealed class Magnitude
    {
        internal int a;
        internal int b;
        internal int t;
        internal int m;
    }

    private static readonly Window<EntropyRecord> mqa_entropy_records = new EntropyRecord[]
    {
        new EntropyRecord { basis = -1073741824, threshold = 0x00000000u, recip = 0x00000000u, width = 0, weight = 9251 },
        new EntropyRecord { basis = -524288, threshold = 0x00040000u, recip = 0x80000000u, width = 2, weight = 7173 },
        new EntropyRecord { basis = -393216, threshold = 0x00080000u, recip = 0x1c71c71du, width = 9, weight = 4424 },
        new EntropyRecord { basis = -327680, threshold = 0x00110000u, recip = 0x035e50d8u, width = 76, weight = 3408 },
        new EntropyRecord { basis = -262144, threshold = 0x005d0000u, recip = 0x00ec9792u, width = 277, weight = 2945 },
        new EntropyRecord { basis = -229376, threshold = 0x00e78000u, recip = 0x005ff402u, width = 683, weight = 2731 },
        new EntropyRecord { basis = -196608, threshold = 0x023d0000u, recip = 0x00295252u, width = 1586, weight = 2520 },
        new EntropyRecord { basis = -163840, threshold = 0x05560000u, recip = 0x00135509u, width = 3390, weight = 2323 },
        new EntropyRecord { basis = -131072, threshold = 0x0bf50000u, recip = 0x000bd08fu, width = 5547, weight = 2192 },
        new EntropyRecord { basis = -114688, threshold = 0x115fc000u, recip = 0x0008c8a8u, width = 7461, weight = 2141 },
        new EntropyRecord { basis = -98304, threshold = 0x18a90000u, recip = 0x0006c2dcu, width = 9693, weight = 2080 },
        new EntropyRecord { basis = -81920, threshold = 0x22204000u, recip = 0x000568b8u, width = 12116, weight = 2027 },
        new EntropyRecord { basis = -65536, threshold = 0x2df54000u, recip = 0x00048164u, width = 14546, weight = 1987 },
        new EntropyRecord { basis = -49152, threshold = 0x3c29c000u, recip = 0x00037134u, width = 19039, weight = 1954 },
        new EntropyRecord { basis = -32768, threshold = 0x4ec18000u, recip = 0x0002d8d0u, width = 23020, weight = 1925 },
        new EntropyRecord { basis = -16384, threshold = 0x653c8000u, recip = 0x000263ffu, width = 27414, weight = 1917 },
        new EntropyRecord { basis = 0, threshold = 0x80020000u, recip = 0x000263ffu, width = 27414, weight = 1917 },
        new EntropyRecord { basis = 16384, threshold = 0x9ac78000u, recip = 0x0002d8d0u, width = 23020, weight = 1925 },
        new EntropyRecord { basis = 32768, threshold = 0xb1428000u, recip = 0x00037134u, width = 19039, weight = 1954 },
        new EntropyRecord { basis = 49152, threshold = 0xc3da4000u, recip = 0x00048164u, width = 14546, weight = 1987 },
        new EntropyRecord { basis = 65536, threshold = 0xd20ec000u, recip = 0x000568b8u, width = 12116, weight = 2027 },
        new EntropyRecord { basis = 81920, threshold = 0xdde3c000u, recip = 0x0006c2dcu, width = 9693, weight = 2080 },
        new EntropyRecord { basis = 98304, threshold = 0xe75b0000u, recip = 0x0008c8a8u, width = 7461, weight = 2141 },
        new EntropyRecord { basis = 114688, threshold = 0xeea44000u, recip = 0x000bd08fu, width = 5547, weight = 2192 },
        new EntropyRecord { basis = 131072, threshold = 0xf40f0000u, recip = 0x00135509u, width = 3390, weight = 2323 },
        new EntropyRecord { basis = 163840, threshold = 0xfaae0000u, recip = 0x00295252u, width = 1586, weight = 2520 },
        new EntropyRecord { basis = 196608, threshold = 0xfdc70000u, recip = 0x005ff402u, width = 683, weight = 2731 },
        new EntropyRecord { basis = 229376, threshold = 0xff1c8000u, recip = 0x00ec9792u, width = 277, weight = 2945 },
        new EntropyRecord { basis = 262144, threshold = 0xffa70000u, recip = 0x035e50d8u, width = 76, weight = 3408 },
        new EntropyRecord { basis = 327680, threshold = 0xfff30000u, recip = 0x1c71c71du, width = 9, weight = 4424 },
        new EntropyRecord { basis = 393216, threshold = 0xfffc0000u, recip = 0x80000000u, width = 2, weight = 7173 },
        new EntropyRecord { basis = 524288, threshold = 0x00000000u, recip = 0x00000000u, width = 0, weight = 9251 },
    };

    private static readonly Window<byte> bin_by_nibble = new byte[] { 8, 10, 12, 13, 14, 14, 15, 15, 16, 17, 17, 18, 19, 21, 23, 30 };

    private static readonly Window<byte> class_by_magnitude = new byte[] { 0, 1, 2, 3, 4, 5, 6, 7, 8, 8, 9, 9, 10, 10, 11, 11, 12, 12, 12, 12, 13, 13, 13, 13, 14, 14, 14, 14, 14, 14, 14, 14 };

    private int Add32(int a, int b)
    {
        return (int)((uint)a + (uint)b);
    }

    private int Sub32(int a, int b)
    {
        return (int)((uint)a - (uint)b);
    }

    private int Mul32(int a, int b)
    {
        return (int)((uint)a * (uint)b);
    }

    private ulong Prod64(int a, int b)
    {
        return (ulong)((long)a * b);
    }

    private uint Udiv(uint n, uint d, ref uint zero_divides)
    {
        if (d == 0)
        {
            zero_divides++;
            return 0;
        }
        return n / d;
    }

    private int Clamp32(int x, int lo, int hi)
    {
        return (x < lo) ? lo : (x > hi) ? hi : x;
    }

    private byte RingNext(ByteRing r)
    {
        byte b = r.data[r.cursor];
        r.cursor = (r.cursor + 1 >= r.size) ? 0 : r.cursor + 1;
        return b;
    }

    private void RangeRefill(RangeDecoder rc)
    {
        uint basis = IsSet(rc.basis) ? rc.basis : 256u;
        rc.value = rc.value * basis + RingNext(rc.src);
        rc.range = rc.range * basis;
    }

    private void RangeNormalize(RangeDecoder rc)
    {
        if (rc.range == 0)
            return;
        for (int i = 0; rc.range <= 0xffffffu; i++)
        {
            if (i >= 32) throw new InvalidDataException("Invalid arithmetic coder range");
            RangeRefill(rc);
        }
    }

    private int MagnitudeBin(int x)
    {
        int s = x >> 31;
        int c = (x >> 14) ^ s;
        c = (c <= 31) ? class_by_magnitude[c] : 15;
        return (int)(c ^ s);
    }

    private uint EntropyBinPosition(EntropyRecord rec, int x)
    {
        return rec.threshold + (uint)Sub32(x, rec.basis) * (uint)(int)rec.width;
    }

    private void DecodeSmall(EntropyDecoder d, RangeDecoder rc, uint dither, Magnitude mg)
    {
        int res;
        int q;
        rc.range = (((rc.range - 32u) >> 19) + 1u) << 5;
        rc.value = (rc.value & 0x7ffffu) + ((rc.value >> 19) << 5);
        RangeNormalize(rc);
        res = (int)(rc.value & 0xffu) - 0x80;
        rc.range >>= 8;
        rc.value >>= 8;
        if (res == 0)
        {
            RangeRefill(rc);
            RangeNormalize(rc);
            res = (short)rc.value;
            rc.range >>= 16;
            rc.value >>= 16;
        }
        q = Add32((int)dither, Mul32(res, 256));
        mg.a = Mul32(d.level, q);
        mg.b = Add32(mg.a, Mul32(d.level, 256));
        mg.t = Add32(mg.b, mg.a);
        mg.m = Sub32(mg.t ^ (mg.t >> 31), mg.t >> 31) >> 7;
    }

    private void DecodeLarge(EntropyDecoder d, RangeDecoder rc, uint code, uint dither, Magnitude mg)
    {
        EntropyRecord rec;
        EntropyRecord ra;
        EntropyRecord rb;
        uint off;
        uint q;
        uint lo_a;
        uint lo_b;
        uint lo;
        uint hi;
        uint span;
        int v;
        int s;
        int qv;
        int bin = bin_by_nibble[code >> 28];
        rec = mqa_entropy_records[bin];
        while (code < rec.threshold)
            rec = mqa_entropy_records[--bin];

        off = code - rec.threshold;
        q = (uint)(((ulong)off * rec.recip) >> 32);
        if (off < (uint)rec.width * q)
            q--;
        v = Add32((int)q, rec.basis);
        s = v >> 31;
        qv = ((int)Udiv((uint)(v ^ s), (uint)d.level, ref d.zero_divides)) ^ s;
        qv = Add32(Sub32(qv, (int)dither) & (~0xff), (int)dither);
        mg.a = Mul32(d.level, qv);
        mg.b = Add32(mg.a, Mul32(d.level, 256));
        mg.t = Add32(mg.b, mg.a);
        ra = mqa_entropy_records[MagnitudeBin(mg.a) + 16];
        rb = mqa_entropy_records[MagnitudeBin(mg.b) + 16];
        mg.m = (int)ra.weight + rb.weight;
        lo_a = EntropyBinPosition(ra, mg.a);
        lo_b = EntropyBinPosition(rb, mg.b);
        lo = lo_a >> 13;
        hi = lo_b >> 13;
        span = hi - lo;
        rc.value = (rc.value >> 19) * span + ((rc.value & 0x7ffffu) - lo);
        rc.range = (((rc.range - hi) >> 19) + 1u) * span;
    }

    private void AdaptTaps(EntropyDecoder d, uint dither)
    {
        var h = _tapHistory;
        var e = _tapError;
        var c = _tapCoeffs;
        int k;
        int j;
        for (k = 0; k < MQA_ENTROPY_HISTORY; k++)
            h[k] = d.history[(d.head + k) % MQA_ENTROPY_HISTORY];

        for (j = 4; j < 8; j++)
        {
            int p = 0;
            for (k = 0; k < 4; k++)
                p = Add32(p, Mul32(d.coef[k], h[j - 3 + k]));

            e[j - 4] = Add32(h[j - 4], p >> 12);
        }

        for (k = 0; k < 4; k++)
        {
            int g = 0;
            for (j = 4; j < 8; j++)
                g = Add32(g, Mul32(h[j - 3 + k], e[j - 4]));

            g = Add32(g, (int)(dither << 4));
            c[k] = Sub32(d.coef[k], g >> 12);
            d.coef[k] = (short)c[k];
            d.taps[k] = Mul32((int)d.decay[k], c[k]);
        }
    }

    private int DecodeSymbol(EntropyDecoder d, int with_residual, ref uint dither_out, uint pos)
    {
        GainParams gp = d.gain;
        RangeDecoder rc = d.coder;
        Magnitude mg = _magnitude;
        uint s1;
        uint s2;
        uint dither;
        uint dscaled;
        uint code;
        int v;
        int sa;
        int sb;
        int pred;
        int p1;
        int p2;
        int output;
        int resid;
        int pv;
        ulong acc_a;
        ulong acc_b;
        short hist_in;
        int k;
        s1 = NrLcgStep(d.rng);
        s2 = NrLcgStep(s1);
        d.rng = s2;
        dither = s2 >> 24;
        dscaled = (uint)(((ulong)s1 * gp.scale) >> 32);
        dither_out = dither;
        RangeNormalize(rc);
        code = (rc.value << 13) | 0x1fffu;
        if ((rc.value & 0x7ffffu) < 32)
            DecodeSmall(d, rc, dither, mg);
        else
            DecodeLarge(d, rc, code, dither, mg);
        v = d.variance;
        sa = (int)(uint)(Prod64(mg.a, v) >> 16);
        sb = (int)(uint)(Prod64(mg.b, v) >> 16);
        d.variance = (int)(uint)(Prod64(mg.m, v) >> 12);
        hist_in = (short)Clamp32(mg.t >> 9, -512, 512);
        d.head = (d.head + MQA_ENTROPY_HISTORY - 1) % MQA_ENTROPY_HISTORY;
        d.history[d.head] = hist_in;
        pred = Add32(sa, sb) >> 1;
        d.level = Clamp32((int)Udiv((uint)Mul32(d.level_rate, d.level), (uint)mg.m, ref d.zero_divides), d.level_min, d.level_max);
        acc_a = acc_b = 0;
        for (k = 0; k < MQA_ENTROPY_TAPS; k++)
        {
            int tap = d.taps[(k + pos) % MQA_ENTROPY_TAPS];
            acc_a += Prod64(tap, d.pred_a[k]);
            acc_b += Prod64(tap, d.pred_b[k]);
        }

        p1 = Sub32(pred, Mul32((int)(uint)(acc_a >> 32), 16));
        p2 = Sub32(p1, Mul32((int)(uint)(acc_b >> 32), 16));
        d.pred_a[MQA_ENTROPY_TAPS - 1 - pos] = p1;
        d.pred_b[MQA_ENTROPY_TAPS - 1 - pos] = p2;
        if (!IsSet(with_residual))
            return p2;
        {
            int hi_in = Add32(2 * Sub32(sb, (int)dscaled), 1);
            int lo_in = Sub32(2 * Sub32(sa, (int)dscaled), 1);
            int hi_g = Mulhi32(hi_in, gp.gain) >> (int)gp.shift;
            int lo_g = Mulhi32(lo_in, gp.gain) >> (int)gp.shift;
            int n = Sub32(hi_g, lo_g);
            resid = hi_g;
            if (n > 1)
            {
                RangeDecoder rr = d.residual;
                uint recip = 0xffffffffu / (uint)n;
                uint quot;
                uint rem;
                uint top;
                RangeNormalize(rr);
                quot = (uint)(((ulong)rr.value * recip) >> 32);
                rem = rr.value - quot * (uint)n;
                top = (uint)(((ulong)recip * (rr.range - 1u)) >> 32);
                if (rem >= (uint)n)
                    rem -= (uint)n;
                rr.range = top + 1u;
                rr.value = quot;
                resid = Sub32(resid, (int)rem);
            }
        }
        pv = Sub32(p2, pred);
        if (d.scale2 == gp.scale)
            pv = GainStep(gp, GainInput(gp, pv));
        output = Add32(Add32(Mul32((int)gp.scale, resid), (int)dscaled), pv);
        return output;
    }

    private void EntropyDecode(EntropyDecoder d, Window<int> output, uint count, int with_residual)
    {
        uint done = 0;
        uint dither = 0;
        with_residual = IsSet(d.gain.scale) ? with_residual & 1 : 0;
        while (done < count)
        {
            uint end = (done + MQA_ENTROPY_BLOCK < count) ? done + MQA_ENTROPY_BLOCK : count;
            uint pos;
            for (pos = 0; done < end; done++, pos++)
                output[done] = DecodeSymbol(d, with_residual, ref dither, pos);

            AdaptTaps(d, dither);
            if (d.variance < (int)(d.scale2 << 1))
                d.variance = (int)(d.scale2 << 1);
        }
    }

    private readonly Window<int> _tapHistory = new int[MQA_ENTROPY_HISTORY];
    private readonly Window<int> _tapError = new int[4];
    private readonly Window<int> _tapCoeffs = new int[4];
}
