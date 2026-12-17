using System.Globalization;
using System.Text.Json.Nodes;
using Windows.Foundation;

namespace PyCalcuraStudio;

// Network Lab document model (STUDIO.md, "Network spec"; the counterpart of NetworkDocument.swift): the spec dictionary
// with a typed graph, JSON snapshots for undo and redo, unique node ids and names, graph edits with validation and the
// automatic layout. The `nn_check` result types (NetworkNodeInfo, NetworkCheck) are here too.

// MARK: - Layer catalog

/// One layer type of `nn_library` (`nn_layers.catalog()`).
public sealed class NetworkLayerSpec
{
    /// `inputs` value meaning "several incoming edges" (merge layers).
    public const int Many = -1;

    public string Type { get; }
    public string Label { get; }
    public string Category { get; }
    public string Symbol { get; }
    /// 0, 1 or `Many`.
    public int Inputs { get; }
    /// 0 or 1.
    public int Outputs { get; }
    public IReadOnlyList<JsonObject> Props { get; }
    public string Help { get; }

    public NetworkLayerSpec(string type, string label, string category, string symbol, int inputs, int outputs,
                            IReadOnlyList<JsonObject>? props = null, string help = "")
    {
        Type = type;
        Label = label;
        Category = category;
        Symbol = symbol;
        Inputs = inputs;
        Outputs = outputs;
        Props = props ?? [];
        Help = help;
    }

    public static NetworkLayerSpec? From(JsonObject entry)
    {
        if (entry.Str("type") is not { } type) return null;
        var inputs = entry.Str("inputs") == "many" ? Many : entry.Int("inputs") ?? 1;
        return new NetworkLayerSpec(type, entry.Str("label") ?? type, entry.Str("category") ?? "Other", entry.Str("symbol") ?? "square",
                                    inputs, entry.Int("outputs") ?? 1,
                                    [.. entry.Objects("props").Select(prop => (JsonObject)prop.DeepClone())], entry.Str("help") ?? "");
    }

    public bool AcceptsMany => Inputs == Many;
    public bool HasInput => Inputs != 0;
    public bool HasOutput => Outputs != 0;
    public bool IsInput => Inputs == 0;
    public bool IsHead => Outputs == 0;

    /// Default property values from the schema.
    public Dictionary<string, JsonNode?> Defaults
    {
        get
        {
            var values = new Dictionary<string, JsonNode?>();
            foreach (var prop in Props)
            {
                if (prop.Str("name") is not { } name) continue;
                values[name] = NetworkDocument.NormalizedValue(prop["default"]?.DeepClone(), prop.Str("kind"));
            }
            return values;
        }
    }

    public JsonObject? Prop(string name) => Props.FirstOrDefault(prop => prop.Str("name") == name);
}

/// The layer library: catalog entries in category order, plus the optimizer, schedule and activation names.
public sealed class NetworkLayerCatalog
{
    public IReadOnlyList<NetworkLayerSpec> Layers { get; }
    public IReadOnlyList<string> Optimizers { get; }
    public IReadOnlyList<string> Schedules { get; }
    public IReadOnlyList<string> Activations { get; }
    /// Whether the catalog came from the worker (`nn_library`), not the built-in fallback.
    public bool Loaded { get; }

    public NetworkLayerCatalog(IReadOnlyList<NetworkLayerSpec> layers, IReadOnlyList<string> optimizers, IReadOnlyList<string> schedules,
                               IReadOnlyList<string> activations, bool loaded)
    {
        Layers = layers;
        Optimizers = optimizers;
        Schedules = schedules;
        Activations = activations;
        Loaded = loaded;
    }

    /// Reads an `nn_library` result; null when it holds no layers.
    public static NetworkLayerCatalog? From(JsonObject result)
    {
        var layers = result.Objects("layers").Select(NetworkLayerSpec.From).OfType<NetworkLayerSpec>().ToList();
        if (layers.Count == 0) return null;
        List<string> Names(string key, IReadOnlyList<string> fallback)
        {
            var values = (result.Arr(key) ?? []).Select(item => Json.AsString(item) ?? (item as JsonObject).Str("id") ?? (item as JsonObject).Str("name"))
                .OfType<string>().ToList();
            return values.Count == 0 ? [.. fallback] : values;
        }
        return new NetworkLayerCatalog(layers, Names("optimizers", Builtin.Optimizers), Names("schedules", Builtin.Schedules),
                                       Names("activations", Builtin.Activations), true);
    }

    public IReadOnlyList<string> Categories
    {
        get
        {
            var seen = new List<string>();
            foreach (var layer in Layers) if (!seen.Contains(layer.Category)) seen.Add(layer.Category);
            return seen;
        }
    }

    public NetworkLayerSpec? Spec(string type) =>
        Layers.FirstOrDefault(layer => layer.Type == type) ?? Builtin.Layers.FirstOrDefault(layer => layer.Type == type);

    /// Ports of a type; unknown types have one input and one output.
    public (int Inputs, int Outputs) Ports(string type) => Spec(type) is { } spec ? (spec.Inputs, spec.Outputs) : (1, 1);

    /// Structure of the catalog without property schemas, used until `nn_library` answers.
    public static NetworkLayerCatalog Builtin { get; } = MakeBuiltin();

