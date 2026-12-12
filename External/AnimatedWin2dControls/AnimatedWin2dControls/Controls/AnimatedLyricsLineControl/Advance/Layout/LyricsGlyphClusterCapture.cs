#nullable enable
using Microsoft.Graphics.Canvas;
using Microsoft.Graphics.Canvas.Brushes;
using Microsoft.Graphics.Canvas.Geometry;
using Microsoft.Graphics.Canvas.Text;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Numerics;
using Windows.Foundation;

namespace AnimatedWin2dControls.Controls.AnimatedLyricsLineControl.Advance;

// DirectWrite supplies the baseline, fallback face and positions for the entire shaped run.
internal sealed partial class LyricsGlyphClusterCapture : ICanvasTextRenderer, IDisposable
{
    // A run may mix fallback fonts, ligatures and RTL cells. Keep DirectWrite's
    // shaped inputs until the last mask is recorded on this same render thread.
    private readonly record struct Cluster(int SourceStart, int SourceLength, Vector2 Baseline,
        Matrix3x2 Orientation, CanvasFontFace Face, float Size, CanvasGlyph[] Glyphs, int Start, int Count,
        bool Sideways, uint BidiLevel, CanvasTextMeasuringMode MeasuringMode, CanvasGlyphOrientation GlyphOrientation);

    private List<Cluster>? _pending;
    private int _next;
    private bool _completed;
    private readonly ICanvasResourceCreator _creator;
    private readonly CanvasTextLayout _layout;
    private readonly List<RenderLyricsChar> _characters;
    private readonly CanvasSolidColorBrush _fillBrush;
    private readonly CanvasStrokeStyle? _strokeStyle;
    private readonly float _strokeWidth;
    private readonly Vector2 _origin;
    private readonly int[] _regionIndices;
    private readonly CanvasGlyph[] _singleGlyph = new CanvasGlyph[1];
    private readonly List<RenderLyricsGlyphCluster> _clusters = [];
    private bool _unsupportedRun;

    internal LyricsGlyphClusterCapture(ICanvasResourceCreator creator, CanvasTextLayout layout,
        List<RenderLyricsChar> characters, CanvasTextLayoutRegion[] regions, Vector2 origin, float strokeWidth)
    {
        _creator = creator;
        _layout = layout;
        _characters = characters;
        _origin = origin;
        _strokeWidth = strokeWidth;
        _regionIndices = new int[characters.Count];
        Array.Fill(_regionIndices, -1);
        for (int i = 0; i < regions.Length; i++)
        {
            var region = regions[i];
            int start = Math.Clamp(region.CharacterIndex, 0, characters.Count);
            int end = Math.Min(characters.Count, region.CharacterIndex + region.CharacterCount);
            _regionIndices.AsSpan(start, Math.Max(0, end - start)).Fill(i);
        }
        _strokeStyle = strokeWidth > 0 ? new CanvasStrokeStyle
        {
            LineJoin = CanvasLineJoin.Round,
            StartCap = CanvasCapStyle.Round,
            EndCap = CanvasCapStyle.Round,
        } : null;
        try { _fillBrush = new CanvasSolidColorBrush(creator, Microsoft.UI.Colors.White); }
        catch
        {
            _strokeStyle?.Dispose();
            throw;
        }
    }

    internal float StrokeWidth => _strokeWidth;
    public float Dpi => 96;
    public bool PixelSnappingDisabled => true;
    public Matrix3x2 Transform => Matrix3x2.Identity;

