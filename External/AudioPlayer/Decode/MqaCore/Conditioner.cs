// Adapted from audioburro/mqa (MIT), see LICENSE.txt.
namespace MqaVerification.Core;

internal sealed partial class Unfold
{
    internal sealed class Bitring
    {
        internal Window<uint> word = new uint[MQA_BITRING_BITS / 32];
        internal uint wpos;
        internal uint rpos;
    }

    internal sealed class Conditioner
    {
        internal Window<int> taps;
        internal int six_taps;
        internal uint shift;
        internal int gain2;
        internal int full;
        internal int limit;
        internal int limit_hi;
        internal uint dither_mode;
        internal uint seed2;
        internal int gain;
        internal int lag_out;
        internal int lag_prev;
        internal uint count1;
        internal Window<uint> lcg1 = new uint[2];
        internal Window<int> acc1 = new int[2];
        internal Window<Window<int>> err1 = Rows<int>(MQA_CONDITIONER_TAPS, 2);
        internal uint h1;
        internal uint count2;
        internal Window<uint> lcg2 = new uint[2];
        internal Window<int> acc2 = new int[2];
        internal Window<Window<int>> err2 = Rows<int>(MQA_CONDITIONER_TAPS, 2);
        internal uint h2;
        internal Window<int> prev = new int[2];
        internal Window<int> lag = new int[2];
        internal int steady;
        internal uint marker_pos;
        internal Window<uint> marker = new uint[MQA_CONDITIONER_MARKER_WORDS];
        internal int unsupported;
    }

    internal sealed class CodeData
    {
        internal sbyte len;
        internal short offset;
    }

    private static readonly Window<Window<int>> shaping = new Window<int>[]
    {
        new int[] { 1, 0, 2866, 811, 305, 396, -647, -551 },
        new int[] { 1, 0, 3006, 946, 162, 446, -351, -445 },
        new int[] { 0, 0, 3797, 2667, 668, 0, 0, 0 },
        new int[] { 0, 0, 2867, 1834, 446, 0, 0, 0 },
    };

    private void SeedNoise(Window<uint> s, uint seed, uint block)
    {
        uint x = (block + seed) * (block + seed);
        s[0] = x * 0x19660du + 0x3c6ef35fu;
        s[1] = s[0] * 0x19660du + 0x3c6ef35fu;
    }

    private void BitringReset(Bitring r)
    {
        r.word = new uint[MQA_BITRING_BITS / 32];
        r.wpos = default;
        r.rpos = default;
    }

    private void BitringAppend(Bitring r, uint bit)
    {
        uint mask = 1u << (int)(r.wpos & 31);
        if (IsSet(bit))
            r.word[r.wpos >> 5] |= mask;
        else
            r.word[r.wpos >> 5] &= ~mask;
        r.wpos = (r.wpos + 1) & (MQA_BITRING_BITS - 1);
    }

    private uint BitringPeek(Bitring r)
    {
        uint i = r.rpos >> 5;
        uint s = r.rpos & 31;
        ulong w = ((ulong)r.word[i]) | (((ulong)r.word[(i + 1) & (MQA_BITRING_BITS / 32 - 1)]) << 32);
        return (uint)(w >> (int)s);
    }

    private void BitringSkip(Bitring r, uint n)
    {
        r.rpos = (r.rpos + n) & (MQA_BITRING_BITS - 1);
    }

    private uint TableBits(Window<uint> t, uint p)
    {
        ulong w = ((ulong)t[p >> 5]) | (((ulong)t[(p >> 5) + 1]) << 32);
        return (uint)(w >> (int)(p & 31));
    }

    private int ConditionerGain(uint level)
    {
        uint frac = level << 16;
        uint e = level >> 16;
        uint t = (uint)(((ulong)0x55555555u * frac) >> 32);
        uint u = (uint)(((ulong)t * frac) >> 32);
        return ((int)(t + 0x80000000u - (u >> 2))) >> (int)e;
    }

    private static readonly Window<ushort> conditionerGains = new ushort[] { 32768, 33486, 34219, 34968, 35734, 36516, 37316, 38133, 38968, 39821, 40693, 41584, 42495, 43425, 44376, 45348 };

    private uint ConditionerGainIndex(uint index)
    {
        return conditionerGains[index & 15];
    }

    private uint ConditionerLagStrength(uint v)
    {
        uint x = v << 16;
        uint hi = (uint)(((ulong)0x947bu * x) >> 32);
        hi = 94208 - hi + 340;
        return (uint)(((ulong)hi * x) >> 32);
    }

