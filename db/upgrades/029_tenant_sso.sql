-- Upgrade 029 (REOS-200; D45, D66): per-tenant single sign-on (OIDC and SAML) and SCIM provisioning.
-- From: migrations 20261204033411_Schema + 20261204033431_Triggers (after 028).
-- To:   migrations 20261204061411_Schema + 20261204061423_Triggers.
-- Run with the app stopped and after a backup (docs/RUNBOOK_OPERATIONS.md section 8):  sqlite3 releaseos.db < db/upgrades/029_tenant_sso.sql
-- One transaction. Text below is verbatim from db/schema.sql (the three blocks delimited ">>> UPGRADE 029"):
--  * New tables: TenantIdentityProviders, TenantIdpCertificates, TenantGroupRoleMappings, ScimTokens, ScimUsers, ScimGroups, ScimGroupMembers and SsoAssertionReplays. They start EMPTY: a tenant has no connection until its administrator
--    sets one up, so nobody's sign-in changes after the upgrade. No secret is stored in them (CLAUDE.md rule 11): client secrets and request-signing keys are Data Protection files, a SCIM token is shown once and only its SHA-256 is kept.
--  * New triggers: 17 (a row never changes tenant; a certificate, a provisioned person and a group member are of their tenant; a SAML connection is never active without a trusted certificate and its last certificate cannot be retired;
--    an identity of one tenant cannot be bound to an account of another). New indexes: 6. No existing table changes, so nothing is rebuilt and no existing trigger is dropped.
-- Written against the state after 028. The three places marked CHAIN 1-3 carry the previous pair as the guard and the regenerated pair as the result:
-- the coordinator re-chains this script after whichever merges first, and renumbers it if it must.

PRAGMA foreign_keys=OFF;
BEGIN IMMEDIATE;

-- Refuses to run twice or against the wrong database: the INSERT fails on the CHECK unless exactly the previous upgrade's migrations are recorded.
CREATE TEMP TABLE _upgrade_guard (ok INTEGER CHECK (ok = 1));
INSERT INTO _upgrade_guard SELECT (SELECT group_concat(MigrationId, ',') FROM (SELECT MigrationId FROM __EFMigrationsHistory ORDER BY MigrationId))
    = '20261204033411_Schema,20261204033431_Triggers';   -- CHAIN 1
DROP TABLE _upgrade_guard;

-- >>> UPGRADE 029 (REOS-200): per-tenant single sign-on (OIDC and SAML) and SCIM provisioning. TABLES. Delimited so a merge with another session's block is a paste. >>>
-- A tenant brings its own identity provider. One connection per tenant (TenantIdentityProviders), its SAML signing certificates (TenantIdpCertificates, public keys only, so a certificate can be rotated with an overlap),
-- an explicit group-to-role table (TenantGroupRoleMappings: a person gets a role only from a group listed here, never by default), SCIM bearer tokens (ScimTokens: only the SHA-256 is kept, like ApiTokens),
-- the people and groups the identity provider pushed (ScimUsers, ScimGroups, ScimGroupMembers) and the SAML assertion ids already seen (SsoAssertionReplays).
-- NO SECRET IS STORED HERE (CLAUDE.md rule 11): the OIDC client secret and the SAML request-signing key live in Data Protection files under the credentials directory, one set per tenant; these tables say only that one is set.
-- Every table carries TenantId (the last column, marked UPGRADE 029) and none carries a WorkspaceId: the connection is the tenant's, above its workspaces (docs/TENANCY.md). A row never changes tenant.
CREATE TABLE TenantIdentityProviders (                    -- the tenant's one sign-in connection; Status Active turns it on, EnforceSso turns every other way in off for the tenant's people
    Id TEXT PRIMARY KEY,
    Protocol TEXT NOT NULL CHECK (Protocol IN ('Oidc','Saml')),
    Status TEXT NOT NULL DEFAULT 'Draft' CHECK (Status IN ('Draft','Active','Disabled')),
    DisplayName TEXT NOT NULL CHECK (length(trim(DisplayName)) BETWEEN 1 AND 100),
    Issuer TEXT CHECK (Issuer IS NULL OR length(Issuer) BETWEEN 1 AND 500),   -- OIDC: the issuer ('iss') the ID token must carry; SAML: the identity provider's entityID. Also the IdpIssuer of the people who sign in through it, so one issuer belongs to one tenant
    ClientId TEXT CHECK (ClientId IS NULL OR length(ClientId) BETWEEN 1 AND 300),   -- OIDC client id (not a secret); also the audience the ID token must name
    SsoUrl TEXT CHECK (SsoUrl IS NULL OR (length(SsoUrl) BETWEEN 9 AND 1000 AND SsoUrl GLOB 'https://*')),   -- SAML: the identity provider's single sign-on address (HTTP-Redirect binding); always https
    GroupClaim TEXT NOT NULL DEFAULT 'groups' CHECK (length(GroupClaim) BETWEEN 1 AND 200),   -- the claim or attribute that carries the person's groups
    EnforceSso INTEGER NOT NULL DEFAULT 0 CHECK (EnforceSso IN (0,1)),   -- 1: the tenant's people can sign in only through this connection (needs Status Active)
    ClockSkewSeconds INTEGER NOT NULL DEFAULT 120 CHECK (ClockSkewSeconds BETWEEN 0 AND 300),   -- how far the identity provider's clock may differ from ours when a time in an assertion or token is checked
    DefaultWorkspaceId TEXT REFERENCES Workspaces(Id),   -- the tenant's workspace a person provisioned by SSO or SCIM joins; NULL = the tenant's oldest active workspace
    SecretSetAt TEXT,                                     -- when the OIDC client secret was stored (the value is a Data Protection file, never a row)
    CreatedByUserId TEXT NOT NULL REFERENCES Users(Id),
    CreatedAt TEXT NOT NULL,
    LastChangedByUserId TEXT REFERENCES Users(Id),
    LastChangedAt TEXT,
    Version INTEGER NOT NULL DEFAULT 1,
    TenantId TEXT NOT NULL UNIQUE REFERENCES Tenants(Id),   -- UPGRADE 029 (REOS-200): the tenant that owns this row; one connection per tenant
    CHECK (Status <> 'Active' OR (Issuer IS NOT NULL AND (Protocol = 'Saml' OR ClientId IS NOT NULL) AND (Protocol = 'Oidc' OR SsoUrl IS NOT NULL))),
    CHECK (EnforceSso = 0 OR Status = 'Active')
);

