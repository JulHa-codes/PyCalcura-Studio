using System.Globalization;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace PyCalcuraStudio;

// Optimizer Studio document (STUDIO.md, "Optimizer spec"; the counterpart of OptimizerDocument.swift): the spec
// dictionary as a typed model, snapshot undo/redo, dirty tracking, defaults for a new problem and the file names of a
// problem.

// MARK: - Typed spec

internal static class OptimizerValues
{
    /// Entries of an object, detached (unknown keys are written back unchanged).
    public static Dictionary<string, JsonNode?> Entries(JsonNode? value) =>
        (value as JsonObject)?.ToDictionary(pair => pair.Key, pair => pair.Value?.DeepClone()) ?? [];

    public static Dictionary<string, JsonNode?> Copy(Dictionary<string, JsonNode?> values) =>
        values.ToDictionary(pair => pair.Key, pair => pair.Value?.DeepClone());

    public static JsonObject Object(Dictionary<string, JsonNode?> values)
    {
        var result = new JsonObject();
        foreach (var (key, value) in values) result[key] = value?.DeepClone();
        return result;
    }

    public static double Number(JsonNode? value, double fallback) => StudioFormatting.Double(value) ?? fallback;

    public static int Integer(JsonNode? value, int fallback) =>
        StudioFormatting.Double(value) is { } number && double.IsFinite(number) ? (int)number : fallback;

    public static List<string> Names(JsonNode? value)
    {
        if (Json.AsString(value) is { } text) return text.Length == 0 ? [] : [text];
        return (value as JsonArray)?.Select(Json.AsString).OfType<string>().ToList() ?? [];
    }
}

/// Model `y = f(x, p)` or objective `f(p)`: one expression or a code block with a function.
public sealed class OptimizerFunction
{
    public string Form { get; set; } = "expression";
    public string Expression { get; set; } = "";
    public string Code { get; set; } = "";
    public Dictionary<string, JsonNode?> Extra { get; set; } = [];

    public OptimizerFunction() { }

    public OptimizerFunction(JsonObject? dictionary)
    {
        dictionary ??= [];
        Form = dictionary.Str("form") == "code" ? "code" : "expression";
        Expression = dictionary.Str("expression") ?? "";
        Code = dictionary.Str("code") ?? "";
        Extra = OptimizerValues.Entries(dictionary).Where(pair => pair.Key is not ("form" or "expression" or "code"))
            .ToDictionary(pair => pair.Key, pair => pair.Value);
    }

    public JsonObject ToJson()
    {
        var result = OptimizerValues.Object(Extra);
        result["form"] = Form;
        result["expression"] = Expression;
        result["code"] = Code;
        return result;
    }

    public OptimizerFunction Clone() => new() { Form = Form, Expression = Expression, Code = Code, Extra = OptimizerValues.Copy(Extra) };

    /// The text of the active form.
    public string Text => Form == "code" ? Code : Expression;

    public bool SameAs(OptimizerFunction other) => StudioJson.Same(ToJson(), other.ToJson());
}

public sealed class OptimizerParameter
{
    public string Name { get; set; }
    public double Initial { get; set; } = 1.0;
    public double? Lower { get; set; }
    public double? Upper { get; set; }
    public bool Fixed { get; set; }
    public double Scale { get; set; } = 1.0;
    public Dictionary<string, JsonNode?> Extra { get; set; } = [];

    public OptimizerParameter(string name, double initial = 1.0, double? lower = null, double? upper = null, bool isFixed = false,
                              double scale = 1.0)
    {
        Name = name;
        Initial = initial;
        Lower = lower;
        Upper = upper;
        Fixed = isFixed;
        Scale = scale;
    }

    public OptimizerParameter(JsonObject dictionary)
    {
        Name = dictionary.Str("name") ?? "p";
        Initial = OptimizerValues.Number(dictionary["initial"], 1.0);
        Lower = StudioFormatting.Double(dictionary["lower"]);
        Upper = StudioFormatting.Double(dictionary["upper"]);
        Fixed = dictionary.Bool("fixed") ?? false;
        Scale = OptimizerValues.Number(dictionary["scale"], 1.0);
        Extra = OptimizerValues.Entries(dictionary)
            .Where(pair => pair.Key is not ("name" or "initial" or "lower" or "upper" or "fixed" or "scale"))
            .ToDictionary(pair => pair.Key, pair => pair.Value);
    }

