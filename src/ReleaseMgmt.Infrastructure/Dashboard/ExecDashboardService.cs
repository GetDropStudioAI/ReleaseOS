using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using ReleaseMgmt.Domain.Common;
using ReleaseMgmt.Domain.Entities;
using ReleaseMgmt.Domain.Services;
using ReleaseMgmt.Infrastructure.Email;
using ReleaseMgmt.Infrastructure.Persistence;

namespace ReleaseMgmt.Infrastructure.Dashboard;

/// <summary>One figure that could not be worked out, and why: the data quality footer of the page.</summary>
public sealed record DashboardGap(string Figure, string Why);

/// <summary>The data quality footer: when the figures were read, what they come from, and every figure that shows a dash with its reason.</summary>
public sealed record DashboardQuality(string GeneratedAtUtc, IReadOnlyList<string> Sources, IReadOnlyList<DashboardGap> Gaps);

/// <summary>The Leadership page: exactly the digest's model (<see cref="Model"/>), plus the scope it was read in and the data quality footer. Nothing here is stored.</summary>
public sealed record ExecDashboard(DigestModel Model, string Scope, DashboardQuality Quality);

/// <summary>
/// REOS-219: the read-only Leadership page. One implementation, two renderings: this calls <see cref="ExecDigestBuilder.BuildAsync"/> (the same builder the weekly email uses, unchanged) for the
/// same scope rules, the same week-on-week comparison (the headline counts of the last digest sent to the team) and the same instant, so the page and the mail agree to the figure. Releases are not
/// capped to fit an email (<see cref="MaxReleases"/>). The signed-in person is the reader: <see cref="ExecDigestBuilder.ResolveScopeAsync"/> limits the data to the workspaces they belong to, so a role sees
/// only the releases it may read. Writes nothing: no audit row, no send, no snapshot. Time comes from the injected <see cref="TimeProvider"/>.
/// </summary>
public sealed class ExecDashboardService(IDbContextFactory<ReleaseDbContext> dbf, TimeProvider time, ExecDigestBuilder builder)
{
    public const int MaxReleases = 500;
    public const string ScopeWorkspace = "Workspace", ScopeAllReadable = "AllReadable";

    public static bool ValidScope(string? s) => s is null or ScopeWorkspace or ScopeAllReadable;

    public async Task<ServiceResult<ExecDashboard>> GetAsync(string readerUserId, string? scope, string zoneId, CancellationToken ct = default)
    {
        scope ??= ScopeWorkspace;
        if (!ValidScope(scope)) return ServiceResult<ExecDashboard>.Fail(new GuardFailure(ExecDigestGuards.BadScope, "scope is Workspace or AllReadable"));
        var resolved = await builder.ResolveScopeAsync(scope, WorkspaceScope.Current ?? WorkspaceIds.Default, readerUserId, ct);
        if (!resolved.IsOk) return resolved.Failed<ExecDashboard>();
        var now = time.GetUtcNow().UtcDateTime;
        var model = await builder.BuildAsync(resolved.Value!, zoneId, now, await PreviousAsync(ct), MaxReleases, ct);
        return ServiceResult<ExecDashboard>.Ok(new ExecDashboard(model, scope, Quality(model)));
    }

    /// <summary>The headline counts of the last digest sent to the team (test sends never count): the same read the weekly send makes, so the week-on-week change is the email's.</summary>
    public async Task<PreviousDigest?> PreviousAsync(CancellationToken ct)
    {
        await using var db = await dbf.CreateDbContextAsync(ct);
        var last = await db.Set<ExecDigestSends>().AsNoTracking().Where(s => s.Status == "Queued" && s.Kind != "Test" && s.SnapshotJson != null).OrderByDescending(s => s.CreatedAt).ThenByDescending(s => s.Id).FirstOrDefaultAsync(ct);
        if (last is null) return null;
        using var doc = JsonDocument.Parse(last.SnapshotJson!);
        var r = doc.RootElement;
        return new PreviousDigest(last.CreatedAt, r.GetProperty("inFlight").GetInt32(), r.GetProperty("onTrack").GetInt32(), r.GetProperty("atRisk").GetInt32(), r.GetProperty("offTrack").GetInt32());
    }

    public static DashboardQuality Quality(DigestModel m)
    {
        var d = m.Delivery;
        var gaps = new List<DashboardGap>();
        void Gap(string name, DigestFigure f) { if (!f.Has) gaps.Add(new DashboardGap(name, f.Why ?? "it could not be worked out")); }
        Gap("Change failure rate this week", d.ChangeFailureThisWeek);
        Gap("Change failure rate, four-week trend", d.ChangeFailureTrend);
        Gap("Rollbacks this week", d.RollbacksThisWeek);
        Gap("Rollbacks, four-week weekly average", d.RollbacksWeeklyAverage);
        Gap("Deployments this week", d.DeploymentsThisWeek);
        Gap("Deployments, four-week weekly average", d.DeploymentsWeeklyAverage);
        if (m.Headline.PreviousAt is null) gaps.Add(new DashboardGap("Week-on-week change", "no weekly digest has been sent yet, so there is nothing to compare with"));
        return new DashboardQuality(m.GeneratedAtUtc.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", System.Globalization.CultureInfo.InvariantCulture),
            ["Health: the explainable release risk score", "Gates, milestones: stage gate and milestone tables, UTC days", "Delivery: analytics M10 and M23", "Decisions: the Overview's approvals waiting for a decision"], gaps);
    }
}
