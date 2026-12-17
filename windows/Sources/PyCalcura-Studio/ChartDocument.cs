using System.Globalization;
using System.Text;
using System.Xml.Linq;
using Windows.Foundation;

namespace PyCalcuraStudio;

/// `<data name scope [port] [initial] [value]>` of a chart (MODELING.md M31, section 1).
public sealed class ChartVariable(string name, string scope, string? port = null, string? initial = null, string? value = null)
{
    public static readonly string[] Scopes = ["input", "output", "local", "parameter"];

    public string Name = name;
    public string Scope = scope;
    public string? Port = port;
    public string? Initial = initial;
    public string? Value = value;

    public ChartVariable Copy() => new(Name, Scope, Port, Initial, Value);

    /// The value shown in the editor's "initial/value" column (`value` for parameters, else `initial`).
    public string ShownValue => (Scope == "parameter" ? Value : Initial) ?? "";
}

/// `<state>`: a (possibly composite) state. Layout is in absolute chart coordinates (origin top left).
public sealed class ChartState(string id, double x = 0, double y = 0, double width = 90, double height = 60, bool hasLayout = true,
                               string? decomposition = null, string? history = null, string? entry = null, string? during = null,
                               string? exit = null, List<ChartState>? children = null)
{
    public string Id = id;
    public double X = x, Y = y, Width = width, Height = height;
    public bool HasLayout = hasLayout;
    /// `exclusive` (default) or `parallel`; null when the attribute was absent.
    public string? Decomposition = decomposition;
    /// `true` or `false`; null when the attribute was absent.
    public string? History = history;
    public string? Entry = entry;
    public string? During = during;
    public string? Exit = exit;
    public List<ChartState> Children = children ?? [];

    public Rect Frame
    {
        get => new(X, Y, Math.Max(0, Width), Math.Max(0, Height));
        set
        {
            X = value.X;
            Y = value.Y;
            Width = value.Width;
            Height = value.Height;
        }
    }

    public bool IsParallel => Decomposition == "parallel";
    public bool HasHistory => History == "true";

    public ChartState Copy() => new(Id, X, Y, Width, Height, HasLayout, Decomposition, History, Entry, During, Exit,
                                    [.. Children.Select(child => child.Copy())]);

    /// This state and all descendants, in document order.
    public IEnumerable<ChartState> AllStates => Children.SelectMany(child => child.AllStates).Prepend(this);

    /// Moves this state and every descendant.
    public void Offset(double dx, double dy)
    {
        foreach (var state in AllStates.ToList())
        {
            state.X += dx;
            state.Y += dy;
        }
    }
}

/// `<transition [from] to [label] [points]>`; without `from` it is a default transition.
public sealed class ChartTransition(string? from, string to, string? label = null, string? points = null)
{
    public string? From = from;
    public string To = to;
    public string? Label = label;
    public string? Points = points;

    public bool IsDefault => string.IsNullOrEmpty(From);

    public ChartTransition Copy() => new(From, To, Label, Points);

    /// Editor waypoints parsed from `points` (`"x,y x,y"`); invalid pairs are skipped.
    public List<Point> Waypoints =>
        [.. (Points ?? "").Split([' ', '\n', '\t'], StringSplitOptions.RemoveEmptyEntries).Select(pair =>
        {
            var parts = pair.Split(',');
            return parts.Length == 2 && ModelDocument.Number(parts[0]) is { } x && ModelDocument.Number(parts[1]) is { } y
                ? new Point(x, y) : (Point?)null;
        }).OfType<Point>()];
}

