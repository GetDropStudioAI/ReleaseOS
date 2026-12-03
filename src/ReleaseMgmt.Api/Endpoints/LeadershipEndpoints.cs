using System.Security.Claims;
using ReleaseMgmt.Api.Auth;
using ReleaseMgmt.Infrastructure.Dashboard;
using ReleaseMgmt.Infrastructure.Reminders;

namespace ReleaseMgmt.Api.Endpoints;

/// <summary>
/// REOS-219: the read-only Leadership page. Every route under <c>/leadership</c> is a GET with the Read policy (any signed-in role: what comes back is limited to the workspaces the reader belongs to).
/// There is no write endpoint: any other method on these paths answers 405 to someone who could write elsewhere (RTE, Release Manager) and 403 to everyone else, so a Viewer's non-GET call is refused by policy.
/// </summary>
public static class LeadershipEndpoints
{
    private static readonly string[] Writes = ["POST", "PUT", "PATCH", "DELETE"];

    public static void MapLeadership(this RouteGroupBuilder api)
    {
        api.MapGet("/leadership", async (string? scope, ClaimsPrincipal u, ExecDashboardService s, DisplayClock clock, CancellationToken ct) =>
            (await s.GetAsync(u.FindFirstValue("uid") ?? throw new InvalidOperationException("Signed-in user has no uid claim"), scope, clock.Zone.Id, ct)).ToHttp()).RequireAuthorization(Policies.Read);

        IResult ReadOnly() => Results.Json(new { guard = "ReadOnly", message = "The Leadership page is read-only: nothing can be created, changed, approved or decided here." }, statusCode: StatusCodes.Status405MethodNotAllowed);
        api.MapMethods("/leadership", Writes, ReadOnly).RequireAuthorization(Policies.Admin);
        api.MapMethods("/leadership/{**rest}", Writes, (string rest) => ReadOnly()).RequireAuthorization(Policies.Admin);
    }
}
