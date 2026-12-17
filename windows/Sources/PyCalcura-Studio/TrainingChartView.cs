using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;
using Windows.UI;

namespace PyCalcuraStudio;

/// Live line chart for optimizer convergence and training curves (Optimizer Studio, Network Lab; the counterpart of
/// TrainingChartView.swift).
///
/// Several named series with PyCalcura Studio line colours, autoscaled axes with nice ticks, optional logarithmic y axis,
/// legend (click an entry to hide or show the series), axis labels, a best-point marker for one series and a hover
/// readout. Series with many more points than pixels are drawn min/max-decimated per pixel column, so tens of
/// thousands of points stay fast. Non-finite values and null leave gaps. Redraws are coalesced to one per frame.
public sealed class TrainingChartView : Grid
{
    public enum BestMode { Minimum, Maximum }

    private sealed class Series(string name, Color? color, Theme.Pair? themed, bool dashed, double width)
    {
        public string Name { get; } = name;
        /// A fixed colour (palette) or a theme colour that follows light and dark.
        public Color? Fixed { get; set; } = color;
        public Theme.Pair? Themed { get; set; } = themed;
        public double Alpha { get; set; } = 1;
        public bool Dashed { get; set; } = dashed;
        public double Width { get; set; } = width;
        public bool Hidden { get; set; }
        public List<double> Xs { get; } = [];
        public List<double> Ys { get; } = [];
        /// x never decreases (enables binary search for the readout).
        public bool Sorted { get; set; } = true;
        public Color Color => Theme.WithAlpha(Themed?.Color ?? Fixed ?? Theme.Accent.Color, Alpha);
    }

    private struct Extent()
    {
        public double X0 = double.PositiveInfinity, X1 = double.NegativeInfinity;
        public double Y0 = double.PositiveInfinity, Y1 = double.NegativeInfinity;
        /// Smallest positive y (logarithmic axis).
        public double Positive = double.PositiveInfinity;
    }

    private string title = "";
    private string xLabel = "";
    private string yLabel = "";
    private bool logY;
    private string? bestSeries;
    private BestMode bestMode = BestMode.Minimum;
    private bool showsLegend = true;
    private string emptyMessage = "Waiting for data…";
    private (double Lo, double Hi)? xRangeHint;
    private int valueDigits = 4;

    public string Title { get => title; set { title = value; Invalidate(); } }
    public string XLabel { get => xLabel; set { xLabel = value; Invalidate(); } }
    public string YLabel { get => yLabel; set { yLabel = value; Invalidate(); } }
    public bool LogY { get => logY; set { logY = value; extent = null; Invalidate(); } }
    /// Series whose best point is marked (minimum by default, e.g. validation loss).
    public string? BestSeries { get => bestSeries; set { bestSeries = value; Invalidate(); } }
    public BestMode Best { get => bestMode; set { bestMode = value; Invalidate(); } }
    public bool ShowsLegend { get => showsLegend; set { showsLegend = value; Invalidate(); } }
    public string EmptyMessage { get => emptyMessage; set { emptyMessage = value; Invalidate(); } }
    /// The x axis covers at least this range (e.g. 1…max epochs, so it does not rescale every epoch).
    public (double Lo, double Hi)? XRangeHint { get => xRangeHint; set { xRangeHint = value; Invalidate(); } }
    /// Significant digits of tick labels and the readout.
    public int ValueDigits { get => valueDigits; set { valueDigits = value; Invalidate(); } }

    private readonly List<Series> series = [];
    private Extent? extent;
    private Point? hover;
    private readonly List<(Rect Rect, int Index)> legendHits = [];
    private readonly Canvas layer = new() { IsHitTestVisible = false };
    private bool redrawPending;

    public TrainingChartView()
    {
        Background = Theme.Transparent;
        MinHeight = 80;
        Children.Add(layer);
        SizeChanged += (_, _) => Redraw();
        PointerMoved += (_, args) =>
        {
            hover = args.GetCurrentPoint(this).Position;
            Invalidate();
        };
        PointerExited += (_, _) =>
        {
            hover = null;
            Invalidate();
        };
        PointerPressed += (_, args) =>
        {
            var point = args.GetCurrentPoint(this).Position;
            foreach (var (rect, index) in legendHits)
            {
                if (!Drawing.Contains(rect, point) || index >= series.Count) continue;
                series[index].Hidden = !series[index].Hidden;
                extent = null;
                Invalidate();
                args.Handled = true;
                return;
            }
        };
        ActualThemeChanged += (_, _) =>
        {
            Theme.Dark = ActualTheme == ElementTheme.Dark;
            Redraw();
        };
        AutomationProperties.SetName(this, "Chart");
    }

