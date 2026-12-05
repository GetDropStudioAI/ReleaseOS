-- Upgrade 034 (REOS-171): the GitHub deployment protection rule (GitHubProtectionApps, GitHubProtectionRules, GitHubProtectionDecisions).
-- From: migrations 20261205020342_Schema + 20261205020357_Triggers (after 033).
-- To:   migrations 20261205045908_Schema + 20261205045918_Triggers.
-- Run with the app stopped and after a backup (docs/RUNBOOK_OPERATIONS.md section 8):  sqlite3 releaseos.db < db/upgrades/034_github_protection.sql
-- One transaction. Text below is verbatim from db/schema.sql (the three blocks delimited ">>> UPGRADE 034"):
--  * New tables: GitHubProtectionApps, GitHubProtectionRules, GitHubProtectionDecisions. They start EMPTY and an App starts Disabled: nothing is decided for GitHub until an administrator turns on the 'deployment-gate' module, connects the protection App and enables it, so nothing about the running app changes after the upgrade.
--  * New triggers: 23 (nothing moves workspace or tenant; an approval needs the gate Certified or Waived at that moment; a decision is final and never deleted; a disabled App decides nothing; a revoked App and a removed rule are final). New indexes: 5.
--    No existing table changes, so nothing is rebuilt and no existing trigger is dropped.
-- Written against the state after 033. The three places marked CHAIN 1-3 carry the previous pair as the guard and the regenerated pair as the result.

PRAGMA foreign_keys=OFF;
BEGIN IMMEDIATE;

-- Refuses to run twice or against the wrong database: the INSERT fails on the CHECK unless exactly the previous upgrade's migrations are recorded.
CREATE TEMP TABLE _upgrade_guard (ok INTEGER CHECK (ok = 1));
INSERT INTO _upgrade_guard SELECT (SELECT group_concat(MigrationId, ',') FROM (SELECT MigrationId FROM __EFMigrationsHistory ORDER BY MigrationId))
    = '20261205020342_Schema,20261205020357_Triggers';   -- CHAIN 1
DROP TABLE _upgrade_guard;

-- >>> UPGRADE 034 (REOS-171): GitHub deployment protection rule. TABLES. Delimited so a merge with another session's block is a paste. >>>
-- ReleaseOS as an approval gate for a GitHub Environment. A SECOND GitHub App (the protection App; the read-only App of UPGRADE 027 stays read-only and keeps its database rule) holds the Deployments read/write permission and the deployment_protection_rule event.
-- On each deployment request GitHub calls the receiver; ReleaseOS finds the release the deployment belongs to (the ref or sha matches the tag a release manifest of UPGRADE 027 ends at), reads the state of the rule's gate and answers GitHub:
-- Certified (or Waived) approves, Failed rejects with a readable reason, anything else HOLDS (no answer is sent; a re-check answers when the gate moves). The rule is READ-ONLY on gates: nothing here certifies a gate or writes a status; a database rule refuses an approval unless the gate is Certified or Waived right now.
-- NO SECRET IS STORED HERE (CLAUDE.md rule 11): the App's private key and webhook secret live in the per-tenant secret store (REOS-202) as an envelope named github-protection:{app row id}; nothing here is a credential.
-- Opt-in twice: the workspace's 'deployment-gate' module (WorkspaceModules) and an App that starts Disabled; a Disabled or Revoked App decides nothing and records nothing.
CREATE TABLE GitHubProtectionApps (                       -- the protection App of one workspace; Revoked is history (decisions were recorded against it)
    Id TEXT PRIMARY KEY,                                  -- not a secret: it is in the receiver address /api/github-protection/v1/{Id}
    WorkspaceId TEXT NOT NULL DEFAULT 'default' REFERENCES Workspaces(Id),
    AppId INTEGER NOT NULL CHECK (AppId > 0),             -- GitHub's id of the App, from the App's settings page
    Status TEXT NOT NULL DEFAULT 'Disabled' CHECK (Status IN ('Disabled','Active','Revoked')),   -- Disabled: no event is decided. Active: credentials stored. Revoked: final
    CredentialVersion INTEGER NOT NULL DEFAULT 1 CHECK (CredentialVersion >= 1),   -- +1 each time the key and secret are replaced
    CredentialsSetAt TEXT,
    LastReceivedAt TEXT,                                  -- heartbeat of the receiver (no Version bump, no audit row)
    LastDecidedAt TEXT,
    CreatedByUserId TEXT NOT NULL REFERENCES Users(Id),
    CreatedAt TEXT NOT NULL,
    LastChangedByUserId TEXT REFERENCES Users(Id),
    LastChangedAt TEXT,
    Version INTEGER NOT NULL DEFAULT 1,
    TenantId TEXT NOT NULL DEFAULT 'default' REFERENCES Tenants(Id),   -- UPGRADE 034 (REOS-171): the tenant that owns this row
    CHECK (Status <> 'Active' OR CredentialsSetAt IS NOT NULL)
);

