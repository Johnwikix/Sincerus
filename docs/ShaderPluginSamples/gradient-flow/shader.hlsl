// Ported from DevWinUI GradientFlowShader (original: https://www.shadertoy.com/view/wdyczG)

static const float GF_PI = 3.14159265f;

float GfSmooth(float a, float b, float t)
{
    float x = saturate((t - a) / (b - a));
    return x * x * (3.0f - 2.0f * x);
}

float2 GfRot(float2 p, float a)
{
    float s = sin(a);
    float c = cos(a);
    return float2(c * p.x - s * p.y, s * p.x + c * p.y);
}

float2 GfHash(float2 p)
{
    p = float2(
        dot(p, float2(2127.1f, 81.17f)),
        dot(p, float2(1269.5f, 283.37f)));
    return frac(sin(p) * 43758.5453f);
}

float GfNoise(float2 p)
{
    float2 i = floor(p);
    float2 f = frac(p);
    float2 u = f * f * (3.0f - 2.0f * f);

    float a = dot(-1.0f + 2.0f * GfHash(i + float2(0.0f, 0.0f)), f - float2(0.0f, 0.0f));
    float b = dot(-1.0f + 2.0f * GfHash(i + float2(1.0f, 0.0f)), f - float2(1.0f, 0.0f));
    float c = dot(-1.0f + 2.0f * GfHash(i + float2(0.0f, 1.0f)), f - float2(0.0f, 1.0f));
    float d = dot(-1.0f + 2.0f * GfHash(i + float2(1.0f, 1.0f)), f - float2(1.0f, 1.0f));

    return 0.5f + 0.5f * lerp(lerp(a, b, u.x), lerp(c, d, u.x), u.y);
}

float GfRemapTri(float v)
{
    float orig = v * 2.0f - 1.0f;
    v = orig * rsqrt(max(abs(orig), 1e-6f));
    v = max(-1.0f, v);
    return v - sign(orig) + 0.5f;
}

float3 GfScreenSpaceDither(float2 vScreenPos, float t)
{
    float dotValue = dot(float2(131.0f, 312.0f), vScreenPos + t);
    float3 vDither = frac(dotValue.xxx / float3(103.0f, 71.0f, 97.0f));
    float3 remapped = float3(GfRemapTri(vDither.x), GfRemapTri(vDither.y), GfRemapTri(vDither.z));
    return remapped / 64.0f;
}

float4 RenderBackground(float2 fragCoord, float2 resolution)
{
    float2 uv = fragCoord / resolution;
    float ratio = resolution.x / max(resolution.y, 1.0f);

    float2 tuv = uv - 0.5f;
    float degree = GfNoise(float2(uTime * 0.1f, tuv.x * tuv.y));

    tuv.y *= 1.0f / max(ratio, 1e-4f);
    float angle = ((degree - 0.5f) * 720.0f + 180.0f) * (GF_PI / 180.0f);
    tuv = GfRot(tuv, angle);
    tuv.y *= ratio;

    float speed = uTime * 2.0f;
    tuv.x += sin(tuv.y * 5.0f + speed) / 30.0f;
    tuv.y += sin(tuv.x * 7.5f + speed) / 15.0f;

    float x = GfRot(tuv, -5.0f * (GF_PI / 180.0f)).x;

    float layer1Mask = GfSmooth(-0.3f, 0.2f, x);
    float layer2Mask = GfSmooth(0.5f, -0.3f, tuv.y);

    float3 layer1 = lerp(uColor1, uColor2, layer1Mask);
    float3 layer2 = lerp(uColor3, uColor4, layer2Mask);
    float3 col = lerp(layer1, layer2, layer2Mask);

    float crest = max(col.x, max(col.y, col.z)) * 0.6f;
    float3 output = uHdrWhite > 0.0f
        ? SincerusHdrBackground(col, crest)
        : saturate(col + GfScreenSpaceDither(fragCoord, uTime));
    return float4(output, 1.0f);
}
