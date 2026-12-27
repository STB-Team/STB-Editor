using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using StbEditor.Automation;
using StbEditor.Core;
using StbEditor.Render;

namespace StbEditor.Cli;

/// <summary>One private stdin/stdout session, one owner of the file-backed document. Never attaches to a GUI.</summary>
internal sealed partial class HeadlessCli : IDisposable
{
    private const string Usage = """
        stbedit-cli headless session --game GAME [--mo2 PATH --profile NAME] [--state-dir DIR]
                                    [--allow-edits [--allow-save]]
        UTF-8 JSON Lines. Start with {"method":"hello"} and {"method":"get_status"}.
        Read saved records, objects and navigation without opening a window. Use load_cell before
        scene queries. Reopen stale inputs explicitly. For a mutation pass the reviewed status
        context as expected. Only save_plugin can install an inspected preview. Never retry a
        mutation after losing the process. Closing stdin discards unsaved work.
        """;
    private static readonly string[] Reads = ["get_status", "find_records", "get_record", "load_cell", "list_objects", "list_navmeshes", "get_navmesh", "check_navmeshes", "reopen"];
    private static readonly string[] Writes = ["set_active_plugin", "place_objects", "translate_navmesh_z", "undo", "save_test_copy", "save_plugin"];
    private readonly string _instance = Guid.NewGuid().ToString("N");
    private readonly HeadlessWorkspace _files;
    private readonly ProtectedSave _saves;
    private readonly JobQueue _jobs = new();
    private readonly bool _edits, _save;
    private TargetLease? _lease;
    private ActivePlugin? _active;
    private long _scene, _target;
    private bool _released;

