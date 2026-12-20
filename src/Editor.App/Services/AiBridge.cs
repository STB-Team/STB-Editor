using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace StbEditor.App.Services;

/// <summary>
/// Local MCP server (Streamable HTTP, JSON responses) on 127.0.0.1 for compatible clients.
/// Saving requires a separate process-scoped bearer token. Optional unrestricted C# scripts require
/// a separate permission: their filesystem/process side effects are neither sandboxed nor undoable.
/// Off by default (View → Settings → AI / MCP); queued calls are authorized on the UI thread.
/// </summary>
internal sealed class AiBridge : IDisposable
{
    public const string Protocol = "2025-03-26";

    private readonly string? _saveToken = TakeSaveToken();
    internal bool SaveEnabled => _saveToken is not null;

    private static string? TakeSaveToken()
    {
        const string key = "STB_EDITOR_SAVE_TOKEN";
        var token = Environment.GetEnvironmentVariable(key);
        Environment.SetEnvironmentVariable(key, null);
        return token is { Length: >= 32 } && token.All(char.IsAsciiLetterOrDigit) ? token : null;
    }

    /// <summary>A tool's answer: MCP content items (text, image) and whether it failed.</summary>
    public sealed record ToolResult(JsonArray Content, bool IsError = false)
    {
        public static ToolResult Text(string text, bool error = false) => new([new JsonObject { ["type"] = "text", ["text"] = text }], error);
        public static ToolResult Json(JsonNode node) => Text(node.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
        public static ToolResult Image(byte[] png, string caption) => new(
        [
            new JsonObject { ["type"] = "image", ["data"] = Convert.ToBase64String(png), ["mimeType"] = "image/png" },
            new JsonObject { ["type"] = "text", ["text"] = caption },
        ]);
    }

    private sealed record Call(AiTools.Tool Tool, JsonElement Arguments, TaskCompletionSource<ToolResult> Done);

    private readonly ConcurrentQueue<Call> _queue = new();
    private TcpListener? _listener;
    private CancellationTokenSource? _stop;
    private readonly object _historyLock = new();
    private readonly List<(DateTime At, string Tool, string Summary, bool Error)> _history = [];

    public int Port { get; private set; }
    public string Status { get; private set; } = "off";
    public bool Running => _listener is not null;

    /// <summary>Work for the UI thread (keeps the editor from idling).</summary>
    public bool HasWork => !_queue.IsEmpty || !UiWork.IsEmpty;

    /// <summary>The last calls (newest first), for the AI / MCP window.</summary>
    public List<(DateTime At, string Tool, string Summary, bool Error)> History { get { lock (_historyLock) return [.. _history]; } }

    /// <summary>Starts or stops the server to match the settings.</summary>
    public void Apply(Settings settings)
    {
        if (settings.AiBridge && (_listener is null || Port != settings.AiBridgePort)) Start(settings.AiBridgePort);
        else if (!settings.AiBridge && _listener is not null) Stop();
    }

    private void Start(int port)
    {
        Stop();
        try
        {
            var listener = new TcpListener(IPAddress.Loopback, port);
            listener.Start();
            _listener = listener;
            Port = port;
            _stop = new CancellationTokenSource();
            var token = _stop.Token;
            Status = $"http://127.0.0.1:{port}/mcp";
            Log.Info($"AI bridge: listening on {Status}");
            _ = Task.Run(() => AcceptLoop(listener, token));
        }
        catch (Exception e)
        {
            _listener = null;
            Status = $"error: {e.Message}";
            Log.Warn($"AI bridge: {e.Message}");
        }
    }

    public void Stop()
    {
        _stop?.Cancel();
        try { _listener?.Stop(); } catch { }
        _listener = null;
        Status = "off";
        while (_queue.TryDequeue(out var call)) call.Done.TrySetResult(ToolResult.Text("the bridge was turned off", true));
    }

    public void Dispose() => Stop();

    private async Task AcceptLoop(TcpListener listener, CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            TcpClient client;
            try { client = await listener.AcceptTcpClientAsync(token); }
            catch { return; }
            _ = Task.Run(() => Serve(client, token), token);
        }
    }

