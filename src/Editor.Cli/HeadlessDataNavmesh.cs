using System.Text.Json;
using Mutagen.Bethesda.Plugins;
using StbEditor.Automation;
using StbEditor.Render;

namespace StbEditor.Cli;

internal sealed partial class HeadlessWorkspace
{
    private string? NavmeshFilter(JsonElement a, out IReadOnlyList<NavmeshView> found)
    {
        found = [];
        if (Scene is not { } scene) return "load a cell first";
        FormKey? cell = null, navmesh = null;
        if (Str(a, "cell") is { } cellId && (cell = Resolve(cellId)) is null) return $"no such cell: {cellId}";
        if (Str(a, "navmesh") is { } navmeshId && (navmesh = Resolve(navmeshId)) is null) return $"no such navmesh: {navmeshId}";
        found = SceneNavmeshDescription.Filter(scene, cell, navmesh);
        if (navmesh is not null && found.Count == 0) return $"navmesh {navmesh} is not loaded for this filter";
        return null;
    }

    private ToolResult ListNavmeshes(JsonElement a)
    {
        if (!SceneNavmeshDescription.TryPage(a, "offset", "limit", 100, 500, out var page)) return Fail("offset must be nonnegative and limit 0..500 (integers)");
        if (NavmeshFilter(a, out var meshes) is { } error) return Fail(error);
        return ToolResult.Json(SceneNavmeshDescription.List(Cell, meshes, page));
    }

    private ToolResult GetNavmesh(JsonElement a)
    {
        if (Str(a, "navmesh") is not { Length: > 0 }) return Fail("navmesh is required");
        if (!SceneNavmeshDescription.TryPage(a, "vertex_offset", "vertex_limit", 200, 1000, out var vertices)
            || !SceneNavmeshDescription.TryPage(a, "triangle_offset", "triangle_limit", 200, 1000, out var triangles))
            return Fail("vertex/triangle offsets must be nonnegative and limits 0..1000 (integers)");
        if (NavmeshFilter(a, out var meshes) is { } error) return Fail(error);
        return ToolResult.Json(SceneNavmeshDescription.Get(Scene!, meshes[0], vertices, triangles));
    }

    private ToolResult CheckNavmeshes(JsonElement a)
    {
        if (!SceneNavmeshDescription.TryPage(a, "offset", "limit", 100, 500, out var page)) return Fail("offset must be nonnegative and limit 0..500 (integers)");
        if (NavmeshFilter(a, out var meshes) is { } error) return Fail(error);
        var errorsOnly = a.TryGetProperty("errors_only", out var only) && only.ValueKind == JsonValueKind.True;
        return ToolResult.Json(SceneNavmeshDescription.Check(meshes, errorsOnly, page));
    }
}
