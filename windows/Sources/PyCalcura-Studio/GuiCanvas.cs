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
using Windows.UI.Text;

namespace PyCalcuraStudio;

/// The GUI builder window around the form editor (GuiCanvasDelegate on macOS).
public interface IGuiCanvasHost
{
    GuiLibrary Library { get; }
    GuiForm Form { get; }
    /// Live update during a gesture: redraw and refresh the inspector, no undo entry, no script update.
    void CanvasPreview(GuiForm form);
    /// A finished change: undo entry from `before` and a script update.
    void CanvasCommit(GuiForm form, GuiForm before, string action);
    void CanvasInsert(string type, Point point);
    void CanvasSelectionChanged();
    /// Double-click: connect and show the widget's main callback.
    void CanvasOpen(int uid);
    /// Size of the visible part of the canvas.
    Size CanvasViewport { get; }
}

/// Form editor of the GUI builder (the counterpart of GuiCanvasView): the window with its widgets, drawn like the
/// running tkinter/ttk window. Coordinates have the origin at the top left.
public sealed partial class GuiCanvas : UserControl
{
    public const string WidgetTypeProperty = "PyCalcuraStudio.GuiWidgetType";

    public IGuiCanvasHost? Host { get; set; }
    public HashSet<int> Selection { get; private set; } = [];
    /// Page shown for each Tabs widget.
    public Dictionary<int, int> Pages { get; } = [];
    public const double GridStep = 8;
    /// Top left corner of the window frame (title bar) on the canvas.
    public static readonly Point WindowOrigin = new(28, 28);
    public const double TitleBarHeight = 30;

    private abstract record Drag;
    private sealed record MoveDrag(Point Start, GuiForm Before, Dictionary<int, Rect> Origins, bool Moved) : Drag;
    private sealed record ResizeDrag(int Uid, int Handle, Point Start, GuiForm Before, Rect Frame) : Drag;
    private sealed record ResizeWindowDrag(Point Start, GuiForm Before, Size Size) : Drag;
    private sealed record BandDrag(Point Start, Point Current, HashSet<int> Base) : Drag;

    private Drag? drag;
    private bool rightPress;
    private readonly List<(Point From, Point To)> guides = [];
    /// Container highlighted as drop target: null for none, `(null)` for the window itself.
    private (int? Uid, bool Active) dropHighlight;

    private readonly Grid root = new();
    private readonly Canvas layer = new() { IsHitTestVisible = false };

    public GuiCanvas()
    {
        IsTabStop = true;
        UseSystemFocusVisuals = false;
        AllowDrop = true;
        root.Children.Add(layer);
        Content = root;
        Width = 900;
        Height = 700;
        AutomationProperties.SetName(this, "Window layout");
        PointerPressed += OnPointerPressed;
        PointerMoved += OnPointerMoved;
        PointerReleased += OnPointerReleased;
        DoubleTapped += OnDoubleTapped;
        KeyDown += OnKeyDown;
        DragOver += OnDragOver;
        DragLeave += (_, _) => SetDropHighlight((null, false));
        Drop += OnDrop;
        ActualThemeChanged += (_, _) => Redraw();
    }

    private GuiForm Form => Host?.Form ?? new GuiForm();
    private GuiLibrary Library => Host?.Library ?? GuiLibrary.Empty;

    // MARK: Geometry

    public static Point ContentOrigin => new(WindowOrigin.X, WindowOrigin.Y + TitleBarHeight);

    public Rect WindowContentRect => new(ContentOrigin.X, ContentOrigin.Y, Math.Max(0, Form.Width), Math.Max(0, Form.Height));

    public void UpdateSize()
    {
        var visible = Host?.CanvasViewport ?? new Size(0, 0);
        var content = WindowContentRect;
        var width = Math.Max(visible.Width, content.Right + 80);
        var height = Math.Max(visible.Height, content.Bottom + 80);
        if (Width != width) Width = width;
        if (Height != height) Height = height;
        Redraw();
    }

    /// Absolute origin of the content area of a container (null: the window).
    public Point Origin(int? container)
    {
        if (container is not { } uid || Form.Widget(uid) is not { } widget) return ContentOrigin;
        var frame = AbsoluteFrame(widget);
        var inset = Library.Spec(widget.Type)?.Inset ?? default;
        return new Point(frame.X + inset.Left, frame.Y + inset.Top);
    }

    public Rect ContentRect(int? container)
    {
        if (container is not { } uid || Form.Widget(uid) is not { } widget) return WindowContentRect;
        var frame = AbsoluteFrame(widget);
        var inset = Library.Spec(widget.Type)?.Inset ?? default;
        return new Rect(frame.X + inset.Left, frame.Y + inset.Top, Math.Max(1, frame.Width - inset.Left - inset.Right),
                        Math.Max(1, frame.Height - inset.Top - inset.Bottom));
    }

    public Rect AbsoluteFrame(GuiWidget widget)
    {
        var origin = Origin(widget.Parent);
        return new Rect(widget.X + origin.X, widget.Y + origin.Y, Math.Max(0, widget.Width), Math.Max(0, widget.Height));
    }

    /// Whether every Tabs ancestor shows the widget's page.
    public bool IsVisible(GuiWidget widget)
    {
        var current = widget;
        var depth = 0;
        while (current.Parent is { } parent && Form.Widget(parent) is { } container && depth++ < 256)
        {
            if (container.Type == "Tabs" && Pages.GetValueOrDefault(parent) != current.Page) return false;
            current = container;
        }
        return true;
    }

    /// Widgets with containers before their children, in stacking order.
    public List<GuiWidget> Ordered
    {
        get
        {
            var result = new List<GuiWidget>();
            var visited = new HashSet<int>();
            void Visit(int? parent)
            {
                foreach (var widget in Form.Widgets)
                {
                    if (widget.Parent != parent || !visited.Add(widget.Uid)) continue;
                    result.Add(widget);
                    Visit(widget.Uid);
                }
            }
            Visit(null);
            return result;
        }
    }

    private GuiWidget? WidgetAt(Point point)
    {
        var ordered = Ordered;
        for (var index = ordered.Count - 1; index >= 0; index--)
        {
            var widget = ordered[index];
            if (IsVisible(widget) && Drawing.Contains(Inflate(AbsoluteFrame(widget), 2), point)) return widget;
        }
        return null;
    }

    /// Deepest visible container whose content area contains `point`, skipping `excluded` widgets.
    public int? ContainerAt(Point point, HashSet<int>? excluded = null)
    {
        var ordered = Ordered;
        for (var index = ordered.Count - 1; index >= 0; index--)
        {
            var widget = ordered[index];
            if (Library.Spec(widget.Type)?.Container == true && excluded?.Contains(widget.Uid) != true && IsVisible(widget)
                && Drawing.Contains(ContentRect(widget.Uid), point)) return widget.Uid;
        }
        return null;
    }

