using System.Numerics;
using StbEditor.Nif;

namespace StbEditor.Render;

/// <summary>Spatial queries over the editor's fixed model-space geometry, not the game's live physics simulation.</summary>
public static class SceneGeometry
{
    public readonly record struct Bounds(Vector3 Min, Vector3 Max)
    {
        public Vector3 Size => Max - Min;
        public Bounds Union(Bounds other) => new(Vector3.Min(Min, other.Min), Vector3.Max(Max, other.Max));
    }

    public enum SurfaceSource { HavokTriangles, HavokConvexHull, RenderFallback, Terrain }

    /// <summary>Distance along the normalized world ray and the triangle normal, turned towards the ray origin.</summary>
    public readonly record struct Hit(float Distance, Vector3 Point, Vector3 Normal, SurfaceSource Source);

    /// <summary>One cached model, sharing the NIF arrays. Build convex hull triangles only if a ray needs them.</summary>
    public sealed class Model
    {
        public NavmeshGeometry.Source Source { get; }
        public Bounds? CollisionLocalBounds { get; }
        public long CollisionBytes { get; }
        private readonly Lazy<(List<Vector3> Positions, List<int> Indices)>? _convex;

        public Model(NavmeshGeometry.Source source)
        {
            Source = source;
            CollisionLocalBounds = CollisionBounds(source, Matrix4x4.Identity);
            CollisionBytes = (long)(source.CollisionPositions?.Count ?? 0) * 12 + (long)(source.CollisionIndices?.Count ?? 0) * 4;
            if (source.Pieces is { Count: > 0 } pieces)
            {
                CollisionBytes += pieces.Sum(p => (long)p.Length * 12);
                _convex = new(() =>
                {
                    var p = new List<Vector3>();
                    var i = new List<int>();
                    NavmeshGeometry.AddConvexCollision(pieces, Matrix4x4.Identity, p, i);
                    return (p, i);
                });
            }
        }

        internal (List<Vector3> Positions, List<int> Indices)? ConvexTriangles => _convex?.Value;
    }

    private static bool Finite(Vector3 v) => float.IsFinite(v.X) && float.IsFinite(v.Y) && float.IsFinite(v.Z);

    private static void Include(ref Bounds? bounds, Vector3 p)
    {
        if (!Finite(p)) return;
        bounds = bounds is { } b ? new Bounds(Vector3.Min(b.Min, p), Vector3.Max(b.Max, p)) : new Bounds(p, p);
    }

    /// <summary>True world AABB of the fixed, non-editor render triangles (not a rotated model-space AABB or a picking sphere).</summary>
    public static Bounds? RenderBounds(Model model, Matrix4x4 world)
    {
        Bounds? bounds = null;
        foreach (var shape in model.Source.Shapes)
        {
            if (shape.IsEditorMarker || shape.IsHidden || shape.Billboard is not null || shape.Material.Flags1.HasFlag(ShaderFlags1.Refraction)) continue;
            foreach (var i in shape.Indices)
                if (i < shape.Positions.Length) Include(ref bounds, Vector3.Transform(shape.Positions[i], world));
        }
        return bounds;
    }

    /// <summary>AABB of the decoded collision only. Some Havok shape types are approximated by convex pieces or unsupported by the NIF reader.</summary>
    public static Bounds? CollisionBounds(Model model, Matrix4x4 world) => model.CollisionLocalBounds is null ? null : CollisionBounds(model.Source, world);

    private static Bounds? CollisionBounds(NavmeshGeometry.Source source, Matrix4x4 world)
    {
        Bounds? bounds = null;
        if (source.CollisionPositions is { } p && source.CollisionIndices is { Count: >= 3 } idx)
            foreach (var i in idx)
                if ((uint)i < (uint)p.Count) Include(ref bounds, Vector3.Transform(p[i], world));
        if (source.Pieces is { } pieces)
            foreach (var piece in pieces)
                foreach (var point in piece) Include(ref bounds, Vector3.Transform(point, world));
        return bounds;
    }

