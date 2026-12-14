namespace BassPlayerIpc.Shared;

/// <summary>UI、预设和播放端共用的 Q 值范围。</summary>
public static class EqParameters
{
    public const int MaxPoints = 16;
    public static ReadOnlySpan<float> LegacyFrequencies => [32, 64, 125, 250, 500, 1000, 2000, 4000, 8000, 16000];
    public const float DefaultQ = 1f;
    public const double MinQ = 0.1;
    public const double MaxQ = 20;

    public static double NormalizeQ(double q) => double.IsFinite(q) && q > 0
        ? Math.Clamp(q, MinQ, MaxQ) : DefaultQ;
}

/// <summary>One parametric peak. All IPC and playback values use the same precision.</summary>
public readonly record struct EqPoint(float FrequencyHz, float GainDb, float Q)
{
    public bool IsValid => FrequencyHz is >= 20 and <= 20000 && GainDb is >= -12 and <= 12
        && Q is >= (float)EqParameters.MinQ and <= (float)EqParameters.MaxQ;

    public PeakCoefficients Coefficients(int rate) => PeakCoefficients.Create(FrequencyHz, GainDb, Q, rate);

    public static EqPoint[] FromLegacy(ReadOnlySpan<float> gains, ReadOnlySpan<float> q)
    {
        var points = new EqPoint[EqParameters.LegacyFrequencies.Length];
        WriteLegacy(gains, q, points);
        return points;
    }

    public static void WriteLegacy(ReadOnlySpan<float> gains, ReadOnlySpan<float> q, Span<EqPoint> points)
    {
        var frequencies = EqParameters.LegacyFrequencies;
        if (points.Length != frequencies.Length) throw new ArgumentException("Expected one point per legacy frequency.", nameof(points));
        for (int i = 0; i < points.Length; i++)
        {
            float gain = i < gains.Length && float.IsFinite(gains[i]) ? Math.Clamp(gains[i], -12, 12) : 0;
            points[i] = new(frequencies[i], gain, (float)EqParameters.NormalizeQ(i < q.Length ? q[i] : EqParameters.DefaultQ));
        }
    }
}
