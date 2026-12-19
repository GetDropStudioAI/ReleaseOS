-- Release Management App — SQLite schema v1 (revised after landscape + governance research)
-- Connection pragmas: journal_mode=WAL persists in the file once set; foreign_keys and busy_timeout
-- do NOT persist and must be set on every connection:
--   PRAGMA journal_mode = WAL; PRAGMA foreign_keys = ON; PRAGMA busy_timeout = 5000;
-- Ids: the app creates UUIDv7 TEXT ids. Rows created BY TRIGGERS (PIR, Baseline) use
-- lower(hex(randomblob(16))): a documented exception.
-- EF Core: tables with AFTER triggers need ToTable(t => t.UseSqlReturningClause(false)); apply it to every entity.
-- Conventions: ids are UUIDv7 TEXT; timestamps are UTC ISO-8601 TEXT 'YYYY-MM-DDTHH:MM:SSZ';
-- dates are 'YYYY-MM-DD'; booleans are INTEGER 0/1 with CHECK; every user-editable table has Version.
-- Version-exempt: append-only/immutable tables (AuditEvents, GateTransitions, Baselines, GoNoGoDecisions,
-- CommDispatches, FreezeOverrides, MetricSnapshots, TeamMembers, TrainEnvironments, DeploymentEvents, MetricSamples, MetricRollups, ApprovalPolicyRequirements, MilestoneDependencies)
-- and system-owned rows with last-write-wins
-- by design (UserSessionState per tab, ParsePreviews, IcsTokens, SessionRevocations, AuditChainHeads).
-- Trigger ORDER matters: SQLite fires same-event triggers newest-first. Apply them in file order.
-- Triggers are the backstop; the domain service is the primary enforcement point.

-- =====================================================================
-- 1. Identity and calendar
-- =====================================================================
-- >>> UPGRADE 028 (REOS-199, D45, D66): tenant model. TABLES. Delimited so a merge with another session's block is a paste. >>>
-- A Tenant sits above workspaces: a customer of the SaaS edition (workspaces stay the tenant's internal structure, D45). A self-hosted install has exactly one, 'default'.
-- TenantId is on Users, Workspaces and every table that carries WorkspaceId (the ROOT tables, 68 in all; each declares it as its last column, marked UPGRADE 028).
-- A child table (a gate, a step, a decision ...) has no TenantId of its own: it belongs to the tenant of its parent root, exactly as it belongs to its parent's workspace (Q-105b).
-- On SQLite the app's query filters and the triggers in the UPGRADE 028 TRIGGERS block keep a tenant from crossing; on Postgres the same tables get row-level security (tools/gen_pg_schema.py --rls, docs/TENANCY.md).
CREATE TABLE Tenants (
    Id TEXT PRIMARY KEY,                                  -- 'default' holds every install from before tenants (a documented exception to UUIDv7)
    Name TEXT NOT NULL CHECK (length(trim(Name)) BETWEEN 1 AND 100),
    Slug TEXT NOT NULL UNIQUE COLLATE NOCASE CHECK (length(Slug) BETWEEN 1 AND 40 AND Slug NOT GLOB '*[^a-z0-9-]*'),
    Status TEXT NOT NULL DEFAULT 'Active' CHECK (Status IN ('Active','Suspended')),   -- a suspended tenant's people cannot sign in; its data is kept
    CreatedAt TEXT NOT NULL,
    Version INTEGER NOT NULL DEFAULT 1,
    Region TEXT NOT NULL DEFAULT 'us' CHECK (Region IN ('us','eu'))   -- UPGRADE 037 (REOS-221): the residency region the tenant was created in; never changes (trg_Tenant_RegionFixed). A self-hosted install keeps 'us' and is not enforced (Residency:Enabled=false)
);
-- The default tenant exists in every database: every workspace, user and root row written by raw SQL (fixtures, upgrades) lands in it through the column DEFAULT.
-- SQLite's 'now' here: there is no service clock at schema time.
INSERT INTO Tenants (Id, Name, Slug, CreatedAt) VALUES ('default', 'Default', 'default', strftime('%Y-%m-%dT%H:%M:%SZ','now'));
-- <<< UPGRADE 028 TABLES <<<

CREATE TABLE Users (
    Id TEXT PRIMARY KEY,
    Email TEXT NOT NULL UNIQUE COLLATE NOCASE,          -- contact and display data; organisation sign-in matches IdpIssuer + IdpSubject
    DisplayName TEXT NOT NULL,
    Role TEXT NOT NULL CHECK (Role IN ('Viewer','ReleaseManager','RTE','GovernanceOfficer')),   -- the role from sign-in, held in the default workspace; others are per membership (REOS-105)
    Handle TEXT UNIQUE COLLATE NOCASE,                   -- optional @handle for the bulk parser
    IsActive INTEGER NOT NULL DEFAULT 1 CHECK (IsActive IN (0,1)),
    IdpIssuer TEXT,                                      -- OIDC 'iss' of the bound identity; NULL until the first organisation sign-in (Q-SEC-B8)
    IdpSubject TEXT,                                     -- OIDC 'sub' at that issuer: who the person is (email can change or be reissued)
    Version INTEGER NOT NULL DEFAULT 1,
    TenantId TEXT NOT NULL DEFAULT 'default' REFERENCES Tenants(Id),   -- UPGRADE 028 (REOS-199): the tenant that owns this row
    CHECK ((IdpIssuer IS NULL) = (IdpSubject IS NULL))
);
CREATE UNIQUE INDEX UX_Users_IdpIdentity ON Users(IdpIssuer, IdpSubject) WHERE IdpSubject IS NOT NULL;

CREATE TABLE Workspaces (                                 -- D45: several workspaces on one host; every root row below belongs to exactly one (REOS-104)
    Id TEXT PRIMARY KEY,                                  -- 'default' holds the data from before workspaces (a documented exception to UUIDv7)
    Name TEXT NOT NULL CHECK (length(trim(Name)) BETWEEN 1 AND 100),
    Slug TEXT NOT NULL UNIQUE COLLATE NOCASE CHECK (length(Slug) BETWEEN 1 AND 40 AND Slug NOT GLOB '*[^a-z0-9-]*'),   -- URL segment
    Region TEXT CHECK (Region IS NULL OR length(Region) BETWEEN 1 AND 60),   -- a label ("EU", "US-East"); every workspace's data stays on this host
    CreatedAt TEXT NOT NULL,
    ArchivedAt TEXT,
    Version INTEGER NOT NULL DEFAULT 1,
    KeyPrefix TEXT NOT NULL DEFAULT 'RLS' CHECK (length(KeyPrefix) BETWEEN 2 AND 10 AND KeyPrefix NOT GLOB '*[^A-Z0-9]*'),   -- REOS-107: a release key is KeyPrefix-number (RLS-284); the prefix is a workspace setting
    NextKeyNumber INTEGER NOT NULL DEFAULT 1 CHECK (NextKeyNumber >= 1),   -- the number the next release takes; only ever goes up, so a key is never reused, even after an archive
    TenantId TEXT NOT NULL DEFAULT 'default' REFERENCES Tenants(Id)    -- UPGRADE 028 (REOS-199): the tenant that owns this row
);
-- The default workspace exists in every database: root rows written by raw SQL (fixtures, upgrades) land in it through the column DEFAULT.
-- The app names it from Workspace:DefaultName and Workspace:Region at start. SQLite's 'now' here: there is no service clock at schema time.
INSERT INTO Workspaces (Id, Name, Slug, CreatedAt) VALUES ('default', 'Default', 'default', strftime('%Y-%m-%dT%H:%M:%SZ','now'));

CREATE TABLE WorkspaceMembers (                           -- a person's role is held per workspace (D45); users and sign-in stay global
    WorkspaceId TEXT NOT NULL REFERENCES Workspaces(Id) ON DELETE CASCADE,
    UserId TEXT NOT NULL REFERENCES Users(Id) ON DELETE CASCADE,
    Role TEXT NOT NULL CHECK (Role IN ('Viewer','ReleaseManager','RTE','GovernanceOfficer')),   -- the role triggers read this role, in the train's workspace (REOS-105)
    AddedAt TEXT NOT NULL,
    Version INTEGER NOT NULL DEFAULT 1,
    TenantId TEXT NOT NULL DEFAULT 'default' REFERENCES Tenants(Id),   -- UPGRADE 028 (REOS-199): the tenant that owns this row
    PRIMARY KEY (WorkspaceId, UserId)
);
CREATE INDEX IX_WorkspaceMembers_User ON WorkspaceMembers(UserId);

-- >>> REOS-174 (D56, D57, D63): per-workspace add-on modules. Own block so a merge with other schema work stays easy. Child of Workspaces like WorkspaceMembers: no trigger, the service writes WorkspaceId.
CREATE TABLE WorkspaceModules (                           -- a module is OFF until a row says Enabled = 1; no row means off. The module's own data lives in its own tables and is kept when it is switched off
    WorkspaceId TEXT NOT NULL REFERENCES Workspaces(Id) ON DELETE CASCADE,
    ModuleKey TEXT NOT NULL CHECK (length(ModuleKey) BETWEEN 1 AND 40 AND ModuleKey NOT GLOB '*[^a-z0-9-]*'),   -- the registry of known keys is in code (ModuleCatalog: 'cab', 'ai'); a new module needs no schema change
    Enabled INTEGER NOT NULL DEFAULT 0 CHECK (Enabled IN (0, 1)),
    EnabledByUserId TEXT REFERENCES Users(Id),            -- who last enabled it; kept when it is disabled (the audit row says who disabled it)
    EnabledAt TEXT,                                       -- UTC, from the service clock; set whenever Enabled = 1
    PlanSource TEXT NOT NULL DEFAULT 'Default' CHECK (PlanSource IN ('Default','Plan')),   -- who allowed it: Default = no billing connected (IModuleEntitlements allows everything), Plan = the plan's entitlement
    LastChangedByUserId TEXT REFERENCES Users(Id),
    LastChangedAt TEXT,
    Version INTEGER NOT NULL DEFAULT 1,
    TenantId TEXT NOT NULL DEFAULT 'default' REFERENCES Tenants(Id),   -- UPGRADE 028 (REOS-199): the tenant that owns this row
    PRIMARY KEY (WorkspaceId, ModuleKey),
    CHECK (Enabled = 0 OR (EnabledByUserId IS NOT NULL AND EnabledAt IS NOT NULL))
);
-- <<< REOS-174

CREATE TABLE Teams (
    Id TEXT PRIMARY KEY,
    Handle TEXT NOT NULL COLLATE NOCASE,                 -- @handle in the bulk parser and CSV; unique within the workspace
    Name TEXT NOT NULL,
    WebhookDestinationId TEXT REFERENCES WebhookDestinations(Id),   -- team channel for notifications
    Version INTEGER NOT NULL DEFAULT 1,
    WorkspaceId TEXT NOT NULL DEFAULT 'default' REFERENCES Workspaces(Id),
    TenantId TEXT NOT NULL DEFAULT 'default' REFERENCES Tenants(Id),   -- UPGRADE 028 (REOS-199): the tenant that owns this row
    UNIQUE (WorkspaceId, Handle)
);

CREATE TABLE TeamMembers (
    TeamId TEXT NOT NULL REFERENCES Teams(Id) ON DELETE CASCADE,
    UserId TEXT NOT NULL REFERENCES Users(Id) ON DELETE CASCADE,
    PRIMARY KEY (TeamId, UserId)
);

CREATE TABLE Holidays (                                   -- business-day offset calendar (D9), one per workspace
    Day TEXT NOT NULL,
    Name TEXT NOT NULL,
    Version INTEGER NOT NULL DEFAULT 1,
    WorkspaceId TEXT NOT NULL DEFAULT 'default' REFERENCES Workspaces(Id),
    TenantId TEXT NOT NULL DEFAULT 'default' REFERENCES Tenants(Id),   -- UPGRADE 028 (REOS-199): the tenant that owns this row
    PRIMARY KEY (WorkspaceId, Day)
);

-- =====================================================================
-- 2. Templates (governed: Draft -> Approved -> Retired, with re-review date)
-- =====================================================================
CREATE TABLE TrainTemplates (
    Id TEXT PRIMARY KEY,
    Name TEXT NOT NULL,                                   -- unique within the workspace per version number: a new version (RT7) keeps the name
    Status TEXT NOT NULL DEFAULT 'Draft' CHECK (Status IN ('Draft','Approved','Retired')),
    DefaultRiskTier TEXT NOT NULL DEFAULT 'Moderate' CHECK (DefaultRiskTier IN ('Low','Moderate','High','VeryHigh')),
    ApprovedByUserId TEXT REFERENCES Users(Id),
    ApprovedAt TEXT,
    ReviewDueOn TEXT,                                     -- re-review cycle (default +12 months on approval)
    Version INTEGER NOT NULL DEFAULT 1,
    WorkspaceId TEXT NOT NULL DEFAULT 'default' REFERENCES Workspaces(Id),
    CreatedByUserId TEXT REFERENCES Users(Id),            -- RT7: the author, set by the service; NULL for a template made before RT7 or by the seed
    LastEditedByUserId TEXT REFERENCES Users(Id),         -- RT7: whoever last changed its content; an approver is neither this person nor the author (trg_Template_ApproverNotAuthor_*)
    VersionNo INTEGER NOT NULL DEFAULT 1 CHECK (VersionNo >= 1),   -- RT7: 1 for a new template; a new version of an Approved template is VersionNo + 1 under the same name
    SupersedesTemplateId TEXT REFERENCES TrainTemplates(Id),   -- RT7: the version this one replaces; approving this one retires that one (the service, in one transaction)
    TenantId TEXT NOT NULL DEFAULT 'default' REFERENCES Tenants(Id),   -- UPGRADE 028 (REOS-199): the tenant that owns this row
    UNIQUE (WorkspaceId, Name, VersionNo),
    CHECK ((Status = 'Approved') = (ApprovedByUserId IS NOT NULL AND ApprovedAt IS NOT NULL)),
    CHECK (SupersedesTemplateId IS NULL OR SupersedesTemplateId <> Id)
);

CREATE TABLE TemplateGates (
    Id TEXT PRIMARY KEY,
    TemplateId TEXT NOT NULL REFERENCES TrainTemplates(Id) ON DELETE CASCADE,
    GateName TEXT NOT NULL,
    GateClass TEXT NOT NULL DEFAULT 'Standard' CHECK (GateClass IN ('Standard','Compliance')),
    SequenceOrder INTEGER NOT NULL,
    OffsetDays INTEGER NOT NULL,                          -- business days before target (T-5 => 5)
    RequiredBeforeStatus TEXT NOT NULL CHECK (RequiredBeforeStatus IN ('Gated','Executing','Complete')),
    OwnerTeamId TEXT REFERENCES Teams(Id),
    Version INTEGER NOT NULL DEFAULT 1,
    UNIQUE (TemplateId, SequenceOrder)
);

CREATE TABLE TemplateSteps (                              -- runbook skeleton
    Id TEXT PRIMARY KEY,
    TemplateId TEXT NOT NULL REFERENCES TrainTemplates(Id) ON DELETE CASCADE,
    StepCode TEXT NOT NULL,
    Section TEXT NOT NULL CHECK (Section IN ('PreCheck','Deploy','Verify','Rollback','Hypercare')),
    Title TEXT NOT NULL,
    OffsetMinutes INTEGER NOT NULL,                       -- from deployment window start
    PlannedDurationMin INTEGER NOT NULL CHECK (PlannedDurationMin > 0),
    OwnerTeamId TEXT REFERENCES Teams(Id),
    Version INTEGER NOT NULL DEFAULT 1,
    UNIQUE (TemplateId, StepCode)
);

CREATE TABLE TemplateTasks (                              -- RT7: a checklist task of a template gate; a release made from the template gets it on that gate
    Id TEXT PRIMARY KEY,
    TemplateId TEXT NOT NULL REFERENCES TrainTemplates(Id) ON DELETE CASCADE,
    TemplateGateId TEXT NOT NULL REFERENCES TemplateGates(Id) ON DELETE CASCADE,
    TaskDescription TEXT NOT NULL CHECK (length(trim(TaskDescription)) BETWEEN 1 AND 500),
    OwnerTeamId TEXT REFERENCES Teams(Id),                -- none: the person who creates the release owns the task, as for a gate (Q-080a)
    SequenceOrder INTEGER NOT NULL,
    Version INTEGER NOT NULL DEFAULT 1,
    UNIQUE (TemplateGateId, SequenceOrder)
);

CREATE TABLE TemplateMilestones (                         -- RT7: a named key date dated from the target; a release made from the template gets it, and it moves with the target
    Id TEXT PRIMARY KEY,
    TemplateId TEXT NOT NULL REFERENCES TrainTemplates(Id) ON DELETE CASCADE,
    Name TEXT NOT NULL CHECK (length(trim(Name)) BETWEEN 1 AND 200),
    OffsetDays INTEGER NOT NULL CHECK (OffsetDays BETWEEN -365 AND 365),   -- calendar days from the target; negative is before it (T-14 => -14), like the T-minus plan
    OwnerTeamId TEXT REFERENCES Teams(Id),
    SequenceOrder INTEGER NOT NULL,
    Version INTEGER NOT NULL DEFAULT 1,
    UNIQUE (TemplateId, SequenceOrder)
);

CREATE TABLE TemplateCommSchedule (                       -- T-minus plan
    Id TEXT PRIMARY KEY,
    TemplateId TEXT NOT NULL REFERENCES TrainTemplates(Id) ON DELETE CASCADE,
    LibraryTemplateId TEXT NOT NULL REFERENCES CommTemplateLibrary(Id),
    OffsetDays INTEGER NOT NULL,                          -- negative = before target (T-7 => -7), positive = after
    Version INTEGER NOT NULL DEFAULT 1,
    UNIQUE (TemplateId, LibraryTemplateId, OffsetDays)
);

CREATE TABLE CommTemplateLibrary (
    Id TEXT PRIMARY KEY,
    TemplateType TEXT NOT NULL,                           -- Tminus28, GoNoGo, Cutover, Complete, HypercareExit, ...
    Name TEXT NOT NULL,                                   -- unique within the workspace
    Audience TEXT NOT NULL,                               -- Exec, Ops, SupportDesk, Clients, All
    SubjectLine TEXT NOT NULL,
    MarkdownBody TEXT NOT NULL,                           -- tokens {ReleaseTitle} {BlockerCount} ... (allowlisted)
    Version INTEGER NOT NULL DEFAULT 1,
    WorkspaceId TEXT NOT NULL DEFAULT 'default' REFERENCES Workspaces(Id),
    TenantId TEXT NOT NULL DEFAULT 'default' REFERENCES Tenants(Id),   -- UPGRADE 028 (REOS-199): the tenant that owns this row
    UNIQUE (WorkspaceId, Name)
);

-- =====================================================================
-- 3. Trains
-- =====================================================================
CREATE TABLE ReleaseTrains (
    Id TEXT PRIMARY KEY,
    Title TEXT NOT NULL,
    TemplateId TEXT REFERENCES TrainTemplates(Id),
    ClonedFromTrainId TEXT REFERENCES ReleaseTrains(Id),
    TargetReleaseDate TEXT NOT NULL,                      -- the CERT date; gate offsets hang off it
    RiskTier TEXT NOT NULL DEFAULT 'Moderate' CHECK (RiskTier IN ('Low','Moderate','High','VeryHigh')),
    CurrentStatus TEXT NOT NULL DEFAULT 'Planning'
        CHECK (CurrentStatus IN ('Planning','Gated','Executing','Complete','Aborted')),
    ChangeTicketNumber TEXT,                              -- primary CHG reference
    ActualStartAt TEXT,
    ActualEndAt TEXT,
    CloseCode TEXT CHECK (CloseCode IN ('Successful','SuccessfulWithIssues','Unsuccessful')),
    CloseNotes TEXT,
    RollbackRehearsedAt TEXT,
    RollbackRehearsedByUserId TEXT REFERENCES Users(Id),
    HypercareExitAt TEXT,
    HypercareExitByUserId TEXT REFERENCES Users(Id),
    ArchivedAt TEXT,
    LastChangedByUserId TEXT REFERENCES Users(Id),
    LastChangedAt TEXT,                                   -- service clock; used by lifecycle triggers
    Version INTEGER NOT NULL DEFAULT 1,
    CreatedAt TEXT NOT NULL,
    UpdatedAt TEXT NOT NULL,
    WorkspaceId TEXT NOT NULL DEFAULT 'default' REFERENCES Workspaces(Id),
    ReleaseKey TEXT CHECK (ReleaseKey IS NULL OR (length(ReleaseKey) BETWEEN 4 AND 20 AND ReleaseKey NOT GLOB '*[^A-Z0-9-]*')),   -- REOS-107: RLS-284; unique per workspace (UX_Trains_Key), never changes (trg_Train_KeyImmutable); a row inserted without one takes the next (trg_Train_AssignKey)
    OwnerUserId TEXT REFERENCES Users(Id),                -- the release's owner: a member of the workspace
    OwnerTeamId TEXT REFERENCES Teams(Id),
    ReleaseBranch TEXT CHECK (ReleaseBranch IS NULL OR length(trim(ReleaseBranch)) BETWEEN 1 AND 200),
    OnCallUserId TEXT REFERENCES Users(Id),               -- on call for the release: a person or a team, not both
    OnCallTeamId TEXT REFERENCES Teams(Id) CHECK (OnCallTeamId IS NULL OR OnCallUserId IS NULL),
    ReleaseTypeId TEXT REFERENCES ReleaseTypes(Id),       -- RT1 (D46): Beta, CERT, PenTest Cert, Production, ...; required for a new release once the workspace has types (trg_Train_TypeRules_Insert)
    BetaNumber INTEGER CHECK (BetaNumber IS NULL OR BetaNumber BETWEEN 1 AND 3),   -- RT1 (D48): Beta 1, 2 or 3; set exactly when the type is a Beta type (ReleaseTypes.IsBeta)
    ReleaseVersionId TEXT REFERENCES ReleaseVersions(Id),   -- RT2 (D48): the product version this release belongs to; its releases form a chain ordered by type, then Beta number (a release in a version has a type)
    TenantId TEXT NOT NULL DEFAULT 'default' REFERENCES Tenants(Id),   -- UPGRADE 028 (REOS-199): the tenant that owns this row
    CHECK ((CurrentStatus = 'Complete') = (CloseCode IS NOT NULL))
);

CREATE TABLE ChangeRecords (                              -- 1:1 with the train; the audit field set
    ReleaseTrainId TEXT PRIMARY KEY REFERENCES ReleaseTrains(Id) ON DELETE CASCADE,
    Justification TEXT,
    ImplementationPlan TEXT,
    RiskImpactAnalysis TEXT,
    BackoutPlan TEXT,
    TestPlan TEXT,
    CommunicationPlan TEXT,
    CabDate TEXT,
    Version INTEGER NOT NULL DEFAULT 1
);

CREATE TABLE AffectedCIs (
    Id TEXT PRIMARY KEY,
    ReleaseTrainId TEXT NOT NULL REFERENCES ReleaseTrains(Id) ON DELETE CASCADE,
    CiName TEXT NOT NULL,
    CiExternalId TEXT,                                    -- CMDB sys_id when known
    Version INTEGER NOT NULL DEFAULT 1,
    UNIQUE (ReleaseTrainId, CiName)
);

CREATE TABLE DeploymentWindows (                          -- exactly one per train in v1
    Id TEXT PRIMARY KEY,
    ReleaseTrainId TEXT NOT NULL UNIQUE REFERENCES ReleaseTrains(Id) ON DELETE CASCADE,
    StartsAt TEXT NOT NULL,
    EndsAt TEXT NOT NULL,
    Version INTEGER NOT NULL DEFAULT 1,
    CHECK (EndsAt > StartsAt)
);

CREATE TABLE BundledProducts (
    Id TEXT PRIMARY KEY,
    ReleaseTrainId TEXT NOT NULL REFERENCES ReleaseTrains(Id) ON DELETE CASCADE,
    ProductName TEXT NOT NULL,
    VersionTag TEXT NOT NULL,
    ProjectCode TEXT NOT NULL,                            -- Jira project key or app code
    Version INTEGER NOT NULL DEFAULT 1,
    CatalogServiceId TEXT REFERENCES CatalogServices(Id), -- REOS-109: the service in the catalog this product is, when known
    UNIQUE (ReleaseTrainId, ProductName)
);

-- =====================================================================
-- 4. Gates, tasks, waivers, evidence
-- =====================================================================
CREATE TABLE StageGates (
    Id TEXT PRIMARY KEY,
    ReleaseTrainId TEXT NOT NULL REFERENCES ReleaseTrains(Id) ON DELETE CASCADE,
    GateName TEXT NOT NULL,
    GateClass TEXT NOT NULL DEFAULT 'Standard' CHECK (GateClass IN ('Standard','Compliance')),
    SequenceOrder INTEGER NOT NULL,
    OffsetDays INTEGER NOT NULL,
    DueOn TEXT NOT NULL,                                  -- computed: TargetReleaseDate - OffsetDays business days
    RequiredBeforeStatus TEXT NOT NULL DEFAULT 'Gated'
        CHECK (RequiredBeforeStatus IN ('Gated','Executing','Complete')),
    OwnerUserId TEXT REFERENCES Users(Id),
    OwnerTeamId TEXT REFERENCES Teams(Id),
    Status TEXT NOT NULL DEFAULT 'Pending'
        CHECK (Status IN ('Pending','InProgress','Certified','Failed','Waived')),
    CertifiedByUserId TEXT REFERENCES Users(Id),
    CertifiedAt TEXT,
    LastChangedByUserId TEXT REFERENCES Users(Id),        -- service sets on every write; trigger logs it
    LastChangedAt TEXT,                                   -- service sets from its clock (test clock in tests)
    Version INTEGER NOT NULL DEFAULT 1,
    TemplateLocked INTEGER NOT NULL DEFAULT 0 CHECK (TemplateLocked IN (0,1) AND (TemplateLocked = 0 OR GateClass = 'Compliance')),   -- RT7: a Compliance gate that came from an approved template; it cannot be removed or downgraded on the release (trg_Gate_TemplateLocked_*)
    UNIQUE (ReleaseTrainId, SequenceOrder),
    CHECK ((OwnerUserId IS NULL) <> (OwnerTeamId IS NULL)),
    CHECK ((Status IN ('Certified','Waived')) = (CertifiedByUserId IS NOT NULL AND CertifiedAt IS NOT NULL))
);

CREATE TABLE GateTransitions (                            -- append-only; source for gate cycle time
    Id INTEGER PRIMARY KEY AUTOINCREMENT,
    StageGateId TEXT NOT NULL REFERENCES StageGates(Id) ON DELETE CASCADE,
    FromStatus TEXT NOT NULL,
    ToStatus TEXT NOT NULL,
    ActorUserId TEXT REFERENCES Users(Id),
    OccurredAt TEXT NOT NULL
);

CREATE TABLE GateWaivers (
    Id TEXT PRIMARY KEY,
    StageGateId TEXT NOT NULL REFERENCES StageGates(Id) ON DELETE CASCADE,
    Reason TEXT NOT NULL CHECK (length(Reason) >= 20),
    RequestedByUserId TEXT NOT NULL REFERENCES Users(Id),
    ApprovedByUserId TEXT REFERENCES Users(Id),
    RequestedAt TEXT NOT NULL,
    ApprovedAt TEXT,
    Version INTEGER NOT NULL DEFAULT 1,
    DeclinedByUserId TEXT REFERENCES Users(Id) CHECK (DeclinedByUserId IS NULL OR ApprovedByUserId IS NULL),   -- REOS-113: a waiver is approved or declined, never both
    DeclinedAt TEXT CHECK ((DeclinedAt IS NULL) = (DeclinedByUserId IS NULL)),
    DeclineNote TEXT CHECK ((DeclinedAt IS NULL) = (DeclineNote IS NULL) AND (DeclineNote IS NULL OR length(trim(DeclineNote)) >= 1)),   -- a declined waiver says why
    CHECK (ApprovedByUserId IS NULL OR ApprovedByUserId <> RequestedByUserId)   -- D10 two distinct people
);

CREATE TABLE ChecklistTasks (
    Id TEXT PRIMARY KEY,
    StageGateId TEXT NOT NULL REFERENCES StageGates(Id) ON DELETE CASCADE,
    BundledProductId TEXT REFERENCES BundledProducts(Id) ON DELETE SET NULL,
    TaskDescription TEXT NOT NULL,
    OwnerUserId TEXT REFERENCES Users(Id),
    OwnerTeamId TEXT REFERENCES Teams(Id),
    IsCompleted INTEGER NOT NULL DEFAULT 0 CHECK (IsCompleted IN (0,1)),
    SequenceOrder INTEGER NOT NULL,
    CompletedAt TEXT,
    CompletedByUserId TEXT REFERENCES Users(Id),
    LastChangedByUserId TEXT REFERENCES Users(Id),        -- actor for cascaded decertify
    LastChangedAt TEXT,
    Version INTEGER NOT NULL DEFAULT 1,
    CHECK ((OwnerUserId IS NULL) <> (OwnerTeamId IS NULL)),
    CHECK ((IsCompleted = 1) = (CompletedAt IS NOT NULL AND CompletedByUserId IS NOT NULL))
);

CREATE TABLE Attachments (                                -- evidence; locked once its gate is certified
    Id TEXT PRIMARY KEY,
    ReleaseTrainId TEXT NOT NULL REFERENCES ReleaseTrains(Id) ON DELETE CASCADE,
    EntityType TEXT NOT NULL CHECK (EntityType IN ('Train','Gate','Task','RunbookStep','Blocker','GoNoGo','PIR')),
    EntityId TEXT NOT NULL,
    FileName TEXT NOT NULL,
    ContentType TEXT NOT NULL,
    SizeBytes INTEGER NOT NULL CHECK (SizeBytes > 0 AND SizeBytes <= 52428800),   -- 50 MB
    Sha256 TEXT NOT NULL CHECK (length(Sha256) = 64),
    StoragePath TEXT NOT NULL UNIQUE,
    UploadedByUserId TEXT NOT NULL REFERENCES Users(Id),
    UploadedAt TEXT NOT NULL,
    IsLocked INTEGER NOT NULL DEFAULT 0 CHECK (IsLocked IN (0,1))
);

-- =====================================================================
-- 5. Runbook: plan (steps) vs executions (per run; rehearsal or live)
-- =====================================================================
CREATE TABLE RunbookSteps (
    Id TEXT PRIMARY KEY,
    ReleaseTrainId TEXT NOT NULL REFERENCES ReleaseTrains(Id) ON DELETE CASCADE,
    BundledProductId TEXT REFERENCES BundledProducts(Id) ON DELETE SET NULL,
    StepCode TEXT NOT NULL,                               -- 'R-014', stable for dependency refs and CSV
    Section TEXT NOT NULL DEFAULT 'Deploy' CHECK (Section IN ('PreCheck','Deploy','Verify','Rollback','Hypercare')),
    Title TEXT NOT NULL,
    Instructions TEXT,
    OwnerUserId TEXT REFERENCES Users(Id),
    OwnerTeamId TEXT REFERENCES Teams(Id),
    PlannedStartAt TEXT NOT NULL,
    PlannedDurationMin INTEGER NOT NULL CHECK (PlannedDurationMin > 0),
    Version INTEGER NOT NULL DEFAULT 1,
    UNIQUE (ReleaseTrainId, StepCode),
    CHECK ((OwnerUserId IS NULL) <> (OwnerTeamId IS NULL))
);

CREATE TABLE StepDependencies (
    StepId TEXT NOT NULL REFERENCES RunbookSteps(Id) ON DELETE CASCADE,
    DependsOnStepId TEXT NOT NULL REFERENCES RunbookSteps(Id) ON DELETE CASCADE,
    PRIMARY KEY (StepId, DependsOnStepId),
    CHECK (StepId <> DependsOnStepId)                     -- longer cycles rejected in the domain service
);

CREATE TABLE RunbookRuns (
    Id TEXT PRIMARY KEY,
    ReleaseTrainId TEXT NOT NULL REFERENCES ReleaseTrains(Id) ON DELETE CASCADE,
    Mode TEXT NOT NULL CHECK (Mode IN ('Rehearsal','Live')),
    StartedAt TEXT NOT NULL,
    StartedByUserId TEXT NOT NULL REFERENCES Users(Id),
    EndedAt TEXT,
    Outcome TEXT CHECK (Outcome IN ('Completed','RolledBack','Aborted')),
    Version INTEGER NOT NULL DEFAULT 1,
    PausedAt TEXT CHECK (PausedAt IS NULL OR EndedAt IS NULL),   -- REOS-112: while set, no step of the run can start (service and trg_Step_RunPaused); ending the run clears it
    PausedByUserId TEXT REFERENCES Users(Id) CHECK ((PausedAt IS NULL) = (PausedByUserId IS NULL)),
    PauseReason TEXT CHECK ((PausedAt IS NULL) = (PauseReason IS NULL) AND (PauseReason IS NULL OR length(trim(PauseReason)) BETWEEN 1 AND 500))
);
CREATE UNIQUE INDEX UX_RunbookRuns_OneOpenLive ON RunbookRuns(ReleaseTrainId) WHERE Mode = 'Live' AND EndedAt IS NULL;

CREATE TABLE StepExecutions (                             -- actuals never overwrite the plan
    Id TEXT PRIMARY KEY,
    RunId TEXT NOT NULL REFERENCES RunbookRuns(Id) ON DELETE CASCADE,
    StepId TEXT NOT NULL REFERENCES RunbookSteps(Id) ON DELETE CASCADE,
    Status TEXT NOT NULL DEFAULT 'Scheduled' CHECK (Status IN ('Scheduled','Running','Done','Failed','Skipped')),
    ActualStartAt TEXT,
    ActualEndAt TEXT,
    ActorUserId TEXT REFERENCES Users(Id),
    Note TEXT,
    Version INTEGER NOT NULL DEFAULT 1,
    UNIQUE (RunId, StepId),
    CHECK ((Status IN ('Running','Done','Failed')) = (ActualStartAt IS NOT NULL)),
    CHECK ((Status IN ('Done','Failed')) = (ActualEndAt IS NOT NULL)),
    CHECK (Status <> 'Skipped' OR Note IS NOT NULL)      -- skip requires a comment
);

-- =====================================================================
-- 6. Blockers, known issues, go/no-go, PIR
-- =====================================================================
CREATE TABLE Blockers (
    Id TEXT PRIMARY KEY,
    ReleaseTrainId TEXT NOT NULL REFERENCES ReleaseTrains(Id) ON DELETE CASCADE,
    BundledProductId TEXT REFERENCES BundledProducts(Id) ON DELETE SET NULL,
    StageGateId TEXT REFERENCES StageGates(Id) ON DELETE SET NULL,
    Title TEXT NOT NULL,
    Severity TEXT NOT NULL CHECK (Severity IN ('Critical','High','Medium','Low')),
    OwnerUserId TEXT REFERENCES Users(Id),
    RaisedAt TEXT NOT NULL,
    ResolvedAt TEXT,
    Version INTEGER NOT NULL DEFAULT 1
);

CREATE TABLE KnownIssues (                                -- hypercare log
    Id TEXT PRIMARY KEY,
    ReleaseTrainId TEXT NOT NULL REFERENCES ReleaseTrains(Id) ON DELETE CASCADE,
    Title TEXT NOT NULL,
    Severity TEXT NOT NULL CHECK (Severity IN ('Critical','High','Medium','Low')),
    Workaround TEXT,
    Status TEXT NOT NULL DEFAULT 'Open' CHECK (Status IN ('Open','Accepted','Resolved')),
    ExternalKey TEXT,                                     -- incident/defect reference
    RaisedAt TEXT NOT NULL,
    ResolvedAt TEXT,
    Version INTEGER NOT NULL DEFAULT 1
);

CREATE TABLE GoNoGoDecisions (
    Id TEXT PRIMARY KEY,
    ReleaseTrainId TEXT NOT NULL REFERENCES ReleaseTrains(Id) ON DELETE CASCADE,
    Decision TEXT NOT NULL CHECK (Decision IN ('Go','NoGo','GoWithConditions')),
    DecidedByUserId TEXT NOT NULL REFERENCES Users(Id),
    DecidedAt TEXT NOT NULL,
    GateSnapshotJson TEXT NOT NULL CHECK (json_valid(GateSnapshotJson)),   -- gate states at the moment of decision
    Notes TEXT,
    NewTargetReleaseDate TEXT                              -- on NoGo
);

CREATE TABLE GoNoGoConditions (
    Id TEXT PRIMARY KEY,
    DecisionId TEXT NOT NULL REFERENCES GoNoGoDecisions(Id) ON DELETE CASCADE,
    Text TEXT NOT NULL,
    OwnerUserId TEXT NOT NULL REFERENCES Users(Id),
    ExpiresAt TEXT NOT NULL,                              -- conditions must expire
    ClosedAt TEXT,
    ClosedByUserId TEXT REFERENCES Users(Id),
    Version INTEGER NOT NULL DEFAULT 1
);

CREATE TABLE PostImplementationReviews (
    Id TEXT PRIMARY KEY,
    ReleaseTrainId TEXT NOT NULL UNIQUE REFERENCES ReleaseTrains(Id) ON DELETE CASCADE,
    RequiredReason TEXT NOT NULL,                         -- 'CloseCode=Unsuccessful', 'RollbackPerformed', 'Manual'
    Status TEXT NOT NULL DEFAULT 'Required' CHECK (Status IN ('Required','Scheduled','Held','Closed')),
    HeldAt TEXT,
    Summary TEXT,
    Version INTEGER NOT NULL DEFAULT 1
);

CREATE TABLE PirActions (
    Id TEXT PRIMARY KEY,
    PirId TEXT NOT NULL REFERENCES PostImplementationReviews(Id) ON DELETE CASCADE,
    Text TEXT NOT NULL,
    OwnerUserId TEXT NOT NULL REFERENCES Users(Id),
    DueOn TEXT NOT NULL,
    DoneAt TEXT,
    Version INTEGER NOT NULL DEFAULT 1
);

-- =====================================================================
-- 7. Freeze windows and baselines
-- =====================================================================
CREATE TABLE FreezeWindows (
    Id TEXT PRIMARY KEY,
    Name TEXT NOT NULL,
    Kind TEXT NOT NULL DEFAULT 'Freeze' CHECK (Kind IN ('Freeze','Chill')),
    StartsAt TEXT NOT NULL,
    EndsAt TEXT NOT NULL,
    ProductPattern TEXT,                                  -- NULL = all products; else GLOB on ProductName
    CreatedByUserId TEXT NOT NULL REFERENCES Users(Id),
    Version INTEGER NOT NULL DEFAULT 1,
    WorkspaceId TEXT NOT NULL DEFAULT 'default' REFERENCES Workspaces(Id),
    TenantId TEXT NOT NULL DEFAULT 'default' REFERENCES Tenants(Id),   -- UPGRADE 028 (REOS-199): the tenant that owns this row
    CHECK (EndsAt > StartsAt)
);

CREATE TABLE FreezeOverrides (
    Id TEXT PRIMARY KEY,
    FreezeWindowId TEXT NOT NULL REFERENCES FreezeWindows(Id) ON DELETE CASCADE,
    ReleaseTrainId TEXT NOT NULL REFERENCES ReleaseTrains(Id) ON DELETE CASCADE,
    Reason TEXT NOT NULL CHECK (length(Reason) >= 20),
    RequestedByUserId TEXT NOT NULL REFERENCES Users(Id),
    ApprovedByUserId TEXT NOT NULL REFERENCES Users(Id),
    ApprovedAt TEXT NOT NULL,
    ExpiresAt TEXT NOT NULL,                              -- TTL; no permanent exceptions
    CHECK (ApprovedByUserId <> RequestedByUserId),
    CHECK (ExpiresAt > ApprovedAt)                        -- renewal = a new row; lockout accepts any unexpired row
);

CREATE TABLE Baselines (                                  -- immutable snapshot at Code Freeze (D15)
    Id TEXT PRIMARY KEY,
    ReleaseTrainId TEXT NOT NULL UNIQUE REFERENCES ReleaseTrains(Id) ON DELETE CASCADE,   -- one per train in v1
    CapturedAt TEXT NOT NULL,
    CapturedAtGateId TEXT REFERENCES StageGates(Id),
    PlannedReleaseDate TEXT NOT NULL,
    SnapshotJson TEXT NOT NULL CHECK (json_valid(SnapshotJson)),   -- products, gates+DueOn, steps+planned times
    CapturedByUserId TEXT REFERENCES Users(Id)
);

-- =====================================================================
-- 8. Integrations and communications
-- =====================================================================
CREATE TABLE ExternalLinks (
    Id TEXT PRIMARY KEY,
    ReleaseTrainId TEXT NOT NULL REFERENCES ReleaseTrains(Id) ON DELETE CASCADE,
    EntityType TEXT NOT NULL CHECK (EntityType IN ('Train','Product','Gate','RunbookStep','Blocker','KnownIssue')),
    EntityId TEXT NOT NULL,
    SourceSystem TEXT NOT NULL CHECK (SourceSystem IN ('Jira','ServiceNow')),
    ExternalKey TEXT NOT NULL,
    ExpectedStatus TEXT,                                  -- what this app's state implies
    LastSyncedStatus TEXT,                                -- what the source system reports
    LastSyncedAt TEXT,
    SyncState TEXT NOT NULL DEFAULT 'Unsynced'
        CHECK (SyncState IN ('Unsynced','InSync','Mismatch','NotFound','AuthFailed')),
    Version INTEGER NOT NULL DEFAULT 1,
    UNIQUE (SourceSystem, ExternalKey, EntityType, EntityId)
);

CREATE TABLE SyncAlerts (
    Id TEXT PRIMARY KEY,
    ReleaseTrainId TEXT REFERENCES ReleaseTrains(Id) ON DELETE CASCADE,  -- NULL = system-wide. Every background failure lands here
    SourceSystem TEXT NOT NULL CHECK (SourceSystem IN ('Jira','ServiceNow','SyncEngine','Backup','Export','Webhook','Notifications','Deployment','Audit','Telemetry')),
    Kind TEXT NOT NULL CHECK (Kind IN ('AuthFailed','Unreachable','NotFound','Mismatch','RateLimited','ParseError','Stalled','BackupFailed','ExportFailed','DeliveryFailed','ControlFailed','IntegrityFailed','RetentionFailed')),
    Fingerprint TEXT NOT NULL,                            -- hash(system, kind, key); dedups repeats
    ErrorMessage TEXT NOT NULL,
    OccurrenceCount INTEGER NOT NULL DEFAULT 1,
    FirstOccurredAt TEXT NOT NULL,
    LastOccurredAt TEXT NOT NULL,
    IsResolved INTEGER NOT NULL DEFAULT 0 CHECK (IsResolved IN (0,1)),
    ResolvedAt TEXT,
    ResolvedByUserId TEXT REFERENCES Users(Id),
    Version INTEGER NOT NULL DEFAULT 1,
    WorkspaceId TEXT DEFAULT 'default' REFERENCES Workspaces(Id),   -- NULL = host-wide (backups); the fingerprint carries the workspace
    TenantId TEXT NOT NULL DEFAULT 'default' REFERENCES Tenants(Id)    -- UPGRADE 028 (REOS-199): the tenant that owns this row
);
CREATE UNIQUE INDEX UX_SyncAlerts_OpenFingerprint ON SyncAlerts(Fingerprint) WHERE IsResolved = 0;

CREATE TABLE WebhookDestinations (                       -- the URL's path is its token (Teams, Slack): never stored in clear (Q-053e)
    Id TEXT PRIMARY KEY,
    Name TEXT NOT NULL,
    Host TEXT NOT NULL CHECK (length(Host) BETWEEN 1 AND 300 AND Host NOT GLOB '*[/?#@ ]*'),   -- host[:port] only: what screens, alerts and audit rows show
    ProtectedUrl TEXT NOT NULL CHECK (ProtectedUrl LIKE 'CfDJ8%'),   -- ASP.NET Data Protection payload of the https URL; decrypted only by the senders
    UrlHmac TEXT NOT NULL UNIQUE CHECK (length(UrlHmac) = 64 AND UrlHmac NOT GLOB '*[^0-9a-f]*'),   -- HMAC-SHA256 (hex) of the normalised URL: one row per address
    Kind TEXT NOT NULL CHECK (Kind IN ('Teams','Slack','Generic')),
    Version INTEGER NOT NULL DEFAULT 1,
    WorkspaceId TEXT NOT NULL DEFAULT 'default' REFERENCES Workspaces(Id),   -- UrlHmac stays unique on the host: one address, one destination (Q-104a)
    TenantId TEXT NOT NULL DEFAULT 'default' REFERENCES Tenants(Id)    -- UPGRADE 028 (REOS-199): the tenant that owns this row
);

CREATE TABLE CommTemplates (                              -- per-train copy, editable
    Id TEXT PRIMARY KEY,
    ReleaseTrainId TEXT NOT NULL REFERENCES ReleaseTrains(Id) ON DELETE CASCADE,
    LibraryTemplateId TEXT REFERENCES CommTemplateLibrary(Id) ON DELETE SET NULL,
    StageGateId TEXT REFERENCES StageGates(Id) ON DELETE SET NULL,
    TemplateType TEXT NOT NULL,
    Audience TEXT NOT NULL,
    SubjectLine TEXT NOT NULL,
    MarkdownBody TEXT NOT NULL,
    Version INTEGER NOT NULL DEFAULT 1
);

CREATE TABLE CommSchedule (                               -- T-minus items; SentAt feeds the timeliness KPI
    Id TEXT PRIMARY KEY,
    ReleaseTrainId TEXT NOT NULL REFERENCES ReleaseTrains(Id) ON DELETE CASCADE,
    CommTemplateId TEXT NOT NULL REFERENCES CommTemplates(Id) ON DELETE CASCADE,
    DueAt TEXT NOT NULL,
    SentAt TEXT,
    DispatchId TEXT REFERENCES CommDispatches(Id),
    Version INTEGER NOT NULL DEFAULT 1
);

CREATE TABLE CommDispatches (
    Id TEXT PRIMARY KEY,
    CommTemplateId TEXT NOT NULL REFERENCES CommTemplates(Id) ON DELETE CASCADE,
    Channel TEXT NOT NULL CHECK (Channel IN ('Copy','Mailto','Webhook')),
    WebhookDestinationId TEXT REFERENCES WebhookDestinations(Id),
    HydratedSubject TEXT NOT NULL,
    HydratedBody TEXT NOT NULL,                           -- exact text sent, frozen for audit
    DispatchedByUserId TEXT NOT NULL REFERENCES Users(Id),
    DispatchedAt TEXT NOT NULL,
    IsRehearsal INTEGER NOT NULL DEFAULT 0 CHECK (IsRehearsal IN (0,1)),
    Outcome TEXT NOT NULL CHECK (Outcome IN ('Handed','Delivered','Failed')),
    CHECK ((Channel = 'Webhook') = (WebhookDestinationId IS NOT NULL))
);

CREATE TABLE Notifications (                              -- in-app inbox; escalation ladder
    Id TEXT PRIMARY KEY,
    UserId TEXT NOT NULL REFERENCES Users(Id) ON DELETE CASCADE,
    Kind TEXT NOT NULL,                                   -- GateEntered, GateReminder, GateOverdue, StepLate, SyncAlert, ...
    EntityType TEXT NOT NULL,
    EntityId TEXT NOT NULL,
    EscalationLevel INTEGER NOT NULL DEFAULT 0 CHECK (EscalationLevel BETWEEN 0 AND 2),
    Message TEXT NOT NULL,
    CreatedAt TEXT NOT NULL,
    ReadAt TEXT,
    Version INTEGER NOT NULL DEFAULT 1,
    WorkspaceId TEXT NOT NULL DEFAULT 'default' REFERENCES Workspaces(Id),
    TenantId TEXT NOT NULL DEFAULT 'default' REFERENCES Tenants(Id)    -- UPGRADE 028 (REOS-199): the tenant that owns this row
);

-- =====================================================================
-- 9. Session state, imports/exports, analytics snapshots, audit
-- =====================================================================
CREATE TABLE UserSessionState (
    UserId TEXT NOT NULL REFERENCES Users(Id) ON DELETE CASCADE,
    ClientId TEXT NOT NULL,                               -- per browser tab, from sessionStorage
    ActiveTrainId TEXT REFERENCES ReleaseTrains(Id) ON DELETE SET NULL,
    SchemaVersion INTEGER NOT NULL,
    UIStateJson TEXT NOT NULL CHECK (json_valid(UIStateJson) AND length(UIStateJson) <= 262144),
    LastActivityAt TEXT NOT NULL,
    PRIMARY KEY (UserId, ClientId)
);

CREATE TABLE ImportJobs (
    Id TEXT PRIMARY KEY,
    Kind TEXT NOT NULL CHECK (Kind IN ('Trains','Gates','Tasks','RunbookSteps','Products','Holidays','Users','Teams','ExternalLinks','Clients')),
    ReleaseTrainId TEXT REFERENCES ReleaseTrains(Id) ON DELETE SET NULL,
    FileName TEXT NOT NULL,
    Sha256 TEXT NOT NULL,
    RowCount INTEGER NOT NULL,
    ErrorCount INTEGER NOT NULL DEFAULT 0,
    ErrorsJson TEXT NOT NULL DEFAULT '[]' CHECK (json_valid(ErrorsJson)),   -- [{row, column, message}]
    Status TEXT NOT NULL CHECK (Status IN ('Previewed','Committed','Rejected','Expired')),
    UploadedByUserId TEXT NOT NULL REFERENCES Users(Id),
    CreatedAt TEXT NOT NULL,
    CommittedAt TEXT,
    Version INTEGER NOT NULL DEFAULT 1,
    WorkspaceId TEXT NOT NULL DEFAULT 'default' REFERENCES Workspaces(Id),
    TenantId TEXT NOT NULL DEFAULT 'default' REFERENCES Tenants(Id),   -- UPGRADE 028 (REOS-199): the tenant that owns this row
    CHECK (Status <> 'Committed' OR ErrorCount = 0)      -- a batch with any error never commits
);

CREATE TABLE ExportJobs (
    Id TEXT PRIMARY KEY,
    Kind TEXT NOT NULL CHECK (Kind IN ('ReleaseReportPdf','RunbookPdf','EvidencePackPdf','ScorecardPdf','Csv','Xlsx','Ics')),
    ReleaseTrainId TEXT REFERENCES ReleaseTrains(Id) ON DELETE SET NULL,
    Parameters TEXT NOT NULL DEFAULT '{}' CHECK (json_valid(Parameters)),
    FileName TEXT NOT NULL,
    Sha256 TEXT,
    StoragePath TEXT,
    RequestedByUserId TEXT NOT NULL REFERENCES Users(Id),
    CreatedAt TEXT NOT NULL,
    CompletedAt TEXT,
    Status TEXT NOT NULL DEFAULT 'Queued' CHECK (Status IN ('Queued','Running','Done','Failed')),
    Version INTEGER NOT NULL DEFAULT 1,
    WorkspaceId TEXT NOT NULL DEFAULT 'default' REFERENCES Workspaces(Id),
    TenantId TEXT NOT NULL DEFAULT 'default' REFERENCES Tenants(Id)    -- UPGRADE 028 (REOS-199): the tenant that owns this row
);

CREATE TABLE MetricSnapshots (                            -- written only when an evidence pack is generated (D16)
    Id INTEGER PRIMARY KEY AUTOINCREMENT,
    ExportJobId TEXT NOT NULL REFERENCES ExportJobs(Id) ON DELETE CASCADE,
    ReleaseTrainId TEXT REFERENCES ReleaseTrains(Id) ON DELETE SET NULL,
    MetricKey TEXT NOT NULL,
    Value REAL NOT NULL,
    PeriodStart TEXT,
    PeriodEnd TEXT,
    CapturedAt TEXT NOT NULL
);

CREATE TABLE IcsTokens (                                  -- per-user calendar feed secret (D21)
    Id TEXT PRIMARY KEY,
    UserId TEXT NOT NULL REFERENCES Users(Id) ON DELETE CASCADE,
    TokenSha256 TEXT NOT NULL UNIQUE CHECK (length(TokenSha256) = 64),   -- store the hash, never the token
    CreatedAt TEXT NOT NULL,
    RevokedAt TEXT,
    WorkspaceId TEXT NOT NULL DEFAULT 'default' REFERENCES Workspaces(Id),   -- one feed per person per workspace
    TenantId TEXT NOT NULL DEFAULT 'default' REFERENCES Tenants(Id)    -- UPGRADE 028 (REOS-199): the tenant that owns this row
);
CREATE UNIQUE INDEX UX_IcsTokens_ActivePerUser ON IcsTokens(WorkspaceId, UserId) WHERE RevokedAt IS NULL;

CREATE TABLE SessionRevocations (                         -- signed-out session ids, refused until the session would have ended anyway (Q-SEC-B5)
    SessionId TEXT PRIMARY KEY,                           -- random id stamped in the cookie ticket at sign-in
    UserId TEXT REFERENCES Users(Id) ON DELETE CASCADE,
    RevokedAt TEXT NOT NULL,
    ExpiresAt TEXT NOT NULL                               -- sign-in time + Auth:Session:AbsoluteHours; the row is pruned after it
);
CREATE INDEX IX_SessionRevocations_Expiry ON SessionRevocations(ExpiresAt);

CREATE TABLE ParsePreviews (                              -- bulk-parser previews, valid 30 min
    Id TEXT PRIMARY KEY,
    ReleaseTrainId TEXT NOT NULL REFERENCES ReleaseTrains(Id) ON DELETE CASCADE,
    UserId TEXT NOT NULL REFERENCES Users(Id),
    TrainVersion INTEGER NOT NULL,                        -- commit refused (409) if the train moved
    ResultJson TEXT NOT NULL CHECK (json_valid(ResultJson)),
    ErrorCount INTEGER NOT NULL,
    CreatedAt TEXT NOT NULL,
    ExpiresAt TEXT NOT NULL,
    CommittedAt TEXT,
    CHECK (CommittedAt IS NULL OR ErrorCount = 0)
);

CREATE TABLE ConnectorState (                             -- poller bookkeeping; secrets live in Data Protection (D12)
    SourceSystem TEXT NOT NULL CHECK (SourceSystem IN ('Jira','ServiceNow')),
    BaseUrl TEXT NOT NULL,
    IsEnabled INTEGER NOT NULL DEFAULT 1 CHECK (IsEnabled IN (0,1)),
    LastCycleStartedAt TEXT,
    LastCycleCompletedAt TEXT,
    LastSuccessAt TEXT,
    ConsecutiveFailures INTEGER NOT NULL DEFAULT 0,
    Version INTEGER NOT NULL DEFAULT 1,
    WorkspaceId TEXT NOT NULL DEFAULT 'default' REFERENCES Workspaces(Id),
    TenantId TEXT NOT NULL DEFAULT 'default' REFERENCES Tenants(Id),   -- UPGRADE 028 (REOS-199): the tenant that owns this row
    PRIMARY KEY (WorkspaceId, SourceSystem)
);

CREATE TABLE AuditEvents (
    Id INTEGER PRIMARY KEY AUTOINCREMENT,
    OccurredAt TEXT NOT NULL,
    ActorUserId TEXT,                                     -- NULL = system (scheduler, sync)
    ReleaseTrainId TEXT,
    EntityType TEXT NOT NULL,
    EntityId TEXT NOT NULL,
    Action TEXT NOT NULL,
    BeforeJson TEXT,
    AfterJson TEXT,
    WorkspaceId TEXT DEFAULT 'default',                   -- NULL = host-wide (accounts, backups); no foreign key, like ReleaseTrainId: the log outlives what it describes
    PrevHash TEXT CHECK (PrevHash IS NULL OR (length(PrevHash) = 64 AND PrevHash NOT GLOB '*[^0-9a-f]*')),   -- REOS-114: the previous row's Hash in this row's chain (a workspace, or the host-wide rows); written once by the app's sealer
    Hash TEXT CHECK ((Hash IS NULL) = (PrevHash IS NULL) AND (Hash IS NULL OR (length(Hash) = 64 AND Hash NOT GLOB '*[^0-9a-f]*'))),   -- SHA-256 over PrevHash and this row's canonical content; NULL until sealed
    TenantId TEXT NOT NULL DEFAULT 'default' REFERENCES Tenants(Id)    -- UPGRADE 028 (REOS-199): the tenant that owns this row
);

-- =====================================================================
-- 9b. Train milestones (named key dates; informational only)
-- =====================================================================
CREATE TABLE TrainMilestones (                            -- "Code complete", "UAT sign-off": never certified, never block a gate or train move
    Id TEXT PRIMARY KEY,
    ReleaseTrainId TEXT NOT NULL REFERENCES ReleaseTrains(Id) ON DELETE CASCADE,
    Name TEXT NOT NULL CHECK (length(trim(Name)) BETWEEN 1 AND 200),
    DueOn TEXT NOT NULL CHECK (date(DueOn) IS DueOn),    -- a calendar date 'YYYY-MM-DD'
    OwnerUserId TEXT REFERENCES Users(Id),                -- optional; at most one of user/team
    OwnerTeamId TEXT REFERENCES Teams(Id),
    Note TEXT CHECK (Note IS NULL OR length(Note) <= 2000),
    IsDone INTEGER NOT NULL DEFAULT 0 CHECK (IsDone IN (0,1)),
    DoneAt TEXT,
    DoneByUserId TEXT REFERENCES Users(Id),
    LastChangedByUserId TEXT REFERENCES Users(Id),
    LastChangedAt TEXT,
    Version INTEGER NOT NULL DEFAULT 1,
    OffsetDays INTEGER CHECK (OffsetDays IS NULL OR OffsetDays BETWEEN -365 AND 365),   -- RT7: set on a milestone that came from a template: calendar days from the target, so DueOn moves with it; NULL is a fixed date
    CHECK (OwnerUserId IS NULL OR OwnerTeamId IS NULL),
    CHECK ((IsDone = 1) = (DoneAt IS NOT NULL AND DoneByUserId IS NOT NULL))
);

-- =====================================================================
-- 9c. Release types, environments, service catalog, deployments (REOS-107, 109, 110; D42, D46)
-- =====================================================================
CREATE TABLE ReleaseTypes (                               -- RT1 (D46): a per-workspace list; the app seeds Beta, CERT, PenTest Cert and Production
    Id TEXT PRIMARY KEY,
    Name TEXT NOT NULL COLLATE NOCASE CHECK (length(trim(Name)) BETWEEN 1 AND 100),
    SortOrder INTEGER NOT NULL DEFAULT 0,
    DefaultTemplateId TEXT REFERENCES TrainTemplates(Id), -- a release of this type starts from it when none is named
    ArchivedAt TEXT,
    Version INTEGER NOT NULL DEFAULT 1,
    WorkspaceId TEXT NOT NULL DEFAULT 'default' REFERENCES Workspaces(Id),
    IsBeta INTEGER NOT NULL DEFAULT 0 CHECK (IsBeta IN (0,1)),   -- RT1 (D48): a release of this type carries its number, 1 to 3 (ReleaseTrains.BetaNumber); the seeded Beta type has it
    TenantId TEXT NOT NULL DEFAULT 'default' REFERENCES Tenants(Id),   -- UPGRADE 028 (REOS-199): the tenant that owns this row
    UNIQUE (WorkspaceId, Name)
);

CREATE TABLE ReleaseVersions (                            -- RT2 (D48): one product version; its releases (Beta 1 to 3, CERT, PenTest Cert, Production) are linked through ReleaseTrains.ReleaseVersionId
    Id TEXT PRIMARY KEY,
    Name TEXT NOT NULL COLLATE NOCASE CHECK (length(trim(Name)) BETWEEN 1 AND 100),
    ArchivedAt TEXT,
    Version INTEGER NOT NULL DEFAULT 1,
    CreatedAt TEXT NOT NULL,
    WorkspaceId TEXT NOT NULL DEFAULT 'default' REFERENCES Workspaces(Id),
    TenantId TEXT NOT NULL DEFAULT 'default' REFERENCES Tenants(Id),   -- UPGRADE 028 (REOS-199): the tenant that owns this row
    UNIQUE (WorkspaceId, Name)
);

CREATE TABLE Environments (                               -- B6: where releases land; Staging or Production
    Id TEXT PRIMARY KEY,
    Name TEXT NOT NULL COLLATE NOCASE CHECK (length(trim(Name)) BETWEEN 1 AND 100),
    Region TEXT CHECK (Region IS NULL OR length(trim(Region)) BETWEEN 1 AND 60),
    Kind TEXT NOT NULL CHECK (Kind IN ('Staging','Production')),
    SortOrder INTEGER NOT NULL DEFAULT 0,
    ControlWebhookDestinationId TEXT REFERENCES WebhookDestinations(Id),   -- D42: pause, promote and rollback call this destination; ReleaseOS holds no deployment-tool credentials
    ErrorRateMaxPct REAL CHECK (ErrorRateMaxPct IS NULL OR ErrorRateMaxPct BETWEEN 0 AND 100),   -- thresholds: a pushed sample beyond one is a breach
    LatencyP95MaxMs REAL CHECK (LatencyP95MaxMs IS NULL OR LatencyP95MaxMs >= 0),
    AvailabilityMinPct REAL CHECK (AvailabilityMinPct IS NULL OR AvailabilityMinPct BETWEEN 0 AND 100),
    SloAvailabilityPct REAL CHECK (SloAvailabilityPct IS NULL OR SloAvailabilityPct BETWEEN 0 AND 100),   -- service level objectives the environment is held to
    SloLatencyP95Ms REAL CHECK (SloLatencyP95Ms IS NULL OR SloLatencyP95Ms >= 0),
    SloErrorRatePct REAL CHECK (SloErrorRatePct IS NULL OR SloErrorRatePct BETWEEN 0 AND 100),
    ArchivedAt TEXT,
    LastChangedByUserId TEXT REFERENCES Users(Id),
    LastChangedAt TEXT,
    CreatedAt TEXT NOT NULL,
    Version INTEGER NOT NULL DEFAULT 1,
    WorkspaceId TEXT NOT NULL DEFAULT 'default' REFERENCES Workspaces(Id),
    ThresholdForSeconds INTEGER NOT NULL DEFAULT 120 CHECK (ThresholdForSeconds BETWEEN 0 AND 86400),   -- REOS-111: a threshold is breached when it is exceeded for this long (error rate above 0.5 % for 2 minutes)
    CanaryObservationSeconds INTEGER NOT NULL DEFAULT 600 CHECK (CanaryObservationSeconds BETWEEN 30 AND 86400),   -- how long a canary step is watched before the next promotion
    TenantId TEXT NOT NULL DEFAULT 'default' REFERENCES Tenants(Id),   -- UPGRADE 028 (REOS-199): the tenant that owns this row
    UNIQUE (WorkspaceId, Name)
);

CREATE TABLE Clients (                                    -- RT3 (D47): a per-workspace list of clients; Standard or OnDemand. Only an OnDemand client has a CERT environment (trg_Client_SegmentRules_*)
    Id TEXT PRIMARY KEY,
    Name TEXT NOT NULL COLLATE NOCASE CHECK (length(trim(Name)) BETWEEN 1 AND 200),
    Segment TEXT NOT NULL CHECK (Segment IN ('Standard','OnDemand')),
    CertEnvironmentId TEXT REFERENCES Environments(Id),   -- one of the workspace's environments; set exactly when Segment is OnDemand
    ArchivedAt TEXT,
    LastChangedByUserId TEXT REFERENCES Users(Id),
    LastChangedAt TEXT,
    CreatedAt TEXT NOT NULL,
    Version INTEGER NOT NULL DEFAULT 1,
    WorkspaceId TEXT NOT NULL DEFAULT 'default' REFERENCES Workspaces(Id),
    TenantId TEXT NOT NULL DEFAULT 'default' REFERENCES Tenants(Id),   -- UPGRADE 028 (REOS-199): the tenant that owns this row
    UNIQUE (WorkspaceId, Name)
);

CREATE TABLE ReleaseClientDates (                         -- RT4 (D47): an On-Demand client's date on a CERT or Production release. OfferedDate is ours (Standard date + Release:OnDemandOffsetDays when the row is made, and it moves with the release's date); ChosenDate is the client's own
    Id TEXT PRIMARY KEY,
    ReleaseTrainId TEXT NOT NULL REFERENCES ReleaseTrains(Id) ON DELETE CASCADE,
    ClientId TEXT NOT NULL REFERENCES Clients(Id),
    OfferedDate TEXT NOT NULL CHECK (date(OfferedDate) IS OfferedDate),   -- a calendar date 'YYYY-MM-DD'
    ChosenDate TEXT CHECK (date(ChosenDate) IS ChosenDate),               -- NULL = the client takes the offered date
    ChosenByUserId TEXT REFERENCES Users(Id),             -- who recorded the chosen date, and when (each change is also an AuditEvents row)
    ChosenAt TEXT,
    LastChangedByUserId TEXT REFERENCES Users(Id),
    LastChangedAt TEXT,
    CreatedAt TEXT NOT NULL,
    Version INTEGER NOT NULL DEFAULT 1,
    WorkspaceId TEXT NOT NULL DEFAULT 'default' REFERENCES Workspaces(Id),
    TenantId TEXT NOT NULL DEFAULT 'default' REFERENCES Tenants(Id),   -- UPGRADE 028 (REOS-199): the tenant that owns this row
    UNIQUE (ReleaseTrainId, ClientId),
    CHECK ((ChosenDate IS NULL) = (ChosenByUserId IS NULL) AND (ChosenDate IS NULL) = (ChosenAt IS NULL))
);

CREATE TABLE TrainEnvironments (                          -- a release's target environments; changes are audited on the train
    ReleaseTrainId TEXT NOT NULL REFERENCES ReleaseTrains(Id) ON DELETE CASCADE,
    EnvironmentId TEXT NOT NULL REFERENCES Environments(Id),
    PRIMARY KEY (ReleaseTrainId, EnvironmentId)
);

CREATE TABLE CatalogServices (                            -- B8: the service catalog (not the Services of the host); a train's products link to it
    Id TEXT PRIMARY KEY,
    ServiceKey TEXT NOT NULL COLLATE NOCASE CHECK (length(ServiceKey) BETWEEN 1 AND 60 AND ServiceKey NOT GLOB '*[^A-Za-z0-9._-]*'),   -- what the import and the ingest API name it by
    Name TEXT NOT NULL CHECK (length(trim(Name)) BETWEEN 1 AND 200),
    OwnerTeamId TEXT REFERENCES Teams(Id),
    Repository TEXT CHECK (Repository IS NULL OR length(trim(Repository)) BETWEEN 1 AND 300),
    ProjectCode TEXT CHECK (ProjectCode IS NULL OR length(trim(ProjectCode)) BETWEEN 1 AND 100),
    ArchivedAt TEXT,
    LastChangedByUserId TEXT REFERENCES Users(Id),
    LastChangedAt TEXT,
    CreatedAt TEXT NOT NULL,
    Version INTEGER NOT NULL DEFAULT 1,
    WorkspaceId TEXT NOT NULL DEFAULT 'default' REFERENCES Workspaces(Id),
    TenantId TEXT NOT NULL DEFAULT 'default' REFERENCES Tenants(Id),   -- UPGRADE 028 (REOS-199): the tenant that owns this row
    UNIQUE (WorkspaceId, ServiceKey)
);

CREATE TABLE IngestKeys (                                 -- REOS-110: per-workspace API keys for the push ingest API. Only the SHA-256 is kept (like IcsTokens): the key is shown once, at creation
    Id TEXT PRIMARY KEY,
    Name TEXT NOT NULL CHECK (length(trim(Name)) BETWEEN 1 AND 100),
    KeyPrefix TEXT NOT NULL CHECK (length(KeyPrefix) BETWEEN 4 AND 12),   -- the first characters, so a person can tell keys apart; not enough to use
    KeySha256 TEXT NOT NULL UNIQUE CHECK (length(KeySha256) = 64 AND KeySha256 NOT GLOB '*[^0-9a-f]*'),
    CreatedByUserId TEXT REFERENCES Users(Id),
    CreatedAt TEXT NOT NULL,
    LastUsedAt TEXT,                                      -- written at most once a minute, without a Version bump: last write wins
    RevokedAt TEXT,
    RevokedByUserId TEXT REFERENCES Users(Id),
    Version INTEGER NOT NULL DEFAULT 1,
    WorkspaceId TEXT NOT NULL DEFAULT 'default' REFERENCES Workspaces(Id),
    TenantId TEXT NOT NULL DEFAULT 'default' REFERENCES Tenants(Id),   -- UPGRADE 028 (REOS-199): the tenant that owns this row
    CHECK ((RevokedAt IS NULL) = (RevokedByUserId IS NULL))
);


CREATE TABLE ApiTokens (                                  -- REOS-162: scoped service tokens for the public API (/api/public/v1). Only the SHA-256 is kept (like IngestKeys): the token is shown once, at creation or rotation
    Id TEXT PRIMARY KEY,
    Name TEXT NOT NULL CHECK (length(trim(Name)) BETWEEN 1 AND 100),
    TokenPrefix TEXT NOT NULL CHECK (length(TokenPrefix) BETWEEN 4 AND 12),   -- the first characters, so a person can tell tokens apart; not enough to use
    TokenSha256 TEXT NOT NULL UNIQUE CHECK (length(TokenSha256) = 64 AND TokenSha256 NOT GLOB '*[^0-9a-f]*'),
    Scopes TEXT NOT NULL CHECK (length(Scopes) BETWEEN 1 AND 100 AND Scopes NOT GLOB '*[^a-z,]*' AND Scopes NOT GLOB ',*' AND Scopes NOT GLOB '*,' AND Scopes NOT GLOB '*,,*'),   -- comma list from read, write, approvals, deployments (the service checks the words)
    ExpiresAt TEXT,                                       -- NULL = does not expire
    OwnerUserId TEXT NOT NULL REFERENCES Users(Id),       -- the person the token acts as: their role in this workspace, as it is now, limits it; the audit actor
    CreatedAt TEXT NOT NULL,
    RotatedAt TEXT,
    LastUsedAt TEXT,                                      -- written at most once a minute, without a Version bump: last write wins
    RevokedAt TEXT,
    RevokedByUserId TEXT REFERENCES Users(Id),
    Version INTEGER NOT NULL DEFAULT 1,
    WorkspaceId TEXT NOT NULL DEFAULT 'default' REFERENCES Workspaces(Id),
    TenantId TEXT NOT NULL DEFAULT 'default' REFERENCES Tenants(Id),   -- UPGRADE 028 (REOS-199): the tenant that owns this row
    CHECK ((RevokedAt IS NULL) = (RevokedByUserId IS NULL)),
    CHECK (ExpiresAt IS NULL OR ExpiresAt > CreatedAt)
);
CREATE INDEX IX_ApiTokens_Workspace ON ApiTokens(WorkspaceId, RevokedAt);

CREATE TABLE IdempotencyKeys (                            -- REOS-163: a POST to the public API with an Idempotency-Key; a replay of the same key and request returns the stored result and runs nothing
    Id TEXT PRIMARY KEY,
    ApiTokenId TEXT NOT NULL REFERENCES ApiTokens(Id) ON DELETE CASCADE,
    KeyValue TEXT NOT NULL CHECK (length(KeyValue) BETWEEN 1 AND 255),
    RequestSha256 TEXT NOT NULL CHECK (length(RequestSha256) = 64 AND RequestSha256 NOT GLOB '*[^0-9a-f]*'),   -- method, path, query and body: the same key with another request is refused
    StatusCode INTEGER CHECK (StatusCode IS NULL OR StatusCode BETWEEN 100 AND 599),   -- NULL while the first request is still running
    ContentType TEXT,
    ResponseBody TEXT CHECK (ResponseBody IS NULL OR length(ResponseBody) <= 4194304),
    CreatedAt TEXT NOT NULL,
    ExpiresAt TEXT NOT NULL,
    WorkspaceId TEXT NOT NULL DEFAULT 'default' REFERENCES Workspaces(Id),
    TenantId TEXT NOT NULL DEFAULT 'default' REFERENCES Tenants(Id),   -- UPGRADE 028 (REOS-199): the tenant that owns this row
    UNIQUE (ApiTokenId, KeyValue),
    CHECK ((StatusCode IS NULL) = (ResponseBody IS NULL))
);
CREATE INDEX IX_IdempotencyKeys_Expires ON IdempotencyKeys(ExpiresAt);

CREATE TABLE Deployments (                                -- B7/D42: service x environment x version x strategy, pushed by the deployment tool
    Id TEXT PRIMARY KEY,
    ExternalId TEXT NOT NULL CHECK (length(ExternalId) BETWEEN 1 AND 200),   -- the tool's own id: a replay of the same id is the same deployment
    CatalogServiceId TEXT NOT NULL REFERENCES CatalogServices(Id),
    EnvironmentId TEXT NOT NULL REFERENCES Environments(Id),
    ReleaseTrainId TEXT REFERENCES ReleaseTrains(Id),
    RunId TEXT REFERENCES RunbookRuns(Id),                -- a run of that train
    ReleaseVersion TEXT NOT NULL CHECK (length(ReleaseVersion) BETWEEN 1 AND 100),
    Strategy TEXT NOT NULL DEFAULT 'Rolling' CHECK (Strategy IN ('Rolling','Canary','Atomic')),
    CanarySteps TEXT CHECK (CanarySteps IS NULL OR (json_valid(CanarySteps) AND json_type(CanarySteps) = 'array' AND length(CanarySteps) <= 500)),   -- traffic percentages, e.g. [5,25,50,100]
    State TEXT NOT NULL DEFAULT 'Queued' CHECK (State IN ('Queued','Running','Paused','Successful','Failed','RolledBack')),
    TrafficPercent REAL NOT NULL DEFAULT 0 CHECK (TrafficPercent BETWEEN 0 AND 100),
    ReadyPods INTEGER CHECK (ReadyPods IS NULL OR ReadyPods >= 0),
    DesiredPods INTEGER CHECK (DesiredPods IS NULL OR DesiredPods >= 0),
    StartedAt TEXT,
    FinishedAt TEXT,
    LastEventAt TEXT,
    IngestKeyId TEXT REFERENCES IngestKeys(Id),           -- the key that created it
    CreatedAt TEXT NOT NULL,
    UpdatedAt TEXT NOT NULL,
    Version INTEGER NOT NULL DEFAULT 1,
    WorkspaceId TEXT NOT NULL DEFAULT 'default' REFERENCES Workspaces(Id),
    StepStartedAt TEXT,                                   -- REOS-111: when the current canary step began (traffic last changed): the observation window runs from here
    AutoRollbackArmedAt TEXT,   -- REOS-112: set = a confirmed threshold breach calls the environment's rollback webhook, once per breach
    TenantId TEXT NOT NULL DEFAULT 'default' REFERENCES Tenants(Id),   -- UPGRADE 028 (REOS-199): the tenant that owns this row
    UNIQUE (WorkspaceId, ExternalId),
    CHECK (Strategy = 'Canary' OR CanarySteps IS NULL),
    CHECK (State NOT IN ('Running','Paused') OR StartedAt IS NOT NULL),
    CHECK ((State IN ('Successful','Failed','RolledBack')) = (FinishedAt IS NOT NULL))
);

CREATE TABLE DeploymentEvents (                           -- append-only; what the tool reported, in order. An integer id, like AuditEvents: events arrive many to the second, and the id is their order
    Id INTEGER PRIMARY KEY AUTOINCREMENT,
    DeploymentId TEXT NOT NULL REFERENCES Deployments(Id) ON DELETE CASCADE,
    OccurredAt TEXT NOT NULL,                             -- the tool's clock
    ReceivedAt TEXT NOT NULL,                             -- ours
    Level TEXT NOT NULL CHECK (Level IN ('Info','Warning','Error')),
    Message TEXT NOT NULL CHECK (length(Message) BETWEEN 1 AND 2000),
    ExternalId TEXT CHECK (ExternalId IS NULL OR length(ExternalId) BETWEEN 1 AND 200),   -- the tool's event id: a replay of it is dropped
    UNIQUE (DeploymentId, ExternalId)
);

-- =====================================================================
-- 9d. Telemetry, deployment control, approvals and the audit chain (REOS-111, 112, 113, 114; D42)
-- =====================================================================
CREATE TABLE MetricSamples (                              -- REOS-111: what the deployment tool pushed; kept for Telemetry:RetentionDays, then summarised into MetricRollups and dropped
    Id INTEGER PRIMARY KEY AUTOINCREMENT,
    DeploymentId TEXT NOT NULL REFERENCES Deployments(Id) ON DELETE CASCADE,
    Series TEXT NOT NULL CHECK (Series IN ('Canary','Stable')),
    SampledAt TEXT NOT NULL,                              -- the tool's clock
    ReceivedAt TEXT NOT NULL,                             -- ours
    ErrorRatePct REAL CHECK (ErrorRatePct IS NULL OR ErrorRatePct BETWEEN 0 AND 100),
    LatencyP95Ms REAL CHECK (LatencyP95Ms IS NULL OR LatencyP95Ms >= 0),
    AvailabilityPct REAL CHECK (AvailabilityPct IS NULL OR AvailabilityPct BETWEEN 0 AND 100),
    RequestCount INTEGER CHECK (RequestCount IS NULL OR RequestCount >= 0),
    WorkspaceId TEXT NOT NULL DEFAULT 'default' REFERENCES Workspaces(Id),
    TenantId TEXT NOT NULL DEFAULT 'default' REFERENCES Tenants(Id),   -- UPGRADE 028 (REOS-199): the tenant that owns this row
    UNIQUE (DeploymentId, Series, SampledAt),             -- a replayed sample is the same sample
    CHECK (ErrorRatePct IS NOT NULL OR LatencyP95Ms IS NOT NULL OR AvailabilityPct IS NOT NULL OR RequestCount IS NOT NULL)
);

CREATE TABLE MetricRollups (                              -- REOS-111: one row per deployment, series and hour for samples past retention: enough for SLO and error-budget maths
    DeploymentId TEXT NOT NULL REFERENCES Deployments(Id) ON DELETE CASCADE,
    Series TEXT NOT NULL CHECK (Series IN ('Canary','Stable')),
    BucketAt TEXT NOT NULL,                               -- the start of the UTC hour
    Samples INTEGER NOT NULL CHECK (Samples >= 1),
    ErrorRateAvgPct REAL,
    ErrorRateMaxPct REAL,
    LatencyP95AvgMs REAL,
    LatencyP95MaxMs REAL,
    AvailabilityAvgPct REAL,
    AvailabilityMinPct REAL,
    RequestCount INTEGER,
    WorkspaceId TEXT NOT NULL DEFAULT 'default' REFERENCES Workspaces(Id),
    TenantId TEXT NOT NULL DEFAULT 'default' REFERENCES Tenants(Id),   -- UPGRADE 028 (REOS-199): the tenant that owns this row
    PRIMARY KEY (DeploymentId, Series, BucketAt)
);

CREATE TABLE ThresholdBreaches (                          -- REOS-111: a metric beyond its environment's threshold. Watching until it has lasted ThresholdForSeconds, then confirmed; resolved by the first sample back inside
    Id TEXT PRIMARY KEY,
    DeploymentId TEXT NOT NULL REFERENCES Deployments(Id) ON DELETE CASCADE,
    Series TEXT NOT NULL CHECK (Series IN ('Canary','Stable')),
    Metric TEXT NOT NULL CHECK (Metric IN ('ErrorRate','LatencyP95','Availability')),
    ThresholdValue REAL NOT NULL,                         -- the threshold when the breach began
    ForSeconds INTEGER NOT NULL CHECK (ForSeconds >= 0),   -- the duration it had to last
    StartedAt TEXT NOT NULL,                              -- the sample time of the first sample beyond the threshold
    ConfirmedAt TEXT,                                     -- the sample time of the sample that completed the duration; NULL while Watching
    DetectedAt TEXT,                                      -- our clock when it was confirmed
    ResolvedAt TEXT,
    PeakValue REAL NOT NULL,
    LastValue REAL NOT NULL,
    SampleCount INTEGER NOT NULL DEFAULT 1 CHECK (SampleCount >= 1),
    Version INTEGER NOT NULL DEFAULT 1,
    WorkspaceId TEXT NOT NULL DEFAULT 'default' REFERENCES Workspaces(Id),
    TenantId TEXT NOT NULL DEFAULT 'default' REFERENCES Tenants(Id),   -- UPGRADE 028 (REOS-199): the tenant that owns this row
    CHECK ((ConfirmedAt IS NULL) = (DetectedAt IS NULL)),
    CHECK (ConfirmedAt IS NULL OR ConfirmedAt >= StartedAt),
    CHECK (ResolvedAt IS NULL OR ResolvedAt >= StartedAt)
);

CREATE TABLE DeploymentControlActions (                   -- REOS-112: pause, resume, promote and rollback calls to the environment's webhook, and what came of them. Id is the delivery id the receiver sees
    Id TEXT PRIMARY KEY,
    DeploymentId TEXT NOT NULL REFERENCES Deployments(Id) ON DELETE CASCADE,
    Action TEXT NOT NULL CHECK (Action IN ('Pause','Resume','Promote','Rollback')),
    Source TEXT NOT NULL CHECK (Source IN ('Manual','Automatic')),
    RequestedByUserId TEXT REFERENCES Users(Id),          -- NULL = the system (automatic rollback)
    RequestedAt TEXT NOT NULL,
    Reason TEXT CHECK (Reason IS NULL OR length(trim(Reason)) BETWEEN 1 AND 500),
    BreachId TEXT REFERENCES ThresholdBreaches(Id),       -- the breach an automatic rollback answers: one rollback per breach (UX_ControlActions_OneRollbackPerBreach)
    Status TEXT NOT NULL DEFAULT 'Pending' CHECK (Status IN ('Pending','Succeeded','Failed')),
    HttpStatus INTEGER CHECK (HttpStatus IS NULL OR HttpStatus BETWEEN 100 AND 599),
    ErrorMessage TEXT CHECK (ErrorMessage IS NULL OR length(ErrorMessage) <= 500),   -- never the URL: it is a secret
    CompletedAt TEXT,
    Version INTEGER NOT NULL DEFAULT 1,
    WorkspaceId TEXT NOT NULL DEFAULT 'default' REFERENCES Workspaces(Id),
    TenantId TEXT NOT NULL DEFAULT 'default' REFERENCES Tenants(Id),   -- UPGRADE 028 (REOS-199): the tenant that owns this row
    CHECK ((Source = 'Manual') = (RequestedByUserId IS NOT NULL)),
    CHECK ((Status = 'Pending') = (CompletedAt IS NULL)),
    CHECK (Status <> 'Failed' OR ErrorMessage IS NOT NULL),
    CHECK (BreachId IS NULL OR (Source = 'Automatic' AND Action = 'Rollback'))
);

CREATE TABLE ApprovalPolicies (                           -- REOS-113: which roles must approve a release going to an environment, by environment kind and risk tier
    Id TEXT PRIMARY KEY,
    Name TEXT NOT NULL COLLATE NOCASE CHECK (length(trim(Name)) BETWEEN 1 AND 100),
    EnvironmentKind TEXT CHECK (EnvironmentKind IS NULL OR EnvironmentKind IN ('Staging','Production')),   -- NULL = any environment
    MinRiskTier TEXT CHECK (MinRiskTier IS NULL OR MinRiskTier IN ('Low','Moderate','High','VeryHigh')),   -- NULL = any risk tier; else this tier and above
    RequireGatesCertified INTEGER NOT NULL DEFAULT 0 CHECK (RequireGatesCertified IN (0,1)),   -- policy check: every gate of the release is Certified or Waived
    RequireOpenWindow INTEGER NOT NULL DEFAULT 0 CHECK (RequireOpenWindow IN (0,1)),   -- policy check: the release has a deployment window that has not ended
    ArchivedAt TEXT,
    LastChangedByUserId TEXT REFERENCES Users(Id),
    LastChangedAt TEXT,
    CreatedAt TEXT NOT NULL,
    Version INTEGER NOT NULL DEFAULT 1,
    WorkspaceId TEXT NOT NULL DEFAULT 'default' REFERENCES Workspaces(Id),
    TenantId TEXT NOT NULL DEFAULT 'default' REFERENCES Tenants(Id),   -- UPGRADE 028 (REOS-199): the tenant that owns this row
    UNIQUE (WorkspaceId, Name)
);

CREATE TABLE ApprovalPolicyRequirements (                 -- the seats of a policy; replaced as a whole with the policy (its Version)
    Id TEXT PRIMARY KEY,
    PolicyId TEXT NOT NULL REFERENCES ApprovalPolicies(Id) ON DELETE CASCADE,
    Label TEXT NOT NULL COLLATE NOCASE CHECK (length(trim(Label)) BETWEEN 1 AND 100),   -- "Security reviewer", "SRE approver"
    EligibleKind TEXT NOT NULL CHECK (EligibleKind IN ('WorkspaceRole','ReleaseOwner','Team')),
    EligibleValue TEXT,                                   -- the workspace role, or the team's id; NULL for the release owner
    DueHours INTEGER NOT NULL DEFAULT 24 CHECK (DueHours BETWEEN 1 AND 720),
    SortOrder INTEGER NOT NULL DEFAULT 0,
    UNIQUE (PolicyId, Label),
    CHECK ((EligibleKind = 'ReleaseOwner') = (EligibleValue IS NULL)),
    CHECK (EligibleKind <> 'WorkspaceRole' OR EligibleValue IN ('Viewer','ReleaseManager','RTE','GovernanceOfficer'))
);

CREATE TABLE Approvals (                                  -- REOS-113: one request to take a release to an environment, created from the matching policies
    Id TEXT PRIMARY KEY,
    ReleaseTrainId TEXT NOT NULL REFERENCES ReleaseTrains(Id) ON DELETE CASCADE,
    EnvironmentId TEXT NOT NULL REFERENCES Environments(Id),
    Status TEXT NOT NULL DEFAULT 'Pending' CHECK (Status IN ('Pending','Approved','ChangesRequested','Cancelled')),
    Round INTEGER NOT NULL DEFAULT 1 CHECK (Round >= 1),   -- raised by each resubmit after Request changes
    RequestedByUserId TEXT NOT NULL REFERENCES Users(Id),
    RequestedAt TEXT NOT NULL,
    DueAt TEXT NOT NULL,                                  -- the earliest due time of its decisions
    DecidedAt TEXT,                                       -- when the last seat approved
    LastChangedByUserId TEXT REFERENCES Users(Id),
    LastChangedAt TEXT,
    Version INTEGER NOT NULL DEFAULT 1,
    WorkspaceId TEXT NOT NULL DEFAULT 'default' REFERENCES Workspaces(Id),
    TenantId TEXT NOT NULL DEFAULT 'default' REFERENCES Tenants(Id),   -- UPGRADE 028 (REOS-199): the tenant that owns this row
    CHECK ((Status = 'Approved') = (DecidedAt IS NOT NULL))
);

CREATE TABLE ApprovalDecisions (                          -- one per seat of an approval; the seat is copied from the policy, so a later policy edit does not change an approval under way
    Id TEXT PRIMARY KEY,
    ApprovalId TEXT NOT NULL REFERENCES Approvals(Id) ON DELETE CASCADE,
    Label TEXT NOT NULL COLLATE NOCASE,
    EligibleKind TEXT NOT NULL CHECK (EligibleKind IN ('WorkspaceRole','ReleaseOwner','Team')),
    EligibleValue TEXT,
    DueAt TEXT NOT NULL,
    Decision TEXT CHECK (Decision IS NULL OR Decision IN ('Approved','ChangesRequested')),
    DecidedByUserId TEXT REFERENCES Users(Id),
    DecidedAt TEXT,
    Note TEXT CHECK (Note IS NULL OR length(Note) <= 2000),
    Version INTEGER NOT NULL DEFAULT 1,
    UNIQUE (ApprovalId, Label),
    CHECK ((Decision IS NULL) = (DecidedByUserId IS NULL) AND (Decision IS NULL) = (DecidedAt IS NULL)),
    CHECK (Decision IS NULL OR Decision <> 'ChangesRequested' OR (Note IS NOT NULL AND length(trim(Note)) >= 1))   -- Request changes needs a note
);

CREATE TABLE AuditChainHeads (                            -- REOS-114: where each audit chain has been sealed to, and what the last check found; system-owned, last write wins
    ChainId TEXT PRIMARY KEY,                             -- the workspace's id, or '*' for the host-wide rows (AuditEvents.WorkspaceId NULL)
    LastId INTEGER NOT NULL,                              -- the last sealed AuditEvents row
    LastHash TEXT NOT NULL CHECK (length(LastHash) = 64),
    SealedCount INTEGER NOT NULL CHECK (SealedCount >= 0),
    SealedAt TEXT NOT NULL,
    VerifiedAt TEXT,
    VerifiedRows INTEGER,
    VerifiedStatus TEXT CHECK (VerifiedStatus IS NULL OR VerifiedStatus IN ('Verified','Failed')),
    FirstBadId INTEGER,
    FirstBadReason TEXT,
    CHECK ((VerifiedStatus IS NULL) = (VerifiedAt IS NULL))
);

-- >>> UPGRADE 015 (REOS-164, D61): outbound webhooks. TABLES. Delimited so a merge with another session's block is a paste. >>>
CREATE TABLE WebhookSubscriptions (                       -- where a workspace's events are posted. The address is a secret like WebhookDestinations.Url (Teams/Slack put a token in the path): Data Protection payload + keyed hash. The HMAC signing secret is NOT here at all: it lives in a Data Protection file (rule 11) and is shown once
    Id TEXT PRIMARY KEY,
    Name TEXT NOT NULL CHECK (length(trim(Name)) BETWEEN 1 AND 100),
    ProtectedUrl TEXT NOT NULL CHECK (length(ProtectedUrl) BETWEEN 1 AND 8192),
    UrlHmac TEXT NOT NULL CHECK (length(UrlHmac) = 64 AND UrlHmac NOT GLOB '*[^0-9a-f]*'),   -- keyed hash of the normalised URL: the same address twice in a workspace is refused
    Host TEXT NOT NULL CHECK (length(Host) BETWEEN 1 AND 255),   -- the only part of the address that screens, alerts and audit rows may show
    EventTypes TEXT NOT NULL CHECK (length(EventTypes) BETWEEN 1 AND 1000 AND EventTypes NOT GLOB '*[^a-z._,*]*' AND EventTypes NOT GLOB ',*' AND EventTypes NOT GLOB '*,' AND EventTypes NOT GLOB '*,,*'),   -- comma list from the catalogue in code (WebhookCatalog), or '*' for every event. The service checks the words
    Status TEXT NOT NULL DEFAULT 'Active' CHECK (Status IN ('Active','Paused')),   -- Paused keeps the subscription and its log but queues nothing new
    SecretVersion INTEGER NOT NULL DEFAULT 1 CHECK (SecretVersion >= 1),   -- how many secrets this subscription has had; sent as a header so a receiver knows which to verify with
    SecretRotatedAt TEXT,
    CreatedByUserId TEXT NOT NULL REFERENCES Users(Id),
    CreatedAt TEXT NOT NULL,
    LastChangedByUserId TEXT REFERENCES Users(Id),
    LastChangedAt TEXT,
    Version INTEGER NOT NULL DEFAULT 1,
    WorkspaceId TEXT NOT NULL DEFAULT 'default' REFERENCES Workspaces(Id),
    TenantId TEXT NOT NULL DEFAULT 'default' REFERENCES Tenants(Id),   -- UPGRADE 028 (REOS-199): the tenant that owns this row
    UNIQUE (WorkspaceId, UrlHmac)
);

CREATE TABLE WebhookDeliveries (                          -- the outbox AND the delivery log: one row per event per subscription, written in the transaction that writes the audit row (rule 3). At-least-once: Pending until a 2xx, retried with backoff, DeadLetter when the attempts are used up
    Id TEXT PRIMARY KEY,                                  -- the X-ReleaseOS-Delivery header: stable across retries, so a receiver can drop a repeat
    SubscriptionId TEXT NOT NULL REFERENCES WebhookSubscriptions(Id) ON DELETE CASCADE,
    EventId TEXT NOT NULL CHECK (length(EventId) BETWEEN 1 AND 64),   -- the event (the audit row it came from): the same for every subscription and for a replay
    EventType TEXT NOT NULL CHECK (length(EventType) BETWEEN 1 AND 60 AND EventType NOT GLOB '*[^a-z._]*'),
    AuditEventId INTEGER,                                 -- AuditEvents.Id; no foreign key, like ReleaseTrainId there: the log outlives what it describes
    PayloadJson TEXT NOT NULL CHECK (length(PayloadJson) BETWEEN 2 AND 65536),   -- the exact body that is signed and posted; never a secret
    Status TEXT NOT NULL DEFAULT 'Pending' CHECK (Status IN ('Pending','Delivered','DeadLetter')),
    AttemptCount INTEGER NOT NULL DEFAULT 0 CHECK (AttemptCount >= 0),
    NextAttemptAt TEXT,                                   -- set while Pending: the earliest time the sender may try again
    LastAttemptAt TEXT,
    LastStatusCode INTEGER CHECK (LastStatusCode IS NULL OR LastStatusCode BETWEEN 100 AND 599),
    LastError TEXT CHECK (LastError IS NULL OR length(LastError) <= 500),   -- a short reason without the address
    DeliveredAt TEXT,
    FinishedAt TEXT,                                      -- when it became Delivered or DeadLetter
    ReplayOfDeliveryId TEXT REFERENCES WebhookDeliveries(Id) ON DELETE SET NULL,   -- a replay is a NEW row (new delivery id, same event id) that points at the one it repeats
    CreatedAt TEXT NOT NULL,
    Version INTEGER NOT NULL DEFAULT 1,
    WorkspaceId TEXT NOT NULL DEFAULT 'default' REFERENCES Workspaces(Id),
    TenantId TEXT NOT NULL DEFAULT 'default' REFERENCES Tenants(Id),   -- UPGRADE 028 (REOS-199): the tenant that owns this row
    CHECK ((Status = 'Pending') = (NextAttemptAt IS NOT NULL)),
    CHECK ((Status = 'Delivered') = (DeliveredAt IS NOT NULL)),
    CHECK ((Status = 'Pending') = (FinishedAt IS NULL))
);

CREATE TABLE WebhookDeliveryAttempts (                    -- one row per try: what the receiver answered, how long it took. Never the address, never a body
    Id TEXT PRIMARY KEY,
    DeliveryId TEXT NOT NULL REFERENCES WebhookDeliveries(Id) ON DELETE CASCADE,
    AttemptNo INTEGER NOT NULL CHECK (AttemptNo >= 1),
    AttemptedAt TEXT NOT NULL,
    StatusCode INTEGER CHECK (StatusCode IS NULL OR StatusCode BETWEEN 100 AND 599),   -- NULL = no answer (timeout, refused, blocked)
    DurationMs INTEGER NOT NULL DEFAULT 0 CHECK (DurationMs >= 0),
    Error TEXT CHECK (Error IS NULL OR length(Error) <= 500),
    WorkspaceId TEXT NOT NULL DEFAULT 'default' REFERENCES Workspaces(Id),
    TenantId TEXT NOT NULL DEFAULT 'default' REFERENCES Tenants(Id),   -- UPGRADE 028 (REOS-199): the tenant that owns this row
    UNIQUE (DeliveryId, AttemptNo)
);
-- <<< UPGRADE 015 TABLES <<<

-- >>> REOS-175 + REOS-177 (D56, D63): CAB module data model. Own block. Reachable only while the 'cab' module is enabled in the workspace (the API guard answers 404 otherwise); the tables exist and are empty with the module off.
-- Version-exempt (append-only): CabDecisions. Roots with WorkspaceId: ChangeRequests, CabMeetings. Children take their workspace from the parent: CabAgendaItems, CabAttendees, CabDecisions.
CREATE TABLE ChangeRequests (                             -- a change request: Standard, Normal or Emergency; linked to a release and a Go/No-Go decision. Never deleted: cancel it
    Id TEXT PRIMARY KEY,
    WorkspaceId TEXT NOT NULL DEFAULT 'default' REFERENCES Workspaces(Id),
    ChangeKey TEXT NOT NULL CHECK (length(ChangeKey) BETWEEN 1 AND 40),   -- CHG-0001, numbered per workspace by the service
    Title TEXT NOT NULL CHECK (length(trim(Title)) BETWEEN 1 AND 200),
    Description TEXT CHECK (Description IS NULL OR length(Description) <= 4000),
    ChangeType TEXT NOT NULL CHECK (ChangeType IN ('Standard','Normal','Emergency')),
    Status TEXT NOT NULL DEFAULT 'Draft' CHECK (Status IN ('Draft','Submitted','Approved','Rejected','Implemented','Closed','Cancelled')),
    RiskLevel TEXT NOT NULL DEFAULT 'Medium' CHECK (RiskLevel IN ('Low','Medium','High','Critical')),
    RiskFactors TEXT CHECK (RiskFactors IS NULL OR length(RiskFactors) <= 4000),   -- free text for now; REOS-176 shows the visible risk rules
    RequestedByUserId TEXT NOT NULL REFERENCES Users(Id), -- the requester: cannot approve or reject this change (REOS-177)
    CreatedByUserId TEXT NOT NULL REFERENCES Users(Id),   -- who keyed it in; differs from the requester when raised on someone's behalf. Also counts as "requested" for the chair rule (REOS-177)
    ReleaseTrainId TEXT REFERENCES ReleaseTrains(Id) ON DELETE SET NULL,
    GoNoGoDecisionId TEXT REFERENCES GoNoGoDecisions(Id) ON DELETE SET NULL,
    PlannedStartAt TEXT,                                  -- UTC; both or neither
    PlannedEndAt TEXT,
    RollbackNote TEXT CHECK (RollbackNote IS NULL OR length(RollbackNote) <= 4000),
    SubmittedAt TEXT,
    DecidedByUserId TEXT REFERENCES Users(Id),            -- the person whose decision moved it to Approved or Rejected (same pattern as TrainTemplates.ApprovedByUserId)
    DecidedAt TEXT,
    ImplementedAt TEXT,
    ClosedAt TEXT,
    CreatedAt TEXT NOT NULL,
    LastChangedByUserId TEXT REFERENCES Users(Id),
    LastChangedAt TEXT,
    Version INTEGER NOT NULL DEFAULT 1,
    TenantId TEXT NOT NULL DEFAULT 'default' REFERENCES Tenants(Id),   -- UPGRADE 028 (REOS-199): the tenant that owns this row
    UNIQUE (WorkspaceId, ChangeKey),
    CHECK ((PlannedStartAt IS NULL) = (PlannedEndAt IS NULL)),
    CHECK (PlannedEndAt IS NULL OR PlannedEndAt > PlannedStartAt),
    CHECK ((DecidedByUserId IS NULL) = (DecidedAt IS NULL)),
    CHECK (Status NOT IN ('Approved','Rejected') OR DecidedByUserId IS NOT NULL)
);

CREATE TABLE CabMeetings (                                -- a CAB meeting: a chair, a time window, an agenda of changes, attendees and recorded decisions
    Id TEXT PRIMARY KEY,
    WorkspaceId TEXT NOT NULL DEFAULT 'default' REFERENCES Workspaces(Id),
    Title TEXT NOT NULL CHECK (length(trim(Title)) BETWEEN 1 AND 200),
    StartsAt TEXT NOT NULL,                               -- UTC
    EndsAt TEXT NOT NULL,
    ChairUserId TEXT NOT NULL REFERENCES Users(Id),
    Status TEXT NOT NULL DEFAULT 'Planned' CHECK (Status IN ('Planned','InProgress','Completed','Cancelled')),
    Location TEXT CHECK (Location IS NULL OR length(Location) <= 200),
    Minutes TEXT CHECK (Minutes IS NULL OR length(Minutes) <= 8000),
    CreatedByUserId TEXT NOT NULL REFERENCES Users(Id),
    CreatedAt TEXT NOT NULL,
    LastChangedByUserId TEXT REFERENCES Users(Id),
    LastChangedAt TEXT,
    Version INTEGER NOT NULL DEFAULT 1,
    SeriesId TEXT REFERENCES CabMeetingSeries(Id),        -- UPGRADE 020 (REOS-178): the series it was made by, NULL for a single meeting
    SeriesIndex INTEGER CHECK (SeriesIndex IS NULL OR SeriesIndex >= 1),   -- UPGRADE 020: 1 for the first meeting of the series
    TenantId TEXT NOT NULL DEFAULT 'default' REFERENCES Tenants(Id),   -- UPGRADE 028 (REOS-199): the tenant that owns this row
    CHECK (EndsAt > StartsAt)
);

CREATE TABLE CabAgendaItems (                             -- a change put in front of a meeting
    Id TEXT PRIMARY KEY,
    MeetingId TEXT NOT NULL REFERENCES CabMeetings(Id) ON DELETE CASCADE,
    ChangeRequestId TEXT NOT NULL REFERENCES ChangeRequests(Id),
    SequenceOrder INTEGER NOT NULL CHECK (SequenceOrder >= 1),
    Notes TEXT CHECK (Notes IS NULL OR length(Notes) <= 2000),
    LastChangedByUserId TEXT REFERENCES Users(Id),
    LastChangedAt TEXT,
    Version INTEGER NOT NULL DEFAULT 1,
    UNIQUE (MeetingId, ChangeRequestId)
);

CREATE TABLE CabAttendees (                               -- who is invited and who came; the chair is the meeting's ChairUserId and also has a row
    MeetingId TEXT NOT NULL REFERENCES CabMeetings(Id) ON DELETE CASCADE,
    UserId TEXT NOT NULL REFERENCES Users(Id),
    AttendeeRole TEXT NOT NULL DEFAULT 'Member' CHECK (AttendeeRole IN ('Member','Guest')),
    Attendance TEXT NOT NULL DEFAULT 'Invited' CHECK (Attendance IN ('Invited','Attended','Absent')),
    LastChangedByUserId TEXT REFERENCES Users(Id),
    LastChangedAt TEXT,
    Version INTEGER NOT NULL DEFAULT 1,
    Response TEXT NOT NULL DEFAULT 'NoResponse' CHECK (Response IN ('NoResponse','Accepted','Declined','Tentative')),   -- UPGRADE 020 (REOS-178): the person's answer to the invitation; Attendance above is what happened at the meeting
    RespondedAt TEXT,                                     -- UPGRADE 020: when they answered (UTC), NULL until they do
    InvitedAt TEXT,                                       -- UPGRADE 020: when the invitation went out (UTC), NULL for a row written before invitations existed
    PRIMARY KEY (MeetingId, UserId)
);

CREATE TABLE CabDecisions (                               -- one person's recorded decision on a change; immutable. Approved or Rejected by someone other than the requester (REOS-177), or Deferred
    Id TEXT PRIMARY KEY,
    ChangeRequestId TEXT NOT NULL REFERENCES ChangeRequests(Id),
    MeetingId TEXT REFERENCES CabMeetings(Id) ON DELETE SET NULL,   -- null when decided outside a meeting (Emergency review, Standard change)
    Decision TEXT NOT NULL CHECK (Decision IN ('Approved','Rejected','Deferred')),
    Retroactive INTEGER NOT NULL DEFAULT 0 CHECK (Retroactive IN (0, 1)),   -- 1 = the review of an Emergency change that was implemented first
    Rationale TEXT CHECK (Rationale IS NULL OR length(Rationale) <= 2000),
    DecidedByUserId TEXT NOT NULL REFERENCES Users(Id),
    DecidedAt TEXT NOT NULL,
    CHECK (Retroactive = 0 OR Decision <> 'Deferred')
);

CREATE INDEX IX_ChangeRequests_Workspace ON ChangeRequests(WorkspaceId, Status, PlannedStartAt);
CREATE INDEX IX_ChangeRequests_Train ON ChangeRequests(ReleaseTrainId) WHERE ReleaseTrainId IS NOT NULL;
CREATE INDEX IX_CabMeetings_Workspace ON CabMeetings(WorkspaceId, StartsAt);
CREATE INDEX IX_CabAgenda_Change ON CabAgendaItems(ChangeRequestId);
CREATE INDEX IX_CabDecisions_Change ON CabDecisions(ChangeRequestId, DecidedAt);
-- <<< REOS-175 + REOS-177

-- >>> UPGRADE 017 (REOS-184, D58): AI audit trail and AI inventory. TABLES. Delimited so a merge with another session's block is a paste. >>>
-- AI output lives ONLY here, apart from every status-bearing row: nothing in these tables is a Status that any gate, train or run reads, and no column points at one with a foreign key (SubjectType/SubjectId and ReleaseTrainId are plain references, like AuditEvents.ReleaseTrainId).
-- Each call to the AI platform is one AiActions row, written by the AI action log in the transaction that writes its audit row (rule 3); the human decision is added once (Pending > Accepted | Edited | Rejected), after which the row never changes again.
CREATE TABLE AiActions (                                  -- one AI-assisted action: what was asked (hashes, not customer text), which model answered, what it said, who asked, and what the human decided. Never edited, never deleted
    Id TEXT PRIMARY KEY,
    WorkspaceId TEXT NOT NULL DEFAULT 'default' REFERENCES Workspaces(Id),
    Feature TEXT NOT NULL CHECK (length(Feature) BETWEEN 1 AND 60 AND Feature NOT GLOB '*[^a-z0-9-]*'),   -- the registry is in code (AiFeatures): 'risk-score', 'release-notes-draft', ...
    Provider TEXT NOT NULL CHECK (length(Provider) BETWEEN 1 AND 40),
    Model TEXT CHECK (Model IS NULL OR length(Model) BETWEEN 1 AND 100),               -- the model the feature was routed to; NULL when none was configured
    ServedModel TEXT CHECK (ServedModel IS NULL OR length(ServedModel) BETWEEN 1 AND 100),   -- the exact model version the provider says answered, when it says
    PromptTemplateVersion TEXT NOT NULL CHECK (length(PromptTemplateVersion) BETWEEN 1 AND 60),   -- 'risk-score/1': the version of the prompt text the feature used; 'untracked' when the caller did not say
    PromptHash TEXT CHECK (PromptHash IS NULL OR (length(PromptHash) = 64 AND PromptHash NOT GLOB '*[^0-9a-f]*')),   -- SHA-256 of the system prompt as sent (after redaction)
    InputRefsJson TEXT NOT NULL DEFAULT '[]' CHECK (length(InputRefsJson) BETWEEN 2 AND 20000),   -- [{label, class, sha256, chars}] one per context item: references and hashes, never the text
    InputHash TEXT CHECK (InputHash IS NULL OR (length(InputHash) = 64 AND InputHash NOT GLOB '*[^0-9a-f]*')),   -- SHA-256 over everything sent (system, instruction, context), after redaction
    Outcome TEXT NOT NULL CHECK (Outcome IN ('Completed','ModuleOff','KillSwitch','WorkspacePaused','OptedOut','NotConfigured','NoKey','Blocked','TimedOut','ProviderError')),   -- AiOutcome. A refusal is recorded too: the trail shows what was NOT sent
    Detail TEXT CHECK (Detail IS NULL OR length(Detail) <= 500),   -- why a call was refused or failed; never prompt text
    OutputText TEXT CHECK (OutputText IS NULL OR length(OutputText) <= 200000),        -- the draft, exactly as the model returned it; only for a Completed call
    OutputHash TEXT CHECK (OutputHash IS NULL OR (length(OutputHash) = 64 AND OutputHash NOT GLOB '*[^0-9a-f]*')),
    InputTokens INTEGER NOT NULL DEFAULT 0 CHECK (InputTokens >= 0),
    OutputTokens INTEGER NOT NULL DEFAULT 0 CHECK (OutputTokens >= 0),
    CacheReadTokens INTEGER NOT NULL DEFAULT 0 CHECK (CacheReadTokens >= 0),
    CacheWriteTokens INTEGER NOT NULL DEFAULT 0 CHECK (CacheWriteTokens >= 0),
    Attempts INTEGER NOT NULL DEFAULT 0 CHECK (Attempts >= 0),
    Redactions INTEGER NOT NULL DEFAULT 0 CHECK (Redactions >= 0),
    Batch INTEGER NOT NULL DEFAULT 0 CHECK (Batch IN (0, 1)),
    SubjectType TEXT CHECK (SubjectType IS NULL OR length(SubjectType) BETWEEN 1 AND 40),   -- what the action is about ('Train', 'Gate', ...): a reference, no foreign key
    SubjectId TEXT CHECK (SubjectId IS NULL OR length(SubjectId) BETWEEN 1 AND 64),
    ReleaseTrainId TEXT,                                  -- no foreign key, like AuditEvents.ReleaseTrainId: the trail outlives what it describes
    RequestedByUserId TEXT REFERENCES Users(Id),          -- who asked; NULL = the system (a scheduled or batch run)
    RequestedAt TEXT NOT NULL,
    Decision TEXT NOT NULL DEFAULT 'Pending' CHECK (Decision IN ('Pending','Accepted','Edited','Rejected','NotApplicable')),   -- NotApplicable = there was no draft to decide on (a refused or failed call)
    FinalText TEXT CHECK (FinalText IS NULL OR length(FinalText) <= 200000),           -- the human edit; set only when Decision = 'Edited'. Accepted means the draft was used as it stood
    FinalHash TEXT CHECK (FinalHash IS NULL OR (length(FinalHash) = 64 AND FinalHash NOT GLOB '*[^0-9a-f]*')),
    DecisionNote TEXT CHECK (DecisionNote IS NULL OR length(DecisionNote) <= 1000),
    DecidedByUserId TEXT REFERENCES Users(Id),
    DecidedAt TEXT,
    LastChangedByUserId TEXT REFERENCES Users(Id),
    LastChangedAt TEXT,
    Version INTEGER NOT NULL DEFAULT 1,
    TenantId TEXT NOT NULL DEFAULT 'default' REFERENCES Tenants(Id),   -- UPGRADE 028 (REOS-199): the tenant that owns this row
    CHECK ((SubjectType IS NULL) = (SubjectId IS NULL)),
    CHECK ((Outcome = 'Completed') = (OutputText IS NOT NULL)),
    CHECK ((OutputText IS NULL) = (OutputHash IS NULL)),
    CHECK ((Outcome = 'Completed') = (Decision <> 'NotApplicable')),
    CHECK ((Decision IN ('Pending','NotApplicable')) = (DecidedAt IS NULL)),
    CHECK ((Decision IN ('Pending','NotApplicable')) = (DecidedByUserId IS NULL)),
    CHECK ((Decision = 'Edited') = (FinalText IS NOT NULL)),
    CHECK ((FinalText IS NULL) = (FinalHash IS NULL)),
    CHECK (Decision <> 'Edited' OR FinalHash <> OutputHash),
    CHECK (Outcome NOT IN ('Completed','TimedOut','ProviderError') OR InputHash IS NOT NULL)
);

CREATE TABLE AiWorkspaceSettings (                        -- the workspace's AI controls, kept across restarts: the workspace kill switch (Paused) and the opt-out. No row means both are off. Child of Workspaces like WorkspaceModules: no trigger, the service writes WorkspaceId
    WorkspaceId TEXT PRIMARY KEY REFERENCES Workspaces(Id) ON DELETE CASCADE,
    Paused INTEGER NOT NULL DEFAULT 0 CHECK (Paused IN (0, 1)),
    OptedOut INTEGER NOT NULL DEFAULT 0 CHECK (OptedOut IN (0, 1)),
    LastChangedByUserId TEXT REFERENCES Users(Id),
    LastChangedAt TEXT,
    Version INTEGER NOT NULL DEFAULT 1,
    TenantId TEXT NOT NULL DEFAULT 'default' REFERENCES Tenants(Id)    -- UPGRADE 028 (REOS-199): the tenant that owns this row
);
-- <<< UPGRADE 017 TABLES <<<

-- >>> UPGRADE 018 (REOS-185, D57, D58): AI allowance, usage ledger and caps. TABLES. Delimited so a merge with another session's block is a paste. >>>
-- AI cost can never surprise the customer or us. Money is whole micro-US-dollars (1 USD = 1,000,000; a credit is 10,000 of them, a cent), never a decimal or float (CLAUDE.md rule 5).
-- A call RESERVES its worst-case cost before the model is called (a Reserved ledger row and the period's Reserved counters, in one write transaction that holds SQLite's write lock, so concurrent calls cannot overspend)
-- and SETTLES it afterwards with the real cost (Used goes up, Reserved goes down, in the transaction that records the AI action). Reservations are never deleted: they become Settled, Released or stay as the record.
CREATE TABLE AiAllowancePeriods (                         -- one row per workspace per UTC calendar month: what was included, what was added by credit packs, what was used. The next month starts a new row, which is how the allowance resets
    Id TEXT PRIMARY KEY,
    WorkspaceId TEXT NOT NULL DEFAULT 'default' REFERENCES Workspaces(Id),
    PeriodStart TEXT NOT NULL CHECK (length(PeriodStart) = 10 AND PeriodStart GLOB '[0-9][0-9][0-9][0-9]-[0-9][0-9]-01'),   -- first day of the month, UTC
    PeriodEnd TEXT NOT NULL CHECK (length(PeriodEnd) = 10 AND PeriodEnd GLOB '[0-9][0-9][0-9][0-9]-[0-9][0-9]-01' AND PeriodEnd > PeriodStart),   -- first day of the next month
    IncludedMicroUsd INTEGER NOT NULL CHECK (IncludedMicroUsd >= 0),      -- the included allowance as it was when the period opened (the policy of that moment, so a later change never rewrites a past month)
    PackMicroUsd INTEGER NOT NULL DEFAULT 0 CHECK (PackMicroUsd >= 0),    -- credit packs granted into this period; only goes up
    SoftCapPercent INTEGER NOT NULL CHECK (SoftCapPercent BETWEEN 1 AND 100),   -- at this share of the allowance chat stops and admins are told; everything else goes on
    ChatSharePercent INTEGER NOT NULL CHECK (ChatSharePercent BETWEEN 0 AND 100),   -- the most of the allowance chat may spend (0 = no chat)
    UsedMicroUsd INTEGER NOT NULL DEFAULT 0 CHECK (UsedMicroUsd >= 0),    -- settled cost; never falls
    ReservedMicroUsd INTEGER NOT NULL DEFAULT 0 CHECK (ReservedMicroUsd >= 0),   -- worst-case cost of calls in flight
    ChatUsedMicroUsd INTEGER NOT NULL DEFAULT 0 CHECK (ChatUsedMicroUsd >= 0),
    ChatReservedMicroUsd INTEGER NOT NULL DEFAULT 0 CHECK (ChatReservedMicroUsd >= 0),
    SoftCapNotifiedAt TEXT,                               -- when admins were told the soft cap was reached (once a period)
    HardCapNotifiedAt TEXT,                               -- when admins were told the allowance was used up (once a period)
    OpenedAt TEXT NOT NULL,
    LastChangedAt TEXT,
    Version INTEGER NOT NULL DEFAULT 1,
    TenantId TEXT NOT NULL DEFAULT 'default' REFERENCES Tenants(Id),   -- UPGRADE 028 (REOS-199): the tenant that owns this row
    CHECK (ChatUsedMicroUsd <= UsedMicroUsd),
    CHECK (ChatReservedMicroUsd <= ReservedMicroUsd)
);

CREATE TABLE AiUsageLedger (                              -- one row per AI call that asked for allowance (refusals by a cap included): feature, user, model, tokens and cost. The usage ledger the admin screen and the reconciliation read
    Id TEXT PRIMARY KEY,
    WorkspaceId TEXT NOT NULL DEFAULT 'default' REFERENCES Workspaces(Id),
    PeriodId TEXT NOT NULL REFERENCES AiAllowancePeriods(Id),
    Feature TEXT NOT NULL CHECK (length(Feature) BETWEEN 1 AND 60 AND Feature NOT GLOB '*[^a-z0-9-]*'),
    Class TEXT NOT NULL CHECK (Class IN ('Chat','Standard')),   -- Chat is capped first
    Model TEXT CHECK (Model IS NULL OR length(Model) BETWEEN 1 AND 100),
    Batch INTEGER NOT NULL DEFAULT 0 CHECK (Batch IN (0, 1)),
    RequestedByUserId TEXT REFERENCES Users(Id),          -- NULL = the system (a scheduled or batch run); the per-user rate limit applies to people only
    State TEXT NOT NULL CHECK (State IN ('Reserved','Settled','Released','Refused')),   -- Reserved: in flight. Settled: the real cost is in. Released: the call failed, nothing is charged. Refused: a cap or the rate limit stopped it
    RefusalReason TEXT CHECK (RefusalReason IS NULL OR RefusalReason IN ('HardCap','ChatCap','RateLimit')),
    ReservedMicroUsd INTEGER NOT NULL DEFAULT 0 CHECK (ReservedMicroUsd >= 0),   -- the worst case held while the call was in flight
    CostMicroUsd INTEGER NOT NULL DEFAULT 0 CHECK (CostMicroUsd >= 0),           -- what it cost: input, output, cache and batch priced from the provider's usage
    InputTokens INTEGER NOT NULL DEFAULT 0 CHECK (InputTokens >= 0),
    OutputTokens INTEGER NOT NULL DEFAULT 0 CHECK (OutputTokens >= 0),
    CacheReadTokens INTEGER NOT NULL DEFAULT 0 CHECK (CacheReadTokens >= 0),
    CacheWriteTokens INTEGER NOT NULL DEFAULT 0 CHECK (CacheWriteTokens >= 0),
    AiActionId TEXT REFERENCES AiActions(Id),             -- the audit-trail record of the same call
    ReservedAt TEXT NOT NULL,
    SettledAt TEXT,
    LastChangedAt TEXT,
    Version INTEGER NOT NULL DEFAULT 1,
    TenantId TEXT NOT NULL DEFAULT 'default' REFERENCES Tenants(Id),   -- UPGRADE 028 (REOS-199): the tenant that owns this row
    CHECK ((State = 'Refused') = (RefusalReason IS NOT NULL)),
    CHECK ((State = 'Reserved') = (SettledAt IS NULL)),
    CHECK (State <> 'Reserved' OR ReservedMicroUsd > 0),
    CHECK (State <> 'Refused' OR (ReservedMicroUsd = 0 AND CostMicroUsd = 0)),
    CHECK (State NOT IN ('Reserved','Released') OR CostMicroUsd = 0),
    CHECK (State NOT IN ('Settled','Refused') OR AiActionId IS NOT NULL)
);

CREATE TABLE AiCreditPacks (                              -- the extension point for billing: credits added to the period they are granted in. Never edited, never deleted. A pack does not roll over (Q-185a)
    Id TEXT PRIMARY KEY,
    WorkspaceId TEXT NOT NULL DEFAULT 'default' REFERENCES Workspaces(Id),
    PeriodId TEXT NOT NULL REFERENCES AiAllowancePeriods(Id),
    MicroUsd INTEGER NOT NULL CHECK (MicroUsd > 0),
    Source TEXT NOT NULL CHECK (Source IN ('Manual','Billing')),
    Reference TEXT CHECK (Reference IS NULL OR length(Reference) BETWEEN 1 AND 100),   -- the billing system's id for the purchase; a grant with the same (Source, Reference) is the same grant
    Note TEXT CHECK (Note IS NULL OR length(Note) <= 500),
    GrantedByUserId TEXT REFERENCES Users(Id),            -- NULL = the billing system
    GrantedAt TEXT NOT NULL,
    Version INTEGER NOT NULL DEFAULT 1,
    TenantId TEXT NOT NULL DEFAULT 'default' REFERENCES Tenants(Id)    -- UPGRADE 028 (REOS-199): the tenant that owns this row
);
-- <<< UPGRADE 018 TABLES <<<

-- >>> UPGRADE 019 (REOS-167, D61): email delivery. TABLES. Delimited so a merge with another session's block is a paste. >>>
-- Email is a channel of the notification path, not a second source of truth: the in-app Notifications row is always written, and these tables only record what was (or was not) mailed. Off by default (Notifications:Smtp:Enabled): with the flag off nothing is queued here.
-- No provider secret is stored in any of them (a password or API key lives in a Data Protection file, CLAUDE.md rule 11). Bodies are built from templates out of structure only (workspace, release key and title, kind, times, a link): never ticket summaries, notes or customer data (D12).
CREATE TABLE EmailOutbox (                                -- the outbox AND the send log: one row per message. At-least-once: Pending until the provider accepts it, retried with backoff, DeadLetter when the attempts are used up; a bounce or complaint turns a Sent row into Bounced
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
    TenantId TEXT NOT NULL DEFAULT 'default' REFERENCES Tenants(Id),   -- UPGRADE 028 (REOS-199): the tenant that owns this row
    CHECK ((Status = 'Pending') = (NextAttemptAt IS NOT NULL)),
    CHECK ((Status = 'Pending') = (FinishedAt IS NULL)),
    CHECK (Status NOT IN ('Sent') OR SentAt IS NOT NULL),
    CHECK ((Status = 'Bounced') = (BouncedAt IS NOT NULL))
);

CREATE TABLE EmailSuppressions (                          -- addresses that are never mailed again from a workspace until an administrator lifts the entry: a hard bounce, a spam complaint, or one added by hand. Removing one is a delete (audited)
    Id TEXT PRIMARY KEY,
    WorkspaceId TEXT NOT NULL DEFAULT 'default' REFERENCES Workspaces(Id),
    Address TEXT NOT NULL COLLATE NOCASE CHECK (length(Address) BETWEEN 3 AND 320 AND Address GLOB '*@*' AND Address NOT GLOB '*[ <>,;"]*'),
    Reason TEXT NOT NULL CHECK (Reason IN ('Bounce','Complaint','Manual')),
    Detail TEXT CHECK (Detail IS NULL OR length(Detail) <= 500),
    SourceMessageId TEXT CHECK (SourceMessageId IS NULL OR length(SourceMessageId) BETWEEN 1 AND 64),   -- the EmailOutbox row that caused it; no foreign key
    CreatedByUserId TEXT REFERENCES Users(Id),            -- NULL = the system (a bounce)
    CreatedAt TEXT NOT NULL,
    Version INTEGER NOT NULL DEFAULT 1,
    TenantId TEXT NOT NULL DEFAULT 'default' REFERENCES Tenants(Id),   -- UPGRADE 028 (REOS-199): the tenant that owns this row
    UNIQUE (WorkspaceId, Address)
);

CREATE TABLE NotificationPreferences (                    -- a person's choice per kind of notification and channel. No row means the default (email immediately, team webhook off). The in-app inbox is always on, so it has no row: escalations and My work depend on it
    Id TEXT PRIMARY KEY,
    WorkspaceId TEXT NOT NULL DEFAULT 'default' REFERENCES Workspaces(Id),
    UserId TEXT NOT NULL REFERENCES Users(Id) ON DELETE CASCADE,
    Category TEXT NOT NULL CHECK (Category IN ('ApprovalRequested','DecisionMade','EscalationLevel1','EscalationLevel2')),
    Channel TEXT NOT NULL CHECK (Channel IN ('Email','Webhook')),
    Mode TEXT NOT NULL CHECK (Mode IN ('Off','Immediate','Daily')),   -- Daily = in the person's once-a-day digest; email only
    UpdatedAt TEXT NOT NULL,
    Version INTEGER NOT NULL DEFAULT 1,
    TenantId TEXT NOT NULL DEFAULT 'default' REFERENCES Tenants(Id),   -- UPGRADE 028 (REOS-199): the tenant that owns this row
    CHECK (Channel = 'Email' OR Mode <> 'Daily'),
    UNIQUE (WorkspaceId, UserId, Category, Channel)
);
-- <<< UPGRADE 019 TABLES <<<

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
    Version INTEGER NOT NULL DEFAULT 1,
    TenantId TEXT NOT NULL DEFAULT 'default' REFERENCES Tenants(Id)    -- UPGRADE 028 (REOS-199): the tenant that owns this row
);
-- <<< UPGRADE 020 TABLES <<<

-- >>> UPGRADE 021 (REOS-166, D61): inbound webhooks. TABLES. Delimited so a merge with another session's block is a paste. >>>
-- A CI/CD or source-control tool pushes signed events to a per-source receiver. The receiver verifies the signature (constant time) and a replay window, then maps the event onto the existing deployment ingest service: it never sets a status itself (rule 2).
-- No secret is stored in any of these tables: an endpoint's signing secret lives in a Data Protection file under the credentials directory (CLAUDE.md rule 11) and is shown once. A refused request (bad signature, stale timestamp) writes NO row here: it is counted on one deduplicated SyncAlerts row.
CREATE TABLE InboundWebhookEndpoints (                    -- one receiver address per source and workspace: POST /api/inbound/v1/{Id}. The Id is not a secret; the signing secret is, and it is not here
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
    TenantId TEXT NOT NULL DEFAULT 'default' REFERENCES Tenants(Id),   -- UPGRADE 028 (REOS-199): the tenant that owns this row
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
    TenantId TEXT NOT NULL DEFAULT 'default' REFERENCES Tenants(Id),   -- UPGRADE 028 (REOS-199): the tenant that owns this row
    UNIQUE (EndpointId, SenderDeliveryId),
    CHECK ((Status = 'DeadLetter') = (ErrorMessage IS NOT NULL)),
    CHECK ((Status = 'DeadLetter') = (ProcessedAt IS NULL)),
    CHECK (Status = 'DeadLetter' OR PayloadJson IS NULL)
);
-- <<< UPGRADE 021 TABLES <<<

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
    TenantId TEXT NOT NULL DEFAULT 'default' REFERENCES Tenants(Id),   -- UPGRADE 028 (REOS-199): the tenant that owns this row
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
    TenantId TEXT NOT NULL DEFAULT 'default' REFERENCES Tenants(Id),   -- UPGRADE 028 (REOS-199): the tenant that owns this row
    UNIQUE (ReleaseTrainId, IssueKey, Kind),
    CHECK ((Status = 'Pending') = (ApprovedAt IS NULL)),
    CHECK (ApprovedByUserId IS NULL OR ApprovedAt IS NOT NULL),
    CHECK (Status <> 'Applied' OR (AppliedAt IS NOT NULL AND AppliedHash = DesiredHash))
);
-- <<< UPGRADE 022 TABLES <<<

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
    TenantId TEXT NOT NULL DEFAULT 'default' REFERENCES Tenants(Id),   -- UPGRADE 028 (REOS-199): the tenant that owns this row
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
    TenantId TEXT NOT NULL DEFAULT 'default' REFERENCES Tenants(Id),   -- UPGRADE 028 (REOS-199): the tenant that owns this row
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
    TenantId TEXT NOT NULL DEFAULT 'default' REFERENCES Tenants(Id),   -- UPGRADE 028 (REOS-199): the tenant that owns this row
    UNIQUE (WorkspaceId, PeriodKey),
    CHECK ((Status = 'Pending') = (NextAttemptAt IS NOT NULL)),
    CHECK ((Status = 'Pending') = (FinishedAt IS NULL)),
    CHECK (Status <> 'Queued' OR (BodyHash IS NOT NULL AND BodyText IS NOT NULL AND BodyHtml IS NOT NULL AND Subject IS NOT NULL AND RecipientCount IS NOT NULL AND ScopeWorkspaceIds IS NOT NULL))
);
-- <<< UPGRADE 023 TABLES <<<

-- >>> UPGRADE 024 (REOS-216): milestone slip tracking. TABLES. Delimited so a merge with another session's block is a paste. >>>
-- One new table. Slip itself is NOT stored: it is read from the audit trail (the milestone's "Add" row holds the original date, every later move is an audit row), so the plan
-- is never overwritten (CLAUDE.md rule 7) and there is nothing to drift. A dependency row is insert-and-delete only (to change one, remove it and add another), so it has no Version.
CREATE TABLE MilestoneDependencies (                      -- "MilestoneId needs DependsOnMilestoneId": the needed milestone is the predecessor. Same release or another release of the same workspace
    Id TEXT PRIMARY KEY,
    MilestoneId TEXT NOT NULL REFERENCES TrainMilestones(Id) ON DELETE CASCADE,           -- the milestone that needs the other one
    DependsOnMilestoneId TEXT NOT NULL REFERENCES TrainMilestones(Id) ON DELETE CASCADE,  -- the milestone that must finish first
    CreatedByUserId TEXT NOT NULL REFERENCES Users(Id),
    CreatedAt TEXT NOT NULL,
    CHECK (MilestoneId <> DependsOnMilestoneId),
    UNIQUE (MilestoneId, DependsOnMilestoneId)
);
-- <<< UPGRADE 024 TABLES <<<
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
    TenantId TEXT NOT NULL DEFAULT 'default' REFERENCES Tenants(Id),   -- UPGRADE 028 (REOS-199): the tenant that owns this row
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
    TenantId TEXT NOT NULL DEFAULT 'default' REFERENCES Tenants(Id),   -- UPGRADE 028 (REOS-199): the tenant that owns this row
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
    TenantId TEXT NOT NULL DEFAULT 'default' REFERENCES Tenants(Id),   -- UPGRADE 028 (REOS-199): the tenant that owns this row
    UNIQUE (ScheduleId, PeriodKey),
    CHECK ((Status = 'Pending') = (NextAttemptAt IS NOT NULL)),
    CHECK ((Status = 'Pending') = (FinishedAt IS NULL)),
    CHECK ((AttachmentName IS NULL) = (AttachmentBase64 IS NULL) AND (AttachmentType IS NULL) = (AttachmentBase64 IS NULL) AND (AttachmentSha256 IS NULL) = (AttachmentBase64 IS NULL) AND (AttachmentSize IS NULL) = (AttachmentBase64 IS NULL)),
    CHECK (Status <> 'Queued' OR (BodyHash IS NOT NULL AND BodyText IS NOT NULL AND BodyHtml IS NOT NULL AND Subject IS NOT NULL AND RecipientCount IS NOT NULL AND RowCount IS NOT NULL))
);
-- <<< UPGRADE 025 TABLES <<<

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
    TenantId TEXT NOT NULL DEFAULT 'default' REFERENCES Tenants(Id),   -- UPGRADE 028 (REOS-199): the tenant that owns this row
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
    TenantId TEXT NOT NULL DEFAULT 'default' REFERENCES Tenants(Id),   -- UPGRADE 028 (REOS-199): the tenant that owns this row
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
    ObservedAt TEXT NOT NULL,
    TenantId TEXT NOT NULL DEFAULT 'default' REFERENCES Tenants(Id)    -- UPGRADE 028 (REOS-199): the tenant that owns this row
);
-- <<< UPGRADE 026 TABLES <<<

-- >>> UPGRADE 027 (REOS-170, D61): GitHub App (read-only). TABLES. Delimited so a merge with another session's block is a paste. >>>
-- ReleaseOS reads pull requests, tags and releases from GitHub to build a release manifest. The GitHub App asks for READ permissions only: GrantedPermissions is what GitHub reports for an installation, and a database rule refuses one with write or admin in it.
-- No credential is stored here: the App's private key lives in a Data Protection file under the credentials directory (CLAUDE.md rule 11), installation tokens live in memory for under an hour, and the webhook secret is the inbound endpoint's own (UPGRADE 021).
-- Keys, titles, authors and dates only (OI-12): a pull request's description, comments, diff and reviewers are never read or kept.
CREATE TABLE GitHubInstallations (                        -- one row per installation of the App on a GitHub account or organisation, per workspace; Removed is history (the row stays: manifests were built from it)
    Id TEXT PRIMARY KEY,
    WorkspaceId TEXT NOT NULL DEFAULT 'default' REFERENCES Workspaces(Id),
    InstallationId INTEGER NOT NULL CHECK (InstallationId > 0),   -- GitHub's id of the installation: where installation tokens are requested
    AppId INTEGER NOT NULL CHECK (AppId > 0),
    AccountLogin TEXT NOT NULL CHECK (length(AccountLogin) BETWEEN 1 AND 100 AND AccountLogin NOT GLOB '*[^A-Za-z0-9-]*'),
    Status TEXT NOT NULL DEFAULT 'Active' CHECK (Status IN ('Active','Suspended','Removed')),
    GrantedPermissions TEXT NOT NULL DEFAULT '{}' CHECK (json_valid(GrantedPermissions) AND json_type(GrantedPermissions) = 'object' AND length(GrantedPermissions) <= 2000),   -- {"pull_requests":"read","contents":"read","metadata":"read"}
    LastSyncedAt TEXT,
    CreatedByUserId TEXT NOT NULL REFERENCES Users(Id),
    CreatedAt TEXT NOT NULL,
    LastChangedByUserId TEXT REFERENCES Users(Id),
    LastChangedAt TEXT,
    Version INTEGER NOT NULL DEFAULT 1,
    TenantId TEXT NOT NULL DEFAULT 'default' REFERENCES Tenants(Id),   -- UPGRADE 028 (REOS-199): the tenant that owns this row
    UNIQUE (WorkspaceId, InstallationId)
);

CREATE TABLE GitHubRepositories (                         -- a repository the workspace linked: only linked repositories are read, and only they accept webhook events
    Id TEXT PRIMARY KEY,
    WorkspaceId TEXT NOT NULL DEFAULT 'default' REFERENCES Workspaces(Id),
    InstallationRowId TEXT NOT NULL REFERENCES GitHubInstallations(Id),
    FullName TEXT NOT NULL CHECK (FullName = lower(FullName) AND length(FullName) BETWEEN 3 AND 140 AND FullName GLOB '?*/?*' AND FullName NOT GLOB '*/*/*' AND FullName NOT GLOB '*[^a-z0-9._/-]*'),   -- owner/name, lower case (GitHub does not tell them apart)
    Status TEXT NOT NULL DEFAULT 'Active' CHECK (Status IN ('Active','Unlinked')),
    LastSyncedAt TEXT,
    CreatedByUserId TEXT NOT NULL REFERENCES Users(Id),
    CreatedAt TEXT NOT NULL,
    LastChangedByUserId TEXT REFERENCES Users(Id),
    LastChangedAt TEXT,
    Version INTEGER NOT NULL DEFAULT 1,
    TenantId TEXT NOT NULL DEFAULT 'default' REFERENCES Tenants(Id),   -- UPGRADE 028 (REOS-199): the tenant that owns this row
    UNIQUE (WorkspaceId, FullName)
);

CREATE TABLE GitHubPullRequests (                         -- merged pull requests only (the manifest lists merges); keyed by repository and number, so a replayed webhook or a second sync changes nothing
    Id TEXT PRIMARY KEY,
    WorkspaceId TEXT NOT NULL DEFAULT 'default' REFERENCES Workspaces(Id),
    RepositoryId TEXT NOT NULL REFERENCES GitHubRepositories(Id),
    Number INTEGER NOT NULL CHECK (Number > 0),
    Title TEXT NOT NULL CHECK (length(Title) BETWEEN 1 AND 300),
    AuthorLogin TEXT CHECK (AuthorLogin IS NULL OR length(AuthorLogin) BETWEEN 1 AND 100),
    BaseRef TEXT CHECK (BaseRef IS NULL OR length(BaseRef) BETWEEN 1 AND 255),
    MergedAt TEXT NOT NULL,
    MergeCommitSha TEXT NOT NULL CHECK (length(MergeCommitSha) IN (40,64) AND MergeCommitSha NOT GLOB '*[^0-9a-f]*'),
    Source TEXT NOT NULL CHECK (Source IN ('Webhook','Sync')),   -- how ReleaseOS first learned of it
    FirstSeenAt TEXT NOT NULL,
    LastSeenAt TEXT NOT NULL,
    TenantId TEXT NOT NULL DEFAULT 'default' REFERENCES Tenants(Id),   -- UPGRADE 028 (REOS-199): the tenant that owns this row
    UNIQUE (RepositoryId, Number)
);

CREATE TABLE GitHubTags (                                 -- a tag of a linked repository (from a push of a tag, a sync, or a release event); ReleaseName and ReleasePublishedAt are set when GitHub has a published release for it
    Id TEXT PRIMARY KEY,
    WorkspaceId TEXT NOT NULL DEFAULT 'default' REFERENCES Workspaces(Id),
    RepositoryId TEXT NOT NULL REFERENCES GitHubRepositories(Id),
    Name TEXT NOT NULL CHECK (length(Name) BETWEEN 1 AND 255 AND Name NOT GLOB '*[^A-Za-z0-9._/+-]*'),
    CommitSha TEXT NOT NULL CHECK (length(CommitSha) IN (40,64) AND CommitSha NOT GLOB '*[^0-9a-f]*'),
    CommitAt TEXT,
    ReleaseName TEXT CHECK (ReleaseName IS NULL OR length(ReleaseName) <= 200),
    ReleasePublishedAt TEXT,
    IsPrerelease INTEGER NOT NULL DEFAULT 0 CHECK (IsPrerelease IN (0,1)),
    FirstSeenAt TEXT NOT NULL,
    LastSeenAt TEXT NOT NULL,
    TenantId TEXT NOT NULL DEFAULT 'default' REFERENCES Tenants(Id),   -- UPGRADE 028 (REOS-199): the tenant that owns this row
    UNIQUE (RepositoryId, Name)
);

CREATE TABLE GitHubManifests (                            -- the merged pull requests between two tags, linked to a release, as they were when built: a snapshot, never changed. A rebuild is a new row; the newest per (release, repository) is the one in the evidence pack
    Id TEXT PRIMARY KEY,
    WorkspaceId TEXT NOT NULL DEFAULT 'default' REFERENCES Workspaces(Id),
    ReleaseTrainId TEXT NOT NULL REFERENCES ReleaseTrains(Id),
    RepositoryId TEXT NOT NULL REFERENCES GitHubRepositories(Id),
    FromTag TEXT NOT NULL CHECK (length(FromTag) BETWEEN 1 AND 255),
    ToTag TEXT NOT NULL CHECK (length(ToTag) BETWEEN 1 AND 255),
    FromSha TEXT NOT NULL CHECK (length(FromSha) IN (40,64) AND FromSha NOT GLOB '*[^0-9a-f]*'),
    ToSha TEXT NOT NULL CHECK (length(ToSha) IN (40,64) AND ToSha NOT GLOB '*[^0-9a-f]*'),
    CommitCount INTEGER NOT NULL CHECK (CommitCount >= 0),
    PullRequestCount INTEGER NOT NULL CHECK (PullRequestCount >= 0),
    BuiltByUserId TEXT NOT NULL REFERENCES Users(Id),
    BuiltAt TEXT NOT NULL,
    TenantId TEXT NOT NULL DEFAULT 'default' REFERENCES Tenants(Id),   -- UPGRADE 028 (REOS-199): the tenant that owns this row
    CHECK (FromTag <> ToTag)
);

CREATE TABLE GitHubManifestItems (                        -- one merged pull request in a manifest
    Id TEXT PRIMARY KEY,
    ManifestId TEXT NOT NULL REFERENCES GitHubManifests(Id),
    WorkspaceId TEXT NOT NULL DEFAULT 'default' REFERENCES Workspaces(Id),
    Number INTEGER NOT NULL CHECK (Number > 0),
    Title TEXT NOT NULL CHECK (length(Title) BETWEEN 1 AND 300),
    AuthorLogin TEXT CHECK (AuthorLogin IS NULL OR length(AuthorLogin) BETWEEN 1 AND 100),
    MergedAt TEXT NOT NULL,
    MergeCommitSha TEXT NOT NULL CHECK (length(MergeCommitSha) IN (40,64) AND MergeCommitSha NOT GLOB '*[^0-9a-f]*'),
    TenantId TEXT NOT NULL DEFAULT 'default' REFERENCES Tenants(Id),   -- UPGRADE 028 (REOS-199): the tenant that owns this row
    UNIQUE (ManifestId, Number)
);
-- <<< UPGRADE 027 TABLES <<<

-- >>> UPGRADE 029 (REOS-200): per-tenant single sign-on (OIDC and SAML) and SCIM provisioning. TABLES. Delimited so a merge with another session's block is a paste. >>>
-- A tenant brings its own identity provider. One connection per tenant (TenantIdentityProviders), its SAML signing certificates (TenantIdpCertificates, public keys only, so a certificate can be rotated with an overlap),
-- an explicit group-to-role table (TenantGroupRoleMappings: a person gets a role only from a group listed here, never by default), SCIM bearer tokens (ScimTokens: only the SHA-256 is kept, like ApiTokens),
-- the people and groups the identity provider pushed (ScimUsers, ScimGroups, ScimGroupMembers) and the SAML assertion ids already seen (SsoAssertionReplays).
-- NO SECRET IS STORED HERE (CLAUDE.md rule 11): the OIDC client secret and the SAML request-signing key live in Data Protection files under the credentials directory, one set per tenant; these tables say only that one is set.
-- Every table carries TenantId (the last column, marked UPGRADE 029) and none carries a WorkspaceId: the connection is the tenant's, above its workspaces (docs/TENANCY.md). A row never changes tenant.
CREATE TABLE TenantIdentityProviders (                    -- the tenant's one sign-in connection; Status Active turns it on, EnforceSso turns every other way in off for the tenant's people
    Id TEXT PRIMARY KEY,
    Protocol TEXT NOT NULL CHECK (Protocol IN ('Oidc','Saml')),
    Status TEXT NOT NULL DEFAULT 'Draft' CHECK (Status IN ('Draft','Active','Disabled')),
    DisplayName TEXT NOT NULL CHECK (length(trim(DisplayName)) BETWEEN 1 AND 100),
    Issuer TEXT CHECK (Issuer IS NULL OR length(Issuer) BETWEEN 1 AND 500),   -- OIDC: the issuer ('iss') the ID token must carry; SAML: the identity provider's entityID. Also the IdpIssuer of the people who sign in through it, so one issuer belongs to one tenant
    ClientId TEXT CHECK (ClientId IS NULL OR length(ClientId) BETWEEN 1 AND 300),   -- OIDC client id (not a secret); also the audience the ID token must name
    SsoUrl TEXT CHECK (SsoUrl IS NULL OR (length(SsoUrl) BETWEEN 9 AND 1000 AND SsoUrl GLOB 'https://*')),   -- SAML: the identity provider's single sign-on address (HTTP-Redirect binding); always https
    GroupClaim TEXT NOT NULL DEFAULT 'groups' CHECK (length(GroupClaim) BETWEEN 1 AND 200),   -- the claim or attribute that carries the person's groups
    EnforceSso INTEGER NOT NULL DEFAULT 0 CHECK (EnforceSso IN (0,1)),   -- 1: the tenant's people can sign in only through this connection (needs Status Active)
    ClockSkewSeconds INTEGER NOT NULL DEFAULT 120 CHECK (ClockSkewSeconds BETWEEN 0 AND 300),   -- how far the identity provider's clock may differ from ours when a time in an assertion or token is checked
    DefaultWorkspaceId TEXT REFERENCES Workspaces(Id),   -- the tenant's workspace a person provisioned by SSO or SCIM joins; NULL = the tenant's oldest active workspace
    SecretSetAt TEXT,                                     -- when the OIDC client secret was stored (the value is a Data Protection file, never a row)
    CreatedByUserId TEXT NOT NULL REFERENCES Users(Id),
    CreatedAt TEXT NOT NULL,
    LastChangedByUserId TEXT REFERENCES Users(Id),
    LastChangedAt TEXT,
    Version INTEGER NOT NULL DEFAULT 1,
    TenantId TEXT NOT NULL UNIQUE REFERENCES Tenants(Id),   -- UPGRADE 029 (REOS-200): the tenant that owns this row; one connection per tenant
    CHECK (Status <> 'Active' OR (Issuer IS NOT NULL AND (Protocol = 'Saml' OR ClientId IS NOT NULL) AND (Protocol = 'Oidc' OR SsoUrl IS NOT NULL))),
    CHECK (EnforceSso = 0 OR Status = 'Active')
);

CREATE TABLE TenantIdpCertificates (                      -- the identity provider's SAML signing certificates the tenant trusts (public certificates only). Rotation: add the new one, then retire the old one
    Id TEXT PRIMARY KEY,
    ProviderId TEXT NOT NULL REFERENCES TenantIdentityProviders(Id) ON DELETE CASCADE,
    ThumbprintSha256 TEXT NOT NULL CHECK (length(ThumbprintSha256) = 64 AND ThumbprintSha256 NOT GLOB '*[^0-9a-f]*'),
    CertificatePem TEXT NOT NULL CHECK (length(CertificatePem) BETWEEN 100 AND 8000 AND CertificatePem LIKE '%BEGIN CERTIFICATE%'),
    Subject TEXT CHECK (Subject IS NULL OR length(Subject) <= 500),
    NotBeforeAt TEXT NOT NULL,
    NotAfterAt TEXT NOT NULL,
    Status TEXT NOT NULL DEFAULT 'Active' CHECK (Status IN ('Active','Retired')),   -- Retired is no longer trusted; the row stays as history
    AddedByUserId TEXT NOT NULL REFERENCES Users(Id),
    AddedAt TEXT NOT NULL,
    RetiredAt TEXT,
    RetiredByUserId TEXT REFERENCES Users(Id),
    Version INTEGER NOT NULL DEFAULT 1,
    TenantId TEXT NOT NULL REFERENCES Tenants(Id),   -- UPGRADE 029 (REOS-200): the tenant that owns this row (the provider's)
    UNIQUE (ProviderId, ThumbprintSha256),
    CHECK (NotAfterAt > NotBeforeAt),
    CHECK ((Status = 'Retired') = (RetiredAt IS NOT NULL) AND (RetiredAt IS NULL) = (RetiredByUserId IS NULL))
);

CREATE TABLE TenantGroupRoleMappings (                    -- the ONLY way an identity gets a role: a group the identity provider names (a group claim, or a SCIM group) and the app role it gives. No row, no role
    Id TEXT PRIMARY KEY,
    ExternalGroup TEXT NOT NULL CHECK (length(trim(ExternalGroup)) BETWEEN 1 AND 255),   -- the group's value as the identity provider sends it (a name or an object id)
    Role TEXT NOT NULL CHECK (Role IN ('Viewer','ReleaseManager','RTE','GovernanceOfficer')),
    CreatedByUserId TEXT NOT NULL REFERENCES Users(Id),
    CreatedAt TEXT NOT NULL,
    Version INTEGER NOT NULL DEFAULT 1,
    TenantId TEXT NOT NULL REFERENCES Tenants(Id),   -- UPGRADE 029 (REOS-200): the tenant that owns this row
    UNIQUE (TenantId, ExternalGroup)
);

CREATE TABLE ScimTokens (                                 -- the bearer token the tenant's identity provider presents to /scim/v2. Shown once; only the SHA-256 is kept. Never wider than its tenant
    Id TEXT PRIMARY KEY,
    Name TEXT NOT NULL CHECK (length(trim(Name)) BETWEEN 1 AND 100),
    TokenPrefix TEXT NOT NULL CHECK (length(TokenPrefix) BETWEEN 4 AND 12),
    TokenSha256 TEXT NOT NULL UNIQUE CHECK (length(TokenSha256) = 64 AND TokenSha256 NOT GLOB '*[^0-9a-f]*'),
    ExpiresAt TEXT,                                       -- NULL = does not expire
    CreatedByUserId TEXT NOT NULL REFERENCES Users(Id),
    CreatedAt TEXT NOT NULL,
    LastUsedAt TEXT,                                      -- written at most once a minute, without a Version bump: last write wins
    RevokedAt TEXT,
    RevokedByUserId TEXT REFERENCES Users(Id),
    Version INTEGER NOT NULL DEFAULT 1,
    TenantId TEXT NOT NULL REFERENCES Tenants(Id),   -- UPGRADE 029 (REOS-200): the one tenant this token can reach
    CHECK ((RevokedAt IS NULL) = (RevokedByUserId IS NULL)),
    CHECK (ExpiresAt IS NULL OR ExpiresAt > CreatedAt)
);

CREATE TABLE ScimUsers (                                  -- a person the identity provider provisioned (or one it matched to an existing account). Active is what the identity provider says; Users.IsActive also needs a role
    UserId TEXT PRIMARY KEY REFERENCES Users(Id),
    UserName TEXT NOT NULL COLLATE NOCASE CHECK (length(trim(UserName)) BETWEEN 1 AND 320),
    ExternalId TEXT CHECK (ExternalId IS NULL OR length(ExternalId) BETWEEN 1 AND 255),
    Active INTEGER NOT NULL DEFAULT 1 CHECK (Active IN (0,1)),
    ProvisionedAt TEXT NOT NULL,
    DeprovisionedAt TEXT,                                 -- set when the identity provider deactivated or deleted them; access ends within the documented time (docs/SSO_SCIM.md)
    LastSyncedAt TEXT NOT NULL,
    Version INTEGER NOT NULL DEFAULT 1,
    TenantId TEXT NOT NULL REFERENCES Tenants(Id),   -- UPGRADE 029 (REOS-200): the tenant that owns this row (the person's)
    UNIQUE (TenantId, UserName),
    CHECK ((Active = 1) = (DeprovisionedAt IS NULL))
);

CREATE TABLE ScimGroups (                                 -- a group the identity provider pushed; it gives a role only when TenantGroupRoleMappings lists it (by DisplayName or ExternalId)
    Id TEXT PRIMARY KEY,
    DisplayName TEXT NOT NULL CHECK (length(trim(DisplayName)) BETWEEN 1 AND 255),
    ExternalId TEXT CHECK (ExternalId IS NULL OR length(ExternalId) BETWEEN 1 AND 255),
    CreatedAt TEXT NOT NULL,
    LastChangedAt TEXT NOT NULL,
    Version INTEGER NOT NULL DEFAULT 1,
    TenantId TEXT NOT NULL REFERENCES Tenants(Id),   -- UPGRADE 029 (REOS-200): the tenant that owns this row
    UNIQUE (TenantId, DisplayName)
);

CREATE TABLE ScimGroupMembers (                           -- who the identity provider says is in a group; the membership is replaced, never edited in place
    GroupId TEXT NOT NULL REFERENCES ScimGroups(Id) ON DELETE CASCADE,
    UserId TEXT NOT NULL REFERENCES Users(Id),
    AddedAt TEXT NOT NULL,
    TenantId TEXT NOT NULL REFERENCES Tenants(Id),   -- UPGRADE 029 (REOS-200): the tenant that owns this row (the group's and the person's)
    PRIMARY KEY (GroupId, UserId)
);

CREATE TABLE SsoAssertionReplays (                        -- replay protection: a SAML assertion id is accepted once per tenant, until it expires (plus clock skew). Rows past ExpiresAt are pruned
    TenantId TEXT NOT NULL REFERENCES Tenants(Id),   -- UPGRADE 029 (REOS-200): the tenant the assertion was for
    AssertionId TEXT NOT NULL CHECK (length(AssertionId) BETWEEN 1 AND 300),
    SeenAt TEXT NOT NULL,
    ExpiresAt TEXT NOT NULL,
    PRIMARY KEY (TenantId, AssertionId)
);
-- <<< UPGRADE 029 TABLES <<<

-- >>> UPGRADE 030 (REOS-202): per-tenant secrets. TABLES. Delimited so a merge with another session's block is a paste. >>>
-- Envelope encryption (docs/TENANT_SECRETS_DESIGN.md): a tenant has a data key (DEK), stored ONLY wrapped by a key-encryption key (KEK) held by a KMS. A database dump holds wrapped keys
-- (useless without the KMS) and no secret: the secrets themselves stay out of SQLite (CLAUDE.md rule 11), as files in envelope form. Both tables are tenant-level ("direct" row-level-security family).
-- TenantId has no DEFAULT here on purpose: a key or a log row that does not name its tenant is refused, it never lands in 'default' by accident.
CREATE TABLE TenantKeys (                                 -- one row per data-key version of a tenant; Retired keys still decrypt, a Destroyed key is final (crypto-shredding) and keeps its row as evidence
    Id TEXT PRIMARY KEY,
    TenantId TEXT NOT NULL REFERENCES Tenants(Id),
    KeyVersion INTEGER NOT NULL CHECK (KeyVersion >= 1),
    ProviderKind TEXT NOT NULL CHECK (ProviderKind IN ('Local','Aws','Azure','Gcp')),
    KmsKeyRef TEXT NOT NULL CHECK (length(KmsKeyRef) BETWEEN 1 AND 500),   -- the KEK's non-secret id (an ARN, a key URL, a Data Protection purpose); never key material
    KekVersion INTEGER NOT NULL DEFAULT 1 CHECK (KekVersion >= 1),   -- the KEK version that wrapped the data key: a KEK rotation rewraps (new KekVersion, same data key, no secret re-encrypted)
    WrappedDataKey TEXT NOT NULL DEFAULT '',              -- base64 of the data key wrapped by the KEK; '' once Destroyed. Never the data key itself.
    Status TEXT NOT NULL DEFAULT 'Active' CHECK (Status IN ('Active','Retired','Destroyed')),
    CreatedAt TEXT NOT NULL,
    CreatedByUserId TEXT REFERENCES Users(Id),
    RewrappedAt TEXT,
    RetiredAt TEXT,
    DestroyedAt TEXT,
    DestroyedByUserId TEXT REFERENCES Users(Id),
    DestroyReason TEXT CHECK (DestroyReason IS NULL OR length(DestroyReason) BETWEEN 1 AND 500),
    LastChangedByUserId TEXT REFERENCES Users(Id),
    LastChangedAt TEXT,
    Version INTEGER NOT NULL DEFAULT 1,
    CHECK ((Status = 'Destroyed' AND DestroyedAt IS NOT NULL AND WrappedDataKey = '') OR (Status <> 'Destroyed' AND DestroyedAt IS NULL)),   -- Destroyed, an empty wrapped key and a destruction time go together
    UNIQUE (TenantId, KeyVersion)
);

CREATE TABLE SecretAccessLog (                            -- append-only: who touched which secret of which tenant, and what happened. A secret's NAME (connector:Jira), never its value, never a wrapped key.
    Id TEXT PRIMARY KEY,
    TenantId TEXT NOT NULL REFERENCES Tenants(Id),
    KeyId TEXT REFERENCES TenantKeys(Id),
    SecretName TEXT NOT NULL CHECK (length(SecretName) BETWEEN 1 AND 200),
    Operation TEXT NOT NULL CHECK (Operation IN ('Read','Write','Delete','Rewrap','Rotate','Shred','Migrate')),
    Outcome TEXT NOT NULL CHECK (Outcome IN ('Ok','Denied','Failed')),
    ActorUserId TEXT REFERENCES Users(Id),
    WorkspaceId TEXT REFERENCES Workspaces(Id),           -- the workspace the work ran for, when there was one; NULL for host-wide work
    OccurredAt TEXT NOT NULL
);
-- <<< UPGRADE 030 TABLES <<<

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

-- >>> UPGRADE 034 (REOS-171): GitHub deployment protection rule. TABLES. Delimited so a merge with another session's block is a paste. >>>
-- ReleaseOS as an approval gate for a GitHub Environment. A SECOND GitHub App (the protection App; the read-only App of UPGRADE 027 stays read-only and keeps its database rule) holds the Deployments read/write permission and the deployment_protection_rule event.
-- On each deployment request GitHub calls the receiver; ReleaseOS finds the release the deployment belongs to (the ref or sha matches the tag a release manifest of UPGRADE 027 ends at), reads the state of the rule's gate and answers GitHub:
-- Certified (or Waived) approves, Failed rejects with a readable reason, anything else HOLDS (no answer is sent; a re-check answers when the gate moves). The rule is READ-ONLY on gates: nothing here certifies a gate or writes a status; a database rule refuses an approval unless the gate is Certified or Waived right now.
-- NO SECRET IS STORED HERE (CLAUDE.md rule 11): the App's private key and webhook secret live in the per-tenant secret store (REOS-202) as an envelope named github-protection:{app row id}; nothing here is a credential.
-- Opt-in twice: the workspace's 'deployment-gate' module (WorkspaceModules) and an App that starts Disabled; a Disabled or Revoked App decides nothing and records nothing.
CREATE TABLE GitHubProtectionApps (                       -- the protection App of one workspace; Revoked is history (decisions were recorded against it)
    Id TEXT PRIMARY KEY,                                  -- not a secret: it is in the receiver address /api/github-protection/v1/{Id}
    WorkspaceId TEXT NOT NULL DEFAULT 'default' REFERENCES Workspaces(Id),
    AppId INTEGER NOT NULL CHECK (AppId > 0),             -- GitHub's id of the App, from the App's settings page
    Status TEXT NOT NULL DEFAULT 'Disabled' CHECK (Status IN ('Disabled','Active','Revoked')),   -- Disabled: no event is decided. Active: credentials stored. Revoked: final
    CredentialVersion INTEGER NOT NULL DEFAULT 1 CHECK (CredentialVersion >= 1),   -- +1 each time the key and secret are replaced
    CredentialsSetAt TEXT,
    LastReceivedAt TEXT,                                  -- heartbeat of the receiver (no Version bump, no audit row)
    LastDecidedAt TEXT,
    CreatedByUserId TEXT NOT NULL REFERENCES Users(Id),
    CreatedAt TEXT NOT NULL,
    LastChangedByUserId TEXT REFERENCES Users(Id),
    LastChangedAt TEXT,
    Version INTEGER NOT NULL DEFAULT 1,
    TenantId TEXT NOT NULL DEFAULT 'default' REFERENCES Tenants(Id),   -- UPGRADE 034 (REOS-171): the tenant that owns this row
    CHECK (Status <> 'Active' OR CredentialsSetAt IS NOT NULL)
);

CREATE TABLE GitHubProtectionRules (                      -- which gate of a release a GitHub Environment waits for: one live rule per linked repository and environment name. GitHub allows at most 6 custom rules per environment; that limit is GitHub's and is shown, not enforced here
    Id TEXT PRIMARY KEY,
    WorkspaceId TEXT NOT NULL DEFAULT 'default' REFERENCES Workspaces(Id),
    AppRowId TEXT NOT NULL REFERENCES GitHubProtectionApps(Id),
    RepositoryId TEXT NOT NULL REFERENCES GitHubRepositories(Id),   -- a repository linked through the read-only App (UPGRADE 027): its tags and manifests are how a deployment finds its release
    EnvironmentName TEXT NOT NULL COLLATE NOCASE CHECK (length(EnvironmentName) BETWEEN 1 AND 255 AND EnvironmentName = trim(EnvironmentName)),   -- GitHub does not tell environment names apart by case
    GateName TEXT NOT NULL CHECK (length(trim(GateName)) BETWEEN 1 AND 100),   -- the gate of the release that must be Certified (matched by name, as the template spells it)
    Status TEXT NOT NULL DEFAULT 'Active' CHECK (Status IN ('Active','Removed')),
    CreatedByUserId TEXT NOT NULL REFERENCES Users(Id),
    CreatedAt TEXT NOT NULL,
    LastChangedByUserId TEXT REFERENCES Users(Id),
    LastChangedAt TEXT,
    Version INTEGER NOT NULL DEFAULT 1,
    TenantId TEXT NOT NULL DEFAULT 'default' REFERENCES Tenants(Id)   -- UPGRADE 034 (REOS-171): the tenant that owns this row
);

CREATE TABLE GitHubProtectionDecisions (                  -- one row per deployment request GitHub sent (keyed by the delivery id: GitHub redelivers): the record of what ReleaseOS decided and why. Never deleted
    Id TEXT PRIMARY KEY,
    WorkspaceId TEXT NOT NULL DEFAULT 'default' REFERENCES Workspaces(Id),
    AppRowId TEXT NOT NULL REFERENCES GitHubProtectionApps(Id),
    RuleId TEXT REFERENCES GitHubProtectionRules(Id),     -- NULL when no rule of ReleaseOS matched the repository and environment (the deployment is rejected: fail closed)
    DeliveryId TEXT NOT NULL CHECK (length(DeliveryId) BETWEEN 1 AND 128 AND DeliveryId NOT GLOB '*[^A-Za-z0-9._:@/=+-]*'),   -- X-GitHub-Delivery
    DeploymentId INTEGER NOT NULL CHECK (DeploymentId > 0),
    RunId INTEGER NOT NULL CHECK (RunId > 0),             -- the workflow run, from the callback address; the address itself is never stored or called (it is rebuilt from the repository and this id)
    InstallationId INTEGER NOT NULL CHECK (InstallationId > 0),
    Repository TEXT NOT NULL CHECK (Repository = lower(Repository) AND length(Repository) BETWEEN 3 AND 140 AND Repository GLOB '?*/?*' AND Repository NOT GLOB '*/*/*' AND Repository NOT GLOB '*[^a-z0-9._/-]*'),
    EnvironmentName TEXT NOT NULL CHECK (length(EnvironmentName) BETWEEN 1 AND 255),
    Ref TEXT CHECK (Ref IS NULL OR length(Ref) BETWEEN 1 AND 255),   -- the deployment's ref: a tag, a branch or a sha
    Sha TEXT CHECK (Sha IS NULL OR (length(Sha) IN (40,64) AND Sha NOT GLOB '*[^0-9a-f]*')),
    ReleaseTrainId TEXT CHECK (ReleaseTrainId IS NULL OR length(ReleaseTrainId) BETWEEN 1 AND 64),   -- the release the deployment was linked to; a plain id, no foreign key (the release may be archived; the decision stays as history)
    GateId TEXT CHECK (GateId IS NULL OR length(GateId) BETWEEN 1 AND 64),
    GateName TEXT CHECK (GateName IS NULL OR length(trim(GateName)) BETWEEN 1 AND 100),
    GateStatusSeen TEXT CHECK (GateStatusSeen IS NULL OR GateStatusSeen IN ('Pending','InProgress','Certified','Failed','Waived')),   -- what the gate said when this row was last judged
    State TEXT NOT NULL CHECK (State IN ('Held','Approved','Rejected','Expired')),   -- Held: waiting for the gate. Approved and Rejected are final and were sent to GitHub. Expired: GitHub stopped waiting (30 days) before the gate moved
    Reason TEXT NOT NULL CHECK (length(trim(Reason)) BETWEEN 1 AND 500),   -- readable: what the person on the GitHub run sees
    Comment TEXT CHECK (Comment IS NULL OR length(trim(Comment)) BETWEEN 1 AND 1000),   -- the comment sent with the answer, with the link back to the release
    CallbackStatus TEXT NOT NULL DEFAULT 'None' CHECK (CallbackStatus IN ('None','Pending','Sent','Failed')),   -- whether GitHub has been told the answer
    CallbackAttempts INTEGER NOT NULL DEFAULT 0 CHECK (CallbackAttempts >= 0),
    LastError TEXT CHECK (LastError IS NULL OR length(LastError) <= 500),   -- a short reason; never a token
    DuplicateCount INTEGER NOT NULL DEFAULT 0 CHECK (DuplicateCount >= 0),   -- redeliveries answered 200 and dropped
    ReceivedAt TEXT NOT NULL,
    LastCheckedAt TEXT,
    DecidedAt TEXT,
    CallbackAt TEXT,
    Version INTEGER NOT NULL DEFAULT 1,
    TenantId TEXT NOT NULL DEFAULT 'default' REFERENCES Tenants(Id),   -- UPGRADE 034 (REOS-171): the tenant that owns this row
    UNIQUE (AppRowId, DeliveryId),
    CHECK ((State = 'Held') = (DecidedAt IS NULL)),
    CHECK ((State IN ('Approved','Rejected')) = (Comment IS NOT NULL)),
    CHECK ((State IN ('Held','Expired')) = (CallbackStatus = 'None')),
    CHECK ((CallbackStatus = 'Sent') = (CallbackAt IS NOT NULL)),
    CHECK (CallbackStatus <> 'Failed' OR LastError IS NOT NULL),
    CHECK (State NOT IN ('Held','Approved') OR (ReleaseTrainId IS NOT NULL AND GateId IS NOT NULL AND GateName IS NOT NULL)),   -- only a release that was found and a gate that was found can be waited for or approved
    CHECK (State <> 'Held' OR GateStatusSeen IN ('Pending','InProgress')),
    CHECK (State <> 'Approved' OR GateStatusSeen IN ('Certified','Waived'))
);
-- <<< UPGRADE 034 TABLES <<<

-- >>> UPGRADE 035 (REOS-203, D57): plans, entitlements and billing. TABLES. Delimited so a merge with another session's block is a paste. >>>
-- A tenant (a customer of the SaaS edition) holds at most ONE live subscription: a plan (Team, Business or Enterprise; the plan's limits and every price are CONFIGURATION, Billing:Plans:*, never rows or code), its add-on modules (CAB, AI) and, through invoices, AI credit packs.
-- Builder seats are COUNTED from the memberships (an active person who is an RTE, Release Manager or Governance Officer in a workspace of the tenant), never stored; approvers and viewers are free (D57).
-- NO PROVIDER SECRET IS STORED HERE (CLAUDE.md rule 11): a provider's keys live in the per-tenant secret store / Data Protection; these rows only mirror the provider's state by reference. A tenant with NO subscription row is a self-hosted install or a tenant that has not bought anything: the app decides by Billing:Enabled whether that means "everything allowed" (default) or "nothing bought yet".
-- Nothing is ever deleted: a subscription, its add-ons, the invoices and the provider events are the record of what was sold and why an entitlement changed.
CREATE TABLE TenantSubscriptions (                        -- the live subscription (Status <> 'Canceled') is unique per tenant; Canceled is history and final
    Id TEXT PRIMARY KEY,
    PlanKey TEXT NOT NULL CHECK (length(PlanKey) BETWEEN 1 AND 40 AND PlanKey NOT GLOB '*[^a-z0-9-]*'),   -- 'team', 'business', 'enterprise': the registry and the limits are in configuration (Billing:Plans), so a new tier needs no schema change
    Status TEXT NOT NULL CHECK (Status IN ('Trialing','Active','PastDue','Canceled')),   -- Trialing: full plan until TrialEndsAt, nothing owed. Active: paid. PastDue: a payment failed; everything still works until GraceEndsAt (the grace period). Canceled: final
    BillingInterval TEXT NOT NULL DEFAULT 'Annual' CHECK (BillingInterval IN ('Monthly','Annual')),
    ExtraBuilderSeats INTEGER NOT NULL DEFAULT 0 CHECK (ExtraBuilderSeats >= 0),   -- builder seats bought on top of the plan's included ones
    TrialStartedAt TEXT,
    TrialEndsAt TEXT,                                     -- UTC; set while Trialing and kept as history afterwards
    PeriodStartedAt TEXT,
    PeriodEndsAt TEXT,                                -- the paid-for period; a downgrade takes effect here
    GraceEndsAt TEXT,                                     -- UTC; set while PastDue: after it the subscription falls back to the lapsed rules (core product keeps working, add-ons stop being entitled)
    PendingPlanKey TEXT CHECK (PendingPlanKey IS NULL OR (length(PendingPlanKey) BETWEEN 1 AND 40 AND PendingPlanKey NOT GLOB '*[^a-z0-9-]*')),   -- a scheduled downgrade
    PendingChangeAt TEXT,                                 -- when the scheduled downgrade applies (PeriodEndsAt)
    ProviderKey TEXT NOT NULL DEFAULT 'sandbox' CHECK (length(ProviderKey) BETWEEN 1 AND 40 AND ProviderKey NOT GLOB '*[^a-z0-9-]*'),   -- which billing provider adapter holds the other side ('sandbox' is the fake used in tests and demos)
    ProviderCustomerRef TEXT CHECK (ProviderCustomerRef IS NULL OR length(ProviderCustomerRef) BETWEEN 1 AND 100),
    ProviderSubscriptionRef TEXT CHECK (ProviderSubscriptionRef IS NULL OR length(ProviderSubscriptionRef) BETWEEN 1 AND 100),
    CanceledAt TEXT,
    CreatedByUserId TEXT REFERENCES Users(Id),            -- NULL = the system (a provider event)
    CreatedAt TEXT NOT NULL,
    LastChangedByUserId TEXT REFERENCES Users(Id),
    LastChangedAt TEXT,
    Version INTEGER NOT NULL DEFAULT 1,
    TenantId TEXT NOT NULL REFERENCES Tenants(Id),        -- UPGRADE 035 (REOS-203): the tenant that owns this row; no default: a subscription names its tenant
    CHECK (Status <> 'Trialing' OR TrialEndsAt IS NOT NULL),
    CHECK (Status <> 'PastDue' OR GraceEndsAt IS NOT NULL),
    CHECK ((Status = 'Canceled') = (CanceledAt IS NOT NULL)),
    CHECK ((PendingPlanKey IS NULL) = (PendingChangeAt IS NULL)),
    CHECK (PendingPlanKey IS NULL OR Status IN ('Trialing','Active','PastDue'))
);

CREATE TABLE TenantAddOns (                               -- an add-on module the subscription includes (D57: CAB, AI). A module is entitled in EVERY workspace of the tenant while one of these is Active; each workspace still switches it on itself (WorkspaceModules)
    Id TEXT PRIMARY KEY,
    SubscriptionId TEXT NOT NULL REFERENCES TenantSubscriptions(Id),
    ModuleKey TEXT NOT NULL CHECK (length(ModuleKey) BETWEEN 1 AND 40 AND ModuleKey NOT GLOB '*[^a-z0-9-]*'),   -- the registry of module keys is in code (ModuleCatalog)
    Status TEXT NOT NULL DEFAULT 'Active' CHECK (Status IN ('Active','Canceled')),
    AddedByUserId TEXT REFERENCES Users(Id),
    AddedAt TEXT NOT NULL,
    CanceledAt TEXT,
    LastChangedByUserId TEXT REFERENCES Users(Id),
    LastChangedAt TEXT,
    Version INTEGER NOT NULL DEFAULT 1,
    TenantId TEXT NOT NULL REFERENCES Tenants(Id),        -- UPGRADE 035 (REOS-203): the tenant that owns this row
    CHECK ((Status = 'Canceled') = (CanceledAt IS NOT NULL))
);

CREATE TABLE BillingInvoices (                            -- what was invoiced, mirrored from the provider by reference. Paying a CreditPack invoice grants the AI credit pack (AiCreditPacks, Source 'Billing', Reference = ProviderInvoiceRef, so a repeat event is the same grant)
    Id TEXT PRIMARY KEY,
    SubscriptionId TEXT NOT NULL REFERENCES TenantSubscriptions(Id),
    ProviderInvoiceRef TEXT NOT NULL CHECK (length(ProviderInvoiceRef) BETWEEN 1 AND 100),
    Kind TEXT NOT NULL CHECK (Kind IN ('Plan','AddOn','Seats','CreditPack')),
    ItemKey TEXT CHECK (ItemKey IS NULL OR (length(ItemKey) BETWEEN 1 AND 40 AND ItemKey NOT GLOB '*[^a-z0-9-]*')),   -- the plan, module or credit pack key from the price list at the time
    TargetWorkspaceId TEXT REFERENCES Workspaces(Id),     -- a CreditPack is bought for one workspace (AI credits are per workspace); NULL for the others
    Description TEXT NOT NULL CHECK (length(trim(Description)) BETWEEN 1 AND 200),
    AmountCents INTEGER NOT NULL CHECK (AmountCents >= 0),   -- in the smallest unit of Currency; integers, never decimals (CLAUDE.md rule 5)
    Currency TEXT NOT NULL DEFAULT 'USD' CHECK (length(Currency) = 3 AND Currency NOT GLOB '*[^A-Z]*'),
    Status TEXT NOT NULL DEFAULT 'Open' CHECK (Status IN ('Open','Paid','Failed','Void')),
    IssuedAt TEXT NOT NULL,
    PaidAt TEXT,
    Version INTEGER NOT NULL DEFAULT 1,
    TenantId TEXT NOT NULL REFERENCES Tenants(Id),        -- UPGRADE 035 (REOS-203): the tenant that owns this row
    UNIQUE (SubscriptionId, ProviderInvoiceRef),
    CHECK ((Status = 'Paid') = (PaidAt IS NOT NULL)),
    CHECK (Kind <> 'CreditPack' OR (ItemKey IS NOT NULL AND TargetWorkspaceId IS NOT NULL)),
    CHECK (Kind = 'CreditPack' OR TargetWorkspaceId IS NULL)
);

CREATE TABLE BillingEvents (                              -- every event the billing provider sent, verified and recorded once (ProviderKey, EventId): the reconciliation record. An event is never edited; a repeat is counted by the service in the audit trail, not here
    Id TEXT PRIMARY KEY,
    SubscriptionId TEXT REFERENCES TenantSubscriptions(Id),   -- NULL when the event named a subscription this tenant does not have (recorded as Refused)
    ProviderKey TEXT NOT NULL CHECK (length(ProviderKey) BETWEEN 1 AND 40 AND ProviderKey NOT GLOB '*[^a-z0-9-]*'),
    EventId TEXT NOT NULL CHECK (length(EventId) BETWEEN 1 AND 100),   -- the provider's own id for the event
    EventType TEXT NOT NULL CHECK (length(EventType) BETWEEN 1 AND 80),   -- e.g. 'invoice.paid', 'invoice.payment_failed', 'subscription.canceled'
    BodySha256 TEXT NOT NULL CHECK (length(BodySha256) = 64 AND BodySha256 NOT GLOB '*[^0-9a-f]*'),   -- the body itself is not kept: it can carry card and contact details
    Status TEXT NOT NULL CHECK (Status IN ('Applied','Ignored','Refused')),   -- Applied: it changed our state. Ignored: a type we do not act on, or already so. Refused: it named something this tenant does not have
    Outcome TEXT CHECK (Outcome IS NULL OR length(Outcome) <= 500),   -- one line: what it did, or why it was refused
    ReceivedAt TEXT NOT NULL,
    TenantId TEXT NOT NULL REFERENCES Tenants(Id),        -- UPGRADE 035 (REOS-203): the tenant that owns this row
    UNIQUE (ProviderKey, EventId),
    CHECK (Status <> 'Refused' OR Outcome IS NOT NULL)
);
-- <<< UPGRADE 035 TABLES <<<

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

-- =====================================================================
-- 10. Enforcement triggers
-- =====================================================================
-- Append-only tables
-- The only update an audit row allows is the sealer writing its hash pair once (REOS-114); every content column must stay as it is.
CREATE TRIGGER trg_Audit_NoUpdate BEFORE UPDATE ON AuditEvents
WHEN NOT (OLD.Hash IS NULL AND NEW.Hash IS NOT NULL AND NEW.PrevHash IS NOT NULL
      AND NEW.Id IS OLD.Id AND NEW.OccurredAt IS OLD.OccurredAt AND NEW.ActorUserId IS OLD.ActorUserId AND NEW.ReleaseTrainId IS OLD.ReleaseTrainId
      AND NEW.EntityType IS OLD.EntityType AND NEW.EntityId IS OLD.EntityId AND NEW.Action IS OLD.Action AND NEW.BeforeJson IS OLD.BeforeJson
      AND NEW.AfterJson IS OLD.AfterJson AND NEW.WorkspaceId IS OLD.WorkspaceId)
BEGIN SELECT RAISE(ABORT, 'AuditEvents is append-only'); END;
CREATE TRIGGER trg_Audit_NoDelete BEFORE DELETE ON AuditEvents BEGIN SELECT RAISE(ABORT, 'AuditEvents is append-only'); END;
CREATE TRIGGER trg_GateTrans_NoUpdate BEFORE UPDATE ON GateTransitions BEGIN SELECT RAISE(ABORT, 'GateTransitions is append-only'); END;
CREATE TRIGGER trg_GateTrans_NoDelete BEFORE DELETE ON GateTransitions BEGIN SELECT RAISE(ABORT, 'GateTransitions is append-only'); END;
CREATE TRIGGER trg_Baseline_NoUpdate BEFORE UPDATE ON Baselines BEGIN SELECT RAISE(ABORT, 'Baselines are immutable'); END;
CREATE TRIGGER trg_Baseline_NoDelete BEFORE DELETE ON Baselines BEGIN SELECT RAISE(ABORT, 'Baselines are immutable'); END;
CREATE TRIGGER trg_GoNoGo_NoUpdate BEFORE UPDATE ON GoNoGoDecisions BEGIN SELECT RAISE(ABORT, 'Go/No-Go decisions are immutable'); END;
CREATE TRIGGER trg_GoNoGo_NoDelete BEFORE DELETE ON GoNoGoDecisions BEGIN SELECT RAISE(ABORT, 'Go/No-Go decisions are immutable'); END;
CREATE TRIGGER trg_Dispatch_NoUpdate BEFORE UPDATE ON CommDispatches BEGIN SELECT RAISE(ABORT, 'Dispatches are immutable'); END;
CREATE TRIGGER trg_Dispatch_NoDelete BEFORE DELETE ON CommDispatches BEGIN SELECT RAISE(ABORT, 'Dispatches are immutable'); END;
CREATE TRIGGER trg_Attachment_LockedNoDelete BEFORE DELETE ON Attachments WHEN OLD.IsLocked = 1
BEGIN SELECT RAISE(ABORT, 'Attachment is locked evidence'); END;
CREATE TRIGGER trg_Attachment_LockedNoUpdate BEFORE UPDATE ON Attachments WHEN OLD.IsLocked = 1
BEGIN SELECT RAISE(ABORT, 'Attachment is locked evidence'); END;

-- Gate: legal transitions only. Defined BEFORE the other gate triggers on purpose: SQLite fires
-- same-event triggers newest-first, so the specific rule messages below surface before this generic one.
-- Legal: Pending->InProgress; InProgress->Certified|Failed|Waived; Failed->InProgress;
-- Certified->InProgress (decertify). Certified->Failed and Waived->anything are illegal.
CREATE TRIGGER trg_Gate_Transition BEFORE UPDATE OF Status ON StageGates
WHEN NEW.Status <> OLD.Status AND NOT (
       (OLD.Status = 'Pending'    AND NEW.Status = 'InProgress')
    OR (OLD.Status = 'InProgress' AND NEW.Status IN ('Certified','Failed','Waived'))
    OR (OLD.Status = 'Failed'     AND NEW.Status = 'InProgress')
    OR (OLD.Status = 'Certified'  AND NEW.Status = 'InProgress')
)
BEGIN SELECT RAISE(ABORT, 'Illegal gate status transition'); END;

-- Train: legal transitions only
CREATE TRIGGER trg_Train_Transition BEFORE UPDATE OF CurrentStatus ON ReleaseTrains
WHEN NEW.CurrentStatus <> OLD.CurrentStatus AND NOT (
       (OLD.CurrentStatus = 'Planning'  AND NEW.CurrentStatus IN ('Gated','Aborted'))
    OR (OLD.CurrentStatus = 'Gated'     AND NEW.CurrentStatus IN ('Planning','Executing','Aborted'))
    OR (OLD.CurrentStatus = 'Executing' AND NEW.CurrentStatus IN ('Complete','Aborted'))
)
BEGIN SELECT RAISE(ABORT, 'Illegal train status transition'); END;

-- Train: gate lockout
CREATE TRIGGER trg_Train_GateLockout BEFORE UPDATE OF CurrentStatus ON ReleaseTrains
WHEN NEW.CurrentStatus IN ('Gated','Executing','Complete') AND NEW.CurrentStatus <> OLD.CurrentStatus AND (
       (OLD.CurrentStatus = 'Planning'  AND NEW.CurrentStatus IN ('Gated','Aborted'))
    OR (OLD.CurrentStatus = 'Gated'     AND NEW.CurrentStatus IN ('Planning','Executing','Aborted'))
    OR (OLD.CurrentStatus = 'Executing' AND NEW.CurrentStatus IN ('Complete','Aborted')))
 AND EXISTS (
    SELECT 1 FROM StageGates g
    WHERE g.ReleaseTrainId = NEW.Id
      AND g.Status NOT IN ('Certified','Waived')
      AND (CASE g.RequiredBeforeStatus WHEN 'Gated' THEN 1 WHEN 'Executing' THEN 2 ELSE 3 END)
       <= (CASE NEW.CurrentStatus      WHEN 'Gated' THEN 1 WHEN 'Executing' THEN 2 ELSE 3 END)
 )
BEGIN SELECT RAISE(ABORT, 'Gate lockout: an uncertified gate blocks this transition'); END;

-- Train: Executing requires a Go decision, a baseline, and (High/VeryHigh) a rehearsed rollback
CREATE TRIGGER trg_Train_ExecutingRequiresGo BEFORE UPDATE OF CurrentStatus ON ReleaseTrains
WHEN NEW.CurrentStatus = 'Executing' AND OLD.CurrentStatus = 'Gated' AND NOT EXISTS (
    SELECT 1 FROM GoNoGoDecisions d WHERE d.ReleaseTrainId = NEW.Id AND d.Decision IN ('Go','GoWithConditions')
      AND d.DecidedAt = (SELECT max(DecidedAt) FROM GoNoGoDecisions WHERE ReleaseTrainId = NEW.Id))
BEGIN SELECT RAISE(ABORT, 'Executing requires a recorded Go decision'); END;

CREATE TRIGGER trg_Train_ExecutingNoExpiredConditions BEFORE UPDATE OF CurrentStatus ON ReleaseTrains
WHEN NEW.CurrentStatus = 'Executing' AND OLD.CurrentStatus = 'Gated' AND EXISTS (
    SELECT 1 FROM GoNoGoConditions c JOIN GoNoGoDecisions d ON d.Id = c.DecisionId
    WHERE d.ReleaseTrainId = NEW.Id AND c.ClosedAt IS NULL
      AND c.ExpiresAt <= COALESCE(NEW.LastChangedAt, strftime('%Y-%m-%dT%H:%M:%SZ','now')))
BEGIN SELECT RAISE(ABORT, 'A Go/No-Go condition expired without being closed'); END;

CREATE TRIGGER trg_Train_ExecutingRequiresBaseline BEFORE UPDATE OF CurrentStatus ON ReleaseTrains
WHEN NEW.CurrentStatus = 'Executing' AND OLD.CurrentStatus = 'Gated'
 AND NOT EXISTS (SELECT 1 FROM Baselines b WHERE b.ReleaseTrainId = NEW.Id)
BEGIN SELECT RAISE(ABORT, 'Executing requires a captured baseline'); END;

CREATE TRIGGER trg_Train_ExecutingRequiresRollback BEFORE UPDATE OF CurrentStatus ON ReleaseTrains
WHEN NEW.CurrentStatus = 'Executing' AND OLD.CurrentStatus = 'Gated'
 AND NEW.RiskTier IN ('High','VeryHigh') AND NEW.RollbackRehearsedAt IS NULL
BEGIN SELECT RAISE(ABORT, 'High-risk train requires a rehearsed rollback'); END;

-- Train: Complete with a bad close code requires a PIR row (service creates it in the same transaction)
CREATE TRIGGER trg_Train_CompleteRequiresPir AFTER UPDATE OF CurrentStatus ON ReleaseTrains
WHEN NEW.CurrentStatus = 'Complete' AND NEW.CloseCode IN ('SuccessfulWithIssues','Unsuccessful')
 AND NOT EXISTS (SELECT 1 FROM PostImplementationReviews p WHERE p.ReleaseTrainId = NEW.Id)
BEGIN
    INSERT INTO PostImplementationReviews(Id, ReleaseTrainId, RequiredReason, Status)
    VALUES (lower(hex(randomblob(16))), NEW.Id, 'CloseCode=' || NEW.CloseCode, 'Required');
    INSERT INTO AuditEvents(OccurredAt, ActorUserId, ReleaseTrainId, EntityType, EntityId, Action, AfterJson, WorkspaceId, TenantId)
    VALUES (COALESCE(NEW.LastChangedAt, strftime('%Y-%m-%dT%H:%M:%SZ','now')), NEW.LastChangedByUserId, NEW.Id, 'PostImplementationReview',
            (SELECT Id FROM PostImplementationReviews WHERE ReleaseTrainId = NEW.Id),
            'AutoRequired', json_object('reason', 'CloseCode=' || NEW.CloseCode), NEW.WorkspaceId,
            (SELECT TenantId FROM Workspaces WHERE Id = NEW.WorkspaceId));
END;

-- Baseline: captured automatically when the first gate whose name contains 'Freeze' certifies (D15).
-- The service also exposes an explicit 'capture baseline' action for trains without a freeze gate.
CREATE TRIGGER trg_Gate_CertifyCapturesBaseline AFTER UPDATE OF Status ON StageGates
WHEN NEW.Status = 'Certified' AND OLD.Status <> 'Certified' AND NEW.GateName LIKE '%Freeze%'
 AND NOT EXISTS (SELECT 1 FROM Baselines b WHERE b.ReleaseTrainId = NEW.ReleaseTrainId)
BEGIN
    INSERT INTO Baselines(Id, ReleaseTrainId, CapturedAt, CapturedAtGateId, PlannedReleaseDate, SnapshotJson, CapturedByUserId)
    SELECT lower(hex(randomblob(16))), t.Id, NEW.CertifiedAt, NEW.Id, t.TargetReleaseDate,
           json_object(
             'products', (SELECT json_group_array(json_object('name',ProductName,'version',VersionTag)) FROM BundledProducts WHERE ReleaseTrainId = t.Id),
             'gates',    (SELECT json_group_array(json_object('name',GateName,'dueOn',DueOn)) FROM StageGates WHERE ReleaseTrainId = t.Id),
             'steps',    (SELECT json_group_array(json_object('code',StepCode,'plannedStart',PlannedStartAt,'plannedMin',PlannedDurationMin)) FROM RunbookSteps WHERE ReleaseTrainId = t.Id)
           ),
           NEW.CertifiedByUserId
    FROM ReleaseTrains t WHERE t.Id = NEW.ReleaseTrainId;
    INSERT INTO AuditEvents(OccurredAt, ActorUserId, ReleaseTrainId, EntityType, EntityId, Action, WorkspaceId, TenantId)
    VALUES (COALESCE(NEW.LastChangedAt, strftime('%Y-%m-%dT%H:%M:%SZ','now')), NEW.CertifiedByUserId,
            NEW.ReleaseTrainId, 'Baseline', NEW.ReleaseTrainId, 'AutoCaptured', (SELECT WorkspaceId FROM ReleaseTrains WHERE Id = NEW.ReleaseTrainId),
            (SELECT w.TenantId FROM ReleaseTrains r JOIN Workspaces w ON w.Id = r.WorkspaceId WHERE r.Id = NEW.ReleaseTrainId));
END;

-- Gate: log every status change (actor from LastChangedByUserId, which must be set)
CREATE TRIGGER trg_Gate_RequireActor BEFORE UPDATE OF Status ON StageGates
WHEN NEW.Status <> OLD.Status AND NEW.LastChangedByUserId IS NULL
BEGIN SELECT RAISE(ABORT, 'Gate status change requires LastChangedByUserId'); END;

CREATE TRIGGER trg_Gate_LogTransition AFTER UPDATE OF Status ON StageGates
WHEN NEW.Status <> OLD.Status
BEGIN
    INSERT INTO GateTransitions(StageGateId, FromStatus, ToStatus, ActorUserId, OccurredAt)
    VALUES (NEW.Id, OLD.Status, NEW.Status, NEW.LastChangedByUserId, COALESCE(NEW.LastChangedAt, strftime('%Y-%m-%dT%H:%M:%SZ','now')));
END;

-- Gate: certification rules
CREATE TRIGGER trg_Gate_CertifyRequiresTasks BEFORE UPDATE OF Status ON StageGates
WHEN NEW.Status = 'Certified' AND EXISTS (SELECT 1 FROM ChecklistTasks t WHERE t.StageGateId = NEW.Id AND t.IsCompleted = 0)
BEGIN SELECT RAISE(ABORT, 'Gate has open checklist tasks'); END;

-- Open item 14 (provisional default): a Compliance gate cannot certify with zero tasks.
CREATE TRIGGER trg_Gate_ComplianceNeedsTask BEFORE UPDATE OF Status ON StageGates
WHEN NEW.Status = 'Certified' AND NEW.GateClass = 'Compliance'
 AND NOT EXISTS (SELECT 1 FROM ChecklistTasks t WHERE t.StageGateId = NEW.Id)
BEGIN SELECT RAISE(ABORT, 'Compliance gate needs at least one task'); END;

CREATE TRIGGER trg_Gate_CertifyInOrder BEFORE UPDATE OF Status ON StageGates
WHEN NEW.Status IN ('Certified','Waived') AND EXISTS (
    SELECT 1 FROM StageGates p WHERE p.ReleaseTrainId = NEW.ReleaseTrainId
      AND p.SequenceOrder < NEW.SequenceOrder AND p.Status NOT IN ('Certified','Waived'))
BEGIN SELECT RAISE(ABORT, 'An earlier gate is not certified'); END;

CREATE TRIGGER trg_Gate_ComplianceCertifierRole BEFORE UPDATE OF Status ON StageGates
WHEN NEW.Status IN ('Certified','Waived') AND NEW.GateClass = 'Compliance' AND NEW.CertifiedByUserId IS NOT NULL
 AND COALESCE((SELECT m.Role FROM WorkspaceMembers m JOIN ReleaseTrains t ON t.WorkspaceId = m.WorkspaceId
               WHERE t.Id = NEW.ReleaseTrainId AND m.UserId = NEW.CertifiedByUserId), '') <> 'GovernanceOfficer'
BEGIN SELECT RAISE(ABORT, 'Compliance gates are certified by Governance Officers only'); END;

-- Segregation of duties: the certifier of a Compliance gate completed none of its tasks
CREATE TRIGGER trg_Gate_CertifierNotTaskAuthor BEFORE UPDATE OF Status ON StageGates
WHEN NEW.Status = 'Certified' AND NEW.GateClass = 'Compliance'
 AND EXISTS (SELECT 1 FROM ChecklistTasks t WHERE t.StageGateId = NEW.Id AND t.CompletedByUserId = NEW.CertifiedByUserId)
BEGIN SELECT RAISE(ABORT, 'Segregation of duties: certifier completed a task in this gate'); END;

CREATE TRIGGER trg_Gate_WaiveRequiresApproval BEFORE UPDATE OF Status ON StageGates
WHEN NEW.Status = 'Waived' AND NOT EXISTS (
    SELECT 1 FROM GateWaivers w WHERE w.StageGateId = NEW.Id AND w.ApprovedByUserId IS NOT NULL)
BEGIN SELECT RAISE(ABORT, 'Waiver requires a second approver'); END;

-- Gate certified => lock its evidence
CREATE TRIGGER trg_Gate_CertifyLocksEvidence AFTER UPDATE OF Status ON StageGates
WHEN NEW.Status IN ('Certified','Waived')
BEGIN
    UPDATE Attachments SET IsLocked = 1
     WHERE IsLocked = 0 AND ((EntityType = 'Gate' AND EntityId = NEW.Id)
        OR (EntityType = 'Task' AND EntityId IN (SELECT Id FROM ChecklistTasks WHERE StageGateId = NEW.Id)));
    INSERT INTO AuditEvents(OccurredAt, ActorUserId, ReleaseTrainId, EntityType, EntityId, Action, WorkspaceId, TenantId)
    SELECT COALESCE(NEW.LastChangedAt, strftime('%Y-%m-%dT%H:%M:%SZ','now')), NEW.LastChangedByUserId,
           NEW.ReleaseTrainId, 'StageGate', NEW.Id, 'EvidenceLocked', (SELECT WorkspaceId FROM ReleaseTrains WHERE Id = NEW.ReleaseTrainId),
           (SELECT w.TenantId FROM ReleaseTrains r JOIN Workspaces w ON w.Id = r.WorkspaceId WHERE r.Id = NEW.ReleaseTrainId)
    WHERE OLD.Status NOT IN ('Certified','Waived');
END;

-- Approver roles: waiver approver is a Governance Officer (D10); freeze-override approver is a
-- Release Manager or Governance Officer. Every role trigger reads the role held in the train's workspace (D45, REOS-105):
-- someone who is not a member of that workspace holds no role there.
CREATE TRIGGER trg_Waiver_ApproverRole BEFORE UPDATE OF ApprovedByUserId ON GateWaivers
WHEN NEW.ApprovedByUserId IS NOT NULL
 AND COALESCE((SELECT m.Role FROM WorkspaceMembers m JOIN ReleaseTrains t ON t.WorkspaceId = m.WorkspaceId JOIN StageGates g ON g.ReleaseTrainId = t.Id
               WHERE g.Id = NEW.StageGateId AND m.UserId = NEW.ApprovedByUserId), '') <> 'GovernanceOfficer'
BEGIN SELECT RAISE(ABORT, 'Waivers are approved by a Governance Officer'); END;

CREATE TRIGGER trg_Waiver_ApproverRoleInsert BEFORE INSERT ON GateWaivers
WHEN NEW.ApprovedByUserId IS NOT NULL
 AND COALESCE((SELECT m.Role FROM WorkspaceMembers m JOIN ReleaseTrains t ON t.WorkspaceId = m.WorkspaceId JOIN StageGates g ON g.ReleaseTrainId = t.Id
               WHERE g.Id = NEW.StageGateId AND m.UserId = NEW.ApprovedByUserId), '') <> 'GovernanceOfficer'
BEGIN SELECT RAISE(ABORT, 'Waivers are approved by a Governance Officer'); END;

-- A waiver is approved or declined (REOS-113): by a Governance Officer other than the requester, and never both.
CREATE TRIGGER trg_Waiver_DeclineRole BEFORE UPDATE OF DeclinedByUserId ON GateWaivers
WHEN NEW.DeclinedByUserId IS NOT NULL
 AND COALESCE((SELECT m.Role FROM WorkspaceMembers m JOIN ReleaseTrains t ON t.WorkspaceId = m.WorkspaceId JOIN StageGates g ON g.ReleaseTrainId = t.Id
               WHERE g.Id = NEW.StageGateId AND m.UserId = NEW.DeclinedByUserId), '') <> 'GovernanceOfficer'
BEGIN SELECT RAISE(ABORT, 'Waivers are declined by a Governance Officer'); END;

CREATE TRIGGER trg_Waiver_DeclineDistinct BEFORE UPDATE OF DeclinedByUserId ON GateWaivers
WHEN NEW.DeclinedByUserId IS NOT NULL AND NEW.DeclinedByUserId = NEW.RequestedByUserId
BEGIN SELECT RAISE(ABORT, 'A waiver needs two distinct people: the requester cannot decline it'); END;

CREATE TRIGGER trg_Waiver_ApprovedOrDeclined BEFORE UPDATE OF ApprovedByUserId, DeclinedByUserId ON GateWaivers
WHEN (NEW.ApprovedByUserId IS NOT NULL AND NEW.DeclinedByUserId IS NOT NULL) OR (OLD.DeclinedAt IS NOT NULL AND NEW.ApprovedByUserId IS NOT NULL)
BEGIN SELECT RAISE(ABORT, 'A waiver is approved or declined, not both'); END;

CREATE TRIGGER trg_Override_NoUpdate BEFORE UPDATE ON FreezeOverrides
BEGIN SELECT RAISE(ABORT, 'Freeze overrides are immutable; renew with a new row'); END;
CREATE TRIGGER trg_Override_NoDelete BEFORE DELETE ON FreezeOverrides
BEGIN SELECT RAISE(ABORT, 'Freeze overrides are immutable; renew with a new row'); END;

CREATE TRIGGER trg_Override_ApproverRole BEFORE INSERT ON FreezeOverrides
WHEN COALESCE((SELECT m.Role FROM WorkspaceMembers m JOIN ReleaseTrains t ON t.WorkspaceId = m.WorkspaceId
               WHERE t.Id = NEW.ReleaseTrainId AND m.UserId = NEW.ApprovedByUserId), '') NOT IN ('ReleaseManager','GovernanceOfficer')
BEGIN SELECT RAISE(ABORT, 'Freeze overrides are approved by a Release Manager or Governance Officer'); END;

-- Task reopen or insert decertifies its gate
CREATE TRIGGER trg_Task_ReopenDecertifies AFTER UPDATE OF IsCompleted ON ChecklistTasks
WHEN OLD.IsCompleted = 1 AND NEW.IsCompleted = 0
BEGIN
    INSERT INTO AuditEvents(OccurredAt, ActorUserId, ReleaseTrainId, EntityType, EntityId, Action, WorkspaceId, TenantId)
    SELECT COALESCE(NEW.LastChangedAt, strftime('%Y-%m-%dT%H:%M:%SZ','now')), NEW.LastChangedByUserId,
           g.ReleaseTrainId, 'StageGate', g.Id, 'Decertified', (SELECT WorkspaceId FROM ReleaseTrains WHERE Id = g.ReleaseTrainId),
           (SELECT w.TenantId FROM ReleaseTrains r JOIN Workspaces w ON w.Id = r.WorkspaceId WHERE r.Id = g.ReleaseTrainId)
      FROM StageGates g WHERE g.Id = NEW.StageGateId AND g.Status = 'Certified';
    UPDATE StageGates SET Status = 'InProgress', CertifiedByUserId = NULL, CertifiedAt = NULL,
           LastChangedByUserId = NEW.LastChangedByUserId, LastChangedAt = NEW.LastChangedAt, Version = Version + 1
     WHERE Id = NEW.StageGateId AND Status = 'Certified';
END;

CREATE TRIGGER trg_Task_InsertDecertifies AFTER INSERT ON ChecklistTasks
WHEN NEW.IsCompleted = 0
BEGIN
    INSERT INTO AuditEvents(OccurredAt, ActorUserId, ReleaseTrainId, EntityType, EntityId, Action, WorkspaceId, TenantId)
    SELECT COALESCE(NEW.LastChangedAt, strftime('%Y-%m-%dT%H:%M:%SZ','now')), NEW.LastChangedByUserId,
           g.ReleaseTrainId, 'StageGate', g.Id, 'Decertified', (SELECT WorkspaceId FROM ReleaseTrains WHERE Id = g.ReleaseTrainId),
           (SELECT w.TenantId FROM ReleaseTrains r JOIN Workspaces w ON w.Id = r.WorkspaceId WHERE r.Id = g.ReleaseTrainId)
      FROM StageGates g WHERE g.Id = NEW.StageGateId AND g.Status = 'Certified';
    UPDATE StageGates SET Status = 'InProgress', CertifiedByUserId = NULL, CertifiedAt = NULL,
           LastChangedByUserId = NEW.LastChangedByUserId, LastChangedAt = NEW.LastChangedAt, Version = Version + 1
     WHERE Id = NEW.StageGateId AND Status = 'Certified';
END;

-- Runbook: a Live run may start only while the train is Executing
CREATE TRIGGER trg_Run_LiveRequiresExecuting BEFORE INSERT ON RunbookRuns
WHEN NEW.Mode = 'Live' AND (SELECT CurrentStatus FROM ReleaseTrains WHERE Id = NEW.ReleaseTrainId) <> 'Executing'
BEGIN SELECT RAISE(ABORT, 'Live run requires the train to be Executing'); END;

-- Runbook: a step cannot start before its dependencies are Done in the same run
CREATE TRIGGER trg_Step_DependenciesDone BEFORE UPDATE OF Status ON StepExecutions
WHEN NEW.Status = 'Running' AND EXISTS (
    SELECT 1 FROM StepDependencies d
    LEFT JOIN StepExecutions e ON e.StepId = d.DependsOnStepId AND e.RunId = NEW.RunId
    WHERE d.StepId = NEW.StepId AND COALESCE(e.Status,'Scheduled') NOT IN ('Done','Skipped'))
BEGIN SELECT RAISE(ABORT, 'Dependency not complete'); END;

-- Freeze: a Live Deploy-section step cannot start inside an active freeze without an unexpired override
CREATE TRIGGER trg_Step_FreezeLockout BEFORE UPDATE OF Status ON StepExecutions
WHEN NEW.Status = 'Running'
 AND (SELECT Mode FROM RunbookRuns WHERE Id = NEW.RunId) = 'Live'
 AND (SELECT Section FROM RunbookSteps WHERE Id = NEW.StepId) = 'Deploy'
 AND EXISTS (
    SELECT 1 FROM FreezeWindows f
    JOIN RunbookSteps s ON s.Id = NEW.StepId
    LEFT JOIN BundledProducts p ON p.Id = s.BundledProductId
    WHERE f.Kind = 'Freeze'
      AND f.WorkspaceId = (SELECT WorkspaceId FROM ReleaseTrains WHERE Id = s.ReleaseTrainId)   -- another workspace's freeze never applies
      AND NEW.ActualStartAt >= f.StartsAt AND NEW.ActualStartAt < f.EndsAt
      AND (f.ProductPattern IS NULL OR (p.ProductName IS NOT NULL AND p.ProductName GLOB f.ProductPattern))
      AND NOT EXISTS (
          SELECT 1 FROM FreezeOverrides o
          WHERE o.FreezeWindowId = f.Id AND o.ReleaseTrainId = s.ReleaseTrainId AND o.ExpiresAt > NEW.ActualStartAt))
BEGIN SELECT RAISE(ABORT, 'Freeze window: no valid override for this train'); END;

-- Go/No-Go: conditions must belong to a GoWithConditions decision
CREATE TRIGGER trg_Condition_RequiresConditionalGo BEFORE INSERT ON GoNoGoConditions
WHEN (SELECT Decision FROM GoNoGoDecisions WHERE Id = NEW.DecisionId) <> 'GoWithConditions'
BEGIN SELECT RAISE(ABORT, 'Conditions belong to a GoWithConditions decision'); END;

-- Imports: a job with errors cannot commit (also a CHECK; trigger gives the message)
CREATE TRIGGER trg_Import_NoCommitWithErrors BEFORE UPDATE OF Status ON ImportJobs
WHEN NEW.Status = 'Committed' AND NEW.ErrorCount > 0
BEGIN SELECT RAISE(ABORT, 'Import has row errors; fix the file and re-preview'); END;

-- Release keys, deployments (REOS-107, REOS-110)
CREATE TRIGGER trg_Train_KeyImmutable BEFORE UPDATE OF ReleaseKey ON ReleaseTrains WHEN OLD.ReleaseKey IS NOT NULL AND NEW.ReleaseKey IS NOT OLD.ReleaseKey
BEGIN SELECT RAISE(ABORT, 'A release key never changes'); END;
CREATE TRIGGER trg_Train_AssignKey AFTER INSERT ON ReleaseTrains WHEN NEW.ReleaseKey IS NULL
BEGIN
    UPDATE Workspaces SET NextKeyNumber = NextKeyNumber + 1 WHERE Id = NEW.WorkspaceId;
    UPDATE ReleaseTrains SET ReleaseKey = (SELECT KeyPrefix || '-' || (NextKeyNumber - 1) FROM Workspaces WHERE Id = NEW.WorkspaceId) WHERE Id = NEW.Id;
END;
-- Release types (REOS-116, D46, D48): a release has a type once its workspace has types, never loses it, and carries a Beta number exactly when the type is a Beta type.
-- A workspace with no types at all (a database opened before the app seeded them) cannot be asked for one; the app seeds every workspace at start and when it is created.
CREATE TRIGGER trg_Train_TypeRules_Insert BEFORE INSERT ON ReleaseTrains
BEGIN
    SELECT RAISE(ABORT, 'A release needs a release type')
     WHERE NEW.ReleaseTypeId IS NULL AND EXISTS (SELECT 1 FROM ReleaseTypes x WHERE x.WorkspaceId = NEW.WorkspaceId);
    SELECT RAISE(ABORT, 'A release in a version needs a release type') WHERE NEW.ReleaseVersionId IS NOT NULL AND NEW.ReleaseTypeId IS NULL;
    SELECT RAISE(ABORT, 'Only a Beta release carries a Beta number')
     WHERE NEW.BetaNumber IS NOT NULL AND NOT EXISTS (SELECT 1 FROM ReleaseTypes x WHERE x.Id = NEW.ReleaseTypeId AND x.IsBeta = 1);
    SELECT RAISE(ABORT, 'A Beta release needs its number, 1 to 3')
     WHERE NEW.BetaNumber IS NULL AND EXISTS (SELECT 1 FROM ReleaseTypes x WHERE x.Id = NEW.ReleaseTypeId AND x.IsBeta = 1);
END;
CREATE TRIGGER trg_Train_TypeRules_Update BEFORE UPDATE OF ReleaseTypeId, BetaNumber, ReleaseVersionId ON ReleaseTrains
BEGIN
    SELECT RAISE(ABORT, 'A release cannot lose its release type') WHERE NEW.ReleaseTypeId IS NULL AND OLD.ReleaseTypeId IS NOT NULL;
    SELECT RAISE(ABORT, 'A release in a version needs a release type') WHERE NEW.ReleaseVersionId IS NOT NULL AND NEW.ReleaseTypeId IS NULL;
    SELECT RAISE(ABORT, 'Only a Beta release carries a Beta number')
     WHERE NEW.BetaNumber IS NOT NULL AND NOT EXISTS (SELECT 1 FROM ReleaseTypes x WHERE x.Id = NEW.ReleaseTypeId AND x.IsBeta = 1);
    SELECT RAISE(ABORT, 'A Beta release needs its number, 1 to 3')
     WHERE NEW.BetaNumber IS NULL AND EXISTS (SELECT 1 FROM ReleaseTypes x WHERE x.Id = NEW.ReleaseTypeId AND x.IsBeta = 1);
END;
CREATE TRIGGER trg_ReleaseType_BetaFlagLocked BEFORE UPDATE OF IsBeta ON ReleaseTypes WHEN NEW.IsBeta <> OLD.IsBeta
BEGIN
    SELECT RAISE(ABORT, 'A release type that releases use cannot become or stop being a Beta type')
     WHERE EXISTS (SELECT 1 FROM ReleaseTrains t WHERE t.ReleaseTypeId = OLD.Id);
END;
CREATE TRIGGER trg_Client_SegmentRules_Insert BEFORE INSERT ON Clients
BEGIN
    SELECT RAISE(ABORT, 'Only an On-Demand client has a CERT environment') WHERE NEW.Segment = 'Standard' AND NEW.CertEnvironmentId IS NOT NULL;
    SELECT RAISE(ABORT, 'An On-Demand client needs a CERT environment') WHERE NEW.Segment = 'OnDemand' AND NEW.CertEnvironmentId IS NULL;
END;
CREATE TRIGGER trg_Client_SegmentRules_Update BEFORE UPDATE OF Segment, CertEnvironmentId ON Clients
BEGIN
    SELECT RAISE(ABORT, 'Only an On-Demand client has a CERT environment') WHERE NEW.Segment = 'Standard' AND NEW.CertEnvironmentId IS NOT NULL;
    SELECT RAISE(ABORT, 'An On-Demand client needs a CERT environment') WHERE NEW.Segment = 'OnDemand' AND NEW.CertEnvironmentId IS NULL;
END;
CREATE TRIGGER trg_ClientDate_Rules_Insert BEFORE INSERT ON ReleaseClientDates
BEGIN
    SELECT RAISE(ABORT, 'Only an On-Demand client has its own date on a release')
     WHERE EXISTS (SELECT 1 FROM Clients c WHERE c.Id = NEW.ClientId AND c.Segment <> 'OnDemand');
END;
CREATE TRIGGER trg_ClientDate_Rules_Update BEFORE UPDATE OF ReleaseTrainId, ClientId ON ReleaseClientDates
BEGIN
    SELECT RAISE(ABORT, 'A client date keeps its release and client') WHERE NEW.ReleaseTrainId IS NOT OLD.ReleaseTrainId OR NEW.ClientId IS NOT OLD.ClientId;
END;
CREATE TRIGGER trg_Deployment_Transition BEFORE UPDATE OF State ON Deployments WHEN NEW.State <> OLD.State
BEGIN
    SELECT RAISE(ABORT, 'Illegal deployment state transition')
     WHERE NOT ((OLD.State = 'Queued' AND NEW.State IN ('Running','Failed'))
             OR (OLD.State = 'Running' AND NEW.State IN ('Paused','Successful','Failed','RolledBack'))
             OR (OLD.State = 'Paused' AND NEW.State IN ('Running','Failed','RolledBack'))
             OR (OLD.State IN ('Successful','Failed') AND NEW.State = 'RolledBack'));
END;
CREATE TRIGGER trg_DeploymentEvent_NoUpdate BEFORE UPDATE ON DeploymentEvents BEGIN SELECT RAISE(ABORT, 'DeploymentEvents is append-only'); END;

-- Run pause (REOS-112): while a run is paused no step of it can start. Created after the other step triggers so its message is the one a caller sees.
CREATE TRIGGER trg_Step_RunPaused BEFORE UPDATE OF Status ON StepExecutions
WHEN NEW.Status = 'Running' AND (SELECT PausedAt FROM RunbookRuns WHERE Id = NEW.RunId) IS NOT NULL
BEGIN SELECT RAISE(ABORT, 'The run is paused: no step can start until it is resumed'); END;

-- Approvals (REOS-113). Eligibility and separation of duties are the database's rules too; the service checks them first for a readable reason.
CREATE TRIGGER trg_Approval_ApprovedNeedsAll BEFORE UPDATE OF Status ON Approvals
WHEN NEW.Status = 'Approved' AND (NOT EXISTS (SELECT 1 FROM ApprovalDecisions d WHERE d.ApprovalId = NEW.Id)
                               OR EXISTS (SELECT 1 FROM ApprovalDecisions d WHERE d.ApprovalId = NEW.Id AND d.Decision IS NOT 'Approved'))
BEGIN SELECT RAISE(ABORT, 'Every required approver must approve first'); END;

CREATE TRIGGER trg_Approval_Final BEFORE UPDATE OF Status ON Approvals
WHEN OLD.Status IN ('Approved','Cancelled') AND NEW.Status <> OLD.Status
BEGIN SELECT RAISE(ABORT, 'An approved or cancelled approval is final'); END;

CREATE TRIGGER trg_ApprovalDecision_ApprovalOpen BEFORE UPDATE ON ApprovalDecisions
WHEN (SELECT Status FROM Approvals WHERE Id = NEW.ApprovalId) IN ('Approved','Cancelled')
BEGIN SELECT RAISE(ABORT, 'The approval is closed'); END;

CREATE TRIGGER trg_ApprovalDecision_Final BEFORE UPDATE OF Decision ON ApprovalDecisions
WHEN OLD.Decision IS NOT NULL AND NEW.Decision IS NOT NULL
BEGIN SELECT RAISE(ABORT, 'A decision is final; the requester resubmits the approval for a new round'); END;

CREATE TRIGGER trg_ApprovalDecision_Eligible BEFORE UPDATE OF Decision ON ApprovalDecisions
WHEN NEW.Decision IS NOT NULL
BEGIN
    SELECT RAISE(ABORT, 'Not an eligible approver for this seat')
     WHERE NOT EXISTS (
        SELECT 1 FROM Approvals a JOIN ReleaseTrains t ON t.Id = a.ReleaseTrainId
         WHERE a.Id = NEW.ApprovalId
           AND EXISTS (SELECT 1 FROM WorkspaceMembers m WHERE m.WorkspaceId = a.WorkspaceId AND m.UserId = NEW.DecidedByUserId)
           AND ((NEW.EligibleKind = 'ReleaseOwner' AND t.OwnerUserId = NEW.DecidedByUserId)
             OR (NEW.EligibleKind = 'WorkspaceRole' AND EXISTS (SELECT 1 FROM WorkspaceMembers m WHERE m.WorkspaceId = a.WorkspaceId AND m.UserId = NEW.DecidedByUserId AND m.Role = NEW.EligibleValue))
             OR (NEW.EligibleKind = 'Team' AND EXISTS (SELECT 1 FROM TeamMembers tm WHERE tm.TeamId = NEW.EligibleValue AND tm.UserId = NEW.DecidedByUserId))));
END;

CREATE TRIGGER trg_ApprovalDecision_Separation BEFORE UPDATE OF Decision ON ApprovalDecisions
WHEN NEW.Decision = 'Approved'
BEGIN
    SELECT RAISE(ABORT, 'Separation of duties: you cannot approve a change you requested')
     WHERE EXISTS (SELECT 1 FROM Approvals a WHERE a.Id = NEW.ApprovalId AND a.RequestedByUserId = NEW.DecidedByUserId);
    SELECT RAISE(ABORT, 'Separation of duties: on a Production change the release owner approves only the release owner seat')
     WHERE NEW.EligibleKind <> 'ReleaseOwner'
       AND EXISTS (SELECT 1 FROM Approvals a JOIN ReleaseTrains t ON t.Id = a.ReleaseTrainId JOIN Environments e ON e.Id = a.EnvironmentId
                    WHERE a.Id = NEW.ApprovalId AND e.Kind = 'Production' AND t.OwnerUserId = NEW.DecidedByUserId);
    SELECT RAISE(ABORT, 'Separation of duties: one person cannot hold two seats on a Production change')
     WHERE EXISTS (SELECT 1 FROM ApprovalDecisions d JOIN Approvals a ON a.Id = d.ApprovalId JOIN Environments e ON e.Id = a.EnvironmentId
                    WHERE d.ApprovalId = NEW.ApprovalId AND d.Id <> NEW.Id AND d.Decision = 'Approved' AND d.DecidedByUserId = NEW.DecidedByUserId AND e.Kind = 'Production');
END;

-- =====================================================================
-- 10b. Workspace boundary (D45, REOS-104)
-- =====================================================================
-- A root row never moves to another workspace, and no row references a row of another workspace. Child rows take their
-- workspace from their parent (train, template, export job); rows of one train that point at each other (product, gate, step,
-- run, communication template, dispatch) must be in the same train, and such rows never move to another train.
-- One trigger per table and event; each check raises its own message. A reference to a missing row is left to the foreign key.

-- Roots: WorkspaceId never changes
CREATE TRIGGER trg_Ws_Holidays_Update BEFORE UPDATE OF WorkspaceId ON Holidays WHEN NEW.WorkspaceId IS NOT OLD.WorkspaceId
BEGIN SELECT RAISE(ABORT, 'A row cannot move to another workspace'); END;
CREATE TRIGGER trg_Ws_TrainTemplates_Update BEFORE UPDATE OF WorkspaceId, SupersedesTemplateId ON TrainTemplates
BEGIN
    SELECT RAISE(ABORT, 'A row cannot move to another workspace') WHERE NEW.WorkspaceId IS NOT OLD.WorkspaceId;
    SELECT RAISE(ABORT, 'The previous version belongs to another workspace')
     WHERE EXISTS (SELECT 1 FROM TrainTemplates x WHERE x.Id = NEW.SupersedesTemplateId AND x.WorkspaceId IS NOT NEW.WorkspaceId);
END;
CREATE TRIGGER trg_Ws_CommTemplateLibrary_Update BEFORE UPDATE OF WorkspaceId ON CommTemplateLibrary WHEN NEW.WorkspaceId IS NOT OLD.WorkspaceId
BEGIN SELECT RAISE(ABORT, 'A row cannot move to another workspace'); END;
CREATE TRIGGER trg_Ws_FreezeWindows_Update BEFORE UPDATE OF WorkspaceId ON FreezeWindows WHEN NEW.WorkspaceId IS NOT OLD.WorkspaceId
BEGIN SELECT RAISE(ABORT, 'A row cannot move to another workspace'); END;
CREATE TRIGGER trg_Ws_WebhookDestinations_Update BEFORE UPDATE OF WorkspaceId ON WebhookDestinations WHEN NEW.WorkspaceId IS NOT OLD.WorkspaceId
BEGIN SELECT RAISE(ABORT, 'A row cannot move to another workspace'); END;
CREATE TRIGGER trg_Ws_Notifications_Update BEFORE UPDATE OF WorkspaceId ON Notifications WHEN NEW.WorkspaceId IS NOT OLD.WorkspaceId
BEGIN SELECT RAISE(ABORT, 'A row cannot move to another workspace'); END;
CREATE TRIGGER trg_Ws_IcsTokens_Update BEFORE UPDATE OF WorkspaceId ON IcsTokens WHEN NEW.WorkspaceId IS NOT OLD.WorkspaceId
BEGIN SELECT RAISE(ABORT, 'A row cannot move to another workspace'); END;
CREATE TRIGGER trg_Ws_ConnectorState_Update BEFORE UPDATE OF WorkspaceId ON ConnectorState WHEN NEW.WorkspaceId IS NOT OLD.WorkspaceId
BEGIN SELECT RAISE(ABORT, 'A row cannot move to another workspace'); END;

-- Roots that point at other roots
CREATE TRIGGER trg_Ws_ReleaseTrains_Insert BEFORE INSERT ON ReleaseTrains
BEGIN
    SELECT RAISE(ABORT, 'The template belongs to another workspace')
     WHERE EXISTS (SELECT 1 FROM TrainTemplates x WHERE x.Id = NEW.TemplateId AND x.WorkspaceId IS NOT NEW.WorkspaceId);
    SELECT RAISE(ABORT, 'The cloned-from train belongs to another workspace')
     WHERE EXISTS (SELECT 1 FROM ReleaseTrains x WHERE x.Id = NEW.ClonedFromTrainId AND x.WorkspaceId IS NOT NEW.WorkspaceId);
    SELECT RAISE(ABORT, 'The owner is not a member of this workspace')
     WHERE NEW.OwnerUserId IS NOT NULL AND NOT EXISTS (SELECT 1 FROM WorkspaceMembers m WHERE m.UserId = NEW.OwnerUserId AND m.WorkspaceId = NEW.WorkspaceId);
    SELECT RAISE(ABORT, 'The on-call person is not a member of this workspace')
     WHERE NEW.OnCallUserId IS NOT NULL AND NOT EXISTS (SELECT 1 FROM WorkspaceMembers m WHERE m.UserId = NEW.OnCallUserId AND m.WorkspaceId = NEW.WorkspaceId);
    SELECT RAISE(ABORT, 'The owning team belongs to another workspace')
     WHERE EXISTS (SELECT 1 FROM Teams x WHERE x.Id = NEW.OwnerTeamId AND x.WorkspaceId IS NOT NEW.WorkspaceId);
    SELECT RAISE(ABORT, 'The on-call team belongs to another workspace')
     WHERE EXISTS (SELECT 1 FROM Teams x WHERE x.Id = NEW.OnCallTeamId AND x.WorkspaceId IS NOT NEW.WorkspaceId);
    SELECT RAISE(ABORT, 'The release type belongs to another workspace')
     WHERE EXISTS (SELECT 1 FROM ReleaseTypes x WHERE x.Id = NEW.ReleaseTypeId AND x.WorkspaceId IS NOT NEW.WorkspaceId);
    SELECT RAISE(ABORT, 'The version belongs to another workspace')
     WHERE EXISTS (SELECT 1 FROM ReleaseVersions x WHERE x.Id = NEW.ReleaseVersionId AND x.WorkspaceId IS NOT NEW.WorkspaceId);
END;
CREATE TRIGGER trg_Ws_ReleaseTrains_Update BEFORE UPDATE OF WorkspaceId, TemplateId, ClonedFromTrainId, OwnerUserId, OwnerTeamId, OnCallUserId, OnCallTeamId, ReleaseTypeId, ReleaseVersionId ON ReleaseTrains
BEGIN
    SELECT RAISE(ABORT, 'A row cannot move to another workspace') WHERE NEW.WorkspaceId IS NOT OLD.WorkspaceId;
    SELECT RAISE(ABORT, 'The template belongs to another workspace')
     WHERE EXISTS (SELECT 1 FROM TrainTemplates x WHERE x.Id = NEW.TemplateId AND x.WorkspaceId IS NOT NEW.WorkspaceId);
    SELECT RAISE(ABORT, 'The cloned-from train belongs to another workspace')
     WHERE EXISTS (SELECT 1 FROM ReleaseTrains x WHERE x.Id = NEW.ClonedFromTrainId AND x.WorkspaceId IS NOT NEW.WorkspaceId);
    SELECT RAISE(ABORT, 'The owner is not a member of this workspace')
     WHERE NEW.OwnerUserId IS NOT NULL AND NOT EXISTS (SELECT 1 FROM WorkspaceMembers m WHERE m.UserId = NEW.OwnerUserId AND m.WorkspaceId = NEW.WorkspaceId);
    SELECT RAISE(ABORT, 'The on-call person is not a member of this workspace')
     WHERE NEW.OnCallUserId IS NOT NULL AND NOT EXISTS (SELECT 1 FROM WorkspaceMembers m WHERE m.UserId = NEW.OnCallUserId AND m.WorkspaceId = NEW.WorkspaceId);
    SELECT RAISE(ABORT, 'The owning team belongs to another workspace')
     WHERE EXISTS (SELECT 1 FROM Teams x WHERE x.Id = NEW.OwnerTeamId AND x.WorkspaceId IS NOT NEW.WorkspaceId);
    SELECT RAISE(ABORT, 'The on-call team belongs to another workspace')
     WHERE EXISTS (SELECT 1 FROM Teams x WHERE x.Id = NEW.OnCallTeamId AND x.WorkspaceId IS NOT NEW.WorkspaceId);
    SELECT RAISE(ABORT, 'The release type belongs to another workspace')
     WHERE EXISTS (SELECT 1 FROM ReleaseTypes x WHERE x.Id = NEW.ReleaseTypeId AND x.WorkspaceId IS NOT NEW.WorkspaceId);
    SELECT RAISE(ABORT, 'The version belongs to another workspace')
     WHERE EXISTS (SELECT 1 FROM ReleaseVersions x WHERE x.Id = NEW.ReleaseVersionId AND x.WorkspaceId IS NOT NEW.WorkspaceId);
END;
CREATE TRIGGER trg_Ws_Teams_Insert BEFORE INSERT ON Teams
BEGIN
    SELECT RAISE(ABORT, 'The webhook destination belongs to another workspace')
     WHERE EXISTS (SELECT 1 FROM WebhookDestinations x WHERE x.Id = NEW.WebhookDestinationId AND x.WorkspaceId IS NOT NEW.WorkspaceId);
END;
CREATE TRIGGER trg_Ws_Teams_Update BEFORE UPDATE OF WorkspaceId, WebhookDestinationId ON Teams
BEGIN
    SELECT RAISE(ABORT, 'A row cannot move to another workspace') WHERE NEW.WorkspaceId IS NOT OLD.WorkspaceId;
    SELECT RAISE(ABORT, 'The webhook destination belongs to another workspace')
     WHERE EXISTS (SELECT 1 FROM WebhookDestinations x WHERE x.Id = NEW.WebhookDestinationId AND x.WorkspaceId IS NOT NEW.WorkspaceId);
END;
CREATE TRIGGER trg_Ws_SyncAlerts_Insert BEFORE INSERT ON SyncAlerts
BEGIN
    SELECT RAISE(ABORT, 'The train belongs to another workspace')
     WHERE EXISTS (SELECT 1 FROM ReleaseTrains x WHERE x.Id = NEW.ReleaseTrainId AND x.WorkspaceId IS NOT NEW.WorkspaceId);
END;
CREATE TRIGGER trg_Ws_SyncAlerts_Update BEFORE UPDATE OF WorkspaceId, ReleaseTrainId ON SyncAlerts
BEGIN
    SELECT RAISE(ABORT, 'A row cannot move to another workspace') WHERE NEW.WorkspaceId IS NOT OLD.WorkspaceId;
    SELECT RAISE(ABORT, 'The train belongs to another workspace')
     WHERE EXISTS (SELECT 1 FROM ReleaseTrains x WHERE x.Id = NEW.ReleaseTrainId AND x.WorkspaceId IS NOT NEW.WorkspaceId);
END;
CREATE TRIGGER trg_Ws_ImportJobs_Insert BEFORE INSERT ON ImportJobs
BEGIN
    SELECT RAISE(ABORT, 'The train belongs to another workspace')
     WHERE EXISTS (SELECT 1 FROM ReleaseTrains x WHERE x.Id = NEW.ReleaseTrainId AND x.WorkspaceId IS NOT NEW.WorkspaceId);
END;
CREATE TRIGGER trg_Ws_ImportJobs_Update BEFORE UPDATE OF WorkspaceId, ReleaseTrainId ON ImportJobs
BEGIN
    SELECT RAISE(ABORT, 'A row cannot move to another workspace') WHERE NEW.WorkspaceId IS NOT OLD.WorkspaceId;
    SELECT RAISE(ABORT, 'The train belongs to another workspace')
     WHERE EXISTS (SELECT 1 FROM ReleaseTrains x WHERE x.Id = NEW.ReleaseTrainId AND x.WorkspaceId IS NOT NEW.WorkspaceId);
END;
CREATE TRIGGER trg_Ws_ExportJobs_Insert BEFORE INSERT ON ExportJobs
BEGIN
    SELECT RAISE(ABORT, 'The train belongs to another workspace')
     WHERE EXISTS (SELECT 1 FROM ReleaseTrains x WHERE x.Id = NEW.ReleaseTrainId AND x.WorkspaceId IS NOT NEW.WorkspaceId);
END;
CREATE TRIGGER trg_Ws_ExportJobs_Update BEFORE UPDATE OF WorkspaceId, ReleaseTrainId ON ExportJobs
BEGIN
    SELECT RAISE(ABORT, 'A row cannot move to another workspace') WHERE NEW.WorkspaceId IS NOT OLD.WorkspaceId;
    SELECT RAISE(ABORT, 'The train belongs to another workspace')
     WHERE EXISTS (SELECT 1 FROM ReleaseTrains x WHERE x.Id = NEW.ReleaseTrainId AND x.WorkspaceId IS NOT NEW.WorkspaceId);
END;
CREATE TRIGGER trg_Ws_AuditEvents_Insert BEFORE INSERT ON AuditEvents
BEGIN
    SELECT RAISE(ABORT, 'The train belongs to another workspace')
     WHERE EXISTS (SELECT 1 FROM ReleaseTrains x WHERE x.Id = NEW.ReleaseTrainId AND x.WorkspaceId IS NOT NEW.WorkspaceId);
END;

-- Template rows: owner teams and library templates from the template's workspace
CREATE TRIGGER trg_Ws_TemplateGates_Insert BEFORE INSERT ON TemplateGates
BEGIN
    SELECT RAISE(ABORT, 'The team belongs to another workspace')
     WHERE EXISTS (SELECT 1 FROM Teams x JOIN TrainTemplates p ON p.Id = NEW.TemplateId
                    WHERE x.Id = NEW.OwnerTeamId AND x.WorkspaceId IS NOT p.WorkspaceId);
END;
CREATE TRIGGER trg_Ws_TemplateGates_Update BEFORE UPDATE OF TemplateId, OwnerTeamId ON TemplateGates
BEGIN
    SELECT RAISE(ABORT, 'The team belongs to another workspace')
     WHERE EXISTS (SELECT 1 FROM Teams x JOIN TrainTemplates p ON p.Id = NEW.TemplateId
                    WHERE x.Id = NEW.OwnerTeamId AND x.WorkspaceId IS NOT p.WorkspaceId);
END;
CREATE TRIGGER trg_Ws_TemplateSteps_Insert BEFORE INSERT ON TemplateSteps
BEGIN
    SELECT RAISE(ABORT, 'The team belongs to another workspace')
     WHERE EXISTS (SELECT 1 FROM Teams x JOIN TrainTemplates p ON p.Id = NEW.TemplateId
                    WHERE x.Id = NEW.OwnerTeamId AND x.WorkspaceId IS NOT p.WorkspaceId);
END;
CREATE TRIGGER trg_Ws_TemplateSteps_Update BEFORE UPDATE OF TemplateId, OwnerTeamId ON TemplateSteps
BEGIN
    SELECT RAISE(ABORT, 'The team belongs to another workspace')
     WHERE EXISTS (SELECT 1 FROM Teams x JOIN TrainTemplates p ON p.Id = NEW.TemplateId
                    WHERE x.Id = NEW.OwnerTeamId AND x.WorkspaceId IS NOT p.WorkspaceId);
END;
CREATE TRIGGER trg_Ws_TemplateCommSchedule_Insert BEFORE INSERT ON TemplateCommSchedule
BEGIN
    SELECT RAISE(ABORT, 'The library template belongs to another workspace')
     WHERE EXISTS (SELECT 1 FROM CommTemplateLibrary x JOIN TrainTemplates p ON p.Id = NEW.TemplateId
                    WHERE x.Id = NEW.LibraryTemplateId AND x.WorkspaceId IS NOT p.WorkspaceId);
END;
CREATE TRIGGER trg_Ws_TemplateCommSchedule_Update BEFORE UPDATE OF TemplateId, LibraryTemplateId ON TemplateCommSchedule
BEGIN
    SELECT RAISE(ABORT, 'The library template belongs to another workspace')
     WHERE EXISTS (SELECT 1 FROM CommTemplateLibrary x JOIN TrainTemplates p ON p.Id = NEW.TemplateId
                    WHERE x.Id = NEW.LibraryTemplateId AND x.WorkspaceId IS NOT p.WorkspaceId);
END;
CREATE TRIGGER trg_Ws_TrainTemplates_Insert BEFORE INSERT ON TrainTemplates
BEGIN
    SELECT RAISE(ABORT, 'The previous version belongs to another workspace')
     WHERE EXISTS (SELECT 1 FROM TrainTemplates x WHERE x.Id = NEW.SupersedesTemplateId AND x.WorkspaceId IS NOT NEW.WorkspaceId);
END;
CREATE TRIGGER trg_Ws_TemplateTasks_Insert BEFORE INSERT ON TemplateTasks
BEGIN
    SELECT RAISE(ABORT, 'The team belongs to another workspace')
     WHERE EXISTS (SELECT 1 FROM Teams x JOIN TrainTemplates p ON p.Id = NEW.TemplateId
                    WHERE x.Id = NEW.OwnerTeamId AND x.WorkspaceId IS NOT p.WorkspaceId);
    SELECT RAISE(ABORT, 'The gate belongs to another template')
     WHERE EXISTS (SELECT 1 FROM TemplateGates x WHERE x.Id = NEW.TemplateGateId AND x.TemplateId IS NOT NEW.TemplateId);
END;
CREATE TRIGGER trg_Ws_TemplateTasks_Update BEFORE UPDATE OF TemplateId, TemplateGateId, OwnerTeamId ON TemplateTasks
BEGIN
    SELECT RAISE(ABORT, 'The team belongs to another workspace')
     WHERE EXISTS (SELECT 1 FROM Teams x JOIN TrainTemplates p ON p.Id = NEW.TemplateId
                    WHERE x.Id = NEW.OwnerTeamId AND x.WorkspaceId IS NOT p.WorkspaceId);
    SELECT RAISE(ABORT, 'The gate belongs to another template')
     WHERE EXISTS (SELECT 1 FROM TemplateGates x WHERE x.Id = NEW.TemplateGateId AND x.TemplateId IS NOT NEW.TemplateId);
END;
CREATE TRIGGER trg_Ws_TemplateMilestones_Insert BEFORE INSERT ON TemplateMilestones
BEGIN
    SELECT RAISE(ABORT, 'The team belongs to another workspace')
     WHERE EXISTS (SELECT 1 FROM Teams x JOIN TrainTemplates p ON p.Id = NEW.TemplateId
                    WHERE x.Id = NEW.OwnerTeamId AND x.WorkspaceId IS NOT p.WorkspaceId);
END;
CREATE TRIGGER trg_Ws_TemplateMilestones_Update BEFORE UPDATE OF TemplateId, OwnerTeamId ON TemplateMilestones
BEGIN
    SELECT RAISE(ABORT, 'The team belongs to another workspace')
     WHERE EXISTS (SELECT 1 FROM Teams x JOIN TrainTemplates p ON p.Id = NEW.TemplateId
                    WHERE x.Id = NEW.OwnerTeamId AND x.WorkspaceId IS NOT p.WorkspaceId);
END;

-- Train rows: teams, library templates and webhooks from the train's workspace; products, gates and comm templates from the same train
CREATE TRIGGER trg_Ws_StageGates_Insert BEFORE INSERT ON StageGates
BEGIN
    SELECT RAISE(ABORT, 'The team belongs to another workspace')
     WHERE EXISTS (SELECT 1 FROM Teams x JOIN ReleaseTrains p ON p.Id = NEW.ReleaseTrainId
                    WHERE x.Id = NEW.OwnerTeamId AND x.WorkspaceId IS NOT p.WorkspaceId);
END;
CREATE TRIGGER trg_Ws_StageGates_Update BEFORE UPDATE OF ReleaseTrainId, OwnerTeamId ON StageGates
BEGIN
    SELECT RAISE(ABORT, 'A row cannot move to another train') WHERE NEW.ReleaseTrainId IS NOT OLD.ReleaseTrainId;
    SELECT RAISE(ABORT, 'The team belongs to another workspace')
     WHERE EXISTS (SELECT 1 FROM Teams x JOIN ReleaseTrains p ON p.Id = NEW.ReleaseTrainId
                    WHERE x.Id = NEW.OwnerTeamId AND x.WorkspaceId IS NOT p.WorkspaceId);
END;
CREATE TRIGGER trg_Ws_RunbookSteps_Insert BEFORE INSERT ON RunbookSteps
BEGIN
    SELECT RAISE(ABORT, 'The team belongs to another workspace')
     WHERE EXISTS (SELECT 1 FROM Teams x JOIN ReleaseTrains p ON p.Id = NEW.ReleaseTrainId
                    WHERE x.Id = NEW.OwnerTeamId AND x.WorkspaceId IS NOT p.WorkspaceId);
    SELECT RAISE(ABORT, 'The product belongs to another train')
     WHERE EXISTS (SELECT 1 FROM BundledProducts x WHERE x.Id = NEW.BundledProductId AND x.ReleaseTrainId IS NOT NEW.ReleaseTrainId);
END;
CREATE TRIGGER trg_Ws_RunbookSteps_Update BEFORE UPDATE OF ReleaseTrainId, OwnerTeamId, BundledProductId ON RunbookSteps
BEGIN
    SELECT RAISE(ABORT, 'A row cannot move to another train') WHERE NEW.ReleaseTrainId IS NOT OLD.ReleaseTrainId;
    SELECT RAISE(ABORT, 'The team belongs to another workspace')
     WHERE EXISTS (SELECT 1 FROM Teams x JOIN ReleaseTrains p ON p.Id = NEW.ReleaseTrainId
                    WHERE x.Id = NEW.OwnerTeamId AND x.WorkspaceId IS NOT p.WorkspaceId);
    SELECT RAISE(ABORT, 'The product belongs to another train')
     WHERE EXISTS (SELECT 1 FROM BundledProducts x WHERE x.Id = NEW.BundledProductId AND x.ReleaseTrainId IS NOT NEW.ReleaseTrainId);
END;
CREATE TRIGGER trg_Ws_TrainMilestones_Insert BEFORE INSERT ON TrainMilestones
BEGIN
    SELECT RAISE(ABORT, 'The team belongs to another workspace')
     WHERE EXISTS (SELECT 1 FROM Teams x JOIN ReleaseTrains p ON p.Id = NEW.ReleaseTrainId
                    WHERE x.Id = NEW.OwnerTeamId AND x.WorkspaceId IS NOT p.WorkspaceId);
END;
CREATE TRIGGER trg_Ws_TrainMilestones_Update BEFORE UPDATE OF ReleaseTrainId, OwnerTeamId ON TrainMilestones
BEGIN
    SELECT RAISE(ABORT, 'A row cannot move to another train') WHERE NEW.ReleaseTrainId IS NOT OLD.ReleaseTrainId;
    SELECT RAISE(ABORT, 'The team belongs to another workspace')
     WHERE EXISTS (SELECT 1 FROM Teams x JOIN ReleaseTrains p ON p.Id = NEW.ReleaseTrainId
                    WHERE x.Id = NEW.OwnerTeamId AND x.WorkspaceId IS NOT p.WorkspaceId);
END;
CREATE TRIGGER trg_Ws_Blockers_Insert BEFORE INSERT ON Blockers
BEGIN
    SELECT RAISE(ABORT, 'The product belongs to another train')
     WHERE EXISTS (SELECT 1 FROM BundledProducts x WHERE x.Id = NEW.BundledProductId AND x.ReleaseTrainId IS NOT NEW.ReleaseTrainId);
    SELECT RAISE(ABORT, 'The gate belongs to another train')
     WHERE EXISTS (SELECT 1 FROM StageGates x WHERE x.Id = NEW.StageGateId AND x.ReleaseTrainId IS NOT NEW.ReleaseTrainId);
END;
CREATE TRIGGER trg_Ws_Blockers_Update BEFORE UPDATE OF ReleaseTrainId, BundledProductId, StageGateId ON Blockers
BEGIN
    SELECT RAISE(ABORT, 'A row cannot move to another train') WHERE NEW.ReleaseTrainId IS NOT OLD.ReleaseTrainId;
    SELECT RAISE(ABORT, 'The product belongs to another train')
     WHERE EXISTS (SELECT 1 FROM BundledProducts x WHERE x.Id = NEW.BundledProductId AND x.ReleaseTrainId IS NOT NEW.ReleaseTrainId);
    SELECT RAISE(ABORT, 'The gate belongs to another train')
     WHERE EXISTS (SELECT 1 FROM StageGates x WHERE x.Id = NEW.StageGateId AND x.ReleaseTrainId IS NOT NEW.ReleaseTrainId);
END;
CREATE TRIGGER trg_Ws_CommTemplates_Insert BEFORE INSERT ON CommTemplates
BEGIN
    SELECT RAISE(ABORT, 'The library template belongs to another workspace')
     WHERE EXISTS (SELECT 1 FROM CommTemplateLibrary x JOIN ReleaseTrains p ON p.Id = NEW.ReleaseTrainId
                    WHERE x.Id = NEW.LibraryTemplateId AND x.WorkspaceId IS NOT p.WorkspaceId);
    SELECT RAISE(ABORT, 'The gate belongs to another train')
     WHERE EXISTS (SELECT 1 FROM StageGates x WHERE x.Id = NEW.StageGateId AND x.ReleaseTrainId IS NOT NEW.ReleaseTrainId);
END;
CREATE TRIGGER trg_Ws_CommTemplates_Update BEFORE UPDATE OF ReleaseTrainId, LibraryTemplateId, StageGateId ON CommTemplates
BEGIN
    SELECT RAISE(ABORT, 'A row cannot move to another train') WHERE NEW.ReleaseTrainId IS NOT OLD.ReleaseTrainId;
    SELECT RAISE(ABORT, 'The library template belongs to another workspace')
     WHERE EXISTS (SELECT 1 FROM CommTemplateLibrary x JOIN ReleaseTrains p ON p.Id = NEW.ReleaseTrainId
                    WHERE x.Id = NEW.LibraryTemplateId AND x.WorkspaceId IS NOT p.WorkspaceId);
    SELECT RAISE(ABORT, 'The gate belongs to another train')
     WHERE EXISTS (SELECT 1 FROM StageGates x WHERE x.Id = NEW.StageGateId AND x.ReleaseTrainId IS NOT NEW.ReleaseTrainId);
END;
CREATE TRIGGER trg_Ws_CommSchedule_Insert BEFORE INSERT ON CommSchedule
BEGIN
    SELECT RAISE(ABORT, 'The communication template belongs to another train')
     WHERE EXISTS (SELECT 1 FROM CommTemplates x WHERE x.Id = NEW.CommTemplateId AND x.ReleaseTrainId IS NOT NEW.ReleaseTrainId);
    SELECT RAISE(ABORT, 'The dispatch belongs to another train')
     WHERE EXISTS (SELECT 1 FROM CommDispatches x JOIN CommTemplates c ON c.Id = x.CommTemplateId
                    WHERE x.Id = NEW.DispatchId AND c.ReleaseTrainId IS NOT NEW.ReleaseTrainId);
END;
CREATE TRIGGER trg_Ws_CommSchedule_Update BEFORE UPDATE OF ReleaseTrainId, CommTemplateId, DispatchId ON CommSchedule
BEGIN
    SELECT RAISE(ABORT, 'A row cannot move to another train') WHERE NEW.ReleaseTrainId IS NOT OLD.ReleaseTrainId;
    SELECT RAISE(ABORT, 'The communication template belongs to another train')
     WHERE EXISTS (SELECT 1 FROM CommTemplates x WHERE x.Id = NEW.CommTemplateId AND x.ReleaseTrainId IS NOT NEW.ReleaseTrainId);
    SELECT RAISE(ABORT, 'The dispatch belongs to another train')
     WHERE EXISTS (SELECT 1 FROM CommDispatches x JOIN CommTemplates c ON c.Id = x.CommTemplateId
                    WHERE x.Id = NEW.DispatchId AND c.ReleaseTrainId IS NOT NEW.ReleaseTrainId);
END;
CREATE TRIGGER trg_Ws_BundledProducts_Update BEFORE UPDATE OF ReleaseTrainId, CatalogServiceId ON BundledProducts
BEGIN
    SELECT RAISE(ABORT, 'A row cannot move to another train') WHERE NEW.ReleaseTrainId IS NOT OLD.ReleaseTrainId;
    SELECT RAISE(ABORT, 'The catalog service belongs to another workspace')
     WHERE EXISTS (SELECT 1 FROM CatalogServices x JOIN ReleaseTrains p ON p.Id = NEW.ReleaseTrainId WHERE x.Id = NEW.CatalogServiceId AND x.WorkspaceId IS NOT p.WorkspaceId);
END;
CREATE TRIGGER trg_Ws_RunbookRuns_Update BEFORE UPDATE OF ReleaseTrainId ON RunbookRuns WHEN NEW.ReleaseTrainId IS NOT OLD.ReleaseTrainId
BEGIN SELECT RAISE(ABORT, 'A row cannot move to another train'); END;

-- Rows below a gate, a run, a communication template or an export job; freeze overrides
CREATE TRIGGER trg_Ws_ChecklistTasks_Insert BEFORE INSERT ON ChecklistTasks
BEGIN
    SELECT RAISE(ABORT, 'The team belongs to another workspace')
     WHERE EXISTS (SELECT 1 FROM Teams x JOIN StageGates g ON g.Id = NEW.StageGateId JOIN ReleaseTrains p ON p.Id = g.ReleaseTrainId
                    WHERE x.Id = NEW.OwnerTeamId AND x.WorkspaceId IS NOT p.WorkspaceId);
    SELECT RAISE(ABORT, 'The product belongs to another train')
     WHERE EXISTS (SELECT 1 FROM BundledProducts x JOIN StageGates g ON g.Id = NEW.StageGateId
                    WHERE x.Id = NEW.BundledProductId AND x.ReleaseTrainId IS NOT g.ReleaseTrainId);
END;
CREATE TRIGGER trg_Ws_ChecklistTasks_Update BEFORE UPDATE OF StageGateId, OwnerTeamId, BundledProductId ON ChecklistTasks
BEGIN
    SELECT RAISE(ABORT, 'A row cannot move to another train')
     WHERE EXISTS (SELECT 1 FROM StageGates x JOIN StageGates o ON o.Id = OLD.StageGateId
                    WHERE x.Id = NEW.StageGateId AND x.ReleaseTrainId IS NOT o.ReleaseTrainId);
    SELECT RAISE(ABORT, 'The team belongs to another workspace')
     WHERE EXISTS (SELECT 1 FROM Teams x JOIN StageGates g ON g.Id = NEW.StageGateId JOIN ReleaseTrains p ON p.Id = g.ReleaseTrainId
                    WHERE x.Id = NEW.OwnerTeamId AND x.WorkspaceId IS NOT p.WorkspaceId);
    SELECT RAISE(ABORT, 'The product belongs to another train')
     WHERE EXISTS (SELECT 1 FROM BundledProducts x JOIN StageGates g ON g.Id = NEW.StageGateId
                    WHERE x.Id = NEW.BundledProductId AND x.ReleaseTrainId IS NOT g.ReleaseTrainId);
END;
CREATE TRIGGER trg_Ws_StepExecutions_Insert BEFORE INSERT ON StepExecutions
BEGIN
    SELECT RAISE(ABORT, 'The step belongs to another train')
     WHERE EXISTS (SELECT 1 FROM RunbookSteps x JOIN RunbookRuns r ON r.Id = NEW.RunId
                    WHERE x.Id = NEW.StepId AND x.ReleaseTrainId IS NOT r.ReleaseTrainId);
END;
CREATE TRIGGER trg_Ws_StepExecutions_Update BEFORE UPDATE OF RunId, StepId ON StepExecutions
BEGIN
    SELECT RAISE(ABORT, 'The step belongs to another train')
     WHERE EXISTS (SELECT 1 FROM RunbookSteps x JOIN RunbookRuns r ON r.Id = NEW.RunId
                    WHERE x.Id = NEW.StepId AND x.ReleaseTrainId IS NOT r.ReleaseTrainId);
END;
CREATE TRIGGER trg_Ws_StepDependencies_Insert BEFORE INSERT ON StepDependencies
BEGIN
    SELECT RAISE(ABORT, 'The step belongs to another train')
     WHERE EXISTS (SELECT 1 FROM RunbookSteps x JOIN RunbookSteps s ON s.Id = NEW.StepId
                    WHERE x.Id = NEW.DependsOnStepId AND x.ReleaseTrainId IS NOT s.ReleaseTrainId);
END;
CREATE TRIGGER trg_Ws_StepDependencies_Update BEFORE UPDATE OF StepId, DependsOnStepId ON StepDependencies
BEGIN
    SELECT RAISE(ABORT, 'The step belongs to another train')
     WHERE EXISTS (SELECT 1 FROM RunbookSteps x JOIN RunbookSteps s ON s.Id = NEW.StepId
                    WHERE x.Id = NEW.DependsOnStepId AND x.ReleaseTrainId IS NOT s.ReleaseTrainId);
END;
CREATE TRIGGER trg_Ws_CommDispatches_Insert BEFORE INSERT ON CommDispatches
BEGIN
    SELECT RAISE(ABORT, 'The webhook destination belongs to another workspace')
     WHERE EXISTS (SELECT 1 FROM WebhookDestinations x JOIN CommTemplates c ON c.Id = NEW.CommTemplateId JOIN ReleaseTrains p ON p.Id = c.ReleaseTrainId
                    WHERE x.Id = NEW.WebhookDestinationId AND x.WorkspaceId IS NOT p.WorkspaceId);
END;
CREATE TRIGGER trg_Ws_FreezeOverrides_Insert BEFORE INSERT ON FreezeOverrides
BEGIN
    SELECT RAISE(ABORT, 'The freeze window belongs to another workspace')
     WHERE EXISTS (SELECT 1 FROM FreezeWindows x JOIN ReleaseTrains p ON p.Id = NEW.ReleaseTrainId
                    WHERE x.Id = NEW.FreezeWindowId AND x.WorkspaceId IS NOT p.WorkspaceId);
END;
CREATE TRIGGER trg_Ws_MetricSnapshots_Insert BEFORE INSERT ON MetricSnapshots
BEGIN
    SELECT RAISE(ABORT, 'The train belongs to another workspace')
     WHERE EXISTS (SELECT 1 FROM ReleaseTrains x JOIN ExportJobs p ON p.Id = NEW.ExportJobId
                    WHERE x.Id = NEW.ReleaseTrainId AND x.WorkspaceId IS NOT p.WorkspaceId);
END;
CREATE TRIGGER trg_Ws_MetricSnapshots_Update BEFORE UPDATE OF ExportJobId, ReleaseTrainId ON MetricSnapshots
BEGIN
    SELECT RAISE(ABORT, 'The train belongs to another workspace')
     WHERE EXISTS (SELECT 1 FROM ReleaseTrains x JOIN ExportJobs p ON p.Id = NEW.ExportJobId
                    WHERE x.Id = NEW.ReleaseTrainId AND x.WorkspaceId IS NOT p.WorkspaceId);
END;

-- Release model, environments, services, deployments (REOS-107, 109, 110)
CREATE TRIGGER trg_Ws_ReleaseTypes_Insert BEFORE INSERT ON ReleaseTypes
BEGIN
    SELECT RAISE(ABORT, 'The template belongs to another workspace')
     WHERE EXISTS (SELECT 1 FROM TrainTemplates x WHERE x.Id = NEW.DefaultTemplateId AND x.WorkspaceId IS NOT NEW.WorkspaceId);
END;
CREATE TRIGGER trg_Ws_ReleaseTypes_Update BEFORE UPDATE OF WorkspaceId, DefaultTemplateId ON ReleaseTypes
BEGIN
    SELECT RAISE(ABORT, 'A row cannot move to another workspace') WHERE NEW.WorkspaceId IS NOT OLD.WorkspaceId;
    SELECT RAISE(ABORT, 'The template belongs to another workspace')
     WHERE EXISTS (SELECT 1 FROM TrainTemplates x WHERE x.Id = NEW.DefaultTemplateId AND x.WorkspaceId IS NOT NEW.WorkspaceId);
END;
CREATE TRIGGER trg_Ws_ReleaseVersions_Update BEFORE UPDATE OF WorkspaceId ON ReleaseVersions
BEGIN SELECT RAISE(ABORT, 'A row cannot move to another workspace'); END;
CREATE TRIGGER trg_Ws_Environments_Insert BEFORE INSERT ON Environments
BEGIN
    SELECT RAISE(ABORT, 'The webhook destination belongs to another workspace')
     WHERE EXISTS (SELECT 1 FROM WebhookDestinations x WHERE x.Id = NEW.ControlWebhookDestinationId AND x.WorkspaceId IS NOT NEW.WorkspaceId);
END;
CREATE TRIGGER trg_Ws_Environments_Update BEFORE UPDATE OF WorkspaceId, ControlWebhookDestinationId ON Environments
BEGIN
    SELECT RAISE(ABORT, 'A row cannot move to another workspace') WHERE NEW.WorkspaceId IS NOT OLD.WorkspaceId;
    SELECT RAISE(ABORT, 'The webhook destination belongs to another workspace')
     WHERE EXISTS (SELECT 1 FROM WebhookDestinations x WHERE x.Id = NEW.ControlWebhookDestinationId AND x.WorkspaceId IS NOT NEW.WorkspaceId);
END;
CREATE TRIGGER trg_Ws_Clients_Insert BEFORE INSERT ON Clients
BEGIN
    SELECT RAISE(ABORT, 'The environment belongs to another workspace')
     WHERE EXISTS (SELECT 1 FROM Environments x WHERE x.Id = NEW.CertEnvironmentId AND x.WorkspaceId IS NOT NEW.WorkspaceId);
END;
CREATE TRIGGER trg_Ws_Clients_Update BEFORE UPDATE OF WorkspaceId, CertEnvironmentId ON Clients
BEGIN
    SELECT RAISE(ABORT, 'A row cannot move to another workspace') WHERE NEW.WorkspaceId IS NOT OLD.WorkspaceId;
    SELECT RAISE(ABORT, 'The environment belongs to another workspace')
     WHERE EXISTS (SELECT 1 FROM Environments x WHERE x.Id = NEW.CertEnvironmentId AND x.WorkspaceId IS NOT NEW.WorkspaceId);
END;
CREATE TRIGGER trg_Ws_ReleaseClientDates_Insert BEFORE INSERT ON ReleaseClientDates
BEGIN
    SELECT RAISE(ABORT, 'The train belongs to another workspace')
     WHERE EXISTS (SELECT 1 FROM ReleaseTrains x WHERE x.Id = NEW.ReleaseTrainId AND x.WorkspaceId IS NOT NEW.WorkspaceId);
    SELECT RAISE(ABORT, 'The client belongs to another workspace')
     WHERE EXISTS (SELECT 1 FROM Clients x WHERE x.Id = NEW.ClientId AND x.WorkspaceId IS NOT NEW.WorkspaceId);
END;
CREATE TRIGGER trg_Ws_ReleaseClientDates_Update BEFORE UPDATE OF WorkspaceId ON ReleaseClientDates
BEGIN
    SELECT RAISE(ABORT, 'A row cannot move to another workspace') WHERE NEW.WorkspaceId IS NOT OLD.WorkspaceId;
END;
CREATE TRIGGER trg_Ws_CatalogServices_Insert BEFORE INSERT ON CatalogServices
BEGIN
    SELECT RAISE(ABORT, 'The team belongs to another workspace')
     WHERE EXISTS (SELECT 1 FROM Teams x WHERE x.Id = NEW.OwnerTeamId AND x.WorkspaceId IS NOT NEW.WorkspaceId);
END;
CREATE TRIGGER trg_Ws_CatalogServices_Update BEFORE UPDATE OF WorkspaceId, OwnerTeamId ON CatalogServices
BEGIN
    SELECT RAISE(ABORT, 'A row cannot move to another workspace') WHERE NEW.WorkspaceId IS NOT OLD.WorkspaceId;
    SELECT RAISE(ABORT, 'The team belongs to another workspace')
     WHERE EXISTS (SELECT 1 FROM Teams x WHERE x.Id = NEW.OwnerTeamId AND x.WorkspaceId IS NOT NEW.WorkspaceId);
END;
CREATE TRIGGER trg_Ws_IngestKeys_Update BEFORE UPDATE OF WorkspaceId ON IngestKeys WHEN NEW.WorkspaceId IS NOT OLD.WorkspaceId
BEGIN SELECT RAISE(ABORT, 'A row cannot move to another workspace'); END;
CREATE TRIGGER trg_Ws_ApiTokens_Insert BEFORE INSERT ON ApiTokens
BEGIN
    SELECT RAISE(ABORT, 'The token owner is not a member of this workspace')
     WHERE NOT EXISTS (SELECT 1 FROM WorkspaceMembers m WHERE m.UserId = NEW.OwnerUserId AND m.WorkspaceId = NEW.WorkspaceId);
END;
CREATE TRIGGER trg_Ws_ApiTokens_Update BEFORE UPDATE OF WorkspaceId, OwnerUserId ON ApiTokens
BEGIN
    SELECT RAISE(ABORT, 'A row cannot move to another workspace') WHERE NEW.WorkspaceId IS NOT OLD.WorkspaceId;
    SELECT RAISE(ABORT, 'The token owner is not a member of this workspace')
     WHERE NEW.OwnerUserId IS NOT OLD.OwnerUserId AND NOT EXISTS (SELECT 1 FROM WorkspaceMembers m WHERE m.UserId = NEW.OwnerUserId AND m.WorkspaceId = NEW.WorkspaceId);
END;
CREATE TRIGGER trg_Ws_IdempotencyKeys_Insert BEFORE INSERT ON IdempotencyKeys
BEGIN
    SELECT RAISE(ABORT, 'The token belongs to another workspace')
     WHERE EXISTS (SELECT 1 FROM ApiTokens x WHERE x.Id = NEW.ApiTokenId AND x.WorkspaceId IS NOT NEW.WorkspaceId);
END;
CREATE TRIGGER trg_Ws_IdempotencyKeys_Update BEFORE UPDATE OF WorkspaceId, ApiTokenId ON IdempotencyKeys WHEN NEW.WorkspaceId IS NOT OLD.WorkspaceId OR NEW.ApiTokenId IS NOT OLD.ApiTokenId
BEGIN SELECT RAISE(ABORT, 'A row cannot move to another workspace'); END;
CREATE TRIGGER trg_Ws_TrainEnvironments_Insert BEFORE INSERT ON TrainEnvironments
BEGIN
    SELECT RAISE(ABORT, 'The environment belongs to another workspace')
     WHERE EXISTS (SELECT 1 FROM Environments x JOIN ReleaseTrains p ON p.Id = NEW.ReleaseTrainId WHERE x.Id = NEW.EnvironmentId AND x.WorkspaceId IS NOT p.WorkspaceId);
END;
CREATE TRIGGER trg_Ws_TrainEnvironments_Update BEFORE UPDATE OF ReleaseTrainId, EnvironmentId ON TrainEnvironments
BEGIN
    SELECT RAISE(ABORT, 'A row cannot move to another train') WHERE NEW.ReleaseTrainId IS NOT OLD.ReleaseTrainId;
    SELECT RAISE(ABORT, 'The environment belongs to another workspace')
     WHERE EXISTS (SELECT 1 FROM Environments x JOIN ReleaseTrains p ON p.Id = NEW.ReleaseTrainId WHERE x.Id = NEW.EnvironmentId AND x.WorkspaceId IS NOT p.WorkspaceId);
END;
CREATE TRIGGER trg_Ws_BundledProducts_Insert BEFORE INSERT ON BundledProducts
BEGIN
    SELECT RAISE(ABORT, 'The catalog service belongs to another workspace')
     WHERE EXISTS (SELECT 1 FROM CatalogServices x JOIN ReleaseTrains p ON p.Id = NEW.ReleaseTrainId WHERE x.Id = NEW.CatalogServiceId AND x.WorkspaceId IS NOT p.WorkspaceId);
END;
CREATE TRIGGER trg_Ws_Deployments_Insert BEFORE INSERT ON Deployments
BEGIN
    SELECT RAISE(ABORT, 'The service belongs to another workspace')
     WHERE EXISTS (SELECT 1 FROM CatalogServices x WHERE x.Id = NEW.CatalogServiceId AND x.WorkspaceId IS NOT NEW.WorkspaceId);
    SELECT RAISE(ABORT, 'The environment belongs to another workspace')
     WHERE EXISTS (SELECT 1 FROM Environments x WHERE x.Id = NEW.EnvironmentId AND x.WorkspaceId IS NOT NEW.WorkspaceId);
    SELECT RAISE(ABORT, 'The train belongs to another workspace')
     WHERE EXISTS (SELECT 1 FROM ReleaseTrains x WHERE x.Id = NEW.ReleaseTrainId AND x.WorkspaceId IS NOT NEW.WorkspaceId);
    SELECT RAISE(ABORT, 'The ingest key belongs to another workspace')
     WHERE EXISTS (SELECT 1 FROM IngestKeys x WHERE x.Id = NEW.IngestKeyId AND x.WorkspaceId IS NOT NEW.WorkspaceId);
    SELECT RAISE(ABORT, 'The run belongs to another train')
     WHERE EXISTS (SELECT 1 FROM RunbookRuns x WHERE x.Id = NEW.RunId AND x.ReleaseTrainId IS NOT NEW.ReleaseTrainId);
END;
CREATE TRIGGER trg_Ws_Deployments_Update BEFORE UPDATE OF WorkspaceId, ExternalId, CatalogServiceId, EnvironmentId, ReleaseTrainId, RunId ON Deployments
BEGIN
    SELECT RAISE(ABORT, 'A row cannot move to another workspace') WHERE NEW.WorkspaceId IS NOT OLD.WorkspaceId;
    SELECT RAISE(ABORT, 'A deployment keeps its external id, service and environment')
     WHERE NEW.ExternalId IS NOT OLD.ExternalId OR NEW.CatalogServiceId IS NOT OLD.CatalogServiceId OR NEW.EnvironmentId IS NOT OLD.EnvironmentId;
    SELECT RAISE(ABORT, 'The train belongs to another workspace')
     WHERE EXISTS (SELECT 1 FROM ReleaseTrains x WHERE x.Id = NEW.ReleaseTrainId AND x.WorkspaceId IS NOT NEW.WorkspaceId);
    SELECT RAISE(ABORT, 'The run belongs to another train')
     WHERE EXISTS (SELECT 1 FROM RunbookRuns x WHERE x.Id = NEW.RunId AND x.ReleaseTrainId IS NOT NEW.ReleaseTrainId);
END;

-- REOS-111 to 114: telemetry, control actions, approvals
CREATE TRIGGER trg_Ws_MetricSamples_Insert BEFORE INSERT ON MetricSamples
BEGIN
    SELECT RAISE(ABORT, 'The deployment belongs to another workspace')
     WHERE EXISTS (SELECT 1 FROM Deployments x WHERE x.Id = NEW.DeploymentId AND x.WorkspaceId IS NOT NEW.WorkspaceId);
END;
CREATE TRIGGER trg_Ws_MetricRollups_Insert BEFORE INSERT ON MetricRollups
BEGIN
    SELECT RAISE(ABORT, 'The deployment belongs to another workspace')
     WHERE EXISTS (SELECT 1 FROM Deployments x WHERE x.Id = NEW.DeploymentId AND x.WorkspaceId IS NOT NEW.WorkspaceId);
END;
CREATE TRIGGER trg_Ws_ThresholdBreaches_Insert BEFORE INSERT ON ThresholdBreaches
BEGIN
    SELECT RAISE(ABORT, 'The deployment belongs to another workspace')
     WHERE EXISTS (SELECT 1 FROM Deployments x WHERE x.Id = NEW.DeploymentId AND x.WorkspaceId IS NOT NEW.WorkspaceId);
END;
CREATE TRIGGER trg_Ws_ControlActions_Insert BEFORE INSERT ON DeploymentControlActions
BEGIN
    SELECT RAISE(ABORT, 'The deployment belongs to another workspace')
     WHERE EXISTS (SELECT 1 FROM Deployments x WHERE x.Id = NEW.DeploymentId AND x.WorkspaceId IS NOT NEW.WorkspaceId);
    SELECT RAISE(ABORT, 'The breach belongs to another deployment')
     WHERE EXISTS (SELECT 1 FROM ThresholdBreaches x WHERE x.Id = NEW.BreachId AND x.DeploymentId IS NOT NEW.DeploymentId);
END;
CREATE TRIGGER trg_Ws_MetricSamples_Update BEFORE UPDATE OF WorkspaceId ON MetricSamples WHEN NEW.WorkspaceId IS NOT OLD.WorkspaceId
BEGIN SELECT RAISE(ABORT, 'A row cannot move to another workspace'); END;
CREATE TRIGGER trg_Ws_MetricRollups_Update BEFORE UPDATE OF WorkspaceId ON MetricRollups WHEN NEW.WorkspaceId IS NOT OLD.WorkspaceId
BEGIN SELECT RAISE(ABORT, 'A row cannot move to another workspace'); END;
CREATE TRIGGER trg_Ws_ThresholdBreaches_Update BEFORE UPDATE OF WorkspaceId ON ThresholdBreaches WHEN NEW.WorkspaceId IS NOT OLD.WorkspaceId
BEGIN SELECT RAISE(ABORT, 'A row cannot move to another workspace'); END;
CREATE TRIGGER trg_Ws_DeploymentControlActions_Update BEFORE UPDATE OF WorkspaceId ON DeploymentControlActions WHEN NEW.WorkspaceId IS NOT OLD.WorkspaceId
BEGIN SELECT RAISE(ABORT, 'A row cannot move to another workspace'); END;
CREATE TRIGGER trg_Ws_ApprovalPolicies_Update BEFORE UPDATE OF WorkspaceId ON ApprovalPolicies WHEN NEW.WorkspaceId IS NOT OLD.WorkspaceId
BEGIN SELECT RAISE(ABORT, 'A row cannot move to another workspace'); END;
CREATE TRIGGER trg_Ws_PolicyRequirements_Insert BEFORE INSERT ON ApprovalPolicyRequirements
BEGIN
    SELECT RAISE(ABORT, 'The team belongs to another workspace')
     WHERE NEW.EligibleKind = 'Team'
       AND NOT EXISTS (SELECT 1 FROM Teams x JOIN ApprovalPolicies p ON p.Id = NEW.PolicyId WHERE x.Id = NEW.EligibleValue AND x.WorkspaceId = p.WorkspaceId);
END;
CREATE TRIGGER trg_Ws_PolicyRequirements_Update BEFORE UPDATE OF PolicyId, EligibleKind, EligibleValue ON ApprovalPolicyRequirements
BEGIN
    SELECT RAISE(ABORT, 'The team belongs to another workspace')
     WHERE NEW.EligibleKind = 'Team'
       AND NOT EXISTS (SELECT 1 FROM Teams x JOIN ApprovalPolicies p ON p.Id = NEW.PolicyId WHERE x.Id = NEW.EligibleValue AND x.WorkspaceId = p.WorkspaceId);
END;
CREATE TRIGGER trg_Ws_Approvals_Insert BEFORE INSERT ON Approvals
BEGIN
    SELECT RAISE(ABORT, 'The train belongs to another workspace')
     WHERE EXISTS (SELECT 1 FROM ReleaseTrains x WHERE x.Id = NEW.ReleaseTrainId AND x.WorkspaceId IS NOT NEW.WorkspaceId);
    SELECT RAISE(ABORT, 'The environment belongs to another workspace')
     WHERE EXISTS (SELECT 1 FROM Environments x WHERE x.Id = NEW.EnvironmentId AND x.WorkspaceId IS NOT NEW.WorkspaceId);
END;
CREATE TRIGGER trg_Ws_Approvals_Update BEFORE UPDATE OF WorkspaceId, ReleaseTrainId, EnvironmentId ON Approvals
BEGIN
    SELECT RAISE(ABORT, 'A row cannot move to another workspace') WHERE NEW.WorkspaceId IS NOT OLD.WorkspaceId;
    SELECT RAISE(ABORT, 'An approval keeps its release and environment')
     WHERE NEW.ReleaseTrainId IS NOT OLD.ReleaseTrainId OR NEW.EnvironmentId IS NOT OLD.EnvironmentId;
END;

-- =====================================================================
-- 10c. Template governance (RT7, REOS-122; D10, D14)
-- A Governance Officer approving a template whose Compliance gates changed is a service rule behind Templates:ComplianceChangeNeedsGovernanceOfficer (open question Q10, docs/QUESTIONS.md Q-122a), not a trigger.
-- =====================================================================
-- The approver of a template is not its author: not the person who created it nor the one who last changed its content (separation of duties).
-- The service checks first and answers 422 TemplateApproverIsAuthor; these two triggers are the backstop for any other writer.
CREATE TRIGGER trg_Template_ApproverNotAuthor_Insert BEFORE INSERT ON TrainTemplates
WHEN NEW.Status = 'Approved' AND NEW.ApprovedByUserId IS NOT NULL
 AND (NEW.ApprovedByUserId IS NEW.CreatedByUserId OR NEW.ApprovedByUserId IS NEW.LastEditedByUserId)
BEGIN SELECT RAISE(ABORT, 'Separation of duties: the author of a template cannot approve it'); END;

CREATE TRIGGER trg_Template_ApproverNotAuthor_Update BEFORE UPDATE OF Status, ApprovedByUserId ON TrainTemplates
WHEN NEW.Status = 'Approved' AND NEW.ApprovedByUserId IS NOT NULL
 AND (NEW.ApprovedByUserId IS NEW.CreatedByUserId OR NEW.ApprovedByUserId IS NEW.LastEditedByUserId)
BEGIN SELECT RAISE(ABORT, 'Separation of duties: the author of a template cannot approve it'); END;

-- A Compliance gate that came from an approved template (StageGates.TemplateLocked) stays on the release as a Compliance gate. Skipping it is a waiver (D10), not an edit.
CREATE TRIGGER trg_Gate_TemplateLocked_Insert BEFORE INSERT ON StageGates
WHEN NEW.TemplateLocked = 1
 AND NOT EXISTS (SELECT 1 FROM ReleaseTrains t WHERE t.Id = NEW.ReleaseTrainId AND t.TemplateId IS NOT NULL)
BEGIN SELECT RAISE(ABORT, 'Only a gate of a release made from a template can come from a template'); END;

CREATE TRIGGER trg_Gate_TemplateLocked_Update BEFORE UPDATE OF GateClass, TemplateLocked ON StageGates
WHEN OLD.TemplateLocked = 1 AND (NEW.GateClass <> 'Compliance' OR NEW.TemplateLocked = 0)
BEGIN SELECT RAISE(ABORT, 'A Compliance gate from the approved template cannot be downgraded or unlocked; request a waiver to skip it'); END;

CREATE TRIGGER trg_Gate_TemplateLocked_Delete BEFORE DELETE ON StageGates
WHEN OLD.TemplateLocked = 1 AND EXISTS (SELECT 1 FROM ReleaseTrains t WHERE t.Id = OLD.ReleaseTrainId)
BEGIN SELECT RAISE(ABORT, 'A Compliance gate from the approved template cannot be removed; request a waiver to skip it'); END;

-- >>> UPGRADE 015 (REOS-164, D61): outbound webhooks. TRIGGERS. >>>
CREATE TRIGGER trg_Ws_WebhookSubscriptions_Update BEFORE UPDATE OF WorkspaceId ON WebhookSubscriptions WHEN NEW.WorkspaceId IS NOT OLD.WorkspaceId
BEGIN SELECT RAISE(ABORT, 'A row cannot move to another workspace'); END;
CREATE TRIGGER trg_Ws_WebhookDeliveries_Insert BEFORE INSERT ON WebhookDeliveries
BEGIN
    SELECT RAISE(ABORT, 'The subscription belongs to another workspace')
     WHERE EXISTS (SELECT 1 FROM WebhookSubscriptions x WHERE x.Id = NEW.SubscriptionId AND x.WorkspaceId IS NOT NEW.WorkspaceId);
END;
CREATE TRIGGER trg_Ws_WebhookDeliveries_Update BEFORE UPDATE OF WorkspaceId, SubscriptionId ON WebhookDeliveries WHEN NEW.WorkspaceId IS NOT OLD.WorkspaceId OR NEW.SubscriptionId IS NOT OLD.SubscriptionId
BEGIN SELECT RAISE(ABORT, 'A row cannot move to another workspace'); END;
CREATE TRIGGER trg_Ws_WebhookDeliveryAttempts_Insert BEFORE INSERT ON WebhookDeliveryAttempts
BEGIN
    SELECT RAISE(ABORT, 'The delivery belongs to another workspace')
     WHERE EXISTS (SELECT 1 FROM WebhookDeliveries x WHERE x.Id = NEW.DeliveryId AND x.WorkspaceId IS NOT NEW.WorkspaceId);
END;
CREATE TRIGGER trg_Ws_WebhookDeliveryAttempts_Update BEFORE UPDATE OF WorkspaceId, DeliveryId ON WebhookDeliveryAttempts WHEN NEW.WorkspaceId IS NOT OLD.WorkspaceId OR NEW.DeliveryId IS NOT OLD.DeliveryId
BEGIN SELECT RAISE(ABORT, 'A row cannot move to another workspace'); END;
-- A delivered or dead-lettered delivery is history. To send it again, replay it: that makes a new delivery row and leaves this one as it was.
CREATE TRIGGER trg_Webhook_FinishedDeliveryIsFinal BEFORE UPDATE OF Status ON WebhookDeliveries
WHEN OLD.Status IN ('Delivered','DeadLetter') AND NEW.Status IS NOT OLD.Status
BEGIN SELECT RAISE(ABORT, 'A finished webhook delivery does not change; replay it to send it again'); END;
-- <<< UPGRADE 015 TRIGGERS <<<

-- >>> REOS-175 + REOS-177 (D56, D63): CAB module triggers. Own block, in file order (SQLite fires same-event triggers newest-first, so the rule written last is the one reported first).
-- Workspace boundary (the trg_Ws_* pattern): a root never moves workspace; a person named on a row is a member of the row's workspace; rows that point at each other are in one workspace.
-- Separation of duties for change approval (REOS-177). The service checks first and answers 422 with the guard and text below; these triggers are the backstop for any other writer (DbRule 422).
--   Rule                                                                  Service guard                 Trigger message (the text a direct write gets)
--   1  A requester cannot approve or reject their own change              ChangeSelfApproval            Separation of duties: you cannot approve or reject a change you requested
--   2  The CAB chair cannot be the only approver of a change they raised  ChangeChairSoleApprover       Separation of duties: the CAB chair cannot be the only approver of a change they raised; a second approver is needed
--      (raised = requested it, or keyed it in: CreatedByUserId)
--   3  An Emergency change still needs a second person: it may be          ChangeEmergencyNeedsReview    Separation of duties: an Emergency change needs a review by a second person before it can be closed
--      implemented before approval, the review is then recorded as a
--      retroactive decision (CabDecisions.Retroactive = 1) and the change
--      cannot be closed without one by someone other than the requester
-- Rule 1 is enforced twice: on the decision being recorded (CabDecisions insert) and on the change moving to Approved or Rejected (its decider and last editor). Rules 2 and 3 are enforced on the change's status move.
-- Status moves: Draft > Submitted > Approved | Rejected | Cancelled; Approved > Implemented | Cancelled; Implemented > Closed; Draft > Cancelled; Submitted > Implemented only for Emergency. Rejected, Closed and Cancelled are final.
CREATE TRIGGER trg_Ws_ChangeRequests_Insert BEFORE INSERT ON ChangeRequests
BEGIN
    SELECT RAISE(ABORT, 'The release belongs to another workspace')
     WHERE EXISTS (SELECT 1 FROM ReleaseTrains x WHERE x.Id = NEW.ReleaseTrainId AND x.WorkspaceId IS NOT NEW.WorkspaceId);
    SELECT RAISE(ABORT, 'The Go/No-Go decision belongs to another workspace')
     WHERE EXISTS (SELECT 1 FROM GoNoGoDecisions g JOIN ReleaseTrains x ON x.Id = g.ReleaseTrainId WHERE g.Id = NEW.GoNoGoDecisionId AND x.WorkspaceId IS NOT NEW.WorkspaceId);
    SELECT RAISE(ABORT, 'The Go/No-Go decision belongs to another release')
     WHERE NEW.ReleaseTrainId IS NOT NULL AND EXISTS (SELECT 1 FROM GoNoGoDecisions g WHERE g.Id = NEW.GoNoGoDecisionId AND g.ReleaseTrainId IS NOT NEW.ReleaseTrainId);
    SELECT RAISE(ABORT, 'The requester is not a member of this workspace')
     WHERE NOT EXISTS (SELECT 1 FROM WorkspaceMembers m WHERE m.UserId = NEW.RequestedByUserId AND m.WorkspaceId = NEW.WorkspaceId);
    SELECT RAISE(ABORT, 'The person who created the change is not a member of this workspace')
     WHERE NOT EXISTS (SELECT 1 FROM WorkspaceMembers m WHERE m.UserId = NEW.CreatedByUserId AND m.WorkspaceId = NEW.WorkspaceId);
END;
CREATE TRIGGER trg_Ws_ChangeRequests_Update BEFORE UPDATE OF WorkspaceId, ReleaseTrainId, GoNoGoDecisionId, RequestedByUserId, CreatedByUserId ON ChangeRequests
BEGIN
    SELECT RAISE(ABORT, 'A row cannot move to another workspace') WHERE NEW.WorkspaceId IS NOT OLD.WorkspaceId;
    SELECT RAISE(ABORT, 'The release belongs to another workspace')
     WHERE EXISTS (SELECT 1 FROM ReleaseTrains x WHERE x.Id = NEW.ReleaseTrainId AND x.WorkspaceId IS NOT NEW.WorkspaceId);
    SELECT RAISE(ABORT, 'The Go/No-Go decision belongs to another workspace')
     WHERE EXISTS (SELECT 1 FROM GoNoGoDecisions g JOIN ReleaseTrains x ON x.Id = g.ReleaseTrainId WHERE g.Id = NEW.GoNoGoDecisionId AND x.WorkspaceId IS NOT NEW.WorkspaceId);
    SELECT RAISE(ABORT, 'The Go/No-Go decision belongs to another release')
     WHERE NEW.ReleaseTrainId IS NOT NULL AND EXISTS (SELECT 1 FROM GoNoGoDecisions g WHERE g.Id = NEW.GoNoGoDecisionId AND g.ReleaseTrainId IS NOT NEW.ReleaseTrainId);
    SELECT RAISE(ABORT, 'The requester is not a member of this workspace')
     WHERE NOT EXISTS (SELECT 1 FROM WorkspaceMembers m WHERE m.UserId = NEW.RequestedByUserId AND m.WorkspaceId = NEW.WorkspaceId);
    SELECT RAISE(ABORT, 'The person who created the change is not a member of this workspace')
     WHERE NOT EXISTS (SELECT 1 FROM WorkspaceMembers m WHERE m.UserId = NEW.CreatedByUserId AND m.WorkspaceId = NEW.WorkspaceId);
END;
CREATE TRIGGER trg_Ws_CabMeetings_Insert BEFORE INSERT ON CabMeetings
BEGIN
    SELECT RAISE(ABORT, 'The chair is not a member of this workspace')
     WHERE NOT EXISTS (SELECT 1 FROM WorkspaceMembers m WHERE m.UserId = NEW.ChairUserId AND m.WorkspaceId = NEW.WorkspaceId);
END;
CREATE TRIGGER trg_Ws_CabMeetings_Update BEFORE UPDATE OF WorkspaceId, ChairUserId ON CabMeetings
BEGIN
    SELECT RAISE(ABORT, 'A row cannot move to another workspace') WHERE NEW.WorkspaceId IS NOT OLD.WorkspaceId;
    SELECT RAISE(ABORT, 'The chair is not a member of this workspace')
     WHERE NOT EXISTS (SELECT 1 FROM WorkspaceMembers m WHERE m.UserId = NEW.ChairUserId AND m.WorkspaceId = NEW.WorkspaceId);
END;
CREATE TRIGGER trg_Ws_CabAgendaItems_Insert BEFORE INSERT ON CabAgendaItems
BEGIN
    SELECT RAISE(ABORT, 'The change belongs to another workspace than the meeting')
     WHERE EXISTS (SELECT 1 FROM CabMeetings m JOIN ChangeRequests c ON c.Id = NEW.ChangeRequestId WHERE m.Id = NEW.MeetingId AND c.WorkspaceId IS NOT m.WorkspaceId);
END;
CREATE TRIGGER trg_Ws_CabAgendaItems_Update BEFORE UPDATE OF MeetingId, ChangeRequestId ON CabAgendaItems
BEGIN
    SELECT RAISE(ABORT, 'An agenda item keeps its meeting and its change')
     WHERE NEW.MeetingId IS NOT OLD.MeetingId OR NEW.ChangeRequestId IS NOT OLD.ChangeRequestId;
END;
CREATE TRIGGER trg_Ws_CabAttendees_Insert BEFORE INSERT ON CabAttendees
BEGIN
    SELECT RAISE(ABORT, 'The attendee is not a member of this workspace')
     WHERE NOT EXISTS (SELECT 1 FROM CabMeetings m JOIN WorkspaceMembers wm ON wm.WorkspaceId = m.WorkspaceId WHERE m.Id = NEW.MeetingId AND wm.UserId = NEW.UserId);
END;
CREATE TRIGGER trg_Ws_CabAttendees_Update BEFORE UPDATE OF MeetingId, UserId ON CabAttendees
BEGIN
    SELECT RAISE(ABORT, 'An attendee row keeps its meeting and its person')
     WHERE NEW.MeetingId IS NOT OLD.MeetingId OR NEW.UserId IS NOT OLD.UserId;
END;
CREATE TRIGGER trg_Ws_CabDecisions_Insert BEFORE INSERT ON CabDecisions
BEGIN
    SELECT RAISE(ABORT, 'The meeting belongs to another workspace than the change')
     WHERE EXISTS (SELECT 1 FROM CabMeetings m JOIN ChangeRequests c ON c.Id = NEW.ChangeRequestId WHERE m.Id = NEW.MeetingId AND m.WorkspaceId IS NOT c.WorkspaceId);
    SELECT RAISE(ABORT, 'The decider is not a member of this workspace')
     WHERE NOT EXISTS (SELECT 1 FROM ChangeRequests c JOIN WorkspaceMembers wm ON wm.WorkspaceId = c.WorkspaceId WHERE c.Id = NEW.ChangeRequestId AND wm.UserId = NEW.DecidedByUserId);
END;

-- Append-only decisions, and a change request is never deleted
CREATE TRIGGER trg_CabDecision_NoUpdate BEFORE UPDATE ON CabDecisions BEGIN SELECT RAISE(ABORT, 'CAB decisions are immutable'); END;
CREATE TRIGGER trg_CabDecision_NoDelete BEFORE DELETE ON CabDecisions BEGIN SELECT RAISE(ABORT, 'CAB decisions are immutable'); END;
CREATE TRIGGER trg_Change_NoDelete BEFORE DELETE ON ChangeRequests BEGIN SELECT RAISE(ABORT, 'A change request is kept for the record; cancel it instead'); END;

-- Meeting: legal status moves only
CREATE TRIGGER trg_CabMeeting_Transition BEFORE UPDATE OF Status ON CabMeetings
WHEN NEW.Status IS NOT OLD.Status
 AND NOT ((OLD.Status = 'Planned' AND NEW.Status IN ('InProgress','Cancelled')) OR (OLD.Status = 'InProgress' AND NEW.Status IN ('Completed','Cancelled')))
BEGIN SELECT RAISE(ABORT, 'Illegal CAB meeting status move'); END;

-- Change: legal status moves only (generic, so it is written before the specific rules below)
CREATE TRIGGER trg_Change_Transition BEFORE UPDATE OF Status ON ChangeRequests
WHEN NEW.Status IS NOT OLD.Status
 AND NOT ((OLD.Status = 'Draft' AND NEW.Status IN ('Submitted','Cancelled'))
       OR (OLD.Status = 'Submitted' AND NEW.Status IN ('Approved','Rejected','Cancelled','Implemented'))
       OR (OLD.Status = 'Approved' AND NEW.Status IN ('Implemented','Cancelled'))
       OR (OLD.Status = 'Implemented' AND NEW.Status = 'Closed'))
BEGIN SELECT RAISE(ABORT, 'Illegal change request status move'); END;

CREATE TRIGGER trg_Change_OnlyEmergencyBeforeApproval BEFORE UPDATE OF Status ON ChangeRequests
WHEN OLD.Status = 'Submitted' AND NEW.Status = 'Implemented' AND NEW.ChangeType <> 'Emergency'
BEGIN SELECT RAISE(ABORT, 'Only an Emergency change can be implemented before it is approved'); END;

-- A change is approved or rejected by a decision that is on record, made by the person who is named as its decider
CREATE TRIGGER trg_Change_DecisionOnRecord BEFORE UPDATE OF Status ON ChangeRequests
WHEN NEW.Status IN ('Approved','Rejected') AND OLD.Status = 'Submitted'
 AND NOT EXISTS (SELECT 1 FROM CabDecisions d WHERE d.ChangeRequestId = NEW.Id AND d.Retroactive = 0 AND d.Decision = NEW.Status AND d.DecidedByUserId IS NEW.DecidedByUserId)
BEGIN SELECT RAISE(ABORT, 'A change is approved or rejected by a recorded CAB decision'); END;

-- REOS-177 rule 3: an Emergency change cannot be closed until someone other than the requester has reviewed it
CREATE TRIGGER trg_Change_EmergencyNeedsReview BEFORE UPDATE OF Status ON ChangeRequests
WHEN NEW.Status = 'Closed' AND OLD.Status IS NOT NEW.Status AND NEW.ChangeType = 'Emergency'
 AND NOT EXISTS (SELECT 1 FROM CabDecisions d WHERE d.ChangeRequestId = NEW.Id AND d.Decision IN ('Approved','Rejected') AND d.DecidedByUserId IS NOT NEW.RequestedByUserId)
BEGIN SELECT RAISE(ABORT, 'Separation of duties: an Emergency change needs a review by a second person before it can be closed'); END;

-- REOS-177 rule 2: the chair (of a meeting that has the change on its agenda, or that recorded the decision) who raised the change is not its only approver
CREATE TRIGGER trg_Change_ChairNotSoleApprover BEFORE UPDATE OF Status ON ChangeRequests
WHEN NEW.Status = 'Approved' AND OLD.Status IS NOT NEW.Status
 AND EXISTS (SELECT 1 FROM CabDecisions d JOIN CabMeetings m ON (m.Id = d.MeetingId OR EXISTS (SELECT 1 FROM CabAgendaItems a WHERE a.MeetingId = m.Id AND a.ChangeRequestId = NEW.Id))
              WHERE d.ChangeRequestId = NEW.Id AND d.Decision = 'Approved' AND d.Retroactive = 0 AND m.ChairUserId = d.DecidedByUserId
                AND (d.DecidedByUserId IS NEW.CreatedByUserId OR d.DecidedByUserId IS NEW.RequestedByUserId))
 AND NOT EXISTS (SELECT 1 FROM CabDecisions d2 WHERE d2.ChangeRequestId = NEW.Id AND d2.Decision = 'Approved' AND d2.Retroactive = 0
                  AND d2.DecidedByUserId IS NOT NEW.CreatedByUserId AND d2.DecidedByUserId IS NOT NEW.RequestedByUserId)
BEGIN SELECT RAISE(ABORT, 'Separation of duties: the CAB chair cannot be the only approver of a change they raised; a second approver is needed'); END;

-- REOS-177 rule 1 on the change row: whoever moves it to Approved or Rejected (the decider, and the last editor) is not the requester
CREATE TRIGGER trg_Change_Separation BEFORE UPDATE OF Status, DecidedByUserId, LastChangedByUserId ON ChangeRequests
WHEN NEW.Status IN ('Approved','Rejected') AND OLD.Status IS NOT NEW.Status
 AND (NEW.DecidedByUserId IS NEW.RequestedByUserId OR NEW.LastChangedByUserId IS NEW.RequestedByUserId)
BEGIN SELECT RAISE(ABORT, 'Separation of duties: you cannot approve or reject a change you requested'); END;

-- A decision is recorded while its change waits for the CAB; a retroactive review only for an Emergency change that has been implemented
CREATE TRIGGER trg_CabDecision_ChangeState BEFORE INSERT ON CabDecisions
BEGIN
    SELECT RAISE(ABORT, 'A decision is recorded while the change is waiting for the CAB (Submitted)')
     WHERE NEW.Retroactive = 0 AND NOT EXISTS (SELECT 1 FROM ChangeRequests c WHERE c.Id = NEW.ChangeRequestId AND c.Status = 'Submitted');
    SELECT RAISE(ABORT, 'A retroactive review is only for an Emergency change that has been implemented')
     WHERE NEW.Retroactive = 1 AND NOT EXISTS (SELECT 1 FROM ChangeRequests c WHERE c.Id = NEW.ChangeRequestId AND c.ChangeType = 'Emergency' AND c.Status = 'Implemented');
END;

-- REOS-177 rule 1 on the decision: the requester cannot approve or reject their own change (written last, so it is the message reported first)
CREATE TRIGGER trg_CabDecision_Separation BEFORE INSERT ON CabDecisions
WHEN NEW.Decision IN ('Approved','Rejected')
BEGIN
    SELECT RAISE(ABORT, 'Separation of duties: you cannot approve or reject a change you requested')
     WHERE EXISTS (SELECT 1 FROM ChangeRequests c WHERE c.Id = NEW.ChangeRequestId AND c.RequestedByUserId IS NEW.DecidedByUserId);
END;
-- <<< REOS-175 + REOS-177

-- >>> UPGRADE 017 (REOS-184, D58): AI audit trail. TRIGGERS, in file order (SQLite fires same-event triggers newest-first, so the rule written last is the one reported first). >>>
-- An AI action is a record, not a draft in progress: only the human decision is ever added, once. The rules the service checks first and the triggers back up for any other writer (DbRule 422):
--   1  The person who asked and the person who decided are members of the action's workspace    2  An action never moves workspace
--   3  The record (what was asked, the model, the output, the tokens) never changes               4  A decided (or refused) action does not change at all   5  An action is never deleted
CREATE TRIGGER trg_Ws_AiActions_Insert BEFORE INSERT ON AiActions
BEGIN
    SELECT RAISE(ABORT, 'The person who asked is not a member of this workspace')
     WHERE NEW.RequestedByUserId IS NOT NULL AND NOT EXISTS (SELECT 1 FROM WorkspaceMembers m WHERE m.UserId = NEW.RequestedByUserId AND m.WorkspaceId = NEW.WorkspaceId);
    SELECT RAISE(ABORT, 'The person who decided is not a member of this workspace')
     WHERE NEW.DecidedByUserId IS NOT NULL AND NOT EXISTS (SELECT 1 FROM WorkspaceMembers m WHERE m.UserId = NEW.DecidedByUserId AND m.WorkspaceId = NEW.WorkspaceId);
END;
CREATE TRIGGER trg_Ws_AiActions_Update BEFORE UPDATE OF WorkspaceId, RequestedByUserId, DecidedByUserId ON AiActions
BEGIN
    SELECT RAISE(ABORT, 'A row cannot move to another workspace') WHERE NEW.WorkspaceId IS NOT OLD.WorkspaceId;
    SELECT RAISE(ABORT, 'The person who asked is not a member of this workspace')
     WHERE NEW.RequestedByUserId IS NOT NULL AND NOT EXISTS (SELECT 1 FROM WorkspaceMembers m WHERE m.UserId = NEW.RequestedByUserId AND m.WorkspaceId = NEW.WorkspaceId);
    SELECT RAISE(ABORT, 'The person who decided is not a member of this workspace')
     WHERE NEW.DecidedByUserId IS NOT NULL AND NOT EXISTS (SELECT 1 FROM WorkspaceMembers m WHERE m.UserId = NEW.DecidedByUserId AND m.WorkspaceId = NEW.WorkspaceId);
END;
CREATE TRIGGER trg_AiAction_RecordIsImmutable BEFORE UPDATE ON AiActions
WHEN NEW.Feature IS NOT OLD.Feature OR NEW.Provider IS NOT OLD.Provider OR NEW.Model IS NOT OLD.Model OR NEW.ServedModel IS NOT OLD.ServedModel
  OR NEW.PromptTemplateVersion IS NOT OLD.PromptTemplateVersion OR NEW.PromptHash IS NOT OLD.PromptHash OR NEW.InputRefsJson IS NOT OLD.InputRefsJson OR NEW.InputHash IS NOT OLD.InputHash
  OR NEW.Outcome IS NOT OLD.Outcome OR NEW.Detail IS NOT OLD.Detail OR NEW.OutputText IS NOT OLD.OutputText OR NEW.OutputHash IS NOT OLD.OutputHash
  OR NEW.InputTokens IS NOT OLD.InputTokens OR NEW.OutputTokens IS NOT OLD.OutputTokens OR NEW.CacheReadTokens IS NOT OLD.CacheReadTokens OR NEW.CacheWriteTokens IS NOT OLD.CacheWriteTokens
  OR NEW.Attempts IS NOT OLD.Attempts OR NEW.Redactions IS NOT OLD.Redactions OR NEW.Batch IS NOT OLD.Batch OR NEW.SubjectType IS NOT OLD.SubjectType OR NEW.SubjectId IS NOT OLD.SubjectId
  OR NEW.ReleaseTrainId IS NOT OLD.ReleaseTrainId OR NEW.RequestedByUserId IS NOT OLD.RequestedByUserId OR NEW.RequestedAt IS NOT OLD.RequestedAt
BEGIN SELECT RAISE(ABORT, 'An AI action record does not change; only the human decision is added'); END;
CREATE TRIGGER trg_AiAction_NoDelete BEFORE DELETE ON AiActions
BEGIN SELECT RAISE(ABORT, 'AI actions are kept for the record'); END;
-- Written last, so a decided row reports this whatever else the update touched
CREATE TRIGGER trg_AiAction_DecisionIsFinal BEFORE UPDATE ON AiActions
WHEN OLD.Decision <> 'Pending'
BEGIN SELECT RAISE(ABORT, 'The human decision on an AI action is final'); END;
-- <<< UPGRADE 017 TRIGGERS <<<

-- >>> UPGRADE 018 (REOS-185, D57, D58): AI allowance, usage ledger and caps. TRIGGERS, in file order (SQLite fires same-event triggers newest-first, so the rule written last is the one reported first). >>>
-- The services check every rule first and answer in words; these back them up for any other writer (DbRule 422):
--   Periods  1 never moves workspace   2 the allowance of a period is fixed once it opens   3 usage never falls   4 a reservation never takes a period over its allowance   5 chat is capped first   6 never deleted
--   Ledger   7 members and same workspace   8 the record never changes   9 a settled, released or refused entry is final   10 never deleted
--   Packs    11 members and same workspace   12 never edited   13 never deleted
CREATE TRIGGER trg_Ws_AiAllowancePeriods_Update BEFORE UPDATE OF WorkspaceId ON AiAllowancePeriods
BEGIN
    SELECT RAISE(ABORT, 'A row cannot move to another workspace') WHERE NEW.WorkspaceId IS NOT OLD.WorkspaceId;
END;
CREATE TRIGGER trg_AiPeriod_RecordIsFixed BEFORE UPDATE ON AiAllowancePeriods
WHEN NEW.PeriodStart IS NOT OLD.PeriodStart OR NEW.PeriodEnd IS NOT OLD.PeriodEnd OR NEW.IncludedMicroUsd IS NOT OLD.IncludedMicroUsd
  OR NEW.SoftCapPercent IS NOT OLD.SoftCapPercent OR NEW.ChatSharePercent IS NOT OLD.ChatSharePercent OR NEW.OpenedAt IS NOT OLD.OpenedAt
BEGIN SELECT RAISE(ABORT, 'The allowance of an AI period is fixed when the period opens; credit packs are what add to it'); END;
CREATE TRIGGER trg_AiPeriod_UsageNeverFalls BEFORE UPDATE ON AiAllowancePeriods
WHEN NEW.UsedMicroUsd < OLD.UsedMicroUsd OR NEW.ChatUsedMicroUsd < OLD.ChatUsedMicroUsd OR NEW.PackMicroUsd < OLD.PackMicroUsd
BEGIN SELECT RAISE(ABORT, 'AI usage and credit packs never go down; the ledger is the record'); END;
CREATE TRIGGER trg_AiPeriod_ReservationWithinAllowance BEFORE UPDATE ON AiAllowancePeriods
WHEN NEW.ReservedMicroUsd > OLD.ReservedMicroUsd AND NEW.UsedMicroUsd + NEW.ReservedMicroUsd > NEW.IncludedMicroUsd + NEW.PackMicroUsd
BEGIN SELECT RAISE(ABORT, 'The AI allowance for this period is used up'); END;
CREATE TRIGGER trg_AiPeriod_ChatCappedFirst BEFORE UPDATE ON AiAllowancePeriods
WHEN NEW.ChatReservedMicroUsd > OLD.ChatReservedMicroUsd
 AND (NEW.ChatUsedMicroUsd + NEW.ChatReservedMicroUsd > (NEW.IncludedMicroUsd + NEW.PackMicroUsd) * NEW.ChatSharePercent / 100
   OR NEW.UsedMicroUsd + NEW.ReservedMicroUsd > (NEW.IncludedMicroUsd + NEW.PackMicroUsd) * NEW.SoftCapPercent / 100)
BEGIN SELECT RAISE(ABORT, 'Chat is capped first: its share of the AI allowance or the soft cap is reached'); END;
CREATE TRIGGER trg_AiPeriod_NoDelete BEFORE DELETE ON AiAllowancePeriods
BEGIN SELECT RAISE(ABORT, 'AI allowance periods are kept for the record'); END;

CREATE TRIGGER trg_Ws_AiUsageLedger_Insert BEFORE INSERT ON AiUsageLedger
BEGIN
    SELECT RAISE(ABORT, 'The person who asked is not a member of this workspace')
     WHERE NEW.RequestedByUserId IS NOT NULL AND NOT EXISTS (SELECT 1 FROM WorkspaceMembers m WHERE m.UserId = NEW.RequestedByUserId AND m.WorkspaceId = NEW.WorkspaceId);
    SELECT RAISE(ABORT, 'The allowance period belongs to another workspace')
     WHERE NOT EXISTS (SELECT 1 FROM AiAllowancePeriods p WHERE p.Id = NEW.PeriodId AND p.WorkspaceId = NEW.WorkspaceId);
    SELECT RAISE(ABORT, 'The AI action belongs to another workspace')
     WHERE NEW.AiActionId IS NOT NULL AND NOT EXISTS (SELECT 1 FROM AiActions a WHERE a.Id = NEW.AiActionId AND a.WorkspaceId = NEW.WorkspaceId);
END;
CREATE TRIGGER trg_Ws_AiUsageLedger_Update BEFORE UPDATE OF WorkspaceId, PeriodId, RequestedByUserId, AiActionId ON AiUsageLedger
BEGIN
    SELECT RAISE(ABORT, 'A row cannot move to another workspace') WHERE NEW.WorkspaceId IS NOT OLD.WorkspaceId;
    SELECT RAISE(ABORT, 'The person who asked is not a member of this workspace')
     WHERE NEW.RequestedByUserId IS NOT NULL AND NOT EXISTS (SELECT 1 FROM WorkspaceMembers m WHERE m.UserId = NEW.RequestedByUserId AND m.WorkspaceId = NEW.WorkspaceId);
    SELECT RAISE(ABORT, 'The allowance period belongs to another workspace')
     WHERE NOT EXISTS (SELECT 1 FROM AiAllowancePeriods p WHERE p.Id = NEW.PeriodId AND p.WorkspaceId = NEW.WorkspaceId);
    SELECT RAISE(ABORT, 'The AI action belongs to another workspace')
     WHERE NEW.AiActionId IS NOT NULL AND NOT EXISTS (SELECT 1 FROM AiActions a WHERE a.Id = NEW.AiActionId AND a.WorkspaceId = NEW.WorkspaceId);
END;
CREATE TRIGGER trg_AiLedger_RecordIsFixed BEFORE UPDATE ON AiUsageLedger
WHEN NEW.PeriodId IS NOT OLD.PeriodId OR NEW.Feature IS NOT OLD.Feature OR NEW.Class IS NOT OLD.Class OR NEW.Model IS NOT OLD.Model OR NEW.Batch IS NOT OLD.Batch
  OR NEW.RequestedByUserId IS NOT OLD.RequestedByUserId OR NEW.ReservedMicroUsd IS NOT OLD.ReservedMicroUsd OR NEW.ReservedAt IS NOT OLD.ReservedAt
BEGIN SELECT RAISE(ABORT, 'An AI usage entry does not change once written; only its settlement is added'); END;
CREATE TRIGGER trg_AiLedger_NoDelete BEFORE DELETE ON AiUsageLedger
BEGIN SELECT RAISE(ABORT, 'AI usage entries are kept for the record'); END;
-- Written last, so a settled, released or refused entry reports this whatever else the update touched
CREATE TRIGGER trg_AiLedger_SettledIsFinal BEFORE UPDATE ON AiUsageLedger
WHEN OLD.State <> 'Reserved'
BEGIN SELECT RAISE(ABORT, 'A settled AI usage entry is final'); END;

CREATE TRIGGER trg_Ws_AiCreditPacks_Insert BEFORE INSERT ON AiCreditPacks
BEGIN
    SELECT RAISE(ABORT, 'The person who granted the pack is not a member of this workspace')
     WHERE NEW.GrantedByUserId IS NOT NULL AND NOT EXISTS (SELECT 1 FROM WorkspaceMembers m WHERE m.UserId = NEW.GrantedByUserId AND m.WorkspaceId = NEW.WorkspaceId);
    SELECT RAISE(ABORT, 'The allowance period belongs to another workspace')
     WHERE NOT EXISTS (SELECT 1 FROM AiAllowancePeriods p WHERE p.Id = NEW.PeriodId AND p.WorkspaceId = NEW.WorkspaceId);
END;
-- UPGRADE 038: trg_Ws_AiCreditPacks_Update removed; trg_AiPack_Immutable (BEFORE UPDATE, no column list) refuses every update of AiCreditPacks first, so it could never answer.
CREATE TRIGGER trg_AiPack_Immutable BEFORE UPDATE ON AiCreditPacks
BEGIN SELECT RAISE(ABORT, 'A credit pack never changes once granted'); END;
CREATE TRIGGER trg_AiPack_NoDelete BEFORE DELETE ON AiCreditPacks
BEGIN SELECT RAISE(ABORT, 'Credit packs are kept for the record'); END;
-- <<< UPGRADE 018 TRIGGERS <<<

-- >>> UPGRADE 019 (REOS-167, D61): email delivery. TRIGGERS, in file order (SQLite fires same-event triggers newest-first, so the rule written last is the one reported first). >>>
-- The rules the services check first and the triggers back up for any other writer (DbRule 422):
--   1  The person a message or preference is for is a member of its workspace    2  Nothing moves workspace    3  A queued message (who, what, which template) never changes
--   4  A message that stopped being Pending is final, except that a Sent one can later be marked Bounced (a bounce or complaint arrives after the provider accepted it)
CREATE TRIGGER trg_Ws_EmailOutbox_Insert BEFORE INSERT ON EmailOutbox
BEGIN
    SELECT RAISE(ABORT, 'The recipient is not a member of this workspace')
     WHERE NEW.UserId IS NOT NULL AND NOT EXISTS (SELECT 1 FROM WorkspaceMembers m WHERE m.UserId = NEW.UserId AND m.WorkspaceId = NEW.WorkspaceId);
END;
CREATE TRIGGER trg_Ws_EmailOutbox_Update BEFORE UPDATE OF WorkspaceId, UserId ON EmailOutbox WHEN NEW.WorkspaceId IS NOT OLD.WorkspaceId OR NEW.UserId IS NOT OLD.UserId
BEGIN SELECT RAISE(ABORT, 'A row cannot move to another workspace'); END;
CREATE TRIGGER trg_Ws_EmailSuppressions_Update BEFORE UPDATE OF WorkspaceId ON EmailSuppressions WHEN NEW.WorkspaceId IS NOT OLD.WorkspaceId
BEGIN SELECT RAISE(ABORT, 'A row cannot move to another workspace'); END;
CREATE TRIGGER trg_Ws_NotificationPreferences_Insert BEFORE INSERT ON NotificationPreferences
BEGIN
    SELECT RAISE(ABORT, 'The person is not a member of this workspace')
     WHERE NOT EXISTS (SELECT 1 FROM WorkspaceMembers m WHERE m.UserId = NEW.UserId AND m.WorkspaceId = NEW.WorkspaceId);
END;
CREATE TRIGGER trg_Ws_NotificationPreferences_Update BEFORE UPDATE OF WorkspaceId, UserId ON NotificationPreferences WHEN NEW.WorkspaceId IS NOT OLD.WorkspaceId OR NEW.UserId IS NOT OLD.UserId
BEGIN SELECT RAISE(ABORT, 'A row cannot move to another workspace'); END;
CREATE TRIGGER trg_Email_MessageIsImmutable BEFORE UPDATE ON EmailOutbox
WHEN NEW.ToAddress IS NOT OLD.ToAddress OR NEW.Category IS NOT OLD.Category OR NEW.Subject IS NOT OLD.Subject OR NEW.BodyText IS NOT OLD.BodyText OR NEW.BodyHtml IS NOT OLD.BodyHtml
  OR NEW.EntityType IS NOT OLD.EntityType OR NEW.EntityId IS NOT OLD.EntityId OR NEW.DedupKey IS NOT OLD.DedupKey OR NEW.CreatedAt IS NOT OLD.CreatedAt
BEGIN SELECT RAISE(ABORT, 'A queued email does not change; only its delivery state does'); END;
-- Written last, so a finished message reports this whatever else the update touched
CREATE TRIGGER trg_Email_FinishedIsFinal BEFORE UPDATE OF Status ON EmailOutbox
WHEN NEW.Status IS NOT OLD.Status AND (OLD.Status IN ('Bounced','DeadLetter','Suppressed') OR (OLD.Status = 'Sent' AND NEW.Status <> 'Bounced'))
BEGIN SELECT RAISE(ABORT, 'A finished email does not change state again'); END;
-- <<< UPGRADE 019 TRIGGERS <<<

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

-- >>> UPGRADE 024 (REOS-216): milestone slip tracking. TRIGGERS, in file order (SQLite fires same-event triggers newest-first, so the rule written last is the one reported first). >>>
-- The rules the service checks first and the triggers back up for any other writer (DbRule 422):
--   1  Both milestones are in the same workspace (a dependency never crosses workspaces)    2  A milestone cannot depend on itself, directly or through other milestones (no cycles)
--   3  A dependency keeps its two milestones: remove it and add another
CREATE TRIGGER trg_Ws_MilestoneDependencies_Insert BEFORE INSERT ON MilestoneDependencies
BEGIN
    SELECT RAISE(ABORT, 'A milestone cannot depend on a milestone of another workspace')
     WHERE EXISTS (SELECT 1 FROM TrainMilestones a JOIN ReleaseTrains ta ON ta.Id = a.ReleaseTrainId, TrainMilestones b JOIN ReleaseTrains tb ON tb.Id = b.ReleaseTrainId
                    WHERE a.Id = NEW.MilestoneId AND b.Id = NEW.DependsOnMilestoneId AND ta.WorkspaceId IS NOT tb.WorkspaceId);
END;
-- Written after the workspace rule, so a cycle is reported first. Walks up from the milestone being depended on: if that chain reaches the milestone that needs it, adding the row would close a loop.
CREATE TRIGGER trg_MilestoneDep_NoCycle BEFORE INSERT ON MilestoneDependencies
BEGIN
    SELECT RAISE(ABORT, 'A milestone cannot depend on itself, directly or through other milestones')
     WHERE EXISTS (WITH RECURSIVE up(id) AS (SELECT NEW.DependsOnMilestoneId UNION SELECT d.DependsOnMilestoneId FROM MilestoneDependencies d JOIN up ON d.MilestoneId = up.id)
                   SELECT 1 FROM up WHERE id = NEW.MilestoneId);
END;
CREATE TRIGGER trg_MilestoneDep_IdentityIsFixed BEFORE UPDATE ON MilestoneDependencies
WHEN NEW.MilestoneId IS NOT OLD.MilestoneId OR NEW.DependsOnMilestoneId IS NOT OLD.DependsOnMilestoneId
BEGIN SELECT RAISE(ABORT, 'A dependency keeps its two milestones; remove it and add another'); END;
-- <<< UPGRADE 024 TRIGGERS <<<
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
-- UPGRADE 038: trg_Ws_ServiceNowCabObservations_Update removed; trg_SN_CabObservationIsEvidence (BEFORE UPDATE, no column list) refuses every update of ServiceNowCabObservations first, so it could never answer.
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

-- >>> UPGRADE 027 (REOS-170, D61): GitHub App. TRIGGERS, in file order (SQLite fires same-event triggers newest-first, so the rule written last is the one reported first). >>>
--   1-6  Nothing moves workspace    7-11  A child belongs to its parent's workspace (a manifest to its release's and its repository's)    12  A pull request's identity never changes
--   13-14  An installation never holds a write or admin permission (the App is read-only)    15-18  A manifest and its items are a snapshot: never changed, never deleted
CREATE TRIGGER trg_Ws_GitHubInstallations_Update BEFORE UPDATE OF WorkspaceId ON GitHubInstallations WHEN NEW.WorkspaceId IS NOT OLD.WorkspaceId
BEGIN SELECT RAISE(ABORT, 'A row cannot move to another workspace'); END;
CREATE TRIGGER trg_Ws_GitHubRepositories_Update BEFORE UPDATE OF WorkspaceId, InstallationRowId ON GitHubRepositories WHEN NEW.WorkspaceId IS NOT OLD.WorkspaceId OR NEW.InstallationRowId IS NOT OLD.InstallationRowId
BEGIN SELECT RAISE(ABORT, 'A row cannot move to another workspace'); END;
CREATE TRIGGER trg_Ws_GitHubPullRequests_Update BEFORE UPDATE OF WorkspaceId, RepositoryId ON GitHubPullRequests WHEN NEW.WorkspaceId IS NOT OLD.WorkspaceId OR NEW.RepositoryId IS NOT OLD.RepositoryId
BEGIN SELECT RAISE(ABORT, 'A row cannot move to another workspace'); END;
CREATE TRIGGER trg_Ws_GitHubTags_Update BEFORE UPDATE OF WorkspaceId, RepositoryId ON GitHubTags WHEN NEW.WorkspaceId IS NOT OLD.WorkspaceId OR NEW.RepositoryId IS NOT OLD.RepositoryId
BEGIN SELECT RAISE(ABORT, 'A row cannot move to another workspace'); END;
-- UPGRADE 038: trg_Ws_GitHubManifests_Update removed; trg_GitHub_ManifestIsSnapshot (BEFORE UPDATE, no column list) refuses every update of GitHubManifests first, so it could never answer.
-- UPGRADE 038: trg_Ws_GitHubManifestItems_Update removed; trg_GitHub_ManifestItemIsSnapshot (BEFORE UPDATE, no column list) refuses every update of GitHubManifestItems first, so it could never answer.
CREATE TRIGGER trg_Ws_GitHubRepositories_Insert BEFORE INSERT ON GitHubRepositories
BEGIN
    SELECT RAISE(ABORT, 'The installation belongs to another workspace')
     WHERE EXISTS (SELECT 1 FROM GitHubInstallations i WHERE i.Id = NEW.InstallationRowId AND i.WorkspaceId IS NOT NEW.WorkspaceId);
END;
CREATE TRIGGER trg_Ws_GitHubPullRequests_Insert BEFORE INSERT ON GitHubPullRequests
BEGIN
    SELECT RAISE(ABORT, 'The repository belongs to another workspace')
     WHERE EXISTS (SELECT 1 FROM GitHubRepositories r WHERE r.Id = NEW.RepositoryId AND r.WorkspaceId IS NOT NEW.WorkspaceId);
END;
CREATE TRIGGER trg_Ws_GitHubTags_Insert BEFORE INSERT ON GitHubTags
BEGIN
    SELECT RAISE(ABORT, 'The repository belongs to another workspace')
     WHERE EXISTS (SELECT 1 FROM GitHubRepositories r WHERE r.Id = NEW.RepositoryId AND r.WorkspaceId IS NOT NEW.WorkspaceId);
END;
CREATE TRIGGER trg_Ws_GitHubManifests_Insert BEFORE INSERT ON GitHubManifests
BEGIN
    SELECT RAISE(ABORT, 'The repository belongs to another workspace')
     WHERE EXISTS (SELECT 1 FROM GitHubRepositories r WHERE r.Id = NEW.RepositoryId AND r.WorkspaceId IS NOT NEW.WorkspaceId);
    SELECT RAISE(ABORT, 'The release belongs to another workspace')
     WHERE EXISTS (SELECT 1 FROM ReleaseTrains t WHERE t.Id = NEW.ReleaseTrainId AND t.WorkspaceId IS NOT NEW.WorkspaceId);
END;
CREATE TRIGGER trg_Ws_GitHubManifestItems_Insert BEFORE INSERT ON GitHubManifestItems
BEGIN
    SELECT RAISE(ABORT, 'The manifest belongs to another workspace')
     WHERE EXISTS (SELECT 1 FROM GitHubManifests m WHERE m.Id = NEW.ManifestId AND m.WorkspaceId IS NOT NEW.WorkspaceId);
END;
CREATE TRIGGER trg_GitHub_PullRequestIdentityIsFixed BEFORE UPDATE OF Number, MergeCommitSha, MergedAt ON GitHubPullRequests
WHEN NEW.Number IS NOT OLD.Number OR NEW.MergeCommitSha IS NOT OLD.MergeCommitSha OR NEW.MergedAt IS NOT OLD.MergedAt
BEGIN SELECT RAISE(ABORT, 'A merged pull request does not change: its number, merge commit and merge time are fixed'); END;
CREATE TRIGGER trg_GitHub_ReadOnlyOnInsert BEFORE INSERT ON GitHubInstallations
WHEN EXISTS (SELECT 1 FROM json_each(NEW.GrantedPermissions) WHERE value IN ('write','admin'))
BEGIN SELECT RAISE(ABORT, 'The GitHub App is read-only: an installation that holds a write or admin permission is refused'); END;
CREATE TRIGGER trg_GitHub_ReadOnlyOnUpdate BEFORE UPDATE OF GrantedPermissions ON GitHubInstallations
WHEN EXISTS (SELECT 1 FROM json_each(NEW.GrantedPermissions) WHERE value IN ('write','admin'))
BEGIN SELECT RAISE(ABORT, 'The GitHub App is read-only: an installation that holds a write or admin permission is refused'); END;
CREATE TRIGGER trg_GitHub_ManifestIsSnapshot BEFORE UPDATE ON GitHubManifests
BEGIN SELECT RAISE(ABORT, 'A release manifest is a snapshot and never changes; build a new one'); END;
CREATE TRIGGER trg_GitHub_ManifestIsKept BEFORE DELETE ON GitHubManifests
BEGIN SELECT RAISE(ABORT, 'A release manifest is evidence and is never deleted'); END;
CREATE TRIGGER trg_GitHub_ManifestItemIsSnapshot BEFORE UPDATE ON GitHubManifestItems
BEGIN SELECT RAISE(ABORT, 'A release manifest is a snapshot and never changes; build a new one'); END;
CREATE TRIGGER trg_GitHub_ManifestItemIsKept BEFORE DELETE ON GitHubManifestItems
BEGIN SELECT RAISE(ABORT, 'A release manifest is evidence and is never deleted'); END;
-- <<< UPGRADE 027 TRIGGERS <<<

-- >>> UPGRADE 028 (REOS-199, D45, D66): tenant model. TRIGGERS, in file order (SQLite fires same-event triggers newest-first, so these fire before the workspace rules above them).
-- A tenant never crosses: a root row carries the tenant of its workspace and keeps it; a workspace and a person never change tenant; a person is a member only of workspaces of their own tenant.
-- Root rows with no workspace (host-wide audit rows and alerts) are the default tenant's. The app also refuses these writes first (TenantBoundaryException); the triggers are the backstop for rows written outside it.
CREATE TRIGGER trg_Tn_WorkspaceMembers_Insert BEFORE INSERT ON WorkspaceMembers
WHEN NEW.WorkspaceId IS NOT NULL AND EXISTS (SELECT 1 FROM Workspaces w WHERE w.Id = NEW.WorkspaceId AND w.TenantId IS NOT NEW.TenantId)
BEGIN SELECT RAISE(ABORT, 'A row must belong to the tenant of its workspace'); END;
CREATE TRIGGER trg_Tn_WorkspaceMembers_Update BEFORE UPDATE OF TenantId ON WorkspaceMembers WHEN NEW.TenantId IS NOT OLD.TenantId
BEGIN SELECT RAISE(ABORT, 'A row cannot move to another tenant'); END;
CREATE TRIGGER trg_Tn_WorkspaceModules_Insert BEFORE INSERT ON WorkspaceModules
WHEN NEW.WorkspaceId IS NOT NULL AND EXISTS (SELECT 1 FROM Workspaces w WHERE w.Id = NEW.WorkspaceId AND w.TenantId IS NOT NEW.TenantId)
BEGIN SELECT RAISE(ABORT, 'A row must belong to the tenant of its workspace'); END;
CREATE TRIGGER trg_Tn_WorkspaceModules_Update BEFORE UPDATE OF TenantId ON WorkspaceModules WHEN NEW.TenantId IS NOT OLD.TenantId
BEGIN SELECT RAISE(ABORT, 'A row cannot move to another tenant'); END;
CREATE TRIGGER trg_Tn_Teams_Insert BEFORE INSERT ON Teams
WHEN NEW.WorkspaceId IS NOT NULL AND EXISTS (SELECT 1 FROM Workspaces w WHERE w.Id = NEW.WorkspaceId AND w.TenantId IS NOT NEW.TenantId)
BEGIN SELECT RAISE(ABORT, 'A row must belong to the tenant of its workspace'); END;
CREATE TRIGGER trg_Tn_Teams_Update BEFORE UPDATE OF TenantId ON Teams WHEN NEW.TenantId IS NOT OLD.TenantId
BEGIN SELECT RAISE(ABORT, 'A row cannot move to another tenant'); END;
CREATE TRIGGER trg_Tn_Holidays_Insert BEFORE INSERT ON Holidays
WHEN NEW.WorkspaceId IS NOT NULL AND EXISTS (SELECT 1 FROM Workspaces w WHERE w.Id = NEW.WorkspaceId AND w.TenantId IS NOT NEW.TenantId)
BEGIN SELECT RAISE(ABORT, 'A row must belong to the tenant of its workspace'); END;
CREATE TRIGGER trg_Tn_Holidays_Update BEFORE UPDATE OF TenantId ON Holidays WHEN NEW.TenantId IS NOT OLD.TenantId
BEGIN SELECT RAISE(ABORT, 'A row cannot move to another tenant'); END;
CREATE TRIGGER trg_Tn_TrainTemplates_Insert BEFORE INSERT ON TrainTemplates
WHEN NEW.WorkspaceId IS NOT NULL AND EXISTS (SELECT 1 FROM Workspaces w WHERE w.Id = NEW.WorkspaceId AND w.TenantId IS NOT NEW.TenantId)
BEGIN SELECT RAISE(ABORT, 'A row must belong to the tenant of its workspace'); END;
CREATE TRIGGER trg_Tn_TrainTemplates_Update BEFORE UPDATE OF TenantId ON TrainTemplates WHEN NEW.TenantId IS NOT OLD.TenantId
BEGIN SELECT RAISE(ABORT, 'A row cannot move to another tenant'); END;
CREATE TRIGGER trg_Tn_CommTemplateLibrary_Insert BEFORE INSERT ON CommTemplateLibrary
WHEN NEW.WorkspaceId IS NOT NULL AND EXISTS (SELECT 1 FROM Workspaces w WHERE w.Id = NEW.WorkspaceId AND w.TenantId IS NOT NEW.TenantId)
BEGIN SELECT RAISE(ABORT, 'A row must belong to the tenant of its workspace'); END;
CREATE TRIGGER trg_Tn_CommTemplateLibrary_Update BEFORE UPDATE OF TenantId ON CommTemplateLibrary WHEN NEW.TenantId IS NOT OLD.TenantId
BEGIN SELECT RAISE(ABORT, 'A row cannot move to another tenant'); END;
CREATE TRIGGER trg_Tn_ReleaseTrains_Insert BEFORE INSERT ON ReleaseTrains
WHEN NEW.WorkspaceId IS NOT NULL AND EXISTS (SELECT 1 FROM Workspaces w WHERE w.Id = NEW.WorkspaceId AND w.TenantId IS NOT NEW.TenantId)
BEGIN SELECT RAISE(ABORT, 'A row must belong to the tenant of its workspace'); END;
CREATE TRIGGER trg_Tn_ReleaseTrains_Update BEFORE UPDATE OF TenantId ON ReleaseTrains WHEN NEW.TenantId IS NOT OLD.TenantId
BEGIN SELECT RAISE(ABORT, 'A row cannot move to another tenant'); END;
CREATE TRIGGER trg_Tn_FreezeWindows_Insert BEFORE INSERT ON FreezeWindows
WHEN NEW.WorkspaceId IS NOT NULL AND EXISTS (SELECT 1 FROM Workspaces w WHERE w.Id = NEW.WorkspaceId AND w.TenantId IS NOT NEW.TenantId)
BEGIN SELECT RAISE(ABORT, 'A row must belong to the tenant of its workspace'); END;
CREATE TRIGGER trg_Tn_FreezeWindows_Update BEFORE UPDATE OF TenantId ON FreezeWindows WHEN NEW.TenantId IS NOT OLD.TenantId
BEGIN SELECT RAISE(ABORT, 'A row cannot move to another tenant'); END;
CREATE TRIGGER trg_Tn_SyncAlerts_Insert BEFORE INSERT ON SyncAlerts
WHEN NEW.WorkspaceId IS NOT NULL AND EXISTS (SELECT 1 FROM Workspaces w WHERE w.Id = NEW.WorkspaceId AND w.TenantId IS NOT NEW.TenantId)
BEGIN SELECT RAISE(ABORT, 'A row must belong to the tenant of its workspace'); END;
CREATE TRIGGER trg_Tn_SyncAlerts_Update BEFORE UPDATE OF TenantId ON SyncAlerts WHEN NEW.TenantId IS NOT OLD.TenantId
BEGIN SELECT RAISE(ABORT, 'A row cannot move to another tenant'); END;
CREATE TRIGGER trg_Tn_WebhookDestinations_Insert BEFORE INSERT ON WebhookDestinations
WHEN NEW.WorkspaceId IS NOT NULL AND EXISTS (SELECT 1 FROM Workspaces w WHERE w.Id = NEW.WorkspaceId AND w.TenantId IS NOT NEW.TenantId)
BEGIN SELECT RAISE(ABORT, 'A row must belong to the tenant of its workspace'); END;
CREATE TRIGGER trg_Tn_WebhookDestinations_Update BEFORE UPDATE OF TenantId ON WebhookDestinations WHEN NEW.TenantId IS NOT OLD.TenantId
BEGIN SELECT RAISE(ABORT, 'A row cannot move to another tenant'); END;
CREATE TRIGGER trg_Tn_Notifications_Insert BEFORE INSERT ON Notifications
WHEN NEW.WorkspaceId IS NOT NULL AND EXISTS (SELECT 1 FROM Workspaces w WHERE w.Id = NEW.WorkspaceId AND w.TenantId IS NOT NEW.TenantId)
BEGIN SELECT RAISE(ABORT, 'A row must belong to the tenant of its workspace'); END;
CREATE TRIGGER trg_Tn_Notifications_Update BEFORE UPDATE OF TenantId ON Notifications WHEN NEW.TenantId IS NOT OLD.TenantId
BEGIN SELECT RAISE(ABORT, 'A row cannot move to another tenant'); END;
CREATE TRIGGER trg_Tn_ImportJobs_Insert BEFORE INSERT ON ImportJobs
WHEN NEW.WorkspaceId IS NOT NULL AND EXISTS (SELECT 1 FROM Workspaces w WHERE w.Id = NEW.WorkspaceId AND w.TenantId IS NOT NEW.TenantId)
BEGIN SELECT RAISE(ABORT, 'A row must belong to the tenant of its workspace'); END;
CREATE TRIGGER trg_Tn_ImportJobs_Update BEFORE UPDATE OF TenantId ON ImportJobs WHEN NEW.TenantId IS NOT OLD.TenantId
BEGIN SELECT RAISE(ABORT, 'A row cannot move to another tenant'); END;
CREATE TRIGGER trg_Tn_ExportJobs_Insert BEFORE INSERT ON ExportJobs
WHEN NEW.WorkspaceId IS NOT NULL AND EXISTS (SELECT 1 FROM Workspaces w WHERE w.Id = NEW.WorkspaceId AND w.TenantId IS NOT NEW.TenantId)
BEGIN SELECT RAISE(ABORT, 'A row must belong to the tenant of its workspace'); END;
CREATE TRIGGER trg_Tn_ExportJobs_Update BEFORE UPDATE OF TenantId ON ExportJobs WHEN NEW.TenantId IS NOT OLD.TenantId
BEGIN SELECT RAISE(ABORT, 'A row cannot move to another tenant'); END;
CREATE TRIGGER trg_Tn_IcsTokens_Insert BEFORE INSERT ON IcsTokens
WHEN NEW.WorkspaceId IS NOT NULL AND EXISTS (SELECT 1 FROM Workspaces w WHERE w.Id = NEW.WorkspaceId AND w.TenantId IS NOT NEW.TenantId)
BEGIN SELECT RAISE(ABORT, 'A row must belong to the tenant of its workspace'); END;
CREATE TRIGGER trg_Tn_IcsTokens_Update BEFORE UPDATE OF TenantId ON IcsTokens WHEN NEW.TenantId IS NOT OLD.TenantId
BEGIN SELECT RAISE(ABORT, 'A row cannot move to another tenant'); END;
CREATE TRIGGER trg_Tn_ConnectorState_Insert BEFORE INSERT ON ConnectorState
WHEN NEW.WorkspaceId IS NOT NULL AND EXISTS (SELECT 1 FROM Workspaces w WHERE w.Id = NEW.WorkspaceId AND w.TenantId IS NOT NEW.TenantId)
BEGIN SELECT RAISE(ABORT, 'A row must belong to the tenant of its workspace'); END;
CREATE TRIGGER trg_Tn_ConnectorState_Update BEFORE UPDATE OF TenantId ON ConnectorState WHEN NEW.TenantId IS NOT OLD.TenantId
BEGIN SELECT RAISE(ABORT, 'A row cannot move to another tenant'); END;
CREATE TRIGGER trg_Tn_AuditEvents_Insert BEFORE INSERT ON AuditEvents
WHEN NEW.WorkspaceId IS NOT NULL AND EXISTS (SELECT 1 FROM Workspaces w WHERE w.Id = NEW.WorkspaceId AND w.TenantId IS NOT NEW.TenantId)
BEGIN SELECT RAISE(ABORT, 'A row must belong to the tenant of its workspace'); END;
CREATE TRIGGER trg_Tn_AuditEvents_Update BEFORE UPDATE OF TenantId ON AuditEvents WHEN NEW.TenantId IS NOT OLD.TenantId
BEGIN SELECT RAISE(ABORT, 'A row cannot move to another tenant'); END;
CREATE TRIGGER trg_Tn_ReleaseTypes_Insert BEFORE INSERT ON ReleaseTypes
WHEN NEW.WorkspaceId IS NOT NULL AND EXISTS (SELECT 1 FROM Workspaces w WHERE w.Id = NEW.WorkspaceId AND w.TenantId IS NOT NEW.TenantId)
BEGIN SELECT RAISE(ABORT, 'A row must belong to the tenant of its workspace'); END;
CREATE TRIGGER trg_Tn_ReleaseTypes_Update BEFORE UPDATE OF TenantId ON ReleaseTypes WHEN NEW.TenantId IS NOT OLD.TenantId
BEGIN SELECT RAISE(ABORT, 'A row cannot move to another tenant'); END;
CREATE TRIGGER trg_Tn_ReleaseVersions_Insert BEFORE INSERT ON ReleaseVersions
WHEN NEW.WorkspaceId IS NOT NULL AND EXISTS (SELECT 1 FROM Workspaces w WHERE w.Id = NEW.WorkspaceId AND w.TenantId IS NOT NEW.TenantId)
BEGIN SELECT RAISE(ABORT, 'A row must belong to the tenant of its workspace'); END;
CREATE TRIGGER trg_Tn_ReleaseVersions_Update BEFORE UPDATE OF TenantId ON ReleaseVersions WHEN NEW.TenantId IS NOT OLD.TenantId
BEGIN SELECT RAISE(ABORT, 'A row cannot move to another tenant'); END;
CREATE TRIGGER trg_Tn_Environments_Insert BEFORE INSERT ON Environments
WHEN NEW.WorkspaceId IS NOT NULL AND EXISTS (SELECT 1 FROM Workspaces w WHERE w.Id = NEW.WorkspaceId AND w.TenantId IS NOT NEW.TenantId)
BEGIN SELECT RAISE(ABORT, 'A row must belong to the tenant of its workspace'); END;
CREATE TRIGGER trg_Tn_Environments_Update BEFORE UPDATE OF TenantId ON Environments WHEN NEW.TenantId IS NOT OLD.TenantId
BEGIN SELECT RAISE(ABORT, 'A row cannot move to another tenant'); END;
CREATE TRIGGER trg_Tn_Clients_Insert BEFORE INSERT ON Clients
WHEN NEW.WorkspaceId IS NOT NULL AND EXISTS (SELECT 1 FROM Workspaces w WHERE w.Id = NEW.WorkspaceId AND w.TenantId IS NOT NEW.TenantId)
BEGIN SELECT RAISE(ABORT, 'A row must belong to the tenant of its workspace'); END;
CREATE TRIGGER trg_Tn_Clients_Update BEFORE UPDATE OF TenantId ON Clients WHEN NEW.TenantId IS NOT OLD.TenantId
BEGIN SELECT RAISE(ABORT, 'A row cannot move to another tenant'); END;
CREATE TRIGGER trg_Tn_ReleaseClientDates_Insert BEFORE INSERT ON ReleaseClientDates
WHEN NEW.WorkspaceId IS NOT NULL AND EXISTS (SELECT 1 FROM Workspaces w WHERE w.Id = NEW.WorkspaceId AND w.TenantId IS NOT NEW.TenantId)
BEGIN SELECT RAISE(ABORT, 'A row must belong to the tenant of its workspace'); END;
CREATE TRIGGER trg_Tn_ReleaseClientDates_Update BEFORE UPDATE OF TenantId ON ReleaseClientDates WHEN NEW.TenantId IS NOT OLD.TenantId
BEGIN SELECT RAISE(ABORT, 'A row cannot move to another tenant'); END;
CREATE TRIGGER trg_Tn_CatalogServices_Insert BEFORE INSERT ON CatalogServices
WHEN NEW.WorkspaceId IS NOT NULL AND EXISTS (SELECT 1 FROM Workspaces w WHERE w.Id = NEW.WorkspaceId AND w.TenantId IS NOT NEW.TenantId)
BEGIN SELECT RAISE(ABORT, 'A row must belong to the tenant of its workspace'); END;
CREATE TRIGGER trg_Tn_CatalogServices_Update BEFORE UPDATE OF TenantId ON CatalogServices WHEN NEW.TenantId IS NOT OLD.TenantId
BEGIN SELECT RAISE(ABORT, 'A row cannot move to another tenant'); END;
CREATE TRIGGER trg_Tn_IngestKeys_Insert BEFORE INSERT ON IngestKeys
WHEN NEW.WorkspaceId IS NOT NULL AND EXISTS (SELECT 1 FROM Workspaces w WHERE w.Id = NEW.WorkspaceId AND w.TenantId IS NOT NEW.TenantId)
BEGIN SELECT RAISE(ABORT, 'A row must belong to the tenant of its workspace'); END;
CREATE TRIGGER trg_Tn_IngestKeys_Update BEFORE UPDATE OF TenantId ON IngestKeys WHEN NEW.TenantId IS NOT OLD.TenantId
BEGIN SELECT RAISE(ABORT, 'A row cannot move to another tenant'); END;
CREATE TRIGGER trg_Tn_ApiTokens_Insert BEFORE INSERT ON ApiTokens
WHEN NEW.WorkspaceId IS NOT NULL AND EXISTS (SELECT 1 FROM Workspaces w WHERE w.Id = NEW.WorkspaceId AND w.TenantId IS NOT NEW.TenantId)
BEGIN SELECT RAISE(ABORT, 'A row must belong to the tenant of its workspace'); END;
CREATE TRIGGER trg_Tn_ApiTokens_Update BEFORE UPDATE OF TenantId ON ApiTokens WHEN NEW.TenantId IS NOT OLD.TenantId
BEGIN SELECT RAISE(ABORT, 'A row cannot move to another tenant'); END;
CREATE TRIGGER trg_Tn_IdempotencyKeys_Insert BEFORE INSERT ON IdempotencyKeys
WHEN NEW.WorkspaceId IS NOT NULL AND EXISTS (SELECT 1 FROM Workspaces w WHERE w.Id = NEW.WorkspaceId AND w.TenantId IS NOT NEW.TenantId)
BEGIN SELECT RAISE(ABORT, 'A row must belong to the tenant of its workspace'); END;
CREATE TRIGGER trg_Tn_IdempotencyKeys_Update BEFORE UPDATE OF TenantId ON IdempotencyKeys WHEN NEW.TenantId IS NOT OLD.TenantId
BEGIN SELECT RAISE(ABORT, 'A row cannot move to another tenant'); END;
CREATE TRIGGER trg_Tn_Deployments_Insert BEFORE INSERT ON Deployments
WHEN NEW.WorkspaceId IS NOT NULL AND EXISTS (SELECT 1 FROM Workspaces w WHERE w.Id = NEW.WorkspaceId AND w.TenantId IS NOT NEW.TenantId)
BEGIN SELECT RAISE(ABORT, 'A row must belong to the tenant of its workspace'); END;
CREATE TRIGGER trg_Tn_Deployments_Update BEFORE UPDATE OF TenantId ON Deployments WHEN NEW.TenantId IS NOT OLD.TenantId
BEGIN SELECT RAISE(ABORT, 'A row cannot move to another tenant'); END;
CREATE TRIGGER trg_Tn_MetricSamples_Insert BEFORE INSERT ON MetricSamples
WHEN NEW.WorkspaceId IS NOT NULL AND EXISTS (SELECT 1 FROM Workspaces w WHERE w.Id = NEW.WorkspaceId AND w.TenantId IS NOT NEW.TenantId)
BEGIN SELECT RAISE(ABORT, 'A row must belong to the tenant of its workspace'); END;
CREATE TRIGGER trg_Tn_MetricSamples_Update BEFORE UPDATE OF TenantId ON MetricSamples WHEN NEW.TenantId IS NOT OLD.TenantId
BEGIN SELECT RAISE(ABORT, 'A row cannot move to another tenant'); END;
CREATE TRIGGER trg_Tn_MetricRollups_Insert BEFORE INSERT ON MetricRollups
WHEN NEW.WorkspaceId IS NOT NULL AND EXISTS (SELECT 1 FROM Workspaces w WHERE w.Id = NEW.WorkspaceId AND w.TenantId IS NOT NEW.TenantId)
BEGIN SELECT RAISE(ABORT, 'A row must belong to the tenant of its workspace'); END;
CREATE TRIGGER trg_Tn_MetricRollups_Update BEFORE UPDATE OF TenantId ON MetricRollups WHEN NEW.TenantId IS NOT OLD.TenantId
BEGIN SELECT RAISE(ABORT, 'A row cannot move to another tenant'); END;
CREATE TRIGGER trg_Tn_ThresholdBreaches_Insert BEFORE INSERT ON ThresholdBreaches
WHEN NEW.WorkspaceId IS NOT NULL AND EXISTS (SELECT 1 FROM Workspaces w WHERE w.Id = NEW.WorkspaceId AND w.TenantId IS NOT NEW.TenantId)
BEGIN SELECT RAISE(ABORT, 'A row must belong to the tenant of its workspace'); END;
CREATE TRIGGER trg_Tn_ThresholdBreaches_Update BEFORE UPDATE OF TenantId ON ThresholdBreaches WHEN NEW.TenantId IS NOT OLD.TenantId
BEGIN SELECT RAISE(ABORT, 'A row cannot move to another tenant'); END;
CREATE TRIGGER trg_Tn_DeploymentControlActions_Insert BEFORE INSERT ON DeploymentControlActions
WHEN NEW.WorkspaceId IS NOT NULL AND EXISTS (SELECT 1 FROM Workspaces w WHERE w.Id = NEW.WorkspaceId AND w.TenantId IS NOT NEW.TenantId)
BEGIN SELECT RAISE(ABORT, 'A row must belong to the tenant of its workspace'); END;
CREATE TRIGGER trg_Tn_DeploymentControlActions_Update BEFORE UPDATE OF TenantId ON DeploymentControlActions WHEN NEW.TenantId IS NOT OLD.TenantId
BEGIN SELECT RAISE(ABORT, 'A row cannot move to another tenant'); END;
CREATE TRIGGER trg_Tn_ApprovalPolicies_Insert BEFORE INSERT ON ApprovalPolicies
WHEN NEW.WorkspaceId IS NOT NULL AND EXISTS (SELECT 1 FROM Workspaces w WHERE w.Id = NEW.WorkspaceId AND w.TenantId IS NOT NEW.TenantId)
BEGIN SELECT RAISE(ABORT, 'A row must belong to the tenant of its workspace'); END;
CREATE TRIGGER trg_Tn_ApprovalPolicies_Update BEFORE UPDATE OF TenantId ON ApprovalPolicies WHEN NEW.TenantId IS NOT OLD.TenantId
BEGIN SELECT RAISE(ABORT, 'A row cannot move to another tenant'); END;
CREATE TRIGGER trg_Tn_Approvals_Insert BEFORE INSERT ON Approvals
WHEN NEW.WorkspaceId IS NOT NULL AND EXISTS (SELECT 1 FROM Workspaces w WHERE w.Id = NEW.WorkspaceId AND w.TenantId IS NOT NEW.TenantId)
BEGIN SELECT RAISE(ABORT, 'A row must belong to the tenant of its workspace'); END;
CREATE TRIGGER trg_Tn_Approvals_Update BEFORE UPDATE OF TenantId ON Approvals WHEN NEW.TenantId IS NOT OLD.TenantId
BEGIN SELECT RAISE(ABORT, 'A row cannot move to another tenant'); END;
CREATE TRIGGER trg_Tn_WebhookSubscriptions_Insert BEFORE INSERT ON WebhookSubscriptions
WHEN NEW.WorkspaceId IS NOT NULL AND EXISTS (SELECT 1 FROM Workspaces w WHERE w.Id = NEW.WorkspaceId AND w.TenantId IS NOT NEW.TenantId)
BEGIN SELECT RAISE(ABORT, 'A row must belong to the tenant of its workspace'); END;
CREATE TRIGGER trg_Tn_WebhookSubscriptions_Update BEFORE UPDATE OF TenantId ON WebhookSubscriptions WHEN NEW.TenantId IS NOT OLD.TenantId
BEGIN SELECT RAISE(ABORT, 'A row cannot move to another tenant'); END;
CREATE TRIGGER trg_Tn_WebhookDeliveries_Insert BEFORE INSERT ON WebhookDeliveries
WHEN NEW.WorkspaceId IS NOT NULL AND EXISTS (SELECT 1 FROM Workspaces w WHERE w.Id = NEW.WorkspaceId AND w.TenantId IS NOT NEW.TenantId)
BEGIN SELECT RAISE(ABORT, 'A row must belong to the tenant of its workspace'); END;
CREATE TRIGGER trg_Tn_WebhookDeliveries_Update BEFORE UPDATE OF TenantId ON WebhookDeliveries WHEN NEW.TenantId IS NOT OLD.TenantId
BEGIN SELECT RAISE(ABORT, 'A row cannot move to another tenant'); END;
CREATE TRIGGER trg_Tn_WebhookDeliveryAttempts_Insert BEFORE INSERT ON WebhookDeliveryAttempts
WHEN NEW.WorkspaceId IS NOT NULL AND EXISTS (SELECT 1 FROM Workspaces w WHERE w.Id = NEW.WorkspaceId AND w.TenantId IS NOT NEW.TenantId)
BEGIN SELECT RAISE(ABORT, 'A row must belong to the tenant of its workspace'); END;
CREATE TRIGGER trg_Tn_WebhookDeliveryAttempts_Update BEFORE UPDATE OF TenantId ON WebhookDeliveryAttempts WHEN NEW.TenantId IS NOT OLD.TenantId
BEGIN SELECT RAISE(ABORT, 'A row cannot move to another tenant'); END;
CREATE TRIGGER trg_Tn_ChangeRequests_Insert BEFORE INSERT ON ChangeRequests
WHEN NEW.WorkspaceId IS NOT NULL AND EXISTS (SELECT 1 FROM Workspaces w WHERE w.Id = NEW.WorkspaceId AND w.TenantId IS NOT NEW.TenantId)
BEGIN SELECT RAISE(ABORT, 'A row must belong to the tenant of its workspace'); END;
CREATE TRIGGER trg_Tn_ChangeRequests_Update BEFORE UPDATE OF TenantId ON ChangeRequests WHEN NEW.TenantId IS NOT OLD.TenantId
BEGIN SELECT RAISE(ABORT, 'A row cannot move to another tenant'); END;
CREATE TRIGGER trg_Tn_CabMeetings_Insert BEFORE INSERT ON CabMeetings
WHEN NEW.WorkspaceId IS NOT NULL AND EXISTS (SELECT 1 FROM Workspaces w WHERE w.Id = NEW.WorkspaceId AND w.TenantId IS NOT NEW.TenantId)
BEGIN SELECT RAISE(ABORT, 'A row must belong to the tenant of its workspace'); END;
CREATE TRIGGER trg_Tn_CabMeetings_Update BEFORE UPDATE OF TenantId ON CabMeetings WHEN NEW.TenantId IS NOT OLD.TenantId
BEGIN SELECT RAISE(ABORT, 'A row cannot move to another tenant'); END;
CREATE TRIGGER trg_Tn_AiActions_Insert BEFORE INSERT ON AiActions
WHEN NEW.WorkspaceId IS NOT NULL AND EXISTS (SELECT 1 FROM Workspaces w WHERE w.Id = NEW.WorkspaceId AND w.TenantId IS NOT NEW.TenantId)
BEGIN SELECT RAISE(ABORT, 'A row must belong to the tenant of its workspace'); END;
CREATE TRIGGER trg_Tn_AiActions_Update BEFORE UPDATE OF TenantId ON AiActions WHEN NEW.TenantId IS NOT OLD.TenantId
BEGIN SELECT RAISE(ABORT, 'A row cannot move to another tenant'); END;
CREATE TRIGGER trg_Tn_AiWorkspaceSettings_Insert BEFORE INSERT ON AiWorkspaceSettings
WHEN NEW.WorkspaceId IS NOT NULL AND EXISTS (SELECT 1 FROM Workspaces w WHERE w.Id = NEW.WorkspaceId AND w.TenantId IS NOT NEW.TenantId)
BEGIN SELECT RAISE(ABORT, 'A row must belong to the tenant of its workspace'); END;
CREATE TRIGGER trg_Tn_AiWorkspaceSettings_Update BEFORE UPDATE OF TenantId ON AiWorkspaceSettings WHEN NEW.TenantId IS NOT OLD.TenantId
BEGIN SELECT RAISE(ABORT, 'A row cannot move to another tenant'); END;
CREATE TRIGGER trg_Tn_AiAllowancePeriods_Insert BEFORE INSERT ON AiAllowancePeriods
WHEN NEW.WorkspaceId IS NOT NULL AND EXISTS (SELECT 1 FROM Workspaces w WHERE w.Id = NEW.WorkspaceId AND w.TenantId IS NOT NEW.TenantId)
BEGIN SELECT RAISE(ABORT, 'A row must belong to the tenant of its workspace'); END;
CREATE TRIGGER trg_Tn_AiAllowancePeriods_Update BEFORE UPDATE OF TenantId ON AiAllowancePeriods WHEN NEW.TenantId IS NOT OLD.TenantId
BEGIN SELECT RAISE(ABORT, 'A row cannot move to another tenant'); END;
CREATE TRIGGER trg_Tn_AiUsageLedger_Insert BEFORE INSERT ON AiUsageLedger
WHEN NEW.WorkspaceId IS NOT NULL AND EXISTS (SELECT 1 FROM Workspaces w WHERE w.Id = NEW.WorkspaceId AND w.TenantId IS NOT NEW.TenantId)
BEGIN SELECT RAISE(ABORT, 'A row must belong to the tenant of its workspace'); END;
CREATE TRIGGER trg_Tn_AiUsageLedger_Update BEFORE UPDATE OF TenantId ON AiUsageLedger WHEN NEW.TenantId IS NOT OLD.TenantId
BEGIN SELECT RAISE(ABORT, 'A row cannot move to another tenant'); END;
CREATE TRIGGER trg_Tn_AiCreditPacks_Insert BEFORE INSERT ON AiCreditPacks
WHEN NEW.WorkspaceId IS NOT NULL AND EXISTS (SELECT 1 FROM Workspaces w WHERE w.Id = NEW.WorkspaceId AND w.TenantId IS NOT NEW.TenantId)
BEGIN SELECT RAISE(ABORT, 'A row must belong to the tenant of its workspace'); END;
CREATE TRIGGER trg_Tn_EmailOutbox_Insert BEFORE INSERT ON EmailOutbox
WHEN NEW.WorkspaceId IS NOT NULL AND EXISTS (SELECT 1 FROM Workspaces w WHERE w.Id = NEW.WorkspaceId AND w.TenantId IS NOT NEW.TenantId)
BEGIN SELECT RAISE(ABORT, 'A row must belong to the tenant of its workspace'); END;
CREATE TRIGGER trg_Tn_EmailOutbox_Update BEFORE UPDATE OF TenantId ON EmailOutbox WHEN NEW.TenantId IS NOT OLD.TenantId
BEGIN SELECT RAISE(ABORT, 'A row cannot move to another tenant'); END;
CREATE TRIGGER trg_Tn_EmailSuppressions_Insert BEFORE INSERT ON EmailSuppressions
WHEN NEW.WorkspaceId IS NOT NULL AND EXISTS (SELECT 1 FROM Workspaces w WHERE w.Id = NEW.WorkspaceId AND w.TenantId IS NOT NEW.TenantId)
BEGIN SELECT RAISE(ABORT, 'A row must belong to the tenant of its workspace'); END;
CREATE TRIGGER trg_Tn_EmailSuppressions_Update BEFORE UPDATE OF TenantId ON EmailSuppressions WHEN NEW.TenantId IS NOT OLD.TenantId
BEGIN SELECT RAISE(ABORT, 'A row cannot move to another tenant'); END;
CREATE TRIGGER trg_Tn_NotificationPreferences_Insert BEFORE INSERT ON NotificationPreferences
WHEN NEW.WorkspaceId IS NOT NULL AND EXISTS (SELECT 1 FROM Workspaces w WHERE w.Id = NEW.WorkspaceId AND w.TenantId IS NOT NEW.TenantId)
BEGIN SELECT RAISE(ABORT, 'A row must belong to the tenant of its workspace'); END;
CREATE TRIGGER trg_Tn_NotificationPreferences_Update BEFORE UPDATE OF TenantId ON NotificationPreferences WHEN NEW.TenantId IS NOT OLD.TenantId
BEGIN SELECT RAISE(ABORT, 'A row cannot move to another tenant'); END;
CREATE TRIGGER trg_Tn_CabMeetingSeries_Insert BEFORE INSERT ON CabMeetingSeries
WHEN NEW.WorkspaceId IS NOT NULL AND EXISTS (SELECT 1 FROM Workspaces w WHERE w.Id = NEW.WorkspaceId AND w.TenantId IS NOT NEW.TenantId)
BEGIN SELECT RAISE(ABORT, 'A row must belong to the tenant of its workspace'); END;
CREATE TRIGGER trg_Tn_CabMeetingSeries_Update BEFORE UPDATE OF TenantId ON CabMeetingSeries WHEN NEW.TenantId IS NOT OLD.TenantId
BEGIN SELECT RAISE(ABORT, 'A row cannot move to another tenant'); END;
CREATE TRIGGER trg_Tn_InboundWebhookEndpoints_Insert BEFORE INSERT ON InboundWebhookEndpoints
WHEN NEW.WorkspaceId IS NOT NULL AND EXISTS (SELECT 1 FROM Workspaces w WHERE w.Id = NEW.WorkspaceId AND w.TenantId IS NOT NEW.TenantId)
BEGIN SELECT RAISE(ABORT, 'A row must belong to the tenant of its workspace'); END;
CREATE TRIGGER trg_Tn_InboundWebhookEndpoints_Update BEFORE UPDATE OF TenantId ON InboundWebhookEndpoints WHEN NEW.TenantId IS NOT OLD.TenantId
BEGIN SELECT RAISE(ABORT, 'A row cannot move to another tenant'); END;
CREATE TRIGGER trg_Tn_InboundWebhookDeliveries_Insert BEFORE INSERT ON InboundWebhookDeliveries
WHEN NEW.WorkspaceId IS NOT NULL AND EXISTS (SELECT 1 FROM Workspaces w WHERE w.Id = NEW.WorkspaceId AND w.TenantId IS NOT NEW.TenantId)
BEGIN SELECT RAISE(ABORT, 'A row must belong to the tenant of its workspace'); END;
CREATE TRIGGER trg_Tn_InboundWebhookDeliveries_Update BEFORE UPDATE OF TenantId ON InboundWebhookDeliveries WHEN NEW.TenantId IS NOT OLD.TenantId
BEGIN SELECT RAISE(ABORT, 'A row cannot move to another tenant'); END;
CREATE TRIGGER trg_Tn_JiraWritebackSettings_Insert BEFORE INSERT ON JiraWritebackSettings
WHEN NEW.WorkspaceId IS NOT NULL AND EXISTS (SELECT 1 FROM Workspaces w WHERE w.Id = NEW.WorkspaceId AND w.TenantId IS NOT NEW.TenantId)
BEGIN SELECT RAISE(ABORT, 'A row must belong to the tenant of its workspace'); END;
CREATE TRIGGER trg_Tn_JiraWritebackSettings_Update BEFORE UPDATE OF TenantId ON JiraWritebackSettings WHEN NEW.TenantId IS NOT OLD.TenantId
BEGIN SELECT RAISE(ABORT, 'A row cannot move to another tenant'); END;
CREATE TRIGGER trg_Tn_JiraWritebacks_Insert BEFORE INSERT ON JiraWritebacks
WHEN NEW.WorkspaceId IS NOT NULL AND EXISTS (SELECT 1 FROM Workspaces w WHERE w.Id = NEW.WorkspaceId AND w.TenantId IS NOT NEW.TenantId)
BEGIN SELECT RAISE(ABORT, 'A row must belong to the tenant of its workspace'); END;
CREATE TRIGGER trg_Tn_JiraWritebacks_Update BEFORE UPDATE OF TenantId ON JiraWritebacks WHEN NEW.TenantId IS NOT OLD.TenantId
BEGIN SELECT RAISE(ABORT, 'A row cannot move to another tenant'); END;
CREATE TRIGGER trg_Tn_ExecDigestSettings_Insert BEFORE INSERT ON ExecDigestSettings
WHEN NEW.WorkspaceId IS NOT NULL AND EXISTS (SELECT 1 FROM Workspaces w WHERE w.Id = NEW.WorkspaceId AND w.TenantId IS NOT NEW.TenantId)
BEGIN SELECT RAISE(ABORT, 'A row must belong to the tenant of its workspace'); END;
CREATE TRIGGER trg_Tn_ExecDigestSettings_Update BEFORE UPDATE OF TenantId ON ExecDigestSettings WHEN NEW.TenantId IS NOT OLD.TenantId
BEGIN SELECT RAISE(ABORT, 'A row cannot move to another tenant'); END;
CREATE TRIGGER trg_Tn_ExecDigestRecipients_Insert BEFORE INSERT ON ExecDigestRecipients
WHEN NEW.WorkspaceId IS NOT NULL AND EXISTS (SELECT 1 FROM Workspaces w WHERE w.Id = NEW.WorkspaceId AND w.TenantId IS NOT NEW.TenantId)
BEGIN SELECT RAISE(ABORT, 'A row must belong to the tenant of its workspace'); END;
CREATE TRIGGER trg_Tn_ExecDigestRecipients_Update BEFORE UPDATE OF TenantId ON ExecDigestRecipients WHEN NEW.TenantId IS NOT OLD.TenantId
BEGIN SELECT RAISE(ABORT, 'A row cannot move to another tenant'); END;
CREATE TRIGGER trg_Tn_ExecDigestSends_Insert BEFORE INSERT ON ExecDigestSends
WHEN NEW.WorkspaceId IS NOT NULL AND EXISTS (SELECT 1 FROM Workspaces w WHERE w.Id = NEW.WorkspaceId AND w.TenantId IS NOT NEW.TenantId)
BEGIN SELECT RAISE(ABORT, 'A row must belong to the tenant of its workspace'); END;
CREATE TRIGGER trg_Tn_ExecDigestSends_Update BEFORE UPDATE OF TenantId ON ExecDigestSends WHEN NEW.TenantId IS NOT OLD.TenantId
BEGIN SELECT RAISE(ABORT, 'A row cannot move to another tenant'); END;
CREATE TRIGGER trg_Tn_ScheduledReports_Insert BEFORE INSERT ON ScheduledReports
WHEN NEW.WorkspaceId IS NOT NULL AND EXISTS (SELECT 1 FROM Workspaces w WHERE w.Id = NEW.WorkspaceId AND w.TenantId IS NOT NEW.TenantId)
BEGIN SELECT RAISE(ABORT, 'A row must belong to the tenant of its workspace'); END;
CREATE TRIGGER trg_Tn_ScheduledReports_Update BEFORE UPDATE OF TenantId ON ScheduledReports WHEN NEW.TenantId IS NOT OLD.TenantId
BEGIN SELECT RAISE(ABORT, 'A row cannot move to another tenant'); END;
CREATE TRIGGER trg_Tn_ScheduledReportRecipients_Insert BEFORE INSERT ON ScheduledReportRecipients
WHEN NEW.WorkspaceId IS NOT NULL AND EXISTS (SELECT 1 FROM Workspaces w WHERE w.Id = NEW.WorkspaceId AND w.TenantId IS NOT NEW.TenantId)
BEGIN SELECT RAISE(ABORT, 'A row must belong to the tenant of its workspace'); END;
CREATE TRIGGER trg_Tn_ScheduledReportRecipients_Update BEFORE UPDATE OF TenantId ON ScheduledReportRecipients WHEN NEW.TenantId IS NOT OLD.TenantId
BEGIN SELECT RAISE(ABORT, 'A row cannot move to another tenant'); END;
CREATE TRIGGER trg_Tn_ScheduledReportSends_Insert BEFORE INSERT ON ScheduledReportSends
WHEN NEW.WorkspaceId IS NOT NULL AND EXISTS (SELECT 1 FROM Workspaces w WHERE w.Id = NEW.WorkspaceId AND w.TenantId IS NOT NEW.TenantId)
BEGIN SELECT RAISE(ABORT, 'A row must belong to the tenant of its workspace'); END;
CREATE TRIGGER trg_Tn_ScheduledReportSends_Update BEFORE UPDATE OF TenantId ON ScheduledReportSends WHEN NEW.TenantId IS NOT OLD.TenantId
BEGIN SELECT RAISE(ABORT, 'A row cannot move to another tenant'); END;
CREATE TRIGGER trg_Tn_ServiceNowWritebackSettings_Insert BEFORE INSERT ON ServiceNowWritebackSettings
WHEN NEW.WorkspaceId IS NOT NULL AND EXISTS (SELECT 1 FROM Workspaces w WHERE w.Id = NEW.WorkspaceId AND w.TenantId IS NOT NEW.TenantId)
BEGIN SELECT RAISE(ABORT, 'A row must belong to the tenant of its workspace'); END;
CREATE TRIGGER trg_Tn_ServiceNowWritebackSettings_Update BEFORE UPDATE OF TenantId ON ServiceNowWritebackSettings WHEN NEW.TenantId IS NOT OLD.TenantId
BEGIN SELECT RAISE(ABORT, 'A row cannot move to another tenant'); END;
CREATE TRIGGER trg_Tn_ServiceNowChanges_Insert BEFORE INSERT ON ServiceNowChanges
WHEN NEW.WorkspaceId IS NOT NULL AND EXISTS (SELECT 1 FROM Workspaces w WHERE w.Id = NEW.WorkspaceId AND w.TenantId IS NOT NEW.TenantId)
BEGIN SELECT RAISE(ABORT, 'A row must belong to the tenant of its workspace'); END;
CREATE TRIGGER trg_Tn_ServiceNowChanges_Update BEFORE UPDATE OF TenantId ON ServiceNowChanges WHEN NEW.TenantId IS NOT OLD.TenantId
BEGIN SELECT RAISE(ABORT, 'A row cannot move to another tenant'); END;
CREATE TRIGGER trg_Tn_ServiceNowCabObservations_Insert BEFORE INSERT ON ServiceNowCabObservations
WHEN NEW.WorkspaceId IS NOT NULL AND EXISTS (SELECT 1 FROM Workspaces w WHERE w.Id = NEW.WorkspaceId AND w.TenantId IS NOT NEW.TenantId)
BEGIN SELECT RAISE(ABORT, 'A row must belong to the tenant of its workspace'); END;
CREATE TRIGGER trg_Tn_GitHubInstallations_Insert BEFORE INSERT ON GitHubInstallations
WHEN NEW.WorkspaceId IS NOT NULL AND EXISTS (SELECT 1 FROM Workspaces w WHERE w.Id = NEW.WorkspaceId AND w.TenantId IS NOT NEW.TenantId)
BEGIN SELECT RAISE(ABORT, 'A row must belong to the tenant of its workspace'); END;
CREATE TRIGGER trg_Tn_GitHubInstallations_Update BEFORE UPDATE OF TenantId ON GitHubInstallations WHEN NEW.TenantId IS NOT OLD.TenantId
BEGIN SELECT RAISE(ABORT, 'A row cannot move to another tenant'); END;
CREATE TRIGGER trg_Tn_GitHubRepositories_Insert BEFORE INSERT ON GitHubRepositories
WHEN NEW.WorkspaceId IS NOT NULL AND EXISTS (SELECT 1 FROM Workspaces w WHERE w.Id = NEW.WorkspaceId AND w.TenantId IS NOT NEW.TenantId)
BEGIN SELECT RAISE(ABORT, 'A row must belong to the tenant of its workspace'); END;
CREATE TRIGGER trg_Tn_GitHubRepositories_Update BEFORE UPDATE OF TenantId ON GitHubRepositories WHEN NEW.TenantId IS NOT OLD.TenantId
BEGIN SELECT RAISE(ABORT, 'A row cannot move to another tenant'); END;
CREATE TRIGGER trg_Tn_GitHubPullRequests_Insert BEFORE INSERT ON GitHubPullRequests
WHEN NEW.WorkspaceId IS NOT NULL AND EXISTS (SELECT 1 FROM Workspaces w WHERE w.Id = NEW.WorkspaceId AND w.TenantId IS NOT NEW.TenantId)
BEGIN SELECT RAISE(ABORT, 'A row must belong to the tenant of its workspace'); END;
CREATE TRIGGER trg_Tn_GitHubPullRequests_Update BEFORE UPDATE OF TenantId ON GitHubPullRequests WHEN NEW.TenantId IS NOT OLD.TenantId
BEGIN SELECT RAISE(ABORT, 'A row cannot move to another tenant'); END;
CREATE TRIGGER trg_Tn_GitHubTags_Insert BEFORE INSERT ON GitHubTags
WHEN NEW.WorkspaceId IS NOT NULL AND EXISTS (SELECT 1 FROM Workspaces w WHERE w.Id = NEW.WorkspaceId AND w.TenantId IS NOT NEW.TenantId)
BEGIN SELECT RAISE(ABORT, 'A row must belong to the tenant of its workspace'); END;
CREATE TRIGGER trg_Tn_GitHubTags_Update BEFORE UPDATE OF TenantId ON GitHubTags WHEN NEW.TenantId IS NOT OLD.TenantId
BEGIN SELECT RAISE(ABORT, 'A row cannot move to another tenant'); END;
CREATE TRIGGER trg_Tn_GitHubManifests_Insert BEFORE INSERT ON GitHubManifests
WHEN NEW.WorkspaceId IS NOT NULL AND EXISTS (SELECT 1 FROM Workspaces w WHERE w.Id = NEW.WorkspaceId AND w.TenantId IS NOT NEW.TenantId)
BEGIN SELECT RAISE(ABORT, 'A row must belong to the tenant of its workspace'); END;
CREATE TRIGGER trg_Tn_GitHubManifestItems_Insert BEFORE INSERT ON GitHubManifestItems
WHEN NEW.WorkspaceId IS NOT NULL AND EXISTS (SELECT 1 FROM Workspaces w WHERE w.Id = NEW.WorkspaceId AND w.TenantId IS NOT NEW.TenantId)
BEGIN SELECT RAISE(ABORT, 'A row must belong to the tenant of its workspace'); END;
CREATE TRIGGER trg_Tn_Workspaces_Update BEFORE UPDATE OF TenantId ON Workspaces WHEN NEW.TenantId IS NOT OLD.TenantId
BEGIN SELECT RAISE(ABORT, 'A workspace cannot move to another tenant'); END;
CREATE TRIGGER trg_Tn_Users_Update BEFORE UPDATE OF TenantId ON Users WHEN NEW.TenantId IS NOT OLD.TenantId
BEGIN SELECT RAISE(ABORT, 'A person cannot move to another tenant'); END;
CREATE TRIGGER trg_Tn_WorkspaceMembers_UserInsert BEFORE INSERT ON WorkspaceMembers
WHEN EXISTS (SELECT 1 FROM Users u WHERE u.Id = NEW.UserId AND u.TenantId IS NOT NEW.TenantId)
BEGIN SELECT RAISE(ABORT, 'A person can only be a member of workspaces of their own tenant'); END;
CREATE TRIGGER trg_Tn_WorkspaceMembers_UserUpdate BEFORE UPDATE OF UserId ON WorkspaceMembers
WHEN EXISTS (SELECT 1 FROM Users u WHERE u.Id = NEW.UserId AND u.TenantId IS NOT NEW.TenantId)
BEGIN SELECT RAISE(ABORT, 'A person can only be a member of workspaces of their own tenant'); END;
CREATE TRIGGER trg_Tn_Tenants_DefaultKept BEFORE DELETE ON Tenants WHEN OLD.Id = 'default'
BEGIN SELECT RAISE(ABORT, 'The default tenant cannot be deleted'); END;
CREATE TRIGGER trg_Tn_Tenants_IdFixed BEFORE UPDATE OF Id ON Tenants WHEN NEW.Id IS NOT OLD.Id
BEGIN SELECT RAISE(ABORT, 'A tenant id never changes'); END;
-- <<< UPGRADE 028 TRIGGERS <<<

-- >>> UPGRADE 029 (REOS-200): per-tenant SSO and SCIM. TRIGGERS, in file order (SQLite fires same-event triggers newest-first, so the rule written last is the one reported first). >>>
-- A row of these tables never changes tenant, and each is of the tenant of the row it points at: an identity of tenant A can never be bound to, listed in or provisioned into tenant B.
CREATE TRIGGER trg_Sso_Idp_TenantFixed BEFORE UPDATE OF TenantId ON TenantIdentityProviders WHEN NEW.TenantId IS NOT OLD.TenantId
BEGIN SELECT RAISE(ABORT, 'A row cannot move to another tenant'); END;
CREATE TRIGGER trg_Sso_IdpCert_TenantFixed BEFORE UPDATE OF TenantId ON TenantIdpCertificates WHEN NEW.TenantId IS NOT OLD.TenantId
BEGIN SELECT RAISE(ABORT, 'A row cannot move to another tenant'); END;
CREATE TRIGGER trg_Sso_Mapping_TenantFixed BEFORE UPDATE OF TenantId ON TenantGroupRoleMappings WHEN NEW.TenantId IS NOT OLD.TenantId
BEGIN SELECT RAISE(ABORT, 'A row cannot move to another tenant'); END;
CREATE TRIGGER trg_Scim_Token_TenantFixed BEFORE UPDATE OF TenantId ON ScimTokens WHEN NEW.TenantId IS NOT OLD.TenantId
BEGIN SELECT RAISE(ABORT, 'A row cannot move to another tenant'); END;
CREATE TRIGGER trg_Scim_User_TenantFixed BEFORE UPDATE OF TenantId ON ScimUsers WHEN NEW.TenantId IS NOT OLD.TenantId
BEGIN SELECT RAISE(ABORT, 'A row cannot move to another tenant'); END;
CREATE TRIGGER trg_Scim_Group_TenantFixed BEFORE UPDATE OF TenantId ON ScimGroups WHEN NEW.TenantId IS NOT OLD.TenantId
BEGIN SELECT RAISE(ABORT, 'A row cannot move to another tenant'); END;
CREATE TRIGGER trg_Scim_Member_TenantFixed BEFORE UPDATE OF TenantId ON ScimGroupMembers WHEN NEW.TenantId IS NOT OLD.TenantId
BEGIN SELECT RAISE(ABORT, 'A row cannot move to another tenant'); END;
CREATE TRIGGER trg_Sso_IdpCert_ProviderTenant BEFORE INSERT ON TenantIdpCertificates
WHEN NOT EXISTS (SELECT 1 FROM TenantIdentityProviders p WHERE p.Id = NEW.ProviderId AND p.TenantId = NEW.TenantId)
BEGIN SELECT RAISE(ABORT, 'A certificate belongs to the tenant of its identity provider'); END;
CREATE TRIGGER trg_Sso_Idp_WorkspaceTenantInsert BEFORE INSERT ON TenantIdentityProviders
WHEN NEW.DefaultWorkspaceId IS NOT NULL AND NOT EXISTS (SELECT 1 FROM Workspaces w WHERE w.Id = NEW.DefaultWorkspaceId AND w.TenantId = NEW.TenantId)
BEGIN SELECT RAISE(ABORT, 'The workspace people join by sign-in must be a workspace of the tenant'); END;
CREATE TRIGGER trg_Sso_Idp_WorkspaceTenantUpdate BEFORE UPDATE OF DefaultWorkspaceId ON TenantIdentityProviders
WHEN NEW.DefaultWorkspaceId IS NOT NULL AND NOT EXISTS (SELECT 1 FROM Workspaces w WHERE w.Id = NEW.DefaultWorkspaceId AND w.TenantId = NEW.TenantId)
BEGIN SELECT RAISE(ABORT, 'The workspace people join by sign-in must be a workspace of the tenant'); END;
CREATE TRIGGER trg_Sso_Idp_SamlNeedsCertInsert BEFORE INSERT ON TenantIdentityProviders
WHEN NEW.Protocol = 'Saml' AND NEW.Status = 'Active'
BEGIN SELECT RAISE(ABORT, 'A SAML connection cannot be active without a trusted signing certificate'); END;
CREATE TRIGGER trg_Sso_Idp_SamlNeedsCertUpdate BEFORE UPDATE OF Status, Protocol ON TenantIdentityProviders
WHEN NEW.Protocol = 'Saml' AND NEW.Status = 'Active' AND NOT EXISTS (SELECT 1 FROM TenantIdpCertificates c WHERE c.ProviderId = NEW.Id AND c.Status = 'Active')
BEGIN SELECT RAISE(ABORT, 'A SAML connection cannot be active without a trusted signing certificate'); END;
CREATE TRIGGER trg_Sso_IdpCert_KeepOneActive BEFORE UPDATE OF Status ON TenantIdpCertificates
WHEN NEW.Status = 'Retired' AND OLD.Status = 'Active'
 AND EXISTS (SELECT 1 FROM TenantIdentityProviders p WHERE p.Id = NEW.ProviderId AND p.Protocol = 'Saml' AND p.Status = 'Active')
 AND NOT EXISTS (SELECT 1 FROM TenantIdpCertificates c WHERE c.ProviderId = NEW.ProviderId AND c.Status = 'Active' AND c.Id <> NEW.Id)
BEGIN SELECT RAISE(ABORT, 'The last trusted certificate of an active SAML connection cannot be retired: add the new one first'); END;
CREATE TRIGGER trg_Scim_User_TenantOfUser BEFORE INSERT ON ScimUsers
WHEN NOT EXISTS (SELECT 1 FROM Users u WHERE u.Id = NEW.UserId AND u.TenantId = NEW.TenantId)
BEGIN SELECT RAISE(ABORT, 'A provisioned person belongs to the tenant of the provisioning'); END;
CREATE TRIGGER trg_Scim_Member_Tenant BEFORE INSERT ON ScimGroupMembers
WHEN NOT EXISTS (SELECT 1 FROM ScimGroups g WHERE g.Id = NEW.GroupId AND g.TenantId = NEW.TenantId)
  OR NOT EXISTS (SELECT 1 FROM Users u WHERE u.Id = NEW.UserId AND u.TenantId = NEW.TenantId)
BEGIN SELECT RAISE(ABORT, 'A group and its members belong to one tenant'); END;
CREATE TRIGGER trg_Sso_Identity_TenantInsert BEFORE INSERT ON Users
WHEN NEW.IdpIssuer IS NOT NULL AND EXISTS (SELECT 1 FROM TenantIdentityProviders p WHERE p.Issuer = NEW.IdpIssuer AND p.TenantId <> NEW.TenantId)
BEGIN SELECT RAISE(ABORT, 'An identity of one tenant cannot be bound to an account of another tenant'); END;
CREATE TRIGGER trg_Sso_Identity_TenantUpdate BEFORE UPDATE OF IdpIssuer ON Users
WHEN NEW.IdpIssuer IS NOT NULL AND EXISTS (SELECT 1 FROM TenantIdentityProviders p WHERE p.Issuer = NEW.IdpIssuer AND p.TenantId <> NEW.TenantId)
BEGIN SELECT RAISE(ABORT, 'An identity of one tenant cannot be bound to an account of another tenant'); END;
-- <<< UPGRADE 029 TRIGGERS <<<

-- >>> UPGRADE 030 (REOS-202): per-tenant secrets. TRIGGERS, in file order (SQLite fires same-event triggers newest-first, so the tenant rules at the end fire before the secret rules above them). >>>
-- A key's identity never changes, a destroyed key is final, a key row is never deleted, an active key holds a wrapped key, the access log is append-only, and TenantId must exist and never change.
CREATE TRIGGER trg_Secrets_KeyIsKept BEFORE DELETE ON TenantKeys
BEGIN SELECT RAISE(ABORT, 'A tenant key is never deleted: retire or destroy it'); END;
CREATE TRIGGER trg_Secrets_KeyIdentityIsFixed BEFORE UPDATE OF TenantId, KeyVersion, ProviderKind, CreatedAt ON TenantKeys
WHEN NEW.TenantId IS NOT OLD.TenantId OR NEW.KeyVersion IS NOT OLD.KeyVersion OR NEW.ProviderKind IS NOT OLD.ProviderKind OR NEW.CreatedAt IS NOT OLD.CreatedAt
BEGIN SELECT RAISE(ABORT, 'A tenant key keeps its tenant, version, provider and creation time'); END;
CREATE TRIGGER trg_Secrets_ActiveKeyNeedsWrapOnInsert BEFORE INSERT ON TenantKeys WHEN NEW.Status = 'Active' AND length(NEW.WrappedDataKey) = 0
BEGIN SELECT RAISE(ABORT, 'An active tenant key needs a wrapped data key'); END;
CREATE TRIGGER trg_Secrets_ActiveKeyNeedsWrapOnUpdate BEFORE UPDATE OF Status, WrappedDataKey ON TenantKeys WHEN NEW.Status = 'Active' AND length(NEW.WrappedDataKey) = 0
BEGIN SELECT RAISE(ABORT, 'An active tenant key needs a wrapped data key'); END;
CREATE TRIGGER trg_Secrets_KeyDestroyedIsFinal BEFORE UPDATE ON TenantKeys WHEN OLD.Status = 'Destroyed'
BEGIN SELECT RAISE(ABORT, 'A destroyed tenant key is final and never changes'); END;
CREATE TRIGGER trg_Secrets_AccessLogNoUpdate BEFORE UPDATE ON SecretAccessLog
BEGIN SELECT RAISE(ABORT, 'SecretAccessLog is append-only'); END;
CREATE TRIGGER trg_Secrets_AccessLogNoDelete BEFORE DELETE ON SecretAccessLog
BEGIN SELECT RAISE(ABORT, 'SecretAccessLog is append-only'); END;
CREATE TRIGGER trg_Tn_TenantKeys_TenantExists BEFORE INSERT ON TenantKeys
WHEN NOT EXISTS (SELECT 1 FROM Tenants t WHERE t.Id = NEW.TenantId)
BEGIN SELECT RAISE(ABORT, 'A row must belong to an existing tenant'); END;
CREATE TRIGGER trg_Tn_TenantKeys_Update BEFORE UPDATE OF TenantId ON TenantKeys WHEN NEW.TenantId IS NOT OLD.TenantId
BEGIN SELECT RAISE(ABORT, 'A row cannot move to another tenant'); END;
CREATE TRIGGER trg_Tn_SecretAccessLog_TenantExists BEFORE INSERT ON SecretAccessLog
WHEN NOT EXISTS (SELECT 1 FROM Tenants t WHERE t.Id = NEW.TenantId)
BEGIN SELECT RAISE(ABORT, 'A row must belong to an existing tenant'); END;
CREATE TRIGGER trg_Tn_SecretAccessLog_KeyTenant BEFORE INSERT ON SecretAccessLog
WHEN NEW.KeyId IS NOT NULL AND EXISTS (SELECT 1 FROM TenantKeys k WHERE k.Id = NEW.KeyId AND k.TenantId IS NOT NEW.TenantId)
BEGIN SELECT RAISE(ABORT, 'A log row cannot name the key of another tenant'); END;
CREATE TRIGGER trg_Tn_SecretAccessLog_Insert BEFORE INSERT ON SecretAccessLog
WHEN NEW.WorkspaceId IS NOT NULL AND EXISTS (SELECT 1 FROM Workspaces w WHERE w.Id = NEW.WorkspaceId AND w.TenantId IS NOT NEW.TenantId)
BEGIN SELECT RAISE(ABORT, 'A row must belong to the tenant of its workspace'); END;
-- <<< UPGRADE 030 TRIGGERS <<<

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

-- >>> UPGRADE 034 (REOS-171): GitHub deployment protection rule. TRIGGERS, in file order (SQLite fires same-event triggers newest-first, so the rule written last is the one reported first). >>>
--   1  Nothing moves workspace    2  A rule and a decision belong to their App's workspace, a rule's repository and a decision's release to the same workspace
--   3  The App of a connection never changes and a Revoked App is final    4  A rule needs a live App and an Active repository, its identity is fixed and a Removed rule is final
--   5  A decision is recorded only for an Active App, its identity is fixed, a final decision never changes, an approval needs the gate Certified (or Waived) NOW, and a decision is never deleted    6  Tenant rules last, so they are reported first
CREATE TRIGGER trg_Ws_GitHubProtectionApps_Update BEFORE UPDATE OF WorkspaceId ON GitHubProtectionApps WHEN NEW.WorkspaceId IS NOT OLD.WorkspaceId
BEGIN SELECT RAISE(ABORT, 'A row cannot move to another workspace'); END;
CREATE TRIGGER trg_Ws_GitHubProtectionRules_Insert BEFORE INSERT ON GitHubProtectionRules
BEGIN
    SELECT RAISE(ABORT, 'The protection App belongs to another workspace')
     WHERE EXISTS (SELECT 1 FROM GitHubProtectionApps a WHERE a.Id = NEW.AppRowId AND a.WorkspaceId IS NOT NEW.WorkspaceId);
    SELECT RAISE(ABORT, 'The repository belongs to another workspace')
     WHERE EXISTS (SELECT 1 FROM GitHubRepositories r WHERE r.Id = NEW.RepositoryId AND r.WorkspaceId IS NOT NEW.WorkspaceId);
END;
CREATE TRIGGER trg_Ws_GitHubProtectionRules_Update BEFORE UPDATE OF WorkspaceId, AppRowId, RepositoryId ON GitHubProtectionRules WHEN NEW.WorkspaceId IS NOT OLD.WorkspaceId OR NEW.AppRowId IS NOT OLD.AppRowId OR NEW.RepositoryId IS NOT OLD.RepositoryId
BEGIN SELECT RAISE(ABORT, 'A row cannot move to another workspace'); END;
CREATE TRIGGER trg_Ws_GitHubProtectionDecisions_Insert BEFORE INSERT ON GitHubProtectionDecisions
BEGIN
    SELECT RAISE(ABORT, 'The protection App belongs to another workspace')
     WHERE EXISTS (SELECT 1 FROM GitHubProtectionApps a WHERE a.Id = NEW.AppRowId AND a.WorkspaceId IS NOT NEW.WorkspaceId);
    SELECT RAISE(ABORT, 'The release belongs to another workspace')
     WHERE NEW.ReleaseTrainId IS NOT NULL AND EXISTS (SELECT 1 FROM ReleaseTrains t WHERE t.Id = NEW.ReleaseTrainId AND t.WorkspaceId IS NOT NEW.WorkspaceId);
END;
CREATE TRIGGER trg_Ws_GitHubProtectionDecisions_Update BEFORE UPDATE OF WorkspaceId, AppRowId ON GitHubProtectionDecisions WHEN NEW.WorkspaceId IS NOT OLD.WorkspaceId OR NEW.AppRowId IS NOT OLD.AppRowId
BEGIN SELECT RAISE(ABORT, 'A row cannot move to another workspace'); END;
CREATE TRIGGER trg_GitHubProtection_AppIsFixed BEFORE UPDATE OF AppId ON GitHubProtectionApps WHEN NEW.AppId <> OLD.AppId
BEGIN SELECT RAISE(ABORT, 'A protection App connection keeps its GitHub App: connect the other one as a new connection'); END;
CREATE TRIGGER trg_GitHubProtection_AppRevokedIsFinal BEFORE UPDATE OF Status ON GitHubProtectionApps WHEN OLD.Status = 'Revoked' AND NEW.Status <> 'Revoked'
BEGIN SELECT RAISE(ABORT, 'A revoked protection App is final: connect again as a new connection'); END;
CREATE TRIGGER trg_GitHubProtection_RuleNeedsLiveApp BEFORE INSERT ON GitHubProtectionRules
BEGIN
    SELECT RAISE(ABORT, 'A protection rule needs a protection App that is not revoked')
     WHERE EXISTS (SELECT 1 FROM GitHubProtectionApps a WHERE a.Id = NEW.AppRowId AND a.Status = 'Revoked');
    SELECT RAISE(ABORT, 'A protection rule needs a repository that is linked')
     WHERE EXISTS (SELECT 1 FROM GitHubRepositories r WHERE r.Id = NEW.RepositoryId AND r.Status <> 'Active');
END;
CREATE TRIGGER trg_GitHubProtection_RuleIdentityIsFixed BEFORE UPDATE OF EnvironmentName, CreatedAt ON GitHubProtectionRules
WHEN NEW.EnvironmentName <> OLD.EnvironmentName OR NEW.CreatedAt <> OLD.CreatedAt
BEGIN SELECT RAISE(ABORT, 'A protection rule keeps its environment: remove it and add another'); END;
CREATE TRIGGER trg_GitHubProtection_RuleRemovedIsFinal BEFORE UPDATE OF Status ON GitHubProtectionRules WHEN OLD.Status = 'Removed' AND NEW.Status <> 'Removed'
BEGIN SELECT RAISE(ABORT, 'A removed protection rule is final: add the rule again as a new rule'); END;
CREATE TRIGGER trg_GitHubProtection_DecisionNeedsActiveApp BEFORE INSERT ON GitHubProtectionDecisions
BEGIN
    SELECT RAISE(ABORT, 'A protection App that is not active decides nothing')
     WHERE EXISTS (SELECT 1 FROM GitHubProtectionApps a WHERE a.Id = NEW.AppRowId AND a.Status <> 'Active');
END;
CREATE TRIGGER trg_GitHubProtection_DecisionIdentityIsFixed BEFORE UPDATE OF RuleId, DeliveryId, DeploymentId, RunId, InstallationId, Repository, EnvironmentName, Ref, Sha, ReceivedAt ON GitHubProtectionDecisions
WHEN NEW.RuleId IS NOT OLD.RuleId OR NEW.DeliveryId <> OLD.DeliveryId OR NEW.DeploymentId <> OLD.DeploymentId OR NEW.RunId <> OLD.RunId OR NEW.InstallationId <> OLD.InstallationId OR NEW.Repository <> OLD.Repository
  OR NEW.EnvironmentName <> OLD.EnvironmentName OR NEW.Ref IS NOT OLD.Ref OR NEW.Sha IS NOT OLD.Sha OR NEW.ReceivedAt <> OLD.ReceivedAt
BEGIN SELECT RAISE(ABORT, 'A deployment request never changes what GitHub asked'); END;
CREATE TRIGGER trg_GitHubProtection_DecisionIsFinal BEFORE UPDATE OF State, Reason, Comment, DecidedAt, GateId, GateName, GateStatusSeen, ReleaseTrainId ON GitHubProtectionDecisions
WHEN OLD.State <> 'Held' AND (NEW.State <> OLD.State OR NEW.Reason <> OLD.Reason OR NEW.Comment IS NOT OLD.Comment OR NEW.DecidedAt IS NOT OLD.DecidedAt OR NEW.GateId IS NOT OLD.GateId OR NEW.GateName IS NOT OLD.GateName
  OR NEW.GateStatusSeen IS NOT OLD.GateStatusSeen OR NEW.ReleaseTrainId IS NOT OLD.ReleaseTrainId)
BEGIN SELECT RAISE(ABORT, 'A decision that was made is final: GitHub is asked again by running the deployment again'); END;
CREATE TRIGGER trg_GitHubProtection_ReleaseIsFixedWhileHeld BEFORE UPDATE OF ReleaseTrainId, GateId ON GitHubProtectionDecisions
WHEN OLD.State = 'Held' AND (NEW.ReleaseTrainId IS NOT OLD.ReleaseTrainId OR NEW.GateId IS NOT OLD.GateId)
BEGIN SELECT RAISE(ABORT, 'A held deployment keeps the release and gate it waits for'); END;
CREATE TRIGGER trg_GitHubProtection_ApprovalNeedsCertifiedGateOnInsert BEFORE INSERT ON GitHubProtectionDecisions WHEN NEW.State = 'Approved'
BEGIN
    SELECT RAISE(ABORT, 'A deployment is approved only while its gate is Certified or Waived')
     WHERE NOT EXISTS (SELECT 1 FROM StageGates g WHERE g.Id = NEW.GateId AND g.ReleaseTrainId = NEW.ReleaseTrainId AND g.Status IN ('Certified','Waived'));
END;
CREATE TRIGGER trg_GitHubProtection_ApprovalNeedsCertifiedGate BEFORE UPDATE OF State ON GitHubProtectionDecisions WHEN NEW.State = 'Approved' AND OLD.State <> 'Approved'
BEGIN
    SELECT RAISE(ABORT, 'A deployment is approved only while its gate is Certified or Waived')
     WHERE NOT EXISTS (SELECT 1 FROM StageGates g WHERE g.Id = NEW.GateId AND g.ReleaseTrainId = NEW.ReleaseTrainId AND g.Status IN ('Certified','Waived'));
END;
CREATE TRIGGER trg_GitHubProtection_DecisionIsKept BEFORE DELETE ON GitHubProtectionDecisions
BEGIN SELECT RAISE(ABORT, 'A protection decision is part of the audit trail and is never deleted'); END;
CREATE TRIGGER trg_Tn_GitHubProtectionApps_Insert BEFORE INSERT ON GitHubProtectionApps
WHEN NEW.WorkspaceId IS NOT NULL AND EXISTS (SELECT 1 FROM Workspaces w WHERE w.Id = NEW.WorkspaceId AND w.TenantId IS NOT NEW.TenantId)
BEGIN SELECT RAISE(ABORT, 'A row must belong to the tenant of its workspace'); END;
CREATE TRIGGER trg_Tn_GitHubProtectionApps_Update BEFORE UPDATE OF TenantId ON GitHubProtectionApps WHEN NEW.TenantId IS NOT OLD.TenantId
BEGIN SELECT RAISE(ABORT, 'A row cannot move to another tenant'); END;
CREATE TRIGGER trg_Tn_GitHubProtectionRules_Insert BEFORE INSERT ON GitHubProtectionRules
WHEN NEW.WorkspaceId IS NOT NULL AND EXISTS (SELECT 1 FROM Workspaces w WHERE w.Id = NEW.WorkspaceId AND w.TenantId IS NOT NEW.TenantId)
BEGIN SELECT RAISE(ABORT, 'A row must belong to the tenant of its workspace'); END;
CREATE TRIGGER trg_Tn_GitHubProtectionRules_Update BEFORE UPDATE OF TenantId ON GitHubProtectionRules WHEN NEW.TenantId IS NOT OLD.TenantId
BEGIN SELECT RAISE(ABORT, 'A row cannot move to another tenant'); END;
CREATE TRIGGER trg_Tn_GitHubProtectionDecisions_Insert BEFORE INSERT ON GitHubProtectionDecisions
WHEN NEW.WorkspaceId IS NOT NULL AND EXISTS (SELECT 1 FROM Workspaces w WHERE w.Id = NEW.WorkspaceId AND w.TenantId IS NOT NEW.TenantId)
BEGIN SELECT RAISE(ABORT, 'A row must belong to the tenant of its workspace'); END;
CREATE TRIGGER trg_Tn_GitHubProtectionDecisions_Update BEFORE UPDATE OF TenantId ON GitHubProtectionDecisions WHEN NEW.TenantId IS NOT OLD.TenantId
BEGIN SELECT RAISE(ABORT, 'A row cannot move to another tenant'); END;
-- <<< UPGRADE 034 TRIGGERS <<<

-- >>> UPGRADE 035 (REOS-203, D57): plans, entitlements and billing. TRIGGERS, in file order (SQLite fires same-event triggers newest-first, so the rule written last is the one reported first). >>>
-- The rules the services check first and the triggers back up for any other writer (DbRule 422):
--   1  A canceled subscription, add-on and a paid invoice are final    2  An add-on and an invoice belong to a subscription of their own tenant; no add-on on a canceled subscription; a credit pack is for a workspace of the tenant
--   3  What was sold (the add-on's subscription and module; the invoice's subscription, kind, item, amount, currency, target) never changes    4  A provider event is recorded once and never edited
--   5  Billing records are kept: nothing is deleted    6  Tenant rules last, so they are reported first
CREATE TRIGGER trg_Bill_SubscriptionCanceledIsFinal BEFORE UPDATE OF Status ON TenantSubscriptions WHEN OLD.Status = 'Canceled' AND NEW.Status <> 'Canceled'
BEGIN SELECT RAISE(ABORT, 'A canceled subscription is final: subscribe again as a new subscription'); END;
CREATE TRIGGER trg_Bill_AddOnCanceledIsFinal BEFORE UPDATE OF Status ON TenantAddOns WHEN OLD.Status = 'Canceled' AND NEW.Status <> 'Canceled'
BEGIN SELECT RAISE(ABORT, 'A canceled add-on is final: add it again as a new add-on'); END;
CREATE TRIGGER trg_Bill_InvoicePaidIsFinal BEFORE UPDATE OF Status, PaidAt ON BillingInvoices WHEN OLD.Status = 'Paid' AND (NEW.Status <> OLD.Status OR NEW.PaidAt IS NOT OLD.PaidAt)
BEGIN SELECT RAISE(ABORT, 'A paid invoice is final'); END;
CREATE TRIGGER trg_Bill_AddOnSubscription BEFORE INSERT ON TenantAddOns
BEGIN
    SELECT RAISE(ABORT, 'The subscription belongs to another tenant')
     WHERE EXISTS (SELECT 1 FROM TenantSubscriptions s WHERE s.Id = NEW.SubscriptionId AND s.TenantId IS NOT NEW.TenantId);
    SELECT RAISE(ABORT, 'A canceled subscription cannot take an add-on')
     WHERE EXISTS (SELECT 1 FROM TenantSubscriptions s WHERE s.Id = NEW.SubscriptionId AND s.Status = 'Canceled');
END;
CREATE TRIGGER trg_Bill_InvoiceSubscription BEFORE INSERT ON BillingInvoices
BEGIN
    SELECT RAISE(ABORT, 'The subscription belongs to another tenant')
     WHERE EXISTS (SELECT 1 FROM TenantSubscriptions s WHERE s.Id = NEW.SubscriptionId AND s.TenantId IS NOT NEW.TenantId);
    SELECT RAISE(ABORT, 'A credit pack is for a workspace of the subscribing tenant')
     WHERE NEW.TargetWorkspaceId IS NOT NULL AND NOT EXISTS (SELECT 1 FROM Workspaces w WHERE w.Id = NEW.TargetWorkspaceId AND w.TenantId IS NEW.TenantId);
END;
CREATE TRIGGER trg_Bill_EventSubscription BEFORE INSERT ON BillingEvents WHEN NEW.SubscriptionId IS NOT NULL
BEGIN
    SELECT RAISE(ABORT, 'The subscription belongs to another tenant')
     WHERE EXISTS (SELECT 1 FROM TenantSubscriptions s WHERE s.Id = NEW.SubscriptionId AND s.TenantId IS NOT NEW.TenantId);
END;
CREATE TRIGGER trg_Bill_AddOnIdentityIsFixed BEFORE UPDATE OF SubscriptionId, ModuleKey, AddedAt ON TenantAddOns
WHEN NEW.SubscriptionId <> OLD.SubscriptionId OR NEW.ModuleKey <> OLD.ModuleKey OR NEW.AddedAt <> OLD.AddedAt
BEGIN SELECT RAISE(ABORT, 'An add-on keeps its subscription and its module: cancel it and add the other'); END;
CREATE TRIGGER trg_Bill_InvoiceIdentityIsFixed BEFORE UPDATE OF SubscriptionId, ProviderInvoiceRef, Kind, ItemKey, TargetWorkspaceId, AmountCents, Currency, IssuedAt ON BillingInvoices
WHEN NEW.SubscriptionId <> OLD.SubscriptionId OR NEW.ProviderInvoiceRef <> OLD.ProviderInvoiceRef OR NEW.Kind <> OLD.Kind OR NEW.ItemKey IS NOT OLD.ItemKey OR NEW.TargetWorkspaceId IS NOT OLD.TargetWorkspaceId OR NEW.AmountCents <> OLD.AmountCents OR NEW.Currency <> OLD.Currency OR NEW.IssuedAt <> OLD.IssuedAt
BEGIN SELECT RAISE(ABORT, 'What an invoice is for and what it costs never change after it is issued'); END;
CREATE TRIGGER trg_Bill_EventIsNeverEdited BEFORE UPDATE ON BillingEvents
BEGIN SELECT RAISE(ABORT, 'A recorded billing event never changes'); END;
CREATE TRIGGER trg_Bill_SubscriptionNoDelete BEFORE DELETE ON TenantSubscriptions
BEGIN SELECT RAISE(ABORT, 'Subscriptions are kept for the record: cancel instead'); END;
CREATE TRIGGER trg_Bill_AddOnNoDelete BEFORE DELETE ON TenantAddOns
BEGIN SELECT RAISE(ABORT, 'Add-ons are kept for the record: cancel instead'); END;
CREATE TRIGGER trg_Bill_InvoiceNoDelete BEFORE DELETE ON BillingInvoices
BEGIN SELECT RAISE(ABORT, 'Invoices are kept for the record'); END;
CREATE TRIGGER trg_Bill_EventNoDelete BEFORE DELETE ON BillingEvents
BEGIN SELECT RAISE(ABORT, 'Billing events are kept for the record'); END;
CREATE TRIGGER trg_Tn_TenantSubscriptions_TenantExists BEFORE INSERT ON TenantSubscriptions
WHEN NOT EXISTS (SELECT 1 FROM Tenants t WHERE t.Id = NEW.TenantId)
BEGIN SELECT RAISE(ABORT, 'A row must belong to an existing tenant'); END;
CREATE TRIGGER trg_Tn_TenantSubscriptions_Update BEFORE UPDATE OF TenantId ON TenantSubscriptions WHEN NEW.TenantId IS NOT OLD.TenantId
BEGIN SELECT RAISE(ABORT, 'A row cannot move to another tenant'); END;
CREATE TRIGGER trg_Tn_TenantAddOns_TenantExists BEFORE INSERT ON TenantAddOns
WHEN NOT EXISTS (SELECT 1 FROM Tenants t WHERE t.Id = NEW.TenantId)
BEGIN SELECT RAISE(ABORT, 'A row must belong to an existing tenant'); END;
CREATE TRIGGER trg_Tn_TenantAddOns_Update BEFORE UPDATE OF TenantId ON TenantAddOns WHEN NEW.TenantId IS NOT OLD.TenantId
BEGIN SELECT RAISE(ABORT, 'A row cannot move to another tenant'); END;
CREATE TRIGGER trg_Tn_BillingInvoices_TenantExists BEFORE INSERT ON BillingInvoices
WHEN NOT EXISTS (SELECT 1 FROM Tenants t WHERE t.Id = NEW.TenantId)
BEGIN SELECT RAISE(ABORT, 'A row must belong to an existing tenant'); END;
CREATE TRIGGER trg_Tn_BillingInvoices_Update BEFORE UPDATE OF TenantId ON BillingInvoices WHEN NEW.TenantId IS NOT OLD.TenantId
BEGIN SELECT RAISE(ABORT, 'A row cannot move to another tenant'); END;
CREATE TRIGGER trg_Tn_BillingEvents_TenantExists BEFORE INSERT ON BillingEvents
WHEN NOT EXISTS (SELECT 1 FROM Tenants t WHERE t.Id = NEW.TenantId)
BEGIN SELECT RAISE(ABORT, 'A row must belong to an existing tenant'); END;
CREATE TRIGGER trg_Tn_BillingEvents_Update BEFORE UPDATE OF TenantId ON BillingEvents WHEN NEW.TenantId IS NOT OLD.TenantId
BEGIN SELECT RAISE(ABORT, 'A row cannot move to another tenant'); END;
-- <<< UPGRADE 035 TRIGGERS <<<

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

-- >>> UPGRADE 037 (REOS-221): tenant provisioning with a region. TRIGGERS, in file order (SQLite fires same-event triggers newest-first, so the rule written last is the one reported first). >>>
-- The column Tenants.Region is the one change to an existing table (marked UPGRADE 037 in the Tenants definition); it adds no table and no index.
CREATE TRIGGER trg_Tenant_RegionFixed BEFORE UPDATE OF Region ON Tenants WHEN NEW.Region IS NOT OLD.Region
BEGIN SELECT RAISE(ABORT, 'A tenant region is fixed at creation: moving a tenant to another region is an export and an import, never an edit'); END;
-- <<< UPGRADE 037 TRIGGERS <<<

-- >>> UPGRADE 038 (REOS-198): four dead rules removed. TRIGGERS removed, nothing added. >>>
-- Each rule below was shadowed by a BEFORE UPDATE rule with no column list that refuses every update of the table and fires first on both engines (SQLite: newest first; Postgres: t<order>_ prefix), so it could never answer and no case can prove it.
-- Removing them changes no behaviour: the rule that answered still answers, with the same message. Each removal is marked UPGRADE 038 where the rule stood.
--   trg_Ws_AiCreditPacks_Update, trg_Ws_GitHubManifests_Update, trg_Ws_GitHubManifestItems_Update, trg_Ws_ServiceNowCabObservations_Update
-- <<< UPGRADE 038 TRIGGERS <<<

-- =====================================================================
-- 11. Indexes
-- =====================================================================
CREATE INDEX IX_Trains_Status ON ReleaseTrains(CurrentStatus, TargetReleaseDate);
CREATE INDEX IX_Trains_Workspace ON ReleaseTrains(WorkspaceId, TargetReleaseDate);
CREATE INDEX IX_Gates_Train ON StageGates(ReleaseTrainId, SequenceOrder);
CREATE INDEX IX_Gates_Owner ON StageGates(OwnerUserId, Status);
CREATE INDEX IX_GateTrans_Gate ON GateTransitions(StageGateId, OccurredAt);
CREATE INDEX IX_Tasks_Gate ON ChecklistTasks(StageGateId, SequenceOrder);
CREATE INDEX IX_Tasks_Owner ON ChecklistTasks(OwnerUserId, IsCompleted);
CREATE INDEX IX_Steps_Train ON RunbookSteps(ReleaseTrainId, PlannedStartAt);
CREATE INDEX IX_StepExec_Run ON StepExecutions(RunId, Status);
CREATE INDEX IX_Blockers_Open ON Blockers(ReleaseTrainId, Severity) WHERE ResolvedAt IS NULL;
CREATE INDEX IX_Links_Entity ON ExternalLinks(EntityType, EntityId);
CREATE INDEX IX_Links_State ON ExternalLinks(SyncState) WHERE SyncState <> 'InSync';
CREATE INDEX IX_Attach_Entity ON Attachments(EntityType, EntityId);
CREATE INDEX IX_Comm_Due ON CommSchedule(ReleaseTrainId, DueAt);
CREATE INDEX IX_Notif_User ON Notifications(UserId, ReadAt, CreatedAt);
CREATE INDEX IX_Freeze_Range ON FreezeWindows(WorkspaceId, StartsAt, EndsAt);
CREATE INDEX IX_Audit_Train ON AuditEvents(ReleaseTrainId, OccurredAt);
CREATE INDEX IX_Audit_Entity ON AuditEvents(EntityType, EntityId);
CREATE INDEX IX_Audit_Workspace ON AuditEvents(WorkspaceId, OccurredAt);
CREATE INDEX IX_Milestones_Train ON TrainMilestones(ReleaseTrainId, DueOn);
CREATE UNIQUE INDEX UX_Trains_Key ON ReleaseTrains(WorkspaceId, ReleaseKey) WHERE ReleaseKey IS NOT NULL;
CREATE INDEX IX_Deployments_Env ON Deployments(WorkspaceId, EnvironmentId, State);
CREATE INDEX IX_Deployments_Service ON Deployments(CatalogServiceId, EnvironmentId, CreatedAt);
CREATE INDEX IX_Deployments_Train ON Deployments(ReleaseTrainId) WHERE ReleaseTrainId IS NOT NULL;
CREATE INDEX IX_DeploymentEvents_Deployment ON DeploymentEvents(DeploymentId, OccurredAt);
CREATE INDEX IX_MetricSamples_Time ON MetricSamples(SampledAt);
CREATE UNIQUE INDEX UX_Breaches_Open ON ThresholdBreaches(DeploymentId, Series, Metric) WHERE ResolvedAt IS NULL;
CREATE INDEX IX_Breaches_Deployment ON ThresholdBreaches(DeploymentId, StartedAt);
CREATE INDEX IX_ControlActions_Deployment ON DeploymentControlActions(DeploymentId, RequestedAt);
CREATE UNIQUE INDEX UX_ControlActions_OneRollbackPerBreach ON DeploymentControlActions(BreachId) WHERE BreachId IS NOT NULL;
CREATE UNIQUE INDEX UX_Approvals_OneOpenPerTarget ON Approvals(ReleaseTrainId, EnvironmentId) WHERE Status IN ('Pending','ChangesRequested');
CREATE INDEX IX_Approvals_Workspace ON Approvals(WorkspaceId, Status, DueAt);
CREATE INDEX IX_Audit_Chain ON AuditEvents(WorkspaceId, Id);
CREATE INDEX IX_Audit_Unsealed ON AuditEvents(Id) WHERE Hash IS NULL;
-- RT2 (D48): one release per type (and Beta number) in a version; an aborted release frees its place
CREATE UNIQUE INDEX UX_Trains_VersionSlot ON ReleaseTrains(ReleaseVersionId, ReleaseTypeId, COALESCE(BetaNumber, 0))
    WHERE ReleaseVersionId IS NOT NULL AND CurrentStatus <> 'Aborted';

-- >>> UPGRADE 015 (REOS-164, D61): outbound webhooks. INDEXES. >>>
CREATE INDEX IX_WebhookSubscriptions_Workspace ON WebhookSubscriptions(WorkspaceId, Status);
CREATE INDEX IX_WebhookDeliveries_Due ON WebhookDeliveries(NextAttemptAt) WHERE Status = 'Pending';
CREATE INDEX IX_WebhookDeliveries_Subscription ON WebhookDeliveries(SubscriptionId, CreatedAt);
CREATE INDEX IX_WebhookDeliveries_Workspace ON WebhookDeliveries(WorkspaceId, Status, CreatedAt);
-- <<< UPGRADE 015 INDEXES <<<

-- >>> UPGRADE 017 (REOS-184, D58): AI audit trail. INDEXES. >>>
CREATE INDEX IX_AiActions_Workspace ON AiActions(WorkspaceId, RequestedAt);
CREATE INDEX IX_AiActions_Pending ON AiActions(WorkspaceId, RequestedAt) WHERE Decision = 'Pending';
CREATE INDEX IX_AiActions_Subject ON AiActions(SubjectType, SubjectId) WHERE SubjectId IS NOT NULL;
-- <<< UPGRADE 017 INDEXES <<<

-- >>> UPGRADE 018 (REOS-185, D57, D58): AI allowance, usage ledger and caps. INDEXES. >>>
CREATE UNIQUE INDEX UX_AiAllowancePeriods_Period ON AiAllowancePeriods(WorkspaceId, PeriodStart);
CREATE INDEX IX_AiUsageLedger_Period ON AiUsageLedger(PeriodId, Feature);
CREATE INDEX IX_AiUsageLedger_User ON AiUsageLedger(WorkspaceId, RequestedByUserId, ReservedAt) WHERE RequestedByUserId IS NOT NULL;
CREATE INDEX IX_AiUsageLedger_InFlight ON AiUsageLedger(ReservedAt) WHERE State = 'Reserved';
CREATE INDEX IX_AiCreditPacks_Period ON AiCreditPacks(PeriodId);
CREATE UNIQUE INDEX UX_AiCreditPacks_Reference ON AiCreditPacks(WorkspaceId, Source, Reference) WHERE Reference IS NOT NULL;
-- <<< UPGRADE 018 INDEXES <<<

-- >>> UPGRADE 019 (REOS-167, D61): email delivery. INDEXES. >>>
CREATE INDEX IX_EmailOutbox_Due ON EmailOutbox(NextAttemptAt) WHERE Status = 'Pending';
CREATE INDEX IX_EmailOutbox_Workspace ON EmailOutbox(WorkspaceId, Status, CreatedAt);
CREATE UNIQUE INDEX UX_EmailOutbox_Dedup ON EmailOutbox(WorkspaceId, DedupKey) WHERE DedupKey IS NOT NULL;
-- <<< UPGRADE 019 INDEXES <<<

-- >>> UPGRADE 020 (REOS-178, D56, D63): CAB meeting scheduling. INDEXES. >>>
CREATE INDEX IX_CabMeetingSeries_Workspace ON CabMeetingSeries(WorkspaceId, FirstStartsAt);
CREATE UNIQUE INDEX UX_CabMeetings_Series ON CabMeetings(SeriesId, SeriesIndex) WHERE SeriesId IS NOT NULL;
-- <<< UPGRADE 020 INDEXES <<<

-- >>> UPGRADE 021 (REOS-166, D61): inbound webhooks. INDEXES. >>>
CREATE INDEX IX_InboundWebhookEndpoints_Workspace ON InboundWebhookEndpoints(WorkspaceId, Status);
CREATE INDEX IX_InboundWebhookDeliveries_Endpoint ON InboundWebhookDeliveries(EndpointId, ReceivedAt);
CREATE INDEX IX_InboundWebhookDeliveries_Workspace ON InboundWebhookDeliveries(WorkspaceId, Status, ReceivedAt);
-- <<< UPGRADE 021 INDEXES <<<

-- >>> UPGRADE 022 (REOS-168, D61): Jira write-back. INDEXES. >>>
CREATE INDEX IX_JiraWritebacks_Due ON JiraWritebacks(WorkspaceId, Status, NextAttemptAt);
CREATE INDEX IX_JiraWritebacks_Train ON JiraWritebacks(ReleaseTrainId);
-- <<< UPGRADE 022 INDEXES <<<

-- >>> UPGRADE 023 (REOS-214, D61): executive weekly digest. INDEXES. >>>
CREATE INDEX IX_ExecDigestSends_Due ON ExecDigestSends(NextAttemptAt) WHERE Status = 'Pending';
CREATE INDEX IX_ExecDigestSends_Workspace ON ExecDigestSends(WorkspaceId, CreatedAt);
-- <<< UPGRADE 023 INDEXES <<<

-- >>> UPGRADE 024 (REOS-216): milestone slip tracking. INDEXES. (MilestoneId is covered by the UNIQUE pair.) >>>
CREATE INDEX IX_MilestoneDependencies_DependsOn ON MilestoneDependencies(DependsOnMilestoneId);
-- <<< UPGRADE 024 INDEXES <<<
-- >>> UPGRADE 025 (REOS-217, D61): scheduled reports. INDEXES. >>>
CREATE INDEX IX_ScheduledReports_Workspace ON ScheduledReports(WorkspaceId, Status);
CREATE INDEX IX_ScheduledReportSends_Due ON ScheduledReportSends(NextAttemptAt) WHERE Status = 'Pending';
CREATE INDEX IX_ScheduledReportSends_Schedule ON ScheduledReportSends(ScheduleId, CreatedAt);
-- <<< UPGRADE 025 INDEXES <<<

-- >>> UPGRADE 026 (REOS-169, D61, D64): ServiceNow write-back. INDEXES. >>>
CREATE INDEX IX_ServiceNowChanges_Due ON ServiceNowChanges(WorkspaceId, Status, NextAttemptAt);
CREATE INDEX IX_ServiceNowCabObservations_Train ON ServiceNowCabObservations(ReleaseTrainId, ObservedAt);
-- <<< UPGRADE 026 INDEXES <<<

-- >>> UPGRADE 027 (REOS-170, D61): GitHub App. INDEXES. >>>
CREATE INDEX IX_GitHubInstallations_Workspace ON GitHubInstallations(WorkspaceId, Status);
CREATE INDEX IX_GitHubRepositories_Installation ON GitHubRepositories(InstallationRowId);
CREATE INDEX IX_GitHubPullRequests_Merged ON GitHubPullRequests(RepositoryId, MergedAt);
CREATE INDEX IX_GitHubManifests_Release ON GitHubManifests(ReleaseTrainId, RepositoryId, BuiltAt);
-- <<< UPGRADE 027 INDEXES <<<

-- >>> UPGRADE 028 (REOS-199, D45, D66): tenant model. INDEXES. >>>
CREATE INDEX IX_Workspaces_Tenant ON Workspaces(TenantId);
CREATE INDEX IX_Users_Tenant ON Users(TenantId);
-- <<< UPGRADE 028 INDEXES <<<

-- >>> UPGRADE 029 (REOS-200): per-tenant SSO and SCIM. INDEXES. >>>
CREATE UNIQUE INDEX UX_TenantIdp_Issuer ON TenantIdentityProviders(Issuer) WHERE Issuer IS NOT NULL;
CREATE UNIQUE INDEX UX_ScimUsers_ExternalId ON ScimUsers(TenantId, ExternalId) WHERE ExternalId IS NOT NULL;
CREATE UNIQUE INDEX UX_ScimGroups_ExternalId ON ScimGroups(TenantId, ExternalId) WHERE ExternalId IS NOT NULL;
CREATE INDEX IX_ScimTokens_Tenant ON ScimTokens(TenantId, RevokedAt);
CREATE INDEX IX_ScimGroupMembers_User ON ScimGroupMembers(UserId);
CREATE INDEX IX_SsoAssertionReplays_Expiry ON SsoAssertionReplays(ExpiresAt);
-- <<< UPGRADE 029 INDEXES <<<

-- >>> UPGRADE 030 (REOS-202): per-tenant secrets. INDEXES. >>>
CREATE UNIQUE INDEX IX_TenantKeys_Active ON TenantKeys(TenantId) WHERE Status = 'Active';
CREATE INDEX IX_SecretAccessLog_Tenant ON SecretAccessLog(TenantId, OccurredAt);
-- <<< UPGRADE 030 INDEXES <<<

-- >>> UPGRADE 031 (REOS-201): durable job queue. INDEXES. >>>
CREATE UNIQUE INDEX UX_Jobs_Idempotency ON Jobs(TenantId, Type, IdempotencyKey) WHERE IdempotencyKey IS NOT NULL;
CREATE INDEX IX_Jobs_Claim ON Jobs(RunAt, Priority) WHERE Status IN ('Queued','Retrying');
CREATE INDEX IX_Jobs_Lease ON Jobs(LeaseExpiresAt) WHERE Status = 'Running';
CREATE INDEX IX_Jobs_Tenant ON Jobs(TenantId, Status, Type);
CREATE INDEX IX_JobSchedules_Due ON JobSchedules(NextRunAt) WHERE Enabled = 1;
-- <<< UPGRADE 031 INDEXES <<<

-- >>> UPGRADE 032 (REOS-172, D61): Microsoft 365. INDEXES. >>>
CREATE INDEX IX_Microsoft365Items_Due ON Microsoft365Items(WorkspaceId, Status, NextAttemptAt);
CREATE INDEX IX_Microsoft365Items_Train ON Microsoft365Items(ReleaseTrainId) WHERE ReleaseTrainId IS NOT NULL;
-- <<< UPGRADE 032 INDEXES <<<

-- >>> UPGRADE 033 (REOS-173): Slack app. INDEXES. >>>
CREATE UNIQUE INDEX UX_SlackConnections_Team ON SlackConnections(SlackTeamId) WHERE Status <> 'Revoked';
CREATE UNIQUE INDEX UX_SlackConnections_Workspace ON SlackConnections(WorkspaceId) WHERE Status <> 'Revoked';
CREATE UNIQUE INDEX UX_SlackUserLinks_Active ON SlackUserLinks(ConnectionId, SlackUserId) WHERE Status = 'Active';
CREATE INDEX IX_SlackMessages_Connection ON SlackMessages(ConnectionId, Status, CreatedAt);
CREATE INDEX IX_SlackEvents_Connection ON SlackEvents(ConnectionId, ReceivedAt);
-- <<< UPGRADE 033 INDEXES <<<

-- >>> UPGRADE 034 (REOS-171): GitHub deployment protection rule. INDEXES. >>>
CREATE UNIQUE INDEX UX_GitHubProtectionApps_Workspace ON GitHubProtectionApps(WorkspaceId) WHERE Status <> 'Revoked';
CREATE UNIQUE INDEX UX_GitHubProtectionRules_Active ON GitHubProtectionRules(RepositoryId, EnvironmentName) WHERE Status = 'Active';
CREATE INDEX IX_GitHubProtectionRules_App ON GitHubProtectionRules(AppRowId, Status);
CREATE INDEX IX_GitHubProtectionDecisions_State ON GitHubProtectionDecisions(AppRowId, State, ReceivedAt);
CREATE INDEX IX_GitHubProtectionDecisions_Deployment ON GitHubProtectionDecisions(AppRowId, DeploymentId);
-- <<< UPGRADE 034 INDEXES <<<

-- >>> UPGRADE 035 (REOS-203, D57): plans, entitlements and billing. INDEXES. >>>
CREATE UNIQUE INDEX UX_TenantSubscriptions_Live ON TenantSubscriptions(TenantId) WHERE Status <> 'Canceled';
CREATE UNIQUE INDEX UX_TenantAddOns_Active ON TenantAddOns(SubscriptionId, ModuleKey) WHERE Status = 'Active';
CREATE INDEX IX_TenantAddOns_Tenant ON TenantAddOns(TenantId, Status);
CREATE INDEX IX_BillingInvoices_Subscription ON BillingInvoices(SubscriptionId, IssuedAt);
CREATE INDEX IX_BillingEvents_Tenant ON BillingEvents(TenantId, ReceivedAt);
-- <<< UPGRADE 035 INDEXES <<<

-- >>> UPGRADE 036 (REOS-205): tenant export, deletion and offboarding. INDEXES. >>>
CREATE UNIQUE INDEX UX_TenantOffboardings_Live ON TenantOffboardings(TenantId) WHERE Status IN ('Open','DeletionRequested');
CREATE INDEX IX_TenantOffboardings_Due ON TenantOffboardings(Status, DeleteNotBefore);
CREATE INDEX IX_TenantExports_Tenant ON TenantExports(TenantId, RequestedAt);
CREATE INDEX IX_TenantExports_Offboarding ON TenantExports(OffboardingId);
CREATE INDEX IX_TenantLegalHolds_Active ON TenantLegalHolds(TenantId, Status);
-- <<< UPGRADE 036 INDEXES <<<
