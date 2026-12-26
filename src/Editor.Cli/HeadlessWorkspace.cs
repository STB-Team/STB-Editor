using System.Globalization;
using System.Numerics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Mutagen.Bethesda.Plugins;
using Mutagen.Bethesda.Plugins.Records;
using StbEditor.Automation;
using StbEditor.Core;
using StbEditor.Data;
using StbEditor.Data.Catalog;
using StbEditor.Render;

namespace StbEditor.Cli;

internal sealed class StaleInputsException(string detail, Exception? inner = null)
    : InvalidOperationException($"Headless inputs are stale: {detail}. Reopen to read a fresh snapshot.", inner)
{
}

internal sealed partial class HeadlessWorkspace : IDisposable
{
    private readonly string _game;
    private readonly string? _mo2;
    private readonly string? _profile;
    private readonly string _stateDir;
    private Workspace? _workspace;
    private RecordCatalog? _catalog;
    private SceneBuilder? _builder;
    private EditDocument? _document;
    private HeadlessInputs? _inputs;
    private StaleInputsException? _stale;
    private Dictionary<string, FormKey>? _editorIds;

    public Workspace Workspace => _workspace ?? throw new InvalidOperationException("the headless workspace is closed; reopen it");
    public RecordCatalog Catalog => _catalog ?? throw new InvalidOperationException("the headless workspace is closed; reopen it");
    public SceneBuilder Builder => _builder ?? throw new InvalidOperationException("the headless workspace is closed; reopen it");
    public EditDocument Document => _document ?? throw new InvalidOperationException("the headless workspace is closed; reopen it");
    public Scene? Scene { get; private set; }
    public FormKey? Cell { get; private set; }
    public long Generation { get; private set; }

    public HeadlessWorkspace(string game, string? mo2, string? profile, string stateDir)
    {
        _game = Path.GetFullPath(game);
        _mo2 = string.IsNullOrEmpty(mo2) ? mo2 : Path.GetFullPath(mo2);
        _profile = profile;
        _stateDir = Path.GetFullPath(stateDir);
        Reopen();
    }

    private HeadlessInputs CaptureInputs() => HeadlessInputs.Capture(_game, _mo2, _profile);

    public void Reopen()
    {
        Release();
        var inputs = CaptureInputs();
        var workspace = StbEditor.Data.Workspace.Open(inputs.Game);
        try
        {
            // Names in the catalog can depend on the language and external strings, not just plugin timestamps.
            var catalog = RecordCatalog.Build(workspace, Path.Combine(_stateDir, "headless-catalog", inputs.CacheKey()));
            inputs.Verify(CaptureInputs(), workspace);
            var document = new EditDocument();
            var builder = new SceneBuilder(workspace, catalog) { Document = document };
            _workspace = workspace;
            _catalog = catalog;
            _document = document;
            _builder = builder;
            _inputs = inputs;
            Generation++;
        }
        catch
        {
            workspace.Dispose();
            throw;
        }
    }

    public void VerifyInputs()
    {
        if (_stale is not null) throw _stale;
        _ = Workspace;
        try
        {
            _inputs!.Verify(CaptureInputs());
        }
        catch (StaleInputsException ex)
        {
            _stale = ex;
            throw;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw _stale = new StaleInputsException($"cannot verify the profile or its files ({ex.Message})", ex);
        }
    }

    public void Release()
    {
        var workspace = _workspace;
        _workspace = null;
        _catalog = null;
        _builder = null;
        _document = null;
        _inputs = null;
        _stale = null;
        _editorIds = null;
        Scene = null;
        Cell = null;
        workspace?.Dispose();
    }

    public void Dispose() => Release();

