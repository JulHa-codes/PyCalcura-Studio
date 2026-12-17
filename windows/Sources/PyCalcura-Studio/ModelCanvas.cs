using System.Globalization;
using Microsoft.UI.Input;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.ApplicationModel.DataTransfer;
using Windows.Foundation;
using Windows.System;
using Windows.UI;

namespace PyCalcuraStudio;

/// The window around a block diagram canvas (ModelWindow).
public interface IModelCanvasHost
{
    ModelLibrary Library { get; }
    /// XML snapshot of the whole document, taken before a change.
    string CanvasSnapshot();
    /// Registers an undoable change that started from `before`.
    void CanvasDidChange(string actionName, string before);
    void CanvasOpen(ModelBlock block);
    /// Shows the parameter dialog (also for submodels, unlike `CanvasOpen`).
    void CanvasShowParameters(ModelBlock block);
    void CanvasInsert(string type, Point point);
    void CanvasSelectionChanged();
    /// A one-field text dialog; null when cancelled.
    Task<string?> CanvasPrompt(string title, string message, string value);
    /// Visible part of the canvas in canvas coordinates, and the zoom factor.
    (Rect Visible, double Zoom) CanvasViewport { get; }
    void CanvasScrollTo(double x, double y);
}

/// Copied blocks as a version 2 model XML fragment. The system clipboard carries the fragment as text plus a private
/// format; smoke runs keep it in the process so they never touch the user's clipboard.
public static class ModelClipboard
{
    public const string Format = "PyCalcuraStudio.ModelFragment";
    public static bool UseSystem { get; set; } = true;
    private static string? local;

    public static void Set(string xml)
    {
        local = xml;
        if (!UseSystem) return;
        try
        {
            var package = new DataPackage();
            package.SetText(xml);
            package.SetData(Format, xml);
            Clipboard.SetContent(package);
        }
        catch (Exception error) when (error is System.Runtime.InteropServices.COMException or UnauthorizedAccessException) { }
    }

    public static async Task<string?> Get()
    {
        if (!UseSystem) return local;
        try
        {
            var view = Clipboard.GetContent();
            if (view.Contains(Format) && await view.GetDataAsync(Format) is string data) return data;
            if (view.Contains(StandardDataFormats.Text))
            {
                var text = await view.GetTextAsync();
                if (text.Contains("<model", StringComparison.Ordinal)) return text;
            }
            return null;
        }
        catch (Exception error) when (error is System.Runtime.InteropServices.COMException or UnauthorizedAccessException)
        {
            return local;
        }
    }
}

/// Draws and edits one system of a block diagram (the counterpart of ModelCanvasView). Coordinates have the origin at
/// the top left and match the XML layout attributes.
public sealed partial class ModelCanvas : UserControl
{
    public const string BlockTypeProperty = "PyCalcuraStudio.BlockType";

    public IModelCanvasHost? Host { get; set; }
    private ModelSystem system = new();
    public ModelSystem System
    {
        get => system;
        set
        {
            system = value;
            Selection = [];
            SelectedLine = null;
            UpdateSize();
            Redraw();
        }
    }
    public HashSet<string> Selection { get; private set; } = [];
    public int? SelectedLine { get; private set; }
    private HashSet<string> errorIds = [];
    /// Blocks of this system named by validation or simulation errors.
    public HashSet<string> ErrorIds
    {
        get => errorIds;
        set
        {
            errorIds = value;
            Redraw();
        }
    }
    private Dictionary<string, int> signalWidths = [];
    /// Signal widths of this system from `model_validate`, keyed by "block:output".
    public Dictionary<string, int> SignalWidths
    {
        get => signalWidths;
        set
        {
            signalWidths = value;
            Redraw();
        }
    }
    private int pasteCount;
    private string? pasteSource;

    private sealed record SegmentGrab(int Index, int Segment, List<Point> Path);

    private abstract record Drag;
    private sealed record MoveDrag(Point Start, Dictionary<string, Point> Origins, Dictionary<int, List<double>> Routes, string Before,
                                   bool Moved) : Drag;
    /// Sideways drag of a segment; branch lines running along it move together.
    private sealed record SegmentDrag(List<SegmentGrab> Lines, Point Start, string Before, bool Moved) : Drag;
    /// New line from an output port, or from a point on an existing line (`Origin`, a branch).
    private sealed record LineDrag(string From, int Output, Point Current, Point? Origin) : Drag;
    private sealed record ReverseLineDrag(string To, int Input, Point Current) : Drag;
    private sealed record BandDrag(Point Start, Point Current, HashSet<string> Base) : Drag;
    private sealed record PanDrag(Point Start, Point Origin) : Drag;

    private Drag? drag;
    private bool rightDrag;
    private bool rightDragMoved;
    private const double GridStep = 10;

    private readonly Grid root = new();
    private readonly Canvas gridLayer = new() { IsHitTestVisible = false };
    private readonly Canvas layer = new() { IsHitTestVisible = false };
    private Size gridSize;
    private bool? gridDark;

    public ModelCanvas()
    {
        IsTabStop = true;
        UseSystemFocusVisuals = false;
        AllowDrop = true;
        root.Children.Add(gridLayer);
        root.Children.Add(layer);
        Content = root;
        Width = 1600;
        Height = 1200;
        AutomationProperties.SetName(this, "Block diagram");
        PointerPressed += OnPointerPressed;
        PointerMoved += OnPointerMoved;
        PointerReleased += OnPointerReleased;
        PointerCaptureLost += (_, _) => { if (drag is PanDrag) drag = null; };
        DoubleTapped += OnDoubleTapped;
        KeyDown += OnKeyDown;
        DragOver += OnDragOver;
        Drop += OnDrop;
        ActualThemeChanged += (_, _) => Redraw();
    }

    private ModelLibrary Library => Host?.Library ?? ModelLibrary.Builtin;

    // MARK: Geometry

    public (int Inputs, int Outputs) Ports(ModelBlock block) => Library.Ports(block);

    /// Port position on the block edge: inputs on the edge the signal enters, outputs on the opposite edge. Ports run
    /// top to bottom on vertical edges and left to right on horizontal edges.
    private static Point PortPoint(ModelBlock block, int index, int count, bool input)
    {
        var fraction = (index - 0.5) / Math.Max(count, 1);
        return (block.Direction, input) switch
        {
            (ModelOrientation.Right, true) or (ModelOrientation.Left, false) => new Point(block.X, block.Y + block.Height * fraction),
            (ModelOrientation.Right, false) or (ModelOrientation.Left, true) => new Point(block.X + block.Width, block.Y + block.Height * fraction),
            (ModelOrientation.Down, true) or (ModelOrientation.Up, false) => new Point(block.X + block.Width * fraction, block.Y),
            _ => new Point(block.X + block.Width * fraction, block.Y + block.Height),
        };
    }

    public Point InputPoint(ModelBlock block, int index) => PortPoint(block, index, Ports(block).Inputs, true);

    public Point OutputPoint(ModelBlock block, int index) => PortPoint(block, index, Ports(block).Outputs, false);

