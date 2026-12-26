using System.Text.Json;
using System.Text.Json.Nodes;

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

        try { app.VerifyTarget(active); }
        catch (InvalidOperationException ex) { return Fail(ex.Message); }

        // PluginWriter reads the live document: keep copying and verification on the UI owner.
        var copy = app.ProtectedSaves.PrepareCopy(session.Workspace, session.Catalog, active, app.Document,
            Bool(args, "allow_master_changes") == true);
        var result = copy.Details;
        return Done(new ToolResult(new JsonObject
        {
            ["saved"] = copy.Path is not null,
            ["source_sha256"] = copy.SourceHash,
            ["preview_sha256"] = copy.PreviewHash,
            ["path"] = copy.Path,
            ["error"] = copy.Error,
            ["added_masters"] = StringsJson(result.AddedMasters),
            ["removed_masters"] = StringsJson(result.RemovedMasters),
            ["lossy_records"] = StringsJson(result.LossyRecords),
            ["warnings"] = StringsJson(result.Warnings),
            ["overridden"] = result.Overridden,
            ["created"] = result.Created,
            ["disabled"] = result.Disabled,
            ["removed"] = result.Removed,
        }, IsError: copy.Error is not null));
    }

    private static JsonArray StringsJson(IEnumerable<string> values) => new(values.Select(s => (JsonNode)s).ToArray());
}
