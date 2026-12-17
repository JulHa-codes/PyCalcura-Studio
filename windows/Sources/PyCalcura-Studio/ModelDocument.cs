using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;
using Windows.Foundation;

namespace PyCalcuraStudio;

/// One `<param name value>` entry of a block, in document order.
public sealed record ModelParam(string Name, string Value);

/// Block orientation (direction of signal flow through the block).
public enum ModelOrientation { Right, Down, Left, Up }

public static class ModelOrientations
{
    /// Rotate (Ctrl+R): right -> down -> left -> up -> right.
    public static ModelOrientation Rotated(this ModelOrientation value) => value switch
    {
        ModelOrientation.Right => ModelOrientation.Down,
        ModelOrientation.Down => ModelOrientation.Left,
        ModelOrientation.Left => ModelOrientation.Up,
        _ => ModelOrientation.Right,
    };

    /// Flip (Ctrl+Shift+I): right <-> left, up <-> down.
    public static ModelOrientation Flipped(this ModelOrientation value) => value switch
    {
        ModelOrientation.Right => ModelOrientation.Left,
        ModelOrientation.Left => ModelOrientation.Right,
        ModelOrientation.Up => ModelOrientation.Down,
        _ => ModelOrientation.Up,
    };

    public static bool IsVertical(this ModelOrientation value) => value is ModelOrientation.Up or ModelOrientation.Down;

    /// Unit vector of the signal flow (canvas coordinates, y down).
    public static (double Dx, double Dy) Vector(this ModelOrientation value) => value switch
    {
        ModelOrientation.Right => (1, 0),
        ModelOrientation.Left => (-1, 0),
        ModelOrientation.Down => (0, 1),
        _ => (0, -1),
    };

    public static string Raw(this ModelOrientation value) => value.ToString().ToLowerInvariant();

    public static ModelOrientation? Parse(string? text) => text switch
    {
        "right" => ModelOrientation.Right,
        "down" => ModelOrientation.Down,
        "left" => ModelOrientation.Left,
        "up" => ModelOrientation.Up,
        _ => null,
    };
}

/// A block of a block diagram (`<block>` in XML version 2). Layout uses canvas coordinates with the origin at the
/// top left.
public sealed class ModelBlock
{
    public string Id;
    public string Type;
    public double X, Y, Width, Height;
    public List<ModelParam> Params;
    public string? SampleTime;
    /// Inner system, only for `Submodel` blocks.
    public ModelSystem? System;
    /// Whether the document carried layout attributes for this block.
    public bool HasLayout;
    /// `orientation` attribute: null (= right), "right", "left", "up" or "down" (layout only).
    public string? Orientation;
    /// State chart, only for `StateMachine` blocks (MODELING.md M31, section 1).
    public ChartModel? Chart;
    /// Other child elements of `<block>` this editor does not know, kept as XML text.
    public List<string> Extras;

    public ModelBlock(string id, string type, double x = 0, double y = 0, double width = 0, double height = 0,
                      List<ModelParam>? parameters = null, string? sampleTime = null, ModelSystem? system = null,
                      bool hasLayout = true, string? orientation = null, ChartModel? chart = null, List<string>? extras = null)
    {
        Id = id;
        Type = type;
        X = x;
        Y = y;
        Width = width;
        Height = height;
        Params = parameters ?? [];
        SampleTime = sampleTime;
        System = system;
        HasLayout = hasLayout;
        Orientation = orientation;
        Chart = chart;
        Extras = extras ?? [];
    }

    /// Effective orientation (`right` when unset or unknown).
    public ModelOrientation Direction => ModelOrientations.Parse(Orientation ?? "right") ?? ModelOrientation.Right;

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

    public string? Param(string name) => Params.FirstOrDefault(param => param.Name == name)?.Value;

    /// Deep copy including an inner system.
    public ModelBlock Copy() => new(Id, Type, X, Y, Width, Height, [.. Params], SampleTime, System?.Copy(), HasLayout,
                                    Orientation, Chart?.Copy(), [.. Extras]);

    public void SetParam(string name, string? value)
    {
        var index = Params.FindIndex(param => param.Name == name);
        if (index >= 0)
        {
            if (value is not null) Params[index] = Params[index] with { Value = value };
            else Params.RemoveAt(index);
        }
        else if (value is not null)
        {
            Params.Add(new ModelParam(name, value));
        }
    }
}

/// A `<connect from output to input [name]>` line. Ports are 1-based; `name` labels the line (M31, section 5).
public sealed class ModelConnection(string from, int output, string to, int input, string? name = null, List<double>? route = null)
{
    public string From = from;
    public int Output = output;
    public string To = to;
    public int Input = input;
    public string? Name = name;
    /// Hand-adjusted course of the line (see `ModelLineRoute`); empty = automatic.
    public List<double> Route = route ?? [];

    public ModelConnection Copy() => new(From, Output, To, Input, Name, [.. Route]);
}

/// A hand-adjusted orthogonal line stores one coordinate per inner segment. The segments alternate between
/// horizontal and vertical, starting along the source port, so the line stays orthogonal when blocks move.
/// A horizontal segment stores its y, a vertical one its x; the first and last segment follow the ports.
public static class ModelLineRoute
{
    private static bool Horizontal(int segment, bool exitHorizontal) => segment % 2 == 0 ? exitHorizontal : !exitHorizontal;

    private static bool Same(double a, double b) => Math.Abs(a - b) < 0.01;

