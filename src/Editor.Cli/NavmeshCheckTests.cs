using Mutagen.Bethesda.Skyrim;
using Noggog;
using StbEditor.Core;

internal static class NavmeshCheckTests
{
    public static void Run()
    {
        // A pair of vertices stacked vertically is a valid 3D triangle with the third corner,
        // but has no walkable XY area. Checking only the length of the cross product misses it.
        ExpectError("stacked corners", "no area seen from above (XY projection)", new(10, 20, 30), new(10, 20, 70), new(20, 20, 30));
        ExpectError("collinear projection", "no area seen from above (XY projection)", new(0, 0, 0), new(10, 10, 30), new(20, 20, 10));
        ExpectError("collinear 3D corners", "no area (corners in a line)", new(0, 0, 0), new(4, 4, 4), new(8, 8, 8));

        var slope = Triangle(new(0, 0, 0), new(15, 0, 10), new(0, 15, 0));
        if (NavmeshCheck.Check(slope).Any(i => i.Error)) throw new InvalidOperationException("a healthy sloped triangle was rejected");
        Console.WriteLine("navchecktest: stacked, XY-collinear and 3D-collinear triangle errors detected; healthy sloped triangle accepted");
    }

    private static void ExpectError(string name, string problem, P3Float a, P3Float b, P3Float c)
    {
        if (!NavmeshCheck.Check(Triangle(a, b, c)).Any(i => i.Triangle == 0 && i.Error && i.Problem == problem))
            throw new InvalidOperationException($"{name}: missing navmesh error '{problem}'");
    }

    private static NavigationMeshData Triangle(P3Float a, P3Float b, P3Float c)
    {
        var data = new NavigationMeshData();
        data.Vertices.AddRange([a, b, c]);
        data.Triangles.Add(new NavmeshTriangle
        {
            Vertices = new P3Int16(0, 1, 2),
            Flags = NavmeshTriangle.Flag.Found,
            EdgeLink_0_1 = -1,
            EdgeLink_1_2 = -1,
            EdgeLink_2_0 = -1,
        });
        return data;
    }
}