    internal bool TryFinish(double budgetMs, RenderLyricsRegion[]? regions, out List<RenderLyricsGlyphCluster>? result)
    {
        result = null;
        long start = budgetMs > 0 ? Stopwatch.GetTimestamp() : 0;
        if (_pending is null)
        {
            // Only collect shaped runs when the render loop can continue the work on a later frame.
            if (budgetMs > 0) _pending = new(_characters.Count);
            _layout.DrawToTextRenderer(this, Vector2.Zero);
            if (!_unsupportedRun && _pending is { Count: > 0 } &&
                Stopwatch.GetElapsedTime(start).TotalMilliseconds >= budgetMs) return false;
        }
        // Always finish at least one cluster per subsequent update. Never publish a partial list.
        while (!_unsupportedRun && _pending is { } pending && _next < pending.Count)
        {
            int before = _clusters.Count;
            RecordCluster(pending[_next++]);
            if (regions is not null && _clusters.Count > before)
            {
                // Prepare the per-glyph effect alongside its mask, before the first timed draw.
                var cluster = _clusters[^1];
                cluster.PrepareColoredInk(regions[cluster.RegionIndex]);
            }
            if (!_unsupportedRun && _next < pending.Count && budgetMs > 0 &&
                Stopwatch.GetElapsedTime(start).TotalMilliseconds >= budgetMs) return false;
        }
        if (_unsupportedRun) return true;

        _clusters.Sort(static (left, right) => left.SourceStart.CompareTo(right.SourceStart));
        result = _clusters;
        _completed = true;
        return true;
    }

    public void Dispose()
    {
        if (!_completed) RenderLyricsGlyphCluster.DisposeAllMasks(_clusters);
        try { _strokeStyle?.Dispose(); }
        finally { _fillBrush.Dispose(); }
    }

    public void DrawGlyphRun(Vector2 point, CanvasFontFace fontFace, float fontSize, CanvasGlyph[] glyphs,
        bool isSideways, uint bidiLevel, object brush, CanvasTextMeasuringMode measuringMode,
        string localeName, string textString, int[] clusterMapIndices, uint characterIndex,
        CanvasGlyphOrientation glyphOrientation)
    {
        if (_unsupportedRun || glyphs is not { Length: > 0 }) return;
        if (clusterMapIndices is not { Length: > 0 } || characterIndex > (uint)_characters.Count
            || clusterMapIndices.Length > _characters.Count - (int)characterIndex)
        {
            _unsupportedRun = true;
            return;
        }

        // The cluster map is indexed by UTF-16 position and may descend in an RTL run.
        // Follow glyph order for the baseline and keep the first logical cell for animation.
        Span<int> sourceStarts = glyphs.Length <= 256 ? stackalloc int[glyphs.Length] : new int[glyphs.Length];
        sourceStarts.Fill(-1);
        for (int i = 0; i < clusterMapIndices.Length; i++)
        {
            int glyphIndex = clusterMapIndices[i];
            if ((uint)glyphIndex >= (uint)sourceStarts.Length)
            {
                _unsupportedRun = true;
                return;
            }
            if (sourceStarts[glyphIndex] < 0)
                sourceStarts[glyphIndex] = i;
        }

        if (sourceStarts[0] < 0)
        {
            _unsupportedRun = true;
            return;
        }

        bool rightToLeft = (bidiLevel & 1) != 0;
        var orientation = CanvasTextLayout.GetGlyphOrientationTransform(glyphOrientation, isSideways, point);
        float advance = 0;
        for (int glyphStart = 0; glyphStart < glyphs.Length;)
        {
            int glyphEnd = glyphStart + 1;
            while (glyphEnd < glyphs.Length && sourceStarts[glyphEnd] < 0)
                glyphEnd++;

            int sourceStartInRun = sourceStarts[glyphStart];
            int sourceEndInRun = sourceStartInRun + 1;
            while (sourceEndInRun < clusterMapIndices.Length && clusterMapIndices[sourceEndInRun] == glyphStart)
                sourceEndInRun++;

            var baseline = point + new Vector2(rightToLeft ? -advance : advance, 0);
            var cluster = new Cluster((int)characterIndex + sourceStartInRun, sourceEndInRun - sourceStartInRun,
                baseline, orientation, fontFace, fontSize, glyphs, glyphStart, glyphEnd - glyphStart,
                isSideways, bidiLevel, measuringMode, glyphOrientation);
            if (_pending is not null) _pending.Add(cluster);
            else RecordCluster(cluster);
            if (_unsupportedRun) return;

            for (int i = glyphStart; i < glyphEnd; i++)
                advance += glyphs[i].Advance;
            glyphStart = glyphEnd;
        }
    }

