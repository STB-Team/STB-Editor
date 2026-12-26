using StbEditor.Automation;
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

    internal LiveExecutor Executor { get; } = new();
    internal LiveApi Local { get; }
    public AiBridge() => Local = new(Executor);
    internal bool SaveEnabled => Executor.SaveEnabled;
    internal void BeginLoad() => Executor.BeginLoad();
    internal void EndLoad(bool success) => Executor.EndLoad(success);
    public bool HasWork => Executor.HasWork;
    public void Pump(EditorApp app) => Executor.Pump(app);

    private volatile TcpListener? _listener;
    private CancellationTokenSource? _stop;
    private readonly object _historyLock = new();
    private readonly List<(DateTime At, string Tool, string Summary, bool Error)> _history = [];

    public int Port { get; private set; }
    public string Status { get; private set; } = "off";
    public bool Running => _listener is not null;

    private readonly SemaphoreSlim _connections = new(16);

    /// <summary>The last calls (newest first), for the AI / MCP window.</summary>
    public List<(DateTime At, string Tool, string Summary, bool Error)> History { get { lock (_historyLock) return [.. _history]; } }

    /// <summary>Starts or stops the server to match the settings.</summary>
    public void Apply(Settings settings)
    {
        if (settings.AiBridge && (Status == "off" || Port != settings.AiBridgePort)) Start(settings.AiBridgePort);
        else if (!settings.AiBridge && Status != "off") Stop();
        Executor.Configure(false, Running && settings.AiBridge, settings.AiBridgeEdits, settings.AiBridgeScripts);
        Local.Apply(settings);
    }

    private void Start(int port)
    {
        Stop();
        Port = port;
        try
        {
            var listener = new TcpListener(IPAddress.Loopback, port);
            listener.Start();
            _listener = listener;
            _stop = new CancellationTokenSource();
            var token = _stop.Token;
            Status = $"http://127.0.0.1:{port}/mcp";
            Log.Info($"AI bridge: listening on {Status}");
            _ = AcceptLoop(listener, token);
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
        var stopping = Interlocked.Exchange(ref _stop, null);
        stopping?.Cancel();
        stopping?.Dispose();
        _listener?.Stop();
        _listener = null;
        Status = "off";
        Executor.Configure(false, false, false, false);
    }

    public void Dispose()
    {
        Local.Dispose();
        Stop();
    }

    private async Task AcceptLoop(TcpListener listener, CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            TcpClient client;
            try { client = await listener.AcceptTcpClientAsync(token); }
            catch (Exception e)
            {
                if (!token.IsCancellationRequested)
                {
                    Log.Error($"automation mcp listener stopped {e.GetType().Name}");
                    if (Interlocked.CompareExchange(ref _listener, null, listener) == listener)
                    {
                        Status = $"error: {e.GetType().Name}";
                        listener.Stop();
                    }
                }
                return;
            }
            if (_connections.Wait(0)) _ = Serve(client, token);
            else client.Dispose();
        }
    }

    /// <summary>One HTTP connection: requests in turn until the client closes it.</summary>
    private async Task Serve(TcpClient client, CancellationToken token)
    {
        using var _ = client;
        var connection = Guid.NewGuid().ToString("N");
        try
        {
            var stream = client.GetStream();
            while (!token.IsCancellationRequested)
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
                timeout.CancelAfter(TimeSpan.FromSeconds(30));
                var request = await ReadRequest(stream, timeout.Token);
                timeout.CancelAfter(TimeSpan.FromMinutes(3));
                if (request is null) return;
                var (method, path, headers, body) = request.Value;
                // DNS-rebinding guard: only pages of this machine may call (CLI clients send no Origin).
                if (headers.TryGetValue("origin", out var origin) && !IsLocal(origin))
                {
                    await Respond(stream, 403, "text/plain", "forbidden origin"u8.ToArray(), timeout.Token);
                    continue;
                }
                if (!path.StartsWith("/mcp", StringComparison.OrdinalIgnoreCase))
                {
                    await Respond(stream, 404, "text/plain", "use /mcp"u8.ToArray(), timeout.Token);
                    continue;
                }
                switch (method)
                {
                    case "POST":
                        var authorized = headers.TryGetValue("authorization", out var auth) &&
                            auth.StartsWith("Bearer ", StringComparison.Ordinal) && Executor.Authorize(auth.AsSpan(7));
                        var reply = await HandleRpc(body, timeout.Token, authorized, connection);
                        if (reply is null) await Respond(stream, 202, null, [], timeout.Token);
                        else await Respond(stream, 200, "application/json", Encoding.UTF8.GetBytes(reply), timeout.Token);
                        break;
                    case "DELETE":
                        await Respond(stream, 200, null, [], timeout.Token);
                        break;
                    default:
                        // No server-to-client stream: everything is answered in the POST.
                        await Respond(stream, 405, "text/plain", "POST JSON-RPC to /mcp"u8.ToArray(), timeout.Token);
                        break;
                }
                if (headers.TryGetValue("connection", out var disposition) && disposition.Equals("close", StringComparison.OrdinalIgnoreCase)) return;
            }
        }
        catch (Exception e) when (e is IOException or OperationCanceledException or SocketException or InvalidOperationException or ArgumentException or JsonException)
        {
            if (!token.IsCancellationRequested) Log.Warn($"automation mcp connection={connection} interrupted {e.GetType().Name}");
        }
        finally { _connections.Release(); }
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
            if (n == 0 && head.Count == 0) return null;
            if (n == 0) throw new EndOfStreamException();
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
        if (length is < 0 or > 32 * 1024 * 1024) return null;
        var body = new byte[length];
        var read = 0;
        while (read < length)
        {
            var n = await stream.ReadAsync(body.AsMemory(read), token);
            if (n == 0) throw new EndOfStreamException();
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
    private async Task<string?> HandleRpc(byte[] body, CancellationToken token, bool authorized, string connection)
    {
        JsonNode? request;
        try { request = JsonNode.Parse(body); }
        catch (JsonException) { return Error(null, -32700, "parse error").ToJsonString(); }
        if (request is JsonArray batch)
        {
            var replies = new JsonArray();
            foreach (var item in batch)
                if (await HandleOne(item as JsonObject, token, authorized, connection) is { } reply) replies.Add(reply);
            return replies.Count == 0 ? null : replies.ToJsonString();
        }
        return (await HandleOne(request as JsonObject, token, authorized, connection))?.ToJsonString();
    }

    private async Task<JsonObject?> HandleOne(JsonObject? message, CancellationToken token, bool authorized, string connection)
    {
        token.ThrowIfCancellationRequested();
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
                foreach (var tool in AiTools.All)
                    tools.Add(new JsonObject { ["name"] = tool.Name, ["description"] = tool.Description, ["inputSchema"] = tool.Schema.DeepClone() });
                return Result(id, new JsonObject { ["tools"] = tools });
            case "job.status":
                var existing = Executor.Mcp.Find(message["params"]?["job_id"]?.GetValue<string>() ?? "");
                if (existing is null) return Error(id, -32001, "outcome_unknown");
                var status = existing.Completion.IsCompletedSuccessfully ? Encode(existing.Completion.Result) : new JsonObject();
                status["state"] = existing.State;
                return Result(id, status);
            case "tools/call":
                var name = message["params"]?["name"]?.GetValue<string>() ?? "";
                var tool2 = AiTools.All.FirstOrDefault(t => t.Name == name);
                if (tool2 is null) return Error(id, -32602, $"unknown tool {name}");
                var arguments = JsonSerializer.SerializeToElement(message["params"]?["arguments"] ?? new JsonObject());
                var result = await Run(tool2, arguments, token, connection, authorized);
                Remember(name, result);
                return Result(id, Encode(result));
            default:
                return Error(id, -32601, $"method not found: {method}");
        }
    }

    private void Remember(string tool, ToolResult result)
    {
        var text = result.Message ?? result.Code ?? (result.IsError ? "failed" : "ok");
        var summary = text.Length > 140 ? text[..140].Replace('\n', ' ') + "…" : text.Replace('\n', ' ');
        lock (_historyLock)
        {
            _history.Insert(0, (DateTime.Now, tool, summary, result.IsError));
            if (_history.Count > 60) _history.RemoveAt(_history.Count - 1);
        }
    }

    private static readonly JsonSerializerOptions Indented = new() { WriteIndented = true };

    private static JsonObject Encode(ToolResult result)
    {
        var content = new JsonArray();
        if (result.Png is { } png)
            content.Add(new JsonObject { ["type"] = "image", ["data"] = Convert.ToBase64String(png), ["mimeType"] = "image/png" });
        content.Add(new JsonObject { ["type"] = "text", ["text"] = result.Data?.ToJsonString(Indented) ?? result.Message });
        return new JsonObject { ["content"] = content, ["isError"] = result.IsError };
    }

    private async Task<ToolResult> Run(Tool tool, JsonElement arguments, CancellationToken token, string connection, bool authorized)
    {
        try
        {
            var id = Executor.Mcp.Issue();
            var job = Executor.Submit(false, id, tool, arguments, null, DateTimeOffset.UtcNow.AddMinutes(2), authorized);
            Log.Info($"automation mcp connection={connection} job={id} method={tool.Name}");
            try { return await job.Completion.WaitAsync(TimeSpan.FromMinutes(2), token); }
            catch (Exception e) when (e is TimeoutException or OperationCanceledException)
            {
                if (job.CancelIfQueued()) return ToolResult.Text($"cancelled before start; job_id={id}", true);
                return ToolResult.Text($"wait ended; check job.status job_id={id}; do not repeat", true);
            }
        }
        catch (JobException e) { return ToolResult.Text(e.Code, true); }
    }

    private static JsonObject Result(JsonNode id, JsonNode result) => new() { ["jsonrpc"] = "2.0", ["id"] = id, ["result"] = result };

    private static JsonObject Error(JsonNode? id, int code, string text) =>
        new() { ["jsonrpc"] = "2.0", ["id"] = id, ["error"] = new JsonObject { ["code"] = code, ["message"] = text } };
}