CREATE TABLE GitHubProtectionRules (                      -- which gate of a release a GitHub Environment waits for: one live rule per linked repository and environment name. GitHub allows at most 6 custom rules per environment; that limit is GitHub's and is shown, not enforced here
    Id TEXT PRIMARY KEY,
    WorkspaceId TEXT NOT NULL DEFAULT 'default' REFERENCES Workspaces(Id),
    AppRowId TEXT NOT NULL REFERENCES GitHubProtectionApps(Id),
    RepositoryId TEXT NOT NULL REFERENCES GitHubRepositories(Id),   -- a repository linked through the read-only App (UPGRADE 027): its tags and manifests are how a deployment finds its release
    EnvironmentName TEXT NOT NULL COLLATE NOCASE CHECK (length(EnvironmentName) BETWEEN 1 AND 255 AND EnvironmentName = trim(EnvironmentName)),   -- GitHub does not tell environment names apart by case
    GateName TEXT NOT NULL CHECK (length(trim(GateName)) BETWEEN 1 AND 100),   -- the gate of the release that must be Certified (matched by name, as the template spells it)
    Status TEXT NOT NULL DEFAULT 'Active' CHECK (Status IN ('Active','Removed')),
    CreatedByUserId TEXT NOT NULL REFERENCES Users(Id),
    CreatedAt TEXT NOT NULL,
    LastChangedByUserId TEXT REFERENCES Users(Id),
    LastChangedAt TEXT,
    Version INTEGER NOT NULL DEFAULT 1,
    TenantId TEXT NOT NULL DEFAULT 'default' REFERENCES Tenants(Id)   -- UPGRADE 034 (REOS-171): the tenant that owns this row
);

