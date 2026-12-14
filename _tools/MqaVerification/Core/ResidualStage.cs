// Adapted from audioburro/mqa (MIT), see LICENSE.txt.
namespace MqaVerification.Core;

internal sealed partial class Unfold
{
    // Gain parameters belong to individual records. Sharing their mutable state changes the next block.
    internal sealed class ResidualStage
    {
        internal RangeDecoder coder = new();
        internal ByteRing ring = null!;
        internal Window<ResidualDecoder> ch = Objects<ResidualDecoder>(2);
        internal CarrierClass cls = null!;
        internal GainParams record = new();
        internal uint record_index;
        internal Window<byte> index = new byte[2];
        internal int fresh;
        internal int seek;
        internal int spread;
        internal uint header_bits;
        internal int mode;
        internal int active;
        internal int block_seen;
        internal int reset_request;
        internal int abort_request;
        internal uint counter;
        internal int resync_enable;
        internal uint limit;
        internal int resync;
        internal RangeDecoder digit_coder = new();
        internal ByteRing digit_ring = new();
        internal Window<byte> digit_data = new byte[256];
        internal uint digit_carry;
        internal uint digit_phase;
        internal uint scale_index;
        internal uint kernel_param;
        internal uint shift;
        internal int unsupported;
    }

    private static readonly Window<ushort> mqa_residual_scale_table = new ushort[]
    {
        0, 1, 2, 4, 8, 11, 16, 21,
        25, 32, 35, 41, 45, 51, 57, 64,
        71, 81, 91, 101, 115, 128, 143, 161,
        181, 203, 229, 256, 287, 323, 363, 407,
        457, 512, 575, 645, 725, 813, 913, 1024,
        1149, 1291, 1449, 1625, 1825, 2048, 2299, 2581,
        2897, 3251, 3649, 4096, 4597, 5161, 5793, 6501,
        7299, 8192, 9195, 10321, 11585, 13003, 14597, 16384,
    };

    private static readonly Window<ushort> mqa_residual_level_table = new ushort[] { 256, 304, 362, 431 };

    private static readonly Window<ushort> mqa_residual_rate_table = new ushort[] { 4176, 4256, 4416, 4704 };

    private static readonly GainParams neutral_gain = new GainParams { scale = 2, gain = 0x40000000, shift = 0 };

    private static readonly Window<uint> channel_salt = new uint[] { 0xa1e24bbau, 0xa1e24cbau };

    private void GainFromScale(ref GainParams g, int scale)
    {
        uint k = 0;
        uint m;
        if ((int)g.scale == scale)
            return;
        if (scale <= 0)
        {
            g.scale = 0;
            return;
        }
        g.scale = (uint)scale;
        for (m = (uint)(scale - 1); m >> (int)(k + 1) != 0; k++)
            ;

        g.shift = (int)k;
        g.gain = (int)((((ulong)1) << (int)(32 + k)) / (uint)(2 * scale));
    }

    private void SetPredictorGain(Predictor p, GainParams g)
    {
        p.gain = g;
        p.noise[0].scale = g.scale;
        p.noise[1].scale = g.scale;
    }

    private void ResidualStageInit(ResidualStage s, ByteRing ring, CarrierClass cls)
    {
        uint c;

        s.ring = ring;
        s.cls = cls;
        s.coder.src = ring;
        s.coder.basis = 256;
        s.digit_ring.data = s.digit_data;
        s.digit_ring.size = s.digit_data.Length;
        s.digit_coder.src = s.digit_ring;
        s.digit_coder.basis = 256;
        s.seek = -1;
        s.resync = -1;
        for (c = 0; c < 2; c++)
            ResidualsAttach(s.ch[c], s.coder);
    }

    private void ResidualStageConfigure(ResidualStage s, uint index0, uint index1, int start, Window<byte> part_a, uint a_len)
    {
        s.index[0] = (byte)index0;
        s.index[1] = (byte)index1;
        s.seek = start;
        s.fresh = 1;
        if (s.mode != 0)
            return;
        s.mode = 1;
        if (a_len == 8 && s.counter == 0)
        {
            int k = (int)s.record.scale;
            uint c;
            for (c = 0; c < 2; c++)
            {
                Window<byte> a = part_a + 4 * c;
                s.ch[c].predictor.sym_prev[0] = k * (short)(a[0] | (a[1] << 8));
                s.ch[c].predictor.sym_prev[1] = k * (short)(a[2] | (a[3] << 8));
            }
        }
    }

