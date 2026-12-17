using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace PyCalcuraStudio;

// Shared foundation of Optimizer Studio and Network Lab (STUDIO.md, "Desktop"; the counterpart of StudioSupport.swift):
// the host interface the tool windows use to talk to the IDE, job event routing and formatting. The reusable views
// are in StudioViews.cs and StudioForms.cs, the IDE side in MainWindow.Studio.cs.

// MARK: - Host interface

/// Session state as seen by a tool window (enables Run, Stop, Save).
public readonly record struct StudioSessionState(bool Ready = false, bool Busy = false, bool Debugging = false,
                                                 bool AppRunning = false, string? JobTag = null, string? JobTitle = null,
                                                 bool JobRunning = false)
{
    /// A tool may start a script now.
    public bool CanRun => Ready && !Busy && !Debugging && !AppRunning;

    /// Python is idle: no script, console command, debugger or app window holds the session.
    public bool Quiet => Ready && !Busy && !Debugging && !AppRunning;
}

/// Progress of the running job, as the status bar shows it.
public sealed class StudioJobInfo
{
    public int Id { get; }
    public string Kind { get; }
    public string Title { get; }
    public string? Tag { get; }
    public int? Total { get; private set; }
    public int Step { get; private set; }
    public double Elapsed { get; private set; }
    public JsonObject Metrics { get; private set; } = [];

    public StudioJobInfo(JsonObject started)
    {
        Id = started.Int("job") ?? 0;
        Kind = started.Str("kind") ?? "";
        Title = started.Str("title") ?? "Job";
        Tag = started.Str("tag");
        Total = started.Int("total");
    }

    public void Update(JsonObject progress)
    {
        Step = progress.Int("step") ?? Step;
        if (progress.Int("total") is { } total) Total = total;
        Elapsed = StudioFormatting.Double(progress["elapsed"]) ?? Elapsed;
        if (progress.Obj("metrics") is { } metrics) Metrics = (JsonObject)metrics.DeepClone();
    }
}

/// A change a tool window may want to follow.
public abstract record StudioChange
{
    public sealed record Variables(IReadOnlyList<WorkspaceVariable> Values) : StudioChange;
    public sealed record Session(StudioSessionState State) : StudioChange;
    public sealed record Directory(string Path) : StudioChange;
}

/// Keeps a `StudioObserve` registration alive; the handler is removed on `Invalidate()`/`Dispose()`.
public sealed class StudioObservation(Action cancel) : IDisposable
{
    private Action? cancel = cancel;

    public void Invalidate()
    {
        cancel?.Invoke();
        cancel = null;
    }

    public void Dispose() => Invalidate();
}

/// What Optimizer Studio and Network Lab need from the IDE window (implemented by MainWindow.Studio.cs). All calls and
/// callbacks run on the UI thread.
public interface IStudioHost
{
    /// Sends a worker request (`optim_*`, `nn_*`, `job_status`, `snapshot`, …). Fails at once when Python is not ready.
    /// While a job runs the worker accepts only its job methods (STUDIO.md, "Jobs").
    Task<Reply> StudioRequest(string method, JsonObject? parameters = null);
    /// The session's working directory (where new tool files go by default).
    string StudioDirectory { get; }
    /// Workspace variables from the last snapshot (name, type, shape, preview).
    IReadOnlyList<WorkspaceVariable> StudioVariables { get; }
    StudioSessionState StudioSession { get; }
    /// The running job, if any.
    StudioJobInfo? StudioJob { get; }
    /// Calls `handler` on every change of variables, session state or directory until the observation ends.
    StudioObservation StudioObserve(Action<StudioChange> handler);
    /// Shows a generated script in an editor tab: an open tab gets `text` (or the file's content when null) and is marked
    /// saved; otherwise the file is opened (and written first when `text` differs from it). `reveal` selects the tab and
    /// brings the IDE window to the front.
    EditorTab? StudioShowScript(string path, string? text, bool reveal);
    /// Executes a saved script file like Run does (console output, busy state, snapshot and figures). Returns false (and
    /// does not call `completion`) when the session cannot run it now.
    bool StudioRunScript(string path, Action<Reply> completion);
    /// Asks the running job to stop (`job_stop`); the job then ends with `job_finished` status `stopped`. Returns the error
    /// of the request, if any.
    Task<Exception?> StudioStop();
    /// Writes a message to the console (e.g. "Saved decay_problem.py").
    void StudioLog(string text, bool isError);
    /// Takes a snapshot of the session, so figures a tool created open in plot windows.
    void StudioRefresh();
    /// A tool window closed; the IDE forgets it.
    void StudioClosed(IStudioToolWindow window);
}

