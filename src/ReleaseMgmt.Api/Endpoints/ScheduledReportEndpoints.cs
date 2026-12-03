using System.Net;
using System.Security.Claims;
using ReleaseMgmt.Api.Auth;
using ReleaseMgmt.Domain.Services;
using ReleaseMgmt.Infrastructure.Email;
using ReleaseMgmt.Infrastructure.Reminders;

namespace ReleaseMgmt.Api.Endpoints;

/// <summary>
/// REOS-217 (D61): scheduled reports. Everything here is RTE and Release Manager (the Admin policy), except the two routes behind the unsubscribe link in each mail, which are anonymous and are protected by the signed token in the link
/// (Data Protection): a forged or edited token is "not valid" and changes nothing. A schedule is a Draft until its owner switches it on (<c>:activate</c>); nothing is mailed while email delivery is off, and the answers say so in words
/// (422 EmailOff / PublicUrlMissing). A report is built as the schedule's OWNER, so preview, test, send and switch-on are the owner's (422 NotOwner otherwise); <c>:take-over</c> makes the caller the owner. No endpoint PATCHes a status column: a status
/// changes through <c>:activate</c> and <c>:pause</c> only.
/// </summary>
public static class ScheduledReportEndpoints
{
    public sealed record ScheduleBody(string? Name, string? ReportKey, string? Section, string? Format, Dictionary<string, string>? Filters, string? Frequency, int? WeekDay, int? DayOfMonth, string? RunOn, string? SendTime, string? ZoneId, string? Subject);
    public sealed record PauseBody(string? Reason);
    public sealed record RecipientBody(string? UserId, string? Address);

    private static Actor ActorOf(ClaimsPrincipal u) => new(u.FindFirstValue("uid") ?? throw new InvalidOperationException("Signed-in user has no uid claim"));
    private static ScheduledReportInput Input(ScheduleBody b) => new(b.Name, b.ReportKey, b.Section, b.Format, b.Filters, b.Frequency, b.WeekDay, b.DayOfMonth, b.RunOn, b.SendTime, b.ZoneId, b.Subject);

