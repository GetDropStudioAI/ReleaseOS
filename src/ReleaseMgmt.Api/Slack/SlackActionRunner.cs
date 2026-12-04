using System.Security.Claims;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Authorization;
using Microsoft.EntityFrameworkCore;
using ReleaseMgmt.Api.Auth;
using ReleaseMgmt.Domain.Common;
using ReleaseMgmt.Domain.Entities;
using ReleaseMgmt.Domain.Services;
using ReleaseMgmt.Domain.Sync;
using ReleaseMgmt.Infrastructure.Persistence;
using ReleaseMgmt.Infrastructure.Services;
using ReleaseMgmt.Infrastructure.Slack;

namespace ReleaseMgmt.Api.Slack;

/// <summary>What the receiver hands the runner for a command, a button or a form (all already verified and de-duplicated).</summary>
public sealed record SlackRequest(SlackConnections Connection, string Kind, string SlackUserId, string TeamId, string ActionId, string? Value, string? Note, string? TriggerId, string? ResponseUrl, string? Text);

/// <summary>
/// What the runner did. <see cref="Status"/> is Processed, Refused or Ignored (the <c>SlackEvents</c> status); <see cref="Message"/> is what the person is told in Slack, in words;
/// <see cref="RunAsUserId"/> is the ReleaseOS person it ran as; <see cref="ModalError"/> is set for a form submission that the rules refused (Slack shows it inside the form).
/// </summary>
public sealed record SlackOutcome(string Status, string? Guard, string Message, string? RunAsUserId = null, string? ModalError = null, string? LinkId = null);

/// <summary>
/// REOS-173: what a Slack command, button or form does. <b>Never a status write of its own</b> (CLAUDE.md rule 2): every decision is the web app's own domain service (<see cref="ApprovalService.DecideAsync"/>,
/// <see cref="ChangeRequestService.DecideAsync"/>), called as the ReleaseOS person the Slack user maps to, so the rules hold exactly as in the web app: a seat is decided only by an eligible person and never by the requester, the policy
/// checks (every gate certified or waived, an open window) must pass, a change cannot be approved by its requester, a rejection or a request for changes needs its reason, and approving over a conflict needs a reason. A person the
/// runner cannot map, whose link was revoked, or whose role the web app's policy would refuse is told so in words and nothing changes. The runner has no path to certify a gate or waive one: only the four action ids that ReleaseOS puts on its
/// own buttons (<see cref="SlackActions"/>) are honoured, and any other is refused. The decision's audit row names the Slack identity (<c>_via.slack</c>) next to the person.
/// </summary>
public sealed class SlackActionRunner(IDbContextFactory<ReleaseDbContext> dbf, ISlackWebApi api, ISlackCredentials credentials, SlackConnectionService connections, ApprovalService approvals, ChangeRequestService changes, ModuleService modules, IAuthorizationService auth)
{
    private static SlackOutcome Refuse(string guard, string message, string? runAs = null, string? modal = null, string? link = null) => new("Refused", guard, message, runAs, modal, link);

    private static string Words(IReadOnlyList<GuardFailure> f) => f.Count == 0 ? "ReleaseOS did not accept that." : string.Join(" ", f.Select(x => x.Message.TrimEnd('.') + ".").Distinct());

    private static SlackOutcome FromFailure<T>(ServiceResult<T> r, string runAs, bool modal, string? link)
    {
        var message = r.Kind switch
        {
            ResultKind.NotFound => $"That {r.Missing ?? "item"} no longer exists.",
            ResultKind.Conflict => "It changed while you were looking at it. Open it in ReleaseOS and try again.",
            _ => Words(r.Failures),
        };
        return Refuse(r.Failures.Count > 0 ? r.Failures[0].Guard : r.Kind.ToString(), message, runAs, modal ? message : null, link);
    }

