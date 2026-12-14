// Adapted from audioburro/mqa (MIT), see LICENSE.txt.
namespace MqaVerification.Core;

internal sealed partial class Unfold
{
    internal sealed class ResidualDecoder
    {
        internal uint records;
        internal Window<EntropyDecoder> record = Objects<EntropyDecoder>(MQA_RESIDUAL_RECORDS);
        internal Predictor predictor = new();
    }

    private void ResidualsAttach(ResidualDecoder r, RangeDecoder coder)
    {
        int i;
        for (i = 0; i < MQA_RESIDUAL_RECORDS; i++)
        {
            r.record[i].coder = coder;
            r.record[i].residual = coder;
        }
    }

    private void ResidualsDecode(ResidualDecoder r, Window<int> output, uint count, int with_residual)
    {
        var rec = _records;
        uint i;
        for (i = 0; i < MQA_RESIDUAL_RECORDS; i++)
        {
            if (i < r.records)
                EntropyDecode(r.record[i], rec[i], count, with_residual);
            else
                Clear(rec[i], rec[i].Length);
        }

        PredictorRun(r.predictor, rec[0], rec[1], output, count);
    }

    private readonly Window<Window<int>> _records = Rows<int>(MQA_RESIDUAL_RECORDS, MQA_PREDICTOR_SYMBOLS);
}
