using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using ReleaseMgmt.Domain.Common;
using ReleaseMgmt.Domain.Entities;
using ReleaseMgmt.Domain.Services;
using ReleaseMgmt.Infrastructure.Persistence;
using ReleaseMgmt.Infrastructure.Services;

namespace ReleaseMgmt.Infrastructure.Sso;

/// <summary>Why a SCIM bearer token was or was not accepted (never says anything about another tenant).</summary>
public enum ScimDenial { None, Malformed, Unknown, Revoked, Expired, TenantSuspended }
public sealed record ScimAuthentication(string? TenantId, ScimDenial Denial, string? TokenId = null, string? TokenName = null);

/// <summary>
/// SCIM 2.0 (RFC 7643/7644) Users and Groups for one tenant (REOS-200). The tenant is the bearer token's (<see cref="TenantScope"/>, entered by the caller from the token, never from the URL or the body), so a token reaches
/// its own tenant's people and no other's: another tenant's id answers 404 exactly as an id that does not exist. SECURITY RULES: nothing here grants a role by default. A person created over SCIM exists but is INACTIVE until a
/// group of theirs is listed in <c>TenantGroupRoleMappings</c> (<see cref="ScimRoleSync"/>); a DELETE or <c>active:false</c> deprovisions (the account is kept for the audit trail and ends all access; sessions are closed at once and
/// API tokens, calendar feeds and sign-in all check the account's activity). Every write bumps Version and writes one audit row in its transaction (CLAUDE.md rule 3), acted by the identity provider (null actor).
/// Attributes ReleaseOS does not store (titles, phone numbers, addresses) are accepted and ignored, as RFC 7644 allows and identity providers require.
/// </summary>
public sealed class ScimService(IDbContextFactory<ReleaseDbContext> dbf, TimeProvider time, ISessionEvictor? evictor = null, IRealtimePublisher? realtime = null) : ServiceBase(dbf, time, realtime)
{
    public const string UserSchema = "urn:ietf:params:scim:schemas:core:2.0:User", GroupSchema = "urn:ietf:params:scim:schemas:core:2.0:Group", ListSchema = "urn:ietf:params:scim:api:messages:2.0:ListResponse",
        ErrorSchema = "urn:ietf:params:scim:api:messages:2.0:Error", PatchSchema = "urn:ietf:params:scim:api:messages:2.0:PatchOp";
    public const int MaxCount = 200;
    private readonly IDbContextFactory<ReleaseDbContext> _dbf = dbf;
    private static string Tenant => SsoTenants.Current;
    private static ServiceResult<T> Bad<T>(string scimType, string detail) => ServiceResult<T>.Fail(new GuardFailure(scimType, detail));
    private static readonly TimeSpan TouchEvery = TimeSpan.FromMinutes(1);

    // ---- the token ----------------------------------------------------------------------------------------------------------------------

    public static bool LooksLikeToken(string? t) => t is { Length: >= 20 and <= 128 } && t.StartsWith(TenantSsoService.ScimTokenPrefix, StringComparison.Ordinal) && t.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-');

    /// <summary>The tenant a presented bearer token belongs to, or why not. Only the SHA-256 of the token is looked up (CLAUDE.md rule 11), outside any tenant (the token says which one).</summary>
    public async Task<ScimAuthentication> AuthenticateAsync(string? token, CancellationToken ct = default)
    {
        if (!LooksLikeToken(token)) return new(null, ScimDenial.Malformed);
        var hash = TenantSsoService.HashToken(token!);
        using var _ = TenantScope.HostWide();
        using var __ = WorkspaceScope.HostWide();
        await using var db = await _dbf.CreateDbContextAsync(ct);
        var t = await db.Set<ScimTokens>().AsNoTracking().SingleOrDefaultAsync(x => x.TokenSha256 == hash, ct);
        if (t is null) return new(null, ScimDenial.Unknown);
        ScimAuthentication Denied(ScimDenial d) => new(t.TenantId, d, t.Id, t.Name);
        var now = Now;
        if (t.RevokedAt is not null) return Denied(ScimDenial.Revoked);
        if (t.ExpiresAt is { } e && e <= now) return Denied(ScimDenial.Expired);
        if (!await db.Set<Tenants>().AsNoTracking().AnyAsync(x => x.Id == t.TenantId && x.Status == "Active", ct)) return Denied(ScimDenial.TenantSuspended);
        if (t.LastUsedAt is null || now - t.LastUsedAt >= TouchEvery)
            await db.Set<ScimTokens>().Where(x => x.Id == t.Id).ExecuteUpdateAsync(s => s.SetProperty(x => x.LastUsedAt, now), ct);
        return new(t.TenantId, ScimDenial.None, t.Id, t.Name);
    }