CREATE TABLE GitHubProtectionDecisions (                  -- one row per deployment request GitHub sent (keyed by the delivery id: GitHub redelivers): the record of what ReleaseOS decided and why. Never deleted
    Id TEXT PRIMARY KEY,
    WorkspaceId TEXT NOT NULL DEFAULT 'default' REFERENCES Workspaces(Id),
    AppRowId TEXT NOT NULL REFERENCES GitHubProtectionApps(Id),
    RuleId TEXT REFERENCES GitHubProtectionRules(Id),     -- NULL when no rule of ReleaseOS matched the repository and environment (the deployment is rejected: fail closed)
    DeliveryId TEXT NOT NULL CHECK (length(DeliveryId) BETWEEN 1 AND 128 AND DeliveryId NOT GLOB '*[^A-Za-z0-9._:@/=+-]*'),   -- X-GitHub-Delivery
    DeploymentId INTEGER NOT NULL CHECK (DeploymentId > 0),
    RunId INTEGER NOT NULL CHECK (RunId > 0),             -- the workflow run, from the callback address; the address itself is never stored or called (it is rebuilt from the repository and this id)
    InstallationId INTEGER NOT NULL CHECK (InstallationId > 0),
    Repository TEXT NOT NULL CHECK (Repository = lower(Repository) AND length(Repository) BETWEEN 3 AND 140 AND Repository GLOB '?*/?*' AND Repository NOT GLOB '*/*/*' AND Repository NOT GLOB '*[^a-z0-9._/-]*'),
    EnvironmentName TEXT NOT NULL CHECK (length(EnvironmentName) BETWEEN 1 AND 255),
    Ref TEXT CHECK (Ref IS NULL OR length(Ref) BETWEEN 1 AND 255),   -- the deployment's ref: a tag, a branch or a sha
    Sha TEXT CHECK (Sha IS NULL OR (length(Sha) IN (40,64) AND Sha NOT GLOB '*[^0-9a-f]*')),
    ReleaseTrainId TEXT CHECK (ReleaseTrainId IS NULL OR length(ReleaseTrainId) BETWEEN 1 AND 64),   -- the release the deployment was linked to; a plain id, no foreign key (the release may be archived; the decision stays as history)
    GateId TEXT CHECK (GateId IS NULL OR length(GateId) BETWEEN 1 AND 64),
    GateName TEXT CHECK (GateName IS NULL OR length(trim(GateName)) BETWEEN 1 AND 100),
    GateStatusSeen TEXT CHECK (GateStatusSeen IS NULL OR GateStatusSeen IN ('Pending','InProgress','Certified','Failed','Waived')),   -- what the gate said when this row was last judged
    State TEXT NOT NULL CHECK (State IN ('Held','Approved','Rejected','Expired')),   -- Held: waiting for the gate. Approved and Rejected are final and were sent to GitHub. Expired: GitHub stopped waiting (30 days) before the gate moved
    Reason TEXT NOT NULL CHECK (length(trim(Reason)) BETWEEN 1 AND 500),   -- readable: what the person on the GitHub run sees
    Comment TEXT CHECK (Comment IS NULL OR length(trim(Comment)) BETWEEN 1 AND 1000),   -- the comment sent with the answer, with the link back to the release
    CallbackStatus TEXT NOT NULL DEFAULT 'None' CHECK (CallbackStatus IN ('None','Pending','Sent','Failed')),   -- whether GitHub has been told the answer
    CallbackAttempts INTEGER NOT NULL DEFAULT 0 CHECK (CallbackAttempts >= 0),
    LastError TEXT CHECK (LastError IS NULL OR length(LastError) <= 500),   -- a short reason; never a token
    DuplicateCount INTEGER NOT NULL DEFAULT 0 CHECK (DuplicateCount >= 0),   -- redeliveries answered 200 and dropped
    ReceivedAt TEXT NOT NULL,
    LastCheckedAt TEXT,
    DecidedAt TEXT,
    CallbackAt TEXT,
    Version INTEGER NOT NULL DEFAULT 1,
    TenantId TEXT NOT NULL DEFAULT 'default' REFERENCES Tenants(Id),   -- UPGRADE 034 (REOS-171): the tenant that owns this row
    UNIQUE (AppRowId, DeliveryId),
    CHECK ((State = 'Held') = (DecidedAt IS NULL)),
    CHECK ((State IN ('Approved','Rejected')) = (Comment IS NOT NULL)),
    CHECK ((State IN ('Held','Expired')) = (CallbackStatus = 'None')),
    CHECK ((CallbackStatus = 'Sent') = (CallbackAt IS NOT NULL)),
    CHECK (CallbackStatus <> 'Failed' OR LastError IS NOT NULL),
    CHECK (State NOT IN ('Held','Approved') OR (ReleaseTrainId IS NOT NULL AND GateId IS NOT NULL AND GateName IS NOT NULL)),   -- only a release that was found and a gate that was found can be waited for or approved
    CHECK (State <> 'Held' OR GateStatusSeen IN ('Pending','InProgress')),
    CHECK (State <> 'Approved' OR GateStatusSeen IN ('Certified','Waived'))
);
-- <<< UPGRADE 034 TABLES <<<