    /// Vertices of the stored route, null when it does not fit the port directions (after rotating a block).
    public static List<Point>? Points(IReadOnlyList<double> route, Point start, Point end, bool exitHorizontal, bool entryHorizontal)
    {
        var count = route.Count;
        if (count == 0 || Horizontal(count + 1, exitHorizontal) != entryHorizontal) return null;
        double Fixed(int segment)
        {
            if (segment == 0) return Horizontal(0, exitHorizontal) ? start.Y : start.X;
            if (segment == count + 1) return Horizontal(segment, exitHorizontal) ? end.Y : end.X;
            return route[segment - 1];
        }
        var result = new List<Point> { start };
        for (var segment = 0; segment <= count; segment++)
        {
            result.Add(Horizontal(segment, exitHorizontal)
                ? new Point(Fixed(segment + 1), Fixed(segment))
                : new Point(Fixed(segment), Fixed(segment + 1)));
        }
        result.Add(end);
        return result;
    }

    /// Removes repeated and collinear vertices.
    public static List<Point> Clean(IEnumerable<Point> points)
    {
        var result = new List<Point>();
        foreach (var point in points)
        {
            if (result.Count > 0 && Same(result[^1].X, point.X) && Same(result[^1].Y, point.Y)) continue;
            while (result.Count >= 2)
            {
                Point p = result[^2], q = result[^1];
                if (!((Same(p.X, q.X) && Same(q.X, point.X)) || (Same(p.Y, q.Y) && Same(q.Y, point.Y)))) break;
                result.RemoveAt(result.Count - 1);
            }
            if (result.Count > 0 && Same(result[^1].X, point.X) && Same(result[^1].Y, point.Y)) continue;
            result.Add(point);
        }
        return result;
    }

    /// Stored form of an orthogonal path; empty for a straight line.
    public static List<double> Route(IEnumerable<Point> points, bool exitHorizontal, bool entryHorizontal)
    {
        var path = Clean(points);
        if (path.Count <= 2) return [];
        if (Same(path[0].Y, path[1].Y) != exitHorizontal) path.Insert(0, path[0]);
        var last = path.Count - 1;
        if (Same(path[last - 1].Y, path[last].Y) != entryHorizontal) path.Add(path[last]);
        var result = new List<double>();
        for (var index = 1; index < path.Count - 2; index++)
        {
            result.Add(Horizontal(index, exitHorizontal) ? path[index].Y : path[index].X);
        }
        return result;
    }

    /// The path with segment `index` moved sideways to `value`. Moving a segment at a port adds a jog.
    public static List<Point> Moving(IReadOnlyList<Point> path, int index, double value)
    {
        Point a = path[index], b = path[index + 1];
        var isHorizontal = Same(a.Y, b.Y);
        Point Moved(Point point) => isHorizontal ? new Point(point.X, value) : new Point(value, point.Y);
        bool first = index == 0, last = index == path.Count - 2;
        var length = Math.Max(Math.Sqrt((b.X - a.X) * (b.X - a.X) + (b.Y - a.Y) * (b.Y - a.Y)), 0.01);
        var stub = Math.Min(14, length / (first && last ? 3 : 2));
        double stepX = (b.X - a.X) / length * stub, stepY = (b.Y - a.Y) / length * stub;
        List<Point> result;
        if (first)
        {
            var point = new Point(a.X + stepX, a.Y + stepY);
            result = [a, point, Moved(point)];
        }
        else
        {
            result = [.. path.Take(index), Moved(a)];
        }
        if (last)
        {
            var point = new Point(b.X - stepX, b.Y - stepY);
            result.AddRange([Moved(point), point, b]);
        }
        else
        {
            result.Add(Moved(b));
            result.AddRange(path.Skip(index + 2));
        }
        return result;
    }

    /// The stored route moved together with its blocks.
    public static List<double> Offset(IReadOnlyList<double> route, Point delta, bool exitHorizontal) =>
        [.. route.Select((value, index) => value + (Horizontal(index + 1, exitHorizontal) ? delta.Y : delta.X))];
}

/// Blocks and lines of one level (the model root or a submodel).
public sealed class ModelSystem(List<ModelBlock>? blocks = null, List<ModelConnection>? connections = null)
{
    public List<ModelBlock> Blocks = blocks ?? [];
    public List<ModelConnection> Connections = connections ?? [];

    public ModelBlock? Block(string id) => Blocks.FirstOrDefault(block => block.Id == id);

    public ModelSystem Copy() => new([.. Blocks.Select(block => block.Copy())], [.. Connections.Select(line => line.Copy())]);

    /// Copies the given blocks and the lines between them (a copy keeps inner lines only).
    public ModelSystem Fragment(ISet<string> ids) =>
        new([.. Blocks.Where(block => ids.Contains(block.Id)).Select(block => block.Copy())],
            [.. Connections.Where(line => ids.Contains(line.From) && ids.Contains(line.To)).Select(line => line.Copy())]);

