// Adapted from audioburro/mqa (MIT), see LICENSE.txt.
namespace MqaVerification.Core;

internal sealed partial class Unfold
{
    internal struct GainParams
    {
        internal uint scale;
        internal int gain;
        internal int shift;
    }

    private int Mulhi32(int a, int b)
    {
        return (int)(((long)a * b) >> 32);
    }

    private int GainStep(GainParams p, int x)
    {
        int g = Mulhi32(p.gain, x) >> (int)p.shift;
        return (int)((uint)g * p.scale);
    }

    private int GainInput(GainParams p, int inner)
    {
        return (int)(p.scale + 2u * (uint)inner);
    }
}
