using System;
using System.Collections.Generic;

namespace WinUIMusicPlayer.Model
{
    /// <summary>
    /// 单个均衡器频段：增益和 Q 值均参与播放端滤波器计算。
    /// </summary>
    public sealed class EqBand
    {
        internal const double PointSpacingHz = 0.05;
        internal static bool SameFrequency(double a, double b) => Math.Abs(a - b) < PointSpacingHz - 1e-9;

        public BassPlayerIpc.Shared.EqPoint ToPoint() => new((float)FrequencyHz, (float)GainDb, (float)Q);
        public double FrequencyHz { get; set; }
        public double GainDb { get; set; }
        public double Q { get; set; } = EqPreset.DefaultQ;
    }

    /// <summary>
    /// 均衡器预设：内置预设、自定义预设、导入/导出文件共用的数据结构（带版本号）。
    /// </summary>
    public sealed class EqPreset
    {
        public const int CurrentVersion = 2;
        /// <summary>峰值滤波器默认 Q，低频近似一倍频程带宽。</summary>
        public const double DefaultQ = BassPlayerIpc.Shared.EqParameters.DefaultQ;
        public const double MinQ = BassPlayerIpc.Shared.EqParameters.MinQ;
        public const double MaxQ = BassPlayerIpc.Shared.EqParameters.MaxQ;
        public const double MinGainDb = -12;
        public const double MaxGainDb = 12;

        // Files predating the version field use the fixed ten-band format.
        public int Version { get; set; } = 1;
        public string Name { get; set; } = string.Empty;
        public List<EqBand> Bands { get; set; } = new();
    }
}