    /// Inserts a copied fragment with fresh unique IDs, shifted by `offset`. Returns the new IDs. Input/Output
    /// blocks get the next free port number.
    public List<string> Paste(ModelSystem fragment, Point offset)
    {
        var renamed = new Dictionary<string, string>();
        var added = new List<string>();
        foreach (var original in fragment.Blocks)
        {
            var block = original.Copy();
            var id = block.Id;
            if (Block(id) is not null || renamed.ContainsValue(id))
            {
                var stem = id.TrimEnd("0123456789".ToCharArray());
                if (stem.Length == 0) stem = block.Type;
                id = UniqueId(stem, renamed.Values.ToHashSet());
            }
            renamed[block.Id] = id;
            block.Id = id;
            block.X = Math.Max(0, block.X + offset.X);
            block.Y = Math.Max(0, block.Y + offset.Y);
            block.HasLayout = true;
            if (block.Type is "Input" or "Output" && block.Param("port") is not null)
            {
                var used = Blocks.Where(item => item.Type == block.Type)
                    .Select(item => int.TryParse(item.Param("port"), out var port) ? port : (int?)null).OfType<int>().ToList();
                block.SetParam("port", ((used.Count == 0 ? 0 : used.Max()) + 1).ToString(CultureInfo.InvariantCulture));
            }
            Blocks.Add(block);
            added.Add(id);
        }
        foreach (var line in fragment.Connections)
        {
            if (!renamed.TryGetValue(line.From, out var from) || !renamed.TryGetValue(line.To, out var to)) continue;
            var vertical = fragment.Block(line.From)?.Direction.IsVertical() ?? false;
            Connections.Add(new ModelConnection(from, line.Output, to, line.Input, line.Name,
                                                ModelLineRoute.Offset(line.Route, offset, !vertical)));
        }
        return added;
    }

    /// Removes blocks and every line attached to them.
    public void Remove(ISet<string> ids)
    {
        Blocks.RemoveAll(block => ids.Contains(block.Id));
        Connections.RemoveAll(line => ids.Contains(line.From) || ids.Contains(line.To));
    }

    public void Rename(string old, string name)
    {
        if (Block(old) is { } block) block.Id = name;
        foreach (var line in Connections)
        {
            if (line.From == old) line.From = name;
            if (line.To == old) line.To = name;
        }
    }

    public string UniqueId(string stem, ISet<string>? excluding = null)
    {
        var text = new string(stem.Where(character => char.IsLetterOrDigit(character) || character == '_').ToArray());
        if (text.Length == 0 || char.IsDigit(text[0])) text = "b" + text;
        text = text[..1].ToLowerInvariant() + text[1..];
        var counter = 1;
        while (Block($"{text}{counter}") is not null || excluding?.Contains($"{text}{counter}") == true) counter++;
        return $"{text}{counter}";
    }
}

public sealed class ModelFormatError(string message) : Exception(message);

/// The model document: configuration plus the root system. Reads version 1 and 2 XML and always writes version 2
/// (MODELING.md).
public sealed partial class ModelDocument
{
    public static readonly string[] Solvers = ["ode4", "ode2", "ode1", "discrete"];

    /// A workspace variable name such as `u`, `data.input` (empty is allowed and means "none").
    public static bool IsWorkspaceName(string text) => text.Length == 0 || WorkspaceName().IsMatch(text);

    [GeneratedRegex(@"^[A-Za-z_][A-Za-z0-9_]*(\.[A-Za-z_][A-Za-z0-9_]*)*$")]
    private static partial Regex WorkspaceName();

    public string Name;
    public string Solver = "ode4";
    public string FixedStep = "0.01";
    public string StartTime = "0";
    public string StopTime = "10";
    /// Workspace variable ([t, u1, ..., un] or a struct with time and values) that drives the top-level Input blocks.
    public string ExternalInput = "";
    public ModelSystem Root;

    public ModelDocument(string name = "untitled", ModelSystem? root = null)
    {
        Name = name;
        Root = root ?? new ModelSystem();
    }

    public static bool IsIdentifier(string text) =>
        text.Length > 0 && (char.IsAsciiLetter(text[0]) || text[0] == '_')
        && text.All(character => char.IsAsciiLetterOrDigit(character) || character == '_');

    // MARK: Reading

    public static ModelDocument Read(string source)
    {
        XDocument xml;
        try
        {
            xml = XDocument.Parse(source.TrimStart('﻿'), LoadOptions.None);
        }
        catch (XmlException error)
        {
            throw new ModelFormatError($"The file is not well-formed XML: {error.Message}");
        }
        var element = xml.Root;
        if (element is null || element.Name.LocalName != "model")
        {
            throw new ModelFormatError("The file is not a PyCalcura Studio model (missing <model> root).");
        }
        var document = new ModelDocument();
        var raws = new Dictionary<XElement, string>();
        var chartElements = xml.Descendants("chart").ToList();
        if (ChartModel.RawElements(source) is { } found && found.Count == chartElements.Count)
        {
            for (var index = 0; index < found.Count; index++) raws[chartElements[index]] = found[index];
        }
        var version = (string?)element.Attribute("version") ?? "1";
        if ((string?)element.Attribute("name") is { Length: > 0 } name) document.Name = name;
        if (version == "1")
        {
            document.Solver = "discrete";
            document.FixedStep = "1";
            document.StopTime = "10";
        }
        else if (version != "2")
        {
            throw new ModelFormatError($"Unsupported model version {version}.");
        }
        if (element.Element("config") is { } config)
        {
            document.Solver = (string?)config.Attribute("solver") ?? document.Solver;
            document.FixedStep = (string?)config.Attribute("fixed_step") ?? document.FixedStep;
            document.StartTime = (string?)config.Attribute("start_time") ?? document.StartTime;
            document.StopTime = (string?)config.Attribute("stop_time") ?? document.StopTime;
            document.ExternalInput = (string?)config.Attribute("external_input") ?? document.ExternalInput;
        }
        document.Root = ReadSystem(element, version == "1", raws);
        return document;
    }