    public JsonObject ToJson()
    {
        var result = OptimizerValues.Object(Extra);
        result["name"] = Name;
        result["initial"] = StudioJson.Number(Initial);
        result["lower"] = StudioJson.Number(Lower);
        result["upper"] = StudioJson.Number(Upper);
        result["fixed"] = Fixed;
        result["scale"] = StudioJson.Number(Scale);
        return result;
    }

    public OptimizerParameter Clone() => new(Name, Initial, Lower, Upper, Fixed, Scale) { Extra = OptimizerValues.Copy(Extra) };

    public bool Bounded => Lower is not null || Upper is not null;
}

/// `Σ coefficient·parameter  sense  rhs`; terms keep the user's order.
public sealed class OptimizerLinearConstraint
{
    public sealed record Term(string Name, double Value);

    public List<Term> Terms { get; set; } = [];
    public string Sense { get; set; } = "<=";
    public double Rhs { get; set; }

    public OptimizerLinearConstraint(IEnumerable<Term>? terms = null, string sense = "<=", double rhs = 0)
    {
        Terms = [.. terms ?? []];
        Sense = sense;
        Rhs = rhs;
    }

    public OptimizerLinearConstraint(JsonObject dictionary)
    {
        // JSON objects lose their order; sort by name for a stable display.
        var coefficients = dictionary.Obj("coefficients") ?? [];
        Terms = [.. coefficients.Select(pair => pair.Key).Order(StringComparer.Ordinal)
            .Select(key => StudioFormatting.Double(coefficients[key]) is { } value ? new Term(key, value) : null).OfType<Term>()];
        Sense = dictionary.Str("sense") ?? "<=";
        Rhs = OptimizerValues.Number(dictionary["rhs"], 0);
    }

    public JsonObject ToJson()
    {
        var coefficients = new JsonObject();
        foreach (var term in Terms) coefficients[term.Name] = StudioJson.Number(term.Value);
        return new JsonObject { ["coefficients"] = coefficients, ["sense"] = Sense, ["rhs"] = StudioJson.Number(Rhs) };
    }

    public OptimizerLinearConstraint Clone() => new(Terms, Sense, Rhs);

    /// "a + 2*k - 0.5*c".
    public string Text => Format(Terms);

    public static string Format(IReadOnlyList<Term> terms)
    {
        var result = "";
        for (var index = 0; index < terms.Count; index++)
        {
            var term = terms[index];
            var magnitude = Math.Abs(term.Value);
            var body = magnitude == 1 ? term.Name : $"{StudioFormatting.Number(magnitude, 10)}*{term.Name}";
            if (index == 0) result = (term.Value < 0 ? "-" : "") + body;
            else result += (term.Value < 0 ? " - " : " + ") + body;
        }
        return result;
    }

