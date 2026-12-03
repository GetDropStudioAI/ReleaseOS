-- Upgrade 024 (REOS-216): milestone slip tracking (one new table: milestone dependencies).
-- From: migrations 20261203021339_Schema + 20261203021350_Triggers (after 023).
-- To:   migrations 20261203165321_Schema + 20261203165331_Triggers.
-- Run with the app stopped and after a backup (docs/RUNBOOK_OPERATIONS.md section 8):  sqlite3 releaseos.db < db/upgrades/024_milestone_slip.sql
-- One transaction. Text below is verbatim from db/schema.sql (the three blocks delimited ">>> UPGRADE 024"):
--  * New table: MilestoneDependencies. It starts EMPTY: no milestone depends on another until a planner says so, so every existing release reads exactly as before.
--  * New triggers: 3 (a dependency never crosses workspaces, no cycles, a dependency keeps its two milestones). New index: 1.
--  * No existing table is rebuilt and no row is touched. Slip is not stored: it is read from the audit trail, which already holds every milestone's original date and every move.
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

-- >>> UPGRADE 024 (REOS-216): milestone slip tracking. INDEXES. (MilestoneId is covered by the UNIQUE pair.) >>>
CREATE INDEX IX_MilestoneDependencies_DependsOn ON MilestoneDependencies(DependsOnMilestoneId);
-- <<< UPGRADE 024 INDEXES <<<

-- The app's startup migration must see the new migrations as applied.
DELETE FROM __EFMigrationsHistory WHERE MigrationId IN ('20261203021339_Schema', '20261203021350_Triggers');   -- CHAIN 2
INSERT INTO __EFMigrationsHistory (MigrationId, ProductVersion) VALUES   -- CHAIN 3
    ('20261203165321_Schema', '10.0.12'),
    ('20261203165331_Triggers', '10.0.12');

COMMIT;
PRAGMA foreign_keys=ON;
