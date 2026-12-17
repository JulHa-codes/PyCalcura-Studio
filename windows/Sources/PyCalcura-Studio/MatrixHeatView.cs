using System.Text.Json.Nodes;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;
using Windows.UI;

namespace PyCalcuraStudio;

/// Heat map for confusion and correlation matrices (Network Lab, Optimizer Studio; the counterpart of
/// MatrixHeatView.swift).
///
/// Row and column labels, value annotations with automatic text contrast, the sequential "calcura" colormap (the same
/// stops as `plot_types.py`) or a diverging blue–neutral–orange map for −1…1, optional row normalisation (confusion
/// matrices: share of each true class), a colour bar and a hover readout.
public sealed class MatrixHeatView : Grid
{
    public enum ScaleKind
    {
        /// "calcura" plum-to-cream map from the minimum (or 0) to the maximum.
        Sequential,
        /// Blue (−1) – neutral (0) – orange (+1), symmetric around zero; for correlations.
        Diverging,
    }

    /// Values by row; NaN cells stay empty.
    public IReadOnlyList<IReadOnlyList<double>> Matrix => matrix;
    public IReadOnlyList<string> RowLabels => rowLabels;
    public IReadOnlyList<string> ColumnLabels => columnLabels;
    private List<double[]> matrix = [];
    private List<string> rowLabels = [];
    private List<string> columnLabels = [];
    private string rowTitle = "";
    private string columnTitle = "";
    private ScaleKind scale = ScaleKind.Sequential;
    private bool normalizeRows;
    private bool showsValues = true;
    private bool showsColorBar = true;
    private int valueDigits = 3;
    private (double Lo, double Hi)? range;
    private string emptyMessage = "No matrix yet";

    public string RowTitle { get => rowTitle; set { rowTitle = value; Redraw(); } }
    public string ColumnTitle { get => columnTitle; set { columnTitle = value; Redraw(); } }
    public ScaleKind ColorScale { get => scale; set { scale = value; Redraw(); } }
    /// Shows each row divided by its sum (values and colours); the readout still gives the raw value.
    public bool NormalizeRows { get => normalizeRows; set { normalizeRows = value; Redraw(); } }
    public bool ShowsValues { get => showsValues; set { showsValues = value; Redraw(); } }
    public bool ShowsColorBar { get => showsColorBar; set { showsColorBar = value; Redraw(); } }
    /// Significant digits of the annotations.
    public int ValueDigits { get => valueDigits; set { valueDigits = value; Redraw(); } }
    /// Fixed colour range; default: 0…max (sequential) or −max|v|…max|v| capped to −1…1 (diverging).
    public (double Lo, double Hi)? Range { get => range; set { range = value; Redraw(); } }
    public string EmptyMessage { get => emptyMessage; set { emptyMessage = value; Redraw(); } }
    /// Called with (row, column) under the pointer, or null.
    public Action<(int Row, int Column)?> OnHover { get; set; } = _ => { };

    private (int Row, int Column)? hoverCell;
    private Rect grid;
    private double cellSize;
    private readonly Canvas layer = new() { IsHitTestVisible = false };

    /// "calcura" colormap stops (plot_types._COLORMAP_STOPS).
    public static readonly uint[] CalcuraStops = [0x1d1135, 0x4b1d5e, 0x8a2a6b, 0xc9476a, 0xec7f5f, 0xf9b97c, 0xfdf0c4];

    public MatrixHeatView()
    {
        Background = Theme.Transparent;
        Children.Add(layer);
        SizeChanged += (_, _) => Redraw();
        PointerMoved += (_, args) => MovePointer(args.GetCurrentPoint(this).Position);
        PointerExited += (_, _) =>
        {
            hoverCell = null;
            OnHover(null);
            Redraw();
        };
        ActualThemeChanged += (_, _) =>
        {
            Theme.Dark = ActualTheme == ElementTheme.Dark;
            Redraw();
        };
        AutomationProperties.SetName(this, "Matrix");
    }

    /// Sets the matrix; labels default to 1…n.
    public void Set(IReadOnlyList<IReadOnlyList<double>> values, IReadOnlyList<string>? rowLabels = null,
                    IReadOnlyList<string>? columnLabels = null)
    {
        var columns = values.Count == 0 ? 0 : values.Max(row => row.Count);
        matrix = [.. values.Select(row => row.Concat(Enumerable.Repeat(double.NaN, columns - row.Count)).ToArray())];
        this.rowLabels = rowLabels is null ? [.. Enumerable.Range(1, values.Count).Select(index => index.ToString())] : [.. rowLabels];
        this.columnLabels = columnLabels is null ? [.. Enumerable.Range(1, columns).Select(index => index.ToString())] : [.. columnLabels];
        hoverCell = null;
        AutomationProperties.SetName(this, $"Matrix {values.Count} × {columns}");
        Redraw();
    }