    public static ModelDocument ReadFile(string path) => Read(File.ReadAllText(path, Encoding.UTF8));

    public static double? Number(string? text) =>
        text is not null && double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var value)
        && double.IsFinite(value) ? value : null;

    private static int? Integer(string? text) =>
        text is not null && int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) ? value : null;

    private static ModelSystem ReadSystem(XElement element, bool legacy, Dictionary<XElement, string> raws)
    {
        var system = new ModelSystem();
        foreach (var blockElement in element.Element("blocks")?.Elements("block") ?? [])
        {
            var id = (string?)blockElement.Attribute("id");
            var type = (string?)blockElement.Attribute("type");
            if (id is null || type is null) throw new ModelFormatError("A <block> is missing its id or type.");
            double? Attribute(string name) => Number((string?)blockElement.Attribute(name));
            double? x = Attribute("x"), y = Attribute("y");
            var block = new ModelBlock(id, type, x ?? 0, y ?? 0, Attribute("width") ?? 0, Attribute("height") ?? 0,
                                       hasLayout: x is not null && y is not null)
            {
                SampleTime = (string?)blockElement.Attribute("sample_time"),
                Orientation = ((string?)blockElement.Attribute("orientation"))?.Trim(),
            };
            foreach (var item in blockElement.Elements())
            {
                var name = item.Name.LocalName;
                if (name == "chart" && block.Chart is null)
                {
                    block.Chart = ChartModel.Parse(item, raws.TryGetValue(item, out var raw) ? raw : item.ToString(SaveOptions.DisableFormatting));
                }
                else if (name is not ("param" or "system" or "chart"))
                {
                    block.Extras.Add(item.ToString(SaveOptions.DisableFormatting));
                }
            }
            if (type == "StateMachine" && block.Chart is null) block.Chart = new ChartModel();
            foreach (var param in blockElement.Elements("param"))
            {
                if ((string?)param.Attribute("name") is not { } name) continue;
                block.Params.Add(new ModelParam(name, (string?)param.Attribute("value") ?? ""));
            }
            if (legacy)
            {
                // Version 1 stores the single parameter as an attribute.
                foreach (var name in new[] { "value", "gain", "initial" })
                {
                    if ((string?)blockElement.Attribute(name) is { } value) block.Params.Add(new ModelParam(name, value));
                }
            }
            if (blockElement.Element("system") is { } inner) block.System = ReadSystem(inner, legacy, raws);
            system.Blocks.Add(block);
        }
        foreach (var connect in element.Element("connections")?.Elements("connect") ?? [])
        {
            var from = (string?)connect.Attribute("from");
            var to = (string?)connect.Attribute("to");
            if (from is null || to is null) throw new ModelFormatError("A <connect> is missing from or to.");
            var route = ((string?)connect.Attribute("route") ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries)
                .Select(Number).OfType<double>().ToList();
            system.Connections.Add(new ModelConnection(from, Integer((string?)connect.Attribute("output")) ?? 1, to,
                                                       Integer((string?)connect.Attribute("input")) ?? 1,
                                                       (string?)connect.Attribute("name"), route));
        }
        if (legacy)
        {
            // Version 1 Sum blocks add every connected input.
            foreach (var block in system.Blocks.Where(block => block.Type == "Sum" && block.Param("signs") is null))
            {
                var inputs = system.Connections.Where(line => line.To == block.Id).Select(line => line.Input).ToList();
                var count = inputs.Count == 0 ? 2 : inputs.Max();
                block.SetParam("signs", new string('+', Math.Max(count, 1)));
            }
        }
        return system;
    }

    // MARK: Clipboard

    /// XML fragment for the clipboard: a version 2 model holding only the copied blocks.
    public static string FragmentXml(ModelSystem fragment) => new ModelDocument("clipboard", fragment).XmlString();

    public static ModelSystem? Fragment(string text)
    {
        try { return Read(text).Root; }
        catch (ModelFormatError) { return null; }
    }

    // MARK: Writing

    public string XmlString()
    {
        var lines = new List<string> { "<?xml version=\"1.0\" encoding=\"UTF-8\"?>" };
        var nameAttribute = IsIdentifier(Name) ? $" name=\"{Escape(Name)}\"" : "";
        lines.Add($"<model version=\"2\"{nameAttribute}>");
        var external = ExternalInput.Length == 0 ? "" : $" external_input=\"{Escape(ExternalInput)}\"";
        lines.Add($"  <config solver=\"{Escape(Solver)}\" fixed_step=\"{Escape(FixedStep)}\" "
                  + $"start_time=\"{Escape(StartTime)}\" stop_time=\"{Escape(StopTime)}\"{external}/>");
        Write(Root, "  ", lines);
        lines.Add("</model>");
        return string.Join("\n", lines) + "\n";
    }

    private static void Write(ModelSystem system, string indent, List<string> lines)
    {
        lines.Add($"{indent}<blocks>");
        foreach (var block in system.Blocks)
        {
            var head = $"{indent}  <block id=\"{Escape(block.Id)}\" type=\"{Escape(block.Type)}\""
                       + $" x=\"{Format(block.X)}\" y=\"{Format(block.Y)}\""
                       + $" width=\"{Format(block.Width)}\" height=\"{Format(block.Height)}\"";
            if (block.SampleTime is { Length: > 0 } sample) head += $" sample_time=\"{Escape(sample)}\"";
            if (block.Orientation is { Length: > 0 } orientation && orientation != "right") head += $" orientation=\"{Escape(orientation)}\"";
            if (block.Params.Count == 0 && block.System is null && block.Chart is null && block.Extras.Count == 0)
            {
                lines.Add(head + "/>");
                continue;
            }
            lines.Add(head + ">");
            foreach (var param in block.Params)
            {
                lines.Add($"{indent}    <param name=\"{Escape(param.Name)}\" value=\"{Escape(param.Value)}\"/>");
            }
            if (block.System is { } inner)
            {
                lines.Add($"{indent}    <system>");
                Write(inner, indent + "      ", lines);
                lines.Add($"{indent}    </system>");
            }
            if (block.Chart is { } chart) lines.AddRange(chart.XmlLines(indent + "    "));
            foreach (var extra in block.Extras) lines.Add($"{indent}    {extra}");
            lines.Add($"{indent}  </block>");
        }
        lines.Add($"{indent}</blocks>");
        if (system.Connections.Count == 0)
        {
            lines.Add($"{indent}<connections/>");
            return;
        }
        lines.Add($"{indent}<connections>");
        foreach (var line in system.Connections)
        {
            var text = $"{indent}  <connect from=\"{Escape(line.From)}\"";
            if (line.Output != 1) text += $" output=\"{line.Output}\"";
            text += $" to=\"{Escape(line.To)}\" input=\"{line.Input}\"";
            if (line.Name is { } name) text += $" name=\"{Escape(name)}\"";
            if (line.Route.Count > 0) text += $" route=\"{string.Join(" ", line.Route.Select(Format))}\"";
            lines.Add(text + "/>");
        }
        lines.Add($"{indent}</connections>");
    }

    public static string Format(double value)
    {
        if (!double.IsFinite(value)) return "0";
        var rounded = Math.Round(value * 100, MidpointRounding.AwayFromZero) / 100;
        if (rounded == Math.Round(rounded) && Math.Abs(rounded) < 1e15) return ((long)rounded).ToString(CultureInfo.InvariantCulture);
        return rounded.ToString(CultureInfo.InvariantCulture);
    }

    public static string Escape(string text)
    {
        var result = new StringBuilder(text.Length);
        foreach (var character in text)
        {
            result.Append(character switch
            {
                '&' => "&amp;",
                '<' => "&lt;",
                '>' => "&gt;",
                '"' => "&quot;",
                '\n' => "&#10;",
                '\t' => "&#9;",
                _ => character.ToString(),
            });
        }
        return result.ToString();
    }

    // MARK: Layout

    /// Gives sizes to blocks without one and places blocks that had no layout in columns by signal depth.
    public void PrepareLayout(ModelLibrary library) => Prepare(Root, library);

    private static void Prepare(ModelSystem system, ModelLibrary library)
    {
        foreach (var block in system.Blocks)
        {
            if (block.System is { } inner) Prepare(inner, library);
            var size = library.DefaultSize(block);
            if (block.Width <= 0) block.Width = size.Width;
            if (block.Height <= 0) block.Height = size.Height;
        }
        var unplaced = system.Blocks.Where(block => !block.HasLayout).ToList();
        if (unplaced.Count == 0) return;
        // Breadth-first depth from blocks without inputs; feedback edges do not push blocks further right.
        var depth = new Dictionary<string, int>();
        var targets = system.Connections.Select(line => line.To).ToHashSet();
        var queue = system.Blocks.Select(block => block.Id).Where(id => !targets.Contains(id)).ToList();
        if (queue.Count == 0 && system.Blocks.Count > 0) queue = [system.Blocks[0].Id];
        foreach (var id in queue) depth[id] = 0;
        for (var head = 0; head < queue.Count; head++)
        {
            var id = queue[head];
            foreach (var line in system.Connections.Where(line => line.From == id && !depth.ContainsKey(line.To)))
            {
                depth[line.To] = depth.GetValueOrDefault(id) + 1;
                queue.Add(line.To);
            }
        }
        var placed = system.Blocks.Where(block => block.HasLayout).Select(block => block.Y + block.Height).ToList();
        var placedBottom = placed.Count == 0 ? 0 : placed.Max();
        var rows = new Dictionary<int, double>();
        foreach (var block in unplaced)
        {
            var column = depth.GetValueOrDefault(block.Id);
            var top = rows.TryGetValue(column, out var row) ? row : placedBottom > 0 ? placedBottom + 40 : 40;
            block.X = 40 + column * 140;
            block.Y = top;
            rows[column] = top + block.Height + 40;
            block.HasLayout = true;
        }
    }
}

