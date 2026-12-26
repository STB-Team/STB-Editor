using System.Numerics;
using System.Text.Json.Nodes;
using Mutagen.Bethesda.Plugins;
using StbEditor.Data;

namespace StbEditor.Render;

/// <summary>Wire description of a placed reference shared by Live, MCP and file-based queries.</summary>
public static class SceneObjectDescription
{
    private static readonly string[] DefaultFields = ["ref_id", "base", "base_id", "type", "position", "rotation_deg", "scale", "distance", "modified", "deleted", "model"];
    public static IReadOnlyList<string> Fields { get; } = Array.AsReadOnly<string>([.. DefaultFields, "form_key"]);

    public static JsonObject Describe(Workspace workspace, SceneObject obj, float? distance = null, IReadOnlyList<string>? fields = null)
    {
        var row = new JsonObject();
        foreach (var field in fields ?? DefaultFields)
            row[field] = field switch
            {
                "ref_id" => Id(workspace, obj.Reference),
                "form_key" => obj.Reference.ToString(),
                "base" => obj.BaseEditorId ?? Id(workspace, obj.Base),
                "base_id" => Id(workspace, obj.Base),
                "type" => obj.BaseSignature,
                "position" => Position(obj.Position),
                "rotation_deg" => new JsonArray(Deg(obj.Rotation.X), Deg(obj.Rotation.Y), Deg(obj.Rotation.Z)),
                "scale" => Math.Round(obj.Scale, 4),
                "distance" => distance is { } d ? Math.Round(d, 0) : null,
                "modified" => obj.IsModified ? true : null,
                "deleted" => obj.IsDeleted ? true : null,
                "model" => obj.ModelPath,
                _ => throw new ArgumentException("unknown object field"),
            };
        return row;
    }

    private static string Id(Workspace workspace, FormKey key) => workspace.ToFormId(key) is { } id ? id.ToString("X8") : key.ToString();
    private static JsonArray Position(Vector3 v) => new(Math.Round(v.X, 1), Math.Round(v.Y, 1), Math.Round(v.Z, 1));
    private static float Deg(float radians) => MathF.Round(radians * 180 / MathF.PI, 2);
}
