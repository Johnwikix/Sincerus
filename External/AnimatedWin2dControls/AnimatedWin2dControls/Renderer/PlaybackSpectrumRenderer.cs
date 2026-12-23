#nullable enable
using System;
using System.Numerics;
using AnimatedWin2dControls.Controls;
using AnimatedWin2dControls.Impressionist;
using AnimatedWin2dControls.Interop;
using Microsoft.Graphics.Canvas;
using Microsoft.Graphics.Canvas.Brushes;
using Microsoft.Graphics.Canvas.Effects;
using Microsoft.Graphics.Canvas.Geometry;
using Windows.Foundation;
using Windows.Graphics.DirectX;
using Windows.UI;

namespace AnimatedWin2dControls.Renderer;

internal sealed class PlaybackSpectrumRenderer : IDisposable
{
    private const float CrestWidth = 1.5f;
    private const int MaxCurveSamples = PlaybackSpectrumOptions.MaximumCount + 64;

    private readonly PlaybackSpectrumSignal _signal = new();
    private readonly Vector2[] _points = new Vector2[MaxCurveSamples];
    private readonly Vector2[] _anchors = new Vector2[MaxCurveSamples];
    private readonly Vector2[] _normals = new Vector2[MaxCurveSamples];
    private readonly float[] _ringU = new float[MaxCurveSamples];
    private Rect _ring;
    private float _ringRadius;
    private float _ringStep;
    private int _ringCount;
    private int _ringPointCount;
    private bool _ringIsCurve;
    private CanvasDevice? _device;
    private CanvasSolidColorBrush? _brush;
    private CanvasSolidColorBrush? _crestBrush;
    private CanvasSolidColorBrush? _trailBrush;
    private CanvasSolidColorBrush? _ringBaseBrush;
    private CanvasSolidColorBrush? _ringBaseNoGlowBrush;
    private CanvasSolidColorBrush? _glowBrush;
    private CanvasLinearGradientBrush? _edgeCurveBrush;
    private CanvasLinearGradientBrush? _edgeTrailBrush;
    private CanvasLinearGradientBrush? _edgeCrestBrush;
    private CanvasLinearGradientBrush? _edgeBarBrush;
    private Color _color;
    private Vector3 _fadeFrom;
    private Vector3 _fadeTarget;
    private TimeSpan _fadeElapsed;
    private static readonly TimeSpan FadeDuration = TimeSpan.FromMilliseconds(800);
    private bool _adaptive;
    private Color _brushColor;
    private PlaybackHdrColor _brushHdr;
    private bool _brushHdrGlow;
    private bool _brushAdaptive;
    private CanvasRenderTarget? _surface;
    private Size _surfaceSize;
    private float _surfaceDpi;
    private DirectXPixelFormat _surfaceFormat;
    private float _blurAmount;
    private GaussianBlurEffect? _glow;
    private CanvasRenderTarget? _collarSurface;
    private float _collarWidth;
    private float _collarHeight;
    private float _collarRadius;
    private float _collarPad;
    private float _collarBlur;
    private float _collarDpi;
    private DirectXPixelFormat _collarFormat;
    private TintEffect? _collarTint;
    private CanvasSolidColorBrush? _edgeInk;
    private CanvasSolidColorBrush? _edgeCrestInk;
    private bool _brushEdge;
    private bool _brushFading;

    public void Update(PlaybackSpectrumFrame frame, long nowMs, TimeSpan elapsed, PlaybackSpectrumOptions options,
        PaletteResult? palette, bool dark)
    {
        UpdateColor(options, palette, dark, elapsed);
        _signal.Update(frame, nowMs, elapsed, options);
        if (!options.Glow && (_surface is not null || _collarSurface is not null)) ReleaseGlowResources();
    }

    internal bool HasEnergy => _signal.HasEnergy;

    public void Draw(PlaybackCanvasFrame canvas, CanvasDrawContext session, PlaybackSpectrumOptions options,
        Rect artwork, float radius)
    {
        if (!HasEnergy || canvas.Size.Width < 1 || canvas.Size.Height < 1) return;
        if (options.Placement == SpectrumPlacement.AroundArtwork && (artwork.Width < 1 || artwork.Height < 1)) return;
        if (!ReferenceEquals(_device, canvas.Device))
        {
            ReleaseDeviceResources();
            _device = canvas.Device;
        }

        var color = _color;
        if (color.A == 0) return;
        EnsureBrushes(canvas, color, options.Glow && canvas.Hdr.IsEnabled, options.Placement != SpectrumPlacement.AroundArtwork);

        if (options.Placement == SpectrumPlacement.AroundArtwork)
            DrawRing(canvas, session, options, artwork, radius, color);
        else
            DrawEdge(canvas, session, options);
    }

    private void DrawEdgeGeometry(CanvasDrawContext session, CanvasGeometry geometry, CanvasLinearGradientBrush gradient,
        bool crest = false)
    {
        bool fading = _fadeElapsed < FadeDuration;
        using var mask = fading ? session.CreateLayer(gradient) : default;
        ICanvasBrush brush = gradient;
        if (fading) brush = crest ? _edgeCrestInk! : _edgeInk!;
        if (crest)
            session.DrawGeometry(geometry, brush, CrestWidth);
        else
            session.FillGeometry(geometry, brush);
    }

