using System.Text.Json;
using System.Text.Json.Nodes;

namespace PyCalcuraStudio;

/// Small accessors for the worker's JSON messages (the counterpart of `[String: Any]` casts on macOS).
/// Every accessor returns null (or the fallback) for a missing key or a value of another type.
public static class Json
{
    public static readonly JsonSerializerOptions Compact = new() { WriteIndented = false };

    public static JsonObject Object(params (string Key, object? Value)[] entries)
    {
        var result = new JsonObject();
        foreach (var (key, value) in entries) result[key] = Node(value);
        return result;
    }

    /// Converts plain .NET values (strings, numbers, booleans, lists, dictionaries, nodes) into JSON nodes.
    public static JsonNode? Node(object? value) => value switch
    {
        null => null,
        JsonNode node => node.DeepClone(),
        string text => JsonValue.Create(text),
        bool flag => JsonValue.Create(flag),
        int number => JsonValue.Create(number),
        long number => JsonValue.Create(number),
        double number => JsonValue.Create(number),
        float number => JsonValue.Create((double)number),
        IDictionary<string, object?> map => new JsonObject(map.Select(pair =>
            new KeyValuePair<string, JsonNode?>(pair.Key, Node(pair.Value)))),
        IDictionary<string, int[]> map => new JsonObject(map.Select(pair =>
            new KeyValuePair<string, JsonNode?>(pair.Key, Node(pair.Value)))),
        System.Collections.IEnumerable items => new JsonArray(items.Cast<object?>().Select(Node).ToArray()),
        _ => JsonValue.Create(value.ToString()),
    };

    public static string? Str(this JsonObject? data, string key) =>
        data?[key] is JsonValue value && value.TryGetValue(out string? text) ? text : null;

    public static int? Int(this JsonObject? data, string key) => AsInt(data?[key]);

    public static double? Double(this JsonObject? data, string key) => AsDouble(data?[key]);

    public static bool? Bool(this JsonObject? data, string key) =>
        data?[key] is JsonValue value && value.TryGetValue(out bool flag) ? flag : null;

    public static JsonObject? Obj(this JsonObject? data, string key) => data?[key] as JsonObject;

    public static JsonArray? Arr(this JsonObject? data, string key) => data?[key] as JsonArray;

    public static IEnumerable<JsonObject> Objects(this JsonObject? data, string key) =>
        data.Arr(key)?.OfType<JsonObject>() ?? [];

    public static List<string> Strings(this JsonObject? data, string key) =>
        data.Arr(key)?.Select(item => item is JsonValue value && value.TryGetValue(out string? text) ? text : null)
            .OfType<string>().ToList() ?? [];

    public static List<int> Ints(this JsonObject? data, string key) =>
        data.Arr(key)?.Select(AsInt).Where(item => item is not null).Select(item => item!.Value).ToList() ?? [];

    /// JSON integers only (a fractional number is not an index).
    public static int? AsInt(JsonNode? node)
    {
        if (node is not JsonValue value) return null;
        if (value.TryGetValue(out int number)) return number;
        if (value.TryGetValue(out long wide) && wide is >= int.MinValue and <= int.MaxValue) return (int)wide;
        if (value.TryGetValue(out JsonElement element) && element.ValueKind == JsonValueKind.Number
            && element.TryGetInt32(out var parsed)) return parsed;
        return null;
    }

    public static double? AsDouble(JsonNode? node)
    {
        if (node is not JsonValue value) return null;
        if (value.TryGetValue(out double number)) return number;
        if (value.TryGetValue(out int integer)) return integer;
        if (value.TryGetValue(out long wide)) return wide;
        if (value.TryGetValue(out JsonElement element) && element.ValueKind == JsonValueKind.Number) return element.GetDouble();
        return null;
    }

    public static string? AsString(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue(out string? text) ? text : null;
}

/// A failed worker request. `Diagnostic` carries structured details, e.g. the location of an .m import error.
public sealed class WorkerError(string message, JsonObject? diagnostic = null) : Exception(message)
{
    public JsonObject? Diagnostic { get; } = diagnostic;
}
