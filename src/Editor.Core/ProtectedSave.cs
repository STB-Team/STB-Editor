using System.Security.Cryptography;
using StbEditor.Data;
using StbEditor.Data.Catalog;
using StbEditor.Data.Raw;

namespace StbEditor.Core;

public sealed record ProtectedSelection(ActivePlugin Active, string SourceHash);

public sealed record ProtectedCopyResult(string? Path, string? SourceHash, string? PreviewHash, string? Error, SaveResult Details);

/// <summary>Disk outcome, independent of delivery or of the subsequent workspace reload.</summary>
public sealed record ProtectedInstallResult(bool Installed, bool WorkspaceReleased, string? Path, string? Backup, string? Sha256, string? Error);

/// <summary>
/// Prepare and install a checked copy without accepting caller-provided file paths. The owner
/// must serialize access to its workspace/document and authorize installation before calling Install.
/// </summary>
public sealed class ProtectedSave(string previewsRoot, string backupsRoot)
{
    private static readonly StringComparer Names = StringComparer.OrdinalIgnoreCase;
    private sealed record Source(Workspace Workspace, EditDocument Document, ActivePlugin Active, string Path, string Hash, IReadOnlyList<string> Masters);
    private sealed record Preview(Source Source, int Version, string Path, string Hash);

    private Source? _selected;
    private Preview? _preview;

    public void Reset() => (_selected, _preview) = (null, null);

    /// <summary>Bind the clean document to the current on-disk winner and return the hash to inspect.</summary>
    public ProtectedSelection Select(Workspace workspace, PluginInfo plugin, EditDocument document)
    {
        if (document.PendingCount != 0 || document.History.CanRedo)
            throw new InvalidOperationException("cannot change the destination of pending work");
        if (!workspace.Active.Contains(plugin) || plugin.Header is not { } header)
            throw new InvalidOperationException("select a loaded plugin from the current workspace");
        var winner = CheckWinner(workspace, plugin.Name, plugin.Location.Path);
        using var file = File.OpenRead(winner);
        var loaded = PluginHeader.Read(winner);
        if (loaded.IsLocalized || !loaded.Masters.SequenceEqual(header.Masters, Names) ||
            loaded.Flags != header.Flags || loaded.Version != header.Version || loaded.NextObjectId != header.NextObjectId)
            throw new InvalidOperationException("the source header changed or is localized; reload the project before selecting it");
        var active = ActivePlugin.ForExisting(plugin, workspace.Game);
        var hash = Hash(file);
        _selected = new Source(workspace, document, active, winner, hash, loaded.Masters);
        _preview = null;
        return new ProtectedSelection(active, hash);
    }

    /// <summary>Make an isolated copy. Only a copy matching a protected selection can be installed.</summary>
    public ProtectedCopyResult PrepareCopy(Workspace workspace, RecordCatalog catalog, ActivePlugin active, EditDocument document, bool allowMasterChanges)
    {
        _preview = null;
        var selected = _selected is { } source && source.Workspace == workspace && source.Document == document && source.Active == active ? source : null;
        var directory = Path.Combine(previewsRoot, Guid.NewGuid().ToString("N"));
        var path = Path.Combine(directory, active.Name);
        var discard = false;
        string? sourceHash = null;
        try
        {
            if (selected is not null) CheckWinner(workspace, active.Name, selected.Path);
            Directory.CreateDirectory(directory);
            discard = true;
            if (!active.IsNew)
            {
                File.Copy(active.Path, path);
                sourceHash = Hash(path);
                if (selected is not null && selected.Hash != sourceHash)
                    return RejectedCopy("the source changed since selection; reload the project before selecting it again");
            }

            var result = new PluginWriter(workspace, catalog).Prepare(active.RetargetedTo(path), document);
            var mastersChanged = result.AddedMasters.Count != 0 || result.RemovedMasters.Count != 0;
            if (result.Success && !active.IsNew && !mastersChanged)
            {
                var originalMasters = selected?.Masters ?? PluginHeader.Read(path).Masters;
                mastersChanged = !PluginHeader.Read(result.TempPath!).Masters.SequenceEqual(originalMasters, Names);
            }
            if (!result.Success || result.LossyRecords.Count != 0 || result.Warnings.Any(Skipped) || mastersChanged && !allowMasterChanges)
                return new ProtectedCopyResult(null, sourceHash, null, result.Error ?? (mastersChanged && !allowMasterChanges
                    ? "masters would change; review them and explicitly opt in" : "the verified copy would lose or skip records"), result);

            File.Move(result.TempPath!, path, overwrite: !active.IsNew);
            if (selected is not null && !mastersChanged && document.PendingCount > 0 &&
                result.Warnings.All(w => w.EndsWith(" untouched record(s) kept byte for byte", StringComparison.Ordinal)))
                _preview = new Preview(selected, document.Version, path, Hash(path));
            discard = false;
            return new ProtectedCopyResult(path, sourceHash, _preview?.Hash, null, result);
        }
        catch (Exception ex) when (FileError(ex) || ex is InvalidOperationException)
        {
            return RejectedCopy(ex.Message);
        }
        finally
        {
            if (discard)
            {
                try { Directory.Delete(directory, recursive: true); }
                catch (Exception ex) when (FileError(ex)) { }
            }
        }

        ProtectedCopyResult RejectedCopy(string error) => new(null, sourceHash, null, error, new SaveResult { TargetPath = path, Error = error });
    }