    // MARK: Data

    public IReadOnlyList<string> SeriesNames => [.. series.Select(item => item.Name)];

    /// Adds an empty series (no change when it exists, except colour and style). `themed` colours follow light/dark.
    public void AddSeries(string name, Theme.Pair? themed = null, bool dashed = false, double width = 1.6, double alpha = 1,
                          Color? color = null)
    {
        var existing = series.FirstOrDefault(item => item.Name == name);
        if (existing is not null)
        {
            if (themed is not null || color is not null)
            {
                existing.Themed = themed;
                existing.Fixed = color;
                existing.Alpha = alpha;
            }
            existing.Dashed = dashed;
            existing.Width = width;
        }
        else
        {
            var palette = CalcuraPalette.Colors;
            series.Add(new Series(name, color ?? (themed is null ? palette[series.Count % palette.Length] : null), themed, dashed, width)
            {
                Alpha = alpha,
            });
        }
        Invalidate();
    }

    /// Appends one point; the series is created on first use. Null or a non-finite y leaves a gap.
    public void Append(string name, double x, double? y)
    {
        if (series.All(item => item.Name != name)) AddSeries(name);
        var item = series.First(entry => entry.Name == name);
        if (!double.IsFinite(x)) return;
        var value = y is { } number && double.IsFinite(number) ? number : double.NaN;
        if (item.Xs.Count > 0 && x < item.Xs[^1]) item.Sorted = false;
        item.Xs.Add(x);
        item.Ys.Add(value);
        if (extent is { } current && !item.Hidden)
        {
            Include(x, value, ref current);
            extent = current;
        }
        UpdateAccessibility();
        Invalidate();
    }

    /// Appends one point to several series at the same x (one progress event).
    public void Append(IEnumerable<(string Name, double? Value)> values, double x)
    {
        foreach (var (name, value) in values) Append(name, x, value);
    }

    /// Replaces the data of a series (created when missing).
    public void SetSeries(string name, IReadOnlyList<double> x, IReadOnlyList<double?> y, Theme.Pair? themed = null, bool dashed = false,
                          double? width = null, double alpha = 1)
    {
        var existing = series.FirstOrDefault(item => item.Name == name);
        AddSeries(name, themed ?? existing?.Themed, dashed, width ?? existing?.Width ?? 1.6,
                  themed is null ? existing?.Alpha ?? alpha : alpha, themed is null ? existing?.Fixed : null);
        var item = series.First(entry => entry.Name == name);
        var count = Math.Min(x.Count, y.Count);
        item.Xs.Clear();
        item.Ys.Clear();
        for (var index = 0; index < count; index++)
        {
            item.Xs.Add(x[index]);
            item.Ys.Add(y[index] is { } value && double.IsFinite(value) ? value : double.NaN);
        }
        item.Sorted = true;
        for (var index = 1; index < item.Xs.Count; index++)
        {
            if (!(item.Xs[index - 1] <= item.Xs[index])) item.Sorted = false;
        }
        extent = null;
        UpdateAccessibility();
        Invalidate();
    }

    public void RemoveSeries(string name)
    {
        series.RemoveAll(item => item.Name == name);
        extent = null;
        Invalidate();
    }

    /// Clears the chart; `keepSeries` keeps the series (names, colours) and removes only their points.
    public void Reset(bool keepSeries = false)
    {
        if (keepSeries)
        {
            foreach (var item in series)
            {
                item.Xs.Clear();
                item.Ys.Clear();
                item.Sorted = true;
            }
        }
        else
        {
            series.Clear();
        }
        extent = null;
        hover = null;
        UpdateAccessibility();
        Invalidate();
    }

    public void SetHidden(bool hidden, string name)
    {
        if (series.FirstOrDefault(item => item.Name == name) is not { } item) return;
        item.Hidden = hidden;
        extent = null;
        Invalidate();
    }

    /// The stored points of a series (gaps as NaN).
    public (IReadOnlyList<double> X, IReadOnlyList<double> Y) Points(string name) =>
        series.FirstOrDefault(item => item.Name == name) is { } item ? (item.Xs, item.Ys) : ([], []);

