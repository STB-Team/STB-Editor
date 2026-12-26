using System.Text.Json;
using System.Text.Json.Nodes;
using StbEditor.Core;
using StbEditor.Data;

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
        var hash = app.SelectActivePlugin(plugin, protect: true);
        var active = app.ActivePlugin!;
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

    private static async Task<ToolResult> SavePlugin(EditorApp app, JsonElement args)
    {
        if (app.Session is not { } session || app.ActivePlugin is not { IsNew: false } active || app.RenderWindow.IsLoading)
            return SaveOutcome(new(false, false, null, null, null, "select an existing active plugin in a loaded project"),
                "not_started");

        Panels.RenderWindow.ViewState? view = null;
        ProtectedInstallResult install;
        try
        {
            using var guard = app.GuardInstallation(active);
            install = app.ProtectedSaves.Install(session.Workspace, active, app.Document, Str(args, "plugin"),
                Str(args, "source_sha256"), Str(args, "preview_sha256"), () =>
                {
                    app.VerifyTarget(active);
                    view = app.RenderWindow.CaptureView();
                    app.ReleaseWorkspace();
                });
        }
        catch (InvalidOperationException ex)
        {
            return SaveOutcome(new(false, false, active.Path, null, null, ex.Message), "not_started");
        }
        if (!install.WorkspaceReleased || app.Session is not null)
            return SaveOutcome(install, "not_started");

        if (install.Installed) Log.Info($"automation saved {install.Path}; backup: {install.Backup}");
        var reload = app.AfterSave(session.Game, view, install.Path!, install.Installed, install.Sha256, install);
        // Existing MCP clients get the immediate acknowledgement and poll the editor as before.
        // Live retains the job and its disk outcome until PollLoader reports the actual reload.
        if (!app.Bridge.Executor.IsPipe && !reload.IsCompleted) return SaveOutcome(install, "pending");
        var reloadError = await reload.ConfigureAwait(false);
        return SaveOutcome(install, reloadError is null ? "succeeded" : "failed", reloadError);
    }

    private static ToolResult SaveOutcome(ProtectedInstallResult install, string reloadState, string? reloadError = null)
    {
        var error = install.Error ?? reloadError;
        return new ToolResult(new JsonObject
        {
            ["installed"] = install.Installed,
            ["saved"] = install.Installed,
            ["path"] = install.Path,
            ["backup"] = install.Backup,
            ["sha256"] = install.Sha256,
            ["reload_state"] = reloadState,
            ["reloading"] = reloadState == "pending",
            ["reload_error"] = reloadError,
            ["error"] = error,
        }, Message: error, IsError: error is not null,
            Code: error is null ? null : install.Installed && reloadError is not null ? "reload_failed" : "operation_failed");
    }
}
