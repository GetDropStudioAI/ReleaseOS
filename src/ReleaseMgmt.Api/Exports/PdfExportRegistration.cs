using Microsoft.Extensions.DependencyInjection.Extensions;
using ReleaseMgmt.Infrastructure.Exports;
using ReleaseMgmt.Api.Settings;
using ReleaseMgmt.Infrastructure.Reminders;
using ReleaseMgmt.Infrastructure.Settings;

namespace ReleaseMgmt.Api.Exports;

public static class PdfExportRegistration
{
    /// <summary>
    /// REOS-50: PDF exports as ExportJobs (release report, run sheet, evidence pack + ZIP, scorecard). Registers the options, the job service, the metric snapshot writer,
    /// the model loader and the hosted <see cref="ExportWorker"/>. Needs TimeProvider, IAlertSink, the DbContext factory, AuditQueryService, AnalyticsService and
    /// AttachmentService registered first. Config: Exports:Directory (default: "exports" beside the database, outside wwwroot), Exports:PollSeconds (5),
    /// Exports:StaleRunningSeconds (300), Exports:MaxAttempts (2), Exports:AuditRowLimit (5000), Pdf:QuestPdfLicense (Community | Professional | Enterprise; no default, OI-2),
    /// Pdf:PdfA (false, OI-8), Display:TimeZone.
    /// </summary>
    public static IServiceCollection AddPdfExports(this IServiceCollection services, IConfiguration config, bool isDevelopment)
    {
        var dbDir = Path.GetDirectoryName(Path.GetFullPath(config["Db:Path"] ?? "data/releasemgmt.db"))!;
        services.AddRuntimeSettings(config, isDevelopment);   // REOS-212: the licence an administrator picks in the app is read on every export (Pdf:QuestPdfLicense, when set, still wins)
        services.AddSingleton(sp => ExportOptions.From(config, dbDir, isDevelopment) with { RuntimeLicense = () => sp.GetRequiredService<RuntimeSettingsStore>().Current.PdfLicense });
        services.TryAddSingleton<SyncAlertWriter>();
        services.TryAddSingleton(sp => DisplayClock.From(sp.GetRequiredService<IConfiguration>()));
        services.AddSingleton<MetricSnapshotService>();
        services.AddSingleton<ExportService>();
        services.AddSingleton<ExportModelLoader>();
        services.AddSingleton<ExportWorker>();
        services.AddHostedService(sp => sp.GetRequiredService<ExportWorker>());   // REOS-201: with Jobs:Queue:Exports it starts nothing; the durable queue renders
        services.TryAddSingleton(ReleaseMgmt.Infrastructure.JobQueue.JobOptions.From(config));
        services.AddSingleton<ExportRenderHandler>();
        services.AddSingleton<ExportMaintenanceHandler>();
        services.AddSingleton<ReleaseMgmt.Infrastructure.JobQueue.IJobHandler>(sp => sp.GetRequiredService<ExportRenderHandler>());
        services.AddSingleton<ReleaseMgmt.Infrastructure.JobQueue.IJobHandler>(sp => sp.GetRequiredService<ExportMaintenanceHandler>());
        services.AddSingleton<ReleaseMgmt.Infrastructure.JobQueue.IJobScheduleSource>(sp => sp.GetRequiredService<ExportMaintenanceHandler>());
        return services;
    }
}
