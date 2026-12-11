using System.Numerics;
using StbEditor.Nif;
using StbEditor.Render;

internal static class SceneGeometryTests
{
    public static void Run()
    {
        // A rotated triangular mesh's true world bounds are tighter than rotating its local AABB.
        var triangle = Shape([Vector3.Zero, new(4, 0, 0), new(0, 1, 0), new(1000, 1000, 1000)]);
        var hidden = Shape([new(-100, -100, -100), new(100, -100, -100), new(100, 100, 100)], hidden: true);
        var model = Model([triangle, hidden]);
        var world = Matrix4x4.CreateScale(2) * Matrix4x4.CreateRotationZ(MathF.PI / 4) * Matrix4x4.CreateTranslation(10, 20, 30);
        var bounds = SceneGeometry.RenderBounds(model, world)!.Value;
        Near(bounds.Min, new Vector3(10 - MathF.Sqrt(2), 20, 30), "world bounds minimum");
        Near(bounds.Max, new Vector3(10 + MathF.Sqrt(32), 20 + MathF.Sqrt(32), 30), "world bounds maximum");
        Require(SceneGeometry.RenderBounds(Model([hidden]), world) is null, "hidden model must not get fabricated bounds");

        // Collision sits above and outside the render mesh. A ray parallel to the local box faces at exactly X=10 hits its edge.
        var collision = Model([triangle], [new(10, 0, 2), new(12, 0, 2), new(10, 2, 2)], [0, 1, 2]);
        var scale = Matrix4x4.CreateScale(3) * Matrix4x4.CreateTranslation(50, 100, 200);
        var from = new Vector3(80, 103, 220);
        var hit = SceneGeometry.Raycast(collision, scale, from, -Vector3.UnitZ, 20, true)!.Value;
        Require(hit.Source == SceneGeometry.SurfaceSource.HavokTriangles, "collision provenance");
        Near(hit.Point, new Vector3(80, 103, 206), "collision transform and box edge");
        Near(hit.Normal, Vector3.UnitZ, "collision normal");
        Require(MathF.Abs(hit.Distance - 14) < 0.001f, "distance in world units");
        Require(SceneGeometry.Raycast(collision, scale, from, -Vector3.UnitZ, 13, true) is null, "ray maximum distance");
        Require(SceneGeometry.Raycast(collision, Matrix4x4.Identity, new Vector3(1, .1f, 10), -Vector3.UnitZ, 20, true) is null,
            "do not replace readable collision by a closer render surface after a miss");
        var collisionBounds = SceneGeometry.CollisionBounds(collision, scale)!.Value;
        Near(collisionBounds.Min, new Vector3(80, 100, 206), "collision AABB minimum");
        Near(collisionBounds.Max, new Vector3(86, 106, 206), "collision AABB maximum");
        var rotated = Matrix4x4.CreateScale(2) * Matrix4x4.CreateRotationZ(MathF.PI / 2) * Matrix4x4.CreateTranslation(10, 20, 30);
        var rotatedHit = SceneGeometry.Raycast(collision, rotated, new Vector3(9, 42, 50), -Vector3.UnitZ, 20, false)!.Value;
        Near(rotatedHit.Point, new Vector3(9, 42, 34), "rotated collision ray");

        // Render geometry is never treated as physical collision unless the caller opts into an explicitly tagged fallback.
        var fallOrigin = new Vector3(1, .1f, 10);
        Require(SceneGeometry.Raycast(model, Matrix4x4.Identity, fallOrigin, -Vector3.UnitZ, 20, false) is null, "fallback disabled");
        var fallback = SceneGeometry.Raycast(model, Matrix4x4.Identity, fallOrigin, -Vector3.UnitZ, 20, true)!.Value;
        Require(fallback.Source == SceneGeometry.SurfaceSource.RenderFallback, "fallback provenance");
        Near(fallback.Point, new Vector3(1, .1f, 0), "fallback world point");
        var effect = Shape([Vector3.Zero, new(4, 0, 0), new(0, 1, 0)], effect: true);
        Require(SceneGeometry.Raycast(Model([effect]), Matrix4x4.Identity, fallOrigin, -Vector3.UnitZ, 20, true) is null, "effect cards are not surfaces");

        Vector3[] box = [new(-1,-1,-1), new(1,-1,-1), new(-1,1,-1), new(1,1,-1), new(-1,-1,1), new(1,-1,1), new(-1,1,1), new(1,1,1)];
        var hull = Model([], pieces: [box]);
        // Starting inside a convex hull should hit the face on exit, not its broad-phase bounding box at zero distance.
        hit = SceneGeometry.Raycast(hull, Matrix4x4.CreateScale(-2), Vector3.Zero, Vector3.UnitZ, 5, false)!.Value;
        Require(hit.Source == SceneGeometry.SurfaceSource.HavokConvexHull, "convex approximation provenance");
        Near(hit.Point, new Vector3(0, 0, 2), "convex hull exit with negative scale");
        Near(hit.Normal, -Vector3.UnitZ, "normal faces ray origin");

        // Four LAND vertices with a non-planar quad distinguish triangle interpolation from bilinear interpolation.
        var heights = new float[TerrainCell.Size * TerrainCell.Size];
        heights[TerrainCell.Size + 1] = 128;
        var terrain = new TerrainCell { Land = default, X = -1, Y = 0, Heights = heights, Normals = [], Colors = [], Quadrants = [] };
        var terrainOrigin = terrain.Origin + new Vector3(96, 32, 200);
        var surface = SceneGeometry.Raycast(terrain, terrainOrigin, -Vector3.UnitZ, 300)!.Value;
        Require(surface.Source == SceneGeometry.SurfaceSource.Terrain, "terrain provenance");
        Near(surface.Point, terrain.Origin + new Vector3(96, 32, 32), "terrain uses editor's a-b-d diagonal");
        Require(SceneGeometry.Raycast(terrain, terrainOrigin, -Vector3.UnitZ, 100) is null, "terrain distance limit");
        var edge = SceneGeometry.Raycast(terrain, terrain.Origin + new Vector3(4096, 128, 50), -Vector3.UnitZ, 100)!.Value;
        Require(MathF.Abs(edge.Point.Z) < 0.001f, "a vertical ray on the last grid boundary still hits terrain");
        var incoming = SceneGeometry.Raycast(terrain, terrain.Origin + new Vector3(-100, 512, 200), Vector3.Normalize(new Vector3(1, 0, -1)), 500)!.Value;
        Near(incoming.Point, terrain.Origin + new Vector3(100, 512, 0), "oblique ray entering a cell from outside");
        Console.WriteLine("collisiontest: world AABBs, collision/fallback provenance, scaled/inside/parallel rays and LAND surface queries");
    }

    private static SceneGeometry.Model Model(IReadOnlyList<NifShape> shapes, IReadOnlyList<Vector3>? collision = null,
        IReadOnlyList<int>? indices = null, IReadOnlyList<Vector3[]>? pieces = null) =>
        new(new NavmeshGeometry.Source(shapes, collision is not null || pieces is not null, collision, indices, pieces));

    private static NifShape Shape(Vector3[] positions, bool hidden = false, bool effect = false) => new()
    {
        Name = "test", Positions = positions, Indices = [0, 1, 2],
        Material = new NifMaterial { Kind = effect ? ShaderKind.Effect : ShaderKind.Lighting }, IsHidden = hidden,
        BoundsMin = positions.Aggregate(Vector3.Min), BoundsMax = positions.Aggregate(Vector3.Max),
    };

    private static void Near(Vector3 actual, Vector3 expected, string message) => Require(Vector3.Distance(actual, expected) < .001f, $"{message}: {actual}, expected {expected}");
    private static void Require(bool condition, string message) { if (!condition) throw new InvalidOperationException(message); }
}
