using System.Text.Json;
using Mutagen.Bethesda.Plugins;
using Mutagen.Bethesda.Plugins.Records;
using Mutagen.Bethesda.Skyrim;
using StbEditor.Automation;
using StbEditor.Core;
using StbEditor.Data;
using StbEditor.Render;

namespace StbEditor.Cli;

internal sealed partial class HeadlessCli
{
    private ToolResult TranslateNavmeshZ(ActivePlugin active, string navmesh, JsonElement args)
    {
        if (!FormKey.TryFactory(navmesh, out var key) || key.IsNull)
            throw new ArgumentException("navmesh must be a canonical FormKey");
        if (!args.TryGetProperty("delta_z", out var delta) || delta.ValueKind != JsonValueKind.Number
            || !delta.TryGetSingle(out var deltaZ) || !float.IsFinite(deltaZ))
            throw new ArgumentException("delta_z must be a finite single-precision number");

        // The game merges NAVI from individual files, even when every file uses the same FormKey.
        var ws = _files.Workspace;
        var mod = ws.Active.First(p => p.ModKey == active.ModKey).Mod!;
        INavigationMeshInfoMapGetter? ownNavi = null;
        INavigationMapInfoGetter? ownInfo = null;
        var infoIndex = -1;
        foreach (var map in mod.NavigationMeshInfoMaps)
        {
            if (map.IsDeleted) continue;
            var infos = map.MapInfos;
            for (var i = 0; i < infos.Count; i++)
            {
                var info = infos[i];
                if (info.NavigationMesh.FormKey != key) continue;
                if (ownInfo is not null)
                    throw new InvalidOperationException($"{active.Name} has more than one NAVI entry for {key}");
                ownNavi = map;
                ownInfo = info;
                infoIndex = i;
            }
        }
        if (ownNavi is null || ownInfo is null)
            throw new InvalidOperationException($"{active.Name} has no NAVI entry for {key}");

        // Use the entry's parent to locate the cell, then read the NAVM from the active file's
        // own cell version rather than from the merged scene (which need not be open).
        FormKey? cellKey = null, world = null;
        switch (ownInfo.Parent)
        {
            case INavigationMapInfoCellParentGetter interior:
                cellKey = interior.ParentCell.FormKey;
                break;
            case INavigationMapInfoWorldParentGetter exterior:
                world = exterior.ParentWorldspace.FormKey;
                var grid = exterior.ParentWorldspaceCoord;
                cellKey = _files.Builder.CellAt(world.Value, grid.X, grid.Y);
                break;
        }
        if (cellKey is not { IsNull: false } cell
            || _files.Catalog.Get(cell)?.Winner.Cell is not { IsPersistentCell: false } placement
            || placement.Worldspace != world || placement.IsInterior != (world is null))
            throw new InvalidOperationException($"Could not locate the NAVI parent cell for {key}");
        var lookup = new RecordLookup(ws, _files.Catalog);
        var owner = lookup.CellVersionsByPlugin(cell).FirstOrDefault(v => v.Plugin.ModKey == active.ModKey).Cell;
        var ownMesh = owner is { IsDeleted: false } ? owner.NavigationMeshes.FirstOrDefault(m => m.FormKey == key && !m.IsDeleted) : null;
        if (ownMesh is null)
            throw new InvalidOperationException($"{active.Name} has no live NAVM {key} in the NAVI parent cell {cell}");

        var doc = _files.Document;
        var mesh = (NavigationMesh)doc.WorkingCopy(key, ownMesh);
        var navi = (NavigationMeshInfoMap)doc.WorkingCopy(ownNavi.FormKey, ownNavi);
        IsolatedNavmesh.Translate(mesh, navi.MapInfos[infoIndex], deltaZ);
        if (deltaZ != 0)
        {
            const string title = "Translate isolated navmesh Z";
            // Commit the two record edits together; an undo must never leave the island and mesh
            // at different heights. The edits only change coordinates of existing active records.
            doc.Record(new CompositeCommand(title,
            [
                Step(mesh, RecordPlace.Navmesh, cell, world),
                Step(navi, RecordPlace.TopLevel),
            ]));
            if (_files.Scene is { } scene)
            {
                var edited = (NavigationMesh)doc.Override(key)!.Record;
                if (scene.Navmeshes.FirstOrDefault(v => v.Key == key) is { } view)
                {
                    view.Record = edited;
                    view.Version++;
                    _scene++;
                }
                else if (_files.Cell == cell)
                {
                    scene.Navmeshes.Add(new NavmeshView { Key = key, Cell = cell, World = world, Record = edited });
                    _scene++;
                }
            }

            RecordEditCommand Step(IMajorRecord edited, RecordPlace place, FormKey? ownerCell = null, FormKey? ownerWorld = null)
            {
                var before = doc.Override(edited.FormKey);
                var after = before?.With(edited) ?? new OverrideDraft(edited, place, cell: ownerCell, world: ownerWorld);
                return new RecordEditCommand(title, before?.With((IMajorRecord)before.Record.DeepCopy()), after);
            }
        }
        return ToolResult.Json(Json(new { navmesh = key.ToString(), navi = navi.FormKey.ToString(), cell = cell.ToString(),
            delta_z = deltaZ, changed = deltaZ != 0, undo = doc.History.UndoName }));
    }
}