    /// Orthogonal route between two ports leaving along `exit` and entering along `entry` (any orientation).
    private static List<Point> Route(Point start, (double Dx, double Dy) exit, Point end, (double Dx, double Dy) entry)
    {
        const double stub = 14;
        var a = new Point(start.X + exit.Dx * stub, start.Y + exit.Dy * stub);
        var b = new Point(end.X - entry.Dx * stub, end.Y - entry.Dy * stub);
        var points = new List<Point> { start, a };
        bool exitHorizontal = exit.Dx != 0, entryHorizontal = entry.Dx != 0;
        switch (exitHorizontal, entryHorizontal)
        {
            case (true, true):
                var middleX = Math.Round((a.X + b.X) / 2, MidpointRounding.AwayFromZero);
                points.AddRange([new Point(middleX, a.Y), new Point(middleX, b.Y)]);
                break;
            case (false, false):
                var middleY = Math.Round((a.Y + b.Y) / 2, MidpointRounding.AwayFromZero);
                points.AddRange([new Point(a.X, middleY), new Point(b.X, middleY)]);
                break;
            case (true, false):
                // The corner must lie ahead of the output; otherwise the line would run back through the block.
                points.Add((b.X - a.X) * exit.Dx < 0 ? new Point(a.X, b.Y) : new Point(b.X, a.Y));
                break;
            default:
                points.Add((b.Y - a.Y) * exit.Dy < 0 ? new Point(b.X, a.Y) : new Point(a.X, b.Y));
                break;
        }
        points.AddRange([b, end]);
        // Drop repeated and collinear points.
        var result = new List<Point>();
        foreach (var point in points)
        {
            if (result.Count > 0 && result[^1] == point) continue;
            if (result.Count >= 2)
            {
                Point p = result[^2], q = result[^1];
                if ((p.X == q.X && q.X == point.X) || (p.Y == q.Y && q.Y == point.Y)) result.RemoveAt(result.Count - 1);
            }
            result.Add(point);
        }
        return result;
    }

    /// Route of a line between two blocks; rotated or flipped blocks use the general router.
    private static List<Point> Route(Point start, Point end, ModelBlock? source, ModelBlock? target)
    {
        var exit = source?.Direction ?? target?.Direction ?? ModelOrientation.Right;
        var entry = target?.Direction ?? exit;
        if (exit != ModelOrientation.Right || entry != ModelOrientation.Right) return Route(start, exit.Vector(), end, entry.Vector());
        if (end.X >= start.X + 20)
        {
            var middle = Math.Round((start.X + end.X) / 2, MidpointRounding.AwayFromZero);
            return [start, new Point(middle, start.Y), new Point(middle, end.Y), end];
        }
        // Feedback: leave to the right, run below both blocks and enter from the left.
        var bottom = Math.Max(source is null ? start.Y : source.Y + source.Height, target is null ? end.Y : target.Y + target.Height) + 24;
        return [start, new Point(start.X + 14, start.Y), new Point(start.X + 14, bottom), new Point(end.X - 14, bottom),
                new Point(end.X - 14, end.Y), end];
    }

    /// Routes of all lines. Lines leaving the same output share a trunk and one vertical branch line, so a fan-out is
    /// drawn as a tree of branch lines.
    public Dictionary<int, List<Point>> Routes()
    {
        var groups = new Dictionary<string, List<int>>();
        var order = new List<string>();
        for (var index = 0; index < system.Connections.Count; index++)
        {
            var line = system.Connections[index];
            var key = $"{line.From}:{line.Output}";
            if (!groups.TryGetValue(key, out var list))
            {
                order.Add(key);
                groups[key] = list = [];
            }
            list.Add(index);
        }
        var result = new Dictionary<int, List<Point>>();
        foreach (var key in order)
        {
            var indices = groups[key];
            if (system.Block(system.Connections[indices[0]].From) is not { } source) continue;
            var start = OutputPoint(source, system.Connections[indices[0]].Output);
            var rotated = source.Direction != ModelOrientation.Right
                          || indices.Any(index => system.Block(system.Connections[index].To) is { } target && target.Direction != ModelOrientation.Right);
            if (indices.Count == 1 || rotated)
            {
                foreach (var index in indices)
                {
                    var line = system.Connections[index];
                    if (system.Block(line.To) is not { } target) continue;
                    result[index] = Route(start, InputPoint(target, line.Input), source, target);
                }
                continue;
            }
            var targets = new List<(int Index, ModelBlock Target, Point End)>();
            foreach (var index in indices)
            {
                var line = system.Connections[index];
                if (system.Block(line.To) is { } target) targets.Add((index, target, InputPoint(target, line.Input)));
            }
            var forward = targets.Where(item => item.End.X >= start.X + 20).ToList();
            var branchX = Math.Round(start.X + (forward.Count == 0 ? 14 : Math.Max(10, forward.Min(item => item.End.X - start.X) / 2)),
                                     MidpointRounding.AwayFromZero);
            foreach (var (index, target, end) in targets)
            {
                if (end.X >= start.X + 20)
                {
                    result[index] = [start, new Point(branchX, start.Y), new Point(branchX, end.Y), end];
                }
                else
                {
                    var bottom = Math.Max(source.Y + source.Height, target.Y + target.Height) + 24;
                    result[index] = [start, new Point(branchX, start.Y), new Point(branchX, bottom), new Point(end.X - 14, bottom),
                                     new Point(end.X - 14, end.Y), end];
                }
            }
        }
        // Lines the user has pulled into shape.
        for (var index = 0; index < system.Connections.Count; index++)
        {
            var line = system.Connections[index];
            if (line.Route.Count == 0 || system.Block(line.From) is not { } source || system.Block(line.To) is not { } target) continue;
            if (ModelLineRoute.Points(line.Route, OutputPoint(source, line.Output), InputPoint(target, line.Input),
                                      !source.Direction.IsVertical(), !target.Direction.IsVertical()) is { } points)
            {
                result[index] = ModelLineRoute.Clean(points);
            }
        }
        return result;
    }

    /// Branch points: where three or more line arms of one fan-out meet.
    public List<Point> BranchPoints(Dictionary<int, List<Point>> routes)
    {
        var groups = new Dictionary<string, List<List<Point>>>();
        foreach (var (index, points) in routes)
        {
            var line = system.Connections[index];
            var key = $"{line.From}:{line.Output}";
            if (!groups.TryGetValue(key, out var list)) groups[key] = list = [];
            list.Add(points);
        }
        var dots = new List<Point>();
        foreach (var paths in groups.Values.Where(paths => paths.Count > 1))
        {
            var segments = paths.SelectMany(path => path.Zip(path.Skip(1))).ToList();
            var candidates = new List<Point>();
            foreach (var point in paths.SelectMany(path => path)) if (!candidates.Contains(point)) candidates.Add(point);
            foreach (var point in candidates)
            {
                var arms = new HashSet<int>();  // 0 left, 1 right, 2 up, 3 down
                foreach (var (a, b) in segments)
                {
                    if (a.Y == b.Y && a.Y == point.Y && Math.Min(a.X, b.X) <= point.X && point.X <= Math.Max(a.X, b.X) && a.X != b.X)
                    {
                        if (Math.Min(a.X, b.X) < point.X) arms.Add(0);
                        if (Math.Max(a.X, b.X) > point.X) arms.Add(1);
                    }
                    else if (a.X == b.X && a.X == point.X && Math.Min(a.Y, b.Y) <= point.Y && point.Y <= Math.Max(a.Y, b.Y) && a.Y != b.Y)
                    {
                        if (Math.Min(a.Y, b.Y) < point.Y) arms.Add(2);
                        if (Math.Max(a.Y, b.Y) > point.Y) arms.Add(3);
                    }
                }
                if (arms.Count >= 3) dots.Add(point);
            }
        }
        return dots;
    }

    private ModelBlock? BlockAt(Point point) =>
        system.Blocks.LastOrDefault(block => Drawing.Contains(Drawing.Inset(block.Frame, -2, -2), point));

    private (ModelBlock Block, int Port)? OutputPortAt(Point point)
    {
        foreach (var block in Enumerable.Reverse(system.Blocks))
        {
            var count = Ports(block).Outputs;
            for (var index = 1; index <= count; index++)
            {
                if (Drawing.Distance(OutputPoint(block, index), point) <= 8) return (block, index);
            }
        }
        return null;
    }

    private (ModelBlock Block, int Port)? InputPortAt(Point point)
    {
        foreach (var block in Enumerable.Reverse(system.Blocks))
        {
            var count = Ports(block).Inputs;
            for (var index = 1; index <= count; index++)
            {
                if (Drawing.Distance(InputPoint(block, index), point) <= 8) return (block, index);
            }
        }
        return null;
    }

