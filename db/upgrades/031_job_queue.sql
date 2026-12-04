-- Upgrade 031 (REOS-201): the durable job queue (Jobs, JobSchedules).
-- From: migrations 20261204061411_Schema + 20261204061423_Triggers (after 029).
-- To:   migrations 20261204124751_Schema + 20261204124803_Triggers (the coordinator re-chains CHAIN 1/2/3 after whichever of 030 and 031 merges first).
-- Run with the app stopped and after a backup (docs/RUNBOOK_OPERATIONS.md section 8):  sqlite3 releaseos.db < db/upgrades/031_job_queue.sql
-- One transaction. Text below is verbatim from db/schema.sql (the three blocks delimited ">>> UPGRADE 031"):
--  * New tables: Jobs and JobSchedules. They start EMPTY: nothing is queued until a handler is switched to the queue (Jobs:Queue:* keys, docs/JOB_QUEUE.md), so nothing about the running app changes after the upgrade.
--  * New triggers: 5 (a job and a schedule never change tenant; a job never changes what it is; a finished job is never reopened; a dead letter is only requeued or discarded). New indexes: 5.
--    No existing table changes, so nothing is rebuilt and no existing trigger is dropped.
-- Written against the state after 029. The three places marked CHAIN 1-3 carry the previous pair as the guard and the regenerated pair as the result.

PRAGMA foreign_keys=OFF;
BEGIN IMMEDIATE;

-- Refuses to run twice or against the wrong database: the INSERT fails on the CHECK unless exactly the previous upgrade's migrations are recorded.
CREATE TEMP TABLE _upgrade_guard (ok INTEGER CHECK (ok = 1));
INSERT INTO _upgrade_guard SELECT (SELECT group_concat(MigrationId, ',') FROM (SELECT MigrationId FROM __EFMigrationsHistory ORDER BY MigrationId))
    = '20261204061411_Schema,20261204061423_Triggers';   -- CHAIN 1
DROP TABLE _upgrade_guard;

