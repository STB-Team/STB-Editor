using System.Numerics;
using Mutagen.Bethesda.Plugins;
using StbEditor.Render;

namespace StbEditor.App.Panels;

internal sealed partial class RenderWindow
{
    public sealed record AiBoundsPart(SceneObject Object, string Status, bool HiddenByView, bool? HasHavok, IReadOnlyList<string> MissingParts,
        SceneGeometry.Bounds? RenderBounds, SceneGeometry.Bounds? CollisionBounds, string? CollisionSource);

    public sealed record AiRayResult(SceneGeometry.Hit? Hit, SceneObject? Object, TerrainCell? Terrain,
        int ModelsTested, int ModelsPending, int ModelsNotLoaded, int ModelsFailed, int HavokUnreadable, int TerrainCellsTested);

    /// <summary>Uses the currently loaded reference geometry, not the optional BOS appearance preview.</summary>
    private (GpuModel? Model, string Status) AiGeometryModel(SceneObject obj, bool request)
    {
        if (obj.IsModeledEditorMarker) return (null, "editor_marker");
        if (obj.ModelPath is not { } path || obj.Kind is not (SceneObjectKind.Mesh or SceneObjectKind.Actor)) return (null, "no_model");
        if (obj.Model is { IsDisposed: false, QueryGeometry: not null } held) return (held, "ready");
        if (obj.ModelFailed) return (null, "failed");
        if (_renderer?.Meshes is not { } meshes) return (null, "not_loaded");

        GpuModel? model;
        LoadState state;
        if (request) model = meshes.Get(path, out state);
        else if (!meshes.TryGetCached(path, out model, out state)) return (null, "not_loaded");
        return state switch
        {
            LoadState.Ready when model?.QueryGeometry is not null => (model, "ready"),
            LoadState.Ready or LoadState.Failed => (null, "failed"),
            _ => (null, "pending"),
        };
    }

    /// <summary>Requests only the given loaded references' models. Includes all parts of static collections.
    /// Pending assets are reported instead of inventing a size from the picking sphere.</summary>
    public Dictionary<FormKey, List<AiBoundsPart>> AiObjectBounds(IReadOnlySet<FormKey> references)
    {
        var result = new Dictionary<FormKey, List<AiBoundsPart>>();
        if (_scene is null || _renderer is null) return result;
        foreach (var obj in _scene.Objects)
        {
            if (obj.IsDeleted || !references.Contains(obj.Reference)) continue;
            var (model, status) = AiGeometryModel(obj, request: true);
            SceneGeometry.Bounds? render = null, collision = null;
            string? collisionSource = null;
            if (model?.QueryGeometry is { } geometry)
            {
                render = SceneGeometry.RenderBounds(geometry, obj.World);
                collision = SceneGeometry.CollisionBounds(geometry, obj.World);
                if (collision is not null)
                {
                    var triangles = geometry.Source.CollisionIndices is { Count: >= 3 };
                    var hulls = geometry.Source.Pieces is { Count: > 0 };
                    collisionSource = triangles && hulls ? "havok_mixed" : triangles ? "havok_triangle_mesh" : "havok_convex_hull";
                }
                if (model.MissingParts.Count > 0) status = "partial_model";
                else if (render is null && collision is null) status = "no_fixed_geometry";
            }
            if (!result.TryGetValue(obj.Reference, out var parts)) result[obj.Reference] = parts = [];
            parts.Add(new AiBoundsPart(obj, status, _renderer.Options.Hides(obj), model?.HasCollision, model?.MissingParts ?? [], render, collision, collisionSource));
        }
        return result;
    }

    /// <summary>Nearest of decoded object collision and loaded LAND triangles. The optional render fallback is not game collision.
    /// A whole-scene ray never triggers loading unrelated NIFs; report any unavailable models instead.</summary>
    public AiRayResult AiRaycast(Vector3 origin, Vector3 direction, float maxDistance, IReadOnlySet<FormKey> exclude, bool visibleOnly, bool includeRenderFallback)
    {
        SceneGeometry.Hit? hit = null;
        SceneObject? hitObject = null;
        TerrainCell? hitTerrain = null;
        int modelsTested = 0, pending = 0, notLoaded = 0, failed = 0, unreadable = 0, terrainTested = 0;
        if (_scene is not { } scene || _renderer is null) return new(null, null, null, 0, 0, 0, 0, 0, 0);
        var options = _renderer.Options;

        if (!visibleOnly || options.ShowTerrain)
        {
            foreach (var terrain in scene.Terrain)
            {
                terrainTested++;
                if (SceneGeometry.Raycast(terrain, origin, direction, maxDistance) is not { } h) continue;
                hit = h;
                maxDistance = h.Distance;
                hitTerrain = terrain;
            }
        }

        foreach (var obj in scene.Objects)
        {
            // An initially-disabled reference is not part of game collision even if the editor draws it purple.
            if (obj.IsDeleted || obj.InitiallyDisabled || obj.IsModeledEditorMarker || obj.Kind != SceneObjectKind.Mesh || exclude.Contains(obj.Reference)) continue;
            if (visibleOnly && options.Hides(obj)) continue;
            var (model, status) = AiGeometryModel(obj, request: false);
            if (model?.QueryGeometry is not { } geometry)
            {
                switch (status)
                {
                    case "pending": pending++; break;
                    case "not_loaded": notLoaded++; break;
                    case "failed": failed++; break;
                }
                continue;
            }
            if (geometry.Source.HasCollision && geometry.CollisionLocalBounds is null) unreadable++;
            modelsTested++;
            if (SceneGeometry.Raycast(geometry, obj.World, origin, direction, maxDistance, includeRenderFallback) is not { } h) continue;
            // At identical distance retain a decoded collision/terrain hit over an approximate render fallback.
            if (hit is { Source: not SceneGeometry.SurfaceSource.RenderFallback } best && best.Distance == h.Distance && h.Source == SceneGeometry.SurfaceSource.RenderFallback) continue;
            hit = h;
            maxDistance = h.Distance;
            hitObject = obj;
            hitTerrain = null;
        }
        return new(hit, hitObject, hitTerrain, modelsTested, pending, notLoaded, failed, unreadable, terrainTested);
    }
}
