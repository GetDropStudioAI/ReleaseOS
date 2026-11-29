-- Upgrade 020 (REOS-178; D56, D63): CAB meeting scheduling (recurring series, responses to invitations, invitation email).
-- From: migrations 20261128175433_Schema + 20261128175456_Triggers (after 019).
-- To:   migrations 20261129161251_Schema + 20261129161302_Triggers.
-- Run with the app stopped and after a backup (docs/RUNBOOK_OPERATIONS.md section 8):  sqlite3 releaseos.db < db/upgrades/020_cab_scheduling.sql
-- One transaction. Text below is verbatim from db/schema.sql (the three blocks delimited ">>> UPGRADE 020", and the one table rebuilt):
--  * New table: CabMeetingSeries (how a recurring meeting was made). New triggers: 6. New indexes: 2.
--  * CabMeetings gains SeriesId and SeriesIndex, CabAttendees gains Response, RespondedAt and InvitedAt (ALTER TABLE ADD COLUMN: existing rows keep every value; an existing attendee starts as NoResponse, an existing meeting has no series).
--    The new columns sit after the last column and before the table constraints in db/schema.sql, which is where ALTER TABLE puts them, so the two texts match.
--  * EmailOutbox is rebuilt (the only way to widen a CHECK in SQLite) so its Category also accepts 'CabInvitation'. Rows are copied as they are, and the table's four triggers and three indexes are re-applied (a dropped table takes its triggers with it).
--    Nothing is invited, mailed or scheduled by the script, and with no CAB module nothing changes for anyone.
--
-- Written against the state after 019. Upgrade 021 (REOS-166) is built in parallel and chains after 020 or before it: the coordinator re-chains this script after whichever merges second.
-- The three places marked CHAIN 1-3 carry the previous pair as the guard and the regenerated pair as the result.

PRAGMA foreign_keys=OFF;
BEGIN IMMEDIATE;

-- Refuses to run twice or against the wrong database: the INSERT fails on the CHECK unless exactly the previous upgrade's migrations are recorded.
CREATE TEMP TABLE _upgrade_guard (ok INTEGER CHECK (ok = 1));
INSERT INTO _upgrade_guard SELECT (SELECT group_concat(MigrationId, ',') FROM (SELECT MigrationId FROM __EFMigrationsHistory ORDER BY MigrationId))
    = '20261128175433_Schema,20261128175456_Triggers';   -- CHAIN 1
DROP TABLE _upgrade_guard;

-- >>> UPGRADE 020 (REOS-178, D56, D63): CAB meeting scheduling. TABLES. Delimited so a merge with another session's block is a paste. >>>
-- Also in this upgrade, edited in place and marked "UPGRADE 020": CabMeetings gains SeriesId + SeriesIndex, CabAttendees gains Response + RespondedAt + InvitedAt (ALTER TABLE ADD COLUMN, so existing rows keep their values),
-- and EmailOutbox.Category accepts 'CabInvitation' (a rebuild of that one table, with its triggers and indexes re-applied).
CREATE TABLE CabMeetingSeries (                           -- how a recurring CAB meeting was made: one pattern from a small fixed set, never a custom recurrence. The meetings are ordinary CabMeetings rows (SeriesId, SeriesIndex), each with its own stable UID, so one can be moved or cancelled without touching the others
    Id TEXT PRIMARY KEY,
    WorkspaceId TEXT NOT NULL DEFAULT 'default' REFERENCES Workspaces(Id),
    Pattern TEXT NOT NULL CHECK (Pattern IN ('Weekly','Every2Weeks','Every4Weeks')),
    OccurrenceCount INTEGER NOT NULL CHECK (OccurrenceCount IN (4,8,12,26)),
    FirstStartsAt TEXT NOT NULL,                          -- UTC; the first meeting before any holiday move
    DurationMinutes INTEGER NOT NULL CHECK (DurationMinutes BETWEEN 5 AND 1440),
    ChairUserId TEXT NOT NULL REFERENCES Users(Id),
    CreatedByUserId TEXT NOT NULL REFERENCES Users(Id),
    CreatedAt TEXT NOT NULL,
    Version INTEGER NOT NULL DEFAULT 1
);
-- <<< UPGRADE 020 TABLES <<<

-- Existing tables: new columns (after the last column, as in db/schema.sql).
ALTER TABLE CabMeetings ADD COLUMN SeriesId TEXT REFERENCES CabMeetingSeries(Id);
ALTER TABLE CabMeetings ADD COLUMN SeriesIndex INTEGER CHECK (SeriesIndex IS NULL OR SeriesIndex >= 1);
ALTER TABLE CabAttendees ADD COLUMN Response TEXT NOT NULL DEFAULT 'NoResponse' CHECK (Response IN ('NoResponse','Accepted','Declined','Tentative'));
ALTER TABLE CabAttendees ADD COLUMN RespondedAt TEXT;
ALTER TABLE CabAttendees ADD COLUMN InvitedAt TEXT;

