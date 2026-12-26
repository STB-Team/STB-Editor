using System.Numerics;
using Mutagen.Bethesda.Plugins;
using StbEditor.App.Services;
using StbEditor.Core;
using StbEditor.Render;

namespace StbEditor.App.Panels;

internal sealed partial class RenderWindow
{
    internal sealed record PlacementPlan(EditorApp App, EditorSession Session, Scene Scene, EditDocument Document, int Version,
        ActivePlugin? Active, PlacementBatch.Prepared Batch);

    public Proposal ProposePlacements(EditorApp app, string title, IReadOnlyList<PlacementItem> items)
    {
        var plan = PlanPlacements(app, items);
        var ghosts = new List<(SceneObject Object, RefState Before, RefState After)>(items.Count);
        foreach (var obj in plan.Batch.CreatePreview())
            ghosts.Add((obj, EditDocument.Nonexistent, obj.State));
        var proposal = new Proposal { Id = _nextProposal++, Title = title, Changes = ghosts, Placement = plan };
        ShowProposal(proposal);
        return proposal;
    }

    public IReadOnlyList<SceneObject> PlaceBatch(EditorApp app, string title, IReadOnlyList<PlacementItem> items) =>
        CommitPlacements(PlanPlacements(app, items), $"AI: {title}");

    private PlacementPlan PlanPlacements(EditorApp app, IReadOnlyList<PlacementItem> items)
    {
        RequireNoProposal();
        if (_scene is not { } scene || _loading is not null || app.Session is not { } session || _document is not { } document)
            throw new InvalidOperationException("wait for the target cell to load first");
        if (app.Saver.IsBusy) throw new InvalidOperationException("wait until the save finishes");
        var batch = PlacementBatch.Prepare(session.Workspace, session.Catalog, Builder(session), scene,
            _cell ?? FormKey.Null, _gridRadius, document, items);
        return new PlacementPlan(app, session, scene, document, document.Version, app.ActivePlugin, batch);
    }

    private string? PlacementInvalidReason(PlacementPlan plan) =>
        !ReferenceEquals(_scene, plan.Scene) || _loading is not null || !ReferenceEquals(plan.App.Session, plan.Session)
            ? "the cell was reloaded"
        : plan.Active is not null && !ReferenceEquals(plan.App.ActivePlugin, plan.Active) ? "the active file changed"
        : !ReferenceEquals(_document, plan.Document) || plan.Document.Version != plan.Version
            ? "the document changed"
        : plan.App.Saver.IsBusy ? "a save has started" : null;

    private IReadOnlyList<SceneObject> CommitPlacements(PlacementPlan plan, string title)
    {
        if (PlacementInvalidReason(plan) is { } reason) throw new InvalidOperationException(reason);
        if (plan.App.ActivePlugin is not { } active) throw new InvalidOperationException("the user must choose an active file first");
        return plan.Batch.Commit(active, title);
    }

    // Ghosts have no FormID/context/draft and never take part in picking, selection, collision or structured edits.
    // Only the renderer sees them, including screenshot/capture. Keep them out of Scene.Objects between frames.
    private void RenderWithPlacementPreview(Vector4 background)
    {
        ValidatePendingProposal();
        if (PendingProposal is not { Placement: { }, Changes: var ghosts } || _scene is not { } scene)
        {
            _renderer!.Render(_scene, _camera, _target!, _selection, background);
            return;
        }
        var start = scene.Objects.Count;
        try
        {
            foreach (var ghost in ghosts) scene.Objects.Add(ghost.Object);
            _renderer!.Render(scene, _camera, _target!, _selection, background);
        }
        finally
        {
            scene.Objects.RemoveRange(start, scene.Objects.Count - start);
        }
    }
}