    private static double Snap(double value, bool enabled = true) =>
        enabled ? Math.Round(value / GridStep, MidpointRounding.AwayFromZero) * GridStep : Math.Round(value, MidpointRounding.AwayFromZero);

    private static Rect Inflate(Rect rect, double amount) =>
        new(rect.X - amount, rect.Y - amount, rect.Width + 2 * amount, rect.Height + 2 * amount);

    /// 0 top left, 1 top, 2 top right, 3 right, 4 bottom right, 5 bottom, 6 bottom left, 7 left.
    private static List<Rect> HandleRects(Rect rect)
    {
        const double size = 7;
        double[] xs = [rect.Left, rect.X + rect.Width / 2, rect.Right];
        double[] ys = [rect.Top, rect.Y + rect.Height / 2, rect.Bottom];
        (double X, double Y)[] points = [(xs[0], ys[0]), (xs[1], ys[0]), (xs[2], ys[0]), (xs[2], ys[1]),
                                         (xs[2], ys[2]), (xs[1], ys[2]), (xs[0], ys[2]), (xs[0], ys[1])];
        return points.Select(point => new Rect(point.X - size / 2, point.Y - size / 2, size, size)).ToList();
    }

    private Rect WindowHandle
    {
        get
        {
            var rect = WindowContentRect;
            return new Rect(rect.Right - 6, rect.Bottom - 6, 12, 12);
        }
    }

    public List<Rect> TabRects(GuiWidget widget, Rect rect)
    {
        var names = GuiForm.Items(widget.Props.GetValueOrDefault("pages") ?? "");
        var widths = names.Select(name => Drawing.Measure(name, 11).Width + 20).ToList();
        var x = rect.X + rect.Width / 2 - widths.Sum() / 2;
        var result = new List<Rect>();
        foreach (var width in widths)
        {
            result.Add(new Rect(x, rect.Y + 4, width, 22));
            x += width;
        }
        return result;
    }

    // MARK: Selection

    public void Select(IEnumerable<int> uids)
    {
        var valid = uids.Where(uid => Form.Widget(uid) is not null).ToHashSet();
        if (valid.SetEquals(Selection)) return;
        Selection = valid;
        // Show the page that contains a selected widget.
        foreach (var uid in valid)
        {
            var current = Form.Widget(uid);
            var depth = 0;
            while (current is { Parent: { } parent } && Form.Widget(parent) is { } container && depth++ < 256)
            {
                if (container.Type == "Tabs") Pages[parent] = current.Page;
                current = container;
            }
        }
        Redraw();
        Host?.CanvasSelectionChanged();
    }

    /// Selected widgets without those inside another selected container, in form order.
    public List<int> TopSelection
    {
        get
        {
            var form = Form;
            return Selection.Where(uid =>
            {
                var parent = form.Widget(uid)?.Parent;
                var depth = 0;
                while (parent is { } current && depth++ < 256)
                {
                    if (Selection.Contains(current)) return false;
                    parent = form.Widget(current)?.Parent;
                }
                return true;
            }).OrderBy(uid => form.Index(uid) ?? 0).ToList();
        }
    }

    // MARK: Mouse

    private void OnPointerPressed(object sender, PointerRoutedEventArgs e)
    {
        Focus(FocusState.Pointer);
        var pointer = e.GetCurrentPoint(this);
        e.Handled = true;
        if (pointer.Properties.IsRightButtonPressed)
        {
            rightPress = true;
            drag = null;
            return;
        }
        rightPress = false;
        CapturePointer(e.Pointer);
        var modifiers = e.KeyModifiers;
        MouseDown(pointer.Position, modifiers.HasFlag(VirtualKeyModifiers.Shift) || modifiers.HasFlag(VirtualKeyModifiers.Control));
    }

    /// Left button down at a canvas point (also used by the smoke test).
    public void MouseDown(Point point, bool extend = false)
    {
        var form = Form;
        if (Selection.Count == 1 && form.Widget(Selection.First()) is { } selected && IsVisible(selected))
        {
            var handles = HandleRects(AbsoluteFrame(selected));
            var handle = handles.FindIndex(rect => Drawing.Contains(Inflate(rect, 3), point));
            if (handle >= 0)
            {
                drag = new ResizeDrag(selected.Uid, handle, point, form.Clone(), selected.Frame);
                return;
            }
        }
        if (Drawing.Contains(Inflate(WindowHandle, 4), point))
        {
            drag = new ResizeWindowDrag(point, form.Clone(), new Size(form.Width, form.Height));
            return;
        }
        if (WidgetAt(point) is not { } hit)
        {
            if (!extend) Select([]);
            drag = new BandDrag(point, point, extend ? [.. Selection] : []);
            return;
        }
        if (hit.Type == "Tabs")
        {
            var index = TabRects(hit, AbsoluteFrame(hit)).FindIndex(rect => Drawing.Contains(rect, point));
            if (index >= 0)
            {
                Pages[hit.Uid] = index;
                Redraw();
            }
        }
        if (extend)
        {
            var next = new HashSet<int>(Selection);
            if (!next.Remove(hit.Uid)) next.Add(hit.Uid);
            Select(next);
        }
        else if (!Selection.Contains(hit.Uid))
        {
            Select([hit.Uid]);
        }
        var origins = new Dictionary<int, Rect>();
        foreach (var uid in TopSelection)
        {
            if (form.Widget(uid) is { } widget) origins[uid] = AbsoluteFrame(widget);
        }
        drag = new MoveDrag(point, form.Clone(), origins, false);
    }

    private void OnPointerMoved(object sender, PointerRoutedEventArgs e)
    {
        var point = e.GetCurrentPoint(this).Position;
        if (drag is null)
        {
            UpdateCursor(point);
            return;
        }
        MouseDragged(point, !e.KeyModifiers.HasFlag(VirtualKeyModifiers.Menu));
    }

