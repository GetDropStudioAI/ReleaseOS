using System.Globalization;
using System.Security.Claims;
using Microsoft.EntityFrameworkCore;
using ReleaseMgmt.Api.Auth;
using ReleaseMgmt.Api.Realtime;
using ReleaseMgmt.Domain.Services;
using ReleaseMgmt.Domain.Entities;
using ReleaseMgmt.Infrastructure.Exports;
using ReleaseMgmt.Infrastructure.Persistence;
using ReleaseMgmt.Infrastructure.Services;

namespace ReleaseMgmt.Api.Endpoints;

/// <summary>
/// REOS-175 and REOS-177 (D56, D63): the CAB module's API, all under <c>/cab</c> and behind <c>RequireModule("cab")</c>: while the module is off in the caller's workspace every route answers
/// 404 (after authorisation, so a caller who may not use it still gets 401 or 403). Status changes are actions (<c>:submit</c>, <c>:approve</c> does not exist: a decision is recorded with
/// <c>POST /cab/changes/{id}/decisions</c>), never a PATCH of a status. Writes carry If-Match; 409 returns the current row. Refusals are 422 <c>{guard, message}</c>.
/// </summary>
public static class CabEndpoints
{
    public sealed record DecisionBody(string? Decision, string? Rationale, string? MeetingId, bool Retroactive = false);
    public sealed record MeetingBody(string? Title, DateTime StartsAt, DateTime EndsAt, string? ChairUserId, string? Location, IReadOnlyList<string>? AttendeeUserIds = null, string? Repeat = null, int? Occurrences = null);
    public sealed record MeetingPatchBody(string? Title, DateTime? StartsAt, DateTime? EndsAt, string? ChairUserId, string? Location, string? Minutes, bool ClearLocation = false, bool ClearMinutes = false);
    public sealed record AgendaBody(string? ChangeRequestId, string? Notes);
    public sealed record AgendaPatchBody(string? Notes, int? SequenceOrder);
    public sealed record AgendaMoveBody(int Position);
    public sealed record InviteBody(string? UserId, string? Role);
    public sealed record AttendanceBody(string? Attendance);
    public sealed record RespondBody(string? Response, bool ApplyToSeries = false);

