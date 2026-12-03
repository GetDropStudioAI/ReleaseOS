using ReleaseMgmt.Domain.Services;
using ReleaseMgmt.Infrastructure.Webhooks;

namespace ReleaseMgmt.Infrastructure.Tests;

/// <summary>REOS-166: how each source's event becomes the deployment ingest records. Pure; no database.</summary>
public class InboundMapperTests
{
    private static InboundDeploymentAction Action(InboundMapping m) => Assert.IsType<InboundDeploymentAction>(m);

    [Theory]
    [InlineData("queued", "Queued")]
    [InlineData("pending", "Queued")]
    [InlineData("in_progress", "Running")]
    [InlineData("success", "Successful")]
    [InlineData("failure", "Failed")]
    [InlineData("error", "Failed")]
    public void GitHub_deployment_status_maps_to_a_deployment_state(string github, string state)
    {
        var body = $$$"""{"deployment_status":{"id":9,"state":"{{{github}}}","description":"d","created_at":"2026-11-29T10:00:00Z"},"deployment":{"id":42,"environment":"Production","ref":"v1.2.3","sha":"0123456789abcdef"},"repository":{"name":"payments-api"}}""";
        var a = Action(InboundMapper.Map(InboundSources.GitHub, "deployment_status", body));
        Assert.Equal("github:42", a.Deployment!.ExternalId);
        Assert.Equal("payments-api", a.Deployment.ServiceKey);
        Assert.Equal("Production", a.Deployment.Environment);
        Assert.Equal("v1.2.3", a.Deployment.ReleaseVersion);
        Assert.Equal(state, a.Deployment.State);
        Assert.Equal("github:42", a.EventsFor);
        Assert.Equal("github:status:9", a.Events[0].ExternalId);
        Assert.Equal(github is "failure" or "error" ? "Error" : "Info", a.Events[0].Level);
    }

    [Fact]
    public void GitHub_payload_overrides_name_the_service_version_and_release_and_the_sha_is_the_fallback_version()
    {
        var body = """{"deployment":{"id":"7","environment":"Staging","sha":"0123456789abcdef","payload":{"serviceKey":"billing","releaseKey":"REL-9"}},"repository":{"name":"mono"}}""";
        var a = Action(InboundMapper.Map(InboundSources.GitHub, "deployment", body));
        Assert.Equal("billing", a.Deployment!.ServiceKey);
        Assert.Equal("REL-9", a.Deployment.ReleaseKey);
        Assert.Equal("0123456", a.Deployment.ReleaseVersion);
        Assert.Null(a.Deployment.State);
        Assert.Empty(a.Events);
    }

    [Fact]
    public void GitHub_ping_push_inactive_and_unknown_events_are_ignored_and_a_broken_body_is_invalid()
    {
        Assert.IsType<InboundIgnored>(InboundMapper.Map(InboundSources.GitHub, "ping", "{}"));
        Assert.IsType<InboundIgnored>(InboundMapper.Map(InboundSources.GitHub, "push", "{}"));
        Assert.IsType<InboundIgnored>(InboundMapper.Map(InboundSources.GitHub, "deployment_status", """{"deployment_status":{"state":"inactive"},"deployment":{"id":1,"environment":"p"},"repository":{"name":"r"}}"""));
        Assert.IsType<InboundInvalid>(InboundMapper.Map(InboundSources.GitHub, "deployment_status", "{}"));
        Assert.IsType<InboundInvalid>(InboundMapper.Map(InboundSources.GitHub, "deployment_status", """{"deployment_status":{"state":"weird"},"deployment":{"id":1,"environment":"p"},"repository":{"name":"r"}}"""));
        Assert.IsType<InboundInvalid>(InboundMapper.Map(InboundSources.GitHub, "deployment_status", "[1,2]"));
        Assert.IsType<InboundInvalid>(InboundMapper.Map(InboundSources.GitHub, "deployment_status", "not json"));
    }

