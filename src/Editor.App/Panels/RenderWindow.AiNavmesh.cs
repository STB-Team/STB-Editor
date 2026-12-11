using StbEditor.App.Services;
using StbEditor.Core;

namespace StbEditor.App.Panels;

internal sealed partial class RenderWindow
{
    /// <summary>Navmesh tools must work on the current committed scene, not on an old cell or a preview.</summary>
    public string? PrepareAiNavmeshes(EditorApp app, bool edit)
    {
        if (AiNavmeshSceneError(app, edit) is { } error) return error;
        if (_terrainDirty) RefreshNavmeshes(app);
        return null;
    }

    private string? AiNavmeshSceneError(EditorApp app, bool edit)
    {
        if (IsLoading) return "the scene is still loading; retry after it has loaded";
        if (PendingProposal is not null) return "the layout is a pending proposal; wait for the user's decision";
        if (_scene is null || _document is null || app.Session is null) return "no scene is loaded";
        if (_navDrag is not null) return "a navmesh drag is in progress; retry when it finishes";
        if (!edit) return null;
        if (app.ActivePlugin is null) return "there is no active file; the user must choose one first";
        if (NavmeshGenerating) return "navmesh generation is already running; see navmesh_generation_status";
        if (_drag != DragKind.None || _gizmoWasUsing || _stroke.Count > 0 || _havok is not null)
            return "a placement or landscape operation is in progress; retry when it finishes";
        return null;
    }

    /// <summary>Use the normal generator and its undo steps; re-authorize its asynchronous UI commit.</summary>
    public bool GenerateAiNavmesh(EditorApp app, NavmeshGenerationSettings settings)
    {
        // Draft changes are normally refreshed when the viewport draws, which may be hidden.
        if (_terrainDirty)
        {
            RefreshTerrain(app);
            SyncReferenceBases(app);
        }
        var session = app.Session;
        var active = app.ActivePlugin;
        var document = _document!;
        var version = document.Version;
        var nextProposal = _nextProposal;
        if (!GenerateNavmesh(app, settings)) return false;
        _navGenCommitGuard = editor =>
        {
            if (AiBridge.PermissionError(editor.Settings, true) is { } denied) return denied;
            if (AiNavmeshSceneError(editor, true) is { } error) return error;
            if (editor.Session != session || editor.ActivePlugin != active || _document != document)
                return "the editing session or active file changed while generation was running";
            // The worker used the old live placements and terrain. Do not apply its result over newer edits,
            // including a proposal that was displayed and rejected while it was collecting geometry.
            if (document.Version != version || _nextProposal != nextProposal)
                return "the document or proposal changed while generation was running; generate again";
            return null;
        };
        return true;
    }
}
