// Adapted from audioburro/mqa (MIT), see LICENSE.txt.
namespace MqaVerification.Core;

internal sealed partial class Unfold
{
    // Keep both reconstruction histories and the output dither continuous across packet boundaries.
    internal sealed class DitherSource
    {
        internal Window<uint> lcg = new uint[2];
        internal uint salt;
        internal uint counter;
    }

    internal sealed class OutputDescriptor
    {
        internal Window<byte> bytes = new byte[16];
    }

    internal sealed class OutputStage
    {
        internal uint copied;
        internal GainParams gain = new();
        internal ReconCoeffs coeffs = new();
        internal ReconState recon = new();
        internal Recon2State recon2 = new();
        internal DitherSource dither = new();
        internal byte skip;
        internal byte lookahead;
        internal byte kernel;
        internal byte variant;
        internal uint format_field;
        internal Window<uint> crc_table = new uint[256];
        internal uint crc;
        internal uint crc_expect;
        internal int crc_armed;
        internal int crcFailures;
        internal int crcChecks;
        internal uint restarts;
        internal Window<int> pairs = new int[2 * 2 * MQA_OUTPUT_PAIR_RING];
        internal uint pair_wpos;
        internal int pair_gain;
        internal OutputDescriptor desc = new();
    }

    internal sealed class OutputRestart
    {
        internal byte flavour;
        internal byte valid;
        internal ushort descriptor;
        internal byte variant;
        internal uint salt_select;
        internal int scale;
        internal uint kernel_param;
        internal uint format_field;
        internal uint position;
        internal Window<byte> part_b = new byte[32];
    }

    private void DitherFill(DitherSource d, uint scale, Window<int> l, Window<int> r, uint n)
    {
        while (IsSet(n))
        {
            uint left = (0u - d.counter) & (MQA_DITHER_RESEED - 1);
            uint chunk;
            uint i;
            if (left == 0)
            {
                uint s = d.salt + (d.counter >> 11);
                d.lcg[0] = NrLcgStep(s * s);
                d.lcg[1] = NrLcgStep(d.lcg[0]);
                left = MQA_DITHER_RESEED;
            }
            chunk = (left < n) ? left : n;
            if (d.salt == 0)
            {
                Clear(l, 2 * chunk);
                Clear(r, 2 * chunk);
            }
            else
            {
                for (i = 0; i < 2 * chunk; i++)
                {
                    l[i] = (int)(((ulong)d.lcg[0] * scale) >> 32);
                    r[i] = (int)(((ulong)d.lcg[1] * scale) >> 32);
                    d.lcg[0] = LcgStep(d.lcg[0]);
                    d.lcg[1] = LcgStep(d.lcg[1]);
                }
            }
            d.counter += chunk;
            n -= chunk;
            l += 2 * chunk;
            r += 2 * chunk;
        }
    }

    private static readonly Window<byte> unset = new byte[] { 0x00, 31 << 2, 0x00, 31 << 1, 0x00, 0x00, 0x0f, 0x00 };

    private void OutputStageOpen(OutputStage s, uint rate_code)
    {
        Window<byte> b = s.desc.bytes;
        Copy(unset, b + 8, 8);
        Clear(b, 8);
        b[1] = (byte)((rate_code & 31) << 2);
        b[3] = (byte)((rate_code & 31) << 1);
        b[6] = 0x1f;
    }

    private void DescriptorUpdate(OutputStage s, uint format, int advance)
    {
        Window<byte> b = s.desc.bytes;
        uint field;
        Copy(b, b + 8, 8);
        b[14] = (byte)((b[14] & (~0xe0u)) | ((format & 7) << 5));
        if (format > 1)
        {
            b[9] = (byte)((b[9] & (~0x7cu)) | ((s.format_field & 0x1f) << 2));
            b[11] = (byte)((b[11] & (~0x40)) | 0x80);
        }
        field = ((uint)b[3] >> 1) & 0x1f;
        if (IsSet(advance))
            field = ((field & 7) == 7) ? 0x1f : (field + 1) & 0x1f;
        b[11] = (byte)((b[11] & (~0x3eu)) | (field << 1));
    }

    private void PairRingPush(OutputStage s, int a, int b)
    {
        int pl = (int)(((long)a * s.pair_gain) >> 16);
        int pr = (int)(((long)b * s.pair_gain) >> 16);
        if (s.pair_wpos == 0)
            s.pair_wpos = MQA_OUTPUT_PAIR_RING;
        s.pair_wpos--;
        s.pairs[2 * s.pair_wpos] = pl;
        s.pairs[2 * s.pair_wpos + 1] = pr;
        s.pairs[2 * (s.pair_wpos + MQA_OUTPUT_PAIR_RING)] = pl;
        s.pairs[2 * (s.pair_wpos + MQA_OUTPUT_PAIR_RING) + 1] = pr;
    }