    /// Parses "a + 2*k - c/2"-like sums of `[number*]name` or `name[*number]` terms; repeated names add up. Returns the
    /// terms, or an error message.
    public static (List<Term>? Terms, string? Error) Parse(string text)
    {
        var source = new string(text.Replace('−', '-').Replace('·', '*').Replace('×', '*').Where(character => !char.IsWhiteSpace(character)).ToArray());
        if (source.Length == 0) return (null, "Enter a sum like a + 2*k");
        // Split into signed terms; a sign right after a number's exponent ("1e-3") belongs to the number.
        var pieces = new List<string>();
        var current = "";
        for (var index = 0; index < source.Length; index++)
        {
            var character = source[index];
            if ((character == '+' || character == '-') && current.Length > 0)
            {
                var previous = source[index - 1];
                var exponent = (previous == 'e' || previous == 'E') && index >= 2 && char.IsDigit(source[index - 2])
                               && current[..^1].All(item => char.IsDigit(item) || item is '.' or '+' or '-');
                if (!exponent && previous != '*' && previous != '/')
                {
                    pieces.Add(current);
                    current = "";
                }
            }
            current += character;
        }
        pieces.Add(current);
        var terms = new List<Term>();
        foreach (var piece in pieces)
        {
            var body = piece;
            var sign = 1.0;
            while (body.Length > 0 && body[0] is '+' or '-')
            {
                if (body[0] == '-') sign = -sign;
                body = body[1..];
            }
            if (body.Length == 0) return (null, "A term is missing after a sign");
            var coefficient = 1.0;
            string? name = null;
            foreach (var part in body.Split('*'))
            {
                var factor = part;
                double? divisor = null;
                var slash = factor.IndexOf('/');
                if (slash >= 0)
                {
                    if (!double.TryParse(factor[(slash + 1)..], NumberStyles.Float, CultureInfo.InvariantCulture, out var value) || value == 0)
                    {
                        return (null, "Divide by a nonzero number only");
                    }
                    divisor = value;
                    factor = factor[..slash];
                }
                if (double.TryParse(factor, NumberStyles.Float, CultureInfo.InvariantCulture, out var number))
                {
                    coefficient *= number;
                }
                else if (OptimizerSpec.IsIdentifier(factor))
                {
                    if (name is not null) return (null, $"{piece} multiplies two parameters; linear constraints need one parameter per term");
                    name = factor;
                }
                else
                {
                    return (null, $"Cannot read {(factor.Length == 0 ? piece : factor)}");
                }
                if (divisor is { } by) coefficient /= by;
            }
            if (name is null) return (null, $"Move the constant {piece} to the right-hand side");
            var existing = terms.FindIndex(term => term.Name == name);
            if (existing >= 0) terms[existing] = terms[existing] with { Value = terms[existing].Value + sign * coefficient };
            else terms.Add(new Term(name, sign * coefficient));
        }
        return (terms, null);
    }
}

public sealed class OptimizerNonlinearConstraint
{
    public string Expression { get; set; } = "";
    public string Sense { get; set; } = "<=";
    public double Rhs { get; set; }

    public OptimizerNonlinearConstraint(string expression = "", string sense = "<=", double rhs = 0)
    {
        Expression = expression;
        Sense = sense;
        Rhs = rhs;
    }

    public OptimizerNonlinearConstraint(JsonObject dictionary)
    {
        Expression = dictionary.Str("expression") ?? "";
        Sense = dictionary.Str("sense") ?? "<=";
        Rhs = OptimizerValues.Number(dictionary["rhs"], 0);
    }

    public JsonObject ToJson() => new() { ["expression"] = Expression, ["sense"] = Sense, ["rhs"] = StudioJson.Number(Rhs) };

    public OptimizerNonlinearConstraint Clone() => new(Expression, Sense, Rhs);
}

/// The optimizer spec (`kind: "pycalcura-studio-optimizer"`, version 1).
public sealed class OptimizerSpec
{
    public static readonly HashSet<string> Keywords =
    [
        "False", "None", "True", "and", "as", "assert", "async", "await", "break", "class", "continue", "def", "del",
        "elif", "else", "except", "finally", "for", "from", "global", "if", "import", "in", "is", "lambda",
        "nonlocal", "not", "or", "pass", "raise", "return", "try", "while", "with", "yield",
    ];
    public static readonly string[] Losses = ["linear", "soft_l1", "huber", "cauchy", "arctan"];
    public static readonly string[] Senses = ["<=", "==", ">="];

    public string Name { get; set; } = "fit1";
    public string Mode { get; set; } = "fit";
    public string Source { get; set; } = "file";
    public List<string> Inputs { get; set; } = [];
    public List<string> Outputs { get; set; } = [];
    /// null, a variable name, a number or one number per output.
    public JsonNode? Weights { get; set; }
    public string SplitMethod { get; set; } = "none";
    public double SplitValidation { get; set; } = 0.2;
    public int SplitSeed { get; set; }
    public OptimizerFunction Model { get; set; } = new();
    public OptimizerFunction Objective { get; set; } = new();
    public List<OptimizerParameter> Parameters { get; set; } = [];
    public List<OptimizerLinearConstraint> Linear { get; set; } = [];
    public List<OptimizerNonlinearConstraint> Nonlinear { get; set; } = [];
    public string Solver { get; set; } = "least_squares";
    public Dictionary<string, JsonNode?> Options { get; set; } = [];
    public string Loss { get; set; } = "linear";
    public int MultistartCount { get; set; }
    public int MultistartSeed { get; set; }
    public double Confidence { get; set; } = 0.95;
    /// Keys the typed model does not know, by section ("" = top level); written back unchanged.
    public Dictionary<string, Dictionary<string, JsonNode?>> Extras { get; set; } = [];

