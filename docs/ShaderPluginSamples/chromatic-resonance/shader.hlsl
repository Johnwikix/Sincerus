// Ported from https://www.shadertoy.com/view/4tf3zn
// Original author: Philippe Desgranges (CC BY-NC-SA 3.0)

static const float CR_PI = 3.14159265359f;
static const float CR_PI2 = 6.28318530718f;
static const float CR_MUSIC_REACTION = 0.2f;

// Dave Hoskins - https://www.shadertoy.com/view/4djSRW
float CrN2(float2 p)
{
    p = p - 1456.2346f * floor(p / 1456.2346f);
    float3 p3 = frac(float3(p.x, p.y, p.x) * float3(443.897f, 441.423f, 437.195f));
    p3 += dot(p3, float3(p3.y, p3.z, p3.x) + 19.19f);
    return frac((p3.x + p3.y) * p3.z);
}

float CrCosineInterpolate(float y1, float y2, float t)
{
    float mu = (1.0f - cos(t * CR_PI)) * 0.5f;
    return y1 * (1.0f - mu) + y2 * mu;
}

float CrNoise2(float2 uv)
{
    float2 corner = floor(uv);
    float c00 = CrN2(corner + float2(0.0f, 0.0f));
    float c01 = CrN2(corner + float2(0.0f, 1.0f));
    float c11 = CrN2(corner + float2(1.0f, 1.0f));
    float c10 = CrN2(corner + float2(1.0f, 0.0f));
    float2 diff = frac(uv);
    return CrCosineInterpolate(
        CrCosineInterpolate(c00, c10, diff.x),
        CrCosineInterpolate(c01, c11, diff.x),
        diff.y);
}

float CrLineNoise(float x, float t)
{
    return CrNoise2(float2(x * 0.6f, t * 0.2f)) - 0.5f;
}

float CrLine(float2 uv, float t, float scroll)
{
    float ax = abs(uv.x);
    uv.y *= 0.5f + ax * ax * 0.3f;
    uv.x += uTime * scroll;

    float n1 = CrLineNoise(uv.x, t);
    float n2 = CrLineNoise(uv.x + 0.5f, t + 10.0f) * 2.0f;

    float ay = abs(uv.y - n1);
    float lum = smoothstep(0.02f, 0.0f, ay) * 1.5f;
    lum += smoothstep(2.2f, 0.0f, ay) * 0.4f;

    float denom = n2 - n1;
    if (abs(denom) > 1e-6f)
    {
        float r = (uv.y - n1) / denom;
        float h = saturate(1.0f - r);
        if (r > 0.0f)
            lum = max(lum, h * h * 0.7f);
    }
    return lum;
}

float CrRemapTri(float v)
{
    float orig = v * 2.0f - 1.0f;
    v = orig * rsqrt(max(abs(orig), 1e-6f));
    v = max(-1.0f, v);
    return v - sign(orig) + 0.5f;
}

float3 CrScreenSpaceDither(float2 vScreenPos, float t)
{
    float dotValue = dot(float2(131.0f, 312.0f), vScreenPos + t);
    float3 vDither = frac(dotValue.xxx / float3(103.0f, 71.0f, 97.0f));
    float3 remapped = float3(CrRemapTri(vDither.x), CrRemapTri(vDither.y), CrRemapTri(vDither.z));
    return remapped / 64.0f;
}

float4 RenderBackground(float2 fragCoord, float2 resolution)
{
    float2 uv = (2.0f * fragCoord - resolution) / max(resolution.y, 1.0f);
    float musicReaction = saturate(uAudio.w);

    float wave  = musicReaction * CR_MUSIC_REACTION * sin(uTime * 0.2f);
    float wave1 = musicReaction * CR_MUSIC_REACTION * sin(uTime * 0.2f + 0.5f);
    float wave2 = musicReaction * CR_MUSIC_REACTION * sin(uTime * 0.2f + 1.0f);
    float wave3 = musicReaction * CR_MUSIC_REACTION * sin(uTime * 0.2f + 1.5f);
    float wave4 = musicReaction * CR_MUSIC_REACTION * sin(uTime * 0.2f + 2.0f);

    float lum = CrLine(uv * float2(2.0f, 1.0f)  + float2(0.0f,  wave),  uTime * 0.3f,             0.1f)  * 0.6f;
    lum +=      CrLine(uv * float2(1.5f, 0.9f)  + float2(0.33f, wave1), uTime * 0.5f + 45.0f,     0.15f) * 0.5f;
    lum +=      CrLine(uv * float2(1.3f, 1.2f)  + float2(0.66f, wave2), uTime * 0.4f + 67.3f,     0.2f)  * 0.3f;
    lum +=      CrLine(uv * float2(1.5f, 1.15f) + float2(0.8f,  wave3), uTime * 0.77f + 1235.45f, 0.23f) * 0.43f;
    lum +=      CrLine(uv * float2(1.5f, 1.15f) + float2(0.8f,  wave4), uTime * 0.77f + 456.45f,  0.3f)  * 0.25f;

    float ax = abs(uv.x);
    lum += ax * ax * 0.05f;

    float p = uv.x * 0.2f + uTime * 0.1f;
    float t = 0.5f + 0.5f * sin(p * CR_PI2);
    float3 hue = lerp(lerp(uColor1, uColor2, t), lerp(uColor3, uColor4, t), t);

    const float thres = 0.45f;
    bool isDark = uIsDark > 0.5f;
    float floorAmt = isDark ? 0.0f : 0.5f;
    float brightCap = isDark ? 0.45f : 1.0f;

    float3 col;
    if (lum < thres)
    {
        col = hue * (floorAmt + ((1.0f - floorAmt) * lum / thres));
    }
    else
    {
        float lumPast = (lum - thres) * brightCap;
        col = 1.0f.xxx - ((1.0f - lumPast).xxx * (1.0f.xxx - hue));
    }

    float crest = saturate((lum - 0.35f) * 1.6f) * 0.84f;
    float3 output = uHdrWhite > 0.0f
        ? SincerusHdrBackground(col, crest)
        : saturate(col + CrScreenSpaceDither(fragCoord, uTime));
    return float4(output, 1.0f);
}
