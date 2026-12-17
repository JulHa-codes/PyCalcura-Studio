using System.Globalization;
using Microsoft.UI.Input;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;
using Windows.System;
using Windows.UI;

namespace PyCalcuraStudio;

/// The chart window around a state chart canvas.
public interface IChartCanvasHost
{
    /// Applies an undoable change to the chart (one step in the model document's undo history).
    void ChartEdit(string actionName, Action<ChartModel> body);
    void ChartEditState(string id);
    void ChartEditTransition(int index);
    void ChartSelectionChanged();
}

/// Selected state (`State`) or transition (`Transition`); both null when nothing is selected.
public readonly record struct ChartSelection(string? State = null, int? Transition = null)
{
    public static ChartSelection None => default;
    public bool IsNone => State is null && Transition is null;
}

/// Draws and edits a state chart (MODELING.md M31, section 6; the counterpart of ChartCanvasView): states as rounded
/// rectangles with their actions, nested states, dashed children of parallel states, default transitions (dot and
/// arrow) and curved transition arrows with labels. Coordinates match the XML layout attributes.
public sealed partial class ChartCanvas : UserControl
{
    public IChartCanvasHost? Host { get; set; }
    private ChartModel chart = new();
    public ChartModel Chart
    {
        get => chart;
        set
        {
            chart = value;
            if (Selection.State is { } id && chart.State(id) is null) Selection = ChartSelection.None;
            if (Selection.Transition is { } index && index >= chart.Transitions.Count) Selection = ChartSelection.None;
            UpdateSize();
            Redraw();
        }
    }
    public ChartSelection Selection { get; private set; }

    private abstract record Drag;
    private sealed record MoveDrag(string Id, Point Start, Dictionary<string, Point> Origins, bool Moved) : Drag;
    private sealed record ResizeDrag(string Id, Point Start, Rect Origin) : Drag;
    private sealed record TransitionDrag(string From, Point Start, Point Current) : Drag;

    private Drag? drag;
    private const double GridStep = 10;
    private const double Border = 6;
    private readonly Grid root = new();
    private readonly Canvas layer = new() { IsHitTestVisible = false };
    public Func<Rect>? VisibleRect { get; set; }

    public ChartCanvas()
    {
        IsTabStop = true;
        UseSystemFocusVisuals = false;
        root.Children.Add(layer);
        Content = root;
        Width = 1200;
        Height = 900;
        AutomationProperties.SetName(this, "State chart");
        PointerPressed += OnPointerPressed;
        PointerMoved += OnPointerMoved;
        PointerReleased += OnPointerReleased;
        DoubleTapped += (_, e) =>
        {
            e.Handled = true;
            DoubleClick(e.GetPosition(this));
        };
        KeyDown += OnKeyDown;
        ActualThemeChanged += (_, _) => Redraw();
    }

    // MARK: Selection

    public void Select(ChartSelection selection)
    {
        Selection = selection;
        Redraw();
        Host?.ChartSelectionChanged();
    }

    public ChartState? SelectedState => Selection.State is { } id ? chart.State(id) : null;

    // MARK: Geometry

    public Rect? ContentBounds => Drawing.Union(chart.States.Select(state => state.Frame));

    public void UpdateSize()
    {
        var content = ContentBounds ?? new Rect(0, 0, 0, 0);
        var visible = VisibleRect?.Invoke() ?? new Rect(0, 0, 0, 0);
        var width = Math.Max(Math.Max(content.Right + 300, visible.Width), 1200);
        var height = Math.Max(Math.Max(content.Bottom + 300, visible.Height), 900);
        if (Width != width) Width = width;
        if (Height != height) Height = height;
    }

    /// Innermost state containing the point (children are drawn above their parents).
    public ChartState? StateAt(Point point, ISet<string>? excluded = null)
    {
        ChartState? Search(List<ChartState> list)
        {
            for (var index = list.Count - 1; index >= 0; index--)
            {
                var state = list[index];
                if (excluded?.Contains(state.Id) == true || !Drawing.Contains(state.Frame, point)) continue;
                return Search(state.Children) ?? state;
            }
            return null;
        }
        return Search(chart.States);
    }

    private static bool OnBorder(ChartState state, Point point) =>
        Drawing.Contains(state.Frame, point) && !Drawing.Contains(Drawing.Inset(state.Frame, Border, Border), point);

