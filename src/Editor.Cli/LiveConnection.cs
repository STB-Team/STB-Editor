using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using StbEditor.Automation;
using static StbEditor.Cli.LiveCli;

namespace StbEditor.Cli;

/// <summary>One verified pipe and its per-launch permissions; also used by client-side compositions.</summary>
internal sealed class LiveConnection : IAsyncDisposable
{
    internal const int MaxWaitMs = 5_000;
    private const int PollMs = 250;
    private const string SaveToken = "STB_EDITOR_SAVE_TOKEN";
    private readonly LocalClient _client;
    private readonly string? _secret;
    private readonly string? _artifacts;
    private readonly int? _launchedPid;
    private readonly HashSet<string> _commands;
    private readonly HashSet<string> _mutations;

    private LiveConnection(LocalClient client, string? secret, string? artifacts, int? launchedPid)
    {
        _client = client;
        _secret = secret;
        _artifacts = artifacts;
        _launchedPid = launchedPid;
        _commands = ReadCapabilities(client.Hello, "commands");
        _mutations = ReadCapabilities(client.Hello, "mutations");
    }

    internal bool Connected { get; private set; } = true;
    internal JsonObject Started() => new()
    {
        ["state"] = "succeeded",
        ["data"] = new JsonObject { ["pid"] = _launchedPid, ["hello"] = _client.Hello.DeepClone() },
    };

