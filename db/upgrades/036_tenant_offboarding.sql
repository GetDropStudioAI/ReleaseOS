-- Upgrade 036 (REOS-205): tenant export, deletion and offboarding (TenantOffboardings, OffboardingChecklistItems, TenantExports, TenantLegalHolds, TenantDeletionCertificates).
-- From: migrations 20261213213457_Schema + 20261213213523_Triggers (after 035).
-- To:   migrations 20261214015211_Schema + 20261214015235_Triggers.
-- Run with the app stopped and after a backup (docs/RUNBOOK_OPERATIONS.md section 8):  sqlite3 releaseos.db < db/upgrades/036_tenant_offboarding.sql
-- One transaction. Text below is verbatim from db/schema.sql (the three blocks delimited ">>> UPGRADE 036"):
--  * New tables: TenantOffboardings, OffboardingChecklistItems, TenantExports, TenantLegalHolds, TenantDeletionCertificates. They start EMPTY: no tenant is offboarding, nothing is on hold, no export exists.
--  * New triggers: 34 (an offboarding never skips its recorded request; deletion only after the retention period and never under a legal hold; the audit data is kept until its retention ends; a recorded request never changes; finished exports, holds and checklist steps are final; a certificate exists only for a deleted offboarding and never changes; nothing is deleted; tenant rules). New indexes: 5.
--    No existing table changes, so nothing is rebuilt and no existing trigger is dropped.
-- Written against the state after 035. The three places marked CHAIN 1-3 carry the previous pair as the guard and the regenerated pair as the result.

PRAGMA foreign_keys=OFF;
BEGIN IMMEDIATE;

-- Refuses to run twice or against the wrong database: the INSERT fails on the CHECK unless exactly the previous upgrade's migrations are recorded.
CREATE TEMP TABLE _upgrade_guard (ok INTEGER CHECK (ok = 1));
INSERT INTO _upgrade_guard SELECT (SELECT group_concat(MigrationId, ',') FROM (SELECT MigrationId FROM __EFMigrationsHistory ORDER BY MigrationId))
    = '20261213213457_Schema,20261213213523_Triggers';   -- CHAIN 1
DROP TABLE _upgrade_guard;

