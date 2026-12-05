-- Upgrade 035 (REOS-203, D57): plans, entitlements and billing (TenantSubscriptions, TenantAddOns, BillingInvoices, BillingEvents).
-- From: migrations 20261205020342_Schema + 20261205020357_Triggers (after 033; the coordinator re-chains when 034 merges).
-- To:   migrations 20261205045644_Schema + 20261205045654_Triggers.
-- Run with the app stopped and after a backup (docs/RUNBOOK_OPERATIONS.md section 8):  sqlite3 releaseos.db < db/upgrades/035_plans_billing.sql
-- One transaction. Text below is verbatim from db/schema.sql (the three blocks delimited ">>> UPGRADE 035"):
--  * New tables: TenantSubscriptions, TenantAddOns, BillingInvoices, BillingEvents. They start EMPTY: a tenant with no subscription keeps today's behaviour (Billing:Enabled is off by default and every module stays allowed), so nothing about the running app changes.
--  * New triggers: 21 (canceled and paid are final; an add-on and an invoice belong to a subscription of their own tenant; what was sold never changes; a provider event is recorded once; billing records are kept; tenant rules). New indexes: 5.
--    No existing table changes, so nothing is rebuilt and no existing trigger is dropped.
-- Written against the state after 033. The three places marked CHAIN 1-3 carry the previous pair as the guard and the regenerated pair as the result.

PRAGMA foreign_keys=OFF;
BEGIN IMMEDIATE;

-- Refuses to run twice or against the wrong database: the INSERT fails on the CHECK unless exactly the previous upgrade's migrations are recorded.
CREATE TEMP TABLE _upgrade_guard (ok INTEGER CHECK (ok = 1));
INSERT INTO _upgrade_guard SELECT (SELECT group_concat(MigrationId, ',') FROM (SELECT MigrationId FROM __EFMigrationsHistory ORDER BY MigrationId))
    = '20261205020342_Schema,20261205020357_Triggers';   -- CHAIN 1
DROP TABLE _upgrade_guard;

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
    CurrentPeriodStart TEXT,
    CurrentPeriodEnd TEXT,                                -- the paid-for period; a downgrade takes effect here
    GraceEndsAt TEXT,                                     -- UTC; set while PastDue: after it the subscription falls back to the lapsed rules (core product keeps working, add-ons stop being entitled)
    PendingPlanKey TEXT CHECK (PendingPlanKey IS NULL OR (length(PendingPlanKey) BETWEEN 1 AND 40 AND PendingPlanKey NOT GLOB '*[^a-z0-9-]*')),   -- a scheduled downgrade
    PendingChangeAt TEXT,                                 -- when the scheduled downgrade applies (CurrentPeriodEnd)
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

-- >>> UPGRADE 035 (REOS-203, D57): plans, entitlements and billing. INDEXES. >>>
CREATE UNIQUE INDEX UX_TenantSubscriptions_Live ON TenantSubscriptions(TenantId) WHERE Status <> 'Canceled';
CREATE UNIQUE INDEX UX_TenantAddOns_Active ON TenantAddOns(SubscriptionId, ModuleKey) WHERE Status = 'Active';
CREATE INDEX IX_TenantAddOns_Tenant ON TenantAddOns(TenantId, Status);
CREATE INDEX IX_BillingInvoices_Subscription ON BillingInvoices(SubscriptionId, IssuedAt);
CREATE INDEX IX_BillingEvents_Tenant ON BillingEvents(TenantId, ReceivedAt);
-- <<< UPGRADE 035 INDEXES <<<

-- The app's startup migration must see the new migrations as applied.
DELETE FROM __EFMigrationsHistory WHERE MigrationId IN ('20261205020342_Schema', '20261205020357_Triggers');   -- CHAIN 2
INSERT INTO __EFMigrationsHistory (MigrationId, ProductVersion) VALUES   -- CHAIN 3
    ('20261205045644_Schema', '10.0.12'),
    ('20261205045654_Triggers', '10.0.12');

COMMIT;
PRAGMA foreign_keys=ON;
PRAGMA foreign_key_check;
PRAGMA integrity_check;