    private static NetworkLayerCatalog MakeBuiltin()
    {
        (string Type, string Label, string Category, string Symbol, int Inputs, int Outputs)[] table =
        [
            ("FeatureInput", "Feature input", "Inputs", "tablecells", 0, 1),
            ("SequenceInput", "Sequence input", "Inputs", "waveform.path", 0, 1),
            ("TokenInput", "Token input", "Inputs", "textformat.abc", 0, 1),
            ("Dense", "Dense", "Core", "circle.grid.3x3", 1, 1),
            ("Dropout", "Dropout", "Core", "circle.dotted", 1, 1),
            ("Activation", "Activation", "Core", "function", 1, 1),
            ("Flatten", "Flatten", "Core", "rectangle.compress.vertical", 1, 1),
            ("Reshape", "Reshape", "Core", "square.resize", 1, 1),
            ("BatchNorm", "Batch normalization", "Normalization", "slider.horizontal.3", 1, 1),
            ("LayerNorm", "Layer normalization", "Normalization", "slider.vertical.3", 1, 1),
            ("Conv1D", "Convolution 1-D", "Convolution", "square.stack.3d.up", 1, 1),
            ("MaxPool1D", "Max pooling 1-D", "Convolution", "arrow.down.to.line.compact", 1, 1),
            ("AvgPool1D", "Average pooling 1-D", "Convolution", "equal.square", 1, 1),
            ("GlobalAvgPool1D", "Global average pooling", "Convolution", "sum", 1, 1),
            ("GlobalMaxPool1D", "Global max pooling", "Convolution", "chart.bar.xaxis", 1, 1),
            ("LSTM", "LSTM", "Recurrent", "memorychip", 1, 1),
            ("GRU", "GRU", "Recurrent", "cpu", 1, 1),
            ("SimpleRNN", "Simple recurrent", "Recurrent", "arrow.triangle.2.circlepath", 1, 1),
            ("Embedding", "Embedding", "Sequence", "character.book.closed", 1, 1),
            ("PositionalEncoding", "Positional encoding", "Sequence", "waveform", 1, 1),
            ("MultiHeadAttention", "Multi-head attention", "Sequence", "eye", 1, 1),
            ("LastStep", "Last step", "Sequence", "forward.end", 1, 1),
            ("Add", "Add", "Merge", "plus.circle", NetworkLayerSpec.Many, 1),
            ("Multiply", "Multiply", "Merge", "multiply.circle", NetworkLayerSpec.Many, 1),
            ("Concatenate", "Concatenate", "Merge", "arrow.triangle.merge", NetworkLayerSpec.Many, 1),
            ("RegressionHead", "Regression output", "Outputs", "chart.xyaxis.line", 1, 0),
            ("ClassificationHead", "Classification output", "Outputs", "square.grid.3x3.topleft.filled", 1, 0),
        ];
        return new NetworkLayerCatalog([.. table.Select(row => new NetworkLayerSpec(row.Type, row.Label, row.Category, row.Symbol, row.Inputs, row.Outputs))],
                                       ["adam", "adamw", "sgd", "rmsprop", "lbfgs"],
                                       ["constant", "step", "exponential", "cosine", "plateau"],
                                       ["linear", "relu", "leaky_relu", "elu", "gelu", "silu", "tanh", "sigmoid", "softplus", "softmax"], false);
    }
}

/// Segoe Fluent Icons glyphs of the layer types (the SF Symbols of the catalog on macOS).
public static class NetworkGlyphs
{
    public const string Architecture = "";
    public const string Library = "";
    public const string Inspector = "";
    public const string Connection = "";
    public const string ZoomIn = "";
    public const string ZoomOut = "";
    public const string Fit = "";
    public const string Arrange = "";

    public static string For(string type, string category) => type switch
    {
        "FeatureInput" => "",
        "SequenceInput" => "",
        "TokenInput" => "",
        "Dense" => "",
        "Activation" => "",
        "Dropout" => "",
        "BatchNorm" or "LayerNorm" => "",
        "LSTM" or "GRU" or "SimpleRNN" => "",
        "MultiHeadAttention" => "",
        "GlobalAvgPool1D" => "",
        "Add" => "",
        "Multiply" => "",
        "Concatenate" => "",
        "RegressionHead" => "",
        "ClassificationHead" => "",
        _ => category switch
        {
            "Inputs" => "",
            "Core" => "",
            "Normalization" => "",
            "Convolution" => "",
            "Recurrent" => "",
            "Sequence" => "",
            "Merge" => "",
            "Outputs" => "",
            _ => Theme.CategoryGlyph(category),
        },
    };
}

// MARK: - Graph

public sealed class NetworkNode
{
    public static readonly Size NodeSize = new(196, 64);

    public string Id { get; set; }
    public string Type { get; set; }
    public string Name { get; set; }
    public Dictionary<string, JsonNode?> Props { get; set; }
    public double X { get; set; }
    public double Y { get; set; }

    public NetworkNode(string id, string type, string name, Dictionary<string, JsonNode?>? props, double x, double y)
    {
        Id = id;
        Type = type;
        Name = name;
        Props = props ?? [];
        X = x;
        Y = y;
    }

