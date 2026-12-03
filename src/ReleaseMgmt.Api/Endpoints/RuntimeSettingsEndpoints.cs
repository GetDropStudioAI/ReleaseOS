using System.Security.Claims;
using ReleaseMgmt.Api.Auth;
using ReleaseMgmt.Domain.Services;
using ReleaseMgmt.Infrastructure.Settings;

namespace ReleaseMgmt.Api.Endpoints;

/// <summary>
/// REOS-212: Runtime settings. Everything here is Admin-only (RTE and Release Manager): 403 for every other role. The PDF licence tier and the AI provider are kept in the host settings file; the AI key only in the Data
/// Protection key store, and is write-only: no response, log line, audit row or export ever carries it, a prefix of it or its length. Every change is audited in the same transaction. Deployment configuration
/// (<c>Pdf:QuestPdfLicense</c>, <c>Ai:Provider</c>) wins: 422 RuntimeSetByDeployment.
/// </summary>
public static class RuntimeSettingsEndpoints
{
    public sealed record LicenceBody(string? Tier, bool? ConfirmedEligibility);
    public sealed record ProviderBody(string? Provider);
    public sealed record KeyBody(string? Key);

    public static void MapRuntimeSettings(this RouteGroupBuilder api)
    {
        var g = api.MapGroup("/runtime-settings").RequireAuthorization(Policies.Admin);

        // GET /runtime-settings -> { pdf: { state: NotSet|SetByDeployment|SetHere, tier, readOnly, ready, problem, confirmedBy, confirmedAt, tiers[] }, ai: { provider, providerSource, providerReadOnly, providers[], keyRequired, keyPresent, keyChangedBy, keyChangedAt }, problem }
        g.MapGet("", async (RuntimeSettingsService s, CancellationToken ct) => Results.Ok(await s.GetAsync(ct)));
        // PUT /runtime-settings/pdf-licence { tier, confirmedEligibility: true } -> the view. 422 RuntimeLicenceTier, RuntimeLicenceConfirm, RuntimeSetByDeployment.
        g.MapPut("/pdf-licence", async (LicenceBody b, ClaimsPrincipal u, RuntimeSettingsService s, CancellationToken ct) =>
            await s.SetPdfLicenseAsync(b.Tier, b.ConfirmedEligibility == true, ActorOf(u), ct).ToHttpAsync());
        g.MapPut("/ai-provider", async (ProviderBody b, ClaimsPrincipal u, RuntimeSettingsService s, CancellationToken ct) =>
            await s.SetAiProviderAsync(b.Provider, ActorOf(u), ct).ToHttpAsync());
        // PUT /runtime-settings/ai-key { key } -> the view (no key in it); DELETE -> the view. POST /runtime-settings/ai-key:test -> { outcome: Works|Refused|NoKey|Unreachable, message }
        g.MapPut("/ai-key", async (KeyBody b, ClaimsPrincipal u, RuntimeSettingsService s, CancellationToken ct) => await s.SaveAiKeyAsync(b.Key, ActorOf(u), ct).ToHttpAsync());
        g.MapDelete("/ai-key", async (ClaimsPrincipal u, RuntimeSettingsService s, CancellationToken ct) => await s.ClearAiKeyAsync(ActorOf(u), ct).ToHttpAsync());
        g.MapPost("/ai-key:test", async (ClaimsPrincipal u, RuntimeSettingsService s, CancellationToken ct) => Results.Ok(await s.TestAiAsync(ActorOf(u), ct)));
    }

    private static Actor ActorOf(ClaimsPrincipal u) => new(u.FindFirstValue("uid") ?? throw new InvalidOperationException("Signed-in user has no uid claim"));
}
