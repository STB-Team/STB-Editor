using System.Numerics;
using Mutagen.Bethesda.Plugins;
using StbEditor.App.Services;
using StbEditor.Core;
using StbEditor.Data.Catalog;
using StbEditor.Render;

namespace StbEditor.App.Panels;

internal sealed partial class RenderWindow
{
    public sealed record PlacementItem(FormKey Base, Vector3 Position, Vector3 Rotation, float Scale, uint? ObjectId);

    // A null owning cell means a new exterior CELL must be created, alongside its references.
    internal sealed record PlacementSite(PlacementItem Item, string Signature, FormKey? Cell, bool Persistent, int X, int Y);
    internal sealed record PlacementPlan(EditorApp App, EditorSession Session, Scene Scene, EditDocument Document, int Version,
        ActivePlugin? Active, IReadOnlyList<PlacementSite> Sites);

    public Proposal ProposePlacements(EditorApp app, string title, IReadOnlyList<PlacementItem> items)
    {
        var plan = PlanPlacements(app, items);
        var builder = Builder(plan.Session);
        var ghosts = new List<(SceneObject Object, RefState Before, RefState After)>(items.Count);
        foreach (var site in plan.Sites)
        {
            var item = site.Item;
            var obj = builder.CreatePlaced(FormKey.Null, item.Base, item.Position, item.Rotation, item.Scale,
                site.Cell ?? FormKey.Null, site.Persistent);
            ghosts.Add((obj, EditDocument.Nonexistent, obj.State));
        }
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
        if (items.Count is < 1 or > 512) throw new ArgumentException("placements must contain between 1 and 512 objects");

        var builder = Builder(session);
        var sites = new List<PlacementSite>(items.Count);
        var persistentCell = scene.Worldspace is { } world ? builder.PersistentCellOf(world) : null;
        var exteriorCells = new Dictionary<(int, int), FormKey?>();
        for (var i = 0; i < items.Count; i++)
        {
            var item = items[i];
            if (session.Catalog.Get(item.Base)?.Signature is not { } signature || !RecordTypes.IsPlaceable(signature))
                throw new ArgumentException($"placements[{i}]: {item.Base} is not a placeable base record");
            if (!Finite(item.Position) || !Finite(item.Rotation) || !float.IsFinite(item.Scale) || item.Scale is < 0.01f or > 10f)
                throw new ArgumentException($"placements[{i}]: finite position and rotation, and scale between 0.01 and 10, are required");

            var actor = signature is "NPC_" or "LVLN";
            if (scene.IsInterior)
            {
                if (_cell is not { IsNull: false } cell) throw new InvalidOperationException("there is no owning interior cell");
                sites.Add(new PlacementSite(item, signature, cell, actor, 0, 0));
            }
            else
            {
                var x = MathF.Floor(item.Position.X / TerrainCell.CellSize);
                var y = MathF.Floor(item.Position.Y / TerrainCell.CellSize);
                // Only propose positions in the loaded grid, where the user can inspect them.
                if (Math.Abs(x - scene.CenterCell.X) > _gridRadius || Math.Abs(y - scene.CenterCell.Y) > _gridRadius)
                    throw new ArgumentException($"placements[{i}]: position is outside the loaded exterior grid");
                var grid = ((int)x, (int)y);
                if (actor && persistentCell is { } persistent)
                    sites.Add(new PlacementSite(item, signature, persistent, true, grid.Item1, grid.Item2));
                else
                {
                    if (!exteriorCells.TryGetValue(grid, out var cell))
                        exteriorCells[grid] = cell = builder.CellAt(scene.Worldspace!.Value, grid.Item1, grid.Item2);
                    sites.Add(new PlacementSite(item, signature, cell, false, grid.Item1, grid.Item2));
                }
            }
        }
        return new PlacementPlan(app, session, scene, document, document.Version, app.ActivePlugin, sites);
    }

    private static bool Finite(Vector3 value) => float.IsFinite(value.X) && float.IsFinite(value.Y) && float.IsFinite(value.Z);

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
        var builder = Builder(plan.Session);
        var scene = plan.Scene;
        var objects = new List<SceneObject>(plan.Sites.Count);
        var contexts = new List<(FormKey Key, RefContext Context, RefState State)>(plan.Sites.Count);
        var cells = new Dictionary<(int, int), CellDraft>();
        scene.Objects.EnsureCapacity(scene.Objects.Count + plan.Sites.Count);

        var created = active.AllocateBatch(allocate =>
        {
            foreach (var site in plan.Sites)
            {
                var cell = site.Cell;
                if (cell is null)
                {
                    var grid = (site.X, site.Y);
                    if (!cells.TryGetValue(grid, out var draft))
                        cells.Add(grid, draft = NewRecords.ExteriorCell(allocate(null), plan.Session.Game.Release, scene.Worldspace!.Value, site.X, site.Y));
                    cell = draft.Key;
                }
                var item = site.Item;
                var key = allocate(item.ObjectId);
                var obj = builder.CreatePlaced(key, item.Base, item.Position, item.Rotation, item.Scale, cell.Value, site.Persistent);
                obj.LoadedState = EditDocument.Nonexistent;
                obj.IsModified = true;
                objects.Add(obj);
                contexts.Add((key, new RefContext(cell.Value, scene.Worldspace, site.Persistent, scene.IsInterior, null, item.Base, site.Signature), obj.State));
            }
            // Nothing reaches the document until every FormID, owning cell and scene object has been prepared.
            plan.Document.CreateReferences(title, contexts, [.. cells.Values]);
            return objects;
        });

        scene.Objects.AddRange(created);
        return created;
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
