using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using static StbEditor.Cli.LiveCli;

namespace StbEditor.Cli;

internal static class Survey
{
    private const int CleanupMs = 10_000;
    private const string Manifest = "manifest.json";
    private static readonly JsonSerializerOptions ManifestFormat = new() { WriteIndented = true };
    private static readonly string[] CleanOptions =
        ["markers", "collision", "navmesh", "disabled", "light_radius", "cell_borders", "highlight_actors"];
    private static readonly (string Name, int Yaw, int Pitch)[] Views =
        [("north", 180, -20), ("east", 270, -20), ("south", 0, -20), ("west", 90, -20), ("overhead", 0, -85)];

    internal static double Number(string text, string option, bool positive = false) =>
        double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var value) && double.IsFinite(value) && (!positive || value > 0)
            ? value : throw Input($"{option} requires {(positive ? "a positive finite number" : "finite coordinates")}.");

    internal static string PrepareDirectory(string? output) => ArtifactIO(() =>
    {
        var directory = output is null
            ? Directory.CreateTempSubdirectory("stb-survey-").FullName
            : Directory.CreateDirectory(Path.GetFullPath(output)).FullName;
        if (Path.Exists(Path.Combine(directory, Manifest)))
            throw Input($"A survey manifest already exists in '{directory}'. Choose a fresh --output-dir.");
        return directory;
    });

    internal static async Task<JsonObject> RunAsync(LiveConnection connection, LiveOptions options, CancellationToken stop, CancellationToken interrupt)
    {
        var directory = options.Artifacts!;
        var views = new JsonArray();
        var stage = "opening_scene";
        Scene? baseline = null;
        JsonObject? originalCamera = null, originalView = null, lastCamera = null, report = null;
        bool cameraChanged = false, viewChanged = false;
        LiveFailure? failure = null;
        var restoreErrors = new JsonObject();
        // Do not tear down the pipe on a soft timeout or Ctrl+C while a command is already
        // awaiting its reply. Finish that IPC exchange before attempting bounded restoration.
        using var drain = new CancellationTokenSource(options.TimeoutMs + CleanupMs);
        try
        {
            stop.ThrowIfCancellationRequested();
            var status = Data(Require(await connection.WaitReadyAsync(stop)));
            var before = Object(status["context"], "status context");
            if (options.Cell is { } cell)
                await Call("load_cell", new() { ["cell"] = cell.Trim() }, before, stop, drain.Token);
            baseline = await ReadyScene(stop, drain.Token, allowNoRender: options.Cell is not null, openingFrom: options.Cell is null ? null : before);
            originalCamera = lastCamera = CameraArgs(baseline.Camera);
            stage = "view_options";
            var currentView = Data(await Call("set_view_options", new(), baseline.Context, stop, drain.Token));
            originalView = new();
            var clean = new JsonObject();
            foreach (var key in CleanOptions)
                if (Boolean(currentView[key], key))
                {
                    originalView[key] = true;
                    clean[key] = false;
                }
            var center = options.SurveyCenter is { } xyz
                ? new JsonArray(xyz[0], xyz[1], xyz[2])
                : DefaultCenter(baseline);
            var radius = options.SurveyRadius ?? (baseline.Interior ? 1000 : 3000);
            if (center.Any(axis => Math.Abs(axis!.GetValue<double>()) + radius > float.MaxValue))
                throw Input("The survey center and radius exceed the camera's coordinate range.");
            if (clean.Count > 0)
            {
                viewChanged = true;
                await Call("set_view_options", clean, baseline.Context, stop, drain.Token);
            }
            if (options.Cell is not null)
            {
                stage = "arrival";
                await Capture("arrival", baseline);
            }
            foreach (var (name, yaw, pitch) in Views)
            {
                stage = name;
                var scene = await CurrentScene(stop, drain.Token);
                cameraChanged = true;
                var aimed = Data(await Call("look_at", new()
                {
                    ["position"] = center.DeepClone(), ["distance"] = radius, ["yaw_deg"] = yaw, ["pitch_deg"] = pitch,
                }, scene.Context, stop, drain.Token));
                lastCamera = CameraArgs(Object(aimed["camera"], "camera"));
                scene = await CurrentScene(stop, drain.Token);
                await Capture(name, scene);
            }
            stop.ThrowIfCancellationRequested();
            report = new JsonObject
            {
                ["directory"] = directory, ["loaded_cell"] = baseline.Render["loaded_cell"]?.DeepClone(),
                ["render_title"] = baseline.Render["title"]?.DeepClone(), ["center"] = center, ["radius"] = radius,
                ["views"] = views, ["manifest_path"] = Path.Combine(directory, Manifest),
            };
        }
        catch (LiveFailure error) { failure = error; }
        catch (OperationCanceledException) { failure = Stopped(); }
        finally
        {
            if (cameraChanged || viewChanged)
            {
                using var cleanup = new CancellationTokenSource(CleanupMs);
                if (cameraChanged)
                    await Restore("camera", async () =>
                    {
                        var scene = await CurrentScene(cleanup.Token, cleanup.Token, restoring: true);
                        var moved = Data(await Call("set_camera", (JsonObject)originalCamera!.DeepClone(), scene.Context,
                            cleanup.Token, cleanup.Token));
                        lastCamera = CameraArgs(Object(moved["camera"], "camera"));
                        if (!JsonNode.DeepEquals(originalCamera, lastCamera))
                            throw LiveFailure.Error("restore_failed", "The editor did not return the original camera pose.");
                    });
                if (viewChanged)
                    await Restore("view_options", async () =>
                    {
                        var scene = await CurrentScene(cleanup.Token, cleanup.Token, restoring: true);
                        var restored = Data(await Call("set_view_options", (JsonObject)originalView!.DeepClone(), scene.Context,
                            cleanup.Token, cleanup.Token));
                        foreach (var (key, value) in originalView)
                            if (!JsonNode.DeepEquals(value, restored[key]))
                                throw LiveFailure.Error("restore_failed", $"The editor did not restore view option '{key}'.");
                    });
            }
        }

        if (failure is null && stop.IsCancellationRequested) failure = Stopped();
        if (restoreErrors.Count > 0)
        {
            failure ??= LiveFailure.Error("restore_failed", "Survey frames were captured, but the original view was not restored.");
            AddDetails(failure)["restoration_errors"] = restoreErrors;
        }
        if (failure is null)
        {
            stage = "manifest";
            try
            {
                Publish(directory, report!);
                return new JsonObject { ["state"] = "succeeded", ["data"] = report };
            }
            catch (LiveFailure error) { failure = error; }
        }
        var details = AddDetails(failure);
        details["directory"] = directory;
        details["stage"] = stage;
        details["frames_saved"] = views.Count;
        details["view_restored"] = baseline is null ? null : restoreErrors.Count == 0;
        return failure.Body;

        async Task<Scene> CurrentScene(CancellationToken check, CancellationToken io, bool restoring = false)
        {
            var scene = await ReadyScene(check, io);
            // Exterior streaming replaces the render scene as the accepted camera crosses a
            // grid boundary. The cell, world, document and camera must still match our survey.
            var streamed = !baseline!.Interior && !scene.Interior &&
                JsonNode.DeepEquals(baseline.Render["worldspace"], scene.Render["worldspace"]);
            if (!SameContext(baseline.Context, scene.Context, allowSceneChange: streamed) ||
                ((!restoring || !baseline.Interior) && !JsonNode.DeepEquals(lastCamera, CameraArgs(scene.Camera))))
                throw LiveFailure.Error("stale_context", "The editor scene, document or camera changed during the survey.");
            return scene;
        }

        async Task<Scene> ReadyScene(CancellationToken check, CancellationToken io, bool allowNoRender = false, JsonObject? openingFrom = null)
        {
            while (true)
            {
                var data = Data(await Call("get_status", null, null, check, io));
                var context = Object(data["context"], "status context");
                if (!Boolean(data["loaded"], "loaded") || Boolean(data["loading"], "loading") ||
                    openingFrom is not null && !SameContext(openingFrom, context, allowSceneChange: true, allowCellChange: true))
                    throw LiveFailure.Error("stale_context", "The survey's editor data or document changed.");
                if (data["render"] is JsonObject render)
                {
                    if (!Boolean(render["loading"], "render.loading"))
                    {
                        if (openingFrom is not null && JsonNode.DeepEquals(openingFrom["scene"], context["scene"]))
                            throw LiveFailure.Error("scene_not_ready", "The requested cell did not produce a new Render Window scene.");
                        return new Scene(context, render, Object(render["camera"], "camera"), Boolean(render["interior"], "interior"));
                    }
                }
                else if (!allowNoRender) throw LiveFailure.Error("scene_not_ready", "Open a cell in the Render Window or pass --cell.");
                await Task.Delay(100, check);
            }
        }

        async Task Capture(string name, Scene scene)
        {
            var reply = await Call("screenshot", new()
            {
                ["max_width"] = options.SurveyMaxWidth, ["wait_for_streaming"] = true, ["overlay"] = false,
            }, scene.Context, stop, drain.Token);
            var artifact = Object(reply["artifact"], "screenshot artifact");
            var staged = Text(artifact["path"]) ?? throw Protocol("The screenshot has no local PNG path.");
            try
            {
                await CurrentScene(stop, drain.Token);
                var path = Path.Combine(directory, $"{views.Count + 1:D2}-{name}.png");
                ArtifactIO(() => File.Move(staged, path));
                artifact["path"] = path;
                views.Add(new JsonObject { ["name"] = name, ["camera"] = scene.Camera.DeepClone(), ["artifact"] = artifact.DeepClone() });
            }
            finally { DeleteTemp(staged); }
        }

        async Task Restore(string part, Func<Task> restore)
        {
            try
            {
                if (!connection.Connected)
                    throw LiveFailure.Error("connection_lost", "The original verified connection is unavailable; restore the view manually.");
                await restore();
            }
            catch (LiveFailure error) { restoreErrors[part] = error.Body; }
            catch (OperationCanceledException)
            {
                restoreErrors[part] = LiveFailure.Error("timeout", "The view restoration deadline elapsed.").Body;
            }
        }

        async Task<JsonObject> Call(string method, JsonObject? args, JsonObject? context, CancellationToken check, CancellationToken io)
        {
            check.ThrowIfCancellationRequested();
            var request = new JsonObject { ["method"] = method };
            if (args is not null) request["args"] = args;
            if (context is not null) request["expected"] = context.DeepClone();
            return Require(await connection.RunAsync(request, io));
        }

        LiveFailure Stopped() => interrupt.IsCancellationRequested
            ? LiveFailure.Error("interrupted", "The survey was interrupted.")
            : LiveFailure.Error("timeout", "The survey deadline elapsed.");
    }

    private sealed record Scene(JsonObject Context, JsonObject Render, JsonObject Camera, bool Interior);

    private static JsonArray DefaultCenter(Scene scene)
    {
        var position = scene.Camera["position"] as JsonArray ?? throw Protocol("The editor camera has no position.");
        // The default exterior arrival camera is Focus + (-1800, -3600, 2600).
        return scene.Interior ? (JsonArray)position.DeepClone() : new JsonArray(
            position[0]!.GetValue<double>() + 1800, position[1]!.GetValue<double>() + 3600, position[2]!.GetValue<double>() - 2600);
    }

    private static JsonObject CameraArgs(JsonObject camera) => new()
    {
        ["position"] = camera["position"]?.DeepClone(), ["yaw_deg"] = camera["yaw_deg"]?.DeepClone(),
        ["pitch_deg"] = camera["pitch_deg"]?.DeepClone(),
    };

    private static bool SameContext(JsonObject first, JsonObject later, bool allowSceneChange, bool allowCellChange = false) =>
        first.Count == later.Count && first.All(field => later.ContainsKey(field.Key) &&
            (field.Key == "scene" && allowSceneChange || field.Key == "cell" && allowCellChange || JsonNode.DeepEquals(field.Value, later[field.Key])));

    private static JsonObject Require(JsonObject reply) => Text(reply["state"]) == "succeeded" && reply["error"] is null
        ? reply : throw new LiveFailure(reply);
    private static JsonObject Data(JsonObject reply) => Object(reply["data"], "result data");
    private static JsonObject Object(JsonNode? node, string name) => node as JsonObject ?? throw Protocol($"Missing {name} in the Live reply.");
    private static bool Boolean(JsonNode? value, string name) => value is JsonValue scalar && scalar.TryGetValue<bool>(out var b)
        ? b : throw Protocol($"Missing boolean '{name}' in the Live reply.");
    private static LiveFailure Protocol(string message) => LiveFailure.Error("protocol_error", message);
    private static JsonObject AddDetails(LiveFailure failure)
    {
        if (failure.Body["error"] is not JsonObject error)
            failure.Body["error"] = error = new JsonObject { ["code"] = "survey_failed", ["message"] = "A survey command did not succeed." };
        if (error["details"] is not JsonObject details) error["details"] = details = new();
        return details;
    }

    private static void ArtifactIO(Action action) => ArtifactIO(() => { action(); return true; });

    private static void Publish(string directory, JsonObject report) => ArtifactIO(() =>
    {
        var temporary = Path.Combine(directory, $".survey-{Guid.NewGuid():N}.tmp");
        try
        {
            using (var file = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                JsonSerializer.Serialize(file, report, ManifestFormat);
            File.Move(temporary, Path.Combine(directory, Manifest));
        }
        finally { DeleteTemp(temporary); }
    });

    private static T ArtifactIO<T>(Func<T> action)
    {
        try { return action(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            throw LiveFailure.Error("artifact_write_failed", $"Could not save survey artifacts: {ex.Message}");
        }
    }

    private static void DeleteTemp(string path)
    {
        try { File.Delete(path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
}