    private static bool OnResizeHandle(ChartState state, Point point)
    {
        var rect = state.Frame;
        return point.X >= rect.Right - 10 && point.X <= rect.Right + 2 && point.Y >= rect.Bottom - 10 && point.Y <= rect.Bottom + 2;
    }

    private static Point Center(Rect rect) => new(rect.X + rect.Width / 2, rect.Y + rect.Height / 2);

    /// Point where the ray from the rectangle's center toward `target` leaves the rectangle.
    private static Point BorderPoint(Rect rect, Point target)
    {
        var center = Center(rect);
        double dx = target.X - center.X, dy = target.Y - center.Y;
        if (dx == 0 && dy == 0) return new Point(rect.Right, center.Y);
        var scale = Math.Min(dx == 0 ? double.PositiveInfinity : rect.Width / 2 / Math.Abs(dx),
                             dy == 0 ? double.PositiveInfinity : rect.Height / 2 / Math.Abs(dy));
        return new Point(center.X + dx * scale, center.Y + dy * scale);
    }

    /// Point on the rectangle's border closest to a point inside it.
    private static Point NearestBorderPoint(Rect rect, Point point)
    {
        var distances = new[] { point.X - rect.Left, rect.Right - point.X, point.Y - rect.Top, rect.Bottom - point.Y };
        return Array.IndexOf(distances, distances.Min()) switch
        {
            0 => new Point(rect.Left, point.Y),
            1 => new Point(rect.Right, point.Y),
            2 => new Point(point.X, rect.Top),
            _ => new Point(point.X, rect.Bottom),
        };
    }

    /// Drawing geometry of a transition: the path (built on demand), samples for hit testing, the label anchor and
    /// the arrow direction.
    public sealed record TransitionShape(Func<Geometry> Path, List<Point> Samples, Point Label, Point End, double Angle, Point? Dot);

    public TransitionShape? ShapeOf(ChartTransition transition)
    {
        if (chart.State(transition.To) is not { } target) return null;
        var t = target.Frame;
        var waypoints = transition.Waypoints;
        if (transition.IsDefault)
        {
            var end = new Point(t.Left + Math.Min(18, t.Width / 3), t.Top);
            var start = new Point(end.X - 16, end.Y - 24);
            return Curve(start, new Point(start.X, end.Y - 6), end, start);
        }
        if (transition.From is not { } fromId || chart.State(fromId) is not { } source) return null;
        var s = source.Frame;
        if (source == target)
        {
            // Self transition: a loop over the top right corner.
            var start = new Point(s.Right - Math.Min(22, s.Width / 4), s.Top);
            var end = new Point(s.Right, s.Top + Math.Min(18, s.Height / 3));
            Point c1 = new(start.X, start.Y - 30), c2 = new(end.X + 30, end.Y);
            var samples = Enumerable.Range(0, 17).Select(step => Bezier(start, c1, c2, end, step / 16.0)).ToList();
            return new TransitionShape(() => CubicGeometry(start, c1, c2, end), samples, Bezier(start, c1, c2, end, 0.5), end,
                                       Math.Atan2(end.Y - c2.Y, end.X - c2.X), null);
        }
        Point from, to;
        var firstAim = waypoints.Count > 0 ? waypoints[0] : Center(t);
        var lastAim = waypoints.Count > 0 ? waypoints[^1] : Center(s);
        if (Drawing.Contains(s, t))
        {
            from = waypoints.Count == 0 ? NearestBorderPoint(s, Center(t)) : BorderPoint(s, firstAim);
            to = BorderPoint(t, waypoints.Count > 0 ? waypoints[^1] : from);
        }
        else if (Drawing.Contains(t, s))
        {
            to = waypoints.Count == 0 ? NearestBorderPoint(t, Center(s)) : BorderPoint(t, lastAim);
            from = BorderPoint(s, waypoints.Count > 0 ? waypoints[0] : to);
        }
        else
        {
            from = BorderPoint(s, firstAim);
            to = BorderPoint(t, lastAim);
        }
        if (waypoints.Count > 0)
        {
            // Editor waypoints (`points`): a polyline through them.
            var all = new List<Point> { from };
            all.AddRange(waypoints);
            all.Add(to);
            var previous = all[^2];
            return new TransitionShape(() => Drawing.Lines(all), all, ModelCanvas.Midpoint(all), to, Math.Atan2(to.Y - previous.Y, to.X - previous.X), null);
        }
        var length = Drawing.Distance(from, to);
        var bend = Math.Min(40, Math.Max(8, length * 0.15));
        var normal = length == 0 ? (0.0, -1.0) : ((to.Y - from.Y) / length, -(to.X - from.X) / length);
        var control = new Point((from.X + to.X) / 2 + normal.Item1 * bend, (from.Y + to.Y) / 2 + normal.Item2 * bend);
        return Curve(from, control, to, null);
    }

