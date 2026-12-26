using System.Numerics;
using System.Reflection;
using System.Text.Json;
using Mutagen.Bethesda;
using Mutagen.Bethesda.Plugins;
using Mutagen.Bethesda.Skyrim;
using StbEditor.Core;

namespace StbEditor.App.Services;

/// <summary>--autotest-ai-placement &lt;scratch-dir&gt; --cell …: tests placement commands, review and undo without saving.</summary>
internal sealed class AiPlacementTest
{
    private readonly string[] _args = Environment.GetCommandLineArgs();
    public bool Completed { get; private set; } = !Environment.GetCommandLineArgs().Contains("--autotest-ai-placement");

    public void Step(EditorApp app)
    {
        if (!Completed && app.Loader != null && !_checkedLoad)
        {
            _checkedLoad = true;
            CheckQueue(app, new { }, blocked: true);
        }
        if (Completed || app.Session is not { } session || app.Loader is not null || !app.RenderWindow.IsSettled || app.RenderWindow.Scene is not { } scene) return;
        var arg = Array.IndexOf(_args, "--autotest-ai-placement");
        if (arg + 1 >= _args.Length || _args[arg + 1].StartsWith("--", StringComparison.Ordinal))
            throw new InvalidOperationException("--autotest-ai-placement requires a scratch directory");
        var directory = Path.GetFullPath(_args[arg + 1]);
        var path = Path.Combine(directory, "STBEditorAiPlacementTest.esp");
        var lightPath = Path.Combine(directory, "STBEditorAiPlacementLightTest.esp");
        Require(!File.Exists(path) && !File.Exists(lightPath), "scratch plugin already exists");
        var oldActive = app.ActivePlugin;
        var doc = app.Document;
        var window = app.RenderWindow;
        Require(doc.PendingCount == 0 && !doc.History.CanUndo && !doc.History.CanRedo, "autotest must start with a clean document");
        var active = ActivePlugin.ForNew(path, false, false, session.Game, session.Workspace.DefaultEncoding);
        app.SetActivePlugin(null);
        try
        {
            var baseKey = session.Workspace.ParseFormReference("00000034") ?? throw new InvalidOperationException("XMarkerHeading is missing");
            CheckNavmeshCommitGuard(app, active, ActivePlugin.ForNew(path, false, false, session.Game, session.Workspace.DefaultEncoding));
            var pos = scene.Focus;
            var first = pos + new Vector3(32, 16, 10);
            var second = pos + new Vector3(-48, 32, 20);
            var items = new[]
            {
                new { @base = baseKey.ToString(), position = new[] { first.X, first.Y, first.Z }, rotation_deg = new[] { 0f, 0f, 90f }, scale = 1.25f },
                new { @base = baseKey.ToString(), position = new[] { second.X, second.Y, second.Z }, rotation_deg = new[] { 10f, 20f, -45f }, scale = 0.75f },
            };
            var payload = new { title = "MCP placement review regression", placements = items };
            var sceneCount = scene.Objects.Count;
            var version = doc.Version;
            var historyVersion = doc.History.Version;
            var next = active.NextObjectId;

            Require(Call(app, "place_objects", payload).IsError, "direct placement without a destination was accepted");
            Require(!Call(app, "propose_placements", payload).IsError, "preview without an active file failed");
            var rejected = window.PendingProposal!;
            Require(rejected.Changes.Count == 2 && rejected.Changes.All(c => c.Object.Reference.IsNull && !scene.Objects.Contains(c.Object)), "preview objects have entered the editable scene");
            CheckQueue(app, payload, blocked: true);
            Require(window.RenderOptions!.Proposed.Count == 2, "placed objects were not marked for preview");
            RequireUnchanged(app, sceneCount, version, historyVersion, next, active);
            Require(Call(app, "propose_placements", payload).IsError && ReferenceEquals(window.PendingProposal, rejected), "a second proposal replaced the pending review");
            Require(Call(app, "place_objects", payload).IsError, "direct placement bypassed the pending review");
            Require(Call(app, "save_test_copy", new { }).IsError, "a test copy bypassed pending review");
            Require(Call(app, "reject_proposal", new { proposal = rejected.Id + 1 }).IsError && window.PendingProposal == rejected, "wrong ID discarded a preview");
            Require(Call(app, "apply_proposal", new { proposal = rejected.Id }).IsError && window.PendingProposal == rejected, "remote Apply without destination");
            Require(!Call(app, "reject_proposal", new { proposal = rejected.Id }).IsError, "remote Reject failed");
            Require(rejected.Status == "rejected" && rejected.Decided.Task.Result == "rejected" && window.PendingProposal is null && window.RenderOptions.Proposed.Count == 0, "reject did not discard preview");
            RequireUnchanged(app, sceneCount, version, historyVersion, next, active);

            var badItems = items.ToArray();
            badItems[1] = badItems[1] with { position = [1, 2] };
            var invalid = new { title = "invalid placement", placements = badItems };
            Require(Call(app, "propose_placements", invalid).IsError && Call(app, "place_objects", invalid).IsError && window.PendingProposal is null, "malformed later placement was accepted");
            RequireUnchanged(app, sceneCount, version, historyVersion, next, active);
            badItems[1] = items[1] with { @base = "MissingPlacementBaseForAutotest" };
            Require(Call(app, "place_objects", new { title = "invalid base", placements = badItems }).IsError, "unknown later base was accepted");
            RequireUnchanged(app, sceneCount, version, historyVersion, next, active);
            Require(Call(app, "propose_placements", new { title = "empty batch", placements = Array.Empty<object>() }).IsError, "empty proposal was accepted");
            RequireUnchanged(app, sceneCount, version, historyVersion, next, active);

            // The existing transform preview must not be overwritten by the new placement preview.
            if (scene.Objects.FirstOrDefault(o => !o.IsDeleted) is { } existing)
            {
                var before = existing.State;
                var moved = before with { Position = before.Position + new Vector3(5, 0, 0) };
                var old = window.Propose("existing move", [(existing, moved)]);
                Require(Call(app, "propose_placements", payload).IsError && ReferenceEquals(window.PendingProposal, old) && existing.State.NearlyEquals(moved), "placement disrupted the existing transform preview");
                window.Decide(false);
                Require(existing.State.NearlyEquals(before), "rejecting the original preview changed the real reference");
            }
            RequireUnchanged(app, sceneCount, version, historyVersion, next, active);

            Require(!Call(app, "propose_placements", payload).IsError, "apply preview failed");
            var applied = window.PendingProposal!;
            window.Decide(true);
            Require(ReferenceEquals(applied, window.PendingProposal) && !applied.Decided.Task.IsCompleted && app.ActivePlugin is null,
                "Apply without an active file must keep the review pending");
            RequireUnchanged(app, sceneCount, version, historyVersion, next, active);
            app.SetActivePlugin(active);
            Require(!Call(app, "apply_proposal", new { proposal = applied.Id }).IsError, "remote Apply failed");
            Require(Call(app, "apply_proposal", new { proposal = applied.Id }).IsError, "repeated Apply was accepted");
            Require(applied.Status == "applied" && applied.PlacedReferences.Count == 2 && applied.PlacedReferences.Distinct().Count() == 2, "Apply did not create two different references");
            Require(doc.History.Version == historyVersion + 1 && doc.History.Entries.Count == 1 && scene.Objects.Count == sceneCount + 2, "Apply did not create exactly one undo step and two scene objects");
            var ids = applied.PlacedReferences.ToArray();
            var after = new[] { new RefState(first, new Vector3(0, 0, MathF.PI / 2), 1.25f, false), new RefState(second, new Vector3(10, 20, -45) * (MathF.PI / 180), 0.75f, false) };
            for (var i = 0; i < ids.Length; i++)
                Require(doc.Context(ids[i])?.Base == baseKey && doc.TryGet(ids[i], out var state) && state.NearlyEquals(after[i]) && window.ObjectOf(ids[i])?.State.NearlyEquals(after[i]) == true, "new reference has the wrong transform or base");

            var pending = doc.PendingCount;
            var copyResult = Call(app, "save_test_copy", new { });
            if (copyResult.IsError)
                throw new InvalidOperationException($"autotest-ai-placement: test copy failed: {copyResult.Message ?? copyResult.Data?.ToJsonString()}");
            var saved = copyResult.Data?["path"]?.GetValue<string>()
                ?? throw new InvalidOperationException("autotest-ai-placement: test copy did not return a path");
            Require(File.Exists(saved) && Path.GetFileName(saved) == active.Name && !File.Exists(path) && doc.PendingCount == pending && ReferenceEquals(app.ActivePlugin, active),
                "test copy changed the active file or live document");
            try
            {
                using var check = SkyrimMod.CreateFromBinaryOverlay(saved, session.Game.Release);
                var placed = check.EnumerateMajorRecords().OfType<IPlacedObjectGetter>().Where(r => ids.Contains(r.FormKey)).ToDictionary(r => r.FormKey);
                for (var i = 0; i < ids.Length; i++)
                {
                    var record = placed[ids[i]];
                    var position = record.Placement!.Position;
                    Require(record.Base.FormKey == baseKey && Vector3.Distance(new Vector3(position.X, position.Y, position.Z), after[i].Position) < 0.01f,
                        "test copy did not save the new placements");
                }
            }
            finally { Directory.Delete(Path.GetDirectoryName(saved)!, recursive: true); }
            doc.Undo();
            Require(doc.PendingCount == 0 && !doc.NewReferences.Any() && ids.All(id => window.ObjectOf(id) is null), "one undo did not remove the complete batch");
            doc.Redo();
            Require(ids.All(id => window.ObjectOf(id) is not null && doc.IsChanged(id)), "one redo did not restore the complete batch");
            doc.Undo();

            var reserved = new { @base = baseKey.ToString(), position = new[] { first.X, first.Y, first.Z }, object_id = 0x1000 };
            Require(Call(app, "place_objects", new { title = "duplicate", placements = new[] { reserved, reserved } }).IsError
                && doc.PendingCount == 0, "duplicate object IDs mutated the document");
            Require(!Call(app, "place_objects", new { title = "reserved ID", placements = new[] { reserved } }).IsError
                && doc.IsChanged(new FormKey(active.ModKey, 0x1000)), "failed batch leaked a reserved ID");
            doc.Undo();

            // Direct structured placement goes through the same commit path and is also one step.
            CheckQueue(app, payload, blocked: false);
            var direct = Call(app, "place_objects", payload);
            Require(!direct.IsError && doc.History.Entries.Count == 1 && doc.NewReferences.Count() == 2, "direct batch did not create a single undo step");
            doc.Undo();
            Require(doc.PendingCount == 0 && !doc.NewReferences.Any(), "direct batch did not undo completely");

            // With only one FormID left, applying two placements fails after some work. Neither the
            // first allocated ID nor a partially created CELL/reference may leak out of the batch.
            var light = ActivePlugin.ForNew(lightPath, true, false, session.Game, session.Workspace.DefaultEncoding);
            while (light.Remaining > 1) light.Allocate();
            app.SetActivePlugin(light);
            sceneCount = scene.Objects.Count;
            version = doc.Version;
            historyVersion = doc.History.Version;
            next = light.NextObjectId;
            Require(!Call(app, "propose_placements", payload).IsError, "review allocated IDs prematurely");
            var failed = window.PendingProposal!;
            window.Decide(true);
            Require(failed.Status.StartsWith("failed:", StringComparison.Ordinal) && window.PendingProposal is null && window.RenderOptions.Proposed.Count == 0, "exhausted FormIDs did not fail and clean up Apply");
            RequireUnchanged(app, sceneCount, version, historyVersion, next, light);
            Require(light.Allocate().ID == next, "failed Apply did not release its allocated FormID");

            // A pending preview cannot survive reloading the cell (even a hidden viewport).
            app.SetActivePlugin(active);
            Require(!Call(app, "propose_placements", payload).IsError, "reload preview failed");
            var reloaded = window.PendingProposal!;
            var view = window.CaptureView() ?? throw new InvalidOperationException("no view state");
            window.RestoreView(app, view);
            Require(window.PendingProposal is null && reloaded.Status.StartsWith("rejected:", StringComparison.Ordinal) && reloaded.Decided.Task.IsCompleted && window.RenderOptions.Proposed.Count == 0, "cell reload left a pending preview");
            Require(doc.PendingCount == 0 && !File.Exists(path) && !File.Exists(lightPath), "preview/apply wrote to disk");
            Completed = true;
            Log.Info("autotest-ai-placement: all-or-nothing review/reject/apply, direct placement, verified test copy, undo/redo, ID exhaustion, reload and delayed NAVM commit guards passed");
        }
        finally
        {
            window.Decide(false);
            doc.Clear();
            app.SetActivePlugin(oldActive);
        }
    }