    /// <summary>One HTTP connection: requests in turn until the client closes it.</summary>
    private async Task Serve(TcpClient client, CancellationToken token)
    {
        using var _ = client;
        var stream = client.GetStream();
        try
        {
            while (!token.IsCancellationRequested)
            {
                var request = await ReadRequest(stream, token);
                if (request is null) return;
                var (method, path, headers, body) = request.Value;
                // DNS-rebinding guard: only pages of this machine may call (CLI clients send no Origin).
                if (headers.TryGetValue("origin", out var origin) && !IsLocal(origin))
                {
                    await Respond(stream, 403, "text/plain", "forbidden origin"u8.ToArray(), token);
                    continue;
                }
                if (!path.StartsWith("/mcp", StringComparison.OrdinalIgnoreCase))
                {
                    await Respond(stream, 404, "text/plain", "use /mcp"u8.ToArray(), token);
                    continue;
                }
                switch (method)
                {
                    case "POST":
                        var authorized = _saveToken is not null && headers.TryGetValue("authorization", out var auth)
                            && auth.Equals("Bearer " + _saveToken, StringComparison.Ordinal);
                        var reply = await HandleRpc(body, token, authorized);
                        if (reply is null) await Respond(stream, 202, null, [], token);
                        else await Respond(stream, 200, "application/json", Encoding.UTF8.GetBytes(reply), token);
                        break;
                    case "DELETE":
                        await Respond(stream, 200, null, [], token);
                        break;
                    default:
                        // No server-to-client stream: everything is answered in the POST.
                        await Respond(stream, 405, "text/plain", "POST JSON-RPC to /mcp"u8.ToArray(), token);
                        break;
                }
                if (headers.TryGetValue("connection", out var connection) && connection.Equals("close", StringComparison.OrdinalIgnoreCase)) return;
            }
        }
        catch (Exception e) when (e is IOException or OperationCanceledException or SocketException) { }
    }