    /// Sets a matrix from a JSON array of arrays (numbers or null).
    public void Set(JsonNode? json, IReadOnlyList<string>? rowLabels = null, IReadOnlyList<string>? columnLabels = null)
    {
        var rows = (json as JsonArray ?? []).Select(row =>
            (IReadOnlyList<double>)(row as JsonArray ?? []).Select(value => StudioFormatting.Double(value) ?? double.NaN).ToList()).ToList();
        Set(rows, rowLabels, columnLabels);
    }

    /// The displayed value of a cell (row-normalised when `NormalizeRows`).
    public double DisplayValue(int row, int column)
    {
        if (row < 0 || row >= matrix.Count || column < 0 || column >= matrix[row].Length) return double.NaN;
        var value = matrix[row][column];
        if (!normalizeRows) return value;
        var sum = matrix[row].Where(double.IsFinite).Sum();
        return sum != 0 ? value / sum : double.NaN;
    }

    // MARK: Colours

    private static (double R, double G, double B) Components(uint hex) =>
        (((hex >> 16) & 0xFF) / 255.0, ((hex >> 8) & 0xFF) / 255.0, (hex & 0xFF) / 255.0);

    private static Color Interpolate(uint[] stops, double t)
    {
        var clamped = Math.Min(Math.Max(double.IsFinite(t) ? t : 0, 0), 1);
        var position = clamped * (stops.Length - 1);
        var index = Math.Min((int)position, stops.Length - 2);
        var fraction = position - index;
        var a = Components(stops[index]);
        var b = Components(stops[index + 1]);
        byte Channel(double first, double second) => (byte)Math.Round((first + (second - first) * fraction) * 255);
        return Color.FromArgb(255, Channel(a.R, b.R), Channel(a.G, b.G), Channel(a.B, b.B));
    }

    /// Colour of the "calcura" map at t ∈ [0, 1].
    public static Color CalcuraColor(double t) => Interpolate(CalcuraStops, t);

    /// Diverging colour at t ∈ [−1, 1]; the neutral middle follows the theme.
    public static Color DivergingColor(double t, bool dark) =>
        Interpolate(dark ? [0x6EA8FF, 0x2A2F35, 0xFF8A5B] : [0x2B6FD6, 0xF4F6F8, 0xE4572E], (t + 1) / 2);

    private (double Lo, double Hi) ColorRange()
    {
        if (range is { } fixedRange) return fixedRange;
        var values = new List<double>();
        for (var row = 0; row < matrix.Count; row++)
        {
            for (var column = 0; column < matrix[row].Length; column++)
            {
                var value = DisplayValue(row, column);
                if (double.IsFinite(value)) values.Add(value);
            }
        }
        if (scale == ScaleKind.Diverging)
        {
            var limit = values.Count == 0 ? 1 : values.Max(Math.Abs);
            var bound = limit <= 1 ? 1 : limit;
            return (-bound, bound);
        }
        var low = Math.Min(values.Count == 0 ? 0 : values.Min(), 0);
        var high = values.Count == 0 ? 1 : values.Max();
        return (low, high > low ? high : low + 1);
    }

    private Color? ColorFor(double value, (double Lo, double Hi) range)
    {
        if (!double.IsFinite(value)) return null;
        var span = range.Hi - range.Lo;
        if (scale == ScaleKind.Sequential) return CalcuraColor(span > 0 ? (value - range.Lo) / span : 0);
        var limit = Math.Max(Math.Abs(range.Lo), Math.Abs(range.Hi));
        return DivergingColor(limit > 0 ? value / limit : 0, Theme.Dark);
    }

    private static Color TextColor(Color fill)
    {
        static double Linear(double c) => c <= 0.04045 ? c / 12.92 : Math.Pow((c + 0.055) / 1.055, 2.4);
        var luminance = 0.2126 * Linear(fill.R / 255.0) + 0.7152 * Linear(fill.G / 255.0) + 0.0722 * Linear(fill.B / 255.0);
        return luminance > 0.33 ? Color.FromArgb(255, 20, 20, 20) : Color.FromArgb(245, 255, 255, 255);
    }

    // MARK: Interaction

    private void MovePointer(Point point)
    {
        (int, int)? cell = null;
        if (Drawing.Contains(grid, point) && cellSize > 0)
        {
            var row = (int)((point.Y - grid.Y) / cellSize);
            var column = (int)((point.X - grid.X) / cellSize);
            if (row >= 0 && row < matrix.Count && column >= 0 && column < matrix[row].Length) cell = (row, column);
        }
        if (cell == hoverCell) return;
        hoverCell = cell;
        OnHover(cell);
        Redraw();
    }

