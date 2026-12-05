using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using ReleaseMgmt.Api.Auth;
using ReleaseMgmt.Domain.Services;
using ReleaseMgmt.Infrastructure.Billing;

namespace ReleaseMgmt.Api.Endpoints;

public sealed record StartTrialRequest(string? PlanKey);
public sealed record SubscribeRequest(string? PlanKey, string? Interval, int? ExtraBuilderSeats);
public sealed record ChangePlanRequest(string? PlanKey);
public sealed record SeatsRequest(int? ExtraBuilderSeats);
public sealed record BuyCreditPackRequest(string? PackKey, string? WorkspaceId);

/// <summary>
/// REOS-203 (D57): plans, entitlements and billing. The price list is public (prices are published). Everything else is Admin (RTE or Release Manager) and is about the signed-in person's own tenant: no header, query value or body
/// names a tenant. Changes are POST actions with If-Match where a subscription already exists, 422 with <c>{guard, message}</c> when refused (a limit, a declined payment, a downgrade that does not fit), never a bare error.
/// The provider's webhook is anonymous on purpose: its signature is the credential.
/// </summary>
public static class BillingEndpoints
{
    private static Actor Who(ClaimsPrincipal u) => new(u.FindFirstValue("uid") ?? throw new InvalidOperationException("Signed-in user has no uid claim"));

    public static void MapBilling(this RouteGroupBuilder api)
    {
        // GET /billing/prices -> the published price list: plans (limits, features, prices), add-ons, credit packs, trial and grace days. No sign-in.
        api.MapGet("/billing/prices", [AllowAnonymous] (SubscriptionService s) => Results.Ok(s.PriceList()));
        // GET /billing -> the tenant's plan, phase, usage against the limits, plan options (with why one is blocked), add-ons, credit packs and recent invoices
        api.MapGet("/billing", async (SubscriptionService s, CancellationToken ct) => Results.Ok(await s.GetAsync(ct))).RequireAuthorization(Policies.Admin);
        api.MapPost("/billing/trial", async (StartTrialRequest r, ClaimsPrincipal u, SubscriptionService s, CancellationToken ct) => (await s.StartTrialAsync(r.PlanKey, Who(u), ct)).ToHttp()).RequireAuthorization(Policies.Admin);
        api.MapPost("/billing/subscription", async (SubscribeRequest r, ClaimsPrincipal u, HttpRequest h, SubscriptionService s, CancellationToken ct) =>
            (await s.SubscribeAsync(r.PlanKey, r.Interval, r.ExtraBuilderSeats ?? 0, Who(u), h.IfMatch(), ct)).ToHttp()).RequireAuthorization(Policies.Admin);
        api.MapPost("/billing/subscription:change-plan", async (ChangePlanRequest r, ClaimsPrincipal u, HttpRequest h, SubscriptionService s, CancellationToken ct) =>
            (await s.ChangePlanAsync(r.PlanKey, Who(u), h.IfMatch(), ct)).ToHttp()).RequireAuthorization(Policies.Admin);
        api.MapPost("/billing/subscription:cancel", async (ClaimsPrincipal u, HttpRequest h, SubscriptionService s, CancellationToken ct) =>
            (await s.CancelSubscriptionAsync(Who(u), h.IfMatch(), ct)).ToHttp()).RequireAuthorization(Policies.Admin);
        api.MapPut("/billing/seats", async (SeatsRequest r, ClaimsPrincipal u, HttpRequest h, SubscriptionService s, CancellationToken ct) =>
            (await s.SetExtraSeatsAsync(r.ExtraBuilderSeats ?? -1, Who(u), h.IfMatch(), ct)).ToHttp()).RequireAuthorization(Policies.Admin);
        api.MapPost("/billing/add-ons/{moduleKey}:add", async (string moduleKey, ClaimsPrincipal u, SubscriptionService s, CancellationToken ct) => (await s.AddAddOnAsync(moduleKey, Who(u), ct)).ToHttp()).RequireAuthorization(Policies.Admin);
        api.MapPost("/billing/add-ons/{moduleKey}:cancel", async (string moduleKey, ClaimsPrincipal u, SubscriptionService s, CancellationToken ct) => (await s.CancelAddOnAsync(moduleKey, Who(u), ct)).ToHttp()).RequireAuthorization(Policies.Admin);
        api.MapPost("/billing/credit-packs", async (BuyCreditPackRequest r, ClaimsPrincipal u, SubscriptionService s, CancellationToken ct) => (await s.BuyCreditPackAsync(r.PackKey, r.WorkspaceId, Who(u), ct)).ToHttp()).RequireAuthorization(Policies.Admin);
        api.MapPost("/billing:reconcile", async (ClaimsPrincipal u, SubscriptionService s, CancellationToken ct) => (await s.ReconcileAsync(Who(u), ct)).ToHttp()).RequireAuthorization(Policies.Admin);
    }

    public const int MaxEventBytes = 64 * 1024;

    /// <summary>The provider's webhook: <c>POST /api/billing/v1/events</c>, anonymous on purpose. A wrong or missing signature is 401 and records nothing; an event for a subscription this host does not have is 404 and raises an alert.</summary>
    public static void MapBillingReceiver(this WebApplication app)
    {
        app.MapPost("/api/billing/v1/events", [AllowAnonymous] async (HttpRequest req, SubscriptionService s, ReleaseMgmt.Infrastructure.Reminders.SyncAlertWriter alerts, CancellationToken ct) =>
        {
            if (req.ContentLength > MaxEventBytes) return Results.Json(new { guard = "RequestTooLarge", message = "The event is too large" }, statusCode: StatusCodes.Status413PayloadTooLarge);
            using var ms = new MemoryStream();
            var buffer = new byte[16 * 1024]; int n;
            while ((n = await req.Body.ReadAsync(buffer, ct)) > 0)
            {
                if (ms.Length + n > MaxEventBytes) return Results.Json(new { guard = "RequestTooLarge", message = "The event is too large" }, statusCode: StatusCodes.Status413PayloadTooLarge);
                ms.Write(buffer, 0, n);
            }
            var headers = req.Headers.ToDictionary(h => h.Key, h => h.Value.ToString(), StringComparer.OrdinalIgnoreCase);
            var r = await s.ApplyEventAsync(headers, ms.ToArray(), ct);
            if (!r.Verified)
            {
                using (ReleaseMgmt.Domain.Common.WorkspaceScope.HostWide()) await alerts.RaiseAsync("Webhook", "AuthFailed", "billing", "A billing event arrived with a missing or wrong signature and was dropped", ct: ct);
                return Results.Json(new { guard = BillingGuardsHttp.BadSignature, message = "The signature is missing or wrong" }, statusCode: StatusCodes.Status401Unauthorized);
            }
            if (r.UnknownSubscription)
            {
                using (ReleaseMgmt.Domain.Common.WorkspaceScope.HostWide()) await alerts.RaiseAsync("Webhook", "Mismatch", "billing", r.Outcome ?? "A billing event named a subscription this host does not have", ct: ct);
                return Results.Json(new { guard = ReleaseMgmt.Domain.Billing.BillingGuards.Event, message = r.Outcome }, statusCode: StatusCodes.Status404NotFound);
            }
            return Results.Ok(new { status = r.Status, outcome = r.Outcome });
        }).WithMetadata(new ReleaseMgmt.Api.BodySizeLimit(MaxEventBytes));
    }
}

public static class BillingGuardsHttp { public const string BadSignature = "BillingSignatureInvalid"; }