-- EmailOutbox: the Category CHECK is widened, so the table is rebuilt. Same columns in the same order; rows are copied as they are.
CREATE TABLE EmailOutbox_upgrade (                                -- the outbox AND the send log: one row per message. At-least-once: Pending until the provider accepts it, retried with backoff, DeadLetter when the attempts are used up; a bounce or complaint turns a Sent row into Bounced
    Id TEXT PRIMARY KEY,
    WorkspaceId TEXT NOT NULL DEFAULT 'default' REFERENCES Workspaces(Id),
    UserId TEXT REFERENCES Users(Id),                     -- the person it is for; NULL for a test to an address typed by an administrator
    ToAddress TEXT NOT NULL COLLATE NOCASE CHECK (length(ToAddress) BETWEEN 3 AND 320 AND ToAddress GLOB '*@*' AND ToAddress NOT GLOB '*[ <>,;"]*'),
    Category TEXT NOT NULL CHECK (Category IN ('ApprovalRequested','DecisionMade','EscalationLevel1','EscalationLevel2','DailyDigest','Test','CabInvitation')),   -- also the template: one template per category. UPGRADE 020 (REOS-178): CabInvitation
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

-- >>> UPGRADE 020 (REOS-178, D56, D63): CAB meeting scheduling. TRIGGERS, in file order (SQLite fires same-event triggers newest-first, so the rule written last is the one reported first). >>>
-- The rules the services check first and the triggers back up for any other writer (DbRule 422):
--   1  A series' chair is a member of its workspace, and a series never moves workspace    2  A meeting and its series share a workspace, and a meeting keeps its place in its series
--   3  A response carries the time it was given    4  A meeting that is over takes no more responses
CREATE TRIGGER trg_Ws_CabMeetingSeries_Insert BEFORE INSERT ON CabMeetingSeries
BEGIN
    SELECT RAISE(ABORT, 'The chair is not a member of this workspace')
     WHERE NOT EXISTS (SELECT 1 FROM WorkspaceMembers m WHERE m.UserId = NEW.ChairUserId AND m.WorkspaceId = NEW.WorkspaceId);
END;
CREATE TRIGGER trg_Ws_CabMeetingSeries_Update BEFORE UPDATE OF WorkspaceId ON CabMeetingSeries WHEN NEW.WorkspaceId IS NOT OLD.WorkspaceId
BEGIN SELECT RAISE(ABORT, 'A row cannot move to another workspace'); END;
CREATE TRIGGER trg_Ws_CabMeetings_Series BEFORE INSERT ON CabMeetings WHEN NEW.SeriesId IS NOT NULL
BEGIN
    SELECT RAISE(ABORT, 'The series belongs to another workspace than the meeting')
     WHERE NOT EXISTS (SELECT 1 FROM CabMeetingSeries s WHERE s.Id = NEW.SeriesId AND s.WorkspaceId = NEW.WorkspaceId);
END;
CREATE TRIGGER trg_CabMeetings_SeriesFixed BEFORE UPDATE OF SeriesId, SeriesIndex ON CabMeetings WHEN NEW.SeriesId IS NOT OLD.SeriesId OR NEW.SeriesIndex IS NOT OLD.SeriesIndex
BEGIN SELECT RAISE(ABORT, 'A meeting keeps its place in its series'); END;
CREATE TRIGGER trg_CabAttendee_ResponseStamp BEFORE UPDATE OF Response ON CabAttendees WHEN NEW.Response <> 'NoResponse' AND NEW.RespondedAt IS NULL
BEGIN SELECT RAISE(ABORT, 'A response carries the time it was given'); END;
CREATE TRIGGER trg_CabAttendee_ResponseOpen BEFORE UPDATE OF Response ON CabAttendees WHEN NEW.Response IS NOT OLD.Response
BEGIN
    SELECT RAISE(ABORT, 'A meeting that is over takes no more responses')
     WHERE EXISTS (SELECT 1 FROM CabMeetings m WHERE m.Id = NEW.MeetingId AND m.Status IN ('Completed','Cancelled'));
END;
-- <<< UPGRADE 020 TRIGGERS <<<

-- >>> UPGRADE 020 (REOS-178, D56, D63): CAB meeting scheduling. INDEXES. >>>
CREATE INDEX IX_CabMeetingSeries_Workspace ON CabMeetingSeries(WorkspaceId, FirstStartsAt);
CREATE UNIQUE INDEX UX_CabMeetings_Series ON CabMeetings(SeriesId, SeriesIndex) WHERE SeriesId IS NOT NULL;
-- <<< UPGRADE 020 INDEXES <<<

-- The app's startup migration must see the new migrations as applied.
DELETE FROM __EFMigrationsHistory WHERE MigrationId IN ('20261128175433_Schema', '20261128175456_Triggers');   -- CHAIN 2
INSERT INTO __EFMigrationsHistory (MigrationId, ProductVersion) VALUES   -- CHAIN 3
    ('20261129161251_Schema', '10.0.12'),
    ('20261129161302_Triggers', '10.0.12');

COMMIT;
PRAGMA foreign_keys=ON;
PRAGMA foreign_key_check;
PRAGMA integrity_check;