    public OptimizerSpec() { }

    public OptimizerSpec(JsonObject dictionary)
    {
        var known = new Dictionary<string, string[]>
        {
            [""] = ["kind", "version", "checksum", "name", "mode", "data", "model", "objective", "parameters", "constraints", "solver",
                    "validation"],
            ["data"] = ["source", "inputs", "outputs", "weights", "split"],
            ["constraints"] = ["linear", "nonlinear"],
            ["solver"] = ["id", "options", "loss", "multistart"],
            ["validation"] = ["confidence"],
        };
        foreach (var (section, keys) in known)
        {
            var values = OptimizerValues.Entries(section.Length == 0 ? dictionary : dictionary[section]);
            var unknown = values.Where(pair => !keys.Contains(pair.Key)).ToDictionary(pair => pair.Key, pair => pair.Value);
            if (unknown.Count > 0) Extras[section] = unknown;
        }
        Name = dictionary.Str("name") ?? "problem";
        Mode = dictionary.Str("mode") == "minimize" ? "minimize" : "fit";
        var data = dictionary.Obj("data") ?? [];
        Source = data.Str("source") == "workspace" ? "workspace" : "file";
        Inputs = OptimizerValues.Names(data["inputs"]);
        Outputs = OptimizerValues.Names(data["outputs"]);
        Weights = data["weights"]?.DeepClone();
        var split = data.Obj("split") ?? [];
        SplitMethod = split.Str("method") ?? "none";
        SplitValidation = OptimizerValues.Number(split["validation"], 0.2);
        SplitSeed = OptimizerValues.Integer(split["seed"], 0);
        Model = new OptimizerFunction(dictionary.Obj("model"));
        Objective = new OptimizerFunction(dictionary.Obj("objective"));
        Parameters = [.. dictionary.Objects("parameters").Select(entry => new OptimizerParameter(entry))];
        var constraints = dictionary.Obj("constraints") ?? [];
        Linear = [.. constraints.Objects("linear").Select(entry => new OptimizerLinearConstraint(entry))];
        Nonlinear = [.. constraints.Objects("nonlinear").Select(entry => new OptimizerNonlinearConstraint(entry))];
        var solver = dictionary.Obj("solver") ?? [];
        Solver = solver.Str("id") ?? (Mode == "fit" ? "least_squares" : "slsqp");
        Options = OptimizerValues.Entries(solver["options"]);
        Loss = solver.Str("loss") ?? "linear";
        var multistart = solver.Obj("multistart");
        MultistartCount = OptimizerValues.Integer(multistart?["count"] ?? solver["multistart"], 0);
        MultistartSeed = OptimizerValues.Integer(multistart?["seed"], 0);
        Confidence = OptimizerValues.Number(dictionary.Obj("validation")?["confidence"], 0.95);
    }

    /// The spec as a JSON object for the worker.
    public JsonObject ToJson()
    {
        JsonObject Section(string name) => OptimizerValues.Object(Extras.GetValueOrDefault(name) ?? []);
        var result = Section("");
        result["kind"] = "pycalcura-studio-optimizer";
        result["version"] = 1;
        result["name"] = Name;
        result["mode"] = Mode;
        var data = Section("data");
        data["source"] = Source;
        data["inputs"] = new JsonArray([.. Inputs.Select(name => (JsonNode?)name)]);
        data["outputs"] = new JsonArray([.. Outputs.Select(name => (JsonNode?)name)]);
        data["weights"] = Weights?.DeepClone();
        data["split"] = new JsonObject
        {
            ["method"] = SplitMethod, ["validation"] = StudioJson.Number(SplitValidation), ["seed"] = SplitSeed,
        };
        result["data"] = data;
        result["model"] = Model.ToJson();
        result["objective"] = Objective.ToJson();
        result["parameters"] = new JsonArray([.. Parameters.Select(parameter => (JsonNode?)parameter.ToJson())]);
        var constraints = Section("constraints");
        constraints["linear"] = new JsonArray([.. Linear.Select(item => (JsonNode?)item.ToJson())]);
        constraints["nonlinear"] = new JsonArray([.. Nonlinear.Select(item => (JsonNode?)item.ToJson())]);
        result["constraints"] = constraints;
        var solver = Section("solver");
        solver["id"] = Solver;
        solver["options"] = OptimizerValues.Object(Options);
        solver["loss"] = Loss;
        solver["multistart"] = new JsonObject { ["count"] = MultistartCount, ["seed"] = MultistartSeed };
        result["solver"] = solver;
        var validation = Section("validation");
        validation["confidence"] = StudioJson.Number(Confidence);
        result["validation"] = validation;
        return result;
    }

