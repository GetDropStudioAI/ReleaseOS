using System.Security.Claims;
using Microsoft.AspNetCore.DataProtection;
using ReleaseMgmt.Api.Auth;
using ReleaseMgmt.Domain.Common;
using ReleaseMgmt.Domain.Services;
using ReleaseMgmt.Domain.Sync;
using ReleaseMgmt.Infrastructure.Microsoft365;

namespace ReleaseMgmt.Api.Endpoints;

/// <summary>
/// REOS-172 (D61): Microsoft 365 write-back administration (Outlook calendar events and Teams channel posts). Reads are open to every signed-in role; changes are admin (RTE or Release Manager, D14/D32). Nothing here returns a credential.
/// The settings default to OFF: until an administrator connects the Entra app and saves <c>writeEnabled: true</c> (with the targets named) nothing is queued and nothing is sent to Microsoft. The permissions are delegated and minimal; the list
/// is part of the answer so an administrator can compare it with the app registration.
/// </summary>
public static class Microsoft365Endpoints
{
    public sealed record SettingsBody(bool? WriteEnabled, bool? RequireApproval, bool? OutlookEnabled, bool? TeamsEnabled, string? EntraTenantId, string? ClientId, string? CalendarId, string? CalendarLabel, string? TeamId, string? ChannelId, string? ChannelLabel);
    public sealed record SecretBody(string? ClientSecret);
    public sealed record ExchangeBody(string? Code, string? RedirectUri, string? State);
    public sealed record AnnounceBody(string? TrainId, string? Title, string? Text);
    public sealed record ApproveBody(string[]? Ids, string? Target);

    private const string StatePurpose = "ReleaseMgmt.Microsoft365OAuth.State.v1";
    private static Actor ActorOf(ClaimsPrincipal u) => new(u.FindFirstValue("uid") ?? throw new InvalidOperationException("Signed-in user has no uid claim"));
    private static string Ws => WorkspaceScope.Current ?? WorkspaceIds.Default;

