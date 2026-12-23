#nullable enable
using AnimatedWin2dControls.Interop;
using Microsoft.Graphics.Canvas;
using Microsoft.Graphics.Canvas.Effects;
using System;
using System.Numerics;
using Windows.Foundation;
using Windows.UI;
using WinRT;

namespace AnimatedWin2dControls.Controls.AnimatedLyricsLineControl.Advance;

public sealed partial class RenderLyricsGlyphCluster
{
    private AlphaMaskEffect? _coloredInk;
    private TintEffect? _strokeTint;
    private TintEffect? _shadowTint;
    private GaussianBlurEffect? _shadow;
    private GaussianBlurEffect? _defocus;
    private ICanvasImage? _defocusSource;
    private TintEffect? _exitInk;
    private bool _useFloatPrecision;
    private Vector4 _strokeColor;
    private Color _shadowColor;
    private float _shadowRadius;

    internal Rect GetSourceInk(Vector2 origin)
        => InkBounds.AddX(origin.X).AddY(origin.Y);

    internal void DrawAnimated(CanvasDrawContext ds, ICanvasImage image, Rect source, Vector2 origin,
        float opacity = 1, IObjectReference? cachedReference = null)
    {
        using var transientReference = cachedReference is null ? new CanvasInterfaceReference<ICanvasImage>(image) : default;
        nint imageAbi = cachedReference?.ThisPtr ?? transientReference.GetAbi();
        double scale = Character.ScaleTransition.Value;
        double offsetY = Character.FloatTransition.Value;
        if (scale == 1 && opacity == 1)
        {
            // Translation alone needs no source rectangle or image remapping. Preserve
            // the rasterized glyph's sampling phase at fractional layout positions.
            ds.DrawImage(imageAbi, new Vector2(0, (float)offsetY));
        }
        else
        {
            double centerX = origin.X + LayoutBounds.X + LayoutBounds.Width / 2;
            double centerY = origin.Y + LayoutBounds.Y + LayoutBounds.Height / 2;
            var destination = new Rect(
                centerX + (source.X - centerX) * scale,
                centerY + (source.Y - centerY) * scale + offsetY,
                source.Width * scale, source.Height * scale);
            if (opacity == 1)
                ds.DrawImage(imageAbi, destination, source);
            else
                ds.DrawImage(imageAbi, destination, source, opacity);
        }
        GC.KeepAlive(cachedReference);
        GC.KeepAlive(image);
    }

    internal AlphaMaskEffect PrepareColoredInk(RenderLyricsRegion region)
        => _coloredInk ??= new AlphaMaskEffect { AlphaMask = FillMask, Source = region.FillComposite };

    internal AlphaMaskEffect GetColoredInk(RenderLyricsRegion region, bool useFloatPrecision)
    {
        var ink = PrepareColoredInk(region);

        if (_useFloatPrecision != useFloatPrecision)
        {
            CanvasBufferPrecision? precision = useFloatPrecision ? CanvasBufferPrecision.Precision16Float : null;
            ink.BufferPrecision = precision;
            if (_defocus is not null) _defocus.BufferPrecision = precision;
            if (_strokeTint is not null) _strokeTint.BufferPrecision = precision;
            _useFloatPrecision = useFloatPrecision;
        }
        return ink;
    }

    internal TintEffect GetStroke(Vector4 color)
    {
        if (_strokeTint is null)
        {
            _strokeTint = new TintEffect
            {
                Source = StrokeMask,
                ColorHdr = color,
                BufferPrecision = _useFloatPrecision ? CanvasBufferPrecision.Precision16Float : null,
            };
            _strokeColor = color;
        }
        else if (_strokeColor != color)
        {
            _strokeTint.ColorHdr = color;
            _strokeColor = color;
        }

        return _strokeTint;
    }

    internal TintEffect GetExitInk(Vector4 color)
    {
        _exitInk ??= new TintEffect { Source = FillMask, BufferPrecision = CanvasBufferPrecision.Precision16Float };
        _exitInk.ColorHdr = color;
        return _exitInk;
    }

    internal GaussianBlurEffect GetDefocus(ICanvasImage source, float blur)
    {
        _defocus ??= new GaussianBlurEffect
        {
            BorderMode = EffectBorderMode.Soft,
            BufferPrecision = _useFloatPrecision ? CanvasBufferPrecision.Precision16Float : null,
        };
        if (!ReferenceEquals(_defocusSource, source))
        {
            _defocus.Source = source;
            _defocusSource = source;
        }
        _defocus.BlurAmount = blur;
        return _defocus;
    }

    internal GaussianBlurEffect GetShadow(Color color, float blur)
    {
        _shadowTint ??= new TintEffect { Source = FillMask, Color = _shadowColor };
        if (_shadowColor != color)
        {
            _shadowTint.Color = color;
            _shadowColor = color;
        }
        _shadow ??= new GaussianBlurEffect { Source = _shadowTint, BorderMode = EffectBorderMode.Soft, BlurAmount = _shadowRadius };
        if (_shadowRadius != blur)
        {
            _shadow.BlurAmount = blur;
            _shadowRadius = blur;
        }
        return _shadow;
    }

    private void DisposeShadow()
    {
        var shadow = _shadow;
        var tint = _shadowTint;
        _shadow = null;
        _shadowTint = null;
        try { shadow?.Dispose(); }
        finally { tint?.Dispose(); }
    }

    partial void DisposeDrawingEffects()
    {
        try { Character.DisposeEffects(); }
        finally
        {
            try
            {
                try { _defocus?.Dispose(); }
                finally { _exitInk?.Dispose(); }
            }
            finally
            {
                try { DisposeShadow(); }
                finally
                {
                    try { _strokeTint?.Dispose(); }
                    finally { _coloredInk?.Dispose(); }
                }
            }
        }
    }
}