    public OptimizerSpec Clone() => new()
    {
        Name = Name, Mode = Mode, Source = Source, Inputs = [.. Inputs], Outputs = [.. Outputs], Weights = Weights?.DeepClone(),
        SplitMethod = SplitMethod, SplitValidation = SplitValidation, SplitSeed = SplitSeed, Model = Model.Clone(),
        Objective = Objective.Clone(), Parameters = [.. Parameters.Select(item => item.Clone())],
        Linear = [.. Linear.Select(item => item.Clone())], Nonlinear = [.. Nonlinear.Select(item => item.Clone())], Solver = Solver,
        Options = OptimizerValues.Copy(Options), Loss = Loss, MultistartCount = MultistartCount, MultistartSeed = MultistartSeed,
        Confidence = Confidence,
        Extras = Extras.ToDictionary(pair => pair.Key, pair => OptimizerValues.Copy(pair.Value)),
    };

    /// Canonical JSON (sorted keys), used for undo snapshots, dirty tracking and comparisons.
    public string Snapshot => StudioJson.Canonical(ToJson());

    public bool SameAs(OptimizerSpec? other) => other is not null && Snapshot == other.Snapshot;

    public bool IsFit => Mode == "fit";

    /// The model (fit) or the objective (minimize).
    public OptimizerFunction Function
    {
        get => IsFit ? Model : Objective;
        set
        {
            if (IsFit) Model = value;
            else Objective = value;
        }
    }

    public string FunctionKey => IsFit ? "model" : "objective";

    /// Weights as a variable name, if they are one.
    public string? WeightsName => Json.AsString(Weights);

    public List<string> ParameterNames => [.. Parameters.Select(parameter => parameter.Name)];
    public int FreeCount => Parameters.Count(parameter => !parameter.Fixed);
    public bool HasBounds => Parameters.Any(parameter => !parameter.Fixed && parameter.Bounded);
    public bool HasLinear => Linear.Count > 0;
    public bool HasNonlinear => Nonlinear.Count > 0;

    /// Names the model or objective receives as data: inputs (fit), or all data variables (minimize).
    public List<string> DataNames
    {
        get
        {
            var result = new List<string>(Inputs);
            if (!IsFit) result.AddRange(Outputs.Where(name => !result.Contains(name)));
            return result;
        }
    }

    /// `def model(t, a, k, c):` template for the code form, returning `body`.
    public string CodeTemplate(string? body = null)
    {
        var arguments = (IsFit ? Inputs : []).Concat(ParameterNames);
        var header = $"def {FunctionKey}({string.Join(", ", arguments)}):";
        var doc = IsFit
            ? "    \"\"\"Return the model output for the inputs and parameters (shape (N,) or (N, outputs)).\"\"\""
            : "    \"\"\"Return the objective value to minimize (a number).\"\"\"";
        var expression = body?.Trim() ?? "";
        if (expression.Length == 0) expression = IsFit ? (Inputs.Count > 0 ? $"0.0 * {Inputs[0]}" : "0.0") : "0.0";
        return $"{header}\n{doc}\n    return {expression}\n";
    }

    /// Whether `text` is a Python identifier (ASCII letters, digits, `_`; not a keyword).
    public static bool IsIdentifier(string text) =>
        text.Length > 0 && (text[0] == '_' || char.IsAsciiLetter(text[0]))
        && text.All(character => character == '_' || char.IsAsciiLetterOrDigit(character)) && !Keywords.Contains(text);

