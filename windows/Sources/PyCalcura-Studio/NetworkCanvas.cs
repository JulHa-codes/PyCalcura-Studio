using System.Globalization;
using System.Text.Json.Nodes;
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

/// The window around the network canvas (NetworkWindow).
public interface INetworkCanvasHost
{
    NetworkDocument Network { get; }
    /// Snapshot of the document, taken before a change.
    string CanvasSnapshot();
    /// Registers an undoable change that started from `before`.
    void CanvasDidChange(string actionName, string before);
    void CanvasSelectionChanged();
    /// Inserts a layer dropped from the library at `point` (canvas coordinates); returns the new node id.
    string? CanvasInsert(string type, Point point);
    /// Double click on a node.
    void CanvasOpen(string id);
    void CanvasMessage(string text, bool isError);
    /// Visible part of the canvas in canvas coordinates, and the zoom factor.
    (Rect Visible, double Zoom) CanvasViewport { get; }
    void CanvasScrollTo(double x, double y);
}

/// Copied network nodes with the edges between them (JSON). The system clipboard carries the fragment in a private
/// format; smoke runs keep it in the process so they never touch the user's clipboard.
public static class NetworkClipboard
{
    public const string Format = "PyCalcuraStudio.NetworkFragment";
    public static bool UseSystem { get; set; } = true;
    private static string? local;

    public static void Set(string json)
    {
        local = json;
        if (!UseSystem) return;
        try
        {
            var package = new DataPackage();
            package.SetData(Format, json);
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
            return null;
        }
        catch (Exception error) when (error is System.Runtime.InteropServices.COMException or UnauthorizedAccessException)
        {
            return local;
        }
    }

    public static bool CanPaste
    {
        get
        {
            if (!UseSystem) return local is not null;
            try
            {
                return Clipboard.GetContent().Contains(Format);
            }
            catch (Exception error) when (error is System.Runtime.InteropServices.COMException or UnauthorizedAccessException)
            {
                return local is not null;
            }
        }
    }
}

/// Draws and edits the network graph (the counterpart of NetworkCanvasView.swift): vertical flow (inputs on top), node
/// cards coloured by category, curved edges with arrowheads, ports, live shape badges, rubber band selection,
/// copy/paste and drop from the library. Coordinates have the origin at the top left and are the `x`/`y` of the spec's
/// nodes.
public sealed partial class NetworkCanvas : UserControl
{
    /// Data package property with the layer type dragged from the library.
    public const string LayerTypeProperty = "PyCalcuraStudio.NetworkLayer";

    public INetworkCanvasHost? Host { get; set; }
    public HashSet<string> Selection { get; private set; } = [];
    public NetworkEdge? SelectedEdge { get; private set; }
    private Dictionary<string, NetworkNodeInfo> info = [];
    /// Shapes, parameters and errors per node id from the last `nn_check`.
    public Dictionary<string, NetworkNodeInfo> Info
    {
        get => info;
        set
        {
            info = value;
            Redraw();
        }
    }
    private Dictionary<string, string> flagged = [];
    /// Nodes named by diagnostics without a per-node error (e.g. "the head is missing an input").
    public Dictionary<string, string> Flagged
    {
        get => flagged;
        set
        {
            flagged = value;
            Redraw();
        }
    }
    public bool IsEditable { get; set; } = true;
    private int pasteCount;
    private string? pasteSource;
    private string? hoverNode;
    private NetworkEdge? hoverEdge;
    private Point? dropHighlight;

    private abstract record Drag;
    private sealed record MoveDrag(Point Start, Dictionary<string, Point> Origins, string Before, bool Moved) : Drag;
    private sealed record ConnectDrag(string From, Point Current) : Drag;
    private sealed record BandDrag(Point Start, Point Current, HashSet<string> Base) : Drag;
    private sealed record PanDrag(Point Start, Point Origin) : Drag;
    private Drag? drag;
    private const double GridStep = 10;

    private readonly Grid root = new();
    private readonly Canvas gridLayer = new() { IsHitTestVisible = false };
    private readonly Canvas layer = new() { IsHitTestVisible = false };
    private Size gridSize;
    private bool? gridDark;

