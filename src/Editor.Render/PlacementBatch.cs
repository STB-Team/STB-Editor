using System.Numerics;
using System.Text.Json;
using Mutagen.Bethesda.Plugins;
using StbEditor.Core;
using StbEditor.Data;
using StbEditor.Data.Catalog;

namespace StbEditor.Render;

/// <summary>One new reference, with absolute rotation in radians and an optional local object ID.</summary>
public sealed record PlacementItem(FormKey Base, Vector3 Position, Vector3 Rotation, float Scale, uint? ObjectId);

/// <summary>Plans and commits one undoable batch of new references without using the renderer.</summary>
public static class PlacementBatch
{
    private const int MaxItems = 512;

    /// <summary>Parses the placements payload; the host validates command fields such as title.</summary>
    public static IReadOnlyList<PlacementItem> Parse(JsonElement args, Func<string, FormKey?> resolve)
    {
        JsonElement entries = default;
        if (args.ValueKind == JsonValueKind.Object)
            foreach (var field in args.EnumerateObject())
                if (field.NameEquals("placements"))
                    ReadField(ref entries, field, "arguments");
        if (entries.ValueKind != JsonValueKind.Array || entries.GetArrayLength() is < 1 or > MaxItems)
            throw new ArgumentException($"placements must be an array of 1 to {MaxItems} objects");

        var items = new PlacementItem[entries.GetArrayLength()];
        HashSet<uint>? ids = null;
        var i = 0;
        foreach (var entry in entries.EnumerateArray())
        {
            var label = $"placements[{i}]";
            if (entry.ValueKind != JsonValueKind.Object) throw new ArgumentException($"{label} must be an object");
            JsonElement baseName = default, position = default, rotation = default, scale = default, objectId = default;
            foreach (var field in entry.EnumerateObject())
            {
                switch (field.Name)
                {
                    case "base": ReadField(ref baseName, field, label); break;
                    case "position": ReadField(ref position, field, label); break;
                    case "rotation_deg": ReadField(ref rotation, field, label); break;
                    case "scale": ReadField(ref scale, field, label); break;
                    case "object_id": ReadField(ref objectId, field, label); break;
                    default: throw new ArgumentException($"{label}: unknown field '{field.Name}'");
                }
            }
            if (baseName.ValueKind != JsonValueKind.String || baseName.GetString() is not { } name || string.IsNullOrWhiteSpace(name)
                || resolve(name) is not { IsNull: false } key)
                throw new ArgumentException($"{label}: unknown base record");
            uint? requestedId = null;
            if (objectId.ValueKind != JsonValueKind.Undefined)
            {
                if (objectId.ValueKind != JsonValueKind.Number || !objectId.TryGetUInt32(out var id))
                    throw InvalidId(label);
                requestedId = id;
            }
            var item = new PlacementItem(key, Vector(position, $"{label}.position"),
                rotation.ValueKind == JsonValueKind.Undefined ? Vector3.Zero : Vector(rotation, $"{label}.rotation_deg") * (MathF.PI / 180),
                scale.ValueKind == JsonValueKind.Undefined ? 1f : Number(scale, $"{label}.scale"), requestedId);
            ValidateItem(item, label, ref ids);
            items[i++] = item;
        }
        return items;
    }

    private static void ReadField(ref JsonElement value, JsonProperty field, string label)
    {
        if (value.ValueKind != JsonValueKind.Undefined)
            throw new ArgumentException($"{label}: duplicate field '{field.Name}'");
        value = field.Value;
    }

    private static Vector3 Vector(JsonElement value, string label)
    {
        if (value.ValueKind != JsonValueKind.Array || value.GetArrayLength() != 3)
            throw new ArgumentException($"{label} must be [x, y, z]");
        return new Vector3(Number(value[0], $"{label}[0]"), Number(value[1], $"{label}[1]"), Number(value[2], $"{label}[2]"));
    }

    private static float Number(JsonElement value, string label) =>
        value.ValueKind == JsonValueKind.Number && value.TryGetSingle(out var number) && float.IsFinite(number) ? number
            : throw new ArgumentException($"{label} must be a finite number");

    private static ArgumentException InvalidId(string label) => new($"{label}.object_id must be an unsigned 24-bit local object ID");

    private static bool Finite(Vector3 value) => float.IsFinite(value.X) && float.IsFinite(value.Y) && float.IsFinite(value.Z);

    private static void ValidateItem(PlacementItem item, string label, ref HashSet<uint>? ids)
    {
        if (!Finite(item.Position) || !Finite(item.Rotation) || !float.IsFinite(item.Scale) || item.Scale is < 0.01f or > 10f)
            throw new ArgumentException($"{label}: finite position and rotation, and scale between 0.01 and 10, are required");
        if (item.ObjectId is not { } id) return;
        if (id is 0 or > 0xFFFFFF) throw InvalidId(label);
        if (!(ids ??= []).Add(id)) throw new ArgumentException($"{label}.object_id duplicates local object ID {id:X6}");
    }

    public static IReadOnlyList<SceneObject> Place(Workspace workspace, RecordCatalog catalog, SceneBuilder builder, Scene scene,
        FormKey cell, int gridRadius, ActivePlugin active, EditDocument document, string title, IReadOnlyList<PlacementItem> items) =>
        Prepare(workspace, catalog, builder, scene, cell, gridRadius, document, items).Commit(active, title);

