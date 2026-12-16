using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using System;
using Windows.Foundation;

namespace WinUIMusicPlayer.Utils
{
    public static class PlayModeIcons
    {
        /// <summary>生成与 Segoe Fluent Icons（\uF5E7 / \uE8ED）同比例的 16×16“单曲播放（单曲不重复）”矢量路径。</summary>
        public static PathGeometry CreateSinglePlaybackGeometry()
        {
            var geometry = new PathGeometry { FillRule = FillRule.EvenOdd };
            AddCapsule(geometry, 0.5, 0.5, 7.45, 7.45, 0.5);
            AddRightArrow(geometry, 4.75, 12.5, 2.5, 2.0, 0.5);
            AddArcStroke(geometry, 6.0, 8.0, 5.5, 142.0, 220.0, 0.5);
            AddArcStroke(geometry, 10.0, 8.0, 5.5, -38.0, -10.0, 0.5);
            AddLeftArrow(geometry, 5.85, 3.5, 13.5, 2.0, 0.5);
            AddCircle(geometry, 11.5, 11.5, 4.5);
            AddNumeralOne(geometry);
            return geometry;
        }

        public static IconElement CreateIcon(ToolUtils.PlayMode playMode)
            => playMode == ToolUtils.PlayMode.RepeatOff
                ? new PathIcon { Width = 16, Height = 16, Data = CreateSinglePlaybackGeometry() }
                : new FontIcon { Glyph = BindUtils.PlayModeToGlyphConverter(playMode) };

        private static void AddCapsule(PathGeometry pg, double x1, double y1, double x2, double y2, double hw)
        {
            double dx = x2 - x1;
            double dy = y2 - y1;
            double len = Math.Sqrt(dx * dx + dy * dy);
            double nx = dy / len * hw;
            double ny = -dx / len * hw;
            var figure = new PathFigure
            {
                StartPoint = new Point(x1 + nx, y1 + ny),
                IsClosed = true,
                IsFilled = true,
            };
            figure.Segments.Add(new LineSegment { Point = new Point(x2 + nx, y2 + ny) });
            figure.Segments.Add(new ArcSegment
            {
                Point = new Point(x2 - nx, y2 - ny),
                Size = new Size(hw, hw),
                SweepDirection = SweepDirection.Clockwise,
            });
            figure.Segments.Add(new LineSegment { Point = new Point(x1 - nx, y1 - ny) });
            figure.Segments.Add(new ArcSegment
            {
                Point = new Point(x1 + nx, y1 + ny),
                Size = new Size(hw, hw),
                SweepDirection = SweepDirection.Clockwise,
            });
            pg.Figures.Add(figure);
        }

        private static void AddArcStroke(PathGeometry pg, double cx, double cy, double radius, double a1Deg, double a2Deg, double hw)
        {
            double a1 = a1Deg * (Math.PI / 180.0);
            double a2 = a2Deg * (Math.PI / 180.0);
            double rOut = radius + hw;
            double rIn = radius - hw;
            double ox1 = cx + rOut * Math.Cos(a1);
            double oy1 = cy + rOut * Math.Sin(a1);
            double ox2 = cx + rOut * Math.Cos(a2);
            double oy2 = cy + rOut * Math.Sin(a2);
            double ix2 = cx + rIn * Math.Cos(a2);
            double iy2 = cy + rIn * Math.Sin(a2);
            double ix1 = cx + rIn * Math.Cos(a1);
            double iy1 = cy + rIn * Math.Sin(a1);
            bool large = (a2Deg - a1Deg) > 180.0;
            var figure = new PathFigure
            {
                StartPoint = new Point(ox1, oy1),
                IsClosed = true,
                IsFilled = true,
            };
            figure.Segments.Add(new ArcSegment
            {
                Point = new Point(ox2, oy2),
                Size = new Size(rOut, rOut),
                IsLargeArc = large,
                SweepDirection = SweepDirection.Clockwise,
            });
            figure.Segments.Add(new ArcSegment
            {
                Point = new Point(ix2, iy2),
                Size = new Size(hw, hw),
                SweepDirection = SweepDirection.Clockwise,
            });
            figure.Segments.Add(new ArcSegment
            {
                Point = new Point(ix1, iy1),
                Size = new Size(rIn, rIn),
                IsLargeArc = large,
                SweepDirection = SweepDirection.Counterclockwise,
            });
            figure.Segments.Add(new ArcSegment
            {
                Point = new Point(ox1, oy1),
                Size = new Size(hw, hw),
                SweepDirection = SweepDirection.Clockwise,
            });
            pg.Figures.Add(figure);
        }