    // ---- helpers ------------------------------------------------------------------------------------------------------------------------

    private static string Iso(DateTime t) => t.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);
    private static string? Str(JsonNode? n) => n is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

    private static bool? Bool(JsonNode? n) => n switch
    {
        JsonValue v when v.TryGetValue<bool>(out var b) => b,
        JsonValue v when v.TryGetValue<string>(out var s) && s.Equals("true", StringComparison.OrdinalIgnoreCase) => true,
        JsonValue v when v.TryGetValue<string>(out var s) && s.Equals("false", StringComparison.OrdinalIgnoreCase) => false,
        _ => null,
    };

    private async Task<string?> WorkspaceAsync(ReleaseDbContext db, CancellationToken ct)
    {
        var pref = await db.Set<TenantIdentityProviders>().AsNoTracking().Select(p => p.DefaultWorkspaceId).FirstOrDefaultAsync(ct);
        return await SsoTenants.WorkspaceAsync(db, Tenant, pref, ct);
    }

    private static string Location(string baseUrl, string kind, string id) => $"{baseUrl}/{kind}/{id}";

    private sealed record UserState(string UserName, string? ExternalId, string? DisplayName, string? Email, bool Active);

    private async Task<JsonObject> UserJsonAsync(ReleaseDbContext db, Users u, ScimUsers su, string baseUrl, CancellationToken ct)
    {
        var groups = await (from m in db.Set<ScimGroupMembers>() join g in db.Set<ScimGroups>() on m.GroupId equals g.Id where m.UserId == u.Id orderby g.DisplayName select new { g.Id, g.DisplayName }).ToListAsync(ct);
        var r = new JsonObject
        {
            ["schemas"] = new JsonArray(UserSchema), ["id"] = u.Id,
            ["userName"] = su.UserName, ["name"] = new JsonObject { ["formatted"] = u.DisplayName }, ["displayName"] = u.DisplayName,
            ["emails"] = new JsonArray(new JsonObject { ["value"] = u.Email, ["type"] = "work", ["primary"] = true }),
            ["active"] = su.Active,
            ["groups"] = new JsonArray([.. groups.Select(g => (JsonNode)new JsonObject { ["value"] = g.Id, ["display"] = g.DisplayName, ["$ref"] = Location(baseUrl, "Groups", g.Id) })]),
            ["meta"] = new JsonObject { ["resourceType"] = "User", ["created"] = Iso(su.ProvisionedAt), ["lastModified"] = Iso(su.LastSyncedAt), ["location"] = Location(baseUrl, "Users", u.Id), ["version"] = $"W/\"{su.Version}\"" },
        };
        if (su.ExternalId is not null) r["externalId"] = su.ExternalId;
        return r;
    }

    private async Task<JsonObject> GroupJsonAsync(ReleaseDbContext db, ScimGroups g, string baseUrl, CancellationToken ct)
    {
        var members = await (from m in db.Set<ScimGroupMembers>() join s in db.Set<ScimUsers>() on m.UserId equals s.UserId where m.GroupId == g.Id orderby s.UserName select new { m.UserId, s.UserName }).ToListAsync(ct);
        var r = new JsonObject
        {
            ["schemas"] = new JsonArray(GroupSchema), ["id"] = g.Id, ["displayName"] = g.DisplayName,
            ["members"] = new JsonArray([.. members.Select(m => (JsonNode)new JsonObject { ["value"] = m.UserId, ["display"] = m.UserName, ["$ref"] = Location(baseUrl, "Users", m.UserId) })]),
            ["meta"] = new JsonObject { ["resourceType"] = "Group", ["created"] = Iso(g.CreatedAt), ["lastModified"] = Iso(g.LastChangedAt), ["location"] = Location(baseUrl, "Groups", g.Id), ["version"] = $"W/\"{g.Version}\"" },
        };
        if (g.ExternalId is not null) r["externalId"] = g.ExternalId;
        return r;
    }

    private static readonly Regex FilterRx = new("""^\s*(?<attr>[A-Za-z.]+)\s+eq\s+"(?<value>(?:[^"\\]|\\.)*)"\s*$""", RegexOptions.Compiled | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(200));

    /// <summary>Only <c>attr eq "value"</c> (what identity providers send to look a person up); anything else is a 400 invalidFilter, never a silent full list.</summary>
    private static bool TryFilter(string? filter, string[] allowed, out string? attr, out string? value)
    {
        attr = value = null;
        if (string.IsNullOrWhiteSpace(filter)) return true;
        var m = FilterRx.Match(filter);
        if (!m.Success) return false;
        attr = allowed.FirstOrDefault(a => a.Equals(m.Groups["attr"].Value, StringComparison.OrdinalIgnoreCase));
        value = m.Groups["value"].Value.Replace("\\\"", "\"").Replace("\\\\", "\\");
        return attr is not null;
    }

    // ---- users ---------------------------------------------------------------------------------------------------------------------------

    public async Task<ServiceResult<(int Total, List<JsonObject> Page)>> ListUsersAsync(string? filter, int startIndex, int count, string baseUrl, CancellationToken ct = default)
    {
        if (!TryFilter(filter, ["userName", "externalId", "id"], out var attr, out var value)) return Bad<(int, List<JsonObject>)>("invalidFilter", "Only filters of the form userName eq \"value\" (or externalId, id) are supported");
        await using var db = await OpenAsync(ct);
        var q = from s in db.Set<ScimUsers>().AsNoTracking() join u in db.Set<Users>().AsNoTracking() on s.UserId equals u.Id select new { s, u };
        if (attr == "userName") q = q.Where(x => x.s.UserName == value);   // COLLATE NOCASE
        else if (attr == "externalId") q = q.Where(x => x.s.ExternalId == value);
        else if (attr == "id") q = q.Where(x => x.u.Id == value);
        var total = await q.CountAsync(ct);
        count = Math.Clamp(count, 0, MaxCount);
        var rows = count == 0 ? [] : await q.OrderBy(x => x.s.UserName).Skip(Math.Max(0, startIndex - 1)).Take(count).ToListAsync(ct);
        var page = new List<JsonObject>();
        foreach (var x in rows) page.Add(await UserJsonAsync(db, x.u, x.s, baseUrl, ct));
        return ServiceResult<(int, List<JsonObject>)>.Ok((total, page));
    }

    public async Task<ServiceResult<JsonObject>> GetUserAsync(string id, string baseUrl, CancellationToken ct = default)
    {
        await using var db = await OpenAsync(ct);
        var s = await db.Set<ScimUsers>().AsNoTracking().SingleOrDefaultAsync(x => x.UserId == id, ct);
        var u = s is null ? null : await db.Set<Users>().AsNoTracking().SingleAsync(x => x.Id == id, ct);
        return s is null || u is null ? ServiceResult<JsonObject>.NotFound("User") : ServiceResult<JsonObject>.Ok(await UserJsonAsync(db, u, s, baseUrl, ct));
    }

    private static string? EmailOf(JsonObject body, string userName)
    {
        string? primary = null, first = null;
        if (body["emails"] is JsonArray emails)
            foreach (var e in emails.OfType<JsonObject>())
            {
                var v = Str(e["value"]);
                if (v is null) continue;
                first ??= v;
                if (Bool(e["primary"]) == true) primary ??= v;
            }
        return primary ?? first ?? (userName.Contains('@') ? userName : null);
    }

    private static string? DisplayNameOf(JsonObject body)
    {
        if (Str(body["displayName"]) is { Length: > 0 } d) return d;
        if (body["name"] is JsonObject n)
        {
            if (Str(n["formatted"]) is { Length: > 0 } f) return f;
            var composed = string.Join(' ', new[] { Str(n["givenName"]), Str(n["familyName"]) }.Where(x => !string.IsNullOrWhiteSpace(x)));
            if (composed.Length > 0) return composed;
        }
        return null;
    }

    public async Task<ServiceResult<JsonObject>> CreateUserAsync(JsonObject body, string baseUrl, CancellationToken ct = default)
    {
        var ended = new List<string>();
        var r = await RunAsync(async db =>
        {
            var userName = Str(body["userName"])?.Trim();
            if (string.IsNullOrEmpty(userName) || userName.Length > 320) return Bad<JsonObject>("invalidValue", "userName is required (the person's email address, up to 320 characters)");
            var email = EmailOf(body, userName)?.Trim();
            if (string.IsNullOrEmpty(email) || !email.Contains('@') || email.Length > 320) return Bad<JsonObject>("invalidValue", "The person needs an email address: send it as userName or in emails");
            var externalId = Str(body["externalId"])?.Trim();
            if (externalId is { Length: > 255 }) return Bad<JsonObject>("invalidValue", "externalId is at most 255 characters");
            var display = (DisplayNameOf(body) ?? email).Trim();
            if (display.Length > 200) display = display[..200];
            var active = Bool(body["active"]) ?? true;
            var ws = await WorkspaceAsync(db, ct);
            if (ws is null) return Bad<JsonObject>("invalidValue", "The organisation has no workspace for provisioned people");
            var now = Now;

            if (await db.Set<ScimUsers>().AnyAsync(s => s.UserName == userName || (externalId != null && s.ExternalId == externalId), ct)) return Bad<JsonObject>("uniqueness", "That person has already been provisioned");
            if (await db.Set<Users>().IgnoreQueryFilters().AnyAsync(u => u.Email == email && u.TenantId != Tenant, ct)) return Bad<JsonObject>("uniqueness", "That email address is already in use");   // the same answer whoever holds it
            var user = await db.Set<Users>().SingleOrDefaultAsync(u => u.Email == email, ct);
            string action;
            if (user is null)
            {
                user = new Users { Id = Ids.New(), Email = email, DisplayName = display, Role = Roles.Viewer, IsActive = false, TenantId = Tenant };   // inactive, with the lowest role as the column's placeholder, until a mapped group gives one
                db.Set<Users>().Add(user); action = "Provision";
            }
            else action = "Link";   // an account the tenant already had: the identity provider now manages it (its role still comes only from the table)
            db.Set<ScimUsers>().Add(new ScimUsers { UserId = user.Id, UserName = userName, ExternalId = string.IsNullOrEmpty(externalId) ? null : externalId, Active = active, ProvisionedAt = now, DeprovisionedAt = active ? null : now, LastSyncedAt = now, TenantId = Tenant });
            ScimRoleSync.Audit(db, ws, "ScimUser", user.Id, action, null, new { userName, user.Email, displayName = display, active }, now, "scim");
            await db.SaveChangesAsync(ct);
            ended.AddRange(await ScimRoleSync.RecomputeAsync(db, Tenant, ws, [user.Id], now, "scim " + action.ToLowerInvariant(), ct));
            await db.SaveChangesAsync(ct);
            return ServiceResult<JsonObject>.Ok(await UserJsonAsync(db, user, await db.Set<ScimUsers>().SingleAsync(s => s.UserId == user.Id, ct), baseUrl, ct));
        }, ct);
        Evict(ended);
        return r;
    }

    public Task<ServiceResult<JsonObject>> ReplaceUserAsync(string id, JsonObject body, string baseUrl, CancellationToken ct = default) =>
        ChangeUserAsync(id, baseUrl, (su, u) =>
        {
            var userName = Str(body["userName"])?.Trim();
            if (string.IsNullOrEmpty(userName)) return (null, "userName is required");
            var email = EmailOf(body, userName)?.Trim() ?? u.Email;
            return (new UserState(userName, Str(body["externalId"])?.Trim(), DisplayNameOf(body) ?? u.DisplayName, email, Bool(body["active"]) ?? true), null);
        }, "Replace", ct);

    public Task<ServiceResult<JsonObject>> PatchUserAsync(string id, JsonObject body, string baseUrl, CancellationToken ct = default) =>
        ChangeUserAsync(id, baseUrl, (su, u) =>
        {
            if (body["Operations"] is not JsonArray ops || ops.Count == 0) return (null, "A PATCH needs Operations");
            var st = new UserState(su.UserName, su.ExternalId, u.DisplayName, u.Email, su.Active);
            foreach (var op in ops.OfType<JsonObject>())
            {
                var kind = (Str(op["op"]) ?? "").ToLowerInvariant();
                if (kind is not ("add" or "replace" or "remove")) return (null, "op must be add, replace or remove");
                var path = Str(op["path"]);
                var value = op["value"];
                if (path is null)
                {
                    if (value is not JsonObject attrs) return (null, "A PATCH without a path needs an object value");
                    foreach (var (k, v) in attrs) { var (next, err) = ApplyAttr(st, k, v, kind == "remove"); if (err is not null) return (null, err); st = next!; }
                }
                else { var (next, err) = ApplyAttr(st, path, value, kind == "remove"); if (err is not null) return (null, err); st = next!; }
            }
            return (st, null);
        }, "Patch", ct);

    private static (UserState? State, string? Error) ApplyAttr(UserState st, string path, JsonNode? v, bool remove)
    {
        var p = path.Trim();
        var key = Regex.Replace(p, @"\[[^\]]*\]", "", RegexOptions.None, TimeSpan.FromMilliseconds(200)).ToLowerInvariant();   // emails[type eq "work"].value -> emails.value
        switch (key)
        {
            case "active":
                if (remove) return (null, "active cannot be removed");
                return Bool(v) is { } b ? (st with { Active = b }, null) : (null, "active must be true or false");
            case "username":
                return Str(v)?.Trim() is { Length: > 0 } un && !remove ? (st with { UserName = un }, null) : (null, "userName needs a value");
            case "externalid":
                return (st with { ExternalId = remove ? null : Str(v)?.Trim() }, null);
            case "displayname" or "name.formatted":
                return (remove ? st : st with { DisplayName = Str(v)?.Trim() is { Length: > 0 } d ? d : st.DisplayName }, null);
            case "emails" or "emails.value":
                if (remove) return (st, null);
                var email = v is JsonArray a ? EmailOf(new JsonObject { ["emails"] = JsonNode.Parse(a.ToJsonString()) }, st.UserName) : Str(v) ?? (v is JsonObject o ? Str(o["value"]) : null);
                return email is { Length: > 0 } ? (st with { Email = email.Trim() }, null) : (null, "emails needs a value");
            case "name" when v is JsonObject n:
                return (st with { DisplayName = DisplayNameOf(new JsonObject { ["name"] = JsonNode.Parse(n.ToJsonString()) }) ?? st.DisplayName }, null);
            default:
                return (st, null);   // an attribute ReleaseOS does not store (title, phoneNumbers, addresses, enterprise extension ...): accepted, ignored
        }
    }

    private async Task<ServiceResult<JsonObject>> ChangeUserAsync(string id, string baseUrl, Func<ScimUsers, Users, (UserState?, string?)> compute, string action, CancellationToken ct)
    {
        var ended = new List<string>();
        var r = await RunAsync(async db =>
        {
            var su = await db.Set<ScimUsers>().SingleOrDefaultAsync(x => x.UserId == id, ct);
            var u = su is null ? null : await db.Set<Users>().SingleAsync(x => x.Id == id, ct);
            if (su is null || u is null) return ServiceResult<JsonObject>.NotFound("User");
            var (st, error) = compute(su, u);
            if (st is null) return Bad<JsonObject>("invalidValue", error ?? "Invalid request");
            var email = st.Email ?? u.Email;
            if (!email.Contains('@') || email.Length > 320 || st.UserName.Length > 320) return Bad<JsonObject>("invalidValue", "userName and email must be valid (an email address of up to 320 characters)");
            if (st.ExternalId is { Length: > 255 }) return Bad<JsonObject>("invalidValue", "externalId is at most 255 characters");
            if (!string.Equals(st.UserName, su.UserName, StringComparison.OrdinalIgnoreCase) && await db.Set<ScimUsers>().AnyAsync(s => s.UserName == st.UserName && s.UserId != id, ct)) return Bad<JsonObject>("uniqueness", "That userName is already in use");
            if (st.ExternalId is not null && st.ExternalId != su.ExternalId && await db.Set<ScimUsers>().AnyAsync(s => s.ExternalId == st.ExternalId && s.UserId != id, ct)) return Bad<JsonObject>("uniqueness", "That externalId is already in use");
            if (!string.Equals(email, u.Email, StringComparison.OrdinalIgnoreCase) && await db.Set<Users>().IgnoreQueryFilters().AnyAsync(x => x.Email == email && x.Id != id, ct)) return Bad<JsonObject>("uniqueness", "That email address is already in use");
            var ws = await WorkspaceAsync(db, ct);
            if (ws is null) return Bad<JsonObject>("invalidValue", "The organisation has no workspace for provisioned people");
            var now = Now;
            var before = new Dictionary<string, object?>(); var after = new Dictionary<string, object?>();
            if (!string.Equals(su.UserName, st.UserName, StringComparison.Ordinal)) { before["userName"] = su.UserName; after["userName"] = st.UserName; su.UserName = st.UserName; }
            if (su.ExternalId != st.ExternalId) { before["externalId"] = su.ExternalId; after["externalId"] = st.ExternalId; su.ExternalId = st.ExternalId; }
            if (u.DisplayName != st.DisplayName && !string.IsNullOrWhiteSpace(st.DisplayName)) { before["displayName"] = u.DisplayName; after["displayName"] = st.DisplayName![..Math.Min(200, st.DisplayName.Length)]; u.DisplayName = (string)after["displayName"]!; u.Version++; }
            if (!string.Equals(u.Email, email, StringComparison.Ordinal)) { before["email"] = u.Email; after["email"] = email; u.Email = email; u.Version++; }
            if (su.Active != st.Active)
            {
                before["active"] = su.Active; after["active"] = st.Active;
                su.Active = st.Active; su.DeprovisionedAt = st.Active ? null : now;
            }
            var changed = after.Count > 0;
            if (changed) { su.Version++; su.LastSyncedAt = now; }
            if (changed) ScimRoleSync.Audit(db, ws, "ScimUser", id, !st.Active && before.ContainsKey("active") ? "Deprovision" : action, before, after, now, "scim");
            await db.SaveChangesAsync(ct);
            ended.AddRange(await ScimRoleSync.RecomputeAsync(db, Tenant, ws, [id], now, "scim " + action.ToLowerInvariant(), ct));
            await db.SaveChangesAsync(ct);
            return ServiceResult<JsonObject>.Ok(await UserJsonAsync(db, u, su, baseUrl, ct));
        }, ct);
        Evict(ended);
        return r;
    }

    /// <summary>DELETE deprovisions: access ends at once, the account and its history stay (audit rows and assignments point at it).</summary>
    public async Task<ServiceResult<bool>> DeleteUserAsync(string id, CancellationToken ct = default)
    {
        var ended = new List<string>();
        var r = await RunAsync(async db =>
        {
            var su = await db.Set<ScimUsers>().SingleOrDefaultAsync(x => x.UserId == id, ct);
            if (su is null) return ServiceResult<bool>.NotFound("User");
            var ws = await WorkspaceAsync(db, ct);
            if (ws is null) return Bad<bool>("invalidValue", "The organisation has no workspace");
            var now = Now;
            if (su.Active)
            {
                su.Active = false; su.DeprovisionedAt = now; su.LastSyncedAt = now; su.Version++;
                ScimRoleSync.Audit(db, ws, "ScimUser", id, "Deprovision", new { active = true }, new { active = false }, now, "scim");
                await db.SaveChangesAsync(ct);
            }
            ended.AddRange(await ScimRoleSync.RecomputeAsync(db, Tenant, ws, [id], now, "scim delete", ct));
            await db.SaveChangesAsync(ct);
            return ServiceResult<bool>.Ok(true);
        }, ct);
        Evict(ended);
        return r;
    }

    // ---- groups --------------------------------------------------------------------------------------------------------------------------

    public async Task<ServiceResult<(int Total, List<JsonObject> Page)>> ListGroupsAsync(string? filter, int startIndex, int count, string baseUrl, CancellationToken ct = default)
    {
        if (!TryFilter(filter, ["displayName", "externalId", "id"], out var attr, out var value)) return Bad<(int, List<JsonObject>)>("invalidFilter", "Only filters of the form displayName eq \"value\" (or externalId, id) are supported");
        await using var db = await OpenAsync(ct);
        var q = db.Set<ScimGroups>().AsNoTracking().AsQueryable();
        if (attr == "displayName") q = q.Where(g => g.DisplayName == value);
        else if (attr == "externalId") q = q.Where(g => g.ExternalId == value);
        else if (attr == "id") q = q.Where(g => g.Id == value);
        var total = await q.CountAsync(ct);
        count = Math.Clamp(count, 0, MaxCount);
        var rows = count == 0 ? [] : await q.OrderBy(g => g.DisplayName).Skip(Math.Max(0, startIndex - 1)).Take(count).ToListAsync(ct);
        var page = new List<JsonObject>();
        foreach (var g in rows) page.Add(await GroupJsonAsync(db, g, baseUrl, ct));
        return ServiceResult<(int, List<JsonObject>)>.Ok((total, page));
    }

    public async Task<ServiceResult<JsonObject>> GetGroupAsync(string id, string baseUrl, CancellationToken ct = default)
    {
        await using var db = await OpenAsync(ct);
        var g = await db.Set<ScimGroups>().AsNoTracking().SingleOrDefaultAsync(x => x.Id == id, ct);
        return g is null ? ServiceResult<JsonObject>.NotFound("Group") : ServiceResult<JsonObject>.Ok(await GroupJsonAsync(db, g, baseUrl, ct));
    }

    private static List<string>? MemberIds(JsonNode? members) =>
        members is JsonArray a ? [.. a.OfType<JsonObject>().Select(m => Str(m["value"])).OfType<string>()] : members is null ? [] : null;

    public async Task<ServiceResult<JsonObject>> CreateGroupAsync(JsonObject body, string baseUrl, CancellationToken ct = default)
    {
        var ended = new List<string>();
        var r = await RunAsync(async db =>
        {
            var name = Str(body["displayName"])?.Trim();
            if (string.IsNullOrEmpty(name) || name.Length > 255) return Bad<JsonObject>("invalidValue", "displayName is required (1 to 255 characters)");
            var externalId = Str(body["externalId"])?.Trim();
            if (externalId is { Length: > 255 }) return Bad<JsonObject>("invalidValue", "externalId is at most 255 characters");
            var ids = MemberIds(body["members"]);
            if (ids is null) return Bad<JsonObject>("invalidValue", "members must be a list");
            var ws = await WorkspaceAsync(db, ct);
            if (ws is null) return Bad<JsonObject>("invalidValue", "The organisation has no workspace");
            if (await db.Set<ScimGroups>().AnyAsync(g => g.DisplayName == name || (externalId != null && g.ExternalId == externalId), ct)) return Bad<JsonObject>("uniqueness", "A group with that name already exists");
            var bad = await UnknownMembersAsync(db, ids, ct);
            if (bad is not null) return Bad<JsonObject>("invalidValue", bad);
            var now = Now;
            var g = new ScimGroups { DisplayName = name, ExternalId = string.IsNullOrEmpty(externalId) ? null : externalId, CreatedAt = now, LastChangedAt = now, TenantId = Tenant };
            db.Set<ScimGroups>().Add(g);
            await db.SaveChangesAsync(ct);
            foreach (var uid in ids.Distinct()) db.Set<ScimGroupMembers>().Add(new ScimGroupMembers { GroupId = g.Id, UserId = uid, AddedAt = now, TenantId = Tenant });
            ScimRoleSync.Audit(db, ws, "ScimGroup", g.Id, "Create", null, new { name, members = ids.Count }, now, "scim");
            await db.SaveChangesAsync(ct);
            ended.AddRange(await ScimRoleSync.RecomputeAsync(db, Tenant, ws, ids, now, "scim group create", ct));
            await db.SaveChangesAsync(ct);
            return ServiceResult<JsonObject>.Ok(await GroupJsonAsync(db, g, baseUrl, ct));
        }, ct);
        Evict(ended);
        return r;
    }

    private static async Task<string?> UnknownMembersAsync(ReleaseDbContext db, List<string> ids, CancellationToken ct)
    {
        var distinct = ids.Distinct().ToList();
        var known = await db.Set<ScimUsers>().Where(s => distinct.Contains(s.UserId)).Select(s => s.UserId).ToListAsync(ct);   // tenant-filtered: another tenant's person is unknown here
        return known.Count == distinct.Count ? null : "A member is not a user of this directory";
    }

    public Task<ServiceResult<JsonObject>> ReplaceGroupAsync(string id, JsonObject body, string baseUrl, CancellationToken ct = default) =>
        ChangeGroupAsync(id, baseUrl, "Replace", async (db, g, members) =>
        {
            var name = Str(body["displayName"])?.Trim();
            if (string.IsNullOrEmpty(name) || name.Length > 255) return "displayName is required (1 to 255 characters)";
            var ids = MemberIds(body["members"]);
            if (ids is null) return "members must be a list";
            members.Clear(); members.UnionWith(ids);
            g.DisplayName = name; g.ExternalId = Str(body["externalId"])?.Trim() is { Length: > 0 } x ? x : null;
            return null;
        }, ct);

    public Task<ServiceResult<JsonObject>> PatchGroupAsync(string id, JsonObject body, string baseUrl, CancellationToken ct = default) =>
        ChangeGroupAsync(id, baseUrl, "Patch", (db, g, members) =>
        {
            if (body["Operations"] is not JsonArray ops || ops.Count == 0) return Task.FromResult<string?>("A PATCH needs Operations");
            foreach (var op in ops.OfType<JsonObject>())
            {
                var kind = (Str(op["op"]) ?? "").ToLowerInvariant();
                var path = Str(op["path"]) ?? "";
                var value = op["value"];
                if (kind is not ("add" or "replace" or "remove")) return Task.FromResult<string?>("op must be add, replace or remove");
                if (path.StartsWith("members", StringComparison.OrdinalIgnoreCase))
                {
                    var m = Regex.Match(path, """^members\[value eq "(?<id>[^"]+)"\]$""", RegexOptions.IgnoreCase, TimeSpan.FromMilliseconds(200));
                    if (kind == "remove")
                    {
                        if (m.Success) members.Remove(m.Groups["id"].Value);
                        else if (value is null) members.Clear();
                        else { var ids = MemberIds(value); if (ids is null) return Task.FromResult<string?>("members must be a list"); foreach (var i in ids) members.Remove(i); }
                    }
                    else
                    {
                        var ids = MemberIds(value);
                        if (ids is null) return Task.FromResult<string?>("members must be a list");
                        if (kind == "replace") members.Clear();
                        members.UnionWith(ids);
                    }
                }
                else if (path.Length == 0 && value is JsonObject attrs)
                {
                    if (Str(attrs["displayName"])?.Trim() is { Length: > 0 } dn) g.DisplayName = dn;
                    if (attrs["members"] is { } mm) { var ids = MemberIds(mm); if (ids is null) return Task.FromResult<string?>("members must be a list"); if (kind == "replace") members.Clear(); members.UnionWith(ids); }
                }
                else if (path.Equals("displayName", StringComparison.OrdinalIgnoreCase) && kind != "remove" && Str(value)?.Trim() is { Length: > 0 } d) g.DisplayName = d;
                else if (path.Equals("externalId", StringComparison.OrdinalIgnoreCase)) g.ExternalId = kind == "remove" ? null : Str(value)?.Trim();
            }
            return Task.FromResult<string?>(null);
        }, ct);

    private async Task<ServiceResult<JsonObject>> ChangeGroupAsync(string id, string baseUrl, string action, Func<ReleaseDbContext, ScimGroups, HashSet<string>, Task<string?>> apply, CancellationToken ct)
    {
        var ended = new List<string>();
        var r = await RunAsync(async db =>
        {
            var g = await db.Set<ScimGroups>().SingleOrDefaultAsync(x => x.Id == id, ct);
            if (g is null) return ServiceResult<JsonObject>.NotFound("Group");
            var ws = await WorkspaceAsync(db, ct);
            if (ws is null) return Bad<JsonObject>("invalidValue", "The organisation has no workspace");
            var current = await db.Set<ScimGroupMembers>().Where(m => m.GroupId == id).ToListAsync(ct);
            var members = current.Select(m => m.UserId).ToHashSet(StringComparer.Ordinal);
            var before = new { name = g.DisplayName, members = members.Count };
            var error = await apply(db, g, members);
            if (error is not null) return Bad<JsonObject>("invalidValue", error);
            if (g.DisplayName.Length is 0 or > 255) return Bad<JsonObject>("invalidValue", "displayName is 1 to 255 characters");
            if (await db.Set<ScimGroups>().AnyAsync(x => x.DisplayName == g.DisplayName && x.Id != id, ct)) return Bad<JsonObject>("uniqueness", "A group with that name already exists");
            var added = members.Except(current.Select(m => m.UserId)).ToList();
            var removed = current.Where(m => !members.Contains(m.UserId)).ToList();
            var bad = await UnknownMembersAsync(db, added, ct);
            if (bad is not null) return Bad<JsonObject>("invalidValue", bad);
            var now = Now;
            foreach (var uid in added) db.Set<ScimGroupMembers>().Add(new ScimGroupMembers { GroupId = id, UserId = uid, AddedAt = now, TenantId = Tenant });
            db.Set<ScimGroupMembers>().RemoveRange(removed);
            g.LastChangedAt = now; g.Version++;
            ScimRoleSync.Audit(db, ws, "ScimGroup", id, action, before, new { name = g.DisplayName, members = members.Count, added = added.Count, removed = removed.Count }, now, "scim");
            await db.SaveChangesAsync(ct);
            ended.AddRange(await ScimRoleSync.RecomputeAsync(db, Tenant, ws, added.Concat(removed.Select(m => m.UserId)).Concat(members), now, "scim group " + action.ToLowerInvariant(), ct));
            await db.SaveChangesAsync(ct);
            return ServiceResult<JsonObject>.Ok(await GroupJsonAsync(db, g, baseUrl, ct));
        }, ct);
        Evict(ended);
        return r;
    }

    public async Task<ServiceResult<bool>> DeleteGroupAsync(string id, CancellationToken ct = default)
    {
        var ended = new List<string>();
        var r = await RunAsync(async db =>
        {
            var g = await db.Set<ScimGroups>().SingleOrDefaultAsync(x => x.Id == id, ct);
            if (g is null) return ServiceResult<bool>.NotFound("Group");
            var ws = await WorkspaceAsync(db, ct);
            if (ws is null) return Bad<bool>("invalidValue", "The organisation has no workspace");
            var members = await db.Set<ScimGroupMembers>().Where(m => m.GroupId == id).ToListAsync(ct);
            var now = Now;
            ScimRoleSync.Audit(db, ws, "ScimGroup", id, "Delete", new { name = g.DisplayName, members = members.Count }, null, now, "scim");
            db.Set<ScimGroupMembers>().RemoveRange(members);
            db.Set<ScimGroups>().Remove(g);
            await db.SaveChangesAsync(ct);
            ended.AddRange(await ScimRoleSync.RecomputeAsync(db, Tenant, ws, members.Select(m => m.UserId), now, "scim group delete", ct));
            await db.SaveChangesAsync(ct);
            return ServiceResult<bool>.Ok(true);
        }, ct);
        Evict(ended);
        return r;
    }

    private void Evict(IEnumerable<string> userIds)
    {
        foreach (var u in userIds.Distinct()) evictor?.Evict(u, "deprovisioned or left without a role by the identity provider");
    }
}
