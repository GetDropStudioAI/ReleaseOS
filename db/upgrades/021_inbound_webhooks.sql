-- Upgrade 021 (REOS-166; D61): inbound webhooks (receiver endpoints per source, and the verified-delivery record, which is also the idempotency record and the dead-letter queue).
-- From: migrations 20261129161251_Schema + 20261129161302_Triggers (after 020).
-- To:   migrations 20261129191625_Schema + 20261129191647_Triggers.
-- Run with the app stopped and after a backup (docs/RUNBOOK_OPERATIONS.md section 8):  sqlite3 releaseos.db < db/upgrades/021_inbound_webhooks.sql
-- One transaction. Text below is verbatim from db/schema.sql (the three blocks delimited ">>> UPGRADE 021"):
--  * New tables: InboundWebhookEndpoints and InboundWebhookDeliveries. They start EMPTY: there is no endpoint until an administrator makes one, so nothing is accepted from any tool after the upgrade.
--    No secret is stored in them: an endpoint's signing secret lives in a Data Protection file under the credentials directory (CLAUDE.md rule 11).
--  * New triggers: 5 (workspace boundary, a delivery belongs to its endpoint's workspace, a received event's identity never changes, a processed delivery is final). New indexes: 3.
--    No existing table changes, so nothing is rebuilt and no existing trigger is dropped. The Webhook source and AuthFailed kind of SyncAlerts were already allowed.
--
-- Written against the state after 019. Upgrade 020 (REOS-178, CAB scheduling) is built in parallel and chains after 019 too: the coordinator re-chains this script after whichever merges second.
-- The three places marked CHAIN 1-3 carry the previous pair as the guard and the regenerated pair as the result.

PRAGMA foreign_keys=OFF;
BEGIN IMMEDIATE;

-- Refuses to run twice or against the wrong database: the INSERT fails on the CHECK unless exactly the previous upgrade's migrations are recorded.
CREATE TEMP TABLE _upgrade_guard (ok INTEGER CHECK (ok = 1));
INSERT INTO _upgrade_guard SELECT (SELECT group_concat(MigrationId, ',') FROM (SELECT MigrationId FROM __EFMigrationsHistory ORDER BY MigrationId))
    = '20261129161251_Schema,20261129161302_Triggers';   -- CHAIN 1
DROP TABLE _upgrade_guard;