    /// Pointer moved with the button down (also used by the smoke test). Alt turns snapping off.
    public void MouseDragged(Point point, bool snapping = true)
    {
        switch (drag)
        {
            case MoveDrag move:
            {
                var dx = point.X - move.Start.X;
                var dy = point.Y - move.Start.Y;
                if (!move.Moved && Math.Sqrt(dx * dx + dy * dy) <= 3) return;
                guides.Clear();
                if (move.Origins.Count > 0)
                {
                    // Snap the corner of the moved group to the grid of its parent, then to aligned siblings.
                    var bounds = Drawing.Union(move.Origins.Values)!.Value;
                    var parentOrigin = Origin(move.Before.Widget(move.Origins.Keys.First())?.Parent);
                    dx = Snap(bounds.X + dx - parentOrigin.X, snapping) + parentOrigin.X - bounds.X;
                    dy = Snap(bounds.Y + dy - parentOrigin.Y, snapping) + parentOrigin.Y - bounds.Y;
                    if (snapping) (dx, dy) = Align(new Rect(bounds.X + dx, bounds.Y + dy, bounds.Width, bounds.Height), dx, dy, [.. move.Origins.Keys]);
                }
                var next = move.Before.Clone();
                foreach (var (uid, frame) in move.Origins)
                {
                    if (next.Index(uid) is not { } index) continue;
                    var parentOrigin = Origin(next.Widgets[index].Parent);
                    next.Widgets[index].X = frame.X + dx - parentOrigin.X;
                    next.Widgets[index].Y = frame.Y + dy - parentOrigin.Y;
                }
                var excluded = new HashSet<int>();
                foreach (var uid in move.Origins.Keys) excluded.UnionWith(move.Before.Subtree(uid));
                dropHighlight = (ContainerAt(point, excluded), true);
                drag = move with { Moved = true };
                Host?.CanvasPreview(next);
                break;
            }
            case ResizeDrag resize:
            {
                if (resize.Before.Index(resize.Uid) is not { } index) return;
                var frame = resize.Frame;
                double left = frame.X, top = frame.Y, width = frame.Width, height = frame.Height;
                var dx = point.X - resize.Start.X;
                var dy = point.Y - resize.Start.Y;
                if (resize.Handle is 0 or 6 or 7)
                {
                    left = Snap(frame.X + dx, snapping);
                    width = frame.Right - left;
                }
                if (resize.Handle is 2 or 3 or 4) width = Snap(frame.Right + dx, snapping) - frame.X;
                if (resize.Handle is 0 or 1 or 2)
                {
                    top = Snap(frame.Y + dy, snapping);
                    height = frame.Bottom - top;
                }
                if (resize.Handle is 4 or 5 or 6) height = Snap(frame.Bottom + dy, snapping) - frame.Y;
                var next = resize.Before.Clone();
                next.Widgets[index].Frame = new Rect(left, top, Math.Max(width, 4), Math.Max(height, 2));
                Host?.CanvasPreview(next);
                break;
            }
            case ResizeWindowDrag window:
            {
                var next = window.Before.Clone();
                next.Width = Math.Max(80, Snap(window.Size.Width + point.X - window.Start.X, snapping));
                next.Height = Math.Max(60, Snap(window.Size.Height + point.Y - window.Start.Y, snapping));
                Host?.CanvasPreview(next);
                UpdateSize();
                break;
            }
            case BandDrag band:
            {
                drag = band with { Current = point };
                var rect = Between(band.Start, point);
                var hits = Ordered.Where(widget => IsVisible(widget) && Drawing.Intersects(AbsoluteFrame(widget), rect)).Select(widget => widget.Uid);
                Select(band.Base.Union(hits));
                Redraw();
                break;
            }
        }
    }

    private void OnPointerReleased(object sender, PointerRoutedEventArgs e)
    {
        var point = e.GetCurrentPoint(this).Position;
        ReleasePointerCapture(e.Pointer);
        e.Handled = true;
        if (rightPress)
        {
            rightPress = false;
            ContextMenu(point).ShowAt(this, point);
            return;
        }
        MouseUp(point);
    }

    /// Left button up (also used by the smoke test).
    public void MouseUp(Point point)
    {
        var finished = drag;
        drag = null;
        guides.Clear();
        dropHighlight = (null, false);
        switch (finished)
        {
            case MoveDrag { Moved: true } move:
            {
                var next = Form.Clone();
                var excluded = new HashSet<int>();
                foreach (var uid in move.Origins.Keys) excluded.UnionWith(move.Before.Subtree(uid));
                var target = ContainerAt(point, excluded);
                var targetOrigin = Origin(target);
                var page = target is { } container ? Pages.GetValueOrDefault(container) : 0;
                foreach (var uid in move.Origins.Keys)
                {
                    if (next.Index(uid) is not { } index) continue;
                    var widget = next.Widgets[index];
                    var absolute = AbsoluteFrame(widget);
                    if (widget.Parent == target && (target is null || widget.Page == page)) continue;
                    widget.Parent = target;
                    widget.Page = page;
                    widget.X = absolute.X - targetOrigin.X;
                    widget.Y = absolute.Y - targetOrigin.Y;
                }
                Host?.CanvasCommit(next, move.Before, move.Origins.Count == 1 ? "Move Widget" : "Move Widgets");
                break;
            }
            case ResizeDrag resize:
                if (!Form.Same(resize.Before)) Host?.CanvasCommit(Form, resize.Before, "Resize Widget");
                break;
            case ResizeWindowDrag window:
                if (!Form.Same(window.Before)) Host?.CanvasCommit(Form, window.Before, "Resize Window");
                break;
        }
        Redraw();
    }

    private void OnDoubleTapped(object sender, DoubleTappedRoutedEventArgs e)
    {
        e.Handled = true;
        DoubleClick(e.GetPosition(this));
    }

    /// Double click: connects and shows the main callback of the widget (also used by the smoke test).
    public void DoubleClick(Point point)
    {
        drag = null;
        if (WidgetAt(point) is { } hit) Host?.CanvasOpen(hit.Uid);
    }

    /// Snaps a moved rectangle to edges and centres of its siblings; adds guide lines.
    private (double, double) Align(Rect moving, double dx, double dy, HashSet<int> uids)
    {
        var parent = uids.Count > 0 ? Form.Widget(uids.First())?.Parent : null;
        var others = Form.Widgets.Where(widget => widget.Parent == parent && !uids.Contains(widget.Uid) && IsVisible(widget))
            .Select(AbsoluteFrame).Append(ContentRect(parent)).ToList();
        const double tolerance = 4;
        (double Delta, double Value)? bestX = null, bestY = null;
        static double Mid(double a, double b) => (a + b) / 2;
        foreach (var other in others)
        {
            foreach (var (mine, theirs) in new[] { (moving.Left, other.Left), (moving.Right, other.Right),
                         (Mid(moving.Left, moving.Right), Mid(other.Left, other.Right)), (moving.Left, other.Right), (moving.Right, other.Left) })
            {
                var delta = theirs - mine;
                if (Math.Abs(delta) <= tolerance && Math.Abs(delta) < Math.Abs(bestX?.Delta ?? double.PositiveInfinity)) bestX = (delta, theirs);
            }
            foreach (var (mine, theirs) in new[] { (moving.Top, other.Top), (moving.Bottom, other.Bottom),
                         (Mid(moving.Top, moving.Bottom), Mid(other.Top, other.Bottom)), (moving.Top, other.Bottom), (moving.Bottom, other.Top) })
            {
                var delta = theirs - mine;
                if (Math.Abs(delta) <= tolerance && Math.Abs(delta) < Math.Abs(bestY?.Delta ?? double.PositiveInfinity)) bestY = (delta, theirs);
            }
        }
        var region = ContentRect(parent);
        if (bestX is { } x) guides.Add((new Point(x.Value, region.Top), new Point(x.Value, region.Bottom)));
        if (bestY is { } y) guides.Add((new Point(region.Left, y.Value), new Point(region.Right, y.Value)));
        return (dx + (bestX?.Delta ?? 0), dy + (bestY?.Delta ?? 0));
    }

