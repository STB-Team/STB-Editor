using System.Text.Json;
using System.Text.Json.Nodes;
using StbEditor.Core;
using ToolResult = StbEditor.App.Services.AiBridge.ToolResult;

namespace StbEditor.App.Services;

internal static partial class AiTools
{
    private static readonly Tool[] TestCopyTools =
    [
        new("save_test_copy", "Writes a verified copy of the active plugin plus unsaved edits to a new, unique directory under local STBEditor/previews. Never saves the active plugin, resets the document, changes MO2, or overwrites a previous copy. Requires edit permission; pass allow_master_changes=true only after reviewing the needed master list.",
            Schema(("allow_master_changes", "boolean", "Allow adding/removing masters in the isolated copy only (default false)", false)), true, SaveTestCopy),
    ];

    private static Task<ToolResult> SaveTestCopy(EditorApp app, JsonElement args)
    {
        if (app.Session is not { } session || app.ActivePlugin is not { } active) return Fail("no active plugin");
        if (app.Loader is not null || app.Saver.IsBusy || app.Saver.AwaitingConfirmation is not null ||
            app.RenderWindow.IsLoading || app.RenderWindow.PendingProposal is not null || app.RenderWindow.NavmeshGenerating)
            return Fail("the editor has a pending load, save, proposal or navmesh generation");

        // No caller-supplied path. Preserve the ModKey (including filename) so that own FormIDs
        // and links can be compared and the copy can replace the original in a test profile.
        var directory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "STBEditor", "previews", Guid.NewGuid().ToString("N"));
        var path = Path.Combine(directory, active.Name);
        var keep = false;
        app.VerifiedPreview = null;
        Directory.CreateDirectory(directory);
        try
        {
            if (!active.IsNew) File.Copy(active.Path, path);
            var copy = active.RetargetedTo(path);
            var sourceHash = active.IsNew ? null : FileHash(path);
            // Run on the UI thread: PluginWriter reads the live document. No background thread
            // can consume a document that changes during serialization or activate a stale copy.
            var result = new PluginWriter(session.Workspace, session.Catalog).Prepare(copy, app.Document);
            var mastersChanged = result.AddedMasters.Count > 0 || result.RemovedMasters.Count > 0;
            var accepted = result.Success && result.LossyRecords.Count == 0 &&
                !result.Warnings.Any(w => w.Contains("skipped", StringComparison.OrdinalIgnoreCase) || w.Contains("not removed", StringComparison.OrdinalIgnoreCase)) &&
                (!mastersChanged || Bool(args, "allow_master_changes") == true);
            if (accepted)
            {
                File.Move(result.TempPath!, path, overwrite: !active.IsNew);
                if (sourceHash is not null && !mastersChanged && result.Warnings.All(w => w.EndsWith(" untouched record(s) kept byte for byte", StringComparison.Ordinal)) && app.Document.PendingCount > 0)
                    app.VerifiedPreview = new VerifiedCopy(active, app.Document, app.Document.Version, sourceHash, path, FileHash(path));
                keep = true;
            }
            var json = new JsonObject
            {
                ["saved"] = accepted,
                ["source_sha256"] = sourceHash,
                ["preview_sha256"] = app.VerifiedPreview?.Hash,
                ["path"] = accepted ? path : null,
                ["error"] = accepted ? null : result.Error ?? (mastersChanged && Bool(args, "allow_master_changes") != true
                    ? "masters would change; review them and explicitly opt in" : "the verified copy would lose or skip records"),
                ["added_masters"] = StringsJson(result.AddedMasters),
                ["removed_masters"] = StringsJson(result.RemovedMasters),
                ["lossy_records"] = StringsJson(result.LossyRecords),
                ["warnings"] = StringsJson(result.Warnings),
                ["overridden"] = result.Overridden,
                ["created"] = result.Created,
                ["disabled"] = result.Disabled,
                ["removed"] = result.Removed,
            };
            var response = ToolResult.Json(json);
            return Done(accepted ? response : response with { IsError = true });
        }
        finally
        {
            if (!keep) Directory.Delete(directory, recursive: true);
        }
    }

    private static JsonArray StringsJson(IEnumerable<string> values) => new(values.Select(s => (JsonNode)s).ToArray());
}