    private void ResidualStageReset(ResidualStage s)
    {
        uint c;
        uint i;
        s.mode = 0;
        for (c = 0; c < 2; c++)
        {
            s.ch[c].records = s.cls.param[0];
            for (i = 0; i < MQA_RESIDUAL_RECORDS; i++)
                s.ch[c].record[i].gain.scale = 0;

            SetPredictorGain(s.ch[c].predictor, neutral_gain);
        }
    }

    private static readonly Window<ushort> decay = new ushort[] { 0xf000, 0xe100, 0xd2f0, 0xc5c1 };

    private void DecoderInitial(EntropyDecoder d, uint scale2)
    {
        d.level = 0xe6;
        d.level_max = 0xe6;
        d.level_min = 0x39;
        d.level_rate = 0x108f;
        d.variance = 0x10000000;
        d.gain.scale = 0;
        d.scale2 = scale2;
        d.head = 4;
        Clear(d.history, d.history.Length);
        Clear(d.coef, d.coef.Length);
        Clear(d.taps, d.taps.Length);
        Clear(d.pred_a, d.pred_a.Length);
        Clear(d.pred_b, d.pred_b.Length);
        Copy(decay, d.decay, d.decay.Length);
    }

    private void ChannelInitial(ResidualDecoder ch, uint scale2)
    {
        uint i;
        for (i = 0; i < MQA_RESIDUAL_RECORDS; i++)
            DecoderInitial(ch.record[i], scale2);

        ch.predictor.sym_prev[0] = 0;
        ch.predictor.sym_prev[1] = 0;
        ch.predictor.y1_prev = 0;
        ch.predictor.y2h_prev = 0;
    }

    private void FifoPut(ResidualStage s, uint octet)
    {
        ByteRing f = s.digit_ring;
        if (ResidualWindow(s) + 1 >= f.size)
            f.cursor = (f.cursor + 1 >= f.size) ? 0 : f.cursor + 1;
        f.data[f.wpos] = (byte)octet;
        f.wpos = (f.wpos + 1 >= f.size) ? 0 : f.wpos + 1;
    }

    private void PushDigits(ResidualStage s, Window<byte> digits, uint count)
    {
        uint levels = s.cls.levels;
        uint per = s.cls.param[1];
        uint carry = s.digit_carry;
        uint i;
        uint want = s.digit_phase;
        if (per < 2 || count == 0)
            return;
        if (want > 0 && want <= count)
        {
            for (i = 0; i < want; i++)
                carry = carry * levels + digits[i];

            FifoPut(s, carry);
            digits += want;
            count -= want;
        }
        while (count > per - 1)
        {
            carry = 0;
            for (i = 0; i < per; i++)
                carry = carry * levels + digits[i];

            FifoPut(s, carry);
            digits += per;
            count -= per;
        }

        carry = 0;
        for (i = 0; i < count; i++)
            carry = carry * levels + digits[i];

        s.digit_carry = carry;
        s.digit_phase = per - count;
    }

    private void Restart(ResidualStage s, int with_digits, Window<byte> digits)
    {
        uint c;
        ResidualStageReset(s);
        if (IsSet(with_digits))
        {
            uint period = s.cls.param[1];
            int phase = (int)period - 2 * (int)(IsSet(period) ? s.counter % period : 0);
            s.digit_carry = 0;
            s.digit_phase = (uint)((phase <= 0) ? phase + (int)period : phase);
            if (IsSet(s.cls.param[0]) && IsSet(digits))
                PushDigits(s, digits, MQA_RESIDUAL_GROUP);
        }
        for (c = 0; c < 2; c++)
            ChannelInitial(s.ch[c], s.record.scale);
    }

    private int ResidualStageSetup(ResidualStage s, CarrierClass cls, uint scale_index, uint kernel_param, uint shift)
    {
        uint c;
        uint i;
        s.cls = cls;
        s.resync_enable = ClassIndex(cls);
        s.scale_index = scale_index;
        s.record_index = scale_index;
        s.kernel_param = kernel_param;
        s.shift = shift;
        GainFromScale(ref s.record, mqa_residual_scale_table[scale_index & 63]);
        s.digit_coder.basis = (uint)cls.param[2] + 1;
        for (c = 0; c < 2; c++)
        {
            s.ch[c].records = cls.param[0];
            for (i = 0; i < MQA_RESIDUAL_RECORDS; i++)
            {
                s.ch[c].record[i].coder = (i < cls.param[0]) ? s.digit_coder : s.coder;
                s.ch[c].record[i].residual = s.coder;
            }
        }

        s.fresh = 0;
        s.resync = -1;
        s.unsupported = 0;
        return 0;
    }

