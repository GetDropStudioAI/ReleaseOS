using Microsoft.Extensions.DependencyInjection;
using ReleaseMgmt.Infrastructure.JobQueue;

namespace ReleaseMgmt.Api.Tests;

/// <summary>REOS-228: the host registers an installation key for each integration handler type it runs, so Jobs:InstallationMax applies to them; types without one stay unlimited.</summary>
public class JobInstallationKeyRegistrationTests
{
    [Fact]
    public void The_host_registers_a_key_for_every_integration_handler_and_for_nothing_else()
    {
        using var f = new ApiFactory();
        using var scope = f.Services.CreateScope();
        var keys = scope.ServiceProvider.GetServices<IJobInstallationKey>().ToDictionary(k => k.Type);
        Assert.Equal(["github.protection", "jira.writeback", "servicenow.writeback", "webhook.out.send"], keys.Keys.Order().ToArray());
        var handlers = scope.ServiceProvider.GetServices<IJobHandler>().Select(h => h.Type).ToHashSet();
        Assert.All(keys.Keys, t => Assert.Contains(t, handlers));                                                            // a key never names a type nobody handles
        using var doc = System.Text.Json.JsonDocument.Parse("""{"installation":"Acme.Atlassian.Net"}""");
        Assert.Equal("jira:acme.atlassian.net", keys["jira.writeback"].KeyFor("t1", doc.RootElement));
        Assert.Equal("jira:acme.atlassian.net", keys["jira.writeback"].KeyFor("t2", doc.RootElement));                    // the tenant is not part of the key
        using var empty = System.Text.Json.JsonDocument.Parse("{}");
        Assert.Null(keys["webhook.out.send"].KeyFor("t1", empty.RootElement));
    }
}
