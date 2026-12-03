using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using ReleaseMgmt.Domain.Services;
using ReleaseMgmt.Domain.Sync;
using ReleaseMgmt.Infrastructure.Services;

namespace ReleaseMgmt.Infrastructure.Webhooks;

/// <summary>What a verified event means for ReleaseOS: nothing (<see cref="InboundIgnored"/>), a body the mapper cannot use (<see cref="InboundInvalid"/>), or the calls to the deployment ingest service (<see cref="InboundDeploymentAction"/>).</summary>
public abstract record InboundMapping;
public sealed record InboundIgnored(string Reason) : InboundMapping;
public sealed record InboundInvalid(string Message) : InboundMapping;
/// <summary>REOS-168: Jira pushed an issue's status; the receiver gives it to <c>JiraInboundSync</c>, which updates the issue's ExternalLinks like a poll would.</summary>
public sealed record InboundJiraIssueStatus(string IssueKey, string Status) : InboundMapping;
/// <summary><see cref="Deployment"/> (when set) goes to <c>DeploymentService.UpsertAsync</c>; <see cref="Events"/> (when any) go to <c>AddEventsAsync</c> for <see cref="EventsFor"/>. Exactly the two calls the ingest API makes (parity).</summary>
public sealed record InboundDeploymentAction(IngestDeployment? Deployment, string? EventsFor, IReadOnlyList<IngestEvent> Events, string Summary) : InboundMapping;

