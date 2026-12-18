using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using ReleaseMgmt.Domain.Common;
using ReleaseMgmt.Domain.Secrets;
using ReleaseMgmt.Domain.Services;
using ReleaseMgmt.Domain.Sync;
using ReleaseMgmt.Infrastructure.Backup;
using ReleaseMgmt.Infrastructure.Ai;
using ReleaseMgmt.Infrastructure.GitHub;
using ReleaseMgmt.Infrastructure.Secrets;
using ReleaseMgmt.Infrastructure.Sync;

namespace ReleaseMgmt.Infrastructure.Tests;

/// <summary>REOS-202 step 2: per-tenant envelope encryption, key lifecycle, isolation, crypto-shredding, legacy upgrade, cloud provider contracts, and the canary scan.</summary>
public sealed class TenantSecretsTests
{
    private static readonly Actor Op = new("op");
    private static readonly byte[] Bytes = "x"u8.ToArray();
    private static IDataProtectionProvider RingIn(string dir) => DataProtectionProvider.Create(new DirectoryInfo(Path.Combine(dir, "keys")), o => o.SetApplicationName("ReleaseMgmt"));
    private static string Pem() => RSA.Create(2048).ExportRSAPrivateKeyPem();

    private static string Header(string text) => Encoding.UTF8.GetString(EnvelopeFormat.FromB64(text.Trim()[EnvelopeFormat.Prefix.Length..]));

    // ---- the round trip -------------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task Every_store_round_trips_through_an_envelope_and_the_key_rows_and_log_are_written()
    {
        using var kit = SecretsKit.Create();
        var pem = Pem();
        await kit.Credentials.SetAsync("Jira", new("ApiToken", "u@x.com", "jira-secret-1"));
        await kit.Ai.SetKeyAsync("ai-key-1");
        await kit.GitHub.SetAsync(new GitHubAppSecret(7, pem));

        foreach (var (file, secret) in new[] { (Path.Combine(kit.SecretsDir, "Jira.cred"), "jira-secret-1"), (Path.Combine(kit.AiDir, "provider.key"), "ai-key-1"), (Path.Combine(kit.SecretsDir, "github-app", "default", "app.key"), "BEGIN") })
        {
            var text = SecretsKit.ReadShared(file);
            Assert.StartsWith("REOSENV1.", text);
            Assert.DoesNotContain(secret, text);
            Assert.DoesNotContain(secret, Header(text));
            var doc = JsonDocument.Parse(Header(text)).RootElement;
            Assert.Equal(("default", 1, 1), (doc.GetProperty("tenant").GetString(), doc.GetProperty("v").GetInt32(), doc.GetProperty("keyVersion").GetInt32()));
        }
        Assert.Equal(("ApiToken", "u@x.com", "jira-secret-1"), ((await kit.Credentials.GetAsync("Jira"))!.Kind, (await kit.Credentials.GetAsync("Jira"))!.Username, (await kit.Credentials.GetAsync("Jira"))!.Secret));
        Assert.Equal("ai-key-1", await kit.Ai.GetKeyAsync());
        Assert.Equal(pem, (await kit.GitHub.GetAsync())!.PrivateKeyPem);

        var key = kit.Query("SELECT Id, TenantId, KeyVersion, ProviderKind, KmsKeyRef, KekVersion, length(WrappedDataKey), Status, CreatedAt, Version FROM TenantKeys").Single();
        Assert.Equal(7, Guid.Parse((string)key[0]!).Version);   // UUIDv7 (rule 6)
        Assert.Equal(("default", 1L, "Local", "local:default", 1L, "Active", "2026-12-04T10:00:00Z", 1L), ((string)key[1]!, (long)key[2]!, (string)key[3]!, (string)key[4]!, (long)key[5]!, (string)key[7]!, (string)key[8]!, (long)key[9]!));   // time from the injected clock
        Assert.True((long)key[6]! > 40);
        Assert.Equal(1, kit.Count("SELECT COUNT(*) FROM AuditEvents WHERE EntityType='TenantKey' AND Action='Created' AND TenantId='default' AND EntityId=?", (string)key[0]!));
        var names = kit.Query("SELECT SecretName, Operation, Outcome FROM SecretAccessLog").Select(r => $"{r[0]}|{r[1]}|{r[2]}").ToHashSet();
        Assert.Contains("connector:Jira|Write|Ok", names); Assert.Contains("connector:Jira|Read|Ok", names);
        Assert.Contains("ai:provider-key|Write|Ok", names); Assert.Contains("github-app:default|Read|Ok", names);
        Assert.Equal(0, kit.Count("SELECT COUNT(*) FROM SecretAccessLog WHERE SecretName LIKE '%jira-secret%'"));
    }

    [Fact]
    public async Task A_workspace_s_secrets_belong_to_its_tenant_and_a_copied_file_is_refused_in_another_workspace()
    {
        using var kit = SecretsKit.Create();
        kit.AddTenant("t2", "acme"); kit.AddWorkspace("sec-w2", "t2");
        using (WorkspaceScope.Enter("sec-w2")) await kit.Credentials.SetAsync("Jira", new("ApiToken", "sec-w2@x.com", "sec-w2-secret"));
        var file = Path.Combine(kit.SecretsDir, "workspaces", "sec-w2", "Jira.cred");
        Assert.Equal("t2", JsonDocument.Parse(Header(SecretsKit.ReadShared(file))).RootElement.GetProperty("tenant").GetString());
        Assert.Equal(1, kit.Count("SELECT COUNT(*) FROM TenantKeys WHERE TenantId='t2'"));
        Assert.Equal(0, kit.Count("SELECT COUNT(*) FROM TenantKeys WHERE TenantId='default'"));
        Assert.Equal("ws:sec-w2:connector:Jira", kit.Query("SELECT SecretName FROM SecretAccessLog WHERE TenantId='t2' AND Operation='Write' AND KeyId IS NOT NULL AND SecretName LIKE 'ws:%'").Single()[0]);
        Assert.Null(await kit.Credentials.GetAsync("Jira"));   // the default workspace has its own file

        File.Copy(file, Path.Combine(kit.SecretsDir, "Jira.cred"));   // copied into the default workspace (another tenant)
        var ex = await Assert.ThrowsAsync<ConnectorException>(() => kit.Credentials.GetAsync("Jira"));
        Assert.Contains("do not belong to this tenant", ex.Message);
        Assert.DoesNotContain("sec-w2-secret", ex.Message);
        Assert.Equal(1, kit.Count("SELECT COUNT(*) FROM SecretAccessLog WHERE TenantId='default' AND Operation='Read' AND Outcome='Denied'"));
    }

