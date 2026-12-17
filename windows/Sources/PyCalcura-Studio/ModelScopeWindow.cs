using System.Globalization;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;

namespace PyCalcuraStudio;

/// Shows simulated signals over time (the counterpart of ModelScopeWindowController).
public sealed class ModelScopeWindow : Window
{
    private static int count;
    private readonly ModelScopeView view = new();
    private readonly Action onClose;

    public ModelScopeWindow(string title, Action onClose)
    {
        this.onClose = onClose;
        WindowSupport.Prepare(this, title, 640, 400, 320, 200, cascade: ++count);
        Content = view;
        Closed += (_, _) => this.onClose();
    }

    public IReadOnlyList<(string Name, List<double?> Values)> Series => view.Series;

    public void Show(List<double?> time, List<(string Name, List<double?> Values)> series)
    {
        view.Time = time;
        view.Series = series;
        view.Redraw();
        this.Front();
    }
}

public sealed class ModelScopeView : Grid
{
    public List<double?> Time { get; set; } = [];
    public List<(string Name, List<double?> Values)> Series { get; set; } = [];
    private Point? hover;
    private readonly Canvas layer = new() { IsHitTestVisible = false };

    public ModelScopeView()
    {
        Background = Theme.Resource("StudioCardBrush");
        Children.Add(layer);
        SizeChanged += (_, _) => Redraw();
        PointerMoved += (_, args) =>
        {
            hover = args.GetCurrentPoint(this).Position;
            Redraw();
        };
        PointerExited += (_, _) =>
        {
            hover = null;
            Redraw();
        };
        ActualThemeChanged += (_, _) =>
        {
            Theme.Dark = ActualTheme == ElementTheme.Dark;
            Redraw();
        };
    }

    private static List<double> Ticks(double low, double high, int count)
    {
        var span = high - low;
        if (!(span > 0) || !double.IsFinite(span)) return [low];
        var raw = span / Math.Max(count, 1);
        var magnitude = Math.Pow(10, Math.Floor(Math.Log10(raw)));
        var step = new[] { 1.0, 2, 5, 10 }.Select(factor => factor * magnitude).FirstOrDefault(value => value >= raw, raw);
        var values = new List<double>();
        for (var value = Math.Ceiling(low / step) * step; value <= high + step * 1e-9; value += step)
        {
            values.Add(Math.Abs(value) < step * 1e-9 ? 0 : value);
        }
        return values;
    }

    private static string Format(double value) => value.ToString("G6", CultureInfo.InvariantCulture);