    private void ConditionerConfigure(Conditioner c, uint rate_code, uint dither_mode, uint shift, int gain2, Window<uint> ctx)
    {
        int row = (int)(rate_code & 7) * 3 + (((int)(sbyte)rate_code) >> 3);
        int strength;
        c.taps = default;
        c.six_taps = default ? 1 : 0;
        c.shift = default;
        c.gain2 = default;
        c.full = default;
        c.limit = default;
        c.limit_hi = default;
        c.dither_mode = default;
        c.seed2 = default;
        c.gain = default;
        c.lag_out = default;
        c.lag_prev = default;
        c.count1 = default;
        c.lcg1 = new uint[2];
        c.acc1 = new int[2];
        c.err1 = Rows<int>(MQA_CONDITIONER_TAPS, 2);
        c.h1 = default;
        c.count2 = default;
        c.lcg2 = new uint[2];
        c.acc2 = new int[2];
        c.err2 = Rows<int>(MQA_CONDITIONER_TAPS, 2);
        c.h2 = default;
        c.prev = new int[2];
        c.lag = new int[2];
        c.steady = default;
        c.marker_pos = default;
        c.marker = new uint[MQA_CONDITIONER_MARKER_WORDS];
        c.unsupported = default;
        if (row >= 3)
            row = 3;
        c.six_taps = (shaping[row][0] != 0) ? 1 : 0;
        c.taps = shaping[row] + 2;
        c.shift = shift & 31;
        c.full = (int)(8388608u >> (int)c.shift);
        c.limit = c.full - 8192;
        c.limit_hi = c.full - 1024;
        c.dither_mode = dither_mode;
        c.gain2 = gain2;
        c.gain = ConditionerGain(ctx[2]);
        strength = (int)(14976u * ctx[3]);
        c.lag_prev = strength;
        c.lag_out = (int)(((uint)-strength) << 2);
        SeedNoise(c.lcg1, 0xe7e1faeeu, 0);
        c.seed2 = (dither_mode == 1) ? 0xf807b7dfu : 0xd5c31f79u;
        SeedNoise(c.lcg2, c.seed2, 0);
        c.steady = 1;
    }

    private void ConditionerSeek(Conditioner c, uint position)
    {
        uint k;
        c.count1 = c.count2 = position;
        c.steady = 0;
        SeedNoise(c.lcg1, 0xe7e1faeeu, position >> 12);
        SeedNoise(c.lcg2, c.seed2, position >> 12);
        for (k = 0; k < 2; k++)
        {
            c.lcg1[k] = LcgJump(c.lcg1[k], position & 0xfff);
            c.lcg2[k] = LcgJump(c.lcg2[k], position & 0xfff);
        }
    }

    private void ConditionerSetMarker(Conditioner c, uint at, Window<uint> words, uint n)
    {
        uint i;
        c.marker_pos = at;
        for (i = 0; i < n && i < MQA_CONDITIONER_MARKER_WORDS; i++)
            c.marker[i] = words[i];
    }

    private void ConditionerShape(Conditioner c, Window<Window<int>> hist, ref uint h, int ea, int eb, Window<int> output)
    {
        Window<int> t = c.taps;
        uint k;
        uint ch;
        h = (h + TAPS - 1) % TAPS;
        hist[h][0] = ea;
        hist[h][1] = eb;
        for (ch = 0; ch < 2; ch++)
        {
            uint acc = 0;
            for (k = 0; k < (IsSet(c.six_taps) ? 6u : 3u); k++)
                acc += (uint)t[k] * (uint)hist[(h + k) % TAPS][ch];

            output[ch] = (int)acc;
        }
    }

    private int DitherRound(int x, uint noise)
    {
        return (int)(((uint)(x + 128 - (int)noise)) & (~255u)) + (int)noise;
    }

    private int Fold(int output, int input, int full, ref int err, int neg_e)
    {
        int o = output & (~0x1ff);
        int i = input & (~0x1ff);
        int sg = (output >> 31) & (~0x1ff);
        int t = (int)(((((uint)i) << 1) - (uint)o) ^ ((uint)sg)) - full;
        int v = output;
        if (t > 0)
        {
            v = output + (t ^ sg);
            err = neg_e;
        }
        return v & (~512);
    }

