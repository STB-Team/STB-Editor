using System.Numerics;
using System.Text.Json;
using System.Text.Json.Nodes;
using Mutagen.Bethesda.Plugins;
using StbEditor.App.Panels;
using StbEditor.Render;

namespace StbEditor.App.Services;

internal static partial class AiTools
{
    private static readonly Tool[] GeometryTools =
    [
        ForLive(new("get_object_bounds", "World-space axis-aligned bounds and sizes of loaded references (all static-collection parts), from transformed render vertices and decoded NIF Havok collision separately. No guessed bounds for markers or unavailable assets. Requests only the specified models; retry pending ones. Reports view-hidden/disabled state. Includes the placed model, not a BOS preview.",
            Schema(("ref_ids", "strings", "Loaded reference IDs (max 128 per call)", true)), false, GetObjectBounds), s =>
            {
                var ids = s["properties"]!["ref_ids"]!;
                ids["minItems"] = 1;
                ids["maxItems"] = 128;
            }),

        ForLive(new("raycast", "Nearest surface on decoded NIF Havok collision or loaded LAND terrain along a world-space ray. Optionally also uses fixed opaque render triangles for models without decoded collision (explicitly labelled render_fallback). Not the game's live Havok simulation; a miss is not proof of empty space beyond loaded/readable geometry. Ignores deleted and initially-disabled objects, actors, water and editor markers.",
            Schema(("origin", "vector", "Ray origin [x,y,z]", true), ("direction", "vector", "Nonzero ray direction [x,y,z], normalized by the tool", true),
                   ("max_distance", "number", "Positive world-unit distance (default 8192, max 1000000)", false),
                   ("exclude_ref_ids", "strings", "References to ignore, e.g. the object being placed", false),
                   ("visible_only", "boolean", "Respect the view's object/layer/cell and terrain visibility filters (default true; not camera/frustum culling)", false),
                   ("include_render_fallback", "boolean", "Allow fixed opaque render triangles where no collision was decoded (default false; not physical collision)", false)),
            false, (app, a) => GetGeometryRay(app, a, down: false)), LimitRayDistance),

        ForLive(new("get_surface_height", "Highest surface below [x,y,z] in the loaded scene, casting straight down. Returns hit Z (height), point, normal, reference/terrain ID and geometry source. Use a Z above the desired floor, but below ceilings; excludes deleted/initially-disabled references, actors, water and markers. A miss can mean geometry is not loaded or supported.",
            Schema(("position", "vector", "World [x,y,z] to cast down from (not just XY)", true),
                   ("max_distance", "number", "Positive world-unit distance below Z (default 8192, max 1000000)", false),
                   ("exclude_ref_ids", "strings", "References to ignore (e.g. the object being placed)", false),
                   ("visible_only", "boolean", "Respect the view's object/layer/cell and terrain visibility filters (default true)", false),
                   ("include_render_fallback", "boolean", "Allow fixed opaque render triangles for models without decoded collision (default false; explicitly labelled render_fallback)", false)),
            false, (app, a) => GetGeometryRay(app, a, down: true)), LimitRayDistance),
    ];

    private static void LimitRayDistance(JsonObject schema)
    {
        var distance = schema["properties"]!["max_distance"]!;
        distance["exclusiveMinimum"] = 0;
        distance["maximum"] = 1_000_000;
    }

    private static JsonObject? GeometryBoundsJson(SceneGeometry.Bounds? bounds, string source) => bounds is { } b ? new JsonObject
    {
        ["min"] = V(b.Min, 4), ["max"] = V(b.Max, 4), ["size"] = V(b.Size, 4), ["center"] = V(b.Min + b.Size / 2, 4), ["source"] = source,
    } : null;

