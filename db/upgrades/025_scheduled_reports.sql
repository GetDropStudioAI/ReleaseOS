-- Upgrade 025 (REOS-217; D61): scheduled reports (a schedule per report, its recipients and the send log with the stored copy).
-- From: migrations 20261203021339_Schema + 20261203021350_Triggers (after 023; 024 is another session's and is re-chained by the coordinator).
-- To:   migrations 20261203165627_Schema + 20261203165638_Triggers.
-- Run with the app stopped and after a backup (docs/RUNBOOK_OPERATIONS.md section 8):  sqlite3 releaseos.db < db/upgrades/025_scheduled_reports.sql
-- One transaction. Text below is verbatim from db/schema.sql (the three blocks delimited ">>> UPGRADE 025", and the one table rebuilt):
--  * New tables: ScheduledReports, ScheduledReportRecipients and ScheduledReportSends. They start EMPTY: with no schedule nothing is built, queued or mailed, so after the upgrade nothing happens until an administrator makes a schedule and switches it on. The executive digest's three tables are not touched (docs/QUESTIONS.md Q-217a).
--  * New triggers: 17 (workspace boundary, the owner and a person recipient are members, a schedule is switched on only with a recipient, identities fixed, the stored copy fixed, a completed schedule and a finished send are final). New indexes: 3.
--  * EmailOutbox is rebuilt (the only way to widen a CHECK in SQLite) so its Category also accepts 'ScheduledReport'. Rows are copied as they are, and the table's four triggers and three indexes are re-applied (a dropped table takes its triggers with it).
--    Nothing is built, mailed or scheduled by the script.
--
-- Written against the state after 023. The three places marked CHAIN 1-3 carry the previous pair as the guard and the regenerated pair as the result;
-- the coordinator re-chains this script if another upgrade merges first.

PRAGMA foreign_keys=OFF;
BEGIN IMMEDIATE;

-- Refuses to run twice or against the wrong database: the INSERT fails on the CHECK unless exactly the previous upgrade's migrations are recorded.
CREATE TEMP TABLE _upgrade_guard (ok INTEGER CHECK (ok = 1));
INSERT INTO _upgrade_guard SELECT (SELECT group_concat(MigrationId, ',') FROM (SELECT MigrationId FROM __EFMigrationsHistory ORDER BY MigrationId))
    = '20261203021339_Schema,20261203021350_Triggers';   -- CHAIN 1
DROP TABLE _upgrade_guard;

-- >>> UPGRADE 025 (REOS-217, D61): scheduled reports. TABLES. Delimited so a merge with another session's block is a paste. >>>
-- Also in this upgrade, edited in place and marked "UPGRADE 025": EmailOutbox.Category accepts 'ScheduledReport' (a rebuild of that one table, with its triggers and indexes re-applied).
-- A schedule is OFF until a person switches it on (Draft, then Active): nothing is built, queued or sent for a Draft, Paused or Completed schedule. The mail of a send is ordinary EmailOutbox rows (retries, bounces, suppression, alerts), so no delivery state is kept twice.
-- The executive digest (UPGRADE 023) keeps its own three tables: it is NOT migrated onto these (docs/QUESTIONS.md Q-217a).
CREATE TABLE ScheduledReports (                           -- one row per schedule: which report, in which format, when, for whom. The report is built as OwnerUserId, with that person's read scope and never wider
    Id TEXT PRIMARY KEY,
    WorkspaceId TEXT NOT NULL DEFAULT 'default' REFERENCES Workspaces(Id),
    Name TEXT NOT NULL COLLATE NOCASE CHECK (length(trim(Name)) BETWEEN 1 AND 100 AND Name NOT GLOB '*[' || char(10) || char(13) || ']*'),
    ReportKey TEXT NOT NULL CHECK (length(ReportKey) BETWEEN 1 AND 40 AND ReportKey NOT GLOB '*[^a-z0-9-]*'),   -- a key of GET /api/v1/reports (portfolio, gates, analytics-ops, ...); fixed once made
    Section TEXT CHECK (Section IS NULL OR (length(Section) BETWEEN 1 AND 40 AND Section NOT GLOB '*[^a-z0-9-]*')),   -- the table a CSV is made from; NULL = the first
    Format TEXT NOT NULL DEFAULT 'Html' CHECK (Format IN ('Html','Pdf','Csv')),   -- Html = the report in the body of the email; Pdf and Csv = an attachment
    FiltersJson TEXT NOT NULL DEFAULT '{}' CHECK (json_valid(FiltersJson) AND length(FiltersJson) <= 2000),   -- the filters that were active when it was made (the query string of the export), a JSON object of text values
    Frequency TEXT NOT NULL CHECK (Frequency IN ('Weekly','Monthly','Once')),
    WeekDay INTEGER CHECK (WeekDay IS NULL OR WeekDay BETWEEN 0 AND 6),   -- Weekly: 0 = Sunday ... 6 = Saturday (System.DayOfWeek)
    DayOfMonth INTEGER CHECK (DayOfMonth IS NULL OR DayOfMonth BETWEEN 1 AND 28),   -- Monthly: 1 to 28, so every month has the day
    RunOn TEXT CHECK (RunOn IS NULL OR RunOn GLOB '[0-9][0-9][0-9][0-9]-[01][0-9]-[0-3][0-9]'),   -- Once: the local calendar day in ZoneId
    SendTime TEXT NOT NULL DEFAULT '08:00' CHECK (SendTime GLOB '[0-2][0-9]:[0-5][0-9]' AND SendTime < '24:00'),   -- local time of day in ZoneId
    ZoneId TEXT NOT NULL CHECK (length(ZoneId) BETWEEN 1 AND 64),   -- an IANA zone id; the schedule is read in it and the mail names it
    Subject TEXT NOT NULL CHECK (length(trim(Subject)) BETWEEN 1 AND 150 AND Subject NOT GLOB '*[' || char(10) || char(13) || ']*'),   -- the date is added when it is sent
    OwnerUserId TEXT NOT NULL REFERENCES Users(Id),       -- whose read access bounds the content: the person who made the schedule (or last took it over)
    Status TEXT NOT NULL DEFAULT 'Draft' CHECK (Status IN ('Draft','Active','Paused','Completed')),   -- Draft = made, never switched on; Paused = off, and why (PauseReason); Completed = a one-off that has been sent (final)
    ActivatedAt TEXT,                                     -- when it was switched on (or resumed); NULL while it is not Active. A scheduled send before this time never happens
    PausedAt TEXT,
    PauseReason TEXT CHECK (PauseReason IS NULL OR length(PauseReason) BETWEEN 1 AND 300),   -- a person's pause or the system's: the owner lost access, the report is gone, the schedule failed
    CompletedAt TEXT,
    CreatedByUserId TEXT NOT NULL REFERENCES Users(Id),
    CreatedAt TEXT NOT NULL,
    LastChangedByUserId TEXT REFERENCES Users(Id),
    LastChangedAt TEXT,
    Version INTEGER NOT NULL DEFAULT 1,
    UNIQUE (WorkspaceId, Name),
    CHECK ((Frequency = 'Weekly') = (WeekDay IS NOT NULL)),
    CHECK ((Frequency = 'Monthly') = (DayOfMonth IS NOT NULL)),
    CHECK ((Frequency = 'Once') = (RunOn IS NOT NULL)),
    CHECK ((Status = 'Active') = (ActivatedAt IS NOT NULL)),
    CHECK ((Status = 'Paused') = (PauseReason IS NOT NULL AND PausedAt IS NOT NULL)),
    CHECK ((Status = 'Completed') = (CompletedAt IS NOT NULL)),
    CHECK (Section IS NULL OR Format = 'Csv')
);

CREATE TABLE ScheduledReportRecipients (                  -- who gets a schedule: a person of the workspace (UserId; their address is read when it is sent) or an outside address typed by an administrator
    Id TEXT PRIMARY KEY,
    WorkspaceId TEXT NOT NULL DEFAULT 'default' REFERENCES Workspaces(Id),
    ScheduleId TEXT NOT NULL REFERENCES ScheduledReports(Id),
    UserId TEXT REFERENCES Users(Id),
    Address TEXT COLLATE NOCASE CHECK (Address IS NULL OR (length(Address) BETWEEN 3 AND 320 AND Address GLOB '*@*' AND Address NOT GLOB '*[ <>,;"]*')),
    UnsubscribedAt TEXT,                                  -- set by the signed link in every mail; an unsubscribed recipient is kept (so it is not added again by mistake) and never mailed
    CreatedByUserId TEXT NOT NULL REFERENCES Users(Id),
    CreatedAt TEXT NOT NULL,
    Version INTEGER NOT NULL DEFAULT 1,
    CHECK ((UserId IS NULL) <> (Address IS NULL)),        -- exactly one of the two
    UNIQUE (ScheduleId, UserId),
    UNIQUE (ScheduleId, Address)
);

CREATE TABLE ScheduledReportSends (                       -- the send log and the stored copy: one row per report built. UNIQUE (ScheduleId, PeriodKey) is the claim that makes a scheduled send go out exactly once, across a restart or two hosts. The mail itself is EmailOutbox rows (EntityType 'ScheduledReportSend', EntityId = this Id); a PDF or CSV attachment is read from this row when the message is sent
    Id TEXT PRIMARY KEY,
    WorkspaceId TEXT NOT NULL DEFAULT 'default' REFERENCES Workspaces(Id),
    ScheduleId TEXT NOT NULL REFERENCES ScheduledReports(Id),
    PeriodKey TEXT NOT NULL CHECK (length(PeriodKey) BETWEEN 8 AND 80),   -- 'schedule:' and the UTC instant the schedule named; 'manual:' or 'test:' and the send's own Id
    Kind TEXT NOT NULL CHECK (Kind IN ('Schedule','Manual','Test')),   -- Test goes to one person only (the one who asked)
    Status TEXT NOT NULL CHECK (Status IN ('Pending','Queued','NoData','Failed')),   -- Pending = claimed, being built or waiting to be built again; Queued = the mail is in the outbox; NoData = the report had no rows so nothing was sent; Failed = given up (alerted)
    OwnerUserId TEXT NOT NULL REFERENCES Users(Id),       -- whose read access bounded the content
    RequestedByUserId TEXT REFERENCES Users(Id),          -- NULL on the schedule
    ReportKey TEXT NOT NULL CHECK (length(ReportKey) BETWEEN 1 AND 40),
    Format TEXT NOT NULL CHECK (Format IN ('Html','Pdf','Csv')),
    FiltersJson TEXT NOT NULL CHECK (json_valid(FiltersJson)),   -- the filters the report was built with
    RowCount INTEGER CHECK (RowCount IS NULL OR RowCount >= 0),   -- the rows the report held
    RecipientCount INTEGER CHECK (RecipientCount IS NULL OR RecipientCount >= 0),   -- how many copies were queued
    Subject TEXT CHECK (Subject IS NULL OR length(Subject) BETWEEN 1 AND 200),   -- the copy that was sent: the unsubscribe link is the one place a recipient's copy differs, and it is stored as a marker
    BodyText TEXT CHECK (BodyText IS NULL OR length(BodyText) BETWEEN 1 AND 20000),
    BodyHtml TEXT CHECK (BodyHtml IS NULL OR length(BodyHtml) BETWEEN 1 AND 40000),
    AttachmentName TEXT CHECK (AttachmentName IS NULL OR length(AttachmentName) BETWEEN 1 AND 120),
    AttachmentType TEXT CHECK (AttachmentType IS NULL OR length(AttachmentType) BETWEEN 1 AND 80),
    AttachmentBase64 TEXT CHECK (AttachmentBase64 IS NULL OR length(AttachmentBase64) BETWEEN 1 AND 14000000),   -- the file, base64 (the application's cap is lower: Notifications:ScheduledReports:MaxAttachmentBytes, at most 10 MB)
    AttachmentSha256 TEXT CHECK (AttachmentSha256 IS NULL OR (length(AttachmentSha256) = 64 AND AttachmentSha256 NOT GLOB '*[^0-9a-f]*')),
    AttachmentSize INTEGER CHECK (AttachmentSize IS NULL OR AttachmentSize BETWEEN 1 AND 10485760),
    BodyHash TEXT CHECK (BodyHash IS NULL OR (length(BodyHash) = 64 AND BodyHash NOT GLOB '*[^0-9a-f]*')),   -- SHA-256 of the subject, the text, the HTML and the attachment as stored
    AttemptCount INTEGER NOT NULL DEFAULT 0 CHECK (AttemptCount >= 0),
    NextAttemptAt TEXT,                                   -- while Pending: when it is built (again); a lease while one host is building it
    LastError TEXT CHECK (LastError IS NULL OR length(LastError) <= 500),
    CreatedAt TEXT NOT NULL,
    FinishedAt TEXT,
    Version INTEGER NOT NULL DEFAULT 1,
    UNIQUE (ScheduleId, PeriodKey),
    CHECK ((Status = 'Pending') = (NextAttemptAt IS NOT NULL)),
    CHECK ((Status = 'Pending') = (FinishedAt IS NULL)),
    CHECK ((AttachmentName IS NULL) = (AttachmentBase64 IS NULL) AND (AttachmentType IS NULL) = (AttachmentBase64 IS NULL) AND (AttachmentSha256 IS NULL) = (AttachmentBase64 IS NULL) AND (AttachmentSize IS NULL) = (AttachmentBase64 IS NULL)),
    CHECK (Status <> 'Queued' OR (BodyHash IS NOT NULL AND BodyText IS NOT NULL AND BodyHtml IS NOT NULL AND Subject IS NOT NULL AND RecipientCount IS NOT NULL AND RowCount IS NOT NULL))
);
-- <<< UPGRADE 025 TABLES <<<

-- EmailOutbox: the Category CHECK is widened, so the table is rebuilt. Same columns in the same order; rows are copied as they are.
CREATE TABLE EmailOutbox_upgrade (                                -- the outbox AND the send log: one row per message. At-least-once: Pending until the provider accepts it, retried with backoff, DeadLetter when the attempts are used up; a bounce or complaint turns a Sent row into Bounced
    Id TEXT PRIMARY KEY,
    WorkspaceId TEXT NOT NULL DEFAULT 'default' REFERENCES Workspaces(Id),
    UserId TEXT REFERENCES Users(Id),                     -- the person it is for; NULL for a test to an address typed by an administrator
    ToAddress TEXT NOT NULL COLLATE NOCASE CHECK (length(ToAddress) BETWEEN 3 AND 320 AND ToAddress GLOB '*@*' AND ToAddress NOT GLOB '*[ <>,;"]*'),
    Category TEXT NOT NULL CHECK (Category IN ('ApprovalRequested','DecisionMade','EscalationLevel1','EscalationLevel2','DailyDigest','Test','CabInvitation','ExecDigest','ScheduledReport')),   -- also the template: one template per category. UPGRADE 020 (REOS-178): CabInvitation. UPGRADE 023 (REOS-214): ExecDigest (the weekly executive digest; its body is built by the digest service, not a template). UPGRADE 025 (REOS-217): ScheduledReport (a report mailed on a schedule; its body is built by the scheduled report service, and a PDF or CSV attachment is read from the send's stored copy)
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

-- >>> UPGRADE 025 (REOS-217, D61): scheduled reports. TRIGGERS, in file order (SQLite fires same-event triggers newest-first, so the rule written last is the one reported first). >>>
-- The rules the service checks first and the triggers back up for any other writer (DbRule 422):
--   1  Nothing moves workspace; a recipient who is a person, and the owner, are members of the workspace; a recipient and a send belong to a schedule of their own workspace    2  A schedule is switched on only with someone to send it to, and its last recipient is not removed while it is on
--   3  A recipient keeps the person or address they were made for; a schedule keeps its report; a send keeps its schedule, period, kind and report    4  The stored copy of a send never changes once built    5  A completed schedule and a finished send never change state again
CREATE TRIGGER trg_Ws_ScheduledReports_Update BEFORE UPDATE OF WorkspaceId ON ScheduledReports WHEN NEW.WorkspaceId IS NOT OLD.WorkspaceId
BEGIN SELECT RAISE(ABORT, 'A row cannot move to another workspace'); END;
CREATE TRIGGER trg_Ws_ScheduledReportRecipients_Insert BEFORE INSERT ON ScheduledReportRecipients
BEGIN
    SELECT RAISE(ABORT, 'The recipient is not a member of this workspace')
     WHERE NEW.UserId IS NOT NULL AND NOT EXISTS (SELECT 1 FROM WorkspaceMembers m WHERE m.UserId = NEW.UserId AND m.WorkspaceId = NEW.WorkspaceId);
END;
CREATE TRIGGER trg_Ws_ScheduledReportRecipients_Update BEFORE UPDATE OF WorkspaceId ON ScheduledReportRecipients WHEN NEW.WorkspaceId IS NOT OLD.WorkspaceId
BEGIN SELECT RAISE(ABORT, 'A row cannot move to another workspace'); END;
CREATE TRIGGER trg_Ws_ScheduledReportSends_Update BEFORE UPDATE OF WorkspaceId ON ScheduledReportSends WHEN NEW.WorkspaceId IS NOT OLD.WorkspaceId
BEGIN SELECT RAISE(ABORT, 'A row cannot move to another workspace'); END;
CREATE TRIGGER trg_ScheduledReport_OwnerIsMember_Insert BEFORE INSERT ON ScheduledReports
BEGIN
    SELECT RAISE(ABORT, 'The owner of a scheduled report is not a member of this workspace')
     WHERE NOT EXISTS (SELECT 1 FROM WorkspaceMembers m WHERE m.UserId = NEW.OwnerUserId AND m.WorkspaceId = NEW.WorkspaceId);
END;
CREATE TRIGGER trg_ScheduledReport_OwnerIsMember_Update BEFORE UPDATE OF OwnerUserId ON ScheduledReports
BEGIN
    SELECT RAISE(ABORT, 'The owner of a scheduled report is not a member of this workspace')
     WHERE NOT EXISTS (SELECT 1 FROM WorkspaceMembers m WHERE m.UserId = NEW.OwnerUserId AND m.WorkspaceId = NEW.WorkspaceId);
END;
CREATE TRIGGER trg_ScheduledReport_RecipientSameWorkspace BEFORE INSERT ON ScheduledReportRecipients
BEGIN
    SELECT RAISE(ABORT, 'A recipient belongs to a schedule of the same workspace')
     WHERE NOT EXISTS (SELECT 1 FROM ScheduledReports s WHERE s.Id = NEW.ScheduleId AND s.WorkspaceId = NEW.WorkspaceId);
END;
CREATE TRIGGER trg_ScheduledReport_SendSameWorkspace BEFORE INSERT ON ScheduledReportSends
BEGIN
    SELECT RAISE(ABORT, 'A send belongs to a schedule of the same workspace')
     WHERE NOT EXISTS (SELECT 1 FROM ScheduledReports s WHERE s.Id = NEW.ScheduleId AND s.WorkspaceId = NEW.WorkspaceId);
END;
CREATE TRIGGER trg_ScheduledReport_NeedsRecipient_Insert BEFORE INSERT ON ScheduledReports WHEN NEW.Status = 'Active'
BEGIN SELECT RAISE(ABORT, 'A scheduled report needs at least one recipient before it is switched on'); END;
CREATE TRIGGER trg_ScheduledReport_NeedsRecipient_Update BEFORE UPDATE OF Status ON ScheduledReports WHEN NEW.Status = 'Active' AND OLD.Status <> 'Active'
BEGIN
    SELECT RAISE(ABORT, 'A scheduled report needs at least one recipient before it is switched on')
     WHERE NOT EXISTS (SELECT 1 FROM ScheduledReportRecipients r WHERE r.ScheduleId = NEW.Id AND r.UnsubscribedAt IS NULL);
END;
CREATE TRIGGER trg_ScheduledReport_KeepsLastRecipient BEFORE DELETE ON ScheduledReportRecipients WHEN OLD.UnsubscribedAt IS NULL
BEGIN
    SELECT RAISE(ABORT, 'The last recipient of a schedule that is on is not removed; pause the schedule first')
     WHERE EXISTS (SELECT 1 FROM ScheduledReports s WHERE s.Id = OLD.ScheduleId AND s.Status = 'Active')
       AND NOT EXISTS (SELECT 1 FROM ScheduledReportRecipients r WHERE r.ScheduleId = OLD.ScheduleId AND r.Id <> OLD.Id AND r.UnsubscribedAt IS NULL);
END;
CREATE TRIGGER trg_ScheduledReport_RecipientIdentityIsFixed BEFORE UPDATE OF ScheduleId, UserId, Address ON ScheduledReportRecipients WHEN NEW.ScheduleId IS NOT OLD.ScheduleId OR NEW.UserId IS NOT OLD.UserId OR NEW.Address IS NOT OLD.Address
BEGIN SELECT RAISE(ABORT, 'A recipient keeps their schedule, person or address; remove them and add the new one'); END;
CREATE TRIGGER trg_ScheduledReport_ReportIsFixed BEFORE UPDATE OF ReportKey ON ScheduledReports WHEN NEW.ReportKey IS NOT OLD.ReportKey
BEGIN SELECT RAISE(ABORT, 'A schedule keeps its report; make a new schedule for another report'); END;
CREATE TRIGGER trg_ScheduledReport_SendIdentityIsFixed BEFORE UPDATE OF ScheduleId, PeriodKey, Kind, ReportKey, Format, OwnerUserId, FiltersJson ON ScheduledReportSends
WHEN NEW.ScheduleId IS NOT OLD.ScheduleId OR NEW.PeriodKey IS NOT OLD.PeriodKey OR NEW.Kind IS NOT OLD.Kind OR NEW.ReportKey IS NOT OLD.ReportKey OR NEW.Format IS NOT OLD.Format OR NEW.OwnerUserId IS NOT OLD.OwnerUserId OR NEW.FiltersJson IS NOT OLD.FiltersJson
BEGIN SELECT RAISE(ABORT, 'A send keeps its schedule, its period, its kind, its report and its owner'); END;
CREATE TRIGGER trg_ScheduledReport_CopyIsFixed BEFORE UPDATE ON ScheduledReportSends
WHEN OLD.BodyHash IS NOT NULL AND (NEW.BodyHash IS NOT OLD.BodyHash OR NEW.BodyText IS NOT OLD.BodyText OR NEW.BodyHtml IS NOT OLD.BodyHtml OR NEW.Subject IS NOT OLD.Subject OR NEW.RowCount IS NOT OLD.RowCount
  OR NEW.AttachmentName IS NOT OLD.AttachmentName OR NEW.AttachmentType IS NOT OLD.AttachmentType OR NEW.AttachmentBase64 IS NOT OLD.AttachmentBase64 OR NEW.AttachmentSha256 IS NOT OLD.AttachmentSha256 OR NEW.AttachmentSize IS NOT OLD.AttachmentSize)
BEGIN SELECT RAISE(ABORT, 'The stored copy of a scheduled report does not change'); END;
CREATE TRIGGER trg_ScheduledReport_CompletedIsFinal BEFORE UPDATE OF Status ON ScheduledReports WHEN NEW.Status IS NOT OLD.Status AND OLD.Status = 'Completed'
BEGIN SELECT RAISE(ABORT, 'A completed schedule does not change state again'); END;
-- Written last, so a finished send reports this whatever else the update touched
CREATE TRIGGER trg_ScheduledReport_FinishedIsFinal BEFORE UPDATE OF Status ON ScheduledReportSends WHEN NEW.Status IS NOT OLD.Status AND OLD.Status IN ('Queued','NoData','Failed')
BEGIN SELECT RAISE(ABORT, 'A finished scheduled report send does not change state again'); END;
-- <<< UPGRADE 025 TRIGGERS <<<

-- >>> UPGRADE 025 (REOS-217, D61): scheduled reports. INDEXES. >>>
CREATE INDEX IX_ScheduledReports_Workspace ON ScheduledReports(WorkspaceId, Status);
CREATE INDEX IX_ScheduledReportSends_Due ON ScheduledReportSends(NextAttemptAt) WHERE Status = 'Pending';
CREATE INDEX IX_ScheduledReportSends_Schedule ON ScheduledReportSends(ScheduleId, CreatedAt);
-- <<< UPGRADE 025 INDEXES <<<

-- The app's startup migration must see the new migrations as applied.
DELETE FROM __EFMigrationsHistory WHERE MigrationId IN ('20261203021339_Schema', '20261203021350_Triggers');   -- CHAIN 2
INSERT INTO __EFMigrationsHistory (MigrationId, ProductVersion) VALUES   -- CHAIN 3
    ('20261203165627_Schema', '10.0.12'),
    ('20261203165638_Triggers', '10.0.12');

COMMIT;
PRAGMA foreign_keys=ON;
