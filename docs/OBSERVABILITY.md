# Observability, SLOs and the status page (REOS-206)

We see a problem in one tenant before the customer does, without logging their content. No schema change: the counters are in memory, the alerts are `SyncAlerts` rows, the screen and API are behind the **Observability module**.

## What carries the tenant id

| Signal | How | Where |
|---|---|---|
| Log events | `TenantLogEnricher` adds `TenantId` from the ambient tenant (the person's tenant for a request, the workspace's tenant inside a background loop). `host` is declared host-wide work, `none` is outside any tenant. The file sink prints it at the end of the line: `<time> [LVL] <message> [tenant=<id>]`. | `Api/Observability/TenantTelemetry.cs`, `Program.cs` |
| Traces | the request's `Activity` gets the tag `tenant.id` | `TenantTelemetryMiddleware` |
| Metrics | meter `ReleaseMgmt`: `reos.http.requests` (tags `tenant.id`, `status.class`), `reos.http.duration` (ms, `tenant.id`), `reos.integration.calls` (`tenant.id`, `integration`) | `TenantMetrics` |

A value that is not a plain id (letters, digits, `.`, `-`, `_`, up to 64) becomes `unattributed`; at most 1000 tenants get their own label. A header, a name or an address can never become a label.

## What is never logged

Customer content (a release title, a task, a comment, a person's email) and secrets (tokens, passwords, cookies). `ObservabilityTests.The_log_scan_finds_no_customer_content_or_secret_and_a_tenant_slot_on_every_line` seeds canary content and a real token, exercises reads, writes, refusals, malformed input and an alert, then scans the host's log file: no canary, no bearer token, no `password=`, no cookie, and every event line has the tenant slot. A new log call that leaks content fails it.

## Counters, SLOs and the error budget

`TenantMetrics` keeps one bucket per UTC minute per tenant for `Observability:Slo:WindowMinutes` (24 h). Only `/api/` calls count (not health, status, the live channel, static files or the public API). A 5xx or an exception that leaves the pipeline is an error; a 4xx is the caller's. **Restarting the host empties the counters** (Q-206b).

Budget = (1 − target) × requests. Used = bad ÷ budget. Burn rate = bad ratio ÷ (1 − target). Status: **Met**, **At risk** from 75% used, **Breached** when the ratio is under target, **No data**.

| SLO | Provisional default | Key |
|---|---|---|
| Availability: requests that do not fail with a 5xx | 99.5% | `Observability:Slo:AvailabilityTarget` |
| Latency: requests answered within 500 ms | 95% | `Observability:Slo:LatencyTarget`, `Observability:Slo:LatencyThresholdMs` |
| Window | 1440 min | `Observability:Slo:WindowMinutes` |

These are the owner's to decide (Q-206a). A bad value stops the host at start-up.

## Alerts (CLAUDE.md rule 8)

`ObservabilityWorker` runs `ObservabilityEvaluator` every `Observability:EvaluateSeconds` (30). Each rule that holds raises a `SyncAlerts` row (source `Telemetry`) **inside the tenant's own workspace** (its oldest active one), so the row, the in-app notice to its planners and the SignalR push reach that tenant only; the message names that tenant and no other. A rule that stops holding resolves its alert. A failed pass is logged and becomes a host-wide alert (`Telemetry/Stalled`, key `observability-evaluator`).

| Rule | Holds when (alert window `Observability:Alert:WindowMinutes`, 15) | SyncAlerts kind |
|---|---|---|
| ErrorBudgetBurn | at least `Alert:MinRequests` (20) requests and availability burn rate ≥ `Alert:BurnRate` (6) | `Mismatch` |
| LatencyBudgetBurn | the same for the latency SLO | `Mismatch` |
| NoisyNeighbour | two or more tenants active, the host served ≥ `Noisy:MinRequests` (200), and this tenant's share ≥ `Noisy:Share` (50%) | `RateLimited` |
| QuotaWarning / QuotaExhausted | an integration used ≥ `Quota:WarnAt` (80%) / 100% of today's quota (`Quota:DailyCalls`, 10 000; `Quota:Integrations:<name>` per integration) | `RateLimited` |

Integration calls are counted at four places: the sync poller (`jira`, `servicenow`), outbound webhooks (`webhook`), deployment control (`deployment-control`) and the AI provider (`ai`). The counter is per UTC day.

## Screens and API

- **Observability** (`/observability`, Management group; RTE and Release Manager; behind the module): MetricCards, objectives table, integration quota, the tenant's alerts, a Markdown SLO report download. An administrator of the **default** tenant (the host's own, Q-206d) also sees every tenant and the noisy neighbours.
- `GET /api/v1/observability/tenant`, `/slo-report[?scope=all][&format=json]`, `/operator`: Admin policy; **404 while the module is off**; the tenant is the signed-in person's, never a parameter; `scope=all` and `/operator` are 404 for any other tenant.
- **Status page** (`/status`, data at `GET /status.json`, both anonymous): component states in words (API, database, background synchronisation, scheduled checks) and the host-wide availability and speed. No tenant id, no name, no count of one tenant.

## SLO report

`Slo.Report(...)` writes Markdown: targets with their keys, then one row per tenant. Download it from the screen, or `GET /api/v1/observability/slo-report`. `ObservabilityTests.The_slo_report_is_generated_...` asserts its content (set `REOS_SLO_REPORT_DIR` to also write the file).

## Not done

See `docs/QUESTIONS.md`, Q-206.
