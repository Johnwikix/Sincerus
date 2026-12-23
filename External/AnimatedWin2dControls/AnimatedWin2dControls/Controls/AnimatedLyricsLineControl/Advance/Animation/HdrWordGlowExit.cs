using AnimatedWin2dControls.Interop;
using System;
using System.Numerics;
using Windows.UI;

namespace AnimatedWin2dControls.Controls.AnimatedLyricsLineControl.Advance;

/// <summary>One shared clock for the fully swept HDR ink in a retiring row.</summary>
internal struct HdrWordGlowExit
{
    private double _elapsed;
    private double _duration;
    private double _fullExtraTime;
    private double _lastFinish;
    private double _initialOpacity;
    private double _initialBlur;
    private double _fullRadius;
    private double _gain;
    private double _cutMs;

    internal readonly bool IsActive => _lastFinish > 0 && _elapsed < _lastFinish;

    internal void Start(RenderLyricsLine line, PlaybackHdrColor hdr, Color color, double amount,
        double targetOpacity, double duration, double delay, double cutMs)
    {
        this = default;
        double opacity = line.PlayedPrimaryOpacityTransition.Value;
        if (!hdr.IsEnabled || hdr.Peak <= hdr.White || amount <= 0 || opacity <= 0 || duration <= 0) return;

        // Match PlaybackTextGlow.LightInkWeight without reading a GPU surface on the render thread.
        double luma = Vector3.Dot(hdr.GetRgb(color), new Vector3(.2126f, .7152f, .0722f)) / hdr.White;
        double x = Math.Clamp((luma - .15) / .2, 0, 1);
        double weight = x * x * (3 - 2 * x);
        if (weight == 0) return;

        // All residual highlights spend the same absolute luminance per second. At paper white
        // their slope joins the ordinary sine-out opacity curve. Bound the extra time once per
        // row, even at extreme headroom or if the ordinary opacity would barely change.
        // A short following cue can advance the row again, but must not speed up its ink.
        const double budget = .65;
        _gain = (hdr.Peak / hdr.White - 1) * (amount / 10) * weight;
        double slope = (opacity - targetOpacity) * Math.PI / (2 * duration);
        _fullExtraTime = slope > 0 ? Math.Min(budget, opacity * _gain / slope) : budget;
        _cutMs = cutMs;
        _elapsed = -delay;
        _duration = duration;
        _initialOpacity = opacity;
        _initialBlur = line.BlurAmountTransition.Value;
        _fullRadius = Math.Min(amount, 1);
    }

    internal void Include(double radius)
    {
        if (_fullExtraTime > 0 && radius > 0)
            _lastFinish = Math.Max(_lastFinish, _duration + _fullExtraTime * Math.Min(1, radius / _fullRadius));
    }

    internal bool Advance(TimeSpan elapsed)
    {
        if (_lastFinish <= 0) return false;
        _elapsed += elapsed.TotalSeconds;
        return _elapsed < _lastFinish;
    }

    internal readonly bool WasSwept(RenderLyricsChar character) => character.EndMs <= _cutMs;

    internal readonly double GetStrength(double radius)
        => Math.Max(0, Math.Min(1, radius / _fullRadius) - Math.Max(0, _elapsed) / _fullExtraTime);

    internal readonly bool TryGetInk(RenderLyricsLine line, RenderLyricsGlyphCluster cluster,
        ref double opacity, ref double blur, out double gain)
    {
        gain = 1;
        double radius = cluster.Character.GlowExitStartAmount;
        if (!IsActive || radius <= 0) return false;
        // A later playback tick must not promote a partially swept ligature to fully lit ink.
        int last = cluster.SourceStart + cluster.SourceLength - 1;
        if ((uint)last >= (uint)line.PrimaryRenderChars.Count || !WasSwept(line.PrimaryRenderChars[last])) return false;
        double shift = _fullExtraTime * Math.Min(1, radius / _fullRadius);
        double localTime = _elapsed - shift;
        if (localTime >= _duration) return false;
        if (localTime <= 0)
        {
            gain += _gain * GetStrength(radius);
            opacity = _initialOpacity;
            blur = _initialBlur;
        }
        else
        {
            // Use this frame's actual row endpoints, including any retargeting during a reflow.
            double angle = Math.PI / (2 * _duration);
            double progress = Math.Sin(localTime * angle) / Math.Sin(Math.Min(_elapsed, _duration) * angle);
            opacity = double.Lerp(_initialOpacity, opacity, progress);
            blur = double.Lerp(_initialBlur, blur, progress);
        }
        return true;
    }
}
