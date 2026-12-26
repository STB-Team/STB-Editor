using System.Text.Json;
using System.Text.Json.Nodes;
using StbEditor.Automation;

namespace StbEditor.App.Services;

internal sealed class LiveApi(LiveExecutor executor) : IDisposable
{
    private LocalServer? _server;
    private static readonly Dictionary<string, Tool> Commands = AiTools.All.Where(t => t.Live).Append(AiTools.ReadBatch).ToDictionary(t => t.Name);
    internal bool Running => _server?.Running == true;
    internal string? Error => _server?.Error;
    internal string? Instance => _server?.InstanceId;

    internal void Apply(Settings settings)
    {
        if (!settings.LocalApi)
        {
            if (_server != null) Dispose();
            return;
        }
        if (_server == null)
        {
            var server = new LocalServer(Handle, Log.Info);
            _server = server;
            server.Start();
        }
        executor.Configure(true, Running, settings.LocalApiEdits, false);
    }

    public void Dispose()
    {
        executor.Configure(true, false, false, false);
        Interlocked.Exchange(ref _server, null)?.Dispose();
    }

    private static JsonObject Object(object value) => JsonSerializer.SerializeToNode(value)!.AsObject();
    private static PipeReply Ok(object data) => new(Object(new { state = "succeeded", data }));
    private static PipeReply ErrorReply(string code, string message) => new(Object(new { state = "failed", error = new { code, message } }));
    private static readonly object Limits = new { json_bytes = 4194304, png_bytes = 33554432, queue = 32, search = 20, wait_ms = 5000 };
    private object Summary(Tool tool) => new { name = tool.Name, description = tool.Description.Split(". ", 2)[0],
        rights = tool.Name == "save_plugin" ? "save" : tool.Edits ? "edit" : "inspect", mutates = tool.Mutates,
        available = !tool.Edits || executor.PipeEdits && (tool.Name != "save_plugin" || executor.SaveEnabled) };

    private PipeReply Describe(Tool tool)
    {
        var info = Object(Summary(tool));
        info["description"] = tool.Description;
        info["input_schema"] = tool.LiveSchema.DeepClone();
        info["result_schema"] = tool.Name switch
        {
            "get_user_marks" or "find_records" => Object(new { type = "array", items = new { type = "object" } }),
            "load_cell" or "annotate" or "clear_annotations" or "get_record" or "select" or "set_field" or "delete_objects" or "undo" => Object(new { type = "string" }),
            "screenshot" => Object(new { type = "string", artifact = "image/png" }),
            _ => Object(new { type = "object" }),
        };
        info["errors"] = new JsonArray("invalid_arguments", "permission_denied", "busy", "stale_context", "operation_failed", "outcome_unknown", "conflict", "cancelled", "expired", "queue_full");
        info["limits"] = JsonSerializer.SerializeToNode(Limits);
        return Ok(info);
    }