        private static void AddRightArrow(PathGeometry pg, double xStart, double xTip, double y, double arm, double hw)
        {
            double s = hw / Math.Sqrt(2.0);
            double d = hw * Math.Sqrt(2.0);
            double xNotch = xTip - hw - d;
            double ax = xTip - arm;
            double ayTop = y - arm;
            double ayBot = y + arm;
            var figure = new PathFigure
            {
                StartPoint = new Point(xStart, y - hw),
                IsClosed = true,
                IsFilled = true,
            };
            figure.Segments.Add(new LineSegment { Point = new Point(xNotch, y - hw) });
            figure.Segments.Add(new LineSegment { Point = new Point(ax - s, ayTop + s) });
            figure.Segments.Add(new ArcSegment
            {
                Point = new Point(ax + s, ayTop - s),
                Size = new Size(hw, hw),
                SweepDirection = SweepDirection.Clockwise,
            });
            figure.Segments.Add(new LineSegment { Point = new Point(xTip + s, y - s) });
            figure.Segments.Add(new ArcSegment
            {
                Point = new Point(xTip + s, y + s),
                Size = new Size(hw, hw),
                SweepDirection = SweepDirection.Clockwise,
            });
            figure.Segments.Add(new LineSegment { Point = new Point(ax + s, ayBot + s) });
            figure.Segments.Add(new ArcSegment
            {
                Point = new Point(ax - s, ayBot - s),
                Size = new Size(hw, hw),
                SweepDirection = SweepDirection.Clockwise,
            });
            figure.Segments.Add(new LineSegment { Point = new Point(xNotch, y + hw) });
            figure.Segments.Add(new LineSegment { Point = new Point(xStart, y + hw) });
            figure.Segments.Add(new ArcSegment
            {
                Point = new Point(xStart, y - hw),
                Size = new Size(hw, hw),
                SweepDirection = SweepDirection.Clockwise,
            });
            pg.Figures.Add(figure);
        }

        private static void AddLeftArrow(PathGeometry pg, double xStart, double xTip, double y, double arm, double hw)
        {
            double s = hw / Math.Sqrt(2.0);
            double d = hw * Math.Sqrt(2.0);
            double xNotch = xTip + hw + d;
            double ax = xTip + arm;
            double ayTop = y - arm;
            double ayBot = y + arm;
            var figure = new PathFigure
            {
                StartPoint = new Point(xStart, y + hw),
                IsClosed = true,
                IsFilled = true,
            };
            figure.Segments.Add(new LineSegment { Point = new Point(xNotch, y + hw) });
            figure.Segments.Add(new LineSegment { Point = new Point(ax + s, ayBot - s) });
            figure.Segments.Add(new ArcSegment
            {
                Point = new Point(ax - s, ayBot + s),
                Size = new Size(hw, hw),
                SweepDirection = SweepDirection.Clockwise,
            });
            figure.Segments.Add(new LineSegment { Point = new Point(xTip - s, y + s) });
            figure.Segments.Add(new ArcSegment
            {
                Point = new Point(xTip - s, y - s),
                Size = new Size(hw, hw),
                SweepDirection = SweepDirection.Clockwise,
            });
            figure.Segments.Add(new LineSegment { Point = new Point(ax - s, ayTop - s) });
            figure.Segments.Add(new ArcSegment
            {
                Point = new Point(ax + s, ayTop + s),
                Size = new Size(hw, hw),
                SweepDirection = SweepDirection.Clockwise,
            });
            figure.Segments.Add(new LineSegment { Point = new Point(xNotch, y - hw) });
            figure.Segments.Add(new LineSegment { Point = new Point(xStart, y - hw) });
            figure.Segments.Add(new ArcSegment
            {
                Point = new Point(xStart, y + hw),
                Size = new Size(hw, hw),
                SweepDirection = SweepDirection.Clockwise,
            });
            pg.Figures.Add(figure);
        }

        private static void AddCircle(PathGeometry pg, double cx, double cy, double radius)
        {
            var figure = new PathFigure
            {
                StartPoint = new Point(cx - radius, cy),
                IsClosed = true,
                IsFilled = true,
            };
            figure.Segments.Add(new ArcSegment
            {
                Point = new Point(cx + radius, cy),
                Size = new Size(radius, radius),
                SweepDirection = SweepDirection.Clockwise,
            });
            figure.Segments.Add(new ArcSegment
            {
                Point = new Point(cx - radius, cy),
                Size = new Size(radius, radius),
                SweepDirection = SweepDirection.Clockwise,
            });
            pg.Figures.Add(figure);
        }

        private static void AddNumeralOne(PathGeometry pg)
        {
            var figure = new PathFigure
            {
                StartPoint = new Point(12.15, 9.00),
                IsClosed = true,
                IsFilled = true,
            };
            figure.Segments.Add(new LineSegment { Point = new Point(12.15, 14.00) });
            figure.Segments.Add(new LineSegment { Point = new Point(11.15, 14.00) });
            figure.Segments.Add(new LineSegment { Point = new Point(11.15, 10.22) });
            figure.Segments.Add(new LineSegment { Point = new Point(10.15, 10.80) });
            figure.Segments.Add(new LineSegment { Point = new Point(10.15, 9.76) });
            figure.Segments.Add(new LineSegment { Point = new Point(11.35, 9.00) });
            pg.Figures.Add(figure);
        }
    }
}