    public async Task<SlackOutcome> RunAsync(SlackRequest r, CancellationToken ct)
    {
        var c = r.Connection;
        if (r.TeamId != c.SlackTeamId) return Refuse(SlackGuards.TeamMismatch, "This request came from a different Slack workspace than the one connected to ReleaseOS, so it was refused.");
        var known = r.Kind == "Command" ? r.ActionId == SlackActions.StatusCommand || r.ActionId == "help" : Honoured.Contains(r.ActionId);
        if (!known && r.Kind != "Command") return Refuse(SlackGuards.ActionUnknown, "Slack can only approve, request changes on, or reject what ReleaseOS asked about here. That action is done in ReleaseOS (gates are certified there, with their evidence).");
        if (r.Kind == "Command" && r.ActionId == "help") return new("Ignored", null, Help);
        if (r.Kind == "Command" && !known) return new("Ignored", null, Help);

        var who = await ResolveAsync(c, r.SlackUserId, ct);
        if (who.Refusal is not null) return who.Refusal;
        var user = who.User!; var link = who.LinkId;
        var actor = new Actor(user.Id);
        using var _ = ApiCallContext.EnterSlack(c.Id, c.SlackTeamId, r.SlackUserId, r.ActionId);
        await connections.TouchAsync(c.Id, link, false, ct);

        SlackOutcome o;
        switch (r.ActionId)
        {
            case SlackActions.StatusCommand: o = await StatusAsync(user, r.Text, link, ct); break;
            case SlackActions.ApprovalApprove: o = await ApprovalAsync(r, actor, "Approved", null, modal: false, link, ct); break;
            case SlackActions.ApprovalApproveSubmit: o = await ApprovalAsync(r, actor, "Approved", r.Note, modal: true, link, ct); break;
            case SlackActions.ApprovalChanges: o = await OpenFormAsync(r, user, SlackActions.ApprovalChangesSubmit, "Request changes", "What has to change", "The release goes back to the person who requested the approval. Say what has to change.", link, ct); break;
            case SlackActions.ApprovalChangesSubmit: o = await ApprovalAsync(r, actor, "ChangesRequested", r.Note, modal: true, link, ct); break;
            case SlackActions.ChangeApprove: o = await ChangeAsync(r, user, "Approved", null, modal: false, link, ct); break;
            case SlackActions.ChangeApproveSubmit: o = await ChangeAsync(r, user, "Approved", r.Note, modal: true, link, ct); break;
            case SlackActions.ChangeReject: o = await OpenFormAsync(r, user, SlackActions.ChangeRejectSubmit, "Reject the change", "Why it is rejected", "A rejection needs its reason. It is recorded with your name.", link, ct); break;
            case SlackActions.ChangeRejectSubmit: o = await ChangeAsync(r, user, "Rejected", r.Note, modal: true, link, ct); break;
            default: o = Refuse(SlackGuards.ActionUnknown, "Slack cannot do that. It is done in ReleaseOS.", user.Id, null, link); break;
        }
        return o with { RunAsUserId = o.RunAsUserId ?? user.Id, LinkId = link };
    }

    public const string Help = "ReleaseOS in Slack: /releaseos status shows the open releases; /releaseos status R26.10 shows one. Approvals and CAB decisions come as messages with buttons; what you press is recorded in ReleaseOS under your name.";
    private static readonly HashSet<string> Honoured = [SlackActions.ApprovalApprove, SlackActions.ApprovalChanges, SlackActions.ChangeApprove, SlackActions.ChangeReject,
        SlackActions.ApprovalChangesSubmit, SlackActions.ApprovalApproveSubmit, SlackActions.ChangeApproveSubmit, SlackActions.ChangeRejectSubmit];

    // ---- who is this -----------------------------------------------------------------------------------------------------------------

    private sealed record Who(Users? User, string? LinkId, SlackOutcome? Refusal);

    /// <summary>The ReleaseOS person of a Slack user: the active link, else (first use) the active member whose email is the one Slack reports, which makes the link. Anything else is a refusal that says why.</summary>
    private async Task<Who> ResolveAsync(SlackConnections c, string slackUserId, CancellationToken ct)
    {
        await using var db = await dbf.CreateDbContextAsync(ct);
        var links = await db.Set<SlackUserLinks>().AsNoTracking().Where(l => l.ConnectionId == c.Id && l.SlackUserId == slackUserId).OrderByDescending(l => l.LinkedAt).ToListAsync(ct);
        var active = links.FirstOrDefault(l => l.Status == "Active");
        if (active is not null)
        {
            var u = await db.Set<Users>().AsNoTracking().SingleOrDefaultAsync(x => x.Id == active.UserId, ct);
            if (u is { IsActive: true } && await Memberships.RoleOf(db, u.Id, ct) is not null) return new(u, active.Id, null);
            return new(null, null, Refuse(SlackGuards.NotAuthorised, "Your ReleaseOS account is not an active member of this workspace, so nothing was changed. Ask an administrator."));
        }
        if (links.Any(l => l.Status == "Revoked"))
            return new(null, null, Refuse(SlackGuards.LinkRevoked, "An administrator revoked the link between your Slack user and your ReleaseOS account, so nothing was changed. Ask an administrator to link you again."));

        SlackSecret? secret;
        try { secret = await credentials.GetAsync(c.Id, ct); }
        catch (InvalidOperationException) { secret = null; }
        if (secret is null) return new(null, null, Refuse(SlackGuards.Refused, "ReleaseOS cannot ask Slack who you are right now, so nothing was changed."));
        SlackUserProfile p;
        try { p = await api.GetUserAsync(secret.BotToken, slackUserId, ct); }
        catch (ConnectorException) { return new(null, null, Refuse(SlackGuards.Refused, "ReleaseOS could not ask Slack who you are just now, so nothing was changed. Try again in a minute.")); }
        if (p.IsBot || p.Deleted || string.IsNullOrWhiteSpace(p.Email))
            return new(null, null, Refuse(SlackGuards.UserNotMapped, "Slack did not give ReleaseOS an email address for you, so it cannot tell who you are and nothing was changed. Ask an administrator to link your Slack user in ReleaseOS."));
        var email = p.Email!;
        var user = await Memberships.Members(db).AsNoTracking().FirstOrDefaultAsync(u => u.Email == email && u.IsActive && u.TenantId == c.TenantId, ct);
        if (user is null)
            return new(null, null, Refuse(SlackGuards.UserNotMapped, $"No ReleaseOS member has the email {SlackNames.Safe(email)}, so nothing was changed. Use the same email in both, or ask an administrator to link your Slack user."));
        var linked = await connections.AutoLinkAsync(c.Id, slackUserId, user, email, ct);
        return linked.IsOk ? new(user, linked.Value!.Id, null) : new(null, null, Refuse(SlackGuards.UserNotMapped, "ReleaseOS could not link your Slack user, so nothing was changed."));
    }

