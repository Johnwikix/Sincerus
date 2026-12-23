using AnimatedWin2dControls.Controls.AnimatedLyricsLineControl.Advance;
using Microsoft.Graphics.Canvas.Effects;
using System;
using System.Numerics;
using Windows.Foundation;

namespace AnimatedWin2dControls.Controls.AnimatedLyricsLineControl;

public sealed partial class LyricsRenderCoordinator
{
    private Transform3DEffect? _lyricsPerspectiveEffect;
    private Matrix4x4 _lyricsProjection = Matrix4x4.Identity;
    private Matrix4x4 _inverseLyricsProjection = Matrix4x4.Identity;
    private bool _hasInverseLyricsProjection = true;
    private Vector3 _automaticTilt;
    private bool _hasExternalParallaxInput;
    private Vector2? _externalParallaxPointer;
    private Matrix4x4? _playbackSpatialProjection;
    private bool _usedPlaybackSpatialProjection;
    private int _fanAnimationVersion;
    private static readonly Func<double, double, double, double> s_fanFocusInterpolator =
        EasingHelper.GetInterpolatorByEasingType<double>(EasingType.Sine, EaseMode.Out);

    internal void SetPlaybackSpatialProjection(Matrix4x4? projection)
    {
        lock (_pendingGate)
            _playbackSpatialProjection = projection;
    }

    internal Matrix4x4? GetPlaybackSpatialProjection()
    {
        lock (_pendingGate)
            return _playbackSpatialProjection;
    }

    internal void SetLyricsParallaxPointer(Vector2? normalizedPosition)
    {
        lock (_pendingGate)
        {
            _hasExternalParallaxInput = true;
            _externalParallaxPointer = normalizedPosition;
        }
    }

    private Vector2? GetLyricsParallaxPointer()
    {
        lock (_pendingGate)
        {
            if (_hasExternalParallaxInput) return _externalParallaxPointer;
        }

        if (!_isPointerOnSurface || !IsPointerInLyricsRegion(_lastMousePos)) return null;

        return new Vector2((float)((_lastMousePos.X - RegionX) / RegionW * 2 - 1),
            (float)((_lastMousePos.Y - RegionY) / RegionH * 2 - 1));
    }

    private bool HasTransformedLyrics => _cachedIsFanLyricsEnabled || _cachedIs3DLyricsEnabled || !_lyricsProjection.IsIdentity;

    private Rect GetLyricsPaintBounds(Rect layout)
    {
        // The text column sets wrapping and hit testing. Effects can paint into
        // the available surface even when the lyric plane has no transform.
        bool allowOverhang = HasTransformedLyrics || _cachedGlowAmount > 0
            || _cachedLyricsBlurAmount > 0 || _cachedCharScaleAmount > 100;
        if (!allowOverhang) return layout;
        if (LyricsViewport.Width > 0 && LyricsViewport.Height > 0) return LyricsViewport;

        var host = HostSize;
        return host.Width > 0 && host.Height > 0
            ? new Rect(0, 0, host.Width, host.Height)
            : layout;
    }

    private Rect GetLyricsSourceBounds(Rect layout, Rect viewport)
    {
        // A combined tilt can bring glyphs rotated beyond the window's side
        // back into view. Keep that source overhang in the command list only.
        double overhang = !_lyricsProjection.IsIdentity && _cachedIsFanLyricsEnabled
            ? Math.Max(layout.Width, layout.Height)
            : 0;
        return new Rect(viewport.X - overhang, layout.Y, viewport.Width + 2 * overhang, layout.Height);
    }

    private static bool Contains(Rect bounds, Point point)
        => point.X >= bounds.Left && point.X < bounds.Right && point.Y >= bounds.Top && point.Y < bounds.Bottom;

    private bool UpdateLyricsProjection(TimeSpan elapsedTime)
    {
        var projection = Matrix4x4.Identity;
        if (_cachedIs3DLyricsEnabled && RegionW > 0 && RegionH > 0)
        {
            Vector3 angles;
            float depth;
            if (_cachedIsAuto3DLyricsEnabled)
            {
                var pointer = GetLyricsParallaxPointer();
                var target = pointer is { } position
                    ? new Vector3(position.Y * 10, -position.X * 10, 0)
                    : Vector3.Zero;
                float amount = 1 - MathF.Pow(0.85f, (float)elapsedTime.TotalSeconds * 60);
                _automaticTilt = Vector3.DistanceSquared(_automaticTilt, target) < 0.0001f
                    ? target
                    : Vector3.Lerp(_automaticTilt, target, amount);
                angles = _automaticTilt;
                depth = 800;
            }
            else
            {
                _automaticTilt = Vector3.Zero;
                angles = new Vector3(_cachedLyrics3DXAngle, _cachedLyrics3DYAngle, _cachedLyrics3DZAngle);
                depth = _cachedLyrics3DDepth;
            }

            var pivot = new Vector2((float)(RegionX + RegionW / 2),
                (float)(RegionY + RegionH * _cachedPlayingLineTopOffset));
            projection = LyricsViewportTransform.CreatePerspective(pivot, angles, depth);
        }
        else
        {
            _automaticTilt = Vector3.Zero;
        }

        return SetLyricsProjection(projection);
    }