    public int? LineAt(Point point)
    {
        var all = Routes();
        for (var index = system.Connections.Count - 1; index >= 0; index--)
        {
            if (!all.TryGetValue(index, out var points)) continue;
            for (var segment = 0; segment + 1 < points.Count; segment++)
            {
                if (Drawing.Distance(point, points[segment], points[segment + 1]) <= 4) return index;
            }
        }
        return null;
    }

    /// The segment of line `index` under `point` in the cleaned path of that line.
    private (int Segment, List<Point> Path)? SegmentAt(int index, Point point)
    {
        if (!Routes().TryGetValue(index, out var points)) return null;
        var path = ModelLineRoute.Clean(points);
        int? best = null;
        var bestDistance = double.PositiveInfinity;
        for (var segment = 0; segment + 1 < path.Count; segment++)
        {
            var distance = Drawing.Distance(point, path[segment], path[segment + 1]);
            if (distance < bestDistance)
            {
                bestDistance = distance;
                best = segment;
            }
        }
        return best is { } found && bestDistance <= 5 ? (found, path) : null;
    }

    /// The grabbed segment of line `index` and of every line from the same output that runs along it.
    private List<SegmentGrab> Grabs(int index, Point point)
    {
        if (SegmentAt(index, point) is not { } hit) return [];
        var line = system.Connections[index];
        var horizontal = Math.Abs(hit.Path[hit.Segment].Y - hit.Path[hit.Segment + 1].Y) < 0.01;
        var level = horizontal ? hit.Path[hit.Segment].Y : hit.Path[hit.Segment].X;
        var result = new List<SegmentGrab>();
        for (var other = 0; other < system.Connections.Count; other++)
        {
            var candidate = system.Connections[other];
            if (candidate.From != line.From || candidate.Output != line.Output || SegmentAt(other, point) is not { } found) continue;
            Point a = found.Path[found.Segment], b = found.Path[found.Segment + 1];
            var along = horizontal ? Math.Abs(a.Y - level) < 0.01 && Math.Abs(b.Y - level) < 0.01
                                   : Math.Abs(a.X - level) < 0.01 && Math.Abs(b.X - level) < 0.01;
            if (along) result.Add(new SegmentGrab(other, found.Segment, found.Path));
        }
        return result;
    }

    private void DragSegments(List<SegmentGrab> grabbed, Point delta)
    {
        if (grabbed.Count == 0) return;
        var first = grabbed[0];
        Point a = first.Path[first.Segment], b = first.Path[first.Segment + 1];
        var horizontal = Math.Abs(a.Y - b.Y) < 0.01;
        var value = Math.Round((horizontal ? a.Y + delta.Y : a.X + delta.X) / 5, MidpointRounding.AwayFromZero) * 5;
        // Snap to the ports, so a line can be pulled straight again.
        foreach (var port in grabbed.SelectMany(grab => new[] { grab.Path[0], grab.Path[^1] }).Select(port => horizontal ? port.Y : port.X))
        {
            if (Math.Abs(port - value) > 5) continue;
            value = port;
            break;
        }
        foreach (var grab in grabbed.Where(grab => grab.Index < system.Connections.Count))
        {
            var line = system.Connections[grab.Index];
            if (system.Block(line.From) is not { } source || system.Block(line.To) is not { } target) continue;
            line.Route = ModelLineRoute.Route(ModelLineRoute.Moving(grab.Path, grab.Segment, Math.Max(0, value)),
                                              !source.Direction.IsVertical(), !target.Direction.IsVertical());
        }
    }

    /// Lines from the same output as line `index` that have a hand-adjusted route.
    private List<int> AdjustedBranches(int index)
    {
        if (index < 0 || index >= system.Connections.Count) return [];
        var line = system.Connections[index];
        return [.. Enumerable.Range(0, system.Connections.Count).Where(other =>
        {
            var item = system.Connections[other];
            return item.From == line.From && item.Output == line.Output && item.Route.Count > 0;
        })];
    }

    public void ResetLineRoute(int index)
    {
        var branches = AdjustedBranches(index);
        if (branches.Count == 0) return;
        Change("Reset Line Route", () => { foreach (var branch in branches) system.Connections[branch].Route = []; });
    }

    /// Stored routes of the lines that move along with `ids` (both ends selected).
    private Dictionary<int, List<double>> RoutesInside(ISet<string> ids)
    {
        var result = new Dictionary<int, List<double>>();
        for (var index = 0; index < system.Connections.Count; index++)
        {
            var line = system.Connections[index];
            if (line.Route.Count > 0 && ids.Contains(line.From) && ids.Contains(line.To)) result[index] = [.. line.Route];
        }
        return result;
    }

    private void MoveRoutes(Dictionary<int, List<double>> originals, Point delta)
    {
        foreach (var (index, route) in originals)
        {
            if (index >= system.Connections.Count) continue;
            var vertical = system.Block(system.Connections[index].From)?.Direction.IsVertical() ?? false;
            system.Connections[index].Route = ModelLineRoute.Offset(route, delta, !vertical);
        }
    }

    /// Nearest point on a line's route, used as the start of a branch.
    private Point NearestPoint(int index, Point point)
    {
        if (!Routes().TryGetValue(index, out var points)) return point;
        var best = point;
        var bestDistance = double.PositiveInfinity;
        for (var segment = 0; segment + 1 < points.Count; segment++)
        {
            Point a = points[segment], b = points[segment + 1];
            double dx = b.X - a.X, dy = b.Y - a.Y;
            var length = dx * dx + dy * dy;
            var t = length == 0 ? 0 : Math.Max(0, Math.Min(1, ((point.X - a.X) * dx + (point.Y - a.Y) * dy) / length));
            var candidate = new Point(a.X + t * dx, a.Y + t * dy);
            var distance = Drawing.Distance(candidate, point);
            if (distance < bestDistance)
            {
                bestDistance = distance;
                best = candidate;
            }
        }
        return best;
    }

    /// Bounding box of all blocks.
    public Rect? ContentBounds => Drawing.Union(system.Blocks.Select(block => block.Frame));

    public void UpdateSize()
    {
        var content = ContentBounds ?? new Rect(0, 0, 0, 0);
        var (visible, _) = Host?.CanvasViewport ?? (new Rect(0, 0, 0, 0), 1);
        var width = Math.Max(Math.Max(content.Right + 400, visible.Width), 1600);
        var height = Math.Max(Math.Max(content.Bottom + 400, visible.Height), 1200);
        if (Width != width) Width = width;
        if (Height != height) Height = height;
    }

    // MARK: Selection

    public void Select(IEnumerable<string> ids, int? line = null)
    {
        Selection = [.. ids];
        SelectedLine = line;
        Redraw();
        Host?.CanvasSelectionChanged();
    }

    public void SelectAll() => Select(system.Blocks.Select(block => block.Id));

    // MARK: Editing

    private void Change(string name, Action body)
    {
        if (Host is null) return;
        var before = Host.CanvasSnapshot();
        body();
        Host.CanvasDidChange(name, before);
        UpdateSize();
        Redraw();
    }

    public void DeleteSelection()
    {
        if (Selection.Count == 0 && SelectedLine is null)
        {
            WindowSupport.Beep();
            return;
        }
        Change(Selection.Count == 0 ? "Delete Line" : "Delete", () =>
        {
            if (SelectedLine is { } index && index < system.Connections.Count) system.Connections.RemoveAt(index);
            system.Remove(Selection);
        });
        Select([]);
    }

    // MARK: Clipboard

    /// Writes the selected blocks and the lines between them to the clipboard.
    public bool CopySelection()
    {
        if (Selection.Count == 0) return false;
        var xml = ModelDocument.FragmentXml(system.Fragment(Selection));
        ModelClipboard.Set(xml);
        pasteCount = 0;
        pasteSource = xml;
        return true;
    }

