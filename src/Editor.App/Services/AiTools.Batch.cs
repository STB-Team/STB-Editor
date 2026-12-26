using System.Text.Json;
using System.Text.Json.Nodes;

namespace StbEditor.App.Services;

internal static partial class AiTools
{
    private static readonly string[] BatchMethods = ["get_object_bounds", "raycast", "get_surface_height", "list_objects",
        "list_navmeshes", "get_navmesh", "check_navmeshes", "pick", "find_records"];

    internal static readonly Tool ReadBatch = new("read_batch", "Read up to 32 measurements or pages at a single reviewed context. No actions or nested batches.",
        new JsonObject
        {
            ["type"] = "object", ["required"] = new JsonArray("calls"),
            ["properties"] = new JsonObject
            {
                ["calls"] = new JsonObject
                {
                    ["type"] = "array", ["minItems"] = 1, ["maxItems"] = 32,
                    ["items"] = new JsonObject
                    {
                        ["type"] = "object", ["required"] = new JsonArray("method", "args"),
                        ["properties"] = new JsonObject
                        {
                            ["method"] = new JsonObject { ["type"] = "string", ["enum"] = JsonSerializer.SerializeToNode(BatchMethods) },
                            ["args"] = new JsonObject { ["type"] = "object" },
                        },
                    },
                },
            },
        }, false, Batch);

    private static Task<ToolResult> Batch(EditorApp app, JsonElement args)
    {
        var calls = args.GetProperty("calls");
        var plan = new List<(Tool Tool, JsonElement Args)>(calls.GetArrayLength());
        foreach (var item in calls.EnumerateArray())
        {
            var method = item.GetProperty("method").GetString();
            var tool = All.Single(t => t.Name == method && !t.Mutates && t.Live);
            var input = item.GetProperty("args");
            if (tool.Validate(input) is { } problem) return Done(ToolResult.Text($"{method}: {problem}", true, "invalid_arguments"));
            plan.Add((tool, input));
        }
        var results = new JsonArray();
        foreach (var (tool, input) in plan)
        {
            // Every allowed handler completes synchronously on the same UI frame.
            var task = tool.Run(app, input);
            if (!task.IsCompletedSuccessfully) return Fail("batch handler did not complete synchronously");
            if (task.Result.IsError) return task;
            results.Add(task.Result.Data);
        }
        return Ok(new JsonObject { ["results"] = results, ["incomplete"] = false });
    }
}
