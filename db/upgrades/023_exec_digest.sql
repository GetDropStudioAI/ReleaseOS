-- Upgrade 023 (REOS-214; D61): the executive weekly digest (opt-in settings, recipients and the send log).
-- From: migrations 20261202230711_Schema + 20261202230733_Triggers (after 022).
-- To:   migrations 20261203021339_Schema + 20261203021350_Triggers.
-- Run with the app stopped and after a backup (docs/RUNBOOK_OPERATIONS.md section 8):  sqlite3 releaseos.db < db/upgrades/023_exec_digest.sql
-- One transaction. Text below is verbatim from db/schema.sql (the three blocks delimited ">>> UPGRADE 023", and the one table rebuilt):
--  * New tables: ExecDigestSettings, ExecDigestRecipients and ExecDigestSends. They start EMPTY: with no settings row the digest is OFF, so after the upgrade nothing is built, queued or mailed until an administrator opts in.
--  * New triggers: 12 (workspace boundary, a recipient or the sender is a member, switched on only with a recipient, identities fixed, the stored copy fixed, a finished send is final). New indexes: 2.
--  * EmailOutbox is rebuilt (the only way to widen a CHECK in SQLite) so its Category also accepts 'ExecDigest'. Rows are copied as they are, and the table's four triggers and three indexes are re-applied (a dropped table takes its triggers with it).
--    Nothing is built, mailed or scheduled by the script.
--
-- Written against the state after 022. The three places marked CHAIN 1-3 carry the previous pair as the guard and the regenerated pair as the result;
-- the coordinator re-chains this script if another upgrade merges first.

PRAGMA foreign_keys=OFF;
BEGIN IMMEDIATE;

-- Refuses to run twice or against the wrong database: the INSERT fails on the CHECK unless exactly the previous upgrade's migrations are recorded.
CREATE TEMP TABLE _upgrade_guard (ok INTEGER CHECK (ok = 1));
INSERT INTO _upgrade_guard SELECT (SELECT group_concat(MigrationId, ',') FROM (SELECT MigrationId FROM __EFMigrationsHistory ORDER BY MigrationId))
    = '20261202230711_Schema,20261202230733_Triggers';   -- CHAIN 1
DROP TABLE _upgrade_guard;

-- >>> UPGRADE 023 (REOS-214, D61): executive weekly digest. TABLES. Delimited so a merge with another session's block is a paste. >>>
-- Also in this upgrade, edited in place and marked "UPGRADE 023": EmailOutbox.Category accepts 'ExecDigest' (a rebuild of that one table, with its triggers and indexes re-applied).
-- The digest is OFF until an administrator opts in: with no ExecDigestSettings row (or Enabled = 0) nothing is built, queued or sent. Each recipient's copy is an ordinary EmailOutbox row (retries, bounces, suppression, alerts), so no delivery state is kept twice.
CREATE TABLE ExecDigestSettings (                         -- one row per workspace; NO row means the executive digest is off (the default)
    WorkspaceId TEXT PRIMARY KEY REFERENCES Workspaces(Id),
    Enabled INTEGER NOT NULL DEFAULT 0 CHECK (Enabled IN (0,1)),   -- the opt-in; 0 = nothing is built, queued or sent on the schedule
    Scope TEXT NOT NULL DEFAULT 'Workspace' CHECK (Scope IN ('Workspace','AllReadable')),   -- Workspace = this workspace only; AllReadable = every workspace the sender is an active member of when the digest is built
    WeekDay INTEGER NOT NULL DEFAULT 1 CHECK (WeekDay BETWEEN 0 AND 6),   -- 0 = Sunday ... 6 = Saturday (System.DayOfWeek); the default is Monday
    SendTime TEXT NOT NULL DEFAULT '08:00' CHECK (SendTime GLOB '[0-2][0-9]:[0-5][0-9]' AND SendTime < '24:00'),   -- local time of day in ZoneId
    ZoneId TEXT NOT NULL CHECK (length(ZoneId) BETWEEN 1 AND 64),   -- an IANA zone id; the schedule and the "today" of the digest are read in it, and the mail names it
    Subject TEXT NOT NULL CHECK (length(trim(Subject)) BETWEEN 1 AND 150 AND Subject NOT GLOB '*[' || char(10) || char(13) || ']*'),   -- the date is added when it is sent
    SenderUserId TEXT NOT NULL REFERENCES Users(Id),      -- whose read access bounds the content of a scheduled digest: the person who last saved the settings
    EnabledAt TEXT,                                       -- when the digest was switched on; NULL while it is off. A scheduled send before this time never happens
    LastChangedByUserId TEXT REFERENCES Users(Id),
    LastChangedAt TEXT,
    Version INTEGER NOT NULL DEFAULT 1,
    CHECK ((Enabled = 1) = (EnabledAt IS NOT NULL))
);

