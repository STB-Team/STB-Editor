using System.Security.Cryptography;
using System.Text.Json;
using Mutagen.Bethesda;
using Mutagen.Bethesda.Plugins;
using Mutagen.Bethesda.Plugins.Binary.Parameters;
using Mutagen.Bethesda.Plugins.Records;
using Mutagen.Bethesda.Skyrim;
using Mutagen.Bethesda.Strings;
using StbEditor.Automation;
using StbEditor.Core;
using StbEditor.Data;
using StbEditor.Data.Catalog;
using StbEditor.Data.Raw;

using (var f = new Fixture())
{
    f.Edit();
    var copy = f.Prepare();
    string wrong = new('0', 64);
    foreach (var (source, preview) in new[]
    {
        ((string?)null, copy.PreviewHash), (f.Selection.SourceHash, (string?)null),
        (wrong, copy.PreviewHash), (f.Selection.SourceHash, wrong),
    })
        f.RequireRejection(f.Commit(source, preview));
    f.RequireRejection(f.Commit(f.Selection.SourceHash, copy.PreviewHash, f.PluginPath));
    f.Document.Undo();
    Require(f.Document.PendingCount == 0, "Undo did not remove the pending edit");
    f.Document.Redo();
    f.RequireRejection(f.Commit(f.Selection.SourceHash, copy.PreviewHash));
    copy = f.Prepare();
    File.AppendAllText(copy.Path!, "tampered preview");
    f.RequireRejection(f.Commit(f.Selection.SourceHash, copy.PreviewHash));
}

using (var f = new Fixture())
{
    f.Edit();
    var copy = f.Prepare();
    f.SetTargetEnabled(false);
    f.RequireRejection(f.Commit(f.Selection.SourceHash, copy.PreviewHash));
    f.SetTargetEnabled(true);
    var overwrite = Path.Combine(f.Game.Mo2!.OverwriteFolder, Fixture.Target);
    Directory.CreateDirectory(f.Game.Mo2.OverwriteFolder);
    File.Copy(f.PluginPath, overwrite);
    f.RequireRejection(f.Commit(f.Selection.SourceHash, copy.PreviewHash));
    Require(Hash(overwrite) == f.Selection.SourceHash, "same-hash winner in a different folder was modified");
    File.Delete(overwrite);
    File.Copy(Path.Combine(f.Game.DataFolder, Fixture.Base), Path.Combine(f.Game.Mo2.OverwriteFolder, Fixture.Base));
    f.RequireRejection(f.Commit(f.Selection.SourceHash, copy.PreviewHash));
}

using (var f = new Fixture())
{
    f.Edit();
    f.Document.EditMasters("Add master", new MasterEdit([ModKey.FromFileName(Fixture.Extra)], Clean: false));
    var denied = f.Copy(false);
    Require(denied.Path is null && denied.Details.AddedMasters.Contains(Fixture.Extra), "master addition did not require consent");
    var allowed = f.Copy(true);
    Require(allowed.Path is not null && PluginHeader.Read(allowed.Path).Masters.Contains(Fixture.Extra) && allowed.PreviewHash is null,
        "consent must allow an isolated master-changing copy but not installation");
    f.RequireRejection(f.Commit(f.Selection.SourceHash, Hash(allowed.Path!)));
}

using (var f = new Fixture(nonCanonical: true))
{
    f.Edit();
    f.Document.EditMasters("Add master", new MasterEdit([ModKey.FromFileName(Fixture.Extra)], Clean: false));
    var copy = f.Copy(masters: true);
    Require(copy.Path is null && copy.Details.LossyRecords.Any(r => r.Contains("000801", StringComparison.OrdinalIgnoreCase)),
        "permission to add masters must not allow a rewrite that changes an untouched record");
    f.RequireRejection(f.Commit(f.Selection.SourceHash, copy.PreviewHash));
}

using (var f = new Fixture())
{
    f.Edit(RecordPlace.Header);
    var copy = f.Copy();
    Require(copy.Path is null && copy.Details.Success && copy.Details.Warnings.Any(w => w.Contains("skipped", StringComparison.Ordinal)),
        "a successful writer run that skipped an edit must not yield an accepted copy");
    f.RequireRejection(f.Commit(f.Selection.SourceHash, copy.PreviewHash));
}

using (var f = new Fixture())
{
    f.Edit();
    var copy = f.Prepare();
    var install = f.Commit(f.Selection.SourceHash, copy.PreviewHash, release: () => File.AppendAllText(f.PluginPath, "external edit"));
    Require(!install.Installed && install.WorkspaceReleased && install.Backup is not null && Hash(install.Backup) == f.Selection.SourceHash &&
        Hash(f.PluginPath) != copy.PreviewHash && File.ReadAllBytes(f.PluginPath).AsSpan().EndsWith("external edit"u8),
        "the last source check did not preserve the independently changed file and backup");
}