    private void RecordCluster(in Cluster cluster)
    {
        var (sourceStart, sourceLength, baseline, orientation, fontFace, fontSize, run, start, count,
            isSideways, bidiLevel, measuringMode, glyphOrientation) = cluster;
        _singleGlyph[0] = run[start];
        var glyphs = count == 1 ? _singleGlyph : run.AsSpan(start, count).ToArray();
        // CreateGlyphRun rotates about the supplied baseline. Rotate the baseline about the
        // original run origin first so it agrees with the full run's orientation.
        using var geometry = _strokeStyle is null
            ? null
            : CanvasGeometry.CreateGlyphRun(_creator, Vector2.Transform(baseline, orientation),
                fontFace, fontSize, glyphs, isSideways, bidiLevel, measuringMode, glyphOrientation);
        var ink = geometry?.ComputeBounds() ?? default;
        if (geometry is not null && !HasInk(ink)) return;

        // The primary layout uses monochrome ink. Replay the original glyphs to keep text
        // rasterization and use the same shaped outlines for the round stroke.
        var fill = new CanvasCommandList(_creator);
        CanvasCommandList? stroke = null;
        bool recorded = false;
        try
        {
            using (var ds = fill.CreateDrawingSession())
            {
                ds.Transform = orientation * Matrix3x2.CreateTranslation(_origin);
                ds.DrawGlyphRun(baseline, fontFace, fontSize, glyphs, isSideways, bidiLevel, _fillBrush, measuringMode);
            }

            if (geometry is null)
            {
                // Read the recorded glyph ink when no outline geometry is required.
                ink = fill.GetBounds(_creator);
                if (!HasInk(ink)) return;
                ink = ink.AddX(-_origin.X).AddY(-_origin.Y);
            }

            int regionIndex = _regionIndices[sourceStart];
            if (regionIndex < 0)
            {
                _unsupportedRun = true;
                return;
            }

            if (geometry is not null)
            {
                stroke = new CanvasCommandList(_creator);
                using var ds = stroke.CreateDrawingSession();
                ds.DrawGeometry(geometry, _origin, Microsoft.UI.Colors.White, _strokeWidth, _strokeStyle);
            }

            var character = _characters[sourceStart];
            var layoutBounds = character.LayoutRect;
            if (sourceLength != 1 || !character.IsSingleCellCluster)
            {
                _layout.GetCaretPosition(sourceStart, false, out CanvasTextLayoutRegion layoutRegion);
                layoutBounds = layoutRegion.LayoutBounds;
            }
            // Round strokes extend at most half their width. Leave room for the antialiased edge.
            double pad = 1 + _strokeWidth / 2;
            var inkBounds = new Rect(ink.X - pad, ink.Y - pad, ink.Width + 2 * pad, ink.Height + 2 * pad);
            _clusters.Add(new RenderLyricsGlyphCluster(character, sourceLength,
                regionIndex, (bidiLevel & 1) != 0, layoutBounds, inkBounds, fill, stroke));
            recorded = true;
        }
        finally
        {
            if (!recorded)
            {
                try { stroke?.Dispose(); }
                finally { fill.Dispose(); }
            }
        }
    }

    private static bool HasInk(Rect bounds) => !bounds.IsEmpty && bounds.Width > 0 && bounds.Height > 0;

    // Lyrics do not configure inline objects, decorations, or a trimming sign.
    public void DrawInlineObject(Vector2 point, ICanvasTextInlineObject inlineObject, bool isSideways,
        bool isRightToLeft, object brush, CanvasGlyphOrientation glyphOrientation) { }
    public void DrawUnderline(Vector2 point, float width, float thickness, float offset, float runHeight,
        CanvasTextDirection direction, object brush, CanvasTextMeasuringMode mode, string locale, CanvasGlyphOrientation orientation) { }
    public void DrawStrikethrough(Vector2 point, float width, float thickness, float offset,
        CanvasTextDirection direction, object brush, CanvasTextMeasuringMode mode, string locale, CanvasGlyphOrientation orientation) { }
}