    private async Task<ClaimsPrincipal> PrincipalAsync(Users user, CancellationToken ct)
    {
        await using var db = await dbf.CreateDbContextAsync(ct);
        var role = await Memberships.RoleOf(db, user.Id, ct) ?? "";
        return new ClaimsPrincipal(new ClaimsIdentity([new Claim("uid", user.Id), new Claim(ClaimTypes.Role, role)], "slack"));
    }

    // ---- the commands and buttons ----------------------------------------------------------------------------------------------------

    private async Task<SlackOutcome> StatusAsync(Users user, string? text, string? link, CancellationToken ct)
    {
        var arg = (text ?? "").Trim();
        if (arg.StartsWith("status", StringComparison.OrdinalIgnoreCase)) arg = arg[6..].Trim();
        await using var db = await dbf.CreateDbContextAsync(ct);
        return new("Processed", null, await SlackStatusReader.OpenAsync(db, arg, ct), user.Id, null, link);
    }

    /// <summary>A decision that needs words: opens the form (the button press itself changes nothing). The person must hold the role the web app's policy asks for.</summary>
    private async Task<SlackOutcome> OpenFormAsync(SlackRequest r, Users user, string callback, string title, string label, string explain, string? link, CancellationToken ct)
    {
        if (callback == SlackActions.ChangeRejectSubmit && (await CabOff(r, user, link, ct) ?? await Refusal(user, Policies.CabDecide, "record a CAB decision", ct)) is { } no) return no with { LinkId = link };
        if (string.IsNullOrWhiteSpace(r.Value) || string.IsNullOrWhiteSpace(r.TriggerId)) return Refuse(SlackGuards.ActionUnknown, "Slack did not say what to open the form for, so nothing was changed. Press the button again.", user.Id, null, link);
        var secret = await SecretAsync(r.Connection, ct);
        if (secret is null) return Refuse(SlackGuards.Refused, "ReleaseOS cannot reach Slack to open the form, so nothing was changed.", user.Id, null, link);
        try { await api.OpenModalAsync(secret.BotToken, r.TriggerId, Form(callback, title, label, explain, r.Value), ct); }
        catch (ConnectorException ex) { return Refuse(SlackGuards.Refused, "The form could not be opened: " + ex.Message, user.Id, null, link); }
        return new("Processed", null, "Asked for the reason in a form (nothing is recorded until it is sent).", user.Id, null, link);
    }

    public static JsonObject Form(string callback, string title, string label, string explain, string subjectId) => new()
    {
        ["type"] = "modal", ["callback_id"] = callback, ["private_metadata"] = subjectId,
        ["title"] = new JsonObject { ["type"] = "plain_text", ["text"] = SlackNames.Cut(title, 24) },
        ["submit"] = new JsonObject { ["type"] = "plain_text", ["text"] = "Send" },
        ["close"] = new JsonObject { ["type"] = "plain_text", ["text"] = "Cancel" },
        ["blocks"] = new JsonArray(
            new JsonObject { ["type"] = "section", ["text"] = new JsonObject { ["type"] = "mrkdwn", ["text"] = explain } },
            new JsonObject
            {
                ["type"] = "input", ["block_id"] = SlackActions.NoteBlock, ["label"] = new JsonObject { ["type"] = "plain_text", ["text"] = label },
                ["element"] = new JsonObject { ["type"] = "plain_text_input", ["action_id"] = SlackActions.NoteInput, ["multiline"] = true, ["max_length"] = 2000 },
            }),
    };

    private async Task<SlackSecret?> SecretAsync(SlackConnections c, CancellationToken ct)
    {
        try { return await credentials.GetAsync(c.Id, ct); }
        catch (InvalidOperationException) { return null; }
    }

