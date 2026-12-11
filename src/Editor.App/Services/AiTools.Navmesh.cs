using System.Text.Json;
using System.Text.Json.Nodes;
using Mutagen.Bethesda.Plugins;
using Mutagen.Bethesda.Skyrim;
using StbEditor.Core;
using StbEditor.Render;
using ToolResult = StbEditor.App.Services.AiBridge.ToolResult;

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

    private static bool NavmeshPage(JsonElement a, string offsetName, string limitName, int defaultLimit, int maxLimit,
        out int offset, out int limit)
    {
        // A zero limit is useful to omit one of get_navmesh's independent pages.
        offset = 0;
        limit = defaultLimit;
        return a.ValueKind == JsonValueKind.Object
            && (!a.TryGetProperty(offsetName, out var o) || (o.ValueKind == JsonValueKind.Number && o.TryGetInt32(out offset) && offset >= 0))
            && (!a.TryGetProperty(limitName, out var l) || (l.ValueKind == JsonValueKind.Number && l.TryGetInt32(out limit) && limit >= 0 && limit <= maxLimit));
    }

    private static int NavmeshPageEnd(int count, int offset, int limit) => Math.Min(offset, count) + Math.Min(Math.Max(count - offset, 0), limit);

    private static int? NavmeshNextOffset(int count, int end, int limit) => limit > 0 && end < count ? end : null;

    private static JsonObject NavmeshSummary(NavmeshView view) => new()
    {
        ["form_key"] = view.Key.ToString(),
        ["cell"] = view.Cell.ToString(),
        ["worldspace"] = view.World?.ToString(),
        ["vertex_count"] = view.Record.Data!.Vertices.Count,
        ["triangle_count"] = view.Record.Data.Triangles.Count,
        ["edge_link_count"] = view.Record.Data.EdgeLinks.Count,
    };

    private static string? NavmeshFilter(EditorApp app, JsonElement a, out List<NavmeshView> found)
    {
        found = [];
        var window = app.RenderWindow;
        if (window.PrepareAiNavmeshes(app, false) is { } error) return error;
        FormKey? cell = null, navmesh = null;
        if (Str(a, "cell") is { } cellId && (cell = Key(app, cellId)) is null) return $"no such cell: {cellId}";
        if (Str(a, "navmesh") is { } navmeshId && (navmesh = Key(app, navmeshId)) is null) return $"no such navmesh: {navmeshId}";
        found = window.Scene!.Navmeshes.Where(n => n.Record.Data is not null && (cell is null || n.Cell == cell) && (navmesh is null || n.Key == navmesh))
            .OrderBy(n => n.Key.ModKey.FileName.String, StringComparer.OrdinalIgnoreCase).ThenBy(n => n.Key.ID).ToList();
        if (navmesh is not null && found.Count == 0) return $"navmesh {navmesh} is not loaded for this filter";
        return null;
    }

    private static Task<ToolResult> ListNavmeshes(EditorApp app, JsonElement a)
    {
        if (!NavmeshPage(a, "offset", "limit", 100, 500, out var offset, out var limit)) return Fail("offset must be nonnegative and limit 0..500 (integers)");
        if (NavmeshFilter(app, a, out var meshes) is { } error) return Fail(error);
        var list = new JsonArray();
        var end = NavmeshPageEnd(meshes.Count, offset, limit);
        for (var i = offset; i < end; i++) list.Add(NavmeshSummary(meshes[i]));
        return Ok(new JsonObject
        {
            ["cell"] = app.RenderWindow.LoadedCell?.ToString(), ["count"] = meshes.Count,
            ["offset"] = offset, ["next_offset"] = NavmeshNextOffset(meshes.Count, end, limit), ["navmeshes"] = list,
        });
    }

    private static Task<ToolResult> GetNavmesh(EditorApp app, JsonElement a)
    {
        if (Str(a, "navmesh") is not { Length: > 0 }) return Fail("navmesh is required");
        if (!NavmeshPage(a, "vertex_offset", "vertex_limit", 200, 1000, out var vertexOffset, out var vertexLimit)
            || !NavmeshPage(a, "triangle_offset", "triangle_limit", 200, 1000, out var triangleOffset, out var triangleLimit))
            return Fail("vertex/triangle offsets must be nonnegative and limits 0..1000 (integers)");
        if (NavmeshFilter(app, a, out var meshes) is { } error) return Fail(error);
        var view = meshes[0];
        var data = view.Record.Data!;
        Dictionary<FormKey, NavmeshView>? loaded = null;
        var vertices = new JsonArray();
        var vertexEnd = NavmeshPageEnd(data.Vertices.Count, vertexOffset, vertexLimit);
        for (var i = vertexOffset; i < vertexEnd; i++)
        {
            var p = data.Vertices[i];
            vertices.Add(new JsonObject { ["index"] = i, ["position"] = new JsonArray(p.X, p.Y, p.Z) });
        }

        JsonObject? Edge(INavmeshTriangleGetter t, int index, NavmeshTriangle.Flag flag)
        {
            if (!t.Flags.HasFlag(flag))
                return index < 0 ? null : new JsonObject { ["kind"] = "local", ["triangle_index"] = index, ["target_in_range"] = index < data.Triangles.Count };
            var edge = new JsonObject { ["kind"] = "external", ["edge_link_index"] = index };
            if (index < 0 || index >= data.EdgeLinks.Count)
            {
                edge["valid_edge_link"] = false;
                return edge;
            }
            var link = data.EdgeLinks[index];
            edge["valid_edge_link"] = true;
            edge["navmesh"] = link.Mesh.FormKey.ToString();
            edge["triangle_index"] = link.TriangleIndex;
            loaded ??= app.RenderWindow.Scene!.Navmeshes.ToDictionary(n => n.Key);
            var target = loaded.GetValueOrDefault(link.Mesh.FormKey)?.Record.Data;
            edge["target_loaded"] = target is not null;
            if (target is not null) edge["target_in_range"] = link.TriangleIndex >= 0 && link.TriangleIndex < target.Triangles.Count;
            return edge;
        }

        var tris = new JsonArray();
        var triangleEnd = NavmeshPageEnd(data.Triangles.Count, triangleOffset, triangleLimit);
        for (var i = triangleOffset; i < triangleEnd; i++)
        {
            var t = data.Triangles[i];
            var v = t.Vertices;
            tris.Add(new JsonObject
            {
                ["index"] = i, ["vertices"] = new JsonArray(v.X, v.Y, v.Z), ["flags"] = (int)t.Flags, ["flag_names"] = t.Flags.ToString(),
                ["edges"] = new JsonArray(Edge(t, t.EdgeLink_0_1, NavmeshTriangle.Flag.EdgeLink_0_1),
                    Edge(t, t.EdgeLink_1_2, NavmeshTriangle.Flag.EdgeLink_1_2), Edge(t, t.EdgeLink_2_0, NavmeshTriangle.Flag.EdgeLink_2_0)),
            });
        }
        var result = NavmeshSummary(view);
        result["vertex_offset"] = vertexOffset;
        result["vertex_next_offset"] = NavmeshNextOffset(data.Vertices.Count, vertexEnd, vertexLimit);
        result["vertices"] = vertices;
        result["triangle_offset"] = triangleOffset;
        result["triangle_next_offset"] = NavmeshNextOffset(data.Triangles.Count, triangleEnd, triangleLimit);
        result["triangles"] = tris;
        return Ok(result);
    }

    private static Task<ToolResult> CheckNavmeshes(EditorApp app, JsonElement a)
    {
        if (!NavmeshPage(a, "offset", "limit", 100, 500, out var offset, out var limit)) return Fail("offset must be nonnegative and limit 0..500 (integers)");
        if (NavmeshFilter(app, a, out var meshes) is { } error) return Fail(error);
        var errorsOnly = Bool(a, "errors_only") == true;
        int errors = 0, warnings = 0, count = 0;
        var list = new JsonArray();
        foreach (var mesh in meshes)
            foreach (var issue in NavmeshCheck.Check(mesh.Record.Data!))
            {
                if (issue.Error) errors++; else warnings++;
                if (errorsOnly && !issue.Error) continue;
                if (count++ < offset || list.Count >= limit) continue;
                list.Add(new JsonObject
                {
                    ["navmesh"] = mesh.Key.ToString(), ["cell"] = mesh.Cell.ToString(),
                    ["triangle_index"] = issue.Triangle, ["vertex_index"] = issue.Vertex,
                    ["severity"] = issue.Error ? "error" : "warning", ["problem"] = issue.Problem, ["detail"] = issue.Detail,
                });
            }
        return Ok(new JsonObject
        {
            ["mesh_count"] = meshes.Count, ["errors"] = errors, ["warnings"] = warnings,
            ["count"] = count, ["offset"] = offset, ["next_offset"] = NavmeshNextOffset(count, NavmeshPageEnd(count, offset, limit), limit), ["issues"] = list,
        });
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
        return window.GenerateAiNavmesh(app, settings) ? Ok(NavmeshGenerationStatus(app)) : Fail("could not start generation for the open cell; see the editor log");
    }

    private static JsonObject NavmeshGenerationStatus(EditorApp app)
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