    public void Redraw()
    {
        layer.Children.Clear();
        var width = ActualWidth;
        var height = ActualHeight;
        if (width <= 0 || height <= 0) return;
        var text = Theme.Text.Color;
        var muted = Theme.Muted.Color;
        var times = Time.OfType<double>().ToList();
        if (times.Count == 0 || Series.Count == 0)
        {
            Drawing.TextAt(layer, "No logged signals", new Point(20, height / 2), 11, muted);
            return;
        }
        double t0 = times[0], t1 = times[^1];
        double low = double.PositiveInfinity, high = double.NegativeInfinity;
        foreach (var (_, values) in Series)
        {
            foreach (var value in values)
            {
                if (value is not { } number || !double.IsFinite(number)) continue;
                low = Math.Min(low, number);
                high = Math.Max(high, number);
            }
        }
        if (!double.IsFinite(low))
        {
            low = -1;
            high = 1;
        }
        if (high - low < 1e-12)
        {
            low -= 1;
            high += 1;
        }
        var pad = (high - low) * 0.06;
        low -= pad;
        high += pad;
        double x0 = t0, x1 = t1 > t0 ? t1 : t0 + 1;
        var plot = new Rect(58, 16, Math.Max(width - 58 - 16, 10), Math.Max(height - 34 - 16, 10));
        double Px(double t) => plot.X + (t - x0) / (x1 - x0) * plot.Width;
        double Py(double v) => plot.Bottom - (v - low) / (high - low) * plot.Height;

        Drawing.Add(layer, new RectangleGeometry { Rect = plot }, Theme.Console.Color);
        var grid = Theme.WithAlpha(muted, 0.3);
        foreach (var tick in Ticks(x0, x1, Math.Max((int)(plot.Width / 90), 2)))
        {
            var x = Px(tick);
            Drawing.Add(layer, Drawing.Lines([new Point(x, plot.Top), new Point(x, plot.Bottom)]), stroke: grid, thickness: 0.5);
            var label = Format(tick);
            var size = Drawing.Measure(label, 10, mono: true);
            Drawing.TextAt(layer, label, new Point(x - size.Width / 2, plot.Bottom + 4), 10, muted, mono: true);
        }
        foreach (var tick in Ticks(low, high, Math.Max((int)(plot.Height / 50), 2)))
        {
            var y = Py(tick);
            Drawing.Add(layer, Drawing.Lines([new Point(plot.Left, y), new Point(plot.Right, y)]), stroke: grid, thickness: 0.5);
            var label = Format(tick);
            var size = Drawing.Measure(label, 10, mono: true);
            Drawing.TextAt(layer, label, new Point(plot.Left - size.Width - 5, y - size.Height / 2), 10, muted, mono: true);
        }
        Drawing.Add(layer, new RectangleGeometry { Rect = plot }, stroke: Theme.WithAlpha(text, 0.6), thickness: 1);

        var clip = new Canvas { Width = width, Height = height, Clip = new RectangleGeometry { Rect = plot }, IsHitTestVisible = false };
        layer.Children.Add(clip);
        var palette = CalcuraPalette.Colors;
        for (var index = 0; index < Series.Count; index++)
        {
            var geometry = new PathGeometry();
            PathFigure? figure = null;
            var values = Series[index].Values;
            for (var row = 0; row < Math.Min(Time.Count, values.Count); row++)
            {
                if (Time[row] is not { } t || values[row] is not { } value || !double.IsFinite(value))
                {
                    figure = null;
                    continue;
                }
                var point = new Point(Px(t), Py(value));
                if (figure is null)
                {
                    figure = new PathFigure { StartPoint = point, IsFilled = false };
                    geometry.Figures.Add(figure);
                }
                else
                {
                    figure.Segments.Add(new LineSegment { Point = point });
                }
            }
            Drawing.Add(clip, geometry, stroke: palette[index % palette.Length], thickness: 1.5);
        }

        // Legend.
        var legendY = plot.Top + 6;
        for (var index = 0; index < Series.Count; index++)
        {
            var name = Series[index].Name;
            var size = Drawing.Measure(name, 11);
            var x = plot.Right - size.Width - 30;
            Drawing.Add(layer, new RectangleGeometry { Rect = new Rect(x, legendY + size.Height / 2 - 1, 16, 2.5) }, palette[index % palette.Length]);
            Drawing.TextAt(layer, name, new Point(x + 20, legendY), 11, text);
            legendY += size.Height + 2;
        }

        // Readout at the pointer.
        if (hover is not { } pointer || !Drawing.Contains(plot, pointer)) return;
        var target = x0 + (pointer.X - plot.X) / plot.Width * (x1 - x0);
        var nearest = 0;
        var best = double.PositiveInfinity;
        for (var row = 0; row < Time.Count; row++)
        {
            if (Time[row] is not { } t || Math.Abs(t - target) >= best) continue;
            best = Math.Abs(t - target);
            nearest = row;
        }
        if (Time[nearest] is not { } tn) return;
        Drawing.Add(layer, Drawing.Lines([new Point(Px(tn), plot.Top), new Point(Px(tn), plot.Bottom)]), stroke: muted, thickness: 1,
                    dash: Drawing.Dash(3, 3));
        var lines = new List<string> { $"t = {Format(tn)}" };
        foreach (var (name, values) in Series)
        {
            if (nearest < values.Count) lines.Add($"{name} = " + (values[nearest] is { } value ? Format(value) : "–"));
        }
        var rowSize = Drawing.Measure("Ag", 10, mono: true);
        var boxWidth = lines.Max(line => Drawing.Measure(line, 10, mono: true).Width) + 8;
        var boxHeight = lines.Count * rowSize.Height + 6;
        var origin = new Point(pointer.X + 10, plot.Bottom - boxHeight - 8);
        if (origin.X + boxWidth > plot.Right) origin.X = pointer.X - boxWidth - 18;
        Drawing.Add(layer, Drawing.RoundedRectangle(new Rect(origin.X, origin.Y, boxWidth, boxHeight), 4), Theme.WithAlpha(Theme.Card.Color, 0.92));
        for (var index = 0; index < lines.Count; index++)
        {
            Drawing.TextAt(layer, lines[index], new Point(origin.X + 4, origin.Y + 3 + index * rowSize.Height), 10, text, mono: true);
        }
    }
}
