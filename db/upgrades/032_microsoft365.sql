-- Upgrade 032 (REOS-172; D61): Microsoft 365: the Entra app's settings, and the ledger of Outlook calendar events and Teams posts (opt-in, approval by default).
-- From: migrations 20261204144818_Schema + 20261204144845_Triggers (after 031).
-- To:   migrations 20261204232834_Schema + 20261204232845_Triggers.
-- Run with the app stopped and after a backup (docs/RUNBOOK_OPERATIONS.md section 8):  sqlite3 releaseos.db < db/upgrades/032_microsoft365.sql
-- One transaction. Text below is verbatim from db/schema.sql (the three blocks delimited ">>> UPGRADE 032"). No existing table is rebuilt or changed:
--  * New tables: Microsoft365Settings and Microsoft365Items. They start EMPTY: with no settings row write-back is OFF, so after the upgrade ReleaseOS writes nothing to Microsoft 365
--    (and calls nothing there) until a workspace administrator connects the Entra app, names the calendar and channel and switches write-back on.
--    No credential is stored in them: the Entra client secret and the refresh token live in the per-tenant secrets store (CLAUDE.md rule 11, REOS-202).
--  * Both tables are roots (WorkspaceId) and carry TenantId as their last column, as upgrade 028 gives every root table; their tenant rules are the 028 pattern.
--  * New triggers: 15 (workspace and tenant boundary, an item's identity is fixed, a closed one is final, approval when required, sent only after approved, nothing sent without consent, to a target that is off, or while write-back is off). New indexes: 2.
--    SyncAlerts is NOT rebuilt: Microsoft 365 failures are raised under the existing SyncEngine source (Q-172b), so no CHECK is widened and no existing trigger is dropped.
--    Nothing is created, sent or scheduled by the script.
--
-- Written against the state after 031. Upgrade 033 (REOS-173) is built in parallel and chains after 032 or before it: the coordinator re-chains this script after whichever merges first.
-- The three places marked CHAIN 1-3 carry the previous pair as the guard and the regenerated pair as the result.

PRAGMA foreign_keys=OFF;
BEGIN IMMEDIATE;

-- Refuses to run twice or against the wrong database: the INSERT fails on the CHECK unless exactly the previous upgrade's migrations are recorded.
CREATE TEMP TABLE _upgrade_guard (ok INTEGER CHECK (ok = 1));
INSERT INTO _upgrade_guard SELECT (SELECT group_concat(MigrationId, ',') FROM (SELECT MigrationId FROM __EFMigrationsHistory ORDER BY MigrationId))
    = '20261204144818_Schema,20261204144845_Triggers';   -- CHAIN 1
DROP TABLE _upgrade_guard;

-- >>> UPGRADE 032 (REOS-172, D61): Microsoft 365 (Entra app, Outlook calendar writes, Teams posts). TABLES. Delimited so a merge with another session's block is a paste. >>>
-- ReleaseOS writes release target dates, deployment windows, freezes and CAB meetings to ONE shared Outlook calendar, and posts announcements and approval requests to ONE Teams channel, only when a workspace's administrator has connected the Entra app
-- (consent), named the targets and switched write-back on, and then only what a person approved (unless approval is switched off too). Nothing is written to Microsoft 365 by default: with no settings row write-back is OFF.
-- NO CREDENTIAL IS STORED HERE (CLAUDE.md rule 11): the Entra app's client secret and the refresh token live in the per-tenant secrets store (REOS-202, envelope encryption). Only non-secret ids are here (the directory id, the client id, the team and channel ids).
-- The permissions are DELEGATED and minimal (offline_access, Calendars.ReadWrite, ChannelMessage.Send); no mail permission is ever requested. Microsoft 365 is a destination, never an input: a mismatch never blocks anything (D9).
CREATE TABLE Microsoft365Settings (                       -- one row per workspace; NO row means Microsoft 365 write-back is off (the default)
    WorkspaceId TEXT PRIMARY KEY REFERENCES Workspaces(Id),
    WriteEnabled INTEGER NOT NULL DEFAULT 0 CHECK (WriteEnabled IN (0,1)),   -- the opt-in; 0 = nothing is ever written to Microsoft Graph
    RequireApproval INTEGER NOT NULL DEFAULT 1 CHECK (RequireApproval IN (0,1)),   -- 1 = every calendar write and every post waits for a person's approval (the default); 0 = they go out as soon as they are queued
    OutlookEnabled INTEGER NOT NULL DEFAULT 0 CHECK (OutlookEnabled IN (0,1)),   -- write release windows, freezes and CAB meetings to the calendar
    TeamsEnabled INTEGER NOT NULL DEFAULT 0 CHECK (TeamsEnabled IN (0,1)),   -- post announcements and approval requests to the channel
    EntraTenantId TEXT CHECK (EntraTenantId IS NULL OR (length(EntraTenantId) = 36 AND EntraTenantId NOT GLOB '*[^0-9a-f-]*')),   -- the customer's Entra directory (a GUID): where consent is given and tokens are asked for
    ClientId TEXT CHECK (ClientId IS NULL OR (length(ClientId) = 36 AND ClientId NOT GLOB '*[^0-9a-f-]*')),   -- the Entra app registration's application (client) id: not a secret
    CalendarId TEXT CHECK (CalendarId IS NULL OR length(CalendarId) BETWEEN 1 AND 400),   -- the Graph id of the shared calendar; NULL = the connected account's own default calendar
    CalendarLabel TEXT CHECK (CalendarLabel IS NULL OR length(trim(CalendarLabel)) BETWEEN 1 AND 200),   -- how people know that calendar: shown in every confirmation that says who sees an event
    TeamId TEXT CHECK (TeamId IS NULL OR (length(TeamId) = 36 AND TeamId NOT GLOB '*[^0-9a-f-]*')),
    ChannelId TEXT CHECK (ChannelId IS NULL OR (length(ChannelId) BETWEEN 5 AND 200 AND ChannelId GLOB '19:*' AND ChannelId NOT GLOB '*[^A-Za-z0-9:@._-]*')),   -- 19:...@thread.tacv2
    ChannelLabel TEXT CHECK (ChannelLabel IS NULL OR length(trim(ChannelLabel)) BETWEEN 1 AND 200),   -- "Release management / General": shown in every confirmation that says who gets a post
    ConsentStatus TEXT NOT NULL DEFAULT 'NotConnected' CHECK (ConsentStatus IN ('NotConnected','Granted','Revoked')),   -- Revoked = Microsoft refused the refresh token (consent withdrawn, account disabled, password reset): nothing is written until an administrator connects again
    ConsentedAt TEXT,
    ConsentedByUserId TEXT REFERENCES Users(Id),
    EnabledAt TEXT,                                       -- when and by whom write-back was switched on; both NULL while it is off
    EnabledByUserId TEXT REFERENCES Users(Id),
    LastChangedByUserId TEXT REFERENCES Users(Id),
    LastChangedAt TEXT,
    Version INTEGER NOT NULL DEFAULT 1,
    TenantId TEXT NOT NULL DEFAULT 'default' REFERENCES Tenants(Id),   -- UPGRADE 032 (REOS-172): the tenant that owns this row
    CHECK ((WriteEnabled = 1) = (EnabledAt IS NOT NULL AND EnabledByUserId IS NOT NULL)),
    CHECK ((ConsentStatus = 'NotConnected') = (ConsentedAt IS NULL)),
    CHECK (WriteEnabled = 0 OR (EntraTenantId IS NOT NULL AND ClientId IS NOT NULL)),   -- on only with a directory and an app
    CHECK (WriteEnabled = 0 OR OutlookEnabled = 1 OR TeamsEnabled = 1),   -- on only with something to write
    CHECK (WriteEnabled = 0 OR TeamsEnabled = 0 OR (TeamId IS NOT NULL AND ChannelId IS NOT NULL AND ChannelLabel IS NOT NULL)),   -- posts go to a named channel, never a default
    CHECK (WriteEnabled = 0 OR OutlookEnabled = 0 OR CalendarLabel IS NOT NULL)
);

CREATE TABLE Microsoft365Items (                          -- one row per calendar event or Teams post ReleaseOS owes Microsoft 365. It is the idempotency record (a value already applied is never sent again, an event is UPDATED, never duplicated), the approval queue and the retry queue
    Id TEXT PRIMARY KEY,
    WorkspaceId TEXT NOT NULL DEFAULT 'default' REFERENCES Workspaces(Id),
    Target TEXT NOT NULL CHECK (Target IN ('OutlookEvent','TeamsPost')),
    SubjectType TEXT NOT NULL CHECK (SubjectType IN ('DeploymentWindow','FreezeWindow','CabMeeting','ReleaseTargetDate','ReleaseAnnouncement','ApprovalRequest')),   -- what it is about; the first four are calendar events (the ICS feed's own events), the last two are posts
    SubjectId TEXT NOT NULL CHECK (length(SubjectId) BETWEEN 1 AND 100),   -- the window, freeze, meeting, approval or announcement (no foreign key: the row outlives a deleted freeze, to remove its event)
    ReleaseTrainId TEXT REFERENCES ReleaseTrains(Id) ON DELETE CASCADE,   -- the release it concerns; NULL for a freeze or a CAB meeting
    RequestedByUserId TEXT REFERENCES Users(Id),          -- the person who wrote an announcement; NULL for what the system derived
    Operation TEXT NOT NULL CHECK (Operation IN ('Create','Update','Delete')),   -- the write that is queued, or was last applied. A post is only ever Created
    ExternalId TEXT CHECK (ExternalId IS NULL OR length(ExternalId) BETWEEN 1 AND 400),   -- Graph's id of the event or the message, NULL until Microsoft made it
    CorrelationKey TEXT NOT NULL CHECK (length(CorrelationKey) BETWEEN 10 AND 200),   -- an event's ICS UID (written to the event as an extended property, so a Create whose answer was lost finds the event instead of making a second); a post's own key
    DesiredValue TEXT NOT NULL CHECK (json_valid(DesiredValue) AND length(DesiredValue) <= 8000),   -- what to send: the event's subject, times, location and notes (the same as its ICS event), or the post's title, text and deep link. Titles and times only: no agenda, minutes or customer text
    DesiredHash TEXT NOT NULL CHECK (length(DesiredHash) = 64 AND DesiredHash NOT GLOB '*[^0-9a-f]*'),   -- SHA-256 of the kind of write (Delete, or Fields) and DesiredValue
    AppliedHash TEXT CHECK (AppliedHash IS NULL OR (length(AppliedHash) = 64 AND AppliedHash NOT GLOB '*[^0-9a-f]*')),   -- the DesiredHash Microsoft was last given; equal to DesiredHash = nothing to do
    Status TEXT NOT NULL CHECK (Status IN ('Pending','Approved','Sending','Applied','Failed')),   -- Pending = waits for approval, Approved = to be sent (retried with NextAttemptAt), Sending = a post is in flight (a crash leaves it here; a person decides), Applied = Microsoft has it, Failed = refused for good; a person can retry it
    ApprovedByUserId TEXT REFERENCES Users(Id),           -- NULL on an Approved row only when the workspace does not require approval
    ApprovedAt TEXT,
    AttemptCount INTEGER NOT NULL DEFAULT 0 CHECK (AttemptCount >= 0),
    NextAttemptAt TEXT,                                   -- after a 429 (Retry-After) or a network failure; NULL = due now
    LastError TEXT CHECK (LastError IS NULL OR length(LastError) <= 500),   -- the status class only, never a URL, a token or a response body
    CreatedAt TEXT NOT NULL,
    AppliedAt TEXT,                                       -- when Microsoft last accepted a value from here
    ClosedAt TEXT,                                        -- when a Delete was applied, or a post was made; a closed item is never written again
    LastChangedByUserId TEXT REFERENCES Users(Id),
    LastChangedAt TEXT,
    Version INTEGER NOT NULL DEFAULT 1,
    TenantId TEXT NOT NULL DEFAULT 'default' REFERENCES Tenants(Id),   -- UPGRADE 032 (REOS-172): the tenant that owns this row
    UNIQUE (WorkspaceId, SubjectType, SubjectId),
    CHECK ((Target = 'OutlookEvent') = (SubjectType IN ('DeploymentWindow','FreezeWindow','CabMeeting','ReleaseTargetDate'))),
    CHECK (Target = 'OutlookEvent' OR Operation = 'Create'),   -- a Teams post is made once and never edited or deleted from here
    CHECK (Target = 'TeamsPost' OR Status <> 'Sending'),
    CHECK ((Status = 'Pending') = (ApprovedAt IS NULL)),
    CHECK (ApprovedByUserId IS NULL OR ApprovedAt IS NOT NULL),
    CHECK (Status <> 'Applied' OR (AppliedAt IS NOT NULL AND AppliedHash = DesiredHash AND ExternalId IS NOT NULL)),
    CHECK (Operation = 'Create' OR ExternalId IS NOT NULL),   -- only an event that exists can be updated or removed
    CHECK (ClosedAt IS NULL OR (Status = 'Applied' AND (Operation = 'Delete' OR Target = 'TeamsPost'))),
    CHECK (Target = 'OutlookEvent' OR Status <> 'Applied' OR ClosedAt IS NOT NULL)
);
-- <<< UPGRADE 032 TABLES <<<

-- >>> UPGRADE 032 (REOS-172, D61): Microsoft 365. TRIGGERS, in file order (SQLite fires same-event triggers newest-first, so the rule written last is the one reported first). >>>
-- The rules the service checks first and the triggers back up for any other writer (DbRule 422):
--   1-3  Nothing moves workspace; an item belongs to its release's workspace    4-7  Nothing moves tenant; a row carries its workspace's tenant    8  An item keeps its identity (what it is about, its key, its Microsoft id)    9  A closed item is never written again
--   10  When approval is required a person approves (and a new write starts Pending)    11  A write is sent only after it was approved    12  Nothing is sent while consent is not granted    13  Nothing is sent to a target that is switched off    14  Nothing is sent while write-back is off
CREATE TRIGGER trg_Ws_Microsoft365Settings_Update BEFORE UPDATE OF WorkspaceId ON Microsoft365Settings WHEN NEW.WorkspaceId IS NOT OLD.WorkspaceId
BEGIN SELECT RAISE(ABORT, 'A row cannot move to another workspace'); END;
CREATE TRIGGER trg_Ws_Microsoft365Items_Insert BEFORE INSERT ON Microsoft365Items
BEGIN
    SELECT RAISE(ABORT, 'The release belongs to another workspace')
     WHERE NEW.ReleaseTrainId IS NOT NULL AND EXISTS (SELECT 1 FROM ReleaseTrains t WHERE t.Id = NEW.ReleaseTrainId AND t.WorkspaceId IS NOT NEW.WorkspaceId);
END;
CREATE TRIGGER trg_Ws_Microsoft365Items_Update BEFORE UPDATE OF WorkspaceId ON Microsoft365Items WHEN NEW.WorkspaceId IS NOT OLD.WorkspaceId
BEGIN SELECT RAISE(ABORT, 'A row cannot move to another workspace'); END;
CREATE TRIGGER trg_Tn_Microsoft365Settings_Insert BEFORE INSERT ON Microsoft365Settings
WHEN NEW.WorkspaceId IS NOT NULL AND EXISTS (SELECT 1 FROM Workspaces w WHERE w.Id = NEW.WorkspaceId AND w.TenantId IS NOT NEW.TenantId)
BEGIN SELECT RAISE(ABORT, 'A row must belong to the tenant of its workspace'); END;
CREATE TRIGGER trg_Tn_Microsoft365Settings_Update BEFORE UPDATE OF TenantId ON Microsoft365Settings WHEN NEW.TenantId IS NOT OLD.TenantId
BEGIN SELECT RAISE(ABORT, 'A row cannot move to another tenant'); END;
CREATE TRIGGER trg_Tn_Microsoft365Items_Insert BEFORE INSERT ON Microsoft365Items
WHEN NEW.WorkspaceId IS NOT NULL AND EXISTS (SELECT 1 FROM Workspaces w WHERE w.Id = NEW.WorkspaceId AND w.TenantId IS NOT NEW.TenantId)
BEGIN SELECT RAISE(ABORT, 'A row must belong to the tenant of its workspace'); END;
CREATE TRIGGER trg_Tn_Microsoft365Items_Update BEFORE UPDATE OF TenantId ON Microsoft365Items WHEN NEW.TenantId IS NOT OLD.TenantId
BEGIN SELECT RAISE(ABORT, 'A row cannot move to another tenant'); END;
CREATE TRIGGER trg_M365_ItemIdentityIsFixed BEFORE UPDATE OF Target, SubjectType, SubjectId, ReleaseTrainId, CorrelationKey, ExternalId ON Microsoft365Items
WHEN NEW.Target IS NOT OLD.Target OR NEW.SubjectType IS NOT OLD.SubjectType OR NEW.SubjectId IS NOT OLD.SubjectId OR NEW.ReleaseTrainId IS NOT OLD.ReleaseTrainId OR NEW.CorrelationKey IS NOT OLD.CorrelationKey
  OR (OLD.ExternalId IS NOT NULL AND NEW.ExternalId IS NOT OLD.ExternalId)
BEGIN SELECT RAISE(ABORT, 'A Microsoft 365 item keeps what it is about, its key and its Microsoft id'); END;
CREATE TRIGGER trg_M365_ItemClosedIsFinal BEFORE UPDATE ON Microsoft365Items WHEN OLD.ClosedAt IS NOT NULL
BEGIN SELECT RAISE(ABORT, 'A closed Microsoft 365 item is not written again'); END;
CREATE TRIGGER trg_M365_ItemStartsPending BEFORE INSERT ON Microsoft365Items WHEN NEW.ApprovedByUserId IS NULL AND NEW.Status <> 'Pending'
BEGIN
    SELECT RAISE(ABORT, 'This workspace requires a person to approve each Microsoft 365 write')
     WHERE EXISTS (SELECT 1 FROM Microsoft365Settings s WHERE s.WorkspaceId = NEW.WorkspaceId AND s.RequireApproval = 1);
END;
CREATE TRIGGER trg_M365_ItemNeedsApprover BEFORE UPDATE OF Status ON Microsoft365Items WHEN NEW.Status IN ('Approved','Sending','Applied') AND NEW.ApprovedByUserId IS NULL
BEGIN
    SELECT RAISE(ABORT, 'This workspace requires a person to approve each Microsoft 365 write')
     WHERE EXISTS (SELECT 1 FROM Microsoft365Settings s WHERE s.WorkspaceId = NEW.WorkspaceId AND s.RequireApproval = 1);
END;
CREATE TRIGGER trg_M365_ItemSentAfterApproval BEFORE UPDATE OF Status ON Microsoft365Items
WHEN (NEW.Status = 'Applied' AND OLD.Status NOT IN ('Approved','Sending')) OR (NEW.Status = 'Sending' AND OLD.Status <> 'Approved')
BEGIN SELECT RAISE(ABORT, 'A Microsoft 365 write is sent only after it was approved'); END;
CREATE TRIGGER trg_M365_ItemConsentGranted BEFORE UPDATE OF Status ON Microsoft365Items WHEN NEW.Status IN ('Sending','Applied')
BEGIN
    SELECT RAISE(ABORT, 'Microsoft 365 consent is not granted for this workspace, so nothing is written')
     WHERE NOT EXISTS (SELECT 1 FROM Microsoft365Settings s WHERE s.WorkspaceId = NEW.WorkspaceId AND s.ConsentStatus = 'Granted');
END;
CREATE TRIGGER trg_M365_ItemTargetEnabled BEFORE UPDATE OF Status ON Microsoft365Items WHEN NEW.Status IN ('Sending','Applied')
BEGIN
    SELECT RAISE(ABORT, 'This Microsoft 365 target is switched off for this workspace, so nothing is written to it')
     WHERE NOT EXISTS (SELECT 1 FROM Microsoft365Settings s WHERE s.WorkspaceId = NEW.WorkspaceId AND ((NEW.Target = 'OutlookEvent' AND s.OutlookEnabled = 1) OR (NEW.Target = 'TeamsPost' AND s.TeamsEnabled = 1)));
END;
-- Written last, so it is the one reported when write-back is off whatever else is wrong
CREATE TRIGGER trg_M365_ItemSwitchedOn BEFORE UPDATE OF Status ON Microsoft365Items WHEN NEW.Status IN ('Sending','Applied')
BEGIN
    SELECT RAISE(ABORT, 'Microsoft 365 write-back is switched off for this workspace, so nothing is written')
     WHERE NOT EXISTS (SELECT 1 FROM Microsoft365Settings s WHERE s.WorkspaceId = NEW.WorkspaceId AND s.WriteEnabled = 1);
END;
-- <<< UPGRADE 032 TRIGGERS <<<

-- >>> UPGRADE 032 (REOS-172, D61): Microsoft 365. INDEXES. >>>
CREATE INDEX IX_Microsoft365Items_Due ON Microsoft365Items(WorkspaceId, Status, NextAttemptAt);
CREATE INDEX IX_Microsoft365Items_Train ON Microsoft365Items(ReleaseTrainId) WHERE ReleaseTrainId IS NOT NULL;
-- <<< UPGRADE 032 INDEXES <<<

-- The app's startup migration must see the new migrations as applied.
DELETE FROM __EFMigrationsHistory WHERE MigrationId IN ('20261204144818_Schema', '20261204144845_Triggers');   -- CHAIN 2
INSERT INTO __EFMigrationsHistory (MigrationId, ProductVersion) VALUES   -- CHAIN 3
    ('20261204232834_Schema', '10.0.12'),
    ('20261204232845_Triggers', '10.0.12');

COMMIT;
PRAGMA foreign_keys=ON;
PRAGMA foreign_key_check;
PRAGMA integrity_check;
