// Adapted from audioburro/mqa (MIT), see LICENSE.txt.
namespace MqaVerification.Core;

internal sealed partial class Unfold
{
    // The long kernel keeps eight carrier frames of history before its first output pair.
    internal sealed class Recon2Channel
    {
        internal Window<int> x = new int[4];
        internal Window<int> u = new int[13];
        internal Window<int> y = new int[3];
        internal Window<int> z = new int[3];
        internal Window<int> p = new int[8];
    }

    internal sealed class Recon2State
    {
        internal Window<Recon2Channel> ch = Objects<Recon2Channel>(2);
        internal int sign;
        internal uint shape;
    }

    private static readonly Window<Window<int>> mqa_recon2_shape_table = new Window<int>[]
    {
        new int[] { 2402, 8, -614 },
        new int[] { 2564, 484, -412 },
        new int[] { 3067, 1898, 406 },
        new int[] { 3307, 2964, 1300 },
    };

    private int Recon2Hi32(ulong acc)
    {
        return (int)(uint)(acc >> 32);
    }

    private ulong Mac(ulong acc, int x, int c)
    {
        return acc + (ulong)((long)x * c);
    }

    private void Push(Window<int> hist, uint n, int v)
    {
        Copy(hist, hist + 1, n - 1);
        hist[0] = v;
    }

    private int Interpolate(Recon2Channel c, int x)
    {
        ulong acc = ((ulong)(uint)x) << 32;
        uint i;
        for (i = 0; i < 4; i++)
            acc = Mac(acc, c.x[i], (int)mqa_recon_coeff_table[4 + i]);

        return Recon2Hi32(acc);
    }

    private int Shape(Recon2Channel c, int u)
    {
        ulong acc = (ulong)((long)u * (int)mqa_recon_coeff_table[4 + 4]);
        uint i;
        for (i = 0; i < 13; i++)
            acc = Mac(acc, c.u[i], (int)mqa_recon_coeff_table[4 + (5 + i)]);

        return Recon2Hi32(acc);
    }

    private void Recon2Init(Recon2State st, uint shape_select)
    {
        st.ch = Objects<Recon2Channel>(2);
        st.sign = -1;
        st.shape = (shape_select < MQA_RECON2_SHAPES) ? shape_select : 0;
    }

    private void PrimeChannel(Recon2Channel c, int x, int p, int scale)
    {
        int u;
        if (IsSet(scale))
            x = ((int)((uint)x * 3)) >> 1;
        u = Interpolate(c, x);
        Push(c.x, 4, x);
        Push(c.y, 3, Shape(c, u));
        Push(c.u, 13, u);
        Push(c.z, 3, 0);
        Push(c.p, 8, p);
    }

    private void Recon2Prime(Recon2State st, Window<int> a, Window<int> b, Window<int> p, Window<int> q, uint n)
    {
        uint i;
        for (i = 0; i < n; i++)
        {
            PrimeChannel(st.ch[0], a[i], IsSet(p) ? p[i] : 0, !p.Present ? 1 : 0);
            PrimeChannel(st.ch[1], b[i], IsSet(q) ? q[i] : 0, !p.Present ? 1 : 0);
        }
    }

    private void Recon2Settle(Recon2State st)
    {
        uint c;
        for (c = 0; c < 2; c++)
        {
            Clear(st.ch[c].y, st.ch[c].y.Length);
            Clear(st.ch[c].z, st.ch[c].z.Length);
        }
    }

    private void TapChannel(Recon2Channel c, GainParams gp, Window<int> m, int sign, int x, int p, Window<int> d)
    {
        int u = Interpolate(c, x);
        int v = Shape(c, u);
        int d0 = d[0];
        int d1 = d[1];
        int y1;
        int y2;
        int g;
        int basis;
        int corr;
        ulong acc;
        uint i;
        y2 = (int)((uint)d1 + (uint)GainStep(gp, GainInput(gp, (int)((uint)sign * (uint)c.p[7] + (uint)v - (uint)d1))));
        acc = (ulong)((long)y2 * (int)mqa_recon_coeff_table[4 + 18]);
        for (i = 0; i < 3; i++)
            acc = Mac(acc, c.y[i], (int)mqa_recon_coeff_table[4 + (19 + i)]);

        g = Recon2Hi32(acc << 1);
        corr = 0;
        for (i = 0; i < 3; i++)
            corr = (int)((uint)corr + (uint)c.z[i] * (uint)m[i]);

        basis = (int)((uint)c.u[7] - (uint)g);
        y1 = (int)((uint)d0 + (uint)GainStep(gp, GainInput(gp, (int)((uint)basis - (uint)d0 + (uint)(corr >> 11)))));
        Push(c.x, 4, x);
        Push(c.z, 3, (int)((uint)basis - (uint)y1));
        Push(c.y, 3, y2);
        Push(c.u, 13, u);
        Push(c.p, 8, p);
        d[0] = y1;
        d[1] = y2;
    }

    private void Recon2Group(Recon2State st, GainParams gp, Window<int> a, Window<int> b, Window<int> p, Window<int> q, Window<int> l, Window<int> r, uint n)
    {
        Window<int> m = mqa_recon2_shape_table[st.shape];
        uint i;
        for (i = 0; i < n; i++)
        {
            st.sign = -st.sign;
            TapChannel(st.ch[0], gp, m, st.sign, a[i], p[i], l + 2 * i);
            TapChannel(st.ch[1], gp, m, st.sign, b[i], q[i], r + 2 * i);
        }
    }
}
