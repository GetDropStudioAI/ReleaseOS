-- Upgrade 022 (REOS-168; D61): Jira write-back (the opt-in settings, and the queue/idempotency record of what ReleaseOS writes to Jira), and Jira as a source of inbound webhooks.
-- From: migrations 20261129191625_Schema + 20261129191647_Triggers (after 021).
-- To:   migrations 20261202230711_Schema + 20261202230733_Triggers.
-- Run with the app stopped and after a backup (docs/RUNBOOK_OPERATIONS.md section 8):  sqlite3 releaseos.db < db/upgrades/022_jira_writeback.sql
-- One transaction. Text below is verbatim from db/schema.sql (the three blocks delimited ">>> UPGRADE 022", and the one table rebuilt):
--  * New tables: JiraWritebackSettings and JiraWritebacks. They start EMPTY: with no settings row write-back is OFF, so after the upgrade ReleaseOS writes nothing to Jira until a workspace administrator opts in.
--    No credential is stored in them: the Jira OAuth tokens live in a Data Protection file under the credentials directory (CLAUDE.md rule 11).
--  * New triggers: 8 (workspace boundary, a write-back's identity is fixed, approval when required, applied only after approved, nothing applied while write-back is off). New indexes: 2.
--  * InboundWebhookEndpoints is rebuilt (the only way to widen a CHECK in SQLite) so its Source also accepts 'Jira'. Rows are copied as they are, and the table's trigger and index are re-applied (a dropped table takes its triggers with it), and so is the one trigger of InboundWebhookDeliveries that reads it.
--    InboundWebhookDeliveries keeps its foreign key (the rebuilt table takes the old name back while foreign keys are off). Nothing is received, written or scheduled by the script.
--
-- Written against the state after 021. The three places marked CHAIN 1-3 carry the previous pair as the guard and the regenerated pair as the result;
-- the coordinator re-chains this script if another upgrade merges first.

PRAGMA foreign_keys=OFF;
BEGIN IMMEDIATE;

-- Refuses to run twice or against the wrong database: the INSERT fails on the CHECK unless exactly the previous upgrade's migrations are recorded.
CREATE TEMP TABLE _upgrade_guard (ok INTEGER CHECK (ok = 1));
INSERT INTO _upgrade_guard SELECT (SELECT group_concat(MigrationId, ',') FROM (SELECT MigrationId FROM __EFMigrationsHistory ORDER BY MigrationId))
    = '20261129191625_Schema,20261129191647_Triggers';   -- CHAIN 1
DROP TABLE _upgrade_guard;

-- >>> UPGRADE 022 (REOS-168, D61): Jira write-back. TABLES. Delimited so a merge with another session's block is a paste. >>>
-- Also in this upgrade, edited in place and marked "UPGRADE 022": InboundWebhookEndpoints.Source accepts 'Jira' (a rebuild of that one table, with its trigger and index re-applied).
-- ReleaseOS updates Jira only when a workspace's administrator has switched write-back on, and then only what a person approved (unless approval is switched off too). A credential is never here: it lives in Data Protection (CLAUDE.md rule 11).
CREATE TABLE JiraWritebackSettings (                      -- one row per workspace; NO row means write-back is off (the default): the Jira connector is read-only until an administrator opts in
    WorkspaceId TEXT PRIMARY KEY REFERENCES Workspaces(Id),
    WriteEnabled INTEGER NOT NULL DEFAULT 0 CHECK (WriteEnabled IN (0,1)),   -- the opt-in; 0 = nothing is ever written to Jira
    RequireApproval INTEGER NOT NULL DEFAULT 1 CHECK (RequireApproval IN (0,1)),   -- 1 = every write waits for a person's approval (the default); 0 = writes go out as soon as they are queued
    WriteStatus INTEGER NOT NULL DEFAULT 1 CHECK (WriteStatus IN (0,1)),   -- which writes are on once write-back is on: the release status (an issue property), the fix version, the link comment
    WriteFixVersion INTEGER NOT NULL DEFAULT 1 CHECK (WriteFixVersion IN (0,1)),
    WriteComment INTEGER NOT NULL DEFAULT 1 CHECK (WriteComment IN (0,1)),
    EnabledAt TEXT,                                       -- when and by whom write-back was switched on; both NULL while it is off
    EnabledByUserId TEXT REFERENCES Users(Id),
    LastChangedByUserId TEXT REFERENCES Users(Id),
    LastChangedAt TEXT,
    Version INTEGER NOT NULL DEFAULT 1,
    CHECK ((WriteEnabled = 1) = (EnabledAt IS NOT NULL AND EnabledByUserId IS NOT NULL))
);

CREATE TABLE JiraWritebacks (                             -- one row per (release, issue, kind): the DESIRED value for that issue and whether Jira has it yet. It is the idempotency record (a value already applied is never sent again), the approval queue and the retry queue
    Id TEXT PRIMARY KEY,
    WorkspaceId TEXT NOT NULL DEFAULT 'default' REFERENCES Workspaces(Id),
    ReleaseTrainId TEXT NOT NULL REFERENCES ReleaseTrains(Id) ON DELETE CASCADE,
    IssueKey TEXT NOT NULL CHECK (length(IssueKey) BETWEEN 3 AND 30 AND IssueKey GLOB '[A-Z]*-[0-9]*' AND IssueKey NOT GLOB '*[^A-Z0-9_-]*'),   -- a linked Jira issue such as PAY-123
    Kind TEXT NOT NULL CHECK (Kind IN ('Status','FixVersion','Comment')),   -- Status = the release status as an issue property, FixVersion = the release's product version added as a fix version, Comment = one comment with a link back
    DesiredValue TEXT NOT NULL CHECK (length(DesiredValue) BETWEEN 1 AND 2000),   -- the status name, the version name, or the comment text: nothing a customer typed beyond the release's own title
    DesiredHash TEXT NOT NULL CHECK (length(DesiredHash) = 64 AND DesiredHash NOT GLOB '*[^0-9a-f]*'),   -- SHA-256 of Kind and DesiredValue
    AppliedHash TEXT CHECK (AppliedHash IS NULL OR (length(AppliedHash) = 64 AND AppliedHash NOT GLOB '*[^0-9a-f]*')),   -- the DesiredHash Jira was last given; equal to DesiredHash = nothing to do
    RemoteId TEXT CHECK (RemoteId IS NULL OR length(RemoteId) <= 100),   -- the id of the comment Jira created
    Status TEXT NOT NULL CHECK (Status IN ('Pending','Approved','Applied','Failed')),   -- Pending = waits for approval, Approved = to be sent (retried with NextAttemptAt), Applied = Jira has DesiredValue, Failed = refused for good (a bad fix version, a missing issue); a person can retry it
    ApprovedByUserId TEXT REFERENCES Users(Id),           -- NULL on an Approved row only when the workspace does not require approval
    ApprovedAt TEXT,
    AttemptCount INTEGER NOT NULL DEFAULT 0 CHECK (AttemptCount >= 0),
    NextAttemptAt TEXT,                                   -- after a 429 (Retry-After) or a network failure; NULL = due now
    LastError TEXT CHECK (LastError IS NULL OR length(LastError) <= 500),   -- the status class only, never a URL, a header or a response body
    CreatedAt TEXT NOT NULL,
    AppliedAt TEXT,                                       -- when Jira last accepted a value from here; kept as history when a later release status queues a new one
    LastChangedByUserId TEXT REFERENCES Users(Id),
    LastChangedAt TEXT,
    Version INTEGER NOT NULL DEFAULT 1,
    UNIQUE (ReleaseTrainId, IssueKey, Kind),
    CHECK ((Status = 'Pending') = (ApprovedAt IS NULL)),
    CHECK (ApprovedByUserId IS NULL OR ApprovedAt IS NOT NULL),
    CHECK (Status <> 'Applied' OR (AppliedAt IS NOT NULL AND AppliedHash = DesiredHash))
);
-- <<< UPGRADE 022 TABLES <<<

-- InboundWebhookEndpoints: the Source CHECK is widened, so the table is rebuilt. Same columns in the same order; rows are copied as they are.
CREATE TABLE InboundWebhookEndpoints_upgrade (                    -- one receiver address per source and workspace: POST /api/inbound/v1/{Id}. The Id is not a secret; the signing secret is, and it is not here
    Id TEXT PRIMARY KEY,
    WorkspaceId TEXT NOT NULL DEFAULT 'default' REFERENCES Workspaces(Id),
    Name TEXT NOT NULL CHECK (length(trim(Name)) BETWEEN 1 AND 100),
    Source TEXT NOT NULL CHECK (Source IN ('GitHub','Jenkins','ArgoCD','Generic','Jira')),   -- picks the signature scheme and the mapper: GitHub signs X-Hub-Signature-256, Jira signs X-Hub-Signature (UPGRADE 022, REOS-168), the others sign the X-ReleaseOS-* scheme of the outbound webhooks
    Status TEXT NOT NULL DEFAULT 'Active' CHECK (Status IN ('Active','Paused')),   -- Paused answers 423 and records nothing
    SecretVersion INTEGER NOT NULL DEFAULT 1 CHECK (SecretVersion >= 1),
    SecretRotatedAt TEXT,
    LastReceivedAt TEXT,                                  -- set by the receiver (a plain stamp, no Version bump or audit row: it is a heartbeat, not a change)
    CreatedByUserId TEXT NOT NULL REFERENCES Users(Id),
    CreatedAt TEXT NOT NULL,
    LastChangedByUserId TEXT REFERENCES Users(Id),
    LastChangedAt TEXT,
    Version INTEGER NOT NULL DEFAULT 1,
    UNIQUE (WorkspaceId, Name)
);

INSERT INTO InboundWebhookEndpoints_upgrade (Id, WorkspaceId, Name, Source, Status, SecretVersion, SecretRotatedAt, LastReceivedAt, CreatedByUserId, CreatedAt, LastChangedByUserId, LastChangedAt, Version) SELECT Id, WorkspaceId, Name, Source, Status, SecretVersion, SecretRotatedAt, LastReceivedAt, CreatedByUserId, CreatedAt, LastChangedByUserId, LastChangedAt, Version FROM InboundWebhookEndpoints;
-- A trigger on another table that reads the table being dropped must go first and come back after (SQLite checks every trigger when the table is renamed).
DROP TRIGGER trg_Ws_InboundWebhookDeliveries_Insert;
DROP TABLE InboundWebhookEndpoints;
ALTER TABLE InboundWebhookEndpoints_upgrade RENAME TO InboundWebhookEndpoints;
CREATE TRIGGER trg_Ws_InboundWebhookDeliveries_Insert BEFORE INSERT ON InboundWebhookDeliveries
BEGIN
    SELECT RAISE(ABORT, 'The endpoint belongs to another workspace')
     WHERE EXISTS (SELECT 1 FROM InboundWebhookEndpoints x WHERE x.Id = NEW.EndpointId AND x.WorkspaceId IS NOT NEW.WorkspaceId);
END;
CREATE TRIGGER trg_Ws_InboundWebhookEndpoints_Update BEFORE UPDATE OF WorkspaceId ON InboundWebhookEndpoints WHEN NEW.WorkspaceId IS NOT OLD.WorkspaceId
BEGIN SELECT RAISE(ABORT, 'A row cannot move to another workspace'); END;
CREATE INDEX IX_InboundWebhookEndpoints_Workspace ON InboundWebhookEndpoints(WorkspaceId, Status);

-- >>> UPGRADE 022 (REOS-168, D61): Jira write-back. TRIGGERS, in file order (SQLite fires same-event triggers newest-first, so the rule written last is the one reported first). >>>
-- The rules the service checks first and the triggers back up for any other writer (DbRule 422):
--   1  Nothing moves workspace; a write-back belongs to its release's workspace    2  A write-back's release, issue and kind never change
--   3  When approval is required a person approves (and a new write-back starts Pending)    4  A write-back is applied only after it was approved    5  Nothing is applied while write-back is switched off
CREATE TRIGGER trg_Ws_JiraWritebackSettings_Update BEFORE UPDATE OF WorkspaceId ON JiraWritebackSettings WHEN NEW.WorkspaceId IS NOT OLD.WorkspaceId
BEGIN SELECT RAISE(ABORT, 'A row cannot move to another workspace'); END;
CREATE TRIGGER trg_Ws_JiraWritebacks_Insert BEFORE INSERT ON JiraWritebacks
BEGIN
    SELECT RAISE(ABORT, 'The release belongs to another workspace')
     WHERE EXISTS (SELECT 1 FROM ReleaseTrains t WHERE t.Id = NEW.ReleaseTrainId AND t.WorkspaceId IS NOT NEW.WorkspaceId);
END;
CREATE TRIGGER trg_Ws_JiraWritebacks_Update BEFORE UPDATE OF WorkspaceId ON JiraWritebacks WHEN NEW.WorkspaceId IS NOT OLD.WorkspaceId
BEGIN SELECT RAISE(ABORT, 'A row cannot move to another workspace'); END;
CREATE TRIGGER trg_Jira_WritebackIdentityIsFixed BEFORE UPDATE OF ReleaseTrainId, IssueKey, Kind ON JiraWritebacks
WHEN NEW.ReleaseTrainId IS NOT OLD.ReleaseTrainId OR NEW.IssueKey IS NOT OLD.IssueKey OR NEW.Kind IS NOT OLD.Kind
BEGIN SELECT RAISE(ABORT, 'A write-back keeps its release, its issue and its kind'); END;
CREATE TRIGGER trg_Jira_WritebackStartsPending BEFORE INSERT ON JiraWritebacks WHEN NEW.ApprovedByUserId IS NULL AND NEW.Status <> 'Pending'
BEGIN
    SELECT RAISE(ABORT, 'This workspace requires a person to approve each Jira write-back')
     WHERE EXISTS (SELECT 1 FROM JiraWritebackSettings s WHERE s.WorkspaceId = NEW.WorkspaceId AND s.RequireApproval = 1);
END;
CREATE TRIGGER trg_Jira_WritebackNeedsApprover BEFORE UPDATE OF Status ON JiraWritebacks WHEN NEW.Status IN ('Approved','Applied') AND NEW.ApprovedByUserId IS NULL
BEGIN
    SELECT RAISE(ABORT, 'This workspace requires a person to approve each Jira write-back')
     WHERE EXISTS (SELECT 1 FROM JiraWritebackSettings s WHERE s.WorkspaceId = NEW.WorkspaceId AND s.RequireApproval = 1);
END;
CREATE TRIGGER trg_Jira_WritebackAppliedNeedsApproved BEFORE UPDATE OF Status ON JiraWritebacks WHEN NEW.Status = 'Applied' AND OLD.Status <> 'Approved'
BEGIN SELECT RAISE(ABORT, 'A Jira write-back is applied only after it was approved'); END;
-- Written last, so it is the one reported when write-back is off whatever else is wrong
CREATE TRIGGER trg_Jira_WritebackSwitchedOn BEFORE UPDATE OF Status ON JiraWritebacks WHEN NEW.Status = 'Applied'
BEGIN
    SELECT RAISE(ABORT, 'Jira write-back is switched off for this workspace, so nothing is written')
     WHERE NOT EXISTS (SELECT 1 FROM JiraWritebackSettings s WHERE s.WorkspaceId = NEW.WorkspaceId AND s.WriteEnabled = 1);
END;
-- <<< UPGRADE 022 TRIGGERS <<<

-- >>> UPGRADE 022 (REOS-168, D61): Jira write-back. INDEXES. >>>
CREATE INDEX IX_JiraWritebacks_Due ON JiraWritebacks(WorkspaceId, Status, NextAttemptAt);
CREATE INDEX IX_JiraWritebacks_Train ON JiraWritebacks(ReleaseTrainId);
-- <<< UPGRADE 022 INDEXES <<<

-- The app's startup migration must see the new migrations as applied.
DELETE FROM __EFMigrationsHistory WHERE MigrationId IN ('20261129191625_Schema', '20261129191647_Triggers');   -- CHAIN 2
INSERT INTO __EFMigrationsHistory (MigrationId, ProductVersion) VALUES   -- CHAIN 3
    ('20261202230711_Schema', '10.0.12'),
    ('20261202230733_Triggers', '10.0.12');

COMMIT;
PRAGMA foreign_keys=ON;
PRAGMA foreign_key_check;
PRAGMA integrity_check;