    private void ResidualStageStart(ResidualStage s, int with_digits, Window<byte> digits)
    {
        s.resync = -1;
        s.active = 1;
        s.digit_ring.cursor = 0;
        s.counter = 0;
        s.digit_ring.wpos = 0;
        Restart(s, with_digits, digits);
    }

    private void ResidualStagePosition(ResidualStage s, uint counter, uint limit, uint resync_mode, int with_digits, Window<byte> digits)
    {
        s.counter = counter;
        s.limit = limit;
        s.resync = (int)(resync_mode & 0xff);
        s.active = 0;
        s.index[0] = 0;
        s.index[1] = 0;
        Restart(s, with_digits, digits);
    }

    private void ResidualStageSync(ResidualStage s, uint position, uint mode)
    {
        if (s.resync >= 0 || !IsSet(s.resync_enable))
            return;
        s.resync = (int)mode;
        s.limit = position;
    }

    private GainParams RecordFor(ResidualStage s, uint index)
    {
        GainParams g = s.record;
        if (index == s.record_index)
            return g;
        if (index == 0)
            g.scale = 0;
        else
            GainFromScale(ref g, mqa_residual_scale_table[index & 63]);
        return g;
    }

    private void Distribute(ResidualStage s)
    {
        GainParams g0 = RecordFor(s, s.index[0]);
        GainParams g1 = RecordFor(s, s.index[1]);
        int both = (s.index[0] == s.record_index && s.index[1] == s.record_index) ? 1 : 0;
        uint c;
        for (c = 0; c < 2; c++)
        {
            s.ch[c].record[0].gain = g0;
            s.ch[c].record[1].gain = g1;
            SetPredictorGain(s.ch[c].predictor, IsSet(both) ? s.record : neutral_gain);
        }

        if (s.seek >= 0)
            s.ring.cursor = (uint)s.seek;
        s.fresh = 0;
    }

    private int ResidualDecoderBlockInit(EntropyDecoder d, uint block, int rate)
    {
        RangeDecoder rc = d.coder;
        int bits = IsSet(block) ? 11 : 7;
        uint low;
        uint v;
        int var;
        int status = 0;
        d.level = 0x200;
        d.level_rate = rate;
        RangeNormalize(rc);
        v = rc.value & ((1u << (int)bits) - 1);
        rc.range >>= bits;
        rc.value >>= bits;
        low = v & 0x7f;
        if (IsSet(block))
        {
            uint hi = v >> 7;
            d.level = mqa_residual_level_table[(0u - hi) & 3] >> (int)((hi + 3) >> 2);
        }
        var = ((int)(((uint)mqa_residual_level_table[low & 3]) << (int)(low >> 2))) >> 8;
        if ((int)low > 0x5b || var >= 2 * d.variance)
            status = (rc == d.residual) ? MQA_RESIDUAL_RESET : MQA_RESIDUAL_ABORT;
        d.variance = var;
        return status;
    }

    private int ChannelBlockInit(ResidualDecoder ch, int rate, uint salt, uint block)
    {
        uint s = salt + block;
        uint i;
        int status = 0;
        ch.predictor.noise[0].state = NrLcgStep(s * s);
        ch.predictor.noise[1].state = NrLcgStep(ch.predictor.noise[0].state);
        for (i = 0; i < ch.records; i++)
        {
            uint r = s + 32 * (i + 1);
            ch.record[i].rng = r * r;
            status |= ResidualDecoderBlockInit(ch.record[i], block, rate);
        }

        return status;
    }

    private RangeDecoder StageCoder(ResidualStage s)
    {
        return s.ch[0].record[0].coder;
    }

    private int BlockHeader(ResidualStage s)
    {
        RangeDecoder rc = StageCoder(s);
        uint v;
        uint block = s.counter >> 12;
        int rate;
        if (rc.range == 0)
        {
            s.unsupported = 1;
            return 0;
        }
        RangeNormalize(rc);
        v = rc.value;
        rc.range >>= 3;
        rc.value >>= 3;
        s.spread = IsSet(v & 4) ? ((int)(s.cls.word & 0xff)) >> 1 : 0;
        s.header_bits = v & 3;
        rate = mqa_residual_rate_table[v & 3];
        return ChannelBlockInit(s.ch[0], rate, channel_salt[0], block) | ChannelBlockInit(s.ch[1], rate, channel_salt[1], block);
    }