    public NetworkCanvas()
    {
        IsTabStop = true;
        UseSystemFocusVisuals = false;
        AllowDrop = true;
        root.Children.Add(gridLayer);
        root.Children.Add(layer);
        Content = root;
        Width = 1200;
        Height = 1000;
        AutomationProperties.SetName(this, "Network diagram");
        PointerPressed += OnPointerPressed;
        PointerMoved += OnPointerMoved;
        PointerReleased += OnPointerReleased;
        PointerExited += (_, _) =>
        {
            if (hoverNode is null && hoverEdge is null) return;
            hoverNode = null;
            hoverEdge = null;
            Redraw();
        };
        PointerCaptureLost += (_, _) => { if (drag is PanDrag) drag = null; };
        DoubleTapped += (_, args) =>
        {
            args.Handled = true;
            DoubleClick(args.GetPosition(this));
        };
        KeyDown += OnKeyDown;
        DragOver += OnDragOver;
        DragLeave += (_, _) =>
        {
            dropHighlight = null;
            Redraw();
        };
        Drop += OnDrop;
        ActualThemeChanged += (_, _) => Redraw();
    }

    private NetworkDocument? Document => Host?.Network;
    private NetworkLayerCatalog Catalog => Document?.Catalog ?? NetworkLayerCatalog.Builtin;

    // MARK: Geometry

    public static Point InputPoint(NetworkNode node, int port = 0, int count = 1)
    {
        var frame = node.Frame;
        var mid = frame.X + frame.Width / 2;
        if (count <= 1) return new Point(mid, frame.Y);
        var span = Math.Min(frame.Width - 40, (count - 1) * 34.0);
        return new Point(mid - span / 2 + span * port / (count - 1), frame.Y);
    }

    public static Point OutputPoint(NetworkNode node) => new(node.X + NetworkNode.NodeSize.Width / 2, node.Y + NetworkNode.NodeSize.Height);

    /// End point of an edge on its target (merge layers spread their ports along the top edge).
    public Point EndPoint(NetworkEdge edge, NetworkNode target)
    {
        if (Document is not { } document) return InputPoint(target);
        var incoming = document.Incoming(target.Id);
        var position = incoming.IndexOf(edge);
        if (Catalog.Ports(target.Type).Inputs != NetworkLayerSpec.Many || incoming.Count <= 1 || position < 0) return InputPoint(target);
        return InputPoint(target, position, incoming.Count);
    }

    /// Control points of an edge: it leaves the output downwards and enters the input from above.
    private static (Point, Point) Curve(Point start, Point end)
    {
        var reach = Math.Max(Math.Max(36, Math.Abs(end.Y - start.Y) / 2), end.Y < start.Y ? 80 : 0);
        return (new Point(start.X, start.Y + reach), new Point(end.X, end.Y - reach));
    }

    private (Point Start, Point End)? EdgePoints(NetworkEdge edge)
    {
        if (Document is not { } document || document.Node(edge.From) is not { } source || document.Node(edge.To) is not { } target) return null;
        return (OutputPoint(source), EndPoint(edge, target));
    }

    private static List<Point> Sampled(Point start, Point end)
    {
        var (c1, c2) = Curve(start, end);
        var points = new List<Point>();
        for (var step = 0; step <= 24; step++)
        {
            double t = step / 24.0, u = 1 - t;
            double a = u * u * u, b = 3 * u * u * t, c = 3 * u * t * t, d = t * t * t;
            points.Add(new Point(a * start.X + b * c1.X + c * c2.X + d * end.X, a * start.Y + b * c1.Y + c * c2.Y + d * end.Y));
        }
        return points;
    }

    public NetworkNode? NodeAt(Point point) =>
        Document?.Nodes.LastOrDefault(node => Drawing.Contains(Drawing.Inset(node.Frame, -2, -2), point));

    private NetworkNode? OutputPortAt(Point point) =>
        Document?.Nodes.LastOrDefault(node => Catalog.Ports(node.Type).Outputs != 0 && Drawing.Distance(OutputPoint(node), point) <= 10);

    public NetworkEdge? EdgeAt(Point point)
    {
        if (Document is not { } document) return null;
        for (var index = document.Edges.Count - 1; index >= 0; index--)
        {
            var edge = document.Edges[index];
            if (EdgePoints(edge) is not { } ends) continue;
            var points = Sampled(ends.Start, ends.End);
            for (var segment = 0; segment + 1 < points.Count; segment++)
            {
                if (Drawing.Distance(point, points[segment], points[segment + 1]) <= 5) return edge;
            }
        }
        return null;
    }

    /// The node a connection dragged to `point` would end on (its body or its input port).
    private NetworkNode? ConnectionTarget(Point point) =>
        Document?.Nodes.LastOrDefault(node => Catalog.Ports(node.Type).Inputs != 0
                                              && (Drawing.Contains(Drawing.Inset(node.Frame, -6, -6), point)
                                                  || Drawing.Distance(InputPoint(node), point) <= 14));

    public Rect? ContentBounds => Drawing.Union(Document?.Nodes.Select(node => node.Frame) ?? []);