    public FormKey? Resolve(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        text = text.Trim();
        if (FormKey.TryFactory(text, out var direct)) return direct;
        var colon = text.IndexOf(':');
        if (colon >= 0 && !PluginFileName.IsPlugin(text[..colon].Trim()) && !PluginFileName.IsPlugin(text[(colon + 1)..].Trim()))
            return null;
        if (Workspace.ParseFormReference(text) is { } key) return key;
        if (_editorIds is null)
        {
            _editorIds = new(StringComparer.OrdinalIgnoreCase);
            foreach (var record in Catalog.ByKey.Values)
                if (record.EditorId is { Length: > 0 } id) _editorIds.TryAdd(id, record.FormKey);
        }
        return _editorIds.TryGetValue(text, out key) ? key : null;
    }

    public void RefreshScene()
    {
        if (Cell is { } cell && Catalog.Get(cell)?.Winner.Cell is { } placement)
            Scene = BuildScene(cell, placement);
    }

    private Scene BuildScene(FormKey cell, CellPlacement placement)
    {
        var scene = placement.IsInterior
            ? Builder.BuildInterior(cell)
            : Builder.BuildExterior(placement.Worldspace!.Value, placement.GridX, placement.GridY, 0);
        scene.ApplyDocument(Document);
        foreach (var (key, context, state) in Document.NewReferences)
        {
            var inside = scene.IsInterior
                ? context.Interior && context.Cell == cell
                : !context.Interior && context.Worldspace == scene.Worldspace
                  && MathF.Floor(state.Position.X / TerrainCell.CellSize) == scene.CenterCell.X
                  && MathF.Floor(state.Position.Y / TerrainCell.CellSize) == scene.CenterCell.Y;
            if (!inside) continue;
            var obj = Builder.CreatePlaced(key, context.Base, state.Position, state.Rotation, state.Scale, context.Cell, context.Persistent);
            obj.LoadedState = EditDocument.Nonexistent;
            obj.IsModified = true;
            scene.Objects.Add(obj);
        }
        return scene;
    }

    public ToolResult Read(string method, JsonElement args)
    {
        VerifyInputs();
        if (args.ValueKind != JsonValueKind.Object) return Fail("arguments must be an object");
        foreach (var arg in args.EnumerateObject())
        {
            var kind = (method, arg.Name) switch
            {
                ("find_records", "text" or "type") or ("get_record", "id") or ("list_objects", "filter")
                    or ("load_cell", "cell" or "worldspace") or ("check_navmeshes", "cell" or "navmesh")
                    or ("list_navmeshes", "cell") or ("get_navmesh", "navmesh") => JsonValueKind.String,
                ("find_records", "limit") or ("get_record", "max_chars") or ("list_objects", "offset" or "limit" or "radius")
                    or ("load_cell", "grid_x" or "grid_y") or ("check_navmeshes" or "list_navmeshes", "offset" or "limit")
                    or ("get_navmesh", "vertex_offset" or "vertex_limit" or "triangle_offset" or "triangle_limit") => JsonValueKind.Number,
                ("list_objects", "around" or "fields") => JsonValueKind.Array,
                ("check_navmeshes", "errors_only") when arg.Value.ValueKind is JsonValueKind.True or JsonValueKind.False => arg.Value.ValueKind,
                ("check_navmeshes", "errors_only") => JsonValueKind.True,
                _ => JsonValueKind.Undefined,
            };
            if (kind == JsonValueKind.Undefined) return Fail($"unknown argument: {arg.Name}");
            if (arg.Value.ValueKind != kind) return Fail($"invalid argument: {arg.Name}");
        }
        try
        {
            return method switch
            {
                "find_records" => FindRecords(args),
                "get_record" => GetRecord(args),
                "list_objects" => ListObjects(args),
                "load_cell" => LoadCell(args),
                "check_navmeshes" => CheckNavmeshes(args),
                "list_navmeshes" => ListNavmeshes(args),
                "get_navmesh" => GetNavmesh(args),
                _ => Fail($"'{method}' is not supported in a headless workspace", "unsupported_method"),
            };
        }
        finally
        {
            VerifyInputs();
        }
    }

