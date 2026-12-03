using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using ReleaseMgmt.Domain.Sync;

namespace ReleaseMgmt.Infrastructure.Sync;

/// <summary>The change request ServiceNow holds: its sys_id and number, and what its approval and state fields say now.</summary>
public sealed record ServiceNowChange(string SysId, string Number, string? Approval, string? State);

/// <summary>
/// What ReleaseOS sends to ServiceNow's Change Management REST API (<c>sn_chg_rest</c>, REOS-169). A Create looks the change request up by its correlation id first, so a retry after a lost response
/// finds it and does not make a second; an Update and a Close are PATCHes of values, which are repeatable. Failures are <see cref="ConnectorException"/>s whose messages carry the status class only.
/// </summary>
public interface IServiceNowWriter
{
    /// <summary>The change request whose correlation_id is <paramref name="correlationId"/>, or null.</summary>
    Task<ServiceNowChange?> FindAsync(string correlationId, CancellationToken ct);
    /// <summary>Creates a change request on <paramref name="changeType"/> (and, for a standard change, from the template) with the model, the fields and the correlation id.</summary>
    Task<ServiceNowChange> CreateAsync(string changeType, string? standardTemplateId, string changeModel, string fieldsJson, string correlationId, CancellationToken ct);
    /// <summary>Sets the fields (a JSON object of strings) on the change request.</summary>
    Task PatchAsync(string sysId, string fieldsJson, CancellationToken ct);
    /// <summary>Reads the change request (its approval and state), for the CAB approval input.</summary>
    Task<ServiceNowChange> GetAsync(string sysId, CancellationToken ct);
}

public interface IServiceNowWriterFactory
{
    /// <summary>Throws <see cref="ConnectorException"/> (Auth) when no write credentials are stored or they cannot be read; (Network) when the instance URL is not allowed.</summary>
    Task<IServiceNowWriter> CreateAsync(string instanceBaseUrl, CancellationToken ct);
}

public static class ServiceNowWritebackConfig
{
    public const string EnabledKey = "Connectors:ServiceNow:Writeback:Enabled", IntervalKey = "Connectors:ServiceNow:Writeback:IntervalSeconds", MaxAttemptsKey = "Connectors:ServiceNow:Writeback:MaxAttempts",
        CabIntervalKey = "Connectors:ServiceNow:Writeback:CabIntervalSeconds", TokenPathKey = "Connectors:ServiceNow:TokenPath";

    /// <summary>The host kill switch: false stops every write (and every read for CAB approval) in every workspace whatever a workspace's setting says.</summary>
    public static bool HostEnabled(IConfiguration c) => !string.Equals(c[EnabledKey], "false", StringComparison.OrdinalIgnoreCase);
    public static int MaxAttempts(IConfiguration c) => int.TryParse(c[MaxAttemptsKey], out var n) ? Math.Clamp(n, 1, 20) : 5;
    public static TimeSpan Interval(IConfiguration c) => TimeSpan.FromSeconds(Seconds(c[IntervalKey], 30, 0.05, 3600));
    /// <summary>How often a change request's CAB approval is read back (per change request).</summary>
    public static TimeSpan CabInterval(IConfiguration c) => TimeSpan.FromSeconds(Seconds(c[CabIntervalKey], 300, 0, 86400));
    public static string TokenPath(IConfiguration c) => (c[TokenPathKey] ?? "oauth_token.do").TrimStart('/');
    private static double Seconds(string? s, double dflt, double min, double max) =>
        double.TryParse(s, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var v) ? Math.Clamp(v, min, max) : dflt;
}

public sealed class ServiceNowChangeWriter(ConnectorHttp http, Func<CancellationToken, Task<string>> authorization, Func<CancellationToken, Task>? renewAfterRefusal = null) : IServiceNowWriter
{
    private static readonly JsonSerializerOptions Opt = new(JsonSerializerDefaults.Web);

