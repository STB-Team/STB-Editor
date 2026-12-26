using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using StbEditor.Automation;

namespace StbEditor.App.Services;

internal sealed class LiveExecutor
{
    private sealed record Rights(bool Enabled, bool Edit, bool Scripts);
    private sealed record Invocation(Job Job, bool Pipe, Rights Grant, JsonObject Context);
    private static readonly AsyncLocal<Invocation?> Current = new();
    private volatile Rights _http = new(false, false, false), _pipe = new(false, false, false);
    private readonly ConcurrentQueue<Action<EditorApp>> _returns = new();
    private readonly string? _token;
    private long _load, _loadStart, _heartbeat = Environment.TickCount64;
    private volatile string? _busy;
    private bool _preferPipe;
    internal readonly JobQueue Mcp = new(), Pipe = new();
    internal bool HasWork => Mcp.HasWork || Pipe.HasWork || !_returns.IsEmpty;
    internal bool IsPipe => Current.Value?.Pipe == true;
    internal bool CanEdit => (IsPipe ? _pipe : _http) is { Enabled: true, Edit: true };
    internal bool PipeEdits => _pipe is { Enabled: true, Edit: true };
    internal bool SaveEnabled => _token != null;
    internal object Health => new { ui_age_ms = Environment.TickCount64 - Interlocked.Read(ref _heartbeat), busy = _busy, load = Interlocked.Read(ref _load) };

    internal LiveExecutor()
    {
        const string key = "STB_EDITOR_SAVE_TOKEN";
        var token = Environment.GetEnvironmentVariable(key);
        Environment.SetEnvironmentVariable(key, null);
        if (token is { Length: >= 32 and <= 256 } && token.All(char.IsAsciiLetterOrDigit)) _token = token;
    }

    internal bool Authorize(ReadOnlySpan<char> value) => _token != null &&
        CryptographicOperations.FixedTimeEquals(MemoryMarshal.AsBytes(value), MemoryMarshal.AsBytes(_token.AsSpan()));

    internal void Configure(bool pipe, bool enabled, bool edits, bool scripts)
    {
        var old = pipe ? _pipe : _http;
        if (old.Enabled == enabled && old.Edit == edits && old.Scripts == scripts) return;
        var next = new Rights(enabled, edits, scripts);
        if (pipe) _pipe = next; else _http = next;
        if (!enabled) (pipe ? Pipe : Mcp).CancelQueued(_ => true);
    }

    internal void BeginLoad()
    {
        _loadStart = Environment.TickCount64;
        Log.Info($"automation load={Interlocked.Increment(ref _load)} begin");
    }

    internal void EndLoad(bool success) => Log.Info($"automation load={_load} success={success} ms={Environment.TickCount64 - _loadStart}");

    private readonly ConditionalWeakTable<object, Stamp> _identities = new();
    private sealed class Stamp { internal readonly string Value = Guid.NewGuid().ToString("N"); }
    private string? Id(object? item) => item == null ? null : _identities.GetValue(item, static _ => new Stamp()).Value;
    internal JsonObject Context(EditorApp app) => new()
    {
        ["load"] = _load, ["document"] = Id(app.Document), ["revision"] = app.Document.Version,
        ["scene"] = Id(app.RenderWindow.Scene), ["cell"] = app.RenderWindow.LoadedCell?.ToString(),
        ["plugin"] = app.ActivePlugin?.Name, ["target"] = Id(app.ActivePlugin), ["proposal"] = app.RenderWindow.PendingProposal?.Id,
    };

    internal Job Submit(bool pipe, string id, Tool tool, JsonElement args, JsonObject? expected, DateTimeOffset deadline, bool authorized)
    {
        var grant = pipe ? _pipe : _http;
        var queued = Environment.TickCount64;
        var fingerprint = pipe ? JobQueue.Fingerprint(tool.Name, args, expected) : id;
        var job = (pipe ? Pipe : Mcp).Submit(id, fingerprint, j =>
        {
            var app = _pumping!;
            var now = Environment.TickCount64;
            var tag = $"automation {(pipe ? "pipe" : "mcp")} job={id} method={tool.Name}";
            Log.Info($"{tag} ui load={_load} queue_ms={now - queued}");
            var invocation = new Invocation(j, pipe, grant, Context(app));
            Current.Value = invocation;
            _busy = tool.Name;
            try
            {
                if (!Valid(invocation) || tool.Edits && !grant.Edit || tool.Scripts && (pipe || !grant.Scripts) || tool.Name == "save_plugin" && !authorized)
                    j.Finish(ToolResult.Text("channel, editing, script or save permission denied", true, "permission_denied"));
                else if ((pipe && tool.Mutates || expected != null) && !JsonNode.DeepEquals(expected, invocation.Context))
                    j.Finish(ToolResult.Text("refresh get_status before acting", true, "stale_context"));
                else if (tool.Mutates && Busy(app, tool))
                    j.Finish(ToolResult.Text("complete the pending proposal, save, load or generation first", true, "busy"));
                else
                {
                    if (tool.Edits && tool.Name is not ("open_project" or "set_active_plugin" or "reject_proposal" or "save_plugin" or "save_test_copy") &&
                        app.ActivePlugin is { } active)
                        app.VerifyTarget(active);
                    if (!tool.Mutates || tool.Name == "generate_navmesh" || j.TryCommit())
                        _ = Complete(j, tool.Run(app, args), tag, now);
                }
            }
            catch (Exception e) { Fail(j, tag, e); }
            finally { Current.Value = null; _busy = null; }
        }, deadline);
        Platform.MainWindow.Wake();
        return job;
    }

