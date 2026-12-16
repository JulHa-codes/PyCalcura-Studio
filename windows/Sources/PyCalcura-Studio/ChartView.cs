using System.Globalization;
using System.Text.Json.Nodes;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.UI.Xaml.Shapes;
using Windows.Foundation;
using Windows.UI;
using Path = Microsoft.UI.Xaml.Shapes.Path;

namespace PyCalcuraStudio;

/// Pointer interaction of a figure window (axes toolbar modes).
public enum PlotMode { ZoomIn, ZoomOut, Pan, DataTip, Cursor, Rotate }

public static class PlotModes
{
    public static readonly PlotMode[] All = Enum.GetValues<PlotMode>();

    public static string Title(this PlotMode mode) =>
        new[] { "Zoom In", "Zoom Out", "Pan", "Value Labels", "Crosshair", "Rotate" }[(int)mode];

    public static string Glyph(this PlotMode mode) =>
        new[] { "\uE8A3", "\uE71F", "\uE7C2", "\uE8BD", "\uF272", "\uE7AD" }[(int)mode];

    public static string Hint(this PlotMode mode) => new[]
    {
        "Drag a rectangle to zoom, or click to zoom in. Drag along one axis to zoom that axis only.",
        "Click to zoom out around a point.",
        "Drag to move the visible range.",
        "Click a data point to add a value label. Alt-click removes the nearest label.",
        "Move the pointer to read data coordinates.",
        "Drag a 3-D axes to change the view angles.",
    }[(int)mode];
}

/// Position and limits of one axes in chart view coordinates (y grows downwards).
public readonly record struct AxesGeometry(int Panel, Rect Rect, (double Lo, double Hi) X, (double Lo, double Hi) Y,
                                           bool XLog, bool YLog, bool Spatial)
{
    public static double Forward(double value, bool log) => log ? Math.Log10(Math.Max(value, double.Epsilon)) : value;
    public static double Inverse(double value, bool log) => log ? Math.Pow(10, value) : value;

    public (double Lo, double Hi) TX => (Forward(X.Lo, XLog), Forward(X.Hi, XLog));
    public (double Lo, double Hi) TY => (Forward(Y.Lo, YLog), Forward(Y.Hi, YLog));

    public (double X, double Y) Data(Point point)
    {
        var fx = (point.X - Rect.Left) / Rect.Width;
        var fy = (Rect.Bottom - point.Y) / Rect.Height;
        var (x0, x1) = TX;
        var (y0, y1) = TY;
        return (Inverse(x0 + fx * (x1 - x0), XLog), Inverse(y0 + fy * (y1 - y0), YLog));
    }

    public Point? Point(double x, double y)
    {
        if (Spatial || (XLog && x <= 0) || (YLog && y <= 0)) return null;
        var (x0, x1) = TX;
        var (y0, y1) = TY;
        if (x1 == x0 || y1 == y0) return null;
        var fx = (Forward(x, XLog) - x0) / (x1 - x0);
        var fy = (Forward(y, YLog) - y0) / (y1 - y0);
        return new Point(Rect.Left + fx * Rect.Width, Rect.Bottom - fy * Rect.Height);
    }

    /// Size of one screen point in (logarithmic) data units.
    public double XPerPoint => Math.Abs(TX.Hi - TX.Lo) / Math.Max(Rect.Width, 1);
    public double YPerPoint => Math.Abs(TY.Hi - TY.Lo) / Math.Max(Rect.Height, 1);
}

/// Visible limits chosen interactively for one axes; null keeps the automatic limit.
public sealed record AxesView((double Lo, double Hi)? X, (double Lo, double Hi)? Y);

public sealed record DataTip(int Panel, double X, double Y, IReadOnlyList<string> Lines);

/// The worker's plot reply: a raster PNG with the axes positions, or line data for the native preview.
public sealed class ChartData
{
    public sealed record AxesEntry(int Panel, Rect Rect, (double, double)? X, (double, double)? Y, bool XLog, bool YLog, bool Spatial);