CREATE TABLE ExecDigestRecipients (                       -- who gets the digest: a person of the workspace (UserId; their address is read when it is sent) or an outside address typed by an administrator
    Id TEXT PRIMARY KEY,
    WorkspaceId TEXT NOT NULL DEFAULT 'default' REFERENCES Workspaces(Id),
    UserId TEXT REFERENCES Users(Id),
    Address TEXT COLLATE NOCASE CHECK (Address IS NULL OR (length(Address) BETWEEN 3 AND 320 AND Address GLOB '*@*' AND Address NOT GLOB '*[ <>,;"]*')),
    UnsubscribedAt TEXT,                                  -- set by the signed link in every digest; an unsubscribed recipient is kept (so it is not added again by mistake) and never mailed
    CreatedByUserId TEXT NOT NULL REFERENCES Users(Id),
    CreatedAt TEXT NOT NULL,
    Version INTEGER NOT NULL DEFAULT 1,
    CHECK ((UserId IS NULL) <> (Address IS NULL)),        -- exactly one of the two
    UNIQUE (WorkspaceId, UserId),
    UNIQUE (WorkspaceId, Address)
);

CREATE TABLE ExecDigestSends (                            -- the send log: one row per digest built. UNIQUE (WorkspaceId, PeriodKey) is the claim that makes a scheduled digest go out exactly once, across a restart or two hosts. The mail itself is EmailOutbox rows (EntityType 'ExecDigest', EntityId = this Id)
    Id TEXT PRIMARY KEY,
    WorkspaceId TEXT NOT NULL DEFAULT 'default' REFERENCES Workspaces(Id),
    PeriodKey TEXT NOT NULL CHECK (length(PeriodKey) BETWEEN 8 AND 80),   -- 'schedule:' and the UTC instant the schedule named; 'manual:' or 'test:' and the send's own Id
    Kind TEXT NOT NULL CHECK (Kind IN ('Schedule','Manual','Test')),   -- Test goes to one person only (the one who asked) and never counts as the previous digest
    Status TEXT NOT NULL CHECK (Status IN ('Pending','Queued','NoData','Failed')),   -- Pending = claimed, being built or waiting to be built again; Queued = the mail is in the outbox; NoData = there was nothing to report so nothing was sent; Failed = given up (alerted)
    Scope TEXT NOT NULL CHECK (Scope IN ('Workspace','AllReadable')),
    ScopeWorkspaceIds TEXT CHECK (ScopeWorkspaceIds IS NULL OR json_valid(ScopeWorkspaceIds)),   -- the workspaces the content was read from, a JSON array of ids
    SenderUserId TEXT NOT NULL REFERENCES Users(Id),      -- whose read access bounded the content
    RequestedByUserId TEXT REFERENCES Users(Id),          -- NULL on the schedule
    RecipientCount INTEGER CHECK (RecipientCount IS NULL OR RecipientCount >= 0),   -- how many copies were queued
    Subject TEXT CHECK (Subject IS NULL OR length(Subject) BETWEEN 1 AND 200),   -- the copy that was sent: the unsubscribe link is the one place a recipient's copy differs, and it is stored as a marker
    BodyText TEXT CHECK (BodyText IS NULL OR length(BodyText) BETWEEN 1 AND 20000),
    BodyHtml TEXT CHECK (BodyHtml IS NULL OR length(BodyHtml) BETWEEN 1 AND 40000),
    BodyHash TEXT CHECK (BodyHash IS NULL OR (length(BodyHash) = 64 AND BodyHash NOT GLOB '*[^0-9a-f]*')),   -- SHA-256 of the subject, the text and the HTML as stored
    SnapshotJson TEXT CHECK (SnapshotJson IS NULL OR json_valid(SnapshotJson)),   -- the headline counts, so the next digest can say what changed
    AttemptCount INTEGER NOT NULL DEFAULT 0 CHECK (AttemptCount >= 0),
    NextAttemptAt TEXT,                                   -- while Pending: when it is built (again); a lease while one host is building it
    LastError TEXT CHECK (LastError IS NULL OR length(LastError) <= 500),
    CreatedAt TEXT NOT NULL,
    FinishedAt TEXT,
    Version INTEGER NOT NULL DEFAULT 1,
    UNIQUE (WorkspaceId, PeriodKey),
    CHECK ((Status = 'Pending') = (NextAttemptAt IS NOT NULL)),
    CHECK ((Status = 'Pending') = (FinishedAt IS NULL)),
    CHECK (Status <> 'Queued' OR (BodyHash IS NOT NULL AND BodyText IS NOT NULL AND BodyHtml IS NOT NULL AND Subject IS NOT NULL AND RecipientCount IS NOT NULL AND ScopeWorkspaceIds IS NOT NULL))
);
-- <<< UPGRADE 023 TABLES <<<