    // MARK: Drawing

    public void Redraw()
    {
        layer.Children.Clear();
        var width = ActualWidth;
        var height = ActualHeight;
        if (width <= 0 || height <= 0) return;
        Drawing.Add(layer, Drawing.RoundedRectangle(new Rect(0, 0, width, height), 6), Theme.Card.Color);
        var labelColor = Theme.WithAlpha(Theme.Text.Color, 0.75);
        var muted = Theme.Muted.Color;
        var rows = matrix.Count;
        var columns = rows == 0 ? 0 : matrix[0].Length;
        if (rows == 0 || columns == 0)
        {
            Drawing.Text(layer, emptyMessage, new Point(width / 2, height / 2), 10.5, labelColor, width - 20);
            grid = default;
            return;
        }
        var rowLabelWidth = Math.Min(rowLabels.Select(label => Drawing.Measure(label, 10.5).Width).DefaultIfEmpty(0).Max(), width * 0.3);
        var maxColumnLabel = columnLabels.Select(label => Drawing.Measure(label, 10.5).Width).DefaultIfEmpty(0).Max();
        var colorBarWidth = showsColorBar ? 58.0 : 0;
        var leading = 10 + (rowTitle.Length == 0 ? 0 : 18) + rowLabelWidth + 6;
        var available = width - leading - 12 - colorBarWidth;
        var estimatedCell = available / columns;
        var rotate = maxColumnLabel > estimatedCell - 4;
        var columnLabelHeight = rotate ? Math.Min(maxColumnLabel, 90) * 0.75 + 8 : 16;
        var top = 10 + (columnTitle.Length == 0 ? 0 : 18) + columnLabelHeight;
        var free = height - top - 12;
        var side = Math.Max(Math.Min(available / columns, free / rows), 4);
        cellSize = side;
        grid = new Rect(leading, top, side * columns, side * rows);

        var colorRange = ColorRange();
        var valueSize = Math.Min(Math.Max(side * 0.26, 8), 12);
        for (var row = 0; row < rows; row++)
        {
            for (var column = 0; column < columns; column++)
            {
                var cell = new Rect(grid.X + column * side, grid.Y + row * side, side, side);
                var value = DisplayValue(row, column);
                if (ColorFor(value, colorRange) is not { } fill)
                {
                    Drawing.Add(layer, new RectangleGeometry { Rect = Drawing.Inset(cell, 0.5, 0.5) }, Theme.CardBorder.Color);
                    continue;
                }
                Drawing.Add(layer, new RectangleGeometry { Rect = Drawing.Inset(cell, 0.5, 0.5) }, fill);
                if (!showsValues || side < 22) continue;
                var text = Annotation(value);
                var size = Drawing.Measure(text, valueSize, FontWeights.Medium, mono: true);
                if (size.Width < side - 2)
                {
                    Drawing.TextAt(layer, text, new Point(cell.X + side / 2 - size.Width / 2, cell.Y + side / 2 - size.Height / 2), valueSize,
                                   TextColor(fill), FontWeights.Medium, mono: true);
                }
            }
        }
        // Frame around the cell under the pointer.
        if (hoverCell is { } hovered)
        {
            var cell = new Rect(grid.X + hovered.Column * side, grid.Y + hovered.Row * side, side, side);
            Drawing.Add(layer, new RectangleGeometry { Rect = Drawing.Inset(cell, 1, 1) }, stroke: Theme.Text.Color, thickness: 2);
        }

        // Labels.
        for (var row = 0; row < Math.Min(rows, rowLabels.Count); row++)
        {
            var text = Drawing.Fit(rowLabels[row], 10.5, rowLabelWidth);
            var size = Drawing.Measure(text, 10.5);
            Drawing.TextAt(layer, text, new Point(grid.X - 6 - size.Width, grid.Y + row * side + (side - size.Height) / 2), 10.5, labelColor);
        }
        for (var column = 0; column < Math.Min(columns, columnLabels.Count); column++)
        {
            var text = columnLabels[column];
            var size = Drawing.Measure(text, 10.5);
            var x = grid.X + column * side + side / 2;
            if (rotate)
            {
                var block = Drawing.TextAt(layer, text, new Point(x, grid.Y - 4 - size.Height / 2), 10.5, labelColor);
                // Rotated by −45°, the text rises to the upper right from the top of its column.
                block.RenderTransformOrigin = new Point(0, 0.5);
                block.RenderTransform = new RotateTransform { Angle = -45 };
            }
            else
            {
                Drawing.TextAt(layer, text, new Point(x - size.Width / 2, grid.Y - size.Height - 3), 10.5, labelColor);
            }
        }
        if (columnTitle.Length > 0)
        {
            var size = Drawing.Measure(columnTitle, 10.5, FontWeights.SemiBold);
            Drawing.TextAt(layer, columnTitle, new Point(grid.X + grid.Width / 2 - size.Width / 2, 8), 10.5, muted, FontWeights.SemiBold);
        }
        if (rowTitle.Length > 0)
        {
            var size = Drawing.Measure(rowTitle, 10.5, FontWeights.SemiBold);
            var block = Drawing.TextAt(layer, rowTitle, new Point(10, grid.Y + grid.Height / 2 + size.Width / 2), 10.5, muted, FontWeights.SemiBold);
            block.RenderTransform = new RotateTransform { Angle = -90 };
        }
        if (showsColorBar) DrawColorBar(colorRange, labelColor);
        if (hoverCell is { } readout) DrawReadout(readout.Row, readout.Column, width, height);
    }

