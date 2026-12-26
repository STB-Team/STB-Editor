using System.Text.Json;
using System.Text.Json.Nodes;
using Mutagen.Bethesda.Plugins;
using Mutagen.Bethesda.Skyrim;
using StbEditor.Core;

namespace StbEditor.Render;

/// <summary>CPU-only NAVM queries and wire projections shared by scene hosts.</summary>
public static class SceneNavmeshDescription
{
    public readonly record struct Page(int Offset, int Limit)
    {
        internal int End(int count) => Math.Min(Offset, count) + Math.Min(Math.Max(count - Offset, 0), Limit);
        internal int? Next(int count)
        {
            var end = End(count);
            return Limit > 0 && end < count ? end : null;
        }
    }

    public static bool TryPage(JsonElement args, string offsetName, string limitName, int defaultLimit, int maxLimit, out Page page)
    {
        // A zero limit is useful to omit one of get_navmesh's independent pages.
        int offset = 0, limit = defaultLimit;
        page = default;
        if (args.ValueKind != JsonValueKind.Object
            || (args.TryGetProperty(offsetName, out var o) && (o.ValueKind != JsonValueKind.Number || !o.TryGetInt32(out offset) || offset < 0))
            || (args.TryGetProperty(limitName, out var l) && (l.ValueKind != JsonValueKind.Number || !l.TryGetInt32(out limit) || limit < 0 || limit > maxLimit)))
            return false;
        page = new Page(offset, limit);
        return true;
    }

    public static IReadOnlyList<NavmeshView> Filter(Scene scene, FormKey? cell, FormKey? navmesh) =>
        scene.Navmeshes.Where(n => n.Record.Data is not null && (cell is null || n.Cell == cell) && (navmesh is null || n.Key == navmesh))
            .OrderBy(n => n.Key.ModKey.FileName.String, StringComparer.OrdinalIgnoreCase).ThenBy(n => n.Key.ID).ToList();

    private static JsonObject Summary(NavmeshView view) => new()
    {
        ["form_key"] = view.Key.ToString(),
        ["cell"] = view.Cell.ToString(),
        ["worldspace"] = view.World?.ToString(),
        ["vertex_count"] = view.Record.Data!.Vertices.Count,
        ["triangle_count"] = view.Record.Data.Triangles.Count,
        ["edge_link_count"] = view.Record.Data.EdgeLinks.Count,
    };

    public static JsonObject List(FormKey? cell, IReadOnlyList<NavmeshView> meshes, Page page)
    {
        var list = new JsonArray();
        var end = page.End(meshes.Count);
        for (var i = page.Offset; i < end; i++) list.Add(Summary(meshes[i]));
        return new JsonObject
        {
            ["cell"] = cell?.ToString(), ["count"] = meshes.Count,
            ["offset"] = page.Offset, ["next_offset"] = page.Next(meshes.Count), ["navmeshes"] = list,
        };
    }

    public static JsonObject Get(Scene scene, NavmeshView view, Page vertexPage, Page trianglePage)
    {
        var data = view.Record.Data!;
        Dictionary<FormKey, NavmeshView>? loaded = null;
        var vertices = new JsonArray();
        var vertexEnd = vertexPage.End(data.Vertices.Count);
        for (var i = vertexPage.Offset; i < vertexEnd; i++)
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
            loaded ??= scene.Navmeshes.ToDictionary(n => n.Key);
            var target = loaded.GetValueOrDefault(link.Mesh.FormKey)?.Record.Data;
            edge["target_loaded"] = target is not null;
            if (target is not null) edge["target_in_range"] = link.TriangleIndex >= 0 && link.TriangleIndex < target.Triangles.Count;
            return edge;
        }

        var tris = new JsonArray();
        var triangleEnd = trianglePage.End(data.Triangles.Count);
        for (var i = trianglePage.Offset; i < triangleEnd; i++)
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
        var result = Summary(view);
        result["vertex_offset"] = vertexPage.Offset;
        result["vertex_next_offset"] = vertexPage.Next(data.Vertices.Count);
        result["vertices"] = vertices;
        result["triangle_offset"] = trianglePage.Offset;
        result["triangle_next_offset"] = trianglePage.Next(data.Triangles.Count);
        result["triangles"] = tris;
        return result;
    }

    public static JsonObject Check(IReadOnlyList<NavmeshView> meshes, bool errorsOnly, Page page)
    {
        int errors = 0, warnings = 0, count = 0;
        var list = new JsonArray();
        foreach (var mesh in meshes)
            foreach (var issue in NavmeshCheck.Check(mesh.Record.Data!))
            {
                if (issue.Error) errors++; else warnings++;
                if (errorsOnly && !issue.Error) continue;
                if (count++ < page.Offset || list.Count >= page.Limit) continue;
                list.Add(new JsonObject
                {
                    ["navmesh"] = mesh.Key.ToString(), ["cell"] = mesh.Cell.ToString(),
                    ["triangle_index"] = issue.Triangle, ["vertex_index"] = issue.Vertex,
                    ["severity"] = issue.Error ? "error" : "warning", ["problem"] = issue.Problem, ["detail"] = issue.Detail,
                });
            }
        return new JsonObject
        {
            ["mesh_count"] = meshes.Count, ["errors"] = errors, ["warnings"] = warnings,
            ["count"] = count, ["offset"] = page.Offset, ["next_offset"] = page.Next(count), ["issues"] = list,
        };
    }
}