-- >>> UPGRADE 031 (REOS-201): durable job queue. TABLES. Delimited so a merge with another session's block is a paste. >>>
-- Background work as rows: a job is queued, claimed under a lease by one worker (a crashed worker's job is reclaimed once the lease runs out), retried with backoff, and dead-lettered when its attempts are used up
-- (a dead letter raises a SyncAlerts row and a live push, rule 8). A job belongs to a tenant (host-wide work belongs to the default tenant) and may name one of the tenant's workspaces. Times come from the injected TimeProvider (rule 4).
-- NO SECRET IS STORED HERE (rule 11): a payload names what to do (an id, a kind), never a credential or a ticket's or customer's text (D12).
CREATE TABLE Jobs (                                       -- the queue AND its history: one row per unit of background work
    Id TEXT PRIMARY KEY,
    Type TEXT NOT NULL CHECK (length(Type) BETWEEN 1 AND 80 AND Type NOT GLOB '*[^a-z0-9._-]*'),   -- which handler runs it: 'email.pass', 'export.render'
    Payload TEXT NOT NULL DEFAULT '{}' CHECK (json_valid(Payload) AND length(Payload) <= 20000),   -- what to do, as ids: never a secret
    IdempotencyKey TEXT CHECK (IdempotencyKey IS NULL OR length(IdempotencyKey) BETWEEN 1 AND 200),   -- one job per (tenant, type, key): a schedule's slot, an export's id. Enqueueing the same key again returns the first job
    Status TEXT NOT NULL DEFAULT 'Queued' CHECK (Status IN ('Queued','Running','Retrying','Done','DeadLetter','Discarded')),   -- Retrying = failed, waiting for its next try. DeadLetter = out of attempts, waiting for a person (requeue or discard)
    Priority INTEGER NOT NULL DEFAULT 0 CHECK (Priority BETWEEN -100 AND 100),   -- higher first, within a tenant's turn
    RunAt TEXT NOT NULL,                                  -- the earliest time a worker may claim it (the next try's time while Retrying)
    AttemptCount INTEGER NOT NULL DEFAULT 0 CHECK (AttemptCount >= 0),   -- tries started: a claim counts one, so a worker that dies mid-job has used one
    MaxAttempts INTEGER NOT NULL DEFAULT 5 CHECK (MaxAttempts BETWEEN 1 AND 50),
    LeaseOwner TEXT CHECK (LeaseOwner IS NULL OR length(LeaseOwner) BETWEEN 1 AND 100),   -- the worker (host and process) that holds it
    LeaseExpiresAt TEXT,                                  -- a Running job whose lease ends is taken back by the next worker that looks
    StartedAt TEXT,                                       -- when the latest try began
    FinishedAt TEXT,                                      -- when it became Done, DeadLetter or Discarded
    LastError TEXT CHECK (LastError IS NULL OR length(LastError) <= 500),   -- a short reason; never a credential
    NextRetryAfterSeconds INTEGER CHECK (NextRetryAfterSeconds IS NULL OR NextRetryAfterSeconds BETWEEN 0 AND 86400),   -- a Retry-After the last failure asked for (rate limits); it only lengthens the backoff
    CreatedAt TEXT NOT NULL,
    LastChangedByUserId TEXT REFERENCES Users(Id),        -- NULL = the system; a person who requeued or discarded it
    LastChangedAt TEXT,
    Version INTEGER NOT NULL DEFAULT 1,
    TenantId TEXT NOT NULL DEFAULT 'default' REFERENCES Tenants(Id),   -- UPGRADE 031 (REOS-201): the tenant that owns this row; host-wide jobs belong to the default tenant
    CHECK ((Status = 'Running') = (LeaseOwner IS NOT NULL)),
    CHECK ((Status = 'Running') = (LeaseExpiresAt IS NOT NULL)),
    CHECK ((Status IN ('Done','DeadLetter','Discarded')) = (FinishedAt IS NOT NULL)),
    CHECK (Status NOT IN ('Retrying','DeadLetter') OR LastError IS NOT NULL),
    CHECK (AttemptCount <= MaxAttempts)
);

CREATE TABLE JobSchedules (                               -- work that repeats: each interval's slot becomes ONE job, however many hosts are running (the slot's key is unique)
    Id TEXT PRIMARY KEY,
    Name TEXT NOT NULL CHECK (length(Name) BETWEEN 1 AND 100 AND Name NOT GLOB '*[^a-z0-9._:-]*'),   -- the schedule's own key, unique in its tenant: 'email.pass'
    Type TEXT NOT NULL CHECK (length(Type) BETWEEN 1 AND 80 AND Type NOT GLOB '*[^a-z0-9._-]*'),
    Payload TEXT NOT NULL DEFAULT '{}' CHECK (json_valid(Payload) AND length(Payload) <= 20000),
    IntervalSeconds INTEGER NOT NULL CHECK (IntervalSeconds BETWEEN 1 AND 604800),
    NextRunAt TEXT NOT NULL,                              -- the next slot. Moving it forward and queueing that slot's job is one transaction, so only one host wins a slot
    LastEnqueuedAt TEXT,
    Enabled INTEGER NOT NULL DEFAULT 1 CHECK (Enabled IN (0,1)),
    CreatedAt TEXT NOT NULL,
    Version INTEGER NOT NULL DEFAULT 1,
    TenantId TEXT NOT NULL DEFAULT 'default' REFERENCES Tenants(Id),   -- UPGRADE 031 (REOS-201): the tenant that owns this row
    UNIQUE (TenantId, Name)
);
-- <<< UPGRADE 031 TABLES <<<

-- >>> UPGRADE 031 (REOS-201): durable job queue. TRIGGERS, in file order (SQLite fires same-event triggers newest-first, so the rule written last is the one reported first). >>>
CREATE TRIGGER trg_Job_TenantFixed BEFORE UPDATE OF TenantId ON Jobs
WHEN NEW.TenantId <> OLD.TenantId
BEGIN SELECT RAISE(ABORT, 'A row cannot move to another tenant'); END;
CREATE TRIGGER trg_Job_WhatIsFixed BEFORE UPDATE OF Type, Payload, IdempotencyKey ON Jobs
WHEN NEW.Type <> OLD.Type OR NEW.Payload <> OLD.Payload OR NEW.IdempotencyKey IS NOT OLD.IdempotencyKey
BEGIN SELECT RAISE(ABORT, 'The type, payload and key of a job never change after it is queued'); END;
CREATE TRIGGER trg_Job_FinishedIsFinal BEFORE UPDATE OF Status ON Jobs
WHEN OLD.Status IN ('Done','Discarded') AND NEW.Status <> OLD.Status
BEGIN SELECT RAISE(ABORT, 'A finished job cannot be reopened: queue a new one'); END;
CREATE TRIGGER trg_Job_DeadLetterWaitsForAPerson BEFORE UPDATE OF Status ON Jobs
WHEN OLD.Status = 'DeadLetter' AND NEW.Status NOT IN ('DeadLetter','Queued','Discarded')
BEGIN SELECT RAISE(ABORT, 'A dead letter can only be requeued or discarded'); END;
CREATE TRIGGER trg_JobSchedule_TenantFixed BEFORE UPDATE OF TenantId ON JobSchedules
WHEN NEW.TenantId <> OLD.TenantId
BEGIN SELECT RAISE(ABORT, 'A row cannot move to another tenant'); END;
-- <<< UPGRADE 031 TRIGGERS <<<

-- >>> UPGRADE 031 (REOS-201): durable job queue. INDEXES. >>>
CREATE UNIQUE INDEX UX_Jobs_Idempotency ON Jobs(TenantId, Type, IdempotencyKey) WHERE IdempotencyKey IS NOT NULL;
CREATE INDEX IX_Jobs_Claim ON Jobs(RunAt, Priority) WHERE Status IN ('Queued','Retrying');
CREATE INDEX IX_Jobs_Lease ON Jobs(LeaseExpiresAt) WHERE Status = 'Running';
CREATE INDEX IX_Jobs_Tenant ON Jobs(TenantId, Status, Type);
CREATE INDEX IX_JobSchedules_Due ON JobSchedules(NextRunAt) WHERE Enabled = 1;
-- <<< UPGRADE 031 INDEXES <<<

-- The app's startup migration must see the new migrations as applied.
DELETE FROM __EFMigrationsHistory WHERE MigrationId IN ('20261204061411_Schema', '20261204061423_Triggers');   -- CHAIN 2
INSERT INTO __EFMigrationsHistory (MigrationId, ProductVersion) VALUES   -- CHAIN 3
    ('20261204124751_Schema', '10.0.12'),
    ('20261204124803_Triggers', '10.0.12');

COMMIT;
PRAGMA foreign_keys=ON;
PRAGMA foreign_key_check;
PRAGMA integrity_check;
