using System;
using Microsoft.UI.Xaml;
using Windows.Foundation;

namespace WinUIMusicPlayer.View;

internal static class PlaybackLyricsLayout
{
    internal static Rect TextRegion(Rect pane, Thickness lyricsMargin)
    {
        double minLyricsWidth = Math.Min(pane.Width, 160);
        double maxMarginSum = Math.Max(0, pane.Width - minLyricsWidth);
        double rawLeft = Math.Max(0, lyricsMargin.Left);
        double rawRight = Math.Max(0, lyricsMargin.Right);
        if (rawLeft + rawRight > maxMarginSum && rawLeft + rawRight > 0)
        {
            double scale = maxMarginSum / (rawLeft + rawRight);
            rawLeft *= scale;
            rawRight *= scale;
        }
        double left = Math.Clamp(rawLeft, 0, Math.Max(0, pane.Width - 1));
        double right = Math.Clamp(rawRight, 0, Math.Max(0, pane.Width - left - 1));
        double top = Math.Clamp(lyricsMargin.Top, 0, Math.Max(0, pane.Height - 1));
        double bottom = Math.Clamp(lyricsMargin.Bottom, 0, Math.Max(0, pane.Height - top - 1));
        return new Rect(pane.X + left, pane.Y + top, pane.Width - left - right, pane.Height - top - bottom);
    }

    // The surface starts in column zero but shares the pane's row.
    internal static (Thickness SurfaceMargin, Rect LayoutRegion) Calculate(
        Rect pane, Thickness lyricsMargin, bool portrait, bool expandSurface)
    {
        Rect text = TextRegion(pane, lyricsMargin);
        // Keep the minimum backing surface when the margins exhaust the text column.
        bool useExpandedSurface = expandSurface && text.Width > 1;
        double surfaceLeft = useExpandedSurface ? Math.Max(0, text.Left - pane.Width / 2) : text.Left;
        double surfaceRightMargin = useExpandedSurface ? 0 : pane.Right - text.Right;

        if (portrait)
        {
            // Leave clear strips for the window backdrop even with a zero lyric margin.
            double edge = Math.Min(8, pane.Width / 4);
            surfaceLeft = Math.Clamp(surfaceLeft, pane.X + edge, Math.Max(pane.X + edge, pane.Right - edge - 1));
            surfaceRightMargin = Math.Clamp(surfaceRightMargin, edge, Math.Max(edge, pane.Right - surfaceLeft - 1));
        }

        return (
            new Thickness(surfaceLeft, text.Top - pane.Top, surfaceRightMargin, pane.Bottom - text.Bottom),
            new Rect(text.Left - surfaceLeft, 0, text.Width, text.Height));
    }
}