    /// <summary>The web app's CAB routes answer 404 while the CAB module is off; a button for a change is refused the same way, in words.</summary>
    private async Task<SlackOutcome?> CabOff(SlackRequest r, Users user, string? link, CancellationToken ct) =>
        await modules.IsEnabledAsync(r.Connection.WorkspaceId, "cab", ct) ? null : Refuse(SlackGuards.Refused, "The CAB module is not switched on in this workspace, so nothing was changed.", user.Id, null, link);

    private async Task<SlackOutcome?> Refusal(Users user, string policy, string what, CancellationToken ct)
    {
        if ((await auth.AuthorizeAsync(await PrincipalAsync(user, ct), policy)).Succeeded) return null;
        await using var db = await dbf.CreateDbContextAsync(ct);
        var role = await Memberships.RoleOf(db, user.Id, ct);
        return Refuse(SlackGuards.NotAuthorised, $"Your role in this workspace ({role}) cannot {what}, so nothing was changed. Ask someone who can, or do it in ReleaseOS.", user.Id);
    }

    private async Task<SlackOutcome> ApprovalAsync(SlackRequest r, Actor actor, string decision, string? note, bool modal, string? link, CancellationToken ct)
    {
        var id = r.Value;
        if (string.IsNullOrWhiteSpace(id)) return Refuse(SlackGuards.ActionUnknown, "Slack did not say which approval, so nothing was changed.", actor.UserId, null, link);
        var view = await approvals.GetAsync(id, actor.UserId, ct);
        if (view is null) return Refuse("NotFound", "That approval no longer exists, so nothing was changed.", actor.UserId, modal ? "That approval no longer exists." : null, link);
        // the seat is the first one this person may decide now; when there is none, the web app's own reason is what they are told
        var seat = view.Decisions.FirstOrDefault(d => d.CanDecide);
        if (seat is null)
        {
            var why = view.Decisions.Select(d => d.WhyNot).FirstOrDefault(w => w is not null) ?? $"This approval is {view.Status}.";
            return Refuse(ApprovalGuards.NotEligibleApprover, why.TrimEnd('.') + ", so nothing was changed.", actor.UserId, modal ? why : null, link);
        }
        var res = await approvals.DecideAsync(id, new DecideRequest(seat.Id, decision, note), actor, null, ct);
        if (!res.IsOk) return FromFailure(res, actor.UserId, modal, link);
        var v = res.Value!;
        var said = decision == "Approved" ? $"Recorded: you approved the {seat.Label} seat for {SlackNames.Safe(v.TrainTitle)} to {SlackNames.Safe(v.EnvironmentName)}. The approval is {v.Status}." : $"Recorded: you asked for changes on {SlackNames.Safe(v.TrainTitle)} to {SlackNames.Safe(v.EnvironmentName)}.";
        return new("Processed", null, said, actor.UserId, null, link);
    }

    private async Task<SlackOutcome> ChangeAsync(SlackRequest r, Users user, string decision, string? note, bool modal, string? link, CancellationToken ct)
    {
        var actor = new Actor(user.Id);
        if ((await CabOff(r, user, link, ct) ?? await Refusal(user, Policies.CabDecide, "record a CAB decision", ct)) is { } no) return no with { LinkId = link };
        var id = r.Value;
        if (string.IsNullOrWhiteSpace(id)) return Refuse(SlackGuards.ActionUnknown, "Slack did not say which change, so nothing was changed.", user.Id, null, link);
        var res = await changes.DecideAsync(id, new DecisionInput(decision, note), actor, null, ct);
        if (res.IsOk)
        {
            var v = res.Value!;
            return new("Processed", null, $"Recorded: you {(decision == "Approved" ? "approved" : "rejected")} {SlackNames.Safe(v.Key)} {SlackNames.Safe(v.Title)}. The change is {v.Status}.", user.Id, null, link);
        }
        // Approving over a conflict needs a reason: ask for it (the same rule and words as the web app), do not guess one.
        if (!modal && decision == "Approved" && res.Failures.Count > 0 && res.Failures[0].Guard == ChangeConflictGuards.NeedsReason)
        {
            var secret = await SecretAsync(r.Connection, ct);
            if (secret is not null && !string.IsNullOrWhiteSpace(r.TriggerId))
            {
                try
                {
                    await api.OpenModalAsync(secret.BotToken, r.TriggerId, Form(SlackActions.ChangeApproveSubmit, "Approve with a reason", "Why approve despite the conflict", SlackNames.Safe(res.Failures[0].Message), id), ct);
                    return new("Processed", null, "Nothing was approved yet: " + res.Failures[0].Message, user.Id, null, link);
                }
                catch (ConnectorException) { /* fall through to the refusal below: the person is told the reason in words */ }
            }
        }
        return FromFailure(res, user.Id, modal, link);
    }
}
