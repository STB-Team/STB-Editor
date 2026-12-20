using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using StbEditor.Core;
using StbEditor.Data;
using ToolResult = StbEditor.App.Services.AiBridge.ToolResult;

namespace StbEditor.App.Services;

internal static partial class AiTools
{
    private static readonly Tool[] ProjectTools =
    [
        new("open_project", "Open the configured installation and its enabled plugins. Optional existing MO2 profile. Wait for get_status.loaded before editing. Never discards a dirty document.",
            Schema(("profile", "string", "Existing MO2 profile name; defaults to current or configured profile", false)), true, OpenProject),
        new("set_active_plugin", "Choose an existing loaded non-localized plugin by filename, default STB.esp. Returns the source hash for save_plugin.",
            Schema(("plugin", "string", "Filename, not a path", false)), true, SetActive),
        new("apply_proposal", "Commit the specified pending proposal as a single undo step; does not save.",
            Schema(("proposal", "integer", "Exact pending proposal number", true)), true, (app, args) => DecideProposal(app, args, true)),
        new("reject_proposal", "Discard the specified pending proposal without editing the document.",
            Schema(("proposal", "integer", "Exact pending proposal number", true)), true, (app, args) => DecideProposal(app, args, false)),
        new("save_plugin", "Install the last verified save_test_copy for this existing plugin with a backup and reload. Requires launch authorization and both SHA-256 values. No paths or master changes.",
            Schema(("plugin", "string", "Exact active filename", true), ("source_sha256", "string", "From set_active_plugin", true),
                ("preview_sha256", "string", "From the inspected save_test_copy", true)), true, SavePlugin),
    ];

    private static Task<ToolResult> OpenProject(EditorApp app, JsonElement args)
    {
        if (app.Document.PendingCount != 0 || app.RenderWindow.IsLoading || app.ActivePlugin is { IsNew: true })
            return Fail("cannot replace a busy project, new plugin or unsaved document");
        var settings = app.Settings;
        if (settings.GameFolder is not { } folder) return Fail("configure the game installation first");
        var game = app.Session?.Game ?? GameInstall.Detect(folder, settings.Mo2Folder, settings.Mo2Profile);
        if (args.TryGetProperty("profile", out _))
        {
            var requested = Str(args, "profile");
            if (game.Mo2 is not { } mo2 || mo2.Profiles.FirstOrDefault(p => p.Equals(requested, StringComparison.OrdinalIgnoreCase)) is not { } profile)
                return Fail("unknown MO2 profile");
            if (mo2.ProfileName != profile)
            {
                game = GameInstall.Detect(folder, mo2.Folder, profile);
                if (game.Mo2?.ProfileName != profile) return Fail("the specified profile could not be resolved");
            }
        }
        if (ReferenceEquals(app.Session?.Game, game)) return Ok(Status(app));
        app.StartProject(game);
        return Ok(Status(app));
    }