    // MARK: Defaults

    /// A new problem: least squares fit (or a minimization) with no data yet.
    public static OptimizerSpec NewProblem(string name, string mode = "fit") => new()
    {
        Name = name, Mode = mode, Solver = mode == "fit" ? "least_squares" : "nelder_mead",
    };

    /// Renames a parameter in the table, the expressions and the constraints.
    public void RenameParameter(string old, string name)
    {
        var parameter = Parameters.FirstOrDefault(item => item.Name == old);
        if (parameter is null) return;
        parameter.Name = name;
        var pattern = new Regex($"(?<![A-Za-z0-9_.]){Regex.Escape(old)}(?![A-Za-z0-9_])");
        string Replace(string text) => pattern.Replace(text, name.Replace("$", "$$"));
        Model.Expression = Replace(Model.Expression);
        Objective.Expression = Replace(Objective.Expression);
        foreach (var item in Nonlinear) item.Expression = Replace(item.Expression);
        foreach (var item in Linear)
        {
            item.Terms = [.. item.Terms.Select(term => term.Name == old ? term with { Name = name } : term)];
        }
    }
}

// MARK: - Document

/// The edited spec with undo/redo (spec snapshots), dirty tracking and file locations.
public sealed class OptimizerDocument
{
    private const int UndoLevels = 200;
    public OptimizerSpec Spec { get; private set; }
    /// The definition script (`<name>_problem.py`), null until saved or opened.
    public string? Path { get; set; }
    /// Where the tool writes its files (the definition script's folder, or the session folder).
    public string Directory { get; set; }
    /// Called after every change (edit, undo, redo, load) with the previous spec.
    public Action<OptimizerSpec>? OnChange { get; set; }
    private readonly List<(string Action, OptimizerSpec Spec)> undoStack = [];
    private readonly List<(string Action, OptimizerSpec Spec)> redoStack = [];
    private string? savedSnapshot;
    private string? coalesceKey;
    private DateTime coalesceTime = DateTime.MinValue;

    public OptimizerDocument(OptimizerSpec spec, string? path, string directory)
    {
        Spec = spec;
        Path = path;
        Directory = path is not null ? System.IO.Path.GetDirectoryName(path) ?? directory : directory;
        if (path is not null) savedSnapshot = spec.Snapshot;
    }

    public bool IsDirty => savedSnapshot != Spec.Snapshot;
    public bool CanUndo => undoStack.Count > 0;
    public bool CanRedo => redoStack.Count > 0;
    public string? UndoActionName => undoStack.Count > 0 ? undoStack[^1].Action : null;
    public string? RedoActionName => redoStack.Count > 0 ? redoStack[^1].Action : null;

    /// Changes the spec as one undoable step named `action`. Edits with the same `coalescing` key within 1.5 s (typing in
    /// a field) form one undo step.
    public void Edit(string action, string? coalescing, Action<OptimizerSpec> change)
    {
        var next = Spec.Clone();
        change(next);
        if (next.SameAs(Spec)) return;
        var now = DateTime.UtcNow;
        var merge = coalescing is not null && coalescing == coalesceKey && (now - coalesceTime).TotalSeconds < 1.5 && undoStack.Count > 0;
        if (!merge)
        {
            undoStack.Add((action, Spec));
            if (undoStack.Count > UndoLevels) undoStack.RemoveAt(0);
        }
        redoStack.Clear();
        coalesceKey = coalescing;
        coalesceTime = now;
        Apply(next);
    }

    public void Edit(string action, Action<OptimizerSpec> change) => Edit(action, null, change);

    /// Replaces the spec (e.g. after parsing a script) as an undoable step.
    public void Replace(OptimizerSpec spec, string action) => Edit(action, null, target => CopyInto(spec, target));

    private static void CopyInto(OptimizerSpec source, OptimizerSpec target)
    {
        var copy = source.Clone();
        foreach (var property in typeof(OptimizerSpec).GetProperties().Where(property => property.CanWrite))
        {
            property.SetValue(target, property.GetValue(copy));
        }
    }

    public void Undo()
    {
        if (undoStack.Count == 0) return;
        var (action, previous) = undoStack[^1];
        undoStack.RemoveAt(undoStack.Count - 1);
        redoStack.Add((action, Spec));
        coalesceKey = null;
        Apply(previous);
    }