    public string Title { get; private init; } = "";
    public string XLabel { get; private init; } = "";
    public string YLabel { get; private init; } = "";
    public (double Lo, double Hi) X { get; private init; } = (0, 1);
    public (double Lo, double Hi) Y { get; private init; } = (0, 1);
    public List<List<Point?>> Series { get; private init; } = [];
    public byte[]? Png { get; private init; }
    public int PngWidth { get; private init; }
    public int PngHeight { get; private init; }
    public List<AxesEntry> Axes { get; private init; } = [];
    public bool Grid { get; private init; } = true;

    public static ChartData? From(JsonObject values)
    {
        var title = values.Str("title") ?? "";
        var xlabel = values.Str("xlabel") ?? "";
        var ylabel = values.Str("ylabel") ?? "";
        var grid = values.Bool("grid") ?? true;
        if (values.Str("png") is { } png)
        {
            byte[] bytes;
            try { bytes = Convert.FromBase64String(png); }
            catch (FormatException) { return null; }
            // PNG: signature, then the IHDR chunk with big-endian width and height.
            if (bytes.Length < 24 || bytes[1] != (byte)'P' || bytes[2] != (byte)'N' || bytes[3] != (byte)'G') return null;
            var width = (bytes[16] << 24) | (bytes[17] << 16) | (bytes[18] << 8) | bytes[19];
            var height = (bytes[20] << 24) | (bytes[21] << 16) | (bytes[22] << 8) | bytes[23];
            if (width <= 0 || height <= 0) return null;
            var entries = new List<AxesEntry>();
            foreach (var entry in values.Objects("axes"))
            {
                if (entry.Int("panel") is not { } panel || entry.Arr("rect")?.Select(Json.AsDouble).ToList() is not { Count: 4 } rect
                    || rect.Any(value => value is not { } number || !double.IsFinite(number))) continue;
                var spatial = entry.Bool("spatial") ?? false;
                (double, double)? Limits(string key) =>
                    entry.Arr(key)?.Select(Json.AsDouble).ToList() is { Count: 2 } pair && pair[0] is { } a && pair[1] is { } b && a != b
                        ? (a, b) : null;
                var xr = Limits("xlim");
                var yr = Limits("ylim");
                if (!spatial && (xr is null || yr is null)) continue;
                entries.Add(new AxesEntry(panel, new Rect(rect[0]!.Value, rect[1]!.Value, Math.Max(0, rect[2]!.Value), Math.Max(0, rect[3]!.Value)),
                                          xr, yr, entry.Bool("xlog") ?? false, entry.Bool("ylog") ?? false, spatial));
            }
            return new ChartData
            {
                Title = title, XLabel = xlabel, YLabel = ylabel, Grid = grid, Png = bytes, PngWidth = width, PngHeight = height, Axes = entries,
            };
        }
        if (values.Double("xmin") is not { } xmin || values.Double("xmax") is not { } xmax
            || values.Double("ymin") is not { } ymin || values.Double("ymax") is not { } ymax
            || !(xmin < xmax) || !(ymin < ymax) || values.Arr("series") is not { } lines) return null;
        var series = lines.Select(line => (line as JsonArray)?.Select(point =>
            point is JsonArray { Count: 2 } pair && Json.AsDouble(pair[0]) is { } x && Json.AsDouble(pair[1]) is { } y
                ? new Point(x, y) : (Point?)null).ToList() ?? []).ToList();
        return new ChartData { Title = title, XLabel = xlabel, YLabel = ylabel, Grid = grid, X = (xmin, xmax), Y = (ymin, ymax), Series = series };
    }
}