    public void UpdateSize()
    {
        var content = ContentBounds ?? new Rect(0, 0, 0, 0);
        var (visible, _) = Host?.CanvasViewport ?? (new Rect(0, 0, 0, 0), 1);
        var width = Math.Max(Math.Max(content.Right + 400, visible.Width), 900);
        var height = Math.Max(Math.Max(content.Bottom + 400, visible.Height), 900);
        if (Width != width) Width = width;
        if (Height != height) Height = height;
    }

    // MARK: Selection

    public void Select(IEnumerable<string> ids, NetworkEdge? edge = null)
    {
        Selection = [.. ids];
        SelectedEdge = edge;
        Redraw();
        Host?.CanvasSelectionChanged();
    }

    public void SelectAll() => Select(Document?.Nodes.Select(node => node.Id) ?? []);

    /// Drops ids that no longer exist (after undo).
    public void PruneSelection()
    {
        if (Document is not { } document) return;
        var ids = document.Nodes.Select(node => node.Id).ToHashSet();
        var kept = Selection.Where(ids.Contains).ToHashSet();
        var edge = SelectedEdge is { } selected && document.Edges.Contains(selected) ? selected : (NetworkEdge?)null;
        if (!kept.SetEquals(Selection) || edge != SelectedEdge) Select(kept, edge);
    }

    // MARK: Editing

    public void Change(string name, Action<NetworkDocument> body)
    {
        if (Host is not { } host || !IsEditable) return;
        var before = host.CanvasSnapshot();
        body(host.Network);
        host.CanvasDidChange(name, before);
        UpdateSize();
        Redraw();
    }

    public void DeleteSelection()
    {
        if (!IsEditable || (Selection.Count == 0 && SelectedEdge is null))
        {
            WindowSupport.Beep();
            return;
        }
        var ids = Selection.ToHashSet();
        var edge = SelectedEdge;
        Change(ids.Count == 0 ? "Delete Connection" : ids.Count == 1 ? "Delete Layer" : "Delete Layers", document =>
        {
            if (edge is { } item) document.RemoveEdge(item);
            document.Remove(ids);
        });
        Select([]);
    }

    /// Connects two nodes like dragging from an output port does. Returns false (and reports why) when the edge is not
    /// allowed.
    public bool Connect(string source, string target)
    {
        if (Document is not { } document || !IsEditable) return false;
        if (document.ConnectionProblem(source, target) is { } problem)
        {
            Host?.CanvasMessage(problem, true);
            WindowSupport.Beep();
            return false;
        }
        var replacing = Catalog.Ports(document.Node(target)?.Type ?? "").Inputs != NetworkLayerSpec.Many && document.Incoming(target).Count > 0;
        Change(replacing ? "Replace Connection" : "Connect", network => network.Connect(source, target));
        Select([], document.Edges.Count > 0 ? document.Edges[^1] : null);
        return true;
    }

    private void Nudge(double dx, double dy)
    {
        if (Selection.Count == 0) return;
        var ids = Selection.ToHashSet();
        Change("Move", document =>
        {
            foreach (var node in document.Nodes.Where(node => ids.Contains(node.Id)))
            {
                node.X = Math.Max(0, node.X + dx);
                node.Y = Math.Max(0, node.Y + dy);
            }
        });
    }

    // MARK: Clipboard

    public bool CopySelection()
    {
        if (Document is not { } document || Selection.Count == 0) return false;
        var text = document.Fragment(Selection).ToJsonString();
        NetworkClipboard.Set(text);
        pasteCount = 0;
        pasteSource = text;
        return true;
    }

    public async Task<List<string>> PasteFragment()
    {
        var text = await NetworkClipboard.Get();
        JsonObject? fragment = null;
        try
        {
            fragment = text is null ? null : JsonNode.Parse(text) as JsonObject;
        }
        catch (System.Text.Json.JsonException)
        {
            fragment = null;
        }
        if (!IsEditable || fragment is null)
        {
            WindowSupport.Beep();
            return [];
        }
        if (text != pasteSource)
        {
            pasteSource = text;
            pasteCount = 0;
        }
        pasteCount += 1;
        var shift = pasteCount * 30.0;
        var added = new List<string>();
        Change("Paste", document => added = document.Paste(fragment, new Point(shift, shift)));
        Select(added);
        return added;
    }

    public List<string> DuplicateSelection()
    {
        if (Document is not { } document || !IsEditable || Selection.Count == 0)
        {
            WindowSupport.Beep();
            return [];
        }
        var fragment = document.Fragment(Selection);
        var added = new List<string>();
        Change("Duplicate", network => added = network.Paste(fragment, new Point(30, 30)));
        Select(added);
        return added;
    }

