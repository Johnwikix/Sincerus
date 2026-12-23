// Adapted from audioburro/mqa (MIT), see LICENSE.txt.
namespace MqaVerification.Core;

internal sealed partial class Unfold
{
    internal sealed class Descrambler
    {
        internal Window<uint> lcg = new uint[2];
        internal uint reseeds;
        internal uint budget;
    }

    private void DescramblerInit(Descrambler ks)
    {
        ks.lcg = new uint[2];
        ks.reseeds = default;
        ks.budget = default;
    }

    private void DescramblerReseed(Descrambler ks)
    {
        uint s = RESEED_SALT + ks.reseeds;
        s *= s;
        ks.lcg[0] = NrLcgStep(s);
        ks.lcg[1] = NrLcgStep(ks.lcg[0]);
        ks.reseeds++;
    }

    private uint MinU(uint x, uint y)
    {
        return (x < y) ? x : y;
    }

    private void DescramblerStart(Descrambler ks, uint position)
    {
        uint within = position & 0xffe;
        uint s = RESEED_SALT + (position >> 12);
        ks.reseeds = (position >> 12) + 1;
        s *= s;
        ks.lcg[0] = NrLcgStep(s);
        if (IsSet(within))
            ks.lcg[0] = LcgJump(ks.lcg[0], within / 2);
        ks.lcg[1] = NrLcgStep(ks.lcg[0]);
        ks.budget = (0x1000 - within) >> 1;
    }

    private void DescramblerFillBytes(Descrambler ks, Window<byte> output, Window<byte> src, uint start, uint nbytes)
    {
        uint i = start;
        uint pairs = nbytes >> 1;
        output -= start;
        if (IsSet(nbytes & 1))
        {
            output[i] = (byte)(src[i] ^ (ks.lcg[1] >> 24));
            ks.lcg[0] = LcgStep(ks.lcg[0]);
            ks.lcg[1] = LcgStep(ks.lcg[1]);
            ks.budget--;
            i++;
        }
        while (IsSet(pairs))
        {
            uint n;
            uint k;
            if (ks.budget == 0)
            {
                DescramblerReseed(ks);
                ks.budget = MQA_DESCRAMBLER_BATCH;
            }
            n = MinU(pairs, ks.budget);
            ks.budget -= n;
            pairs -= n;
            for (k = 0; k < n; k++, i += 2)
            {
                output[i] = (byte)(src[i] ^ (ks.lcg[0] >> 24));
                output[i + 1] = (byte)(src[i + 1] ^ (ks.lcg[1] >> 24));
                ks.lcg[0] = LcgStep(ks.lcg[0]);
                ks.lcg[1] = LcgStep(ks.lcg[1]);
            }
        }
    }

    private uint DescramblerFill(Descrambler ks, Window<byte> output, Window<int> a, Window<int> b, uint pos, uint count)
    {
        while (IsSet(count))
        {
            uint n = MinU(MQA_DESCRAMBLER_RING_SIZE - pos, count);
            uint i;
            if (ks.budget == 0)
            {
                DescramblerReseed(ks);
                ks.budget = MQA_DESCRAMBLER_BATCH;
            }
            n = MinU(n, ks.budget);
            ks.budget -= n;
            count -= n;
            for (i = 0; i < n; i++)
            {
                output++[0] = (byte)(((uint)a[pos + i]) ^ (ks.lcg[0] >> 24));
                output++[0] = (byte)(((uint)b[pos + i]) ^ (ks.lcg[1] >> 24));
                ks.lcg[0] = LcgStep(ks.lcg[0]);
                ks.lcg[1] = LcgStep(ks.lcg[1]);
            }

            pos += n;
            if (pos == MQA_DESCRAMBLER_RING_SIZE)
                pos = 0;
        }

        return pos;
    }
}
