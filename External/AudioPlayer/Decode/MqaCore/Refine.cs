// Adapted from audioburro/mqa (MIT), see LICENSE.txt.
namespace MqaVerification.Core;

internal sealed partial class Unfold
{
    // Refine the carrier before reconstruction. These taps are separate from the two synthesis kernels.
    internal sealed class RefineChannel
    {
        internal int phase;
        internal uint hist_pos;
        internal Window<int> coef;
        internal uint taps;
        internal int acc;
        internal int last;
        internal Window<int> history = new int[MQA_REFINE_HISTORY];
    }

    internal sealed class Refine
    {
        internal int pending;
        internal int shift;
        internal int param;
        internal int gain;
        internal int step;
        internal int recip;
        internal uint k;
        internal int bias;
        internal int bias_shifted;
        internal int threshold;
        internal uint value;
        internal ByteRing ring = null!;
        internal uint counter;
        internal Window<uint> lcg = new uint[2];
        internal uint salt;
        internal int seek;
        internal int step_request;
        internal uint radix_a;
        internal uint recip_a;
        internal uint radix_b;
        internal uint recip_b;
        internal Window<RefineChannel> ch = Objects<RefineChannel>(2);
    }

    internal sealed class RefineCoefSet
    {
        internal uint taps;
        internal int shift;
        internal Window<int> coef = new int[MQA_REFINE_TAPS];
    }

    private static readonly Window<RefineCoefSet> mqa_refine_coef_sets = new RefineCoefSet[]
    {
        new RefineCoefSet { taps = 9, shift = 3, coef = new int[] { 2887, 956, -296, -202, -1247, -1975, -826, 129, 118, 369, 667, 405, 117, 62, -42, -140, -114, -76, -59, -24 } },
        new RefineCoefSet { taps = 9, shift = 3, coef = new int[] { 3190, 1617, -177, -230, -645, -1940, -1856, -474, 191, 139, 425, 735, 503, 148, 42, -18, -135, -166, -95, -27 } },
        new RefineCoefSet { taps = 3, shift = 4, coef = new int[] { 5282, 6571, 3875, -439, -2659, -2134, -822, -134, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0 } },
        new RefineCoefSet { taps = 3, shift = 4, coef = new int[] { 5144, 7493, 7151, 4495, 1625, 99, -180, -59, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0 } },
    };

    private int Hi32(long p)
    {
        return (int)(p >> 32);
    }

    private uint Uhi32(ulong p)
    {
        return (uint)(p >> 32);
    }

    private int RefineGainFromLevel(int x)
    {
        uint f = ((uint)x) << 16;
        uint third = (uint)(((ulong)0x55555555u * f) >> 32);
        uint sq = (uint)(((ulong)third * f) >> 32);
        int v = (int)(third + 0x80000000u - (sq >> 2));
        return v >> (int)(x >> 16);
    }

    private void RefineSetup(Refine r, int gain, int param, uint set_index, uint salt)
    {
        RefineCoefSet set = mqa_refine_coef_sets[set_index & 3];
        uint c;
        r.gain = gain;
        r.param = param;
        r.salt = salt;
        r.pending = 0;
        r.shift = set.shift;
        r.step = 0;
        for (c = 0; c < 2; c++)
        {
            RefineChannel ch = r.ch[c];
            ch.coef = set.coef;
            ch.taps = set.taps;
            ch.acc = 0;
            ch.last = 0;
            ch.phase = 0;
            Clear(ch.history, ch.history.Length);
            ch.hist_pos = 32;
        }
    }

    private void RefineSetStep(Refine r, int step)
    {
        ulong num;
        uint q;
        int t;
        r.step = step;
        if (step < 0)
        {
            r.k = 31;
            num = ((ulong)0x80000000u) << 32;
        }
        else
        {
            uint k = 0;
            while (IsSet(((uint)step) >> (int)(k + 1)))
                k++;

            r.k = k;
            num = ((ulong)1) << (int)(32 + k);
        }
        q = (uint)(num / (ulong)(uint)(step * 2));
        t = -Hi32((long)-r.gain * (long)(r.param << 11));
        r.bias = (t << 1) >> 1;
        r.bias_shifted = r.bias << (int)r.shift;
        r.recip = (int)-q;
        r.radix_a = (uint)(Hi32((long)r.recip * (long)~(t << 2)) >> (int)r.k);
        r.threshold = (t << 1) - step * (int)r.radix_a;
        r.recip_a = (IsSet(r.radix_a) ? 0x7fffffffu / r.radix_a : 0) + 1;
        r.radix_b = r.radix_a + 1;
        r.recip_b = (IsSet(r.radix_b) ? 0x7fffffffu / r.radix_b : 0) + 1;
    }

    private byte RingByte(ByteRing ring)
    {
        byte b = ring.data[ring.cursor];
        ring.cursor = (ring.cursor + 1 >= ring.size) ? 0 : ring.cursor + 1;
        return b;
    }

