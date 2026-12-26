using System.Text.Json;
using System.Text.Json.Nodes;
using StbEditor.Render;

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
        ForLive(new("propose_placements", "Previews new objects in a loaded cell without allocating IDs or editing the document. No active file is needed for preview. If none is selected, Apply prompts the user to choose one and press Apply again (one undo step). Reject discards every object. A pending proposal must be decided first.",
            PlacementSchema(true), false, (app, args) => RunPlacementBatch(app, args, true)) { Mutates = true },
            s => LiveRange(s, "wait_seconds", 0, 600)),
        new("place_objects", "Places a batch of new base-record references directly, as one undoable edit. All placements must be valid; nothing is placed if any fails. Needs an active file and a loaded cell. Use propose_placements for user review before editing.",
            PlacementSchema(false), true, (app, args) => RunPlacementBatch(app, args, false)),
    ];

    private static async Task<ToolResult> RunPlacementBatch(EditorApp app, JsonElement args, bool preview)
    {
        try
        {
            if (Str(args, "title") is not { } title || string.IsNullOrWhiteSpace(title))
                return ToolResult.Text("title is required", true);
            var wait = 0f;
            if (preview && args.TryGetProperty("wait_seconds", out var value))
            {
                if (value.ValueKind != JsonValueKind.Number || !value.TryGetSingle(out wait) || !float.IsFinite(wait))
                    return ToolResult.Text("proposal.wait_seconds must be a finite number", true);
                if (wait is < 0 or > 600) return ToolResult.Text("wait_seconds must be between 0 and 600", true);
            }
            var items = PlacementBatch.Parse(args, text => Key(app, text));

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

}