/// Condition of a declarative port rule (`model_api` port rule grammar).
public sealed class ModelPortCondition
{
    private enum Test { In, NotIn, Empty }

    private readonly string param;
    private readonly Test test;
    private readonly List<string> values = [];

    private ModelPortCondition(string param, Test test, List<string> values)
    {
        this.param = param;
        this.test = test;
        this.values = values;
    }

    public static ModelPortCondition? From(JsonNode? json)
    {
        if (json is not JsonObject fields || fields.Str("param") is not { } param) return null;
        if (fields["in"] is JsonArray) return new ModelPortCondition(param, Test.In, fields.Strings("in"));
        if (fields["not_in"] is JsonArray) return new ModelPortCondition(param, Test.NotIn, fields.Strings("not_in"));
        if (fields.ContainsKey("empty")) return new ModelPortCondition(param, Test.Empty, []);
        return null;
    }

    public bool Holds(Func<string, string> value)
    {
        var text = value(param);
        return test switch
        {
            Test.In => values.Contains(text),
            Test.NotIn => !values.Contains(text),
            _ => ModelPortExpr.VectorLength(text) == 0,
        };
    }
}

/// Port count expression of a declarative port rule, as sent by the worker in `model_library` (`port_rule`).
/// Mirrors `model_api.evaluate_port_rule`: integer, {param}, {length}, {sum}, {if, then, else}, {blocks}.
public abstract class ModelPortExpr
{
    public abstract int Evaluate(Func<string, string> value, IReadOnlyList<string> inner);

