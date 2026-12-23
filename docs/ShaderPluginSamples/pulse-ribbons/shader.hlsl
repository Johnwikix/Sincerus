float4 RenderBackground(float2 fragCoord, float2 resolution)
{
    float2 uv = fragCoord / resolution;
    float bass = uAudio.x * p_reactivity;
    float mid = uAudio.y * p_reactivity;
    float high = uAudio.z * p_reactivity;

    float t = uTime * 0.45;
    float y1 = 0.50 + 0.16 * sin(uv.x * 3.8 + t) + 0.06 * bass;
    float y2 = 0.52 + 0.20 * cos(uv.x * 2.6 - t * 0.8) - 0.05 * mid;

    float band1 = exp(-abs(uv.y - y1) * (10.0 - min(bass * 3.5, 4.0)));
    float band2 = exp(-abs(uv.y - y2) * 12.0);

    float3 baseCol = lerp(uColor1, uColor3, uv.y) * (uIsDark > 0.5 ? 0.36 : 0.85);
    float3 glowCol = uColor2 * band1 * (0.45 + bass * 0.55)
                   + uColor4 * band2 * (0.35 + mid * 0.45 + high * 0.25);

    float3 srgb = saturate(baseCol + glowCol + SincerusDither(fragCoord));
    float crest = saturate(max(band1, band2) * (0.4 + bass * 0.6));
    return float4(SincerusHdrBackground(srgb, crest), 1.0);
}
