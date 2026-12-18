using Microsoft.Extensions.DependencyInjection.Extensions;
using ReleaseMgmt.Infrastructure.Email;

namespace ReleaseMgmt.Api.Email;

public static class EmailRegistration
{
    /// <summary>
    /// REOS-167 (D61): email delivery: the options (a bad enabled configuration stops the start), the provider (SMTP or SendGrid; a test replaces <see cref="IEmailProvider"/> with the fake), the credential store (Data Protection),
    /// the queue the notifier uses, the preference, suppression, admin and event services, the delivery processor and its worker. Needs the DbContext factory, TimeProvider, Data Protection, <c>PublicLinks</c>, <c>DisplayClock</c> and the alert
    /// writer registered first. With <c>Notifications:Smtp:Enabled</c> off (the default) the worker does nothing and nothing is queued.
    /// </summary>
    public static IServiceCollection AddEmailDelivery(this IServiceCollection services, IConfiguration config)
    {
        var options = EmailOptions.From(config);
        services.AddSingleton(options);
        services.TryAddSingleton<IEmailCredentials, DataProtectionEmailCredentials>();
        services.AddHttpClient(SendGridEmailProvider.ClientName, c => c.Timeout = TimeSpan.FromSeconds(20)).ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { AllowAutoRedirect = false, UseProxy = false });
        services.TryAddSingleton<IEmailProvider>(sp => !options.Enabled ? new DisabledEmailProvider()
            : options.Provider == "SendGrid" ? ActivatorUtilities.CreateInstance<SendGridEmailProvider>(sp)
            : ActivatorUtilities.CreateInstance<SmtpEmailProvider>(sp));
        services.AddSingleton<IEmailProblemSink, EmailProblemSink>();
        services.AddSingleton<EmailQueue>();
        services.AddSingleton<EmailPreferenceService>();
        services.AddSingleton<EmailSuppressionService>();
        services.AddSingleton<EmailAdminService>();
        services.AddSingleton<EmailEventService>();
        services.AddSingleton<EmailDeliveryProcessor>();
        services.AddSingleton<EmailDigestService>();
        // REOS-201: one pass of the sender, run by the in-process loop or (Jobs:Queue:Email) by the durable queue
        services.TryAddSingleton(ReleaseMgmt.Infrastructure.JobQueue.JobOptions.From(config));
        services.AddSingleton<EmailPass>();
        services.AddSingleton<EmailPassHandler>();
        services.AddSingleton<ReleaseMgmt.Infrastructure.JobQueue.IJobHandler>(sp => sp.GetRequiredService<EmailPassHandler>());
        services.AddSingleton<ReleaseMgmt.Infrastructure.JobQueue.IJobScheduleSource>(sp => sp.GetRequiredService<EmailPassHandler>());
        services.AddHostedService<EmailDeliveryWorker>();
        // REOS-214: the executive weekly digest (opt-in per workspace; nothing happens while email is off)
        services.AddSingleton(ExecDigestOptions.From(config));
        services.AddSingleton<ExecDigestBuilder>();
        services.AddSingleton<ExecDigestService>();
        services.AddSingleton<ReleaseMgmt.Infrastructure.Dashboard.ExecDashboardService>();   // REOS-219: the read-only Leadership page over the same builder
        services.AddSingleton<ExecDigestPass>();
        services.AddSingleton<ExecDigestJobHandler>();   // REOS-201 (group A): the digest clock on the durable queue with Jobs:Queue:ExecDigest (off by default; the loop then does not run)
        services.AddSingleton<ReleaseMgmt.Infrastructure.JobQueue.IJobHandler>(sp => sp.GetRequiredService<ExecDigestJobHandler>());
        services.AddSingleton<ReleaseMgmt.Infrastructure.JobQueue.IJobScheduleSource>(sp => sp.GetRequiredService<ExecDigestJobHandler>());
        services.AddHostedService<ExecDigestWorker>();
        // REOS-217: scheduled reports (any export on a schedule; opt-in per schedule, nothing happens while email is off)
        services.AddSingleton(ScheduledReportOptions.From(config));
        services.TryAddSingleton<IScheduledReportSource, ScheduledReportSource>();
        services.AddSingleton<ScheduledReportService>();
        services.AddSingleton<ScheduledReportPass>();
        services.AddSingleton<ScheduledReportJobHandler>();   // REOS-201 (group A): the reports clock on the durable queue with Jobs:Queue:ScheduledReports (off by default; the loop then does not run)
        services.AddSingleton<ReleaseMgmt.Infrastructure.JobQueue.IJobHandler>(sp => sp.GetRequiredService<ScheduledReportJobHandler>());
        services.AddSingleton<ReleaseMgmt.Infrastructure.JobQueue.IJobScheduleSource>(sp => sp.GetRequiredService<ScheduledReportJobHandler>());
        services.AddHostedService<ScheduledReportWorker>();
        return services;
    }
}
