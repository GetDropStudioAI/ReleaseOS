using System.Reflection;
using ReleaseMgmt.Domain.Common;
using Xunit.Sdk;

[assembly: ReleaseMgmt.Api.Tests.PostgresTestThreadHostWide]

namespace ReleaseMgmt.Api.Tests;

/// <summary>
/// REOS-229: on Postgres the host's database contexts are held by the tenant row-level-security policies (application role), and a flow that entered nothing fails RE002. Many tests call a service directly from the
/// test method (no request, no workspace entered): the counterpart of SQLite's "no scope, no filter". For those the <b>test method itself</b> is host-wide (host role), declared once here for the whole assembly (an ambient value set
/// inside a helper would not reach the test that awaited it). Requests do not inherit it (TestServer does not preserve the client's execution context), so a request that forgets its scope, or a background pass inside a workspace
/// whose tenant is not known, still fails RE002 in this suite. SQLite: nothing is declared.
/// </summary>
[AttributeUsage(AttributeTargets.Assembly)]
public sealed class PostgresTestThreadHostWideAttribute : BeforeAfterTestAttribute
{
    private IDisposable? _scope;
    public override void Before(MethodInfo methodUnderTest) { if (PgTestDb.Enabled) _scope = TenantScope.HostWide(); }
    public override void After(MethodInfo methodUnderTest) { _scope?.Dispose(); _scope = null; }
}