    private ToolResult LoadCell(JsonElement args)
    {
        FormKey? cell = Resolve(Str(args, "cell"));
        if (cell is null && Resolve(Str(args, "worldspace")) is { } world
            && Int(args, "grid_x") is { } x && Int(args, "grid_y") is { } y)
            cell = Builder.CellAt(world, x, y);
        if (cell is not { IsNull: false } key || Catalog.Get(key) is not { Signature: "CELL", IsDeleted: false } record
            || record.Winner.Cell is not { IsPersistentCell: false } placement || (!placement.IsInterior && placement.Worldspace is null))
            return Fail("no such loadable cell");

        Scene = BuildScene(key, placement);
        Cell = key;
        return ToolResult.Json(new JsonObject
        {
            ["cell"] = key.ToString(), ["editor_id"] = record.EditorId, ["is_interior"] = placement.IsInterior,
            ["worldspace"] = placement.Worldspace?.ToString(),
            ["grid_x"] = placement.IsInterior ? null : placement.GridX, ["grid_y"] = placement.IsInterior ? null : placement.GridY,
        });
    }

    private ToolResult FindRecords(JsonElement args)
    {
        if (Str(args, "text") is not { } text) return Fail("text is required");
        if (!BoundedInt(args, "limit", 50, 1, 500, out var limit)) return Fail("limit must be an integer in 1..500");
        var type = Str(args, "type");
        var list = new JsonArray();
        foreach (var r in Catalog.ByKey.Values)
        {
            if ((type is not null && !r.Signature.Equals(type, StringComparison.OrdinalIgnoreCase))
                || (r.EditorId?.Contains(text, StringComparison.OrdinalIgnoreCase) != true
                    && r.Name?.Contains(text, StringComparison.OrdinalIgnoreCase) != true)) continue;
            list.Add(new JsonObject { ["id"] = Id(r.FormKey), ["editor_id"] = r.EditorId, ["name"] = r.Name, ["type"] = r.Signature, ["plugin"] = r.WinningPlugin.Name });
            if (list.Count == limit) break;
        }
        return ToolResult.Json(list);
    }

    private ToolResult GetRecord(JsonElement args)
    {
        if (Resolve(Str(args, "id")) is not { } key || Catalog.Get(key) is not { } record)
            return Fail("no such record (references: use list_objects)");
        if (!BoundedInt(args, "max_chars", 16000, 1, 250000, out var max)) return Fail("max_chars must be an integer in 1..250000");
        var edited = Document.Override(key)?.Record;
        IMajorRecordGetter? current = edited;
        var versions = new List<string>(record.Plugins.Count);
        if (record.Signature == "CELL")
        {
            // Share the per-plugin cell index with SceneBuilder instead of walking Mutagen's CELL groups again.
            var cells = new RecordLookup(Workspace, Catalog).CellVersionsByPlugin(key);
            for (var i = cells.Count - 1; i >= 0; i--)
            {
                current ??= cells[i].Cell;
                versions.Add(cells[i].Plugin.Name);
            }
        }
        else if (RecordLookup.GetterType(record.Signature) is { } type)
        {
            // Never resolve an untyped record: that would index placed references in every plugin.
            foreach (var version in Workspace.LinkCache.ResolveAllSimpleContexts(key, type))
            {
                current ??= version.Record;
                versions.Add(version.ModKey.FileName.String);
            }
        }
        if (current is null) return Fail("no version of the record could be read");
        var text = new StringBuilder();
        text.AppendLine($"{Label(key)} [{record.Signature}] {Id(key)}; versions: {string.Join(" > ", versions)}"
            + (edited is null ? "" : "; edited, not saved"));
        Dump(current, text, 0, max);
        if (text.Length > max) text.Length = char.IsHighSurrogate(text[max - 1]) ? max - 1 : max;
        return ToolResult.Text(text.ToString());
    }