    // ---- isolation --------------------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task A_wrong_tenant_is_refused_by_header_by_AAD_and_by_key_lookup_and_every_refusal_is_logged_Denied()
    {
        using var kit = SecretsKit.Create();
        kit.AddTenant("t2", "acme");
        await kit.Keys.EnsureKeyAsync("t2");
        var text = await kit.Envelope.SealAsync("default", "connector:Jira", "plain-A"u8.ToArray());

        // 1. header: the file names tenant default
        await Assert.ThrowsAsync<SecretTenantMismatchException>(() => kit.Envelope.OpenAsync("t2", "connector:Jira", text));
        Assert.Equal(1, kit.Count("SELECT COUNT(*) FROM SecretAccessLog WHERE TenantId='t2' AND Outcome='Denied' AND SecretName='connector:Jira'"));

        // 2. AAD: same tenant, another secret name
        var ex = await Assert.ThrowsAsync<SecretTenantMismatchException>(() => kit.Envelope.OpenAsync("default", "connector:ServiceNow", text));
        Assert.DoesNotContain("plain-A", ex.Message);
        Assert.Equal(1, kit.Count("SELECT COUNT(*) FROM SecretAccessLog WHERE TenantId='default' AND Outcome='Denied' AND SecretName='connector:ServiceNow'"));

        // 3. a forged header (tenant rewritten to t2, whose key version 1 exists): the AAD still carries the original tenant
        var doc = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(Header(text))!;
        var forged = EnvelopeFormat.Prefix + EnvelopeFormat.B64(JsonSerializer.SerializeToUtf8Bytes(doc.ToDictionary(kv => kv.Key, kv => kv.Key == "tenant" ? (object)"t2" : kv.Value)));
        await Assert.ThrowsAsync<SecretTenantMismatchException>(() => kit.Envelope.OpenAsync("t2", "connector:Jira", forged));
        Assert.Equal(2, kit.Count("SELECT COUNT(*) FROM SecretAccessLog WHERE TenantId='t2' AND Outcome='Denied' AND SecretName='connector:Jira'"));

        // 4. key lookup: inside tenant t2's scope the default tenant's keys are not reachable, whatever the file says
        using (TenantScope.Enter("t2"))
        {
            await Assert.ThrowsAsync<SecretTenantMismatchException>(() => kit.Envelope.OpenAsync("default", "connector:Jira", text));
            await Assert.ThrowsAsync<SecretTenantMismatchException>(() => kit.Keys.ListKeysAsync("default"));
            await Assert.ThrowsAsync<SecretTenantMismatchException>(() => kit.Keys.ShredAsync("default", "default", "attack", Op));
        }
        Assert.Equal(1, kit.Count("SELECT COUNT(*) FROM TenantKeys WHERE TenantId='default' AND Status='Active'"));   // nothing was destroyed
        Assert.True(kit.Count("SELECT COUNT(*) FROM SecretAccessLog WHERE TenantId='t2' AND Outcome='Denied'") >= 5);   // the requester's tenant carries the log of its own crossing attempts

        // the right tenant still reads it
        Assert.Equal("plain-A", Encoding.UTF8.GetString(await kit.Envelope.OpenAsync("default", "connector:Jira", text)));
        // a truncated or foreign file is unreadable, not a crash
        await Assert.ThrowsAsync<SecretUnreadableException>(() => kit.Envelope.OpenAsync("default", "connector:Jira", "REOSENV1.AAAA"));
    }