    private async Task<JsonDocument> SendAsync(HttpMethod method, string relative, string? bodyJson, CancellationToken ct)
    {
        for (var attempt = 0; ; attempt++)
        {
            var auth = await authorization(ct);
            try
            {
                HttpContent? content = bodyJson is null ? null : new StringContent(bodyJson, Encoding.UTF8, "application/json");
                return await http.SendJsonAsync(method, relative, content, auth, ct, allowEmpty: true);
            }
            catch (ConnectorException ex) when (ex.Kind == ConnectorErrorKind.Auth && attempt == 0 && renewAfterRefusal is not null)
            {
                await renewAfterRefusal(ct);   // a token that expired early: one fresh token, then the request again
            }
        }
    }

    private static string SysIdPath(string sysId)
    {
        if (!ServiceNowWritebackRules.IsSysId(sysId)) throw new ConnectorException(ConnectorErrorKind.NotFound, "The stored ServiceNow sys_id is not a sys_id");
        return sysId;
    }

    public async Task<ServiceNowChange?> FindAsync(string correlationId, CancellationToken ct)
    {
        using var doc = await SendAsync(HttpMethod.Get, $"api/sn_chg_rest/change?sysparm_query={Uri.EscapeDataString("correlation_id=" + correlationId)}&sysparm_limit=1", null, ct);
        if (!doc.RootElement.TryGetProperty("result", out var r)) return null;
        if (r.ValueKind == JsonValueKind.Array) return r.GetArrayLength() == 0 ? null : Read(r[0]);
        return r.ValueKind == JsonValueKind.Object && r.EnumerateObject().Any() ? Read(r) : null;
    }

    public async Task<ServiceNowChange> CreateAsync(string changeType, string? standardTemplateId, string changeModel, string fieldsJson, string correlationId, CancellationToken ct)
    {
        if (!ServiceNowChangeTypes.All.Contains(changeType)) throw new ConnectorException(ConnectorErrorKind.Parse, "The change type is not normal, standard or emergency");
        if (!ServiceNowWritebackRules.IsSysId(changeModel)) throw new ConnectorException(ConnectorErrorKind.Parse, "The change model is not a sys_id");
        string path;
        if (changeType == ServiceNowChangeTypes.Standard)
        {
            if (!ServiceNowWritebackRules.IsSysId(standardTemplateId)) throw new ConnectorException(ConnectorErrorKind.Parse, "A standard change needs its template's sys_id");
            path = $"api/sn_chg_rest/change/standard/{standardTemplateId}";
        }
        else path = $"api/sn_chg_rest/change/{changeType}";
        var body = JsonSerializer.Deserialize<Dictionary<string, string>>(fieldsJson, Opt) ?? [];
        body["chg_model"] = changeModel;
        body["correlation_id"] = correlationId;
        using var doc = await SendAsync(HttpMethod.Post, path, JsonSerializer.Serialize(body, Opt), ct);
        if (!doc.RootElement.TryGetProperty("result", out var r) || r.ValueKind != JsonValueKind.Object) throw new ConnectorException(ConnectorErrorKind.Parse, "ServiceNow's answer to the create has no result");
        return Read(r);
    }

    public async Task PatchAsync(string sysId, string fieldsJson, CancellationToken ct)
    {
        using var _ = await SendAsync(HttpMethod.Patch, $"api/sn_chg_rest/change/{SysIdPath(sysId)}", fieldsJson, ct);
    }

    public async Task<ServiceNowChange> GetAsync(string sysId, CancellationToken ct)
    {
        using var doc = await SendAsync(HttpMethod.Get, $"api/sn_chg_rest/change/{SysIdPath(sysId)}", null, ct);
        if (!doc.RootElement.TryGetProperty("result", out var r) || r.ValueKind != JsonValueKind.Object) throw new ConnectorException(ConnectorErrorKind.Parse, "ServiceNow's answer has no result");
        return Read(r);
    }

    /// <summary>sn_chg_rest answers every field as <c>{"display_value": ..., "value": ...}</c>; a plain string (the Table API's shape) is accepted too.</summary>
    private static string? Field(JsonElement row, string name)
    {
        if (row.ValueKind != JsonValueKind.Object || !row.TryGetProperty(name, out var v)) return null;
        if (v.ValueKind == JsonValueKind.String) return v.GetString();
        if (v.ValueKind == JsonValueKind.Object && v.TryGetProperty("value", out var inner) && inner.ValueKind == JsonValueKind.String) return inner.GetString();
        return null;
    }