    private string Annotation(double value)
    {
        if (normalizeRows && scale == ScaleKind.Sequential) return $"{value * 100:F0}%";
        return StudioFormatting.Number(value, valueDigits);
    }

    private void DrawColorBar((double Lo, double Hi) colorRange, Color labelColor)
    {
        var bar = new Rect(grid.Right + 14, grid.Y, 10, grid.Height);
        var steps = Math.Max((int)(bar.Height / 2), 2);
        for (var index = 0; index < steps; index++)
        {
            var t = 1 - index / (double)(steps - 1);
            var value = colorRange.Lo + t * (colorRange.Hi - colorRange.Lo);
            if (ColorFor(value, colorRange) is not { } fill) continue;
            Drawing.Add(layer, new RectangleGeometry
            {
                Rect = new Rect(bar.X, bar.Y + index * bar.Height / steps, bar.Width, bar.Height / steps + 0.5),
            }, fill);
        }
        Drawing.Add(layer, new RectangleGeometry { Rect = bar }, stroke: Theme.CardBorder.Color);
        var middle = (colorRange.Lo + colorRange.Hi) / 2;
        foreach (var (value, y) in new[] { (colorRange.Hi, bar.Top), (middle, bar.Y + bar.Height / 2), (colorRange.Lo, bar.Bottom) })
        {
            var text = normalizeRows && scale == ScaleKind.Sequential ? $"{value * 100:F0}%" : StudioFormatting.Number(value, 3);
            var size = Drawing.Measure(text, 10.5);
            Drawing.TextAt(layer, text, new Point(bar.Right + 4, Math.Min(Math.Max(y - size.Height / 2, bar.Top - 2), bar.Bottom - size.Height + 2)),
                           10.5, labelColor);
        }
    }

    private void DrawReadout(int row, int column, double width, double height)
    {
        var raw = matrix[row][column];
        var first = $"{(rowTitle.Length == 0 ? "row" : rowTitle)} {(row < rowLabels.Count ? rowLabels[row] : "")} · "
                    + $"{(columnTitle.Length == 0 ? "column" : columnTitle)} {(column < columnLabels.Count ? columnLabels[column] : "")}";
        var second = StudioFormatting.Number(raw, 6);
        if (normalizeRows) second += "  (" + StudioFormatting.Percent(DisplayValue(row, column)) + " of row)";
        var a = Drawing.Measure(first, 10.5, mono: true);
        var b = Drawing.Measure(second, 10.5, mono: true);
        var size = new Size(Math.Max(a.Width, b.Width), a.Height + b.Height);
        var cell = new Rect(grid.X + column * cellSize, grid.Y + row * cellSize, cellSize, cellSize);
        var origin = new Point(cell.Right + 6, cell.Bottom + 4);
        if (origin.X + size.Width + 12 > width) origin.X = cell.Left - size.Width - 18;
        if (origin.Y + size.Height + 8 > height) origin.Y = cell.Top - size.Height - 12;
        origin.X = Math.Max(origin.X, 4);
        origin.Y = Math.Max(origin.Y, 4);
        var box = new Rect(origin, new Size(Math.Ceiling(size.Width) + 12, Math.Ceiling(size.Height) + 8));
        Drawing.Add(layer, Drawing.RoundedRectangle(box, 5), Theme.WithAlpha(Theme.Card.Color, 0.96), Theme.CardBorder.Color);
        Drawing.TextAt(layer, first, new Point(box.X + 6, box.Y + 4), 10.5, Theme.Text.Color, mono: true);
        Drawing.TextAt(layer, second, new Point(box.X + 6, box.Y + 4 + a.Height), 10.5, Theme.Text.Color, mono: true);
    }
}