    private sealed class Constant(int number) : ModelPortExpr
    {
        public override int Evaluate(Func<string, string> value, IReadOnlyList<string> inner) => number;
    }

    private sealed class Param(string name) : ModelPortExpr
    {
        public override int Evaluate(Func<string, string> value, IReadOnlyList<string> inner)
        {
            var number = ModelDocument.Number(value(name)) ?? 0;
            return (int)Math.Clamp(Math.Truncate(number), int.MinValue, int.MaxValue);
        }
    }

    private sealed class Length(string name) : ModelPortExpr
    {
        public override int Evaluate(Func<string, string> value, IReadOnlyList<string> inner)
        {
            var text = value(name);
            if (text.StartsWith('[')) return VectorLength(text);
            return text.All(character => "+-*/".Contains(character)) ? text.Length : 1;
        }
    }

    private sealed class Sum(List<ModelPortExpr> terms) : ModelPortExpr
    {
        public override int Evaluate(Func<string, string> value, IReadOnlyList<string> inner) =>
            terms.Sum(term => term.Evaluate(value, inner));
    }

    private sealed class Choice(ModelPortCondition condition, ModelPortExpr then, ModelPortExpr otherwise) : ModelPortExpr
    {
        public override int Evaluate(Func<string, string> value, IReadOnlyList<string> inner) =>
            (condition.Holds(value) ? then : otherwise).Evaluate(value, inner);
    }

    private sealed class Blocks(List<string> kinds) : ModelPortExpr
    {
        public override int Evaluate(Func<string, string> value, IReadOnlyList<string> inner) => inner.Count(kinds.Contains);
    }

    public static ModelPortExpr? From(JsonNode? json)
    {
        if (Json.AsDouble(json) is { } number) return new Constant((int)Math.Clamp(Math.Truncate(number), int.MinValue, int.MaxValue));
        if (json is not JsonObject fields) return null;
        if (fields.Str("param") is { } param) return new Param(param);
        if (fields.Str("length") is { } length) return new Length(length);
        if (fields["sum"] is JsonArray items)
        {
            var terms = items.Select(From).ToList();
            return terms.All(term => term is not null) ? new Sum(terms!) : null;
        }
        if (ModelPortCondition.From(fields["if"]) is { } condition && From(fields["then"]) is { } then
            && From(fields["else"]) is { } otherwise) return new Choice(condition, then, otherwise);
        if (fields["blocks"] is JsonArray) return new Blocks(fields.Strings("blocks"));
        return null;
    }

    /// Element count of a vector literal (`[]` -> 0, `[1 2 3]` -> 3, a scalar -> 1, blank -> 0).
    public static int VectorLength(string text)
    {
        var trimmed = text.Trim();
        if (!(trimmed.StartsWith('[') && trimmed.EndsWith(']') && trimmed.Length >= 2)) return trimmed.Length == 0 ? 0 : 1;
        return trimmed[1..^1].Split([' ', ',', ';', '\n', '\t'], StringSplitOptions.RemoveEmptyEntries).Length;
    }
}

public sealed record ModelPortRule(ModelPortExpr Inputs, ModelPortExpr Outputs)
{
    public static ModelPortRule? From(JsonNode? json) =>
        json is JsonObject fields && ModelPortExpr.From(fields["inputs"]) is { } inputs && ModelPortExpr.From(fields["outputs"]) is { } outputs
            ? new ModelPortRule(inputs, outputs) : null;
}

/// Block library entry, as returned by the worker method `model_library`.
public sealed record ModelBlockSpec(string Type, string Category, IReadOnlyList<(string Name, string Value)> Params, int Inputs,
                                    int Outputs, string Description = "", ModelPortRule? PortRule = null);

/// Block library. Port counts come from the worker's declarative `port_rule` of each block, so new blocks need no
/// editor code; `FallbackRules` only covers the core blocks until the worker has answered.
public sealed class ModelLibrary(List<ModelBlockSpec> blocks, bool fromWorker)
{
    public List<ModelBlockSpec> Blocks { get; } = blocks;
    public bool FromWorker { get; } = fromWorker;

    public List<string> Categories => [.. Blocks.Select(block => block.Category).Distinct()];

    public ModelBlockSpec? Spec(string type) => Blocks.FirstOrDefault(block => block.Type == type);

    public static ModelLibrary? From(JsonObject result)
    {
        if (result.Arr("blocks") is not { } entries) return null;
        var blocks = new List<ModelBlockSpec>();
        foreach (var entry in entries.OfType<JsonObject>())
        {
            if (entry.Str("type") is not { } type) continue;
            var parameters = new List<(string, string)>();
            foreach (var item in entry.Arr("params") ?? [])
            {
                if (item is JsonObject fields && fields.Str("name") is { } name) parameters.Add((name, fields.Str("default") ?? ""));
                else if (item is JsonArray pair && pair.Count > 0 && Json.AsString(pair[0]) is { } first)
                {
                    parameters.Add((first, pair.Count > 1 ? Json.AsString(pair[1]) ?? "" : ""));
                }
            }
            blocks.Add(new ModelBlockSpec(type, entry.Str("category") ?? "Other", parameters, entry.Int("inputs") ?? 1,
                                          entry.Int("outputs") ?? 1, entry.Str("description") ?? "",
                                          ModelPortRule.From(entry["port_rule"])));
        }
        return new ModelLibrary(blocks, true);
    }