-- >>> UPGRADE 034 (REOS-171): GitHub deployment protection rule. TRIGGERS, in file order (SQLite fires same-event triggers newest-first, so the rule written last is the one reported first). >>>
--   1  Nothing moves workspace    2  A rule and a decision belong to their App's workspace, a rule's repository and a decision's release to the same workspace
--   3  The App of a connection never changes and a Revoked App is final    4  A rule needs a live App and an Active repository, its identity is fixed and a Removed rule is final
--   5  A decision is recorded only for an Active App, its identity is fixed, a final decision never changes, an approval needs the gate Certified (or Waived) NOW, and a decision is never deleted    6  Tenant rules last, so they are reported first
CREATE TRIGGER trg_Ws_GitHubProtectionApps_Update BEFORE UPDATE OF WorkspaceId ON GitHubProtectionApps WHEN NEW.WorkspaceId IS NOT OLD.WorkspaceId
BEGIN SELECT RAISE(ABORT, 'A row cannot move to another workspace'); END;
CREATE TRIGGER trg_Ws_GitHubProtectionRules_Insert BEFORE INSERT ON GitHubProtectionRules
BEGIN
    SELECT RAISE(ABORT, 'The protection App belongs to another workspace')
     WHERE EXISTS (SELECT 1 FROM GitHubProtectionApps a WHERE a.Id = NEW.AppRowId AND a.WorkspaceId IS NOT NEW.WorkspaceId);
    SELECT RAISE(ABORT, 'The repository belongs to another workspace')
     WHERE EXISTS (SELECT 1 FROM GitHubRepositories r WHERE r.Id = NEW.RepositoryId AND r.WorkspaceId IS NOT NEW.WorkspaceId);
END;
CREATE TRIGGER trg_Ws_GitHubProtectionRules_Update BEFORE UPDATE OF WorkspaceId, AppRowId, RepositoryId ON GitHubProtectionRules WHEN NEW.WorkspaceId IS NOT OLD.WorkspaceId OR NEW.AppRowId IS NOT OLD.AppRowId OR NEW.RepositoryId IS NOT OLD.RepositoryId
BEGIN SELECT RAISE(ABORT, 'A row cannot move to another workspace'); END;
CREATE TRIGGER trg_Ws_GitHubProtectionDecisions_Insert BEFORE INSERT ON GitHubProtectionDecisions
BEGIN
    SELECT RAISE(ABORT, 'The protection App belongs to another workspace')
     WHERE EXISTS (SELECT 1 FROM GitHubProtectionApps a WHERE a.Id = NEW.AppRowId AND a.WorkspaceId IS NOT NEW.WorkspaceId);
    SELECT RAISE(ABORT, 'The release belongs to another workspace')
     WHERE NEW.ReleaseTrainId IS NOT NULL AND EXISTS (SELECT 1 FROM ReleaseTrains t WHERE t.Id = NEW.ReleaseTrainId AND t.WorkspaceId IS NOT NEW.WorkspaceId);
END;
CREATE TRIGGER trg_Ws_GitHubProtectionDecisions_Update BEFORE UPDATE OF WorkspaceId, AppRowId ON GitHubProtectionDecisions WHEN NEW.WorkspaceId IS NOT OLD.WorkspaceId OR NEW.AppRowId IS NOT OLD.AppRowId
BEGIN SELECT RAISE(ABORT, 'A row cannot move to another workspace'); END;
CREATE TRIGGER trg_GitHubProtection_AppIsFixed BEFORE UPDATE OF AppId ON GitHubProtectionApps WHEN NEW.AppId <> OLD.AppId
BEGIN SELECT RAISE(ABORT, 'A protection App connection keeps its GitHub App: connect the other one as a new connection'); END;
CREATE TRIGGER trg_GitHubProtection_AppRevokedIsFinal BEFORE UPDATE OF Status ON GitHubProtectionApps WHEN OLD.Status = 'Revoked' AND NEW.Status <> 'Revoked'
BEGIN SELECT RAISE(ABORT, 'A revoked protection App is final: connect again as a new connection'); END;
CREATE TRIGGER trg_GitHubProtection_RuleNeedsLiveApp BEFORE INSERT ON GitHubProtectionRules
BEGIN
    SELECT RAISE(ABORT, 'A protection rule needs a protection App that is not revoked')
     WHERE EXISTS (SELECT 1 FROM GitHubProtectionApps a WHERE a.Id = NEW.AppRowId AND a.Status = 'Revoked');
    SELECT RAISE(ABORT, 'A protection rule needs a repository that is linked')
     WHERE EXISTS (SELECT 1 FROM GitHubRepositories r WHERE r.Id = NEW.RepositoryId AND r.Status <> 'Active');