    // ---- KEK rotation: rewrap ----------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task A_KEK_rewrap_changes_the_wrap_not_the_secrets_and_readers_never_fail_during_it()
    {
        using var kit = SecretsKit.Create();
        await kit.Credentials.SetAsync("Jira", new("ApiToken", "u@x.com", "jira-secret"));
        await kit.Credentials.SetAsync("ServiceNow", new("Basic", "svc", "sn-secret"));
        await kit.Ai.SetKeyAsync("ai-key");
        var files = new[] { Path.Combine(kit.SecretsDir, "Jira.cred"), Path.Combine(kit.SecretsDir, "ServiceNow.cred"), Path.Combine(kit.AiDir, "provider.key") };
        var before = files.Select(SecretsKit.ReadSharedBytes).ToList();
        var oldRow = kit.Query("SELECT Id, WrappedDataKey, KmsKeyRef FROM TenantKeys").Single();

        kit.Time.Advance(TimeSpan.FromHours(1));
        var r = await kit.Keys.RewrapAsync("default", Op);
        Assert.True(r.IsOk);
        Assert.Equal((1, 2), (r.Value!.KeysRewrapped, r.Value.KekVersion));

        Assert.All(files.Select((f, i) => (f, i)), x => Assert.Equal(before[x.i], SecretsKit.ReadSharedBytes(x.f)));   // no secret was re-encrypted
        var row = kit.Query("SELECT WrappedDataKey, KekVersion, RewrappedAt, Version, LastChangedByUserId FROM TenantKeys").Single();
        Assert.NotEqual((string)oldRow[1]!, (string)row[0]!);
        Assert.Equal((2L, "2026-12-04T11:00:00Z", 2L, "op"), ((long)row[1]!, (string)row[2]!, (long)row[3]!, (string)row[4]!));
        Assert.Equal(1, kit.Count("SELECT COUNT(*) FROM AuditEvents WHERE EntityType='TenantKey' AND Action='Rewrapped' AND ActorUserId='op' AND TenantId='default'"));
        Assert.Equal(1, kit.Count("SELECT COUNT(*) FROM SecretAccessLog WHERE Operation='Rewrap' AND Outcome='Ok' AND ActorUserId='op'"));
        Assert.Equal("sn-secret", (await kit.Credentials.GetAsync("ServiceNow"))!.Secret);
        // the wrap before the rewrap still unwraps (the old KEK version is kept): readers holding the old row are not broken
        var kms = kit.Sp.GetRequiredService<IKmsProvider>();
        var ctx = new KmsContext("default");
        Assert.Equal(await kms.UnwrapAsync((string)oldRow[2]!, Convert.FromBase64String((string)row[0]!), ctx), await kms.UnwrapAsync((string)oldRow[2]!, Convert.FromBase64String((string)oldRow[1]!), ctx));

        // no downtime: concurrent readers while the keys are re-wrapped over and over (the data key is unwrapped from the KMS on every read here: DekCacheSeconds=0)
        var errors = new List<string>(); var reads = 0;
        var readers = Enumerable.Range(0, 4).Select(_ => Task.Run(async () =>
        {
            for (var i = 0; i < 30; i++)
            {
                try
                {
                    var c = await kit.Credentials.GetAsync("Jira");
                    if (c?.Secret != "jira-secret" || await kit.Ai.GetKeyAsync() != "ai-key") lock (errors) errors.Add("wrong value");
                    Interlocked.Increment(ref reads);
                }
                catch (Exception ex) { lock (errors) errors.Add(ex.GetType().Name + ": " + ex.Message); }
            }
        })).ToList();
        var rewraps = 0;
        while (rewraps < 5 || readers.Any(t => !t.IsCompleted)) { Assert.True((await kit.Keys.RewrapAsync("default", Op)).IsOk); rewraps++; }   // overlaps the readers for as long as they run
        await Task.WhenAll(readers);
        Assert.Empty(errors);
        Assert.Equal(120, reads);
        Assert.Equal(1L + 1 + rewraps, kit.Count("SELECT KekVersion FROM TenantKeys"));
        Assert.Equal(before[0], SecretsKit.ReadSharedBytes(files[0]));
    }

    [Fact]
    public async Task RewrapAll_covers_every_tenant_that_holds_keys_and_is_host_wide_only()
    {
        using var kit = SecretsKit.Create();
        kit.AddTenant("t2", "acme");
        await kit.Keys.EnsureKeyAsync("default"); await kit.Keys.EnsureKeyAsync("t2");
        var r = await kit.Keys.RewrapAllAsync(Op);
        Assert.True(r.IsOk);
        Assert.Equal((2, 2), (r.Value!.Tenants, r.Value.KeysRewrapped));
        Assert.Equal(2, kit.Count("SELECT COUNT(*) FROM TenantKeys WHERE KekVersion=2"));
        using (TenantScope.Enter("t2")) await Assert.ThrowsAsync<SecretTenantMismatchException>(() => kit.Keys.RewrapAllAsync(Op));
    }

    [Fact]
    public async Task A_rewrap_that_fails_writes_nothing_raises_an_alert_and_pushes_it()
    {
        var rt = new SyncTestKit.RecordingRealtime();
        using var kit = SecretsKit.Create(configure: s => s.AddSingleton<IRealtimePublisher>(rt));
        await kit.Credentials.SetAsync("Jira", new("ApiToken", "u", "p"));
        var before = kit.Query("SELECT WrappedDataKey, Version FROM TenantKeys").Single();
        // the KEK files cannot be read (the ring changed): the wrap fails at the KMS
        using var other = SecretsKit.Create(new EphemeralDataProtectionProvider(), kit.Dir);
        var r = await other.Keys.RewrapAsync("default", Op);
        Assert.False(r.IsOk);
        Assert.Equal(SecretGuards.KmsFailed, r.Failures[0].Guard);
        Assert.Equal(before[0], kit.Query("SELECT WrappedDataKey, Version FROM TenantKeys").Single()[0]);
        Assert.Equal(1, kit.Count("SELECT COUNT(*) FROM SecretAccessLog WHERE Operation='Rewrap' AND Outcome='Failed'"));
        Assert.Equal(1, kit.Count("SELECT COUNT(*) FROM SyncAlerts WHERE SourceSystem='SyncEngine' AND Kind='IntegrityFailed' AND ErrorMessage LIKE '%re-wrapped%'"));
    }