    internal static string ResolveExe(string? specified)
    {
        try
        {
            if (specified is not null)
            {
                var path = Path.GetFullPath(specified);
                return File.Exists(path) ? path : throw Input($"Editor executable does not exist: {path}");
            }
            var beside = Path.Combine(AppContext.BaseDirectory, "STBEditor.exe");
            if (File.Exists(beside)) return beside;
            var portable = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "STBEditor.exe"));
            if (File.Exists(portable)) return portable;
            throw Input("STBEditor.exe was not found beside the CLI or one directory up. Specify --exe PATH.");
        }
        catch (ArgumentException ex) { throw Input(ex.Message); }
    }

    internal static JsonObject List(string exe) => new()
    {
        ["state"] = "succeeded",
        ["data"] = new JsonObject { ["sessions"] = DescribeSessions(LocalClient.Sessions(exe)) },
    };

    internal static async Task<LiveConnection> OpenAsync(string exe, LiveOptions options, CancellationToken ct)
    {
        string? secret = null;
        int? pid = null;
        string instance;
        if (options.Start)
        {
            if (options.AllowSave) secret = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
            using var child = StartEditor(exe, options, secret);
            pid = child.Id;
            instance = await FindChildAsync(exe, child, ct);
        }
        else
        {
            var sessions = LocalClient.Sessions(exe);
            if (options.Instance is { } requested)
            {
                if (!sessions.Any(s => s.InstanceId == requested))
                    throw LiveFailure.Error("no_session", "The specified editor instance is not available.",
                        details: new() { ["sessions"] = DescribeSessions(sessions) });
                instance = requested;
            }
            else if (sessions.Count == 1) instance = sessions[0].InstanceId;
            else if (sessions.Count == 0)
                throw LiveFailure.Error("no_session", "No matching Live session. Enable Local API in View > AI / MCP in the intended editor.");
            else
                throw LiveFailure.Error("ambiguous_session", "Several Live sessions match. Select one with --instance.",
                    details: new() { ["sessions"] = DescribeSessions(sessions) });
        }

        LocalClient client;
        try { client = await LocalClient.ConnectAsync(exe, instance, ct); }
        catch (Exception ex) when (ex is IOException or TimeoutException)
        {
            throw LiveFailure.Error("connection_error", $"Could not connect to the selected editor: {ex.Message}");
        }
        try { return new(client, secret, options.Artifacts, pid); }
        catch (LiveFailure) { await client.DisposeAsync(); throw; }
    }

    [DllImport("kernel32.dll")]
    private static extern nint GetStdHandle(int id);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetHandleInformation(nint handle, uint mask, uint flags);

    // Redirecting the child's standard streams does not stop CreateProcess from inheriting
    // other inheritable pipe handles. The parent's JSON reader would wait for GUI exit at EOF.
    private static void KeepClientStreamsPrivate()
    {
        foreach (var id in new[] { -10, -11, -12 })
        {
            var handle = GetStdHandle(id);
            if (handle != 0 && handle != -1 && !SetHandleInformation(handle, 1, 0))
            {
                var error = Marshal.GetLastWin32Error();
                if (error != 6 /* ERROR_INVALID_HANDLE: detached console */) throw new Win32Exception(error);
            }
        }
    }

    private static Process StartEditor(string exe, LiveOptions options, string? secret)
    {
        var start = new ProcessStartInfo(exe)
        {
            UseShellExecute = false,
            WorkingDirectory = Path.GetDirectoryName(exe)!,
            // Do not let the GUI hold the calling client's JSON Lines handles open.
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        start.Environment.Remove(SaveToken);
        if (secret is not null) start.Environment[SaveToken] = secret;
        start.ArgumentList.Add("--open");
        Add("--game", options.Game is { } game ? Path.GetFullPath(game) : null);
        Add("--cell", options.Cell);
        if (options.SettingsDir is { } settings) start.Environment["STB_EDITOR_STATE_DIR"] = Path.GetFullPath(settings);
        try
        {
            KeepClientStreamsPrivate();
            var child = Process.Start(start) ?? throw LiveFailure.Error("start_failed", "Windows did not start the editor.");
            child.StandardInput.Close();
            return child;
        }
        catch (Win32Exception ex) { throw LiveFailure.Error("start_failed", $"Could not launch the editor: {ex.Message}"); }

        void Add(string name, string? value)
        {
            if (value is null) return;
            start.ArgumentList.Add(name);
            start.ArgumentList.Add(value);
        }
    }

    private static async Task<string> FindChildAsync(string exe, Process child, CancellationToken ct)
    {
        try
        {
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                if (child.HasExited)
                    throw LiveFailure.Error("start_failed", $"The launched editor exited with code {child.ExitCode} before opening a Live session.");
                foreach (var session in LocalClient.Sessions(exe))
                    if (session.Pid == child.Id) return session.InstanceId;
                await Task.Delay(PollMs, ct);
            }
        }
        catch (OperationCanceledException)
        {
            throw LiveFailure.Error("timeout", "The launched editor did not open a Live session before waiting stopped. " +
                "It was not stopped; check its log and enable Local API in View > AI / MCP.",
                details: new() { ["pid"] = child.Id });
        }
    }

    private static JsonArray DescribeSessions(IReadOnlyList<SessionInfo> sessions)
    {
        var list = new JsonArray();
        foreach (var session in sessions)
            list.Add(new JsonObject { ["instance_id"] = session.InstanceId, ["pid"] = session.Pid });
        return list;
    }

    private static HashSet<string> ReadCapabilities(JsonObject hello, string name)
    {
        if (hello["capabilities"] is not JsonObject capabilities || capabilities[name] is not JsonArray list)
            throw LiveFailure.Error("protocol_error", $"The editor's hello has no capabilities.{name} array.");
        var result = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in list)
        {
            if (Text(item) is not { Length: > 0 } command)
                throw LiveFailure.Error("protocol_error", $"The editor sent an invalid capabilities.{name} entry.");
            result.Add(command);
        }
        return result;
    }

    internal async Task<JsonObject> WaitReadyAsync(CancellationToken ct)
    {
        JsonObject? last = null;
        try
        {
            while (true)
            {
                last = await RunAsync(new() { ["method"] = "get_status" }, ct);
                if (last["error"] is not null) return last;
                if (last["data"] is not JsonObject data || !Boolean(data["loaded"], out bool loaded) || !Boolean(data["loading"], out bool loading))
                    throw LiveFailure.Error("protocol_error", "The editor's status has no valid data-loading state.");
                if (loaded && !loading) return last;
                await Task.Delay(PollMs, ct);
            }
        }
        catch (OperationCanceledException)
        {
            throw LiveFailure.Error("timeout", "Waiting for editor data stopped before it was ready.",
                details: last?["data"] is JsonObject status ? new() { ["last_status"] = status.DeepClone() } : null);
        }
    }

    internal async Task<JsonObject> RunAsync(JsonObject request, CancellationToken ct)
    {
        var method = ValidateRequest(request);
        if (method == "hello") return (JsonObject)_client.Hello.DeepClone();
        if (IsControl(method))
        {
            var job = method.StartsWith("job.", StringComparison.Ordinal) ? Text(request["args"]?["job_id"]) : null;
            var reply = await SendAsync(request, ct, job: job, uncertain: job is not null);
            return SaveArtifact(reply);
        }

        if (!_commands.Contains(method))
            throw LiveFailure.Error("unknown_command", $"The connected editor does not expose '{method}'. Use live commands --search.");
        if (method == "save_plugin" && _secret is null)
            throw LiveFailure.Error("permission_denied", "save_plugin requires this CLI to launch the editor with session --start --allow-save.");
        return await RunToolAsync(request, method, _mutations.Contains(method), ct);
    }

    private async Task<JsonObject> RunToolAsync(JsonObject request, string method, bool mutates, CancellationToken ct)
    {
        if (mutates && !request.ContainsKey("expected"))
        {
            var status = await RunToolAsync(new() { ["method"] = "get_status" }, "get_status", false, ct);
            if (status["error"] is not null) return status;
            if (status["data"] is not JsonObject data || data["context"] is not JsonObject context)
                throw LiveFailure.Error("protocol_error", "get_status did not return the context needed for a mutation.");
            request["expected"] = context.DeepClone();
        }

        var key = Text(request["request_id"]);
        if (key is null)
        {
            var issued = await SendAsync(new() { ["method"] = "key.issue" }, ct);
            if (issued.Body["error"] is not null) return issued.Body;
            key = Text((issued.Body["data"] as JsonObject)?["request_id"]);
            if (string.IsNullOrEmpty(key)) throw LiveFailure.Error("protocol_error", "key.issue did not return a request ID.");
            request["request_id"] = key;
        }
        request["args"] ??= new JsonObject();
        ct.ThrowIfCancellationRequested();
        var reply = await SendAsync(request, ct, requestId: key, uncertain: mutates,
            secret: method == "save_plugin" ? _secret : null);
        if (request.ContainsKey("wait_ms")) return SaveArtifact(reply);

        // The pipe can process one request at a time. Never resubmit the original tool to wait.
        while (Text(reply.Body["state"]) is "queued" or "running" or "committing")
        {
            var job = Text(reply.Body["job_id"]);
            if (job is null)
                throw LiveFailure.Error(mutates ? "outcome_unknown" : "protocol_error", "The editor returned an active request without a job ID.", request: key);
            if (ct.IsCancellationRequested)
                throw LiveFailure.Error("timeout", "Waiting stopped; this job was not cancelled. Poll its status before taking further action.", key, job,
                    details: new() { ["last_state"] = Text(reply.Body["state"]) });
            reply = await SendAsync(new()
            {
                ["method"] = "job.wait",
                ["args"] = new JsonObject { ["job_id"] = job, ["timeout_ms"] = 1_000 },
            }, ct, key, job, uncertain: mutates);
        }
        return SaveArtifact(reply);
    }

    private async Task<PipeReply> SendAsync(JsonObject request, CancellationToken ct, string? requestId = null, string? job = null,
        bool uncertain = false, string? secret = null)
    {
        ct.ThrowIfCancellationRequested();
        try
        {
            var reply = await _client.SendAsync(request, secret, ct);
            if (reply.Body["error"] is JsonObject error)
            {
                if (Text(error["code"]) == "session_closed") Connected = false;
                if (Text(error["code"]) == "outcome_unknown")
                {
                    if (requestId is not null) reply.Body["request_id"] ??= requestId;
                    if (job is not null) reply.Body["job_id"] ??= job;
                    if (error["details"] is null) error["details"] = new JsonObject { ["instance_id"] = _client.InstanceId };
                }
            }
            return reply;
        }
        catch (ArgumentException ex) { throw Input(ex.Message); }
        catch (Exception ex) when (ex is IOException or TimeoutException or OperationCanceledException)
        {
            Connected = false;
            throw LiveFailure.Error(uncertain ? "outcome_unknown" : "connection_lost", uncertain
                ? "The verified connection ended before a result was received. Reconcile this request or job on the original instance; do not retry the action automatically."
                : "The verified connection ended before a response was received. No reconnect was attempted.", requestId, job,
                new() { ["instance_id"] = _client.InstanceId });
        }
    }

    private JsonObject SaveArtifact(PipeReply reply)
    {
        if (reply.Png is not { } png) return reply.Body;
        var metadata = (JsonObject)reply.Body["artifact"]!; // Already validated by LocalClient.
        string? created = null;
        try
        {
            var dir = Path.GetFullPath(_artifacts ?? Path.Combine(Path.GetTempPath(), "STBEditor", "live"));
            Directory.CreateDirectory(dir);
            var path = Path.Combine(dir, $"shot-{Guid.NewGuid():N}.png");
            using (var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                created = path;
                file.Write(png);
            }
            metadata["path"] = path;
            return reply.Body;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            if (created is not null)
            {
                try { File.Delete(created); }
                catch (Exception cleanup) when (cleanup is IOException or UnauthorizedAccessException) { }
            }
            throw LiveFailure.Error("artifact_write_failed", $"Could not save the PNG in scratch: {ex.Message}",
                Text(reply.Body["request_id"]), Text(reply.Body["job_id"]),
                new() { ["operation_state"] = Text(reply.Body["state"]), ["artifact"] = metadata.DeepClone() });
        }
    }

    private static bool IsControl(string method) => method is "hello" or "health" or "key.issue" or "commands.search"
        or "commands.describe" or "job.status" or "job.wait" or "job.cancel";

    internal static string ValidateRequest(JsonObject request, bool toolOnly = false)
    {
        var method = RequiredText(request, "method");
        bool control = IsControl(method);
        if (toolOnly && control && method != "key.issue") throw Input($"Use the dedicated live command for '{method}'.");
        foreach (var (name, value) in request)
        {
            switch (name)
            {
                case "method": break;
                case "args" when value is JsonObject: break;
                case "expected" when !control && value is JsonObject: break;
                case "request_id" when !control: RequiredText(request, name); break;
                case "wait_ms" when !control: RequireWait(value, name); break;
                case "start_deadline" when !control:
                    var text = RequiredText(request, name);
                    if (!DateTimeOffset.TryParseExact(text, ["yyyy-MM-dd'T'HH:mm:ss'Z'", "yyyy-MM-dd'T'HH:mm:ss.FFFFFFF'Z'",
                            "yyyy-MM-dd'T'HH:mm:sszzz", "yyyy-MM-dd'T'HH:mm:ss.FFFFFFFzzz"], CultureInfo.InvariantCulture,
                            DateTimeStyles.AssumeUniversal, out var deadline) || deadline.Offset != TimeSpan.Zero)
                        throw Input("start_deadline must be an ISO 8601 UTC timestamp.");
                    break;
                default: throw Input($"Unexpected field or type '{name}' for '{method}'.");
            }
        }
        if (!control) return method;

        var args = request["args"] as JsonObject;
        switch (method)
        {
            case "hello" or "health" or "key.issue":
                if (args is { Count: > 0 }) throw Input($"'{method}' does not take arguments.");
                break;
            case "commands.search":
                if (args is not { Count: 1 } || Text(args["query"]) is null) throw Input("commands.search requires args.query (string).");
                break;
            case "commands.describe":
                if (args is not { Count: 1 }) throw Input("commands.describe requires only args.name.");
                RequiredText(args, "name");
                break;
            case "job.status" or "job.wait" or "job.cancel":
                if (args is null) throw Input($"'{method}' requires args.job_id.");
                RequiredText(args, "job_id");
                foreach (var (name, value) in args)
                {
                    if (name == "job_id") continue;
                    if (name != "timeout_ms" || method != "job.wait") throw Input($"Unexpected argument '{name}' for '{method}'.");
                    RequireWait(value, name);
                }
                break;
        }
        return method;
    }

    private static string RequiredText(JsonObject obj, string name) => Text(obj[name]) is { } value && !string.IsNullOrWhiteSpace(value)
        ? value : throw Input($"'{name}' must be a non-empty string.");

    private static void RequireWait(JsonNode? value, string name)
    {
        if (value is not JsonValue scalar || !scalar.TryGetValue<int>(out int ms) || ms < 0 || ms > MaxWaitMs)
            throw Input($"'{name}' must be an integer from 0 to {MaxWaitMs}.");
    }

    private static bool Boolean(JsonNode? node, out bool value)
    {
        value = false;
        return node is JsonValue scalar && scalar.TryGetValue(out value);
    }

    public ValueTask DisposeAsync() => _client.DisposeAsync();
}