    private static string FileHash(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream));
    }

    private static Task<ToolResult> SetActive(EditorApp app, JsonElement args)
    {
        if (app.Session is not { } session || app.RenderWindow.IsLoading) return Fail("wait for the project and scene to load");
        var name = args.TryGetProperty("plugin", out _) ? Str(args, "plugin") : "STB.esp";
        var plugin = session.Workspace.Active.FirstOrDefault(p => p.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
        if (plugin is not { IsLoaded: true, Header.IsLocalized: false } || !plugin.Location.Enabled || plugin.Name != Path.GetFileName(plugin.Location.Path))
            return Fail("choose a loaded, non-localized plugin by filename");
        if (app.Document.PendingCount != 0 || app.Document.History.CanRedo || app.ActivePlugin is { IsNew: true } ||
            app.RenderWindow.PendingProposal is { } pending && (pending.Placement is not { Active: null } || app.ActivePlugin is not null))
            return Fail("cannot change the destination of pending work");
        var active = ActivePlugin.ForExisting(plugin, session.Game);
        var hash = FileHash(active.Path);
        app.SetActivePlugin(active);
        return Ok(new JsonObject { ["active_file"] = active.Name, ["path"] = active.Path, ["source_sha256"] = hash,
            ["next_object_id"] = active.NextObjectId.ToString("X6") });
    }

    private static Task<ToolResult> DecideProposal(EditorApp app, JsonElement args, bool apply)
    {
        var window = app.RenderWindow;
        if (!args.TryGetProperty("proposal", out var value) || value.ValueKind != JsonValueKind.Number || !value.TryGetInt32(out var id)
            || window.PendingProposal is not { } proposal || proposal.Id != id) return Fail("no matching pending proposal");
        if (apply && app.ActivePlugin is null) return Fail("select an active plugin first");
        window.Decide(apply);
        var response = ToolResult.Json(ProposalInfo(proposal));
        return Done(proposal.Status == "applied" || !apply && proposal.Status.StartsWith("rejected", StringComparison.Ordinal)
            ? response : response with { IsError = true });
    }

    private static JsonObject ProposalInfo(Panels.RenderWindow.Proposal proposal) => new()
    {
        ["proposal"] = proposal.Id, ["title"] = proposal.Title, ["status"] = proposal.Status,
        ["ref_ids"] = new JsonArray(proposal.PlacedReferences.Select(key => (JsonNode)key.ToString()).ToArray()),
    };

    internal sealed record VerifiedCopy(ActivePlugin Active, EditDocument Document, int Version, string SourceHash, string Path, string Hash);

    private static Task<ToolResult> SavePlugin(EditorApp app, JsonElement args)
    {
        if (app.Session is not { } session || app.ActivePlugin is not { IsNew: false } active || app.RenderWindow.IsLoading ||
            app.Document.PendingCount == 0 || app.VerifiedPreview is not { } copy || copy.Active != active || copy.Document != app.Document ||
            copy.Version != app.Document.Version || !active.Name.Equals(Str(args, "plugin"), StringComparison.OrdinalIgnoreCase) ||
            !copy.SourceHash.Equals(Str(args, "source_sha256"), StringComparison.OrdinalIgnoreCase) ||
            !copy.Hash.Equals(Str(args, "preview_sha256"), StringComparison.OrdinalIgnoreCase))
            return Fail("active plugin, document or hashes do not match a verified preview; inspect a fresh save_test_copy");
        if (!session.Workspace.Active.Any(p => p.IsLoaded && p.Location.Path.Equals(active.Path, StringComparison.OrdinalIgnoreCase)) ||
            FileHash(active.Path) != copy.SourceHash) return Fail("the source changed or is not in the loaded profile");

        var temp = active.Path + $".{Guid.NewGuid():N}.stbsave";
        var backup = Path.Combine(AppPaths.BackupFolder, active.Name, Guid.NewGuid().ToString("N"), active.Name);
        try
        {
            File.Copy(copy.Path, temp);
            if (FileHash(temp) != copy.Hash) return Fail("the preview file was modified");
            Directory.CreateDirectory(Path.GetDirectoryName(backup)!);
            File.Copy(active.Path, backup);
            if (FileHash(backup) != copy.SourceHash) return Fail("source changed while backing up");
            var view = app.RenderWindow.CaptureView();
            var game = session.Game;
            app.CloseSession();
            try
            {
                using var original = File.Open(active.Path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
                if (Convert.ToHexString(SHA256.HashData(original)) != copy.SourceHash)
                    return Fail("source changed before replacement; verified changes remain in " + copy.Path);
                File.Replace(temp, active.Path, null);
                if (FileHash(active.Path) != copy.Hash) throw new IOException($"saved file differs from preview; backup: {backup}");
                Log.Info($"MCP saved {active.Path}; backup: {backup}");
            }
            finally { app.AfterSave(game, view, active.Path); }
            return Ok(new JsonObject { ["saved"] = true, ["path"] = active.Path, ["backup"] = backup, ["sha256"] = copy.Hash, ["reloading"] = true });
        }
        finally { File.Delete(temp); }
    }
}