    private static Rect Between(Point a, Point b) =>
        new(Math.Min(a.X, b.X), Math.Min(a.Y, b.Y), Math.Abs(a.X - b.X), Math.Abs(a.Y - b.Y));

    /// Resize cursors over the handles and the window grip.
    private void UpdateCursor(Point point)
    {
        InputSystemCursorShape? shape = null;
        if (Drawing.Contains(Inflate(WindowHandle, 4), point)) shape = InputSystemCursorShape.SizeNorthwestSoutheast;
        if (Selection.Count == 1 && Form.Widget(Selection.First()) is { } widget && IsVisible(widget))
        {
            var index = HandleRects(AbsoluteFrame(widget)).FindIndex(rect => Drawing.Contains(Inflate(rect, 3), point));
            if (index >= 0)
            {
                shape = index switch
                {
                    1 or 5 => InputSystemCursorShape.SizeNorthSouth,
                    3 or 7 => InputSystemCursorShape.SizeWestEast,
                    0 or 4 => InputSystemCursorShape.SizeNorthwestSoutheast,
                    _ => InputSystemCursorShape.SizeNortheastSouthwest,
                };
            }
        }
        ProtectedCursor = shape is { } value ? InputSystemCursor.Create(value) : null;
    }

    // MARK: Keyboard and edit commands