    /// Best point of a series by `Best`.
    public (double X, double Y)? BestPoint(string name)
    {
        if (series.FirstOrDefault(item => item.Name == name) is not { } item) return null;
        (double X, double Y)? result = null;
        for (var index = 0; index < item.Xs.Count; index++)
        {
            var y = item.Ys[index];
            if (!double.IsFinite(y) || (logY && y <= 0)) continue;
            if (result is { } current && (bestMode == BestMode.Minimum ? y >= current.Y : y <= current.Y)) continue;
            result = (item.Xs[index], y);
        }
        return result;
    }

    private static void Include(double x, double y, ref Extent extent)
    {
        extent.X0 = Math.Min(extent.X0, x);
        extent.X1 = Math.Max(extent.X1, x);
        if (!double.IsFinite(y)) return;
        extent.Y0 = Math.Min(extent.Y0, y);
        extent.Y1 = Math.Max(extent.Y1, y);
        if (y > 0) extent.Positive = Math.Min(extent.Positive, y);
    }

    private Extent CurrentExtent()
    {
        if (extent is { } cached) return cached;
        var value = new Extent();
        foreach (var item in series.Where(item => !item.Hidden))
        {
            for (var index = 0; index < item.Xs.Count; index++) Include(item.Xs[index], item.Ys[index], ref value);
        }
        extent = value;
        return value;
    }

    private void UpdateAccessibility()
    {
        var parts = series.Select(item =>
        {
            var last = item.Ys.LastOrDefault(double.IsFinite, double.NaN);
            return double.IsFinite(last) ? $"{item.Name} {StudioFormatting.Number(last, valueDigits)}" : null;
        }).OfType<string>().ToList();
        AutomationProperties.SetName(this, (title.Length == 0 ? "Chart" : title) + (parts.Count == 0 ? ", no data" : ": " + string.Join(", ", parts)));
    }

    // MARK: Scales

    private static List<double> NiceTicks(double low, double high, int count)
    {
        var span = high - low;
        if (!(span > 0) || !double.IsFinite(span)) return [low];
        var raw = span / Math.Max(count, 1);
        var magnitude = Math.Pow(10, Math.Floor(Math.Log10(raw)));
        var step = new[] { 1, 2, 2.5, 5, 10 }.Select(factor => factor * magnitude).FirstOrDefault(value => value >= raw, raw);
        var values = new List<double>();
        var value = Math.Ceiling(low / step - 1e-9) * step;
        while (value <= high + step * 1e-9 && values.Count < 50)
        {
            values.Add(Math.Abs(value) < step * 1e-9 ? 0 : value);
            value += step;
        }
        return values;
    }

    private static List<double> LogTicks(double low, double high)
    {
        int first = (int)Math.Floor(Math.Log10(low)), last = (int)Math.Ceiling(Math.Log10(high));
        double[] multipliers = last - first <= 1 ? [1, 2, 5] : last - first <= 3 ? [1, 3] : [1];
        var values = new List<double>();
        for (var exponent = first; exponent <= Math.Max(first, last); exponent++)
        {
            foreach (var multiplier in multipliers)
            {
                var value = multiplier * Math.Pow(10, exponent);
                if (value >= low * (1 - 1e-9) && value <= high * (1 + 1e-9)) values.Add(value);
            }
        }
        return values;
    }

    // MARK: Drawing