    private async Task<PipeReply> Handle(JsonObject request, string? secret, CancellationToken token)
    {
        try
        {
            if (!Running || request["instance_id"]?.GetValue<string>() != Instance) return ErrorReply("session_closed", "Session closed");
            var method = request["method"]?.GetValue<string>();
            if (method == "hello") return new(Object(new { major = 1, minor = 0, mode = "live", instance_id = Instance,
                capabilities = new { commands = Commands.Keys, mutations = Commands.Values.Where(t => t.Mutates).Select(t => t.Name),
                    edits = executor.PipeEdits, save = executor.SaveEnabled && executor.PipeEdits, atomic = new[] { "place_objects", "move_objects", "delete_objects" } }, limits = Limits }));
            if (request.Any(p => p.Key is not ("method" or "instance_id" or "request_id" or "args" or "expected" or "start_deadline" or "wait_ms")))
                return ErrorReply("invalid_request", "Unknown envelope field");
            if (request.Any(p => p.Value is null))
                return ErrorReply("invalid_request", "Null envelope fields are not supported");
            var args = request["args"]?.AsObject() ?? new JsonObject();
            if (method switch
            {
                "health" or "key.issue" => args.Count != 0,
                "commands.search" => args.Count > 1 || args.Count == 1 && args["query"] == null,
                "commands.describe" => args.Count != 1 || args["name"] == null,
                "job.wait" => args["job_id"] == null || args.Any(p => p.Key is not ("timeout_ms" or "job_id") || p.Value == null),
                "job.cancel" or "job.status" => args.Count != 1 || args["job_id"] == null,
                _ => false,
            }) return ErrorReply("invalid_arguments", "Unknown or missing control argument");
            var queue = executor.Pipe;
            Job job;
            int wait = 0;
            switch (method)
            {
                case "health": return Ok(executor.Health);
                case "commands.search":
                    var query = args["query"]?.GetValue<string>() ?? "";
                    var matches = Commands.Values.Where(t => t.Name.Contains(query, StringComparison.OrdinalIgnoreCase) || t.Description.Contains(query, StringComparison.OrdinalIgnoreCase)).ToArray();
                    return Ok(new { commands = matches.Take(20).Select(Summary), count = matches.Length, incomplete = matches.Length > 20 });
                case "commands.describe":
                    return Commands.TryGetValue(args["name"]?.GetValue<string>() ?? "", out var command) ? Describe(command) : ErrorReply("unknown_method", "Unknown command");
                case "key.issue": return Ok(new { request_id = queue.Issue() });
                case "job.wait": case "job.cancel": case "job.status":
                    var key = args["job_id"]?.GetValue<string>() ?? "";
                    if (queue.Find(key) is not { } found) return ErrorReply("outcome_unknown", "Result unavailable; verify the document and disk before proceeding");
                    job = found;
                    if (method == "job.cancel") job.Cancel();
                    if (method == "job.wait") wait = args["timeout_ms"]?.GetValue<int>() ?? 1000;
                    break;
                default:
                    if (method is null || !Commands.TryGetValue(method, out var tool)) return ErrorReply("unknown_method", "Unknown command");
                    if (request["request_id"]?.GetValue<string>() is not { } id) return ErrorReply("invalid_request", "Issue a key before submitting a command");
                    var arguments = JsonSerializer.SerializeToElement(args);
                    if (tool.Validate(arguments) is { } problem) return ErrorReply("invalid_arguments", problem);
                    var expected = request["expected"]?.AsObject();
                    if (expected is null && (method == "read_batch" || method == "list_objects" && args["offset"]?.GetValue<int>() > 0))
                        return ErrorReply("stale_context", "Supply the original status context for a batch or subsequent page");
                    var deadline = request["start_deadline"]?.GetValue<DateTimeOffset>() ?? DateTimeOffset.UtcNow.AddMinutes(2);
                    wait = request["wait_ms"]?.GetValue<int>() ?? 0;
                    if (wait is < 0 or > 5000) return ErrorReply("invalid_arguments", "wait_ms must be 0..5000");
                    job = executor.Submit(true, id, tool, arguments, expected, deadline, method == "save_plugin" && executor.Authorize(secret.AsSpan()));
                    break;
            }
            if (wait is < 0 or > 5000) return ErrorReply("invalid_arguments", "timeout_ms must be 0..5000");
            if (wait > 0 && !job.Completion.IsCompleted)
            {
                try { await job.Completion.WaitAsync(TimeSpan.FromMilliseconds(wait), token); }
                catch (TimeoutException) { }
            }
            var response = new JsonObject { ["request_id"] = job.Id, ["job_id"] = job.Id, ["state"] = job.State };
            if (!job.Completion.IsCompletedSuccessfully) return new(response);
            var result = job.Completion.Result;
            response["state"] = job.State;
            if (result.IsError) response["error"] = Object(new { code = result.Code ?? "operation_failed", message = result.Message ?? result.Data?["error"]?.ToString() ?? "Command failed", details = result.Data });
            else response["data"] = result.Data?.DeepClone() ?? JsonValue.Create(result.Message);
            if (result.Png != null) response["artifact"] = Object(new { id = job.Id, size = result.Png.Length, mime = "image/png" });
            return new(response, result.Png);
        }
        catch (JobException e) { return ErrorReply(e.Code, e.Message); }
        catch (Exception e) when (e is ArgumentException or FormatException or InvalidOperationException or JsonException or OverflowException)
        { return ErrorReply("invalid_request", "Invalid request fields or types"); }
    }
}
