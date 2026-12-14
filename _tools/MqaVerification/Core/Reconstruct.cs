// Adapted from audioburro/mqa (MIT), see LICENSE.txt.
namespace MqaVerification.Core;

internal sealed partial class Unfold
{
    // Short reconstruction kernel. Table indices 4 through 25 belong to Recon2.
    internal sealed class ReconCoeffs
    {
        internal Window<long> c = new long[4];
    }

    internal sealed class ReconChannel
    {
        internal Window<int> pred = new int[2];
        internal Window<int> corr = new int[2];
        internal Window<int> out0 = new int[2];
        internal Window<int> out1 = new int[2];
    }

    internal sealed class ReconState
    {
        internal Window<ReconChannel> ch = Objects<ReconChannel>(2);
        internal int sign;
    }

    private static readonly Window<uint> mqa_recon_coeff_table = new uint[]
    {
        0x01540000u, 0x2ea50000u, 0x0bf00000u, 0x6b140000u, 0x53510000u, 0x08520000u, 0xf9690000u, 0x005a0000u,
        0xffce0000u, 0x011a0000u, 0xfcc60000u, 0x06ee0000u, 0xf33c0000u, 0x15ed0000u, 0xd9e90000u, 0x4e550000u,
        0x73ff0000u, 0xbfe80000u, 0x1d900000u, 0xf6800000u, 0x02550000u, 0xffb10000u, 0x47500000u, 0x2a100000u,
        0x15f00000u, 0xf8b00000u,
    };

    private void ReconInit(ReconState st)
    {
        st.ch = Objects<ReconChannel>(2);
        st.sign = 1;
    }

    private void ReconCoeffsDefault(ReconCoeffs c)
    {
        int i;
        for (i = 0; i < 4; i++)
            c.c[i] = (long)(int)mqa_recon_coeff_table[i];
    }

    private int AccHi(long x0, long c0, long x1, long c1)
    {
        // Only the low 64 bits of the sum feed the signed high word.
        return (int)(unchecked(x0 * c0 + x1 * c1) >> 32);
    }

    private void ReconstructChannel(ReconChannel ch, GainParams gp, ReconCoeffs k, int sign, int a, int p, Window<int> d)
    {
        int d0 = d[0];
        int d1 = d[1];
        int t;
        int n;
        int h;
        int x1;
        int x2;
        int y1;
        int y2;
        int hsum;
        int a2;
        t = (int)((uint)sign * (uint)p + (uint)(a >> 1));
        n = a - t;
        h = AccHi((long)n - ch.out0[1], k.c[0], (long)ch.pred[0] - ch.out0[0], k.c[1]);
        hsum = h;
        h = AccHi((long)t - ch.out1[1], k.c[2], (long)ch.corr[0] - ch.out1[0], k.c[3]);
        hsum += h;
        a2 = ch.pred[1] + ch.corr[1];
        x1 = GainInput(gp, a2 - d0 - d1 + 2 * hsum);
        y1 = d0 + d1 + GainStep(gp, x1);
        x2 = GainInput(gp, ch.corr[1] - d1 + (y1 >> 1) - ((a2 >> 1) + hsum) + 2 * h);
        y2 = d1 + GainStep(gp, x2);
        d[0] = y1 - y2;
        d[1] = y2;
        ch.pred[1] = ch.pred[0];
        ch.pred[0] = n;
        ch.corr[1] = ch.corr[0];
        ch.corr[0] = t;
        ch.out0[1] = ch.out0[0];
        ch.out0[0] = d[0];
        ch.out1[1] = ch.out1[0];
        ch.out1[0] = d[1];
    }

    private void ReplayChannel(ReconChannel ch, ReconCoeffs k, int x)
    {
        int h1 = AccHi((long)x - ch.out0[1], k.c[0], (long)ch.pred[0] - ch.out0[0], k.c[1]);
        int h2 = AccHi((long)x - ch.out1[1], k.c[2], (long)ch.corr[0] - ch.out1[0], k.c[3]);
        int o0 = ch.pred[1] + 2 * h1;
        int o1 = ch.corr[1] + 2 * h2;
        ch.pred[1] = ch.pred[0];
        ch.pred[0] = x;
        ch.corr[1] = ch.corr[0];
        ch.corr[0] = x;
        ch.out0[1] = ch.out0[0];
        ch.out0[0] = o0;
        ch.out1[1] = ch.out1[0];
        ch.out1[0] = o1;
    }

    private void ReconReplayTap(ReconState st, ReconCoeffs coeffs, Window<int> pair)
    {
        ReplayChannel(st.ch[0], coeffs, pair[0]);
        ReplayChannel(st.ch[1], coeffs, pair[1]);
    }

    private void ReconTap(ReconState st, GainParams gp, ReconCoeffs coeffs, int a, int b, int p, int q, Window<int> dither_l, Window<int> dither_r)
    {
        st.sign = -st.sign;
        ReconstructChannel(st.ch[0], gp, coeffs, st.sign, a, p, dither_l);
        ReconstructChannel(st.ch[1], gp, coeffs, st.sign, b, q, dither_r);
    }
}