    /// Requests a redraw; several requests in one frame draw once.
    public void Invalidate()
    {
        if (redrawPending) return;
        redrawPending = true;
        DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
        {
            redrawPending = false;
            Redraw();
        });
    }

    public void Redraw()
    {
        layer.Children.Clear();
        legendHits.Clear();
        var width = ActualWidth;
        var height = ActualHeight;
        if (width <= 0 || height <= 0) return;
        var muted = Theme.Muted.Color;
        var left = yLabel.Length == 0 ? 54.0 : 68.0;
        var bottom = xLabel.Length == 0 ? 26.0 : 40.0;
        var top = title.Length == 0 && !showsLegend ? 12.0 : 28.0;
        var plot = new Rect(left, top, Math.Max(width - left - 14, 10), Math.Max(height - bottom - top, 10));

        Drawing.Add(layer, Drawing.RoundedRectangle(new Rect(0, 0, width, height), 6), Theme.Card.Color);
        if (title.Length > 0) Drawing.TextAt(layer, title, new Point(plot.Left, 6), 11.5, Theme.Text.Color, FontWeights.SemiBold);
        DrawAxisLabels(plot, height);

        var range = CurrentExtent();
        var hasData = range.X0 <= range.X1 && (logY ? double.IsFinite(range.Positive) : range.Y0 <= range.Y1);
        if (xRangeHint is { } hint)
        {
            range.X0 = Math.Min(range.X0, hint.Lo);
            range.X1 = Math.Max(range.X1, hint.Hi);
        }
        if (!hasData)
        {
            Drawing.Add(layer, new RectangleGeometry { Rect = plot }, stroke: Theme.CardBorder.Color);
            Drawing.Text(layer, emptyMessage, new Point(plot.X + plot.Width / 2, plot.Y + plot.Height / 2), 10.5, muted, plot.Width);
            DrawLegend(plot);
            return;
        }
        double x0 = range.X0, x1 = range.X1;
        if (x1 - x0 < 1e-12)
        {
            x0 -= 0.5;
            x1 += 0.5;
        }
        double low, high;
        if (logY)
        {
            low = Math.Log10(range.Positive);
            high = Math.Log10(Math.Max(range.Y1, range.Positive));
            if (high - low < 1e-9)
            {
                low -= 0.5;
                high += 0.5;
            }
            var pad = (high - low) * 0.05;
            low -= pad;
            high += pad;
        }
        else
        {
            low = range.Y0;
            high = range.Y1;
            if (high - low < 1e-12 * Math.Max(Math.Abs(high), 1))
            {
                low -= Math.Max(Math.Abs(low) * 0.1, 0.5);
                high += Math.Max(Math.Abs(high) * 0.1, 0.5);
            }
            var pad = (high - low) * 0.06;
            low -= pad;
            high += pad;
        }
        double Px(double x) => plot.Left + (x - x0) / (x1 - x0) * plot.Width;
        double? Py(double y)
        {
            var value = logY ? (y > 0 ? Math.Log10(y) : double.NaN) : y;
            if (!double.IsFinite(value)) return null;
            return plot.Bottom - (value - low) / (high - low) * plot.Height;
        }

        // Grid and ticks.
        var grid = new PathGeometry();
        foreach (var tick in NiceTicks(x0, x1, Math.Max((int)(plot.Width / 80), 2)))
        {
            var x = Px(tick);
            AddLine(grid, new Point(x, plot.Top), new Point(x, plot.Bottom));
            var text = StudioFormatting.Number(tick, valueDigits);
            var size = Drawing.Measure(text, 10, mono: true);
            Drawing.TextAt(layer, text, new Point(x - size.Width / 2, plot.Bottom + 3), 10, muted, mono: true);
        }
        var yTicks = logY ? LogTicks(Math.Pow(10, low), Math.Pow(10, high)) : NiceTicks(low, high, Math.Max((int)(plot.Height / 42), 2));
        foreach (var tick in yTicks)
        {
            if (Py(tick) is not { } y) continue;
            AddLine(grid, new Point(plot.Left, y), new Point(plot.Right, y));
            var text = StudioFormatting.Number(tick, 3);
            var size = Drawing.Measure(text, 10, mono: true);
            Drawing.TextAt(layer, text, new Point(plot.Left - size.Width - 5, y - size.Height / 2), 10, muted, mono: true);
        }
        Drawing.Add(layer, grid, stroke: Theme.CardBorder.Color, thickness: 0.5);
        Drawing.Add(layer, new RectangleGeometry { Rect = plot }, stroke: Theme.WithAlpha(muted, 0.5));

        // Series, clipped to the plot.
        var clip = new Canvas
        {
            Width = width, Height = height, IsHitTestVisible = false,
            Clip = new RectangleGeometry { Rect = Drawing.Inset(plot, -1, -1) },
        };
        layer.Children.Add(clip);
        foreach (var item in series.Where(item => !item.Hidden && item.Xs.Count > 0))
        {
            var path = Drawing.Add(clip, LinePath(item, plot, Px, Py), stroke: item.Color, thickness: item.Width,
                                   dash: item.Dashed ? Drawing.Dash(5 / item.Width, 3 / item.Width) : null);
            path.StrokeStartLineCap = PenLineCap.Round;
            path.StrokeEndLineCap = PenLineCap.Round;
            if (item.Xs.Count == 1 && Py(item.Ys[0]) is { } y)
            {
                Drawing.Add(clip, Drawing.Circle(new Point(Px(item.Xs[0]), y), 2.5), item.Color);
            }
        }
        DrawBest(clip, Px, Py, plot);
        DrawLegend(plot);
        if (hover is { } point && Drawing.Contains(plot, point))
        {
            DrawReadout(point, plot, x0 + (point.X - plot.Left) / plot.Width * (x1 - x0), Px, Py);
        }
    }

    private static void AddLine(PathGeometry geometry, Point from, Point to)
    {
        var figure = new PathFigure { StartPoint = from, IsClosed = false, IsFilled = false };
        figure.Segments.Add(new LineSegment { Point = to });
        geometry.Figures.Add(figure);
    }

    /// Polyline of a series; min/max per pixel column when there are many more points than pixels.
    private static PathGeometry LinePath(Series item, Rect plot, Func<double, double> px, Func<double, double?> py)
    {
        var geometry = new PathGeometry();
        PathFigure? figure = null;
        void To(Point point)
        {
            if (figure is null)
            {
                figure = new PathFigure { StartPoint = point, IsClosed = false, IsFilled = false };
                geometry.Figures.Add(figure);
            }
            else
            {
                figure.Segments.Add(new LineSegment { Point = point });
            }
        }
        if (item.Xs.Count <= (int)(plot.Width * 2))
        {
            for (var index = 0; index < item.Xs.Count; index++)
            {
                if (py(item.Ys[index]) is not { } y)
                {
                    figure = null;
                    continue;
                }
                To(new Point(px(item.Xs[index]), y));
            }
            return geometry;
        }
        var column = int.MinValue;
        double first = 0, last = 0, lowest = 0, highest = 0;
        int count = 0, lowAt = 0, highAt = 0;
        void Flush()
        {
            if (count == 0) return;
            var x = column + 0.5;
            var points = lowAt <= highAt ? new[] { first, lowest, highest, last } : [first, highest, lowest, last];
            foreach (var y in points) To(new Point(x, y));
            count = 0;
        }
        for (var index = 0; index < item.Xs.Count; index++)
        {
            if (py(item.Ys[index]) is not { } yp)
            {
                Flush();
                figure = null;
                continue;
            }
            var current = (int)Math.Floor(px(item.Xs[index]));
            if (current != column)
            {
                Flush();
                column = current;
            }
            if (count == 0)
            {
                first = lowest = highest = yp;
                lowAt = highAt = 0;
            }
            else
            {
                if (yp < lowest)
                {
                    lowest = yp;
                    lowAt = count;
                }
                if (yp > highest)
                {
                    highest = yp;
                    highAt = count;
                }
            }
            last = yp;
            count += 1;
        }
        Flush();
        return geometry;
    }

    private void DrawAxisLabels(Rect plot, double height)
    {
        var muted = Theme.Muted.Color;
        if (xLabel.Length > 0)
        {
            var size = Drawing.Measure(xLabel, 10.5, FontWeights.Medium);
            Drawing.TextAt(layer, xLabel, new Point(plot.Left + plot.Width / 2 - size.Width / 2, height - size.Height - 5), 10.5, muted,
                           FontWeights.Medium);
        }
        if (yLabel.Length > 0)
        {
            var text = logY ? yLabel + " (log)" : yLabel;
            var size = Drawing.Measure(text, 10.5, FontWeights.Medium);
            var block = Drawing.TextAt(layer, text, new Point(0, 0), 10.5, muted, FontWeights.Medium);
            // Rotated by −90°: the text runs upwards along the left edge.
            block.RenderTransform = new RotateTransform { Angle = -90 };
            Canvas.SetLeft(block, 4);
            Canvas.SetTop(block, plot.Top + plot.Height / 2 + size.Width / 2);
        }
    }

    private void DrawLegend(Rect plot)
    {
        if (!showsLegend || series.Count == 0) return;
        var x = plot.Right;
        for (var index = series.Count - 1; index >= 0; index--)
        {
            var item = series[index];
            var size = Drawing.Measure(item.Name, 10.5);
            var entryWidth = size.Width + 22;
            x -= entryWidth;
            if (!(x > plot.Left + 80 || index == series.Count - 1)) break;
            var y = 7.0;
            var color = item.Hidden ? Theme.WithAlpha(item.Color, 0.3) : item.Color;
            Drawing.Add(layer, Drawing.Lines([new Point(x, y + size.Height / 2), new Point(x + 14, y + size.Height / 2)]),
                        stroke: color, thickness: 2.5, dash: item.Dashed ? Drawing.Dash(1.6, 0.8) : null);
            Drawing.TextAt(layer, item.Name, new Point(x + 18, y), 10.5,
                           item.Hidden ? Theme.WithAlpha(Theme.Muted.Color, 0.5) : Theme.Muted.Color);
            legendHits.Add((new Rect(x - 2, y - 2, entryWidth, size.Height + 4), index));
            x -= 10;
        }
    }

    private void DrawBest(Canvas canvas, Func<double, double> px, Func<double, double?> py, Rect plot)
    {
        if (bestSeries is not { } name || series.FirstOrDefault(item => item.Name == name) is not { Hidden: false } item
            || BestPoint(name) is not { } best || py(best.Y) is not { } y) return;
        var center = new Point(px(best.X), y);
        Drawing.Add(canvas, Drawing.Circle(center, 5), Theme.Card.Color, item.Color, 2);
        var text = $"best {StudioFormatting.Number(best.Y, valueDigits)} @ {StudioFormatting.Number(best.X, 6)}";
        var size = Drawing.Measure(text, 10, mono: true);
        var origin = new Point(center.X + 8, center.Y - 6 - size.Height);
        if (origin.X + size.Width > plot.Right - 4) origin.X = center.X - size.Width - 8;
        if (origin.Y < plot.Top + 2) origin.Y = center.Y + 6;
        Drawing.TextAt(canvas, text, origin, 10, Theme.Muted.Color, mono: true);
    }

    private static int? NearestIndex(Series item, double x)
    {
        if (item.Xs.Count == 0) return null;
        if (item.Sorted)
        {
            int lower = 0, upper = item.Xs.Count - 1;
            while (upper - lower > 1)
            {
                var middle = (lower + upper) / 2;
                if (item.Xs[middle] < x) lower = middle;
                else upper = middle;
            }
            return Math.Abs(item.Xs[lower] - x) <= Math.Abs(item.Xs[upper] - x) ? lower : upper;
        }
        var best = 0;
        for (var index = 1; index < item.Xs.Count; index++)
        {
            if (Math.Abs(item.Xs[index] - x) < Math.Abs(item.Xs[best] - x)) best = index;
        }
        return best;
    }

    private void DrawReadout(Point point, Rect plot, double x, Func<double, double> px, Func<double, double?> py)
    {
        var lines = new List<(string Text, Color Color)>();
        double? cursorX = null;
        foreach (var item in series.Where(item => !item.Hidden))
        {
            if (NearestIndex(item, x) is not { } index) continue;
            cursorX ??= item.Xs[index];
            lines.Add(($"{item.Name}  {StudioFormatting.Number(item.Ys[index], valueDigits)}", item.Color));
            if (py(item.Ys[index]) is { } y) Drawing.Add(layer, Drawing.Circle(new Point(px(item.Xs[index]), y), 3), item.Color);
        }
        if (cursorX is not { } cx) return;
        Drawing.Add(layer, Drawing.Lines([new Point(px(cx), plot.Top), new Point(px(cx), plot.Bottom)]), stroke: Theme.Muted.Color,
                    dash: Drawing.Dash(3, 3));
        var header = (xLabel.Length == 0 ? "x" : xLabel) + "  " + StudioFormatting.Number(cx, 6);
        var lineHeight = Drawing.Measure("Xg", 10.5, mono: true).Height;
        var widest = Math.Max(Drawing.Measure(header, 10.5, FontWeights.SemiBold, mono: true).Width,
                              lines.Select(line => Drawing.Measure("● " + line.Text, 10.5, mono: true).Width).DefaultIfEmpty(0).Max());
        var boxSize = new Size(Math.Ceiling(widest) + 12, lineHeight * (lines.Count + 1) + 8);
        var origin = new Point(point.X + 12, plot.Top + 14);
        if (origin.X + boxSize.Width + 12 > plot.Right) origin.X = point.X - boxSize.Width - 22;
        var box = new Rect(origin, boxSize);
        Drawing.Add(layer, Drawing.RoundedRectangle(box, 5), Theme.WithAlpha(Theme.Card.Color, 0.95), Theme.CardBorder.Color);
        Drawing.TextAt(layer, header, new Point(box.X + 6, box.Y + 4), 10.5, Theme.Text.Color, FontWeights.SemiBold, mono: true);
        for (var index = 0; index < lines.Count; index++)
        {
            var y = box.Y + 4 + lineHeight * (index + 1);
            Drawing.TextAt(layer, "●", new Point(box.X + 6, y), 10.5, lines[index].Color, mono: true);
            Drawing.TextAt(layer, lines[index].Text, new Point(box.X + 6 + Drawing.Measure("● ", 10.5, mono: true).Width, y), 10.5,
                           Theme.Text.Color, mono: true);
        }
    }
}
