// Adapted from audioburro/mqa (MIT), see LICENSE.txt.
namespace MqaVerification.Core;

internal sealed partial class Unfold
{
    // Predict pairs of residuals. Both noise sequences advance a full block even on a short run.
    internal sealed class Predictor
    {
        internal Window<Dither> noise = Objects<Dither>(2);
        internal Window<int> sym_prev = new int[2];
        internal int y1_prev;
        internal int y2h_prev;
        internal GainParams gain = new();
    }

    private void PredictorInit(Predictor p, uint seed_x, uint seed_y, GainParams gain)
    {
        p.noise[0].state = seed_x;
        p.noise[0].scale = gain.scale;
        p.noise[1].state = seed_y;
        p.noise[1].scale = gain.scale;
        p.sym_prev[0] = 0;
        p.sym_prev[1] = 0;
        p.y1_prev = 0;
        p.y2h_prev = 0;
        p.gain = gain;
    }

    private int PredictorAccHi(int x0, int k0, int x1, int k1)
    {
        return (int)(((long)x0 * k0 + (long)x1 * k1) >> 32);
    }

    private void PredictorRun(Predictor p, Window<int> rec_a, Window<int> rec_b, Window<int> output, uint count)
    {
        GainParams gp = p.gain;
        var dx = _ditherX;
        var dy = _ditherY;
        uint i;
        for (i = 0; i < MQA_PREDICTOR_SYMBOLS; i++)
        {
            dx[i] = DitherNext(p.noise[0]);
            dy[i] = DitherNext(p.noise[1]);
        }

        for (i = 0; i < count; i++)
        {
            int ea = rec_a[i] - p.y1_prev;
            int eb = rec_b[i] - p.y2h_prev;
            int h1;
            int h2;
            int y1;
            int y2h;
            int y2;
            h1 = p.sym_prev[0] + PredictorAccHi(eb, K1, ea, K0);
            y1 = dx[i] + GainStep(gp, GainInput(gp, h1 - dx[i]));
            h2 = p.sym_prev[1] + PredictorAccHi(ea, K2, eb, K0);
            y2h = dy[i] - (y1 >> 1) + GainStep(gp, GainInput(gp, h2 - dy[i] + (y1 >> 1)));
            y2 = y2h + (y1 >> 1);
            output[2 * i] = y1 - y2;
            output[2 * i + 1] = y2;
            p.sym_prev[0] = rec_a[i];
            p.sym_prev[1] = rec_b[i];
            p.y1_prev = y1;
            p.y2h_prev = y2h;
        }
    }

    private readonly Window<int> _ditherX = new int[MQA_PREDICTOR_SYMBOLS];
    private readonly Window<int> _ditherY = new int[MQA_PREDICTOR_SYMBOLS];
}