    [Theory]
    [InlineData("QUEUED", null, null)]
    [InlineData("STARTED", null, "Running")]
    [InlineData("COMPLETED", "SUCCESS", "Successful")]
    [InlineData("FINALIZED", "FAILURE", "Failed")]
    [InlineData("FINALIZED", "ABORTED", "Failed")]
    [InlineData("FINALIZED", "UNSTABLE", "Failed")]
    public void Jenkins_phase_and_status_map_to_a_deployment_state(string phase, string? status, string? state)
    {
        var body = "{\"name\":\"payments-api\",\"build\":{\"number\":12,\"phase\":\"" + phase + "\",\"status\":" + (status is null ? "null" : "\"" + status + "\"") + ",\"full_url\":\"https://ci/12/\",\"parameters\":{\"ENVIRONMENT\":\"Production\",\"RELEASE_VERSION\":\"4.5.0\"}}}";
        var a = Action(InboundMapper.Map(InboundSources.Jenkins, "deployment", body));
        Assert.Equal("jenkins:payments-api#12", a.Deployment!.ExternalId);
        Assert.Equal("4.5.0", a.Deployment.ReleaseVersion);
        Assert.Equal(state, a.Deployment.State);
    }

    [Fact]
    public void Jenkins_needs_an_environment_and_a_status_when_finished()
    {
        Assert.IsType<InboundInvalid>(InboundMapper.Map(InboundSources.Jenkins, "x", """{"name":"j","build":{"number":1,"phase":"STARTED"}}"""));
        Assert.IsType<InboundInvalid>(InboundMapper.Map(InboundSources.Jenkins, "x", """{"name":"j","build":{"number":1,"phase":"FINALIZED","parameters":{"ENVIRONMENT":"p"}}}"""));
        Assert.IsType<InboundIgnored>(InboundMapper.Map(InboundSources.Jenkins, "x", """{"name":"j","build":{"number":1,"phase":"PAUSED","parameters":{"ENVIRONMENT":"p"}}}"""));
        var a = Action(InboundMapper.Map(InboundSources.Jenkins, "x", """{"name":"j","build":{"number":3,"phase":"STARTED","parameters":{"ENVIRONMENT":"p"}}}"""));
        Assert.Equal("build-3", a.Deployment!.ReleaseVersion);
        Assert.Equal("j", a.Deployment.ServiceKey);
    }

    [Theory]
    [InlineData("Running", "Running")]
    [InlineData("Succeeded", "Successful")]
    [InlineData("Failed", "Failed")]
    [InlineData("Error", "Failed")]
    public void Argo_phase_maps_to_a_deployment_state(string phase, string state)
    {
        var a = Action(InboundMapper.Map(InboundSources.ArgoCD, "x", $$$"""{"app":"payments","environment":"Production","phase":"{{{phase}}}","operationId":"op-1","revision":"abcdef0123456789abcdef"}"""));
        Assert.Equal("argocd:payments:op-1", a.Deployment!.ExternalId);
        Assert.Equal(state, a.Deployment.State);
        Assert.Equal("abcdef012345", a.Deployment.ReleaseVersion);
        Assert.IsType<InboundIgnored>(InboundMapper.Map(InboundSources.ArgoCD, "x", """{"app":"p","environment":"e","phase":"Terminating","operationId":"o"}"""));
        Assert.IsType<InboundInvalid>(InboundMapper.Map(InboundSources.ArgoCD, "x", """{"app":"p"}"""));
    }

    [Fact]
    public void Generic_takes_the_ingest_apis_own_shapes()
    {
        var a = Action(InboundMapper.Map(InboundSources.Generic, "deployment", """{"deployment":{"externalId":"e1","serviceKey":"s","environment":"p","releaseVersion":"1","state":"Running"},"events":[{"level":"Info","message":"m","externalId":"x"}]}"""));
        Assert.Equal("e1", a.Deployment!.ExternalId);
        Assert.Equal("Running", a.Deployment.State);
        Assert.Equal("e1", a.EventsFor);
        Assert.Single(a.Events);
        var only = Action(InboundMapper.Map(InboundSources.Generic, "events", """{"deploymentExternalId":"e9","events":[{"message":"m"}]}"""));
        Assert.Null(only.Deployment);
        Assert.Equal("e9", only.EventsFor);
        Assert.IsType<InboundInvalid>(InboundMapper.Map(InboundSources.Generic, "x", "{}"));
        Assert.IsType<InboundInvalid>(InboundMapper.Map(InboundSources.Generic, "x", """{"events":[{"message":"m"}]}"""));
        Assert.IsType<InboundInvalid>(InboundMapper.Map(InboundSources.Generic, "x", """{"deployment":{"externalId":5}}"""));
    }