    /// Port counts for a block: the library's port rule, else the fallback rule, else the declared counts.
    public (int Inputs, int Outputs) Ports(ModelBlock block)
    {
        var spec = Spec(block.Type);
        string Value(string name) =>
            (block.Param(name) ?? spec?.Params.FirstOrDefault(param => param.Name == name).Value ?? "").Trim();
        if (block.Type == "StateMachine")
        {
            // Ports come from the chart's input and output data (M31, section 2); the worker sends no rule.
            return (block.Chart ?? new ChartModel()).Ports(Value("state_output") == "on");
        }
        var inner = block.System?.Blocks.Select(item => item.Type).ToList() ?? [];
        if ((spec?.PortRule ?? FallbackRules.GetValueOrDefault(block.Type)) is { } rule)
        {
            return (Math.Max(0, rule.Inputs.Evaluate(Value, inner)), Math.Max(0, rule.Outputs.Evaluate(Value, inner)));
        }
        if (block.System is { } system) return SubsystemPorts(system);
        int inputs = spec?.Inputs ?? 1, outputs = spec?.Outputs ?? 1;
        return (inputs < 0 ? 1 : inputs, outputs < 0 ? 1 : outputs);
    }

    /// Ports of a submodel: data inputs, then enable and trigger inputs (MODELING.md M30, section 4).
    public static (int Inputs, int Outputs) SubsystemPorts(ModelSystem inner)
    {
        var data = inner.Blocks.Count(block => block.Type == "Input");
        var enable = inner.Blocks.Any(block => block.Type == "EnableInput") ? 1 : 0;
        var trigger = inner.Blocks.Any(block => block.Type == "TriggerInput") ? 1 : 0;
        return (data + enable + trigger, inner.Blocks.Count(block => block.Type == "Output"));
    }

    /// Port rules of the core variable-port blocks in the worker's JSON form, used until `model_library` arrives (or
    /// for an old worker without `port_rule`). New blocks need no entry here.
    public static readonly Dictionary<string, ModelPortRule> FallbackRules = LoadFallbackRules();

    private static Dictionary<string, ModelPortRule> LoadFallbackRules()
    {
        const string json = """
        {"Sum": {"inputs": {"length": "signs"}, "outputs": 1},
         "Product": {"inputs": {"length": "ops"}, "outputs": 1},
         "Extremum": {"inputs": {"param": "inputs"}, "outputs": 1},
         "VectorJoin": {"inputs": {"param": "inputs"}, "outputs": 1},
         "SignalPlot": {"inputs": {"param": "inputs"}, "outputs": 0},
         "LogicGate": {"inputs": {"if": {"param": "operator", "in": ["NOT"]}, "then": 1,
                                        "else": {"param": "inputs"}}, "outputs": 1},
         "Integrator": {"inputs": {"sum": [1, {"if": {"param": "reset", "not_in": ["none", ""]}, "then": 1, "else": 0},
                                           {"if": {"param": "initial_source", "in": ["external"]}, "then": 1, "else": 0}]},
                        "outputs": 1},
         "DiscreteIntegrator": {"inputs": {"sum": [1, {"if": {"param": "reset", "not_in": ["none", ""]}, "then": 1,
                                                   "else": 0},
                                                   {"if": {"param": "initial_source", "in": ["external"]}, "then": 1,
                                                    "else": 0}]}, "outputs": 1},
         "VectorSplit": {"inputs": 1, "outputs": {"if": {"param": "widths", "empty": true}, "then": {"param": "outputs"},
                                            "else": {"length": "widths"}}},
         "Submodel": {"inputs": {"blocks": ["Input", "EnableInput", "TriggerInput"]}, "outputs": {"blocks": ["Output"]}}}
        """;
        var result = new Dictionary<string, ModelPortRule>();
        if (JsonNode.Parse(json) is not JsonObject table) return result;
        foreach (var (type, value) in table)
        {
            if (ModelPortRule.From(value) is { } rule) result[type] = rule;
        }
        return result;
    }

    /// Default size; for up/down orientation the port axis is horizontal, so width and height swap.
    public Size DefaultSize(ModelBlock block)
    {
        var size = HorizontalSize(block);
        return block.Direction.IsVertical() ? new Size(size.Height, size.Width) : size;
    }

    private Size HorizontalSize(ModelBlock block)
    {
        var (inputs, outputs) = Ports(block);
        double ports = Math.Max(inputs, outputs);
        return block.Type switch
        {
            "Input" or "Output" => new Size(44, 28),
            "VectorJoin" or "VectorSplit" => new Size(10, Math.Max(60, ports * 20 + 10)),
            "Sum" => new Size(40, Math.Max(40, ports * 18 + 4)),
            "Submodel" => new Size(100, Math.Max(60, ports * 20 + 10)),
            "StateMachine" => new Size(120, Math.Max(80, ports * 20 + 10)),
            _ => new Size(70, Math.Max(44, ports * 18 + 8)),
        };
    }