    private static TransitionShape Curve(Point start, Point control, Point end, Point? dot)
    {
        var c1 = new Point(start.X + 2.0 / 3 * (control.X - start.X), start.Y + 2.0 / 3 * (control.Y - start.Y));
        var c2 = new Point(end.X + 2.0 / 3 * (control.X - end.X), end.Y + 2.0 / 3 * (control.Y - end.Y));
        var samples = Enumerable.Range(0, 17).Select(step => Bezier(start, c1, c2, end, step / 16.0)).ToList();
        return new TransitionShape(() => CubicGeometry(start, c1, c2, end), samples, Bezier(start, c1, c2, end, 0.5), end,
                                   Math.Atan2(end.Y - control.Y, end.X - control.X), dot);
    }

    private static PathGeometry CubicGeometry(Point start, Point c1, Point c2, Point end)
    {
        var figure = new PathFigure { StartPoint = start, IsFilled = false };
        figure.Segments.Add(new BezierSegment { Point1 = c1, Point2 = c2, Point3 = end });
        var geometry = new PathGeometry();
        geometry.Figures.Add(figure);
        return geometry;
    }

    private static Point Bezier(Point p0, Point p1, Point p2, Point p3, double t)
    {
        var u = 1 - t;
        double a = u * u * u, b = 3 * u * u * t, c = 3 * u * t * t, d = t * t * t;
        return new Point(a * p0.X + b * p1.X + c * p2.X + d * p3.X, a * p0.Y + b * p1.Y + c * p2.Y + d * p3.Y);
    }

    private static Rect? LabelFrame(ChartTransition transition, TransitionShape shape)
    {
        if (transition.Label is not { Length: > 0 } label) return null;
        var size = Drawing.Measure(label, 10, mono: true);
        return new Rect(shape.Label.X + 4, shape.Label.Y - size.Height - 2, size.Width + 4, size.Height + 2);
    }

    public int? TransitionAt(Point point)
    {
        for (var index = chart.Transitions.Count - 1; index >= 0; index--)
        {
            var transition = chart.Transitions[index];
            if (ShapeOf(transition) is not { } shape) continue;
            if (LabelFrame(transition, shape) is { } frame && Drawing.Contains(frame, point)) return index;
            for (var sample = 0; sample + 1 < shape.Samples.Count; sample++)
            {
                if (Drawing.Distance(point, shape.Samples[sample], shape.Samples[sample + 1]) <= 5) return index;
            }
        }
        return null;
    }

    /// Canvas point of a state's border (left edge middle), used by the smoke test to start a transition drag.
    public Point? BorderGrip(string id) => chart.State(id) is { } state ? new Point(state.X + 2, state.Y + state.Height / 2) : null;

    // MARK: Editing

    /// Adds a state inside `parentId` (null: top level) at `point` (null: a free spot) and selects it.
    public string? AddState(string? parentId, Point? point = null)
    {
        string? newId = null;
        Host?.ChartEdit("Add State", chart =>
        {
            var id = chart.UniqueName("State");
            var parent = parentId is null ? null : chart.State(parentId);
            var siblings = parent?.Children ?? chart.States;
            const double width = 90, height = 60;
            Point origin;
            if (point is { } at)
            {
                origin = new Point(at.X - width / 2, at.Y - height / 2);
            }
            else if (parent is not null)
            {
                var right = siblings.Count == 0 ? parent.X : siblings.Max(state => state.X + state.Width);
                origin = new Point(siblings.Count == 0 ? parent.X + 20 : right + 30, parent.Y + 40);
            }
            else
            {
                var right = siblings.Count == 0 ? 0 : siblings.Max(state => state.X + state.Width);
                origin = new Point(siblings.Count == 0 ? 40 : right + 40, 40);
            }
            origin = new Point(Math.Max(0, Math.Round(origin.X / GridStep, MidpointRounding.AwayFromZero) * GridStep),
                               Math.Max(0, Math.Round(origin.Y / GridStep, MidpointRounding.AwayFromZero) * GridStep));
            var state = new ChartState(id, origin.X, origin.Y, width, height);
            if (parent is not null)
            {
                parent.Children.Add(state);
                // Grow the parent so the new child fits.
                parent.Width = Math.Max(parent.Width, state.X + state.Width + 20 - parent.X);
                parent.Height = Math.Max(parent.Height, state.Y + state.Height + 20 - parent.Y);
            }
            else
            {
                chart.States.Add(state);
            }
            newId = id;
        });
        if (newId is not null) Select(new ChartSelection(State: newId));
        UpdateSize();
        return newId;
    }