    private void Requantise(Conditioner c, Window<int> a, Window<int> b, uint n)
    {
        uint done = 0;
        while (done < n)
        {
            uint count = c.count1;
            uint until = (0u - count) & 0xfff;
            uint chunk;
            uint marker_n = 0;
            uint i;
            uint mpos = 0;
            if (until == 0)
            {
                SeedNoise(c.lcg1, 0xe7e1faeeu, count >> 12);
                until = 4096;
            }
            chunk = (n - done < until) ? n - done : until;
            if (c.marker_pos >= count && count != 0)
            {
                if (c.marker_pos == count)
                    marker_n = 6;
                else if (chunk > c.marker_pos - count)
                    chunk = c.marker_pos - count;
            }
            c.count1 = count + chunk;
            for (i = 0; i < chunk; i++)
            {
                uint na = c.lcg1[0] >> 24;
                uint nb = c.lcg1[1] >> 24;
                int x = a[done + i] >> (int)c.shift;
                int y = b[done + i] >> (int)c.shift;
                int out_a;
                int out_b;
                int err_a;
                int err_b;
                var filt = _feedback;
                c.lcg1[0] = c.lcg1[0] * NOISE_MUL + NOISE_ADD;
                c.lcg1[1] = c.lcg1[1] * NOISE_MUL + NOISE_ADD;
                if (i < marker_n)
                {
                    uint da = na + (TableBits(c.marker, mpos) << 8);
                    uint db = nb + (TableBits(c.marker, mpos + 5) << 8);
                    int q1 = (int)(((uint)(((x + y) >> 1) - (int)da + 4096)) & (~0x1fffu)) + (int)da;
                    int q2 = (int)(((uint)(((x - y) >> 1) - (int)db + 4096)) & (~0x1fffu)) + (int)db;
                    mpos += 10;
                    out_a = q1 + q2;
                    out_b = q1 - q2;
                    err_a = x - out_a;
                    err_b = y - out_b;
                }
                else
                {
                    int e1 = c.acc1[0] >> 11;
                    int e2 = c.acc1[1] >> 11;
                    int m = e1 + x;
                    int s = e2 + y;
                    int q1 = DitherRound((s + m) >> 1, na);
                    int q2 = DitherRound((m - s) >> 1, nb);
                    out_a = q1 + q2;
                    out_b = q1 - q2;
                    err_a = x - out_a;
                    err_b = y - out_b;
                    if (((out_a >> 31) ^ out_a) >= c.limit)
                        out_a = Fold(out_a, x, c.full, ref err_a, -e1);
                    if (((out_b >> 31) ^ out_b) >= c.limit)
                        out_b = Fold(out_b, y, c.full, ref err_b, -e2);
                }
                ConditionerShape(c, c.err1, ref c.h1, err_a, err_b, filt);
                c.acc1[0] = filt[0];
                c.acc1[1] = filt[1];
                a[done + i] = out_a;
                b[done + i] = out_b;
            }

            done += chunk;
        }
    }

    private static readonly Window<CodeData> code = new CodeData[]
    {
        new CodeData { len = 4, offset = 0 },
        new CodeData { len = 7, offset = 16 },
        new CodeData { len = 7, offset = 144 },
        new CodeData { len = 7, offset = 272 },
        new CodeData { len = 7, offset = 400 },
        new CodeData { len = 7, offset = 528 },
        new CodeData { len = 7, offset = 656 },
        new CodeData { len = 7, offset = 784 },
        new CodeData { len = 8, offset = 912 },
        new CodeData { len = 8, offset = 1168 },
        new CodeData { len = 8, offset = 1424 },
        new CodeData { len = 8, offset = 1680 },
        new CodeData { len = 9, offset = 1936 },
        new CodeData { len = 9, offset = 2448 },
        new CodeData { len = 10, offset = 2960 },
        new CodeData { len = 15, offset = 3984 },
    };

    private void CodeNearFullScale(Conditioner c, Window<int> s, uint n, Bitring ring)
    {
        uint i;
        for (i = 0; i < n; i++)
        {
            int v = s[i];
            int sign = v >> 31;
            int mag = v ^ sign;
            uint bits;
            uint value;
            uint used;
            if (mag < c.limit)
                continue;
            bits = BitringPeek(ring);
            if (mag < c.limit_hi)
            {
                value = bits & 1;
                used = 1;
            }
            else
            {
                uint k = bits & 15;
                value = ((bits >> 4) & ((1u << (int)code[k].len) - 1)) + (uint)code[k].offset;
                used = (uint)code[k].len + 4;
            }
            BitringSkip(ring, used);
            s[i] = (int)(((uint)mag + ((value + (uint)sign) << 9)) ^ ((uint)sign));
        }
    }

    private int Abs32(int x)
    {
        return (x ^ (x >> 31)) - (x >> 31);
    }