    private static ServiceNowChange Read(JsonElement row)
    {
        var sysId = Field(row, "sys_id");
        var number = Field(row, "number");
        if (!ServiceNowWritebackRules.IsSysId(sysId) || number is null || !ExternalKeys.IsServiceNowChange(number))
            throw new ConnectorException(ConnectorErrorKind.Parse, "ServiceNow's answer has no usable sys_id and change number");
        var state = Field(row, "state");
        return new(sysId!, number, Field(row, "approval"), state is null ? null : ExternalKeys.ChangeStateName(state));
    }
}

public sealed class ServiceNowWriterFactory(IHttpClientFactory httpFactory, ICredentialStore credentials, SyncOptions options, TimeProvider time, IHostEnvironment env, IConfiguration config,
    Func<System.Net.IPAddress, bool>? isBlockedAddress = null) : IServiceNowWriterFactory
{
    public async Task<IServiceNowWriter> CreateAsync(string instanceBaseUrl, CancellationToken ct)
    {
        var problem = ConnectorUrlPolicy.Validate(instanceBaseUrl, env.IsDevelopment(), options, isBlockedAddress);
        if (problem is not null) throw new ConnectorException(ConnectorErrorKind.Network, $"The ServiceNow base URL is not allowed: {problem}");
        var creds = await credentials.GetAsync(ExternalKeys.ServiceNowWriteSlot, ct)
            ?? throw new ConnectorException(ConnectorErrorKind.Auth, "No ServiceNow write credentials are stored; enter the OAuth client for write-back on the Integrations screen");
        if (creds.Kind != ConnectorCredentials.OAuth) throw new ConnectorException(ConnectorErrorKind.Auth, $"The stored ServiceNow write credentials are of kind {creds.Kind}; write-back uses OAuth client credentials");
        var http = new ConnectorHttp(httpFactory, options, time, "ServiceNow", ConnectorUrlPolicy.Normalize(instanceBaseUrl));
        var tokens = new ClientCredentialsToken(http, creds, time, ServiceNowWritebackConfig.TokenPath(config));
        return new ServiceNowChangeWriter(http, async ct2 => "Bearer " + await tokens.GetAsync(ct2, force: false), ct2 => tokens.GetAsync(ct2, force: true));
    }
}

/// <summary>
/// OAuth client-credentials token for one writer (one pass): fetched when first needed and kept until shortly before it expires. The client secret is sent to the instance's own token endpoint only and is never logged or returned.
/// </summary>
internal sealed class ClientCredentialsToken(ConnectorHttp http, ConnectorCredentials credentials, TimeProvider time, string tokenPath)
{
    private string? _bearer;
    private DateTime _until;
    private readonly SemaphoreSlim _gate = new(1, 1);

    public async Task<string> GetAsync(CancellationToken ct, bool force)
    {
        await _gate.WaitAsync(ct);
        try
        {
            var now = time.GetUtcNow().UtcDateTime;
            if (!force && _bearer is not null && now < _until) return _bearer;
            using var form = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["grant_type"] = "client_credentials", ["client_id"] = credentials.Username, ["client_secret"] = credentials.Secret,
            });
            JsonDocument doc;
            try { doc = await http.SendJsonAsync(HttpMethod.Post, tokenPath, form, null, ct); }
            catch (ConnectorException ex) when (ex.HttpStatus is 400 or 401 or 403)
            {
                throw new ConnectorException(ConnectorErrorKind.Auth, $"ServiceNow refused the OAuth client (HTTP {ex.HttpStatus}); check the client id and secret", ex.HttpStatus);
            }
            using (doc)
            {
                var r = doc.RootElement;
                var token = r.ValueKind == JsonValueKind.Object && r.TryGetProperty("access_token", out var a) && a.ValueKind == JsonValueKind.String ? a.GetString() : null;
                if (token is null || !ServiceNowConnector.IsBearerToken(token)) throw new ConnectorException(ConnectorErrorKind.Auth, "ServiceNow's OAuth answer has no usable access token");
                var life = r.TryGetProperty("expires_in", out var e) && e.TryGetInt32(out var s) ? s : 60;
                _bearer = token; _until = now.AddSeconds(Math.Max(10, life - 30));
                return token;
            }
        }
        finally { _gate.Release(); }
    }
}
