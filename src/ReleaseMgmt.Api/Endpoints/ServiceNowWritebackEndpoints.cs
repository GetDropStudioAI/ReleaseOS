using System.Security.Claims;
using ReleaseMgmt.Api.Auth;
using ReleaseMgmt.Domain.Services;
using ReleaseMgmt.Domain.Sync;
using ReleaseMgmt.Infrastructure.Sync;

namespace ReleaseMgmt.Api.Endpoints;

/// <summary>
/// REOS-169 (D61, D64): ServiceNow write-back administration and the CAB approval input. Reads are open to every signed-in role; changes are admin (RTE or Release Manager, D14/D32). Nothing here returns a credential.
/// The settings default to OFF: until an administrator saves <c>writeEnabled: true</c> (with the change type and model) nothing is queued, sent to or read from ServiceNow. A CAB approval is read-only information for a gate:
/// no route here changes a gate.
/// </summary>
public static class ServiceNowWritebackEndpoints
{
    public sealed record SettingsBody(bool? WriteEnabled, bool? RequireApproval, string? ChangeType, string? ChangeModel, string? StandardTemplateId, string? CabGateName);
    public sealed record RequestBody(string? TrainId);
    public sealed record ApproveBody(string[]? Ids, string? TrainId);
    public sealed record ClientBody(string? ClientId, string? ClientSecret);

    private static Actor ActorOf(ClaimsPrincipal u) => new(u.FindFirstValue("uid") ?? throw new InvalidOperationException("Signed-in user has no uid claim"));

    public static void MapServiceNowWriteback(this RouteGroupBuilder api)
    {
        api.MapGet("/connectors/ServiceNow/writeback", async (ServiceNowWritebackService s, IConfiguration config, CancellationToken ct) =>
            Results.Ok(new
            {
                settings = await s.GetSettingsAsync(ct),
                hostEnabled = ServiceNowWritebackConfig.HostEnabled(config),
                hasWriteCredentials = await s.HasWriteCredentialsAsync(ct),
            })).RequireAuthorization(Policies.Read);

        api.MapPut("/connectors/ServiceNow/writeback", async (SettingsBody b, ClaimsPrincipal u, HttpRequest r, ServiceNowWritebackService s, CancellationToken ct) =>
        {
            var existing = (await s.GetSettingsAsync(ct)).Version;
            return (await s.SaveSettingsAsync(b.WriteEnabled, b.RequireApproval, b.ChangeType, b.ChangeModel, b.StandardTemplateId, b.CabGateName, ActorOf(u), existing is null ? null : r.IfMatch(), ct)).ToHttp();
        }).RequireAuthorization(Policies.Admin);

        api.MapGet("/servicenow-changes", async (string? trainId, string? status, ServiceNowWritebackService s, CancellationToken ct) => Results.Ok(await s.ListAsync(trainId, status, ct))).RequireAuthorization(Policies.Read);
        // A person decides that a release gets a ServiceNow change request (the first write). It still waits for approval unless the workspace switched approval off.
        api.MapPost("/servicenow-changes:request", async (RequestBody b, ClaimsPrincipal u, ServiceNowWritebackService s, CancellationToken ct) =>
            string.IsNullOrWhiteSpace(b.TrainId)
                ? ServiceResult<ServiceNowChangeView>.Fail(new GuardFailure(ServiceNowGuards.ChangeInvalid, "Choose the release")).ToHttp()
                : (await s.RequestAsync(b.TrainId, ActorOf(u), ct)).ToHttp()).RequireAuthorization(Policies.Admin);
        api.MapPost("/servicenow-changes:approve", async (ApproveBody b, ClaimsPrincipal u, ServiceNowWritebackService s, CancellationToken ct) =>
            (await s.ApproveAsync(b.Ids, b.TrainId, ActorOf(u), ct)).ToHttp()).RequireAuthorization(Policies.Admin);
        api.MapPost("/servicenow-changes/{id}:retry", async (string id, ClaimsPrincipal u, HttpRequest r, ServiceNowWritebackService s, CancellationToken ct) =>
            (await s.RetryAsync(id, ActorOf(u), r.IfMatch(), ct)).ToHttp()).RequireAuthorization(Policies.Admin);
        // One pass now (queue what changed, send what is approved and due, read the CAB approvals): the same code as the timer.
        api.MapPost("/connectors/ServiceNow/writeback:run", async (ServiceNowWritebackService s, CancellationToken ct) => Results.Ok(await s.RunOnceAsync(ct))).RequireAuthorization(Policies.Admin);

        api.MapPut("/connectors/ServiceNow/writeback/credentials", async (ClientBody b, ClaimsPrincipal u, ServiceNowWritebackService s, CancellationToken ct) =>
            (await s.SetClientCredentialsAsync(b.ClientId, b.ClientSecret, ActorOf(u), ct)).ToHttp()).RequireAuthorization(Policies.Admin);
        api.MapDelete("/connectors/ServiceNow/writeback/credentials", async (ClaimsPrincipal u, ServiceNowWritebackService s, CancellationToken ct) =>
            (await s.ClearWriteCredentialsAsync(ActorOf(u), ct)).ToHttp()).RequireAuthorization(Policies.Admin);

        // The release's change request, the CAB approval history and the gate input (visible, evidenced; a gate is certified by a person, never by this).
        api.MapGet("/trains/{id}/servicenow", async (string id, ServiceNowWritebackService s, CancellationToken ct) => (await s.GetForTrainAsync(id, ct)).ToHttp()).RequireAuthorization(Policies.Read);
    }
}
