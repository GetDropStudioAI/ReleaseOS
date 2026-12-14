# Blue/green deploys and online schema migrations (REOS-204)

Status: **a procedure and the offline proof that the schema steps are safe for it. Never exercised**: there is no running stack, no Postgres provider (REOS-198 is partial) and no `migrate --expand-only` verb yet. Nothing here has touched a cloud account.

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
2. **Expand.** Run the migrate task (`migrate --expand-only`, *not built*, section 5) with the new image against the live database. It applies exactly the `db/upgrades` scripts the release lists, in order, each one transaction with its guard. The old colour keeps serving. If any step fails the transaction rolls back; stop and fix, nothing has shifted.
3. **Roll the idle colour** with the new image; wait for `/healthz` on every task.
4. **Switch** `active_color` (one `terraform apply` changing the listener's target group). Watch error rate and `/healthz` for the agreed soak time.
5. **Keep the old colour's tasks running** (the module leaves one task on the idle colour). Do **not** restart them (section 4).
6. **Contract, in a later release**, only when no build older than the one that needs it is running anywhere: the rebuild or drop, as its own script, declared in `CONTRACT_SCRIPTS`, with a maintenance window if SQLite (a table rebuild locks the one database file).

**Roll back** before the contract step: switch `active_color` back. The old tasks are still running and the expanded schema is compatible with them. After a contract step there is no rollback by switching; restore from the backup of step 1 (RTO in `docs/RESIDENCY.md` section 8).

## 4. The restart trap (found, tested, not fixed)
An expand step re-chains the two EF migration ids in `__EFMigrationsHistory`. `UpgradeGuard.EnsureNoManualUpgradePendingAsync` (run at every start) treats **any recorded migration the running build does not know** as "created by an older build" and refuses to start (`OnlineMigrationGuardTests` proves it). Consequences for this procedure:
- Old-colour tasks that are *already running* are unaffected: the guard runs at start-up only.
- An old-colour task that must **restart** after the expand step (crash, failed health check, scale-out, or a rollback that needs a fresh task) **cannot start**. Until the guard learns to tolerate *newer* migrations, step 5 is a hard rule and the idle colour should be left at its current count, and the rollback is "switch the listener", never "start new old tasks".
- The new colour, started after step 2, finds nothing pending and starts normally; a new colour started *before* step 2 would run the app's own start-up migration (`Database.MigrateAsync`) and race the migrate task. Do not start the new colour before the expand step has finished.

The fix is small and belongs to a story that may touch `UpgradeGuard` (an applied migration that sorts *after* the newest known one is a newer build's, not an older one's). It is a judgement call, not made here (docs/reviews/REOS-204.md).

## 5. Not built, not proven
- `migrate --expand-only` does not exist; the API migrates at start-up (`Program.cs`) and the manual scripts are run by an operator with `sqlite3`. The migrate task definition in the module calls a verb that is not there.
- SQLite is one file on one machine: two colours cannot share it across ECS tasks. This whole procedure presupposes managed Postgres, where a migration runs as a plain `ALTER TABLE ... ADD COLUMN` and `CREATE INDEX CONCURRENTLY`. The Postgres track (`tools/gen_pg_schema.py`, `tests/reference/test_parity.py`) proves the rules are the same on both engines; it does not prove an online migration under load.
- Long-running locks: a `CREATE INDEX` on a large Postgres table must be `CONCURRENTLY`; the script audit does not check that because the SQLite scripts cannot say it. A Postgres counterpart of this audit is needed when the provider exists.
- Nothing has run against traffic: no soak, no failure injection, no measured switch time.