/// The `<chart>` element of a `StateMachine` block. `Raw` keeps the element's original text so an unedited chart is
/// written back byte for byte; every edit clears it and the canonical form of section 1 is written instead.
public sealed class ChartModel(List<ChartVariable>? data = null, List<ChartState>? states = null,
                               List<ChartTransition>? transitions = null, string? raw = null)
{
    public List<ChartVariable> Data = data ?? [];
    public List<ChartState> States = states ?? [];
    public List<ChartTransition> Transitions = transitions ?? [];
    public string? Raw = raw;

    public ChartModel Copy() => new([.. Data.Select(item => item.Copy())], [.. States.Select(state => state.Copy())],
                                    [.. Transitions.Select(transition => transition.Copy())], Raw);

    // MARK: Queries

    public List<ChartState> AllStates => [.. States.SelectMany(state => state.AllStates)];

    public ChartState? State(string id) => AllStates.FirstOrDefault(state => state.Id == id);

    /// Parent of a state (null for top-level states and unknown IDs).
    public ChartState? Parent(string id) => AllStates.FirstOrDefault(state => state.Children.Any(child => child.Id == id));

    /// Port counts: input data, output data and the extra active-state output (section 2).
    public (int Inputs, int Outputs) Ports(bool stateOutput) =>
        (Data.Count(item => item.Scope == "input"), Data.Count(item => item.Scope == "output") + (stateOutput ? 1 : 0));

    public bool IsUsedName(string name) => Data.Any(item => item.Name == name) || State(name) is not null;

    public string UniqueName(string stem)
    {
        var counter = 1;
        while (IsUsedName($"{stem}{counter}")) counter++;
        return $"{stem}{counter}";
    }

    /// Next free port number of a scope (`input` or `output`).
    public string NextPort(string scope)
    {
        var used = Data.Where(item => item.Scope == scope)
            .Select(item => int.TryParse(item.Port, out var port) ? port : (int?)null).OfType<int>().ToList();
        return ((used.Count == 0 ? 0 : used.Max()) + 1).ToString(CultureInfo.InvariantCulture);
    }

    // MARK: Editing

    /// Detaches a state from the tree (with its descendants) and returns it.
    public ChartState? Detach(string id)
    {
        var index = States.FindIndex(state => state.Id == id);
        if (index >= 0)
        {
            var state = States[index];
            States.RemoveAt(index);
            return state;
        }
        foreach (var state in AllStates)
        {
            var child = state.Children.FindIndex(item => item.Id == id);
            if (child < 0) continue;
            var removed = state.Children[child];
            state.Children.RemoveAt(child);
            return removed;
        }
        return null;
    }

    /// Removes a state, its descendants and every transition touching them.
    public void RemoveState(string id)
    {
        if (Detach(id) is not { } removed) return;
        var ids = removed.AllStates.Select(state => state.Id).ToHashSet();
        Transitions.RemoveAll(transition => ids.Contains(transition.To) || (transition.From is { } from && ids.Contains(from)));
    }

    public void RenameState(string old, string name)
    {
        if (State(old) is { } state) state.Id = name;
        foreach (var transition in Transitions)
        {
            if (transition.From == old) transition.From = name;
            if (transition.To == old) transition.To = name;
        }
    }

    /// Places states without layout: children in rows inside their parent, top-level states in a row.
    public void PrepareLayout()
    {
        void Place(List<ChartState> list, ChartState? parent)
        {
            var cursorX = (parent?.X ?? 0) + 20;
            var cursorY = (parent?.Y ?? 0) + (parent is null ? 20 : 34);
            var rowHeight = 0.0;
            foreach (var state in list.Where(state => state.HasLayout)) cursorY = Math.Max(cursorY, state.Y + state.Height + 20);
            foreach (var state in list.Where(state => !state.HasLayout))
            {
                if (state.Children.Count > 0)
                {
                    state.Width = Math.Max(state.Width, 200);
                    state.Height = Math.Max(state.Height, 140);
                }
                state.X = cursorX;
                state.Y = cursorY;
                state.HasLayout = true;
                cursorX += state.Width + 30;
                rowHeight = Math.Max(rowHeight, state.Height);
                if (parent is not null && cursorX > parent.X + parent.Width - 20)
                {
                    cursorX = parent.X + 20;
                    cursorY += rowHeight + 20;
                    rowHeight = 0;
                }
            }
            foreach (var state in list) Place(state.Children, state);
            if (parent is not null && list.Count > 0)
            {
                // Grow the parent so its children fit.
                parent.Width = Math.Max(parent.Width, list.Max(state => state.X + state.Width) - parent.X + 20);
                parent.Height = Math.Max(parent.Height, list.Max(state => state.Y + state.Height) - parent.Y + 20);
            }
        }
        Place(States, null);
    }

    // MARK: Reading

    /// Parses a `<chart>` element; `raw` is its original text when known.
    public static ChartModel Parse(XElement element, string? raw)
    {
        var chart = new ChartModel(raw: raw);
        foreach (var item in element.Elements())
        {
            switch (item.Name.LocalName)
            {
                case "data":
                    chart.Data.Add(new ChartVariable((string?)item.Attribute("name") ?? "", (string?)item.Attribute("scope") ?? "local",
                                                     (string?)item.Attribute("port"), (string?)item.Attribute("initial"),
                                                     (string?)item.Attribute("value")));
                    break;
                case "state":
                    chart.States.Add(ParseState(item));
                    break;
                case "transition":
                    chart.Transitions.Add(new ChartTransition((string?)item.Attribute("from"), (string?)item.Attribute("to") ?? "",
                                                              (string?)item.Attribute("label"), (string?)item.Attribute("points")));
                    break;
            }
        }
        return chart;
    }

    private static ChartState ParseState(XElement element)
    {
        double? Number(string name) => ModelDocument.Number(((string?)element.Attribute(name))?.Trim());
        double? x = Number("x"), y = Number("y");
        var state = new ChartState((string?)element.Attribute("id") ?? "", x ?? 0, y ?? 0, Number("width") ?? 90, Number("height") ?? 60,
                                   x is not null && y is not null, (string?)element.Attribute("decomposition"),
                                   (string?)element.Attribute("history"));
        foreach (var item in element.Elements())
        {
            switch (item.Name.LocalName)
            {
                case "entry": state.Entry = item.Value; break;
                case "during": state.During = item.Value; break;
                case "exit": state.Exit = item.Value; break;
                case "state": state.Children.Add(ParseState(item)); break;
            }
        }
        return state;
    }

    /// Original text of every `<chart>` element of `source`, in document order. Used to keep unedited charts
    /// byte-exact. Returns null when the scan is ambiguous (for example `<chart` inside a comment).
    public static List<string>? RawElements(string source)
    {
        var result = new List<string>();
        var cursor = 0;
        while (true)
        {
            var start = source.IndexOf("<chart", cursor, StringComparison.Ordinal);
            if (start < 0) return result;
            var after = start + "<chart".Length;
            if (after >= source.Length) return null;
            var next = source[after];
            if (!(next == '>' || next == '/' || char.IsWhiteSpace(next)))
            {
                cursor = after;
                continue;
            }
            var close = source.IndexOf('>', after);
            if (close < 0) return null;
            if (source[close - 1] == '/')
            {
                result.Add(source[start..(close + 1)]);
                cursor = close + 1;
                continue;
            }
            var end = source.IndexOf("</chart", close + 1, StringComparison.Ordinal);
            if (end < 0) return null;
            var endClose = source.IndexOf('>', end + "</chart".Length);
            if (endClose < 0) return null;
            result.Add(source[start..(endClose + 1)]);
            cursor = endClose + 1;
        }
    }

    // MARK: Writing

    /// Lines of the `<chart>` element at `indent`: the original text when unedited, else the canonical form (data, then
    /// states nested in document order, then transitions).
    public List<string> XmlLines(string indent)
    {
        if (Raw is { } raw) return [indent + raw];
        if (Data.Count == 0 && States.Count == 0 && Transitions.Count == 0) return [$"{indent}<chart/>"];
        var lines = new List<string> { $"{indent}<chart>" };
        var inner = indent + "  ";
        foreach (var item in Data)
        {
            var text = $"{inner}<data name=\"{ModelDocument.Escape(item.Name)}\" scope=\"{ModelDocument.Escape(item.Scope)}\"";
            if (item.Port is { Length: > 0 } port) text += $" port=\"{ModelDocument.Escape(port)}\"";
            if (item.Initial is { Length: > 0 } initial) text += $" initial=\"{ModelDocument.Escape(initial)}\"";
            if (item.Value is { Length: > 0 } value) text += $" value=\"{ModelDocument.Escape(value)}\"";
            lines.Add(text + "/>");
        }
        foreach (var state in States) Write(state, inner, lines);
        foreach (var transition in Transitions)
        {
            var text = $"{inner}<transition";
            if (transition.From is { Length: > 0 } from) text += $" from=\"{ModelDocument.Escape(from)}\"";
            text += $" to=\"{ModelDocument.Escape(transition.To)}\"";
            if (transition.Label is { Length: > 0 } label) text += $" label=\"{ModelDocument.Escape(label)}\"";
            if (transition.Points is { Length: > 0 } points) text += $" points=\"{ModelDocument.Escape(points)}\"";
            lines.Add(text + "/>");
        }
        lines.Add($"{indent}</chart>");
        return lines;
    }

    private static void Write(ChartState state, string indent, List<string> lines)
    {
        var head = $"{indent}<state id=\"{ModelDocument.Escape(state.Id)}\""
                   + $" x=\"{ModelDocument.Format(state.X)}\" y=\"{ModelDocument.Format(state.Y)}\""
                   + $" width=\"{ModelDocument.Format(state.Width)}\" height=\"{ModelDocument.Format(state.Height)}\"";
        if (state.Decomposition is { Length: > 0 } decomposition) head += $" decomposition=\"{ModelDocument.Escape(decomposition)}\"";
        if (state.History is { Length: > 0 } history) head += $" history=\"{ModelDocument.Escape(history)}\"";
        var actions = new[] { ("entry", state.Entry), ("during", state.During), ("exit", state.Exit) }
            .Where(action => !string.IsNullOrEmpty(action.Item2)).ToList();
        if (actions.Count == 0 && state.Children.Count == 0)
        {
            lines.Add(head + "/>");
            return;
        }
        lines.Add(head + ">");
        foreach (var (name, text) in actions) lines.Add($"{indent}  <{name}>{EscapeText(text!)}</{name}>");
        foreach (var child in state.Children) Write(child, indent + "  ", lines);
        lines.Add($"{indent}</state>");
    }

    /// Escapes element text; line breaks stay literal so multi-line actions remain readable.
    public static string EscapeText(string text)
    {
        var result = new StringBuilder(text.Length);
        foreach (var character in text)
        {
            result.Append(character switch
            {
                '&' => "&amp;",
                '<' => "&lt;",
                '>' => "&gt;",
                _ => character.ToString(),
            });
        }
        return result.ToString();
    }
}