    private bool Valid(Invocation call) => call.Grant.Enabled && ReferenceEquals(call.Grant, call.Pipe ? _pipe : _http);
    private static bool Busy(EditorApp app, Tool tool) =>
        app.Saver.IsBusy || app.Saver.AwaitingConfirmation != null || app.Loader != null || app.RenderWindow.NavmeshGenerating ||
        app.RenderWindow.IsLoading && tool.Edits || app.RenderWindow.PendingProposal != null &&
        (tool.Edits && tool.Name is not ("apply_proposal" or "reject_proposal" or "set_active_plugin") || tool.Name is "load_cell" or "propose_changes" or "propose_placements");

    private static async Task Complete(Job job, Task<ToolResult> task, string tag, long start)
    {
        try
        {
            var result = await task.ConfigureAwait(false);
            job.Finish(result);
            Log.Info($"{tag} outcome={job.State} run_ms={Environment.TickCount64 - start}");
        }
        catch (Exception e) { Fail(job, tag, e); }
    }

    private static void Fail(Job job, string tag, Exception e)
    {
        Log.Warn($"{tag} failed {e.GetType().Name}");
        job.Finish(ToolResult.Text(e.GetBaseException().Message, true, "operation_failed"));
    }

    internal static string? PermissionError(Settings settings, bool edits, bool scripts = false) =>
        !settings.AiBridge || edits && !settings.AiBridgeEdits || scripts && !settings.AiBridgeScripts ? "MCP permission revoked" : null;

    internal Func<EditorApp, string?> CommitGuard()
    {
        var call = Current.Value;
        return app =>
        {
            var denied = call is null ? PermissionError(app.Settings, true) :
                !Valid(call) || !call.Grant.Edit ||
                !(call.Pipe ? app.Settings.LocalApi && app.Settings.LocalApiEdits : app.Settings.AiBridge && app.Settings.AiBridgeEdits) ||
                !JsonNode.DeepEquals(call.Context, Context(app)) ? "permissions or editing context changed" : null;
            if (denied is not null) return denied;
            if (app.ActivePlugin is { } active)
            {
                try { app.VerifyTarget(active); }
                catch (InvalidOperationException ex) { return ex.Message; }
            }
            return call is null || !call.Pipe || call.Job.TryCommit() ? null : "job cancelled";
        };
    }

    internal static Task<T> OnUi<T>(EditorApp app, Func<EditorApp, T> action)
    {
        var done = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        var call = Current.Value;
        app.Bridge.Executor._returns.Enqueue(editor =>
        {
            var executor = editor.Bridge.Executor;
            try
            {
                if (call != null && (!executor.Valid(call) || !JsonNode.DeepEquals(call.Context, executor.Context(editor))))
                    throw new InvalidOperationException("permissions or editing context changed");
                done.SetResult(action(editor));
            }
            catch (Exception e) { done.SetException(e); }
        });
        Platform.MainWindow.Wake();
        return done.Task;
    }

    private EditorApp? _pumping;
    internal void Pump(EditorApp app)
    {
        var start = Environment.TickCount64;
        if (start - _heartbeat > 2000 && HasWork) Log.Warn($"automation ui gap_ms={start - _heartbeat} load={_load}");
        Interlocked.Exchange(ref _heartbeat, start);
        _pumping = app;
        try
        {
            for (int i = 0; i < 8 && Environment.TickCount64 - start < 5; i++)
            {
                if (_returns.TryDequeue(out var work)) { work(app); continue; }
                _preferPipe = !_preferPipe;
                if (!(_preferPipe ? Pipe : Mcp).PumpOne() && !(_preferPipe ? Mcp : Pipe).PumpOne()) break;
            }
        }
        finally { _pumping = null; }
    }
}