using (var f = new Fixture())
{
    f.Edit();
    var copy = f.Prepare();
    var queue = new JobQueue();
    var key = queue.Issue();
    var reload = new TaskCompletionSource<Workspace>(TaskCreationOptions.RunContinuationsAsynchronously);
    var deadline = DateTimeOffset.UtcNow.AddSeconds(15);
    ProtectedInstallResult? installed = null;
    var waiting = queue.Submit(key, "save", job =>
    {
        if (!job.TryCommit()) throw new InvalidOperationException("failed to enter commit");
        installed = f.Commit(f.Selection.SourceHash, copy.PreviewHash);
        _ = Finish(job, installed, reload.Task);
    }, deadline);
    queue.PumpOne();
    Require(installed is { Installed: true, Backup: { } backup } && Hash(backup) == f.Selection.SourceHash && Hash(f.PluginPath) == copy.PreviewHash,
        "replacement or backup did not match the two reviewed hashes");
    Require(waiting.State == "committing" && !waiting.Cancel(), "the installed job was cancellable before reload finished");
    try
    {
        await waiting.Completion.WaitAsync(new CancellationToken(canceled: true));
        throw new InvalidOperationException("expected a lost response while reload was pending");
    }
    catch (OperationCanceledException) { }

    f.SetTargetEnabled(false);
    using (var broken = Workspace.Open(f.Game))
    {
        reload.SetResult(broken);
        var response = await queue.Find(key)!.Completion.WaitAsync(TimeSpan.FromSeconds(5));
        var receipt = response.Data!.Deserialize<ProtectedInstallResult>();
        Require(response.IsError && waiting.State == "failed" && receipt is { Installed: true } && receipt.Backup == installed!.Backup &&
            receipt.Sha256 == copy.PreviewHash, "a lost response followed by reload failure lost the installation receipt");
    }
    queue.Submit(key, "save", _ => throw new InvalidOperationException("retried installation"), deadline);
    Require(!queue.PumpOne(), "a retransmission queued a second installation");
    Require(!f.Commit(f.Selection.SourceHash, copy.PreviewHash).Installed && f.Backups() == 1,
        "a new save from the same preview could replace the plugin again");

    f.SetTargetEnabled(true);
    using var reopened = Workspace.Open(f.Game);
    Require(ProtectedSave.VerifyReload(reopened, installed!) is null &&
        reopened.Active.Single(p => p.Name == Fixture.Target).Mod!.Statics.Single(r => r.FormKey.ID == 0x800).EditorID == "Edited",
        "a valid reload did not see the installed record");
    var before = File.ReadAllBytes(installed!.Backup!);
    var after = File.ReadAllBytes(f.PluginPath);
    Require(Raw(0x01000801, before).Span.SequenceEqual(Raw(0x01000801, after).Span) &&
        !Raw(0x01000800, before).Span.SequenceEqual(Raw(0x01000800, after).Span) &&
        PluginHeader.Read(installed.Backup!).Masters.SequenceEqual(PluginHeader.Read(f.PluginPath).Masters),
        "the replacement did not preserve the untouched record and masters separately from the changed record");
}

Console.WriteLine("Protected save fault cases passed.");

static ReadOnlyMemory<byte> Raw(uint id, byte[] bytes)
{
    var header = RawFormat.RecordHeaders(bytes).Single(r => r.FormId == id);
    return bytes.AsMemory((int)header.Offset, RawFormat.RecordHeaderSize + (int)header.Size);
}

static async Task Finish(Job job, ProtectedInstallResult install, Task<Workspace> reload)
{
    var error = ProtectedSave.VerifyReload(await reload, install);
    job.Finish(new ToolResult(JsonSerializer.SerializeToNode(install), Message: error, IsError: error is not null));
}

static string Hash(string path) => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)));
static void Require(bool condition, string message)
{
    if (!condition) throw new InvalidOperationException(message);
}

sealed class Fixture : IDisposable
{
    public const string Target = "Target.esp", Base = "Base.esm", Extra = "Extra.esm";
    readonly string _root = Path.Combine(Path.GetTempPath(), "stb-protected-save-" + Guid.NewGuid().ToString("N"));
    readonly string _backups;
    readonly Workspace _workspace;
    readonly RecordCatalog _catalog;
    readonly ProtectedSave _saves;
    public GameInstall Game { get; }
    public string PluginPath { get; }
    public EditDocument Document { get; } = new();
    public ProtectedSelection Selection { get; }

