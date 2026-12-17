using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Windows.Foundation;

namespace PyCalcuraStudio;

/// One property of a widget type (`gui_library`). Kind: text, number, bool, list, choice.
public sealed record GuiPropertySpec(string Name, string Kind, string DefaultValue, string Label, IReadOnlyList<string> Choices);

/// One event of a widget type or of the window. Kind: command or bind.
public sealed record GuiEventSpec(string Name, string Kind, string Label);

/// Content area inset of a container.
public readonly record struct GuiInset(double Left, double Top, double Right, double Bottom);

public sealed record GuiWidgetSpec(string Type, string Label, string Category, string Prefix, Size Size, bool Container,
                                   GuiInset Inset, IReadOnlyList<GuiPropertySpec> Props, IReadOnlyList<GuiEventSpec> Events);

/// Widget catalogue sent by the worker (`gui_library`).
public sealed class GuiLibrary
{
    public IReadOnlyList<GuiWidgetSpec> Widgets { get; }
    public IReadOnlyList<GuiEventSpec> WindowEvents { get; }

    public static readonly GuiLibrary Empty = new([], []);

    public GuiLibrary(IReadOnlyList<GuiWidgetSpec> widgets, IReadOnlyList<GuiEventSpec> windowEvents)
    {
        Widgets = widgets;
        WindowEvents = windowEvents;
    }

    public List<string> Categories
    {
        get
        {
            var seen = new List<string>();
            foreach (var widget in Widgets)
            {
                if (!seen.Contains(widget.Category)) seen.Add(widget.Category);
            }
            return seen;
        }
    }

    public GuiWidgetSpec? Spec(string type) => Widgets.FirstOrDefault(widget => widget.Type == type);

    public static GuiLibrary? From(JsonObject result)
    {
        if (result.Arr("widgets") is not { } entries) return null;
        static List<GuiEventSpec> Events(JsonArray? value) =>
            (value?.OfType<JsonObject>() ?? []).Select(entry => entry.Str("name") is { } name
                ? new GuiEventSpec(name, entry.Str("kind") ?? "command", entry.Str("label") ?? name)
                : null).OfType<GuiEventSpec>().ToList();
        static List<double> Numbers(JsonArray? value) =>
            (value ?? []).Select(Json.AsDouble).Where(number => number is not null).Select(number => number!.Value).ToList();
        var widgets = new List<GuiWidgetSpec>();
        foreach (var entry in entries.OfType<JsonObject>())
        {
            if (entry.Str("type") is not { } type) continue;
            var size = entry.Arr("size") is { } sizes ? Numbers(sizes) : [80, 24];
            var inset = entry.Arr("inset") is { } insets ? Numbers(insets) : [0, 0, 0, 0];
            var props = new List<GuiPropertySpec>();
            foreach (var prop in entry.Objects("props"))
            {
                if (prop.Str("name") is not { } name) continue;
                props.Add(new GuiPropertySpec(name, prop.Str("kind") ?? "text", GuiForm.Text(prop["default"]), prop.Str("label") ?? name,
                                              prop.Strings("choices")));
            }
            widgets.Add(new GuiWidgetSpec(
                type, entry.Str("label") ?? type, entry.Str("category") ?? "Other", entry.Str("prefix") ?? "w",
                new Size(size.Count > 0 ? size[0] : 80, size.Count > 0 ? size[^1] : 24), entry.Bool("container") ?? false,
                new GuiInset(inset.Count > 0 ? inset[0] : 0, inset.Count > 1 ? inset[1] : 0, inset.Count > 2 ? inset[2] : 0,
                             inset.Count > 3 ? inset[3] : 0),
                props, Events(entry.Arr("events"))));
        }
        return new GuiLibrary(widgets, Events(result.Arr("window_events")));
    }
}

/// A widget on the form. `Uid` is stable while the builder is open, so renames can be told apart from deletions; it
/// is not saved. Copies are made with `Clone` (the form is a value on macOS).
public sealed class GuiWidget
{
    public int Uid;
    public string Name;
    public string Type;
    public double X;
    public double Y;
    public double Width;
    public double Height;
    public string Anchors;
    public Dictionary<string, string> Props;
    public Dictionary<string, string> Events;
    public int? Parent;
    public int Page;