    public void Copy()
    {
        if (!CopySelection()) WindowSupport.Beep();
    }

    public void Cut()
    {
        if (!CopySelection())
        {
            WindowSupport.Beep();
            return;
        }
        DeleteSelection();
    }

    // MARK: Pointer

    private Point WindowPosition(PointerRoutedEventArgs e) => e.GetCurrentPoint(null).Position;

    private void OnPointerPressed(object sender, PointerRoutedEventArgs e)
    {
        Focus(FocusState.Pointer);
        var pointer = e.GetCurrentPoint(this);
        var point = pointer.Position;
        var modifiers = e.KeyModifiers;
        CapturePointer(e.Pointer);
        e.Handled = true;
        if (pointer.Properties.IsMiddleButtonPressed)
        {
            BeginPan(WindowPosition(e));
            return;
        }
        if (pointer.Properties.IsRightButtonPressed)
        {
            drag = null;
            ShowContextMenu(point);
            return;
        }
        MouseDown(point, modifiers.HasFlag(VirtualKeyModifiers.Shift) || modifiers.HasFlag(VirtualKeyModifiers.Control),
                  modifiers.HasFlag(VirtualKeyModifiers.Menu), WindowPosition(e));
    }

    /// Left button down at a canvas point (also used by the smoke test).
    public void MouseDown(Point point, bool extend = false, bool alt = false, Point? windowPoint = null)
    {
        if (IsEditable && OutputPortAt(point) is { } port)
        {
            drag = new ConnectDrag(port.Id, point);
            return;
        }
        if (NodeAt(point) is { } node)
        {
            if (extend)
            {
                var ids = Selection.ToHashSet();
                if (!ids.Remove(node.Id)) ids.Add(node.Id);
                Select(ids);
            }
            else if (!Selection.Contains(node.Id) || SelectedEdge is not null)
            {
                Select([node.Id]);
            }
            if (Host is not { } host || !IsEditable || !Selection.Contains(node.Id))
            {
                drag = null;
                return;
            }
            var origins = host.Network.Nodes.Where(item => Selection.Contains(item.Id)).ToDictionary(item => item.Id, item => new Point(item.X, item.Y));
            drag = new MoveDrag(point, origins, host.CanvasSnapshot(), false);
            return;
        }
        if (EdgeAt(point) is { } edge)
        {
            Select([], edge);
            drag = null;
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
        var point = e.GetCurrentPoint(this).Position;
        if (drag is null)
        {
            Hover(point);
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
        MouseDragged(point);
    }

    /// Pointer moved with the button down (also used by the smoke test).
    public void MouseDragged(Point point)
    {
        switch (drag)
        {
            case MoveDrag move:
            {
                if (Document is not { } document) return;
                var dx = Math.Round((point.X - move.Start.X) / GridStep, MidpointRounding.AwayFromZero) * GridStep;
                var dy = Math.Round((point.Y - move.Start.Y) / GridStep, MidpointRounding.AwayFromZero) * GridStep;
                foreach (var node in document.Nodes)
                {
                    if (!move.Origins.TryGetValue(node.Id, out var origin)) continue;
                    node.X = Math.Max(0, origin.X + dx);
                    node.Y = Math.Max(0, origin.Y + dy);
                }
                drag = move with { Moved = dx != 0 || dy != 0 };
                break;
            }
            case ConnectDrag connect:
                drag = connect with { Current = point };
                break;
            case BandDrag band:
            {
                drag = band with { Current = point };
                var rect = new Rect(Math.Min(band.Start.X, point.X), Math.Min(band.Start.Y, point.Y),
                                    Math.Abs(point.X - band.Start.X), Math.Abs(point.Y - band.Start.Y));
                Selection = [.. band.Base.Union(Document?.Nodes.Where(node => Drawing.Intersects(rect, node.Frame)).Select(node => node.Id) ?? [])];
                SelectedEdge = null;
                break;
            }
            default:
                return;
        }
        Redraw();
    }

    private void OnPointerReleased(object sender, PointerRoutedEventArgs e)
    {
        var point = e.GetCurrentPoint(this).Position;
        ReleasePointerCapture(e.Pointer);
        e.Handled = true;
        if (drag is PanDrag)
        {
            drag = null;
            ProtectedCursor = null;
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
            case MoveDrag { Moved: true } move:
                Host?.CanvasDidChange(Selection.Count == 1 ? "Move Layer" : "Move Layers", move.Before);
                UpdateSize();
                break;
            case ConnectDrag connect:
                if (ConnectionTarget(point) is { } target && target.Id != connect.From) Connect(connect.From, target.Id);
                break;
            case BandDrag:
                Host?.CanvasSelectionChanged();
                break;
        }
        Redraw();
    }

    /// Double click: selects a node and opens it in the inspector (also used by the smoke test).
    public void DoubleClick(Point point)
    {
        drag = null;
        if (NodeAt(point) is not { } node) return;
        Select([node.Id]);
        Host?.CanvasOpen(node.Id);
    }

    private void Hover(Point point)
    {
        var node = NodeAt(point)?.Id;
        var edge = node is null ? EdgeAt(point) : null;
        ProtectedCursor = OutputPortAt(point) is not null ? InputSystemCursor.Create(InputSystemCursorShape.Cross) : null;
        if (node == hoverNode && edge == hoverEdge) return;
        hoverNode = node;
        hoverEdge = edge;
        ToolTipService.SetToolTip(this, Tooltip(node, edge));
        Redraw();
    }

    private string? Tooltip(string? id, NetworkEdge? edge)
    {
        if (Document is not { } document) return null;
        if (id is not null && document.Node(id) is { } node)
        {
            var lines = new List<string> { $"{node.Name} ({document.Label(node.Type)})" };
            var nodeInfo = info.GetValueOrDefault(id);
            if (nodeInfo?.ShapeText is { } text) lines.Add($"Output shape: {text}");
            if (nodeInfo is { Params: > 0 } counted) lines.Add($"Parameters: {counted.Params}");
            if ((nodeInfo?.Error ?? flagged.GetValueOrDefault(id)) is { } error) lines.Add("⚠ " + error);
            return string.Join("\n", lines);
        }
        if (edge is { } item && document.Node(item.From) is { } from && document.Node(item.To) is { } to)
        {
            return $"{from.Name} → {to.Name}" + (Catalog.Ports(to.Type).Inputs == NetworkLayerSpec.Many ? $" (input {item.Port + 1})" : "");
        }
        return null;
    }

    // MARK: Keyboard and context menus

    private void OnKeyDown(object sender, KeyRoutedEventArgs e)
    {
        var shift = InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Shift).HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down);
        var step = shift ? GridStep : 1;
        switch (e.Key)
        {
            case VirtualKey.Delete or VirtualKey.Back: DeleteSelection(); break;
            case VirtualKey.Left: Nudge(-step, 0); break;
            case VirtualKey.Right: Nudge(step, 0); break;
            case VirtualKey.Down: Nudge(0, step); break;
            case VirtualKey.Up: Nudge(0, -step); break;
            case VirtualKey.Enter:
                if (Selection.Count == 1) Host?.CanvasOpen(Selection.First());
                break;
            case VirtualKey.Escape: Select([]); break;
            default: return;
        }
        e.Handled = true;
    }

