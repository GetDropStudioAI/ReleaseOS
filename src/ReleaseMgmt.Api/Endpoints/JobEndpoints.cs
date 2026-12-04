using System.Security.Claims;
using ReleaseMgmt.Api.Auth;
using ReleaseMgmt.Domain.Services;
using ReleaseMgmt.Infrastructure.JobQueue;

namespace ReleaseMgmt.Api.Endpoints;

/// <summary>
/// REOS-201: the operations screen's calls for the durable job queue (Admin: RTE or Release Manager). Everything is the signed-in person's own tenant (the server's session; no header, query value or cookie names one).
/// A job's payload is never returned. Requeue and discard are separate calls, versioned (If-Match) and audited; the screen asks for confirmation first.
/// </summary>
public static class JobEndpoints
{
    private static Actor ActorOf(ClaimsPrincipal u) => new(u.FindFirstValue("uid") ?? throw new InvalidOperationException("Signed-in user has no uid claim"));

    public static void MapJobs(this RouteGroupBuilder api)
    {
        api.MapGet("/jobs/summary", async (JobQueueService s, CancellationToken ct) => Results.Ok(await s.SummaryAsync(ct))).RequireAuthorization(Policies.Admin);
        api.MapGet("/jobs", async (string? status, string? type, int? limit, JobQueueService s, CancellationToken ct) =>
        {
            if (status is not null && status is not ("Queued" or "Running" or "Retrying" or "Done" or "DeadLetter" or "Discarded"))
                return Results.Json(new { guard = "JobStatus", message = "status must be Queued, Running, Retrying, Done, DeadLetter or Discarded" }, statusCode: StatusCodes.Status422UnprocessableEntity);
            return Results.Ok(await s.ListAsync(status, type, limit, ct));
        }).RequireAuthorization(Policies.Admin);
        api.MapPost("/jobs/{id}:requeue", async (string id, ClaimsPrincipal u, HttpRequest r, JobQueueService s, CancellationToken ct) => (await s.RequeueAsync(id, ActorOf(u), r.IfMatch(), ct)).ToHttp()).RequireAuthorization(Policies.Admin);
        api.MapPost("/jobs/{id}:discard", async (string id, ClaimsPrincipal u, HttpRequest r, JobQueueService s, CancellationToken ct) => (await s.DiscardAsync(id, ActorOf(u), r.IfMatch(), ct)).ToHttp()).RequireAuthorization(Policies.Admin);
    }
}