    private void DrawEdge(PlaybackCanvasFrame canvas, CanvasDrawContext session, PlaybackSpectrumOptions options)
    {
        float width = (float)canvas.Size.Width;
        float height = (float)canvas.Size.Height;
        bool bottom = options.Placement == SpectrumPlacement.Bottom;
        float edge = bottom ? height : 0f;
        float direction = bottom ? -1f : 1f;
        float baseExtent = height * .095f;
        float extent = baseExtent * _signal.BreathingScale;
        var levels = _signal.Levels;

        if (options.Style == SpectrumStyle.Bars)
        {
            float step = width / levels.Length;
            float halfWidth = step < 2.5f ? step * .5f : Math.Clamp(step * .34f, .8f, 14f);
            float maxDisplacement = 0f;
            bool anyBar = false;
            using var builder = new CanvasPathBuilder(canvas.Device);
            for (int i = 0; i < levels.Length; i++)
            {
                float length = MathF.Min(height, levels[i] * extent);
                if (length <= .1f) continue;
                anyBar = true;
                maxDisplacement = MathF.Max(maxDisplacement, length);
                AddRoundedBar(builder, new Vector2((i + .5f) * step, edge), Vector2.UnitX,
                    new Vector2(0f, direction), halfWidth, length);
            }
            if (!anyBar) return;

            float gradientSpan = MathF.Max(1f, MathF.Max(baseExtent * .85f, maxDisplacement));
            _edgeBarBrush!.StartPoint = new Vector2(0f, edge);
            _edgeBarBrush.EndPoint = new Vector2(0f, edge + direction * gradientSpan);
            using var geometry = CanvasGeometry.CreatePath(builder);
            if (options.Glow) DrawGlow(canvas, session, options.Placement, geometry, 12f);
            DrawEdgeGeometry(session, geometry, _edgeBarBrush);
            return;
        }

        int sampleCount = Math.Clamp((int)MathF.Ceiling(width / 8f) + 1, Math.Max(64, levels.Length), MaxCurveSamples);

        using var trail = CreateEdgeCurve(canvas, _signal.TrailLevels, sampleCount, bottom, extent, out float maxTrail);
        using var primary = CreateEdgeCurve(canvas, levels, sampleCount, bottom, extent, out float maxPrimary);
        if (primary is not null)
        {
            float crestFadeSpan = MathF.Max(1f, MathF.Min(14f, baseExtent * .30f));
            _edgeCrestBrush!.StartPoint = new Vector2(0f, edge);
            _edgeCrestBrush.EndPoint = new Vector2(0f, edge + direction * crestFadeSpan);
            if (options.Glow)
            {
                // HDR illuminates just the fading open crest. SDR uses the wider filled band.
                if (canvas.Hdr.IsEnabled)
                    DrawGlow(canvas, session, options.Placement, primary, 4.5f, _edgeCrestBrush);
                else
                    DrawGlow(canvas, session, options.Placement, primary, Math.Clamp(baseExtent * .34f, 12f, 22f));
            }
        }

        if (trail is not null)
        {
            float trailSpan = MathF.Max(1f, MathF.Max(baseExtent * .95f, maxTrail));
            _edgeTrailBrush!.StartPoint = new Vector2(0f, edge);
            _edgeTrailBrush.EndPoint = new Vector2(0f, edge + direction * trailSpan);
            DrawEdgeGeometry(session, trail, _edgeTrailBrush);
        }

        if (primary is not null)
        {
            float primarySpan = MathF.Max(1f, MathF.Max(baseExtent * .95f, maxPrimary));
            _edgeCurveBrush!.StartPoint = new Vector2(0f, edge);
            _edgeCurveBrush.EndPoint = new Vector2(0f, edge + direction * primarySpan);
            DrawEdgeGeometry(session, primary, _edgeCurveBrush);
            DrawEdgeGeometry(session, primary, _edgeCrestBrush!, crest: true);
        }
    }

    private CanvasGeometry? CreateEdgeCurve(PlaybackCanvasFrame canvas, ReadOnlySpan<float> levels, int sampleCount,
        bool bottom, float extent, out float peak)
    {
        float width = (float)canvas.Size.Width;
        float height = (float)canvas.Size.Height;
        peak = 0f;
        for (int i = 0; i < sampleCount; i++)
        {
            float u = i / (float)(sampleCount - 1);
            float taper = EdgeTaper(u, .055f);
            float d = MathF.Min(height, SampleCubicBSpline(levels, u * (levels.Length - 1), closed: false) * extent * taper);
            peak = MathF.Max(peak, d);
            _points[i] = new Vector2(u * width, bottom ? height - d : d);
        }

        if (peak <= .05f) return null;
        using var builder = new CanvasPathBuilder(canvas.Device);
        builder.BeginFigure(_points[0]);
        AddSmoothCurve(builder, _points.AsSpan(0, sampleCount), closed: false);
        // Both endpoints lie on the baseline. Direct2D closes it for fills but leaves it open for strokes.
        builder.EndFigure(CanvasFigureLoop.Open);
        return CanvasGeometry.CreatePath(builder);
    }