    private bool SetLyricsProjection(Matrix4x4 projection)
    {
        if (projection == _lyricsProjection) return false;
        _lyricsProjection = projection;
        _hasInverseLyricsProjection = LyricsViewportTransform.TryInvertPerspective(projection, out _inverseLyricsProjection);
        return true;
    }

    private void ReleaseLyricsPerspective()
    {
        _lyricsPerspectiveEffect?.Dispose();
        _lyricsPerspectiveEffect = null;
    }

    private (int Start, int End) CalculateVisibleLyricsRange(double scroll, double height, double anchor)
    {
        double top = 0;
        double bottom = height;
        if (_cachedIsFanLyricsEnabled)
        {
            // The lyric plane keeps its original height. Include rows whose
            // rotated bounds can reach it from above or below.
            double fanOverhang = RegionW * 1.5;
            top -= fanOverhang;
            bottom += fanOverhang;
        }

        return LyricsLayoutManager.CalculateVisibleRange(_renderLines, scroll, height * anchor - top, 0,
            bottom - top, 0, UsesLineScroll, _mouseYScrollTransition.Value);
    }

    private void UpdateFanAngles(int first, int last, double height, double anchor, LyricScrollTiming? timing,
        TimeSpan elapsedTime, bool jump)
    {
        _fanAnimationVersion++;
        if ((uint)_currentLineIndex >= (uint)_renderLines.Count) return;

        var playing = _renderLines[_currentLineIndex];
        for (int index = first; index <= last; index++)
        {
            var line = _renderLines[index];
            if (line.PrimaryTextLayout is null) continue;
            double distance = line.TopLeftPosition.Y - playing.TopLeftPosition.Y;
            bool isFocused = index == _currentLineIndex;
            double target = isFocused || _userScrolling ? 0
                : LyricsViewportTransform.GetFanAngle(_cachedFanLyricsAngle, distance,
                    height * (index < _currentLineIndex ? anchor : 1 - anchor));
            var transition = line.FanAngleTransition ??= new(0, _canvasYScrollTransition.Interpolator);
            if (jump || line.FanAngleAnimationVersion != _fanAnimationVersion - 1)
            {
                transition.JumpTo(target);
            }
            else if (target != line.FanAngleTarget || (isFocused && _lastCurrentLineIndex != _currentLineIndex))
            {
                // The active keyframe can still be a hold at the starting angle.
                // Retarget only when the requested destination has changed.
                var (duration, delay) = timing?.GetLineTiming(index)
                    ?? (_canvasYScrollTransition.DurationSeconds, 0);
                if (isFocused)
                {
                    // Start from the rendered angle now. A separate wave hold
                    // would keep the new row tilted after playback has moved on.
                    double settleSeconds = Math.Clamp(duration, 0.12, 0.24);
                    if (index + 1 < _renderLines.Count)
                    {
                        double interval = (_renderLines[index + 1].StartMs - line.StartMs) / 1000.0;
                        if (interval > 0)
                            settleSeconds = Math.Min(settleSeconds, Math.Max(0.08, interval * 0.85));
                    }
                    transition.SetDuration(settleSeconds);
                    transition.SetDelay(0);
                    transition.SetInterpolator(s_fanFocusInterpolator);
                }
                else
                {
                    transition.SetDuration(duration);
                    transition.SetDelay(delay);
                    transition.SetInterpolator(_canvasYScrollTransition.Interpolator);
                }
                if (target == transition.Value)
                    transition.JumpTo(target);
                else
                    transition.Start(target);
            }

            line.FanAngleTarget = target;
            transition.Update(elapsedTime);
            line.FanAngleAnimationVersion = _fanAnimationVersion;
        }
    }

    private Matrix3x2 CreateLineTransform(RenderLyricsLine line, double regionX, double lineY, double regionWidth)
        => CreateLineTransform(line, regionX, lineY, regionWidth, _cachedIsFanLyricsEnabled, _cachedFanLyricsAngle < 0);