    /// Inserts the clipboard fragment with new IDs; repeated pastes are staggered.
    public async Task<List<string>> PasteFragment()
    {
        var xml = await ModelClipboard.Get();
        if (xml is null || ModelDocument.Fragment(xml) is not { Blocks.Count: > 0 } fragment)
        {
            WindowSupport.Beep();
            return [];
        }
        if (xml != pasteSource)
        {
            pasteSource = xml;
            pasteCount = 0;
        }
        pasteCount += 1;
        var shift = pasteCount * 20.0;
        var added = new List<string>();
        Change(fragment.Blocks.Count == 1 ? "Paste Block" : "Paste Blocks", () => added = system.Paste(fragment, new Point(shift, shift)));
        Select(added);
        return added;
    }

    public void Cut()
    {
        if (!CopySelection())
        {
            WindowSupport.Beep();
            return;
        }
        Change(Selection.Count == 1 ? "Cut Block" : "Cut Blocks", () => system.Remove(Selection));
        Select([]);
    }

    /// Copies and pastes the selection in one step without touching the clipboard.
    public List<string> DuplicateSelection()
    {
        if (Selection.Count == 0)
        {
            WindowSupport.Beep();
            return [];
        }
        var fragment = system.Fragment(Selection);
        var added = new List<string>();
        Change("Duplicate", () => added = system.Paste(fragment, new Point(20, 20)));
        Select(added);
        return added;
    }

    public void Connect(string source, int output, string target, int input)
    {
        Change("Connect", () =>
        {
            system.Connections.RemoveAll(line => line.To == target && line.Input == input);
            system.Connections.Add(new ModelConnection(source, output, target, input));
        });
        Select([], system.Connections.Count - 1);
    }

    // MARK: Orientation (M31, section 6)

    public void RotateBlocks() => Reorient("Rotate", value => value.Rotated());
    public void FlipBlocks() => Reorient("Flip", value => value.Flipped());

    /// Rotates or flips the selected blocks around their centers; a quarter turn swaps width and height.
    public void Reorient(string name, Func<ModelOrientation, ModelOrientation> transform)
    {
        if (Selection.Count == 0)
        {
            WindowSupport.Beep();
            return;
        }
        Change(Selection.Count == 1 ? $"{name} Block" : $"{name} Blocks", () =>
        {
            foreach (var block in system.Blocks.Where(block => Selection.Contains(block.Id)))
            {
                var old = block.Direction;
                var updated = transform(old);
                if (old.IsVertical() != updated.IsVertical())
                {
                    double centerX = block.X + block.Width / 2, centerY = block.Y + block.Height / 2;
                    double width = block.Height, height = block.Width;
                    block.Frame = new Rect(Math.Max(0, Math.Round(centerX - width / 2, MidpointRounding.AwayFromZero)),
                                           Math.Max(0, Math.Round(centerY - height / 2, MidpointRounding.AwayFromZero)), width, height);
                }
                block.Orientation = updated == ModelOrientation.Right ? null : updated.Raw();
            }
            foreach (var line in system.Connections.Where(line => Selection.Contains(line.From) || Selection.Contains(line.To)))
            {
                line.Route = [];
            }
        });
    }

    // MARK: Line labels (M31, section 5)

    /// Sets or clears (null or blank) the name of a line.
    public void SetLineName(int index, string? name)
    {
        if (index < 0 || index >= system.Connections.Count) return;
        var trimmed = name?.Trim() ?? "";
        string? value = trimmed.Length == 0 ? null : trimmed;
        if (system.Connections[index].Name == value) return;
        Change(value is null ? "Remove Line Name" : "Name Line", () => system.Connections[index].Name = value);
        Select([], index);
    }

    public void NameSelectedLine()
    {
        if (SelectedLine is { } index) EditLineName(index);
        else WindowSupport.Beep();
    }

    private bool prompting;

    /// Asks for a line name ("Name Line…" and double-clicking a line).
    public async void EditLineName(int index)
    {
        if (Host is null || index < 0 || index >= system.Connections.Count || prompting) return;
        Select([], index);
        var line = system.Connections[index];
        prompting = true;
        var value = await Host.CanvasPrompt("Name Line",
                                            $"Signal name of the line from {line.From} to {line.To}. Leave empty to remove it.",
                                            line.Name ?? "");
        prompting = false;
        if (value is not null) SetLineName(index, value);
    }

    /// Point at half the length of a route (where the line label is drawn).
    public static Point Midpoint(IReadOnlyList<Point> points)
    {
        var lengths = points.Zip(points.Skip(1)).Select(pair => (pair.First, pair.Second, Drawing.Distance(pair.First, pair.Second))).ToList();
        var remaining = lengths.Sum(item => item.Item3) / 2;
        foreach (var (a, b, length) in lengths)
        {
            if (remaining <= length && length > 0)
            {
                var t = remaining / length;
                return new Point(a.X + (b.X - a.X) * t, a.Y + (b.Y - a.Y) * t);
            }
            remaining -= length;
        }
        return points.Count > 0 ? points[0] : default;
    }

    /// Frame of a line's name label (above its midpoint), null for unnamed lines.
    public Rect? LineLabelFrame(int index, Dictionary<int, List<Point>> all)
    {
        if (index < 0 || index >= system.Connections.Count || system.Connections[index].Name is not { } name
            || !all.TryGetValue(index, out var points) || points.Count < 2) return null;
        var size = Drawing.Measure(name, 10);
        var middle = Midpoint(points);
        return new Rect(middle.X - size.Width / 2 - 3, middle.Y - size.Height - 3, size.Width + 6, size.Height + 2);
    }

    private int? LineLabelAt(Point point)
    {
        var all = Routes();
        for (var index = system.Connections.Count - 1; index >= 0; index--)
        {
            if (LineLabelFrame(index, all) is { } frame && Drawing.Contains(frame, point)) return index;
        }
        return null;
    }

    private void Nudge(double dx, double dy)
    {
        if (Selection.Count == 0) return;
        Change("Move", () =>
        {
            MoveRoutes(RoutesInside(Selection), new Point(dx, dy));
            foreach (var block in system.Blocks.Where(block => Selection.Contains(block.Id)))
            {
                block.X = Math.Max(0, block.X + dx);
                block.Y = Math.Max(0, block.Y + dy);
            }
        });
    }

    // MARK: Pointer input

    private Point Position(PointerRoutedEventArgs e) => e.GetCurrentPoint(this).Position;

    private Point WindowPosition(PointerRoutedEventArgs e) => e.GetCurrentPoint(null).Position;

    private void OnPointerPressed(object sender, PointerRoutedEventArgs e)
    {
        Focus(FocusState.Pointer);
        var pointer = e.GetCurrentPoint(this);
        var point = pointer.Position;
        var modifiers = e.KeyModifiers;
        var extend = modifiers.HasFlag(VirtualKeyModifiers.Shift) || modifiers.HasFlag(VirtualKeyModifiers.Control);
        var alt = modifiers.HasFlag(VirtualKeyModifiers.Menu);
        CapturePointer(e.Pointer);
        e.Handled = true;
        if (pointer.Properties.IsMiddleButtonPressed)
        {
            BeginPan(WindowPosition(e));
            return;
        }
        if (pointer.Properties.IsRightButtonPressed)
        {
            rightDrag = true;
            rightDragMoved = false;
            if (BlockAt(point) is null && LineAt(point) is { } branchLine)
            {
                BeginBranch(branchLine, point);
                Redraw();
            }
            else
            {
                drag = null;
            }
            return;
        }
        rightDrag = false;
        MouseDown(point, extend, alt, WindowPosition(e));
    }