    public GuiWidget(int uid, string name, string type, Rect frame, string anchors, Dictionary<string, string> props,
                     Dictionary<string, string> events, int? parent, int page)
    {
        Uid = uid;
        Name = name;
        Type = type;
        X = frame.X;
        Y = frame.Y;
        Width = frame.Width;
        Height = frame.Height;
        Anchors = anchors;
        Props = props;
        Events = events;
        Parent = parent;
        Page = page;
    }

    /// Frame relative to the content area of the parent (or the window).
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

    public GuiWidget Clone() => new(Uid, Name, Type, Frame, Anchors, new Dictionary<string, string>(Props),
                                    new Dictionary<string, string>(Events), Parent, Page)
    {
        // Keep negative sizes of a gesture in progress exactly.
        Width = Width, Height = Height,
    };

    public bool Same(GuiWidget other) =>
        Uid == other.Uid && Name == other.Name && Type == other.Type && X == other.X && Y == other.Y && Width == other.Width
        && Height == other.Height && Anchors == other.Anchors && GuiForm.SameMap(Props, other.Props)
        && GuiForm.SameMap(Events, other.Events) && Parent == other.Parent && Page == other.Page;
}

/// The window described by a builder script's layout block.
public sealed partial class GuiForm
{
    public string ClassName = "App";
    public string Title = "App";
    public double Width = 480;
    public double Height = 320;
    public bool Resizable = true;
    public Dictionary<string, string> Events = new() { ["start"] = "setup" };
    public List<GuiWidget> Widgets = [];
    public int NextUid { get; private set; } = 1;

    /// Text of a property value as the inspector shows it (numbers without a needless fraction).
    public static string Text(JsonNode? value)
    {
        if (value is not JsonValue node) return value is null ? "" : value.ToJsonString();
        if (node.TryGetValue(out bool flag)) return flag ? "true" : "false";
        if (node.TryGetValue(out string? text)) return text ?? "";
        if (Json.AsDouble(node) is { } number)
        {
            return Math.Round(number) == number && Math.Abs(number) < 1e15
                ? ((long)number).ToString(CultureInfo.InvariantCulture)
                : number.ToString("R", CultureInfo.InvariantCulture);
        }
        return node.ToJsonString();
    }

    [GeneratedRegex("^[A-Za-z_][A-Za-z0-9_]*$")]
    private static partial Regex IdentifierPattern();

    public static bool IsIdentifier(string name) => IdentifierPattern().IsMatch(name);

    public GuiForm() { }

    /// Reads the `layout` object of `gui_parse` / `gui_generate`.
    public GuiForm(JsonObject layout)
    {
        ClassName = layout.Str("class") ?? "App";
        Title = layout.Str("title") ?? ClassName;
        Width = layout.Double("width") ?? 480;
        Height = layout.Double("height") ?? 320;
        Resizable = layout.Bool("resizable") ?? true;
        Events = StringMap(layout.Obj("events"));
        var entries = layout.Objects("widgets").ToList();
        var uids = new Dictionary<string, int>();
        foreach (var entry in entries)
        {
            if (entry.Str("name") is not { } name) continue;
            uids[name] = NextUid;
            NextUid += 1;
        }
        foreach (var entry in entries)
        {
            if (entry.Str("name") is not { } name || entry.Str("type") is not { } type || !uids.TryGetValue(name, out var uid)) continue;
            double Number(string key) => entry.Double(key) ?? 0;
            var props = new Dictionary<string, string>();
            if (entry.Obj("props") is { } values)
            {
                foreach (var (key, value) in values) props[key] = Text(value);
            }
            int? parent = entry.Str("parent") is { } parentName && uids.TryGetValue(parentName, out var parentUid) ? parentUid : null;
            Widgets.Add(new GuiWidget(uid, name, type, new Rect(Number("x"), Number("y"), Math.Max(0, Number("width")), Math.Max(0, Number("height"))),
                                      entry.Str("anchors") ?? "LT", props, StringMap(entry.Obj("events")), parent, entry.Int("page") ?? 0)
            {
                Width = Number("width"), Height = Number("height"),
            });
        }
    }