    private HeadlessCli(string[] args)
    {
        if (args[0] != "session") throw new ArgumentException(Usage);
        var options = new Dictionary<string, string>(StringComparer.Ordinal);
        for (int i = 1; i < args.Length; i++)
        {
            var key = args[i];
            if (key is "--allow-edits" or "--allow-save") options.Add(key, "");
            else if (key is "--game" or "--mo2" or "--profile" or "--state-dir" && i + 1 < args.Length && !args[i + 1].StartsWith("--", StringComparison.Ordinal))
                options.Add(key, args[++i]);
            else throw new ArgumentException(Usage);
        }
        _edits = options.ContainsKey("--allow-edits");
        _save = options.ContainsKey("--allow-save");
        if (_save && !_edits || !options.TryGetValue("--game", out var game) || string.IsNullOrWhiteSpace(game)) throw new ArgumentException(Usage);
        var state = Path.GetFullPath(options.GetValueOrDefault("--state-dir") ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "STBEditor", "headless"));
        _saves = new(Path.Combine(state, "previews"), Path.Combine(state, "backups"));
        _files = new(game, options.GetValueOrDefault("--mo2"), options.GetValueOrDefault("--profile"), state);
    }

    public static int Run(string[] args)
    {
        Console.OutputEncoding = Console.InputEncoding = new UTF8Encoding(false, true);
        if (args is [] or ["help" or "--help" or "-h"]) { Console.WriteLine(Usage); return 0; }
        try
        {
            using var host = new HeadlessCli(args);
            while (Console.ReadLine() is { } line)
            {
                JsonObject reply;
                try
                {
                    if (Encoding.UTF8.GetByteCount(line) > 4 * 1024 * 1024) throw new ArgumentException("Request too large");
                    reply = host.Dispatch(JsonNode.Parse(line)?.AsObject() ?? throw new JsonException());
                }
                catch (Exception ex) when (ExpectedFailure(ex)) { reply = Failure(ex); }
                Console.WriteLine(reply.ToJsonString());
            }
            return 0;
        }
        catch (Exception ex) when (ExpectedFailure(ex)) { Console.WriteLine(Failure(ex).ToJsonString()); return 2; }
    }

    private static bool ExpectedFailure(Exception ex) => ex is JobException or ArgumentException or IOException or InvalidOperationException
        or FormatException or JsonException or UnauthorizedAccessException or InvalidDataException or OverflowException;
    private static string Code(Exception ex) => ex switch
    {
        JobException job => job.Code,
        StaleInputsException => "stale_inputs",
        ArgumentException or FormatException or JsonException or OverflowException => "invalid_arguments",
        _ => "operation_failed",
    };
    private static JsonObject Failure(Exception ex) => Reply(ToolResult.Text(ex.Message, true, Code(ex)));
    private static JsonObject Json(object data) => JsonSerializer.SerializeToNode(data)!.AsObject();
    private static JsonObject Reply(ToolResult result, string? id = null)
    {
        var reply = new JsonObject { ["state"] = result.IsError ? "failed" : "succeeded" };
        if (id != null)
        {
            reply["request_id"] = id;
            reply["job_id"] = id;
        }
        if (result.IsError) reply["error"] = Json(new { code = result.Code ?? "operation_failed", message = result.Message ?? "Command failed", details = result.Data });
        else reply["data"] = result.Data?.DeepClone() ?? JsonValue.Create(result.Message);
        return reply;
    }

    private JsonObject Context() => Json(new { load = _files.Generation, document = $"{_instance}:{_files.Generation}",
        revision = _files.Document.Version, scene = _scene, cell = _files.Cell?.ToString(), plugin = _active?.Name, target = _target });

    private JsonObject Dispatch(JsonObject request)
    {
        Fields(request, "method", "args", "expected", "request_id");
        var method = Required(request, "method");
        var args = request["args"]?.AsObject() ?? new JsonObject();
        var expected = request["expected"]?.AsObject();
        if (method == "hello") return Json(new { instance_id = _instance, major = 1, minor = 0, mode = "headless", source = "file",
            capabilities = new { commands = Reads.Concat(Writes), mutations = Writes, edits = _edits, save = _save, atomic = new[] { "place_objects", "translate_navmesh_z" } } });
        if (method == "key.issue") return Reply(ToolResult.Json(Json(new { request_id = _jobs.Issue() })));
        if (method == "job.status")
        {
            var prior = _jobs.Find(Required(args, "job_id")) ?? throw new JobException("outcome_unknown", "Result no longer available");
            return Reply(prior.Completion.Result, prior.Id);
        }
        if (Writes.Contains(method))
        {
            if (!_edits || method == "save_plugin" && !_save) throw new JobException("permission_denied", "This session lacks the required launch permission");
            var id = request["request_id"]?.GetValue<string>() ?? _jobs.Issue();
            var input = JsonSerializer.SerializeToElement(args);
            var job = _jobs.Submit(id, JobQueue.Fingerprint(method, input, expected), j =>
            {
                try
                {
                    Verify(expected, required: true);
                    if (j.TryCommit()) j.Finish(Write(method, args, input));
                }
                catch (Exception ex) when (ExpectedFailure(ex)) { j.Finish(ToolResult.Text(ex.Message, true, Code(ex))); }
            }, DateTimeOffset.UtcNow.AddMinutes(2));
            if (!job.Completion.IsCompleted) _jobs.PumpOne();
            return Reply(job.Completion.Result, id);
        }
        if (!Reads.Contains(method)) throw new JobException("unsupported", "Command is not available in a file session");
        if (method == "reopen")
        {
            Fields(args);
            if (!_released && _files.Document.PendingCount != 0) throw new InvalidOperationException("Reopening would discard unsaved work");
            ResetTarget();
            _released = true;
            _files.Reopen();
            _released = false;
            _scene++;
            return Status();
        }
        if (method == "get_status")
        {
            Fields(args);
            Verify(expected, required: false);
            return Status();
        }
        CheckContext(expected, required: false);
        var result = _files.Read(method, JsonSerializer.SerializeToElement(args));
        if (method == "load_cell" && !result.IsError) _scene++;
        return Reply(result);
    }

    private void Verify(JsonObject? expected, bool required)
    {
        if (_released) throw new JobException("stale_inputs", "Reopen the workspace after reload failure");
        _files.VerifyInputs();
        CheckContext(expected, required);
    }

    private void CheckContext(JsonObject? expected, bool required)
    {
        if ((required || expected != null) && !JsonNode.DeepEquals(expected, Context()))
            throw new JobException("stale_context", "Review get_status and supply its context as expected");
    }

    private JsonObject Status() => Reply(ToolResult.Json(Json(new { source = "file", mode = "headless", loaded = true, loading = false,
        mo2_profile = _files.Workspace.Game.Mo2?.ProfileName, active_file = _active?.Name, context = Context(),
        unsaved_changes = _files.Document.PendingCount, next_undo = _files.Document.History.UndoName, ai_may_change = _edits, save_authorized_session = _save })));

    private ToolResult Write(string method, JsonObject args, JsonElement input)
    {
        var ws = _files.Workspace;
        var doc = _files.Document;
        if (method == "set_active_plugin")
        {
            Fields(args, "plugin");
            var name = Required(args, "plugin");
            var plugin = ws.Active.SingleOrDefault(p => p.Name.Equals(name, StringComparison.OrdinalIgnoreCase) && p.IsLoaded && p.Location.Enabled && p.Header?.IsLocalized == false)
                ?? throw new ArgumentException("Select an enabled, loaded, non-localized plugin by filename");
            if (_active != null && _active.Name != plugin.Name) throw new InvalidOperationException("Reopen before selecting a different destination");
            TargetLease? acquired = null;
            try
            {
                if (_lease == null) acquired = TargetLease.Acquire(plugin.Location.Path, expectedNew: false);
                (_lease ?? acquired!).Verify();
                var selected = _saves.Select(ws, plugin, doc);
                _active = selected.Active;
                _lease ??= acquired;
                acquired = null;
                _target++;
                return ToolResult.Json(Json(new { active_file = _active.Name, path = _active.Path, source_sha256 = selected.SourceHash }));
            }
            finally { acquired?.Dispose(); }
        }
        if (_lease == null || _active == null) throw new JobException("no_target", "Select a destination first");
        _lease.Verify();
        switch (method)
        {
            case "place_objects":
                Fields(args, "title", "placements");
                if (_files.Scene is not { } scene || _files.Cell is not { } cell) throw new InvalidOperationException("Load a destination cell first");
                var items = PlacementBatch.Parse(input, _files.Resolve);
                var placed = PlacementBatch.Place(ws, _files.Catalog, _files.Builder, scene, cell, 0, _active, doc, Required(args, "title"), items);
                return ToolResult.Json(Json(new { ref_ids = placed.Select(o => o.Reference.ToString()), undo = doc.History.UndoName }));
            case "translate_navmesh_z":
                Fields(args, "navmesh", "delta_z");
                return TranslateNavmeshZ(_active, Required(args, "navmesh"), input);
            case "undo":
                Fields(args, "redo");
                if (args["redo"]?.GetValue<bool>() == true) doc.Redo(); else doc.Undo();
                _files.RefreshScene();
                return ToolResult.Json(Json(new { unsaved_changes = doc.PendingCount, next_undo = doc.History.UndoName }));
            case "save_test_copy":
                Fields(args, "allow_master_changes");
                var copy = _saves.PrepareCopy(ws, _files.Catalog, _active, doc, args["allow_master_changes"]?.GetValue<bool>() == true);
                _files.VerifyInputs();
                return new ToolResult(Json(new { saved = copy.Path != null, path = copy.Path, source_sha256 = copy.SourceHash, preview_sha256 = copy.PreviewHash,
                    added_masters = copy.Details.AddedMasters, removed_masters = copy.Details.RemovedMasters, lossy_records = copy.Details.LossyRecords,
                    warnings = copy.Details.Warnings }), Message: copy.Error, IsError: copy.Error != null);
            case "save_plugin":
            {
                Fields(args, "plugin", "source_sha256", "preview_sha256");
                using var guard = _lease.GuardInstallation();
                var receipt = _saves.Install(ws, _active, doc, Required(args, "plugin"), Required(args, "source_sha256"), Required(args, "preview_sha256"),
                    () => { _released = true; _files.Release(); });
                return Reload(receipt);
            }
            default: throw new InvalidOperationException("Unknown edit");
        }
    }

    private ToolResult Reload(ProtectedInstallResult receipt)
    {
        string? failure = null;
        if (receipt.WorkspaceReleased)
        {
            try
            {
                if (receipt.Installed && receipt.Error == null) _lease!.Rebind(receipt.Sha256);
                _files.Reopen();
                if (receipt.Installed) failure = ProtectedSave.VerifyReload(_files.Workspace, receipt);
                _released = failure != null;
                _scene++;
            }
            catch (Exception ex) when (ExpectedFailure(ex)) { failure = ex.Message; }
            finally { ResetTarget(); }
        }
        var error = receipt.Error ?? failure;
        return new ToolResult(Json(new { installed = receipt.Installed, path = receipt.Path, backup = receipt.Backup, sha256 = receipt.Sha256,
            reload_state = !receipt.WorkspaceReleased ? "not_started" : failure == null ? "succeeded" : "failed", reload_error = failure }),
            Message: error, IsError: error != null, Code: failure != null ? "reload_failed" : null);
    }

    private static void Fields(JsonObject args, params ReadOnlySpan<string> names)
    {
        foreach (var pair in args) if (!names.Contains(pair.Key) || pair.Value == null) throw new ArgumentException($"Unexpected or null field: {pair.Key}");
    }
    private static string Required(JsonObject args, string name) => args[name]?.GetValue<string>() is { } value && !string.IsNullOrWhiteSpace(value)
        ? value : throw new ArgumentException($"{name} is required");
    private void ResetTarget()
    {
        _saves.Reset();
        _active = null;
        _lease?.Dispose();
        _lease = null;
        _target++;
    }
    public void Dispose()
    {
        try { _files.Dispose(); }
        finally { ResetTarget(); }
    }
}