    /// <summary>Nearest hit on decoded collision. Render fallback is opt-in and only used for a model with no decoded collision.</summary>
    public static Hit? Raycast(Model model, Matrix4x4 world, Vector3 origin, Vector3 direction, float maxDistance, bool includeRenderFallback)
    {
        if (!Matrix4x4.Invert(world, out var inverse)) return null;
        // Subtract the (possibly large exterior) translation before scaling and rotating to avoid cancellation.
        var localOrigin = Vector3.TransformNormal(origin - world.Translation, inverse);
        var localDirection = Vector3.TransformNormal(direction, inverse);
        if (!Finite(localOrigin) || !Finite(localDirection)) return null;

        // Do not normalize the local direction: the distance parameter remains in world units, even with reference scale.
        Hit? best = null;
        void Triangle(Vector3 a, Vector3 b, Vector3 c, SurfaceSource source)
        {
            if (Picking.RayTriangle(localOrigin, localDirection, a, b, c) is not { } d || !float.IsFinite(d) || d > maxDistance) return;
            var normal = Vector3.Cross(Vector3.TransformNormal(b - a, world), Vector3.TransformNormal(c - a, world));
            var normalLengthSquared = normal.LengthSquared();
            if (!(normalLengthSquared > 0) || !float.IsFinite(normalLengthSquared)) return;
            maxDistance = d;
            best = MakeHit(origin, direction, d, normal, source);
        }

        void Indexed(IReadOnlyList<Vector3> p, IReadOnlyList<int> idx, SurfaceSource source)
        {
            for (var i = 0; i + 2 < idx.Count; i += 3)
            {
                int a = idx[i], b = idx[i + 1], c = idx[i + 2];
                if ((uint)a < (uint)p.Count && (uint)b < (uint)p.Count && (uint)c < (uint)p.Count) Triangle(p[a], p[b], p[c], source);
            }
        }

        if (model.CollisionLocalBounds is { } collision)
        {
            if (!RayBounds(localOrigin, localDirection, collision, maxDistance)) return null;
            if (model.Source.CollisionPositions is { } p && model.Source.CollisionIndices is { } idx)
                Indexed(p, idx, SurfaceSource.HavokTriangles);
            if (model.ConvexTriangles is { } convex)
                Indexed(convex.Positions, convex.Indices, SurfaceSource.HavokConvexHull);
        }
        else if (includeRenderFallback)
        {
            foreach (var shape in model.Source.Shapes)
            {
                if (!NavmeshGeometry.IsSolidShape(shape) || !RayBounds(localOrigin, localDirection, new Bounds(shape.BoundsMin, shape.BoundsMax), maxDistance)) continue;
                var p = shape.Positions;
                var idx = shape.Indices;
                for (var i = 0; i + 2 < idx.Length; i += 3)
                {
                    uint a = idx[i], b = idx[i + 1], c = idx[i + 2];
                    if (a < p.Length && b < p.Length && c < p.Length) Triangle(p[a], p[b], p[c], SurfaceSource.RenderFallback);
                }
            }
        }
        return best;
    }

    /// <summary>Ray against the same two triangles per quad as the editor's terrain renderer and picking code.</summary>
    public static Hit? Raycast(TerrainCell cell, Vector3 origin, Vector3 direction, float maxDistance)
    {
        var o = cell.Origin;
        var near = 0f;
        var far = maxDistance;
        if (!Slab(origin.X, direction.X, o.X, o.X + TerrainCell.CellSize, ref near, ref far)
            || !Slab(origin.Y, direction.Y, o.Y, o.Y + TerrainCell.CellSize, ref near, ref far)) return null;

        // Only the rectangle of grid quads crossed by this segment. Include both sides at exact grid boundaries.
        var first = origin + near * direction - o;
        var last = origin + far * direction - o;
        int CellIndex(float coordinate) => Math.Clamp((int)MathF.Floor(coordinate / TerrainCell.Spacing), 0, TerrainCell.Size - 2);
        var x0 = CellIndex(MathF.Min(first.X, last.X)) - 1;
        var x1 = CellIndex(MathF.Max(first.X, last.X));
        var y0 = CellIndex(MathF.Min(first.Y, last.Y)) - 1;
        var y1 = CellIndex(MathF.Max(first.Y, last.Y));

        Hit? best = null;
        Vector3 Point(int x, int y) => o + new Vector3(x * TerrainCell.Spacing, y * TerrainCell.Spacing, cell.HeightAt(x, y));
        void Triangle(Vector3 a, Vector3 b, Vector3 c)
        {
            if (Picking.RayTriangle(origin, direction, a, b, c) is not { } d || !float.IsFinite(d) || d > maxDistance) return;
            var normal = Vector3.Cross(b - a, c - a);
            maxDistance = d;
            best = MakeHit(origin, direction, d, normal, SurfaceSource.Terrain);
        }
        for (var y = Math.Max(0, y0); y <= y1; y++)
            for (var x = Math.Max(0, x0); x <= x1; x++)
            {
                var a = Point(x, y);
                var b = Point(x + 1, y);
                var c = Point(x, y + 1);
                var d = Point(x + 1, y + 1);
                Triangle(a, b, d);
                Triangle(a, d, c);
            }
        return best;
    }

    private static Hit MakeHit(Vector3 origin, Vector3 direction, float distance, Vector3 normal, SurfaceSource source)
    {
        normal = Vector3.Normalize(normal);
        if (Vector3.Dot(normal, direction) > 0) normal = -normal;
        return new Hit(distance, origin + direction * distance, normal, source);
    }

    private static bool RayBounds(Vector3 origin, Vector3 direction, Bounds bounds, float limit)
    {
        var near = 0f;
        var far = limit;
        return Slab(origin.X, direction.X, bounds.Min.X, bounds.Max.X, ref near, ref far)
            && Slab(origin.Y, direction.Y, bounds.Min.Y, bounds.Max.Y, ref near, ref far)
            && Slab(origin.Z, direction.Z, bounds.Min.Z, bounds.Max.Z, ref near, ref far);
    }

    private static bool Slab(float origin, float direction, float min, float max, ref float near, ref float far)
    {
        // Parallel rays on a box face are inside that slab; avoid 0 * infinity.
        if (direction == 0) return origin >= min && origin <= max;
        var a = (min - origin) / direction;
        var b = (max - origin) / direction;
        near = MathF.Max(near, MathF.Min(a, b));
        far = MathF.Min(far, MathF.Max(a, b));
        return far >= near;
    }
}
