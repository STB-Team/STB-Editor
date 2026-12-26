using System.Security.Cryptography;
using StbEditor.Core;

namespace StbEditor.App.Services;

/// <summary>
/// Save in three steps: prepare (write + verify a temp file), confirm when new
/// masters are needed or the writer would change untouched records, commit (close the session's
/// file handles, back up, swap the file in, reload with the same view).
/// </summary>
internal sealed class SaveController
{
    private sealed record Attempt(ActivePlugin Active, EditDocument Document, int Version);
    private SaveResult? _prepared;
    private Attempt? _attempt;
    private readonly HashSet<string> _lossyConfirmed = new(StringComparer.OrdinalIgnoreCase);

    public SaveResult? AwaitingConfirmation { get; private set; }
    public string? LastError { get; private set; }
    public bool IsBusy => _prepared is not null;

    public void Start(EditorApp app, ActivePlugin active)
    {
        if (IsBusy || AwaitingConfirmation is not null || app.Session is not { } session) return;

        ClearError();
        try { app.VerifyTarget(active); }
        catch (InvalidOperationException ex) { ReportError(ex.Message); return; }
        var writer = new PluginWriter(session.Workspace, session.Catalog);
        var document = app.Document;
        _attempt = new Attempt(active, document, document.Version);
        Log.Info($"saving {document.ChangedCount} reference change(s) and {document.Drafts.Count} record edit(s) (new, changed, removed) into {active.Path}");
        // The writer uses the live document and overlay handles. Do not share either with a
        // background preparation while the owner can still mutate or close them.
        try { _prepared = writer.Prepare(active, document); }
        catch (Exception ex) { _prepared = new SaveResult { TargetPath = active.Path, Error = ex.Message }; }
    }

    /// <summary>Called every frame; finishes a save whose preparation completed.</summary>
    public void Poll(EditorApp app)
    {
        if (_prepared is not { } result) return;
        _prepared = null;

        foreach (var warning in result.Warnings) Log.Warn($"save: {warning}");

        if (!result.Success)
        {
            _attempt = null;
            ReportError(result.Error ?? "save preparation failed");
            return;
        }

        if (result.AddedMasters.Count > 0 || (result.LossyRecords.Count > 0 && !_lossyConfirmed.Contains(result.TargetPath)))
        {
            foreach (var line in result.LossyRecords.Take(20)) Log.Warn($"save check: {line}");
            AwaitingConfirmation = result;
            return;
        }

        Commit(app, result);
    }

    public void Confirm(EditorApp app)
    {
        if (AwaitingConfirmation is not { } result) return;
        AwaitingConfirmation = null;
        Commit(app, result);
    }

    public void ClearError() => LastError = null;

    internal void ReportError(string error)
    {
        LastError = error;
        Log.Error($"save failed: {error}");
    }

    public void Cancel()
    {
        if (AwaitingConfirmation is { TempPath: { } temp })
        {
            try { File.Delete(temp); } catch { }
        }
        AwaitingConfirmation = null;
        _attempt = null;
    }

    private void Commit(EditorApp app, SaveResult result)
    {
        var attempt = _attempt!;
        _attempt = null;
        if (!ReferenceEquals(attempt.Document, app.Document) || attempt.Version != app.Document.Version ||
            !ReferenceEquals(attempt.Active, app.ActivePlugin) || app.Session is not { } session)
        {
            try { File.Delete(result.TempPath!); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            ReportError("the document changed while preparing the save; save again");
            return;
        }

        var view = app.RenderWindow.CaptureView();
        var released = false;
        var installed = false;
        string? hash = null;
        try
        {
            hash = Hash(result.TempPath!);
            using var guard = app.GuardInstallation(attempt.Active);
            if (!attempt.Active.IsNew)
            {
                var backup = Backup(result.TargetPath);
                Log.Info($"backup: {backup}");
            }

            // Close the overlay handles before replacing, but retain ownership and unsaved edits.
            app.ReleaseWorkspace();
            released = true;
            app.VerifyTarget(attempt.Active);
            if (attempt.Active.IsNew) File.Move(result.TempPath!, result.TargetPath);
            else File.Replace(result.TempPath!, result.TargetPath, null);
            installed = true;
            if (result.LossyRecords.Count > 0) _lossyConfirmed.Add(result.TargetPath);
            Log.Info($"saved {result.TargetPath}: {result.Overridden} changed, {result.Created} new, {result.Disabled} disabled, {result.Removed} removed");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            ReportError($"could not replace {result.TargetPath}: {ex.Message} (prepared file: {result.TempPath})");
        }

        if (released)
        {
            _ = app.AfterSave(session.Game, view, result.TargetPath, installed, hash);
            if (installed)
            {
                // Quests that start with the game need the plugin's SEQ file (as the CK writes it on save).
                try
                {
                    app.VerifyTarget(attempt.Active);
                    if (StbEditor.Data.Raw.SeqFile.Write(result.TargetPath) is { } seq) Log.Info($"SEQ: {seq.Path} ({seq.Count} start-game quest(s))");
                }
                catch (Exception ex) { Log.Warn($"SEQ file not written: {ex.Message}"); }
            }
        }
    }

    internal static string Hash(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream));
    }

    /// <summary>Copies the plugin to %LOCALAPPDATA%\STBEditor\backups\&lt;plugin&gt;\, keeping the last 30.</summary>
    internal static string Backup(string path)
    {
        var name = Path.GetFileName(path);
        var folder = Path.Combine(AppPaths.BackupFolder, name);
        Directory.CreateDirectory(folder);

        var target = Path.Combine(folder, $"{DateTime.Now:yyyyMMdd-HHmmss}_{name}");
        File.Copy(path, target, overwrite: true);

        foreach (var old in Directory.GetFiles(folder).OrderByDescending(f => f).Skip(30))
        {
            try { File.Delete(old); } catch { }
        }

        return target;
    }
}
