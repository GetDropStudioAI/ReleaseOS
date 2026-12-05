using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using ReleaseMgmt.Api.Auth;
using ReleaseMgmt.Api.GitHubProtection;
using ReleaseMgmt.Domain.Services;
using ReleaseMgmt.Domain.Sync;
using ReleaseMgmt.Infrastructure.GitHub.Protection;

namespace ReleaseMgmt.Api.Endpoints;

/// <summary>
/// REOS-171: ReleaseOS as a GitHub deployment protection rule. The receiver (<c>POST /api/github-protection/v1/{appId}</c>) is anonymous on purpose: GitHub is the caller and the delivery's signature (not a cookie, token or key) is its
/// credential; it is outside <c>/api/v1</c>, so no person's role and no API token can reach it. The administration (RTE and Release Manager; a Viewer or Governance Officer gets 403) stores the App's credentials (write-only: nothing
/// returns the key or the secret), enables, disables and revokes the App, and adds or removes rules. Reading the decisions is open to every signed-in role (they are the audit trail). Every route is behind <c>RequireModule("deployment-gate")</c>:
/// with the module off the route answers 404, as if it did not exist, and so does the receiver. Nothing here certifies a gate or changes a status.
/// </summary>
public static class GitHubProtectionEndpoints
{
    public sealed record ConnectBody(long? AppId, string? PrivateKey, string? WebhookSecret);
    public sealed record RuleBody(string? RepositoryId, string? EnvironmentName, string? GateName);

    private static Actor ActorOf(ClaimsPrincipal u) => new(u.FindFirstValue("uid") ?? throw new InvalidOperationException("Signed-in user has no uid claim"));