    private static MenuFlyoutItem Add(MenuFlyout menu, string title, Action action, bool enabled = true, string? shortcut = null)
    {
        var item = new MenuFlyoutItem { Text = title, IsEnabled = enabled, Tag = action };
        if (shortcut is not null) item.KeyboardAcceleratorTextOverride = shortcut;
        item.Click += (_, _) => action();
        menu.Items.Add(item);
        return item;
    }

    /// The context menu at a canvas point (titles as on macOS).
    public MenuFlyout ContextMenu(Point point)
    {
        var menu = new MenuFlyout();
        if (NodeAt(point) is { } node)
        {
            if (!Selection.Contains(node.Id)) Select([node.Id]);
            Add(menu, "Cut", Cut, IsEditable, "Ctrl+X");
            Add(menu, "Copy", Copy, true, "Ctrl+C");
            Add(menu, "Duplicate", () => DuplicateSelection(), IsEditable, "Ctrl+D");
            menu.Items.Add(new MenuFlyoutSeparator());
            Add(menu, "Delete", DeleteSelection, IsEditable, "Del");
        }
        else if (EdgeAt(point) is { } edge)
        {
            Select([], edge);
            Add(menu, "Delete Connection", DeleteSelection, IsEditable, "Del");
        }
        else
        {
            Add(menu, "Paste", () => _ = PasteFragment(), IsEditable && NetworkClipboard.CanPaste, "Ctrl+V");
            Add(menu, "Select All", SelectAll, true, "Ctrl+A");
        }
        return menu;
    }

    private void ShowContextMenu(Point point) => ContextMenu(point).ShowAt(this, point);

    // MARK: Drop from the library

    private void OnDragOver(object sender, DragEventArgs e)
    {
        if (!IsEditable || !e.DataView.Properties.ContainsKey(LayerTypeProperty))
        {
            e.AcceptedOperation = DataPackageOperation.None;
            return;
        }
        e.AcceptedOperation = DataPackageOperation.Copy;
        dropHighlight = e.GetPosition(this);
        Redraw();
    }

