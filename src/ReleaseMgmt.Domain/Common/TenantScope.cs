namespace ReleaseMgmt.Domain.Common;

public static class TenantIds
{
    /// <summary>The tenant that holds every install from before tenants (REOS-199); db/schema.sql creates its row in every database.</summary>
    public const string Default = "default";
}

/// <summary>
/// The current tenant of the code that is running (REOS-199, D45, D66): the customer above workspaces. A request enters the tenant of the signed-in
/// person's account (<c>Users.TenantId</c>, read by the server after authentication; no header, query value or cookie names a tenant). A database
/// context captures it when it is created: its query filters then show only that tenant's rows and every row it writes is stamped with it.
/// Outside any tenant nothing is filtered by tenant (start-up, background services, key-authenticated entry points that already name a workspace):
/// rows are then stamped with the tenant of their workspace, and the database refuses a row whose tenant is not its workspace's.
/// <para>Strict mode (<c>Tenancy:RequireTenantContext</c>, on for the multi-tenant SaaS edition) fails fast instead: a context created with no tenant, no
/// workspace and no explicit <see cref="HostWide"/> throws <see cref="TenantContextMissingException"/>, so a query that forgot its tenant is a test failure, not a leak.</para>
/// </summary>
public static class TenantScope
{
    private static readonly AsyncLocal<string?> Ambient = new();
    private static readonly AsyncLocal<bool> Host = new();
    private static readonly AsyncLocal<bool?> StrictOverride = new();
    private static volatile bool _strict;

    /// <summary>The tenant entered on this flow, or null outside any.</summary>
    public static string? Current => Ambient.Value;

    /// <summary>True inside <see cref="HostWide"/>: the code declared that it works across tenants (accounts, backups, the outer loop of a background service).</summary>
    public static bool IsHostWide => Host.Value;

    /// <summary>Process-wide default of strict mode, set once at start-up from configuration.</summary>
    public static bool Strict { get => _strict; set => _strict = value; }

    public static bool IsStrict => StrictOverride.Value ?? _strict;

    /// <summary>Enters a tenant until the returned handle is disposed (the previous scope comes back). Synchronous on purpose: the value then flows to everything the caller awaits afterwards.</summary>
    public static IDisposable Enter(string tenantId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tenantId);
        var restore = new Restore(Ambient.Value, Host.Value, StrictOverride.Value);
        Ambient.Value = tenantId;
        Host.Value = false;
        return restore;
    }

    /// <summary>Declares host-wide work (no tenant, on purpose) until disposed.</summary>
    public static IDisposable HostWide()
    {
        var restore = new Restore(Ambient.Value, Host.Value, StrictOverride.Value);
        Ambient.Value = null;
        Host.Value = true;
        return restore;
    }

    /// <summary>Turns strict mode on or off on this flow only (tests; the process-wide default stays).</summary>
    public static IDisposable OverrideStrict(bool strict)
    {
        var restore = new Restore(Ambient.Value, Host.Value, StrictOverride.Value);
        StrictOverride.Value = strict;
        return restore;
    }

    private sealed class Restore(string? tenant, bool host, bool? strict) : IDisposable
    {
        private bool _done;
        public void Dispose()
        {
            if (_done) return;
            _done = true;
            Ambient.Value = tenant;
            Host.Value = host;
            StrictOverride.Value = strict;
        }
    }
}

/// <summary>Strict mode: a database context was created on a flow that has no tenant, no workspace and no <see cref="TenantScope.HostWide"/> declaration.</summary>
public sealed class TenantContextMissingException()
    : InvalidOperationException("A database context was created without a tenant context (Tenancy:RequireTenantContext is on): enter the person's tenant, a workspace, or declare the work host-wide");
