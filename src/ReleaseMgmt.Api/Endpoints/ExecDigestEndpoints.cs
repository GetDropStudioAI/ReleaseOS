using System.Net;
using System.Security.Claims;
using ReleaseMgmt.Api.Auth;
using ReleaseMgmt.Domain.Services;
using ReleaseMgmt.Infrastructure.Email;
using ReleaseMgmt.Infrastructure.Reminders;

namespace ReleaseMgmt.Api.Endpoints;

/// <summary>
/// REOS-214 (D61): the executive weekly digest. Everything here is RTE and Release Manager (the Admin policy), except the two routes behind the unsubscribe link in each mail, which are anonymous and are
/// protected by the signed token in the link (Data Protection): a forged or edited token is "not valid" and changes nothing. The digest is off until an administrator switches it on; nothing is mailed while email
/// delivery is off, and the answers say so in words (422 EmailOff / PublicUrlMissing).
/// </summary>
public static class ExecDigestEndpoints
{
    public sealed record SettingsBody(string? Scope, int? WeekDay, string? SendTime, string? ZoneId, string? Subject);
    public sealed record EnabledBody(bool? Enabled);
    public sealed record RecipientBody(string? UserId, string? Address);

    private static Actor ActorOf(ClaimsPrincipal u) => new(u.FindFirstValue("uid") ?? throw new InvalidOperationException("Signed-in user has no uid claim"));