    // ---- data-key rotation -------------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task A_data_key_rotation_keeps_old_secrets_readable_and_new_writes_use_the_new_version_and_the_sweep_moves_the_rest()
    {
        using var kit = SecretsKit.Create();
        await kit.Credentials.SetAsync("Jira", new("ApiToken", "u", "jira-secret"));
        var jiraFile = Path.Combine(kit.SecretsDir, "Jira.cred");
        var v1 = SecretsKit.ReadShared(jiraFile);
        kit.Time.Advance(TimeSpan.FromMinutes(5));
        var conflict = await kit.Keys.RotateDataKeyAsync("default", Op, ifMatch: 99);
        Assert.Equal(ResultKind.Conflict, conflict.Kind);
        var r = await kit.Keys.RotateDataKeyAsync("default", Op, ifMatch: 1);
        Assert.True(r.IsOk);
        Assert.Equal((2, "Active"), (r.Value!.KeyVersion, r.Value.Status));

        var keys = await kit.Keys.ListKeysAsync("default");
        Assert.Equal(new[] { ("Retired", 2), ("Active", 1) }, keys.Select(k => (k.Status, k.Version)).ToArray());   // the old key took a Version bump; the new one starts at 1
        Assert.Equal("2026-12-04T10:05:00Z", kit.Query("SELECT RetiredAt FROM TenantKeys WHERE KeyVersion=1").Single()[0]);
        Assert.Equal(v1, SecretsKit.ReadShared(jiraFile));   // rotation re-encrypts nothing by itself
        Assert.Equal("jira-secret", (await kit.Credentials.GetAsync("Jira"))!.Secret);   // the Retired key still decrypts

        await kit.Credentials.SetAsync("ServiceNow", new("Basic", "svc", "sn-secret"));   // a new write uses the new version
        Assert.Equal(2, JsonDocument.Parse(Header(SecretsKit.ReadShared(Path.Combine(kit.SecretsDir, "ServiceNow.cred")))).RootElement.GetProperty("keyVersion").GetInt32());
        Assert.Equal(1, JsonDocument.Parse(Header(SecretsKit.ReadShared(jiraFile))).RootElement.GetProperty("keyVersion").GetInt32());

        Assert.Equal(1, await kit.Migrator.ReencryptAsync());   // the explicit sweep
        Assert.Equal(2, JsonDocument.Parse(Header(SecretsKit.ReadShared(jiraFile))).RootElement.GetProperty("keyVersion").GetInt32());
        Assert.Equal(0, await kit.Migrator.ReencryptAsync());
        Assert.Equal("jira-secret", (await kit.Credentials.GetAsync("Jira"))!.Secret);
        Assert.Equal((1, 1, 1), (kit.Count("SELECT COUNT(*) FROM AuditEvents WHERE Action='Created'"), kit.Count("SELECT COUNT(*) FROM AuditEvents WHERE Action='Retired'"), kit.Count("SELECT COUNT(*) FROM AuditEvents WHERE Action='Rotated'")));
        Assert.Equal(1, kit.Count("SELECT COUNT(*) FROM SecretAccessLog WHERE Operation='Rotate' AND Outcome='Ok' AND ActorUserId='op'"));
        Assert.Equal(1, kit.Count("SELECT COUNT(*) FROM TenantKeys WHERE Status='Active'"));
    }

    // ---- crypto-shredding --------------------------------------------------------------------------------------------------------------------

    [SqliteOnlyFact("copies the SQLite file with BackupRunner")]
    public async Task Shredding_makes_a_tenant_s_secrets_unrecoverable_even_with_the_ring_and_an_older_database_backup()
    {
        var work = Directory.CreateTempSubdirectory("reos-shred-").FullName;
        var ring = RingIn(work);
        using var kit = SecretsKit.Create(ring);
        kit.AddTenant("t2", "acme"); kit.AddWorkspace("sec-w2", "t2");
        await kit.Credentials.SetAsync("Jira", new("ApiToken", "d", "default-secret"));
        using (WorkspaceScope.Enter("sec-w2")) await kit.Credentials.SetAsync("Jira", new("ApiToken", "t2", "t2-secret"));
        var preShred = BackupRunner.Backup($"Data Source={kit.DbPath};Pooling=False", Path.Combine(work, "offbox"), kit.Time.GetUtcNow().UtcDateTime);   // an off-box copy of the database before the shred

        // the guards: nothing is destroyed until the slug, the reason and a person are all there
        Assert.Equal(SecretGuards.SlugMismatch, (await kit.Keys.ShredAsync("t2", "wrong", "offboarded", Op)).Failures[0].Guard);
        Assert.Equal(SecretGuards.ReasonRequired, (await kit.Keys.ShredAsync("t2", "acme", "  ", Op)).Failures[0].Guard);
        Assert.Equal(SecretGuards.ActorRequired, (await kit.Keys.ShredAsync("t2", "acme", "offboarded", null!)).Failures[0].Guard);
        Assert.Equal(ResultKind.NotFound, (await kit.Keys.ShredAsync("nope", "nope", "offboarded", Op)).Kind);
        Assert.Equal("Active", kit.Query("SELECT Status FROM TenantKeys WHERE TenantId='t2'").Single()[0]);
        Assert.Equal(1, kit.Count("SELECT COUNT(*) FROM SecretAccessLog WHERE Operation='Shred' AND Outcome='Denied' AND TenantId='t2'"));
        using (WorkspaceScope.Enter("sec-w2")) Assert.Equal("t2-secret", (await kit.Credentials.GetAsync("Jira"))!.Secret);

        kit.Time.Advance(TimeSpan.FromDays(1));
        var s = await kit.Keys.ShredAsync("t2", "ACME", "customer offboarded, contract ended", Op);   // the slug is case-insensitive like the column
        Assert.True(s.IsOk);
        Assert.Equal(("t2", 1), (s.Value!.TenantId, s.Value.KeysDestroyed));
        var row = kit.Query("SELECT Status, WrappedDataKey, DestroyedAt, DestroyedByUserId, DestroyReason, Version FROM TenantKeys WHERE TenantId='t2'").Single();
        Assert.Equal(("Destroyed", "", "2026-12-05T10:00:00Z", "op", "customer offboarded, contract ended", 2L), ((string)row[0]!, (string)row[1]!, (string)row[2]!, (string)row[3]!, (string)row[4]!, (long)row[5]!));
        Assert.Equal(1, kit.Count("SELECT COUNT(*) FROM AuditEvents WHERE EntityType='TenantKeys' AND EntityId='t2' AND Action='Shredded' AND ActorUserId='op' AND TenantId='t2'"));
        Assert.Equal(1, kit.Count("SELECT COUNT(*) FROM SecretAccessLog WHERE Operation='Shred' AND Outcome='Ok' AND TenantId='t2' AND ActorUserId='op'"));
        Assert.Empty(Directory.GetFiles(Path.Combine(kit.Options.LocalDirectory, "t2"), "*.kek"));
        Assert.Equal(SecretGuards.NothingToShred, (await kit.Keys.ShredAsync("t2", "acme", "again", Op)).Failures[0].Guard);

        // unrecoverable: reads fail with a clear message, writes are refused, the other tenant is untouched
        using (WorkspaceScope.Enter("sec-w2"))
        {
            var ex = await Assert.ThrowsAsync<ConnectorException>(() => kit.Credentials.GetAsync("Jira"));
            Assert.Contains("destroyed", ex.Message); Assert.DoesNotContain("t2-secret", ex.Message);
            await Assert.ThrowsAsync<ConnectorException>(() => kit.Credentials.SetAsync("Jira", new("ApiToken", "t2", "new")));
        }
        Assert.Equal("default-secret", (await kit.Credentials.GetAsync("Jira"))!.Secret);

        // ... even with the same key ring, a fresh process, and the database as it was BEFORE the shred (the wrapped key is in that copy)
        var dir2 = Path.Combine(work, "restore"); Directory.CreateDirectory(Path.Combine(dir2, "data"));
        File.Copy(preShred, Path.Combine(dir2, "data", "releasemgmt.db"));
        Assert.Equal("Active", new SecretsKitProbe(preShred).Status("t2"));
        CopyDir(kit.SecretsDir, Path.Combine(dir2, "data", "secrets"));
        using var restored = SecretsKit.Create(ring, dir2);
        using (WorkspaceScope.Enter("sec-w2"))
        {
            var ex = await Assert.ThrowsAsync<ConnectorException>(() => restored.Credentials.GetAsync("Jira"));
            Assert.Contains("destroyed", ex.Message);
        }
        Assert.Equal("default-secret", (await restored.Credentials.GetAsync("Jira"))!.Secret);   // the other tenant restores fine
        try { Directory.Delete(work, true); } catch (IOException) { /* temp */ }
    }