    private void OnKeyDown(object sender, KeyRoutedEventArgs e)
    {
        var shift = InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Shift).HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down);
        var step = shift ? GridStep : 1;
        switch (e.Key)
        {
            case VirtualKey.Delete or VirtualKey.Back: Delete(); break;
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

    private void Nudge(double dx, double dy)
    {
        if (Selection.Count == 0) return;
        var before = Form.Clone();
        var next = Form.Clone();
        foreach (var uid in TopSelection)
        {
            if (next.Index(uid) is not { } index) continue;
            next.Widgets[index].X += dx;
            next.Widgets[index].Y += dy;
        }
        Host?.CanvasCommit(next, before, "Move Widget");
    }

    public void Delete()
    {
        if (Selection.Count == 0) return;
        var before = Form.Clone();
        var next = Form.Clone();
        var removed = new HashSet<int>();
        foreach (var uid in Selection) removed.UnionWith(before.Subtree(uid));
        next.Widgets.RemoveAll(widget => removed.Contains(widget.Uid));
        Selection = [];
        Host?.CanvasCommit(next, before, removed.Count == 1 ? "Delete Widget" : "Delete Widgets");
        Host?.CanvasSelectionChanged();
    }

    public void SelectAll() => Select(Form.Widgets.Where(IsVisible).Select(widget => widget.Uid));

    /// Copies the selected widgets (with their contents); false when nothing is selected.
    public bool Copy()
    {
        if (Selection.Count == 0) return false;
        var form = Form;
        var included = new HashSet<int>();
        foreach (var uid in TopSelection) included.UnionWith(form.Subtree(uid));
        var fragment = new JsonArray();
        foreach (var widget in form.Widgets.Where(widget => included.Contains(widget.Uid)))
        {
            var props = new JsonObject();
            foreach (var (key, value) in widget.Props) props[key] = value;
            var entry = new JsonObject
            {
                ["uid"] = widget.Uid, ["name"] = widget.Name, ["type"] = widget.Type, ["anchors"] = widget.Anchors,
                ["x"] = widget.X, ["y"] = widget.Y, ["width"] = widget.Width, ["height"] = widget.Height, ["props"] = props,
                ["page"] = widget.Page,
            };
            if (widget.Parent is { } parent) entry["parent"] = parent;
            fragment.Add(entry);
        }
        GuiClipboard.Set(fragment.ToJsonString(Json.Compact));
        return true;
    }

    public void Cut()
    {
        if (Copy()) Delete();
    }

    public async Task Paste()
    {
        if (GuiClipboard.Parse(await GuiClipboard.Get()) is { } entries) InsertFragment(entries, 16, "Paste");
        else WindowSupport.Beep();
    }

    public async Task Duplicate()
    {
        if (!Copy()) return;
        await Paste();
    }

    /// Inserts copied widgets with new names and ids; callbacks are not copied.
    private void InsertFragment(JsonArray entries, double offset, string action)
    {
        var before = Form.Clone();
        var next = Form.Clone();
        var mapping = new Dictionary<int, int>();
        var objects = entries.OfType<JsonObject>().ToList();
        foreach (var entry in objects)
        {
            if (entry.Int("uid") is { } uid) mapping[uid] = next.MakeUid();
        }
        var inserted = new HashSet<int>();
        foreach (var entry in objects)
        {
            if (entry.Int("uid") is not { } oldUid || !mapping.TryGetValue(oldUid, out var uid) || entry.Str("type") is not { } type
                || Library.Spec(type) is not { } spec) continue;
            var original = entry.Str("name") ?? spec.Prefix;
            var name = next.UsedNames.Contains(original) ? next.UniqueName(spec.Prefix) : original;
            var oldParent = entry.Int("parent");
            int? mappedParent = oldParent is { } p && mapping.TryGetValue(p, out var mappedUid) ? mappedUid : null;
            var parent = mappedParent ?? (oldParent is { } q ? before.Widget(q)?.Uid : null);
            var shift = mappedParent is null ? offset : 0;
            double Number(string key) => entry.Double(key) ?? 0;
            var props = new Dictionary<string, string>();
            if (entry.Obj("props") is { } values)
            {
                foreach (var (key, value) in values)
                {
                    if (Json.AsString(value) is { } text) props[key] = text;
                }
            }
            next.Widgets.Add(new GuiWidget(uid, name, type,
                                           new Rect(Number("x") + shift, Number("y") + shift, Math.Max(0, Number("width")), Math.Max(0, Number("height"))),
                                           entry.Str("anchors") ?? "LT", props, [], parent, entry.Int("page") ?? 0));
            if (mappedParent is null) inserted.Add(uid);
        }
        if (inserted.Count == 0) return;
        Host?.CanvasCommit(next, before, action);
        Select(inserted);
    }

    public void BringToFront() => Reorder(true);
    public void SendToBack() => Reorder(false);

    private void Reorder(bool toFront)
    {
        if (Selection.Count == 0) return;
        var before = Form.Clone();
        var next = Form.Clone();
        var moving = next.Widgets.Where(widget => Selection.Contains(widget.Uid)).ToList();
        next.Widgets.RemoveAll(widget => Selection.Contains(widget.Uid));
        next.Widgets = toFront ? [.. next.Widgets, .. moving] : [.. moving, .. next.Widgets];
        Host?.CanvasCommit(next, before, toFront ? "Bring to Front" : "Send to Back");
    }

    /// Context menu at a canvas point (titles as on macOS).
    public MenuFlyout ContextMenu(Point point)
    {
        if (WidgetAt(point) is { } hit && !Selection.Contains(hit.Uid)) Select([hit.Uid]);
        var menu = new MenuFlyout();
        var selected = Selection.Count > 0;
        if (Selection.Count == 1 && Form.Widget(Selection.First()) is { } widget && Library.Spec(widget.Type)?.Events.FirstOrDefault() is { } first)
        {
            var uid = widget.Uid;
            Add(menu, $"Edit Callback ({first.Label})", () => Host?.CanvasOpen(uid), "");
            menu.Items.Add(new MenuFlyoutSeparator());
        }
        Add(menu, "Cut", Cut, "", "Ctrl+X", selected);
        Add(menu, "Copy", () => Copy(), "", "Ctrl+C", selected);
        Add(menu, "Paste", () => _ = Paste(), "", "Ctrl+V", GuiClipboard.HasContent);
        Add(menu, "Duplicate", () => _ = Duplicate(), null, "Ctrl+D", selected);
        Add(menu, "Delete", Delete, "", "Del", selected);
        menu.Items.Add(new MenuFlyoutSeparator());
        Add(menu, "Bring to Front", BringToFront, null, null, selected);
        Add(menu, "Send to Back", SendToBack, null, null, selected);
        return menu;
    }

    private static void Add(MenuFlyout menu, string title, Action action, string? glyph = null, string? shortcut = null, bool enabled = true)
    {
        var item = new MenuFlyoutItem { Text = title, IsEnabled = enabled, Tag = action };
        if (glyph is not null) item.Icon = new FontIcon { Glyph = glyph };
        if (shortcut is not null) item.KeyboardAcceleratorTextOverride = shortcut;
        item.Click += (_, _) => action();
        menu.Items.Add(item);
    }

    // MARK: Drag and drop from the palette

    private void SetDropHighlight((int?, bool) value)
    {
        if (dropHighlight == value) return;
        dropHighlight = value;
        Redraw();
    }

    private void OnDragOver(object sender, DragEventArgs e)
    {
        if (!e.DataView.Properties.ContainsKey(WidgetTypeProperty))
        {
            e.AcceptedOperation = DataPackageOperation.None;
            return;
        }
        e.AcceptedOperation = DataPackageOperation.Copy;
        SetDropHighlight((ContainerAt(e.GetPosition(this)), true));
    }

    private void OnDrop(object sender, DragEventArgs e)
    {
        SetDropHighlight((null, false));
        if (!e.DataView.Properties.TryGetValue(WidgetTypeProperty, out var value) || value is not string type) return;
        Host?.CanvasInsert(type, e.GetPosition(this));
        Focus(FocusState.Programmatic);
    }

    /// Parent, page and frame of a new widget dropped at `point`, relative to the container under the point.
    public (int? Parent, int Page, Rect Frame) Placement(string type, Point point)
    {
        var size = Library.Spec(type)?.Size ?? new Size(80, 24);
        var parent = ContainerAt(point);
        var origin = Origin(parent);
        var frame = new Rect(Snap(point.X - origin.X - size.Width / 2), Snap(point.Y - origin.Y - size.Height / 2), size.Width, size.Height);
        return (parent, parent is { } uid ? Pages.GetValueOrDefault(uid) : 0, frame);
    }

    // MARK: Drawing

    public void Redraw()
    {
        root.Background = Theme.ModelBackground.Brush;
        layer.Children.Clear();
        DrawWindow();
        var content = WindowContentRect;
        foreach (var widget in Ordered)
        {
            if (!IsVisible(widget)) continue;
            // Each widget is clipped to the window and to the content areas of its containers.
            var clip = content;
            var parent = widget.Parent;
            var depth = 0;
            while (parent is { } uid && depth++ < 256)
            {
                clip = Intersection(clip, ContentRect(uid));
                parent = Form.Widget(uid)?.Parent;
            }
            if (clip.Width <= 0 || clip.Height <= 0) continue;
            var target = new Canvas { IsHitTestVisible = false, Clip = new RectangleGeometry { Rect = clip } };
            layer.Children.Add(target);
            GuiWidgetRenderer.Draw(target, widget, AbsoluteFrame(widget), this);
        }
        var accent = Theme.Accent.Color;
        if (dropHighlight.Active)
        {
            var rect = Drawing.Inset(ContentRect(dropHighlight.Uid), 1, 1);
            Drawing.Add(layer, new RectangleGeometry { Rect = rect }, stroke: Theme.WithAlpha(accent, 0.8), thickness: 2, dash: Drawing.Dash(2.5, 1.5));
        }
        DrawSelection();
        foreach (var (from, to) in guides)
        {
            Drawing.Add(layer, Drawing.Lines([from, to]), stroke: accent, thickness: 1, dash: Drawing.Dash(4, 3));
        }
        if (drag is BandDrag band)
        {
            var rect = Between(band.Start, band.Current);
            Drawing.Add(layer, new RectangleGeometry { Rect = rect }, fill: Theme.AccentSoft.Color, stroke: accent);
        }
    }

    private static Rect Intersection(Rect a, Rect b)
    {
        var left = Math.Max(a.Left, b.Left);
        var top = Math.Max(a.Top, b.Top);
        var right = Math.Min(a.Right, b.Right);
        var bottom = Math.Min(a.Bottom, b.Bottom);
        return new Rect(left, top, Math.Max(0, right - left), Math.Max(0, bottom - top));
    }

    /// The window frame as Windows draws it: title bar with icon, title and caption buttons.
    private void DrawWindow()
    {
        var content = WindowContentRect;
        var frame = new Rect(WindowOrigin.X, WindowOrigin.Y, content.Width, content.Height + TitleBarHeight);
        // Soft shadow.
        for (var step = 3; step >= 1; step--)
        {
            var spread = step * 3;
            Drawing.Add(layer, Drawing.RoundedRectangle(new Rect(frame.X - spread, frame.Y - spread + 4, frame.Width + 2 * spread, frame.Height + 2 * spread),
                                                        8 + spread), fill: Color.FromArgb((byte)(Theme.Dark ? 30 : 14), 0, 0, 0));
        }
        Drawing.Add(layer, Drawing.RoundedRectangle(frame, 8), fill: GuiWidgetRenderer.WindowBack.Color);
        var bar = new Rect(frame.X, frame.Y, frame.Width, TitleBarHeight);
        var barFill = Theme.Dark ? Color.FromArgb(255, 0x2B, 0x2B, 0x2B) : Color.FromArgb(255, 0xFF, 0xFF, 0xFF);
        Drawing.Add(layer, TopRounded(bar, 8), fill: barFill);
        Drawing.Add(layer, Drawing.Lines([new Point(bar.Left, bar.Bottom - 0.5), new Point(bar.Right, bar.Bottom - 0.5)]),
                    stroke: GuiWidgetRenderer.SeparatorColor);
        // Python feather icon stand-in and the title.
        Drawing.Add(layer, Drawing.RoundedRectangle(new Rect(bar.X + 10, bar.Y + 8, 14, 14), 3), fill: Theme.Rgb(0x3776AB));
        Drawing.Add(layer, Drawing.RoundedRectangle(new Rect(bar.X + 15, bar.Y + 13, 9, 9), 2), fill: Theme.Rgb(0xFFD43B));
        var buttons = 3 * 46.0;
        var title = Drawing.Fit(Form.Title, 12, Math.Max(0, bar.Width - 40 - buttons));
        var size = Drawing.Measure(title, 12);
        Drawing.TextAt(layer, title, new Point(bar.X + 32, bar.Y + (TitleBarHeight - size.Height) / 2), 12, Theme.Text.Color);
        // Caption buttons: minimize, maximize, close.
        var glyphColor = Theme.Text.Color;
        var x = bar.Right - buttons;
        if (x > bar.X + 32)
        {
            var center = bar.Y + TitleBarHeight / 2;
            Drawing.Add(layer, Drawing.Lines([new Point(x + 18, center), new Point(x + 28, center)]), stroke: glyphColor);
            x += 46;
            Drawing.Add(layer, new RectangleGeometry { Rect = new Rect(x + 18, center - 5, 10, 10) }, stroke: glyphColor);
            x += 46;
            Drawing.Add(layer, Drawing.Lines([new Point(x + 18, center - 5), new Point(x + 28, center + 5)]), stroke: glyphColor);
            Drawing.Add(layer, Drawing.Lines([new Point(x + 28, center - 5), new Point(x + 18, center + 5)]), stroke: glyphColor);
        }
        Drawing.Add(layer, Drawing.RoundedRectangle(frame, 8), stroke: GuiWidgetRenderer.SeparatorColor);
        // Resize grip and size label.
        var grip = WindowHandle;
        Drawing.Add(layer, Drawing.Ellipse(Drawing.Inset(grip, 2, 2)), fill: Theme.Accent.Color);
        var label = $"{(int)Form.Width} × {(int)Form.Height}";
        var labelSize = Drawing.Measure(label, 10, FontWeights.Medium);
        Drawing.TextAt(layer, label, new Point(content.Right - labelSize.Width, content.Bottom + 8), 10, Theme.Muted.Color, FontWeights.Medium);
    }

    private static Geometry TopRounded(Rect rect, double radius)
    {
        var geometry = new PathGeometry();
        var figure = new PathFigure { StartPoint = new Point(rect.Left, rect.Bottom), IsClosed = true, IsFilled = true };
        figure.Segments.Add(new LineSegment { Point = new Point(rect.Left, rect.Top + radius) });
        figure.Segments.Add(new QuadraticBezierSegment { Point1 = new Point(rect.Left, rect.Top), Point2 = new Point(rect.Left + radius, rect.Top) });
        figure.Segments.Add(new LineSegment { Point = new Point(rect.Right - radius, rect.Top) });
        figure.Segments.Add(new QuadraticBezierSegment { Point1 = new Point(rect.Right, rect.Top), Point2 = new Point(rect.Right, rect.Top + radius) });
        figure.Segments.Add(new LineSegment { Point = new Point(rect.Right, rect.Bottom) });
        geometry.Figures.Add(figure);
        return geometry;
    }

    private void DrawSelection()
    {
        var accent = Theme.Accent.Color;
        foreach (var uid in Selection)
        {
            if (Form.Widget(uid) is not { } widget || !IsVisible(widget)) continue;
            var rect = AbsoluteFrame(widget);
            Drawing.Add(layer, new RectangleGeometry { Rect = Inflate(rect, 1.5) }, stroke: accent, thickness: 1.5);
            var name = $" {widget.Name} ";
            var size = Drawing.Measure(name, 9.5, FontWeights.SemiBold, mono: true);
            var tag = new Rect(rect.X - 1.5, rect.Y - 3 - size.Height, size.Width, size.Height);
            Drawing.Add(layer, new RectangleGeometry { Rect = tag }, fill: accent);
            Drawing.TextAt(layer, name, new Point(tag.X, tag.Y), 9.5, Theme.Dark ? Color.FromArgb(255, 0x10, 0x14, 0x18) : Colors.White,
                           FontWeights.SemiBold, mono: true);
            if (Selection.Count != 1) continue;
            foreach (var handle in HandleRects(rect))
            {
                Drawing.Add(layer, new RectangleGeometry { Rect = handle }, fill: Colors.White, stroke: accent);
            }
        }
    }

    private static class Colors
    {
        public static Color White => Color.FromArgb(255, 255, 255, 255);
    }
}