    private static Task<ToolResult> GetObjectBounds(EditorApp app, JsonElement a)
    {
        var window = app.RenderWindow;
        if (window.IsLoading) return Fail("the Render Window is loading a cell; retry once it has loaded");
        if (window.Scene is null || window.RenderOptions is null) return Fail("nothing is loaded in the Render Window");
        var ids = Strings(a, "ref_ids");
        if (ids.Count is 0 or > 128) return Fail("ref_ids must contain 1 to 128 references");
        var requested = ids.Select(id => (Id: id, Key: Key(app, id))).ToList();
        var found = window.AiObjectBounds(requested.Where(r => r.Key.HasValue).Select(r => r.Key!.Value).ToHashSet());
        var objects = new JsonArray();
        foreach (var (id, key) in requested)
        {
            if (key is not { } refKey || !found.TryGetValue(refKey, out var parts))
            {
                objects.Add(new JsonObject { ["ref_id"] = id, ["status"] = "not_loaded", ["bounds"] = null });
                continue;
            }
            var partList = new JsonArray();
            SceneGeometry.Bounds? render = null, collision = null;
            foreach (var part in parts)
            {
                if (part.RenderBounds is { } r) render = render is { } existing ? existing.Union(r) : r;
                if (part.CollisionBounds is { } c) collision = collision is { } existingCollision ? existingCollision.Union(c) : c;
                partList.Add(PartBounds(app, part));
            }
            var status = parts.Count == 1 ? parts[0].Status
                : parts.All(p => p.Status == "ready") ? "ready"
                : render is not null || collision is not null ? "partial_model" : "unavailable";
            var collisionSources = parts.Select(p => p.CollisionSource).Where(source => source is not null).Distinct().ToArray();
            var collisionSource = collisionSources.Length == 1 ? collisionSources[0]! : "havok_mixed";
            objects.Add(new JsonObject
            {
                ["ref_id"] = Id(app, refKey), ["status"] = status,
                ["bounds"] = GeometryBoundsJson(render, "render_vertices") ?? GeometryBoundsJson(collision, collisionSource),
                ["render_bounds"] = GeometryBoundsJson(render, "render_vertices"), ["collision_bounds"] = GeometryBoundsJson(collision, collisionSource),
                ["hidden_by_view"] = parts.All(p => p.HiddenByView), ["initially_disabled"] = parts[0].Object.InitiallyDisabled,
                ["parts"] = partList,
            });
        }
        return Ok(new JsonObject
        {
            ["objects"] = objects,
            ["scope"] = "Current loaded scene and reference transforms (including current editor edits), not a BOS appearance preview. Bounds prefer fixed render vertices, otherwise decoded collision. They omit editor markers, hidden/refraction shapes, camera-facing cards, particles and animated deformation; actor composites use bind pose. Havok bounds cover decoded NIF geometry, which may be partial or approximated.",
        });
    }

    private static JsonObject PartBounds(EditorApp app, RenderWindow.AiBoundsPart part)
    {
        var missing = new JsonArray();
        foreach (var path in part.MissingParts) missing.Add(path);
        return new JsonObject
        {
            ["part_index"] = part.Object.CollectionPart, ["base_id"] = Id(app, part.Object.Base), ["base"] = part.Object.BaseEditorId,
            ["model"] = part.Object.ModelPath, ["position"] = V(part.Object.Position, 4),
            ["status"] = part.Status, ["hidden_by_view"] = part.HiddenByView, ["has_havok"] = part.HasHavok is { } has ? JsonValue.Create(has) : null,
            ["missing_model_parts"] = missing,
            ["render_bounds"] = GeometryBoundsJson(part.RenderBounds, "render_vertices"), ["collision_bounds"] = GeometryBoundsJson(part.CollisionBounds, part.CollisionSource ?? "havok_decoded"),
        };
    }

    private static bool GeometryVector(JsonElement a, string name, out Vector3 vector)
    {
        vector = default;
        if (a.ValueKind != JsonValueKind.Object || !a.TryGetProperty(name, out var elements) || elements.ValueKind != JsonValueKind.Array || elements.GetArrayLength() != 3) return false;
        for (var i = 0; i < 3; i++)
            if (elements[i].ValueKind != JsonValueKind.Number || !elements[i].TryGetSingle(out var value) || !float.IsFinite(value)) return false;
        vector = new Vector3(elements[0].GetSingle(), elements[1].GetSingle(), elements[2].GetSingle());
        return true;
    }