    public void Redo()
    {
        if (redoStack.Count == 0) return;
        var (action, next) = redoStack[^1];
        redoStack.RemoveAt(redoStack.Count - 1);
        undoStack.Add((action, Spec));
        coalesceKey = null;
        Apply(next);
    }

    /// Loads a spec without undo (opening a script); `saved` marks it as the saved state.
    public void Load(OptimizerSpec spec, bool saved)
    {
        undoStack.Clear();
        redoStack.Clear();
        coalesceKey = null;
        if (saved) savedSnapshot = spec.Snapshot;
        Apply(spec, force: true);
    }

    public void MarkSaved()
    {
        savedSnapshot = Spec.Snapshot;
        coalesceKey = null;
    }

    /// Ends the current coalescing run, so the next edit is a new undo step.
    public void BreakCoalescing() => coalesceKey = null;

    private void Apply(OptimizerSpec next, bool force = false)
    {
        var previous = Spec;
        Spec = next;
        if (force || !previous.SameAs(next)) OnChange?.Invoke(previous);
    }

    // MARK: Files

    public string File(string suffix) => System.IO.Path.Combine(Directory, $"{Spec.Name}{suffix}");
    public string ProblemPath => File("_problem.py");
    public string RunPath => File("_run.py");
    public string ValidatePath => File("_validate.py");
    public string DataPath => File("_data.npz");
    /// The session variable the run script assigns.
    public string ResultName => $"{Spec.Name}_result";

    /// "decay_problem.py" → "decay".
    public static string NameOf(string path)
    {
        var stem = System.IO.Path.GetFileNameWithoutExtension(path);
        return stem.EndsWith("_problem", StringComparison.Ordinal) ? stem[..^8] : stem;
    }

    /// `base1`, `base2`, …: the first name without a definition script in `directory` and not in `taken`.
    public static string UniqueName(string prefix, string directory, IReadOnlySet<string>? taken = null)
    {
        for (var index = 1; index <= 999; index++)
        {
            var name = $"{prefix}{index}";
            if (taken?.Contains(name) != true && !System.IO.File.Exists(System.IO.Path.Combine(directory, $"{name}_problem.py"))) return name;
        }
        return prefix + (DateTimeOffset.UtcNow.ToUnixTimeSeconds() % 100_000).ToString(CultureInfo.InvariantCulture);
    }
}

// MARK: - Worker results

/// One `optim_check` diagnostic.
public sealed record OptimizerDiagnostic(string Path, string Message, OptimizerDiagnostic.Level Severity = OptimizerDiagnostic.Level.Error)
{
    public enum Level { Error, Warning }

    public static OptimizerDiagnostic From(JsonObject entry)
    {
        var message = entry.Str("message") ?? "";
        var severity = entry.Str("severity") is { } text
            ? text is "warning" or "info" ? Level.Warning : Level.Error
            : LooksLikeWarning(message) ? Level.Warning : Level.Error;
        return new OptimizerDiagnostic(entry.Str("path") ?? "", message, severity);
    }

    /// Messages that describe a possible problem but do not stop a run (Problem.warnings and unused parameters in
    /// optim_studio.py).
    private static bool LooksLikeWarning(string message) =>
        new[] { "row(s) with missing", "observations for", "does not appear in the", "NaN or inf at the initial", "involves only fixed" }
            .Any(message.Contains);

    /// The step the diagnostic belongs to: data, model, parameters or null (general).
    public string? Step(string mode)
    {
        var head = Path.Split('.', '[')[0];
        return head switch
        {
            "data" => "data",
            "model" or "objective" => "model",
            "parameters" or "constraints" or "solver" or "validation" => "parameters",
            _ => null,
        };
    }
}

/// Result of `optim_check`.
public sealed class OptimizerCheck
{
    public List<OptimizerDiagnostic> Diagnostics { get; }
    public List<string> Inputs { get; }
    public List<string> Parameters { get; }
    public List<string> Functions { get; }
    public List<string> Unknown { get; }
    /// Variable name → shape.
    public Dictionary<string, List<int>> Shapes { get; } = [];
    public JsonObject Preview { get; }
    /// The spec that was checked.
    public OptimizerSpec Checked { get; }