/// Draws widgets roughly as the running ttk window shows them (Windows "vista" theme).
public static class GuiWidgetRenderer
{
    public static readonly Theme.Pair WindowBack = new(0xF0F0F0, 0x202020);
    private static readonly Theme.Pair Field = new(0xFFFFFF, 0x1B1E22);
    private static readonly Theme.Pair Control = new(0xFDFDFD, 0x33383E);
    private static readonly Theme.Pair Separator = new(0x000000, 0xFFFFFF, 46, 46);
    private static readonly Theme.Pair Header = new(0xF3F4F6, 0x2A2F35);
    public static Color SeparatorColor => Separator.Color;
    private static Color White => Color.FromArgb(255, 255, 255, 255);

    private enum Align { Left, Center, Right }

    private static void Text(Canvas canvas, string text, Rect rect, Align align = Align.Left, Color? color = null, double size = 12,
                             FontWeight? weight = null)
    {
        if (text.Length == 0 || rect.Width <= 0) return;
        var shown = Drawing.Fit(text.Replace('\n', ' '), size, rect.Width, weight);
        var measured = Drawing.Measure(shown, size, weight);
        var x = align switch
        {
            Align.Center => rect.X + (rect.Width - measured.Width) / 2,
            Align.Right => rect.Right - measured.Width,
            _ => rect.X,
        };
        Drawing.TextAt(canvas, shown, new Point(x, rect.Y + (rect.Height - measured.Height) / 2), size, color ?? Theme.Text.Color, weight);
    }

    private static void FieldBox(Canvas canvas, Rect rect) =>
        Drawing.Add(canvas, Drawing.RoundedRectangle(Drawing.Inset(rect, 0.5, 0.5), 3), fill: Field.Color, stroke: Separator.Color);

    private static void Bezel(Canvas canvas, Rect rect, double radius = 4) =>
        Drawing.Add(canvas, Drawing.RoundedRectangle(Drawing.Inset(rect, 0.5, 0.5), radius), fill: Control.Color, stroke: Separator.Color);

    private static Color Named(string name)
    {
        var key = name.Trim().ToLowerInvariant();
        if (key.Length == 7 && key[0] == '#' && uint.TryParse(key[1..], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var value))
        {
            return Theme.Rgb(value);
        }
        return key switch
        {
            "white" => White, "black" => Theme.Rgb(0x000000), "red" => Theme.Rgb(0xE53935), "green" => Theme.Rgb(0x43A047),
            "blue" => Theme.Rgb(0x1E88E5), "yellow" => Theme.Rgb(0xFDD835), "gray" or "grey" => Theme.Rgb(0x9E9E9E),
            "orange" => Theme.Rgb(0xFB8C00), "purple" => Theme.Rgb(0x8E24AA), _ => Field.Color,
        };
    }

