using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace StbEditor.Automation;

public sealed record ToolResult(JsonNode? Data = null, string? Message = null, byte[]? Png = null,
    bool IsError = false, string? Code = null)
{
    public static ToolResult Text(string text, bool error = false, string? code = null) =>
        new(Message: text, IsError: error, Code: code);

    public static ToolResult Image(byte[] png, string caption) => new(Message: caption, Png: png);

    public static ToolResult Json(JsonNode node) => new(Data: node);
}

public record Command<THost>(string Name, string Description, JsonObject Schema, bool Edits,
    Func<THost, JsonElement, Task<ToolResult>> Run, bool Scripts = false)
{
    public bool Live => !Scripts;

    // Mutations include editor state that does not require the separate document-edit permission.
    public bool Mutates { get; init; } = Edits;

    public JsonObject LiveSchema { get; init; } = ClosedSchema(Schema);

    public string? Validate(JsonElement args) => args.ValueKind == JsonValueKind.Object
        ? ValidateValue(args, LiveSchema)
        : "arguments must be an object";

    private static JsonObject ClosedSchema(JsonObject schema)
    {
        var copy = (JsonObject)schema.DeepClone();
        CloseObjects(copy);
        return copy;
    }

    private static void CloseObjects(JsonObject schema)
    {
        if (schema["properties"] is JsonObject properties)
        {
            schema["additionalProperties"] = false;
            foreach (var (_, property) in properties)
                if (property is JsonObject child) CloseObjects(child);
        }
        if (schema["items"] is JsonObject items) CloseObjects(items);
        if (schema["anyOf"] is JsonArray alternatives)
            foreach (var alternative in alternatives)
                if (alternative is JsonObject child) CloseObjects(child);
    }

    // Validates the catalogue's schema vocabulary. Integers use the wire representation accepted by Int32 handlers.
    private static bool HasType(JsonElement value, string type) => type switch
    {
        "object" => value.ValueKind == JsonValueKind.Object,
        "array" => value.ValueKind == JsonValueKind.Array,
        "string" => value.ValueKind == JsonValueKind.String,
        "boolean" => value.ValueKind is JsonValueKind.True or JsonValueKind.False,
        "null" => value.ValueKind == JsonValueKind.Null,
        "number" => value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out var number) && double.IsFinite(number),
        "integer" => value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out _),
        _ => false,
    };

    private static string? ValidateValue(JsonElement value, JsonObject schema)
    {
        if (schema["type"] is JsonValue type && !HasType(value, type.GetValue<string>()))
            return $"expected {type.GetValue<string>()}";
        if (schema["type"] is JsonArray types && !types.Any(t => HasType(value, t!.GetValue<string>())))
            return $"expected one of {types.ToJsonString()}";

        if (schema["enum"] is JsonArray allowed && !allowed.Any(item => item!.GetValue<string>() == value.GetString()))
            return "unsupported value";
        switch (value.ValueKind)
        {
            case JsonValueKind.Object:
                if (schema["required"] is JsonArray required)
                    foreach (var name in required)
                        if (!value.TryGetProperty(name!.GetValue<string>(), out _))
                            return $"missing required field '{name.GetValue<string>()}'";
                if (schema["properties"] is JsonObject properties)
                {
                    var closed = schema["additionalProperties"]?.GetValue<bool>() != true;
                    HashSet<string>? seen = null;
                    foreach (var argument in value.EnumerateObject())
                    {
                        var name = argument.Name;
                        if (!properties.TryGetPropertyValue(name, out var property) && closed)
                            return $"unknown field '{name}'";
                        if (!(seen ??= new(StringComparer.Ordinal)).Add(name))
                            return $"duplicate field '{name}'";
                        if (property is JsonObject child && ValidateValue(argument.Value, child) is { } error)
                            return $"{name}: {error}";
                    }
                }
                break;
            case JsonValueKind.Array:
                var length = value.GetArrayLength();
                if (schema["minItems"] is JsonValue min && length < min.GetValue<int>())
                    return $"expected at least {min} items";
                if (schema["maxItems"] is JsonValue max && length > max.GetValue<int>())
                    return $"expected at most {max} items";
                if (schema["items"] is JsonObject item)
                {
                    var i = 0;
                    foreach (var entry in value.EnumerateArray())
                    {
                        if (ValidateValue(entry, item) is { } error) return $"[{i}]: {error}";
                        i++;
                    }
                }
                break;
            case JsonValueKind.Number:
                if (schema["minimum"] is JsonValue minimum && value.GetDouble() < Bound(minimum))
                    return $"expected a number at least {minimum}";
                if (schema["exclusiveMinimum"] is JsonValue exclusive && value.GetDouble() <= Bound(exclusive))
                    return $"expected a number above {exclusive}";
                if (schema["maximum"] is JsonValue maximum && value.GetDouble() > Bound(maximum))
                    return $"expected a number at most {maximum}";
                break;
        }
        if (schema["anyOf"] is JsonArray alternatives && !alternatives.Any(a => ValidateValue(value, (JsonObject)a!) is null))
            return $"does not match any of {alternatives.ToJsonString()}";
        return null;
    }

    private static double Bound(JsonValue value) => value.TryGetValue<double>(out var number) ? number
        : value.TryGetValue<int>(out var integer) ? integer
        : double.Parse(value.ToJsonString(), CultureInfo.InvariantCulture);
}
