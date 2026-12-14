using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using ReleaseMgmt.Api.Auth;
using ReleaseMgmt.Domain.Common;
using ReleaseMgmt.Domain.Services;
using ReleaseMgmt.Infrastructure.Offboarding;

namespace ReleaseMgmt.Api.Endpoints;

public sealed record OpenOffboardingRequest(string? Reason);
public sealed record StepRequest(string? Note);
public sealed record DeletionRequest(string? Confirmation, bool? ContinueWithoutExport);
public sealed record HoldRequest(string? Scope, string? Reference, string? Reason);
public sealed record ReleaseHoldRequest(string? Note);

/// <summary>
/// REOS-205: tenant export, deletion and offboarding. Everything is Admin (RTE or Release Manager) and about the signed-in person's own tenant: no header, query value or body names a tenant. There is NO endpoint that deletes: a deletion
/// is a recorded request (typed confirmation, If-Match) that the queue carries out only after the retention period and never under a legal hold. Legal holds are the operator's: placed and released only by an administrator of the default
/// tenant, 403 for anyone else, and a tenant never sees the case a hold is for. 422 with <c>{guard, message}</c> when refused, 409 with the current row on a stale If-Match.
/// </summary>
public static class OffboardingEndpoints
{
    private static Actor Who(ClaimsPrincipal u) => new(u.FindFirstValue("uid") ?? throw new InvalidOperationException("Signed-in user has no uid claim"));
    private static IResult Operator() => Results.Json(new { guard = OffboardingGuards.NotOperator, message = "Legal holds are placed and released by the operator of this installation only" }, statusCode: StatusCodes.Status403Forbidden);
    private static bool IsOperator => TenantScope.Current == TenantIds.Default;

    public static void MapOffboarding(this RouteGroupBuilder api)
    {
        api.MapGet("/offboarding", async (OffboardingService s, CancellationToken ct) => Results.Ok(await s.GetAsync(ct))).RequireAuthorization(Policies.Admin);
        api.MapPost("/offboarding", async (OpenOffboardingRequest r, ClaimsPrincipal u, OffboardingService s, CancellationToken ct) => (await s.OpenAsync(r.Reason, Who(u), ct)).ToHttp()).RequireAuthorization(Policies.Admin);
        api.MapPost("/offboarding/steps/{key}:complete", async (string key, StepRequest r, ClaimsPrincipal u, HttpRequest h, OffboardingService s, CancellationToken ct) =>
            (await s.CompleteStepAsync(key, r.Note, Who(u), h.IfMatch(), ct)).ToHttp()).RequireAuthorization(Policies.Admin);
        api.MapPost("/offboarding:cancel", async (ClaimsPrincipal u, HttpRequest h, OffboardingService s, CancellationToken ct) => (await s.CancelAsync(Who(u), h.IfMatch(), ct)).ToHttp()).RequireAuthorization(Policies.Admin);
        // a RECORDED REQUEST, never a deletion: the queue deletes when the retention period has passed and no legal hold applies
        api.MapPost("/offboarding/deletion-request", async (DeletionRequest r, ClaimsPrincipal u, HttpRequest h, OffboardingService s, CancellationToken ct) =>
            (await s.RequestDeletionAsync(r.Confirmation, r.ContinueWithoutExport ?? false, Who(u), h.IfMatch(), ct)).ToHttp()).RequireAuthorization(Policies.Admin);
        api.MapPost("/offboarding/exports", async (ClaimsPrincipal u, OffboardingService s, CancellationToken ct) =>
        {
            var r = await s.RequestExportAsync(Who(u), ct);
            return r.IsOk ? Results.Json(r.Value, statusCode: StatusCodes.Status202Accepted) : r.ToHttp();
        }).RequireAuthorization(Policies.Admin);
        api.MapGet("/offboarding/exports/{exportId}/file", async (string exportId, ClaimsPrincipal u, HttpContext http, OffboardingService s, CancellationToken ct) =>
        {
            var r = await s.OpenDownloadAsync(exportId, Who(u), ct);
            if (!r.IsOk) return r.ToHttp();
            http.Response.Headers["X-Content-SHA256"] = r.Value.Sha256; http.Response.Headers.CacheControl = "private, no-store";
            return Results.File(r.Value.Path, "application/zip", r.Value.FileName);
        }).RequireAuthorization(Policies.Admin);

        // the operator's legal holds (an administrator of the default tenant)
        api.MapGet("/operator/tenants/{tenantId}/legal-holds", async (string tenantId, OffboardingService s, CancellationToken ct) => !IsOperator ? Operator() : (await s.ListHoldsAsync(tenantId, ct)).ToHttp()).RequireAuthorization(Policies.Admin);
        api.MapPost("/operator/tenants/{tenantId}/legal-holds", async (string tenantId, HoldRequest r, ClaimsPrincipal u, OffboardingService s, CancellationToken ct) =>
            !IsOperator ? Operator() : (await s.PlaceHoldAsync(tenantId, r.Scope, r.Reference, r.Reason, Who(u), ct)).ToHttp()).RequireAuthorization(Policies.Admin);
        api.MapPost("/operator/tenants/{tenantId}/legal-holds/{holdId}:release", async (string tenantId, string holdId, ReleaseHoldRequest r, ClaimsPrincipal u, HttpRequest h, OffboardingService s, CancellationToken ct) =>
            !IsOperator ? Operator() : (await s.ReleaseHoldAsync(tenantId, holdId, r.Note, Who(u), h.IfMatch(), ct)).ToHttp()).RequireAuthorization(Policies.Admin);
    }
}
