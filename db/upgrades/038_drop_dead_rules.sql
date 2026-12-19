-- Upgrade 038 (REOS-198): removes four rules that could never answer. Drops four triggers, adds nothing.
-- From: migrations 20261218041017_Schema + 20261218041039_Triggers (after 037).
-- To:   migrations 20261219160955_Schema + 20261219161027_Triggers.
-- Run with the app stopped and after a backup (docs/RUNBOOK_OPERATIONS.md section 8):  sqlite3 releaseos.db < db/upgrades/038_drop_dead_rules.sql
-- One transaction. No table is rebuilt, no column, index or row changes; only these triggers go (the block delimited ">>> UPGRADE 038" in db/schema.sql):
--  * trg_Ws_AiCreditPacks_Update, shadowed by trg_AiPack_Immutable
--  * trg_Ws_GitHubManifests_Update, shadowed by trg_GitHub_ManifestIsSnapshot
--  * trg_Ws_GitHubManifestItems_Update, shadowed by trg_GitHub_ManifestItemIsSnapshot
--  * trg_Ws_ServiceNowCabObservations_Update, shadowed by trg_SN_CabObservationIsEvidence
-- Each shadowing rule is BEFORE UPDATE with no column list and refuses every update of its table first, so the dropped rule never answered: behaviour is unchanged.
-- Written against the state after 037. The three places marked CHAIN 1-3 carry the previous pair as the guard and the regenerated pair as the result.

PRAGMA foreign_keys=OFF;
BEGIN IMMEDIATE;

-- Refuses to run twice or against the wrong database: the INSERT fails on the CHECK unless exactly the previous upgrade's migrations are recorded.
CREATE TEMP TABLE _upgrade_guard (ok INTEGER CHECK (ok = 1));
INSERT INTO _upgrade_guard SELECT (SELECT group_concat(MigrationId, ',') FROM (SELECT MigrationId FROM __EFMigrationsHistory ORDER BY MigrationId))
    = '20261218041017_Schema,20261218041039_Triggers';   -- CHAIN 1
DROP TABLE _upgrade_guard;

DROP TRIGGER trg_Ws_AiCreditPacks_Update;
DROP TRIGGER trg_Ws_GitHubManifests_Update;
DROP TRIGGER trg_Ws_GitHubManifestItems_Update;
DROP TRIGGER trg_Ws_ServiceNowCabObservations_Update;

-- The app's startup migration must see the new migrations as applied.
DELETE FROM __EFMigrationsHistory WHERE MigrationId IN ('20261218041017_Schema', '20261218041039_Triggers');   -- CHAIN 2
INSERT INTO __EFMigrationsHistory (MigrationId, ProductVersion) VALUES   -- CHAIN 3
    ('20261219160955_Schema', '10.0.12'),
    ('20261219161027_Triggers', '10.0.12');

COMMIT;
PRAGMA foreign_keys=ON;
PRAGMA foreign_key_check;
PRAGMA integrity_check;