    private static ToolResult Call(EditorApp app, string tool, object payload) =>
        AiTools.All.Single(t => t.Name == tool).Run(app, JsonSerializer.SerializeToElement(payload)).GetAwaiter().GetResult();

    private bool _checkedLoad;

    private static void CheckQueue(EditorApp app, object payload, bool blocked)
    {
        var before = (app.Document.Version, app.Document.History.Version, app.ActivePlugin?.NextObjectId);
        var executor = new LiveExecutor();
        var tool = AiTools.All.Single(t => t.Name == "place_objects");
        var args = JsonSerializer.SerializeToElement(payload);
        var deadline = DateTimeOffset.UtcNow.AddSeconds(5);
        executor.Configure(true, true, true, false);
        var context = executor.Context(app);
        var job = executor.Submit(true, executor.Pipe.Issue(), tool, args, context, deadline, false);
        if (!blocked)
        {
            executor.Configure(true, true, false, false);
            executor.Configure(true, true, true, false);
        }
        executor.Pump(app);
        Require(job.Completion.IsCompletedSuccessfully && job.Completion.Result.Code == (blocked ? "busy" : "permission_denied"),
            "queue did not reject a busy or revoked placement");
        executor.Configure(false, true, true, false);
        var expired = executor.Submit(false, executor.Mcp.Issue(), tool, args, null, deadline, false);
        Require(expired.CancelIfQueued(), "could not remove timed-out MCP placement");
        var stopped = executor.Submit(true, executor.Pipe.Issue(), tool, args, context, deadline, false);
        executor.Configure(true, false, false, false);
        executor.Pump(app);
        Require(stopped.State == "cancelled" && expired.State == "cancelled" &&
            before == (app.Document.Version, app.Document.History.Version, app.ActivePlugin?.NextObjectId), "late placement after revocation or timeout");
    }