    public static NetworkNode? From(JsonObject entry)
    {
        if (entry.Str("id") is not { } id || entry.Str("type") is not { } type) return null;
        var props = entry.Obj("props")?.ToDictionary(pair => pair.Key, pair => pair.Value?.DeepClone()) ?? [];
        return new NetworkNode(id, type, entry.Str("name") ?? id, props, StudioFormatting.Double(entry["x"]) ?? 0,
                               StudioFormatting.Double(entry["y"]) ?? 0);
    }

    public Rect Frame => new(X, Y, NodeSize.Width, NodeSize.Height);

    public JsonObject ToJson()
    {
        var props = new JsonObject();
        foreach (var (key, value) in Props) props[key] = value?.DeepClone();
        return new JsonObject
        {
            ["id"] = Id, ["type"] = Type, ["name"] = Name, ["props"] = props,
            ["x"] = Math.Round(X, MidpointRounding.AwayFromZero), ["y"] = Math.Round(Y, MidpointRounding.AwayFromZero),
        };
    }
}

public readonly record struct NetworkEdge(string From, string To, int Port = 0)
{
    public static NetworkEdge? Parse(JsonObject entry) =>
        entry.Str("from") is { } from && entry.Str("to") is { } to ? new NetworkEdge(from, to, entry.Int("port") ?? 0) : null;

    public JsonObject ToJson() => new() { ["from"] = From, ["to"] = To, ["port"] = Port };
}

// MARK: - Document

/// The network being edited. Everything except the graph stays in `Spec` as JSON values, so keys the window does not
/// know survive a round trip.
public sealed class NetworkDocument
{
    public static readonly string[] Tasks = ["regression", "classification", "sequence"];

    /// The spec without `graph`.
    public JsonObject Spec { get; private set; }
    public List<NetworkNode> Nodes { get; set; } = [];
    public List<NetworkEdge> Edges { get; set; } = [];
    public NetworkLayerCatalog Catalog { get; set; }

    public NetworkDocument(JsonObject spec, NetworkLayerCatalog? catalog = null)
    {
        Catalog = catalog ?? NetworkLayerCatalog.Builtin;
        var completed = Completed(spec);
        var graph = completed.Obj("graph");
        ReadGraph(graph);
        completed.Remove("graph");
        Spec = completed;
        if (Nodes.Count == 0 && graph is null) InstallDefaultGraph();
        NormalizeProps();
    }

    private void ReadGraph(JsonObject? graph)
    {
        Nodes = [.. graph.Objects("nodes").Select(NetworkNode.From).OfType<NetworkNode>()];
        Edges = [.. graph.Objects("edges").Select(NetworkEdge.Parse).Where(edge => edge is not null).Select(edge => edge!.Value)];
    }

    // MARK: Spec sections

    public string Name
    {
        get => Spec.Str("name") ?? "net1";
        set => Spec["name"] = value;
    }

    public string Task
    {
        get => Spec.Str("task") ?? "regression";
        set => Spec["task"] = value;
    }

    public JsonObject Data => Spec.Obj("data") ?? [];
    public JsonObject Training => Spec.Obj("training") ?? [];

    public List<string> Inputs => Data.Strings("inputs");
    public List<string> Targets => Data.Strings("targets");

    /// Value of a nested key path such as "data.split.method".
    public JsonNode? Value(string path)
    {
        JsonNode? current = Spec;
        foreach (var key in path.Split('.')) current = (current as JsonObject)?[key];
        return current;
    }

    /// Sets a nested value (a detached copy of `value`), creating objects on the way.
    public void SetValue(JsonNode? value, string path)
    {
        var keys = path.Split('.');
        var current = Spec;
        for (var index = 0; index < keys.Length - 1; index++)
        {
            if (current[keys[index]] is not JsonObject next)
            {
                next = [];
                current[keys[index]] = next;
            }
            current = next;
        }
        current[keys[^1]] = value?.DeepClone();
    }

    public void SetValue(object? value, string path) => SetValue(StudioJson.From(value), path);

    /// The full spec for the worker (`nn_check`, `nn_generate`).
    public JsonObject SpecJson
    {
        get
        {
            var full = (JsonObject)Spec.DeepClone();
            full["graph"] = new JsonObject
            {
                ["nodes"] = new JsonArray([.. Nodes.Select(node => (JsonNode)node.ToJson())]),
                ["edges"] = new JsonArray([.. Edges.Select(edge => (JsonNode)edge.ToJson())]),
            };
            return full;
        }
    }

    // MARK: Snapshots

    /// Canonical JSON of the whole spec (undo, dirty tracking).
    public string Snapshot() => StudioJson.Canonical(SpecJson);

    public void Restore(string snapshot)
    {
        if (JsonNode.Parse(snapshot) is not JsonObject value) return;
        ReadGraph(value.Obj("graph"));
        value.Remove("graph");
        Spec = value;
    }

    /// Replaces the whole spec (e.g. after `nn_parse`).
    public void Replace(JsonObject spec)
    {
        var other = new NetworkDocument(spec, Catalog);
        Spec = other.Spec;
        Nodes = other.Nodes;
        Edges = other.Edges;
    }

    // MARK: Defaults

