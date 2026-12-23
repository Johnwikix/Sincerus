// Test setup adapted from audioburro/mqa tools/spec-vectors.c (MIT), see LICENSE.txt.
namespace MqaVerification.Core;

internal sealed partial class Unfold
{
    internal void CheckStage(string stage, Dictionary<string, uint[]> vectors)
    {
        int[] Input(string name) => Array.ConvertAll(vectors[name], value => unchecked((int)value));
        void Check(string name, long value, int index = 0)
        {
            if (unchecked((uint)value) != vectors[name][index])
                throw new InvalidDataException($"Mismatch in {stage}/{name}[{index}]");
        }
        void Compare(string name, ReadOnlySpan<int> values)
        {
            if (values.Length != vectors[name].Length) throw new InvalidDataException($"Wrong length for {name}");
            for (int i = 0; i < values.Length; i++) Check(name, values[i], i);
        }

        var gain = new GainParams { scale = 203, gain = 0x50b59897, shift = 7 };
        switch (stage)
        {
            case "lcg":
                const uint seed = 0x12345678;
                uint nr = seed;
                uint scrambler = seed;
                for (int i = 0; i < 8; i++)
                {
                    nr = NrLcgStep(nr);
                    scrambler = LcgStep(scrambler);
                    Check("nr_from_0x12345678", nr, i);
                    Check("scrambler_from_0x12345678", scrambler, i);
                }
                Check("jump_1000_from_0x12345678", LcgJump(seed, 1000));
                break;
            case "descrambler":
                var ks = new Descrambler();
                DescramblerInit(ks);
                var bytes = new byte[vectors["bytes_from_fresh_state"].Length];
                uint pos = DescramblerFill(ks, bytes, Input("carrier_a"), Input("carrier_b"), 0, (uint)bytes.Length / 2);
                for (int i = 0; i < bytes.Length; i++) Check("bytes_from_fresh_state", bytes[i], i);
                Check("ring_position_after", pos);
                Check("lcg_a_after", ks.lcg[0]);
                Check("lcg_b_after", ks.lcg[1]);
                DescramblerStart(ks, 0x12340);
                Check("start_0x12340_lcg_a", ks.lcg[0]);
                Check("start_0x12340_lcg_b", ks.lcg[1]);
                Check("start_0x12340_budget", ks.budget);
                Check("start_0x12340_reseeds", ks.reseeds);
                break;
            case "entropy":
                var ring = new ByteRing { data = new byte[256], size = 256 };
                for (int i = 0; i < ring.size; i++) ring.data[i] = (byte)(i * 37 + 11);
                var coder = new RangeDecoder { src = ring, basis = 256, range = 1 };
                var decoder = new EntropyDecoder
                {
                    coder = coder, residual = coder, rng = 0x0badc0de, level = 0x200,
                    level_min = 0x39, level_max = 0xe6, level_rate = 0x108f, variance = 0x10000000,
                    gain = gain, scale2 = gain.scale, head = 4, decay = new ushort[] { 0xf000, 0xe100, 0xd2f0, 0xc5c1 }
                };
                int[] symbols = new int[16];
                EntropyDecode(decoder, symbols, 16, 1);
                Compare("symbols", symbols);
                Check("level_after", decoder.level);
                Check("variance_after", decoder.variance);
                Check("rng_after", decoder.rng);
                Check("coder_range_after", coder.range);
                Check("coder_value_after", coder.value);
                Check("ring_cursor_after", ring.cursor);
                Compare("taps_after", decoder.taps.Span);
                break;
            case "predictor":
                var predictor = new Predictor();
                PredictorInit(predictor, 0x1111, 0x2222, gain);
                int[] residuals = new int[32];
                PredictorRun(predictor, Input("record_a"), Input("record_b"), residuals, 16);
                Compare("residuals", residuals);
                Check("y1_prev_after", predictor.y1_prev);
                Check("y2h_prev_after", predictor.y2h_prev);
                break;
            case "reconstruct" or "recon2":
                int[] a = Input("carrier_a");
                int[] b = Input("carrier_b");
                int[] p = Input("residual_p");
                int[] q = Input("residual_q");
                int[] left = Input("dither_l");
                int[] right = Input("dither_r");
                if (stage == "reconstruct")
                {
                    var state = new ReconState();
                    var coeffs = new ReconCoeffs();
                    ReconInit(state);
                    ReconCoeffsDefault(coeffs);
                    for (int i = 0; i < a.Length; i++)
                        ReconTap(state, gain, coeffs, a[i], b[i], p[i], q[i], new(left, 2 * i), new(right, 2 * i));
                }
                else
                {
                    var state = new Recon2State();
                    Recon2Init(state, 0);
                    Recon2Prime(state, Input("warmup_pairs_a"), Input("warmup_pairs_b"), default, default, 16);
                    Recon2Group(state, gain, a, b, p, q, left, right, (uint)a.Length);
                }
                Compare("output_l", left);
                Compare("output_r", right);
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(stage));
        }
    }
}
