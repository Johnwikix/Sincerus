float4 RenderBackground(float2 fragCoord, float2 resolution)
{
    float2 uv = fragCoord / resolution;
    float t = uTime * p_speed * 0.35;

    float waveA = sin(uv.x * 3.1 + t + uSeed.x + sin(uv.y * 2.2 - t * 0.7) * 0.8) * 0.5 + 0.5;
    float waveB = cos(uv.y * 2.7 - t * 0.6 + uSeed.y + sin(uv.x * 2.0 + t * 0.5) * 0.6) * 0.5 + 0.5;

    float3 top = lerp(uColor1, uColor2, waveA);
    float3 bottom = lerp(uColor3, uColor4, waveB);
    float3 col = lerp(top, bottom, smoothstep(0.0, 1.0, uv.y * 0.8 + waveA * 0.2));

    if (p_softGlow > 0.5)
    {
        float ribbon = exp(-pow(abs(uv.y - (0.48 + 0.18 * sin(uv.x * 4.0 + t))), 2.0) * 14.0);
        col += lerp(uColor2, uColor4, waveB) * ribbon * 0.28;
    }

    if (p_mood > 0.5)
    {
        float luma = dot(col, float3(0.2126, 0.7152, 0.0722));
        col = lerp(luma.xxx, col, 1.28);
    }

    if (uIsDark > 0.5)
        col *= 0.74;
    else
        col = lerp(col, float3(0.95, 0.95, 0.97), 0.18);

    col += SincerusDither(fragCoord);
    return float4(saturate(col), 1.0);
}