CREATE TABLE TenantIdpCertificates (                      -- the identity provider's SAML signing certificates the tenant trusts (public certificates only). Rotation: add the new one, then retire the old one
    Id TEXT PRIMARY KEY,
    ProviderId TEXT NOT NULL REFERENCES TenantIdentityProviders(Id) ON DELETE CASCADE,
    ThumbprintSha256 TEXT NOT NULL CHECK (length(ThumbprintSha256) = 64 AND ThumbprintSha256 NOT GLOB '*[^0-9a-f]*'),
    CertificatePem TEXT NOT NULL CHECK (length(CertificatePem) BETWEEN 100 AND 8000 AND CertificatePem LIKE '%BEGIN CERTIFICATE%'),
    Subject TEXT CHECK (Subject IS NULL OR length(Subject) <= 500),
    NotBeforeAt TEXT NOT NULL,
    NotAfterAt TEXT NOT NULL,
    Status TEXT NOT NULL DEFAULT 'Active' CHECK (Status IN ('Active','Retired')),   -- Retired is no longer trusted; the row stays as history
    AddedByUserId TEXT NOT NULL REFERENCES Users(Id),
    AddedAt TEXT NOT NULL,
    RetiredAt TEXT,
    RetiredByUserId TEXT REFERENCES Users(Id),
    Version INTEGER NOT NULL DEFAULT 1,
    TenantId TEXT NOT NULL REFERENCES Tenants(Id),   -- UPGRADE 029 (REOS-200): the tenant that owns this row (the provider's)
    UNIQUE (ProviderId, ThumbprintSha256),
    CHECK (NotAfterAt > NotBeforeAt),
    CHECK ((Status = 'Retired') = (RetiredAt IS NOT NULL) AND (RetiredAt IS NULL) = (RetiredByUserId IS NULL))
);

CREATE TABLE TenantGroupRoleMappings (                    -- the ONLY way an identity gets a role: a group the identity provider names (a group claim, or a SCIM group) and the app role it gives. No row, no role
    Id TEXT PRIMARY KEY,
    ExternalGroup TEXT NOT NULL CHECK (length(trim(ExternalGroup)) BETWEEN 1 AND 255),   -- the group's value as the identity provider sends it (a name or an object id)
    Role TEXT NOT NULL CHECK (Role IN ('Viewer','ReleaseManager','RTE','GovernanceOfficer')),
    CreatedByUserId TEXT NOT NULL REFERENCES Users(Id),
    CreatedAt TEXT NOT NULL,
    Version INTEGER NOT NULL DEFAULT 1,
    TenantId TEXT NOT NULL REFERENCES Tenants(Id),   -- UPGRADE 029 (REOS-200): the tenant that owns this row
    UNIQUE (TenantId, ExternalGroup)
);

CREATE TABLE ScimTokens (                                 -- the bearer token the tenant's identity provider presents to /scim/v2. Shown once; only the SHA-256 is kept. Never wider than its tenant
    Id TEXT PRIMARY KEY,
    Name TEXT NOT NULL CHECK (length(trim(Name)) BETWEEN 1 AND 100),
    TokenPrefix TEXT NOT NULL CHECK (length(TokenPrefix) BETWEEN 4 AND 12),
    TokenSha256 TEXT NOT NULL UNIQUE CHECK (length(TokenSha256) = 64 AND TokenSha256 NOT GLOB '*[^0-9a-f]*'),
    ExpiresAt TEXT,                                       -- NULL = does not expire
    CreatedByUserId TEXT NOT NULL REFERENCES Users(Id),
    CreatedAt TEXT NOT NULL,
    LastUsedAt TEXT,                                      -- written at most once a minute, without a Version bump: last write wins
    RevokedAt TEXT,
    RevokedByUserId TEXT REFERENCES Users(Id),
    Version INTEGER NOT NULL DEFAULT 1,
    TenantId TEXT NOT NULL REFERENCES Tenants(Id),   -- UPGRADE 029 (REOS-200): the one tenant this token can reach
    CHECK ((RevokedAt IS NULL) = (RevokedByUserId IS NULL)),
    CHECK (ExpiresAt IS NULL OR ExpiresAt > CreatedAt)
);

CREATE TABLE ScimUsers (                                  -- a person the identity provider provisioned (or one it matched to an existing account). Active is what the identity provider says; Users.IsActive also needs a role
    UserId TEXT PRIMARY KEY REFERENCES Users(Id),
    UserName TEXT NOT NULL COLLATE NOCASE CHECK (length(trim(UserName)) BETWEEN 1 AND 320),
    ExternalId TEXT CHECK (ExternalId IS NULL OR length(ExternalId) BETWEEN 1 AND 255),
    Active INTEGER NOT NULL DEFAULT 1 CHECK (Active IN (0,1)),
    ProvisionedAt TEXT NOT NULL,
    DeprovisionedAt TEXT,                                 -- set when the identity provider deactivated or deleted them; access ends within the documented time (docs/SSO_SCIM.md)
    LastSyncedAt TEXT NOT NULL,
    Version INTEGER NOT NULL DEFAULT 1,
    TenantId TEXT NOT NULL REFERENCES Tenants(Id),   -- UPGRADE 029 (REOS-200): the tenant that owns this row (the person's)
    UNIQUE (TenantId, UserName),
    CHECK ((Active = 1) = (DeprovisionedAt IS NULL))
);

CREATE TABLE ScimGroups (                                 -- a group the identity provider pushed; it gives a role only when TenantGroupRoleMappings lists it (by DisplayName or ExternalId)
    Id TEXT PRIMARY KEY,
    DisplayName TEXT NOT NULL CHECK (length(trim(DisplayName)) BETWEEN 1 AND 255),
    ExternalId TEXT CHECK (ExternalId IS NULL OR length(ExternalId) BETWEEN 1 AND 255),
    CreatedAt TEXT NOT NULL,
    LastChangedAt TEXT NOT NULL,
    Version INTEGER NOT NULL DEFAULT 1,
    TenantId TEXT NOT NULL REFERENCES Tenants(Id),   -- UPGRADE 029 (REOS-200): the tenant that owns this row
    UNIQUE (TenantId, DisplayName)
);

CREATE TABLE ScimGroupMembers (                           -- who the identity provider says is in a group; the membership is replaced, never edited in place
    GroupId TEXT NOT NULL REFERENCES ScimGroups(Id) ON DELETE CASCADE,
    UserId TEXT NOT NULL REFERENCES Users(Id),
    AddedAt TEXT NOT NULL,
    TenantId TEXT NOT NULL REFERENCES Tenants(Id),   -- UPGRADE 029 (REOS-200): the tenant that owns this row (the group's and the person's)
    PRIMARY KEY (GroupId, UserId)
);

CREATE TABLE SsoAssertionReplays (                        -- replay protection: a SAML assertion id is accepted once per tenant, until it expires (plus clock skew). Rows past ExpiresAt are pruned
    TenantId TEXT NOT NULL REFERENCES Tenants(Id),   -- UPGRADE 029 (REOS-200): the tenant the assertion was for
    AssertionId TEXT NOT NULL CHECK (length(AssertionId) BETWEEN 1 AND 300),
    SeenAt TEXT NOT NULL,
    ExpiresAt TEXT NOT NULL,
    PRIMARY KEY (TenantId, AssertionId)
);
-- <<< UPGRADE 029 TABLES <<<

-- >>> UPGRADE 029 (REOS-200): per-tenant SSO and SCIM. TRIGGERS, in file order (SQLite fires same-event triggers newest-first, so the rule written last is the one reported first). >>>
-- A row of these tables never changes tenant, and each is of the tenant of the row it points at: an identity of tenant A can never be bound to, listed in or provisioned into tenant B.
CREATE TRIGGER trg_Sso_Idp_TenantFixed BEFORE UPDATE OF TenantId ON TenantIdentityProviders WHEN NEW.TenantId IS NOT OLD.TenantId
BEGIN SELECT RAISE(ABORT, 'A row cannot move to another tenant'); END;
CREATE TRIGGER trg_Sso_IdpCert_TenantFixed BEFORE UPDATE OF TenantId ON TenantIdpCertificates WHEN NEW.TenantId IS NOT OLD.TenantId
BEGIN SELECT RAISE(ABORT, 'A row cannot move to another tenant'); END;
CREATE TRIGGER trg_Sso_Mapping_TenantFixed BEFORE UPDATE OF TenantId ON TenantGroupRoleMappings WHEN NEW.TenantId IS NOT OLD.TenantId
BEGIN SELECT RAISE(ABORT, 'A row cannot move to another tenant'); END;
CREATE TRIGGER trg_Scim_Token_TenantFixed BEFORE UPDATE OF TenantId ON ScimTokens WHEN NEW.TenantId IS NOT OLD.TenantId
BEGIN SELECT RAISE(ABORT, 'A row cannot move to another tenant'); END;
CREATE TRIGGER trg_Scim_User_TenantFixed BEFORE UPDATE OF TenantId ON ScimUsers WHEN NEW.TenantId IS NOT OLD.TenantId
BEGIN SELECT RAISE(ABORT, 'A row cannot move to another tenant'); END;
CREATE TRIGGER trg_Scim_Group_TenantFixed BEFORE UPDATE OF TenantId ON ScimGroups WHEN NEW.TenantId IS NOT OLD.TenantId
BEGIN SELECT RAISE(ABORT, 'A row cannot move to another tenant'); END;
CREATE TRIGGER trg_Scim_Member_TenantFixed BEFORE UPDATE OF TenantId ON ScimGroupMembers WHEN NEW.TenantId IS NOT OLD.TenantId
BEGIN SELECT RAISE(ABORT, 'A row cannot move to another tenant'); END;
CREATE TRIGGER trg_Sso_IdpCert_ProviderTenant BEFORE INSERT ON TenantIdpCertificates
WHEN NOT EXISTS (SELECT 1 FROM TenantIdentityProviders p WHERE p.Id = NEW.ProviderId AND p.TenantId = NEW.TenantId)
BEGIN SELECT RAISE(ABORT, 'A certificate belongs to the tenant of its identity provider'); END;
CREATE TRIGGER trg_Sso_Idp_WorkspaceTenantInsert BEFORE INSERT ON TenantIdentityProviders
WHEN NEW.DefaultWorkspaceId IS NOT NULL AND NOT EXISTS (SELECT 1 FROM Workspaces w WHERE w.Id = NEW.DefaultWorkspaceId AND w.TenantId = NEW.TenantId)
BEGIN SELECT RAISE(ABORT, 'The workspace people join by sign-in must be a workspace of the tenant'); END;
CREATE TRIGGER trg_Sso_Idp_WorkspaceTenantUpdate BEFORE UPDATE OF DefaultWorkspaceId ON TenantIdentityProviders
WHEN NEW.DefaultWorkspaceId IS NOT NULL AND NOT EXISTS (SELECT 1 FROM Workspaces w WHERE w.Id = NEW.DefaultWorkspaceId AND w.TenantId = NEW.TenantId)
BEGIN SELECT RAISE(ABORT, 'The workspace people join by sign-in must be a workspace of the tenant'); END;
CREATE TRIGGER trg_Sso_Idp_SamlNeedsCertInsert BEFORE INSERT ON TenantIdentityProviders
WHEN NEW.Protocol = 'Saml' AND NEW.Status = 'Active'
BEGIN SELECT RAISE(ABORT, 'A SAML connection cannot be active without a trusted signing certificate'); END;
CREATE TRIGGER trg_Sso_Idp_SamlNeedsCertUpdate BEFORE UPDATE OF Status, Protocol ON TenantIdentityProviders
WHEN NEW.Protocol = 'Saml' AND NEW.Status = 'Active' AND NOT EXISTS (SELECT 1 FROM TenantIdpCertificates c WHERE c.ProviderId = NEW.Id AND c.Status = 'Active')
BEGIN SELECT RAISE(ABORT, 'A SAML connection cannot be active without a trusted signing certificate'); END;
CREATE TRIGGER trg_Sso_IdpCert_KeepOneActive BEFORE UPDATE OF Status ON TenantIdpCertificates
WHEN NEW.Status = 'Retired' AND OLD.Status = 'Active'
 AND EXISTS (SELECT 1 FROM TenantIdentityProviders p WHERE p.Id = NEW.ProviderId AND p.Protocol = 'Saml' AND p.Status = 'Active')
 AND NOT EXISTS (SELECT 1 FROM TenantIdpCertificates c WHERE c.ProviderId = NEW.ProviderId AND c.Status = 'Active' AND c.Id <> NEW.Id)
BEGIN SELECT RAISE(ABORT, 'The last trusted certificate of an active SAML connection cannot be retired: add the new one first'); END;
CREATE TRIGGER trg_Scim_User_TenantOfUser BEFORE INSERT ON ScimUsers
WHEN NOT EXISTS (SELECT 1 FROM Users u WHERE u.Id = NEW.UserId AND u.TenantId = NEW.TenantId)
BEGIN SELECT RAISE(ABORT, 'A provisioned person belongs to the tenant of the provisioning'); END;
CREATE TRIGGER trg_Scim_Member_Tenant BEFORE INSERT ON ScimGroupMembers
WHEN NOT EXISTS (SELECT 1 FROM ScimGroups g WHERE g.Id = NEW.GroupId AND g.TenantId = NEW.TenantId)
  OR NOT EXISTS (SELECT 1 FROM Users u WHERE u.Id = NEW.UserId AND u.TenantId = NEW.TenantId)
BEGIN SELECT RAISE(ABORT, 'A group and its members belong to one tenant'); END;
CREATE TRIGGER trg_Sso_Identity_TenantInsert BEFORE INSERT ON Users
WHEN NEW.IdpIssuer IS NOT NULL AND EXISTS (SELECT 1 FROM TenantIdentityProviders p WHERE p.Issuer = NEW.IdpIssuer AND p.TenantId <> NEW.TenantId)
BEGIN SELECT RAISE(ABORT, 'An identity of one tenant cannot be bound to an account of another tenant'); END;
CREATE TRIGGER trg_Sso_Identity_TenantUpdate BEFORE UPDATE OF IdpIssuer ON Users
WHEN NEW.IdpIssuer IS NOT NULL AND EXISTS (SELECT 1 FROM TenantIdentityProviders p WHERE p.Issuer = NEW.IdpIssuer AND p.TenantId <> NEW.TenantId)
BEGIN SELECT RAISE(ABORT, 'An identity of one tenant cannot be bound to an account of another tenant'); END;
-- <<< UPGRADE 029 TRIGGERS <<<

-- >>> UPGRADE 029 (REOS-200): per-tenant SSO and SCIM. INDEXES. >>>
CREATE UNIQUE INDEX UX_TenantIdp_Issuer ON TenantIdentityProviders(Issuer) WHERE Issuer IS NOT NULL;
CREATE UNIQUE INDEX UX_ScimUsers_ExternalId ON ScimUsers(TenantId, ExternalId) WHERE ExternalId IS NOT NULL;
CREATE UNIQUE INDEX UX_ScimGroups_ExternalId ON ScimGroups(TenantId, ExternalId) WHERE ExternalId IS NOT NULL;
CREATE INDEX IX_ScimTokens_Tenant ON ScimTokens(TenantId, RevokedAt);
CREATE INDEX IX_ScimGroupMembers_User ON ScimGroupMembers(UserId);
CREATE INDEX IX_SsoAssertionReplays_Expiry ON SsoAssertionReplays(ExpiresAt);
-- <<< UPGRADE 029 INDEXES <<<

-- The app's startup migration must see the new migrations as applied.
DELETE FROM __EFMigrationsHistory WHERE MigrationId IN ('20261204033411_Schema', '20261204033431_Triggers');   -- CHAIN 2
INSERT INTO __EFMigrationsHistory (MigrationId, ProductVersion) VALUES   -- CHAIN 3
    ('20261204061411_Schema', '10.0.12'),
    ('20261204061423_Triggers', '10.0.12');

COMMIT;
PRAGMA foreign_keys=ON;
PRAGMA foreign_key_check;
PRAGMA integrity_check;
