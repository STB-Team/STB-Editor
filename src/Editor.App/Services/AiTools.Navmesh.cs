using System.Text.Json;
using System.Text.Json.Nodes;
using Mutagen.Bethesda.Plugins;
using StbEditor.Core;
using StbEditor.Render;

namespace StbEditor.App.Services;

internal static partial class AiTools
{
    private static readonly Tool[] NavmeshToolsMcp =
    [
        new("list_navmeshes", "Lists the loaded scene's navmeshes, including unsaved edits: canonical FormKeys, owning cells and vertex/triangle counts. Outdoors includes loaded neighbouring cells.",
            Schema(("cell", "string", "optional filter by owning CELL FormKey, EditorID or FormID", false),
                   ("offset", "integer", "skip this many meshes (default 0)", false),
                   ("limit", "integer", "page size (default 100, max 500, 0 counts only)", false)), false, ListNavmeshes),

        new("get_navmesh", "Reads one loaded NAVM. Vertex and triangle indices are zero-based indices in that record; vertices have world-space XYZ coordinates. Triangle edges are in order 0-1, 1-2, 2-0, with local or cross-navmesh triangle links (possibly into unloaded cells); null denotes no link. Vertex and triangle pages are independent.",
            Schema(("navmesh", "string", "NAVM FormKey from list_navmeshes, or FormID", true),
                   ("vertex_offset", "integer", "first vertex index (default 0)", false),
                   ("vertex_limit", "integer", "number of vertices (default 200, max 1000, 0 omits vertices)", false),
                   ("triangle_offset", "integer", "first triangle index (default 0)", false),
                   ("triangle_limit", "integer", "number of triangles (default 200, max 1000, 0 omits triangles)", false)), false, GetNavmesh),

        new("check_navmeshes", "Runs the editor's Check NavMeshes on the loaded scene, including unsaved edits. Reports errors and warnings with owning NAVM FormKey, zero-based triangle/vertex indices and diagnostic details. Does not change records.",
            Schema(("cell", "string", "optional filter by owning CELL FormKey, EditorID or FormID", false),
                   ("navmesh", "string", "optional filter by NAVM FormKey or FormID", false),
                   ("errors_only", "boolean", "omit warnings from the issue page (default false)", false),
                   ("offset", "integer", "skip this many issues (default 0)", false),
                   ("limit", "integer", "page size (default 100, max 500, 0 counts only)", false)), false, CheckNavmeshes),

        new("generate_navmesh", "Starts the editor's normal navmesh generator for the open interior or exterior centre cell. REPLACES the cell's biggest NAVM or creates one in the active file; other navmeshes are retained and may overlap. Generation runs on a worker and normally Finalize follows (each is one undo step). Poll navmesh_generation_status for the result. Does not save the plugin.",
            Schema(("actor_radius", "number", "distance from actor centre to walls in game units (default 20, range 1..4096)", false),
                   ("actor_height", "number", "required free height (default 120, range 1..4096)", false),
                   ("step_height", "number", "height of a step the actor can climb (default 36, range 1..4096)", false),
                   ("max_slope", "number", "steepest walkable slope, in degrees (default 50, range 1..89)", false),
                   ("cell_size", "number", "Recast voxel size (default 8, range 2..4096; smaller is much more expensive)", false),
                   ("keep_unreached", "boolean", "indoors, retain large separate pieces no door reaches (default false); outdoors always true", false)), true, GenerateNavmesh),

        new("navmesh_generation_status", "Polls the most recent generation: generation_id, target cell, idle/running/completed/failed/discarded state and summary. Completed includes whether automatic Finalize succeeded. No edits.",
            Schema(), false, (app, _) => Ok(NavmeshGenerationStatus(app))),

        new("finalize_navmeshes", "Runs the editor's Finalize on edited loaded navmeshes (default) or all navmeshes of the open interior/exterior centre cell: computes door triangles, inter-navmesh links and NAVI entries. One undo step; does not save.",
            Schema(("edited_only", "boolean", "true: edited loaded navmeshes; false: all navmeshes of the open interior or centre cell (default true)", false)), true, FinalizeNavmeshes),
    ];

    private static string? NavmeshFilter(EditorApp app, JsonElement a, out IReadOnlyList<NavmeshView> found)
    {
        found = [];
        var window = app.RenderWindow;
        if (window.PrepareAiNavmeshes(app, false) is { } error) return error;
        FormKey? cell = null, navmesh = null;
        if (Str(a, "cell") is { } cellId && (cell = Key(app, cellId)) is null) return $"no such cell: {cellId}";
        if (Str(a, "navmesh") is { } navmeshId && (navmesh = Key(app, navmeshId)) is null) return $"no such navmesh: {navmeshId}";
        found = SceneNavmeshDescription.Filter(window.Scene!, cell, navmesh);
        if (navmesh is not null && found.Count == 0) return $"navmesh {navmesh} is not loaded for this filter";
        return null;
    }

