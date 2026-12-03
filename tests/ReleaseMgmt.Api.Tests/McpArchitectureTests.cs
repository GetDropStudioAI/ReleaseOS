using System.Reflection;
using System.Text.RegularExpressions;
using ReleaseMgmt.Domain.Common;
using ReleaseMgmt.Domain.Mcp;
using ReleaseMgmt.Infrastructure.Mcp;
using ReleaseMgmt.Infrastructure.Services;

namespace ReleaseMgmt.Api.Tests;

/// <summary>
/// REOS-190 (D58): the MCP server and the natural-language query are read-only by construction, and these tests keep it so. They read the source of every file that makes a tool, serves MCP or answers a query, and
/// the compiled tool types: no write path, no status-changing service, no concrete service that has write members, no outbound HTTP. The one write is the audit row (<c>McpAuditLog</c>), allowed by name.
/// </summary>
public class McpArchitectureTests
{
    private static string Root()
    {
        var d = new DirectoryInfo(AppContext.BaseDirectory);
        while (d is not null && !File.Exists(Path.Combine(d.FullName, "ReleaseMgmt.sln"))) d = d.Parent;
        return d?.FullName ?? throw new InvalidOperationException("Repository root not found");
    }

    private static IEnumerable<(string Rel, string Text)> ReadOnlyFiles()
    {
        var src = Path.Combine(Root(), "src");
        var files = Directory.EnumerateFiles(Path.Combine(src, "ReleaseMgmt.Infrastructure", "Mcp"), "*.cs").Where(f => !f.EndsWith("McpAuditLog.cs"))
            .Concat([Path.Combine(src, "ReleaseMgmt.Infrastructure", "Ai", "AiReleaseQuery.cs"), Path.Combine(src, "ReleaseMgmt.Api", "PublicApi", "McpEndpoint.cs"),
                     Path.Combine(src, "ReleaseMgmt.Api", "Endpoints", "AiQueryEndpoints.cs"), Path.Combine(src, "ReleaseMgmt.Domain", "Mcp", "ReadTools.cs")]);
        return files.Select(f => (Path.GetRelativePath(Root(), f).Replace('\\', '/'), File.ReadAllText(f)));
    }

    [Fact]
    public void No_tool_or_query_source_has_a_write_path()
    {
        var forbidden = new[]
        {
            @"\bSaveChanges(Async)?\b", @"\bSet<\w+>\(\)\s*\.(Add|AddRange|Remove|RemoveRange|Update|UpdateRange|Attach)\(", @"\b(db|context|ctx)\.(Add|AddRange|Remove|RemoveRange|Update|UpdateRange|Attach|Entry)\(", @"\bChangeTracker\b.*\bState\b", @"\bExecuteSql\w*\b", @"\bExecuteUpdate\w*\b", @"\bExecuteDelete\w*\b", @"\bExecuteNonQuery\w*\b",
            @"\bBeginTransaction\w*\b", @"\bFromSql\w*\b", @"\bCurrentStatus\s*=[^=]", @"\bStatus\s*=[^=]",
            @"\bHttpClient\b", @"\bIHttpClientFactory\b", @"\bMapPut\b", @"\bMapPatch\b", @"\bMapDelete\b",
            @"\bTrainLifecycleService\b", @"\bGateService\b", @"\bRunService\b", @"\bApprovalService\b", @"\bDeploymentService\b", @"\bServiceBase\b", @"\bINotifier\b", @"\bIRealtimePublisher\b",
        };
        var offenders = ReadOnlyFiles()
            .SelectMany(f => forbidden.Where(p => Regex.IsMatch(Regex.Replace(f.Text, @"//.*|/\*[\s\S]*?\*/", ""), p)).Select(p => $"{f.Rel}: {p}")).ToList();
        Assert.True(offenders.Count == 0, "Read-only code must not write, call a status-changing or write-capable service, or use HTTP:\n" + string.Join('\n', offenders));
    }

    [Fact]
    public void The_only_POST_routes_are_the_MCP_endpoint_and_the_query_and_both_are_reads()
    {
        var posts = ReadOnlyFiles().SelectMany(f => Regex.Matches(f.Text, @"MapPost\(""([^""]*)""").Select(m => $"{Path.GetFileName(f.Rel)}:{m.Groups[1].Value}")).Order().ToList();
        Assert.Equal(["AiQueryEndpoints.cs:", "McpEndpoint.cs:/mcp"], posts);
    }

    [Fact]
    public void Every_tool_type_depends_only_on_read_services_and_declares_roles_the_API_admits_to_everyone()
    {
        var tools = typeof(ListReleasesTool).Assembly.GetTypes().Where(t => !t.IsAbstract && typeof(IReadTool).IsAssignableFrom(t)).ToList();
        Assert.Equal(8, tools.Count);
        var writeCapable = new[] { "TrainLifecycleService", "GateService", "RunService", "ApprovalService", "DeploymentService", "INotifier", "IRealtimePublisher" };
        foreach (var t in tools)
        {
            foreach (var p in t.GetConstructors().SelectMany(c => c.GetParameters()))
            {
                Assert.False(typeof(ServiceBase).IsAssignableFrom(p.ParameterType), $"{t.Name} takes {p.ParameterType.Name}, a write-capable service");
                Assert.DoesNotContain(p.ParameterType.Name, writeCapable);
            }
            var spec = ((IReadTool)Activator.CreateInstance(t, t.GetConstructors().Single().GetParameters().Select(_ => (object?)null).ToArray())!).Spec;
            Assert.Equal(Roles.All.Order(StringComparer.Ordinal), spec.Roles.Order(StringComparer.Ordinal));   // the same roles Policies.Read admits: every signed-in role
            Assert.Matches("^(get|list)_", spec.Name);
        }
    }
}