    private sealed class SecretsKitProbe(string db)
    {
        public string Status(string tenant)
        {
            using var c = TriggerSuiteFixture.Open(db);
            using var cmd = c.CreateCommand(); TestDb.Bind(cmd, "SELECT Status FROM TenantKeys WHERE TenantId=?", [tenant]);
            return (string)cmd.ExecuteScalar()!;
        }
    }

    private static void CopyDir(string from, string to)
    {
        foreach (var f in Directory.EnumerateFiles(from, "*", SearchOption.AllDirectories))
        {
            var d = Path.Combine(to, Path.GetRelativePath(from, f));
            Directory.CreateDirectory(Path.GetDirectoryName(d)!);
            File.Copy(f, d, true);
        }
    }

    // ---- legacy blobs ---------------------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task Legacy_Data_Protection_files_still_read_upgrade_idempotently_and_an_unreadable_one_is_left_alone_with_an_alert()
    {
        var rt = new SyncTestKit.RecordingRealtime();
        var work = Directory.CreateTempSubdirectory("reos-legacy-").FullName;
        var ring = RingIn(work);
        using var kit = SecretsKit.Create(ring, work, configure: s => s.AddSingleton<IRealtimePublisher>(rt));
        kit.AddWorkspace("lw2", "default"); kit.AddWorkspace("lw3", "default");   // workspace ids are unique to this file ("sec-" prefix): the workspace-to-tenant cache is process-wide, and another test must not meet these
        var pem = Pem();
        string Legacy(string purpose, string? ws, string value, IDataProtectionProvider? r = null) { var p = (r ?? ring).CreateProtector(purpose); if (ws is not null) p = p.CreateProtector("workspace:" + ws); return p.Protect(value); }
        string Cred(string kind, string user, string secret) => JsonSerializer.Serialize(new { Kind = kind, Username = user, Secret = secret });
        void Put(string path, string text) { Directory.CreateDirectory(Path.GetDirectoryName(path)!); File.WriteAllText(path, text); }
        Put(Path.Combine(kit.SecretsDir, "Jira.cred"), Legacy(DataProtectionCredentialStore.Purpose, null, Cred("ApiToken", "j@x.com", "legacy-jira")));
        Put(Path.Combine(kit.SecretsDir, "ServiceNow.cred"), Legacy(DataProtectionCredentialStore.Purpose, null, Cred("Basic", "svc", "legacy-sn")));
        Put(Path.Combine(kit.SecretsDir, "workspaces", "lw2", "Jira.cred"), Legacy(DataProtectionCredentialStore.Purpose, "lw2", Cred("ApiToken", "sec-w2@x.com", "legacy-w2")));
        Put(Path.Combine(kit.SecretsDir, "github-app", "default", "app.key"), Legacy(DataProtectionGitHubAppCredentials.Purpose, "default", JsonSerializer.Serialize(new GitHubAppSecret(9, pem))));
        Put(Path.Combine(kit.AiDir, "provider.key"), Legacy(DataProtectionAiKeyStore.Purpose, null, "legacy-ai-key"));
        var other = new EphemeralDataProtectionProvider();   // a file the current ring cannot read
        var stuck = Path.Combine(kit.SecretsDir, "workspaces", "lw3", "Jira.cred");
        Put(stuck, Legacy(DataProtectionCredentialStore.Purpose, "lw3", Cred("ApiToken", "lw3", "unreadable-secret"), other));
        Put(Path.Combine(kit.SecretsDir, "workspaces", "ghost", "Jira.cred"), Legacy(DataProtectionCredentialStore.Purpose, "ghost", Cred("ApiToken", "g", "ghost-secret")));   // a folder of a workspace that does not exist
        var stuckBytes = File.ReadAllBytes(stuck);

        // before the upgrade every store still reads its legacy file
        Assert.Equal("legacy-jira", (await kit.Credentials.GetAsync("Jira"))!.Secret);
        Assert.Equal("legacy-ai-key", await kit.Ai.GetKeyAsync());
        Assert.Equal(9, (await kit.GitHub.GetAsync())!.AppId);
        using (WorkspaceScope.Enter("lw2")) Assert.Equal("legacy-w2", (await kit.Credentials.GetAsync("Jira"))!.Secret);

        var report = await kit.Migrator.RunAsync();
        Assert.Equal((5, 0, 1, 1), (report.Migrated, report.AlreadyEnvelope, report.Skipped, report.Failed));

        string[] migrated = [Path.Combine(kit.SecretsDir, "Jira.cred"), Path.Combine(kit.SecretsDir, "ServiceNow.cred"), Path.Combine(kit.SecretsDir, "workspaces", "lw2", "Jira.cred"), Path.Combine(kit.SecretsDir, "github-app", "default", "app.key"), Path.Combine(kit.AiDir, "provider.key")];
        Assert.All(migrated, f => Assert.StartsWith("REOSENV1.", SecretsKit.ReadShared(f)));
        Assert.Equal(("ApiToken", "j@x.com", "legacy-jira"), ((await kit.Credentials.GetAsync("Jira"))!.Kind, (await kit.Credentials.GetAsync("Jira"))!.Username, (await kit.Credentials.GetAsync("Jira"))!.Secret));
        Assert.Equal(("Basic", "svc", "legacy-sn"), ((await kit.Credentials.GetAsync("ServiceNow"))!.Kind, (await kit.Credentials.GetAsync("ServiceNow"))!.Username, (await kit.Credentials.GetAsync("ServiceNow"))!.Secret));
        using (WorkspaceScope.Enter("lw2")) Assert.Equal("legacy-w2", (await kit.Credentials.GetAsync("Jira"))!.Secret);
        Assert.Equal("legacy-ai-key", await kit.Ai.GetKeyAsync());
        Assert.Equal(pem, (await kit.GitHub.GetAsync())!.PrivateKeyPem);
        Assert.Equal(stuckBytes, File.ReadAllBytes(stuck));   // not lost, not touched
        Assert.True(File.Exists(Path.Combine(kit.SecretsDir, "workspaces", "ghost", "Jira.cred")));
        Assert.Equal((5, 1), (kit.Count("SELECT COUNT(*) FROM SecretAccessLog WHERE Operation='Migrate' AND Outcome='Ok'"), kit.Count("SELECT COUNT(*) FROM SecretAccessLog WHERE Operation='Migrate' AND Outcome='Failed'")));
        Assert.Equal(1, kit.Count("SELECT COUNT(*) FROM SyncAlerts WHERE SourceSystem='SyncEngine' AND Kind='IntegrityFailed' AND IsResolved=0 AND ErrorMessage LIKE '%connector:Jira%'"));
        Assert.NotEmpty(rt.Alerts);   // and the SignalR push

        // twice changes nothing
        var bytes = migrated.Select(SecretsKit.ReadSharedBytes).ToList();
        var again = await kit.Migrator.RunAsync();
        Assert.Equal((0, 5), (again.Migrated, again.AlreadyEnvelope));
        Assert.All(migrated.Select((f, i) => (f, i)), x => Assert.Equal(bytes[x.i], SecretsKit.ReadSharedBytes(x.f)));
        Assert.Equal(5, kit.Count("SELECT COUNT(*) FROM SecretAccessLog WHERE Operation='Migrate' AND Outcome='Ok'"));
        Assert.Equal(1, kit.Count("SELECT COUNT(*) FROM TenantKeys"));
        try { Directory.Delete(work, true); } catch (IOException) { /* temp */ }
    }