    private ToolResult ListObjects(JsonElement args)
    {
        if (Scene is not { } scene) return Fail("load a cell first");
        if (!BoundedInt(args, "offset", 0, 0, int.MaxValue, out var offset) || !BoundedInt(args, "limit", 100, 1, 500, out var limit))
            return Fail("offset must be nonnegative and limit 1..500 (integers)");
        var centre = scene.IsInterior ? Vector3.Zero : new Vector3(scene.CenterCell.X * TerrainCell.CellSize, scene.CenterCell.Y * TerrainCell.CellSize, 0);
        if (args.TryGetProperty("around", out var around) && !TryVector(around, out centre)) return Fail("around must contain three finite numbers");
        var radius = float.PositiveInfinity;
        if (args.TryGetProperty("radius", out var r) && (r.ValueKind != JsonValueKind.Number || !r.TryGetSingle(out radius) || !float.IsFinite(radius) || radius < 0))
            return Fail("radius must be a nonnegative finite number");
        string[]? fields = null;
        if (args.TryGetProperty("fields", out var projection))
        {
            var count = projection.GetArrayLength();
            if (count < 1 || count > SceneObjectDescription.Fields.Count)
                return Fail("fields must be a nonempty array of object fields");
            fields = new string[count];
            var i = 0;
            foreach (var name in projection.EnumerateArray())
            {
                if (name.ValueKind != JsonValueKind.String || name.GetString() is not { } field
                    || !SceneObjectDescription.Fields.Contains(field) || Array.IndexOf(fields, field, 0, i) >= 0)
                    return Fail("unknown or duplicate object field");
                fields[i++] = field;
            }
        }
        var filter = Str(args, "filter");
        var found = new List<(SceneObject Object, float Distance)>();
        foreach (var o in scene.Objects)
        {
            if (o.IsDeleted || o.CollectionPart > 0 || (filter is not null && o.BaseEditorId?.Contains(filter, StringComparison.OrdinalIgnoreCase) != true
                && !o.BaseSignature.Equals(filter, StringComparison.OrdinalIgnoreCase))) continue;
            var distance = Vector3.Distance(o.Position, centre);
            if (distance <= radius) found.Add((o, distance));
        }
        var list = new JsonArray();
        foreach (var (obj, distance) in found.OrderBy(hit => hit.Distance).Skip(offset).Take(limit))
            list.Add(SceneObjectDescription.Describe(Workspace, obj, distance, fields));
        var more = list.Count < found.Count - offset;
        return ToolResult.Json(new JsonObject
        {
            ["count"] = found.Count, ["shown"] = list.Count, ["objects"] = list,
            ["offset"] = offset, ["next_offset"] = more ? offset + list.Count : null, ["incomplete"] = more,
        });
    }

    private static bool TryVector(JsonElement value, out Vector3 vector)
    {
        vector = default;
        return value.ValueKind == JsonValueKind.Array && value.GetArrayLength() == 3
            && Finite(value[0], out vector.X) && Finite(value[1], out vector.Y) && Finite(value[2], out vector.Z);

        static bool Finite(JsonElement item, out float number)
        {
            number = 0;
            return item.ValueKind == JsonValueKind.Number && item.TryGetSingle(out number) && float.IsFinite(number);
        }
    }

    private string Id(FormKey key) => Workspace.ToFormId(key)?.ToString("X8", CultureInfo.InvariantCulture) ?? key.ToString();
    private string Label(FormKey key) => Catalog.Get(key)?.EditorId ?? Id(key);
    private static ToolResult Fail(string text, string code = "invalid_arguments") => ToolResult.Text(text, true, code);
    private static string? Str(JsonElement args, string name) => args.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
    private static int? Int(JsonElement args, string name) => args.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var n) ? n : null;

    private static bool BoundedInt(JsonElement args, string name, int fallback, int min, int max, out int result)
    {
        result = fallback;
        return !args.TryGetProperty(name, out var value)
            || (value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out result) && result >= min && result <= max);
    }
}