    /// <summary>Stage, back up and replace once. Release the host's read handles only after preliminary validation.</summary>
    public ProtectedInstallResult Install(Workspace workspace, ActivePlugin active, EditDocument document,
        string? plugin, string? sourceHash, string? previewHash, Action releaseWorkspace)
    {
        var preview = _preview;
        var source = preview?.Source;
        if (preview is null || source is null || source.Workspace != workspace ||
            source.Active != active || source.Document != document || document.PendingCount == 0 || preview.Version != document.Version ||
            !Names.Equals(active.Name, plugin) || !Names.Equals(source.Hash, sourceHash) || !Names.Equals(preview.Hash, previewHash))
            return new ProtectedInstallResult(false, false, null, null, null,
                "active plugin, document or hashes do not match a verified preview; inspect a fresh save_test_copy");

        var temp = source.Path + $".{Guid.NewGuid():N}.stbsave";
        var backupPath = Path.Combine(backupsRoot, active.Name, Guid.NewGuid().ToString("N"), active.Name);
        string? backup = null;
        string? installedHash = null;
        var installed = false;
        var released = false;
        try
        {
            CheckWinner(workspace, active.Name, source.Path);
            if (Hash(source.Path) != source.Hash) return Outcome("the source changed since selection");
            File.Copy(preview.Path, temp);
            if (Hash(temp) != preview.Hash) return Outcome("the preview file was modified");
            if (!PluginHeader.Read(temp).Masters.SequenceEqual(source.Masters, Names)) return Outcome("masters would change");

            Directory.CreateDirectory(Path.GetDirectoryName(backupPath)!);
            File.Copy(source.Path, backupPath);
            if (Hash(backupPath) != source.Hash) return Outcome("the source changed while backing up");
            backup = backupPath;

            // Consume the authority before releasing the workspace. Neither a lost reply nor a
            // failed reload permits a second installation from this preview.
            _preview = null;
            released = true;
            releaseWorkspace();
            CheckWinner(workspace, active.Name, source.Path, requireOpen: false);
            using (var original = File.Open(source.Path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete))
            {
                if (Hash(original) != source.Hash) return Outcome("the source changed before replacement; verified changes remain in " + preview.Path);
                File.Replace(temp, source.Path, null);
                installed = true;
                installedHash = preview.Hash;
            }
            installedHash = Hash(source.Path);
            return Outcome(installedHash == preview.Hash ? null : "the installed file no longer matches the verified preview");
        }
        catch (Exception ex) when (FileError(ex) || ex is InvalidOperationException)
        {
            return Outcome(ex.Message);
        }
        finally
        {
            if (!installed)
            {
                try { File.Delete(temp); }
                catch (Exception ex) when (FileError(ex)) { }
            }
        }

        ProtectedInstallResult Outcome(string? error) => new(installed, released, source.Path, backup, installedHash, error);
    }

    /// <summary>Confirm that the reopened workspace actually loaded the installed winner.</summary>
    public static string? VerifyReload(Workspace workspace, ProtectedInstallResult install)
    {
        if (!install.Installed || install.Path is not { } path) return "no plugin was installed";
        try
        {
            var winner = CheckWinner(workspace, Path.GetFileName(path), path);
            return Hash(winner) == install.Sha256 ? null : "the reloaded source does not match the installed hash";
        }
        catch (Exception ex) when (FileError(ex) || ex is InvalidOperationException)
        {
            return ex.Message;
        }
    }

    private static string CheckWinner(Workspace workspace, string name, string expectedPath, bool requireOpen = true)
    {
        var game = workspace.Game;
        if (game.Mo2 is { } mo2 && !Directory.Exists(mo2.ProfileFolder))
            throw new InvalidOperationException("the loaded MO2 profile no longer exists");
        var loaded = workspace.Active.ToDictionary(p => p.Name, Names);
        var winners = LoadOrderReader.Read(game).ToDictionary(p => p.Name, Names);
        var seen = new HashSet<string>(Names);
        var remaining = new Queue<string>();
        remaining.Enqueue(name);
        while (remaining.TryDequeue(out var required))
        {
            if (!seen.Add(required)) continue;
            if (!loaded.TryGetValue(required, out var fromWorkspace) || requireOpen && !fromWorkspace.IsLoaded ||
                !winners.TryGetValue(required, out var winner) || !winner.Enabled || !winner.Exists ||
                !SamePath(fromWorkspace.Location.Path, winner.Path) ||
                Names.Equals(required, name) && (!SamePath(winner.Path, expectedPath) || fromWorkspace.Header!.IsLocalized))
                throw new InvalidOperationException($"{required} is not the loaded winner in the current profile");
            foreach (var master in fromWorkspace.Header!.Masters) remaining.Enqueue(master);
        }
        return Path.GetFullPath(winners[name].Path);
    }

    private static bool SamePath(string first, string second) => Names.Equals(Path.GetFullPath(first), Path.GetFullPath(second));
    private static bool FileError(Exception ex) => ex is IOException or UnauthorizedAccessException or InvalidDataException;
    private static bool Skipped(string warning) => warning.Contains("skipped", StringComparison.OrdinalIgnoreCase) || warning.Contains("not removed", StringComparison.OrdinalIgnoreCase);
    private static string Hash(Stream stream) => Convert.ToHexString(SHA256.HashData(stream));
    private static string Hash(string path)
    {
        using var stream = File.OpenRead(path);
        return Hash(stream);
    }
}