-- EmailOutbox: the Category CHECK is widened, so the table is rebuilt. Same columns in the same order; rows are copied as they are.
CREATE TABLE EmailOutbox_upgrade (                                -- the outbox AND the send log: one row per message. At-least-once: Pending until the provider accepts it, retried with backoff, DeadLetter when the attempts are used up; a bounce or complaint turns a Sent row into Bounced
    Id TEXT PRIMARY KEY,
    WorkspaceId TEXT NOT NULL DEFAULT 'default' REFERENCES Workspaces(Id),
    UserId TEXT REFERENCES Users(Id),                     -- the person it is for; NULL for a test to an address typed by an administrator
    ToAddress TEXT NOT NULL COLLATE NOCASE CHECK (length(ToAddress) BETWEEN 3 AND 320 AND ToAddress GLOB '*@*' AND ToAddress NOT GLOB '*[ <>,;"]*'),
    Category TEXT NOT NULL CHECK (Category IN ('ApprovalRequested','DecisionMade','EscalationLevel1','EscalationLevel2','DailyDigest','Test','CabInvitation','ExecDigest')),   -- also the template: one template per category. UPGRADE 020 (REOS-178): CabInvitation. UPGRADE 023 (REOS-214): ExecDigest (the weekly executive digest; its body is built by the digest service, not a template)
    Subject TEXT NOT NULL CHECK (length(Subject) BETWEEN 1 AND 200 AND Subject NOT GLOB '*[' || char(10) || char(13) || ']*'),
    BodyText TEXT NOT NULL CHECK (length(BodyText) BETWEEN 1 AND 20000),
    BodyHtml TEXT NOT NULL CHECK (length(BodyHtml) BETWEEN 1 AND 40000),
    EntityType TEXT CHECK (EntityType IS NULL OR length(EntityType) BETWEEN 1 AND 40),   -- what the message is about: a reference, no foreign key (the log outlives what it describes)
    EntityId TEXT CHECK (EntityId IS NULL OR length(EntityId) BETWEEN 1 AND 64),
    DedupKey TEXT CHECK (DedupKey IS NULL OR length(DedupKey) BETWEEN 1 AND 100),   -- makes a message that must exist once (a person's digest for a day) idempotent
    Status TEXT NOT NULL DEFAULT 'Pending' CHECK (Status IN ('Pending','Sent','Bounced','DeadLetter','Suppressed')),   -- Suppressed = the address is on the suppression list, so it was recorded but never sent
    AttemptCount INTEGER NOT NULL DEFAULT 0 CHECK (AttemptCount >= 0),
    NextAttemptAt TEXT,                                   -- set while Pending: the earliest time the sender may try again
    LastAttemptAt TEXT,
    LastError TEXT CHECK (LastError IS NULL OR length(LastError) <= 500),   -- a short reason; never a credential
    Provider TEXT CHECK (Provider IS NULL OR length(Provider) BETWEEN 1 AND 40),   -- which provider accepted it
    ProviderMessageId TEXT CHECK (ProviderMessageId IS NULL OR length(ProviderMessageId) BETWEEN 1 AND 200),   -- how a later bounce or complaint finds the row
    SentAt TEXT,
    BouncedAt TEXT,
    FinishedAt TEXT,                                      -- when it stopped being Pending
    CreatedAt TEXT NOT NULL,
    Version INTEGER NOT NULL DEFAULT 1,
    CHECK ((Status = 'Pending') = (NextAttemptAt IS NOT NULL)),
    CHECK ((Status = 'Pending') = (FinishedAt IS NULL)),
    CHECK (Status NOT IN ('Sent') OR SentAt IS NOT NULL),
    CHECK ((Status = 'Bounced') = (BouncedAt IS NOT NULL))
);
INSERT INTO EmailOutbox_upgrade SELECT * FROM EmailOutbox;
DROP TABLE EmailOutbox;
ALTER TABLE EmailOutbox_upgrade RENAME TO EmailOutbox;
-- Its triggers and indexes went with the dropped table: re-applied here, verbatim from db/schema.sql (UPGRADE 019 blocks).
CREATE TRIGGER trg_Ws_EmailOutbox_Insert BEFORE INSERT ON EmailOutbox
BEGIN
    SELECT RAISE(ABORT, 'The recipient is not a member of this workspace')
     WHERE NEW.UserId IS NOT NULL AND NOT EXISTS (SELECT 1 FROM WorkspaceMembers m WHERE m.UserId = NEW.UserId AND m.WorkspaceId = NEW.WorkspaceId);
END;
CREATE TRIGGER trg_Ws_EmailOutbox_Update BEFORE UPDATE OF WorkspaceId, UserId ON EmailOutbox WHEN NEW.WorkspaceId IS NOT OLD.WorkspaceId OR NEW.UserId IS NOT OLD.UserId
BEGIN SELECT RAISE(ABORT, 'A row cannot move to another workspace'); END;
CREATE TRIGGER trg_Email_MessageIsImmutable BEFORE UPDATE ON EmailOutbox
WHEN NEW.ToAddress IS NOT OLD.ToAddress OR NEW.Category IS NOT OLD.Category OR NEW.Subject IS NOT OLD.Subject OR NEW.BodyText IS NOT OLD.BodyText OR NEW.BodyHtml IS NOT OLD.BodyHtml
  OR NEW.EntityType IS NOT OLD.EntityType OR NEW.EntityId IS NOT OLD.EntityId OR NEW.DedupKey IS NOT OLD.DedupKey OR NEW.CreatedAt IS NOT OLD.CreatedAt
BEGIN SELECT RAISE(ABORT, 'A queued email does not change; only its delivery state does'); END;
-- Written last, so a finished message reports this whatever else the update touched
CREATE TRIGGER trg_Email_FinishedIsFinal BEFORE UPDATE OF Status ON EmailOutbox
WHEN NEW.Status IS NOT OLD.Status AND (OLD.Status IN ('Bounced','DeadLetter','Suppressed') OR (OLD.Status = 'Sent' AND NEW.Status <> 'Bounced'))
BEGIN SELECT RAISE(ABORT, 'A finished email does not change state again'); END;
CREATE INDEX IX_EmailOutbox_Due ON EmailOutbox(NextAttemptAt) WHERE Status = 'Pending';
CREATE INDEX IX_EmailOutbox_Workspace ON EmailOutbox(WorkspaceId, Status, CreatedAt);
CREATE UNIQUE INDEX UX_EmailOutbox_Dedup ON EmailOutbox(WorkspaceId, DedupKey) WHERE DedupKey IS NOT NULL;

-- >>> UPGRADE 023 (REOS-214, D61): executive weekly digest. TRIGGERS, in file order (SQLite fires same-event triggers newest-first, so the rule written last is the one reported first). >>>
-- The rules the service checks first and the triggers back up for any other writer (DbRule 422):
--   1  Nothing moves workspace; a recipient who is a person is a member of the workspace; the sender is a member of the workspace    2  The digest is switched on only with someone to send it to
--   3  A recipient keeps the person or address they were made for; a send keeps its period and kind    4  The stored copy of a digest never changes once built    5  A finished send never changes state again
CREATE TRIGGER trg_Ws_ExecDigestSettings_Update BEFORE UPDATE OF WorkspaceId ON ExecDigestSettings WHEN NEW.WorkspaceId IS NOT OLD.WorkspaceId
BEGIN SELECT RAISE(ABORT, 'A row cannot move to another workspace'); END;
CREATE TRIGGER trg_Ws_ExecDigestRecipients_Insert BEFORE INSERT ON ExecDigestRecipients
BEGIN
    SELECT RAISE(ABORT, 'The recipient is not a member of this workspace')
     WHERE NEW.UserId IS NOT NULL AND NOT EXISTS (SELECT 1 FROM WorkspaceMembers m WHERE m.UserId = NEW.UserId AND m.WorkspaceId = NEW.WorkspaceId);
END;
CREATE TRIGGER trg_Ws_ExecDigestRecipients_Update BEFORE UPDATE OF WorkspaceId ON ExecDigestRecipients WHEN NEW.WorkspaceId IS NOT OLD.WorkspaceId
BEGIN SELECT RAISE(ABORT, 'A row cannot move to another workspace'); END;
CREATE TRIGGER trg_Ws_ExecDigestSends_Update BEFORE UPDATE OF WorkspaceId ON ExecDigestSends WHEN NEW.WorkspaceId IS NOT OLD.WorkspaceId
BEGIN SELECT RAISE(ABORT, 'A row cannot move to another workspace'); END;
CREATE TRIGGER trg_ExecDigest_SenderIsMember_Insert BEFORE INSERT ON ExecDigestSettings
BEGIN
    SELECT RAISE(ABORT, 'The sender is not a member of this workspace')
     WHERE NOT EXISTS (SELECT 1 FROM WorkspaceMembers m WHERE m.UserId = NEW.SenderUserId AND m.WorkspaceId = NEW.WorkspaceId);
END;
CREATE TRIGGER trg_ExecDigest_SenderIsMember_Update BEFORE UPDATE OF SenderUserId ON ExecDigestSettings
BEGIN
    SELECT RAISE(ABORT, 'The sender is not a member of this workspace')
     WHERE NOT EXISTS (SELECT 1 FROM WorkspaceMembers m WHERE m.UserId = NEW.SenderUserId AND m.WorkspaceId = NEW.WorkspaceId);
END;
CREATE TRIGGER trg_ExecDigest_NeedsRecipient_Insert BEFORE INSERT ON ExecDigestSettings WHEN NEW.Enabled = 1
BEGIN
    SELECT RAISE(ABORT, 'The executive digest needs at least one recipient before it is switched on')
     WHERE NOT EXISTS (SELECT 1 FROM ExecDigestRecipients r WHERE r.WorkspaceId = NEW.WorkspaceId AND r.UnsubscribedAt IS NULL);
END;
CREATE TRIGGER trg_ExecDigest_NeedsRecipient_Update BEFORE UPDATE OF Enabled ON ExecDigestSettings WHEN NEW.Enabled = 1 AND OLD.Enabled = 0
BEGIN
    SELECT RAISE(ABORT, 'The executive digest needs at least one recipient before it is switched on')
     WHERE NOT EXISTS (SELECT 1 FROM ExecDigestRecipients r WHERE r.WorkspaceId = NEW.WorkspaceId AND r.UnsubscribedAt IS NULL);
END;
CREATE TRIGGER trg_ExecDigest_RecipientIdentityIsFixed BEFORE UPDATE OF UserId, Address ON ExecDigestRecipients WHEN NEW.UserId IS NOT OLD.UserId OR NEW.Address IS NOT OLD.Address
BEGIN SELECT RAISE(ABORT, 'A recipient keeps their person or address; remove them and add the new one'); END;
CREATE TRIGGER trg_ExecDigest_SendIdentityIsFixed BEFORE UPDATE OF PeriodKey, Kind, Scope, SenderUserId ON ExecDigestSends
WHEN NEW.PeriodKey IS NOT OLD.PeriodKey OR NEW.Kind IS NOT OLD.Kind OR NEW.Scope IS NOT OLD.Scope OR NEW.SenderUserId IS NOT OLD.SenderUserId
BEGIN SELECT RAISE(ABORT, 'A digest send keeps its period, its kind, its scope and its sender'); END;
CREATE TRIGGER trg_ExecDigest_CopyIsFixed BEFORE UPDATE ON ExecDigestSends
WHEN OLD.BodyHash IS NOT NULL AND (NEW.BodyHash IS NOT OLD.BodyHash OR NEW.BodyText IS NOT OLD.BodyText OR NEW.BodyHtml IS NOT OLD.BodyHtml OR NEW.Subject IS NOT OLD.Subject OR NEW.ScopeWorkspaceIds IS NOT OLD.ScopeWorkspaceIds OR NEW.SnapshotJson IS NOT OLD.SnapshotJson)
BEGIN SELECT RAISE(ABORT, 'The stored copy of a digest does not change'); END;
-- Written last, so a finished send reports this whatever else the update touched
CREATE TRIGGER trg_ExecDigest_FinishedIsFinal BEFORE UPDATE OF Status ON ExecDigestSends WHEN NEW.Status IS NOT OLD.Status AND OLD.Status IN ('Queued','NoData','Failed')
BEGIN SELECT RAISE(ABORT, 'A finished digest send does not change state again'); END;
-- <<< UPGRADE 023 TRIGGERS <<<

-- >>> UPGRADE 023 (REOS-214, D61): executive weekly digest. INDEXES. >>>
CREATE INDEX IX_ExecDigestSends_Due ON ExecDigestSends(NextAttemptAt) WHERE Status = 'Pending';
CREATE INDEX IX_ExecDigestSends_Workspace ON ExecDigestSends(WorkspaceId, CreatedAt);
-- <<< UPGRADE 023 INDEXES <<<

-- The app's startup migration must see the new migrations as applied.
DELETE FROM __EFMigrationsHistory WHERE MigrationId IN ('20261202230711_Schema', '20261202230733_Triggers');   -- CHAIN 2
INSERT INTO __EFMigrationsHistory (MigrationId, ProductVersion) VALUES   -- CHAIN 3
    ('20261203021339_Schema', '10.0.12'),
    ('20261203021350_Triggers', '10.0.12');

COMMIT;
PRAGMA foreign_keys=ON;