    private void PairRingRead(OutputStage s, Window<int> l, Window<int> r, uint n)
    {
        uint i;
        for (i = 0; i < n; i++)
        {
            uint idx = (s.pair_wpos + n - 1 - i) % MQA_OUTPUT_PAIR_RING;
            l[i] = s.pairs[2 * idx];
            r[i] = s.pairs[2 * idx + 1];
        }
    }

    private void OutputStageInit(OutputStage s)
    {
        uint i;
        uint bit;

        ReconCoeffsDefault(s.coeffs);
        for (i = 0; i < 256; i++)
        {
            uint c = i;
            for (bit = 0; bit < 8; bit++)
                c = IsSet(c & 1) ? (c >> 1) ^ CRC32_POLY_REFLECTED : c >> 1;

            s.crc_table[i] = c;
        }
    }

    private uint CrcAbsorb(Window<uint> t, uint crc, int sample)
    {
        uint k;
        for (k = 0; k < 4; k++)
            crc = t[crc & 0xff] ^ (crc >> 8);

        return crc ^ ((uint)sample);
    }

    private void OutputCrcAccumulate(OutputStage s, Window<int> l, Window<int> r, uint n, int check)
    {
        uint i;
        for (i = 0; i < n; i++)
        {
            s.crc = CrcAbsorb(s.crc_table, s.crc, l[i]);
            s.crc = CrcAbsorb(s.crc_table, s.crc, r[i]);
        }

        if (!IsSet(check))
            return;
        if (s.crc_armed != 0)
        {
            s.crcChecks++;
            if (s.crc_expect != s.crc) s.crcFailures++;
        }
        s.crc = 0;
        s.crc_armed = 0;
    }

    private int Le32(Window<byte> b)
    {
        return (int)(((uint)b[0]) | (((uint)b[1]) << 8) | (((uint)b[2]) << 16) | (((uint)b[3]) << 24));
    }

    private int OutputStageRestart(OutputStage s, OutputRestart r)
    {
        Window<byte> b = s.desc.bytes;
        uint c;
        s.restarts++;
        b[0] = (byte)((b[0] & (~0x1f)) | (r.descriptor & 0x1f));
        b[0] = (byte)((b[0] & (~0x60)) | (r.descriptor & 0x60));
        b[1] = (byte)((b[1] & (~0x01)) | ((r.descriptor >> 8) & 0x01));
        b[0] = (byte)((b[0] & (~0x80)) | (r.descriptor & 0x80));
        b[1] = (byte)((b[1] & (~0x02)) | ((r.descriptor >> 8) & 0x02));
        s.crc_armed = 0;
        s.format_field = r.format_field;
        s.crc = 0;
        if (IsSet(r.valid))
        {
            int reparam = 1;
            if (r.flavour != 0)
            {
                if (r.position == s.dither.counter && s.gain.scale == (uint)r.scale && s.variant == r.variant)
                    reparam = 0;
                else
                    s.dither.counter = r.position;
            }
            else
            {
                s.dither.counter = 0;
            }
            if (IsSet(reparam))
            {
                s.variant = r.variant;
                GainFromScale(ref s.gain, r.scale);
                s.dither.salt = (r.salt_select == 0) ? 0 : (r.salt_select == 1) ? SALT_A : SALT_B;
                {
                    uint seed = s.dither.salt + (s.dither.counter >> 11);
                    s.dither.lcg[0] = NrLcgStep(seed * seed);
                    s.dither.lcg[0] = LcgJump(s.dither.lcg[0], 2 * (s.dither.counter & 0x7ff));
                    s.dither.lcg[1] = NrLcgStep(s.dither.lcg[0]);
                }
                s.kernel = r.variant == 0 ? (byte)1 : (byte)0;
                if (IsSet(s.kernel))
                {
                    uint set = (r.kernel_param & 7) * 3 + (r.kernel_param >> 3);
                    Recon2Init(s.recon2, (set > 3) ? 3 : set);
                    s.skip = MQA_RECON2_LATENCY;
                    s.lookahead = MQA_RECON2_LATENCY;
                }
                else
                {
                    ReconInit(s.recon);
                    s.skip = 0;
                    s.lookahead = 0;
                }
            }
            if (r.flavour == 0 && IsSet(s.kernel))
            {
            }
            else if (r.flavour == 0)
            {
                for (c = 0; c < 2; c++)
                {
                    Window<byte> p = r.part_b + 16 * c;
                    s.recon.ch[c].pred[1] = Le32(p);
                    s.recon.ch[c].pred[0] = Le32(p + 4);
                    s.recon.ch[c].corr[1] = Le32(p + 8);
                    s.recon.ch[c].corr[0] = Le32(p + 12);
                }
            }
            else if (IsSet(s.kernel))
            {
                Window<int> la = new int[16];
                Window<int> ra = new int[16];
                PairRingRead(s, la, ra, 16);
                Recon2Prime(s.recon2, la, ra, default, default, 16);
            }
            else
            {
                uint i;
                for (i = 16; i-- > 0;)
                {
                    uint idx = (s.pair_wpos + i) % MQA_OUTPUT_PAIR_RING;
                    Window<int> pair = new int[] { s.pairs[2 * idx], s.pairs[2 * idx + 1] };
                    ReconReplayTap(s.recon, s.coeffs, pair);
                }
            }
        }
        s.pair_gain = (r.variant == 1) ? 0x8000 : 0xaab1;
        return 0;
    }