    private static Rect Rect(double x, double y, double width, double height) => new(x, y, Math.Max(0, width), Math.Max(0, height));

    public static void Draw(Canvas canvas, GuiWidget widget, Rect rect, GuiCanvas owner)
    {
        var props = widget.Props;
        string Prop(string key) => props.GetValueOrDefault(key) ?? "";
        bool Flag(string key) => Prop(key) == "true";
        double Number(string key) => double.TryParse(Prop(key), NumberStyles.Float, CultureInfo.InvariantCulture, out var value) ? value : 0;
        var accent = Theme.Accent.Color;
        var midY = rect.Y + rect.Height / 2;
        var midX = rect.X + rect.Width / 2;
        switch (widget.Type)
        {
            case "Label":
                Text(canvas, Prop("text"), rect, Prop("align") switch { "center" => Align.Center, "right" => Align.Right, _ => Align.Left });
                break;
            case "Button":
                Bezel(canvas, rect);
                Text(canvas, Prop("text"), Drawing.Inset(rect, 6, 0), Align.Center);
                break;
            case "Checkbox" or "Radio":
            {
                var box = new Rect(rect.X + 2, midY - 7, 14, 14);
                var radio = widget.Type == "Radio";
                var on = Flag(radio ? "selected" : "checked");
                var shape = radio ? (Geometry)Drawing.Ellipse(box) : Drawing.RoundedRectangle(box, 3);
                Drawing.Add(canvas, shape, fill: on ? accent : Field.Color, stroke: on ? accent : Separator.Color);
                if (on)
                {
                    if (radio) Drawing.Add(canvas, Drawing.Ellipse(Drawing.Inset(box, 4.5, 4.5)), fill: White);
                    else Drawing.Add(canvas, Drawing.Lines([new Point(box.X + 3.5, box.Y + 7), new Point(box.X + 6, box.Y + 10), new Point(box.X + 10.5, box.Y + 4)]),
                                     stroke: White, thickness: 1.8);
                }
                Text(canvas, Prop("text"), Rect(box.Right + 6, rect.Y, rect.Right - box.Right - 6, rect.Height));
                break;
            }
            case "Slider":
            {
                double low = Number("minimum"), high = Number("maximum");
                var fraction = high == low ? 0 : Math.Clamp((Number("value") - low) / (high - low), 0, 1);
                if (Prop("orientation") == "vertical")
                {
                    Drawing.Add(canvas, Drawing.RoundedRectangle(Rect(midX - 2, rect.Y + 8, 4, rect.Height - 16), 2), fill: Separator.Color);
                    Knob(canvas, new Point(midX, rect.Y + 8 + (rect.Height - 16) * fraction));
                }
                else
                {
                    Drawing.Add(canvas, Drawing.RoundedRectangle(Rect(rect.X + 8, midY - 2, rect.Width - 16, 4), 2), fill: Separator.Color);
                    Drawing.Add(canvas, Drawing.RoundedRectangle(Rect(rect.X + 8, midY - 2, (rect.Width - 16) * fraction, 4), 2), fill: accent);
                    Knob(canvas, new Point(rect.X + 8 + (rect.Width - 16) * fraction, midY));
                }
                break;
            }
            case "Entry":
                FieldBox(canvas, rect);
                Text(canvas, Prop("value"), Drawing.Inset(rect, 6, 0));
                break;
            case "Spinbox":
                FieldBox(canvas, rect);
                Text(canvas, Prop("value"), Rect(rect.X + 6, rect.Y, rect.Width - 12 - 16, rect.Height));
                Text(canvas, "", Rect(rect.Right - 18, rect.Y + 1, 14, rect.Height / 2), Align.Center, Theme.Muted.Color, 7);
                Text(canvas, "", Rect(rect.Right - 18, midY - 1, 14, rect.Height / 2), Align.Center, Theme.Muted.Color, 7);
                SetSymbolFont(canvas, 2);
                break;
            case "Dropdown":
                if (Flag("editable")) FieldBox(canvas, rect);
                else Bezel(canvas, rect);
                Text(canvas, Prop("value"), Rect(rect.X + 8, rect.Y, rect.Width - 16 - 18, rect.Height));
                Text(canvas, "", Rect(rect.Right - 22, rect.Y, 14, rect.Height), Align.Center, Theme.Muted.Color, 9);
                SetSymbolFont(canvas, 1);
                break;
            case "TextArea":
            {
                FieldBox(canvas, rect);
                var inner = Drawing.Inset(rect, 5, 4);
                var block = new TextBlock
                {
                    Text = Prop("text"), FontSize = 12, Foreground = new SolidColorBrush(Theme.Text.Color), Width = inner.Width,
                    Height = inner.Height, TextWrapping = Flag("wrap") ? TextWrapping.Wrap : TextWrapping.NoWrap, IsHitTestVisible = false,
                    Clip = new RectangleGeometry { Rect = new Rect(0, 0, inner.Width, inner.Height) },
                };
                Canvas.SetLeft(block, inner.X);
                Canvas.SetTop(block, inner.Y);
                canvas.Children.Add(block);
                break;
            }
            case "ListBox":
            {
                FieldBox(canvas, rect);
                var items = GuiForm.Items(Prop("items"));
                for (var index = 0; index < items.Count; index++)
                {
                    var row = Rect(rect.X + 1, rect.Y + 2 + index * 18, rect.Width - 2, 18);
                    if (row.Bottom > rect.Bottom) break;
                    if (index == 0) Drawing.Add(canvas, new RectangleGeometry { Rect = row }, fill: Theme.AccentSoft.Color);
                    Text(canvas, items[index], Drawing.Inset(row, 5, 0));
                }
                break;
            }
            case "Table":
            {
                FieldBox(canvas, rect);
                var columns = GuiForm.Items(Prop("columns"));
                var header = Rect(rect.X + 1, rect.Y + 1, rect.Width - 2, 22);
                Drawing.Add(canvas, new RectangleGeometry { Rect = header }, fill: Header.Color);
                var width = header.Width / Math.Max(columns.Count, 1);
                for (var index = 0; index < columns.Count; index++)
                {
                    var cell = Rect(header.X + index * width, header.Y, width, header.Height);
                    Text(canvas, columns[index], Drawing.Inset(cell, 6, 0), size: 11, weight: FontWeights.SemiBold);
                    if (index > 0) Drawing.Add(canvas, Drawing.Lines([new Point(cell.X, rect.Y + 1), new Point(cell.X, rect.Bottom - 1)]), stroke: Separator.Color);
                }
                Drawing.Add(canvas, Drawing.Lines([new Point(header.X, header.Bottom), new Point(header.Right, header.Bottom)]), stroke: Separator.Color);
                break;
            }
            case "ProgressBar":
            {
                var track = Rect(rect.X, midY - 3, rect.Width, 6);
                Drawing.Add(canvas, Drawing.RoundedRectangle(track, 3), fill: Separator.Color);
                var maximum = Math.Max(Number("maximum"), 1e-9);
                var fraction = Prop("mode") == "indeterminate" ? 0.3 : Math.Clamp(Number("value") / maximum, 0, 1);
                Drawing.Add(canvas, Drawing.RoundedRectangle(Rect(track.X, track.Y, track.Width * fraction, 6), 3), fill: accent);
                break;
            }
            case "Separator":
                Drawing.Add(canvas, new RectangleGeometry
                {
                    Rect = Prop("orientation") == "vertical" ? Rect(midX - 0.5, rect.Y, 1, rect.Height) : Rect(rect.X, midY - 0.5, rect.Width, 1),
                }, fill: Separator.Color);
                break;
            case "Group":
            {
                var title = Prop("text");
                var box = Rect(rect.X, rect.Y + 8, rect.Width, rect.Height - 8);
                Drawing.Add(canvas, Drawing.RoundedRectangle(Drawing.Inset(box, 0.5, 0.5), 4), fill: Theme.WithAlpha(Theme.Muted.Color, 0.06),
                            stroke: Separator.Color);
                if (title.Length > 0)
                {
                    var shown = $" {title} ";
                    var size = Drawing.Measure(shown, 11);
                    Drawing.Add(canvas, new RectangleGeometry { Rect = Rect(rect.X + 8, rect.Y + 1, size.Width, size.Height) }, fill: WindowBack.Color);
                    Drawing.TextAt(canvas, shown, new Point(rect.X + 8, rect.Y + 1), 11, Theme.Muted.Color);
                }
                break;
            }
            case "Tabs":
            {
                var content = Rect(rect.X, rect.Y + 14, rect.Width, rect.Height - 14);
                Drawing.Add(canvas, Drawing.RoundedRectangle(Drawing.Inset(content, 0.5, 0.5), 4), fill: Theme.WithAlpha(Theme.Muted.Color, 0.06),
                            stroke: Separator.Color);
                var names = GuiForm.Items(Prop("pages"));
                var current = owner.Pages.GetValueOrDefault(widget.Uid);
                var tabs = owner.TabRects(widget, rect);
                for (var index = 0; index < tabs.Count; index++)
                {
                    var selected = index == current;
                    Drawing.Add(canvas, Drawing.RoundedRectangle(tabs[index], 4), fill: selected ? accent : Control.Color, stroke: Separator.Color);
                    Text(canvas, names[index], tabs[index], Align.Center, selected ? (Theme.Dark ? Theme.Rgb(0x101418) : White) : Theme.Text.Color, 11);
                }
                break;
            }
            case "Canvas":
                Drawing.Add(canvas, new RectangleGeometry { Rect = rect }, fill: Named(props.GetValueOrDefault("background") ?? "white"));
                Drawing.Add(canvas, new RectangleGeometry { Rect = Drawing.Inset(rect, 0.5, 0.5) }, stroke: Separator.Color);
                Text(canvas, "Canvas", rect, Align.Center, Theme.Rgb(0x9E9E9E), 11);
                break;
            case "Plot":
                DrawPlot(canvas, widget, rect);
                break;
            default:
                Bezel(canvas, rect);
                Text(canvas, widget.Type, rect, Align.Center);
                break;
        }
    }