    public static void MapMicrosoft365(this RouteGroupBuilder api)
    {
        api.MapGet("/connectors/Microsoft365/writeback", async (Microsoft365Service s, IConfiguration config, CancellationToken ct) =>
            Results.Ok(new
            {
                settings = await s.GetSettingsAsync(ct),
                hostEnabled = Microsoft365Config.HostEnabled(config),
                hasClientSecret = await s.HasClientSecretAsync(ct),
                hasSignIn = await s.HasSignInAsync(ct),
                app = new { permissionType = "delegated", delegatedScopes = Microsoft365Permissions.Delegated, applicationPermissions = Microsoft365Permissions.Application, readsMail = false },
            })).RequireAuthorization(Policies.Read);

        api.MapPut("/connectors/Microsoft365/writeback", async (SettingsBody b, ClaimsPrincipal u, HttpRequest r, Microsoft365Service s, CancellationToken ct) =>
        {
            var existing = (await s.GetSettingsAsync(ct)).Version;
            return (await s.SaveSettingsAsync(new(b.WriteEnabled, b.RequireApproval, b.OutlookEnabled, b.TeamsEnabled, b.EntraTenantId, b.ClientId, b.CalendarId, b.CalendarLabel, b.TeamId, b.ChannelId, b.ChannelLabel),
                ActorOf(u), existing is null ? null : r.IfMatch(), ct)).ToHttp();
        }).RequireAuthorization(Policies.Admin);

        api.MapGet("/microsoft365-items", async (string? status, string? target, Microsoft365Service s, CancellationToken ct) => Results.Ok(await s.ListAsync(status, target, ct))).RequireAuthorization(Policies.Read);
        // A person writes an announcement for the Teams channel. It still waits for approval unless the workspace switched approval off.
        api.MapPost("/microsoft365-items:announce", async (AnnounceBody b, ClaimsPrincipal u, Microsoft365Service s, CancellationToken ct) =>
            (await s.AnnounceAsync(b.TrainId, b.Title, b.Text, ActorOf(u), ct)).ToHttp()).RequireAuthorization(Policies.Admin);
        api.MapPost("/microsoft365-items:approve", async (ApproveBody b, ClaimsPrincipal u, Microsoft365Service s, CancellationToken ct) =>
            (await s.ApproveAsync(b.Ids, b.Target, ActorOf(u), ct)).ToHttp()).RequireAuthorization(Policies.Admin);
        api.MapPost("/microsoft365-items/{id}:retry", async (string id, ClaimsPrincipal u, HttpRequest r, Microsoft365Service s, CancellationToken ct) =>
            (await s.RetryAsync(id, ActorOf(u), r.IfMatch(), ct)).ToHttp()).RequireAuthorization(Policies.Admin);
        // One pass now (queue what changed, send what is approved and due): the same code as the timer.
        api.MapPost("/connectors/Microsoft365/writeback:run", async (Microsoft365Service s, CancellationToken ct) => Results.Ok(await s.RunOnceAsync(ct))).RequireAuthorization(Policies.Admin);

        api.MapPut("/connectors/Microsoft365/writeback/credentials", async (SecretBody b, ClaimsPrincipal u, Microsoft365Service s, CancellationToken ct) =>
            (await s.SetClientSecretAsync(b.ClientSecret, ActorOf(u), ct)).ToHttp()).RequireAuthorization(Policies.Admin);
        // Disconnect: removes the client secret and the saved sign-in and switches write-back off.
        api.MapDelete("/connectors/Microsoft365/writeback/credentials", async (ClaimsPrincipal u, Microsoft365Service s, CancellationToken ct) =>
            (await s.DisconnectAsync(ActorOf(u), ct)).ToHttp()).RequireAuthorization(Policies.Admin);

        // Delegated consent: the administrator is sent to Microsoft with the three scopes, consents (or a Global Administrator grants admin consent for the directory), and comes back with a code. The state is protected (10 minutes) and
        // names the person and the workspace that started it.
        api.MapGet("/connectors/Microsoft365/oauth/authorize", async (string redirectUri, ClaimsPrincipal u, Microsoft365Service s, Microsoft365OAuth oauth, IDataProtectionProvider dp, CancellationToken ct) =>
        {
            var set = await s.GetSettingsAsync(ct);
            if (set.EntraTenantId is null || set.ClientId is null || !await s.HasClientSecretAsync(ct))
                return Results.UnprocessableEntity(new { guard = Microsoft365Guards.OAuthNotConfigured, message = "Save the directory id and the client id, and enter the client secret, before connecting" });
            var state = dp.CreateProtector(StatePurpose).ToTimeLimitedDataProtector().Protect($"{ActorOf(u).UserId}|{Ws}", TimeSpan.FromMinutes(10));
            return Results.Ok(new { url = oauth.AuthorizeUrl(set.EntraTenantId, set.ClientId, redirectUri, state), adminConsentUrl = oauth.AdminConsentUrl(set.EntraTenantId, set.ClientId, redirectUri, state), state, scopes = Microsoft365Permissions.Delegated });
        }).RequireAuthorization(Policies.Admin);

        api.MapPost("/connectors/Microsoft365/oauth:exchange", async (ExchangeBody b, ClaimsPrincipal u, Microsoft365OAuth oauth, Microsoft365Service s, IDataProtectionProvider dp, CancellationToken ct) =>
        {
            var fail = (string m) => ServiceResult<bool>.Fail(new GuardFailure(Microsoft365Guards.OAuthFailed, m)).ToHttp();
            if (string.IsNullOrWhiteSpace(b.Code) || string.IsNullOrWhiteSpace(b.RedirectUri) || string.IsNullOrWhiteSpace(b.State)) return fail("The authorization code, the redirect address and the state are required");
            try
            {
                if (dp.CreateProtector(StatePurpose).ToTimeLimitedDataProtector().Unprotect(b.State) != $"{ActorOf(u).UserId}|{Ws}") return fail("The consent was started by someone else or in another workspace; start it again");
            }
            catch (System.Security.Cryptography.CryptographicException) { return fail("The consent state is invalid or expired; start it again"); }
            var set = await s.GetSettingsAsync(ct);
            if (set.EntraTenantId is null || set.ClientId is null) return fail("Save the directory id and the client id before connecting");
            try
            {
                var granted = await oauth.ExchangeAsync(set.EntraTenantId, set.ClientId, b.Code, b.RedirectUri, outlook: set.OutlookEnabled, teams: set.TeamsEnabled, ct);
                return (await s.RecordConnectedAsync(granted, ActorOf(u), ct)).ToHttp();
            }
            catch (ConnectorException ex) { return fail(ex.Message); }
        }).RequireAuthorization(Policies.Admin);
    }
}