/// <summary>
/// REOS-166 (D61): turns a source's event into the deployment ingest records. Pure: no clock, no database, no I/O, so every mapping is a unit test. It only ever produces <see cref="IngestDeployment"/> and
/// <see cref="IngestEvent"/>, the types of <c>POST /api/v1/ingest/*</c>, so a valid event creates the same records as the ingest API and can never set a status except through <c>DeploymentService</c> (rule 2).
/// The payload each source sends is documented in <c>docs/WEBHOOKS.md</c> (Inbound). GitHub: <c>deployment</c> and <c>deployment_status</c> events. Jenkins: the Notification plugin's JSON, with the parameters
/// <c>ENVIRONMENT</c> (required), <c>SERVICE_KEY</c>, <c>RELEASE_VERSION</c> and <c>RELEASE_KEY</c>. Argo CD: a notification template (see the docs). Generic: the ingest API's own bodies.
/// </summary>
public static class InboundMapper
{
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web) { PropertyNameCaseInsensitive = true };

    public static InboundMapping Map(string source, string eventType, string body)
    {
        JsonNode? root;
        try { root = JsonNode.Parse(body, nodeOptions: null, documentOptions: new JsonDocumentOptions { MaxDepth = 32 }); }
        catch (JsonException) { return new InboundInvalid("The body is not valid JSON"); }
        if (root is not JsonObject o) return new InboundInvalid("The body is not a JSON object");
        try
        {
            return source switch
            {
                InboundSources.GitHub => GitHub(eventType, o),
                InboundSources.Jenkins => Jenkins(o),
                InboundSources.ArgoCD => Argo(o),
                InboundSources.Generic => Generic(o),
                InboundSources.Jira => Jira(eventType, o),
                _ => new InboundInvalid($"Unknown source {source}"),
            };
        }
        catch (JsonException ex) { return new InboundInvalid("The body does not have the shape expected from " + source + ": " + Short(ex.Message)); }
        catch (InvalidOperationException ex) { return new InboundInvalid("The body does not have the shape expected from " + source + ": " + Short(ex.Message)); }
    }

    // ---- helpers --------------------------------------------------------------------------------------------------------------------

    private static string Short(string s) => s.Length > 200 ? s[..200] : s;

    private static JsonNode? At(JsonNode? n, params string[] path)
    {
        foreach (var p in path) { if (n is not JsonObject o || !o.TryGetPropertyValue(p, out n)) return null; }
        return n;
    }

    /// <summary>A string or a number as text (GitHub ids are numbers); anything else is null.</summary>
    private static string? Text(JsonNode? n)
    {
        if (n is not JsonValue v) return null;
        if (v.TryGetValue<string>(out var s)) return string.IsNullOrWhiteSpace(s) ? null : s.Trim();
        if (v.TryGetValue<long>(out var l)) return l.ToString(CultureInfo.InvariantCulture);
        return null;
    }

    private static DateTime? Time(JsonNode? n) =>
        Text(n) is { } s && DateTime.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var t) ? t : null;

    private static string Cut(string s, int max) => s.Length <= max ? s : s[..max];
    private static string Clean(string s) => new(s.Where(c => !char.IsControl(c)).ToArray());
    private static string Id(string prefix, string rest) => Cut(Clean(prefix + rest), ReleaseModelLimits.MaxExternalId);
    private static string Msg(string s) => Cut(Clean(s), ReleaseModelLimits.MaxEventMessage);

    // ---- Jira Cloud: jira:issue_created, jira:issue_updated (REOS-168) ---------------------------------------------------------------

    /// <summary>The <c>webhookEvent</c> of a Jira body as an event type (the receiver stores it); "unknown" when absent or not plain. Jira has no event header.</summary>
    public static string JiraEventType(string body)
    {
        try
        {
            if (JsonNode.Parse(body, nodeOptions: null, documentOptions: new JsonDocumentOptions { MaxDepth = 32 }) is JsonObject o && Text(o["webhookEvent"]) is { } e
                && e.Length <= 100 && e.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or ':' or '-')) return e;
        }
        catch (JsonException) { /* the mapper reports it */ }
        return "unknown";
    }

    private static InboundMapping Jira(string eventType, JsonObject o)
    {
        if (eventType is not ("jira:issue_updated" or "jira:issue_created"))
            return new InboundIgnored($"the event \"{Cut(Clean(eventType), 40)}\" is not mapped (jira:issue_created and jira:issue_updated are)");
        var key = Text(At(o, "issue", "key"));
        if (key is null || !ExternalKeys.IsJiraIssue(key)) return new InboundInvalid("The event has no issue key such as PAY-123");
        var status = Text(At(o, "issue", "fields", "status", "name"));
        if (status is null) return new InboundIgnored("the event carries no issue status");
        if (!ExternalKeys.IsPlausibleState(status)) return new InboundInvalid("The issue's status name is blank, too long or contains control characters");
        return new InboundJiraIssueStatus(key, status);
    }

    // ---- GitHub: deployment, deployment_status -------------------------------------------------------------------------------------

    private static InboundMapping GitHub(string eventType, JsonObject o)
    {
        if (eventType is "ping") return new InboundIgnored("ping");
        if (eventType is not ("deployment" or "deployment_status")) return new InboundIgnored($"the event \"{Cut(Clean(eventType), 40)}\" is not mapped (deployment and deployment_status are)");
        var depId = Text(At(o, "deployment", "id"));
        var env = Text(At(o, "deployment", "environment"));
        var repo = Text(At(o, "repository", "name"));
        if (depId is null || env is null) return new InboundInvalid("deployment.id and deployment.environment are required");
        var payload = At(o, "deployment", "payload") as JsonObject;   // what the pipeline put in the deployment's own payload: serviceKey, releaseVersion, releaseKey override the defaults
        var service = Text(At(payload, "serviceKey")) ?? repo;
        if (service is null) return new InboundInvalid("repository.name (or deployment.payload.serviceKey) is required: it names the service in the catalog");
        var sha = Text(At(o, "deployment", "sha"));
        var version = Text(At(payload, "releaseVersion")) ?? Text(At(o, "deployment", "ref")) ?? (sha is null ? "unknown" : sha[..Math.Min(7, sha.Length)]);
        var externalId = Id("github:", depId);
        var releaseKey = Text(At(payload, "releaseKey"));
        if (eventType == "deployment")
        {
            var d = new IngestDeployment(externalId, ServiceKey: service, Environment: env, ReleaseVersion: Cut(version, ReleaseModelLimits.MaxReleaseVersion), ReleaseKey: releaseKey);
            return new InboundDeploymentAction(d, null, [], $"Deployment {externalId}: queued");
        }
        var state = Text(At(o, "deployment_status", "state"));
        if (state is null) return new InboundInvalid("deployment_status.state is required");
        var target = state switch
        {
            "queued" or "pending" => DeploymentStates.Queued,
            "in_progress" => DeploymentStates.Running,
            "success" => DeploymentStates.Successful,
            "failure" or "error" => DeploymentStates.Failed,
            "inactive" => null,
            _ => "?",
        };
        if (target is null) return new InboundIgnored("deployment_status inactive: the deployment was superseded");
        if (target == "?") return new InboundInvalid($"deployment_status.state \"{Cut(Clean(state), 30)}\" is not one GitHub sends");
        var at = Time(At(o, "deployment_status", "created_at"));
        var d2 = new IngestDeployment(externalId, ServiceKey: service, Environment: env, ReleaseVersion: Cut(version, ReleaseModelLimits.MaxReleaseVersion), State: target, ReleaseKey: releaseKey,
            StartedAt: target == DeploymentStates.Running ? at : null, FinishedAt: DeploymentStates.IsTerminal(target) ? at : null);
        var statusId = Text(At(o, "deployment_status", "id"));
        var desc = Text(At(o, "deployment_status", "description"));
        var ev = new IngestEvent(target == DeploymentStates.Failed ? "Error" : "Info", Msg($"GitHub deployment status: {state}" + (desc is null ? "" : ": " + desc)), at, statusId is null ? null : Id("github:status:", statusId));
        return new InboundDeploymentAction(d2, externalId, [ev], $"Deployment {externalId}: {target}");
    }

    // ---- Jenkins: the Notification plugin's JSON ------------------------------------------------------------------------------------

    private static InboundMapping Jenkins(JsonObject o)
    {
        var name = Text(At(o, "name"));
        var number = Text(At(o, "build", "number"));
        var phase = Text(At(o, "build", "phase"));
        if (name is null || number is null || phase is null) return new InboundInvalid("name, build.number and build.phase are required (the Jenkins Notification plugin sends them)");
        var p = At(o, "build", "parameters") as JsonObject;
        var env = Text(At(p, "ENVIRONMENT"));
        if (env is null) return new InboundInvalid("The build needs an ENVIRONMENT parameter: it names the environment the build deploys to");
        var status = Text(At(o, "build", "status"));
        string? target = phase switch
        {
            "QUEUED" => DeploymentStates.Queued,
            "STARTED" => DeploymentStates.Running,
            "COMPLETED" or "FINALIZED" => status switch { "SUCCESS" => DeploymentStates.Successful, "FAILURE" or "UNSTABLE" or "ABORTED" => DeploymentStates.Failed, _ => "?" },
            _ => null,
        };
        if (target is null) return new InboundIgnored($"the build phase \"{Cut(Clean(phase), 30)}\" is not mapped");
        if (target == "?") return new InboundInvalid($"build.status \"{Cut(Clean(status ?? ""), 30)}\" is not one Jenkins sends for a finished build");
        var externalId = Id("jenkins:", $"{name}#{number}");
        var d = new IngestDeployment(externalId, ServiceKey: Text(At(p, "SERVICE_KEY")) ?? name, Environment: env, ReleaseVersion: Cut(Text(At(p, "RELEASE_VERSION")) ?? $"build-{number}", ReleaseModelLimits.MaxReleaseVersion),
            State: target == DeploymentStates.Queued ? null : target, ReleaseKey: Text(At(p, "RELEASE_KEY")));
        var url = Text(At(o, "build", "full_url"));
        var ev = new IngestEvent(target == DeploymentStates.Failed ? "Error" : "Info", Msg($"Jenkins build {phase}" + (status is null ? "" : " " + status) + (url is null ? "" : " " + url)), null, Id("jenkins:", $"{name}#{number}:{phase}"));
        return new InboundDeploymentAction(d, externalId, [ev], $"Deployment {externalId}: {target}");
    }

    // ---- Argo CD: a notification template (docs/WEBHOOKS.md has it) -----------------------------------------------------------------

    private static InboundMapping Argo(JsonObject o)
    {
        var app = Text(At(o, "app"));
        var env = Text(At(o, "environment"));
        var phase = Text(At(o, "phase"));
        var run = Text(At(o, "operationId")) ?? Text(At(o, "revision"));
        if (app is null || env is null || phase is null || run is null) return new InboundInvalid("app, environment, phase and operationId (or revision) are required");
        var target = phase switch
        {
            "Running" => DeploymentStates.Running,
            "Succeeded" => DeploymentStates.Successful,
            "Failed" or "Error" => DeploymentStates.Failed,
            _ => null,
        };
        if (target is null) return new InboundIgnored($"the phase \"{Cut(Clean(phase), 30)}\" is not mapped (Running, Succeeded, Failed and Error are)");
        var externalId = Id("argocd:", $"{app}:{run}");
        var revision = Text(At(o, "revision"));
        var d = new IngestDeployment(externalId, ServiceKey: Text(At(o, "serviceKey")) ?? app, Environment: env,
            ReleaseVersion: Cut(Text(At(o, "releaseVersion")) ?? (revision is null ? run : revision[..Math.Min(12, revision.Length)]), ReleaseModelLimits.MaxReleaseVersion), State: target, ReleaseKey: Text(At(o, "releaseKey")));
        var message = Text(At(o, "message"));
        var ev = new IngestEvent(target == DeploymentStates.Failed ? "Error" : "Info", Msg($"Argo CD sync {phase}" + (message is null ? "" : ": " + message)), null, Id("argocd:", $"{app}:{run}:{phase}"));
        return new InboundDeploymentAction(d, externalId, [ev], $"Deployment {externalId}: {target}");
    }

    // ---- Generic: the ingest API's own bodies ---------------------------------------------------------------------------------------

    private sealed record GenericBody(IngestDeployment? Deployment, string? DeploymentExternalId, IReadOnlyList<IngestEvent>? Events);

    private static InboundMapping Generic(JsonObject o)
    {
        var b = o.Deserialize<GenericBody>(Web);
        if (b is null || (b.Deployment is null && (b.Events is null || b.Events.Count == 0))) return new InboundInvalid("Send a \"deployment\" (as POST /api/v1/ingest/deployments takes) and/or \"events\" with a \"deploymentExternalId\"");
        var events = b.Events ?? [];
        var forId = b.DeploymentExternalId ?? b.Deployment?.ExternalId;
        if (events.Count > 0 && string.IsNullOrWhiteSpace(forId)) return new InboundInvalid("events need a deploymentExternalId (or a deployment with an externalId)");
        return new InboundDeploymentAction(b.Deployment, events.Count > 0 ? forId : null, events, $"Deployment {Cut(Clean(forId ?? b.Deployment?.ExternalId ?? "?"), 80)}: {b.Deployment?.State ?? (events.Count > 0 ? "events" : "recorded")}");
    }
}