    private void BlockStart(ResidualStage s)
    {
        int status;
        s.block_seen = 1;
        s.abort_request = 0;
        s.digit_coder.value = 0;
        s.digit_coder.range = 1;
        if (s.mode == 0)
        {
            if (s.ch[0].records == 0)
                return;
        }
        else
        {
            s.coder.src = s.ring;
            s.coder.value = 0;
            s.coder.range = 1;
            s.reset_request = 0;
            s.mode = 2;
            s.ch[0].records = 2;
            s.ch[1].records = 2;
        }
        status = BlockHeader(s);
        if (IsSet(status & 2))
            s.active = 0;
        else if (IsSet(status))
            ResidualStageReset(s);
    }

    private int ResidualClassLevel(CarrierClass cls, int at)
    {
        int w = (int)(cls.word & 0xff);
        if (IsSet(cls.param[0]))
            return 8 * w - ((4 * w * (int)at) >> 8);
        return 4 * w;
    }

    private uint ResidualWindow(ResidualStage s)
    {
        uint w = s.digit_ring.wpos - s.digit_ring.cursor;
        if (s.digit_ring.wpos < s.digit_ring.cursor)
            w += s.digit_ring.size;
        return w;
    }

    private void SetBounds(ResidualStage s, uint at)
    {
        int basis = ResidualClassLevel(s.cls, (int)at);
        int lo = basis - s.spread;
        int hi = basis + s.spread;
        uint c;
        for (c = 0; c < 2; c++)
        {
            var d = s.ch[c].record;
            d[0].level_max = lo;
            d[0].level_min = (int)(((uint)lo) >> 2);
            d[1].level_max = hi;
            d[1].level_min = (int)(((uint)hi) >> 2);
            if (s.counter == 0)
            {
                d[0].level = lo;
                d[1].level = hi;
            }
        }
    }

    private int ResidualStageGroup(ResidualStage s, uint count, Window<byte> digits, Window<int> p, Window<int> q)
    {
        int status = 0;
        uint at;
        // Even a partial final group advances the FIFO by 64 digits. DecoderGroup
        // already cleared the unused digits. The FIFO level controls entropy bounds.
        if (IsSet(s.cls.param[0]) && IsSet(digits))
            PushDigits(s, digits, 2 * MQA_RESIDUAL_GROUP);
        if ((s.counter & (MQA_RESIDUAL_BLOCK - 1)) == 0)
        {
            if (s.resync >= 0 && s.counter > s.limit)
            {
                uint back = (uint)s.resync;
                if (s.counter != 0)
                {
                    if (IsSet(s.active) && ResidualWindow(s) != back)
                    {
                        s.active = 0;
                        Restart(s, 0, default);
                        status = MQA_RESIDUAL_RESYNC;
                    }
                    s.digit_ring.cursor = (s.digit_ring.wpos >= back) ? s.digit_ring.wpos - back : s.digit_ring.wpos + s.digit_ring.size - back;
                }
                s.active = 1;
                s.resync = -1;
            }
            if (IsSet(s.fresh))
                Distribute(s);
        }
        if (IsSet(s.active))
        {
            at = ResidualWindow(s);
            if ((s.counter & (MQA_RESIDUAL_BLOCK - 1)) == 0)
                BlockStart(s);
            if (IsSet(s.unsupported))
                return MQA_RESIDUAL_UNSUPPORTED;
            SetBounds(s, at);
            ResidualsDecode(s.ch[0], p, count / 2, s.mode == 2 ? 1 : 0);
            ResidualsDecode(s.ch[1], q, count / 2, s.mode == 2 ? 1 : 0);
            if (at < ResidualWindow(s))
            {
                s.active = 0;
                status = MQA_RESIDUAL_WINDOW;
            }
        }
        if (IsSet(s.unsupported))
            return MQA_RESIDUAL_UNSUPPORTED;
        if (IsSet(s.reset_request))
        {
            ResidualStageReset(s);
            status = MQA_RESIDUAL_RESET;
        }
        if (IsSet(s.abort_request))
        {
            s.active = 0;
            status = MQA_RESIDUAL_ABORT;
        }
        if (IsSet(s.abort_request) || !IsSet(s.active))
        {
            Clear(p, MQA_RESIDUAL_GROUP);
            Clear(q, MQA_RESIDUAL_GROUP);
        }

        s.counter += MQA_RESIDUAL_GROUP;
        return status;
    }
}