    private static Dictionary<string, string> StringMap(JsonObject? data)
    {
        var result = new Dictionary<string, string>();
        if (data is null) return result;
        foreach (var (key, value) in data)
        {
            if (Json.AsString(value) is { } text) result[key] = text;
        }
        return result;
    }

    private static int Rounded(double value) => (int)Math.Round(value, MidpointRounding.AwayFromZero);

    private static JsonObject Sorted(IEnumerable<KeyValuePair<string, string>> entries)
    {
        var result = new JsonObject();
        foreach (var (key, value) in entries.OrderBy(pair => pair.Key, StringComparer.Ordinal)) result[key] = value;
        return result;
    }

    /// The layout object sent to `gui_generate` (keys sorted, so equal layouts give equal JSON).
    public JsonObject Layout
    {
        get
        {
            var names = Widgets.ToDictionary(widget => widget.Uid, widget => widget.Name);
            var widgets = new JsonArray();
            foreach (var widget in Widgets)
            {
                var entry = new JsonObject
                {
                    ["name"] = widget.Name, ["type"] = widget.Type, ["x"] = Rounded(widget.X), ["y"] = Rounded(widget.Y),
                    ["width"] = Rounded(widget.Width), ["height"] = Rounded(widget.Height), ["anchors"] = widget.Anchors,
                    ["props"] = Sorted(widget.Props), ["events"] = Sorted(widget.Events.Where(pair => pair.Value.Length > 0)),
                };
                if (widget.Parent is { } parent && names.TryGetValue(parent, out var name))
                {
                    entry["parent"] = name;
                    entry["page"] = widget.Page;
                }
                widgets.Add(entry);
            }
            return new JsonObject
            {
                ["version"] = 1, ["class"] = ClassName, ["title"] = Title, ["width"] = Rounded(Width), ["height"] = Rounded(Height),
                ["resizable"] = Resizable, ["events"] = Sorted(Events.Where(pair => pair.Value.Length > 0)), ["widgets"] = widgets,
            };
        }
    }

    public string LayoutJson => Layout.ToJsonString(Json.Compact);

    public GuiForm Clone()
    {
        var copy = new GuiForm
        {
            ClassName = ClassName, Title = Title, Width = Width, Height = Height, Resizable = Resizable,
            Events = new Dictionary<string, string>(Events), Widgets = Widgets.Select(widget => widget.Clone()).ToList(),
        };
        copy.NextUid = NextUid;
        return copy;
    }

    /// Value equality (the Swift struct is Equatable).
    public bool Same(GuiForm other) =>
        ClassName == other.ClassName && Title == other.Title && Width == other.Width && Height == other.Height
        && Resizable == other.Resizable && SameMap(Events, other.Events) && NextUid == other.NextUid
        && Widgets.Count == other.Widgets.Count && Widgets.Zip(other.Widgets).All(pair => pair.First.Same(pair.Second));

    public static bool SameMap(Dictionary<string, string> a, Dictionary<string, string> b) =>
        a.Count == b.Count && a.All(pair => b.TryGetValue(pair.Key, out var value) && value == pair.Value);

    public int MakeUid() => NextUid++;

    public GuiWidget? Widget(int uid) => Widgets.FirstOrDefault(widget => widget.Uid == uid);

    public int? Index(int uid)
    {
        var index = Widgets.FindIndex(widget => widget.Uid == uid);
        return index < 0 ? null : index;
    }

    public List<GuiWidget> Children(int? uid) => Widgets.Where(widget => widget.Parent == uid).ToList();

    /// `uid` and everything placed inside it.
    public HashSet<int> Subtree(int uid)
    {
        var result = new HashSet<int> { uid };
        var changed = true;
        while (changed)
        {
            changed = false;
            foreach (var widget in Widgets)
            {
                if (widget.Parent is { } parent && result.Contains(parent) && result.Add(widget.Uid)) changed = true;
            }
        }
        return result;
    }