/// A window that follows `job_*` events whose `tag` equals its `StudioTag` (the spec name).
public interface IStudioJobListener
{
    string StudioTag { get; }
    /// `name` is `job_started`, `job_progress` or `job_finished`; `frame` is the event message. When Python stops during
    /// a job the IDE sends a synthetic `job_finished` with status `failed` and summary `message`.
    void StudioJobEvent(string name, JsonObject frame);
}

/// A tool window the IDE keeps track of (Optimizer Studio, Network Lab).
public interface IStudioToolWindow : IStudioJobListener
{
    /// Whether the window edits the definition script at `path`.
    bool Edits(string path);
    /// Brings the window to the front.
    void Activate();
    /// Asks before discarding unsaved changes (quitting the app); false when cancelled.
    Task<bool> ConfirmDiscard();
    /// Closes without asking.
    void CloseNow();
}

// MARK: - Formatting

public static class StudioFormatting
{
    public const string Missing = "—";

    /// A JSON number as double; null for null, booleans and non-numbers (numeric strings are parsed).
    public static double? Double(JsonNode? value)
    {
        if (value is not JsonValue item) return null;
        if (item.GetValueKind() is JsonValueKind.True or JsonValueKind.False) return null;
        if (Json.AsDouble(item) is { } number) return number;
        if (Json.AsString(item) is { } text
            && double.TryParse(text.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed)) return parsed;
        return null;
    }

    /// A JSON boolean, if the value is one.
    public static bool? Bool(JsonNode? value) =>
        value is JsonValue item && item.GetValueKind() is JsonValueKind.True or JsonValueKind.False ? item.GetValue<bool>() : null;

    /// Number with `digits` significant digits; null, NaN and non-numbers give "—".
    public static string Number(JsonNode? value, int digits = 4)
    {
        if (Bool(value) is { } flag) return flag ? "true" : "false";
        return Double(value) is { } number ? Number(number, digits) : Missing;
    }

    public static string Number(double value, int digits = 4)
    {
        if (double.IsNaN(value)) return Missing;
        if (double.IsInfinity(value)) return value > 0 ? "∞" : "−∞";
        if (value == 0) return "0";
        if (value == Math.Round(value) && Math.Abs(value) < 1e9) return ((long)value).ToString(CultureInfo.InvariantCulture);
        return General(value, Math.Max(1, digits));
    }

    public static string Number(double? value, int digits = 4) => value is { } number ? Number(number, digits) : Missing;

    /// printf's `%.Ng`: `digits` significant digits, exponent form outside 1e-4 … 1e`digits`, no trailing zeros.
    public static string General(double value, int digits)
    {
        if (!double.IsFinite(value)) return Number(value);
        if (value == 0) return "0";
        var scientific = value.ToString("E" + (digits - 1), CultureInfo.InvariantCulture);
        var exponent = int.Parse(scientific[(scientific.IndexOf('E') + 1)..], CultureInfo.InvariantCulture);
        if (exponent < -4 || exponent >= digits)
        {
            var mantissa = TrimZeros(scientific[..scientific.IndexOf('E')]);
            return $"{mantissa}e{(exponent < 0 ? "-" : "+")}{Math.Abs(exponent):00}";
        }
        return TrimZeros(value.ToString("F" + Math.Max(0, digits - 1 - exponent), CultureInfo.InvariantCulture));
    }

    private static string TrimZeros(string text) => text.Contains('.') ? text.TrimEnd('0').TrimEnd('.') : text;

    /// Value in [0, 1] as percent ("93.4 %").
    public static string Percent(JsonNode? value, int digits = 1) => Percent(Double(value), digits);

    public static string Percent(double? value, int digits = 1) =>
        value is { } number && double.IsFinite(number)
            ? (number * 100).ToString("F" + digits, CultureInfo.InvariantCulture) + " %" : Missing;