    private void DrawRing(PlaybackCanvasFrame canvas, CanvasDrawContext session, PlaybackSpectrumOptions options,
        Rect artwork, float radius, Color color)
    {
        float height = (float)canvas.Size.Height;
        float baseExtent = MathF.Min(height * .085f, MathF.Min((float)artwork.Width, (float)artwork.Height) * .22f);
        if (baseExtent < 1f) return;
        float extent = baseExtent * _signal.BreathingScale;
        var levels = _signal.Levels;

        if (options.Style == SpectrumStyle.Bars)
        {
            const float gap = 3f;
            var ring = new Rect(artwork.X - gap, artwork.Y - gap, artwork.Width + 2f * gap, artwork.Height + 2f * gap);
            float ringRadius = Math.Clamp(radius + gap, 0f, MathF.Min((float)ring.Width, (float)ring.Height) * .5f);
            UpdateRingBars(ring, ringRadius, levels.Length);
            float halfWidth = Math.Clamp(_ringStep * .34f, .4f, 12f);
            bool anyBar = false;
            using var builder = new CanvasPathBuilder(canvas.Device);
            for (int i = 0; i < levels.Length; i++)
            {
                float length = levels[i] * extent;
                if (length <= .1f) continue;
                anyBar = true;
                var normal = _normals[i];
                AddRoundedBar(builder, _anchors[i], new Vector2(-normal.Y, normal.X), normal, halfWidth, length);
            }
            if (!anyBar) return;

            using var geometry = CanvasGeometry.CreatePath(builder);
            if (options.Glow) DrawGlow(canvas, session, options.Placement, geometry, 12f);
            session.FillGeometry(geometry, _brush!);
            return;
        }

        // 向封面轮廓内缩 0.75 DIP，消除主封面边缘与频谱之间的暗缝。
        float inset = MathF.Min(.75f, MathF.Min((float)artwork.Width, (float)artwork.Height) * .1f);
        var curveRing = new Rect(artwork.X + inset, artwork.Y + inset,
            Math.Max(1d, artwork.Width - 2d * inset), Math.Max(1d, artwork.Height - 2d * inset));
        float curveRadius = Math.Clamp(radius - inset, 0f, MathF.Min((float)curveRing.Width, (float)curveRing.Height) * .5f);

        UpdateRingCurve(curveRing, curveRadius, Math.Max(64, levels.Length));
        int count = _ringPointCount;
        if (count < 3) return;

        using var inner = CanvasGeometry.CreateRoundedRectangle(canvas.Device,
            (float)curveRing.X, (float)curveRing.Y, (float)curveRing.Width, (float)curveRing.Height, curveRadius, curveRadius);

        var trailLevels = _signal.TrailLevels;
        for (int i = 0; i < count; i++)
        {
            float d = MathF.Max(.15f, SampleCubicBSpline(trailLevels, _ringU[i] * trailLevels.Length, closed: true) * extent);
            _points[i] = _anchors[i] + _normals[i] * d;
        }
        using var trailBuilder = new CanvasPathBuilder(canvas.Device);
        trailBuilder.SetFilledRegionDetermination(CanvasFilledRegionDetermination.Alternate);
        trailBuilder.BeginFigure(_points[0]);
        AddSmoothCurve(trailBuilder, _points.AsSpan(0, count), closed: true);
        trailBuilder.EndFigure(CanvasFigureLoop.Closed);
        trailBuilder.AddGeometry(inner);
        using var trailGeometry = CanvasGeometry.CreatePath(trailBuilder);

        for (int i = 0; i < count; i++)
        {
            float d = MathF.Max(.15f, SampleCubicBSpline(levels, _ringU[i] * levels.Length, closed: true) * extent);
            _points[i] = _anchors[i] + _normals[i] * d;
        }
        using var outerBuilder = new CanvasPathBuilder(canvas.Device);
        outerBuilder.BeginFigure(_points[0]);
        AddSmoothCurve(outerBuilder, _points.AsSpan(0, count), closed: true);
        outerBuilder.EndFigure(CanvasFigureLoop.Closed);
        using var primaryOuterPath = CanvasGeometry.CreatePath(outerBuilder);

        using var primaryBuilder = new CanvasPathBuilder(canvas.Device);
        primaryBuilder.SetFilledRegionDetermination(CanvasFilledRegionDetermination.Alternate);
        primaryBuilder.AddGeometry(primaryOuterPath);
        primaryBuilder.AddGeometry(inner);
        using var primaryGeometry = CanvasGeometry.CreatePath(primaryBuilder);

        if (options.Glow)
        {
            if (canvas.Hdr.IsEnabled)
                DrawGlow(canvas, session, options.Placement, primaryOuterPath, 4.5f, _crestBrush);
            else
                DrawGlow(canvas, session, options.Placement, primaryGeometry, Math.Clamp(baseExtent * .42f, 14f, 26f));
        }

        session.FillGeometry(trailGeometry, _trailBrush!);

        if (options.Glow)
        {
            EnsureCollarSurface(canvas, curveRing, curveRadius, baseExtent);
            _collarTint!.ColorHdr = canvas.Hdr.GetColor(color);
            using (session.CreateLayer(1f, primaryGeometry))
            {
                session.FillGeometry(primaryGeometry, _ringBaseBrush!);
                session.DrawImage(_collarTint, new Vector2((float)curveRing.X - _collarPad, (float)curveRing.Y - _collarPad));
            }
        }
        else
        {
            session.FillGeometry(primaryGeometry, _ringBaseNoGlowBrush!);
        }

        session.DrawGeometry(primaryOuterPath, _crestBrush!, CrestWidth);
    }

