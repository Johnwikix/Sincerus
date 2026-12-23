float2 RotateUv(float2 uv, float angle)
{
    float2 p = uv - 0.5;
    float s = sin(angle);
    float c = cos(angle);
    return float2(p.x * c - p.y * s, p.x * s + p.y * c) + 0.5;
}

float4 RenderBackground(float2 fragCoord, float2 resolution)
{
    float2 uv = fragCoord / resolution;
    float angle = uTime * p_spinSpeed * 0.18;

    float2 uvA = RotateUv(uv, angle);
    float2 uvB = RotateUv(uv, -angle * 0.65 + 1.1);

    float3 colA = SampleCover(uvA * 0.85 + 0.075).rgb;
    float3 colB = SampleCover(uvB * 0.75 + 0.125).rgb;
    float3 col = lerp(colA, colB, 0.45);

    if (uIsDark > 0.5)
        col *= 0.62;
    else
        col = lerp(col, float3(0.96, 0.96, 0.98), 0.35);

    col += SincerusDither(fragCoord);
    return float4(saturate(col), 1.0);
}