    /// Seconds as "0.42 s", "12.3 s", "4 min 05 s".
    public static string Duration(JsonNode? seconds) => Duration(Double(seconds));

    public static string Duration(double? seconds)
    {
        if (seconds is not { } value || !double.IsFinite(value) || value < 0) return Missing;
        if (value < 10) return value.ToString("F2", CultureInfo.InvariantCulture) + " s";
        if (value < 60) return value.ToString("F1", CultureInfo.InvariantCulture) + " s";
        var total = (int)Math.Round(value);
        return total < 3600 ? $"{total / 60} min {total % 60:00} s" : $"{total / 3600} h {total % 3600 / 60:00} min";
    }

    public static string Shape(IReadOnlyList<int> shape) => shape.Count == 0 ? "Scalar" : string.Join(" × ", shape);

    /// Whether a workspace variable is plausibly numeric data (arrays, numbers, tables of numbers).
    public static bool IsNumeric(WorkspaceVariable variable)
    {
        var type = variable.Type.ToLowerInvariant();
        if (variable.Preview.StartsWith('<') && !type.Contains("ndarray")) return false;
        string[] numeric = ["ndarray", "matrix", "float", "int", "complex", "bool", "number", "series", "dataframe",
                            "categorical", "list", "tuple"];
        return numeric.Any(type.Contains);
    }

    /// Parses a number field: "inf"/"∞" give infinity, "−" is a minus sign; null when it is not a number.
    public static double? ParseNumber(string text)
    {
        var trimmed = text.Trim().Replace('−', '-').Replace("∞", "inf");
        switch (trimmed.ToLowerInvariant())
        {
            case "inf": case "+inf": return double.PositiveInfinity;
            case "-inf": return double.NegativeInfinity;
        }
        if (trimmed.Length == 0 || trimmed.Contains(',')) return null;
        return double.TryParse(trimmed, NumberStyles.Float, CultureInfo.InvariantCulture, out var value) ? value : null;
    }

    /// Parses a whole number ("12", "-3"); null otherwise.
    public static int? ParseInt(string text) =>
        int.TryParse(text.Trim().Replace('−', '-'), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var value)
            ? value : null;
}

// MARK: - JSON helpers

/// JSON values of the tool specs: canonical text (sorted keys) for snapshots and comparisons.
public static class StudioJson
{
    /// A JSON number for a double; null for NaN and infinities (JSON has no such numbers).
    public static JsonNode? Number(double? value) => value is { } number && double.IsFinite(number) ? JsonValue.Create(number) : null;

    public static JsonNode? Clone(JsonNode? node) => node?.DeepClone();

    public static bool Same(JsonNode? first, JsonNode? second) => Canonical(first) == Canonical(second);

    /// The value as compact JSON with object keys sorted (stable across key order).
    public static string Canonical(JsonNode? node)
    {
        var buffer = new System.IO.MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            Write(writer, node);
        }
        return Encoding.UTF8.GetString(buffer.ToArray());
    }

    private static void Write(Utf8JsonWriter writer, JsonNode? node)
    {
        switch (node)
        {
            case null:
                writer.WriteNullValue();
                break;
            case JsonObject map:
                writer.WriteStartObject();
                foreach (var (key, value) in map.OrderBy(pair => pair.Key, StringComparer.Ordinal))
                {
                    writer.WritePropertyName(key);
                    Write(writer, value);
                }
                writer.WriteEndObject();
                break;
            case JsonArray list:
                writer.WriteStartArray();
                foreach (var item in list) Write(writer, item);
                writer.WriteEndArray();
                break;
            case JsonValue value:
                if (Json.AsDouble(value) is { } number && value.GetValueKind() == JsonValueKind.Number)
                {
                    if (double.IsFinite(number)) writer.WriteNumberValue(number);
                    else writer.WriteNullValue();
                }
                else
                {
                    value.WriteTo(writer);
                }
                break;
        }
    }

    /// A plain .NET value (int, double, bool, string, int list, null) as a detached node.
    public static JsonNode? From(object? value) => value switch
    {
        double number => Number(number),
        _ => Json.Node(value),
    };
}
