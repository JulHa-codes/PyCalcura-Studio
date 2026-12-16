using System.Text.Json.Nodes;

namespace PyCalcuraStudio;

/// Outcome of a worker request: the result object or the error.
public readonly record struct Reply(JsonObject? Value, Exception? Error)
{
    public bool Ok => Error is null && Value is not null;
    public JsonObject Result => Value ?? [];
    public string Message => Error?.Message ?? "";
    public WorkerError? WorkerError => Error as WorkerError;
}

/// Sends a request to the current session. A reply that belongs to an earlier session (after a restart)
/// is never delivered, like on macOS.
public delegate Task<Reply> IdeRequest(string method, JsonObject? parameters = null);

/// One entry of the workspace snapshot.
public sealed record WorkspaceVariable(string Name, string Type, IReadOnlyList<int> Shape, bool Editable, string Preview)
{
    public static WorkspaceVariable? From(JsonObject data)
    {
        var name = data.Str("name");
        if (name is null) return null;
        return new WorkspaceVariable(name, data.Str("type") ?? "", data.Ints("shape"), data.Bool("editable") ?? false,
                                     data.Str("preview") ?? "");
    }

    public string SizeLabel => Shape.Count == 0 ? "Scalar" : string.Join(" × ", Shape);
    public int Rows => Shape.Count == 2 ? Math.Max(0, Shape[0]) : 1;
    public int Columns => Shape.Count == 2 ? Math.Max(0, Shape[1]) : Math.Max(0, Shape.Count > 0 ? Shape[0] : 1);

    public bool Matches(WorkspaceVariable other) =>
        Name == other.Name && Type == other.Type && Editable == other.Editable && Preview == other.Preview
        && Shape.SequenceEqual(other.Shape);
}
