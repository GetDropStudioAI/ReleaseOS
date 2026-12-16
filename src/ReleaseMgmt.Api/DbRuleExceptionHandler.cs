using Microsoft.AspNetCore.Diagnostics;
using ReleaseMgmt.Domain.Services;
using ReleaseMgmt.Infrastructure.Services;

namespace ReleaseMgmt.Api;

/// <summary>Safety net (CLAUDE.md rule 1): a trigger abort or constraint failure that escapes a service becomes 422 DbRule, never a 500.</summary>
public sealed class DbRuleExceptionHandler : IExceptionHandler
{
    public async ValueTask<bool> TryHandleAsync(HttpContext ctx, Exception ex, CancellationToken ct)
    {
        if (ex is Endpoints.PreconditionRequiredException)
        {
            ctx.Response.StatusCode = StatusCodes.Status428PreconditionRequired;
            await ctx.Response.WriteAsJsonAsync(new { guard = "PreconditionRequired", message = ex.Message }, ct);
            return true;
        }
        if (ex is BadHttpRequestException bad)   // a missing query value or malformed body is the client's mistake: keep Kestrel's 4xx instead of the handler's 500 (REOS-53)
        {
            ctx.Response.StatusCode = bad.StatusCode;
            await ctx.Response.WriteAsJsonAsync(new { guard = "BadRequest", message = "The request could not be read: a required value is missing or the body is not valid" }, ct);
            return true;
        }
        if (ex is ReleaseMgmt.Infrastructure.Persistence.WorkspaceBoundaryException or ReleaseMgmt.Infrastructure.Persistence.TenantBoundaryException)   // REOS-105 and REOS-199: a row of another workspace or tenant is a row that does not exist here
        {
            ctx.Response.StatusCode = StatusCodes.Status404NotFound;
            await ctx.Response.WriteAsJsonAsync(new { guard = "NotFound", message = "Not found" }, ct);
            return true;
        }
        if (ex is ReleaseMgmt.Domain.Secrets.SecretTenantMismatchException)   // REOS-202: a secret or key of another tenant is one that does not exist here
        {
            ctx.Response.StatusCode = StatusCodes.Status404NotFound;
            await ctx.Response.WriteAsJsonAsync(new { guard = "NotFound", message = "Not found" }, ct);
            return true;
        }
        if (ex is ReleaseMgmt.Domain.Secrets.TenantKeyDestroyedException or ReleaseMgmt.Domain.Secrets.SecretUnreadableException)   // REOS-202: readable, never a 500, never a value
        {
            ctx.Response.StatusCode = StatusCodes.Status422UnprocessableEntity;
            await ctx.Response.WriteAsJsonAsync(new { guard = ex is ReleaseMgmt.Domain.Secrets.TenantKeyDestroyedException ? ReleaseMgmt.Domain.Secrets.SecretGuards.TenantKeyDestroyed : "SecretUnreadable", message = ex.Message }, ct);
            return true;
        }
        if (ex is ReleaseMgmt.Infrastructure.Persistence.ProviderNotSupportedException)   // REOS-198: a feature still written for SQLite only, asked of a Postgres host
        {
            ctx.Response.StatusCode = StatusCodes.Status501NotImplemented;
            await ctx.Response.WriteAsJsonAsync(new { guard = ReleaseMgmt.Infrastructure.Persistence.ProviderNotSupportedException.Guard, message = ex.Message }, ct);
            return true;
        }
        if (!DbRules.TryGetMessage(ex, out var message)) return false;
        ctx.Response.StatusCode = StatusCodes.Status422UnprocessableEntity;
        await ctx.Response.WriteAsJsonAsync(new { guard = Guards.DbRule, message }, ct);
        return true;
    }
}