-- >>> UPGRADE 036 (REOS-205): tenant export, deletion and offboarding. TABLES. Delimited so a merge with another session's block is a paste. >>>
-- A customer who leaves takes their data and can prove it is gone (GDPR Art. 17 and 20, EU Data Act switching). One OFFBOARDING per tenant at a time: it opens, the tenant exports (TenantExports: a job on the durable queue, data files
-- plus evidence packs with a manifest and checksums), a person RECORDS a deletion request (typed confirmation, a retention period before it may run), the deletion job runs only when that period has passed and no legal hold applies,
-- and a DELETION CERTIFICATE is issued. These five tables are the RECORD of that: they belong to the tenant (TenantId, no WorkspaceId) and SURVIVE the deletion on purpose, so none of them has a foreign key to a person or
-- a workspace (the person and the workspace go when the tenant's data goes; the audit log keeps the same ids without a key, like AuditEvents.ActorUserId). Audit data is kept for the retention policy (Retention:AuditYears, 7 where required)
-- and is purged only after that and only when no legal hold applies. Retention periods and the backup window are CONFIGURATION (Offboarding:*, docs/OFFBOARDING.md), snapshotted onto the row when it opens.
CREATE TABLE TenantOffboardings (                         -- at most one live (Open or DeletionRequested) per tenant; Deleted and Canceled are final
    Id TEXT PRIMARY KEY,
    Status TEXT NOT NULL DEFAULT 'Open' CHECK (Status IN ('Open','DeletionRequested','Deleted','Canceled')),   -- Open: the checklist is being worked. DeletionRequested: recorded, waiting for DeleteNotBefore. Deleted: live data purged, certificate issued
    Reason TEXT CHECK (Reason IS NULL OR length(Reason) <= 500),
    Region TEXT NOT NULL CHECK (length(Region) BETWEEN 1 AND 40 AND Region NOT GLOB '*[^a-z0-9-]*'),   -- the tenant's region when it opened (REOS-204): the export, its files and the backups stay inside it
    RetentionDays INTEGER NOT NULL CHECK (RetentionDays BETWEEN 0 AND 3650),   -- Offboarding:RetentionDays when it opened: days between the recorded request and the earliest deletion (a cooling-off period)
    BackupWindowDays INTEGER NOT NULL CHECK (BackupWindowDays BETWEEN 1 AND 3650),   -- Offboarding:BackupWindowDays: backups made before the deletion age out within this many days of it
    AuditRetentionYears INTEGER NOT NULL CHECK (AuditRetentionYears BETWEEN 0 AND 50),   -- Retention:AuditYears: how long the tenant's audit rows are kept after the deletion
    ExportWaived INTEGER NOT NULL DEFAULT 0 CHECK (ExportWaived IN (0,1)),   -- the requester confirmed they want no export (recorded with the request)
    RequestedByUserId TEXT NOT NULL,                      -- no foreign key: the person goes when the tenant's data goes
    RequestedAt TEXT NOT NULL,
    DeletionRequestedByUserId TEXT,
    DeletionRequestedAt TEXT,
    DeletionConfirmation TEXT CHECK (DeletionConfirmation IS NULL OR length(DeletionConfirmation) BETWEEN 1 AND 100),   -- what the requester typed to confirm (the tenant's slug)
    DeleteNotBefore TEXT,                                 -- DeletionRequestedAt + RetentionDays: the earliest the purge may run. Never changes once recorded
    DeletedAt TEXT,
    BackupsExpireAt TEXT,                                 -- DeletedAt + BackupWindowDays: by then no backup older than the deletion remains (checked, and alerted when one does)
    AuditRetainUntil TEXT,                                -- DeletedAt + AuditRetentionYears: the tenant's audit rows are kept until then (and past it under a legal hold)
    AuditPurgedAt TEXT,
    CanceledAt TEXT,
    CanceledByUserId TEXT,
    LastChangedByUserId TEXT,
    LastChangedAt TEXT,
    Version INTEGER NOT NULL DEFAULT 1,
    TenantId TEXT NOT NULL REFERENCES Tenants(Id),        -- UPGRADE 036 (REOS-205): the tenant that owns this row; no default: an offboarding names its tenant
    CHECK (Status NOT IN ('DeletionRequested','Deleted') OR (DeletionRequestedAt IS NOT NULL AND DeletionRequestedByUserId IS NOT NULL AND DeletionConfirmation IS NOT NULL AND DeleteNotBefore IS NOT NULL)),
    CHECK ((Status = 'Deleted') = (DeletedAt IS NOT NULL)),
    CHECK (Status <> 'Deleted' OR (BackupsExpireAt IS NOT NULL AND AuditRetainUntil IS NOT NULL)),
    CHECK ((Status = 'Canceled') = (CanceledAt IS NOT NULL)),
    CHECK (AuditPurgedAt IS NULL OR Status = 'Deleted')
);

CREATE TABLE OffboardingChecklistItems (                  -- the offboarding checklist: seven recorded steps (the other two rules, retention and legal hold, are computed live and never stored: they can change back)
    Id TEXT PRIMARY KEY,
    OffboardingId TEXT NOT NULL REFERENCES TenantOffboardings(Id),
    ItemKey TEXT NOT NULL CHECK (ItemKey IN ('export-complete','export-verified','integrations-disconnected','billing-settled','data-deleted','certificate-issued','backups-expired')),   -- the first two and the last three are recorded by the system; the middle two by a person
    Status TEXT NOT NULL DEFAULT 'Pending' CHECK (Status IN ('Pending','Done')),
    Note TEXT CHECK (Note IS NULL OR length(Note) <= 500),
    CompletedByUserId TEXT,                               -- NULL = the system
    CompletedAt TEXT,
    Version INTEGER NOT NULL DEFAULT 1,
    TenantId TEXT NOT NULL REFERENCES Tenants(Id),        -- UPGRADE 036 (REOS-205): the tenant that owns this row
    UNIQUE (OffboardingId, ItemKey),
    CHECK ((Status = 'Done') = (CompletedAt IS NOT NULL))
);

CREATE TABLE TenantExports (                              -- one full export of the tenant: a ZIP of data files (one JSON Lines file per table), the evidence packs and a manifest with a SHA-256 for every file. Rendered by a job on the durable queue
    Id TEXT PRIMARY KEY,
    OffboardingId TEXT REFERENCES TenantOffboardings(Id), -- NULL: a standalone export (a customer may take their data and stay)
    Status TEXT NOT NULL DEFAULT 'Queued' CHECK (Status IN ('Queued','Running','Done','Failed','Expired')),   -- Expired: the file passed its download window and was deleted; the row, its hashes and the verification stay
    Region TEXT NOT NULL CHECK (length(Region) BETWEEN 1 AND 40 AND Region NOT GLOB '*[^a-z0-9-]*'),
    FileName TEXT CHECK (FileName IS NULL OR length(FileName) BETWEEN 1 AND 200),
    StoragePath TEXT CHECK (StoragePath IS NULL OR length(StoragePath) BETWEEN 1 AND 500),   -- relative to the tenant's export folder inside its region (ResidencyPolicy); NULL once the file is deleted
    ArchiveSha256 TEXT CHECK (ArchiveSha256 IS NULL OR (length(ArchiveSha256) = 64 AND ArchiveSha256 NOT GLOB '*[^0-9a-f]*')),
    ArchiveBytes INTEGER CHECK (ArchiveBytes IS NULL OR ArchiveBytes >= 0),
    ManifestSha256 TEXT CHECK (ManifestSha256 IS NULL OR (length(ManifestSha256) = 64 AND ManifestSha256 NOT GLOB '*[^0-9a-f]*')),   -- over the manifest's exact bytes; the tree hash an import compares (every file's hash is in the manifest)
    DataSha256 TEXT CHECK (DataSha256 IS NULL OR (length(DataSha256) = 64 AND DataSha256 NOT GLOB '*[^0-9a-f]*')),   -- over every table's rows in a fixed order: what "import reproduces the data" is compared against
    TableCount INTEGER CHECK (TableCount IS NULL OR TableCount >= 0),
    RowCount INTEGER CHECK (RowCount IS NULL OR RowCount >= 0),
    FileCount INTEGER CHECK (FileCount IS NULL OR FileCount >= 0),   -- attached evidence files and generated packs inside the archive
    Error TEXT CHECK (Error IS NULL OR length(Error) <= 1000),
    VerifiedAt TEXT,                                      -- an import into a clean instance (or the verify check) reproduced DataSha256; set once
    VerifiedByUserId TEXT,
    VerifyOutcome TEXT CHECK (VerifyOutcome IS NULL OR length(VerifyOutcome) <= 500),
    RequestedByUserId TEXT NOT NULL,
    RequestedAt TEXT NOT NULL,
    StartedAt TEXT,
    CompletedAt TEXT,
    ExpiresAt TEXT,                                       -- CompletedAt + Offboarding:ExportDownloadDays: after it the file is deleted
    ExpiredAt TEXT,
    Version INTEGER NOT NULL DEFAULT 1,
    TenantId TEXT NOT NULL REFERENCES Tenants(Id),        -- UPGRADE 036 (REOS-205): the tenant that owns this row
    CHECK (Status <> 'Done' OR (ArchiveSha256 IS NOT NULL AND ManifestSha256 IS NOT NULL AND DataSha256 IS NOT NULL AND CompletedAt IS NOT NULL AND ExpiresAt IS NOT NULL)),
    CHECK ((Status = 'Expired') = (ExpiredAt IS NOT NULL)),
    CHECK ((VerifiedAt IS NULL) = (VerifyOutcome IS NULL))
);

CREATE TABLE TenantLegalHolds (                           -- a legal hold stops a deletion ('All') or only the purge of the audit data ('Audit'). Placed and released by the OPERATOR (not the tenant that is leaving); never deleted
    Id TEXT PRIMARY KEY,
    Scope TEXT NOT NULL CHECK (Scope IN ('Audit','All')),
    Reference TEXT NOT NULL CHECK (length(trim(Reference)) BETWEEN 1 AND 200),   -- the case or matter the hold is for
    Reason TEXT NOT NULL CHECK (length(trim(Reason)) BETWEEN 1 AND 500),
    Status TEXT NOT NULL DEFAULT 'Active' CHECK (Status IN ('Active','Released')),
    PlacedByUserId TEXT NOT NULL,
    PlacedAt TEXT NOT NULL,
    ReleasedByUserId TEXT,
    ReleasedAt TEXT,
    ReleaseNote TEXT CHECK (ReleaseNote IS NULL OR length(ReleaseNote) <= 500),
    Version INTEGER NOT NULL DEFAULT 1,
    TenantId TEXT NOT NULL REFERENCES Tenants(Id),        -- UPGRADE 036 (REOS-205): the tenant that owns this row
    CHECK ((Status = 'Released') = (ReleasedAt IS NOT NULL))
);

CREATE TABLE TenantDeletionCertificates (                 -- the proof that the tenant's live data is gone: what was purged, what was kept and why, the export it followed, when backups age out, and a SHA-256 over the canonical content. Immutable
    Id TEXT PRIMARY KEY,
    OffboardingId TEXT NOT NULL UNIQUE REFERENCES TenantOffboardings(Id),
    TenantSlug TEXT NOT NULL,                             -- copies: the tenant row is kept, but the certificate must read the same if it is ever renamed
    TenantName TEXT NOT NULL,
    Region TEXT NOT NULL,
    DeletionRequestedAt TEXT NOT NULL,
    DeletionRequestedByUserId TEXT NOT NULL,
    DeleteNotBefore TEXT NOT NULL,
    DeletedAt TEXT NOT NULL,
    TablesPurged INTEGER NOT NULL CHECK (TablesPurged >= 0),
    RowsPurged INTEGER NOT NULL CHECK (RowsPurged >= 0),
    FilesPurged INTEGER NOT NULL CHECK (FilesPurged >= 0),
    RowsRetained INTEGER NOT NULL CHECK (RowsRetained >= 0),   -- audit rows kept under the retention policy
    RetainedSummary TEXT NOT NULL CHECK (json_valid(RetainedSummary)),   -- what was kept and why: [{table, rows, reason, until}]
    ExportId TEXT,                                        -- the verified export the deletion followed; NULL when the requester waived it
    ExportManifestSha256 TEXT,
    BackupsExpireAt TEXT NOT NULL,
    AuditRetainUntil TEXT NOT NULL,
    ContentSha256 TEXT NOT NULL CHECK (length(ContentSha256) = 64 AND ContentSha256 NOT GLOB '*[^0-9a-f]*'),   -- SHA-256 over the canonical JSON of the fields above
    IssuedAt TEXT NOT NULL,
    TenantId TEXT NOT NULL REFERENCES Tenants(Id),        -- UPGRADE 036 (REOS-205): the tenant that owns this row
    CHECK (ExportId IS NULL OR ExportManifestSha256 IS NOT NULL)
);
-- <<< UPGRADE 036 TABLES <<<

-- >>> UPGRADE 036 (REOS-205): tenant export, deletion and offboarding. TRIGGERS, in file order (SQLite fires same-event triggers newest-first, so the rule written last is the one reported first). >>>
-- The rules the service checks first and these back up for any other writer (DbRule 422):
--   1  An offboarding is final once Deleted or Canceled; it never skips the recorded request; deletion needs the retention period passed and no legal hold ('All'); a recorded request never changes; the audit data is kept until its retention ends and under any hold
--   2  The default tenant is never offboarded; one live offboarding per tenant (a unique index)    3  Checklist items, exports and holds belong to their offboarding's tenant; Done, Failed and Released are final; identity never changes
--   4  A certificate exists only for a deleted offboarding, after its retention period; it never changes    5  Nothing here is deleted: these rows are the record    6  Tenant rules last, so they are reported first
CREATE TRIGGER trg_Off_DefaultTenantStays BEFORE INSERT ON TenantOffboardings WHEN NEW.TenantId = 'default'
BEGIN SELECT RAISE(ABORT, 'The default tenant cannot be offboarded'); END;
CREATE TRIGGER trg_Off_DeletionNeedsRequest BEFORE UPDATE OF Status ON TenantOffboardings WHEN NEW.Status = 'Deleted' AND OLD.Status <> 'DeletionRequested'
BEGIN SELECT RAISE(ABORT, 'A deletion needs a recorded request first'); END;
CREATE TRIGGER trg_Off_DeletionAfterRetention BEFORE UPDATE OF Status ON TenantOffboardings WHEN NEW.Status = 'Deleted' AND OLD.Status = 'DeletionRequested' AND (NEW.DeletedAt IS NULL OR NEW.DeletedAt < OLD.DeleteNotBefore)
BEGIN SELECT RAISE(ABORT, 'A deletion cannot run before its retention period has passed'); END;
CREATE TRIGGER trg_Off_DeletionUnderHold BEFORE UPDATE OF Status ON TenantOffboardings WHEN NEW.Status = 'Deleted' AND OLD.Status = 'DeletionRequested'
BEGIN
    SELECT RAISE(ABORT, 'A deletion cannot run while a legal hold applies to the tenant')
     WHERE EXISTS (SELECT 1 FROM TenantLegalHolds h WHERE h.TenantId = OLD.TenantId AND h.Scope = 'All' AND h.Status = 'Active');
END;
CREATE TRIGGER trg_Off_FinalIsFinal BEFORE UPDATE OF Status ON TenantOffboardings WHEN OLD.Status IN ('Deleted','Canceled') AND NEW.Status <> OLD.Status
BEGIN SELECT RAISE(ABORT, 'A deleted or canceled offboarding is final: open a new one'); END;
CREATE TRIGGER trg_Off_RequestIsFixed BEFORE UPDATE OF DeleteNotBefore, DeletionRequestedAt, DeletionRequestedByUserId, DeletionConfirmation, RetentionDays, BackupWindowDays, AuditRetentionYears, RequestedAt, RequestedByUserId, Region ON TenantOffboardings
WHEN (OLD.DeleteNotBefore IS NOT NULL AND (NEW.DeleteNotBefore IS NOT OLD.DeleteNotBefore OR NEW.DeletionRequestedAt IS NOT OLD.DeletionRequestedAt OR NEW.DeletionRequestedByUserId IS NOT OLD.DeletionRequestedByUserId OR NEW.DeletionConfirmation IS NOT OLD.DeletionConfirmation))
  OR NEW.RetentionDays <> OLD.RetentionDays OR NEW.BackupWindowDays <> OLD.BackupWindowDays OR NEW.AuditRetentionYears <> OLD.AuditRetentionYears OR NEW.RequestedAt <> OLD.RequestedAt OR NEW.RequestedByUserId <> OLD.RequestedByUserId OR NEW.Region <> OLD.Region
BEGIN SELECT RAISE(ABORT, 'A recorded deletion request and the periods it was made under never change: cancel it and make a new one'); END;
CREATE TRIGGER trg_Off_AuditKept BEFORE UPDATE OF AuditPurgedAt ON TenantOffboardings WHEN NEW.AuditPurgedAt IS NOT NULL AND OLD.AuditPurgedAt IS NULL
BEGIN
    SELECT RAISE(ABORT, 'Audit data is kept until its retention period ends')
     WHERE OLD.Status <> 'Deleted' OR OLD.AuditRetainUntil IS NULL OR NEW.AuditPurgedAt < OLD.AuditRetainUntil;
    SELECT RAISE(ABORT, 'Audit data under a legal hold is kept')
     WHERE EXISTS (SELECT 1 FROM TenantLegalHolds h WHERE h.TenantId = OLD.TenantId AND h.Status = 'Active');
END;
CREATE TRIGGER trg_Off_AuditPurgedIsFinal BEFORE UPDATE OF AuditPurgedAt ON TenantOffboardings WHEN OLD.AuditPurgedAt IS NOT NULL AND NEW.AuditPurgedAt IS NOT OLD.AuditPurgedAt
BEGIN SELECT RAISE(ABORT, 'The audit purge is recorded once'); END;
CREATE TRIGGER trg_Off_ChecklistOffboarding BEFORE INSERT ON OffboardingChecklistItems
BEGIN
    SELECT RAISE(ABORT, 'The offboarding belongs to another tenant')
     WHERE NOT EXISTS (SELECT 1 FROM TenantOffboardings o WHERE o.Id = NEW.OffboardingId AND o.TenantId IS NEW.TenantId);
END;
CREATE TRIGGER trg_Off_ChecklistDoneIsFinal BEFORE UPDATE OF Status ON OffboardingChecklistItems WHEN OLD.Status = 'Done' AND NEW.Status <> 'Done'
BEGIN SELECT RAISE(ABORT, 'A completed checklist step stays completed'); END;
CREATE TRIGGER trg_Off_ChecklistIdentityIsFixed BEFORE UPDATE OF OffboardingId, ItemKey ON OffboardingChecklistItems WHEN NEW.OffboardingId <> OLD.OffboardingId OR NEW.ItemKey <> OLD.ItemKey
BEGIN SELECT RAISE(ABORT, 'A checklist step keeps its offboarding and its key'); END;
CREATE TRIGGER trg_Off_ExportOffboarding BEFORE INSERT ON TenantExports WHEN NEW.OffboardingId IS NOT NULL
BEGIN
    SELECT RAISE(ABORT, 'The offboarding belongs to another tenant')
     WHERE NOT EXISTS (SELECT 1 FROM TenantOffboardings o WHERE o.Id = NEW.OffboardingId AND o.TenantId IS NEW.TenantId);
END;
CREATE TRIGGER trg_Off_ExportStateIsFinal BEFORE UPDATE OF Status ON TenantExports WHEN (OLD.Status IN ('Failed','Expired') AND NEW.Status <> OLD.Status) OR (OLD.Status = 'Done' AND NEW.Status NOT IN ('Done','Expired'))
BEGIN SELECT RAISE(ABORT, 'A finished export is final: request another'); END;
CREATE TRIGGER trg_Off_ExportVerifiedOnce BEFORE UPDATE OF VerifiedAt, VerifyOutcome, DataSha256, ManifestSha256, ArchiveSha256 ON TenantExports
WHEN (OLD.VerifiedAt IS NOT NULL AND (NEW.VerifiedAt IS NOT OLD.VerifiedAt OR NEW.VerifyOutcome IS NOT OLD.VerifyOutcome)) OR (OLD.Status = 'Done' AND (NEW.DataSha256 IS NOT OLD.DataSha256 OR NEW.ManifestSha256 IS NOT OLD.ManifestSha256 OR NEW.ArchiveSha256 IS NOT OLD.ArchiveSha256))
BEGIN SELECT RAISE(ABORT, 'A completed export keeps its checksums, and its verification is recorded once'); END;
CREATE TRIGGER trg_Off_ExportIdentityIsFixed BEFORE UPDATE OF OffboardingId, RequestedAt, RequestedByUserId, Region ON TenantExports
WHEN NEW.OffboardingId IS NOT OLD.OffboardingId OR NEW.RequestedAt <> OLD.RequestedAt OR NEW.RequestedByUserId <> OLD.RequestedByUserId OR NEW.Region <> OLD.Region
BEGIN SELECT RAISE(ABORT, 'An export keeps its offboarding, its requester and its region'); END;
CREATE TRIGGER trg_Off_HoldReleasedIsFinal BEFORE UPDATE OF Status ON TenantLegalHolds WHEN OLD.Status = 'Released' AND NEW.Status <> 'Released'
BEGIN SELECT RAISE(ABORT, 'A released legal hold is final: place a new one'); END;
CREATE TRIGGER trg_Off_HoldIdentityIsFixed BEFORE UPDATE OF Scope, Reference, Reason, PlacedByUserId, PlacedAt ON TenantLegalHolds
WHEN NEW.Scope <> OLD.Scope OR NEW.Reference <> OLD.Reference OR NEW.Reason <> OLD.Reason OR NEW.PlacedByUserId <> OLD.PlacedByUserId OR NEW.PlacedAt <> OLD.PlacedAt
BEGIN SELECT RAISE(ABORT, 'What a legal hold is for and who placed it never change'); END;
CREATE TRIGGER trg_Off_CertificateNeedsDeletion BEFORE INSERT ON TenantDeletionCertificates
BEGIN
    SELECT RAISE(ABORT, 'A deletion certificate is issued only for a deleted offboarding of the same tenant')
     WHERE NOT EXISTS (SELECT 1 FROM TenantOffboardings o WHERE o.Id = NEW.OffboardingId AND o.TenantId IS NEW.TenantId AND o.Status = 'Deleted');
    SELECT RAISE(ABORT, 'A deletion certificate cannot be dated before the retention period ended')
     WHERE NEW.DeletedAt < NEW.DeleteNotBefore OR NEW.IssuedAt < NEW.DeleteNotBefore;
END;
CREATE TRIGGER trg_Off_CertificateIsFinal BEFORE UPDATE ON TenantDeletionCertificates
BEGIN SELECT RAISE(ABORT, 'A deletion certificate never changes'); END;
CREATE TRIGGER trg_Off_OffboardingNoDelete BEFORE DELETE ON TenantOffboardings
BEGIN SELECT RAISE(ABORT, 'Offboarding records are kept for the record'); END;
CREATE TRIGGER trg_Off_ChecklistNoDelete BEFORE DELETE ON OffboardingChecklistItems
BEGIN SELECT RAISE(ABORT, 'Offboarding checklist records are kept for the record'); END;
CREATE TRIGGER trg_Off_ExportNoDelete BEFORE DELETE ON TenantExports
BEGIN SELECT RAISE(ABORT, 'Tenant export records are kept for the record'); END;
CREATE TRIGGER trg_Off_HoldNoDelete BEFORE DELETE ON TenantLegalHolds
BEGIN SELECT RAISE(ABORT, 'Legal holds are kept for the record: release instead'); END;
CREATE TRIGGER trg_Off_CertificateNoDelete BEFORE DELETE ON TenantDeletionCertificates
BEGIN SELECT RAISE(ABORT, 'Deletion certificates are kept for the record'); END;
CREATE TRIGGER trg_Tn_TenantOffboardings_TenantExists BEFORE INSERT ON TenantOffboardings
WHEN NOT EXISTS (SELECT 1 FROM Tenants t WHERE t.Id = NEW.TenantId)
BEGIN SELECT RAISE(ABORT, 'A row must belong to an existing tenant'); END;
CREATE TRIGGER trg_Tn_TenantOffboardings_Update BEFORE UPDATE OF TenantId ON TenantOffboardings WHEN NEW.TenantId IS NOT OLD.TenantId
BEGIN SELECT RAISE(ABORT, 'A row cannot move to another tenant'); END;
CREATE TRIGGER trg_Tn_OffboardingChecklistItems_TenantExists BEFORE INSERT ON OffboardingChecklistItems
WHEN NOT EXISTS (SELECT 1 FROM Tenants t WHERE t.Id = NEW.TenantId)
BEGIN SELECT RAISE(ABORT, 'A row must belong to an existing tenant'); END;
CREATE TRIGGER trg_Tn_OffboardingChecklistItems_Update BEFORE UPDATE OF TenantId ON OffboardingChecklistItems WHEN NEW.TenantId IS NOT OLD.TenantId
BEGIN SELECT RAISE(ABORT, 'A row cannot move to another tenant'); END;
CREATE TRIGGER trg_Tn_TenantExports_TenantExists BEFORE INSERT ON TenantExports
WHEN NOT EXISTS (SELECT 1 FROM Tenants t WHERE t.Id = NEW.TenantId)
BEGIN SELECT RAISE(ABORT, 'A row must belong to an existing tenant'); END;
CREATE TRIGGER trg_Tn_TenantExports_Update BEFORE UPDATE OF TenantId ON TenantExports WHEN NEW.TenantId IS NOT OLD.TenantId
BEGIN SELECT RAISE(ABORT, 'A row cannot move to another tenant'); END;
CREATE TRIGGER trg_Tn_TenantLegalHolds_TenantExists BEFORE INSERT ON TenantLegalHolds
WHEN NOT EXISTS (SELECT 1 FROM Tenants t WHERE t.Id = NEW.TenantId)
BEGIN SELECT RAISE(ABORT, 'A row must belong to an existing tenant'); END;
CREATE TRIGGER trg_Tn_TenantLegalHolds_Update BEFORE UPDATE OF TenantId ON TenantLegalHolds WHEN NEW.TenantId IS NOT OLD.TenantId
BEGIN SELECT RAISE(ABORT, 'A row cannot move to another tenant'); END;
CREATE TRIGGER trg_Tn_TenantDeletionCertificates_TenantExists BEFORE INSERT ON TenantDeletionCertificates
WHEN NOT EXISTS (SELECT 1 FROM Tenants t WHERE t.Id = NEW.TenantId)
BEGIN SELECT RAISE(ABORT, 'A row must belong to an existing tenant'); END;
CREATE TRIGGER trg_Tn_TenantDeletionCertificates_Update BEFORE UPDATE OF TenantId ON TenantDeletionCertificates WHEN NEW.TenantId IS NOT OLD.TenantId
BEGIN SELECT RAISE(ABORT, 'A row cannot move to another tenant'); END;
-- <<< UPGRADE 036 TRIGGERS <<<

-- >>> UPGRADE 036 (REOS-205): tenant export, deletion and offboarding. INDEXES. >>>
CREATE UNIQUE INDEX UX_TenantOffboardings_Live ON TenantOffboardings(TenantId) WHERE Status IN ('Open','DeletionRequested');
CREATE INDEX IX_TenantOffboardings_Due ON TenantOffboardings(Status, DeleteNotBefore);
CREATE INDEX IX_TenantExports_Tenant ON TenantExports(TenantId, RequestedAt);
CREATE INDEX IX_TenantExports_Offboarding ON TenantExports(OffboardingId);
CREATE INDEX IX_TenantLegalHolds_Active ON TenantLegalHolds(TenantId, Status);
-- <<< UPGRADE 036 INDEXES <<<

-- The app's startup migration must see the new migrations as applied.
DELETE FROM __EFMigrationsHistory WHERE MigrationId IN ('20261213213457_Schema', '20261213213523_Triggers');   -- CHAIN 2
INSERT INTO __EFMigrationsHistory (MigrationId, ProductVersion) VALUES   -- CHAIN 3
    ('20261214015211_Schema', '10.0.12'),
    ('20261214015235_Triggers', '10.0.12');

COMMIT;
PRAGMA foreign_keys=ON;
PRAGMA foreign_key_check;
PRAGMA integrity_check;