    /// Initial parameter values for a newly inserted block.
    public List<ModelParam> InitialParams(string type, ModelSystem system)
    {
        var fallbacks = new Dictionary<string, string>
        {
            ["value"] = "1", ["gain"] = "1", ["bias"] = "0", ["A"] = "-1", ["B"] = "1", ["C"] = "1", ["D"] = "0",
            ["numerator"] = "[1]", ["denominator"] = "[1 -0.5]", ["name"] = "simout",
        };
        var result = new List<ModelParam>();
        foreach (var (name, defaultValue) in Spec(type)?.Params ?? [])
        {
            if (name == "port" && type is "Input" or "Output")
            {
                var count = system.Blocks.Count(block => block.Type == type);
                result.Add(new ModelParam(name, (count + 1).ToString(CultureInfo.InvariantCulture)));
                continue;
            }
            var value = defaultValue.Length == 0 ? fallbacks.GetValueOrDefault(name, "") : defaultValue;
            if (value.Length > 0) result.Add(new ModelParam(name, value));
        }
        return result;
    }

    /// Minimal startup library, used only until the worker answers `model_library` (the worker library is
    /// authoritative and complete; this table is not extended for new blocks).
    public static readonly ModelLibrary Builtin = LoadBuiltin();

    private static ModelLibrary LoadBuiltin()
    {
        (string, string, string, int, int)[] table =
        [
            ("Generators", "Constant", "value", 0, 1),
            ("Generators", "Step", "time=1,before=0,after=1", 0, 1),
            ("Generators", "Ramp", "slope=1,start=0,initial=0", 0, 1),
            ("Generators", "Sine", "amplitude=1,bias=0,frequency=1,phase=0", 0, 1),
            ("Generators", "Pulse", "amplitude=1,period=1,width=50,delay=0", 0, 1),
            ("Generators", "Clock", "", 0, 1),
            ("Generators", "Input", "port", 0, 1),
            ("Arithmetic", "Gain", "gain", 1, 1),
            ("Arithmetic", "Sum", "signs=++", -1, 1),
            ("Arithmetic", "Product", "ops=**", -1, 1),
            ("Arithmetic", "Abs", "", 1, 1),
            ("Arithmetic", "Sign", "", 1, 1),
            ("Arithmetic", "Bias", "bias", 1, 1),
            ("Arithmetic", "ElementaryFunction", "function=exp", 1, 1),
            ("Arithmetic", "TrigFunction", "function=sin", 1, 1),
            ("Arithmetic", "Extremum", "function=min,inputs=2", -1, 1),
            ("Nonlinearities", "Saturation", "upper=0.5,lower=-0.5", 1, 1),
            ("Nonlinearities", "DeadZone", "start=-0.5,end=0.5", 1, 1),
            ("Nonlinearities", "RateLimiter", "rising=1,falling=-1", 1, 1),
            ("Nonlinearities", "Relay", "on_point=eps,off_point=eps,on_value=1,off_value=0", 1, 1),
            ("Comparisons", "Compare", "operator=>=", 2, 1),
            ("Comparisons", "LogicGate", "operator=AND,inputs=2", -1, 1),
            ("Comparisons", "Switch", "threshold=0,criteria=u2>=Threshold", 3, 1),
            ("Continuous-Time", "Integrator", "initial=0,upper=inf,lower=-inf", 1, 1),
            ("Continuous-Time", "Derivative", "", 1, 1),
            ("Continuous-Time", "TransferFunction", "numerator=[1],denominator=[1 1]", 1, 1),
            ("Continuous-Time", "StateSpace", "A,B,C,D,initial=0", 1, 1),
            ("Continuous-Time", "TransportDelay", "delay=1,initial=0", 1, 1),
            ("Discrete-Time", "SampleDelay", "initial=0", 1, 1),
            ("Discrete-Time", "SampleHold", "", 1, 1),
            ("Discrete-Time", "DiscreteIntegrator", "gain=1,initial=0,method=ForwardEuler", 1, 1),
            ("Discrete-Time", "DiscreteTransferFunction", "numerator,denominator", 1, 1),
            ("Discrete-Time", "DiscreteFilter", "numerator,denominator", 1, 1),
            ("Discrete-Time", "DiscreteStateSpace", "A,B,C,D,initial=0", 1, 1),
            ("Discrete-Time", "Memory", "initial=0", 1, 1),
            ("Wiring", "VectorJoin", "inputs=2", -1, 1),
            ("Wiring", "VectorSplit", "outputs=2,widths=", 1, -1),
            ("Wiring", "Selector", "indices=[1]", 1, 1),
            ("Wiring", "TagSend", "tag=A,visibility=local", 1, 0),
            ("Wiring", "TagReceive", "tag=A", 0, 1),
            ("Generators", "Zero", "", 0, 1),
            ("Outputs", "Output", "port", 1, 0),
            ("Outputs", "VariableSink", "name", 1, 0),
            ("Outputs", "SignalPlot", "inputs=1", -1, 0),
            ("Outputs", "Discard", "", 1, 0),
            ("Hierarchy", "Submodel", "", 0, 0),
        ];
        return new ModelLibrary([.. table.Select(entry =>
        {
            var (category, type, parameters, inputs, outputs) = entry;
            var fields = parameters.Length == 0 ? [] : parameters.Split(',').Select(field =>
            {
                var parts = field.Split('=', 2);
                return (parts[0], parts.Length > 1 ? parts[1] : "");
            }).ToList();
            return new ModelBlockSpec(type, category, fields, inputs, outputs);
        })], false);
    }
}