    private void Clamp24(Window<int> v, uint n)
    {
        uint i;
        for (i = 0; i < n; i++)
        {
            if (v[i] > 0x7fffff)
                v[i] = 0x7fffff;
            else if (v[i] < -0x800000)
                v[i] = -0x800000;
        }
    }

    private int OutputStageGroup(OutputStage s, Window<int> a, Window<int> b, uint count, Window<int> p, Window<int> q, Window<int> l, Window<int> r, uint format, int check_crc, int ending, Window<int> tail_a, Window<int> tail_b, ref uint ring_pos)
    {
        uint i;
        uint n = count;
        uint output;
        DescriptorUpdate(s, format, 1);
        for (i = 0; i < count; i++)
            PairRingPush(s, a[i], b[i]);

        if (IsSet(s.skip))
        {
            uint drop = (s.skip < n) ? s.skip : n;
            if (IsSet(s.kernel))
            {
                Recon2Prime(s.recon2, a, b, p, q, drop);
                if (s.skip == drop && s.dither.counter == 0)
                    Recon2Settle(s.recon2);
            }
            s.skip = (byte)(s.skip - drop);
            a += drop;
            b += drop;
            p += drop;
            q += drop;
            n -= drop;
        }
        DitherFill(s.dither, s.gain.scale, l, r, n);
        if (IsSet(s.kernel))
        {
            Recon2Group(s.recon2, s.gain, a, b, p, q, l, r, n);
        }
        else
        {
            for (i = 0; i < n; i++)
            {
                ReconTap(s.recon, s.gain, s.coeffs, a[i], b[i], p[i], q[i], l + 2 * i, r + 2 * i);
            }
        }
        output = 2 * n;
        Clamp24(l, output);
        Clamp24(r, output);
        bool drainTail = ending != 0 && s.kernel != 0;
        if (drainTail)
        {
            // Drain the eight delayed pairs through the synthesis filter, including
            // their dither, before comparing the final CRC. EOF has no next carrier.
            var left = l + output;
            var right = r + output;
            DitherFill(s.dither, s.gain.scale, left, right, MQA_RECON2_LATENCY);
            Window<int> zero = new int[MQA_RECON2_LATENCY];
            Window<int> nextA = zero;
            Window<int> nextB = zero;
            if (ending == 2 && tail_a.Present && tail_b.Present)
            {
                // At a transition (unlike EOF) the following carrier is available.
                nextA = new int[MQA_RECON2_LATENCY];
                nextB = new int[MQA_RECON2_LATENCY];
                for (i = 0; i < MQA_RECON2_LATENCY; i++)
                {
                    nextA[i] = tail_a[i] + (tail_a[i] >> 1);
                    nextB[i] = tail_b[i] + (tail_b[i] >> 1);
                }
            }
            Recon2Group(s.recon2, s.gain, nextA, nextB, zero, zero, left, right, MQA_RECON2_LATENCY);
            output += 2 * MQA_RECON2_LATENCY;
        }
        OutputCrcAccumulate(s, l, r, output, check_crc);
        if (drainTail)
        {
            // CRC includes the full synthesis tail. Saturate only after checking it,
            // before packing the signed PCM24 samples into left-aligned words.
            Clamp24(l + 2 * n, 2 * MQA_RECON2_LATENCY);
            Clamp24(r + 2 * n, 2 * MQA_RECON2_LATENCY);
        }
        ring_pos = (ring_pos + count) % RING_WORDS;
        return (int)output;
    }

    private int OutputStagePassthrough(OutputStage s, Window<int> a, Window<int> b, uint count, Window<int> l, Window<int> r, uint format, ref uint ring_pos)
    {
        DescriptorUpdate(s, format, 0);
        if (IsSet(count))
            s.copied += count;
        Copy(a, l, count);
        Copy(b, r, count);
        ring_pos = (ring_pos + count) % RING_WORDS;
        return (int)count;
    }
}
