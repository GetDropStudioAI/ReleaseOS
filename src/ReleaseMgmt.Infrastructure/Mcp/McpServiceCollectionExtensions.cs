using Microsoft.Extensions.DependencyInjection;
using ReleaseMgmt.Domain.Mcp;
using ReleaseMgmt.Infrastructure.Ai;

namespace ReleaseMgmt.Infrastructure.Mcp;

public static class McpServiceCollectionExtensions
{
    /// <summary>
    /// REOS-190: the read-only tools, the MCP server and the natural-language query. Needs the AI platform (<c>AddAiPlatform</c>), <c>IReadinessService</c>, <c>CalendarService</c>, <c>AnalyticsService</c>,
    /// <c>IReleaseRisk</c> and the DbContext factory. A new tool is added here and nowhere else; the tests enumerate the list.
    /// </summary>
    public static IServiceCollection AddReadOnlyMcp(this IServiceCollection services)
    {
        services.AddSingleton<IReadTool, ListReleasesTool>();
        services.AddSingleton<IReadTool, GetReleaseTool>();
        services.AddSingleton<IReadTool, GetGateTool>();
        services.AddSingleton<IReadTool, GetReleaseRiskTool>();
        services.AddSingleton<IReadTool, ListApprovalRequestsTool>();
        services.AddSingleton<IReadTool, GetCalendarTool>();
        services.AddSingleton<IReadTool, ListAnalyticsMetricsTool>();
        services.AddSingleton<IReadTool, GetAnalyticsMetricTool>();
        services.AddSingleton<IReadToolCatalog, ReadToolCatalog>();
        services.AddSingleton<McpAuditLog>();
        services.AddSingleton<McpServer>();
        services.AddSingleton<AiReleaseQuery>();
        return services;
    }
}