END;
CREATE TRIGGER trg_GitHubProtection_RuleIdentityIsFixed BEFORE UPDATE OF EnvironmentName, CreatedAt ON GitHubProtectionRules
WHEN NEW.EnvironmentName <> OLD.EnvironmentName OR NEW.CreatedAt <> OLD.CreatedAt
BEGIN SELECT RAISE(ABORT, 'A protection rule keeps its environment: remove it and add another'); END;
CREATE TRIGGER trg_GitHubProtection_RuleRemovedIsFinal BEFORE UPDATE OF Status ON GitHubProtectionRules WHEN OLD.Status = 'Removed' AND NEW.Status <> 'Removed'
BEGIN SELECT RAISE(ABORT, 'A removed protection rule is final: add the rule again as a new rule'); END;
CREATE TRIGGER trg_GitHubProtection_DecisionNeedsActiveApp BEFORE INSERT ON GitHubProtectionDecisions
BEGIN
    SELECT RAISE(ABORT, 'A protection App that is not active decides nothing')
     WHERE EXISTS (SELECT 1 FROM GitHubProtectionApps a WHERE a.Id = NEW.AppRowId AND a.Status <> 'Active');
END;
CREATE TRIGGER trg_GitHubProtection_DecisionIdentityIsFixed BEFORE UPDATE OF RuleId, DeliveryId, DeploymentId, RunId, InstallationId, Repository, EnvironmentName, Ref, Sha, ReceivedAt ON GitHubProtectionDecisions
WHEN NEW.RuleId IS NOT OLD.RuleId OR NEW.DeliveryId <> OLD.DeliveryId OR NEW.DeploymentId <> OLD.DeploymentId OR NEW.RunId <> OLD.RunId OR NEW.InstallationId <> OLD.InstallationId OR NEW.Repository <> OLD.Repository
  OR NEW.EnvironmentName <> OLD.EnvironmentName OR NEW.Ref IS NOT OLD.Ref OR NEW.Sha IS NOT OLD.Sha OR NEW.ReceivedAt <> OLD.ReceivedAt
BEGIN SELECT RAISE(ABORT, 'A deployment request never changes what GitHub asked'); END;
CREATE TRIGGER trg_GitHubProtection_DecisionIsFinal BEFORE UPDATE OF State, Reason, Comment, DecidedAt, GateId, GateName, GateStatusSeen, ReleaseTrainId ON GitHubProtectionDecisions
WHEN OLD.State <> 'Held' AND (NEW.State <> OLD.State OR NEW.Reason <> OLD.Reason OR NEW.Comment IS NOT OLD.Comment OR NEW.DecidedAt IS NOT OLD.DecidedAt OR NEW.GateId IS NOT OLD.GateId OR NEW.GateName IS NOT OLD.GateName
  OR NEW.GateStatusSeen IS NOT OLD.GateStatusSeen OR NEW.ReleaseTrainId IS NOT OLD.ReleaseTrainId)
BEGIN SELECT RAISE(ABORT, 'A decision that was made is final: GitHub is asked again by running the deployment again'); END;
CREATE TRIGGER trg_GitHubProtection_ReleaseIsFixedWhileHeld BEFORE UPDATE OF ReleaseTrainId, GateId ON GitHubProtectionDecisions
WHEN OLD.State = 'Held' AND (NEW.ReleaseTrainId IS NOT OLD.ReleaseTrainId OR NEW.GateId IS NOT OLD.GateId)
BEGIN SELECT RAISE(ABORT, 'A held deployment keeps the release and gate it waits for'); END;
CREATE TRIGGER trg_GitHubProtection_ApprovalNeedsCertifiedGateOnInsert BEFORE INSERT ON GitHubProtectionDecisions WHEN NEW.State = 'Approved'
BEGIN
    SELECT RAISE(ABORT, 'A deployment is approved only while its gate is Certified or Waived')
     WHERE NOT EXISTS (SELECT 1 FROM StageGates g WHERE g.Id = NEW.GateId AND g.ReleaseTrainId = NEW.ReleaseTrainId AND g.Status IN ('Certified','Waived'));
END;
CREATE TRIGGER trg_GitHubProtection_ApprovalNeedsCertifiedGate BEFORE UPDATE OF State ON GitHubProtectionDecisions WHEN NEW.State = 'Approved' AND OLD.State <> 'Approved'
BEGIN
    SELECT RAISE(ABORT, 'A deployment is approved only while its gate is Certified or Waived')
     WHERE NOT EXISTS (SELECT 1 FROM StageGates g WHERE g.Id = NEW.GateId AND g.ReleaseTrainId = NEW.ReleaseTrainId AND g.Status IN ('Certified','Waived'));
