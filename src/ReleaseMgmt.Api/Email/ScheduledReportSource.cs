using ReleaseMgmt.Domain.Common;
using System.Security.Claims;
using Microsoft.EntityFrameworkCore;
using ReleaseMgmt.Api.Auth;
using ReleaseMgmt.Api.Endpoints;
using ReleaseMgmt.Domain.Entities;
using ReleaseMgmt.Domain.Services;
using ReleaseMgmt.Infrastructure.Analytics;
using ReleaseMgmt.Infrastructure.Email;
using ReleaseMgmt.Infrastructure.Exports.Reports;
using ReleaseMgmt.Infrastructure.Persistence;
using ReleaseMgmt.Infrastructure.Reminders;

namespace ReleaseMgmt.Api.Email;

/// <summary>
/// REOS-217 (D61): builds a scheduled report <b>as its owner</b>. It makes the request the owner would have made (their user id, the workspace and the role they hold there, the schedule's filters as the query string) and runs the SAME code
/// as their own export (<see cref="ReportEndpoints.BuildModelAsync"/>), so the rows are the rows that person may read: a core report in the workspace (the approvals list is the owner's own), an analytics tab over the workspaces the owner is a member of
/// and no others. Before building it checks the owner is still an active member of the workspace, the report is still in their catalogue (its module may have been switched off) and their role may read it; if not, the answer is a permanent
/// <c>NoAccess</c> with the reason in words, and the schedule pauses. Nothing here reads as anyone else.
/// </summary>
public sealed class ScheduledReportSource(IServiceProvider services, IDbContextFactory<ReleaseDbContext> dbf, ReportService reports, TimeProvider time) : IScheduledReportSource
{
    private async Task<string?> RoleAsync(string workspaceId, string userId, CancellationToken ct)
    {
        await using var db = await dbf.CreateDbContextAsync(ct);
        return await (from u in db.Set<Users>().AsNoTracking()
                      join m in db.Set<WorkspaceMembers>().IgnoreQueryFilters().AsNoTracking() on u.Id equals m.UserId
                      where u.Id == userId && u.IsActive && m.WorkspaceId == workspaceId
                      select m.Role).SingleOrDefaultAsync(ct);
    }

    public async Task<IReadOnlyList<ReportInfo>> CatalogAsync(string workspaceId, string userId, CancellationToken ct)
    {
        var role = await RoleAsync(workspaceId, userId, ct);
        if (role is null) return [];
        return [.. (await reports.CatalogAsync(workspaceId, ct)).Where(r => ScheduledReportAccess.MayRead(r.Key, role))];
    }

    public async Task<ScheduledReportBuild> BuildAsync(string workspaceId, string ownerUserId, string reportKey, IReadOnlyDictionary<string, string> filters, CancellationToken ct)
    {
        var role = await RoleAsync(workspaceId, ownerUserId, ct);
        if (role is null) return new(null, ScheduledReportGuards.NoAccess, "The owner of this schedule is no longer an active member of this workspace, so the report cannot be built with their access.", Permanent: true);
        if (!(await reports.CatalogAsync(workspaceId, ct)).Any(r => string.Equals(r.Key, reportKey, StringComparison.OrdinalIgnoreCase)))
            return new(null, ScheduledReportGuards.NoAccess, "This report is no longer available in this workspace (its module may have been switched off).", Permanent: true);
        if (!ScheduledReportAccess.MayRead(reportKey, role)) return new(null, ScheduledReportGuards.NoAccess, "The owner's role no longer allows them to read this report.", Permanent: true);

        using var scope = services.CreateScope();
        var http = new DefaultHttpContext { RequestServices = scope.ServiceProvider };
        http.User = new ClaimsPrincipal(new ClaimsIdentity([new Claim("uid", ownerUserId), new Claim(WorkspaceResolution.Claim, workspaceId), new Claim(ClaimTypes.Role, role)], "scheduled-report"));
        http.Request.QueryString = QueryString.Create(filters.Select(f => new KeyValuePair<string, string?>(f.Key, f.Value)));
        using var ws = WorkspaceScope.Enter(workspaceId);
        var query = filters.ToDictionary(q => q.Key, q => q.Value, StringComparer.OrdinalIgnoreCase);
        var built = await ReportEndpoints.BuildModelAsync(reportKey, http, workspaceId, ownerUserId, query, reports, services.GetRequiredService<AnalyticsService>(), services.GetRequiredService<AnalyticsScope>(), time, dbf, ct);
        if (built.IsOk) return new(built.Model);
        // a refusal of the request itself (a filter that is not valid) will not pass on a retry; anything else (a missing report) is the same
        return new(null, built.Guard ?? "ReportFailed", built.Message ?? $"The report could not be built (status {built.Status}).", Permanent: built.Status is >= 400 and < 500);
    }
}