    /// Left button down at a canvas point (also used by the smoke test).
    public void MouseDown(Point point, bool extend = false, bool alt = false, Point? windowPoint = null)
    {
        if (OutputPortAt(point) is { } output)
        {
            drag = new LineDrag(output.Block.Id, output.Port, point, null);
            return;
        }
        if (InputPortAt(point) is { } input)
        {
            drag = new ReverseLineDrag(input.Block.Id, input.Port, point);
            return;
        }
        if (BlockAt(point) is { } block)
        {
            if (extend)
            {
                var ids = new HashSet<string>(Selection);
                if (!ids.Remove(block.Id)) ids.Add(block.Id);
                Select(ids);
            }
            else if (!Selection.Contains(block.Id))
            {
                Select([block.Id]);
            }
            if (Host is null || !Selection.Contains(block.Id))
            {
                drag = null;
                return;
            }
            var origins = system.Blocks.Where(item => Selection.Contains(item.Id)).ToDictionary(item => item.Id, item => new Point(item.X, item.Y));
            drag = new MoveDrag(point, origins, RoutesInside(Selection), Host.CanvasSnapshot(), false);
            return;
        }
        if ((LineAt(point) ?? LineLabelAt(point)) is { } index)
        {
            if (alt)
            {
                // Alt-drag from a line starts a branch from the same output.
                BeginBranch(index, point);
                return;
            }
            Select([], index);
            var grabbed = Grabs(index, point);
            drag = Host is not null && grabbed.Count > 0 ? new SegmentDrag(grabbed, point, Host.CanvasSnapshot(), false) : null;
            return;
        }
        if (alt && windowPoint is { } start)
        {
            BeginPan(start);
            return;
        }
        if (!extend) Select([]);
        drag = new BandDrag(point, point, extend ? [.. Selection] : []);
    }

    private void BeginPan(Point windowPoint)
    {
        if (Host is null) return;
        var (visible, _) = Host.CanvasViewport;
        drag = new PanDrag(windowPoint, new Point(visible.X, visible.Y));
        ProtectedCursor = InputSystemCursor.Create(InputSystemCursorShape.SizeAll);
    }

    private void OnPointerMoved(object sender, PointerRoutedEventArgs e)
    {
        var point = Position(e);
        if (drag is null)
        {
            UpdateCursor(point);
            return;
        }
        if (drag is PanDrag pan)
        {
            if (Host is null) return;
            var (_, zoom) = Host.CanvasViewport;
            var now = WindowPosition(e);
            var scale = Math.Max(zoom, 0.01);
            Host.CanvasScrollTo(Math.Max(0, pan.Origin.X - (now.X - pan.Start.X) / scale), Math.Max(0, pan.Origin.Y - (now.Y - pan.Start.Y) / scale));
            return;
        }
        if (rightDrag && drag is LineDrag right && right.Origin is { } origin && Drawing.Distance(point, origin) > 4) rightDragMoved = true;
        MouseDragged(point);
    }

    /// Pointer moved with the button down (also used by the smoke test).
    public void MouseDragged(Point point)
    {
        switch (drag)
        {
            case MoveDrag move:
            {
                var dx = Math.Round((point.X - move.Start.X) / GridStep, MidpointRounding.AwayFromZero) * GridStep;
                var dy = Math.Round((point.Y - move.Start.Y) / GridStep, MidpointRounding.AwayFromZero) * GridStep;
                foreach (var block in system.Blocks)
                {
                    if (!move.Origins.TryGetValue(block.Id, out var origin)) continue;
                    block.X = Math.Max(0, origin.X + dx);
                    block.Y = Math.Max(0, origin.Y + dy);
                }
                MoveRoutes(move.Routes, new Point(dx, dy));
                drag = move with { Moved = dx != 0 || dy != 0 };
                break;
            }
            case SegmentDrag segment:
            {
                var delta = new Point(point.X - segment.Start.X, point.Y - segment.Start.Y);
                if (!segment.Moved && Math.Sqrt(delta.X * delta.X + delta.Y * delta.Y) <= 3) return;
                DragSegments(segment.Lines, delta);
                drag = segment with { Moved = true };
                break;
            }
            case LineDrag line:
                drag = line with { Current = point };
                break;
            case ReverseLineDrag reverse:
                drag = reverse with { Current = point };
                break;
            case BandDrag band:
            {
                drag = band with { Current = point };
                var rect = new Rect(Math.Min(band.Start.X, point.X), Math.Min(band.Start.Y, point.Y),
                                    Math.Abs(point.X - band.Start.X), Math.Abs(point.Y - band.Start.Y));
                Selection = [.. band.Base.Union(system.Blocks.Where(block => Drawing.Intersects(rect, block.Frame)).Select(block => block.Id))];
                SelectedLine = null;
                break;
            }
            default:
                return;
        }
        Redraw();
    }

    private void OnPointerReleased(object sender, PointerRoutedEventArgs e)
    {
        var point = Position(e);
        ReleasePointerCapture(e.Pointer);
        e.Handled = true;
        if (drag is PanDrag)
        {
            drag = null;
            ProtectedCursor = null;
            return;
        }
        if (rightDrag)
        {
            rightDrag = false;
            if (drag is LineDrag line)
            {
                drag = null;
                if (rightDragMoved) FinishLine(line.From, line.Output, point);
                else if (SelectedLine is { } index) LineMenu(index).ShowAt(this, point);
                Redraw();
                return;
            }
            drag = null;
            ShowContextMenu(point);
            return;
        }
        MouseUp(point);
    }

    /// Left button up (also used by the smoke test).
    public void MouseUp(Point point)
    {
        var finished = drag;
        drag = null;
        switch (finished)
        {
            case SegmentDrag { Moved: true } segment:
                Host?.CanvasDidChange("Move Line", segment.Before);
                UpdateSize();
                break;
            case MoveDrag { Moved: true } move:
                Host?.CanvasDidChange(Selection.Count == 1 ? "Move Block" : "Move Blocks", move.Before);
                UpdateSize();
                break;
            case LineDrag line:
                FinishLine(line.From, line.Output, point);
                break;
            case ReverseLineDrag reverse:
                if ((OutputPortAt(point) ?? OutputPortInside(point)) is { } output) Connect(output.Block.Id, output.Port, reverse.To, reverse.Input);
                break;
            case BandDrag:
                Host?.CanvasSelectionChanged();
                break;
        }
        Redraw();
    }

    /// Right-button branch drag from a line (also used by the smoke test).
    public void RightDrag(Point from, Point to)
    {
        if (BlockAt(from) is not null || LineAt(from) is not { } index) return;
        BeginBranch(index, from);
        MouseDragged(to);
        if (drag is LineDrag line)
        {
            drag = null;
            FinishLine(line.From, line.Output, to);
        }
        Redraw();
    }

    private void OnDoubleTapped(object sender, DoubleTappedRoutedEventArgs e)
    {
        e.Handled = true;
        DoubleClick(e.GetPosition(this));
    }

    /// Double click: opens a block, or names a line (also used by the smoke test).
    public void DoubleClick(Point point)
    {
        drag = null;
        if (BlockAt(point) is { } block)
        {
            Host?.CanvasOpen(block);
            return;
        }
        if ((LineLabelAt(point) ?? LineAt(point)) is { } index) EditLineName(index);
    }

    private void FinishLine(string from, int output, Point point)
    {
        if ((InputPortAt(point) ?? InputPortInside(point)) is { } input) Connect(from, output, input.Block.Id, input.Port);
    }

    private void BeginBranch(int index, Point point)
    {
        var line = system.Connections[index];
        var origin = NearestPoint(index, point);
        Select([], index);
        drag = new LineDrag(line.From, line.Output, point, origin);
    }