    private static DateTime? Instant(string? s) => DateTime.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var t) ? t : null;

    private static Actor ActorOf(ClaimsPrincipal u) => new(u.FindFirstValue("uid") ?? throw new InvalidOperationException("Signed-in user has no uid claim"));

    public static void MapCab(this RouteGroupBuilder api)
    {
        var cab = api.MapGroup("/cab").RequireModule(ModuleKeys.Cab);

        // GET /cab/risk-rules -> { rules: [{ rule, label, points, description }], levelRule, thresholds: { nearFreezeHours, largeScopeProducts, priorFailureLookbackDays } } (REOS-176: the visible rule set)
        cab.MapGet("/risk-rules", (ChangeRiskOptions o) => Results.Ok(ChangeRiskRules.Catalogue(o))).RequireAuthorization(Policies.Read);

        // ---- change requests ----
        // GET /cab/changes?status=&type=&releaseId= -> [ChangeView]
        cab.MapGet("/changes", async (string? status, string? type, string? releaseId, ChangeRequestService s, CancellationToken ct) => Results.Ok(await s.ListAsync(status, type, releaseId, ct))).RequireAuthorization(Policies.Read);
        cab.MapGet("/changes/{id}", async (string id, ChangeRequestService s, CancellationToken ct) => await s.GetAsync(id, ct) is { } c ? Results.Ok(c) : Results.NotFound(new { message = "change request not found" })).RequireAuthorization(Policies.Read);
        cab.MapPost("/changes", (NewChange b, ClaimsPrincipal u, ChangeRequestService s, CancellationToken ct) => s.CreateAsync(b, ActorOf(u), ct).ToHttpAsync()).RequireAuthorization(Policies.Plan);
        cab.MapPatch("/changes/{id}", (string id, ChangePatch b, ClaimsPrincipal u, HttpRequest r, ChangeRequestService s, CancellationToken ct) => s.UpdateAsync(id, b, ActorOf(u), r.IfMatch(), ct).ToHttpAsync()).RequireAuthorization(Policies.Plan);
        cab.MapPost("/changes/{id}:submit", (string id, ClaimsPrincipal u, HttpRequest r, ChangeRequestService s, CancellationToken ct) => s.SubmitAsync(id, ActorOf(u), r.IfMatch(), ct).ToHttpAsync()).RequireAuthorization(Policies.Plan);
        cab.MapPost("/changes/{id}:cancel", (string id, ClaimsPrincipal u, HttpRequest r, ChangeRequestService s, CancellationToken ct) => s.CancelAsync(id, ActorOf(u), r.IfMatch(), ct).ToHttpAsync()).RequireAuthorization(Policies.Plan);
        cab.MapPost("/changes/{id}:implement", (string id, ClaimsPrincipal u, HttpRequest r, ChangeRequestService s, CancellationToken ct) => s.ImplementAsync(id, ActorOf(u), r.IfMatch(), ct).ToHttpAsync()).RequireAuthorization(Policies.Plan);
        cab.MapPost("/changes/{id}:close", (string id, ClaimsPrincipal u, HttpRequest r, ChangeRequestService s, CancellationToken ct) => s.CloseAsync(id, ActorOf(u), r.IfMatch(), ct).ToHttpAsync()).RequireAuthorization(Policies.Plan);
        // POST /cab/changes/{id}/decisions { decision: Approved|Rejected|Deferred, rationale, meetingId?, retroactive? } -> ChangeView. 422 ChangeSelfApproval, ChangeChairSoleApprover (REOS-177).
        cab.MapPost("/changes/{id}/decisions", (string id, DecisionBody b, ClaimsPrincipal u, HttpRequest r, ChangeRequestService s, CancellationToken ct) =>
            s.DecideAsync(id, new(b.Decision, b.Rationale, b.MeetingId, b.Retroactive), ActorOf(u), r.IfMatch(), ct).ToHttpAsync()).RequireAuthorization(Policies.CabDecide);

        // ---- meetings ----
        cab.MapGet("/meetings", async (string? status, CabService s, CancellationToken ct) => Results.Ok(await s.ListAsync(status, ct))).RequireAuthorization(Policies.Read);
        cab.MapGet("/meetings/{id}", async (string id, CabService s, CancellationToken ct) => await s.GetAsync(id, ct) is { } m ? Results.Ok(m) : Results.NotFound(new { message = "meeting not found" })).RequireAuthorization(Policies.Read);
        // POST /cab/meetings { title, startsAt, endsAt, chairUserId?, location?, attendeeUserIds?: [], repeat?: Weekly|Every2Weeks|Every4Weeks, occurrences?: 4|8|12|26 } -> CabMeetingView (REOS-178). Everyone on the roll but the writer is invited
        // (inbox, and email when it is on). With a repeat the response is the first meeting and carries "series" (every meeting, and which a holiday or weekend moved).
        cab.MapPost("/meetings", (MeetingBody b, ClaimsPrincipal u, CabService s, CancellationToken ct) => s.CreateAsync(new(b.Title, b.StartsAt, b.EndsAt, b.ChairUserId, b.Location, b.AttendeeUserIds, b.Repeat, b.Occurrences), ActorOf(u), ct).ToHttpAsync()).RequireAuthorization(Policies.Plan);
        // GET /cab/meetings/proposals?startsAt=&endsAt=&repeat=&occurrences= -> { pattern, count, slots: [{ index, startsAt, endsAt, movedFrom, movedBecause }], holidays: [{ day, name }] } (REOS-178): where the meetings would land, with the workspace holidays respected. Writes nothing.
        cab.MapGet("/meetings/proposals", async (string? startsAt, string? endsAt, string? repeat, int? occurrences, CabService s, CancellationToken ct) =>
            Instant(startsAt) is { } a && Instant(endsAt) is { } b ? (await s.ProposeAsync(a, b, repeat, occurrences, ct)).ToHttp()
                : Results.Json(new { guard = CabGuards.CabMeetingInvalid, message = "startsAt and endsAt are instants like 2026-12-01T15:00:00Z" }, statusCode: StatusCodes.Status422UnprocessableEntity)).RequireAuthorization(Policies.Read);
        cab.MapPatch("/meetings/{id}", (string id, MeetingPatchBody b, ClaimsPrincipal u, HttpRequest r, CabService s, CancellationToken ct) =>
            s.UpdateAsync(id, new(b.Title, b.StartsAt, b.EndsAt, b.ChairUserId, b.Location, b.Minutes, b.ClearLocation, b.ClearMinutes), ActorOf(u), r.IfMatch(), ct).ToHttpAsync()).RequireAuthorization(Policies.Plan);
        // POST /cab/meetings/{id}:respond { response: Accepted|Declined|Tentative, applyToSeries? } -> the caller's attendee row (REOS-178). Only a person on the roll answers, and only for themselves; 422 CabNotInvited, CabMeetingClosed, CabResponseInvalid. If-Match is the attendee row's version.
        cab.MapPost("/meetings/{id}:respond", (string id, RespondBody b, ClaimsPrincipal u, HttpRequest r, CabService s, CancellationToken ct) =>
            s.RespondAsync(id, b.Response ?? "", b.ApplyToSeries, ActorOf(u), r.IfMatch(), ct).ToHttpAsync()).RequireAuthorization(Policies.Read);
        cab.MapPost("/meetings/{id}:start", (string id, ClaimsPrincipal u, HttpRequest r, CabService s, CancellationToken ct) => s.StartAsync(id, ActorOf(u), r.IfMatch(), ct).ToHttpAsync()).RequireAuthorization(Policies.Plan);
        cab.MapPost("/meetings/{id}:complete", (string id, ClaimsPrincipal u, HttpRequest r, CabService s, CancellationToken ct) => s.CompleteAsync(id, ActorOf(u), r.IfMatch(), ct).ToHttpAsync()).RequireAuthorization(Policies.Plan);
        cab.MapPost("/meetings/{id}:cancel", (string id, ClaimsPrincipal u, HttpRequest r, CabService s, CancellationToken ct) => s.CancelAsync(id, ActorOf(u), r.IfMatch(), ct).ToHttpAsync()).RequireAuthorization(Policies.Plan);

        // GET /cab/meetings/{id}/minutes.pdf -> application/pdf (REOS-181): the minutes of one meeting: attendees, agenda items, decisions with their rationale, notes, conflicts and the written minutes, times in UTC with the display zone beside them (D51).
        // Rendered in the request, read-only, X-Content-SHA256 over the bytes. 404 for another workspace's meeting or while the module is off; 422 ExportLicence when the PDF licence is not set (the same readable refusal as the train PDFs).
        cab.MapGet("/meetings/{id}/minutes.pdf", async (string id, HttpContext http, TimeProvider time, CabMinutesBuilder builder, IDbContextFactory<ReleaseDbContext> dbf, CancellationToken ct) =>
        {
            var uid = http.User.FindFirstValue("uid");
            string by, workspace;
            await using (var db = await dbf.CreateDbContextAsync(ct))
            {
                by = uid is null ? "unknown" : await db.Set<Users>().AsNoTracking().Where(u => u.Id == uid).Select(u => u.DisplayName).SingleOrDefaultAsync(ct) ?? uid;
                workspace = await ReleaseFacts.WorkspaceNameAsync(db, ct) ?? "";
            }
            var t = time.GetUtcNow().UtcDateTime;
            var now = new DateTime(t.Ticks - t.Ticks % TimeSpan.TicksPerSecond, DateTimeKind.Utc);
            if (await builder.BuildAsync(id, workspace, now, by, ct) is not { } report) return Results.NotFound(new { message = "meeting not found" });
            byte[] pdf;
            try { pdf = builder.Render(report); }
            catch (ExportConfigException ex) { return Results.Json(new { guard = ExportGuards.Licence, message = ex.Message }, statusCode: StatusCodes.Status422UnprocessableEntity); }
            http.Response.Headers.CacheControl = "private, no-store";
            http.Response.Headers.XContentTypeOptions = "nosniff";
            http.Response.Headers["X-Content-SHA256"] = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(pdf));
            return Results.File(pdf, "application/pdf", $"cab-minutes-{ExportSupport.SafeFileStem(report.Title)}-{report.StartsAt:yyyy-MM-dd}.pdf");
        }).RequireAuthorization(Policies.Read);

        // GET /cab/meetings/{id}/presence -> { userIds: [...] } the meeting's invitees (and the chair) who have a live connection open in this workspace right now (REOS-179). Changes are pushed as CabPresence.
        cab.MapGet("/meetings/{id}/presence", async (string id, HttpContext http, CabService s, HubConnections hubs, CancellationToken ct) =>
        {
            if (await s.GetAsync(id, ct) is not { } m) return Results.NotFound(new { message = "meeting not found" });
            var ws = http.User.FindFirstValue(WorkspaceResolution.Claim);
            var connected = hubs.Snapshot().Where(e => e.UserId is not null && e.WorkspaceId == ws).Select(e => e.UserId!).ToHashSet();
            return Results.Ok(new { userIds = m.Attendees.Select(a => a.Person.Id).Where(connected.Contains).ToList() });
        }).RequireAuthorization(Policies.Read);

        // agenda: add and remove carry the meeting's version; editing an item carries the item's
        cab.MapPost("/meetings/{id}/agenda", (string id, AgendaBody b, ClaimsPrincipal u, HttpRequest r, CabService s, CancellationToken ct) =>
            s.AddAgendaItemAsync(id, b.ChangeRequestId ?? "", b.Notes, ActorOf(u), r.IfMatch(), ct).ToHttpAsync()).RequireAuthorization(Policies.Plan);
        cab.MapPatch("/meetings/{id}/agenda/{itemId}", (string id, string itemId, AgendaPatchBody b, ClaimsPrincipal u, HttpRequest r, CabService s, CancellationToken ct) =>
            s.UpdateAgendaItemAsync(id, itemId, b.Notes, b.SequenceOrder, ActorOf(u), r.IfMatch(), ct).ToHttpAsync()).RequireAuthorization(Policies.Plan);
        // POST /cab/meetings/{id}/agenda/{itemId}:move { position } -> the meeting (REOS-179): one item to a position, the rest renumbered in the same transaction; carries the meeting's version
        cab.MapPost("/meetings/{id}/agenda/{itemId}:move", (string id, string itemId, AgendaMoveBody b, ClaimsPrincipal u, HttpRequest r, CabService s, CancellationToken ct) =>
            s.MoveAgendaItemAsync(id, itemId, b.Position, ActorOf(u), r.IfMatch(), ct).ToHttpAsync()).RequireAuthorization(Policies.Plan);
        cab.MapDelete("/meetings/{id}/agenda/{itemId}", (string id, string itemId, ClaimsPrincipal u, HttpRequest r, CabService s, CancellationToken ct) =>
            s.RemoveAgendaItemAsync(id, itemId, ActorOf(u), r.IfMatch(), ct).ToHttpAsync()).RequireAuthorization(Policies.Plan);

        // attendees: invite and remove carry the meeting's version; attendance carries the attendee row's
        cab.MapPost("/meetings/{id}/attendees", (string id, InviteBody b, ClaimsPrincipal u, HttpRequest r, CabService s, CancellationToken ct) =>
            s.InviteAsync(id, b.UserId ?? "", b.Role, ActorOf(u), r.IfMatch(), ct).ToHttpAsync()).RequireAuthorization(Policies.Plan);
        cab.MapPatch("/meetings/{id}/attendees/{userId}", (string id, string userId, AttendanceBody b, ClaimsPrincipal u, HttpRequest r, CabService s, CancellationToken ct) =>
            s.SetAttendanceAsync(id, userId, b.Attendance ?? "", ActorOf(u), r.IfMatch(), ct).ToHttpAsync()).RequireAuthorization(Policies.Plan);
        cab.MapDelete("/meetings/{id}/attendees/{userId}", (string id, string userId, ClaimsPrincipal u, HttpRequest r, CabService s, CancellationToken ct) =>
            s.RemoveAttendeeAsync(id, userId, ActorOf(u), r.IfMatch(), ct).ToHttpAsync()).RequireAuthorization(Policies.Plan);
    }
}
