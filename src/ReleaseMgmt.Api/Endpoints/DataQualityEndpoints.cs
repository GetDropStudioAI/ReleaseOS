using System.Security.Claims;
using ReleaseMgmt.Api.Auth;
using ReleaseMgmt.Domain.Common;
using ReleaseMgmt.Domain.Services;
using ReleaseMgmt.Infrastructure.Services;

namespace ReleaseMgmt.Api.Endpoints;

/// <summary>
/// REOS-218: the Data quality panel. Read-only except mutes. Any signed-in role reads what is about releases, gates, milestones, deployments and the catalogue of their workspace; the connector and
/// inbound-webhook rules (and the rule about links to a connector's issues) are included only for a person who may administer connectors (RTE, Release Manager), because those screens are theirs.
/// Muting and unmuting need the same role (Admin). Exports go through the shared <c>/reports/data-quality.csv|pdf|html</c>.
/// </summary>
public static class DataQualityEndpoints
{
    public sealed record MuteBody(string? FindingKey, string? Reason, int? Days);

    public static bool MayAdminister(ClaimsPrincipal u) => u.IsInRole(Roles.RTE) || u.IsInRole(Roles.ReleaseManager);

    public static void MapDataQuality(this RouteGroupBuilder api)
    {
        // GET /data-quality -> { asOf, rules[], findings[], muted[], notEvaluated[], needsAction, worthALook, mutedCount, muteProblem }
        api.MapGet("/data-quality", async (ClaimsPrincipal u, DataQualityService s, CancellationToken ct) => Results.Ok(await s.GetAsync(MayAdminister(u), ct))).RequireAuthorization(Policies.Read);
        // GET /data-quality/summary -> { asOf, needsAction, worthALook, muted, notEvaluated }: the navigation badge and the Overview panel
        api.MapGet("/data-quality/summary", async (ClaimsPrincipal u, DataQualityService s, CancellationToken ct) => Results.Ok(await s.SummaryAsync(MayAdminister(u), ct))).RequireAuthorization(Policies.Read);
        // POST /data-quality/mutes { findingKey, reason, days? } -> the finding. 422 DataQualityMuteReason, DataQualityMuteDays, DataQualityUnknownFinding, DataQualityAlreadyMuted, DataQualityMuteStorage
        api.MapPost("/data-quality/mutes", async (MuteBody b, ClaimsPrincipal u, DataQualityService s, CancellationToken ct) =>
            await s.MuteAsync(b.FindingKey ?? "", b.Reason, b.Days, MayAdminister(u), ActorOf(u), ct).ToHttpAsync()).RequireAuthorization(Policies.Admin);
        // DELETE /data-quality/mutes?findingKey=... -> 200 true; 404 when there is no active mute for it
        api.MapDelete("/data-quality/mutes", async (string? findingKey, ClaimsPrincipal u, DataQualityService s, CancellationToken ct) =>
            await s.UnmuteAsync(findingKey ?? "", ActorOf(u), ct).ToHttpAsync()).RequireAuthorization(Policies.Admin);
    }

    private static Actor ActorOf(ClaimsPrincipal u) => new(u.FindFirstValue("uid") ?? throw new InvalidOperationException("Signed-in user has no uid claim"));
}