    public OptimizerCheck(JsonObject result, OptimizerSpec spec)
    {
        Diagnostics = [.. result.Objects("diagnostics").Select(OptimizerDiagnostic.From)];
        var names = result.Obj("names");
        Inputs = names.Strings("inputs");
        Parameters = names.Strings("parameters");
        Functions = names.Strings("functions");
        Unknown = names.Strings("unknown");
        foreach (var (key, value) in result.Obj("data") ?? [])
        {
            Shapes[key] = (value as JsonArray)?.Select(StudioFormatting.Double).OfType<double>().Select(number => (int)number).ToList() ?? [];
        }
        Preview = (JsonObject?)result.Obj("preview")?.DeepClone() ?? [];
        Checked = spec;
    }

    public List<OptimizerDiagnostic> Errors => [.. Diagnostics.Where(item => item.Severity == OptimizerDiagnostic.Level.Error)];
    public List<OptimizerDiagnostic> Warnings => [.. Diagnostics.Where(item => item.Severity == OptimizerDiagnostic.Level.Warning)];
    public bool HasErrors => Diagnostics.Any(item => item.Severity == OptimizerDiagnostic.Level.Error);

    public List<OptimizerDiagnostic> DiagnosticsFor(string step, string mode) => [.. Diagnostics.Where(item => item.Step(mode) == step)];
}

/// One solver of `optim_library`.
public sealed class OptimizerSolver
{
    public string Id { get; }
    public string Label { get; }
    public string Family { get; }
    public Dictionary<string, bool> SupportFlags { get; }
    public List<JsonObject> Options { get; }
    public string Help { get; }
    public int? MaxFree { get; }

    private OptimizerSolver(JsonObject entry, string id)
    {
        Id = id;
        Label = entry.Str("label") ?? id;
        Family = entry.Str("family") ?? "local";
        SupportFlags = (entry.Obj("supports") ?? []).Where(pair => StudioFormatting.Bool(pair.Value) is not null)
            .ToDictionary(pair => pair.Key, pair => StudioFormatting.Bool(pair.Value)!.Value);
        Options = [.. entry.Objects("options").Select(option => (JsonObject)option.DeepClone())];
        Help = entry.Str("help") ?? "";
        MaxFree = entry.Int("max_free");
    }

    public static OptimizerSolver? From(JsonObject entry) => entry.Str("id") is { } id ? new OptimizerSolver(entry, id) : null;

    public bool Supports(string key) => SupportFlags.GetValueOrDefault(key);

    /// Why this solver cannot handle `spec`, or null when it can.
    public string? Incompatibility(OptimizerSpec spec)
    {
        if (!Supports(spec.Mode))
        {
            return spec.IsFit ? "Minimizes an objective only; it cannot fit a model to data"
                : "Fits a model to data only; it cannot minimize an objective";
        }
        if (spec.HasBounds && !Supports("bounds")) return "Does not support bounds";
        if (spec.HasLinear && !Supports("linear")) return "Does not support linear constraints";
        if (spec.HasNonlinear && !Supports("nonlinear")) return "Does not support nonlinear constraints";
        if (MaxFree is { } limit && spec.FreeCount > limit) return $"Needs exactly {limit} free parameter";
        return null;
    }
}

/// Result of `optim_library`.
public sealed class OptimizerLibrary
{
    public List<OptimizerSolver> Solvers { get; }
    public List<string> Functions { get; }

    public static readonly OptimizerLibrary Empty = new([], []);

    public OptimizerLibrary(List<OptimizerSolver> solvers, List<string> functions)
    {
        Solvers = solvers;
        Functions = functions;
    }

    public OptimizerLibrary(JsonObject result)
    {
        Solvers = [.. result.Objects("solvers").Select(OptimizerSolver.From).OfType<OptimizerSolver>()];
        Functions = result.Strings("functions");
    }

    public OptimizerSolver? Solver(string id) => Solvers.FirstOrDefault(solver => solver.Id == id);

    public static readonly (string Id, string Title)[] Families = [("least_squares", "Least squares"), ("local", "Local"), ("global", "Global")];
}