    private void UpdateRingCurve(Rect bounds, float radius, int minBandCount)
    {
        float minSide = MathF.Min((float)bounds.Width, (float)bounds.Height);
        radius = Math.Clamp(radius, 0f, minSide * .5f);
        if (_ringIsCurve && _ring == bounds && _ringRadius == radius && _ringCount == minBandCount) return;

        _ring = bounds;
        _ringRadius = radius;
        _ringCount = minBandCount;
        _ringIsCurve = true;

        float straightW = MathF.Max(0f, (float)bounds.Width - 2f * radius);
        float straightH = MathF.Max(0f, (float)bounds.Height - 2f * radius);
        float arc = radius * MathF.PI * .5f;
        float perimeter = 2f * (straightW + straightH) + 4f * arc;
        if (perimeter <= .001f)
        {
            _ringPointCount = 0;
            return;
        }

        float targetStep = Math.Clamp(perimeter / Math.Max(minBandCount * 2, 128), 3f, 10f);
        int halfSegX = straightW > .001f ? Math.Clamp((int)MathF.Ceiling(straightW * .5f / targetStep), 1, 128) : 0;
        int segX = halfSegX * 2;
        int segY = straightH > .001f ? Math.Clamp((int)MathF.Ceiling(straightH / targetStep), 2, 256) : 0;
        int cornerDivs = straightW <= .001f && straightH <= .001f
            ? Math.Clamp((minBandCount + 3) / 4, 14, MaxCurveSamples / 4)
            : 14;

        float left = (float)bounds.X;
        float top = (float)bounds.Y;
        float right = (float)bounds.Right;
        float bottom = (float)bounds.Bottom;
        float cx = left + (float)bounds.Width * .5f;
        float distance = 0f;
        int n = 0;

        // 从底部中点顺时针采样：低频对称聚在顶部开放区，左右声道分居两侧，高频接缝落在底部标题上方。
        if (halfSegX > 0)
        {
            float step = straightW * .5f / halfSegX;
            for (int k = 0; k < halfSegX; k++)
            {
                _anchors[n] = new Vector2(cx - k * step, bottom);
                _normals[n] = Vector2.UnitY;
                _ringU[n] = distance / perimeter;
                n++;
                distance += step;
            }
        }

        var blCenter = new Vector2(left + radius, bottom - radius);
        EmitArc(blCenter, radius, MathF.PI * .5f, cornerDivs, arc, perimeter, ref distance, ref n);

        if (segY > 0)
        {
            float step = straightH / segY;
            for (int k = 0; k < segY; k++)
            {
                _anchors[n] = new Vector2(left, bottom - radius - k * step);
                _normals[n] = -Vector2.UnitX;
                _ringU[n] = distance / perimeter;
                n++;
                distance += step;
            }
        }

        var tlCenter = new Vector2(left + radius, top + radius);
        EmitArc(tlCenter, radius, MathF.PI, cornerDivs, arc, perimeter, ref distance, ref n);

        if (segX > 0)
        {
            float step = straightW / segX;
            for (int k = 0; k < segX; k++)
            {
                _anchors[n] = new Vector2(left + radius + k * step, top);
                _normals[n] = -Vector2.UnitY;
                _ringU[n] = distance / perimeter;
                n++;
                distance += step;
            }
        }

        var trCenter = new Vector2(right - radius, top + radius);
        EmitArc(trCenter, radius, -MathF.PI * .5f, cornerDivs, arc, perimeter, ref distance, ref n);

        if (segY > 0)
        {
            float step = straightH / segY;
            for (int k = 0; k < segY; k++)
            {
                _anchors[n] = new Vector2(right, top + radius + k * step);
                _normals[n] = Vector2.UnitX;
                _ringU[n] = distance / perimeter;
                n++;
                distance += step;
            }
        }

        var brCenter = new Vector2(right - radius, bottom - radius);
        EmitArc(brCenter, radius, 0f, cornerDivs, arc, perimeter, ref distance, ref n);

        if (halfSegX > 0)
        {
            float step = straightW * .5f / halfSegX;
            for (int k = 0; k < halfSegX; k++)
            {
                _anchors[n] = new Vector2(right - radius - k * step, bottom);
                _normals[n] = Vector2.UnitY;
                _ringU[n] = distance / perimeter;
                n++;
                distance += step;
            }
        }

        _ringPointCount = n;
    }

    private void EmitArc(Vector2 center, float radius, float startAngle, int divs, float arc, float perimeter,
        ref float distance, ref int n)
    {
        float angleStep = MathF.PI * .5f / divs;
        float arcStep = arc / divs;
        for (int k = 0; k < divs; k++)
        {
            var (sin, cos) = MathF.SinCos(startAngle + k * angleStep);
            var normal = new Vector2(cos, sin);
            _normals[n] = normal;
            _anchors[n] = center + normal * radius;
            _ringU[n] = distance / perimeter;
            n++;
            distance += arcStep;
        }
    }

    private void UpdateRingBars(Rect bounds, float radius, int count)
    {
        float minSide = MathF.Min((float)bounds.Width, (float)bounds.Height);
        radius = Math.Clamp(radius, 0f, minSide * .5f);
        if (!_ringIsCurve && _ring == bounds && _ringRadius == radius && _ringCount == count) return;

        _ring = bounds;
        _ringRadius = radius;
        _ringCount = count;
        _ringIsCurve = false;

        float width = MathF.Max(0f, (float)bounds.Width - 2f * radius);
        float height = MathF.Max(0f, (float)bounds.Height - 2f * radius);
        float arc = radius * MathF.PI * .5f;
        float perimeter = 2f * (width + height) + 4f * arc;
        _ringStep = perimeter / count;
        if (perimeter <= .001f) return;

        // 起点平移到底边中点，保持与曲线环绕一致的声道与频段分布。
        float startOffset = 1.5f * width + height + 2f * arc;
        for (int i = 0; i < count; i++)
        {
            float distance = ((i + .5f) * _ringStep + startOffset) % perimeter;
            for (int side = 0; side < 4; side++)
            {
                float length = side % 2 == 0 ? width : height;
                var end = side switch
                {
                    0 => new Vector2((float)bounds.Right - radius, (float)bounds.Top + radius),
                    1 => new Vector2((float)bounds.Right - radius, (float)bounds.Bottom - radius),
                    2 => new Vector2((float)bounds.Left + radius, (float)bounds.Bottom - radius),
                    _ => new Vector2((float)bounds.Left + radius, (float)bounds.Top + radius)
                };
                if (distance <= length)
                {
                    var normal = side switch { 0 => -Vector2.UnitY, 1 => Vector2.UnitX, 2 => Vector2.UnitY, _ => -Vector2.UnitX };
                    var tangent = new Vector2(-normal.Y, normal.X);
                    _normals[i] = normal;
                    _anchors[i] = end + normal * radius - tangent * (length - distance);
                    break;
                }
                if (distance <= length + arc || side == 3)
                {
                    float angle = radius <= .001f
                        ? (side - 1) * MathF.PI * .5f
                        : (side - 1) * MathF.PI * .5f + (distance - length) / radius;
                    var (sin, cos) = MathF.SinCos(angle);
                    _normals[i] = new Vector2(cos, sin);
                    _anchors[i] = end + _normals[i] * radius;
                    break;
                }
                distance -= length + arc;
            }
        }
    }