    private static Matrix3x2 CreateLineTransform(RenderLyricsLine line, double regionX, double lineY, double regionWidth,
        bool fan, bool opensLeft)
    {
        float angle = fan ? (float)(line.FanAngleTransition?.Value ?? 0) : 0;
        return LyricsViewportTransform.CreateLine(line.CenterPosition, (float)line.ScaleTransition.Value,
            angle, (float)regionWidth, opensLeft, new Vector2((float)regionX, (float)lineY));
    }

    // Measure replaces native layouts, but the arranged row rectangles, animation values
    // and inverse projection stay untouched until UpdateCore can present the next frame.
    private readonly record struct HitTestFrame(Rect Layout, Rect Viewport, Rect Source, Size Surface,
        double Anchor, double Scroll, bool LineScroll, bool Transformed, bool Fan, bool OpensLeft);
    private HitTestFrame _transparentFrame;

    internal void ClearTransparentFrame() => _transparentFrame = default;

    private HitTestFrame GetHitTestFrame(Rect layout, Rect viewport, Rect source, double anchor, double scroll) =>
        new(layout, viewport, source, new Size(LyricsViewport.Width, LyricsViewport.Height),
            anchor, UsesLineScroll ? _mouseYScrollTransition.Value : scroll, UsesLineScroll,
            HasTransformedLyrics, _cachedIsFanLyricsEnabled, _cachedFanLyricsAngle < 0);

    private bool TryMapTransparentPoint(ref Point point)
    {
        if (!HasArrangedLyrics || _lyricsOpacity <= 0 || _presentationDetached ||
            TransparentInput is not Microsoft.UI.Xaml.FrameworkElement image) return false;
        double width = image.ActualWidth, height = image.ActualHeight;
        if (width <= 0 || height <= 0) return false;
        // PART_TransparentCanvas uses Stretch=Fill while the old image spans the new slot.
        var size = _transparentFrame.Surface;
        point = new Point(point.X * size.Width / width, point.Y * size.Height / height);
        return true;
    }

    private int FindHoveredLyricsLine(Point pointer, double combinedScroll, double height, double anchor)
    {
        var layout = new Rect(RegionX, RegionY, RegionW, height);
        if (!HasTransformedLyrics)
            return FindFlatLine(pointer, layout, anchor, UsesLineScroll ? _mouseYScrollTransition.Value : combinedScroll,
                UsesLineScroll);

        var viewport = GetLyricsPaintBounds(layout);
        var frame = GetHitTestFrame(layout, viewport, GetLyricsSourceBounds(layout, viewport), anchor, combinedScroll);
        return FindVisibleLine(pointer, frame);
    }

    private int FindFlatLine(Point pointer, Rect layout, double anchor, double scroll, bool lineScroll)
    {
        if (!Contains(layout, pointer)) return -1;
        var local = new Point(pointer.X - layout.X, pointer.Y - layout.Y);
        return LyricsLayoutManager.FindMouseHoverLineIndex(_renderLines, true, local, scroll,
            layout.Height, anchor, lineScroll, scroll);
    }

    private int FindVisibleLine(Point pointer, in HitTestFrame frame)
    {
        if (!frame.Transformed)
            return FindFlatLine(pointer, frame.Layout, frame.Anchor, frame.Scroll, frame.LineScroll);
        if (!_hasInverseLyricsProjection || _cachedVisibleStart < 0 || !Contains(frame.Viewport, pointer)) return -1;

        var location = new Vector2((float)pointer.X, (float)pointer.Y);
        if (!LyricsViewportTransform.TryProject(location, _inverseLyricsProjection, out var source)
            || !Contains(frame.Source, new Point(source.X, source.Y)))
            return -1;

        int first = Math.Max(0, _cachedVisibleStart - 3);
        int last = Math.Min(_renderLines.Count - 1, _cachedVisibleEnd + 3);
        double origin = frame.Layout.Y + frame.Layout.Height * frame.Anchor + frame.Scroll;
        for (int index = last; index >= first; index--)
        {
            var line = _renderLines[index];
            if (line.BottomRightPosition.X <= line.TopLeftPosition.X) continue;
            double lineY = origin + (frame.LineScroll ? line.ScrollMotion.Value : 0);
            var transform = CreateLineTransform(line, frame.Layout.X, lineY, frame.Layout.Width, frame.Fan, frame.OpensLeft);
            if (!Matrix3x2.Invert(transform, out var inverse)) continue;
            var point = Vector2.Transform(source, inverse);
            if (point.X >= line.TopLeftPosition.X && point.X <= line.BottomRightPosition.X
                && point.Y >= line.TopLeftPosition.Y && point.Y <= line.BottomRightPosition.Y)
                return index;
        }
        return -1;
    }
}