    /// The last `count` text blocks show Segoe Fluent Icons glyphs.
    private static void SetSymbolFont(Canvas canvas, int count)
    {
        foreach (var block in canvas.Children.OfType<TextBlock>().TakeLast(count)) block.FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets");
    }

    private static void Knob(Canvas canvas, Point center) =>
        Drawing.Add(canvas, Drawing.Circle(center, 7), fill: White, stroke: Separator.Color);

    private static void DrawPlot(Canvas canvas, GuiWidget widget, Rect rect)
    {
        var black = Theme.Rgb(0x000000);
        Drawing.Add(canvas, new RectangleGeometry { Rect = rect }, fill: White);
        Drawing.Add(canvas, new RectangleGeometry { Rect = Drawing.Inset(rect, 0.5, 0.5) }, stroke: Theme.Rgb(0x000000, 46));
        var area = rect;
        if (widget.Props.GetValueOrDefault("toolbar") == "true")
        {
            var bar = Rect(rect.X, rect.Bottom - 26, rect.Width, 26);
            Drawing.Add(canvas, new RectangleGeometry { Rect = bar }, fill: Theme.Rgb(0xEDEDED));
            Text(canvas, "          ", Drawing.Inset(bar, 8, 0), Align.Left, Theme.Rgb(0x555555), 11);
            SetSymbolFont(canvas, 1);
            area = Rect(area.X, area.Y, area.Width, area.Height - 26);
        }
        var title = widget.Props.GetValueOrDefault("title") ?? "";
        var axes = Rect(area.X + 38, area.Y + (title.Length == 0 ? 12 : 26), area.Width - 52, area.Height - (title.Length == 0 ? 40 : 54));
        if (title.Length > 0)
        {
            Text(canvas, title, Rect(axes.X, area.Y + 4, axes.Width, 18), Align.Center, black, 11, FontWeights.SemiBold);
        }
        Drawing.Add(canvas, new RectangleGeometry { Rect = axes }, stroke: black);
        if (widget.Props.GetValueOrDefault("grid") == "true")
        {
            var grid = new GeometryGroup();
            for (var step = 1; step < 4; step++)
            {
                var x = axes.X + axes.Width * step / 4;
                var y = axes.Y + axes.Height * step / 4;
                grid.Children.Add(Drawing.Lines([new Point(x, axes.Top), new Point(x, axes.Bottom)]));
                grid.Children.Add(Drawing.Lines([new Point(axes.Left, y), new Point(axes.Right, y)]));
            }
            Drawing.Add(canvas, grid, stroke: Theme.Rgb(0xD9D9D9));
        }
        if (axes.Width <= 4 || axes.Height <= 4) return;
        var points = new List<Point>();
        for (var step = 0; step <= 60; step++)
        {
            var t = step / 60.0;
            points.Add(new Point(axes.X + axes.Width * t, axes.Y + axes.Height / 2 - Math.Sin(t * 2 * Math.PI) * axes.Height * 0.35));
        }
        Drawing.Add(canvas, Drawing.Lines(points), stroke: Color.FromArgb(255, 31, 120, 181), thickness: 1.5);
        if (widget.Props.GetValueOrDefault("xlabel") is { Length: > 0 } label)
        {
            Text(canvas, label, Rect(axes.X, axes.Bottom + 4, axes.Width, 14), Align.Center, black, 10);
        }
    }
}