    /// Fills missing sections with the STUDIO.md defaults (a draft spec stays a draft).
    public static JsonObject Completed(JsonObject spec)
    {
        var result = (JsonObject)spec.DeepClone();
        if (!result.ContainsKey("kind")) result["kind"] = "pycalcura-studio-network";
        if (!result.ContainsKey("version")) result["version"] = 1;
        if (result.Str("name") is null) result["name"] = "net1";
        if (result.Str("task") is null) result["task"] = "regression";
        var defaults = DefaultSpec(result.Str("name")!, result.Str("task")!);
        static JsonObject Merge(JsonObject baseValue, JsonObject given)
        {
            var output = (JsonObject)baseValue.DeepClone();
            foreach (var (key, value) in given)
            {
                if (value is JsonObject inner && output[key] is JsonObject baseInner) output[key] = Merge(baseInner, inner);
                else output[key] = value?.DeepClone();
            }
            return output;
        }
        result["data"] = Merge(defaults.Obj("data")!, result.Obj("data") ?? []);
        result["training"] = Merge(defaults.Obj("training")!, result.Obj("training") ?? []);
        return result;
    }

    public static JsonObject DefaultSpec(string name, string task) => new()
    {
        ["kind"] = "pycalcura-studio-network", ["version"] = 1, ["name"] = name, ["task"] = task,
        ["data"] = new JsonObject
        {
            ["source"] = "file", ["inputs"] = new JsonArray(), ["targets"] = new JsonArray(),
            ["layout"] = task == "sequence" ? "windows" : "table",
            ["window"] = new JsonObject { ["length"] = 20, ["horizon"] = 1, ["stride"] = 1, ["mode"] = "many_to_one" },
            ["split"] = new JsonObject { ["method"] = null, ["validation"] = 0.15, ["test"] = 0.15, ["seed"] = 0 },
            ["normalize"] = new JsonObject { ["inputs"] = "standard", ["targets"] = "standard" },
        },
        ["training"] = new JsonObject
        {
            ["optimizer"] = "adam", ["learning_rate"] = 0.001, ["epochs"] = 200, ["batch_size"] = 32,
            ["schedule"] = new JsonObject { ["type"] = "constant", ["step"] = 50, ["factor"] = 0.5, ["patience"] = 5, ["min_lr"] = 1e-6 },
            ["early_stopping"] = new JsonObject
            {
                ["enabled"] = true, ["monitor"] = "val_loss", ["patience"] = 20, ["min_delta"] = 0.0, ["restore_best"] = true,
            },
            ["clip_norm"] = null, ["weight_decay"] = 0.0, ["momentum"] = 0.9, ["seed"] = 0, ["dtype"] = "float32",
        },
    };

    /// Node types, names and props of the default network for a task (top to bottom).
    public static List<(string Type, string Name, Dictionary<string, JsonNode?> Props)> DefaultChain(string task)
    {
        static Dictionary<string, JsonNode?> Dense(int units) => new() { ["units"] = units, ["activation"] = "relu" };
        return task switch
        {
            "sequence" =>
            [
                ("SequenceInput", "input", []),
                ("LSTM", "lstm_1", new() { ["units"] = 32, ["return_sequences"] = false }),
                ("RegressionHead", "output", []),
            ],
            "classification" =>
                [("FeatureInput", "input", []), ("Dense", "dense_1", Dense(32)), ("Dense", "dense_2", Dense(16)), ("ClassificationHead", "output", [])],
            _ => [("FeatureInput", "input", []), ("Dense", "dense_1", Dense(32)), ("Dense", "dense_2", Dense(16)), ("RegressionHead", "output", [])],
        };
    }

    /// Replaces the graph with the default network of the current task.
    public void InstallDefaultGraph()
    {
        Nodes = [];
        Edges = [];
        string? previous = null;
        var chain = DefaultChain(Task);
        for (var index = 0; index < chain.Count; index++)
        {
            var (type, name, props) = chain[index];
            var id = $"n{index + 1}";
            var values = Catalog.Spec(type)?.Defaults ?? [];
            foreach (var (key, value) in props) values[key] = value?.DeepClone();
            Nodes.Add(new NetworkNode(id, type, name, values, 240, 40 + index * 110));
            if (previous is not null) Edges.Add(new NetworkEdge(previous, id));
            previous = id;
        }
    }

    /// Whether the graph is (structurally) the default network of `task`, so replacing it loses nothing.
    public bool IsDefaultGraph(string task)
    {
        var chain = DefaultChain(task);
        if (Nodes.Count != chain.Count || Edges.Count != chain.Count - 1) return false;
        var ordered = TopologicalOrder();
        if (ordered.Count != Nodes.Count) return false;
        for (var index = 0; index < chain.Count; index++)
        {
            var node = ordered[index];
            if (node.Type != chain[index].Type) return false;
            foreach (var (key, value) in chain[index].Props)
            {
                if (StudioJson.Canonical(node.Props.GetValueOrDefault(key)) != StudioJson.Canonical(value)) return false;
            }
        }
        for (var index = 0; index + 1 < ordered.Count; index++)
        {
            var (from, to) = (ordered[index].Id, ordered[index + 1].Id);
            if (!Edges.Any(edge => edge.From == from && edge.To == to)) return false;
        }
        return true;
    }