/// Draws a figure (raster preview or native lines) with zoom/pan/crosshair/value-label overlays and handles the
/// pointer interaction of the plot window.
public sealed class ChartView : UserControl
{
    public PlotWindow? Controller;
    public Action<string>? OnFirstDraw;
    private ChartData? data;
    private BitmapImage? bitmap;
    private readonly List<DataTip> dataTips = [];
    private PlotMode? mode;
    private PlotSelection highlight = PlotSelection.Whole;
    private bool drawn;
    private Point? dragStart;
    private Point? dragEnd;
    private AxesGeometry? dragGeometry;
    private Point panShift;
    private Point? hover;
    private readonly Canvas canvas = new() { Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent) };
    private readonly Image image = new() { Stretch = Stretch.Fill };
    private readonly Image shiftedImage = new() { Stretch = Stretch.Fill };
    private readonly Canvas overlay = new() { IsHitTestVisible = false };
    private readonly FontFamily mono = new("Cascadia Mono, Consolas");

    public ChartView()
    {
        IsTabStop = true;
        UseSystemFocusVisuals = false;
        Background = new SolidColorBrush(Microsoft.UI.Colors.White);
        var root = new Grid();
        root.Children.Add(canvas);
        root.Children.Add(overlay);
        Content = root;
        canvas.Children.Add(image);
        canvas.Children.Add(shiftedImage);
        SizeChanged += (_, _) => Redraw();
        PointerMoved += Chart_PointerMoved;
        PointerExited += (_, _) =>
        {
            hover = null;
            Controller?.ShowCoordinates("");
            if (mode == PlotMode.Cursor) DrawOverlays();
        };
        PointerPressed += Chart_PointerPressed;
        PointerReleased += Chart_PointerReleased;
        PointerCanceled += (_, _) => EndDrag();
        PointerCaptureLost += (_, _) => { if (dragStart is not null) EndDrag(); };
        PointerWheelChanged += Chart_PointerWheelChanged;
        DoubleTapped += (_, e) =>
        {
            if (Geometry(e.GetPosition(this)) is null) return;
            Controller?.RestoreView();
            e.Handled = true;
        };
        KeyDown += Chart_KeyDown;
        ContextFlyout = new MenuFlyout();
        ((MenuFlyout)ContextFlyout).Opening += (sender, _) => BuildContextMenu((MenuFlyout)sender!);
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(this, "Plot area");
    }

    public ChartData? Data
    {
        get => data;
        set
        {
            data = value;
            panShift = default;
            if (value?.Png is { } png)
            {
                var source = new BitmapImage();
                source.SetSource(new MemoryStream(png).AsRandomAccessStream());
                bitmap = source;
            }
            else
            {
                bitmap = null;
            }
            Redraw();
        }
    }

    public IReadOnlyList<DataTip> DataTips => dataTips;

    public void AddTip(DataTip tip)
    {
        dataTips.Add(tip);
        DrawOverlays();
    }

    public void ClearTips()
    {
        dataTips.Clear();
        DrawOverlays();
    }

    public PlotMode? Mode
    {
        get => mode;
        set
        {
            mode = value;
            UpdateCursor(null);
            DrawOverlays();
        }
    }

    public PlotSelection Highlight
    {
        get => highlight;
        set
        {
            highlight = value;
            if (data?.Png is null) Redraw();
        }
    }

    private Brush Foreground1 => Theme.Dark ? new SolidColorBrush(Color.FromArgb(255, 230, 234, 238)) : new SolidColorBrush(Color.FromArgb(255, 27, 31, 35));

    /// Plot area of the native preview.
    private Rect PlotRect => new(88, 39, Math.Max(1, ActualWidth - 112), Math.Max(1, ActualHeight - 101));

    /// Where the raster preview is drawn: fitted into the view, centered.
    private Rect ImageRect()
    {
        if (data is not { PngWidth: > 0 } chart) return default;
        var scale = Math.Min(ActualWidth / chart.PngWidth, ActualHeight / chart.PngHeight);
        var width = chart.PngWidth * scale;
        var height = chart.PngHeight * scale;
        return new Rect((ActualWidth - width) / 2, (ActualHeight - height) / 2, width, height);
    }

    /// The axes of the current plot in view coordinates.
    public List<AxesGeometry> Geometries
    {
        get
        {
            if (data is null) return [];
            if (data.Png is null)
            {
                return [new AxesGeometry(1, PlotRect, data.X, data.Y, false, false, false)];
            }
            var frame = ImageRect();
            return data.Axes.Select(entry => new AxesGeometry(entry.Panel,
                new Rect(frame.X + entry.Rect.X * frame.Width, frame.Y + (1 - entry.Rect.Y - entry.Rect.Height) * frame.Height,
                         entry.Rect.Width * frame.Width, entry.Rect.Height * frame.Height),
                entry.X ?? (0, 1), entry.Y ?? (0, 1), entry.XLog, entry.YLog, entry.Spatial)).ToList();
        }
    }

    private AxesGeometry? Geometry(Point point)
    {
        foreach (var geometry in Geometries)
        {
            var rect = geometry.Rect;
            if (point.X >= rect.Left - 2 && point.X <= rect.Right + 2 && point.Y >= rect.Top - 2 && point.Y <= rect.Bottom + 2) return geometry;
        }
        return null;
    }

    private static bool Contains(Rect rect, Point point, double inset = 0) =>
        point.X >= rect.Left - inset && point.X <= rect.Right + inset && point.Y >= rect.Top - inset && point.Y <= rect.Bottom + inset;

    // MARK: Drawing

    private void Redraw()
    {
        Background = new SolidColorBrush(Theme.Dark ? Color.FromArgb(255, 30, 30, 30) : Microsoft.UI.Colors.White);
        canvas.Children.Clear();
        canvas.Children.Add(image);
        canvas.Children.Add(shiftedImage);
        image.Source = null;
        shiftedImage.Source = null;
        if (data is null || ActualWidth <= 0 || ActualHeight <= 0)
        {
            overlay.Children.Clear();
            return;
        }
        if (data.Png is not null && bitmap is not null)
        {
            DrawImage();
        }
        else
        {
            DrawNative(data);
        }
        DrawOverlays();
        FirstDraw(data.Title);
    }

    private void DrawImage()
    {
        var frame = ImageRect();
        image.Source = bitmap;
        Place(image, frame);
        image.Clip = null;
        if ((panShift.X != 0 || panShift.Y != 0) && dragGeometry is { } geometry)
        {
            // The panned axes moves with the drag; the rest of the figure stays in place.
            var rect = geometry.Rect;
            image.Clip = null;
            var cover = new Rectangle { Width = rect.Width, Height = rect.Height, Fill = Background };
            Place(cover, rect);
            canvas.Children.Insert(1, cover);
            shiftedImage.Source = bitmap;
            Place(shiftedImage, new Rect(frame.X + panShift.X, frame.Y + panShift.Y, frame.Width, frame.Height));
            shiftedImage.Clip = new RectangleGeometry
            {
                Rect = new Rect(rect.X - frame.X - panShift.X, rect.Y - frame.Y - panShift.Y, rect.Width, rect.Height),
            };
        }
    }

    private static void Place(FrameworkElement element, Rect rect)
    {
        Canvas.SetLeft(element, rect.X);
        Canvas.SetTop(element, rect.Y);
        element.Width = Math.Max(0, rect.Width);
        element.Height = Math.Max(0, rect.Height);
    }

    private TextBlock Label(string text, double size = 11, bool bold = false) => new()
    {
        Text = text, FontSize = size, Foreground = Foreground1,
        FontWeight = bold ? Microsoft.UI.Text.FontWeights.SemiBold : Microsoft.UI.Text.FontWeights.Normal,
    };

    /// Adds a label at a point: alignment 0 = left edge, 0.5 = centered, 1 = right edge; y is the label's center.
    private void AddLabel(Canvas target, string text, double x, double y, double alignment, double size = 11, bool bold = false, double angle = 0)
    {
        if (text.Length == 0) return;
        var label = Label(text, size, bold);
        label.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        var width = label.DesiredSize.Width;
        var height = label.DesiredSize.Height;
        Canvas.SetLeft(label, x - width * alignment);
        Canvas.SetTop(label, y - height / 2);
        if (angle != 0)
        {
            label.RenderTransformOrigin = new Point(0.5, 0.5);
            label.RenderTransform = new RotateTransform { Angle = angle };
        }
        target.Children.Add(label);
    }

    private void DrawNative(ChartData chart)
    {
        var box = PlotRect;
        var xSpan = chart.X.Hi - chart.X.Lo;
        var ySpan = chart.Y.Hi - chart.Y.Lo;
        if (!double.IsFinite(xSpan) || !double.IsFinite(ySpan)) return;
        var gridBrush = new SolidColorBrush(Theme.Dark ? Color.FromArgb(60, 255, 255, 255) : Color.FromArgb(40, 0, 0, 0));
        for (var tick = 0; tick <= 4; tick++)
        {
            var fraction = tick / 4.0;
            var x = box.Left + fraction * box.Width;
            var y = box.Bottom - fraction * box.Height;
            if (chart.Grid)
            {
                canvas.Children.Add(new Line { X1 = x, Y1 = box.Top, X2 = x, Y2 = box.Bottom, Stroke = gridBrush, StrokeThickness = 1 });
                canvas.Children.Add(new Line { X1 = box.Left, Y1 = y, X2 = box.Right, Y2 = y, Stroke = gridBrush, StrokeThickness = 1 });
            }
            AddLabel(canvas, (chart.X.Lo + fraction * xSpan).ToString("g4", CultureInfo.InvariantCulture), x, box.Bottom + 14, 0.5);
            AddLabel(canvas, (chart.Y.Lo + fraction * ySpan).ToString("g4", CultureInfo.InvariantCulture), box.Left - 7, y, 1);
        }
        AddLabel(canvas, chart.Title, box.Left + box.Width / 2, box.Top - 18, 0.5, 13, true);
        AddLabel(canvas, chart.XLabel, box.Left + box.Width / 2, box.Bottom + 36, 0.5);
        AddLabel(canvas, chart.YLabel, 20, box.Top + box.Height / 2, 0.5, angle: -90);
        var frame = new Rectangle { Stroke = new SolidColorBrush(Theme.Muted.Color), StrokeThickness = 1 };
        Place(frame, box);
        canvas.Children.Add(frame);

        var plot = new Canvas { Width = box.Width, Height = box.Height, Clip = new RectangleGeometry { Rect = new Rect(0, 0, box.Width, box.Height) } };
        Canvas.SetLeft(plot, box.Left);
        Canvas.SetTop(plot, box.Top);
        canvas.Children.Add(plot);
        var palette = CalcuraPalette.Colors;
        for (var index = 0; index < chart.Series.Count; index++)
        {
            var selected = highlight is PlotSelection.Item item && item.Index == index;
            var brush = new SolidColorBrush(palette[index % palette.Length]);
            var lines = new PathGeometry();
            var markers = new GeometryGroup();
            PathFigure? figure = null;
            Point? previous = null;
            var hasSegment = false;
            foreach (var point in chart.Series[index].Append(null))
            {
                if (point is not { } value)
                {
                    if (previous is { } single && !hasSegment)
                    {
                        markers.Children.Add(new EllipseGeometry { Center = single, RadiusX = 2, RadiusY = 2 });
                    }
                    previous = null;
                    hasSegment = false;
                    figure = null;
                    continue;
                }
                var position = new Point((value.X - chart.X.Lo) / xSpan * box.Width + panShift.X,
                                         box.Height - (value.Y - chart.Y.Lo) / ySpan * box.Height + panShift.Y);
                if (figure is null)
                {
                    figure = new PathFigure { StartPoint = position, IsClosed = false, IsFilled = false };
                    lines.Figures.Add(figure);
                }
                else
                {
                    figure.Segments.Add(new LineSegment { Point = position });
                    hasSegment = true;
                }
                previous = position;
            }
            plot.Children.Add(new Path { Data = lines, Stroke = brush, StrokeThickness = selected ? 2.6 : 1.4, StrokeLineJoin = PenLineJoin.Round });
            plot.Children.Add(new Path { Data = markers, Fill = brush });
        }
    }

    private void DrawOverlays()
    {
        overlay.Children.Clear();
        var axes = Geometries;
        // Zoom rectangle.
        if (mode == PlotMode.ZoomIn && dragStart is { } start && dragEnd is { } end && dragGeometry is { } geometry)
        {
            var rect = new Rect(Math.Min(start.X, end.X), Math.Min(start.Y, end.Y), Math.Abs(end.X - start.X), Math.Abs(end.Y - start.Y));
            if (rect.Height < 6) rect = new Rect(rect.X, geometry.Rect.Y, rect.Width, geometry.Rect.Height);
            else if (rect.Width < 6) rect = new Rect(geometry.Rect.X, rect.Y, geometry.Rect.Width, rect.Height);
            var box = new Rectangle
            {
                Fill = new SolidColorBrush(Color.FromArgb(38, 0, 122, 255)), Stroke = new SolidColorBrush(Color.FromArgb(204, 0, 122, 255)),
                StrokeThickness = 1, StrokeDashArray = [4, 3],
            };
            Place(box, rect);
            overlay.Children.Add(box);
        }
        // Crosshair cursor.
        if (mode == PlotMode.Cursor && hover is { } pointer && axes.FirstOrDefault(entry => Contains(entry.Rect, pointer)) is { Spatial: false } target
            && Contains(target.Rect, pointer))
        {
            var brush = new SolidColorBrush(Theme.Dark ? Color.FromArgb(140, 255, 255, 255) : Color.FromArgb(140, 0, 0, 0));
            overlay.Children.Add(new Line { X1 = pointer.X, Y1 = target.Rect.Top, X2 = pointer.X, Y2 = target.Rect.Bottom, Stroke = brush, StrokeThickness = 0.8, StrokeDashArray = [3, 3] });
            overlay.Children.Add(new Line { X1 = target.Rect.Left, Y1 = pointer.Y, X2 = target.Rect.Right, Y2 = pointer.Y, Stroke = brush, StrokeThickness = 0.8, StrokeDashArray = [3, 3] });
            var value = target.Data(pointer);
            DrawTip([$"X {PlotFormat.Value(value.X)}", $"Y {PlotFormat.Value(value.Y)}"], pointer, false);
        }
        // Value labels.
        foreach (var tip in dataTips)
        {
            if (axes.FirstOrDefault(entry => entry.Panel == tip.Panel) is not { Rect.Width: > 0 } owner
                || owner.Point(tip.X, tip.Y) is not { } point || !Contains(owner.Rect, point, 1)) continue;
            DrawTip(tip.Lines, point, true);
        }
    }

    /// A value label: a marker and a box beside the point.
    private void DrawTip(IReadOnlyList<string> lines, Point point, bool marker)
    {
        var text = new TextBlock
        {
            Text = string.Join("\n", lines), FontFamily = mono, FontSize = 10, Foreground = new SolidColorBrush(Microsoft.UI.Colors.Black),
        };
        var box = new Border
        {
            Child = text, Padding = new Thickness(5, 3, 5, 3), CornerRadius = new CornerRadius(3), BorderThickness = new Thickness(0.8),
            Background = new SolidColorBrush(Color.FromArgb(245, 255, 255, 224)), BorderBrush = new SolidColorBrush(Color.FromArgb(140, 0, 0, 0)),
        };
        box.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        var size = box.DesiredSize;
        var origin = new Point(point.X + 9, point.Y - 9 - size.Height);
        if (origin.X + size.Width > ActualWidth - 4) origin.X = point.X - size.Width - 9;
        if (origin.Y < 4) origin.Y = point.Y + 9;
        if (marker)
        {
            overlay.Children.Add(new Line
            {
                X1 = point.X, Y1 = point.Y, X2 = origin.X + size.Width / 2, Y2 = origin.Y + size.Height / 2,
                Stroke = new SolidColorBrush(Color.FromArgb(128, 0, 0, 0)), StrokeThickness = 0.8,
            });
            var outer = new Ellipse { Width = 7, Height = 7, Fill = new SolidColorBrush(Microsoft.UI.Colors.Black) };
            Place(outer, new Rect(point.X - 3.5, point.Y - 3.5, 7, 7));
            overlay.Children.Add(outer);
            var inner = new Ellipse { Width = 4, Height = 4, Fill = new SolidColorBrush(Color.FromArgb(255, 255, 204, 0)) };
            Place(inner, new Rect(point.X - 2, point.Y - 2, 4, 4));
            overlay.Children.Add(inner);
        }
        Canvas.SetLeft(box, origin.X);
        Canvas.SetTop(box, origin.Y);
        overlay.Children.Add(box);
    }

    private void FirstDraw(string title)
    {
        if (drawn) return;
        drawn = true;
        DispatcherQueue.TryEnqueue(() => OnFirstDraw?.Invoke(title));
    }

    // MARK: Pointer interaction

    private void UpdateCursor(Point? point)
    {
        var inside = point is { } value && Geometry(value) is not null;
        ProtectedCursor = !inside || mode is null ? InputSystemCursor.Create(InputSystemCursorShape.Arrow) : mode switch
        {
            PlotMode.Pan or PlotMode.Rotate => InputSystemCursor.Create(dragStart is not null ? InputSystemCursorShape.SizeAll : InputSystemCursorShape.Hand),
            _ => InputSystemCursor.Create(InputSystemCursorShape.Cross),
        };
    }

    private void Chart_PointerMoved(object sender, PointerRoutedEventArgs e)
    {
        var point = e.GetCurrentPoint(this).Position;
        hover = point;
        if (dragStart is not null)
        {
            Drag(point);
            return;
        }
        if (Geometry(point) is { Spatial: false } geometry)
        {
            var value = geometry.Data(point);
            Controller?.ShowCoordinates($"X {PlotFormat.Value(value.X)}   Y {PlotFormat.Value(value.Y)}");
        }
        else
        {
            Controller?.ShowCoordinates("");
        }
        UpdateCursor(point);
        if (mode == PlotMode.Cursor) DrawOverlays();
    }

    private void Chart_PointerPressed(object sender, PointerRoutedEventArgs e)
    {
        Focus(FocusState.Pointer);
        var current = e.GetCurrentPoint(this);
        if (!current.Properties.IsLeftButtonPressed) return;
        var point = current.Position;
        if (Geometry(point) is not { } geometry) return;
        dragStart = point;
        dragEnd = point;
        dragGeometry = geometry;
        CapturePointer(e.Pointer);
        UpdateCursor(point);
        if (mode == PlotMode.Rotate) Controller?.StartRotation(geometry, point);
        e.Handled = true;
    }

    private void Drag(Point point)
    {
        if (dragStart is not { } start || dragGeometry is not { } geometry) return;
        switch (mode)
        {
            case PlotMode.ZoomIn:
                dragEnd = new Point(Math.Clamp(point.X, geometry.Rect.Left, geometry.Rect.Right), Math.Clamp(point.Y, geometry.Rect.Top, geometry.Rect.Bottom));
                DrawOverlays();
                break;
            case PlotMode.Pan:
                if (geometry.Spatial) return;
                panShift = new Point(point.X - start.X, point.Y - start.Y);
                Redraw();
                break;
            case PlotMode.Rotate:
                Controller?.ContinueRotation(point);
                break;
            default:
                dragEnd = point;
                break;
        }
    }

    private void Chart_PointerReleased(object sender, PointerRoutedEventArgs e)
    {
        var point = e.GetCurrentPoint(this).Position;
        var alt = (e.KeyModifiers & Windows.System.VirtualKeyModifiers.Menu) != 0;
        ReleasePointerCapture(e.Pointer);
        if (dragStart is not { } start || dragGeometry is not { } geometry || Controller is not { } controller)
        {
            EndDrag();
            return;
        }
        var moved = Math.Sqrt(Math.Pow(point.X - start.X, 2) + Math.Pow(point.Y - start.Y, 2)) > 4;
        switch (mode)
        {
            case PlotMode.ZoomIn:
                var end = dragEnd ?? point;
                var rect = new Rect(Math.Min(start.X, end.X), Math.Min(start.Y, end.Y), Math.Abs(end.X - start.X), Math.Abs(end.Y - start.Y));
                if (rect.Width < 6 && rect.Height < 6) controller.Zoom(geometry, point, 0.5);
                else controller.Zoom(geometry, rect);
                break;
            case PlotMode.ZoomOut:
                controller.Zoom(geometry, point, 2);
                break;
            case PlotMode.Pan:
                if (moved && !geometry.Spatial) controller.Pan(geometry, new Point(point.X - start.X, point.Y - start.Y));
                else panShift = default;
                break;
            case PlotMode.DataTip:
                if (alt) RemoveNearestTip(point);
                else if (!geometry.Spatial) controller.RequestDataTip(geometry, point, false);
                break;
            case PlotMode.Rotate:
                controller.EndRotation();
                break;
            case PlotMode.Cursor:
                break;
            case null:
                if (!moved && !geometry.Spatial) controller.RequestDataTip(geometry, point, true);
                break;
        }
        EndDrag();
        e.Handled = true;
    }

    private void EndDrag()
    {
        var keepShift = mode == PlotMode.Pan;
        dragStart = null;
        dragEnd = null;
        if (!keepShift) dragGeometry = null;
        UpdateCursor(hover);
        DrawOverlays();
    }

    private void RemoveNearestTip(Point point)
    {
        var axes = Geometries;
        var best = -1;
        var distance = 40.0;
        for (var index = 0; index < dataTips.Count; index++)
        {
            var tip = dataTips[index];
            if (axes.FirstOrDefault(entry => entry.Panel == tip.Panel) is not { Rect.Width: > 0 } owner || owner.Point(tip.X, tip.Y) is not { } position) continue;
            var current = Math.Sqrt(Math.Pow(position.X - point.X, 2) + Math.Pow(position.Y - point.Y, 2));
            if (current < distance) (best, distance) = (index, current);
        }
        if (best < 0) return;
        dataTips.RemoveAt(best);
        DrawOverlays();
    }

    private void Chart_PointerWheelChanged(object sender, PointerRoutedEventArgs e)
    {
        var current = e.GetCurrentPoint(this);
        if (Geometry(current.Position) is not { Spatial: false } geometry || Controller is null) return;
        var amount = current.Properties.MouseWheelDelta / 120.0;
        if (Math.Abs(amount) < 0.001) return;
        Controller.Zoom(geometry, current.Position, Math.Pow(0.8, Math.Clamp(amount, -3, 3)));
        e.Handled = true;
    }

    private void Chart_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key is Windows.System.VirtualKey.Back or Windows.System.VirtualKey.Delete && dataTips.Count > 0)
        {
            dataTips.RemoveAt(dataTips.Count - 1);
            DrawOverlays();
            e.Handled = true;
        }
        else if (e.Key == Windows.System.VirtualKey.Escape)
        {
            Controller?.SetMode(null);
            e.Handled = true;
        }
    }

    private void BuildContextMenu(MenuFlyout menu)
    {
        menu.Items.Clear();
        var point = hover ?? new Point(ActualWidth / 2, ActualHeight / 2);
        void Add(string title, Action action, string? glyph = null)
        {
            var item = new MenuFlyoutItem { Text = title };
            if (glyph is not null) item.Icon = new FontIcon { Glyph = glyph };
            item.Click += (_, _) => action();
            menu.Items.Add(item);
        }
        if (Controller is not { } controller) return;
        Add("Restore View", controller.RestoreView, "\uE72C");
        if (dataTips.Count > 0)
        {
            Add("Delete Nearest Value Label", () => RemoveNearestTip(point));
            Add("Delete All Value Labels", ClearTips);
        }
        menu.Items.Add(new MenuFlyoutSeparator());
        Add("Show Legend", () => controller.ToggleAxesFlag("legend"));
        Add("Toggle Grid", () => controller.ToggleAxesFlag("grid"));
        Add("Attributes", controller.ToggleAttributes);
        menu.Items.Add(new MenuFlyoutSeparator());
        if (data?.Png is not null) Add("Copy Plot", CopyFigure, "\uE8C8");
        Add("Export Plot…", controller.Export, "\uEDE1");
    }

    public void CopyFigure()
    {
        if (data?.Png is not { } png) return;
        var stream = new MemoryStream(png).AsRandomAccessStream();
        var package = new Windows.ApplicationModel.DataTransfer.DataPackage();
        package.SetBitmap(Windows.Storage.Streams.RandomAccessStreamReference.CreateFromStream(stream));
        Windows.ApplicationModel.DataTransfer.Clipboard.SetContent(package);
    }
}
