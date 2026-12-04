-- Upgrade 026 (REOS-169; D61, D64): ServiceNow write-back (the opt-in settings, the change-request ledger that is also the approval and retry queue, and CAB approval read back as append-only evidence for a gate).
-- From: migrations 20261203021339_Schema + 20261203021350_Triggers (after 023).
-- To:   migrations 20261203232749_Schema + 20261203232813_Triggers.
-- Run with the app stopped and after a backup (docs/RUNBOOK_OPERATIONS.md section 8):  sqlite3 releaseos.db < db/upgrades/026_servicenow_writeback.sql
-- One transaction. Text below is verbatim from db/schema.sql (the three blocks delimited ">>> UPGRADE 026"). No existing table is rebuilt or changed:
--  * New tables: ServiceNowWritebackSettings, ServiceNowChanges and ServiceNowCabObservations. They start EMPTY: with no settings row write-back is OFF, so after the upgrade ReleaseOS writes nothing to ServiceNow
--    (and calls nothing there) until a workspace administrator opts in and names the change model and type. No credential is stored in them: the OAuth client id and secret live in a Data Protection file under the credentials directory (CLAUDE.md rule 11).
--  * New triggers: 13 (workspace boundary, a change request's identity is fixed, a closed one is final, approval when required, applied only after approved, an observation names a gate of its own release and is never changed, nothing applied while write-back is off). New indexes: 2.
--    Nothing is created, sent or scheduled by the script.
--
-- Written against the state after 023 (024 and 025 are not on main yet). The three places marked CHAIN 1-3 carry the previous pair as the guard and the regenerated pair as the result;
-- the coordinator re-chains this script when 024 and 025 merge first.

PRAGMA foreign_keys=OFF;
BEGIN IMMEDIATE;

-- Refuses to run twice or against the wrong database: the INSERT fails on the CHECK unless exactly the previous upgrade's migrations are recorded.
CREATE TEMP TABLE _upgrade_guard (ok INTEGER CHECK (ok = 1));
INSERT INTO _upgrade_guard SELECT (SELECT group_concat(MigrationId, ',') FROM (SELECT MigrationId FROM __EFMigrationsHistory ORDER BY MigrationId))
    = '20261203021339_Schema,20261203021350_Triggers';   -- CHAIN 1
DROP TABLE _upgrade_guard;
-- >>> UPGRADE 026 (REOS-169, D61, D64): ServiceNow write-back. TABLES. Delimited so a merge with another session's block is a paste. >>>
-- ReleaseOS creates, updates and closes a ServiceNow change request for a release only when a workspace's administrator has switched write-back on AND named the change model and type (there is no default model),
-- and then only what a person approved (unless approval is switched off too). A ServiceNow credential is never here: the OAuth client id and secret live in Data Protection (CLAUDE.md rule 11).
-- A CAB approval read back from ServiceNow is an INPUT to a gate: ServiceNowCabObservations is evidence, and nothing here changes a gate's status (only a person certifies a gate, D9).
CREATE TABLE ServiceNowWritebackSettings (                -- one row per workspace; NO row means write-back is off (the default): the ServiceNow connector is read-only until an administrator opts in
    WorkspaceId TEXT PRIMARY KEY REFERENCES Workspaces(Id),
    WriteEnabled INTEGER NOT NULL DEFAULT 0 CHECK (WriteEnabled IN (0,1)),   -- the opt-in; 0 = nothing is ever written to (or read from, for CAB approval) ServiceNow's change API
    RequireApproval INTEGER NOT NULL DEFAULT 1 CHECK (RequireApproval IN (0,1)),   -- 1 = every create, update and close waits for a person's approval (the default); 0 = they go out as soon as they are queued
    ChangeType TEXT CHECK (ChangeType IS NULL OR ChangeType IN ('normal','standard','emergency')),   -- the sn_chg_rest endpoint a change request is created on; explicit, never defaulted
    ChangeModel TEXT CHECK (ChangeModel IS NULL OR (length(ChangeModel) = 32 AND ChangeModel NOT GLOB '*[^0-9a-f]*')),   -- the sys_id of the change model (chg_model) every change request is created with; explicit, never defaulted
    StandardTemplateId TEXT CHECK (StandardTemplateId IS NULL OR (length(StandardTemplateId) = 32 AND StandardTemplateId NOT GLOB '*[^0-9a-f]*')),   -- the sys_id of the standard change template; required for ChangeType 'standard'
    CabGateName TEXT CHECK (CabGateName IS NULL OR length(trim(CabGateName)) BETWEEN 1 AND 100),   -- the gate of a release (by name) that a CAB approval is shown against as an input; NULL = shown against the release only
    EnabledAt TEXT,                                       -- when and by whom write-back was switched on; both NULL while it is off
    EnabledByUserId TEXT REFERENCES Users(Id),
    LastChangedByUserId TEXT REFERENCES Users(Id),
    LastChangedAt TEXT,
    Version INTEGER NOT NULL DEFAULT 1,
    CHECK ((WriteEnabled = 1) = (EnabledAt IS NOT NULL AND EnabledByUserId IS NOT NULL)),
    CHECK (WriteEnabled = 0 OR (ChangeType IS NOT NULL AND ChangeModel IS NOT NULL)),   -- on only with an explicit change type and model
    CHECK (WriteEnabled = 0 OR ChangeType IS NOT 'standard' OR StandardTemplateId IS NOT NULL)
);

CREATE TABLE ServiceNowChanges (                          -- one row per release: the change request ReleaseOS made for it, and the NEXT write it owes ServiceNow. It is the idempotency record (a value already applied is never sent again), the approval queue and the retry queue
    Id TEXT PRIMARY KEY,
    WorkspaceId TEXT NOT NULL DEFAULT 'default' REFERENCES Workspaces(Id),
    ReleaseTrainId TEXT NOT NULL UNIQUE REFERENCES ReleaseTrains(Id) ON DELETE CASCADE,
    RequestedByUserId TEXT REFERENCES Users(Id),          -- the person who asked for a change request for this release (creating one is a person's decision)
    ChangeType TEXT NOT NULL CHECK (ChangeType IN ('normal','standard','emergency')),   -- what the change request was created with (a copy of the setting at that time: a later setting never rewrites history)
    ChangeModel TEXT NOT NULL CHECK (length(ChangeModel) = 32 AND ChangeModel NOT GLOB '*[^0-9a-f]*'),
    StandardTemplateId TEXT CHECK (StandardTemplateId IS NULL OR (length(StandardTemplateId) = 32 AND StandardTemplateId NOT GLOB '*[^0-9a-f]*')),
    Operation TEXT NOT NULL CHECK (Operation IN ('Create','Update','Close')),   -- the write that is queued, or was last applied: Create makes the change request, Update refreshes its text and planned dates, Close ends it
    ChangeNumber TEXT CHECK (ChangeNumber IS NULL OR (length(ChangeNumber) BETWEEN 7 AND 15 AND ChangeNumber GLOB 'CHG[0-9]*' AND ChangeNumber NOT GLOB '*[^A-Z0-9]*')),   -- CHG0030001, NULL until ServiceNow made it
    SysId TEXT CHECK (SysId IS NULL OR (length(SysId) = 32 AND SysId NOT GLOB '*[^0-9a-f]*')),
    CorrelationId TEXT NOT NULL CHECK (length(CorrelationId) BETWEEN 10 AND 60),   -- written to the change request's correlation_id, so a Create whose answer was lost finds the change request instead of making a second one
    DesiredValue TEXT NOT NULL CHECK (json_valid(DesiredValue) AND length(DesiredValue) <= 4000),   -- the fields to send: short description, description with a link back, planned dates (close code and notes for Close): nothing a customer typed beyond the release's own title
    DesiredHash TEXT NOT NULL CHECK (length(DesiredHash) = 64 AND DesiredHash NOT GLOB '*[^0-9a-f]*'),   -- SHA-256 of the kind of write (Close, or Fields for a Create and an Update, which send the same fields) and DesiredValue
    AppliedHash TEXT CHECK (AppliedHash IS NULL OR (length(AppliedHash) = 64 AND AppliedHash NOT GLOB '*[^0-9a-f]*')),   -- the DesiredHash ServiceNow was last given; equal to DesiredHash = nothing to do
    Status TEXT NOT NULL CHECK (Status IN ('Pending','Approved','Applied','Failed')),   -- Pending = waits for approval, Approved = to be sent (retried with NextAttemptAt), Applied = ServiceNow has DesiredValue, Failed = refused for good; a person can retry it
    ApprovedByUserId TEXT REFERENCES Users(Id),           -- NULL on an Approved row only when the workspace does not require approval
    ApprovedAt TEXT,
    AttemptCount INTEGER NOT NULL DEFAULT 0 CHECK (AttemptCount >= 0),
    NextAttemptAt TEXT,                                   -- after a 429 (Retry-After) or a network failure; NULL = due now
    LastError TEXT CHECK (LastError IS NULL OR length(LastError) <= 500),   -- the status class only, never a URL, a header or a response body
    CreatedAt TEXT NOT NULL,
    AppliedAt TEXT,                                       -- when ServiceNow last accepted a value from here
    ClosedAt TEXT,                                        -- when the Close was applied; a closed change request is never written again
    LastChangedByUserId TEXT REFERENCES Users(Id),
    LastChangedAt TEXT,
    Version INTEGER NOT NULL DEFAULT 1,
    CHECK ((Status = 'Pending') = (ApprovedAt IS NULL)),
    CHECK (ApprovedByUserId IS NULL OR ApprovedAt IS NOT NULL),
    CHECK (Status <> 'Applied' OR (AppliedAt IS NOT NULL AND AppliedHash = DesiredHash AND ChangeNumber IS NOT NULL)),
    CHECK ((ChangeNumber IS NULL) = (SysId IS NULL)),
    CHECK (Operation = 'Create' OR ChangeNumber IS NOT NULL),   -- only a change request that exists can be updated or closed
    CHECK (ClosedAt IS NULL OR (Operation = 'Close' AND Status = 'Applied')),
    CHECK (ChangeType <> 'standard' OR StandardTemplateId IS NOT NULL)
);

CREATE TABLE ServiceNowCabObservations (                  -- append-only evidence: what ServiceNow said about a change request's CAB approval, and when. An INPUT to the gate named in the settings; it never certifies, waives or fails a gate (only a person does)
    Id TEXT PRIMARY KEY,
    WorkspaceId TEXT NOT NULL DEFAULT 'default' REFERENCES Workspaces(Id),
    ReleaseTrainId TEXT NOT NULL REFERENCES ReleaseTrains(Id) ON DELETE CASCADE,
    StageGateId TEXT REFERENCES StageGates(Id) ON DELETE CASCADE,   -- the release's gate named by CabGateName when the observation was made; NULL = shown against the release only
    ChangeNumber TEXT NOT NULL CHECK (length(ChangeNumber) BETWEEN 7 AND 15 AND ChangeNumber GLOB 'CHG[0-9]*' AND ChangeNumber NOT GLOB '*[^A-Z0-9]*'),
    Approval TEXT NOT NULL CHECK (Approval IN ('NotRequested','Requested','Approved','Rejected')),   -- ServiceNow's approval field, normalised
    RawApproval TEXT NOT NULL CHECK (length(RawApproval) BETWEEN 1 AND 40),   -- the value as ServiceNow sent it (kept so a value outside the four is visible, not lost)
    ChangeState TEXT CHECK (ChangeState IS NULL OR length(ChangeState) <= 100),   -- the change request's state name at that moment
    EvidenceHash TEXT NOT NULL CHECK (length(EvidenceHash) = 64 AND EvidenceHash NOT GLOB '*[^0-9a-f]*'),   -- SHA-256 of the number, sys_id, approval and state ServiceNow answered: it ties this row to that answer
    ObservedAt TEXT NOT NULL
);
-- <<< UPGRADE 026 TABLES <<<

-- >>> UPGRADE 026 (REOS-169, D61, D64): ServiceNow write-back. TRIGGERS, in file order (SQLite fires same-event triggers newest-first, so the rule written last is the one reported first). >>>
-- The rules the service checks first and the triggers back up for any other writer (DbRule 422):
--   1  Nothing moves workspace; a change request and an observation belong to their release's workspace    2  A change request keeps its release, its number and its sys_id    3  A closed change request is never written again
--   4  When approval is required a person approves (and a new write starts Pending)    5  A write is applied only after it was approved    6  An observation names a gate of its own release, and is evidence (never changed)    7  Nothing is applied while write-back is switched off
CREATE TRIGGER trg_Ws_ServiceNowWritebackSettings_Update BEFORE UPDATE OF WorkspaceId ON ServiceNowWritebackSettings WHEN NEW.WorkspaceId IS NOT OLD.WorkspaceId
BEGIN SELECT RAISE(ABORT, 'A row cannot move to another workspace'); END;
CREATE TRIGGER trg_Ws_ServiceNowChanges_Insert BEFORE INSERT ON ServiceNowChanges
BEGIN
    SELECT RAISE(ABORT, 'The release belongs to another workspace')
     WHERE EXISTS (SELECT 1 FROM ReleaseTrains t WHERE t.Id = NEW.ReleaseTrainId AND t.WorkspaceId IS NOT NEW.WorkspaceId);
END;
CREATE TRIGGER trg_Ws_ServiceNowChanges_Update BEFORE UPDATE OF WorkspaceId ON ServiceNowChanges WHEN NEW.WorkspaceId IS NOT OLD.WorkspaceId
BEGIN SELECT RAISE(ABORT, 'A row cannot move to another workspace'); END;
CREATE TRIGGER trg_Ws_ServiceNowCabObservations_Insert BEFORE INSERT ON ServiceNowCabObservations
BEGIN
    SELECT RAISE(ABORT, 'The release belongs to another workspace')
     WHERE EXISTS (SELECT 1 FROM ReleaseTrains t WHERE t.Id = NEW.ReleaseTrainId AND t.WorkspaceId IS NOT NEW.WorkspaceId);
END;
CREATE TRIGGER trg_Ws_ServiceNowCabObservations_Update BEFORE UPDATE OF WorkspaceId ON ServiceNowCabObservations WHEN NEW.WorkspaceId IS NOT OLD.WorkspaceId
BEGIN SELECT RAISE(ABORT, 'A row cannot move to another workspace'); END;
CREATE TRIGGER trg_SN_ChangeIdentityIsFixed BEFORE UPDATE OF ReleaseTrainId, ChangeNumber, SysId, CorrelationId ON ServiceNowChanges
WHEN NEW.ReleaseTrainId IS NOT OLD.ReleaseTrainId OR NEW.CorrelationId IS NOT OLD.CorrelationId OR (OLD.ChangeNumber IS NOT NULL AND NEW.ChangeNumber IS NOT OLD.ChangeNumber) OR (OLD.SysId IS NOT NULL AND NEW.SysId IS NOT OLD.SysId)
BEGIN SELECT RAISE(ABORT, 'A ServiceNow change request keeps its release, its number and its sys_id'); END;
CREATE TRIGGER trg_SN_ChangeClosedIsFinal BEFORE UPDATE ON ServiceNowChanges WHEN OLD.ClosedAt IS NOT NULL
BEGIN SELECT RAISE(ABORT, 'A closed ServiceNow change request is not written again'); END;
CREATE TRIGGER trg_SN_ChangeStartsPending BEFORE INSERT ON ServiceNowChanges WHEN NEW.ApprovedByUserId IS NULL AND NEW.Status <> 'Pending'
BEGIN
    SELECT RAISE(ABORT, 'This workspace requires a person to approve each ServiceNow write')
     WHERE EXISTS (SELECT 1 FROM ServiceNowWritebackSettings s WHERE s.WorkspaceId = NEW.WorkspaceId AND s.RequireApproval = 1);
END;
CREATE TRIGGER trg_SN_ChangeNeedsApprover BEFORE UPDATE OF Status ON ServiceNowChanges WHEN NEW.Status IN ('Approved','Applied') AND NEW.ApprovedByUserId IS NULL
BEGIN
    SELECT RAISE(ABORT, 'This workspace requires a person to approve each ServiceNow write')
     WHERE EXISTS (SELECT 1 FROM ServiceNowWritebackSettings s WHERE s.WorkspaceId = NEW.WorkspaceId AND s.RequireApproval = 1);
END;
CREATE TRIGGER trg_SN_ChangeAppliedNeedsApproved BEFORE UPDATE OF Status ON ServiceNowChanges WHEN NEW.Status = 'Applied' AND OLD.Status <> 'Approved'
BEGIN SELECT RAISE(ABORT, 'A ServiceNow write is applied only after it was approved'); END;
CREATE TRIGGER trg_SN_CabObservationGateIsOfTrain BEFORE INSERT ON ServiceNowCabObservations WHEN NEW.StageGateId IS NOT NULL
BEGIN
    SELECT RAISE(ABORT, 'The gate belongs to another release')
     WHERE NOT EXISTS (SELECT 1 FROM StageGates g WHERE g.Id = NEW.StageGateId AND g.ReleaseTrainId = NEW.ReleaseTrainId);
END;
CREATE TRIGGER trg_SN_CabObservationIsEvidence BEFORE UPDATE ON ServiceNowCabObservations
BEGIN SELECT RAISE(ABORT, 'A CAB observation is evidence and is never changed'); END;
-- Written last, so it is the one reported when write-back is off whatever else is wrong
CREATE TRIGGER trg_SN_ChangeSwitchedOn BEFORE UPDATE OF Status ON ServiceNowChanges WHEN NEW.Status = 'Applied'
BEGIN
    SELECT RAISE(ABORT, 'ServiceNow write-back is switched off for this workspace, so nothing is written')
     WHERE NOT EXISTS (SELECT 1 FROM ServiceNowWritebackSettings s WHERE s.WorkspaceId = NEW.WorkspaceId AND s.WriteEnabled = 1);
END;
-- <<< UPGRADE 026 TRIGGERS <<<

-- >>> UPGRADE 026 (REOS-169, D61, D64): ServiceNow write-back. INDEXES. >>>
CREATE INDEX IX_ServiceNowChanges_Due ON ServiceNowChanges(WorkspaceId, Status, NextAttemptAt);
CREATE INDEX IX_ServiceNowCabObservations_Train ON ServiceNowCabObservations(ReleaseTrainId, ObservedAt);
-- <<< UPGRADE 026 INDEXES <<<

-- The app's startup migration must see the new migrations as applied.
DELETE FROM __EFMigrationsHistory WHERE MigrationId IN ('20261203021339_Schema', '20261203021350_Triggers');   -- CHAIN 2
INSERT INTO __EFMigrationsHistory (MigrationId, ProductVersion) VALUES   -- CHAIN 3
    ('20261203232749_Schema', '10.0.12'),
    ('20261203232813_Triggers', '10.0.12');

COMMIT;
PRAGMA foreign_keys=ON;
PRAGMA foreign_key_check;
PRAGMA integrity_check;
