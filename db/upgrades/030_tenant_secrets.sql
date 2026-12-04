-- Upgrade 030 (REOS-202; docs/TENANT_SECRETS_DESIGN.md): per-tenant secrets. Envelope encryption: a data key per tenant, stored only wrapped by a KMS-held key-encryption key; an append-only log of secret access.
-- From: migrations 20261204033411_Schema + 20261204033431_Triggers (after 028).
-- To:   migrations 20261204061205_Schema + 20261204061231_Triggers.
-- Run with the app stopped and after a backup (docs/RUNBOOK_OPERATIONS.md section 8):  sqlite3 releaseos.db < db/upgrades/030_tenant_secrets.sql
-- One transaction. Text below is verbatim from db/schema.sql (the three blocks delimited ">>> UPGRADE 030"):
--  * New tables: TenantKeys and SecretAccessLog. They start EMPTY: no key exists until a tenant's first secret is written (the app creates the tenant's first data key then), and no secret
--    is stored in them (secrets stay out of SQLite as envelope-form files, CLAUDE.md rule 11; TenantKeys holds only WRAPPED data keys).
--  * New triggers: 12 (a key's identity is fixed, a destroyed key is final, a key row is never deleted, an active key holds a wrapped key, the access log is append-only, and a row's TenantId must
--    exist, never change and agree with its workspace and key). New indexes: 2 (one active key per tenant; the access log by tenant and time).
--    No existing table changes, so nothing is rebuilt and no existing trigger is dropped. The new triggers are APPENDED after every existing one, which is where db/schema.sql has them:
--    same-event triggers fire newest-first and the 12 are on tables no earlier trigger is on, so no existing trigger changes its place among its siblings.
--
-- Written against the state after 028 (029, REOS-200, is written in parallel against the same state). The three places marked CHAIN 1-3 carry the previous pair as the guard and the regenerated
-- pair as the result: the COORDINATOR RE-CHAINS this script after 029 when 029 merges (guard = 029's result pair), renumbers it if it must, and keeps the 030 blocks of db/schema.sql after 029's.

PRAGMA foreign_keys=OFF;
BEGIN IMMEDIATE;

-- Refuses to run twice or against the wrong database: the INSERT fails on the CHECK unless exactly the previous upgrade's migrations are recorded.
CREATE TEMP TABLE _upgrade_guard (ok INTEGER CHECK (ok = 1));
INSERT INTO _upgrade_guard SELECT (SELECT group_concat(MigrationId, ',') FROM (SELECT MigrationId FROM __EFMigrationsHistory ORDER BY MigrationId))
    = '20261204033411_Schema,20261204033431_Triggers';   -- CHAIN 1
DROP TABLE _upgrade_guard;

-- >>> UPGRADE 030 (REOS-202): per-tenant secrets. TABLES. Delimited so a merge with another session's block is a paste. >>>
-- Envelope encryption (docs/TENANT_SECRETS_DESIGN.md): a tenant has a data key (DEK), stored ONLY wrapped by a key-encryption key (KEK) held by a KMS. A database dump holds wrapped keys
-- (useless without the KMS) and no secret: the secrets themselves stay out of SQLite (CLAUDE.md rule 11), as files in envelope form. Both tables are tenant-level ("direct" row-level-security family).
-- TenantId has no DEFAULT here on purpose: a key or a log row that does not name its tenant is refused, it never lands in 'default' by accident.
CREATE TABLE TenantKeys (                                 -- one row per data-key version of a tenant; Retired keys still decrypt, a Destroyed key is final (crypto-shredding) and keeps its row as evidence
    Id TEXT PRIMARY KEY,
    TenantId TEXT NOT NULL REFERENCES Tenants(Id),
    KeyVersion INTEGER NOT NULL CHECK (KeyVersion >= 1),
    ProviderKind TEXT NOT NULL CHECK (ProviderKind IN ('Local','Aws','Azure','Gcp')),
    KmsKeyRef TEXT NOT NULL CHECK (length(KmsKeyRef) BETWEEN 1 AND 500),   -- the KEK's non-secret id (an ARN, a key URL, a Data Protection purpose); never key material
    KekVersion INTEGER NOT NULL DEFAULT 1 CHECK (KekVersion >= 1),   -- the KEK version that wrapped the data key: a KEK rotation rewraps (new KekVersion, same data key, no secret re-encrypted)
    WrappedDataKey TEXT NOT NULL DEFAULT '',              -- base64 of the data key wrapped by the KEK; '' once Destroyed. Never the data key itself.
    Status TEXT NOT NULL DEFAULT 'Active' CHECK (Status IN ('Active','Retired','Destroyed')),
    CreatedAt TEXT NOT NULL,
    CreatedByUserId TEXT REFERENCES Users(Id),
    RewrappedAt TEXT,
    RetiredAt TEXT,
    DestroyedAt TEXT,
    DestroyedByUserId TEXT REFERENCES Users(Id),
    DestroyReason TEXT CHECK (DestroyReason IS NULL OR length(DestroyReason) BETWEEN 1 AND 500),
    LastChangedByUserId TEXT REFERENCES Users(Id),
    LastChangedAt TEXT,
    Version INTEGER NOT NULL DEFAULT 1,
    CHECK ((Status = 'Destroyed' AND DestroyedAt IS NOT NULL AND WrappedDataKey = '') OR (Status <> 'Destroyed' AND DestroyedAt IS NULL)),   -- Destroyed, an empty wrapped key and a destruction time go together
    UNIQUE (TenantId, KeyVersion)
);

CREATE TABLE SecretAccessLog (                            -- append-only: who touched which secret of which tenant, and what happened. A secret's NAME (connector:Jira), never its value, never a wrapped key.
    Id TEXT PRIMARY KEY,
    TenantId TEXT NOT NULL REFERENCES Tenants(Id),
    KeyId TEXT REFERENCES TenantKeys(Id),
    SecretName TEXT NOT NULL CHECK (length(SecretName) BETWEEN 1 AND 200),
    Operation TEXT NOT NULL CHECK (Operation IN ('Read','Write','Delete','Rewrap','Rotate','Shred','Migrate')),
    Outcome TEXT NOT NULL CHECK (Outcome IN ('Ok','Denied','Failed')),
    ActorUserId TEXT REFERENCES Users(Id),
    WorkspaceId TEXT REFERENCES Workspaces(Id),           -- the workspace the work ran for, when there was one; NULL for host-wide work
    OccurredAt TEXT NOT NULL
);
-- <<< UPGRADE 030 TABLES <<<

-- >>> UPGRADE 030 (REOS-202): per-tenant secrets. TRIGGERS, in file order (SQLite fires same-event triggers newest-first, so the tenant rules at the end fire before the secret rules above them). >>>
-- A key's identity never changes, a destroyed key is final, a key row is never deleted, an active key holds a wrapped key, the access log is append-only, and TenantId must exist and never change.
CREATE TRIGGER trg_Secrets_KeyIsKept BEFORE DELETE ON TenantKeys
BEGIN SELECT RAISE(ABORT, 'A tenant key is never deleted: retire or destroy it'); END;
CREATE TRIGGER trg_Secrets_KeyIdentityIsFixed BEFORE UPDATE OF TenantId, KeyVersion, ProviderKind, CreatedAt ON TenantKeys
WHEN NEW.TenantId IS NOT OLD.TenantId OR NEW.KeyVersion IS NOT OLD.KeyVersion OR NEW.ProviderKind IS NOT OLD.ProviderKind OR NEW.CreatedAt IS NOT OLD.CreatedAt
BEGIN SELECT RAISE(ABORT, 'A tenant key keeps its tenant, version, provider and creation time'); END;
CREATE TRIGGER trg_Secrets_ActiveKeyNeedsWrapOnInsert BEFORE INSERT ON TenantKeys WHEN NEW.Status = 'Active' AND length(NEW.WrappedDataKey) = 0
BEGIN SELECT RAISE(ABORT, 'An active tenant key needs a wrapped data key'); END;
CREATE TRIGGER trg_Secrets_ActiveKeyNeedsWrapOnUpdate BEFORE UPDATE OF Status, WrappedDataKey ON TenantKeys WHEN NEW.Status = 'Active' AND length(NEW.WrappedDataKey) = 0
BEGIN SELECT RAISE(ABORT, 'An active tenant key needs a wrapped data key'); END;
CREATE TRIGGER trg_Secrets_KeyDestroyedIsFinal BEFORE UPDATE ON TenantKeys WHEN OLD.Status = 'Destroyed'
BEGIN SELECT RAISE(ABORT, 'A destroyed tenant key is final and never changes'); END;
CREATE TRIGGER trg_Secrets_AccessLogNoUpdate BEFORE UPDATE ON SecretAccessLog
BEGIN SELECT RAISE(ABORT, 'SecretAccessLog is append-only'); END;
CREATE TRIGGER trg_Secrets_AccessLogNoDelete BEFORE DELETE ON SecretAccessLog
BEGIN SELECT RAISE(ABORT, 'SecretAccessLog is append-only'); END;
CREATE TRIGGER trg_Tn_TenantKeys_TenantExists BEFORE INSERT ON TenantKeys
WHEN NOT EXISTS (SELECT 1 FROM Tenants t WHERE t.Id = NEW.TenantId)
BEGIN SELECT RAISE(ABORT, 'A row must belong to an existing tenant'); END;
CREATE TRIGGER trg_Tn_TenantKeys_Update BEFORE UPDATE OF TenantId ON TenantKeys WHEN NEW.TenantId IS NOT OLD.TenantId
BEGIN SELECT RAISE(ABORT, 'A row cannot move to another tenant'); END;
CREATE TRIGGER trg_Tn_SecretAccessLog_TenantExists BEFORE INSERT ON SecretAccessLog
WHEN NOT EXISTS (SELECT 1 FROM Tenants t WHERE t.Id = NEW.TenantId)
BEGIN SELECT RAISE(ABORT, 'A row must belong to an existing tenant'); END;
CREATE TRIGGER trg_Tn_SecretAccessLog_KeyTenant BEFORE INSERT ON SecretAccessLog
WHEN NEW.KeyId IS NOT NULL AND EXISTS (SELECT 1 FROM TenantKeys k WHERE k.Id = NEW.KeyId AND k.TenantId IS NOT NEW.TenantId)
BEGIN SELECT RAISE(ABORT, 'A log row cannot name the key of another tenant'); END;
CREATE TRIGGER trg_Tn_SecretAccessLog_Insert BEFORE INSERT ON SecretAccessLog
WHEN NEW.WorkspaceId IS NOT NULL AND EXISTS (SELECT 1 FROM Workspaces w WHERE w.Id = NEW.WorkspaceId AND w.TenantId IS NOT NEW.TenantId)
BEGIN SELECT RAISE(ABORT, 'A row must belong to the tenant of its workspace'); END;
-- <<< UPGRADE 030 TRIGGERS <<<

-- >>> UPGRADE 030 (REOS-202): per-tenant secrets. INDEXES. >>>
CREATE UNIQUE INDEX IX_TenantKeys_Active ON TenantKeys(TenantId) WHERE Status = 'Active';
CREATE INDEX IX_SecretAccessLog_Tenant ON SecretAccessLog(TenantId, OccurredAt);
-- <<< UPGRADE 030 INDEXES <<<

-- The app's startup migration must see the new migrations as applied.
DELETE FROM __EFMigrationsHistory WHERE MigrationId IN ('20261204033411_Schema', '20261204033431_Triggers');   -- CHAIN 2
INSERT INTO __EFMigrationsHistory (MigrationId, ProductVersion) VALUES   -- CHAIN 3
    ('20261204061205_Schema', '10.0.12'),
    ('20261204061231_Triggers', '10.0.12');

COMMIT;
PRAGMA foreign_keys=ON;
PRAGMA foreign_key_check;
PRAGMA integrity_check;