    public int? AddTransition(string from, string to, string? label = null)
    {
        if (chart.State(from) is null || chart.State(to) is null) return null;
        Host?.ChartEdit("Add Transition", chart => chart.Transitions.Add(new ChartTransition(from, to, label)));
        var index = chart.Transitions.Count - 1;
        Select(new ChartSelection(Transition: index));
        return index;
    }

    /// Makes `id` the default state of its level, replacing an existing default transition there.
    public void SetDefault(string id)
    {
        if (chart.State(id) is null) return;
        Host?.ChartEdit("Set Default Transition", chart =>
        {
            var level = chart.Parent(id)?.Id;
            var existing = chart.Transitions.FindIndex(transition =>
                transition.IsDefault && chart.Parent(transition.To)?.Id == level && chart.State(transition.To) is not null);
            if (existing >= 0) chart.Transitions[existing].To = id;
            else chart.Transitions.Add(new ChartTransition(null, id));
        });
        var index = chart.Transitions.FindIndex(transition => transition.IsDefault && transition.To == id);
        if (index >= 0) Select(new ChartSelection(Transition: index));
    }

    public void SetLabel(int index, string label)
    {
        if (index < 0 || index >= chart.Transitions.Count) return;
        var trimmed = label.Trim();
        string? value = trimmed.Length == 0 ? null : trimmed;
        if (chart.Transitions[index].Label == value) return;
        Host?.ChartEdit("Edit Transition Label", chart => chart.Transitions[index].Label = value);
        Select(new ChartSelection(Transition: index));
    }

    public void DeleteSelection()
    {
        if (Selection.State is { } id)
        {
            Host?.ChartEdit("Delete State", chart => chart.RemoveState(id));
        }
        else if (Selection.Transition is { } index && index < chart.Transitions.Count)
        {
            Host?.ChartEdit("Delete Transition", chart => chart.Transitions.RemoveAt(index));
        }
        else
        {
            WindowSupport.Beep();
            return;
        }
        Select(ChartSelection.None);
    }

    public void ToggleParallel()
    {
        if (SelectedState?.Id is not { } id)
        {
            WindowSupport.Beep();
            return;
        }
        Host?.ChartEdit("Change Decomposition", chart =>
        {
            if (chart.State(id) is { } state) state.Decomposition = state.IsParallel ? "exclusive" : "parallel";
        });
        Redraw();
    }

    private void ToggleHistory()
    {
        if (SelectedState?.Id is not { } id) return;
        Host?.ChartEdit("Change History", chart =>
        {
            if (chart.State(id) is { } state) state.History = state.HasHistory ? "false" : "true";
        });
        Redraw();
    }

    /// Moves a state with its descendants; dropping it completely inside another state makes it a child there,
    /// dropping it outside its parent moves it up.
    public void MoveState(string id, double dx, double dy)
    {
        Host?.ChartEdit("Move State", chart =>
        {
            if (chart.State(id) is not { } state) return;
            state.Offset(dx, dy);
            var excluded = state.AllStates.Select(item => item.Id).ToHashSet();
            var container = chart.AllStates.Where(item => !excluded.Contains(item.Id) && Drawing.Contains(item.Frame, state.Frame))
                .MinBy(item => item.Width * item.Height);
            if (container?.Id != chart.Parent(id)?.Id && chart.Detach(id) is { } moved)
            {
                if (container is not null) container.Children.Add(moved);
                else chart.States.Add(moved);
            }
        });
    }