    /// Every name the generated code uses (widgets, derived attributes, callbacks).
    public HashSet<string> UsedNames
    {
        get
        {
            var names = new HashSet<string>(Widgets.Select(widget => widget.Name));
            names.UnionWith(Widgets.SelectMany(widget => widget.Events.Values));
            names.UnionWith(Events.Values);
            return names;
        }
    }

    public string UniqueName(string prefix)
    {
        var used = UsedNames;
        var index = 1;
        while (used.Contains($"{prefix}{index}") || used.Contains($"{prefix}{index}_var")) index += 1;
        return $"{prefix}{index}";
    }

    /// Renames since `old`, matched by widget uid and event: what `gui_generate` needs to fix user code.
    public JsonObject Renames(GuiForm old)
    {
        var widgetRenames = new JsonObject();
        var callbackRenames = new JsonObject();
        var oldCallbacks = new HashSet<string>(old.Widgets.SelectMany(widget => widget.Events.Values).Concat(old.Events.Values));
        var newCallbacks = new HashSet<string>(Widgets.SelectMany(widget => widget.Events.Values).Concat(Events.Values));
        void Callback(string? before, string? after)
        {
            if (string.IsNullOrEmpty(before) || string.IsNullOrEmpty(after) || before == after || newCallbacks.Contains(before)
                || oldCallbacks.Contains(after)) return;
            callbackRenames[before] = after;
        }
        foreach (var widget in Widgets)
        {
            if (old.Widget(widget.Uid) is not { } previous) continue;
            if (previous.Name != widget.Name) widgetRenames[previous.Name] = widget.Name;
            foreach (var (name, callback) in widget.Events) Callback(previous.Events.GetValueOrDefault(name), callback);
        }
        foreach (var (name, callback) in Events) Callback(old.Events.GetValueOrDefault(name), callback);
        return new JsonObject { ["widgets"] = widgetRenames, ["callbacks"] = callbackRenames };
    }

    /// Comma-separated list items of a property.
    public static List<string> Items(string text) =>
        text.Split(',').Select(item => item.Trim()).Where(item => item.Length > 0).ToList();
}

/// Copied widgets as layout JSON. The system clipboard carries them in a private format; smoke runs keep them in the
/// process so they never touch the user's clipboard.
public static class GuiClipboard
{
    public const string Format = "PyCalcuraStudio.GuiFragment";
    public static bool UseSystem { get; set; } = true;
    private static string? local;

    public static bool HasContent
    {
        get
        {
            if (!UseSystem) return local is not null;
            try
            {
                return Windows.ApplicationModel.DataTransfer.Clipboard.GetContent().Contains(Format);
            }
            catch (Exception error) when (error is System.Runtime.InteropServices.COMException or UnauthorizedAccessException)
            {
                return local is not null;
            }
        }
    }

    public static void Set(string json)
    {
        local = json;
        if (!UseSystem) return;
        try
        {
            var package = new Windows.ApplicationModel.DataTransfer.DataPackage();
            package.SetData(Format, json);
            Windows.ApplicationModel.DataTransfer.Clipboard.SetContent(package);
        }
        catch (Exception error) when (error is System.Runtime.InteropServices.COMException or UnauthorizedAccessException) { }
    }

    public static async Task<string?> Get()
    {
        if (!UseSystem) return local;
        try
        {
            var view = Windows.ApplicationModel.DataTransfer.Clipboard.GetContent();
            return view.Contains(Format) && await view.GetDataAsync(Format) is string data ? data : null;
        }
        catch (Exception error) when (error is System.Runtime.InteropServices.COMException or UnauthorizedAccessException)
        {
            return local;
        }
    }

    public static JsonArray? Parse(string? text)
    {
        if (text is null) return null;
        try { return JsonNode.Parse(text) as JsonArray; }
        catch (JsonException) { return null; }
    }
}