    // ---- concurrency ------------------------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task Concurrent_first_use_makes_one_key_and_concurrent_writes_of_one_secret_leave_a_readable_file()
    {
        using var kit = SecretsKit.Create();
        kit.AddTenant("t3", "gamma");
        var versions = await Task.WhenAll(Enumerable.Range(0, 16).Select(i => Task.Run(async () =>
        {
            var text = await kit.Envelope.SealAsync("t3", $"connector:n{i}", Encoding.UTF8.GetBytes("v" + i));
            return (i, text, (await kit.Keys.EnsureKeyAsync("t3")).KeyVersion);
        })));
        Assert.All(versions, v => Assert.Equal(1, v.Item3));
        Assert.Equal(1, kit.Count("SELECT COUNT(*) FROM TenantKeys WHERE TenantId='t3'"));
        foreach (var (i, text, _) in versions) Assert.Equal("v" + i, Encoding.UTF8.GetString(await kit.Envelope.OpenAsync("t3", $"connector:n{i}", text)));

        await Task.WhenAll(Enumerable.Range(0, 20).Select(i => Task.Run(() => kit.Credentials.SetAsync("Jira", new("ApiToken", "u", "secret-" + i)))));
        var final = (await kit.Credentials.GetAsync("Jira"))!.Secret;
        Assert.Matches("^secret-[0-9]+$", final);
        Assert.Empty(Directory.GetFiles(kit.SecretsDir, "*.tmp", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task Rotation_and_rewrap_run_while_writers_and_readers_work_and_nothing_fails_or_is_lost()
    {
        using var kit = SecretsKit.Create();
        await kit.Credentials.SetAsync("Jira", new("ApiToken", "u", "start"));
        var errors = new List<string>(); var written = 0;
        var workers = Enumerable.Range(0, 3).Select(w => Task.Run(async () =>
        {
            for (var i = 0; i < 25; i++)
            {
                try
                {
                    await kit.Credentials.SetAsync(w == 0 ? "Jira" : "ServiceNow", new("ApiToken", "u", $"s-{w}-{Interlocked.Increment(ref written)}"));
                    var c = await kit.Credentials.GetAsync("Jira");
                    if (c is null || !c.Secret.StartsWith("s-", StringComparison.Ordinal) && c.Secret != "start") lock (errors) errors.Add("bad read");
                }
                catch (Exception ex) { lock (errors) errors.Add(ex.GetType().Name + ": " + ex.Message); }
            }
        })).ToList();
        var rounds = 0;
        while (rounds < 3 || workers.Any(t => !t.IsCompleted))   // rotations and rewraps overlap the writers for as long as they run
        {
            Assert.True((await kit.Keys.RotateDataKeyAsync("default", Op)).IsOk);
            Assert.True((await kit.Keys.RewrapAsync("default", Op)).IsOk);
            rounds++;
        }
        await Task.WhenAll(workers);
        Assert.Empty(errors);
        Assert.Equal(1, kit.Count("SELECT COUNT(*) FROM TenantKeys WHERE Status='Active'"));
        Assert.Equal(1 + rounds, kit.Count("SELECT COUNT(*) FROM TenantKeys"));
        Assert.StartsWith("s-", (await kit.Credentials.GetAsync("Jira"))!.Secret);
    }

    // ---- provider selection ---------------------------------------------------------------------------------------------------------------------------

    [Theory]
    [InlineData("Aws", "IAwsKmsClient")]
    [InlineData("Azure", "IAzureKeyVaultClient")]
    [InlineData("Gcp", "IGcpKmsClient")]
    public async Task A_cloud_provider_without_a_client_stops_the_start_with_a_clear_message(string provider, string client)
    {
        using var kit = SecretsKit.Create(cfg: new() { ["Secrets:Kms:Provider"] = provider });
        var ex = Assert.Throws<InvalidOperationException>(() => kit.Sp.GetRequiredService<IKmsProvider>());
        Assert.Contains($"Secrets:Kms:Provider is {provider}", ex.Message);
        Assert.Contains(client, ex.Message);
        var start = await Assert.ThrowsAsync<InvalidOperationException>(async () => { foreach (var h in kit.Sp.GetServices<IHostedService>()) await h.StartAsync(default); });
        Assert.Contains(client, start.Message);
    }

    [Fact]
    public void An_unknown_provider_name_is_refused_when_the_services_are_registered()
    {
        var ex = Assert.Throws<InvalidOperationException>(() => SecretsKit.Create(cfg: new() { ["Secrets:Kms:Provider"] = "Vault" }));
        Assert.Contains("Secrets:Kms:Provider", ex.Message);
    }

    [Fact]
    public async Task The_whole_service_runs_on_a_cloud_provider_with_the_tenant_in_every_request_and_the_KEK_destroyed_by_a_shred()
    {
        var fake = new FakeKms();
        using var kit = SecretsKit.Create(cfg: new() { ["Secrets:Kms:Provider"] = "Aws" }, configure: s => s.AddSingleton<IAwsKmsClient>(new FakeAws(fake)));
        await kit.Credentials.SetAsync("Jira", new("ApiToken", "u", "aws-secret"));
        Assert.Equal("aws-secret", (await kit.Credentials.GetAsync("Jira"))!.Secret);
        var row = kit.Query("SELECT ProviderKind, KmsKeyRef FROM TenantKeys").Single();
        Assert.Equal(("Aws", "arn:aws:kms:test:key/reos-tenant-default"), ((string)row[0]!, (string)row[1]!));
        Assert.All(fake.Contexts, c => Assert.Equal("tenant=default", c));   // every Encrypt and Decrypt carried the tenant
        Assert.True((await kit.Keys.RewrapAsync("default", Op)).IsOk);
        Assert.Contains("Rotate", fake.Calls.Select(c => c.Split(' ')[0]));
        Assert.Equal("aws-secret", (await kit.Credentials.GetAsync("Jira"))!.Secret);
        Assert.True((await kit.Keys.ShredAsync("default", "default", "test teardown", Op)).IsOk);
        Assert.Contains("Destroy", fake.Calls.Select(c => c.Split(' ')[0]));
        var ex = await Assert.ThrowsAsync<ConnectorException>(() => kit.Credentials.GetAsync("Jira"));
        Assert.Contains("destroyed", ex.Message);
    }

    // ---- the canary scan -----------------------------------------------------------------------------------------------------------------------------

    [SqliteOnlyFact("copies the SQLite file with BackupRunner")]
    public async Task No_secret_value_reaches_the_database_the_audit_trail_the_access_log_a_log_line_a_backup_or_an_exception()
    {
        var canaries = new[] { "CANARY-JIRA-9f3a71", "CANARY-SN-4b7c02", "CANARY-AI-5d2e88", "CANARY-GHKEY-8e1f66", "CANARY-WS-2a6b19", "CANARY-T2-7c4d53", "CANARY-LEGACY-6a0c91", "canary-user@example.com", "canary-svc-user" };
        var work = Directory.CreateTempSubdirectory("reos-scan-").FullName;
        var ring = RingIn(work);
        var rt = new SyncTestKit.RecordingRealtime();
        using var kit = SecretsKit.Create(ring, work, configure: s => s.AddSingleton<IRealtimePublisher>(rt));
        kit.AddTenant("t2", "acme"); kit.AddWorkspace("sec-w2", "t2");
        var thrown = new List<string>();
        async Task Try(Func<Task> f) { try { await f(); } catch (Exception ex) { thrown.Add(ex.ToString()); } }

        // every path: set, get, clear, workspace and tenant, rotate, sweep, rewrap, migration, failures, shred, backup
        await kit.Credentials.SetAsync("Jira", new("ApiToken", "canary-user@example.com", canaries[0]));
        await kit.Credentials.SetAsync("ServiceNow", new("Basic", "canary-svc-user", canaries[1]));
        await kit.Ai.SetKeyAsync(canaries[2]);
        await kit.GitHub.SetAsync(new GitHubAppSecret(3, "-----BEGIN RSA PRIVATE KEY-----\n" + canaries[3] + "\n-----END RSA PRIVATE KEY-----"));
        using (WorkspaceScope.Enter("sec-w2")) { await kit.Credentials.SetAsync("Jira", new("ApiToken", "canary-user@example.com", canaries[4])); await kit.Credentials.SetAsync("ServiceNow", new("Basic", "x", canaries[5])); }
        Assert.Equal(canaries[0], (await kit.Credentials.GetAsync("Jira"))!.Secret);   // the paths really ran
        Assert.Equal(canaries[2], await kit.Ai.GetKeyAsync());
        Assert.Contains(canaries[3], (await kit.GitHub.GetAsync())!.PrivateKeyPem);
        Assert.Equal("Basic", await kit.Credentials.KindAsync("ServiceNow"));

        Assert.True((await kit.Keys.RotateDataKeyAsync("default", Op)).IsOk);
        Assert.True((await kit.Migrator.ReencryptAsync()) >= 1);
        Assert.True((await kit.Keys.RewrapAllAsync(Op)).IsOk);

        var legacy = Path.Combine(kit.SecretsDir, "workspaces", "sec-w2", "Jira.cred");   // a legacy blob with a canary, and a file another ring wrote
        File.WriteAllText(Path.Combine(kit.SecretsDir, "workspaces", "sec-w2", "ServiceNow.cred"), ring.CreateProtector(DataProtectionCredentialStore.Purpose).CreateProtector("workspace:sec-w2").Protect(JsonSerializer.Serialize(new { Kind = "Basic", Username = "u", Secret = canaries[6] })));
        File.WriteAllText(legacy, new EphemeralDataProtectionProvider().CreateProtector(DataProtectionCredentialStore.Purpose).Protect(canaries[6]));
        await kit.Migrator.RunAsync();
        using (WorkspaceScope.Enter("sec-w2")) { await Try(() => kit.Credentials.GetAsync("Jira")); }

        // failures: wrong tenant, tampered file, other ring, destroyed keys, wrong slug
        var text = await kit.Envelope.SealAsync("default", "connector:Jira", Encoding.UTF8.GetBytes(canaries[0]));
        await Try(() => kit.Envelope.OpenAsync("t2", "connector:Jira", text));
        await Try(() => kit.Envelope.OpenAsync("default", "connector:Other", text));
        await Try(() => kit.Envelope.OpenAsync("default", "connector:Jira", text[..^6] + "AAAAAA"));
        using (TenantScope.Enter("t2")) await Try(() => kit.Envelope.OpenAsync("default", "connector:Jira", text));
        using (var other = SecretsKit.Create(new EphemeralDataProtectionProvider(), work))
        {
            await Try(() => other.Credentials.GetAsync("Jira"));
            await Try(() => other.Keys.RewrapAsync("default", Op).ContinueWith(t => t.Result));
            await Try(() => other.Migrator.RunAsync());
            Assert.Null(await other.Ai.GetKeyAsync());
            kit.Logs.Lines.AddRange(other.Logs.Lines);
        }
        Assert.Equal(SecretGuards.SlugMismatch, (await kit.Keys.ShredAsync("t2", "nope", "x", Op)).Failures[0].Guard);
        Assert.True((await kit.Keys.ShredAsync("t2", "acme", "scan test", Op)).IsOk);
        using (WorkspaceScope.Enter("sec-w2")) { await Try(() => kit.Credentials.GetAsync("ServiceNow")); await Try(() => kit.Credentials.SetAsync("ServiceNow", new("Basic", "x", canaries[5]))); }
        Assert.True(await kit.Credentials.ClearAsync("ServiceNow"));
        var backup = BackupRunner.Backup($"Data Source={kit.DbPath};Pooling=False", Path.Combine(work, "backups"), kit.Time.GetUtcNow().UtcDateTime);
        Assert.NotEmpty(thrown);   // the failure paths really threw

        // the scan
        var haystack = new List<(string Where, byte[] Bytes)>();
        foreach (var f in Directory.GetFiles(Path.GetDirectoryName(kit.DbPath)!, "releasemgmt.db*")) haystack.Add((Path.GetFileName(f), SecretsKit.ReadSharedBytes(f)));   // the database, its WAL and SHM
        haystack.Add(("backup", File.ReadAllBytes(backup)));
        string Table(string sql) => string.Join("\n", kit.Query(sql).Select(r => string.Join("|", r.Select(v => v?.ToString()))));
        haystack.Add(("AuditEvents", Encoding.UTF8.GetBytes(Table("SELECT * FROM AuditEvents"))));
        haystack.Add(("SecretAccessLog", Encoding.UTF8.GetBytes(Table("SELECT * FROM SecretAccessLog"))));
        haystack.Add(("TenantKeys", Encoding.UTF8.GetBytes(Table("SELECT Id,TenantId,KeyVersion,ProviderKind,KmsKeyRef,KekVersion,Status,DestroyReason FROM TenantKeys"))));
        haystack.Add(("SyncAlerts", Encoding.UTF8.GetBytes(Table("SELECT ErrorMessage, Fingerprint FROM SyncAlerts"))));
        lock (kit.Logs.Lines) haystack.Add(("log output", Encoding.UTF8.GetBytes(string.Join("\n", kit.Logs.Lines))));
        haystack.Add(("exception messages", Encoding.UTF8.GetBytes(string.Join("\n", thrown))));
        haystack.Add(("exposed alerts", Encoding.UTF8.GetBytes(string.Join("\n", rt.Alerts))));
        foreach (var f in Directory.GetFiles(kit.SecretsDir, "*", SearchOption.AllDirectories).Concat(Directory.GetFiles(kit.AiDir, "*", SearchOption.AllDirectories))) haystack.Add((Path.GetRelativePath(work, f), File.ReadAllBytes(f)));   // the secret files themselves are envelopes
        foreach (var c in canaries)
            foreach (var (where, bytes) in haystack)
            {
                Assert.False(bytes.AsSpan().IndexOf(Encoding.UTF8.GetBytes(c)) >= 0, $"the canary {c} appears in {where}");
                Assert.False(bytes.AsSpan().IndexOf(Encoding.UTF8.GetBytes(Convert.ToBase64String(Encoding.UTF8.GetBytes(c)))) >= 0, $"the base64 of the canary {c} appears in {where}");
            }
        // the scanner itself works: names that ARE stored are found
        Assert.True(haystack.Single(h => h.Where == "SecretAccessLog").Bytes.AsSpan().IndexOf("connector:Jira"u8) >= 0);
        Assert.True(kit.Logs.Lines.Count > 0 && thrown.Count >= 6);
        try { Directory.Delete(work, true); } catch (IOException) { /* temp */ }
    }
}