    // MARK: Pointer input

    private void OnPointerPressed(object sender, PointerRoutedEventArgs e)
    {
        Focus(FocusState.Pointer);
        var pointer = e.GetCurrentPoint(this);
        e.Handled = true;
        if (pointer.Properties.IsRightButtonPressed) return;
        CapturePointer(e.Pointer);
        MouseDown(pointer.Position);
    }

    /// Left button down at a canvas point (also used by the smoke test).
    public void MouseDown(Point point)
    {
        var hitState = StateAt(point);
        if (SelectedState is { } selected && OnResizeHandle(selected, point))
        {
            drag = new ResizeDrag(selected.Id, point, selected.Frame);
            return;
        }
        if (TransitionAt(point) is { } index && (hitState is null || !Drawing.Contains(Drawing.Inset(hitState.Frame, Border, Border), point)))
        {
            Select(new ChartSelection(Transition: index));
            drag = null;
            return;
        }
        if (hitState is null)
        {
            Select(ChartSelection.None);
            drag = null;
            return;
        }
        Select(new ChartSelection(State: hitState.Id));
        if (OnBorder(hitState, point))
        {
            // Dragging from a state's border draws a new transition.
            drag = new TransitionDrag(hitState.Id, point, point);
            return;
        }
        drag = new MoveDrag(hitState.Id, point, hitState.AllStates.ToDictionary(item => item.Id, item => new Point(item.X, item.Y)), false);
    }

