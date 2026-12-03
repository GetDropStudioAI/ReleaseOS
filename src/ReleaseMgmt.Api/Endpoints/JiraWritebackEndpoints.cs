using System.Security.Claims;
using Microsoft.AspNetCore.DataProtection;
using ReleaseMgmt.Api.Auth;
using ReleaseMgmt.Domain.Services;
using ReleaseMgmt.Domain.Sync;
using ReleaseMgmt.Infrastructure.Sync;

namespace ReleaseMgmt.Api.Endpoints;

/// <summary>
/// REOS-168 (D61): Jira write-back administration. Reads are open to every signed-in role; changes are admin (RTE or Release Manager, D14/D32). Nothing here returns a credential. The settings default to OFF:
/// until an administrator saves <c>writeEnabled: true</c> nothing is queued and nothing is sent to Jira.
/// </summary>
public static class JiraWritebackEndpoints
{
    public sealed record SettingsBody(bool? WriteEnabled, bool? RequireApproval, bool? WriteStatus, bool? WriteFixVersion, bool? WriteComment);
    public sealed record ApproveBody(string[]? Ids, string? TrainId);
    public sealed record ApiTokenBody(string? Email, string? Token);
    public sealed record ExchangeBody(string? Code, string? RedirectUri, string? State, string? SiteUrl);

    private static Actor ActorOf(ClaimsPrincipal u) => new(u.FindFirstValue("uid") ?? throw new InvalidOperationException("Signed-in user has no uid claim"));
    private const string StatePurpose = "ReleaseMgmt.JiraOAuth.State.v1";

    public static void MapJiraWriteback(this RouteGroupBuilder api)
    {
        api.MapGet("/connectors/Jira/writeback", async (JiraWritebackService s, JiraOAuth oauth, IConfiguration config, CancellationToken ct) =>
            Results.Ok(new
            {
                settings = await s.GetSettingsAsync(ct),
                hostEnabled = JiraWritebackConfig.HostEnabled(config),
                authMode = JiraWritebackConfig.AuthMode(config),
                oauthConfigured = oauth.Configured,
                hasWriteCredentials = await s.HasWriteCredentialsAsync(ct),
            })).RequireAuthorization(Policies.Read);

        api.MapPut("/connectors/Jira/writeback", async (SettingsBody b, ClaimsPrincipal u, HttpRequest r, JiraWritebackService s, CancellationToken ct) =>
        {
            var existing = (await s.GetSettingsAsync(ct)).Version;
            return (await s.SaveSettingsAsync(b.WriteEnabled, b.RequireApproval, b.WriteStatus, b.WriteFixVersion, b.WriteComment, ActorOf(u), existing is null ? null : r.IfMatch(), ct)).ToHttp();
        }).RequireAuthorization(Policies.Admin);

        api.MapGet("/jira-writebacks", async (string? trainId, string? status, JiraWritebackService s, CancellationToken ct) => Results.Ok(await s.ListAsync(trainId, status, ct))).RequireAuthorization(Policies.Read);
        api.MapPost("/jira-writebacks:approve", async (ApproveBody b, ClaimsPrincipal u, JiraWritebackService s, CancellationToken ct) =>
            (await s.ApproveAsync(b.Ids, b.TrainId, ActorOf(u), ct)).ToHttp()).RequireAuthorization(Policies.Admin);
        api.MapPost("/jira-writebacks/{id}:retry", async (string id, ClaimsPrincipal u, HttpRequest r, JiraWritebackService s, CancellationToken ct) =>
            (await s.RetryAsync(id, ActorOf(u), r.IfMatch(), ct)).ToHttp()).RequireAuthorization(Policies.Admin);
        // One pass now (queue what changed, send what is approved and due): the same code as the timer.
        api.MapPost("/connectors/Jira/writeback:run", async (JiraWritebackService s, CancellationToken ct) => Results.Ok(await s.RunOnceAsync(ct))).RequireAuthorization(Policies.Admin);

        api.MapPut("/connectors/Jira/writeback/credentials", async (ApiTokenBody b, ClaimsPrincipal u, JiraWritebackService s, CancellationToken ct) =>
            (await s.SetApiTokenAsync(b.Email, b.Token, ActorOf(u), ct)).ToHttp()).RequireAuthorization(Policies.Admin);
        api.MapDelete("/connectors/Jira/writeback/credentials", async (ClaimsPrincipal u, JiraWritebackService s, CancellationToken ct) =>
            (await s.ClearWriteCredentialsAsync(ActorOf(u), ct)).ToHttp()).RequireAuthorization(Policies.Admin);

        // OAuth 2.0 (3LO): the administrator is sent to Atlassian, consents, and comes back with a code. The state is protected (10 minutes) and names the person who started it.
        api.MapGet("/connectors/Jira/oauth/authorize", (string redirectUri, ClaimsPrincipal u, JiraOAuth oauth, IDataProtectionProvider dp, TimeProvider time) =>
        {
            if (!oauth.Configured) return Results.UnprocessableEntity(new { guard = JiraWritebackGuards.OAuthNotConfigured, message = "Jira OAuth is not configured: set Connectors:Jira:Writeback:ClientId and ClientSecret" });
            var state = dp.CreateProtector(StatePurpose).ToTimeLimitedDataProtector().Protect(ActorOf(u).UserId, TimeSpan.FromMinutes(10));
            return Results.Ok(new { url = oauth.AuthorizeUrl(redirectUri, state), state });
        }).RequireAuthorization(Policies.Admin);

        api.MapPost("/connectors/Jira/oauth:exchange", async (ExchangeBody b, ClaimsPrincipal u, JiraOAuth oauth, JiraWritebackService s, IDataProtectionProvider dp, CancellationToken ct) =>
        {
            var fail = (string m) => ServiceResult<bool>.Fail(new GuardFailure(JiraWritebackGuards.OAuthFailed, m)).ToHttp();
            if (string.IsNullOrWhiteSpace(b.Code) || string.IsNullOrWhiteSpace(b.RedirectUri) || string.IsNullOrWhiteSpace(b.State)) return fail("The authorization code, the redirect address and the state are required");
            try
            {
                if (dp.CreateProtector(StatePurpose).ToTimeLimitedDataProtector().Unprotect(b.State) != ActorOf(u).UserId) return fail("The consent was started by someone else; start it again");
            }
            catch (System.Security.Cryptography.CryptographicException) { return fail("The consent state is invalid or expired; start it again"); }
            try
            {
                var cloudId = await oauth.ExchangeAsync(b.Code, b.RedirectUri, b.SiteUrl, ct);
                return (await s.RecordOAuthConnectedAsync(cloudId, ActorOf(u), ct)).ToHttp();
            }
            catch (ConnectorException ex) { return fail(ex.Message); }
        }).RequireAuthorization(Policies.Admin);
    }
}