    private static bool IsLocal(string origin) =>
        Uri.TryCreate(origin, UriKind.Absolute, out var uri) && (uri.IsLoopback || uri.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase));

    private static async Task<(string Method, string Path, Dictionary<string, string> Headers, byte[] Body)?> ReadRequest(NetworkStream stream, CancellationToken token)
    {
        var head = new List<byte>();
        var one = new byte[1];
        while (true)
        {
            var n = await stream.ReadAsync(one, token);
            if (n == 0) return null;
            head.Add(one[0]);
            if (head.Count >= 4 && head[^1] == '\n' && head[^2] == '\r' && head[^3] == '\n' && head[^4] == '\r') break;
            if (head.Count > 64 * 1024) return null;
        }
        var lines = Encoding.ASCII.GetString([.. head]).Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
        var first = lines[0].Split(' ');
        if (first.Length < 2) return null;
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var line in lines.Skip(1))
        {
            var colon = line.IndexOf(':');
            if (colon > 0) headers[line[..colon].Trim()] = line[(colon + 1)..].Trim();
        }
        var length = headers.TryGetValue("content-length", out var l) && int.TryParse(l, out var len) ? len : 0;
        if (length > 32 * 1024 * 1024) return null;
        var body = new byte[length];
        var read = 0;
        while (read < length)
        {
            var n = await stream.ReadAsync(body.AsMemory(read), token);
            if (n == 0) return null;
            read += n;
        }
        return (first[0].ToUpperInvariant(), first[1], headers, body);
    }

    private static async Task Respond(NetworkStream stream, int status, string? type, byte[] body, CancellationToken token)
    {
        var reason = status switch { 200 => "OK", 202 => "Accepted", 403 => "Forbidden", 404 => "Not Found", 405 => "Method Not Allowed", _ => "Error" };
        var head = new StringBuilder($"HTTP/1.1 {status} {reason}\r\nContent-Length: {body.Length}\r\n");
        if (type is not null) head.Append($"Content-Type: {type}\r\n");
        head.Append("\r\n");
        await stream.WriteAsync(Encoding.ASCII.GetBytes(head.ToString()), token);
        if (body.Length > 0) await stream.WriteAsync(body, token);
        await stream.FlushAsync(token);
    }

    /// <summary>A JSON-RPC message or batch; null when it held only notifications.</summary>
    private async Task<string?> HandleRpc(byte[] body, CancellationToken token, bool authorized)
    {
        JsonNode? request;
        try { request = JsonNode.Parse(body); }
        catch (JsonException) { return Error(null, -32700, "parse error").ToJsonString(); }
        if (request is JsonArray batch)
        {
            var replies = new JsonArray();
            foreach (var item in batch)
                if (await HandleOne(item as JsonObject, token, authorized) is { } reply) replies.Add(reply);
            return replies.Count == 0 ? null : replies.ToJsonString();
        }
        return (await HandleOne(request as JsonObject, token, authorized))?.ToJsonString();
    }

    private async Task<JsonObject?> HandleOne(JsonObject? message, CancellationToken token, bool authorized)
    {
        if (message is null) return Error(null, -32600, "invalid request");
        var id = message["id"]?.DeepClone();
        var method = message["method"]?.GetValue<string>() ?? "";
        if (id is null) return null; // a notification (initialized, cancelled…)
        switch (method)
        {
            case "initialize":
                return Result(id, new JsonObject
                {
                    ["protocolVersion"] = Protocol,
                    ["capabilities"] = new JsonObject { ["tools"] = new JsonObject { ["listChanged"] = false } },
                    ["serverInfo"] = new JsonObject { ["name"] = "stb-editor", ["version"] = typeof(AiBridge).Assembly.GetName().Version?.ToString() ?? "?" },
                    ["instructions"] = AiTools.Instructions,
                });
            case "ping":
                return Result(id, new JsonObject());
            case "tools/list":
                var tools = new JsonArray();
                foreach (var tool in AiTools.All) tools.Add(tool.Describe());
                return Result(id, new JsonObject { ["tools"] = tools });
            case "tools/call":
                var name = message["params"]?["name"]?.GetValue<string>() ?? "";
                var tool2 = AiTools.All.FirstOrDefault(t => t.Name == name);
                if (tool2 is null) return Error(id, -32602, $"unknown tool {name}");
                var arguments = message["params"]?["arguments"] is { } a ? JsonDocument.Parse(a.ToJsonString()).RootElement.Clone() : JsonDocument.Parse("{}").RootElement.Clone();
                var result = name == "save_plugin" && !authorized
                    ? ToolResult.Text("save_plugin requires this session's bearer token", true)
                    : await Run(tool2, arguments, token);
                Remember(name, result);
                return Result(id, new JsonObject { ["content"] = result.Content, ["isError"] = result.IsError });
            default:
                return Error(id, -32601, $"method not found: {method}");
        }
    }

    private void Remember(string tool, ToolResult result)
    {
        var text = result.Content.OfType<JsonObject>().FirstOrDefault(c => c["type"]?.GetValue<string>() == "text")?["text"]?.GetValue<string>() ?? "";
        var summary = text.Length > 140 ? text[..140].Replace('\n', ' ') + "…" : text.Replace('\n', ' ');
        lock (_historyLock)
        {
            _history.Insert(0, (DateTime.Now, tool, summary, result.IsError));
            if (_history.Count > 60) _history.RemoveAt(_history.Count - 1);
        }
    }

    /// <summary>Queues a call for the UI thread and waits for its answer (two minutes at most).</summary>
    private async Task<ToolResult> Run(AiTools.Tool tool, JsonElement arguments, CancellationToken token)
    {
        var call = new Call(tool, arguments, new TaskCompletionSource<ToolResult>(TaskCreationOptions.RunContinuationsAsynchronously));
        _queue.Enqueue(call);
        Platform.MainWindow.Wake();
        var finished = await Task.WhenAny(call.Done.Task, Task.Delay(TimeSpan.FromMinutes(2), token));
        return finished == call.Done.Task ? call.Done.Task.Result : ToolResult.Text("the editor did not answer in time (busy loading?)", true);
    }

    private static readonly ConcurrentQueue<Action<EditorApp>> UiWork = new();

    /// <summary>Runs something on the UI thread between frames (a tool that went to a worker and comes back to commit).</summary>
    public static Task<T> OnUi<T>(EditorApp app, Func<EditorApp, T> work)
    {
        var done = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        UiWork.Enqueue(editor =>
        {
            try { done.TrySetResult(work(editor)); }
            catch (Exception e) { done.TrySetException(e); }
        });
        Platform.MainWindow.Wake();
        return done.Task;
    }

    /// <summary>Each frame, on the UI thread: runs the queued calls.</summary>
    public void Pump(EditorApp app)
    {
        while (UiWork.TryDequeue(out var work)) work(app);
        while (_queue.TryDequeue(out var call))
        {
            if (PermissionError(app.Settings, call.Tool.Edits, call.Tool.Scripts) is { } denied)
            {
                call.Done.TrySetResult(ToolResult.Text(denied, true));
                continue;
            }
            var blockedByProposal = app.RenderWindow.PendingProposal is not null &&
                call.Tool.Name is not ("apply_proposal" or "reject_proposal" or "set_active_plugin");
            if (call.Tool.Edits && (blockedByProposal || app.Saver.IsBusy || app.Saver.AwaitingConfirmation is not null
                || app.Loader is not null || app.RenderWindow.NavmeshGenerating))
            {
                call.Done.TrySetResult(ToolResult.Text("complete the pending proposal, save, data load or navmesh generation before editing", true));
                continue;
            }
            try
            {
                var task = call.Tool.Run(app, call.Arguments);
                task.ContinueWith(t => call.Done.TrySetResult(t.IsCompletedSuccessfully ? t.Result
                    : ToolResult.Text(t.Exception?.GetBaseException().Message ?? "failed", true)), TaskScheduler.Default);
            }
            catch (Exception e)
            {
                call.Done.TrySetResult(ToolResult.Text($"{e.GetType().Name}: {e.Message}", true));
            }
        }
    }

    /// <summary>Checked when a queued call executes, and again before script execution and record commit.</summary>
    internal static string? PermissionError(Settings settings, bool edits, bool scripts = false) =>
        !settings.AiBridge ? "the AI / MCP bridge is turned off" :
        edits && !settings.AiBridgeEdits ? "AI edits are turned off (View → Settings → AI / MCP)" :
        scripts && !settings.AiBridgeScripts ? "remote C# scripts are turned off: separate explicit permission is required (View → Settings → AI / MCP). C# is unrestricted local code; filesystem/process side effects are not undoable." :
        null;

    private static JsonObject Result(JsonNode id, JsonNode result) => new() { ["jsonrpc"] = "2.0", ["id"] = id, ["result"] = result };

    private static JsonObject Error(JsonNode? id, int code, string text) =>
        new() { ["jsonrpc"] = "2.0", ["id"] = id, ["error"] = new JsonObject { ["code"] = code, ["message"] = text } };
}
