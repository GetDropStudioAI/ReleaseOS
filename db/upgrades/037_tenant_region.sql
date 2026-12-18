-- Upgrade 037 (REOS-221): tenant provisioning with a region (US or EU). Adds Tenants.Region and one trigger.
-- From: migrations 20261214015211_Schema + 20261214015235_Triggers (after 036).
-- To:   migrations 20261218041017_Schema + 20261218041039_Triggers.
-- Run with the app stopped and after a backup (docs/RUNBOOK_OPERATIONS.md section 8):  sqlite3 releaseos.db < db/upgrades/037_tenant_region.sql
-- One transaction. Additive only (docs/BLUE_GREEN.md):
--  * ALTER TABLE Tenants ADD COLUMN Region TEXT NOT NULL DEFAULT 'us' CHECK (Region IN ('us','eu')): every existing tenant, the default one included, takes 'us'. No table is rebuilt, so no existing trigger is dropped.
--  * New trigger: trg_Tenant_RegionFixed (a tenant region never changes). The text is verbatim from db/schema.sql (the block delimited ">>> UPGRADE 037").
-- Written against the state after 036. The three places marked CHAIN 1-3 carry the previous pair as the guard and the regenerated pair as the result.

PRAGMA foreign_keys=OFF;
BEGIN IMMEDIATE;

-- Refuses to run twice or against the wrong database: the INSERT fails on the CHECK unless exactly the previous upgrade's migrations are recorded.
CREATE TEMP TABLE _upgrade_guard (ok INTEGER CHECK (ok = 1));
INSERT INTO _upgrade_guard SELECT (SELECT group_concat(MigrationId, ',') FROM (SELECT MigrationId FROM __EFMigrationsHistory ORDER BY MigrationId))
    = '20261214015211_Schema,20261214015235_Triggers';   -- CHAIN 1
DROP TABLE _upgrade_guard;

ALTER TABLE Tenants ADD COLUMN Region TEXT NOT NULL DEFAULT 'us' CHECK (Region IN ('us','eu'));

-- >>> UPGRADE 037 (REOS-221): tenant provisioning with a region. TRIGGERS, in file order (SQLite fires same-event triggers newest-first, so the rule written last is the one reported first). >>>
-- The column Tenants.Region is the one change to an existing table (marked UPGRADE 037 in the Tenants definition); it adds no table and no index.
CREATE TRIGGER trg_Tenant_RegionFixed BEFORE UPDATE OF Region ON Tenants WHEN NEW.Region IS NOT OLD.Region
BEGIN SELECT RAISE(ABORT, 'A tenant region is fixed at creation: moving a tenant to another region is an export and an import, never an edit'); END;
-- <<< UPGRADE 037 TRIGGERS <<<

-- The app's startup migration must see the new migrations as applied.
DELETE FROM __EFMigrationsHistory WHERE MigrationId IN ('20261214015211_Schema', '20261214015235_Triggers');   -- CHAIN 2
INSERT INTO __EFMigrationsHistory (MigrationId, ProductVersion) VALUES   -- CHAIN 3
    ('20261218041017_Schema', '10.0.12'),
    ('20261218041039_Triggers', '10.0.12');

COMMIT;
PRAGMA foreign_keys=ON;
PRAGMA foreign_key_check;
PRAGMA integrity_check;