    [Fact]
    public void Control_characters_and_overlong_values_are_cut_not_passed_on()
    {
        var body = "{\"name\":\"" + new string('n', 400) + "\",\"build\":{\"number\":1,\"phase\":\"STARTED\",\"parameters\":{\"ENVIRONMENT\":\"p\"}}}";
        var a = Action(InboundMapper.Map(InboundSources.Jenkins, "x", body));
        Assert.True(a.Deployment!.ExternalId!.Length <= ReleaseModelLimits.MaxExternalId);
        var withCtl = Action(InboundMapper.Map(InboundSources.ArgoCD, "x", "{\"app\":\"a\\u0007b\",\"environment\":\"e\",\"phase\":\"Running\",\"operationId\":\"o\"}"));
        Assert.DoesNotContain(withCtl.Deployment!.ExternalId!, c => char.IsControl(c));
    }
    // ---- Jira (REOS-168) ----

    private static string JiraBody(string ev, string key = "PAY-12", string? status = "In Progress") =>
        "{\"timestamp\":1764676800000,\"webhookEvent\":\"" + ev + "\",\"issue\":{\"id\":\"10001\",\"key\":\"" + key + "\",\"fields\":{"
        + (status is null ? "" : "\"status\":{\"name\":\"" + status + "\"},") + "\"summary\":\"Customer John Smith card\"}}}";

    [Theory]
    [InlineData("jira:issue_updated")]
    [InlineData("jira:issue_created")]
    public void Jira_issue_events_map_to_the_issue_key_and_status_only(string ev)
    {
        var m = Assert.IsType<InboundJiraIssueStatus>(InboundMapper.Map(InboundSources.Jira, ev, JiraBody(ev)));
        Assert.Equal("PAY-12", m.IssueKey);
        Assert.Equal("In Progress", m.Status);
    }

    [Theory]
    [InlineData("comment_created")]
    [InlineData("jira:version_released")]
    [InlineData("unknown")]
    public void Other_Jira_events_are_ignored_not_failed(string ev) =>
        Assert.IsType<InboundIgnored>(InboundMapper.Map(InboundSources.Jira, ev, JiraBody(ev)));

    [Fact]
    public void A_Jira_event_without_a_status_is_ignored_and_one_without_a_valid_key_or_with_an_implausible_status_is_invalid()
    {
        Assert.IsType<InboundIgnored>(InboundMapper.Map(InboundSources.Jira, "jira:issue_updated", JiraBody("jira:issue_updated", status: null)));
        Assert.IsType<InboundInvalid>(InboundMapper.Map(InboundSources.Jira, "jira:issue_updated", JiraBody("jira:issue_updated", key: "nonsense")));
        Assert.IsType<InboundInvalid>(InboundMapper.Map(InboundSources.Jira, "jira:issue_updated", JiraBody("jira:issue_updated", status: new string('x', 101))));
        Assert.IsType<InboundInvalid>(InboundMapper.Map(InboundSources.Jira, "jira:issue_updated", "not json"));
    }

    [Theory]
    [InlineData("""{"webhookEvent":"jira:issue_updated"}""", "jira:issue_updated")]
    [InlineData("""{"webhookEvent":"has space"}""", "unknown")]
    [InlineData("""{"x":1}""", "unknown")]
    [InlineData("nope", "unknown")]
    public void The_Jira_event_type_comes_from_the_body_and_is_plain_or_unknown(string body, string expected) =>
        Assert.Equal(expected, InboundMapper.JiraEventType(body));
}
