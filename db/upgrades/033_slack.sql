-- Upgrade 033 (REOS-173): the Slack app (SlackConnections, SlackUserLinks, SlackMessages, SlackEvents).
-- From: migrations 20261204144818_Schema + 20261204144845_Triggers (after 031; the coordinator re-chains this script after 032 on merge: the three places marked CHAIN 1-3).
-- To:   migrations 20261204232740_Schema + 20261204232751_Triggers.
-- Run with the app stopped and after a backup (docs/RUNBOOK_OPERATIONS.md section 8):  sqlite3 releaseos.db < db/upgrades/033_slack.sql
-- One transaction. Text below is verbatim from db/schema.sql (the three blocks delimited ">>> UPGRADE 033"):
--  * New tables: SlackConnections, SlackUserLinks, SlackMessages, SlackEvents. They start EMPTY and a connection starts Disabled: nothing is sent to or answered for Slack until an administrator connects and enables one, so nothing about the running app changes after the upgrade.
--  * New triggers: 25 (nothing moves workspace or tenant; a disabled connector sends nothing; a sent message, a received event and a link's person are fixed; a revoked connection and link are final). New indexes: 5.
--    No existing table changes, so nothing is rebuilt and no existing trigger is dropped.
-- Written against the state after 031. The three places marked CHAIN 1-3 carry the previous pair as the guard and the regenerated pair as the result.

PRAGMA foreign_keys=OFF;
BEGIN IMMEDIATE;

-- Refuses to run twice or against the wrong database: the INSERT fails on the CHECK unless exactly the previous upgrade's migrations are recorded.
CREATE TEMP TABLE _upgrade_guard (ok INTEGER CHECK (ok = 1));
INSERT INTO _upgrade_guard SELECT (SELECT group_concat(MigrationId, ',') FROM (SELECT MigrationId FROM __EFMigrationsHistory ORDER BY MigrationId))
    = '20261204144818_Schema,20261204144845_Triggers';   -- CHAIN 1
DROP TABLE _upgrade_guard;

-- >>> UPGRADE 033 (REOS-173): Slack app. TABLES. Delimited so a merge with another session's block is a paste. >>>
-- Governance in chat without weakening the audit trail: a workspace connects ONE Slack workspace (its own Slack app: bot token and signing secret), announcements and status posts go out through the durable job queue after a person confirmed the channel,
-- and an Approve or Reject button is never a status write: it calls the same domain service as the web app as the ReleaseOS person the Slack user maps to (by verified email), and the chat message is never the record.
-- NO SECRET IS STORED HERE (CLAUDE.md rule 11): the bot token and the signing secret live in the per-tenant secret store (REOS-202) as an envelope file named slack:{connection id}; nothing here is a credential.
-- Opt-in: a connection starts Disabled and a Disabled or Revoked connection sends nothing (a database rule refuses to queue a message for it) and answers no event, command or button.
CREATE TABLE SlackConnections (                           -- one Slack workspace connected to one ReleaseOS workspace; Revoked is history (messages and decisions were recorded against it)
    Id TEXT PRIMARY KEY,                                  -- not a secret: it is in the three request URLs Slack is given (/api/slack/v1/{Id}/events, /commands, /interactions)
    WorkspaceId TEXT NOT NULL DEFAULT 'default' REFERENCES Workspaces(Id),
    SlackTeamId TEXT NOT NULL CHECK (length(SlackTeamId) BETWEEN 2 AND 32 AND SlackTeamId GLOB 'T*' AND SlackTeamId NOT GLOB '*[^A-Z0-9]*'),   -- Slack's id of the workspace, from auth.test when the credentials were saved
    SlackTeamName TEXT NOT NULL CHECK (length(trim(SlackTeamName)) BETWEEN 1 AND 100),
    BotUserId TEXT CHECK (BotUserId IS NULL OR (length(BotUserId) BETWEEN 2 AND 32 AND BotUserId GLOB '[UW]*' AND BotUserId NOT GLOB '*[^A-Z0-9]*')),   -- the bot's own user, from auth.test; NULL until the credentials were verified
    Status TEXT NOT NULL DEFAULT 'Disabled' CHECK (Status IN ('Disabled','Active','Revoked')),   -- Disabled: nothing is sent or answered. Active: verified credentials. Revoked: final
    AnnouncementChannelId TEXT CHECK (AnnouncementChannelId IS NULL OR (length(AnnouncementChannelId) BETWEEN 2 AND 32 AND AnnouncementChannelId GLOB '[CG]*' AND AnnouncementChannelId NOT GLOB '*[^A-Z0-9]*')),
    AnnouncementChannelName TEXT CHECK (AnnouncementChannelName IS NULL OR length(trim(AnnouncementChannelName)) BETWEEN 1 AND 100),   -- what the confirmation dialog shows; Slack's id is what is posted to
    StatusChannelId TEXT CHECK (StatusChannelId IS NULL OR (length(StatusChannelId) BETWEEN 2 AND 32 AND StatusChannelId GLOB '[CG]*' AND StatusChannelId NOT GLOB '*[^A-Z0-9]*')),
    StatusChannelName TEXT CHECK (StatusChannelName IS NULL OR length(trim(StatusChannelName)) BETWEEN 1 AND 100),
    CredentialVersion INTEGER NOT NULL DEFAULT 1 CHECK (CredentialVersion >= 1),   -- +1 each time the token and signing secret are replaced
    CredentialsSetAt TEXT,
    LastReceivedAt TEXT,                                  -- heartbeat of the receiver (no Version bump, no audit row)
    LastSentAt TEXT,
    CreatedByUserId TEXT NOT NULL REFERENCES Users(Id),
    CreatedAt TEXT NOT NULL,
    LastChangedByUserId TEXT REFERENCES Users(Id),
    LastChangedAt TEXT,
    Version INTEGER NOT NULL DEFAULT 1,
    TenantId TEXT NOT NULL DEFAULT 'default' REFERENCES Tenants(Id),   -- UPGRADE 033 (REOS-173): the tenant that owns this row
    CHECK ((AnnouncementChannelId IS NULL) = (AnnouncementChannelName IS NULL)),
    CHECK ((StatusChannelId IS NULL) = (StatusChannelName IS NULL)),
    CHECK (Status <> 'Active' OR (BotUserId IS NOT NULL AND CredentialsSetAt IS NOT NULL))
);

CREATE TABLE SlackUserLinks (                             -- which ReleaseOS person a Slack user is, matched by the Slack profile's email against the person's email. Unmapped means refused: nothing changes
    Id TEXT PRIMARY KEY,
    WorkspaceId TEXT NOT NULL DEFAULT 'default' REFERENCES Workspaces(Id),
    ConnectionId TEXT NOT NULL REFERENCES SlackConnections(Id),
    SlackUserId TEXT NOT NULL CHECK (length(SlackUserId) BETWEEN 2 AND 32 AND SlackUserId GLOB '[UW]*' AND SlackUserId NOT GLOB '*[^A-Z0-9]*'),
    UserId TEXT NOT NULL REFERENCES Users(Id),
    VerifiedEmail TEXT NOT NULL CHECK (length(VerifiedEmail) BETWEEN 3 AND 254 AND VerifiedEmail = lower(VerifiedEmail)),   -- the email Slack reported when the link was made; kept as evidence
    Status TEXT NOT NULL DEFAULT 'Active' CHECK (Status IN ('Active','Revoked')),
    LinkedAt TEXT NOT NULL,
    RevokedAt TEXT,
    RevokedByUserId TEXT REFERENCES Users(Id),
    LastUsedAt TEXT,
    LastChangedByUserId TEXT REFERENCES Users(Id),
    LastChangedAt TEXT,
    Version INTEGER NOT NULL DEFAULT 1,
    TenantId TEXT NOT NULL DEFAULT 'default' REFERENCES Tenants(Id),   -- UPGRADE 033 (REOS-173): the tenant that owns this row
    CHECK ((Status = 'Revoked') = (RevokedAt IS NOT NULL))
);

CREATE TABLE SlackMessages (                              -- one row per message ReleaseOS asked Slack to post: the outbox and its log. Sent through the job queue (slack.send); the Slack message is never the record of a decision
    Id TEXT PRIMARY KEY,
    WorkspaceId TEXT NOT NULL DEFAULT 'default' REFERENCES Workspaces(Id),
    ConnectionId TEXT NOT NULL REFERENCES SlackConnections(Id),
    Kind TEXT NOT NULL CHECK (Kind IN ('Announcement','Status','ApprovalPrompt')),   -- ApprovalPrompt carries Approve / Request changes buttons for the subject
    ChannelId TEXT NOT NULL CHECK (length(ChannelId) BETWEEN 2 AND 32 AND ChannelId GLOB '[CG]*' AND ChannelId NOT GLOB '*[^A-Z0-9]*'),
    ChannelName TEXT NOT NULL CHECK (length(trim(ChannelName)) BETWEEN 1 AND 100),   -- the channel the person confirmed
    SubjectType TEXT CHECK (SubjectType IS NULL OR SubjectType IN ('Release','Approval','ChangeRequest')),
    SubjectId TEXT CHECK (SubjectId IS NULL OR length(SubjectId) BETWEEN 1 AND 64),   -- a plain id, no foreign key (the subject may be archived; the message stays as history)
    Text TEXT NOT NULL CHECK (length(trim(Text)) BETWEEN 1 AND 3000),
    Status TEXT NOT NULL DEFAULT 'Queued' CHECK (Status IN ('Queued','Sent','Failed')),
    SlackTs TEXT CHECK (SlackTs IS NULL OR length(SlackTs) BETWEEN 3 AND 40),   -- Slack's message timestamp: its id in the channel
    AttemptCount INTEGER NOT NULL DEFAULT 0 CHECK (AttemptCount >= 0),
    LastError TEXT CHECK (LastError IS NULL OR length(LastError) <= 500),   -- a short reason; never a token
    CreatedByUserId TEXT NOT NULL REFERENCES Users(Id),
    CreatedAt TEXT NOT NULL,
    SentAt TEXT,
    LastChangedByUserId TEXT REFERENCES Users(Id),
    LastChangedAt TEXT,
    Version INTEGER NOT NULL DEFAULT 1,
    TenantId TEXT NOT NULL DEFAULT 'default' REFERENCES Tenants(Id),   -- UPGRADE 033 (REOS-173): the tenant that owns this row
    CHECK ((Status = 'Sent') = (SlackTs IS NOT NULL)),
    CHECK ((Status = 'Sent') = (SentAt IS NOT NULL)),
    CHECK (Status <> 'Failed' OR LastError IS NOT NULL),
    CHECK ((SubjectType IS NULL) = (SubjectId IS NULL)),
    CHECK (Kind <> 'ApprovalPrompt' OR coalesce(SubjectType, '') IN ('Approval','ChangeRequest'))
);

CREATE TABLE SlackEvents (                                -- one row per VERIFIED request from Slack (event, slash command, button or form), keyed by Slack's own id: the idempotency record (Slack retries events) and the record of who asked for what
    Id TEXT PRIMARY KEY,
    WorkspaceId TEXT NOT NULL DEFAULT 'default' REFERENCES Workspaces(Id),
    ConnectionId TEXT NOT NULL REFERENCES SlackConnections(Id) ON DELETE CASCADE,
    EventKey TEXT NOT NULL CHECK (length(EventKey) BETWEEN 1 AND 128 AND EventKey NOT GLOB '*[^A-Za-z0-9._:-]*'),   -- event_id of an event, trigger_id of a command or interaction
    Kind TEXT NOT NULL CHECK (Kind IN ('Event','Command','Interaction')),
    ActionId TEXT CHECK (ActionId IS NULL OR length(ActionId) BETWEEN 1 AND 100),   -- the button or command: reos.approval.approve, status
    SlackUserId TEXT CHECK (SlackUserId IS NULL OR (length(SlackUserId) BETWEEN 2 AND 32 AND SlackUserId NOT GLOB '*[^A-Z0-9]*')),
    BodySha256 TEXT NOT NULL CHECK (length(BodySha256) = 64 AND BodySha256 NOT GLOB '*[^0-9a-f]*'),   -- the same key with another body is a conflict, not a repeat
    Status TEXT NOT NULL CHECK (Status IN ('Processed','Refused','Ignored')),   -- Refused: unmapped or unauthorised person, or a rule said no. Ignored: an event ReleaseOS has no use for
    Outcome TEXT CHECK (Outcome IS NULL OR length(Outcome) <= 300),   -- what it did or the readable reason it was refused
    RefusalGuard TEXT CHECK (RefusalGuard IS NULL OR length(RefusalGuard) <= 60),
    RunAsUserId TEXT REFERENCES Users(Id),                -- the ReleaseOS person the action ran as; NULL when nobody could be mapped
    DuplicateCount INTEGER NOT NULL DEFAULT 0 CHECK (DuplicateCount >= 0),   -- repeats answered 200 and dropped
    ReceivedAt TEXT NOT NULL,
    Version INTEGER NOT NULL DEFAULT 1,
    TenantId TEXT NOT NULL DEFAULT 'default' REFERENCES Tenants(Id),   -- UPGRADE 033 (REOS-173): the tenant that owns this row
    UNIQUE (ConnectionId, EventKey),
    CHECK ((Status = 'Refused') = (RefusalGuard IS NOT NULL))
);
-- <<< UPGRADE 033 TABLES <<<

-- >>> UPGRADE 033 (REOS-173): Slack app. TRIGGERS, in file order (SQLite fires same-event triggers newest-first, so the rule written last is the one reported first). >>>
--   1  Nothing moves workspace (a connection, a link, a message, an event, and what they belong to)    2  A link, a message and an event belong to their connection's workspace
--   3  The Slack workspace of a connection never changes and a Revoked connection is final    4  A message is queued only for an Active connection (a disabled connector sends nothing), what it says never changes, a Sent one is final
--   5  A link's person is fixed, a Revoked link is final, and the person is of the connection's tenant    6  An event's identity never changes, nor does its outcome    7  Tenant rules last, so they are reported first
CREATE TRIGGER trg_Ws_SlackConnections_Update BEFORE UPDATE OF WorkspaceId ON SlackConnections WHEN NEW.WorkspaceId IS NOT OLD.WorkspaceId
BEGIN SELECT RAISE(ABORT, 'A row cannot move to another workspace'); END;
CREATE TRIGGER trg_Ws_SlackUserLinks_Insert BEFORE INSERT ON SlackUserLinks
BEGIN
    SELECT RAISE(ABORT, 'The Slack connection belongs to another workspace')
     WHERE EXISTS (SELECT 1 FROM SlackConnections c WHERE c.Id = NEW.ConnectionId AND c.WorkspaceId IS NOT NEW.WorkspaceId);
END;
CREATE TRIGGER trg_Ws_SlackUserLinks_Update BEFORE UPDATE OF WorkspaceId, ConnectionId ON SlackUserLinks WHEN NEW.WorkspaceId IS NOT OLD.WorkspaceId OR NEW.ConnectionId IS NOT OLD.ConnectionId
BEGIN SELECT RAISE(ABORT, 'A row cannot move to another workspace'); END;
CREATE TRIGGER trg_Ws_SlackMessages_Insert BEFORE INSERT ON SlackMessages
BEGIN
    SELECT RAISE(ABORT, 'The Slack connection belongs to another workspace')
     WHERE EXISTS (SELECT 1 FROM SlackConnections c WHERE c.Id = NEW.ConnectionId AND c.WorkspaceId IS NOT NEW.WorkspaceId);
END;
CREATE TRIGGER trg_Ws_SlackMessages_Update BEFORE UPDATE OF WorkspaceId, ConnectionId ON SlackMessages WHEN NEW.WorkspaceId IS NOT OLD.WorkspaceId OR NEW.ConnectionId IS NOT OLD.ConnectionId
BEGIN SELECT RAISE(ABORT, 'A row cannot move to another workspace'); END;
CREATE TRIGGER trg_Ws_SlackEvents_Insert BEFORE INSERT ON SlackEvents
BEGIN
    SELECT RAISE(ABORT, 'The Slack connection belongs to another workspace')
     WHERE EXISTS (SELECT 1 FROM SlackConnections c WHERE c.Id = NEW.ConnectionId AND c.WorkspaceId IS NOT NEW.WorkspaceId);
END;
CREATE TRIGGER trg_Ws_SlackEvents_Update BEFORE UPDATE OF WorkspaceId, ConnectionId ON SlackEvents WHEN NEW.WorkspaceId IS NOT OLD.WorkspaceId OR NEW.ConnectionId IS NOT OLD.ConnectionId
BEGIN SELECT RAISE(ABORT, 'A row cannot move to another workspace'); END;
CREATE TRIGGER trg_Slack_TeamIsFixed BEFORE UPDATE OF SlackTeamId ON SlackConnections WHEN NEW.SlackTeamId <> OLD.SlackTeamId
BEGIN SELECT RAISE(ABORT, 'A connection keeps its Slack workspace: connect the other one as a new connection'); END;
CREATE TRIGGER trg_Slack_RevokedIsFinal BEFORE UPDATE OF Status ON SlackConnections WHEN OLD.Status = 'Revoked' AND NEW.Status <> 'Revoked'
BEGIN SELECT RAISE(ABORT, 'A revoked Slack connection is final: connect again as a new connection'); END;
CREATE TRIGGER trg_Slack_SendNeedsActiveConnection BEFORE INSERT ON SlackMessages
BEGIN
    SELECT RAISE(ABORT, 'A Slack connection that is not active sends nothing')
     WHERE EXISTS (SELECT 1 FROM SlackConnections c WHERE c.Id = NEW.ConnectionId AND c.Status <> 'Active');
END;
CREATE TRIGGER trg_Slack_MessageIdentityIsFixed BEFORE UPDATE OF Kind, ChannelId, ChannelName, Text, SubjectType, SubjectId, CreatedAt ON SlackMessages
WHEN NEW.Kind <> OLD.Kind OR NEW.ChannelId <> OLD.ChannelId OR NEW.ChannelName <> OLD.ChannelName OR NEW.Text <> OLD.Text OR NEW.SubjectType IS NOT OLD.SubjectType OR NEW.SubjectId IS NOT OLD.SubjectId OR NEW.CreatedAt <> OLD.CreatedAt
BEGIN SELECT RAISE(ABORT, 'What a Slack message says and where it goes never change after it is queued'); END;
CREATE TRIGGER trg_Slack_MessageSentIsFinal BEFORE UPDATE OF Status, SlackTs, SentAt ON SlackMessages
WHEN OLD.Status = 'Sent' AND (NEW.Status <> OLD.Status OR NEW.SlackTs IS NOT OLD.SlackTs OR NEW.SentAt IS NOT OLD.SentAt)
BEGIN SELECT RAISE(ABORT, 'A sent Slack message is final'); END;
CREATE TRIGGER trg_Slack_LinkIdentityIsFixed BEFORE UPDATE OF SlackUserId, UserId, VerifiedEmail, LinkedAt ON SlackUserLinks
WHEN NEW.SlackUserId <> OLD.SlackUserId OR NEW.UserId <> OLD.UserId OR NEW.VerifiedEmail <> OLD.VerifiedEmail OR NEW.LinkedAt <> OLD.LinkedAt
BEGIN SELECT RAISE(ABORT, 'A Slack link keeps its Slack user and its person: revoke it and link again'); END;
CREATE TRIGGER trg_Slack_LinkRevokedIsFinal BEFORE UPDATE OF Status ON SlackUserLinks WHEN OLD.Status = 'Revoked' AND NEW.Status <> 'Revoked'
BEGIN SELECT RAISE(ABORT, 'A revoked Slack link is final: link the person again'); END;
CREATE TRIGGER trg_Slack_LinkPersonIsOfTheTenant BEFORE INSERT ON SlackUserLinks
WHEN EXISTS (SELECT 1 FROM Users u WHERE u.Id = NEW.UserId AND u.TenantId IS NOT NEW.TenantId)
BEGIN SELECT RAISE(ABORT, 'A Slack link names a person of the connection''s own tenant'); END;
CREATE TRIGGER trg_Slack_EventIdentityIsFixed BEFORE UPDATE OF EventKey, Kind, BodySha256, ReceivedAt, SlackUserId, ActionId ON SlackEvents
WHEN NEW.EventKey <> OLD.EventKey OR NEW.Kind <> OLD.Kind OR NEW.BodySha256 <> OLD.BodySha256 OR NEW.ReceivedAt <> OLD.ReceivedAt OR NEW.SlackUserId IS NOT OLD.SlackUserId OR NEW.ActionId IS NOT OLD.ActionId
BEGIN SELECT RAISE(ABORT, 'A received Slack event never changes who sent it, what it was or its body'); END;
CREATE TRIGGER trg_Slack_EventOutcomeIsFinal BEFORE UPDATE OF Status, Outcome, RefusalGuard, RunAsUserId ON SlackEvents
WHEN NEW.Status <> OLD.Status OR NEW.Outcome IS NOT OLD.Outcome OR NEW.RefusalGuard IS NOT OLD.RefusalGuard OR NEW.RunAsUserId IS NOT OLD.RunAsUserId
BEGIN SELECT RAISE(ABORT, 'The outcome of a Slack event is recorded once and never changes'); END;
CREATE TRIGGER trg_Tn_SlackConnections_Insert BEFORE INSERT ON SlackConnections
WHEN NEW.WorkspaceId IS NOT NULL AND EXISTS (SELECT 1 FROM Workspaces w WHERE w.Id = NEW.WorkspaceId AND w.TenantId IS NOT NEW.TenantId)
BEGIN SELECT RAISE(ABORT, 'A row must belong to the tenant of its workspace'); END;
CREATE TRIGGER trg_Tn_SlackConnections_Update BEFORE UPDATE OF TenantId ON SlackConnections WHEN NEW.TenantId IS NOT OLD.TenantId
BEGIN SELECT RAISE(ABORT, 'A row cannot move to another tenant'); END;
CREATE TRIGGER trg_Tn_SlackUserLinks_Insert BEFORE INSERT ON SlackUserLinks
WHEN NEW.WorkspaceId IS NOT NULL AND EXISTS (SELECT 1 FROM Workspaces w WHERE w.Id = NEW.WorkspaceId AND w.TenantId IS NOT NEW.TenantId)
BEGIN SELECT RAISE(ABORT, 'A row must belong to the tenant of its workspace'); END;
CREATE TRIGGER trg_Tn_SlackUserLinks_Update BEFORE UPDATE OF TenantId ON SlackUserLinks WHEN NEW.TenantId IS NOT OLD.TenantId
BEGIN SELECT RAISE(ABORT, 'A row cannot move to another tenant'); END;
CREATE TRIGGER trg_Tn_SlackMessages_Insert BEFORE INSERT ON SlackMessages
WHEN NEW.WorkspaceId IS NOT NULL AND EXISTS (SELECT 1 FROM Workspaces w WHERE w.Id = NEW.WorkspaceId AND w.TenantId IS NOT NEW.TenantId)
BEGIN SELECT RAISE(ABORT, 'A row must belong to the tenant of its workspace'); END;
CREATE TRIGGER trg_Tn_SlackMessages_Update BEFORE UPDATE OF TenantId ON SlackMessages WHEN NEW.TenantId IS NOT OLD.TenantId
BEGIN SELECT RAISE(ABORT, 'A row cannot move to another tenant'); END;
CREATE TRIGGER trg_Tn_SlackEvents_Insert BEFORE INSERT ON SlackEvents
WHEN NEW.WorkspaceId IS NOT NULL AND EXISTS (SELECT 1 FROM Workspaces w WHERE w.Id = NEW.WorkspaceId AND w.TenantId IS NOT NEW.TenantId)
BEGIN SELECT RAISE(ABORT, 'A row must belong to the tenant of its workspace'); END;
CREATE TRIGGER trg_Tn_SlackEvents_Update BEFORE UPDATE OF TenantId ON SlackEvents WHEN NEW.TenantId IS NOT OLD.TenantId
BEGIN SELECT RAISE(ABORT, 'A row cannot move to another tenant'); END;
-- <<< UPGRADE 033 TRIGGERS <<<

-- >>> UPGRADE 033 (REOS-173): Slack app. INDEXES. >>>
CREATE UNIQUE INDEX UX_SlackConnections_Team ON SlackConnections(SlackTeamId) WHERE Status <> 'Revoked';
CREATE UNIQUE INDEX UX_SlackConnections_Workspace ON SlackConnections(WorkspaceId) WHERE Status <> 'Revoked';
CREATE UNIQUE INDEX UX_SlackUserLinks_Active ON SlackUserLinks(ConnectionId, SlackUserId) WHERE Status = 'Active';
CREATE INDEX IX_SlackMessages_Connection ON SlackMessages(ConnectionId, Status, CreatedAt);
CREATE INDEX IX_SlackEvents_Connection ON SlackEvents(ConnectionId, ReceivedAt);
-- <<< UPGRADE 033 INDEXES <<<

-- The app's startup migration must see the new migrations as applied.
DELETE FROM __EFMigrationsHistory WHERE MigrationId IN ('20261204144818_Schema', '20261204144845_Triggers');   -- CHAIN 2
INSERT INTO __EFMigrationsHistory (MigrationId, ProductVersion) VALUES   -- CHAIN 3
    ('20261204232740_Schema', '10.0.12'),
    ('20261204232751_Triggers', '10.0.12');

COMMIT;
PRAGMA foreign_keys=ON;
PRAGMA foreign_key_check;
PRAGMA integrity_check;
