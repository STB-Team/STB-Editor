using System.Numerics;
using System.Text.Json;
using System.Text.Json.Nodes;
using StbEditor.App.Panels;
using ToolResult = StbEditor.App.Services.AiBridge.ToolResult;

namespace StbEditor.App.Services;

internal static partial class AiTools
{
    private static JsonObject PlacementSchema(bool preview)
    {
        var schema = preview
            ? Schema(("title", "string", "what the placement is, for the user", true), ("placements", "any", "new references in the loaded cell or exterior grid", true),
                ("wait_seconds", "number", "wait for the user's decision (default 0, at most 600)", false))
            : Schema(("title", "string", "name of the undo step", true), ("placements", "any", "new references in the loaded cell or exterior grid", true));
        var item = Schema(("base", "string", "placeable base record EditorID or FormID", true), ("position", "vector", "world x, y, z", true),
            ("rotation_deg", "vector", "absolute x, y, z rotations in degrees (default zero)", false), ("scale", "number", "0.01 through 10 (default 1)", false));
        item["properties"]!["object_id"] = new JsonObject { ["type"] = "integer", ["minimum"] = 1, ["maximum"] = 0xFFFFFF,
            ["description"] = "Optional unused local object ID allocated by an external authoring tool, without a load-order prefix" };
        item["additionalProperties"] = false;
        item["properties"]!["scale"]!["minimum"] = 0.01;
        item["properties"]!["scale"]!["maximum"] = 10;
        schema["properties"]!["placements"] = new JsonObject
        {
            ["type"] = "array", ["minItems"] = 1, ["maxItems"] = 512, ["items"] = item,
            ["description"] = "each item creates a distinct reference; exterior positions must be in the loaded grid",
        };
        return schema;
    }

    private static readonly Tool[] PlacementTools =
    [
        new("propose_placements", "Previews new objects in a loaded cell without allocating IDs or editing the document. No active file is needed for preview. If none is selected, Apply prompts the user to choose one and press Apply again (one undo step). Reject discards every object. A pending proposal must be decided first.",
            PlacementSchema(true), false, (app, args) => PlacementBatch(app, args, true)),
        new("place_objects", "Places a batch of new base-record references directly, as one undoable edit. All placements must be valid; nothing is placed if any fails. Needs an active file and a loaded cell. Use propose_placements for user review before editing.",
            PlacementSchema(false), true, (app, args) => PlacementBatch(app, args, false)),
    ];

    private static async Task<ToolResult> PlacementBatch(EditorApp app, JsonElement args, bool preview)
    {
        try
        {
            if (args.ValueKind != JsonValueKind.Object || !args.TryGetProperty("placements", out var placements) || placements.ValueKind != JsonValueKind.Array
                || placements.GetArrayLength() is < 1 or > 512)
                return ToolResult.Text("placements must be an array of 1 to 512 objects", true);
            if (Str(args, "title") is not { } title || string.IsNullOrWhiteSpace(title))
                return ToolResult.Text("title is required", true);
            var wait = preview ? PlacementNumber(args, "wait_seconds", 0, "proposal") : 0;
            if (wait is < 0 or > 600) return ToolResult.Text("wait_seconds must be between 0 and 600", true);

            var items = new List<RenderWindow.PlacementItem>(placements.GetArrayLength());
            foreach (var entry in placements.EnumerateArray())
            {
                var label = $"placements[{items.Count}]";
                if (entry.ValueKind != JsonValueKind.Object) throw new ArgumentException($"{label} must be an object");
                foreach (var property in entry.EnumerateObject())
                    if (property.Name is not ("base" or "position" or "rotation_deg" or "scale" or "object_id"))
                        throw new ArgumentException($"{label}: unknown field '{property.Name}'");
                if (Key(app, Str(entry, "base")) is not { } baseKey) throw new ArgumentException($"{label}: unknown base record");
                var position = PlacementVector(entry, "position", null, label);
                var rotation = PlacementVector(entry, "rotation_deg", Vector3.Zero, label) * (MathF.PI / 180);
                var scale = PlacementNumber(entry, "scale", 1, label);
                uint? objectId = null;
                if (entry.TryGetProperty("object_id", out var requested))
                {
                    if (requested.ValueKind != JsonValueKind.Number || !requested.TryGetUInt32(out var id) || id is 0 or > 0xFFFFFF)
                        throw new ArgumentException($"{label}.object_id must be an unsigned 24-bit local object ID");
                    objectId = id;
                }
                items.Add(new RenderWindow.PlacementItem(baseKey, position, rotation, scale, objectId));
            }

            if (!preview)
            {
                var placed = app.RenderWindow.PlaceBatch(app, title, items);
                var objects = new JsonArray();
                var ids = new JsonArray();
                foreach (var obj in placed)
                {
                    ids.Add(Id(app, obj.Reference));
                    objects.Add(Describe(app, obj));
                }
                return ToolResult.Json(new JsonObject { ["placed"] = objects, ["ref_ids"] = ids, ["undo"] = app.Document.History.UndoName });
            }

            var proposal = app.RenderWindow.ProposePlacements(app, title, items);
            if (wait > 0) await Task.WhenAny(proposal.Decided.Task, Task.Delay(TimeSpan.FromSeconds(wait)));
            var referenceIds = new JsonArray();
            foreach (var key in proposal.PlacedReferences) referenceIds.Add(key.ToString());
            return ToolResult.Json(new JsonObject
            {
                ["proposal"] = proposal.Id, ["status"] = proposal.Status, ["objects"] = items.Count,
                ["ref_ids"] = referenceIds,
            });
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
        {
            return ToolResult.Text(ex.Message, true);
        }
    }

    private static Vector3 PlacementVector(JsonElement args, string name, Vector3? fallback, string label)
    {
        if (!args.TryGetProperty(name, out var value) && fallback is { } defaultValue) return defaultValue;
        if (value.ValueKind != JsonValueKind.Array || value.GetArrayLength() != 3)
            throw new ArgumentException($"{label}.{name} must be [x, y, z]");
        return new Vector3(PlacementFiniteNumber(value[0], $"{label}.{name}[0]"), PlacementFiniteNumber(value[1], $"{label}.{name}[1]"),
            PlacementFiniteNumber(value[2], $"{label}.{name}[2]"));
    }

    private static float PlacementNumber(JsonElement args, string name, float fallback, string label) =>
        args.TryGetProperty(name, out var value) ? PlacementFiniteNumber(value, $"{label}.{name}") : fallback;

    private static float PlacementFiniteNumber(JsonElement value, string label) =>
        value.ValueKind == JsonValueKind.Number && value.TryGetSingle(out var number) && float.IsFinite(number) ? number
            : throw new ArgumentException($"{label} must be a finite number");
}