    /// Fills missing props from the catalog defaults and turns text shapes ("-1,1") into arrays.
    public void NormalizeProps()
    {
        foreach (var node in Nodes)
        {
            if (Catalog.Spec(node.Type) is not { Props.Count: > 0 } spec) continue;
            var props = spec.Defaults;
            foreach (var (key, value) in node.Props) props[key] = NormalizedValue(value, spec.Prop(key).Str("kind"));
            node.Props = props;
        }
    }

    public static JsonNode? NormalizedValue(JsonNode? value, string? kind)
    {
        if (kind == "shape" && Json.AsString(value) is { } text)
        {
            var numbers = text.Split(',').Select(part => int.TryParse(part.Trim(), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture,
                                                                      out var number) ? (int?)number : null)
                .OfType<int>().Select(number => (JsonNode?)number);
            return new JsonArray([.. numbers]);
        }
        return value;
    }

    // MARK: Names

    private static readonly HashSet<string> Keywords =
    [
        "False", "None", "True", "and", "as", "assert", "async", "await", "break", "class", "continue", "def", "del", "elif", "else",
        "except", "finally", "for", "from", "global", "if", "import", "in", "is", "lambda", "nonlocal", "not", "or", "pass", "raise",
        "return", "try", "while", "with", "yield",
    ];

    public static bool IsIdentifierName(string text)
    {
        if (text.Length == 0 || !(char.IsAsciiLetter(text[0]) || text[0] == '_')) return false;
        return text.All(character => char.IsAsciiLetterOrDigit(character) || character == '_') && !Keywords.Contains(text);
    }

    public string UniqueId()
    {
        var used = Nodes.Select(node => node.Id).ToHashSet();
        var index = Nodes.Count + 1;
        while (used.Contains($"n{index}")) index += 1;
        return $"n{index}";
    }

    /// Base of the automatic node name: "input", "output", "dense", "lstm", "conv1d", …
    public static string BaseName(string type, NetworkLayerCatalog catalog)
    {
        if (catalog.Spec(type) is { } spec)
        {
            if (spec.IsInput) return "input";
            if (spec.IsHead) return "output";
        }
        return type switch
        {
            "BatchNorm" => "batch_norm",
            "LayerNorm" => "layer_norm",
            "MultiHeadAttention" => "attention",
            "PositionalEncoding" => "positions",
            "SimpleRNN" => "rnn",
            "GlobalAvgPool1D" => "global_avg_pool",
            "GlobalMaxPool1D" => "global_max_pool",
            "MaxPool1D" => "max_pool",
            "AvgPool1D" => "avg_pool",
            "LastStep" => "last_step",
            _ => type.ToLowerInvariant(),
        };
    }

    public string UniqueName(string type, string? excluding = null)
    {
        var used = Nodes.Where(node => node.Id != excluding).Select(node => node.Name).ToHashSet();
        var baseName = BaseName(type, Catalog);
        if (baseName is "input" or "output" && !used.Contains(baseName)) return baseName;
        var index = 1;
        while (used.Contains($"{baseName}_{index}")) index += 1;
        return $"{baseName}_{index}";
    }

    public bool IsNameTaken(string name, string except) => Nodes.Any(node => node.Name == name && node.Id != except);

    // MARK: Graph queries

    public NetworkNode? Node(string id) => Nodes.FirstOrDefault(node => node.Id == id);

    /// Incoming edges of a node in port order.
    public List<NetworkEdge> Incoming(string id) => [.. Edges.Where(edge => edge.To == id).OrderBy(edge => edge.Port)];
    public List<NetworkEdge> Outgoing(string id) => [.. Edges.Where(edge => edge.From == id)];

    /// Whether `target` can be reached from `source` along the edges.
    public bool Reaches(string source, string target)
    {
        var stack = new Stack<string>([source]);
        var seen = new HashSet<string>();
        while (stack.Count > 0)
        {
            var current = stack.Pop();
            if (current == target) return true;
            if (!seen.Add(current)) continue;
            foreach (var edge in Edges.Where(edge => edge.From == current)) stack.Push(edge.To);
        }
        return false;
    }

    /// Nodes upstream and downstream of `id` (inclusive).
    public HashSet<string> Lineage(string id)
    {
        var result = new HashSet<string> { id };
        var stack = new Stack<string>([id]);
        while (stack.Count > 0)
        {
            var current = stack.Pop();
            foreach (var edge in Edges.Where(edge => edge.To == current)) if (result.Add(edge.From)) stack.Push(edge.From);
        }
        stack.Push(id);
        while (stack.Count > 0)
        {
            var current = stack.Pop();
            foreach (var edge in Edges.Where(edge => edge.From == current)) if (result.Add(edge.To)) stack.Push(edge.To);
        }
        return result;
    }

    /// Nodes in topological order (Kahn; ties by y then x). Nodes on cycles are left out.
    public List<NetworkNode> TopologicalOrder()
    {
        var indegree = Nodes.ToDictionary(node => node.Id, _ => 0);
        foreach (var edge in Edges)
        {
            if (indegree.ContainsKey(edge.To) && indegree.ContainsKey(edge.From)) indegree[edge.To] += 1;
        }
        var ready = Nodes.Where(node => indegree[node.Id] == 0).ToList();
        var result = new List<NetworkNode>();
        while (ready.Count > 0)
        {
            ready = [.. ready.OrderBy(node => node.Y).ThenBy(node => node.X)];
            var node = ready[0];
            ready.RemoveAt(0);
            result.Add(node);
            foreach (var edge in Edges.Where(edge => edge.From == node.Id))
            {
                if (!indegree.TryGetValue(edge.To, out var count)) continue;
                indegree[edge.To] = count - 1;
                if (count - 1 == 0 && Node(edge.To) is { } next) ready.Add(next);
            }
        }
        return result;
    }

