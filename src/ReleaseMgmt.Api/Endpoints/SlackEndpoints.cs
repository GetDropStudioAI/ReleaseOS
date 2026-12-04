using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using ReleaseMgmt.Api.Auth;
using ReleaseMgmt.Api.Slack;
using ReleaseMgmt.Domain.Services;
using ReleaseMgmt.Infrastructure.Slack;

namespace ReleaseMgmt.Api.Endpoints;

/// <summary>
/// REOS-173: the Slack app. The receiver (<c>POST /api/slack/v1/{connectionId}/events|commands|interactions</c>) is anonymous on purpose: Slack is the caller, and the request signature (not a cookie, token or key) is its credential; it is
/// outside <c>/api/v1</c>, so no person's role and no API token can reach it. The administration (RTE and Release Manager; a Viewer or Governance Officer gets 403) stores the Slack app's credentials (write-only: nothing returns the bot token or
/// the signing secret), enables, disables and revokes the connection, chooses the two channels and links or unlinks people. Posting an announcement, a release's status or an approval prompt is planning (the same two roles) and needs the
/// channel the person confirmed. Every status change a button can cause goes through the web app's own domain services (see <see cref="SlackActionRunner"/>).
/// </summary>
public static class SlackEndpoints
{
    public sealed record ConnectBody(string? BotToken, string? SigningSecret);
    public sealed record ChannelsBody(string? AnnouncementChannelId, string? AnnouncementChannelName, string? StatusChannelId, string? StatusChannelName);
    public sealed record LinkBody(string? SlackUserId, string? UserId);
    public sealed record MessageBody(string? Kind, string? Text, string? SubjectType, string? SubjectId, string? ConfirmChannelId);

    private static Actor ActorOf(ClaimsPrincipal u) => new(u.FindFirstValue("uid") ?? throw new InvalidOperationException("Signed-in user has no uid claim"));

    public static void MapSlackReceiver(this WebApplication app)
    {
        var options = app.Services.GetRequiredService<SlackOptions>();
        app.MapPost("/api/slack/v1/{connectionId}/{route}", [AllowAnonymous] async (string connectionId, string route, HttpRequest req, SlackReceiver receiver, CancellationToken ct) =>
        {
            if (req.ContentLength > options.MaxBodyBytes) return TooLarge(options);
            using var ms = new MemoryStream();
            var buffer = new byte[16 * 1024];
            int n;
            while ((n = await req.Body.ReadAsync(buffer, ct)) > 0)
            {
                if (ms.Length + n > options.MaxBodyBytes) return TooLarge(options);
                ms.Write(buffer, 0, n);
            }
            var address = req.HttpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown";
            SlackResponse r;
            try { r = await receiver.ReceiveAsync(connectionId, route, name => req.Headers.TryGetValue(name, out var v) && v.Count == 1 ? v[0] : null, ms.ToArray(), address, ct); }
            catch (Exception ex) when (ex is not OperationCanceledException && IsBusy(ex))
            {
                // The database stayed locked past the busy timeout: nothing was recorded; Slack retries events, and a person presses a button again.
                req.HttpContext.RequestServices.GetRequiredService<ILogger<SlackReceiver>>().LogError(ex, "A Slack request for connection {ConnectionId} was refused because the database stayed locked", connectionId);
                r = new(503, new { guard = "SlackBusy", message = "ReleaseOS is busy; try again" }, 1);
            }
            if (r.RetryAfterSeconds is { } s) req.HttpContext.Response.Headers.RetryAfter = s.ToString(System.Globalization.CultureInfo.InvariantCulture);
            return r.Body is null ? Results.Ok() : Results.Json(r.Body, statusCode: r.Status);
        }).WithMetadata(new BodySizeLimit(options.MaxBodyBytes));
    }

    private static bool IsBusy(Exception ex) => ex is Microsoft.Data.Sqlite.SqliteException { SqliteErrorCode: 5 or 6 } || (ex.InnerException is { } inner && IsBusy(inner));

    private static IResult TooLarge(SlackOptions o) =>
        Results.Json(new { guard = RequestBodyLimit.Guard, message = $"The body is larger than the {o.MaxBodyBytes / 1024:N0} KB this receiver accepts" }, statusCode: StatusCodes.Status413PayloadTooLarge);