    private static float EdgeTaper(float u, float margin)
    {
        float edgeDist = MathF.Min(u, 1f - u);
        if (edgeDist >= margin) return 1f;
        float t = Math.Clamp(edgeDist / margin, 0f, 1f);
        return t * t * (3f - 2f * t);
    }

    private static float SampleCubicBSpline(ReadOnlySpan<float> values, float position, bool closed)
    {
        int count = values.Length;
        if (count == 0) return 0f;
        if (count == 1) return values[0];

        float scaled = closed ? position - .5f : position;
        int i = (int)MathF.Floor(scaled);
        float t = scaled - i;
        float omt = 1f - t;
        float w0 = omt * omt * omt / 6f;
        float w1 = (3f * t * t * t - 6f * t * t + 4f) / 6f;
        float w2 = (-3f * t * t * t + 3f * t * t + 3f * t + 1f) / 6f;
        float w3 = t * t * t / 6f;

        float v0 = SampleIndex(values, i - 1, closed);
        float v1 = SampleIndex(values, i, closed);
        float v2 = SampleIndex(values, i + 1, closed);
        float v3 = SampleIndex(values, i + 2, closed);
        return v0 * w0 + v1 * w1 + v2 * w2 + v3 * w3;
    }

    private static float SampleIndex(ReadOnlySpan<float> values, int index, bool closed)
    {
        int count = values.Length;
        if (closed)
        {
            int wrapped = index % count;
            return values[wrapped < 0 ? wrapped + count : wrapped];
        }
        return values[Math.Clamp(index, 0, count - 1)];
    }

    private static void AddRoundedBar(CanvasPathBuilder builder, Vector2 baseCenter, Vector2 tangentUnit,
        Vector2 outwardUnit, float halfWidth, float length)
    {
        var baseLeft = baseCenter - tangentUnit * halfWidth;
        var baseRight = baseCenter + tangentUnit * halfWidth;
        if (halfWidth < 1.2f || length < 1.5f)
        {
            var tipRight = baseRight + outwardUnit * length;
            var tipLeft = baseLeft + outwardUnit * length;
            AddQuad(builder, baseLeft, baseRight, tipRight, tipLeft);
            return;
        }

        const float kappa = .5522848f;
        float cornerRadius = MathF.Min(halfWidth, length);
        float straightOut = length - cornerRadius;
        float straightAcross = 2f * (halfWidth - cornerRadius);
        float c = cornerRadius * kappa;

        var rightCornerStart = baseRight + outwardUnit * straightOut;
        var rightTip = baseRight - tangentUnit * cornerRadius + outwardUnit * length;
        var leftTip = baseLeft + tangentUnit * cornerRadius + outwardUnit * length;
        var leftCornerEnd = baseLeft + outwardUnit * straightOut;

        builder.BeginFigure(baseLeft);
        builder.AddLine(baseRight);
        if (straightOut > .01f) builder.AddLine(rightCornerStart);
        builder.AddCubicBezier(
            rightCornerStart + outwardUnit * c,
            rightTip + tangentUnit * c,
            rightTip);
        if (straightAcross > .01f) builder.AddLine(leftTip);
        builder.AddCubicBezier(
            leftTip - tangentUnit * c,
            leftCornerEnd + outwardUnit * c,
            leftCornerEnd);
        if (straightOut > .01f) builder.AddLine(baseLeft);
        builder.EndFigure(CanvasFigureLoop.Closed);
    }

    private static void AddQuad(CanvasPathBuilder builder, Vector2 a, Vector2 b, Vector2 c, Vector2 d)
    {
        builder.BeginFigure(a);
        builder.AddLine(b);
        builder.AddLine(c);
        builder.AddLine(d);
        builder.EndFigure(CanvasFigureLoop.Closed);
    }

