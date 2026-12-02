using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using ReleaseMgmt.Api.Auth;
using ReleaseMgmt.Api.Webhooks;
using ReleaseMgmt.Domain.Services;

namespace ReleaseMgmt.Api.Endpoints;

/// <summary>
/// Inbound webhooks (REOS-166, D61). Two surfaces. The receiver, <c>POST /api/inbound/v1/{endpointId}</c>, is anonymous on purpose: the caller is a tool, and the signature (not a cookie, token or key) is its credential; it is
/// outside <c>/api/v1</c> and <c>/api/public/v1</c>, so no person's role and no API token can reach it and it is not part of the public API's contract. The Admin endpoints (RTE and Release Manager; a Viewer or Governance Officer
/// gets 403) make, rename, pause, rotate and delete receivers, read the delivery record and replay a dead letter. The secret is returned once, in the answer to make or rotate; nothing else ever has it.
/// </summary>
public static class InboundWebhookEndpoints
{
    public sealed record CreateBody(string? Name, string? Source);
    public sealed record RenameBody(string? Name);

    private static Actor ActorOf(ClaimsPrincipal u) => new(u.FindFirstValue("uid") ?? throw new InvalidOperationException("Signed-in user has no uid claim"));

    /// <summary>The receiver. Reads at most <c>Webhooks:In:MaxBodyBytes</c> and answers 413 for more, unread beyond the limit.</summary>
    public static void MapInboundReceiver(this WebApplication app)
    {
        var options = app.Services.GetRequiredService<InboundWebhookOptions>();
        app.MapPost("/api/inbound/v1/{endpointId}", [AllowAnonymous] async (string endpointId, HttpRequest req, InboundWebhookReceiver receiver, CancellationToken ct) =>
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
            InboundResponse r;
            try { r = await receiver.ReceiveAsync(endpointId, name => req.Headers.TryGetValue(name, out var v) && v.Count == 1 ? v[0] : null, ms.ToArray(), address, ct); }   // a repeated header is as good as none
            catch (Exception ex) when (ex is not OperationCanceledException && IsBusy(ex))
            {
                // The database stayed locked past the busy timeout (SQLITE_BUSY or SQLITE_LOCKED: a slow disk under a burst). Nothing was recorded, and every apply is idempotent,
                // so the honest answer is the one every sender already handles: 503 with Retry-After, not a bare 500.
                req.HttpContext.RequestServices.GetRequiredService<ILogger<InboundWebhookReceiver>>().LogError(ex, "An inbound webhook for endpoint {EndpointId} was refused because the database stayed locked", endpointId);
                r = new(503, new { guard = "InboundBusy", message = "The receiver is busy; send the event again" }, 1);
            }
            if (r.RetryAfterSeconds is { } s) req.HttpContext.Response.Headers.RetryAfter = s.ToString(System.Globalization.CultureInfo.InvariantCulture);
            return Results.Json(r.Body, statusCode: r.Status);
        }).WithMetadata(new BodySizeLimit(options.MaxBodyBytes));
    }

    private static bool IsBusy(Exception ex) =>
        ex is Microsoft.Data.Sqlite.SqliteException { SqliteErrorCode: 5 or 6 } || (ex.InnerException is { } inner && IsBusy(inner));

    private static IResult TooLarge(InboundWebhookOptions o) =>
        Results.Json(new { guard = RequestBodyLimit.Guard, message = $"The body is larger than the {o.MaxBodyBytes / 1024:N0} KB this receiver accepts" }, statusCode: StatusCodes.Status413PayloadTooLarge);

    public static void MapInboundWebhookAdmin(this RouteGroupBuilder api)
    {
        api.MapGet("/inbound-webhooks", async (InboundWebhookService s, InboundWebhookOptions o, CancellationToken ct) => Results.Ok(new
        {
            sources = InboundSources.All,
            limits = new { maxEndpoints = o.MaxPerWorkspace, maxBodyBytes = o.MaxBodyBytes, replayWindowSeconds = o.ToleranceSeconds, retentionDays = o.RetentionDays, deadLetterRetentionDays = o.DeadLetterRetentionDays },
            endpoints = await s.ListAsync(ct),
        })).RequireAuthorization(Policies.Admin);
        api.MapPost("/inbound-webhooks", async (CreateBody b, ClaimsPrincipal u, InboundWebhookService s, CancellationToken ct) =>
        {
            var r = await s.CreateAsync(b.Name, b.Source, ActorOf(u), ct);
            return r.IsOk ? Results.Json(r.Value, statusCode: StatusCodes.Status201Created) : r.ToHttp();
        }).RequireAuthorization(Policies.Admin);
        api.MapPut("/inbound-webhooks/{id}", async (string id, RenameBody b, ClaimsPrincipal u, HttpRequest req, InboundWebhookService s, CancellationToken ct) =>
            (await s.RenameAsync(id, b.Name, ActorOf(u), req.IfMatch(), ct)).ToHttp()).RequireAuthorization(Policies.Admin);
        api.MapPost("/inbound-webhooks/{id}:pause", async (string id, ClaimsPrincipal u, HttpRequest req, InboundWebhookService s, CancellationToken ct) =>
            (await s.PauseAsync(id, ActorOf(u), req.IfMatch(), ct)).ToHttp()).RequireAuthorization(Policies.Admin);
        api.MapPost("/inbound-webhooks/{id}:resume", async (string id, ClaimsPrincipal u, HttpRequest req, InboundWebhookService s, CancellationToken ct) =>
            (await s.ResumeAsync(id, ActorOf(u), req.IfMatch(), ct)).ToHttp()).RequireAuthorization(Policies.Admin);
        api.MapPost("/inbound-webhooks/{id}:rotate-secret", async (string id, ClaimsPrincipal u, HttpRequest req, InboundWebhookService s, CancellationToken ct) =>
            (await s.RotateSecretAsync(id, ActorOf(u), req.IfMatch(), ct)).ToHttp()).RequireAuthorization(Policies.Admin);
        api.MapDelete("/inbound-webhooks/{id}", async (string id, ClaimsPrincipal u, HttpRequest req, InboundWebhookService s, CancellationToken ct) =>
            (await s.DeleteAsync(id, ActorOf(u), req.IfMatch(), ct)).ToHttp()).RequireAuthorization(Policies.Admin);
        api.MapGet("/inbound-webhooks/deliveries", async (string? endpointId, string? status, int? take, InboundWebhookService s, CancellationToken ct) =>
            Results.Ok(new { deliveries = await s.ListDeliveriesAsync(endpointId, status, take ?? 100, ct) })).RequireAuthorization(Policies.Admin);
        api.MapGet("/inbound-webhooks/deliveries/{id}", async (string id, InboundWebhookService s, CancellationToken ct) =>
            await s.GetDeliveryAsync(id, ct) is { } d ? Results.Ok(d) : Results.NotFound(new { message = "Inbound webhook delivery not found" })).RequireAuthorization(Policies.Admin);
        api.MapPost("/inbound-webhooks/deliveries/{id}:replay", async (string id, ClaimsPrincipal u, InboundWebhookReceiver r, CancellationToken ct) =>
            (await r.ReplayAsync(id, ActorOf(u), ct)).ToHttp()).RequireAuthorization(Policies.Admin);
    }
}