    public static void MapGitHubProtectionReceiver(this WebApplication app)
    {
        var options = app.Services.GetRequiredService<GitHubProtectionOptions>();
        app.MapPost("/api/github-protection/v1/{appId}", [AllowAnonymous] async (string appId, HttpRequest req, GitHubProtectionReceiver receiver, CancellationToken ct) =>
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
            GitHubProtectionResponse r;
            try { r = await receiver.ReceiveAsync(appId, name => req.Headers.TryGetValue(name, out var v) && v.Count == 1 ? v[0] : null, ms.ToArray(), address, ct); }
            catch (Exception ex) when (ex is not OperationCanceledException && IsBusy(ex))
            {
                // The database stayed locked past the busy timeout: nothing was recorded. GitHub does not retry a protection request, so the deployment keeps waiting: say 503 so the cause is visible in GitHub's delivery log.
                req.HttpContext.RequestServices.GetRequiredService<ILogger<GitHubProtectionReceiver>>().LogError(ex, "A deployment protection request for App {AppId} was refused because the database stayed locked", appId);
                r = new(503, new { guard = "GitHubProtectionBusy", message = "ReleaseOS is busy; redeliver the request" }, 1);
            }
            if (r.RetryAfterSeconds is { } s) req.HttpContext.Response.Headers.RetryAfter = s.ToString(System.Globalization.CultureInfo.InvariantCulture);
            return Results.Json(r.Body ?? new { status = "ok" }, statusCode: r.Status);
        }).WithMetadata(new BodySizeLimit(options.MaxBodyBytes));
    }

    private static bool IsBusy(Exception ex) => ex is Microsoft.Data.Sqlite.SqliteException { SqliteErrorCode: 5 or 6 } || (ex.InnerException is { } inner && IsBusy(inner));

    private static IResult TooLarge(GitHubProtectionOptions o) =>
        Results.Json(new { guard = RequestBodyLimit.Guard, message = $"The body is larger than the {o.MaxBodyBytes / 1024:N0} KB this receiver accepts" }, statusCode: StatusCodes.Status413PayloadTooLarge);

    public static void MapGitHubProtection(this RouteGroupBuilder api)
    {
        var g = api.MapGroup("/github-protection").RequireModule(ModuleKeys.DeploymentGate);

        // GET /github-protection -> { app?, rules[], decisions[], repositories[], permissions, event, limits[], requestUrl?, appManifest? }. Never a key or a secret: app.credentialsStored only says that they are set.
        api.MapGet("/github-protection", async (HttpRequest r, GitHubProtectionService s, CancellationToken ct) =>
        {
            var state = await s.GetStateAsync(ct);
            var origin = $"{r.Scheme}://{r.Host}";
            var hook = state.App is { } a ? $"{origin}/api/github-protection/v1/{a.Id}" : null;
            return Results.Ok(new { state.App, state.Rules, state.Decisions, state.Repositories, state.Permissions, state.Event, state.Limits, state.MaxRulesPerEnvironment, state.LinkConfigured, requestUrl = hook,
                appManifest = GitHubProtectionDefinition.ManifestJson("ReleaseOS deployment gate", origin, hook ?? $"{origin}/api/github-protection/v1/{{appId}}") });
        }).RequireAuthorization(Policies.Admin).RequireModule(ModuleKeys.DeploymentGate);

        g.MapPut("/credentials", async (ConnectBody b, ClaimsPrincipal u, GitHubProtectionService s, CancellationToken ct) =>
            (await s.ConnectAsync(b.AppId ?? 0, b.PrivateKey, b.WebhookSecret, ActorOf(u), ct)).ToHttp()).RequireAuthorization(Policies.Admin);
        g.MapPost("/apps/{id}:enable", async (string id, ClaimsPrincipal u, HttpRequest r, GitHubProtectionService s, CancellationToken ct) =>
            (await s.EnableAsync(id, ActorOf(u), r.IfMatch(), ct)).ToHttp()).RequireAuthorization(Policies.Admin);
        g.MapPost("/apps/{id}:disable", async (string id, ClaimsPrincipal u, HttpRequest r, GitHubProtectionService s, CancellationToken ct) =>
            (await s.DisableAsync(id, ActorOf(u), r.IfMatch(), ct)).ToHttp()).RequireAuthorization(Policies.Admin);
        g.MapDelete("/apps/{id}", async (string id, ClaimsPrincipal u, HttpRequest r, GitHubProtectionService s, CancellationToken ct) =>
            (await s.RevokeAsync(id, ActorOf(u), r.IfMatch(), "revoked by an administrator", ct)).ToHttp()).RequireAuthorization(Policies.Admin);

        g.MapPost("/rules", async (RuleBody b, ClaimsPrincipal u, GitHubProtectionService s, CancellationToken ct) =>
        {
            var r = await s.AddRuleAsync(b.RepositoryId, b.EnvironmentName, b.GateName, ActorOf(u), ct);
            return r.IsOk ? Results.Json(r.Value, statusCode: StatusCodes.Status201Created) : r.ToHttp();
        }).RequireAuthorization(Policies.Admin);
        g.MapDelete("/rules/{id}", async (string id, ClaimsPrincipal u, HttpRequest r, GitHubProtectionService s, CancellationToken ct) =>
            (await s.RemoveRuleAsync(id, ActorOf(u), r.IfMatch(), ct)).ToHttp()).RequireAuthorization(Policies.Admin);

        // Looks at the held deployments of this workspace now instead of at the next pass (the same pass the worker runs; it only reads gates).
        api.MapPost("/github-protection:check", async (GitHubProtectionDecisionService d, CancellationToken ct) => Results.Ok(await d.RunOnceAsync(ct))).RequireAuthorization(Policies.Admin).RequireModule(ModuleKeys.DeploymentGate);

        // The decisions are the audit trail of what ReleaseOS told GitHub: open to every signed-in role.
        g.MapGet("/decisions", async (GitHubProtectionService s, CancellationToken ct) => Results.Ok((await s.GetStateAsync(ct)).Decisions)).RequireAuthorization(Policies.Read);
    }
}