-- >>> UPGRADE 021 (REOS-166, D61): inbound webhooks. TABLES. Delimited so a merge with another session's block is a paste. >>>
-- A CI/CD or source-control tool pushes signed events to a per-source receiver. The receiver verifies the signature (constant time) and a replay window, then maps the event onto the existing deployment ingest service: it never sets a status itself (rule 2).
-- No secret is stored in any of these tables: an endpoint's signing secret lives in a Data Protection file under the credentials directory (CLAUDE.md rule 11) and is shown once. A refused request (bad signature, stale timestamp) writes NO row here: it is counted on one deduplicated SyncAlerts row.
CREATE TABLE InboundWebhookEndpoints (                    -- one receiver address per source and workspace: POST /api/inbound/v1/{Id}. The Id is not a secret; the signing secret is, and it is not here
    Id TEXT PRIMARY KEY,
    WorkspaceId TEXT NOT NULL DEFAULT 'default' REFERENCES Workspaces(Id),
    Name TEXT NOT NULL CHECK (length(trim(Name)) BETWEEN 1 AND 100),
    Source TEXT NOT NULL CHECK (Source IN ('GitHub','Jenkins','ArgoCD','Generic')),   -- picks the signature scheme and the mapper: GitHub signs X-Hub-Signature-256, the others sign the X-ReleaseOS-* scheme of the outbound webhooks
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

CREATE TABLE InboundWebhookDeliveries (                   -- one row per VERIFIED event, keyed by the sender's own delivery id: the idempotency record and the dead-letter queue. Processed and Ignored are history; a DeadLetter keeps its body so it can be replayed
    Id TEXT PRIMARY KEY,
    EndpointId TEXT NOT NULL REFERENCES InboundWebhookEndpoints(Id) ON DELETE CASCADE,
    WorkspaceId TEXT NOT NULL DEFAULT 'default' REFERENCES Workspaces(Id),
    SenderDeliveryId TEXT NOT NULL CHECK (length(SenderDeliveryId) BETWEEN 1 AND 128 AND SenderDeliveryId NOT GLOB '*[^A-Za-z0-9._:@/=+-]*'),   -- X-GitHub-Delivery or X-ReleaseOS-Delivery
    EventType TEXT NOT NULL CHECK (length(EventType) BETWEEN 1 AND 100 AND EventType NOT GLOB '*[^A-Za-z0-9._:-]*'),
    BodySha256 TEXT NOT NULL CHECK (length(BodySha256) = 64 AND BodySha256 NOT GLOB '*[^0-9a-f]*'),   -- the same delivery id with another body is a conflict, not a repeat
    BodyBytes INTEGER NOT NULL CHECK (BodyBytes >= 0),
    PayloadJson TEXT CHECK (PayloadJson IS NULL OR length(PayloadJson) <= 1048576),   -- only while DeadLetter (a verified sender's body, never a secret); cleared when it is finally processed
    Status TEXT NOT NULL CHECK (Status IN ('Processed','Ignored','DeadLetter')),   -- Ignored = verified but an event the mapper has no use for (a ping, a push)
    Outcome TEXT CHECK (Outcome IS NULL OR length(Outcome) <= 200),   -- what it did, e.g. "Deployment gh-123: Created"
    ErrorGuard TEXT CHECK (ErrorGuard IS NULL OR length(ErrorGuard) <= 60),
    ErrorMessage TEXT CHECK (ErrorMessage IS NULL OR length(ErrorMessage) <= 500),
    AttemptCount INTEGER NOT NULL DEFAULT 1 CHECK (AttemptCount >= 1),
    DuplicateCount INTEGER NOT NULL DEFAULT 0 CHECK (DuplicateCount >= 0),   -- repeats of an already-handled delivery id: answered 200 and dropped
    ReceivedAt TEXT NOT NULL,
    ProcessedAt TEXT,
    Version INTEGER NOT NULL DEFAULT 1,
    UNIQUE (EndpointId, SenderDeliveryId),
    CHECK ((Status = 'DeadLetter') = (ErrorMessage IS NOT NULL)),
    CHECK ((Status = 'DeadLetter') = (ProcessedAt IS NULL)),
    CHECK (Status = 'DeadLetter' OR PayloadJson IS NULL)
);
-- <<< UPGRADE 021 TABLES <<<

-- >>> UPGRADE 021 (REOS-166, D61): inbound webhooks. TRIGGERS, in file order (SQLite fires same-event triggers newest-first, so the rule written last is the one reported first). >>>
--   1  Nothing moves workspace (an endpoint, a delivery, a delivery to another endpoint)    2  A delivery belongs to its endpoint's workspace
--   3  A received event's identity (delivery id, type, body hash) never changes    4  A Processed or Ignored delivery is final; a DeadLetter can still become Processed or Ignored (a retry or an administrator's replay)
CREATE TRIGGER trg_Ws_InboundWebhookEndpoints_Update BEFORE UPDATE OF WorkspaceId ON InboundWebhookEndpoints WHEN NEW.WorkspaceId IS NOT OLD.WorkspaceId
BEGIN SELECT RAISE(ABORT, 'A row cannot move to another workspace'); END;
CREATE TRIGGER trg_Ws_InboundWebhookDeliveries_Insert BEFORE INSERT ON InboundWebhookDeliveries
BEGIN
    SELECT RAISE(ABORT, 'The endpoint belongs to another workspace')
     WHERE EXISTS (SELECT 1 FROM InboundWebhookEndpoints x WHERE x.Id = NEW.EndpointId AND x.WorkspaceId IS NOT NEW.WorkspaceId);
END;
CREATE TRIGGER trg_Ws_InboundWebhookDeliveries_Update BEFORE UPDATE OF WorkspaceId, EndpointId ON InboundWebhookDeliveries WHEN NEW.WorkspaceId IS NOT OLD.WorkspaceId OR NEW.EndpointId IS NOT OLD.EndpointId
BEGIN SELECT RAISE(ABORT, 'A row cannot move to another workspace'); END;
CREATE TRIGGER trg_Inbound_EventIdentityIsFixed BEFORE UPDATE OF SenderDeliveryId, EventType, BodySha256, ReceivedAt ON InboundWebhookDeliveries
WHEN NEW.SenderDeliveryId IS NOT OLD.SenderDeliveryId OR NEW.EventType IS NOT OLD.EventType OR NEW.BodySha256 IS NOT OLD.BodySha256 OR NEW.ReceivedAt IS NOT OLD.ReceivedAt
BEGIN SELECT RAISE(ABORT, 'A received webhook event does not change; replay it to process it again'); END;
-- Written last, so a finished delivery reports this whatever else the update touched
CREATE TRIGGER trg_Inbound_FinishedDeliveryIsFinal BEFORE UPDATE OF Status ON InboundWebhookDeliveries
WHEN OLD.Status IN ('Processed','Ignored') AND NEW.Status IS NOT OLD.Status
BEGIN SELECT RAISE(ABORT, 'A processed webhook delivery does not change state again'); END;
-- <<< UPGRADE 021 TRIGGERS <<<

-- >>> UPGRADE 021 (REOS-166, D61): inbound webhooks. INDEXES. >>>
CREATE INDEX IX_InboundWebhookEndpoints_Workspace ON InboundWebhookEndpoints(WorkspaceId, Status);
CREATE INDEX IX_InboundWebhookDeliveries_Endpoint ON InboundWebhookDeliveries(EndpointId, ReceivedAt);
CREATE INDEX IX_InboundWebhookDeliveries_Workspace ON InboundWebhookDeliveries(WorkspaceId, Status, ReceivedAt);
-- <<< UPGRADE 021 INDEXES <<<

-- The app's startup migration must see the new migrations as applied.
DELETE FROM __EFMigrationsHistory WHERE MigrationId IN ('20261129161251_Schema', '20261129161302_Triggers');   -- CHAIN 2
INSERT INTO __EFMigrationsHistory (MigrationId, ProductVersion) VALUES   -- CHAIN 3
    ('20261129191625_Schema', '10.0.12'),
    ('20261129191647_Triggers', '10.0.12');

COMMIT;
PRAGMA foreign_keys=ON;
PRAGMA foreign_key_check;
PRAGMA integrity_check;
