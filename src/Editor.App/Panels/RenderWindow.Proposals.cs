using Hexa.NET.ImGui;
using Mutagen.Bethesda.Plugins;
using StbEditor.App.Services;
using StbEditor.App.Ui;
using StbEditor.Core;
using StbEditor.Render;
using static StbEditor.App.Ui.Loc;

namespace StbEditor.App.Panels;

/// <summary>
/// Changes an AI client proposes instead of making: objects show where they would go (tinted), and the user applies them as
/// one undoable step or rejects them (AI / MCP window, or Enter / Backspace over the view). One proposal at a time.
/// </summary>
internal sealed partial class RenderWindow
{
    public sealed class Proposal
    {
        public required int Id { get; init; }
        public required string Title { get; init; }
        public required List<(SceneObject Object, RefState Before, RefState After)> Changes { get; init; }
        public IReadOnlyList<FormKey> PlacedReferences { get; internal set; } = [];
        internal PlacementPlan? Placement { get; set; }
        public string Status { get; set; } = "pending";
        public TaskCompletionSource<string> Decided { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private int _nextProposal = 1;
    public Proposal? PendingProposal { get; private set; }
    public List<Proposal> PastProposals { get; } = [];

    private void RequireNoProposal()
    {
        if (PendingProposal is not null) throw new InvalidOperationException("there is already a pending proposal; the user must apply or reject it first");
    }

    /// <summary>Shows the changes in the view (not recorded yet) and waits for the user.</summary>
    public Proposal Propose(string title, IReadOnlyList<(SceneObject Object, RefState After)> changes)
    {
        RequireNoProposal();
        if (_scene is null || _loading is not null) throw new InvalidOperationException("wait for the cell to load first");
        if (changes.Select(c => c.Object).Distinct().Count() != changes.Count)
            throw new ArgumentException("each reference must appear only once in a proposal");
        var proposal = new Proposal
        {
            Id = _nextProposal++, Title = title,
            Changes = changes.Select(c => (c.Object, c.Object.State, c.After)).ToList(),
        };
        foreach (var (obj, _, after) in proposal.Changes) obj.Apply(after);
        ShowProposal(proposal);
        return proposal;
    }

    private void ShowProposal(Proposal proposal)
    {
        if (_renderer is not null) foreach (var c in proposal.Changes) _renderer.Options.Proposed.Add(c.Object);
        PendingProposal = proposal;
    }

    private string? ProposalInvalidReason(Proposal proposal) => proposal.Placement is { } placement
        ? PlacementInvalidReason(placement)
        : _loading is not null || _scene is null || !proposal.Changes.All(c => _scene.Objects.Contains(c.Object))
            ? "the cell was reloaded" : null;

    private void ValidatePendingProposal()
    {
        if (PendingProposal is { } p && ProposalInvalidReason(p) is { } reason) Decide(false, reason);
    }

    /// <summary>Applies (one undo step) or rejects (puts everything back) the pending proposal.</summary>
    public void Decide(bool apply, string? why = null)
    {
        if (PendingProposal is not { } p) return;
        if (apply && p.Placement is { Active: null } plan && plan.App.ActivePlugin is null && PlacementInvalidReason(plan) is null)
        {
            plan.App.ShowActiveFileDialog(T("Choose an active file, then press Apply again to place the objects."));
            return;
        }
        PendingProposal = null;
        _renderer?.Options.Proposed.Clear();
        try
        {
            var invalid = ProposalInvalidReason(p);
            if (p.Placement is { } placement)
            {
                if (apply && invalid is null)
                {
                    p.PlacedReferences = CommitPlacements(placement, $"AI: {p.Title}").Select(o => o.Reference).ToArray();
                    p.Status = "applied";
                }
                else p.Status = Rejected(why ?? invalid);
            }
            else if (apply && invalid is null)
            {
                Commit($"AI: {p.Title}", p.Changes.ToDictionary(c => c.Object, c => c.Before));
                p.Status = "applied";
            }
            else
            {
                foreach (var (obj, before, _) in p.Changes)
                    if (_scene?.Objects.Contains(obj) == true) obj.Apply(before);
                p.Status = Rejected(why ?? invalid);
            }
        }
        catch (Exception ex)
        {
            Log.Error($"AI proposal #{p.Id}: {ex.Message}");
            p.Status = $"failed: {ex.Message}";
        }
        finally
        {
            if (p.Placement is not null) p.Changes.Clear(); // release render-only ghosts
            p.Placement = null;
            PastProposals.Insert(0, p);
            if (PastProposals.Count > 20) PastProposals.RemoveAt(PastProposals.Count - 1);
            p.Decided.TrySetResult(p.Status);
        }
    }

    private static string Rejected(string? reason) => reason is null ? "rejected" : $"rejected: {reason}";

    /// <summary>The banner over the view while a proposal waits (and its keys).</summary>
    private void DrawProposalBanner(ImDrawListPtr draw, System.Numerics.Vector2 origin, System.Numerics.Vector2 size, bool hovered)
    {
        ValidatePendingProposal();
        if (PendingProposal is not { } p) return;
        var text = TF($"AI proposes: {p.Title} ({p.Changes.Count} object(s), shown tinted) — Enter applies, Backspace rejects (or the AI / MCP window)");
        var textSize = ImGui.CalcTextSize(text);
        var at = origin + new System.Numerics.Vector2((size.X - textSize.X) / 2, size.Y - textSize.Y - 14);
        draw.AddRectFilled(at - new System.Numerics.Vector2(10, 6), at + textSize + new System.Numerics.Vector2(10, 6), 0xE0000000u, 4);
        draw.AddRect(at - new System.Numerics.Vector2(10, 6), at + textSize + new System.Numerics.Vector2(10, 6), ImGui.GetColorU32(Theme.Accent), 4);
        draw.AddText(at, ImGui.GetColorU32(Theme.Accent), text);
        if (hovered && !ImGui.GetIO().WantTextInput)
        {
            if (ImGui.IsKeyPressed(ImGuiKey.Enter, false) || ImGui.IsKeyPressed(ImGuiKey.KeypadEnter, false)) Decide(true);
            else if (ImGui.IsKeyPressed(ImGuiKey.Backspace, false)) Decide(false);
        }
    }
}
