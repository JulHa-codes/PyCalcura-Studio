using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Windows.Foundation;
using Windows.UI;
using Windows.UI.Text;
using Path = Microsoft.UI.Xaml.Shapes.Path;

namespace PyCalcuraStudio;

/// Retained-mode drawing helpers for the editor canvases (block diagrams, state charts, scopes): each redraw fills a
/// XAML `Canvas` with shapes and text blocks, like `draw(_:)` fills a view on macOS.
public static class Drawing
{
    private static readonly Dictionary<(string, double, int, bool), Size> sizes = [];

    public static FontFamily Mono { get; } = new("Cascadia Mono, Consolas");

    /// Size of a single-line text (cached; the canvases measure the same labels many times).
    public static Size Measure(string text, double size, FontWeight? weight = null, bool mono = false)
    {
        var key = (text, size, (int)(weight ?? FontWeights.Normal).Weight, mono);
        if (sizes.TryGetValue(key, out var cached)) return cached;
        var block = new TextBlock { Text = text, FontSize = size, FontWeight = weight ?? FontWeights.Normal };
        if (mono) block.FontFamily = Mono;
        block.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        var result = block.DesiredSize;
        if (sizes.Count > 4000) sizes.Clear();
        sizes[key] = result;
        return result;
    }

    /// Text shortened with an ellipsis until it fits `maxWidth`.
    public static string Fit(string text, double size, double maxWidth, FontWeight? weight = null, bool mono = false)
    {
        var shown = text;
        while (Measure(shown, size, weight, mono).Width > maxWidth && shown.Length > 2) shown = shown[..^2] + "…";
        return shown;
    }

    /// Adds a text block whose center is at `center`.
    public static TextBlock Text(Canvas canvas, string text, Point center, double size, Color color, double maxWidth = 400,
                                 FontWeight? weight = null, bool mono = false)
    {
        var shown = Fit(text, size, maxWidth, weight, mono);
        var measured = Measure(shown, size, weight, mono);
        return TextAt(canvas, shown, new Point(center.X - measured.Width / 2, center.Y - measured.Height / 2), size, color, weight, mono);
    }

    /// Adds a text block with its top left corner at `origin`.
    public static TextBlock TextAt(Canvas canvas, string text, Point origin, double size, Color color, FontWeight? weight = null,
                                   bool mono = false)
    {
        var block = new TextBlock
        {
            Text = text, FontSize = size, FontWeight = weight ?? FontWeights.Normal, Foreground = new SolidColorBrush(color),
            IsHitTestVisible = false,
        };
        if (mono) block.FontFamily = Mono;
        Canvas.SetLeft(block, origin.X);
        Canvas.SetTop(block, origin.Y);
        canvas.Children.Add(block);
        return block;
    }

    public static Path Add(Canvas canvas, Geometry geometry, Color? fill = null, Color? stroke = null, double thickness = 1,
                           DoubleCollection? dash = null)
    {
        var path = new Path { Data = geometry, IsHitTestVisible = false, StrokeThickness = thickness, StrokeLineJoin = PenLineJoin.Round };
        if (fill is { } fillColor) path.Fill = new SolidColorBrush(fillColor);
        if (stroke is { } strokeColor) path.Stroke = new SolidColorBrush(strokeColor);
        if (dash is not null) path.StrokeDashArray = dash;
        canvas.Children.Add(path);
        return path;
    }

    public static DoubleCollection Dash(params double[] values)
    {
        var result = new DoubleCollection();
        foreach (var value in values) result.Add(value);
        return result;
    }

    public static Geometry RoundedRectangle(Rect rect, double radius)
    {
        radius = Math.Max(0, Math.Min(radius, Math.Min(rect.Width, rect.Height) / 2));
        if (radius <= 0) return new RectangleGeometry { Rect = rect };
        return Polygon([new(rect.Left, rect.Top), new(rect.Right, rect.Top), new(rect.Right, rect.Bottom), new(rect.Left, rect.Bottom)],
                       radius, closed: true);
    }

    public static EllipseGeometry Ellipse(Rect rect) =>
        new() { Center = new Point(rect.X + rect.Width / 2, rect.Y + rect.Height / 2), RadiusX = rect.Width / 2, RadiusY = rect.Height / 2 };

    public static EllipseGeometry Circle(Point center, double radius) => new() { Center = center, RadiusX = radius, RadiusY = radius };