    public static void MapScheduledReports(this RouteGroupBuilder api)
    {
        api.MapGet("/scheduled-reports", async (ClaimsPrincipal u, ScheduledReportService s, CancellationToken ct) => Results.Ok(await s.ListAsync(ActorOf(u), ct))).RequireAuthorization(Policies.Admin);
        api.MapGet("/scheduled-reports/catalog", async (ClaimsPrincipal u, ScheduledReportService s, CancellationToken ct) =>
            Results.Ok((await s.CatalogAsync(ActorOf(u), ct)).Select(r => new { key = r.Key, title = r.Title, module = r.Module, sections = r.Sections.Select(x => new { key = x.Key, title = x.Title }) }))).RequireAuthorization(Policies.Admin);
        api.MapPost("/scheduled-reports", async (ScheduleBody b, ClaimsPrincipal u, ScheduledReportService s, CancellationToken ct) =>
        {
            var r = await s.CreateAsync(Input(b), ActorOf(u), ct);
            return r.IsOk ? Results.Json(r.Value, statusCode: StatusCodes.Status201Created) : r.ToHttp();
        }).RequireAuthorization(Policies.Admin);
        api.MapGet("/scheduled-reports/{id}", async (string id, ClaimsPrincipal u, ScheduledReportService s, CancellationToken ct) =>
            await s.GetAsync(id, ActorOf(u), ct) is { } d ? Results.Ok(d) : Results.NotFound(new { message = "Scheduled report not found" })).RequireAuthorization(Policies.Admin);
        api.MapPut("/scheduled-reports/{id}", async (string id, ScheduleBody b, ClaimsPrincipal u, HttpRequest r, ScheduledReportService s, CancellationToken ct) =>
            (await s.UpdateAsync(id, Input(b), ActorOf(u), r.IfMatch(), ct)).ToHttp()).RequireAuthorization(Policies.Admin);
        api.MapPost("/scheduled-reports/{id}:take-over", async (string id, ClaimsPrincipal u, HttpRequest r, ScheduledReportService s, CancellationToken ct) =>
            (await s.TakeOverAsync(id, ActorOf(u), r.IfMatch(), ct)).ToHttp()).RequireAuthorization(Policies.Admin);
        api.MapPost("/scheduled-reports/{id}:activate", async (string id, ClaimsPrincipal u, HttpRequest r, ScheduledReportService s, CancellationToken ct) =>
            (await s.ActivateAsync(id, ActorOf(u), r.IfMatch(), ct)).ToHttp()).RequireAuthorization(Policies.Admin);
        api.MapPost("/scheduled-reports/{id}:pause", async (string id, PauseBody? b, ClaimsPrincipal u, HttpRequest r, ScheduledReportService s, CancellationToken ct) =>
            (await s.PauseAsync(id, b?.Reason, ActorOf(u), r.IfMatch(), ct)).ToHttp()).RequireAuthorization(Policies.Admin);

        api.MapGet("/scheduled-reports/{id}/preview", async (string id, ClaimsPrincipal u, ScheduledReportService s, CancellationToken ct) => (await s.PreviewAsync(id, ActorOf(u), ct)).ToHttp()).RequireAuthorization(Policies.Admin);
        api.MapPost("/scheduled-reports/{id}:send", async (string id, ClaimsPrincipal u, ScheduledReportService s, CancellationToken ct) => (await s.SendNowAsync(id, ActorOf(u), ct)).ToHttp()).RequireAuthorization(Policies.Admin);
        api.MapPost("/scheduled-reports/{id}:test", async (string id, ClaimsPrincipal u, ScheduledReportService s, CancellationToken ct) => (await s.SendTestAsync(id, ActorOf(u), ct)).ToHttp()).RequireAuthorization(Policies.Admin);

        api.MapPost("/scheduled-reports/{id}/recipients", async (string id, RecipientBody b, ClaimsPrincipal u, ScheduledReportService s, CancellationToken ct) =>
        {
            var r = await s.AddRecipientAsync(id, b.UserId, b.Address, ActorOf(u), ct);
            return r.IsOk ? Results.Json(r.Value, statusCode: StatusCodes.Status201Created) : r.ToHttp();
        }).RequireAuthorization(Policies.Admin);
        api.MapDelete("/scheduled-reports/{id}/recipients/{recipientId}", async (string id, string recipientId, ClaimsPrincipal u, HttpRequest r, ScheduledReportService s, CancellationToken ct) =>
            (await s.RemoveRecipientAsync(id, recipientId, ActorOf(u), r.IfMatch(), ct)).ToHttp()).RequireAuthorization(Policies.Admin);

        api.MapGet("/scheduled-reports/send-log", async (string? scheduleId, int? take, ScheduledReportService s, CancellationToken ct) => Results.Ok(new { sends = await s.ListSendsAsync(scheduleId, take ?? 50, ct) })).RequireAuthorization(Policies.Admin);
        api.MapGet("/scheduled-reports/send-log/{id}", async (string id, ScheduledReportService s, CancellationToken ct) =>
            await s.GetSendAsync(id, ct) is { } c ? Results.Ok(c) : Results.NotFound(new { message = "Send not found" })).RequireAuthorization(Policies.Admin);
        api.MapGet("/scheduled-reports/send-log/{id}/attachment", async (string id, HttpResponse res, ScheduledReportService s, CancellationToken ct) =>
        {
            if (await s.GetAttachmentAsync(id, ct) is not { } a) return Results.NotFound(new { message = "This send has no stored attachment" });
            res.Headers.XContentTypeOptions = "nosniff"; res.Headers.CacheControl = "private, no-store"; res.Headers["X-Content-SHA256"] = a.Sha256;
            return Results.File(a.Bytes, a.ContentType, a.Name);
        }).RequireAuthorization(Policies.Admin);

        // The link in every mail. GET only shows who it is for and asks (a mail scanner that opens links must not unsubscribe anyone); POST does it.
        api.MapGet("/scheduled-reports/unsubscribe", async (string? t, ScheduledReportService s, CancellationToken ct) =>
        {
            var who = await s.LookUpAsync(t, ct);
            return Page(!who.Found ? Invalid : who.AlreadyUnsubscribed ? Done(who, already: true)
                : $"<h1>Unsubscribe from this scheduled report?</h1><p>{WebUtility.HtmlEncode(who.Name)} will no longer get “{WebUtility.HtmlEncode(who.ScheduleName)}” by email.</p><form method=\"post\" action=\"{WebUtility.HtmlEncode(ScheduledReportService.UnsubscribePath)}\"><input type=\"hidden\" name=\"t\" value=\"{WebUtility.HtmlEncode(t ?? "")}\"><button type=\"submit\">Unsubscribe</button></form>");
        }).AllowAnonymous();
        api.MapPost("/scheduled-reports/unsubscribe", async (HttpRequest req, ScheduledReportService s, CancellationToken ct) =>
        {
            var token = req.HasFormContentType ? (await req.ReadFormAsync(ct))["t"].ToString() : req.Query["t"].ToString();
            var who = await s.UnsubscribeAsync(token, ct);
            return Page(who.Found ? Done(who, who.AlreadyUnsubscribed) : Invalid, who.Found ? StatusCodes.Status200OK : StatusCodes.Status400BadRequest);
        }).AllowAnonymous().DisableAntiforgery();
    }

    private const string Invalid = "<h1>This link is not valid</h1><p>It may have been edited or copied wrongly. Use the Unsubscribe link in the email itself, or ask the person who set up the report to remove you.</p>";
    private static string Done(ScheduledReportUnsubscribed who, bool already) => $"<h1>You are unsubscribed</h1><p>{WebUtility.HtmlEncode(who.Name)} {(already ? "was already unsubscribed from" : "will no longer get")} “{WebUtility.HtmlEncode(who.ScheduleName)}” by email. An administrator can add you again if you ask them to.</p>";

    private static IResult Page(string body, int status = StatusCodes.Status200OK) => Results.Content(
        "<!doctype html><html lang=\"en\"><head><meta charset=\"utf-8\"><meta name=\"viewport\" content=\"width=device-width,initial-scale=1\"><meta name=\"color-scheme\" content=\"light dark\"><meta name=\"robots\" content=\"noindex\"><title>Scheduled report · ReleaseOS</title>"
        + "<style>body{font-family:system-ui,-apple-system,'Segoe UI',sans-serif;margin:0;padding:32px 16px;line-height:1.5}main{max-width:32rem;margin:0 auto}h1{font-size:1.4rem}button{font:inherit;padding:8px 16px;cursor:pointer}</style></head><body><main>"
        + body + "</main></body></html>", "text/html; charset=utf-8", System.Text.Encoding.UTF8, status);
}