    private void OnDrop(object sender, DragEventArgs e)
    {
        dropHighlight = null;
        if (e.DataView.Properties.TryGetValue(LayerTypeProperty, out var value) && value is string type) AcceptDrop(type, e.GetPosition(this));
        else Redraw();
    }

    /// Inserts a layer of `type` at `point`: the drop path of drag and drop (also used by the smoke test).
    public string? AcceptDrop(string type, Point point)
    {
        if (!IsEditable) return null;
        var id = Host?.CanvasInsert(type, point);
        Focus(FocusState.Programmatic);
        Redraw();
        return id;
    }

    // MARK: Drawing

    private static Color C(Theme.Pair pair) => pair.Color;
    private static Color A(Theme.Pair pair, double alpha) => Theme.WithAlpha(pair.Color, alpha);
    private static Color A(Color color, double alpha) => Theme.WithAlpha(color, alpha);

    /// Opaque mix of `top` with opacity `alpha` over `bottom`.
    private static Color Blend(Color bottom, Color top, double alpha) => Color.FromArgb(255,
        (byte)Math.Round(bottom.R + (top.R - bottom.R) * alpha), (byte)Math.Round(bottom.G + (top.G - bottom.G) * alpha),
        (byte)Math.Round(bottom.B + (top.B - bottom.B) * alpha));

    private void DrawGrid()
    {
        var size = new Size(Width, Height);
        if (gridSize == size && gridDark == Theme.Dark) return;
        gridSize = size;
        gridDark = Theme.Dark;
        gridLayer.Children.Clear();
        const double spacing = 20;
        var dots = new GeometryGroup();
        for (var x = 0.0; x <= size.Width; x += spacing)
        {
            for (var y = 0.0; y <= size.Height; y += spacing) dots.Children.Add(new RectangleGeometry { Rect = new Rect(x - 0.6, y - 0.6, 1.2, 1.2) });
        }
        Drawing.Add(gridLayer, dots, fill: A(Theme.ModelGrid, Theme.ModelGrid.Color.A / 255.0 * 0.5));
    }

    public void Redraw()
    {
        root.Background = Theme.ModelBackground.Brush;
        DrawGrid();
        layer.Children.Clear();
        if (Document is not { } document) return;
        var lineage = hoverNode is { } hovered ? document.Lineage(hovered) : [];
        foreach (var edge in document.Edges)
        {
            if (EdgePoints(edge) is not { } ends) continue;
            var selected = edge == SelectedEdge;
            var lit = edge == hoverEdge || (lineage.Contains(edge.From) && lineage.Contains(edge.To));
            if (selected) DrawEdge(ends.Start, ends.End, A(Theme.Accent, 0.22), 7, arrow: false);
            DrawEdge(ends.Start, ends.End, selected || lit ? C(Theme.Accent) : C(Theme.Wire), selected || lit ? 2.2 : 1.5, arrow: true);
        }
        // Port numbers of merge layers.
        foreach (var node in document.Nodes.Where(node => Catalog.Ports(node.Type).Inputs == NetworkLayerSpec.Many))
        {
            var incoming = document.Incoming(node.Id);
            if (incoming.Count <= 1) continue;
            for (var position = 0; position < incoming.Count; position++)
            {
                var point = InputPoint(node, position, incoming.Count);
                DrawPortNumber(position + 1, new Point(point.X + 8, point.Y - 15));
            }
        }
        foreach (var node in document.Nodes) DrawNode(document, node, hoverNode is not null && lineage.Contains(node.Id));
        if (drag is ConnectDrag connect && document.Node(connect.From) is { } source)
        {
            var target = ConnectionTarget(connect.Current);
            var end = target is null ? connect.Current : InputPoint(target);
            var valid = target is null || document.ConnectionProblem(connect.From, target.Id) is null;
            var color = valid ? C(Theme.Accent) : C(Theme.Danger);
            DrawEdge(OutputPoint(source), end, color, 2, arrow: true, dashed: true);
            if (target is not null)
            {
                Drawing.Add(layer, Drawing.RoundedRectangle(Drawing.Inset(target.Frame, -4, -4), 14), stroke: color, thickness: 1.5,
                            dash: Drawing.Dash(4 / 1.5, 3 / 1.5));
            }
        }
        if (drag is BandDrag band)
        {
            var rect = new Rect(Math.Min(band.Start.X, band.Current.X), Math.Min(band.Start.Y, band.Current.Y),
                                Math.Abs(band.Current.X - band.Start.X), Math.Abs(band.Current.Y - band.Start.Y));
            Drawing.Add(layer, new RectangleGeometry { Rect = rect }, A(Theme.Accent, 0.08), A(Theme.Accent, 0.7));
        }
        if (dropHighlight is { } drop)
        {
            var size = NetworkNode.NodeSize;
            var rect = new Rect(drop.X - size.Width / 2, drop.Y - size.Height / 2, size.Width, size.Height);
            Drawing.Add(layer, Drawing.RoundedRectangle(rect, 12), A(Theme.Accent, 0.08), C(Theme.Accent), 1, Drawing.Dash(5, 4));
        }
        if (document.Nodes.Count == 0)
        {
            var visible = Host?.CanvasViewport.Visible ?? new Rect(0, 0, 800, 500);
            if (visible.Width <= 0) visible = new Rect(0, 0, 800, 500);
            Drawing.Text(layer, "Drag layers from the library onto the canvas", new Point(visible.X + visible.Width / 2, visible.Y + visible.Height / 2),
                         13, C(Theme.Muted));
        }
    }