    private void OnPointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (drag is not null) MouseDragged(e.GetCurrentPoint(this).Position);
    }

    public void MouseDragged(Point point)
    {
        switch (drag)
        {
            case MoveDrag move:
            {
                var dx = Math.Round((point.X - move.Start.X) / GridStep, MidpointRounding.AwayFromZero) * GridStep;
                var dy = Math.Round((point.Y - move.Start.Y) / GridStep, MidpointRounding.AwayFromZero) * GridStep;
                foreach (var state in chart.AllStates)
                {
                    if (!move.Origins.TryGetValue(state.Id, out var origin)) continue;
                    state.X = origin.X + dx;
                    state.Y = origin.Y + dy;
                }
                drag = move with { Moved = dx != 0 || dy != 0 };
                break;
            }
            case ResizeDrag resize:
                if (chart.State(resize.Id) is not { } resized) return;
                resized.Width = Math.Max(40, Math.Round((resize.Origin.Width + point.X - resize.Start.X) / GridStep, MidpointRounding.AwayFromZero) * GridStep);
                resized.Height = Math.Max(30, Math.Round((resize.Origin.Height + point.Y - resize.Start.Y) / GridStep, MidpointRounding.AwayFromZero) * GridStep);
                break;
            case TransitionDrag transition:
                drag = transition with { Current = point };
                break;
            default:
                return;
        }
        Redraw();
    }

    private void OnPointerReleased(object sender, PointerRoutedEventArgs e)
    {
        var pointer = e.GetCurrentPoint(this);
        ReleasePointerCapture(e.Pointer);
        e.Handled = true;
        if (pointer.Properties.PointerUpdateKind == PointerUpdateKind.RightButtonReleased)
        {
            ContextMenu(pointer.Position).ShowAt(this, pointer.Position);
            return;
        }
        MouseUp(pointer.Position);
    }

    public void MouseUp(Point point)
    {
        var finished = drag;
        drag = null;
        switch (finished)
        {
            case MoveDrag { Moved: true } move:
                if (chart.State(move.Id) is not { } state || !move.Origins.TryGetValue(move.Id, out var origin)) break;
                double dx = state.X - origin.X, dy = state.Y - origin.Y;
                // Put the states back and apply the move as one undoable change (with reparenting).
                foreach (var item in chart.AllStates)
                {
                    if (!move.Origins.TryGetValue(item.Id, out var start)) continue;
                    item.X = start.X;
                    item.Y = start.Y;
                }
                MoveState(move.Id, dx, dy);
                break;
            case ResizeDrag resize:
                if (chart.State(resize.Id) is not { } resized || resized.Frame == resize.Origin) break;
                var final = resized.Frame;
                resized.Frame = resize.Origin;
                Host?.ChartEdit("Resize State", chart => { if (chart.State(resize.Id) is { } item) item.Frame = final; });
                break;
            case TransitionDrag transition:
                if (Drawing.Distance(point, transition.Start) <= 4 && StateAt(point)?.Id == transition.From) break;
                if (StateAt(point) is { } target) AddTransition(transition.From, target.Id);
                break;
        }
        UpdateSize();
        Redraw();
    }

    /// Double click: edits a transition or state, or adds a state on the empty canvas (also used by the smoke test).
    public void DoubleClick(Point point)
    {
        drag = null;
        if (TransitionAt(point) is { } index)
        {
            Select(new ChartSelection(Transition: index));
            Host?.ChartEditTransition(index);
        }
        else if (StateAt(point) is { } state)
        {
            Select(new ChartSelection(State: state.Id));
            Host?.ChartEditState(state.Id);
        }
        else
        {
            AddState(null, point);
        }
    }

    private void OnKeyDown(object sender, KeyRoutedEventArgs e)
    {
        switch (e.Key)
        {
            case VirtualKey.Delete or VirtualKey.Back: DeleteSelection(); break;
            case VirtualKey.Escape: Select(ChartSelection.None); break;
            case VirtualKey.Enter: EditSelection(); break;
            default: return;
        }
        e.Handled = true;
    }

    public void EditSelection()
    {
        if (Selection.State is { } id) Host?.ChartEditState(id);
        else if (Selection.Transition is { } index) Host?.ChartEditTransition(index);
        else WindowSupport.Beep();
    }

    // MARK: Context menu

    /// Context menu at a canvas point (titles as on macOS).
    public MenuFlyout ContextMenu(Point point)
    {
        var menu = new MenuFlyout();
        void Add(string title, Action action, bool on = false)
        {
            MenuFlyoutItemBase item;
            if (on || title is "Parallel Decomposition" or "History")
            {
                var toggle = new ToggleMenuFlyoutItem { Text = title, IsChecked = on, Tag = action };
                toggle.Click += (_, _) => action();
                item = toggle;
            }
            else
            {
                var plain = new MenuFlyoutItem { Text = title, Tag = action };
                plain.Click += (_, _) => action();
                item = plain;
            }
            menu.Items.Add(item);
        }
        if (TransitionAt(point) is { } index)
        {
            Select(new ChartSelection(Transition: index));
            Add("Edit Label…", EditSelection);
            menu.Items.Add(new MenuFlyoutSeparator());
            Add("Delete Transition", DeleteSelection);
        }
        else if (StateAt(point) is { } state)
        {
            Select(new ChartSelection(State: state.Id));
            Add("Edit State…", EditSelection);
            Add("Add Child State", () => AddState(state.Id));
            Add("Set as Default State", () => SetDefault(state.Id));
            menu.Items.Add(new MenuFlyoutSeparator());
            Add("Parallel Decomposition", ToggleParallel, state.IsParallel);
            Add("History", ToggleHistory, state.HasHistory);
            menu.Items.Add(new MenuFlyoutSeparator());
            Add("Delete State", DeleteSelection);
        }
        else
        {
            Select(ChartSelection.None);
            Add("Add State", () => AddState(null, point));
        }
        return menu;
    }

    // MARK: Drawing

    public void Redraw()
    {
        root.Background = Theme.Card.Brush;
        layer.Children.Clear();
        for (var index = 0; index < chart.States.Count; index++) DrawState(chart.States[index], 0, false, index + 1, false);
        var text = Theme.Text.Color;
        var accent = Theme.Accent.Color;
        for (var index = 0; index < chart.Transitions.Count; index++)
        {
            var transition = chart.Transitions[index];
            if (ShapeOf(transition) is not { } shape) continue;
            var selected = Selection.Transition == index;
            var color = selected ? accent : Theme.WithAlpha(text, 0.8);
            Drawing.Add(layer, shape.Path(), stroke: color, thickness: selected ? 2 : 1.2);
            var end = shape.End;
            Drawing.Add(layer, Drawing.Lines([end, new Point(end.X - 9 * Math.Cos(shape.Angle - 0.4), end.Y - 9 * Math.Sin(shape.Angle - 0.4)),
                                              new Point(end.X - 9 * Math.Cos(shape.Angle + 0.4), end.Y - 9 * Math.Sin(shape.Angle + 0.4))],
                                             closed: true, filled: true), fill: color);
            if (shape.Dot is { } dot) Drawing.Add(layer, Drawing.Circle(dot, 3.5), fill: color);
            if (transition.Label is { } label && LabelFrame(transition, shape) is { } frame)
            {
                Drawing.Add(layer, new RectangleGeometry { Rect = frame }, Theme.WithAlpha(Theme.Card.Color, 0.85));
                Drawing.TextAt(layer, label, new Point(frame.X + 2, frame.Y + 1), 10, selected ? accent : text, mono: true);
            }
        }
        if (drag is TransitionDrag pending && chart.State(pending.From) is { } source)
        {
            var start = BorderPoint(source.Frame, pending.Current);
            Drawing.Add(layer, Drawing.Lines([start, pending.Current]), stroke: accent, thickness: 1.2, dash: Drawing.Dash(4 / 1.2, 3 / 1.2));
        }
        if (chart.States.Count == 0)
        {
            var visible = VisibleRect?.Invoke() ?? new Rect(0, 0, 700, 400);
            if (visible.Width <= 0) visible = new Rect(0, 0, 700, 400);
            Drawing.Text(layer, "Double-click to add a state, or use Add State.", Center(visible), 13, Theme.WithAlpha(Theme.Muted.Color, 0.7));
        }
    }

    private void DrawState(ChartState state, int depth, bool dashed, int order, bool showOrder)
    {
        var rect = state.Frame;
        var selected = Selection.State == state.Id;
        var accent = Theme.Accent.Color;
        var text = Theme.Text.Color;
        Drawing.Add(layer, Drawing.RoundedRectangle(rect, 9), Theme.BlockFill.Color);
        Drawing.Add(layer, Drawing.RoundedRectangle(rect, 9), Theme.WithAlpha(accent, 0.04 * Math.Min(depth + 1, 4)));
        var thickness = selected ? 2.2 : 1.2;
        Drawing.Add(layer, Drawing.RoundedRectangle(rect, 9), stroke: selected ? accent : text, thickness: thickness,
                    dash: dashed ? Drawing.Dash(6 / thickness, 4 / thickness) : null);
        var y = rect.Top + 4;
        var name = showOrder ? $"{state.Id}  {order.ToString(CultureInfo.InvariantCulture)}" : state.Id;
        DrawLine(name, rect.Left + 8, ref y, rect.Width - 16, 11, text, FontWeights.Bold, false);
        var limit = state.Children.Count > 0 ? state.Children.Min(child => child.Y) : rect.Bottom - 4;
        foreach (var (title, actionText) in new[] { ("entry", state.Entry), ("during", state.During), ("exit", state.Exit) })
        {
            if (string.IsNullOrWhiteSpace(actionText)) continue;
            var rows = actionText.Split(['\n', '\r'], StringSplitOptions.RemoveEmptyEntries);
            for (var number = 0; number < rows.Length; number++)
            {
                if (y + 12 > limit) break;
                var shown = (number == 0 ? $"{title}: " : "  ") + rows[number].Trim();
                DrawLine(shown, rect.Left + 8, ref y, rect.Width - 16, 9.5, Theme.Muted.Color, FontWeights.Normal, true);
            }
        }
        if (state.HasHistory)
        {
            var circle = new Rect(rect.Left + 6, rect.Bottom - 20, 14, 14);
            Drawing.Add(layer, Drawing.Ellipse(circle), stroke: text, thickness: 1);
            Drawing.Text(layer, "H", Center(circle), 9, text, weight: FontWeights.SemiBold);
        }
        if (selected) Drawing.Add(layer, new RectangleGeometry { Rect = new Rect(rect.Right - 7, rect.Bottom - 7, 7, 7) }, accent);
        for (var index = 0; index < state.Children.Count; index++)
        {
            DrawState(state.Children[index], depth + 1, state.IsParallel, index + 1, state.IsParallel);
        }
    }

    private void DrawLine(string text, double x, ref double y, double maxWidth, double size, Color color, Windows.UI.Text.FontWeight weight, bool mono)
    {
        var shown = Drawing.Fit(text, size, maxWidth, weight, mono);
        Drawing.TextAt(layer, shown, new Point(x, y), size, color, weight, mono);
        y += Drawing.Measure(shown, size, weight, mono).Height;
    }
}
