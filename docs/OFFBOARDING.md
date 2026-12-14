# Tenant export, deletion and offboarding (REOS-205, upgrade 036)

A customer can leave and take their data (GDPR Art. 20, EU Data Act switching), and we can prove the data is gone (GDPR Art. 17). Everything here is **off by default** (`Offboarding:Enabled=false`): a self-hosted install runs none of it.

```
open offboarding ──► export (job) ──► checklist ──► RECORDED deletion request ──► wait RetentionDays ──► deletion (job) ──► certificate
   (Admin)           data + evidence    2 manual      typed name, If-Match         cancel any time       purge + audit row    immutable
                     manifest, SHA-256  steps         never a delete button        legal hold stops it   queues backup expiry
```

## What each part does

| Part | Behaviour |
|---|---|
| **Export** (`tenant.export`, a job of the tenant on the durable queue, `docs/JOB_QUEUE.md`) | A ZIP: `data/<Table>.jsonl` (the tenant's rows, one JSON object per row, rows in rowid order), `evidence/` (every attached file, each re-hashed against the SHA-256 recorded when it was uploaded), `evidence-packs/` (the generated packs and report files, each with its own `manifest.csv`), `manifest.json` (every file with its SHA-256, the tables left out and why, a data checksum) and `SHA256SUMS` (`sha256sum -c` reads it). Credential material is **never** exported (token hashes, wrapped keys, session state, queue internals): the manifest lists each excluded table with its reason. A stored file that is missing, or whose bytes no longer match, **fails the export** with the reason and an alert; it never leaves a silent gap. |
| **Check** | The same job imports the archive into a **clean in-memory instance** built from `db/schema.sql`, re-exports what it holds through the same code, and compares each table's hash and the data checksum. Only a match makes the export `Done` and sets `VerifiedAt`; a mismatch fails it. "Export then import reproduces the data" is therefore proved for every export, not once. |
| **Checklist** | Seven recorded steps (`OffboardingChecklistItems`: export complete, export checked, integrations disconnected, billing settled, data deleted, certificate issued, backups aged out) plus two computed live (retention elapsed, no legal hold). A person confirms two (integrations, billing); the system records the rest. Each change is one audit row. |
| **Deletion request** | `POST /api/v1/offboarding/deletion-request` records who, when and the typed name (the organisation's short name). It needs the checklist finished and a checked export, or an explicit "continue without an export". It sets `DeleteNotBefore = request + Offboarding:RetentionDays` and **there is no endpoint, button or setting that deletes sooner**. Cancelling is possible until the data is gone. |
| **Deletion** (`tenant.delete`, owned by the default tenant so the purge cannot delete its own job) | Runs at `DeleteNotBefore` and again hourly while due. The service re-checks the request, the period, any legal hold and the tenant's region; then, in **one transaction**: deletes every table's rows of the tenant (children first), deletes the files (attachments, packs, export archives, the tenant's folders in its region), suspends the tenant, marks the offboarding Deleted (**the trigger re-checks the retention period and the holds at this moment**), writes the audit row and the **deletion certificate**. The database's rules (triggers) are suspended only inside that transaction (DDL is transactional in SQLite), restored before it commits, and a test asserts the same set in the same order afterwards. A failure rolls everything back and the job retries with backoff; out of attempts it is a dead letter with an alert. |
| **Audit data** | `AuditEvents` and `AuditChainHeads` of the tenant are **kept** for `Retention:AuditYears` (7, decision 8) after the deletion, and past that under any active legal hold. After the period the hourly maintenance purges them (trigger-checked), audited under the operator's tenant. |
| **Legal hold** | `Scope All` stops a deletion; `Scope Audit` keeps the audit rows. Placed and released **only by the operator** (an administrator of the default tenant): `POST /api/v1/operator/tenants/{tenantId}/legal-holds` and `:release`, 403 for anyone else. A tenant sees *that* a hold applies and its scope, never the case or reason. A hold is never deleted; a released hold is final. |
| **Backups** | Backups are kept 30 days (nightly set, D3). The offboarding records `BackupsExpireAt = DeletedAt + Offboarding:BackupWindowDays` (35). The hourly maintenance, once that date passes, looks in the backup directory for any backup older than the deletion: one still present is an alert (`Backup/RetentionFailed`, key `tenant-backups:<id>`) and the step stays Pending; none left marks it Done. The start refuses a window shorter than the backups' own retention. **A restore brings a deleted tenant back from an older backup; after any restore, re-run the deletion (the offboarding rows are in the restored database only if it is newer than the deletion), see `docs/RUNBOOK_OPERATIONS.md` section 19.** |
| **Region** (REOS-204) | The tenant's region comes from `ResidencyPolicy`. A stack that does not serve it refuses to open, export or delete (`OffboardingResidency`). Export files live under the tenant's folder in its region's data root; the deletion removes that folder and the tenant's Data and Support folders. The region is snapshotted on the offboarding. |

## Who can do what

| | Anonymous | Viewer, Governance Officer | Admin of the tenant (RTE, Release Manager) | Admin of the default tenant (the operator) |
|---|---|---|---|---|
| Read, open, export, confirm steps, record a deletion request, cancel, download | 401 | 403 | own tenant only | own tenant only (the default tenant itself can be exported, never offboarded) |
| Place, list and release a legal hold on a tenant | 401 | 403 | 403 `NotOperator` | yes |

No header, query value, cookie or body names a tenant for the tenant's own calls (the signed-in session decides). The screen is Management > **Offboarding**, in the menu for administrators only; it asks for the typed name before the deletion request, states what is deleted, when, and that it can be cancelled, shows every state as a word beside a dot, times in UTC with the local time beside, tables in a scroll region, no checkbox and no switch.

## Configuration (provisional: Q-205, "say if wrong")

| Key | Default | Meaning |
|---|---|---|
| `Offboarding:Enabled` | `false` | The whole feature, its jobs and its worker. |
| `Offboarding:RetentionDays` | `30` | Days between the recorded request and the earliest deletion (a cooling-off period). `0` is allowed. Snapshotted onto each offboarding. |
| `Offboarding:BackupWindowDays` | `35` | Backups made before a deletion age out within this many days. Never below the backups' own retention (30). |
| `Offboarding:ExportDownloadDays` | `30` | A finished export can be downloaded this long, then its file is deleted (the row, hashes and check stay). |
| `Retention:AuditYears` | `7` | How long the tenant's audit rows are kept after the deletion. |
| `Offboarding:ExportDirectory` | `<exports>/tenant-exports` | Export files when residency is off. With residency on they live in the tenant's region. |

A bad value stops the start naming the key.

## Schema (upgrade 036)

`TenantOffboardings`, `OffboardingChecklistItems`, `TenantExports`, `TenantLegalHolds`, `TenantDeletionCertificates` (all `TenantId`, no `WorkspaceId`, **no foreign key to a person or workspace**, because they outlive both), 34 triggers, 5 indexes. The database refuses, whoever writes: an offboarding of the default tenant; a deletion with no recorded request; a deletion before `DeleteNotBefore`; a deletion under an active `All` hold; a recorded request or its periods changed; an early or held audit purge; a finished export, hold, step or offboarding reopened; a certificate for anything but a deleted offboarding, or dated before the period ended; any edit to a certificate; any delete of any of these rows. `tests/reference/test_schema.py` (upgrade 036 block), `TriggerSuiteTests`, `tests/reference/test_upgrades.py`.

## Tests that prove the requirements

- Export then import into a clean instance reproduces the data: `OffboardingTests.A_tenant_export_runs_as_a_job...` (checksum comparison, table by table), and a tampered archive is caught.
- Deletion cannot run before the retention period, through the service, the queue **or the database**: `A_deletion_cannot_run_before_the_retention_period...`. Nor under a legal hold, and only the operator places one: `A_legal_hold_stops_the_deletion...`.
- Deletion removes live data and files, keeps audit rows, touches no other tenant, restores every rule and issues the certificate: `The_deletion_removes_the_tenants_live_data...`.
- Audit retention and holds; backup ageing window and its alert: `Audit_rows_are_kept...`, `Backups_made_before_the_deletion...`.
- HTTP: nothing reachable anonymously or by a non-admin; no delete endpoint exists; holds are 403 for the tenant: `OffboardingApiTests`, `EndpointRoleMatrixTests`.
- UI, axe light and dark: `tests/e2e/specs/offboarding.spec.ts` (against a stateful fake, like `billing.spec.ts`: the e2e host's only tenant is the default one).

## Not done

See `docs/QUESTIONS.md`, Q-205.