    // MARK: Graph edits

    /// Adds a node of `type` with its frame centred at `center`; returns its id.
    public string AddNode(string type, Point center, Dictionary<string, JsonNode?>? props = null)
    {
        var id = UniqueId();
        var values = Catalog.Spec(type)?.Defaults ?? [];
        if (props is not null) foreach (var (key, value) in props) values[key] = value?.DeepClone();
        var size = NetworkNode.NodeSize;
        var x = Math.Max(0, Math.Round((center.X - size.Width / 2) / 10, MidpointRounding.AwayFromZero) * 10);
        var y = Math.Max(0, Math.Round((center.Y - size.Height / 2) / 10, MidpointRounding.AwayFromZero) * 10);
        Nodes.Add(new NetworkNode(id, type, UniqueName(type), values, x, y));
        return id;
    }

    public void Remove(IReadOnlySet<string> ids)
    {
        Nodes.RemoveAll(node => ids.Contains(node.Id));
        var affected = Edges.Where(edge => ids.Contains(edge.From)).Select(edge => edge.To).ToHashSet();
        Edges.RemoveAll(edge => ids.Contains(edge.From) || ids.Contains(edge.To));
        foreach (var id in affected) RenumberPorts(id);
    }

    public void RemoveEdge(NetworkEdge edge)
    {
        Edges.RemoveAll(item => item == edge);
        RenumberPorts(edge.To);
    }

    /// Ports of a node's incoming edges become 0, 1, 2, … in their current order.
    public void RenumberPorts(string id)
    {
        var ordered = Incoming(id);
        for (var port = 0; port < ordered.Count; port++)
        {
            var index = Edges.IndexOf(ordered[port]);
            if (index >= 0) Edges[index] = Edges[index] with { Port = port };
        }
    }

    /// Why an edge from `source` to `target` is not allowed, or null.
    public string? ConnectionProblem(string source, string target)
    {
        if (Node(source) is not { } from || Node(target) is not { } to) return "Unknown layer";
        if (source == target) return "A layer cannot feed itself";
        if (Catalog.Ports(from.Type).Outputs == 0) return $"{from.Name} is an output layer and has no output";
        if (Catalog.Ports(to.Type).Inputs == 0) return $"{to.Name} is an input layer and takes no input";
        if (Edges.Any(edge => edge.From == source && edge.To == target)) return $"{from.Name} already feeds {to.Name}";
        if (Reaches(target, source)) return $"Connecting {from.Name} to {to.Name} would create a cycle";
        return null;
    }

    /// Connects `source` to `target`. Single-input layers replace their incoming edge; merge layers append a new port.
    /// Returns a problem description instead when the edge is not allowed.
    public string? Connect(string source, string target)
    {
        if (ConnectionProblem(source, target) is { } problem) return problem;
        if (Node(target) is not { } to) return "Unknown layer";
        if (Catalog.Ports(to.Type).Inputs == NetworkLayerSpec.Many)
        {
            var port = Incoming(target).Select(edge => edge.Port).DefaultIfEmpty(-1).Max() + 1;
            Edges.Add(new NetworkEdge(source, target, port));
        }
        else
        {
            Edges.RemoveAll(edge => edge.To == target);
            Edges.Add(new NetworkEdge(source, target, 0));
        }
        return null;
    }

    // MARK: Fragments (copy, paste, duplicate)

    public JsonObject Fragment(IReadOnlySet<string> ids) => new()
    {
        ["nodes"] = new JsonArray([.. Nodes.Where(node => ids.Contains(node.Id)).Select(node => (JsonNode)node.ToJson())]),
        ["edges"] = new JsonArray([.. Edges.Where(edge => ids.Contains(edge.From) && ids.Contains(edge.To)).Select(edge => (JsonNode)edge.ToJson())]),
    };

    /// Inserts a fragment with new ids and names, shifted by `offset`; returns the new ids.
    public List<string> Paste(JsonObject fragment, Point offset)
    {
        var mapping = new Dictionary<string, string>();
        var added = new List<string>();
        foreach (var node in fragment.Objects("nodes").Select(NetworkNode.From).OfType<NetworkNode>())
        {
            var id = UniqueId();
            mapping[node.Id] = id;
            node.Id = id;
            if (IsNameTaken(node.Name, id)) node.Name = UniqueName(node.Type);
            node.X = Math.Max(0, node.X + offset.X);
            node.Y = Math.Max(0, node.Y + offset.Y);
            Nodes.Add(node);
            added.Add(id);
        }
        foreach (var edge in fragment.Objects("edges").Select(NetworkEdge.Parse))
        {
            if (edge is not { } item || !mapping.TryGetValue(item.From, out var from) || !mapping.TryGetValue(item.To, out var to)) continue;
            Edges.Add(new NetworkEdge(from, to, item.Port));
        }
        return added;
    }

    // MARK: Layout