    public Fixture(bool nonCanonical = false)
    {
        var mo2 = new Mo2Instance { Folder = Path.Combine(_root, "mo2"), ProfileName = "Test", Profiles = ["Test"] };
        Directory.CreateDirectory(mo2.ProfileFolder);
        File.WriteAllText(mo2.LoadOrderTxt, $"{Base}\n{Extra}\n{Target}\n");
        File.WriteAllText(mo2.ModlistTxt, "+Winning\n");
        Game = new GameInstall
        {
            GameFolder = _root, DataFolder = Path.Combine(_root, "Data"), IniFolder = _root, AppDataFolder = _root,
            ExePath = Path.Combine(_root, "SkyrimSE.exe"), ExeVersion = null, Release = SkyrimRelease.SkyrimSE,
            Mo2 = mo2, HasBees = false, Language = Language.English,
        };
        SetTargetEnabled(true);
        Directory.CreateDirectory(Game.DataFolder);
        var modFolder = Path.Combine(mo2.ModsFolder, "Winning");
        Directory.CreateDirectory(modFolder);
        PluginPath = Path.Combine(modFolder, Target);
        _backups = Path.Combine(_root, "backups");
        WriteMod(Path.Combine(Game.DataFolder, Base), master: true);
        WriteMod(Path.Combine(Game.DataFolder, Extra), master: true);
        WriteMod(PluginPath, master: false, nonCanonical);
        _workspace = Workspace.Open(Game);
        _catalog = RecordCatalog.Build(_workspace, Path.Combine(_root, "cache"));
        _saves = new ProtectedSave(Path.Combine(_root, "previews"), _backups);
        Selection = _saves.Select(_workspace, _workspace.Active.Single(p => p.Name == Target), Document);
    }

    public void SetTargetEnabled(bool enabled) => File.WriteAllText(Game.Mo2!.PluginsTxt, $"*{Base}\n*{Extra}\n{(enabled ? "*" : "")}{Target}\n");

    public void Edit(RecordPlace place = RecordPlace.TopLevel) =>
        Document.CommitEdit("Rename static", new Static(new FormKey(Selection.Active.ModKey, 0x800), Game.Release) { EditorID = "Edited" }, place);

    public ProtectedCopyResult Copy(bool masters = false) => _saves.PrepareCopy(_workspace, _catalog, Selection.Active, Document, masters);

    public ProtectedCopyResult Prepare()
    {
        var copy = Copy();
        if (copy.Path is null || copy.PreviewHash is null || copy.Details.LossyRecords.Count != 0)
            throw new InvalidOperationException("fixture did not produce an installable copy: " + copy.Error + "; " + string.Join("; ", copy.Details.Warnings));
        return copy;
    }

    public ProtectedInstallResult Commit(string? source, string? preview, string plugin = Target, Action? release = null) =>
        _saves.Install(_workspace, Selection.Active, Document, plugin, source, preview, () => { _workspace.Dispose(); release?.Invoke(); });

    public int Backups() => Directory.Exists(_backups) ? Directory.EnumerateFiles(_backups, "*.esp", SearchOption.AllDirectories).Count() : 0;

    public void RequireRejection(ProtectedInstallResult result)
    {
        if (result.Installed || result.WorkspaceReleased || Backups() != 0 || !SHA256.HashData(File.ReadAllBytes(PluginPath)).AsSpan().SequenceEqual(Convert.FromHexString(Selection.SourceHash)))
            throw new InvalidOperationException("a refused save released the workspace or changed the source/backup: " + result.Error);
    }

    static void WriteMod(string path, bool master, bool nonCanonical = false)
    {
        var key = ModKey.FromFileName(Path.GetFileName(path));
        var mod = new SkyrimMod(key, SkyrimRelease.SkyrimSE);
        mod.ModHeader.Stats.Version = 1.7f;
        mod.ModHeader.Stats.NextFormID = 0x802;
        if (master) mod.ModHeader.Flags |= SkyrimModHeader.HeaderFlag.Master;
        else mod.ModHeader.MasterReferences.Add(new MasterReference { Master = ModKey.FromFileName(Base) });
        mod.Statics.Add(new Static(new FormKey(key, 0x800), SkyrimRelease.SkyrimSE) { EditorID = "Original" });
        // The extra terminator reads as the same EDID but will be normalized on a full rewrite.
        mod.Statics.Add(new Static(new FormKey(key, 0x801), SkyrimRelease.SkyrimSE) { EditorID = nonCanonical ? "Untouched\0" : "Untouched" });
        mod.WriteToBinary(path, new BinaryWriteParameters
        {
            MastersListContent = MastersListContentOption.NoCheck,
            MastersListOrdering = MastersListOrderingOption.NoCheck,
        });
    }

    public void Dispose()
    {
        _workspace.Dispose();
        Directory.Delete(_root, recursive: true);
    }
}