    private void Signal(Conditioner c, Window<int> a, Window<int> b, uint n, Bitring ring)
    {
        uint count = c.count2;
        var noise = _conditionerNoise;
        uint i;
        uint embed_from = n;
        uint mpos = 60;
        uint ring_gap = 0;
        int marker_now;
        if (n > 32)
            n = 32;
        if ((count & 0xfff) == 0)
            SeedNoise(c.lcg2, c.seed2, count >> 12);
        marker_now = (c.marker_pos == count && count != 0) ? 1 : 0;
        c.count2 = count + n;
        if (IsSet(c.steady) || IsSet(marker_now))
        {
            CodeNearFullScale(c, a, n, ring);
            CodeNearFullScale(c, b, n, ring);
        }
        if (IsSet(marker_now))
        {
            embed_from = 24;
            ring_gap = (ring.wpos - ring.rpos) & (MQA_BITRING_BITS - 1);
        }
        for (i = 0; i < n; i++)
        {
            if (IsSet(c.dither_mode))
            {
                noise[i][0] = c.lcg2[0];
                noise[i][1] = c.lcg2[1];
                c.lcg2[0] = c.lcg2[0] * NOISE_MUL + NOISE_ADD;
                c.lcg2[1] = c.lcg2[1] * NOISE_MUL + NOISE_ADD;
            }
            else
            {
                noise[i][0] = noise[i][1] = 0;
            }
        }

        for (i = 0; i < n; i++)
        {
            long ua = (int)((0u - (uint)a[i]) << 1);
            long ub = (int)((0u - (uint)b[i]) << 1);
            int xa = (int)((ua * c.gain) >> 32) - c.lag[0];
            int xb = (int)((ub * c.gain) >> 32) - c.lag[1];
            uint na = noise[i][0] >> 24;
            uint nb = noise[i][1] >> 24;
            int out_a;
            int out_b;
            var filt = _feedback;
            if (i >= embed_from)
            {
                uint da = na + (TableBits(c.marker, mpos) << 8);
                uint db = nb + (TableBits(c.marker, mpos + 5) << 8);
                mpos += 10;
                out_a = (int)(((uint)(xa + 4096 - (int)da)) & (~0x1fffu)) + (int)da;
                out_b = (int)(((uint)(xb + 4096 - (int)db)) & (~0x1fffu)) + (int)db;
            }
            else if (IsSet(c.steady))
            {
                int pa = xa + (c.acc2[0] >> 11);
                int pb = xb + (c.acc2[1] >> 11);
                int ea = pa - DitherRound(pa, na);
                int eb = pb - DitherRound(pb, nb);
                int threshold = (c.gain >> 23) + 255;
                if (threshold < Abs32(ea + eb + 1) && threshold < Abs32(ea - eb))
                {
                    uint flip = IsSet(BitringPeek(ring) & 1) ? 0xffffff00u : 0;
                    BitringSkip(ring, 1);
                    if (Abs32(ea) < Abs32(eb))
                        eb = (int)(((uint)eb) ^ flip);
                    else
                        ea = (int)(((uint)ea) ^ flip);
                }
                out_a = pa - ea;
                out_b = pb - eb;
            }
            else
            {
                out_a = xa;
                out_b = xb;
                c.unsupported = 1;
            }
            a[i] = out_a;
            b[i] = out_b;
            c.lag[0] = (int)(((long)out_a * c.lag_out + (long)c.prev[0] * c.lag_prev) >> 32);
            c.lag[1] = (int)(((long)out_b * c.lag_out + (long)c.prev[1] * c.lag_prev) >> 32);
            c.prev[0] = out_a;
            c.prev[1] = out_b;
            ConditionerShape(c, c.err2, ref c.h2, xa - out_a, xb - out_b, filt);
            c.acc2[0] = filt[0];
            c.acc2[1] = filt[1];
        }

        if (c.gain2 != 256)
        {
            for (i = 0; i < n; i++)
            {
                a[i] = (int)((uint)(a[i] >> 8) * (uint)c.gain2 + (uint)(((ulong)(uint)c.gain2 * noise[i][0]) >> 32));
                b[i] = (int)((uint)(b[i] >> 8) * (uint)c.gain2 + (uint)(((ulong)(uint)c.gain2 * noise[i][1]) >> 32));
            }
        }
        if (IsSet(marker_now))
        {
            uint basis = ((ring.wpos - ring.rpos) & (MQA_BITRING_BITS - 1)) + ring.rpos - ring_gap;
            ring.rpos = (basis + (TableBits(c.marker, mpos) & 63)) & (MQA_BITRING_BITS - 1);
            c.steady = 1;
        }
    }

    private void ConditionerRun(Conditioner c, Window<int> a, Window<int> b, uint n, Bitring ring)
    {
        Requantise(c, a, b, n);
        Signal(c, a, b, n, ring);
    }

    private readonly Window<int> _feedback = new int[2];
    private readonly Window<Window<uint>> _conditionerNoise = Rows<uint>(32, 2);
}
