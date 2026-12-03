using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using ReleaseMgmt.Domain.Ai;
using ReleaseMgmt.Infrastructure.Ai;

namespace ReleaseMgmt.Infrastructure.Services;

public static class ReleaseRiskRegistration
{
    /// <summary>REOS-187: the release risk score, its AI explainer and the retrieval source the explainer reads through. Needs the AI platform (<c>AddAiPlatform</c>), <c>IReadinessService</c>, <c>AdvisoryService</c> and <c>DisplayClock</c>.</summary>
    public static IServiceCollection AddReleaseRisk(this IServiceCollection services, IConfiguration config)
    {
        services.AddSingleton(ReleaseRiskConfig.From(config));
        services.AddSingleton<ReleaseRiskService>();
        services.AddSingleton<IReleaseRisk>(sp => sp.GetRequiredService<ReleaseRiskService>());
        services.AddSingleton<IAiRetrievalSource, RiskScoreSource>();
        services.AddSingleton<AiRiskExplainer>();
        // REOS-189: the readiness and gate-evidence summary, its retrieval source and its AI wording (single and batch).
        services.AddSingleton<IReadinessSummary, ReadinessSummaryService>();
        services.AddSingleton<IAiRetrievalSource, ReadinessSummarySource>();
        services.AddSingleton<AiReadinessSummarizer>();
        return services;
    }
}