    /// Layered layout: longest-path layers from the inputs, each layer centred, ordered by the mean position of its
    /// predecessors (one sweep).
    public void Arrange(double originX = 60, double originY = 40, double columnGap = 36, double rowGap = 46)
    {
        if (Nodes.Count == 0) return;
        var layer = new Dictionary<string, int>();
        foreach (var node in TopologicalOrder())
        {
            var parents = Edges.Where(edge => edge.To == node.Id && layer.ContainsKey(edge.From)).Select(edge => layer[edge.From]);
            layer[node.Id] = parents.DefaultIfEmpty(-1).Max() + 1;
        }
        // Nodes on cycles (not reachable in the order) go to a last layer.
        var deepest = layer.Values.DefaultIfEmpty(0).Max();
        foreach (var node in Nodes) if (!layer.ContainsKey(node.Id)) layer[node.Id] = deepest + 1;
        var count = layer.Values.Max() + 1;
        var rows = Enumerable.Range(0, count).Select(_ => new List<string>()).ToList();
        foreach (var node in Nodes.OrderBy(node => node.X).ThenBy(node => node.Y)) rows[layer[node.Id]].Add(node.Id);
        var column = new Dictionary<string, double>();
        for (var depth = 0; depth < rows.Count; depth++)
        {
            if (depth > 0)
            {
                double Key(string id)
                {
                    var parents = Incoming(id).Where(edge => column.ContainsKey(edge.From)).Select(edge => column[edge.From]).ToList();
                    return parents.Count == 0 ? double.MaxValue / 2 : parents.Average();
                }
                rows[depth] = [.. rows[depth].OrderBy(Key)];
            }
            for (var index = 0; index < rows[depth].Count; index++) column[rows[depth][index]] = index - (rows[depth].Count - 1) / 2.0;
        }
        double widest = rows.Max(row => row.Count);
        var size = NetworkNode.NodeSize;
        var centerX = originX + (widest * size.Width + (widest - 1) * columnGap) / 2;
        for (var depth = 0; depth < rows.Count; depth++)
        {
            foreach (var id in rows[depth])
            {
                if (Node(id) is not { } node || !column.TryGetValue(id, out var offset)) continue;
                node.X = Math.Round(centerX + offset * (size.Width + columnGap) - size.Width / 2, MidpointRounding.AwayFromZero);
                node.Y = originY + depth * (size.Height + rowGap);
            }
        }
    }

    /// Replaces a head's type when the task changes (keeps id, name and edges).
    public void MatchHead(string task)
    {
        var wanted = task == "classification" ? "ClassificationHead" : "RegressionHead";
        foreach (var node in Nodes)
        {
            if (Catalog.Spec(node.Type)?.IsHead != true || node.Type == wanted) continue;
            node.Type = wanted;
            node.Props = Catalog.Spec(wanted)?.Defaults ?? [];
        }
    }

    // MARK: Display helpers

    /// Short summary of the key props ("32 · relu").
    public string Summary(NetworkNode node)
    {
        var props = node.Props;
        string? Text(string key)
        {
            if (!props.TryGetValue(key, out var value) || value is null) return null;
            if (value is JsonArray array) return string.Join("×", array.Select(item => item is null ? "" : Json.AsString(item) ?? StudioFormatting.Number(item)));
            if (StudioFormatting.Bool(value) is { } flag) return flag ? key.Replace('_', ' ') : null;
            var number = StudioFormatting.Number(value, 4);
            return number == StudioFormatting.Missing ? Json.AsString(value) ?? value.ToJsonString() : number;
        }
        static string? Prefix(string? text, string format) => text is null ? null : string.Format(CultureInfo.InvariantCulture, format, text);
        var parts = new List<string?>();
        switch (node.Type)
        {
            case "Dense": parts = [Text("units"), Text("activation")]; break;
            case "Dropout": parts = [Prefix(Text("rate"), "rate {0}")]; break;
            case "Activation": parts = [Text("function")]; break;
            case "Reshape": parts = [Text("shape")]; break;
            case "Conv1D": parts = [Text("filters"), Prefix(Text("kernel"), "k{0}"), Text("activation")]; break;
            case "MaxPool1D" or "AvgPool1D": parts = [Prefix(Text("pool"), "pool {0}")]; break;
            case "LSTM" or "GRU" or "SimpleRNN":
                parts = [Text("units")];
                if (Json.AsString(props.GetValueOrDefault("direction")) == "both") parts.Add("bidirectional");
                if (StudioFormatting.Bool(props.GetValueOrDefault("return_sequences")) == true) parts.Add("sequences");
                break;
            case "Embedding": parts = [Prefix(Text("dim"), "dim {0}")]; break;
            case "TokenInput": parts = [Prefix(Text("vocabulary"), "vocab {0}")]; break;
            case "MultiHeadAttention":
                parts = [Prefix(Text("heads"), "{0} heads"), StudioFormatting.Bool(props.GetValueOrDefault("causal")) == true ? "causal" : null];
                break;
            case "RegressionHead": parts = [Text("loss")]; break;
            case "ClassificationHead": parts = [Text("mode")]; break;
        }
        return string.Join(" · ", parts.OfType<string>());
    }

    public string Label(string type) => Catalog.Spec(type)?.Label ?? type;
}

// MARK: - nn_check result

