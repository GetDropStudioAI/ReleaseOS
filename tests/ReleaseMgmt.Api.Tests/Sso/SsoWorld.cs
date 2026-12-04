using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Time.Testing;
using ReleaseMgmt.Infrastructure.Sso;
using static ReleaseMgmt.Api.Tests.LifecycleContractTests;

namespace ReleaseMgmt.Api.Tests.Sso;

/// <summary>A host with a frozen, movable clock and recorded fake identity providers behind the sign-in seam, and tenants made by SQL with a signed-in administrator each. Never a live provider.</summary>
internal sealed class SsoWorld : IDisposable
{
    public ApiFactory F { get; }
    public FakeTimeProvider Clock { get; } = new(DateTimeOffset.UtcNow);
    public RoutingSsoHttp Http { get; } = new();
    public string Secrets => Path.Combine(Path.GetDirectoryName(F.DbPath)!, "secrets");
    private const string T = "2026-12-01T00:00:00Z";

    public SsoWorld(params (string Key, string Value)[] settings)
    {
        var dict = settings.ToDictionary(s => s.Key, s => s.Value);
        F = new ApiFactory(settings: dict) { Clock = Clock, ConfigureServices = s => { s.RemoveAll<ISsoHttp>(); s.AddSingleton<ISsoHttp>(Http); } };
        using var started = F.CreateClient();   // starts the host, which creates and migrates the database
    }

    public FakeOidcIdp OidcProvider(string issuer, string clientId, string secret = "s3cr3t-value")
    {
        var p = new FakeOidcIdp(() => Clock.GetUtcNow().UtcDateTime) { Issuer = issuer, ClientId = clientId, ClientSecret = secret };
        Http.Providers.Add(p);
        return p;
    }

    /// <summary>A tenant, its workspace, and an administrator of it signed in through the development login (their account is the tenant's, a member of its workspace only).</summary>
    public async Task<HttpClient> TenantAdmin(string tenantId, string slug, string email = "admin@acme.example", string role = "RTE", string? workspace = null)
    {
        var ws = workspace ?? "w-" + slug;
        Sql(F, $@"INSERT OR IGNORE INTO Tenants(Id,Name,Slug,CreatedAt) VALUES('{tenantId}','{slug}','{slug}','{T}');
                 INSERT OR IGNORE INTO Workspaces(Id,Name,Slug,CreatedAt,TenantId) VALUES('{ws}','{slug} prod','{slug}-prod','{T}','{tenantId}');
                 INSERT INTO Users(Id,Email,DisplayName,Role,TenantId) VALUES('u-{slug}-{role}','{email}','{role} of {slug}','{role}','{tenantId}');
                 INSERT INTO WorkspaceMembers(WorkspaceId,UserId,Role,AddedAt,TenantId) VALUES('{ws}','u-{slug}-{role}','{role}','{T}','{tenantId}');");
        return await As(F, role, email);
    }

    public HttpClient Browser() => F.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false, HandleCookies = true });

    public static async Task<JsonElement> Json(HttpResponseMessage r) => JsonDocument.Parse(await r.Content.ReadAsStringAsync()).RootElement.Clone();
    public static async Task<JsonElement> Ok(HttpResponseMessage r) { Assert.True(r.IsSuccessStatusCode, $"{(int)r.StatusCode} {await r.Content.ReadAsStringAsync()}"); return await Json(r); }

    public static string Where(HttpResponseMessage r) => r.Headers.Location?.ToString() ?? "";

    /// <summary>The reason code a refused sign-in ended on (<c>/?signin=&lt;reason&gt;</c>), or null when it ended on a page of the app.</summary>
    public static string? Reason(HttpResponseMessage r) =>
        Where(r) is { } l && l.Contains("signin=") ? Uri.UnescapeDataString(l[(l.IndexOf("signin=", StringComparison.Ordinal) + 7)..]) : null;

    public long Count(string sql) => long.Parse(Scalar(F, sql));
    public string Dump()
    {
        using var c = new SqliteConnection($"Data Source={F.DbPath};Pooling=False");
        c.Open();
        var sb = new System.Text.StringBuilder();
        var tables = new List<string>();
        using (var t = c.CreateCommand()) { t.CommandText = "SELECT name FROM sqlite_master WHERE type='table' AND name NOT LIKE 'sqlite_%'"; using var r = t.ExecuteReader(); while (r.Read()) tables.Add(r.GetString(0)); }
        foreach (var name in tables)
        {
            using var cmd = c.CreateCommand(); cmd.CommandText = $"SELECT * FROM \"{name}\""; using var r = cmd.ExecuteReader();
            while (r.Read()) for (var i = 0; i < r.FieldCount; i++) sb.Append(r.IsDBNull(i) ? "" : Convert.ToString(r.GetValue(i))).Append('|');
        }
        return sb.ToString();
    }

    public void Dispose() => F.Dispose();
}