    private static void CheckNavmeshCommitGuard(EditorApp app, ActivePlugin target, ActivePlugin replacement)
    {
        var executor = new LiveExecutor();
        executor.Configure(true, true, true, false);
        executor.Configure(false, true, true, false);
        TaskCompletionSource<ToolResult> pending = null!;
        Func<EditorApp, string?>? guard = null;
        // Keep real dispatch metadata and capture the guard during actual job execution.
        // Pause only the handler so the UI can change context without starting Recast or touching NAVM.
        var tool = AiTools.All.Single(t => t.Name == "generate_navmesh") with
        {
            Run = (_, _) =>
            {
                guard = executor.CommitGuard();
                return pending.Task;
            },
        };
        var args = JsonSerializer.SerializeToElement(new { });
        var settings = app.Settings;
        var previousSettings = (settings.LocalApi, settings.LocalApiEdits, settings.AiBridge, settings.AiBridgeEdits);
        var doc = app.Document;
        var window = app.RenderWindow;
        var scene = window.Scene!;
        var cell = window.LoadedCell;
        // Replace one identity at a time (real reloads change several) and restore it before the UI resumes.
        var documentProperty = typeof(EditorApp).GetProperty(nameof(EditorApp.Document))!;
        const BindingFlags privateInstance = BindingFlags.Instance | BindingFlags.NonPublic;
        var sceneField = window.GetType().GetField("_scene", privateInstance)!;
        var cellField = window.GetType().GetField("_cell", privateInstance)!;
        var oldTarget = app.ActivePlugin;
        app.SetActivePlugin(target);
        try
        {
            Check("unchanged Live job");
            Check("unchanged MCP job", pipe: false);
            Check("Live grant revoked and restored", change: () =>
            {
                executor.Configure(true, true, false, false);
                executor.Configure(true, true, true, false);
            });
            Check("Live disabled before Apply", change: () => settings.LocalApi = false);
            Check("Live edits revoked before Apply", change: () => settings.LocalApiEdits = false);
            Check("MCP disabled before Apply", pipe: false, change: () => settings.AiBridge = false);
            Check("MCP edits revoked before Apply", pipe: false, change: () => settings.AiBridgeEdits = false);
            Check("same plugin name but different target", change: () => app.SetActivePlugin(replacement),
                restore: () => app.SetActivePlugin(target));
            var otherDocument = new EditDocument();
            while (otherDocument.Version < doc.Version) otherDocument.Clear();
            Check("same revision but different document", change: () => documentProperty.SetValue(app, otherDocument),
                restore: () => documentProperty.SetValue(app, doc));
            var otherScene = new StbEditor.Render.Scene { Title = scene.Title, IsInterior = scene.IsInterior, Lighting = scene.Lighting };
            Check("different scene", change: () => sceneField.SetValue(window, otherScene),
                restore: () => sceneField.SetValue(window, scene));
            Check("different cell", change: () => cellField.SetValue(window, new FormKey(target.ModKey, 0x800)),
                restore: () => cellField.SetValue(window, cell));
            Check("cancelled Live job", cancel: true);
            Check("changed document revision", change: doc.Clear);
        }
        finally
        {
            app.SetActivePlugin(oldTarget);
            (settings.LocalApi, settings.LocalApiEdits, settings.AiBridge, settings.AiBridgeEdits) = previousSettings;
        }

        void Check(string name, bool pipe = true, Action? change = null, Action? restore = null, bool cancel = false)
        {
            // Only this job's channel is authorized, and the settings are not applied to the executor.
            (settings.LocalApi, settings.LocalApiEdits, settings.AiBridge, settings.AiBridgeEdits) = (pipe, pipe, !pipe, !pipe);
            pending = new TaskCompletionSource<ToolResult>(TaskCreationOptions.RunContinuationsAsynchronously);
            guard = null;
            var queue = pipe ? executor.Pipe : executor.Mcp;
            var job = executor.Submit(pipe, queue.Issue(), tool, args, executor.Context(app), DateTimeOffset.UtcNow.AddSeconds(5), false);
            executor.Pump(app);
            Require(guard is not null && job.State == "running", $"{name}: job did not wait for delayed commit");
            try
            {
                change?.Invoke();
                if (cancel) Require(job.Cancel(), $"{name}: cancellation was refused before commit");
                var error = guard!(app);
                var allowed = change is null && !cancel;
                Require((error is null) == allowed, $"{name}: unexpected commit authorization ({error ?? "allowed"})");
                Require(job.State == (cancel ? "cancelled" : allowed && pipe ? "committing" : "running"),
                    $"{name}: unexpected job state at commit ({job.State})");
                if (allowed && pipe) Require(!job.Cancel(), $"{name}: cancellation was accepted after commit");
                pending.SetResult(ToolResult.Text(error ?? "accepted", error is not null));
                var result = job.Completion.GetAwaiter().GetResult();
                Require(result.IsError != allowed && (!cancel || result.Code == "cancelled"), $"{name}: incorrect job result");
            }
            finally { restore?.Invoke(); }
        }
    }

    private static void RequireUnchanged(EditorApp app, int sceneCount, int version, int historyVersion, uint next, ActivePlugin active)
    {
        Require(app.Document.PendingCount == 0 && app.Document.Version == version && app.Document.History.Version == historyVersion
            && app.RenderWindow.Scene!.Objects.Count == sceneCount && active.NextObjectId == next, "an unaccepted or failed proposal mutated the scene, document, history or FormID allocator");
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException($"autotest-ai-placement: {message}");
    }
}