    /// Resize cursor over draggable line segments.
    private void UpdateCursor(Point point)
    {
        InputSystemCursorShape? shape = null;
        if (OutputPortAt(point) is null && InputPortAt(point) is null && BlockAt(point) is null && LineAt(point) is { } index
            && SegmentAt(index, point) is { } hit)
        {
            var horizontal = Math.Abs(hit.Path[hit.Segment].Y - hit.Path[hit.Segment + 1].Y) < 0.01;
            shape = horizontal ? InputSystemCursorShape.SizeNorthSouth : InputSystemCursorShape.SizeWestEast;
        }
        ProtectedCursor = shape is { } value ? InputSystemCursor.Create(value) : null;
    }

    /// Dropping a line on a block body picks its first free (else nearest) input.
    private (ModelBlock Block, int Port)? InputPortInside(Point point)
    {
        if (BlockAt(point) is not { } block) return null;
        var count = Ports(block).Inputs;
        if (count == 0) return null;
        var used = system.Connections.Where(line => line.To == block.Id).Select(line => line.Input).ToHashSet();
        for (var index = 1; index <= count; index++) if (!used.Contains(index)) return (block, index);
        var nearest = Enumerable.Range(1, count).MinBy(index => Drawing.Distance(InputPoint(block, index), point));
        return (block, nearest);
    }

    private (ModelBlock Block, int Port)? OutputPortInside(Point point)
    {
        if (BlockAt(point) is not { } block) return null;
        var count = Ports(block).Outputs;
        if (count == 0) return null;
        var nearest = Enumerable.Range(1, count).MinBy(index => Drawing.Distance(OutputPoint(block, index), point));
        return (block, nearest);
    }

    // MARK: Context menus

    private void ShowContextMenu(Point point)
    {
        if (BlockAt(point) is null && (LineAt(point) ?? LineLabelAt(point)) is { } index)
        {
            Select([], index);
            LineMenu(index).ShowAt(this, point);
            return;
        }
        if (BlockAt(point) is not { } block)
        {
            var menu = new MenuFlyout();
            Add(menu, "Paste", () => _ = PasteFragment(), "");
            Add(menu, "Select All", SelectAll);
            menu.ShowAt(this, point);
            return;
        }
        if (!Selection.Contains(block.Id)) Select([block.Id]);
        BlockMenu(block).ShowAt(this, point);
    }

    private static MenuFlyoutItem Add(MenuFlyout menu, string title, Action action, string? glyph = null, string? shortcut = null)
    {
        var item = new MenuFlyoutItem { Text = title };
        if (glyph is not null) item.Icon = new FontIcon { Glyph = glyph };
        if (shortcut is not null) item.KeyboardAcceleratorTextOverride = shortcut;
        item.Tag = action;
        item.Click += (_, _) => action();
        menu.Items.Add(item);
        return item;
    }

    /// Context menu of a block (titles as on macOS, read by the smoke test).
    public MenuFlyout BlockMenu(ModelBlock block)
    {
        var menu = new MenuFlyout();
        if (block.Type == "Submodel") Add(menu, "Open Submodel", () => Host?.CanvasOpen(block));
        if (block.Type == "StateMachine") Add(menu, "Open Chart", () => Host?.CanvasOpen(block));
        Add(menu, "Block Parameters…", () => Host?.CanvasShowParameters(block), "");
        menu.Items.Add(new MenuFlyoutSeparator());
        Add(menu, "Rotate", RotateBlocks, "", "Ctrl+R");
        Add(menu, "Flip", FlipBlocks, "", "Ctrl+Shift+I");
        menu.Items.Add(new MenuFlyoutSeparator());
        Add(menu, "Cut", Cut, "", "Ctrl+X");
        Add(menu, "Copy", () => { if (!CopySelection()) WindowSupport.Beep(); }, "", "Ctrl+C");
        Add(menu, "Duplicate", () => DuplicateSelection(), null, "Ctrl+D");
        menu.Items.Add(new MenuFlyoutSeparator());
        Add(menu, "Delete", DeleteSelection, "", "Del");
        return menu;
    }

    public MenuFlyout LineMenu(int index)
    {
        var menu = new MenuFlyout();
        Add(menu, "Name Line…", () => EditLineName(index), "");
        if (AdjustedBranches(index).Count > 0) Add(menu, "Reset Line Route", () => ResetLineRoute(index));
        menu.Items.Add(new MenuFlyoutSeparator());
        Add(menu, "Delete Line", DeleteSelection, "");
        return menu;
    }

    /// Runs a context menu entry by title (smoke test).
    public static bool Perform(MenuFlyout menu, string title)
    {
        if (menu.Items.OfType<MenuFlyoutItem>().FirstOrDefault(item => item.Text == title)?.Tag is not Action action) return false;
        action();
        return true;
    }

    // MARK: Keyboard