    private static void AddSmoothCurve(CanvasPathBuilder builder, ReadOnlySpan<Vector2> points, bool closed)
    {
        int count = points.Length;
        if (count < 2) return;

        const float epsilon = 1e-4f;
        const float minDistSq = epsilon * epsilon;
        int segmentCount = closed ? count : count - 1;

        for (int i = 0; i < segmentCount; i++)
        {
            var p1 = points[i];
            var p2 = points[(i + 1) % count];
            float d12Sq = Vector2.DistanceSquared(p1, p2);
            if (d12Sq <= minDistSq)
            {
                if (!closed && i == segmentCount - 1)
                    builder.AddLine(p2);
                continue;
            }

            float d12 = MathF.Sqrt(MathF.Sqrt(d12Sq));
            var p0 = closed || i > 0 ? points[(i + count - 1) % count] : 2f * p1 - p2;
            var p3 = closed || i + 2 < count ? points[(i + 2) % count] : 2f * p2 - p1;

            float d01Sq = Vector2.DistanceSquared(p0, p1);
            float d01 = d01Sq <= minDistSq ? d12 : MathF.Sqrt(MathF.Sqrt(d01Sq));
            if (d01Sq <= minDistSq) p0 = 2f * p1 - p2;

            float d23Sq = Vector2.DistanceSquared(p2, p3);
            float d23 = d23Sq <= minDistSq ? d12 : MathF.Sqrt(MathF.Sqrt(d23Sq));
            if (d23Sq <= minDistSq) p3 = 2f * p2 - p1;

            var m1 = (d12 * d12 * (p1 - p0) + d01 * d01 * (p2 - p1)) / (d01 * (d01 + d12));
            var m2 = (d12 * d12 * (p3 - p2) + d23 * d23 * (p2 - p1)) / (d23 * (d12 + d23));
            builder.AddCubicBezier(p1 + m1 / 3f, p2 - m2 / 3f, p2);
        }
    }

    private void DrawGlow(PlaybackCanvasFrame frame, CanvasDrawContext session, SpectrumPlacement placement,
        CanvasGeometry geometry, float blurAmount, ICanvasBrush? crestBrush = null)
    {
        var format = frame.Hdr.IsEnabled ? DirectXPixelFormat.R16G16B16A16Float : DirectXPixelFormat.B8G8R8A8UIntNormalized;
        float dpi = MathF.Max(1f, frame.Dpi * .5f);
        var size = frame.Size;
        Vector2 origin = default;
        if (placement != SpectrumPlacement.AroundArtwork)
        {
            // The maximum band height is 9.5% * 1.65 (signal ceiling) * 1.10 (breathing).
            // Keep a quarter of the viewport plus the stroke and AA margin, independent of the current
            // peak. Align to the blur downsampling grid so the bottom edge retains its pixel phase.
            float height = (float)size.Height;
            int trimPixels = (int)(MathF.Max(0f, height * .75f - 8f) * dpi / 96f) & ~15;
            float trim = trimPixels * 96f / dpi;
            size = new Size(size.Width, height - trim);
            if (placement == SpectrumPlacement.Bottom)
                origin.Y = trim;
        }

        if (_surface is null || _surfaceSize != size || _surfaceDpi != dpi || _surfaceFormat != format)
        {
            _glow?.Dispose();
            _glow = null;
            _surface?.Dispose();
            _surface = null;
            _surface = new CanvasRenderTarget(frame.Device, (float)size.Width, (float)size.Height,
                dpi, format, CanvasAlphaMode.Premultiplied);
            _surfaceSize = size;
            _surfaceDpi = dpi;
            _surfaceFormat = format;
        }

        using (var drawing = CanvasDrawingSessionScope.Create(_surface))
        {
            var layer = drawing.Context;
            layer.Clear(default);
            layer.Transform = Matrix3x2.CreateTranslation(-origin);
            if (crestBrush is CanvasLinearGradientBrush gradient)
                DrawEdgeGeometry(layer, geometry, gradient, crest: true);
            else if (crestBrush is not null)
                layer.DrawGeometry(geometry, crestBrush, CrestWidth);
            else
                layer.FillGeometry(geometry, _glowBrush!);
        }

        if (_glow is null)
        {
            // Soft borders extend the halo past the source rectangle, including the trimmed edge.
            _glow = new GaussianBlurEffect
            {
                Source = _surface,
                BlurAmount = blurAmount,
                BorderMode = EffectBorderMode.Soft,
                BufferPrecision = frame.Hdr.IsEnabled ? CanvasBufferPrecision.Precision16Float : null
            };
            _blurAmount = blurAmount;
        }
        else if (_blurAmount != blurAmount)
        {
            _glow.BlurAmount = blurAmount;
            _blurAmount = blurAmount;
        }
        session.DrawImage(_glow, origin);
    }

    private void EnsureCollarSurface(PlaybackCanvasFrame frame, Rect ring, float ringRadius, float baseExtent)
    {
        float width = (float)ring.Width;
        float height = (float)ring.Height;
        float blurAmount = Math.Clamp(baseExtent * .48f, 8f, 34f);
        float pad = MathF.Ceiling(blurAmount * 3f);
        float dpi = MathF.Max(1f, frame.Dpi * .5f);
        var format = frame.Hdr.IsEnabled ? DirectXPixelFormat.R16G16B16A16Float : DirectXPixelFormat.B8G8R8A8UIntNormalized;

        if (_collarSurface is not null && _collarTint is not null
            && MathF.Abs(_collarWidth - width) < .25f
            && MathF.Abs(_collarHeight - height) < .25f
            && MathF.Abs(_collarRadius - ringRadius) < .1f
            && MathF.Abs(_collarBlur - blurAmount) < .25f
            && _collarDpi == dpi
            && _collarFormat == format)
        {
            return;
        }

        _collarTint?.Dispose();
        _collarTint = null;
        _collarSurface?.Dispose();
        _collarSurface = null;

        float surfaceWidth = width + 2f * pad;
        float surfaceHeight = height + 2f * pad;
        _collarSurface = new CanvasRenderTarget(frame.Device, surfaceWidth, surfaceHeight, dpi, format,
            CanvasAlphaMode.Premultiplied);

        using var commands = new CanvasCommandList(frame.Device);
        using (var commandSession = commands.CreateDrawingSession())
        {
            if (frame.Hdr.IsEnabled)
                commandSession.EffectBufferPrecision = CanvasBufferPrecision.Precision16Float;
            commandSession.FillRoundedRectangle(pad, pad, width, height, ringRadius, ringRadius, Color.FromArgb(255, 255, 255, 255));
        }

        using var blur = new GaussianBlurEffect
        {
            Source = commands,
            BlurAmount = blurAmount,
            BorderMode = EffectBorderMode.Soft,
            BufferPrecision = frame.Hdr.IsEnabled ? CanvasBufferPrecision.Precision16Float : null
        };

        using (var drawing = _collarSurface.CreateDrawingSession())
        {
            drawing.Clear(default(Color));
            if (frame.Hdr.IsEnabled)
                drawing.EffectBufferPrecision = CanvasBufferPrecision.Precision16Float;
            drawing.DrawImage(blur);
        }

        _collarWidth = width;
        _collarHeight = height;
        _collarRadius = ringRadius;
        _collarPad = pad;
        _collarBlur = blurAmount;
        _collarDpi = dpi;
        _collarFormat = format;
        // 只缓存白色模糊遮罩，切歌时无需逐帧重建纹理和模糊效果。
        _collarTint = new TintEffect { Source = _collarSurface, ClampOutput = false };
    }

