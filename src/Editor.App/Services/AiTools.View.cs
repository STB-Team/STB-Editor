using System.Text.Json;
using System.Text.Json.Nodes;
using StbEditor.Render;
using ToolResult = StbEditor.App.Services.AiBridge.ToolResult;

namespace StbEditor.App.Services;

internal static partial class AiTools
{
    private static readonly Tool[] ViewTools =
    [
        new("set_view_options", "Read or change only the current Render Window display options. Use markers=false, collision=false, navmesh=false for an uncluttered screenshot, or enable collision/navmesh for inspection. Omitted fields are unchanged. Does not edit the plugin.",
            Schema(("markers", "boolean", "draw editor markers and primitives", false),
                ("collision", "boolean", "draw decoded Havok collision", false),
                ("navmesh", "boolean", "draw navmesh overlay", false),
                ("disabled", "boolean", "show initially disabled references", false),
                ("light_radius", "boolean", "draw light radii", false),
                ("cell_borders", "boolean", "draw cell boundaries", false),
                ("highlight_actors", "boolean", "tint NPCs and creatures", false),
                ("particles", "boolean", "show particles", false),
                ("animate", "boolean", "animate effects", false),
                ("shading", "string", "Lit, Unlit, Normals or Untextured", false)), false, SetViewOptions),
    ];

    private static Task<ToolResult> SetViewOptions(EditorApp app, JsonElement args)
    {
        if (app.RenderWindow.RenderOptions is not { } options) return Fail("the Render Window is not ready");
        if (args.ValueKind != JsonValueKind.Object) return Fail("arguments must be an object");
        var setters = new (string Name, Func<bool> Get, Action<bool> Set)[]
        {
            ("markers", () => options.ShowMarkers, b => options.ShowMarkers = b),
            ("collision", () => options.ShowCollision, b => options.ShowCollision = b),
            ("navmesh", () => options.ShowNavmesh, b => options.ShowNavmesh = b),
            ("disabled", () => options.ShowInitiallyDisabled, b => options.ShowInitiallyDisabled = b),
            ("light_radius", () => options.ShowLightRadius, b => options.ShowLightRadius = b),
            ("cell_borders", () => options.CellBorders, b => options.CellBorders = b),
            ("highlight_actors", () => options.HighlightActors, b => options.HighlightActors = b),
            ("particles", () => options.ShowParticles, b => options.ShowParticles = b),
            ("animate", () => options.Animate, b => options.Animate = b),
        };
        var shading = options.Shading;
        foreach (var property in args.EnumerateObject())
        {
            if (property.NameEquals("shading"))
            {
                if (property.Value.ValueKind != JsonValueKind.String || !Enum.GetNames<ShadingMode>().Any(n => n.Equals(property.Value.GetString(), StringComparison.OrdinalIgnoreCase)) ||
                    !Enum.TryParse(property.Value.GetString(), true, out shading)) return Fail("shading must be Lit, Unlit, Normals or Untextured");
            }
            else if (!setters.Any(s => s.Name == property.Name) || property.Value.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                return Fail($"unknown view option or not a boolean: {property.Name}");
        }
        // Validate everything before applying any of the changes.
        foreach (var setter in setters)
            if (args.TryGetProperty(setter.Name, out var value)) setter.Set(value.GetBoolean());
        options.Shading = shading;
        var result = new JsonObject { ["shading"] = options.Shading.ToString() };
        foreach (var setter in setters) result[setter.Name] = setter.Get();
        return Ok(result);
    }
}