/// Shape, parameter count and error of a node from `nn_check` (`nodes`).
public sealed class NetworkNodeInfo
{
    public List<int>? Shape { get; }
    public int Params { get; }
    public string? Error { get; }

    public NetworkNodeInfo(JsonObject entry)
    {
        Shape = entry.Arr("shape")?.Select(item => Json.AsInt(item) ?? (StudioFormatting.Double(item) is { } value ? (int?)value : null))
            .OfType<int>().ToList();
        Params = entry.Int("params") ?? (int)(StudioFormatting.Double(entry["params"]) ?? 0);
        Error = string.IsNullOrEmpty(entry.Str("error")) ? null : entry.Str("error");
    }

    public string? ShapeText => Shape is null ? null : Shape.Count == 0 ? "scalar" : string.Join(" × ", Shape);

    public static string ParamsText(int count)
    {
        if (count >= 1_000_000) return (count / 1e6).ToString("F1", CultureInfo.InvariantCulture) + "M";
        if (count >= 10_000) return (count / 1e3).ToString("F0", CultureInfo.InvariantCulture) + "k";
        if (count >= 1000) return (count / 1e3).ToString("F1", CultureInfo.InvariantCulture) + "k";
        return count.ToString(CultureInfo.InvariantCulture);
    }
}

public sealed class NetworkCheck
{
    public sealed record Diagnostic(string? Node, string? Path, string Message)
    {
        /// Step the diagnostic belongs to: "data", "training" or "architecture".
        public string Step
        {
            get
            {
                if (Node is not null) return "architecture";
                var key = (Path ?? Message).ToLowerInvariant();
                if (key.StartsWith("data", StringComparison.Ordinal) || key.StartsWith("task", StringComparison.Ordinal)) return "data";
                if (key.StartsWith("training", StringComparison.Ordinal)) return "training";
                return "architecture";
            }
        }
    }

    public Dictionary<string, NetworkNodeInfo> Nodes { get; } = [];
    public int TotalParams { get; }
    public double FlopsPerSample { get; }
    public List<Diagnostic> Diagnostics { get; } = [];
    public JsonObject Data { get; }

    public NetworkCheck(JsonObject result)
    {
        foreach (var (id, entry) in result.Obj("nodes") ?? [])
        {
            if (entry is JsonObject info) Nodes[id] = new NetworkNodeInfo(info);
        }
        TotalParams = result.Int("total_params") ?? (int)(StudioFormatting.Double(result["total_params"]) ?? 0);
        FlopsPerSample = StudioFormatting.Double(result["flops_per_sample"]) ?? 0;
        foreach (var item in result.Arr("diagnostics") ?? [])
        {
            if (Json.AsString(item) is { } text) Diagnostics.Add(new Diagnostic(null, null, text));
            else if (item is JsonObject entry && entry.Str("message") is { } message) Diagnostics.Add(new Diagnostic(entry.Str("node"), entry.Str("path"), message));
        }
        Data = (JsonObject?)result.Obj("data")?.DeepClone() ?? [];
    }

    public bool HasErrors => Diagnostics.Count > 0 || Nodes.Values.Any(node => node.Error is not null);

    public List<Diagnostic> DiagnosticsFor(string step) => [.. Diagnostics.Where(item => item.Step == step)];

    /// Training samples (or all samples when the split is not known).
    public int? Samples
    {
        get
        {
            if (Data.Int("samples") is { } count) return count;
            if (Data.Obj("samples") is { } split)
            {
                return split.Int("train") ?? split.Select(pair => Json.AsInt(pair.Value)).OfType<int>().Sum();
            }
            return null;
        }
    }

    public List<string>? Classes =>
        Data.Arr("classes")?.Select(item => Json.AsString(item) ?? StudioFormatting.Number(item)).ToList();

    public static string FlopsText(double value)
    {
        (double Scale, string Unit)[] units = [(1e12, "T"), (1e9, "G"), (1e6, "M"), (1e3, "k")];
        foreach (var (scale, unit) in units)
        {
            if (value >= scale) return (value / scale).ToString("F1", CultureInfo.InvariantCulture) + " " + unit;
        }
        return value.ToString("F0", CultureInfo.InvariantCulture);
    }

    /// Readable text of a value from `data` (shapes, name → shape maps, split counts).
    public static string Describe(JsonNode? value)
    {
        switch (value)
        {
            case JsonArray list when list.Count > 0 && list.All(item => Json.AsInt(item) is not null):
                return "(" + string.Join(", ", list.Select(item => Json.AsInt(item)!.Value.ToString(CultureInfo.InvariantCulture))) + ")";
            case JsonArray list when list.Count > 0 && list.All(item => item is JsonObject entry && entry.ContainsKey("name")):
                return string.Join(", ", list.OfType<JsonObject>().Select(entry => $"{Json.AsString(entry["name"]) ?? ""} {Describe(entry["shape"])}"));
            case JsonArray list:
                return list.Count == 0 ? "()" : string.Join(", ", list.Select(Describe));
            case JsonObject map:
                return string.Join(" · ", map.Select(pair => pair.Key).Order(StringComparer.Ordinal).Select(key => $"{key} {Describe(map[key])}"));
            case null:
                return StudioFormatting.Missing;
        }
        return Json.AsString(value) ?? StudioFormatting.Number(value);
    }
}