    private void EnsureBrushes(PlaybackCanvasFrame canvas, Color color, bool hdrGlow, bool edge)
    {
        bool fading = _fadeElapsed < FadeDuration;
        bool hdrChanged = _brushHdr != canvas.Hdr || _brushHdrGlow != hdrGlow || _brushAdaptive != _adaptive;
        if (_brush is not null && _brushColor == color && !hdrChanged && _brushEdge == edge && _brushFading == fading
            && (!edge || _edgeBarBrush is not null)) return;
        // 最后一个渐变画笔创建成功才算整组可用，失败后丢弃半成品重试。
        if (!edge || hdrChanged || _brushColor.A != color.A || !fading || _edgeBarBrush is null) DisposeGradientBrushes();

        // Compress display headroom. Bars illuminate a broad area, so use a lower ceiling
        // than the narrow curve. The body, trail and inner artwork collar stay at paper white.
        float gain = hdrGlow ? MathF.Sqrt(canvas.Hdr.Peak / canvas.Hdr.White) : 1f;
        float crestGain = MathF.Min(1.8f, gain);

        UpdateSolidBrush(canvas, ref _brush, color);
        UpdateSolidBrush(canvas, ref _crestBrush, ScaleAlpha(color, .76f), crestGain);
        UpdateSolidBrush(canvas, ref _trailBrush, ScaleAlpha(color, .16f));
        UpdateSolidBrush(canvas, ref _ringBaseBrush, ScaleAlpha(color, .15f));
        UpdateSolidBrush(canvas, ref _ringBaseNoGlowBrush, ScaleAlpha(color, .26f));
        UpdateSolidBrush(canvas, ref _glowBrush, ScaleAlpha(color, .56f), MathF.Min(1.4f, gain));

        // 渐变色标不可修改。过渡期间复用其透明度曲线，只更新纯色画笔。
        if (edge && fading)
        {
            var opaque = Color.FromArgb(255, color.R, color.G, color.B);
            UpdateSolidBrush(canvas, ref _edgeInk, opaque);
            UpdateSolidBrush(canvas, ref _edgeCrestInk, opaque, crestGain);
        }

        _brushEdge = edge;
        _brushFading = fading;
        _brushColor = color;
        _brushHdr = canvas.Hdr;
        _brushHdrGlow = hdrGlow;
        _brushAdaptive = _adaptive;
        if (!edge || _edgeBarBrush is not null) return;

        // 自适应渐变与过渡中的纯色画笔需使用相同的 HDR 范围，即使未开启辉光。
        bool preserveHdr = hdrGlow || _adaptive;
        _edgeCurveBrush = CreateGradientBrush(canvas.Device, canvas.Hdr, color, preserveHdr,
            [(0f, .62f), (.38f, .34f), (.76f, .12f), (1f, .02f)]);
        _edgeTrailBrush = CreateGradientBrush(canvas.Device, canvas.Hdr, color, preserveHdr,
            [(0f, .24f), (.48f, .10f), (1f, .01f)]);
        _edgeCrestBrush = CreateGradientBrush(canvas.Device, canvas.Hdr, color, preserveHdr,
            [(0f, 0f), (.18f, .78f), (1f, .86f)], crestGain);
        _edgeBarBrush = CreateGradientBrush(canvas.Device, canvas.Hdr, color, preserveHdr,
            [(0f, 1f), (.62f, .80f), (1f, .48f)]);
    }

    private static void UpdateSolidBrush(PlaybackCanvasFrame canvas, ref CanvasSolidColorBrush? brush, Color color,
        float gain = 1f)
    {
        brush ??= new CanvasSolidColorBrush(canvas.Device, color);
        if (canvas.Hdr.IsEnabled) brush.ColorHdr = new Vector4(canvas.Hdr.GetRgb(color) * gain, color.A / 255f);
        else brush.Color = color;
    }

