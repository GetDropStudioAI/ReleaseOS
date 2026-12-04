using System.Security.Claims;
using ReleaseMgmt.Api.Auth;
using ReleaseMgmt.Domain.Services;
using ReleaseMgmt.Domain.Sync;
using ReleaseMgmt.Infrastructure.GitHub;

namespace ReleaseMgmt.Api.Endpoints;

/// <summary>
/// REOS-170 (D61): the read-only GitHub App. Reading is open to every signed-in role; the App's key, installations and linked repositories are administration (RTE or Release Manager, D14/D32); building a release's manifest
/// is planning (the same two roles). Nothing here returns the private key, an installation token or a webhook secret, and nothing writes to GitHub. The App's webhook is an ordinary inbound GitHub receiver
/// (<c>POST /api/inbound/v1/{id}</c>, docs/WEBHOOKS.md): pull_request, push and release events are recorded for linked repositories.
/// </summary>
public static class GitHubEndpoints
{
    public sealed record KeyBody(long? AppId, string? PrivateKey);
    public sealed record InstallationBody(long? InstallationId);
    public sealed record RepositoryBody(string? InstallationId, string? FullName);
    public sealed record ManifestBody(string? RepositoryId, string? FromTag, string? ToTag);

    private static Actor ActorOf(ClaimsPrincipal u) => new(u.FindFirstValue("uid") ?? throw new InvalidOperationException("Signed-in user has no uid claim"));

    public static void MapGitHub(this RouteGroupBuilder api)
    {
        api.MapGet("/github", async (GitHubAppService s, CancellationToken ct) => Results.Ok(await s.GetStateAsync(ct))).RequireAuthorization(Policies.Read);

        // What an administrator registers the App from: read-only permissions, three events. The webhook address is a GitHub receiver of this workspace (Admin > Inbound webhooks).
        api.MapGet("/github/app-manifest", (string? endpointId, HttpRequest r) =>
        {
            var origin = $"{r.Scheme}://{r.Host}";
            var hook = endpointId is { Length: > 0 and <= 64 } id && id.All(c => char.IsAsciiLetterOrDigit(c) || c == '-') ? $"{origin}/api/inbound/v1/{id}" : $"{origin}/api/inbound/v1/{{endpointId}}";
            return Results.Ok(new { permissions = GitHubAppDefinition.Permissions, events = GitHubAppDefinition.Events, readOnly = true, manifestJson = GitHubAppDefinition.ManifestJson("ReleaseOS release manifest", origin, hook) });
        }).RequireAuthorization(Policies.Admin);

        api.MapPut("/github/app-key", async (KeyBody b, ClaimsPrincipal u, GitHubAppService s, CancellationToken ct) =>
            (await s.SaveAppKeyAsync(b.AppId ?? 0, b.PrivateKey, ActorOf(u), ct)).ToHttp()).RequireAuthorization(Policies.Admin);
        api.MapDelete("/github/app-key", async (ClaimsPrincipal u, GitHubAppService s, CancellationToken ct) => (await s.ClearAppKeyAsync(ActorOf(u), ct)).ToHttp()).RequireAuthorization(Policies.Admin);

        api.MapPost("/github/installations", async (InstallationBody b, ClaimsPrincipal u, GitHubAppService s, CancellationToken ct) =>
            (await s.RegisterInstallationAsync(b.InstallationId ?? 0, ActorOf(u), ct)).ToHttp()).RequireAuthorization(Policies.Admin);
        api.MapPost("/github/installations/{id}:refresh", async (string id, ClaimsPrincipal u, GitHubAppService s, CancellationToken ct) =>
            (await s.RefreshInstallationAsync(id, ActorOf(u), ct)).ToHttp()).RequireAuthorization(Policies.Admin);
        api.MapDelete("/github/installations/{id}", async (string id, ClaimsPrincipal u, HttpRequest r, GitHubAppService s, CancellationToken ct) =>
            (await s.RemoveInstallationAsync(id, ActorOf(u), r.IfMatch(), ct)).ToHttp()).RequireAuthorization(Policies.Admin);

        api.MapPost("/github/repositories", async (RepositoryBody b, ClaimsPrincipal u, GitHubAppService s, CancellationToken ct) =>
            (await s.LinkRepositoryAsync(b.InstallationId ?? "", b.FullName, ActorOf(u), ct)).ToHttp()).RequireAuthorization(Policies.Admin);
        api.MapDelete("/github/repositories/{id}", async (string id, ClaimsPrincipal u, HttpRequest r, GitHubAppService s, CancellationToken ct) =>
            (await s.UnlinkRepositoryAsync(id, ActorOf(u), r.IfMatch(), ct)).ToHttp()).RequireAuthorization(Policies.Admin);
        api.MapPost("/github/repositories/{id}:sync", async (string id, ClaimsPrincipal u, GitHubAppService s, CancellationToken ct) =>
            (await s.SyncRepositoryAsync(id, ActorOf(u), ct)).ToHttp()).RequireAuthorization(Policies.Admin);
        api.MapGet("/github/repositories/{id}/tags", async (string id, GitHubAppService s, CancellationToken ct) =>
            await s.RepositoryExistsAsync(id, ct) ? Results.Ok(await s.ListTagsAsync(id, ct)) : Results.NotFound(new { message = "GitHub repository not found" })).RequireAuthorization(Policies.Read);

        // The manifest of a release: the merged pull requests between two tags. POST builds a new snapshot; GET lists them (?all=true keeps every rebuild, otherwise the newest per repository).
        api.MapGet("/releases/{trainId}/github-manifests", async (string trainId, bool? all, GitHubAppService s, CancellationToken ct) =>
            await s.ReleaseExistsAsync(trainId, ct) ? Results.Ok(await s.ManifestsForReleaseAsync(trainId, all != true, ct)) : Results.NotFound(new { message = "Release not found" })).RequireAuthorization(Policies.Read);
        api.MapPost("/releases/{trainId}/github-manifests", async (string trainId, ManifestBody b, ClaimsPrincipal u, GitHubAppService s, CancellationToken ct) =>
            (await s.BuildManifestAsync(trainId, b.RepositoryId ?? "", b.FromTag, b.ToTag, ActorOf(u), ct)).ToHttp()).RequireAuthorization(Policies.Plan);
    }
}
