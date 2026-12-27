using Mutagen.Bethesda.Skyrim;
using Noggog;

namespace StbEditor.Core;

public static class IsolatedNavmesh
{
    /// <summary>
    /// Vertically translates a NAVM working copy and its existing NAVI entry without rebuilding either.
    /// The caller must supply both copies from the active plugin; only links declared in this pair are checked.
    /// </summary>
    public static void Translate(NavigationMesh mesh, NavigationMapInfo info, float deltaZ)
    {
        if (!float.IsFinite(deltaZ))
            throw new ArgumentOutOfRangeException(nameof(deltaZ), "Navmesh Z offset must be finite.");
        if (info.NavigationMesh.FormKey != mesh.FormKey)
            throw new InvalidOperationException("The NAVI entry does not refer to this navmesh.");
        var data = mesh.Data ?? throw new InvalidOperationException("The navmesh has no geometry data.");
        var island = info.Island ?? throw new InvalidOperationException("The NAVI entry has no island data.");

        const NavmeshTriangle.Flag connectionFlags = NavmeshTriangle.Flag.EdgeLink_0_1
            | NavmeshTriangle.Flag.EdgeLink_1_2 | NavmeshTriangle.Flag.EdgeLink_2_0 | NavmeshTriangle.Flag.Door;
        if (data.EdgeLinks.Count != 0 || data.DoorTriangles.Count != 0 || info.LinkedDoors.Count != 0
            || info.MergedTo.Count != 0 || info.PreferredMerges.Count != 0
            || data.Triangles.Any(t => (t.Flags & connectionFlags) != 0))
            throw new InvalidOperationException("Only navmeshes without external links, merges or doors can be translated.");

        // Validate all output heights before touching either working copy.
        CheckZ(data.Min);
        CheckZ(data.Max);
        CheckZ(info.Point);
        CheckZ(island.Min);
        CheckZ(island.Max);
        foreach (var vertex in data.Vertices) CheckZ(vertex);
        foreach (var vertex in island.Vertices) CheckZ(vertex);
        if (deltaZ == 0) return;

        data.Min = Offset(data.Min);
        data.Max = Offset(data.Max);
        info.Point = Offset(info.Point);
        island.Min = Offset(island.Min);
        island.Max = Offset(island.Max);
        for (var i = 0; i < data.Vertices.Count; i++) data.Vertices[i] = Offset(data.Vertices[i]);
        for (var i = 0; i < island.Vertices.Count; i++) island.Vertices[i] = Offset(island.Vertices[i]);

        void CheckZ(P3Float point)
        {
            if (!float.IsFinite(point.Z + deltaZ))
                throw new InvalidOperationException("The navmesh Z offset would produce a non-finite height.");
        }

        P3Float Offset(P3Float point) => new(point.X, point.Y, point.Z + deltaZ);
    }
}