    private static CanvasLinearGradientBrush CreateGradientBrush(CanvasDevice device, PlaybackHdrColor hdr, Color color,
        bool preserveHdr, ReadOnlySpan<(float Position, float Alpha)> stops, float gain = 1f)
    {
        if (hdr.IsEnabled)
        {
            var rgb = hdr.GetRgb(color) * gain;
            float baseAlpha = color.A / 255f;
            var hdrStops = new CanvasGradientStopHdr[stops.Length];
            for (int i = 0; i < stops.Length; i++)
                hdrStops[i] = new CanvasGradientStopHdr
                {
                    Position = stops[i].Position,
                    Color = new Vector4(rgb, baseAlpha * stops[i].Alpha)
                };
            // Default gradient interpolation clips channels above 1, which makes the
            // illuminated outline and even translucent white fills darken a bright backdrop.
            return preserveHdr
                ? CanvasLinearGradientBrush.CreateHdr(device, hdrStops, CanvasEdgeBehavior.Clamp,
                    CanvasAlphaMode.Straight, CanvasColorSpace.ScRgb, CanvasColorSpace.ScRgb,
                    CanvasBufferPrecision.Precision16Float)
                : CanvasLinearGradientBrush.CreateHdr(device, hdrStops);
        }

        var sdrStops = new CanvasGradientStop[stops.Length];
        for (int i = 0; i < stops.Length; i++)
            sdrStops[i] = new CanvasGradientStop
            {
                Position = stops[i].Position,
                Color = ScaleAlpha(color, stops[i].Alpha)
            };
        return new CanvasLinearGradientBrush(device, sdrStops);
    }

    private static Color ScaleAlpha(Color color, float factor)
        => Color.FromArgb((byte)Math.Clamp(MathF.Round(color.A * factor), 0f, 255f), color.R, color.G, color.B);

    private void UpdateColor(PlaybackSpectrumOptions options, PaletteResult? palette, bool dark, TimeSpan elapsed)
    {
        var target = ResolveColor(options, palette, dark);
        bool adaptive = options.ColorMode == SpectrumColorMode.AdaptiveColor;
        var rgb = new Vector3(target.R, target.G, target.B);
        if (!adaptive || !_adaptive)
        {
            _adaptive = adaptive;
            _fadeTarget = rgb;
            _fadeElapsed = FadeDuration;
            _color = target;
            return;
        }

        // 快速切歌时从当前可见颜色接续；透明度仍直接跟随设置。
        if (_fadeTarget != rgb)
        {
            _fadeFrom = new Vector3(_color.R, _color.G, _color.B);
            _fadeTarget = rgb;
            _fadeElapsed = TimeSpan.Zero;
        }
        else if (_fadeElapsed < FadeDuration)
        {
            _fadeElapsed += elapsed;
        }

        if (_fadeElapsed >= FadeDuration)
        {
            _color = target;
            return;
        }

        float t = (float)(_fadeElapsed / FadeDuration);
        var mixed = Vector3.Lerp(_fadeFrom, rgb, t * t * (3f - 2f * t));
        _color = Color.FromArgb(target.A, (byte)MathF.Round(mixed.X), (byte)MathF.Round(mixed.Y), (byte)MathF.Round(mixed.Z));
    }

    private static Color ResolveColor(PlaybackSpectrumOptions options, PaletteResult? palette, bool dark)
    {
        if (options.ColorMode == SpectrumColorMode.Custom)
        {
            uint argb = options.CustomArgb;
            return Color.FromArgb((byte)((argb >> 24) * options.Opacity / 100), (byte)(argb >> 16), (byte)(argb >> 8), (byte)argb);
        }

        var contrast = new Vector3(dark ? 255 : 24);
        var rgb = palette is null
            ? contrast
            : Vector3.Lerp(palette.ThemeColor.Color, contrast,
                options.ColorMode == SpectrumColorMode.AdaptiveColor ? (dark ? .40f : .45f) : .65f);
        if (options.ColorMode == SpectrumColorMode.AdaptiveGray)
            rgb = new Vector3(Vector3.Dot(rgb, new(.2126f, .7152f, .0722f)));
        rgb = Vector3.Clamp(rgb, Vector3.Zero, new(255));
        return Color.FromArgb((byte)(options.Opacity * 255 / 100), (byte)rgb.X, (byte)rgb.Y, (byte)rgb.Z);
    }

    private void ReleaseGlowResources()
    {
        _glow?.Dispose();
        _glow = null;
        _surface?.Dispose();
        _surface = null;
        _surfaceSize = default;
        _surfaceDpi = 0f;
        _surfaceFormat = default;
        _blurAmount = 0f;
        _collarTint?.Dispose();
        _collarTint = null;
        _collarSurface?.Dispose();
        _collarSurface = null;
        _collarWidth = 0;
        _collarHeight = 0;
        _collarRadius = 0;
        _collarPad = 0;
        _collarBlur = 0;
        _collarDpi = 0;
        _collarFormat = default;
    }

    private void DisposeGradientBrushes()
    {
        _edgeCurveBrush?.Dispose();
        _edgeCurveBrush = null;
        _edgeTrailBrush?.Dispose();
        _edgeTrailBrush = null;
        _edgeCrestBrush?.Dispose();
        _edgeCrestBrush = null;
        _edgeBarBrush?.Dispose();
        _edgeBarBrush = null;
    }

    public void ReleaseDeviceResources()
    {
        ReleaseGlowResources();
        DisposeGradientBrushes();
        _edgeInk?.Dispose();
        _edgeInk = null;
        _edgeCrestInk?.Dispose();
        _edgeCrestInk = null;
        _brush?.Dispose();
        _brush = null;
        _crestBrush?.Dispose();
        _crestBrush = null;
        _trailBrush?.Dispose();
        _trailBrush = null;
        _ringBaseBrush?.Dispose();
        _ringBaseBrush = null;
        _ringBaseNoGlowBrush?.Dispose();
        _ringBaseNoGlowBrush = null;
        _glowBrush?.Dispose();
        _glowBrush = null;
        _brushColor = default;
        _brushHdr = default;
        _device = null;
    }

    public void Dispose() => ReleaseDeviceResources();
}