    public static void MapSlack(this RouteGroupBuilder api)
    {
        // GET /slack -> { hostEnabled, connection?, links[], messages[], events[], requestUrls? }. Never a token or a secret: connection.credentialsStored only says that they are set.
        api.MapGet("/slack", async (HttpRequest r, SlackConnectionService s, CancellationToken ct) =>
        {
            var state = await s.GetStateAsync(ct);
            var origin = $"{r.Scheme}://{r.Host}";
            object? urls = state.Connection is { } c ? new { events = $"{origin}/api/slack/v1/{c.Id}/events", commands = $"{origin}/api/slack/v1/{c.Id}/commands", interactions = $"{origin}/api/slack/v1/{c.Id}/interactions" } : null;
            return Results.Ok(new { state.HostEnabled, state.Connection, state.Links, state.Messages, state.Events, requestUrls = urls, scopes = SlackAppDefinition.BotScopes, commandName = "/releaseos" });
        }).RequireAuthorization(Policies.Admin);

        api.MapPut("/slack/credentials", async (ConnectBody b, ClaimsPrincipal u, SlackConnectionService s, CancellationToken ct) =>
            (await s.ConnectAsync(b.BotToken, b.SigningSecret, ActorOf(u), ct)).ToHttp()).RequireAuthorization(Policies.Admin);
        api.MapPost("/slack/connections/{id}:enable", async (string id, ClaimsPrincipal u, HttpRequest r, SlackConnectionService s, CancellationToken ct) =>
            (await s.EnableAsync(id, ActorOf(u), r.IfMatch(), ct)).ToHttp()).RequireAuthorization(Policies.Admin);
        api.MapPost("/slack/connections/{id}:disable", async (string id, ClaimsPrincipal u, HttpRequest r, SlackConnectionService s, CancellationToken ct) =>
            (await s.DisableAsync(id, ActorOf(u), r.IfMatch(), ct)).ToHttp()).RequireAuthorization(Policies.Admin);
        api.MapDelete("/slack/connections/{id}", async (string id, ClaimsPrincipal u, HttpRequest r, SlackConnectionService s, CancellationToken ct) =>
            (await s.RevokeAsync(id, ActorOf(u), r.IfMatch(), "revoked by an administrator", ct)).ToHttp()).RequireAuthorization(Policies.Admin);
        api.MapPut("/slack/connections/{id}/channels", async (string id, ChannelsBody b, ClaimsPrincipal u, HttpRequest r, SlackConnectionService s, CancellationToken ct) =>
            (await s.SetChannelsAsync(id, new(b.AnnouncementChannelId, b.AnnouncementChannelName, b.StatusChannelId, b.StatusChannelName), ActorOf(u), r.IfMatch(), ct)).ToHttp()).RequireAuthorization(Policies.Admin);
        api.MapPost("/slack/connections/{id}/links", async (string id, LinkBody b, ClaimsPrincipal u, SlackConnectionService s, CancellationToken ct) =>
        {
            var r = await s.LinkAsync(id, b.SlackUserId, b.UserId, ActorOf(u), ct);
            return r.IsOk ? Results.Json(r.Value, statusCode: StatusCodes.Status201Created) : r.ToHttp();
        }).RequireAuthorization(Policies.Admin);
        api.MapPost("/slack/links/{id}:revoke", async (string id, ClaimsPrincipal u, HttpRequest r, SlackConnectionService s, CancellationToken ct) =>
            (await s.RevokeLinkAsync(id, ActorOf(u), r.IfMatch(), ct)).ToHttp()).RequireAuthorization(Policies.Admin);

        // POST /slack/messages { kind: Announcement|Status|ApprovalPrompt, text?, subjectType?, subjectId?, confirmChannelId } -> 201 queued. 422 SlackConfirmationRequired names the channel until confirmChannelId is that channel's id.
        api.MapPost("/slack/messages", async (MessageBody b, ClaimsPrincipal u, SlackMessageService s, CancellationToken ct) =>
        {
            var r = await s.QueueAsync(new(b.Kind, b.Text, b.SubjectType, b.SubjectId, b.ConfirmChannelId), ActorOf(u), ct);
            return r.IsOk ? Results.Json(r.Value, statusCode: StatusCodes.Status201Created) : r.ToHttp();
        }).RequireAuthorization(Policies.Plan);
    }
}