END;
CREATE TRIGGER trg_GitHubProtection_DecisionIsKept BEFORE DELETE ON GitHubProtectionDecisions
BEGIN SELECT RAISE(ABORT, 'A protection decision is part of the audit trail and is never deleted'); END;
CREATE TRIGGER trg_Tn_GitHubProtectionApps_Insert BEFORE INSERT ON GitHubProtectionApps
WHEN NEW.WorkspaceId IS NOT NULL AND EXISTS (SELECT 1 FROM Workspaces w WHERE w.Id = NEW.WorkspaceId AND w.TenantId IS NOT NEW.TenantId)
BEGIN SELECT RAISE(ABORT, 'A row must belong to the tenant of its workspace'); END;
CREATE TRIGGER trg_Tn_GitHubProtectionApps_Update BEFORE UPDATE OF TenantId ON GitHubProtectionApps WHEN NEW.TenantId IS NOT OLD.TenantId
BEGIN SELECT RAISE(ABORT, 'A row cannot move to another tenant'); END;
CREATE TRIGGER trg_Tn_GitHubProtectionRules_Insert BEFORE INSERT ON GitHubProtectionRules
WHEN NEW.WorkspaceId IS NOT NULL AND EXISTS (SELECT 1 FROM Workspaces w WHERE w.Id = NEW.WorkspaceId AND w.TenantId IS NOT NEW.TenantId)
BEGIN SELECT RAISE(ABORT, 'A row must belong to the tenant of its workspace'); END;
CREATE TRIGGER trg_Tn_GitHubProtectionRules_Update BEFORE UPDATE OF TenantId ON GitHubProtectionRules WHEN NEW.TenantId IS NOT OLD.TenantId
BEGIN SELECT RAISE(ABORT, 'A row cannot move to another tenant'); END;
CREATE TRIGGER trg_Tn_GitHubProtectionDecisions_Insert BEFORE INSERT ON GitHubProtectionDecisions
WHEN NEW.WorkspaceId IS NOT NULL AND EXISTS (SELECT 1 FROM Workspaces w WHERE w.Id = NEW.WorkspaceId AND w.TenantId IS NOT NEW.TenantId)
BEGIN SELECT RAISE(ABORT, 'A row must belong to the tenant of its workspace'); END;
CREATE TRIGGER trg_Tn_GitHubProtectionDecisions_Update BEFORE UPDATE OF TenantId ON GitHubProtectionDecisions WHEN NEW.TenantId IS NOT OLD.TenantId
BEGIN SELECT RAISE(ABORT, 'A row cannot move to another tenant'); END;
-- <<< UPGRADE 034 TRIGGERS <<<

-- >>> UPGRADE 034 (REOS-171): GitHub deployment protection rule. INDEXES. >>>
CREATE UNIQUE INDEX UX_GitHubProtectionApps_Workspace ON GitHubProtectionApps(WorkspaceId) WHERE Status <> 'Revoked';
CREATE UNIQUE INDEX UX_GitHubProtectionRules_Active ON GitHubProtectionRules(RepositoryId, EnvironmentName) WHERE Status = 'Active';
CREATE INDEX IX_GitHubProtectionRules_App ON GitHubProtectionRules(AppRowId, Status);
CREATE INDEX IX_GitHubProtectionDecisions_State ON GitHubProtectionDecisions(AppRowId, State, ReceivedAt);
CREATE INDEX IX_GitHubProtectionDecisions_Deployment ON GitHubProtectionDecisions(AppRowId, DeploymentId);
-- <<< UPGRADE 034 INDEXES <<<

-- The app's startup migration must see the new migrations as applied.
DELETE FROM __EFMigrationsHistory WHERE MigrationId IN ('20261205020342_Schema', '20261205020357_Triggers');   -- CHAIN 2
INSERT INTO __EFMigrationsHistory (MigrationId, ProductVersion) VALUES   -- CHAIN 3
    ('20261205045908_Schema', '10.0.12'),
    ('20261205045918_Triggers', '10.0.12');

COMMIT;
PRAGMA foreign_keys=ON;
PRAGMA foreign_key_check;
PRAGMA integrity_check;
