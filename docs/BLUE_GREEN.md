# Blue/green deploys and online schema migrations (REOS-204)

Status: **a procedure, the `migrate --expand-only` verb, the restart fix, and the offline proof that the schema steps are safe for it. Never exercised on real infrastructure**: there is no running stack and no Postgres provider (REOS-198 is partial). Nothing here has touched a cloud account.

## 1. The idea
Each stack runs two ECS services (`blue`, `green`) behind one load balancer; `active_color` picks the target group the HTTPS listener forwards to (`infra/modules/region/main.tf`). A deploy changes the *idle* colour, proves it, then flips the listener. The database is shared by both colours, so for the minutes both exist **every schema change must be one the old build keeps working against**: an *expand* step. The step that removes or reshapes something (a *contract* step) waits for a later release, after no old build is running.

## 2. Rules for a schema change (what the audit enforces)
| Rule | Why | Enforced by |
|---|---|---|
| New tables, columns, indexes and triggers only. A new column on an existing table is nullable or has a `DEFAULT`. | The old build's `INSERT`s name the old columns; a required column without a default fails them. | `tools/upgrade_audit.py` (static and dynamic) |
| No `DROP TABLE`, `DROP INDEX`, `DROP COLUMN`, `RENAME`, table rebuild, and no `UPDATE`/`DELETE` of application rows. A trigger may be dropped only to be created again in the same script. | The old build still reads and writes the old shape. | same |
| Existing tables keep their columns in the same order, type and key; existing rows, indexes and triggers all survive. | Compared before and after each script on a real SQLite database built from the baseline. | same (dynamic) |
| A script's guard equals the previous script's result (`CHAIN 1` = previous `CHAIN 3`); numbers are contiguous; a script never names a table a *later* script creates. | Scripts cannot run out of order, twice or with one skipped. | same (chain, refs) |
| A contract step is declared in `CONTRACT_SCRIPTS` in `tools/upgrade_audit.py`. The list is empty. | Rebuilding a table is a review decision with its own release, never a default. | same |

Scripts 001 to 027 rebuild tables (they predate this story): they are maintenance-window upgrades and are listed, not judged. From 028 on every script passes the rules above (`python3 tools/upgrade_audit.py --report` prints what each added).

**One thing the audit reports but cannot call unsafe:** a *new trigger on an existing table* can refuse a write the old build still makes (028's tenant rules do: they refuse a row whose tenant differs from its workspace's). They are safe only because the column defaults to the one tenant `default`. Treat a new trigger on an existing table as needing the same thought as a new constraint: name it in the story and test the old build's write against it.

## 3. Deploy procedure (as designed)
1. **Back up.** Take a fresh backup of the region (backup root only; nothing crosses regions).
2. **Expand.** Run the migrate task (`ReleaseMgmt.Api migrate --expand-only [--upgrades <dir>]`, section 4) with the new image against the live database. It applies exactly the `db/upgrades` scripts the release lists, in order, each one transaction with its guard. The old colour keeps serving. If any step fails the transaction rolls back; stop and fix, nothing has shifted.
3. **Roll the idle colour** with the new image; wait for `/healthz` on every task.
4. **Switch** `active_color` (one `terraform apply` changing the listener's target group). Watch error rate and `/healthz` for the agreed soak time.
5. **Keep the old colour's tasks** (the module leaves one task on the idle colour). They may restart (section 4), but nothing newer than an expand step may have happened to the database.
6. **Contract, in a later release**, only when no build older than the one that needs it is running anywhere: the rebuild or drop, as its own script, declared in `CONTRACT_SCRIPTS`, with a maintenance window if SQLite (a table rebuild locks the one database file).

**Roll back** before the contract step: switch `active_color` back. The old tasks are still running and the expanded schema is compatible with them. After a contract step there is no rollback by switching; restore from the backup of step 1 (RTO in `docs/RESIDENCY.md` section 8).

## 4. `migrate --expand-only` and the restart (built, tested offline)
**The verb** (`ExpandOnlyMigrator`, run before the host is built, exit 0 done or nothing to do, 1 a step failed, 2 refused). It reads the database at `Db:Path` (`Db__Path`), reads the scripts from `--upgrades <dir>` (default `<app>/db/upgrades`, so **the image must carry `db/upgrades`**; the `Dockerfile` (REOS-223) copies it to `/app/db/upgrades`), and follows the chain: the ids recorded in `__EFMigrationsHistory` pick the script whose guard expects them, its result ids pick the next, until the ids equal what this build knows. Every script in the plan is judged **before the first one runs**; a script below 028 (a table rebuild: maintenance window) or one with a drop, rename, table change that is not `ADD COLUMN`, or an `UPDATE`/`DELETE` of rows is refused with exit 2 and nothing is run. Each script is one transaction with its guard; a failing script leaves the database as it was before that step and the verb stops with exit 1 (steps already finished stay: each is a valid state). Without `--expand-only` the verb refuses.

**The restart (was finding F2, fixed).** An expand step re-chains the two EF migration ids in `__EFMigrationsHistory`, so the old build no longer recognises them. `UpgradeGuard` used to refuse any unknown recorded migration ("created by an older build"), so an old-colour task that restarted after the expand step could not come up. Now: an unknown migration that sorts **after** the newest one the build knows means a newer build's expand step ran: the build **starts without calling `Database.MigrateAsync`** (EF would find its own replaced migrations "pending" and try to recreate tables) and logs a warning. An unknown migration that is *not* newer than everything known (an older build's database, or an interleaved set) is still refused with the script instructions. The decision is `UpgradeGuard.Classify`, tested with ids.
- Proof offline (`ExpandOnlyMigratorTests`): a database at upgrade 027 is the old build's database (its history ids, its tables, the writes it issues). The real scripts 028 to 036 are run by the verb. Afterwards the old build's start-up decision with its own ids is "ahead, do not migrate", its inserts, updates and deletes on Users, Workspaces and Notifications still succeed (and the new columns took their defaults), every old table keeps its columns in order and every added column is nullable or defaulted, the new build finds nothing pending, and the object set equals a freshly migrated database.
- Still true: the new colour started *before* the expand step would run the app's own start-up migration and race the migrate task. Do not start it before step 2 has finished.
- **The "ahead" start is safe only while the newer build's steps were expand-only.** The guard cannot see that. A contract step (CONTRACT_SCRIPTS) must wait until no older build can start anywhere, exactly as before.

## 5. Not built, not proven
- The verb exists and is tested against SQLite files only. It has never run in a container, as an ECS task or against Postgres (the scripts are SQLite scripts; the Postgres counterpart is part of REOS-198). The `Dockerfile` (REOS-223) copies `db/upgrades` into the image and `tests/tools/test_dockerfile.py` checks that offline, but no image has been built or run yet (no docker daemon in the session that wrote it), so the verb inside the container is still unverified: `python3 tools/build_image.py --smoke` does it.
- SQLite is one file on one machine: two colours cannot share it across ECS tasks. This whole procedure presupposes managed Postgres, where a migration runs as a plain `ALTER TABLE ... ADD COLUMN` and `CREATE INDEX CONCURRENTLY`. The Postgres track (`tools/gen_pg_schema.py`, `tests/reference/test_parity.py`) proves the rules are the same on both engines; it does not prove an online migration under load.
- Long-running locks: a `CREATE INDEX` on a large Postgres table must be `CONCURRENTLY`; the script audit does not check that because the SQLite scripts cannot say it. A Postgres counterpart of this audit is needed when the provider exists.
- Nothing has run against traffic: no soak, no failure injection, no measured switch time.