    private uint Normalize(Refine r, uint value, uint radix)
    {
        uint i;
        for (i = 0; i < 4 && radix << 4 > value; i++)
            value = (value << 8) + RingByte(r.ring);

        return value;
    }

    private uint Decode(Refine r, uint radix, uint recip)
    {
        uint value = Normalize(r, r.value, radix);
        uint q = Uhi32((ulong)(value << 1) * recip);
        r.value = q;
        return value - radix * q;
    }

    private void RefinePredictorPush(RefineChannel c, int delta)
    {
        Window<int> coef = c.coef;
        Window<int> d;
        int acc;
        int next;
        uint j;
        c.phase = !IsSet(c.phase) ? 1 : 0;
        if (IsSet(c.phase))
        {
            c.acc = coef[0] * delta + c.last;
            c.last = delta;
            return;
        }
        c.hist_pos -= 2;
        c.history[c.hist_pos] = delta;
        c.history[c.hist_pos + 1] = c.last;
        d = c.history + c.hist_pos;
        acc = 0;
        next = 0;
        for (j = 0; j < 2 * c.taps + 2; j++)
        {
            acc += coef[j] * d[j];
            if (j < 2 * c.taps + 1)
                next += coef[j + 1] * d[j];
        }

        c.acc = acc;
        c.last = next;
    }

    private void RefineSamples(Refine r, RefineChannel c, Window<int> s, Window<int> dither, uint count, uint coarse)
    {
        uint i;
        for (i = 0; i < count; i++)
        {
            int x = s[i];
            int d = dither[2 * i];
            int pred;
            int err;
            int y;
            uint radix;
            uint recip;
            uint sym;
            if (i < coarse)
            {
                uint value = Normalize(r, r.value, 1u << (int)r.shift);
                uint rem;
                r.value = value >> (int)r.shift;
                rem = value - (r.value << (int)r.shift);
                err = Hi32((long)~((r.bias_shifted + x - d) << 1) * r.recip) >> (int)r.k;
                pred = err * r.step + d;
                radix = r.radix_b;
                recip = r.recip_b;
                sym = r.radix_b * rem;
            }
            else
            {
                int t = x + r.bias - (c.acc >> 11);
                int resid;
                err = Hi32((long)~((t - d) << 1) * r.recip) >> (int)r.k;
                pred = r.step * err + d;
                resid = t - pred;
                if (r.threshold <= resid)
                {
                    radix = r.radix_a;
                    recip = r.recip_a;
                }
                else
                {
                    radix = r.radix_b;
                    recip = r.recip_b;
                }
                sym = 0;
            }
            sym += Decode(r, radix, recip);
            y = pred - r.step * (int)sym;
            s[i] = y;
            RefinePredictorPush(c, y - x);
        }

        Copy(c.history + 0, c.history + 32, 18);
        c.hist_pos = 32;
        c.phase = 0;
    }

    private void RefineGroup(Refine r, Window<int> a, Window<int> b, uint count)
    {
        var dither = _refineDither;
        uint i;
        uint coarse = 0;
        uint block_start;
        for (i = 0; i < count; i++)
        {
            a[i] = Hi32((long)(a[i] << 4) * r.gain);
            b[i] = Hi32((long)(b[i] << 4) * r.gain);
        }

        block_start = (r.counter & 0xfff) == 0 ? 1u : 0u;
        r.counter += count;
        if (IsSet(r.pending) && IsSet(block_start))
        {
            r.pending = 0;
            if (r.seek >= 0)
                r.ring.cursor = (uint)r.seek;
            if (r.step_request != r.step)
                RefineSetStep(r, r.step_request);
        }
        if (r.step == 0)
            return;
        if (IsSet(block_start))
        {
            uint block = r.counter >> 12;
            uint seed = (block + r.salt) * (block + r.salt);
            r.lcg[0] = NrLcgStep(seed);
            r.lcg[1] = NrLcgStep(r.lcg[0]);
            r.value = 0;
            coarse = IsSet(block) ? (r.ch[0].taps + 1) * 2 : 0;
        }
        if (r.salt == 0)
        {
            Clear(dither, dither.Length);
        }
        else
        {
            for (i = 0; i < count; i++)
            {
                dither[2 * i] = (int)Uhi32((ulong)r.lcg[0] * (uint)r.step);
                dither[2 * i + 1] = (int)Uhi32((ulong)r.lcg[1] * (uint)r.step);
                r.lcg[0] = LcgStep(r.lcg[0]);
                r.lcg[1] = LcgStep(r.lcg[1]);
            }
        }
        RefineSamples(r, r.ch[0], a, dither, count, coarse);
        RefineSamples(r, r.ch[1], b, dither + 1, count, coarse);
    }

    private readonly Window<int> _refineDither = new int[2 * 64];
}