    private static Task<ToolResult> ListNavmeshes(EditorApp app, JsonElement a)
    {
        if (!SceneNavmeshDescription.TryPage(a, "offset", "limit", 100, 500, out var page)) return Fail("offset must be nonnegative and limit 0..500 (integers)");
        if (NavmeshFilter(app, a, out var meshes) is { } error) return Fail(error);
        return Ok(SceneNavmeshDescription.List(app.RenderWindow.LoadedCell, meshes, page));
    }

    private static Task<ToolResult> GetNavmesh(EditorApp app, JsonElement a)
    {
        if (Str(a, "navmesh") is not { Length: > 0 }) return Fail("navmesh is required");
        if (!SceneNavmeshDescription.TryPage(a, "vertex_offset", "vertex_limit", 200, 1000, out var vertices)
            || !SceneNavmeshDescription.TryPage(a, "triangle_offset", "triangle_limit", 200, 1000, out var triangles))
            return Fail("vertex/triangle offsets must be nonnegative and limits 0..1000 (integers)");
        if (NavmeshFilter(app, a, out var meshes) is { } error) return Fail(error);
        return Ok(SceneNavmeshDescription.Get(app.RenderWindow.Scene!, meshes[0], vertices, triangles));
    }

    private static Task<ToolResult> CheckNavmeshes(EditorApp app, JsonElement a)
    {
        if (!SceneNavmeshDescription.TryPage(a, "offset", "limit", 100, 500, out var page)) return Fail("offset must be nonnegative and limit 0..500 (integers)");
        if (NavmeshFilter(app, a, out var meshes) is { } error) return Fail(error);
        return Ok(SceneNavmeshDescription.Check(meshes, Bool(a, "errors_only") == true, page));
    }

    private static bool NavmeshSetting(JsonElement a, string name, float fallback, float min, float max, out float value)
    {
        value = fallback;
        return a.ValueKind == JsonValueKind.Object && (!a.TryGetProperty(name, out var node)
            || (node.ValueKind == JsonValueKind.Number && node.TryGetSingle(out value) && float.IsFinite(value) && value >= min && value <= max));
    }

    private static Task<ToolResult> GenerateNavmesh(EditorApp app, JsonElement a)
    {
        var window = app.RenderWindow;
        var defaults = new NavmeshGenerationSettings();
        if (!NavmeshSetting(a, "actor_radius", defaults.AgentRadius, 1, 4096, out var radius)
            || !NavmeshSetting(a, "actor_height", defaults.AgentHeight, 1, 4096, out var height)
            || !NavmeshSetting(a, "step_height", defaults.AgentClimb, 1, 4096, out var climb)
            || !NavmeshSetting(a, "max_slope", defaults.MaxSlope, 1, 89, out var slope)
            || !NavmeshSetting(a, "cell_size", defaults.CellSize, 2, 4096, out var size))
            return Fail("invalid generation settings: actor radius/height and step height must be 1..4096, max slope 1..89, cell size 2..4096");
        if (window.PrepareAiNavmeshes(app, true) is { } error) return Fail(error);
        if (!app.Session!.Doors.IsCompletedSuccessfully) return Fail("the door index is not ready; retry later (needed for automatic Finalize)");
        var settings = defaults with
        {
            AgentRadius = radius, AgentHeight = height, AgentClimb = climb, MaxSlope = slope,
            CellSize = size, CellHeight = size / 2,
            KeepUnreachedArea = Bool(a, "keep_unreached") == true || !window.Scene!.IsInterior ? defaults.KeepUnreachedArea : 0,
        };
        if (!window.GenerateAiNavmesh(app, settings)) return Fail("could not start generation for the open cell; see the editor log");
        if (!app.Bridge.Executor.IsPipe) return Ok(NavmeshGenerationStatus(app));
        return window.WaitForGeneration();
    }

    internal static JsonObject NavmeshGenerationStatus(EditorApp app)
    {
        var window = app.RenderWindow;
        return new JsonObject
        {
            ["generation_id"] = window.NavmeshGenerationId == 0 ? null : window.NavmeshGenerationId,
            ["cell"] = window.NavmeshGenerationCell?.ToString(), ["status"] = window.NavmeshGenerationState,
            ["elapsed_seconds"] = window.NavmeshGenerating ? Math.Round(window.NavmeshGenerationTime.TotalSeconds, 1) : null,
            ["finalized"] = window.NavmeshGenerationFinalized, ["summary"] = window.NavmeshGenerationSummary,
        };
    }

    private static Task<ToolResult> FinalizeNavmeshes(EditorApp app, JsonElement a)
    {
        var window = app.RenderWindow;
        if (window.PrepareAiNavmeshes(app, true) is { } error) return Fail(error);
        if (!app.Session!.Doors.IsCompletedSuccessfully) return Fail("the door index is not ready; retry later");
        if (window.FinalizeNavmeshes(app, Bool(a, "edited_only") ?? true) is not { } summary)
            return Ok(new JsonObject { ["status"] = "nothing_to_finalize" });
        window.RefreshNavmeshesNow(app);
        return Ok(new JsonObject { ["status"] = "completed", ["summary"] = summary, ["undo"] = app.Document.History.UndoName });
    }
}