    private static Task<ToolResult> GetGeometryRay(EditorApp app, JsonElement a, bool down)
    {
        var window = app.RenderWindow;
        if (window.IsLoading) return Fail("the Render Window is loading a cell; retry once it has loaded");
        if (window.Scene is null || window.RenderOptions is null) return Fail("nothing is loaded in the Render Window");
        var originName = down ? "position" : "origin";
        if (!GeometryVector(a, originName, out var origin)) return Fail($"{originName} must be three finite numbers [x,y,z]");
        var direction = -Vector3.UnitZ;
        if (!down)
        {
            if (!GeometryVector(a, "direction", out direction) || direction == Vector3.Zero) return Fail("direction must be a nonzero finite vector [x,y,z]");
            // Scaling first avoids overflow/underflow in length for any finite nonzero direction.
            var abs = Vector3.Abs(direction);
            var largest = MathF.Max(abs.X, MathF.Max(abs.Y, abs.Z));
            direction = Vector3.Normalize(new Vector3(direction.X / largest, direction.Y / largest, direction.Z / largest));
        }
        var maxDistance = Num(a, "max_distance") ?? 8192;
        if (!float.IsFinite(maxDistance) || maxDistance <= 0 || maxDistance > 1_000_000) return Fail("max_distance must be positive and at most 1000000 world units");
        var exclude = new HashSet<FormKey>();
        foreach (var id in Strings(a, "exclude_ref_ids"))
        {
            if (Key(app, id) is not { } key) return Fail($"unknown excluded reference: {id}");
            exclude.Add(key);
        }
        var visibleOnly = Bool(a, "visible_only") ?? true;
        var fallback = Bool(a, "include_render_fallback") ?? false;
        var result = window.AiRaycast(origin, direction, maxDistance, exclude, visibleOnly, fallback);
        JsonObject? hit = null;
        if (result.Hit is { } h)
        {
            hit = new JsonObject
            {
                ["point"] = V(h.Point, 4), ["normal"] = V(h.Normal, 6), ["distance"] = Math.Round(h.Distance, 4),
                ["source"] = h.Source switch
                {
                    SceneGeometry.SurfaceSource.HavokTriangles => "havok_triangle_mesh",
                    SceneGeometry.SurfaceSource.HavokConvexHull => "havok_convex_hull",
                    SceneGeometry.SurfaceSource.Terrain => "terrain",
                    _ => "render_fallback",
                },
                ["ref_id"] = result.Object is { } obj ? Id(app, obj.Reference) : null,
                ["base_id"] = result.Object is { } placedBase ? Id(app, placedBase.Base) : null,
                ["base"] = result.Object?.BaseEditorId,
                ["model"] = result.Object?.ModelPath,
                ["part_index"] = result.Object is { } part ? JsonValue.Create(part.CollectionPart) : null,
                ["cell"] = result.Object is { } placed ? Id(app, placed.Cell) : result.Terrain is { } terrain ? Id(app, terrain.Cell) : null,
                ["land_id"] = result.Terrain is { } land ? Id(app, land.Land) : null,
            };
        }
        var response = new JsonObject
        {
            ["origin"] = V(origin, 4), ["direction"] = V(direction, 6), ["max_distance"] = maxDistance,
            ["visible_only"] = visibleOnly, ["include_render_fallback"] = fallback, ["hit"] = hit,
            ["coverage"] = new JsonObject
            {
                ["models_tested"] = result.ModelsTested, ["models_pending"] = result.ModelsPending,
                ["models_not_loaded"] = result.ModelsNotLoaded, ["models_failed"] = result.ModelsFailed,
                ["models_with_unreadable_havok"] = result.HavokUnreadable, ["terrain_cells_tested"] = result.TerrainCellsTested,
            },
            ["scope"] = "Loaded reference models and LAND only. No live game state, water, actors, primitive triggers, editor markers, or BOS preview. Asset counts refer to loaded-area placements, not just ray intersections. Decoded Havok shapes may be approximated or incomplete; render_fallback is never Havok. Triangle normals face the ray origin; hits less than or equal to 0.01 units away are ignored.",
        };
        if (down) response["height"] = result.Hit is { } surface ? JsonValue.Create(Math.Round(surface.Point.Z, 4)) : null;
        return Ok(response);
    }
}