    private void OnKeyDown(object sender, KeyRoutedEventArgs e)
    {
        var shift = Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Shift)
            .HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down);
        var step = shift ? GridStep : 1;
        switch (e.Key)
        {
            case VirtualKey.Delete or VirtualKey.Back: DeleteSelection(); break;
            case VirtualKey.Left: Nudge(-step, 0); break;
            case VirtualKey.Right: Nudge(step, 0); break;
            case VirtualKey.Down: Nudge(0, step); break;
            case VirtualKey.Up: Nudge(0, -step); break;
            case VirtualKey.Enter:
                if (Selection.Count == 1 && system.Block(Selection.First()) is { } block) Host?.CanvasOpen(block);
                break;
            case VirtualKey.Escape: Select([]); break;
            default: return;
        }
        e.Handled = true;
    }

    // MARK: Drag and drop from the library

    private void OnDragOver(object sender, DragEventArgs e)
    {
        e.AcceptedOperation = e.DataView.Properties.ContainsKey(BlockTypeProperty) ? DataPackageOperation.Copy : DataPackageOperation.None;
    }

    private void OnDrop(object sender, DragEventArgs e)
    {
        if (!e.DataView.Properties.TryGetValue(BlockTypeProperty, out var value) || value is not string type) return;
        Host?.CanvasInsert(type, e.GetPosition(this));
        Focus(FocusState.Programmatic);
    }

    // MARK: Drawing

    private static Color C(Theme.Pair pair) => pair.Color;
    private static Color A(Theme.Pair pair, double alpha) => Theme.WithAlpha(pair.Color, alpha);

    private void DrawGrid()
    {
        var size = new Size(Width, Height);
        if (gridSize == size && gridDark == Theme.Dark) return;
        gridSize = size;
        gridDark = Theme.Dark;
        gridLayer.Children.Clear();
        const double spacing = 20;
        var minor = new GeometryGroup();
        var major = new GeometryGroup();
        for (var x = 0.0; x <= size.Width; x += spacing)
        {
            for (var y = 0.0; y <= size.Height; y += spacing)
            {
                var isMajor = (int)Math.Round(x / spacing) % 5 == 0 && (int)Math.Round(y / spacing) % 5 == 0;
                (isMajor ? major : minor).Children.Add(Drawing.Circle(new Point(x, y), isMajor ? 1.3 : 0.75));
            }
        }
        Drawing.Add(gridLayer, minor, fill: A(Theme.ModelGrid, Theme.ModelGrid.Color.A / 255.0 * 0.55));
        Drawing.Add(gridLayer, major, fill: C(Theme.ModelGrid));
    }

    public void Redraw()
    {
        root.Background = Theme.ModelBackground.Brush;
        DrawGrid();
        layer.Children.Clear();
        var all = Routes();
        var labelled = new HashSet<string>();
        for (var index = 0; index < system.Connections.Count; index++)
        {
            if (!all.TryGetValue(index, out var points)) continue;
            var line = system.Connections[index];
            var key = $"{line.From}:{line.Output}";
            var width = signalWidths.GetValueOrDefault(key, 1);
            var thickness = width > 1 ? 3 : 1.4;
            var selected = SelectedLine == index;
            if (selected) DrawLine(points, A(Theme.Accent, 0.22), thickness + 6, arrow: false);
            DrawLine(points, selected ? C(Theme.Accent) : C(Theme.Wire), selected ? thickness + 0.6 : thickness);
            var fromSubsystem = system.Block(line.From)?.Type == "Submodel";  // labelled at the port instead
            if (width > 1 && !fromSubsystem && labelled.Add(key))
            {
                DrawWidthBadge(width.ToString(CultureInfo.InvariantCulture), new Point(points[0].X + 14, points[0].Y - 9));
            }
        }
        foreach (var dot in BranchPoints(all))
        {
            Drawing.Add(layer, Drawing.Circle(dot, 4.5), fill: C(Theme.ModelBackground));
            Drawing.Add(layer, Drawing.Circle(dot, 3), fill: C(Theme.Wire));
        }
        foreach (var block in system.Blocks) DrawBlock(block);
        // Line names last, so blocks never hide them.
        for (var index = 0; index < system.Connections.Count; index++)
        {
            var line = system.Connections[index];
            if (line.Name is not { } name || LineLabelFrame(index, all) is not { } frame) continue;
            var selected = SelectedLine == index;
            var pill = new Rect(frame.X - 1, frame.Y, frame.Width + 2, frame.Height);
            Drawing.Add(layer, Drawing.RoundedRectangle(pill, frame.Height / 2), C(Theme.BlockFill),
                        selected ? C(Theme.Accent) : A(Theme.BlockStroke, 0.3));
            Drawing.TextAt(layer, name, new Point(frame.X + 3, frame.Y + 1), 10, selected ? C(Theme.Accent) : C(Theme.Text));
        }
        switch (drag)
        {
            case LineDrag line:
                if (line.Origin is { } origin)
                {
                    DrawLine(Route(origin, line.Current, null, null), C(Theme.Accent), 1.4, dashed: true);
                    Drawing.Add(layer, Drawing.Circle(origin, 3), fill: C(Theme.Accent));
                }
                else if (system.Block(line.From) is { } source)
                {
                    DrawLine(Route(OutputPoint(source, line.Output), line.Current, source, null), C(Theme.Accent), 1.4, dashed: true);
                }
                break;
            case ReverseLineDrag reverse:
                if (system.Block(reverse.To) is { } target)
                {
                    DrawLine(Route(reverse.Current, InputPoint(target, reverse.Input), null, target), C(Theme.Accent), 1.4, dashed: true);
                }
                break;
            case BandDrag band:
                var rect = new Rect(Math.Min(band.Start.X, band.Current.X), Math.Min(band.Start.Y, band.Current.Y),
                                    Math.Abs(band.Current.X - band.Start.X), Math.Abs(band.Current.Y - band.Start.Y));
                Drawing.Add(layer, Drawing.RoundedRectangle(rect, 4), C(Theme.AccentSoft), C(Theme.Accent), 1, Drawing.Dash(5, 3));
                break;
        }
        if (system.Blocks.Count == 0)
        {
            var visible = Host?.CanvasViewport.Visible ?? new Rect(0, 0, 800, 500);
            if (visible.Width <= 0) visible = new Rect(0, 0, 800, 500);
            Drawing.Text(layer, "Drag blocks from the library, or double-click a library entry.",
                         new Point(visible.X + visible.Width / 2, visible.Y + visible.Height / 2), 13, A(Theme.Muted, 0.7));
        }
    }

    /// Signal line with rounded bends and a filled chevron at the end.
    private void DrawLine(List<Point> points, Color color, double width, bool dashed = false, bool arrow = true)
    {
        if (points.Count < 2) return;
        var path = Drawing.Add(layer, Drawing.Polygon(points, 7), stroke: color, thickness: width, dash: dashed ? Drawing.Dash(5 / width, 4 / width) : null);
        path.StrokeStartLineCap = PenLineCap.Round;
        path.StrokeEndLineCap = PenLineCap.Round;
        if (!arrow) return;
        Point last = points[^1], previous = points[^2];
        var angle = Math.Atan2(last.Y - previous.Y, last.X - previous.X);
        var size = 7 + width;
        var left = new Point(last.X - size * Math.Cos(angle - 0.5), last.Y - size * Math.Sin(angle - 0.5));
        var right = new Point(last.X - size * Math.Cos(angle + 0.5), last.Y - size * Math.Sin(angle + 0.5));
        var notch = new Point(last.X - size * 0.6 * Math.Cos(angle), last.Y - size * 0.6 * Math.Sin(angle));
        var figure = new PathFigure { StartPoint = left, IsClosed = true, IsFilled = true };
        figure.Segments.Add(new LineSegment { Point = last });
        figure.Segments.Add(new LineSegment { Point = right });
        figure.Segments.Add(new QuadraticBezierSegment { Point1 = notch, Point2 = left });
        var head = new PathGeometry();
        head.Figures.Add(figure);
        Drawing.Add(layer, head, fill: color);
    }

    /// Vector width as a small rounded badge on the line.
    private void DrawWidthBadge(string text, Point center)
    {
        var size = Drawing.Measure(text, 9, FontWeights.Bold);
        var rect = new Rect(center.X - size.Width / 2 - 4, center.Y - size.Height / 2 - 1, size.Width + 8, size.Height + 2);
        Drawing.Add(layer, Drawing.RoundedRectangle(rect, rect.Height / 2), C(Theme.Wire));
        Drawing.TextAt(layer, text, new Point(rect.X + 4, rect.Y + 1), 9, Microsoft.UI.Colors.White, FontWeights.Bold);
    }

    private Theme.Pair CategoryColor(ModelBlock block) => Theme.Category(Library.Spec(block.Type)?.Category ?? block.Type);

    private static Geometry Shape(ModelBlock block)
    {
        var rect = block.Frame;
        switch (block.Type)
        {
            case "Gain":
            {
                // Arrow tag pointing along the signal flow.
                var tip = Math.Min(rect.Width, rect.Height) * 0.42;
                double minX = rect.Left, maxX = rect.Right, minY = rect.Top, maxY = rect.Bottom;
                double midX = minX + rect.Width / 2, midY = minY + rect.Height / 2;
                Point[] corners = block.Direction switch
                {
                    ModelOrientation.Right => [new(minX, minY), new(maxX - tip, minY), new(maxX, midY), new(maxX - tip, maxY), new(minX, maxY)],
                    ModelOrientation.Left => [new(maxX, minY), new(minX + tip, minY), new(minX, midY), new(minX + tip, maxY), new(maxX, maxY)],
                    ModelOrientation.Down => [new(minX, minY), new(minX, maxY - tip), new(midX, maxY), new(maxX, maxY - tip), new(maxX, minY)],
                    _ => [new(minX, maxY), new(minX, minY + tip), new(midX, minY), new(maxX, minY + tip), new(maxX, maxY)],
                };
                return Drawing.Polygon(corners, 5, closed: true);
            }
            case "Sum" when rect.Width >= rect.Height * 0.8 && rect.Height <= rect.Width * 1.25:
                return Drawing.Ellipse(rect);
            case "Input" or "Output":
                return Drawing.RoundedRectangle(rect, rect.Height / 2);
            case "VectorJoin" or "VectorSplit":
                return Drawing.RoundedRectangle(rect, 2.5);
            default:
                return Drawing.RoundedRectangle(rect, 8);
        }
    }

    private void DrawBlock(ModelBlock block)
    {
        var selected = Selection.Contains(block.Id);
        var failed = errorIds.Contains(block.Id);
        var tint = CategoryColor(block);
        var bar = block.Type is "VectorJoin" or "VectorSplit";
        var plain = block.Type is "Sum" or "Gain" or "Input" or "Output";
        var rect = block.Frame;
        if (block.Type is "Submodel" or "StateMachine")
        {
            // A second card peeking out behind marks a block that opens with a double-click.
            var behind = new Rect(rect.X + 4, rect.Y + 4, rect.Width, rect.Height);
            Drawing.Add(layer, Drawing.RoundedRectangle(behind, 8), C(Theme.BlockFill), A(tint, 0.55));
        }
        if (selected || failed)
        {
            Drawing.Add(layer, Shape(block), stroke: A(failed ? Theme.Danger : Theme.Accent, 0.2), thickness: 7);
        }
        // Soft shadow under the card.
        var shadow = Drawing.Add(layer, Shape(block), fill: Theme.WithAlpha(Microsoft.UI.Colors.Black, Theme.Dark ? 0.3 : 0.1));
        shadow.RenderTransform = new TranslateTransform { X = 0, Y = 2 };
        Drawing.Add(layer, Shape(block), fill: bar ? C(Theme.Wire) : C(Theme.BlockFill));
        if (failed)
        {
            Drawing.Add(layer, Shape(block), fill: A(Theme.Danger, 0.1));
        }
        else if (!bar)
        {
            // Category tint: a soft wash plus an accent band along the input side.
            Drawing.Add(layer, Shape(block), fill: A(tint, 0.07));
            if (!plain)
            {
                var (dx, dy) = block.Direction.Vector();
                Rect band;
                if (dx > 0) band = new Rect(rect.Left, rect.Top, 4, rect.Height);
                else if (dx < 0) band = new Rect(rect.Right - 4, rect.Top, 4, rect.Height);
                else if (dy > 0) band = new Rect(rect.Left, rect.Top, rect.Width, 4);
                else band = new Rect(rect.Left, rect.Bottom - 4, rect.Width, 4);
                var accent = Drawing.Add(layer, Shape(block), fill: C(tint));
                accent.Clip = new RectangleGeometry { Rect = band };
            }
        }
        if (!bar || selected || failed)
        {
            var strokeColor = failed ? C(Theme.Danger) : selected ? C(Theme.Accent) : plain ? C(tint) : C(Theme.BlockStroke);
            Drawing.Add(layer, Shape(block), stroke: strokeColor, thickness: selected || failed ? 2 : 1.1);
        }

        var (inputs, outputs) = Ports(block);
        var flow = block.Direction.Vector();
        for (var index = 1; index <= inputs; index++) DrawPort(InputPoint(block, index), true, tint);
        for (var index = 1; index <= outputs; index++) DrawPort(OutputPoint(block, index), false, tint);
        if (block.Type == "Sum" && (block.Param("signs") ?? Library.Spec("Sum")?.Params.FirstOrDefault().Value) is { } signs)
        {
            var marks = signs.Where(character => character is '+' or '-').ToList();
            for (var offset = 0; offset < marks.Count && offset < inputs; offset++)
            {
                var point = InputPoint(block, offset + 1);
                Drawing.Text(layer, marks[offset] == '-' ? "−" : "+", new Point(point.X + 9 * flow.Dx, point.Y + 9 * flow.Dy), 10,
                             marks[offset] == '-' ? C(Theme.Danger) : C(tint), weight: FontWeights.Bold);
            }
        }
        if (block.Type == "StateMachine" && block.Chart is { } chart)
        {
            // Data names next to the ports they belong to.
            List<string> Names(string scope) => [.. chart.Data.Where(item => item.Scope == scope)
                .OrderBy(item => int.TryParse(item.Port, out var port) ? port : 0).Select(item => item.Name)];
            var inputNames = Names("input");
            for (var offset = 0; offset < inputNames.Count && offset < inputs; offset++)
            {
                DrawPortLabel(inputNames[offset], InputPoint(block, offset + 1), flow);
            }
            var outputNames = Names("output");
            if (outputNames.Count < outputs) outputNames.Add("state");
            for (var offset = 0; offset < outputNames.Count && offset < outputs; offset++)
            {
                DrawPortLabel(outputNames[offset], OutputPoint(block, offset + 1), (-flow.Dx, -flow.Dy));
            }
        }
        if (block.Type == "Submodel")
        {
            // Width labels at submodel outputs from the submodel's own `signals` entries (M31, section 6).
            for (var index = 1; index <= outputs; index++)
            {
                if (signalWidths.GetValueOrDefault($"{block.Id}:{index}", 1) is var width && width <= 1) continue;
                var point = OutputPoint(block, index);
                DrawWidthBadge(width.ToString(CultureInfo.InvariantCulture),
                               new Point(point.X + 16 * flow.Dx + 6 * Math.Abs(flow.Dy), point.Y + 16 * flow.Dy - 9 * Math.Abs(flow.Dx)));
            }
        }

        var glyph = Label(block);
        var gainShift = block.Type == "Gain" ? -0.1 : 0;
        var center = new Point(rect.X + rect.Width / 2 + gainShift * rect.Width * flow.Dx, rect.Y + rect.Height / 2 + gainShift * rect.Height * flow.Dy);
        if (block.Type == "StateMachine")
        {
            // Title at the top, clear of the data names at the ports.
            Drawing.Text(layer, glyph, new Point(rect.X + rect.Width / 2, rect.Top + 10), 10, C(Theme.Text), rect.Width - 30, FontWeights.SemiBold);
        }
        else if (!bar)
        {
            Drawing.Text(layer, glyph, center, 11.5, C(Theme.Text), rect.Width - 12, FontWeights.Medium);
        }
        var stacked = block.Type is "Submodel" or "StateMachine" ? 4 : 0;
        Drawing.Text(layer, block.Id, new Point(rect.X + rect.Width / 2, rect.Bottom + 10 + stacked), 10,
                     failed ? C(Theme.Danger) : C(Theme.Muted), Math.Max(rect.Width + 60, 80), FontWeights.Medium);
    }

    /// Ports as dots on the block outline: hollow rings for inputs, filled dots for outputs.
    private void DrawPort(Point point, bool input, Theme.Pair tint) =>
        Drawing.Add(layer, Drawing.Circle(point, 3.6), input ? C(Theme.BlockFill) : C(tint), C(tint), 1.4);

    /// Small port label inside the block, starting next to `point` and running along `inward`.
    private void DrawPortLabel(string text, Point point, (double Dx, double Dy) inward)
    {
        var size = Drawing.Measure(text, 9);
        var reach = inward.Dx != 0 ? size.Width / 2 + 7 : size.Height / 2 + 6;
        Drawing.Text(layer, text, new Point(point.X + inward.Dx * reach, point.Y + inward.Dy * reach), 9, C(Theme.Muted));
    }

    private string Label(ModelBlock block)
    {
        string Value(string name) =>
            block.Param(name) ?? Library.Spec(block.Type)?.Params.FirstOrDefault(param => param.Name == name).Value ?? "";
        switch (block.Type)
        {
            case "Constant": return Value("value");
            case "Gain": return Value("gain");
            case "Sum": return "Σ";
            case "Product": return "×";
            case "Bias": return "u+" + Value("bias");
            case "Integrator": return "1/s";
            case "Derivative": return "du/dt";
            case "SampleDelay": return "1/z";
            case "Memory": return "Mem";
            case "TransferFunction" or "DiscreteTransferFunction" or "DiscreteFilter": return Value("numerator") + "/" + Value("denominator");
            case "ElementaryFunction" or "TrigFunction" or "Extremum": return Value("function");
            case "Compare" or "LogicGate": return Value("operator");
            case "VariableSink": return Value("name");
            case "TagSend" or "TagReceive": return "[" + Value("tag") + "]";
            case "Selector": return "sel " + Value("indices");
            case "Zero": return "0";
            case "Input" or "Output":
                if (block.Param("port") is { Length: > 0 } port) return port;
                return (system.Blocks.Where(item => item.Type == block.Type).ToList().IndexOf(block) + 1).ToString(CultureInfo.InvariantCulture);
            case "Submodel": return "Submodel";
            case "StateMachine": return "State Machine";
            default: return block.Type;
        }
    }
}
