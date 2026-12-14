// Adapted from audioburro/mqa (MIT), see LICENSE.txt.
namespace MqaVerification.Core;

internal sealed partial class Unfold
{
    internal sealed class Dither
    {
        internal uint state;
        internal uint scale;
    }

    private uint LcgStep(uint state)
    {
        return state * MQA_LCG_MULTIPLIER + MQA_LCG_INCREMENT;
    }

    private uint LcgJump(uint state, uint n)
    {
        uint a = MQA_LCG_MULTIPLIER;
        uint c = MQA_LCG_INCREMENT;
        while (IsSet(n))
        {
            if (IsSet(n & 1))
                state = state * a + c;
            c = c * a + c;
            a = a * a;
            n >>= 1;
        }

        return state;
    }

    private int DitherNext(Dither d)
    {
        int output = (int)(((ulong)d.state * d.scale) >> 32);
        d.state = LcgStep(d.state);
        return output;
    }

    private uint NrLcgStep(uint state)
    {
        return state * MQA_NR_LCG_MULTIPLIER + MQA_NR_LCG_INCREMENT;
    }
}