    private void DrawEdge(Point start, Point end, Color color, double width, bool arrow, bool dashed = false)
    {
        var (c1, c2) = Curve(start, end);
        var tip = arrow ? new Point(end.X, end.Y - 1) : end;
        // Stop the line at the arrowhead's base.
        var angle = Math.Atan2(tip.Y - c2.Y, tip.X - c2.X);
        var baseline = arrow ? new Point(tip.X - Math.Cos(angle) * 7, tip.Y - Math.Sin(angle) * 7) : tip;
        var figure = new PathFigure { StartPoint = start, IsClosed = false, IsFilled = false };
        figure.Segments.Add(new BezierSegment { Point1 = c1, Point2 = c2, Point3 = baseline });
        var geometry = new PathGeometry();
        geometry.Figures.Add(figure);
        var path = Drawing.Add(layer, geometry, stroke: color, thickness: width, dash: dashed ? Drawing.Dash(6 / width, 4 / width) : null);
        path.StrokeStartLineCap = PenLineCap.Round;
        path.StrokeEndLineCap = PenLineCap.Round;
        if (!arrow) return;
        var size = 8 + width;
        Drawing.Add(layer, Drawing.Lines([tip, new Point(tip.X - Math.Cos(angle - 0.42) * size, tip.Y - Math.Sin(angle - 0.42) * size),
                                          new Point(tip.X - Math.Cos(angle + 0.42) * size, tip.Y - Math.Sin(angle + 0.42) * size)],
                                         closed: true, filled: true), fill: color);
    }

    private void DrawPortNumber(int number, Point point)
    {
        var text = number.ToString(CultureInfo.InvariantCulture);
        var size = Drawing.Measure(text, 9, FontWeights.Bold);
        var rect = new Rect(point.X - 1, point.Y, Math.Max(size.Width + 6, 13), 13);
        Drawing.Add(layer, Drawing.RoundedRectangle(rect, 6.5), C(Theme.Muted));
        Drawing.TextAt(layer, text, new Point(rect.X + rect.Width / 2 - size.Width / 2, rect.Y + rect.Height / 2 - size.Height / 2), 9,
                       C(Theme.Card), FontWeights.Bold);
    }

    /// A rectangle with rounded corners on the left side only.
    private static PathGeometry LeftRounded(Rect rect, double radius)
    {
        radius = Math.Min(radius, Math.Min(rect.Width, rect.Height / 2));
        var figure = new PathFigure { StartPoint = new Point(rect.X + radius, rect.Y), IsClosed = true, IsFilled = true };
        figure.Segments.Add(new LineSegment { Point = new Point(rect.Right, rect.Y) });
        figure.Segments.Add(new LineSegment { Point = new Point(rect.Right, rect.Bottom) });
        figure.Segments.Add(new LineSegment { Point = new Point(rect.X + radius, rect.Bottom) });
        figure.Segments.Add(new QuadraticBezierSegment { Point1 = new Point(rect.X, rect.Bottom), Point2 = new Point(rect.X, rect.Bottom - radius) });
        figure.Segments.Add(new LineSegment { Point = new Point(rect.X, rect.Y + radius) });
        figure.Segments.Add(new QuadraticBezierSegment { Point1 = new Point(rect.X, rect.Y), Point2 = new Point(rect.X + radius, rect.Y) });
        var geometry = new PathGeometry();
        geometry.Figures.Add(figure);
        return geometry;
    }