    public static void MapExecDigest(this RouteGroupBuilder api)
    {
        api.MapGet("/exec-digest", async (ExecDigestService s, DisplayClock clock, CancellationToken ct) => Results.Ok(await s.GetAsync(clock.Zone.Id, ct))).RequireAuthorization(Policies.Admin);
        api.MapPut("/exec-digest", async (SettingsBody b, ClaimsPrincipal u, HttpRequest r, ExecDigestService s, DisplayClock clock, CancellationToken ct) =>
        {
            var current = (await s.GetAsync(clock.Zone.Id, ct)).Settings;
            return (await s.SaveSettingsAsync(b.Scope, b.WeekDay, b.SendTime, b.ZoneId ?? clock.Zone.Id, b.Subject, ActorOf(u), current.Configured ? r.IfMatch() : null, ct)).ToHttp();
        }).RequireAuthorization(Policies.Admin);
        api.MapPut("/exec-digest/enabled", async (EnabledBody b, ClaimsPrincipal u, HttpRequest r, ExecDigestService s, CancellationToken ct) =>
            b.Enabled is null ? Results.UnprocessableEntity(new { guard = "BadBody", message = "Say whether the digest is on: {\"enabled\": true} or {\"enabled\": false}" })
                : (await s.SetEnabledAsync(b.Enabled.Value, ActorOf(u), r.IfMatch(), ct)).ToHttp()).RequireAuthorization(Policies.Admin);

        api.MapGet("/exec-digest/preview", async (ClaimsPrincipal u, ExecDigestService s, DisplayClock clock, CancellationToken ct) => (await s.PreviewAsync(ActorOf(u), clock.Zone.Id, ct)).ToHttp()).RequireAuthorization(Policies.Admin);
        api.MapPost("/exec-digest:send", async (ClaimsPrincipal u, ExecDigestService s, CancellationToken ct) => (await s.SendNowAsync(ActorOf(u), ct)).ToHttp()).RequireAuthorization(Policies.Admin);
        api.MapPost("/exec-digest:test", async (ClaimsPrincipal u, ExecDigestService s, CancellationToken ct) => (await s.SendTestAsync(ActorOf(u), ct)).ToHttp()).RequireAuthorization(Policies.Admin);

        api.MapPost("/exec-digest/recipients", async (RecipientBody b, ClaimsPrincipal u, ExecDigestService s, CancellationToken ct) =>
        {
            var r = await s.AddRecipientAsync(b.UserId, b.Address, ActorOf(u), ct);
            return r.IsOk ? Results.Json(r.Value, statusCode: StatusCodes.Status201Created) : r.ToHttp();
        }).RequireAuthorization(Policies.Admin);
        api.MapDelete("/exec-digest/recipients/{id}", async (string id, ClaimsPrincipal u, HttpRequest r, ExecDigestService s, CancellationToken ct) =>
            (await s.RemoveRecipientAsync(id, ActorOf(u), r.IfMatch(), ct)).ToHttp()).RequireAuthorization(Policies.Admin);

        api.MapGet("/exec-digest/sends", async (int? take, ExecDigestService s, CancellationToken ct) => Results.Ok(new { sends = await s.ListSendsAsync(take ?? 50, ct) })).RequireAuthorization(Policies.Admin);
        api.MapGet("/exec-digest/sends/{id}", async (string id, ExecDigestService s, CancellationToken ct) =>
            await s.GetSendAsync(id, ct) is { } c ? Results.Ok(c) : Results.NotFound(new { message = "Digest send not found" })).RequireAuthorization(Policies.Admin);

        // The link in every digest. GET only shows who it is for and asks (a mail scanner that opens links must not unsubscribe anyone); POST does it.
        api.MapGet("/exec-digest/unsubscribe", async (string? t, ExecDigestService s, CancellationToken ct) =>
        {
            var who = await s.LookUpAsync(t, ct);
            return Page(!who.Found ? Invalid : who.AlreadyUnsubscribed ? Done(who.Name, already: true)
                : $"<h1>Unsubscribe from the executive digest?</h1><p>{WebUtility.HtmlEncode(who.Name)} will no longer get the weekly release status email.</p><form method=\"post\" action=\"{WebUtility.HtmlEncode(ExecDigestService.UnsubscribePath)}\"><input type=\"hidden\" name=\"t\" value=\"{WebUtility.HtmlEncode(t ?? "")}\"><button type=\"submit\">Unsubscribe</button></form>");
        }).AllowAnonymous();
        api.MapPost("/exec-digest/unsubscribe", async (HttpRequest req, ExecDigestService s, CancellationToken ct) =>
        {
            var token = req.HasFormContentType ? (await req.ReadFormAsync(ct))["t"].ToString() : req.Query["t"].ToString();
            var who = await s.UnsubscribeAsync(token, ct);
            return Page(who.Found ? Done(who.Name, who.AlreadyUnsubscribed) : Invalid, who.Found ? StatusCodes.Status200OK : StatusCodes.Status400BadRequest);
        }).AllowAnonymous().DisableAntiforgery();
    }

    private const string Invalid = "<h1>This link is not valid</h1><p>It may have been edited or copied wrongly. Use the Unsubscribe link in the email itself, or ask the person who set up the digest to remove you.</p>";
    private static string Done(string name, bool already) => $"<h1>You are unsubscribed</h1><p>{WebUtility.HtmlEncode(name)} {(already ? "was already unsubscribed" : "will no longer get the weekly release status email")}. An administrator can add you again if you ask them to.</p>";

    private static IResult Page(string body, int status = StatusCodes.Status200OK) => Results.Content(
        "<!doctype html><html lang=\"en\"><head><meta charset=\"utf-8\"><meta name=\"viewport\" content=\"width=device-width,initial-scale=1\"><meta name=\"color-scheme\" content=\"light dark\"><meta name=\"robots\" content=\"noindex\"><title>Executive digest · ReleaseOS</title>"
        + "<style>body{font-family:system-ui,-apple-system,'Segoe UI',sans-serif;margin:0;padding:32px 16px;line-height:1.5}main{max-width:32rem;margin:0 auto}h1{font-size:1.4rem}button{font:inherit;padding:8px 16px;cursor:pointer}</style></head><body><main>"
        + body + "</main></body></html>", "text/html; charset=utf-8", System.Text.Encoding.UTF8, status);
}