    /// <summary>Resolves every owning cell without allocating IDs or changing the scene or document.</summary>
    public static Prepared Prepare(Workspace workspace, RecordCatalog catalog, SceneBuilder builder, Scene scene,
        FormKey cell, int gridRadius, EditDocument document, IReadOnlyList<PlacementItem> items)
    {
        if (items.Count is < 1 or > MaxItems) throw new ArgumentException($"placements must contain between 1 and {MaxItems} objects");
        var sites = new Site[items.Count];
        var persistentCell = scene.Worldspace is { } world ? builder.PersistentCellOf(world) : null;
        Dictionary<(int X, int Y), FormKey?>? exteriorCells = null;
        HashSet<uint>? ids = null;
        for (var i = 0; i < items.Count; i++)
        {
            var item = items[i];
            if (catalog.Get(item.Base)?.Signature is not { } signature || !RecordTypes.IsPlaceable(signature))
                throw new ArgumentException($"placements[{i}]: {item.Base} is not a placeable base record");
            ValidateItem(item, $"placements[{i}]", ref ids);

            var actor = signature is "NPC_" or "LVLN";
            if (scene.IsInterior)
            {
                if (cell.IsNull) throw new InvalidOperationException("there is no owning interior cell");
                sites[i] = new Site(item, signature, cell, actor, default);
                continue;
            }

            var x = MathF.Floor(item.Position.X / TerrainCell.CellSize);
            var y = MathF.Floor(item.Position.Y / TerrainCell.CellSize);
            if (Math.Abs(x - scene.CenterCell.X) > gridRadius || Math.Abs(y - scene.CenterCell.Y) > gridRadius)
                throw new ArgumentException($"placements[{i}]: position is outside the loaded exterior grid");
            var grid = (X: (int)x, Y: (int)y);
            if (actor && persistentCell is { } persistent)
                sites[i] = new Site(item, signature, persistent, true, grid);
            else
            {
                exteriorCells ??= new();
                if (!exteriorCells.TryGetValue(grid, out var owner))
                    exteriorCells[grid] = owner = builder.CellAt(scene.Worldspace!.Value, grid.X, grid.Y);
                sites[i] = new Site(item, signature, owner, false, grid);
            }
        }
        return new Prepared(workspace, builder, scene, document, sites);
    }

    // A null owning cell means a new exterior CELL must be created alongside its references.
    internal readonly record struct Site(PlacementItem Item, string Signature, FormKey? Cell, bool Persistent, (int X, int Y) Grid);

    public sealed class Prepared
    {
        private readonly Workspace _workspace;
        private readonly SceneBuilder _builder;
        private readonly Scene _scene;
        private readonly EditDocument _document;
        private readonly Site[] _sites;
        private readonly int _version;

        internal Prepared(Workspace workspace, SceneBuilder builder, Scene scene, EditDocument document, Site[] sites)
        {
            _workspace = workspace;
            _builder = builder;
            _scene = scene;
            _document = document;
            _sites = sites;
            _version = document.Version;
        }

        /// <summary>Creates render-only objects with no FormID; the scene and document are unchanged.</summary>
        public IEnumerable<SceneObject> CreatePreview()
        {
            foreach (var site in _sites)
                yield return CreateObject(site, FormKey.Null, site.Cell ?? FormKey.Null);
        }

        /// <summary>Creates the references and any missing exterior cells as one document edit.</summary>
        public IReadOnlyList<SceneObject> Commit(ActivePlugin active, string title)
        {
            if (_document.Version != _version) throw new InvalidOperationException("the document changed");
            var objects = new SceneObject[_sites.Length];
            var contexts = new (FormKey Key, RefContext Context, RefState State)[_sites.Length];

            var created = active.AllocateBatch(allocate =>
            {
                Dictionary<(int X, int Y), CellDraft>? cells = null;
                for (var i = 0; i < _sites.Length; i++)
                {
                    var site = _sites[i];
                    var cell = site.Cell;
                    if (cell is null)
                    {
                        cells ??= new();
                        if (!cells.TryGetValue(site.Grid, out var draft))
                            cells.Add(site.Grid, draft = NewRecords.ExteriorCell(allocate(null), _workspace.Game.Release,
                                _scene.Worldspace!.Value, site.Grid.X, site.Grid.Y));
                        cell = draft.Key;
                    }
                    var key = allocate(site.Item.ObjectId);
                    var obj = CreateObject(site, key, cell.Value);
                    obj.LoadedState = EditDocument.Nonexistent;
                    obj.IsModified = true;
                    objects[i] = obj;
                    contexts[i] = (key, new RefContext(cell.Value, _scene.Worldspace, site.Persistent, _scene.IsInterior, null,
                        site.Item.Base, site.Signature), obj.State);
                }

                // Nothing reaches the document until all IDs, owning cells and objects are ready.
                _scene.Objects.EnsureCapacity(_scene.Objects.Count + objects.Length);
                _document.CreateReferences(title, contexts, cells is null ? [] : [.. cells.Values]);
                return objects;
            });
            _scene.Objects.AddRange(created);
            return created;
        }

        private SceneObject CreateObject(Site site, FormKey key, FormKey cell)
        {
            var item = site.Item;
            return _builder.CreatePlaced(key, item.Base, item.Position, item.Rotation, item.Scale, cell, site.Persistent);
        }
    }
}