    private void DrawNode(NetworkDocument document, NetworkNode node, bool lit)
    {
        var spec = Catalog.Spec(node.Type);
        var category = spec?.Category ?? "Other";
        var tint = Theme.Category(category).Color;
        var frame = node.Frame;
        var selected = Selection.Contains(node.Id);
        var nodeInfo = info.GetValueOrDefault(node.Id);
        var error = nodeInfo?.Error ?? flagged.GetValueOrDefault(node.Id);
        var fill = C(Theme.BlockFill);

        // Shadow, card, category band with an accent stripe.
        var shadow = new Rect(frame.X, frame.Y + 2, frame.Width, frame.Height);
        Drawing.Add(layer, Drawing.RoundedRectangle(Drawing.Inset(shadow, -1.5, -1.5), 13), Color.FromArgb((byte)(selected ? 40 : 22), 0, 0, 0));
        Drawing.Add(layer, Drawing.RoundedRectangle(frame, 12), fill);
        Drawing.Add(layer, LeftRounded(new Rect(frame.X, frame.Y, 44, frame.Height), 12), Blend(fill, tint, 0.10));
        Drawing.Add(layer, Drawing.RoundedRectangle(new Rect(frame.X, frame.Y + 10, 4, frame.Height - 20), 2), tint);
        var stroke = error is not null ? C(Theme.Danger) : selected ? C(Theme.Accent) : lit ? A(Theme.Accent, 0.6) : A(tint, 0.45);
        Drawing.Add(layer, Drawing.RoundedRectangle(frame, 12), stroke: stroke, thickness: error is not null || selected ? 2 : 1);

        // Symbol.
        var icon = new FontIcon
        {
            Glyph = NetworkGlyphs.For(node.Type, category), FontSize = 16, Foreground = new SolidColorBrush(tint), IsHitTestVisible = false,
            FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"), Width = 22, Height = 22,
        };
        Canvas.SetLeft(icon, frame.X + 24 - 11);
        Canvas.SetTop(icon, frame.Y + frame.Height / 2 - 11 - 4);
        layer.Children.Add(icon);

        // Texts.
        var left = frame.X + 52;
        var width = frame.Width - 60;
        Drawing.TextAt(layer, Drawing.Fit(node.Name, 12, width, FontWeights.SemiBold), new Point(left, frame.Y + 6), 12, C(Theme.Text),
                       FontWeights.SemiBold);
        var summary = document.Summary(node);
        var detail = summary.Length == 0 ? document.Label(node.Type) : $"{document.Label(node.Type)} · {summary}";
        Drawing.TextAt(layer, Drawing.Fit(detail, 10.5, width), new Point(left, frame.Y + 24), 10.5, C(Theme.Muted));

        // Shape badge and parameter count.
        var badgeY = frame.Y + 43;
        if (error is not null)
        {
            Drawing.TextAt(layer, Drawing.Fit("⚠ " + error, 10, width, FontWeights.Medium), new Point(left, badgeY - 1), 10, C(Theme.Danger),
                           FontWeights.Medium);
        }
        else if (nodeInfo?.ShapeText is { } shape)
        {
            var text = Drawing.Fit("→ " + shape, 9.5, width * 0.62 - 10, FontWeights.SemiBold, mono: true);
            var size = Drawing.Measure(text, 9.5, FontWeights.SemiBold, mono: true);
            var pill = new Rect(left, badgeY, Math.Min(size.Width + 10, width * 0.62), 14);
            Drawing.Add(layer, Drawing.RoundedRectangle(pill, 4), A(tint, 0.13));
            Drawing.TextAt(layer, text, new Point(pill.X + 5, pill.Y + pill.Height / 2 - size.Height / 2), 9.5, tint, FontWeights.SemiBold, mono: true);
            if (nodeInfo.Params > 0)
            {
                var count = NetworkNodeInfo.ParamsText(nodeInfo.Params) + " p";
                var countSize = Drawing.Measure(count, 9.5, mono: true);
                Drawing.TextAt(layer, count, new Point(frame.Right - 10 - countSize.Width, pill.Y + pill.Height / 2 - countSize.Height / 2), 9.5,
                               C(Theme.Muted), mono: true);
            }
        }

        // Ports.
        var ports = Catalog.Ports(node.Type);
        if (ports.Inputs != 0) DrawPort(InputPoint(node), tint, document.Incoming(node.Id).Count > 0);
        if (ports.Outputs != 0) DrawPort(OutputPoint(node), tint, document.Outgoing(node.Id).Count > 0);
    }

    private void DrawPort(Point point, Color tint, bool filled)
    {
        Drawing.Add(layer, Drawing.Circle(point, 4.5), C(Theme.BlockFill), tint, 1.5);
        if (filled) Drawing.Add(layer, Drawing.Circle(point, 2.3), tint);
    }
}