    /// A polyline (or closed polygon) with bends rounded by `radius` (tangent arcs, like `appendArc(from:to:radius:)`).
    public static PathGeometry Polygon(IReadOnlyList<Point> points, double radius, bool closed = false)
    {
        var geometry = new PathGeometry();
        if (points.Count < 2) return geometry;
        var figure = new PathFigure { IsClosed = closed, IsFilled = closed };
        int count = points.Count;
        Point Corner(int index) => points[((index % count) + count) % count];
        (Point In, Point Out, bool Round) Bend(int index)
        {
            Point previous = Corner(index - 1), point = Corner(index), next = Corner(index + 1);
            var inLength = Distance(previous, point);
            var outLength = Distance(point, next);
            var room = Math.Min(inLength, outLength) / 2;
            var r = Math.Min(radius, room);
            if (r <= 0.5 || inLength == 0 || outLength == 0) return (point, point, false);
            return (new Point(point.X + (previous.X - point.X) / inLength * r, point.Y + (previous.Y - point.Y) / inLength * r),
                    new Point(point.X + (next.X - point.X) / outLength * r, point.Y + (next.Y - point.Y) / outLength * r), true);
        }
        if (closed)
        {
            var first = Bend(0);
            figure.StartPoint = first.Out;
            for (var index = 1; index <= count; index++)
            {
                var bend = Bend(index);
                figure.Segments.Add(new LineSegment { Point = bend.In });
                if (bend.Round) figure.Segments.Add(new QuadraticBezierSegment { Point1 = Corner(index), Point2 = bend.Out });
            }
        }
        else
        {
            figure.StartPoint = points[0];
            for (var index = 1; index < count - 1; index++)
            {
                var bend = Bend(index);
                figure.Segments.Add(new LineSegment { Point = bend.In });
                if (bend.Round) figure.Segments.Add(new QuadraticBezierSegment { Point1 = points[index], Point2 = bend.Out });
            }
            figure.Segments.Add(new LineSegment { Point = points[^1] });
        }
        geometry.Figures.Add(figure);
        return geometry;
    }

    public static PathGeometry Lines(IReadOnlyList<Point> points, bool closed = false, bool filled = false)
    {
        var geometry = new PathGeometry();
        if (points.Count == 0) return geometry;
        var figure = new PathFigure { StartPoint = points[0], IsClosed = closed, IsFilled = filled };
        foreach (var point in points.Skip(1)) figure.Segments.Add(new LineSegment { Point = point });
        geometry.Figures.Add(figure);
        return geometry;
    }

    public static double Distance(Point a, Point b) => Math.Sqrt((b.X - a.X) * (b.X - a.X) + (b.Y - a.Y) * (b.Y - a.Y));

    /// Distance of `p` from the segment a–b.
    public static double Distance(Point p, Point a, Point b)
    {
        double dx = b.X - a.X, dy = b.Y - a.Y;
        var length = dx * dx + dy * dy;
        var t = length == 0 ? 0 : Math.Max(0, Math.Min(1, ((p.X - a.X) * dx + (p.Y - a.Y) * dy) / length));
        return Distance(p, new Point(a.X + t * dx, a.Y + t * dy));
    }

    public static bool Contains(Rect rect, Point point) =>
        point.X >= rect.Left && point.X <= rect.Right && point.Y >= rect.Top && point.Y <= rect.Bottom;

    public static bool Contains(Rect outer, Rect inner) =>
        inner.Left >= outer.Left && inner.Right <= outer.Right && inner.Top >= outer.Top && inner.Bottom <= outer.Bottom;

    public static bool Intersects(Rect a, Rect b) =>
        a.Left <= b.Right && b.Left <= a.Right && a.Top <= b.Bottom && b.Top <= a.Bottom;

    public static Rect Inset(Rect rect, double dx, double dy) =>
        new(rect.X + dx, rect.Y + dy, Math.Max(0, rect.Width - 2 * dx), Math.Max(0, rect.Height - 2 * dy));

    public static Rect? Union(IEnumerable<Rect> rects)
    {
        Rect? result = null;
        foreach (var rect in rects)
        {
            if (result is not { } current)
            {
                result = rect;
                continue;
            }
            var left = Math.Min(current.Left, rect.Left);
            var top = Math.Min(current.Top, rect.Top);
            result = new Rect(left, top, Math.Max(current.Right, rect.Right) - left, Math.Max(current.Bottom, rect.Bottom) - top);
        }
        return result;
    }
}
